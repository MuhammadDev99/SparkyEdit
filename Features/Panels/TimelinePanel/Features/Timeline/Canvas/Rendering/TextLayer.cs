namespace SparkyEdit.TimelinePanel.Features;

using SkiaSharp;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.Versioning;

public enum TextAlign
{
    Left,
    Center,
    LeftEllipsis,
    CenterEllipsis,
}

/// <summary>
/// One font configuration for canvas text. All look-and-feel knobs live here.
/// SkiaSharp is already part of the app (Avalonia renders with it), so no extra package is needed.
/// </summary>
public sealed class TextStyle : IDisposable
{
    public const string Family = "Segoe UI";

    /// <summary>Semi-bold reads cleaner than Bold at ~10px; switch to Bold for a heavier look.</summary>
    public const SKFontStyleWeight DefaultWeight = SKFontStyleWeight.SemiBold;

    // Typefaces live for the whole run: TextShaping keeps the first instance it is given for a font, so a style must not dispose it
    private static readonly ConcurrentDictionary<(SKFontStyleWeight Weight, bool Italic), SKTypeface> s_typefaces = new();

    private readonly SKTypeface _typeface;
    private readonly float _pixelSize;
    private readonly bool _bold;
    private readonly bool _italic;
    private readonly Dictionary<int, SKFont> _glyphFonts = new();
    public SKFont Font { get; }

    public TextStyle(float pixelSize, SKFontStyleWeight weight = DefaultWeight, bool italic = false)
    {
        _pixelSize = Math.Max(1.0f, pixelSize);
        _bold = weight >= SKFontStyleWeight.SemiBold;
        _italic = italic;
        _typeface = s_typefaces.GetOrAdd(
            (weight, italic),
            static key =>
                SKTypeface.FromFamilyName(
                    Family,
                    key.Weight,
                    SKFontStyleWidth.Normal,
                    key.Italic ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright
                ) ?? SKTypeface.Default
        );

        Font = new SKFont(_typeface, Math.Max(1.0f, pixelSize))
        {
            Edging = SKFontEdging.Antialias,   // grayscale: one coverage value per pixel (what the atlas stores)
            Subpixel = true,                    // glyphs are placed at fractional positions -> even letter spacing
            LinearMetrics = true,               // unrounded advances -> no uneven gaps from per-glyph rounding
            Hinting = SKFontHinting.Slight,     // snaps horizontals (baseline / x-height) without distorting widths
            ForceAutoHinting = false,
        };
    }

    /// <summary>Exact advance width of the text, in pixels (Arabic / Hebrew etc. are measured after shaping, i.e. joined letters).</summary>
    public float Measure(string text)
    {
        if (string.IsNullOrEmpty(text))
            return 0f;
        return NeedsShaping(text) ? Shape(text).Width : Font.MeasureText(text);
    }

    /// <summary>True when the text needs joining / bidi reordering / a fallback font, which plain Skia text drawing cannot do.</summary>
    internal bool NeedsShaping(string text) => TextShaping.NeedsShaping(text, _typeface);

    internal ShapedLine Shape(string text) => TextShaping.Shape(text, Family, _bold, _italic, _pixelSize, _typeface);

    /// <summary>A font for one typeface id of the shaper (the base font, or a fallback font that has the letters this one lacks), same look settings as <see cref="Font"/>.</summary>
    internal SKFont GlyphFont(int typefaceId)
    {
        if (!_glyphFonts.TryGetValue(typefaceId, out SKFont? f))
        {
            f = new SKFont(TextShaping.TypefaceOf(typefaceId), _pixelSize)
            {
                Edging = SKFontEdging.Antialias,
                Subpixel = true,
                LinearMetrics = true,
                Hinting = SKFontHinting.Slight,
                ForceAutoHinting = false,
            };
            _glyphFonts[typefaceId] = f;
        }
        return f;
    }

    public void Dispose()
    {
        foreach (SKFont f in _glyphFonts.Values)
            f.Dispose();
        _glyphFonts.Clear();
        Font.Dispose();
    }
}

/// <summary>
/// An 8-bit coverage mask that text is drawn into. The atlas combines it with the icon bitmap, so text no longer
/// goes through the "draw white on black, take the brightest channel" workaround.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed unsafe class TextLayer : IDisposable
{
    private readonly SKBitmap _bitmap;
    private readonly SKCanvas _canvas;
    private readonly SKPaint _paint;

    public int Width { get; }
    public int Height { get; }

    /// <summary>Tightly packed coverage values, Width * Height bytes (row-major).</summary>
    public byte* Mask => (byte*)_bitmap.GetPixels();

    public TextLayer(int width, int height)
    {
        Width = width;
        Height = height;
        _bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Alpha8, SKAlphaType.Premul));
        if (_bitmap.RowBytes != width)
            throw new InvalidOperationException("Unexpected Alpha8 row stride.");

        _canvas = new SKCanvas(_bitmap);
        _canvas.Clear(SKColors.Transparent);
        _paint = new SKPaint { Color = SKColors.White, IsAntialias = true };
    }

    /// <summary>Draws text inside <paramref name="rect"/>, vertically centred, baseline snapped to a whole pixel.</summary>
    public void Draw(string text, TextStyle style, RectangleF rect, TextAlign align)
    {
        if (string.IsNullOrEmpty(text))
            return;

        var font = style.Font;
        SKFontMetrics m = font.Metrics; // Ascent is negative (distance above baseline)

        string s = text;
        bool shape = style.NeedsShaping(s);
        float w = style.Measure(s);
        if ((align is TextAlign.LeftEllipsis or TextAlign.CenterEllipsis) && w > rect.Width)
        {
            s = FitWithEllipsis(style, s, rect.Width);
            shape = style.NeedsShaping(s);
            w = style.Measure(s);
        }

        float x = align is TextAlign.Center or TextAlign.CenterEllipsis
            ? MathF.Round(rect.X + (rect.Width - w) * 0.5f)
            : rect.X;

        float lineHeight = m.Descent - m.Ascent;
        float baseline = MathF.Round(rect.Y + (rect.Height - lineHeight) * 0.5f - m.Ascent);

        if (!shape)
        {
            _canvas.DrawText(s, x, baseline, font, _paint);
            return;
        }

        // Arabic / Hebrew etc.: HarfBuzz joins and orders the letters, then every glyph is drawn at its shaped position
        ShapedLine shaped = style.Shape(s);
        foreach (ShapedGlyph sg in shaped.Glyphs)
        {
            ushort gid = sg.GlyphId;
            using SKTextBlob? blob = SKTextBlob.Create((IntPtr)(&gid), sizeof(ushort), SKTextEncoding.GlyphId, style.GlyphFont(sg.TypefaceId));
            if (blob != null)
                _canvas.DrawText(blob, x + sg.X, baseline + sg.Y, _paint);
        }
    }

    private static string FitWithEllipsis(TextStyle style, string s, float maxWidth)
    {
        for (int n = s.Length - 1; n > 0; n--)
        {
            // never cut between the two halves of a surrogate pair
            if (char.IsHighSurrogate(s[n - 1]))
                continue;
            string candidate = s[..n].TrimEnd() + "\u2026";
            if (style.Measure(candidate) <= maxWidth)
                return candidate;
        }
        return "\u2026";
    }

    public void Dispose()
    {
        _paint.Dispose();
        _canvas.Dispose();
        _bitmap.Dispose();
    }
}
