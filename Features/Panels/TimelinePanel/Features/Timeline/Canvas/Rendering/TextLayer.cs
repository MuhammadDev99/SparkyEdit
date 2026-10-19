namespace SparkyEdit.TimelinePanel.Features;

using SkiaSharp;
using System;
using System.Drawing;
using System.Runtime.Versioning;

public enum TextAlign
{
    Left,
    Center,
    LeftEllipsis,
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

    private readonly SKTypeface _typeface;
    public SKFont Font { get; }

    public TextStyle(float pixelSize, SKFontStyleWeight weight = DefaultWeight, bool italic = false)
    {
        _typeface =
            SKTypeface.FromFamilyName(
                Family,
                weight,
                SKFontStyleWidth.Normal,
                italic ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright
            ) ?? SKTypeface.Default;

        Font = new SKFont(_typeface, Math.Max(1.0f, pixelSize))
        {
            Edging = SKFontEdging.Antialias,   // grayscale: one coverage value per pixel (what the atlas stores)
            Subpixel = true,                    // glyphs are placed at fractional positions -> even letter spacing
            LinearMetrics = true,               // unrounded advances -> no uneven gaps from per-glyph rounding
            Hinting = SKFontHinting.Slight,     // snaps horizontals (baseline / x-height) without distorting widths
            ForceAutoHinting = false,
        };
    }

    /// <summary>Exact advance width of the text, in pixels.</summary>
    public float Measure(string text) => string.IsNullOrEmpty(text) ? 0f : Font.MeasureText(text);

    public void Dispose()
    {
        Font.Dispose();
        _typeface.Dispose();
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
        float w = font.MeasureText(s);
        if (align == TextAlign.LeftEllipsis && w > rect.Width)
        {
            s = FitWithEllipsis(font, s, rect.Width);
            w = font.MeasureText(s);
        }

        float x = align == TextAlign.Center
            ? MathF.Round(rect.X + (rect.Width - w) * 0.5f)
            : rect.X;

        float lineHeight = m.Descent - m.Ascent;
        float baseline = MathF.Round(rect.Y + (rect.Height - lineHeight) * 0.5f - m.Ascent);

        _canvas.DrawText(s, x, baseline, font, _paint);
    }

    private static string FitWithEllipsis(SKFont font, string s, float maxWidth)
    {
        for (int n = s.Length - 1; n > 0; n--)
        {
            string candidate = s[..n].TrimEnd() + "\u2026";
            if (font.MeasureText(candidate) <= maxWidth)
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
