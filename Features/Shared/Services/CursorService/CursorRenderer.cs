namespace SparkyEdit.Features.Cursors;

using Avalonia;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Vec2 = System.Numerics.Vector2;

/// <summary>
/// Turns a <see cref="CursorShape"/> into a bitmap <see cref="Cursor"/> at the size the screen needs.
///
/// Software rasterizer (no GPU / drawing context needed): every layer is filled with the even-odd rule on a 4x
/// supersampled grid for smooth edges, an outline is grown around all layers, and everything is composited into a
/// premultiplied BGRA bitmap. Results are cached per shape and scale.
/// </summary>
public static class CursorRenderer
{
    private const int Supersample = 4;

    private static readonly Dictionary<(string Name, int ScaleKey), Cursor> Cache = new();
    private static readonly object CacheLock = new();

    /// <summary>Returns the (cached) cursor for a shape at the given display scaling (1.0 = 100%).</summary>
    public static Cursor Get(CursorShape shape, double renderScaling)
    {
        ArgumentNullException.ThrowIfNull(shape);

        double scale = double.IsFinite(renderScaling) ? Math.Clamp(renderScaling, 1.0, 4.0) : 1.0;
        int scaleKey = (int)Math.Round(scale * 4.0); // quarter steps share one bitmap

        lock (CacheLock)
        {
            var key = (shape.Name, scaleKey);
            if (Cache.TryGetValue(key, out var cached))
                return cached;

            var cursor = Render(shape, scaleKey / 4.0);
            Cache[key] = cursor;
            return cursor;
        }
    }

    private static Cursor Render(CursorShape shape, double scale)
    {
        try
        {
            int size = Math.Max(16, (int)Math.Round(CursorShape.DesignSize * scale));
            int hi = size * Supersample;
            float unit = (float)hi / CursorShape.DesignSize; // design unit -> supersampled pixel

            // 1. One coverage mask per layer, plus their union
            var layers = shape.Layers;
            var masks = new bool[layers.Count][];
            var union = new bool[hi * hi];
            for (int l = 0; l < masks.Length; l++)
            {
                masks[l] = Rasterize(layers[l].Path, unit, hi);
                var m = masks[l];
                for (int k = 0; k < m.Length; k++)
                {
                    if (m[k])
                        union[k] = true;
                }
            }

            // 2. Outline = the union grown by the outline width
            bool[]? outline = shape.OutlineWidth > 0f ? Dilate(union, hi, shape.OutlineWidth * unit) : null;

            // 3. Composite (premultiplied) and pack into BGRA
            var pixels = new int[size * size];
            float sampleCount = Supersample * Supersample;
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float r = 0f, g = 0f, b = 0f, a = 0f;

                    if (outline != null)
                        Over(ref r, ref g, ref b, ref a, shape.OutlineColor, Coverage(outline, hi, x, y) / sampleCount);

                    for (int l = 0; l < masks.Length; l++)
                        Over(ref r, ref g, ref b, ref a, layers[l].Color, Coverage(masks[l], hi, x, y) / sampleCount);

                    pixels[(y * size) + x] = Pack(r, g, b, a);
                }
            }

            var bitmap = new WriteableBitmap(
                new PixelSize(size, size),
                new Vector(96, 96),
                PixelFormat.Bgra8888,
                AlphaFormat.Premul
            );

            using (var buffer = bitmap.Lock())
            {
                for (int y = 0; y < size; y++)
                {
                    IntPtr destRow = buffer.Address + (y * buffer.RowBytes);
                    Marshal.Copy(pixels, y * size, destRow, size);
                }
            }

            Vec2 hot = shape.Hotspot * (size / CursorShape.DesignSize);
            int hotX = Math.Clamp((int)Math.Round(hot.X), 0, size - 1);
            int hotY = Math.Clamp((int)Math.Round(hot.Y), 0, size - 1);
            var cursor = new Cursor(bitmap, new PixelPoint(hotX, hotY), shape.Name);
            if (OperatingSystem.IsWindows())
                cursor.NativeHandle = WindowsCursors.CreateFromPremultipliedBgra(pixels, size, hotX, hotY);
            return cursor;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[CursorRenderer] Could not render '{shape.Name}': {ex}");
            return new Cursor(shape.Fallback, shape.Name);
        }
    }

    // =====================================================================
    // RASTERIZING
    // =====================================================================

    /// <summary>Even-odd scanline fill, sampled at pixel centers of the supersampled grid.</summary>
    private static bool[] Rasterize(CursorPath path, float unit, int hi)
    {
        var mask = new bool[hi * hi];

        var polys = new Vec2[path.Polygons.Count][];
        for (int p = 0; p < polys.Length; p++)
        {
            var src = path.Polygons[p];
            var scaled = new Vec2[src.Length];
            for (int k = 0; k < src.Length; k++)
                scaled[k] = src[k] * unit;
            polys[p] = scaled;
        }

        var xs = new List<float>();
        for (int y = 0; y < hi; y++)
        {
            float yc = y + 0.5f;
            xs.Clear();

            foreach (var poly in polys)
            {
                for (int k = 0; k < poly.Length; k++)
                {
                    Vec2 a = poly[k];
                    Vec2 b = poly[(k + 1) % poly.Length];
                    if ((a.Y <= yc) == (b.Y <= yc))
                        continue;
                    xs.Add(a.X + ((yc - a.Y) * (b.X - a.X) / (b.Y - a.Y)));
                }
            }

            xs.Sort();
            for (int k = 0; k + 1 < xs.Count; k += 2)
            {
                int x0 = Math.Max(0, (int)MathF.Ceiling(xs[k] - 0.5f));
                int x1 = Math.Min(hi - 1, (int)MathF.Ceiling(xs[k + 1] - 0.5f) - 1);
                for (int x = x0; x <= x1; x++)
                    mask[(y * hi) + x] = true;
            }
        }

        return mask;
    }

    /// <summary>Grows a mask by a disc of the given radius (only boundary samples need to stamp the disc).</summary>
    private static bool[] Dilate(bool[] src, int n, float radius)
    {
        var dst = (bool[])src.Clone();

        int ri = (int)MathF.Ceiling(radius);
        float r2 = radius * radius;
        var offsets = new List<(int Dx, int Dy)>();
        for (int dy = -ri; dy <= ri; dy++)
        {
            for (int dx = -ri; dx <= ri; dx++)
            {
                if ((dx * dx) + (dy * dy) <= r2)
                    offsets.Add((dx, dy));
            }
        }

        for (int y = 0; y < n; y++)
        {
            for (int x = 0; x < n; x++)
            {
                int i = (y * n) + x;
                if (!src[i])
                    continue;

                bool boundary = x == 0 || y == 0 || x == n - 1 || y == n - 1
                    || !src[i - 1] || !src[i + 1] || !src[i - n] || !src[i + n];
                if (!boundary)
                    continue;

                foreach (var (dx, dy) in offsets)
                {
                    int nx = x + dx;
                    int ny = y + dy;
                    if (nx >= 0 && nx < n && ny >= 0 && ny < n)
                        dst[(ny * n) + nx] = true;
                }
            }
        }

        return dst;
    }

    /// <summary>Number of covered samples (0..Supersample^2) in the block that makes up output pixel (x, y).</summary>
    private static int Coverage(bool[] mask, int hi, int x, int y)
    {
        int count = 0;
        int baseRow = y * Supersample;
        int baseCol = x * Supersample;
        for (int sy = 0; sy < Supersample; sy++)
        {
            int row = (baseRow + sy) * hi;
            for (int sx = 0; sx < Supersample; sx++)
            {
                if (mask[row + baseCol + sx])
                    count++;
            }
        }
        return count;
    }

    // =====================================================================
    // COMPOSITING
    // =====================================================================

    /// <summary>Source-over of an ARGB color with the given coverage onto a premultiplied RGBA accumulator.</summary>
    private static void Over(ref float r, ref float g, ref float b, ref float a, uint color, float coverage)
    {
        if (coverage <= 0f)
            return;

        float srcA = ((color >> 24) & 0xFF) / 255f * coverage;
        float inv = 1f - srcA;

        r = ((((color >> 16) & 0xFF) / 255f) * srcA) + (r * inv);
        g = ((((color >> 8) & 0xFF) / 255f) * srcA) + (g * inv);
        b = (((color & 0xFF) / 255f) * srcA) + (b * inv);
        a = srcA + (a * inv);
    }

    private static int Pack(float r, float g, float b, float a)
    {
        static int To8(float v) => (int)MathF.Round(Math.Clamp(v, 0f, 1f) * 255f);

        unchecked
        {
            return (To8(a) << 24) | (To8(r) << 16) | (To8(g) << 8) | To8(b);
        }
    }
}
