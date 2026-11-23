namespace SparkyEdit.RotoPanel;

using System;
using System.Collections.Generic;

/// <summary>
/// The behaviour of the built-in frame to frame tracker, as the sliders of the Rotoscoping panel set it ("tracking behavior"). They apply to the NEXT Track;
/// <see cref="RotoFlow.Active"/> holds the ones a run uses. The SAM GPU sidecar (see <see cref="SamMtClient"/>) has its own model and ignores the first four.
/// </summary>
/// <param name="EdgeWidth">Half width of the band around the old edge that is searched again, as a fraction of the picture width. Wider follows fast motion, narrower keeps a tight edge.</param>
/// <param name="Adapt">Weight of this frame's own colours against the colours of the key frame. Higher follows changing light and turning objects, lower stays true to the key frame.</param>
/// <param name="ShapeTrust">How strongly the shape of the previous frame is trusted. Higher keeps the outline stable, lower lets the colours decide.</param>
/// <param name="Smoothness">Smoothness of the motion that is worked out between two frames. Higher gives a calmer flow, lower follows small local movement.</param>
/// <param name="MaxLost">Frames in a row where the object may be lost (the outline stays where it was) before tracking in that direction ends.</param>
public sealed record RotoTuning(float EdgeWidth, float Adapt, float ShapeTrust, float Smoothness, int MaxLost)
{
    public const float DefaultEdgeWidth = 0.016f, DefaultAdapt = 0.2f, DefaultShapeTrust = 2f, DefaultSmoothness = 6f;
    public const int DefaultMaxLost = 5;

    public static RotoTuning Default { get; } = new(DefaultEdgeWidth, DefaultAdapt, DefaultShapeTrust, DefaultSmoothness, DefaultMaxLost);
}

/// <summary>
/// Frame to frame propagation (port of the tested C++ prototype roto_prop.h): pyramidal Horn-Schunck optical flow
/// (next -> prev), the previous mask is warped onto the new frame, and only a narrow band around the warped edge is
/// re-solved with a graph cut using this frame's colours plus the key-frame colour models.
/// </summary>
internal static class RotoFlow
{
    // tuned on the synthetic benchmarks (see HANDOFF.md): slow motion IoU ~0.79, harsh motion ~0.84, ~200 ms per 512x288 frame in C++
    /// <summary>The behaviour the next propagation steps use (set by a run before it starts; see <see cref="RotoTuning"/>).</summary>
    public static volatile RotoTuning Active = RotoTuning.Default;

    private const float HardMultiplier = 3f;     // hard foreground only deeper than HardMultiplier * band inside the warped mask
    private const int FlowLevels = 5;
    private const int FlowWarps = 2;
    private const int FlowIterations = 20;

    private sealed class Img
    {
        public int W, H;
        public float[] A = [];
    }

    private static Img Gray(FrameRgb f)
    {
        var g = new Img { W = f.Width, H = f.Height, A = new float[f.Width * f.Height] };
        byte[] rgb = f.Rgb;
        for (int i = 0; i < g.A.Length; i++)
            g.A[i] = 0.299f * rgb[i * 3] + 0.587f * rgb[i * 3 + 1] + 0.114f * rgb[i * 3 + 2];
        return g;
    }

    private static Img Down2(Img s)
    {
        int w = s.W, h = s.H;
        var t = new float[w * h];
        var o = new float[w * h];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int xm = Math.Max(x - 1, 0), xp = Math.Min(x + 1, w - 1);
                t[y * w + x] = 0.25f * s.A[y * w + xm] + 0.5f * s.A[y * w + x] + 0.25f * s.A[y * w + xp];
            }
        }
        for (int y = 0; y < h; y++)
        {
            int ym = Math.Max(y - 1, 0), yp = Math.Min(y + 1, h - 1);
            for (int x = 0; x < w; x++)
                o[y * w + x] = 0.25f * t[ym * w + x] + 0.5f * t[y * w + x] + 0.25f * t[yp * w + x];
        }
        var d = new Img { W = Math.Max(1, w / 2), H = Math.Max(1, h / 2) };
        d.A = new float[d.W * d.H];
        for (int y = 0; y < d.H; y++)
            for (int x = 0; x < d.W; x++)
                d.A[y * d.W + x] = o[Math.Min(y * 2, h - 1) * w + Math.Min(x * 2, w - 1)];
        return d;
    }

    private static float Bil(Img s, float x, float y)
    {
        x = Math.Clamp(x, 0f, s.W - 1.001f);
        y = Math.Clamp(y, 0f, s.H - 1.001f);
        int x0 = (int)x, y0 = (int)y;
        float fx = x - x0, fy = y - y0;
        int p = y0 * s.W + x0;
        float[] a = s.A;
        return (1 - fy) * ((1 - fx) * a[p] + fx * a[p + 1]) + fy * ((1 - fx) * a[p + s.W] + fx * a[p + s.W + 1]);
    }

    /// <summary>Median of 25 values (Hoare quickselect).</summary>
    private static float Median25(Span<float> a)
    {
        int lo = 0, hi = 24;
        const int k = 12;
        while (lo < hi)
        {
            float pivot = a[(lo + hi) >> 1];
            int i = lo, j = hi;
            while (i <= j)
            {
                while (a[i] < pivot) i++;
                while (a[j] > pivot) j--;
                if (i <= j)
                {
                    (a[i], a[j]) = (a[j], a[i]);
                    i++;
                    j--;
                }
            }
            if (k <= j) hi = j;
            else if (k >= i) lo = i;
            else break;
        }
        return a[k];
    }

    private static float[] Median5(float[] a, int w, int h)
    {
        var o = new float[a.Length];
        Span<float> t = stackalloc float[25];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int k = 0;
                for (int dy = -2; dy <= 2; dy++)
                {
                    int yy = Math.Clamp(y + dy, 0, h - 1) * w;
                    for (int dx = -2; dx <= 2; dx++)
                        t[k++] = a[yy + Math.Clamp(x + dx, 0, w - 1)];
                }
                o[y * w + x] = Median25(t);
            }
        }
        return o;
    }

    /// <summary>Flow field (u, v): for pixel p in <paramref name="next"/> the matching position in <paramref name="prev"/> is p + (u, v).</summary>
    private static void Flow(Img prev, Img next, out float[] flowU, out float[] flowV)
    {
        var pyrP = new List<Img> { prev };
        var pyrN = new List<Img> { next };
        for (int l = 1; l < FlowLevels; l++)
        {
            if (pyrP[^1].W < 24 || pyrP[^1].H < 24) break;
            pyrP.Add(Down2(pyrP[^1]));
            pyrN.Add(Down2(pyrN[^1]));
        }

        int levels = pyrP.Count;
        float[] u = [], v = [];
        int cw = 0, ch = 0;
        for (int l = levels - 1; l >= 0; l--)
        {
            Img P = pyrP[l], N = pyrN[l];
            int w = P.W, h = P.H;
            var nu = new float[w * h];
            var nv = new float[w * h];
            if (u.Length > 0)
            {
                float sxs = (float)w / cw, sys = (float)h / ch;
                for (int y = 0; y < h; y++)
                {
                    for (int x = 0; x < w; x++)
                    {
                        float sx = (x + 0.5f) * cw / w - 0.5f, sy = (y + 0.5f) * ch / h - 0.5f;
                        int x0 = Math.Clamp((int)MathF.Floor(sx), 0, cw - 1), y0 = Math.Clamp((int)MathF.Floor(sy), 0, ch - 1);
                        int x1 = Math.Min(x0 + 1, cw - 1), y1 = Math.Min(y0 + 1, ch - 1);
                        float fx = Math.Clamp(sx - x0, 0f, 1f), fy = Math.Clamp(sy - y0, 0f, 1f);
                        float w00 = (1 - fx) * (1 - fy), w10 = fx * (1 - fy), w01 = (1 - fx) * fy, w11 = fx * fy;
                        nu[y * w + x] = (w00 * u[y0 * cw + x0] + w10 * u[y0 * cw + x1] + w01 * u[y1 * cw + x0] + w11 * u[y1 * cw + x1]) * sxs;
                        nv[y * w + x] = (w00 * v[y0 * cw + x0] + w10 * v[y0 * cw + x1] + w01 * v[y1 * cw + x0] + w11 * v[y1 * cw + x1]) * sys;
                    }
                }
            }
            u = nu;
            v = nv;
            cw = w;
            ch = h;

            int size = w * h;
            var ix = new float[size];
            var iy = new float[size];
            var it = new float[size];
            var du = new float[size];
            var dv = new float[size];
            var ub = new float[size];
            var vb = new float[size];
            float flowAlpha = Active.Smoothness;
            float a2 = flowAlpha * flowAlpha;
            for (int wp = 0; wp < FlowWarps; wp++)
            {
                for (int y = 0; y < h; y++)
                {
                    for (int x = 0; x < w; x++)
                    {
                        int i = y * w + x;
                        float px = x + u[i], py = y + v[i];
                        float gx = 0.5f * (Bil(P, px + 1, py) - Bil(P, px - 1, py));
                        float gy = 0.5f * (Bil(P, px, py + 1) - Bil(P, px, py - 1));
                        float gx2 = 0.5f * (N.A[y * w + Math.Min(x + 1, w - 1)] - N.A[y * w + Math.Max(x - 1, 0)]);
                        float gy2 = 0.5f * (N.A[Math.Min(y + 1, h - 1) * w + x] - N.A[Math.Max(y - 1, 0) * w + x]);
                        ix[i] = 0.5f * (gx + gx2);
                        iy[i] = 0.5f * (gy + gy2);
                        it[i] = Bil(P, px, py) - N.A[i];
                        du[i] = 0f;
                        dv[i] = 0f;
                    }
                }
                for (int iter = 0; iter < FlowIterations; iter++)
                {
                    for (int y = 0; y < h; y++)
                    {
                        int ym = Math.Max(y - 1, 0), yp = Math.Min(y + 1, h - 1);
                        for (int x = 0; x < w; x++)
                        {
                            int i = y * w + x;
                            int xm = Math.Max(x - 1, 0), xp = Math.Min(x + 1, w - 1);
                            float um = 0.25f * (du[y * w + xm] + du[y * w + xp] + du[ym * w + x] + du[yp * w + x]);
                            float vm = 0.25f * (dv[y * w + xm] + dv[y * w + xp] + dv[ym * w + x] + dv[yp * w + x]);
                            float t = (ix[i] * um + iy[i] * vm + it[i]) / (a2 + ix[i] * ix[i] + iy[i] * iy[i]);
                            ub[i] = um - ix[i] * t;
                            vb[i] = vm - iy[i] * t;
                        }
                    }
                    (du, ub) = (ub, du);
                    (dv, vb) = (vb, dv);
                }
                // clamping the per-warp step and median filtering keeps the flow from diverging on textureless areas
                for (int i = 0; i < size; i++)
                {
                    u[i] += Math.Clamp(du[i], -1.5f, 1.5f);
                    v[i] += Math.Clamp(dv[i], -1.5f, 1.5f);
                }
                if (wp == FlowWarps - 1)
                {
                    u = Median5(u, w, h);
                    v = Median5(v, w, h);
                }
            }
        }
        flowU = u;
        flowV = v;
    }

    /// <summary>Signed distance to the mask edge in pixels: &gt; 0 inside, &lt; 0 outside.</summary>
    private static float[] SignedDist(byte[] m, int w, int h)
    {
        int n = w * h;
        var inside = new byte[n];
        var outside = new byte[n];
        for (int i = 0; i < n; i++)
        {
            inside[i] = m[i];
            outside[i] = m[i] != 0 ? (byte)0 : (byte)1;
        }
        float[] dIn = RotoSegmenter.Distance(outside, w, h);    // distance to the nearest background pixel
        float[] dOut = RotoSegmenter.Distance(inside, w, h);    // distance to the nearest mask pixel
        var sd = new float[n];
        for (int i = 0; i < n; i++) sd[i] = m[i] != 0 ? dIn[i] - 0.5f : -(dOut[i] - 0.5f);
        return sd;
    }

    /// <summary>
    /// Propagates <paramref name="prevMask"/> (alpha, &gt; 0.5 = inside) from <paramref name="prev"/> to <paramref name="next"/>.
    /// <paramref name="fgKey"/>/<paramref name="bgKey"/> are the key-frame colour models; they are handed back unchanged so
    /// they do not drift while propagating. Returns null when the mask is lost.
    /// </summary>
    public static RotoSegmenter.Output? PropagateStep(FrameRgb prev, float[] prevMask, FrameRgb next, float[]? fgKey, float[]? bgKey, int maxPoints)
    {
        int w = prev.Width, h = prev.Height, n = w * h;
        if (next.Width != w || next.Height != h || prevMask.Length != n) return null;

        Flow(Gray(prev), Gray(next), out float[] flowU, out float[] flowV);

        // backward warp of the previous mask
        var wm = new byte[n];
        long cnt = 0;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = y * w + x;
                float px = Math.Clamp(x + flowU[i], 0f, w - 1f), py = Math.Clamp(y + flowV[i], 0f, h - 1f);
                int xi = Math.Min((int)MathF.Floor(px + 0.5f), w - 1), yi = Math.Min((int)MathF.Floor(py + 0.5f), h - 1);
                byte b = prevMask[yi * w + xi] > 0.5f ? (byte)1 : (byte)0;
                wm[i] = b;
                cnt += b;
            }
        }
        if (cnt < 20) return null;

        float[] sd = SignedDist(wm, w, h);
        RotoTuning tune = Active;
        float band = Math.Max(4f, tune.EdgeWidth * w);
        var lab = new sbyte[n];
        for (int i = 0; i < n; i++)
            lab[i] = sd[i] > band * HardMultiplier ? (sbyte)1 : (sd[i] < -band ? (sbyte)-1 : (sbyte)0);

        // local colour models from the warped mask, away from the uncertain band
        var fgL = new float[RotoSegmenter.HistSize];
        var bgL = new float[RotoSegmenter.HistSize];
        for (int i = 0; i < n; i++)
        {
            if (sd[i] > band * 0.5f && sd[i] < band * 4f) RotoSegmenter.AddHist(fgL, next, i, 1f);
            else if (sd[i] < -band * 0.5f && sd[i] > -band * 4f) RotoSegmenter.AddHist(bgL, next, i, 1f);
        }
        float[] pfL = RotoSegmenter.SmoothNormalize(fgL);
        float[] pbL = RotoSegmenter.SmoothNormalize(bgL);
        bool haveKey = fgKey != null && bgKey != null && fgKey.Length == RotoSegmenter.HistSize && bgKey.Length == RotoSegmenter.HistSize;
        float[] pfK = [], pbK = [];
        if (haveKey)
        {
            pfK = RotoSegmenter.SmoothNormalize(fgKey!);
            pbK = RotoSegmenter.SmoothNormalize(bgKey!);
        }

        var un = new float[n];
        for (int i = 0; i < n; i++)
        {
            if (lab[i] != 0) continue;
            int bin = RotoSegmenter.Bin(next.Rgb, i);
            float v = tune.Adapt * RotoSegmenter.Llr(pfL, pbL, bin);
            if (haveKey) v += (1f - tune.Adapt) * RotoSegmenter.Llr(pfK, pbK, bin);
            v += tune.ShapeTrust * Math.Clamp(sd[i] / band, -1f, 1f);
            un[i] = v;
        }

        byte[] cut = RotoSegmenter.CutUnknown(next, lab, un, RotoSegmenter.Gamma);
        var core = new byte[n];
        for (int i = 0; i < n; i++) core[i] = sd[i] > band ? (byte)1 : (byte)0;
        System.Numerics.Vector2[]? uv = RotoSegmenter.MaskToContour(cut, core, w, h, maxPoints);
        if (uv == null) return null;

        float[] fgOut, bgOut;
        if (haveKey)
        {
            fgOut = fgKey!;
            bgOut = bgKey!;
        }
        else
        {
            RotoSegmenter.MaskModels(next, cut, out fgOut, out bgOut);
        }
        return new RotoSegmenter.Output { Contour = uv, Mask = cut, FgHist = fgOut, BgHist = bgOut };
    }

}
