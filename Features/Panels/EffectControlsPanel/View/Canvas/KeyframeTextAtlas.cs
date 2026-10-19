namespace SparkyEdit.EffectControlsPanel;

using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Veldrid;

/// <summary>One glyph quad on screen: position / size in physical pixels (integer aligned), texture rectangle, colour.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct GpuGlyph
{
    public Vector4 Rect;
    public Vector4 Uv;
    public Vector4 Color;
}

/// <summary>
/// Glyph cache for the keyframe canvas. Glyphs are rasterised once with Skia (grey-scale coverage) into an R8 atlas, per character and
/// physical pixel size, and drawn as textured quads. It only turns ready-made strings into quads: no layout decisions beyond advancing.
/// A full atlas is never emptied in the middle of a frame (quads already emitted would point at overwritten glyphs): the rest of that frame
/// skips the glyphs that no longer fit and <see cref="BeginFrame"/> starts the next frame from an empty atlas.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class KeyframeTextAtlas : IDisposable
{
    private const uint AtlasSize = 1024;
    private const string Family = "Segoe UI";

    private readonly record struct GlyphKey(char Ch, int Px);

    private readonly record struct Glyph(float U0, float V0, float U1, float V1, int W, int H, int OffsetX, int OffsetY, float Advance);

    private sealed class FontEntry : IDisposable
    {
        public required SKFont Font;
        public float Ascent;

        public void Dispose() => Font.Dispose();
    }

    private GraphicsDevice? _gd;
    private Texture? _texture;
    private readonly Dictionary<GlyphKey, Glyph> _glyphs = [];
    private readonly Dictionary<int, FontEntry> _fonts = [];
    private SKTypeface? _typeface;
    private int _penX = 1;
    private int _penY = 1;
    private int _rowHeight;
    private bool _full;

    public TextureView? View { get; private set; }

    public void Initialize(GraphicsDevice gd)
    {
        Dispose();
        _gd = gd;
        _typeface = SKTypeface.FromFamilyName(Family, SKFontStyle.Normal) ?? SKTypeface.Default;
        _texture = gd.ResourceFactory.CreateTexture(new TextureDescription(AtlasSize, AtlasSize, 1, 1, 1, PixelFormat.R8_UNorm, TextureUsage.Sampled, TextureType.Texture2D));
        View = gd.ResourceFactory.CreateTextureView(_texture);
    }

    /// <summary>Call once before laying out a frame's text.</summary>
    public void BeginFrame()
    {
        if (_full)
            Reset();
    }

    /// <summary>Empties the cache (the device pixel size changed: every cached glyph is the wrong size).</summary>
    public void Reset()
    {
        _glyphs.Clear();
        _penX = 1;
        _penY = 1;
        _rowHeight = 0;
        _full = false;
    }

    /// <summary>Turns a label into glyph quads (appended to <paramref name="output"/>). Positions are physical pixels; (x, y) is the top-left / top-centre / top-right of the text box.</summary>
    public void Layout(string text, float x, float y, float sizePx, Vector4 color, SceneTextAlign align, List<GpuGlyph> output)
    {
        if (_gd == null || string.IsNullOrEmpty(text))
            return;

        int px = Math.Max(1, (int)MathF.Round(sizePx));
        FontEntry font = GetFont(px);

        float width = 0;
        foreach (char c in text)
            width += GetGlyph(c, px, font).Advance;

        float left = align switch
        {
            SceneTextAlign.Center => x - (width * 0.5f),
            SceneTextAlign.Right => x - width,
            _ => x,
        };

        float pen = left;
        float baseline = MathF.Round(y + font.Ascent);
        foreach (char c in text)
        {
            Glyph g = GetGlyph(c, px, font);
            if (g.W > 0 && g.H > 0)
            {
                output.Add(new GpuGlyph
                {
                    Rect = new Vector4(MathF.Round(pen) + g.OffsetX, baseline + g.OffsetY, g.W, g.H),
                    Uv = new Vector4(g.U0, g.V0, g.U1, g.V1),
                    Color = color,
                });
            }
            pen += g.Advance;
        }
    }

    private FontEntry GetFont(int px)
    {
        if (_fonts.TryGetValue(px, out FontEntry? entry))
            return entry;

        var font = new SKFont(_typeface ?? SKTypeface.Default, px)
        {
            Edging = SKFontEdging.Antialias,
            Subpixel = true,
            LinearMetrics = true,
            Hinting = SKFontHinting.Slight,
        };
        entry = new FontEntry { Font = font, Ascent = -font.Metrics.Ascent };
        _fonts[px] = entry;
        return entry;
    }

    private Glyph GetGlyph(char c, int px, FontEntry font)
    {
        var key = new GlyphKey(c, px);
        if (_glyphs.TryGetValue(key, out Glyph cached))
            return cached;

        string s = c.ToString();
        float advance = font.Font.MeasureText(s, out SKRect bounds);
        int w = (int)MathF.Ceiling(bounds.Width) + 2;
        int h = (int)MathF.Ceiling(bounds.Height) + 2;
        int offX = (int)MathF.Floor(bounds.Left) - 1;
        int offY = (int)MathF.Floor(bounds.Top) - 1;

        if (bounds.IsEmpty || w <= 2 || h <= 2 || _gd == null || _texture == null)
        {
            var empty = new Glyph(0, 0, 0, 0, 0, 0, 0, 0, advance);
            _glyphs[key] = empty;
            return empty;
        }

        if (_penX + w + 1 > AtlasSize)
        {
            _penX = 1;
            _penY += _rowHeight + 1;
            _rowHeight = 0;
        }
        if (_penY + h + 1 > AtlasSize)
        {
            // Full: draw nothing for this glyph now (not cached, so it is asked for again) and empty the atlas before the next frame
            _full = true;
            return new Glyph(0, 0, 0, 0, 0, 0, 0, 0, advance);
        }

        using var bitmap = new SKBitmap(new SKImageInfo(w, h, SKColorType.Alpha8, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bitmap))
        using (var paint = new SKPaint { Color = SKColors.White, IsAntialias = true })
        {
            canvas.Clear(SKColors.Transparent);
            canvas.DrawText(s, -offX, -offY, font.Font, paint);
        }

        // Rows of the bitmap can be padded: copy them tight for the upload
        var tight = new byte[w * h];
        ReadOnlySpan<byte> pixels = bitmap.GetPixelSpan();
        int pitch = bitmap.RowBytes;
        for (int row = 0; row < h; row++)
            pixels.Slice(row * pitch, w).CopyTo(tight.AsSpan(row * w, w));

        unsafe
        {
            fixed (byte* p = tight)
                _gd.UpdateTexture(_texture, (IntPtr)p, (uint)tight.Length, (uint)_penX, (uint)_penY, 0, (uint)w, (uint)h, 1, 0, 0);
        }

        var glyph = new Glyph(
            _penX / (float)AtlasSize,
            _penY / (float)AtlasSize,
            (_penX + w) / (float)AtlasSize,
            (_penY + h) / (float)AtlasSize,
            w, h, offX, offY, advance);
        _glyphs[key] = glyph;

        _penX += w + 1;
        _rowHeight = Math.Max(_rowHeight, h);
        return glyph;
    }

    public void Dispose()
    {
        foreach (FontEntry f in _fonts.Values)
            f.Dispose();
        _fonts.Clear();
        _glyphs.Clear();
        View?.Dispose();
        _texture?.Dispose();
        View = null;
        _texture = null;
        _typeface = null;
        _gd = null;
        _penX = 1;
        _penY = 1;
        _rowHeight = 0;
        _full = false;
    }
}
