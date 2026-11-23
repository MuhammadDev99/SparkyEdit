namespace SparkyEdit.PlaybackPipeline.SceneComposition;

using System;
using System.Collections.Generic;

/// <summary>
/// Stage 10: the Transform's Depth Mesh numbers of one clip at one frame. Strength is in picture heights (0.3 = the nearest point stands 0.3 picture heights in front of the farthest), Focus is the depth (0 far .. 1 near)
/// that stays on the clip's own plane, Resolution = grid cells along the picture's long side, EdgeCut (0..1) = how big a depth jump must be (a part of the whole depth range) before a triangle over it is cut in Cut mode,
/// Smooth = frames of video depth that are averaged (0..5), Cut = drop stretched triangles (false = Stretch: keep every triangle).
/// </summary>
public sealed record DepthMeshSettings(double Strength, double Focus, int Resolution, double EdgeCut, int Smooth, bool Cut, bool Half, double LayerW = 1.0, double LayerH = 1.0)
{
    // LayerW / LayerH: the picture's world size BEFORE the clip's own Scale (the model matrix scales z like x and y, so Strength x LayerH x scale = Strength x the picture's height as it is seen)
    public const int MinResolution = 64, MaxResolution = 512, MaxSmooth = 5;

    /// <summary>false when SPARKYEDIT_FX_DEPTHMESH is off (or 0 / false): the kill switch of Stage 10. The renderer reads the same variable (Shaders/DepthMeshUse.h): every 3D picture stays the flat quad.</summary>
    public static bool Enabled { get; } = ReadSwitch();

    private static bool ReadSwitch()
    {
        string? v = Environment.GetEnvironmentVariable("SPARKYEDIT_FX_DEPTHMESH");
        return string.IsNullOrEmpty(v) || !(v.Equals("off", StringComparison.OrdinalIgnoreCase) || v == "0" || v.Equals("false", StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>A displaced grid for the renderer (SR_SetLastDrawDepthGrid): z per vertex (row by row, picture top first, the layer's world unit) and the triangles that stay (empty = every cell, two triangles each).</summary>
public sealed record DepthMeshGrid(int Cols, int Rows, float[] Z, uint[] Indices);

/// <summary>
/// Stage 10: turns a depth picture (8 bit, 255 = nearest, the Depth panel's gray picture) into a <see cref="DepthMeshGrid"/>. Pure maths, no GPU, no static state (any thread), tested by tests/test_depth_mesh.py (a port).
/// </summary>
public static class DepthMeshBuilder
{
    /// <summary>Grid size for a picture of the given world size: <paramref name="resolution"/> cells along the long side, the other side in proportion (at least 2). Half = half of it (scrubbing).</summary>
    public static (int Cols, int Rows) GridSize(double worldW, double worldH, int resolution, bool half)
    {
        int res = Math.Clamp(resolution, DepthMeshSettings.MinResolution, DepthMeshSettings.MaxResolution);
        if (half)
            res = Math.Max(16, res / 2);
        double w = Math.Max(1e-6, worldW), h = Math.Max(1e-6, worldH);
        int cols, rows;
        if (w >= h)
        {
            cols = res;
            rows = (int)Math.Round(res * h / w);
        }
        else
        {
            rows = res;
            cols = (int)Math.Round(res * w / h);
        }
        return (Math.Max(2, cols), Math.Max(2, rows));
    }

    /// <summary>Bilinear sample of 8 bit depth at picture uv (0..1, v down), result 0..1 (1 = nearest). Edges clamp.</summary>
    public static float Sample(ReadOnlySpan<byte> depth, int w, int h, double u, double v)
    {
        double x = Math.Clamp(u, 0.0, 1.0) * (w - 1), y = Math.Clamp(v, 0.0, 1.0) * (h - 1);
        int x0 = (int)Math.Floor(x), y0 = (int)Math.Floor(y);
        int x1 = Math.Min(w - 1, x0 + 1), y1 = Math.Min(h - 1, y0 + 1);
        double fx = x - x0, fy = y - y0;
        double a = depth[y0 * w + x0] * (1 - fx) + depth[y0 * w + x1] * fx;
        double b = depth[y1 * w + x0] * (1 - fx) + depth[y1 * w + x1] * fx;
        return (float)((a * (1 - fy) + b * fy) / 255.0);
    }

    /// <summary>
    /// Builds the grid. <paramref name="depth"/> = w x h bytes (255 nearest). Vertex z = Strength x layerWorldH x (depth - Focus). The 8 bit steps are smoothed by sampling a few taps per vertex (a vertex is the average of a small
    /// kernel of source pixels as wide as the cell), so a facet never shows. In Cut mode a cell whose four corners differ by more than <see cref="DepthMeshSettings.EdgeCut"/> loses both triangles (its Indices list leaves it out).
    /// </summary>
    public static DepthMeshGrid Build(ReadOnlySpan<byte> depth, int w, int h, double layerWorldH, DepthMeshSettings s, int cols, int rows)
    {
        int vw = cols + 1, vh = rows + 1;
        var d = new float[vw * vh];
        // taps per axis: about the source pixels one cell covers (1..4), so a dense depth map is averaged, not point sampled
        int tx = Math.Clamp((int)Math.Round(w / (double)cols / 2.0), 1, 4), ty = Math.Clamp((int)Math.Round(h / (double)rows / 2.0), 1, 4);
        for (int y = 0; y < vh; y++)
        {
            for (int x = 0; x < vw; x++)
            {
                double acc = 0;
                for (int j = 0; j < ty; j++)
                {
                    for (int i = 0; i < tx; i++)
                    {
                        double ou = tx == 1 ? 0.0 : ((i + 0.5) / tx - 0.5) / cols;
                        double ov = ty == 1 ? 0.0 : ((j + 0.5) / ty - 0.5) / rows;
                        acc += Sample(depth, w, h, (double)x / cols + ou, (double)y / rows + ov);
                    }
                }
                d[y * vw + x] = (float)(acc / (tx * ty));
            }
        }
        return FromDepth(d, layerWorldH, s, cols, rows);
    }

    /// <summary>The same from per vertex depth already sampled (0..1, 1 nearest): z mapping and the edge cut. Split out so the temporal average (several frames) can feed it.</summary>
    public static DepthMeshGrid FromDepth(float[] d, double layerWorldH, DepthMeshSettings s, int cols, int rows)
    {
        int vw = cols + 1, vh = rows + 1;
        var z = new float[vw * vh];
        double k = s.Strength * layerWorldH;
        for (int i = 0; i < z.Length; i++)
            z[i] = (float)(k * (d[i] - s.Focus));

        uint[] idx = [];
        if (s.Cut && s.EdgeCut > 0.0)
        {
            double limit = Math.Max(0.002, s.EdgeCut);
            var list = new List<uint>(cols * rows * 6);
            for (int y = 0; y < rows; y++)
            {
                for (int x = 0; x < cols; x++)
                {
                    int a = y * vw + x, b = a + 1, c = a + vw, e = c + 1;
                    float lo = Math.Min(Math.Min(d[a], d[b]), Math.Min(d[c], d[e]));
                    float hi = Math.Max(Math.Max(d[a], d[b]), Math.Max(d[c], d[e]));
                    if (hi - lo > limit)
                        continue; // a stretched cell over a depth jump: dropped
                    if (((x + y) & 1) == 0)
                        list.AddRange([(uint)a, (uint)b, (uint)e, (uint)a, (uint)e, (uint)c]);
                    else
                        list.AddRange([(uint)a, (uint)b, (uint)c, (uint)b, (uint)e, (uint)c]);
                }
            }
            idx = [.. list];
            if (idx.Length == 0)
                idx = [0, 0, 0]; // a degenerate triangle: "every triangle was cut" must not read as "no list = all cells"
        }
        return new DepthMeshGrid(cols, rows, z, idx);
    }

    /// <summary>A flat grid (every z = 0): what a clip without depth looks like (identical to the normal 3D clip).</summary>
    public static DepthMeshGrid Flat(int cols, int rows) => new(cols, rows, new float[(cols + 1) * (rows + 1)], []);
}
