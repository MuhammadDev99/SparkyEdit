namespace SparkyEdit.PlaybackPipeline.SceneComposition;

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using SkiaSharp;

/// <summary>
/// A picture a particle emitter draws its particles with (<see cref="ParticleSettings.Texture"/>), kept as premultiplied float RGBA with a full mip chain,
/// so a small particle reads a small, filtered level instead of aliasing. Sampling is bilinear and clamped to one tile of a sprite sheet, so neighbouring pictures never bleed in.
/// </summary>
public sealed class ParticleSprite
{
    private readonly float[][] _data;
    private readonly int[] _w, _h;

    public int Width => _w[0];
    public int Height => _h[0];
    public int Levels => _data.Length;

    internal ParticleSprite(float[] level0, int w, int h)
    {
        List<float[]> data = [level0];
        List<int> ws = [w], hs = [h];
        float[] cur = level0;
        while (w > 1 || h > 1)
        {
            int nw = Math.Max(1, w / 2), nh = Math.Max(1, h / 2);
            float[] next = new float[nw * nh * 4];
            for (int y = 0; y < nh; y++)
            {
                int y0 = Math.Min(h - 1, y * 2), y1 = Math.Min(h - 1, y0 + 1);
                for (int x = 0; x < nw; x++)
                {
                    int x0 = Math.Min(w - 1, x * 2), x1 = Math.Min(w - 1, x0 + 1);
                    for (int c = 0; c < 4; c++)
                    {
                        next[((y * nw) + x) * 4 + c] = 0.25f * (cur[((y0 * w) + x0) * 4 + c] + cur[((y0 * w) + x1) * 4 + c] + cur[((y1 * w) + x0) * 4 + c] + cur[((y1 * w) + x1) * 4 + c]);
                    }
                }
            }
            data.Add(next); ws.Add(nw); hs.Add(nh);
            cur = next; w = nw; h = nh;
        }
        _data = [.. data];
        _w = [.. ws];
        _h = [.. hs];
    }

    /// <summary>Bilinear read (premultiplied) of mip <paramref name="lod"/> at (u, v) of the whole picture, never leaving the tile (u0..u1, v0..v1).</summary>
    public void Sample(int lod, float u, float v, float u0, float v0, float u1, float v1, out float r, out float g, out float b, out float a)
    {
        lod = Math.Clamp(lod, 0, _data.Length - 1);
        int w = _w[lod], h = _h[lod];
        float[] d = _data[lod];
        int minX = Math.Clamp((int)MathF.Floor(u0 * w + 0.001f), 0, w - 1), maxX = Math.Clamp((int)MathF.Ceiling(u1 * w - 0.001f) - 1, minX, w - 1);
        int minY = Math.Clamp((int)MathF.Floor(v0 * h + 0.001f), 0, h - 1), maxY = Math.Clamp((int)MathF.Ceiling(v1 * h - 0.001f) - 1, minY, h - 1);

        float fx = u * w - 0.5f, fy = v * h - 0.5f;
        int xa = (int)MathF.Floor(fx), ya = (int)MathF.Floor(fy);
        float tx = fx - xa, ty = fy - ya;
        int xb = Math.Clamp(xa + 1, minX, maxX), yb = Math.Clamp(ya + 1, minY, maxY);
        xa = Math.Clamp(xa, minX, maxX);
        ya = Math.Clamp(ya, minY, maxY);

        int i00 = ((ya * w) + xa) * 4, i10 = ((ya * w) + xb) * 4, i01 = ((yb * w) + xa) * 4, i11 = ((yb * w) + xb) * 4;
        float w00 = (1 - tx) * (1 - ty), w10 = tx * (1 - ty), w01 = (1 - tx) * ty, w11 = tx * ty;
        r = d[i00] * w00 + d[i10] * w10 + d[i01] * w01 + d[i11] * w11;
        g = d[i00 + 1] * w00 + d[i10 + 1] * w10 + d[i01 + 1] * w01 + d[i11 + 1] * w11;
        b = d[i00 + 2] * w00 + d[i10 + 2] * w10 + d[i01 + 2] * w01 + d[i11 + 2] * w11;
        a = d[i00 + 3] * w00 + d[i10 + 3] * w10 + d[i01 + 3] * w01 + d[i11 + 3] * w11;
    }
}

/// <summary>Loads and keeps the pictures of <see cref="ParticleSettings.Texture"/> (re-read when the file changes). A picture that cannot be read is logged once and the particles fall back to the round puff.</summary>
public static class ParticleSprites
{
    private const int MaxSide = 2048;
    private sealed record Entry(DateTime Stamp, ParticleSprite? Sprite);

    private static readonly object Gate = new();
    private static readonly Dictionary<string, Entry> Cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The picture at <paramref name="path"/>, or null (no texture, missing or unreadable file).</summary>
    public static ParticleSprite? Get(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        DateTime stamp;
        try
        {
            stamp = File.GetLastWriteTimeUtc(path);
        }
        catch
        {
            stamp = DateTime.MinValue;
        }

        lock (Gate)
        {
            if (Cache.TryGetValue(path, out Entry? hit) && hit.Stamp == stamp)
                return hit.Sprite;
        }

        ParticleSprite? sprite = null;
        try
        {
            sprite = Load(path);
        }
        catch (Exception ex)
        {
            SparkyLogger.Log($"Could not read the particle texture '{path}': {ex.Message}", "Particles");
        }

        lock (Gate)
        {
            if (Cache.Count > 32)
                Cache.Clear();
            Cache[path] = new Entry(stamp, sprite);
        }
        return sprite;
    }

    private static ParticleSprite Load(string path)
    {
        // Skia first: it is what the rest of the app decodes images with (PNG, JPEG, WebP ...). GDI+ cannot read WebP, and many downloaded "PNG" files are WebP.
        try
        {
            return LoadWithSkia(path);
        }
        catch (Exception skia)
        {
            try
            {
                return LoadWithGdi(path);
            }
            catch
            {
                throw skia;
            }
        }
    }

    private static ParticleSprite LoadWithSkia(string path)
    {
        using SKCodec codec = SKCodec.Create(path) ?? throw new InvalidDataException("unsupported or damaged image");
        int srcW = codec.Info.Width, srcH = codec.Info.Height;
        if (srcW <= 0 || srcH <= 0)
            throw new InvalidDataException("the image has no size");

        SKImageInfo info = new(srcW, srcH, SKColorType.Bgra8888, SKAlphaType.Premul, SKColorSpace.CreateSrgb());
        using SKBitmap bmp = new(info);
        SKCodecResult r = codec.GetPixels(info, bmp.GetPixels());
        if (r != SKCodecResult.Success && r != SKCodecResult.IncompleteInput)
            throw new InvalidDataException("decoding failed (" + r + ")");

        int f = Math.Max(1, (int)Math.Ceiling(Math.Max(srcW, srcH) / (double)MaxSide));
        int w = Math.Max(1, srcW / f), h = Math.Max(1, srcH / f);
        ReadOnlySpan<byte> px = bmp.GetPixelSpan();
        int stride = bmp.RowBytes;
        float[] level0 = new float[w * h * 4];
        float norm = 1f / (255f * f * f);
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                float sb = 0, sg = 0, sr = 0, sa = 0;
                for (int j = 0; j < f; j++)
                {
                    for (int i = 0; i < f; i++)
                    {
                        int o = ((y * f + j) * stride) + ((x * f + i) * 4);
                        sb += px[o]; sg += px[o + 1]; sr += px[o + 2]; sa += px[o + 3];
                    }
                }
                int d = ((y * w) + x) * 4;
                level0[d] = sr * norm; level0[d + 1] = sg * norm; level0[d + 2] = sb * norm; level0[d + 3] = sa * norm;   // premultiplied
            }
        }
        return new ParticleSprite(level0, w, h);
    }

    private static ParticleSprite LoadWithGdi(string path)
    {
        using Bitmap source = new(path);
        int w = source.Width, h = source.Height;
        Bitmap? scaled = null;
        Bitmap bmp = source;
        if (Math.Max(w, h) > MaxSide)
        {
            double k = MaxSide / (double)Math.Max(w, h);
            w = Math.Max(1, (int)(w * k));
            h = Math.Max(1, (int)(h * k));
            scaled = new Bitmap(source, w, h);
            bmp = scaled;
        }

        try
        {
            BitmapData bits = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            float[] level0 = new float[w * h * 4];
            try
            {
                byte[] row = new byte[w * 4];
                for (int y = 0; y < h; y++)
                {
                    System.Runtime.InteropServices.Marshal.Copy(bits.Scan0 + (y * bits.Stride), row, 0, row.Length);
                    for (int x = 0; x < w; x++)
                    {
                        int o = ((y * w) + x) * 4;
                        level0[o] = row[x * 4 + 2] / 255f;     // premultiplied R
                        level0[o + 1] = row[x * 4 + 1] / 255f;
                        level0[o + 2] = row[x * 4] / 255f;
                        level0[o + 3] = row[x * 4 + 3] / 255f;
                    }
                }
            }
            finally
            {
                bmp.UnlockBits(bits);
            }
            return new ParticleSprite(level0, w, h);
        }
        finally
        {
            scaled?.Dispose();
        }
    }
}
