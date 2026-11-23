namespace SparkyEdit.RotoPanel;

using System;
using System.Collections.Generic;
using System.Numerics;

/// <summary>
/// Smart Brush segmentation core (port of the tested C++ prototype roto_new.h).
/// Strokes become hard seeds (55% of the radius) plus a soft ring; everything farther than a limited distance from the
/// foreground strokes is hard background, so the result can never leak across the picture. Inside that region a
/// Boykov-Kolmogorov graph cut combines 32^3 colour histograms, a distance prior and a contrast sensitive 8-neighbour smoothness term.
/// The mask is cleaned (largest foreground component, speckle holes filled, real holes kept) and traced into a smooth closed contour of at most
/// <c>maxPoints</c> vertices (UV 0..1, y down).
/// </summary>
internal static class RotoSegmenter
{
    public const int HistBins = 32;
    public const int HistSize = HistBins * HistBins * HistBins;

    /// <summary>Smoothness weight of the contrast sensitive pairwise term.</summary>
    public const float Gamma = 30f;

    /// <summary>Strength of the distance-to-stroke prior.</summary>
    public const float PriorWeight = 1f;

    private const int GraphCutIterations = 1;

    public sealed class Output
    {
        public required Vector2[] Contour { get; init; }
        public required byte[] Mask { get; init; }
        public required float[] FgHist { get; init; }
        public required float[] BgHist { get; init; }
    }

    // ------------------------------------------------------------------ colour models

    public static int Bin(byte[] rgb, int pixel)
    {
        int o = pixel * 3;
        return ((rgb[o] >> 3) << 10) | ((rgb[o + 1] >> 3) << 5) | (rgb[o + 2] >> 3);
    }

    public static void AddHist(float[] hist, FrameRgb fr, int pixel, float weight) => hist[Bin(fr.Rgb, pixel)] += weight;

    /// <summary>Separable [1 2 1] smoothing (two passes per axis) and normalisation of a 32^3 histogram.</summary>
    public static float[] SmoothNormalize(float[] raw)
    {
        float[] a = (float[])raw.Clone();
        float[] b = new float[HistSize];
        for (int pass = 0; pass < 2; pass++)
        {
            for (int axis = 0; axis < 3; axis++)
            {
                int stride = axis == 0 ? 1024 : (axis == 1 ? 32 : 1);
                for (int i = 0; i < HistSize; i++)
                {
                    int c = axis == 0 ? (i >> 10) : (axis == 1 ? ((i >> 5) & 31) : (i & 31));
                    float v = 2f * a[i];
                    float wsum = 2f;
                    if (c > 0) { v += a[i - stride]; wsum += 1f; }
                    if (c < HistBins - 1) { v += a[i + stride]; wsum += 1f; }
                    b[i] = v / wsum;
                }
                (a, b) = (b, a);
            }
        }
        double tot = 0;
        for (int i = 0; i < HistSize; i++) tot += a[i];
        float inv = tot > 1e-9 ? (float)(1.0 / tot) : 0f;
        for (int i = 0; i < HistSize; i++) a[i] *= inv;
        return a;
    }

    public static float Llr(float[] pf, float[] pb, int bin)
    {
        const float EpsP = 2e-5f;
        float v = MathF.Log((pf[bin] + EpsP) / (pb[bin] + EpsP));
        return Math.Clamp(v, -5f, 5f);
    }

    // ------------------------------------------------------------------ distance transform (two pass chamfer)

    /// <summary>Distance in pixels to the nearest pixel where <paramref name="seed"/> is non-zero (1e9 if there is none).</summary>
    public static float[] Distance(byte[] seed, int w, int h)
    {
        const float Big = 1e9f, D2 = 1.41421356f;
        var d = new float[w * h];
        for (int i = 0; i < d.Length; i++) d[i] = seed[i] != 0 ? 0f : Big;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = y * w + x;
                float v = d[i];
                if (x > 0) v = Math.Min(v, d[i - 1] + 1f);
                if (y > 0)
                {
                    v = Math.Min(v, d[i - w] + 1f);
                    if (x > 0) v = Math.Min(v, d[i - w - 1] + D2);
                    if (x + 1 < w) v = Math.Min(v, d[i - w + 1] + D2);
                }
                d[i] = v;
            }
        }
        for (int y = h - 1; y >= 0; y--)
        {
            for (int x = w - 1; x >= 0; x--)
            {
                int i = y * w + x;
                float v = d[i];
                if (x + 1 < w) v = Math.Min(v, d[i + 1] + 1f);
                if (y + 1 < h)
                {
                    v = Math.Min(v, d[i + w] + 1f);
                    if (x + 1 < w) v = Math.Min(v, d[i + w + 1] + D2);
                    if (x > 0) v = Math.Min(v, d[i + w - 1] + D2);
                }
                d[i] = v;
            }
        }
        return d;
    }

    // ------------------------------------------------------------------ graph cut

    /// <summary>
    /// Min-cut labelling. <paramref name="lab"/>: 1 = hard foreground, -1 = hard background, 0 = unknown (a graph node).
    /// <paramref name="llrUnary"/>: log likelihood ratio per pixel (&gt; 0 favours foreground). Returns 1/0 per pixel.
    /// </summary>
    public static byte[] CutUnknown(FrameRgb fr, sbyte[] lab, float[] llrUnary, float gamma)
    {
        int w = fr.Width, h = fr.Height, n = w * h;
        byte[] rgb = fr.Rgb;
        var idx = new int[n];
        int nn = 0;
        for (int i = 0; i < n; i++) idx[i] = lab[i] == 0 ? nn++ : -1;
        var output = new byte[n];
        for (int i = 0; i < n; i++) output[i] = lab[i] > 0 ? (byte)1 : (byte)0;
        if (nn == 0) return output;

        // neighbour offsets: right, down, down-right, down-left (each pair visited once)
        int[] ox = [1, 0, 1, -1];
        int[] oy = [0, 1, 1, 1];

        // beta from the mean squared colour difference of neighbouring pairs touching a node
        double sum = 0;
        long cnt = 0;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = y * w + x;
                if (lab[i] != 0) continue;
                for (int k = 0; k < 4; k++)
                {
                    int nx = x + ox[k], ny = y + oy[k];
                    if (nx < 0 || nx >= w || ny >= h) continue;
                    int j = ny * w + nx;
                    int dr = rgb[i * 3] - rgb[j * 3], dg = rgb[i * 3 + 1] - rgb[j * 3 + 1], db = rgb[i * 3 + 2] - rgb[j * 3 + 2];
                    sum += dr * dr + dg * dg + db * db;
                    cnt++;
                }
            }
        }
        double meanD = cnt > 0 ? Math.Max(30.0, sum / cnt) : 100.0;
        float beta = (float)(1.0 / (2.0 * meanD));

        var mf = new RotoMaxFlow();
        mf.Init(nn, nn * 8 + 16);
        for (int i = 0; i < n; i++)
        {
            if (idx[i] < 0) continue;
            float v = llrUnary[i];
            mf.AddTerminal(idx[i], v > 0 ? v : 0f, v < 0 ? -v : 0f);
        }

        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = y * w + x;
                for (int k = 0; k < 4; k++)
                {
                    int nx = x + ox[k], ny = y + oy[k];
                    if (nx < 0 || nx >= w || ny >= h) continue;
                    int j = ny * w + nx;
                    if (lab[i] != 0 && lab[j] != 0) continue;
                    int dr = rgb[i * 3] - rgb[j * 3], dg = rgb[i * 3 + 1] - rgb[j * 3 + 1], db = rgb[i * 3 + 2] - rgb[j * 3 + 2];
                    float dd = k >= 2 ? 1.41421356f : 1f;
                    float wgt = gamma / dd * (0.04f + 0.96f * MathF.Exp(-beta * (dr * dr + dg * dg + db * db)));
                    if (lab[i] == 0 && lab[j] == 0) mf.AddEdge(idx[i], idx[j], wgt, wgt);
                    else if (lab[i] == 0) { if (lab[j] > 0) mf.AddTerminal(idx[i], wgt, 0f); else mf.AddTerminal(idx[i], 0f, wgt); }
                    else { if (lab[i] > 0) mf.AddTerminal(idx[j], wgt, 0f); else mf.AddTerminal(idx[j], 0f, wgt); }
                }
            }
        }

        mf.Solve();
        for (int i = 0; i < n; i++)
            if (idx[i] >= 0) output[i] = mf.InSource(idx[i]) ? (byte)1 : (byte)0;
        return output;
    }

    // ------------------------------------------------------------------ mask clean up

    /// <summary>Keeps only the 4-connected components of <paramref name="m"/> that touch <paramref name="core"/>.</summary>
    public static void KeepConnected(byte[] m, byte[] core, int w, int h)
    {
        int n = w * h;
        var vis = new byte[n];
        var q = new int[n];
        int qn = 0;
        for (int i = 0; i < n; i++)
            if (m[i] != 0 && core[i] != 0 && vis[i] == 0) { vis[i] = 1; q[qn++] = i; }
        FloodFill(m, vis, q, qn, w, h);
        Array.Copy(vis, m, n);
    }

    /// <summary>Keeps only the largest 4-connected component of <paramref name="m"/>.</summary>
    public static void KeepLargest(byte[] m, int w, int h)
    {
        int n = w * h;
        var comp = new int[n];
        var q = new int[n];
        int best = 0, bestSize = 0, id = 0;
        for (int s = 0; s < n; s++)
        {
            if (m[s] == 0 || comp[s] != 0) continue;
            id++;
            int head = 0, tail = 0;
            q[tail++] = s;
            comp[s] = id;
            while (head < tail)
            {
                int c = q[head++], x = c % w, y = c / w;
                if (x > 0 && m[c - 1] != 0 && comp[c - 1] == 0) { comp[c - 1] = id; q[tail++] = c - 1; }
                if (x + 1 < w && m[c + 1] != 0 && comp[c + 1] == 0) { comp[c + 1] = id; q[tail++] = c + 1; }
                if (y > 0 && m[c - w] != 0 && comp[c - w] == 0) { comp[c - w] = id; q[tail++] = c - w; }
                if (y + 1 < h && m[c + w] != 0 && comp[c + w] == 0) { comp[c + w] = id; q[tail++] = c + w; }
            }
            if (tail > bestSize) { bestSize = tail; best = id; }
        }
        for (int i = 0; i < n; i++) m[i] = comp[i] == best && best != 0 ? (byte)1 : (byte)0;
    }

    private static void FloodFill(byte[] m, byte[] vis, int[] q, int qn, int w, int h)
    {
        for (int head = 0; head < qn; head++)
        {
            int c = q[head], x = c % w, y = c / w;
            if (x > 0 && m[c - 1] != 0 && vis[c - 1] == 0) { vis[c - 1] = 1; q[qn++] = c - 1; }
            if (x + 1 < w && m[c + 1] != 0 && vis[c + 1] == 0) { vis[c + 1] = 1; q[qn++] = c + 1; }
            if (y > 0 && m[c - w] != 0 && vis[c - w] == 0) { vis[c - w] = 1; q[qn++] = c - w; }
            if (y + 1 < h && m[c + w] != 0 && vis[c + w] == 0) { vis[c + w] = 1; q[qn++] = c + w; }
        }
    }

    /// <summary>Fills holes: background pixels that are not 4-connected to the picture border become foreground.</summary>
    public static void FillHoles(byte[] m, int w, int h)
    {
        int n = w * h;
        var vis = new byte[n];
        var q = new int[n];
        int qn = 0;
        void Seed(int i)
        {
            if (m[i] == 0 && vis[i] == 0) { vis[i] = 1; q[qn++] = i; }
        }
        for (int x = 0; x < w; x++) { Seed(x); Seed((h - 1) * w + x); }
        for (int y = 0; y < h; y++) { Seed(y * w); Seed(y * w + w - 1); }
        for (int head = 0; head < qn; head++)
        {
            int c = q[head], x = c % w, y = c / w;
            if (x > 0) Seed(c - 1);
            if (x + 1 < w) Seed(c + 1);
            if (y > 0) Seed(c - w);
            if (y + 1 < h) Seed(c + w);
        }
        for (int i = 0; i < n; i++)
            if (m[i] == 0 && vis[i] == 0) m[i] = 1;
    }

    /// <summary>
    /// Fills the holes of <paramref name="m"/> (background not 4-connected to the picture border) except the <paramref name="maxKeep"/> largest ones that cover at least
    /// <paramref name="minArea"/> pixels. Those stay open: a gap between an arm and the body is a real hole of the cutout. Returns the number of holes left open.
    /// </summary>
    public static int FillSmallHoles(byte[] m, int w, int h, int minArea, int maxKeep)
    {
        int n = w * h;
        var vis = new byte[n];
        var q = new int[n];
        int qn = 0;
        void Seed(int i)
        {
            if (m[i] == 0 && vis[i] == 0) { vis[i] = 1; q[qn++] = i; }
        }
        for (int x = 0; x < w; x++) { Seed(x); Seed((h - 1) * w + x); }
        for (int y = 0; y < h; y++) { Seed(y * w); Seed(y * w + w - 1); }
        for (int head = 0; head < qn; head++)
        {
            int c = q[head], x = c % w, y = c / w;
            if (x > 0) Seed(c - 1);
            if (x + 1 < w) Seed(c + 1);
            if (y > 0) Seed(c - w);
            if (y + 1 < h) Seed(c + w);
        }

        // every enclosed background component: first pixel, size
        var holes = new List<(int Start, int Size)>();
        var comp = new int[n];
        for (int s0 = 0; s0 < n; s0++)
        {
            if (m[s0] != 0 || vis[s0] != 0 || comp[s0] != 0) continue;
            int id = holes.Count + 1;
            int head = 0, tail = 0;
            q[tail++] = s0;
            comp[s0] = id;
            while (head < tail)
            {
                int c = q[head++], x = c % w, y = c / w;
                if (x > 0 && m[c - 1] == 0 && vis[c - 1] == 0 && comp[c - 1] == 0) { comp[c - 1] = id; q[tail++] = c - 1; }
                if (x + 1 < w && m[c + 1] == 0 && vis[c + 1] == 0 && comp[c + 1] == 0) { comp[c + 1] = id; q[tail++] = c + 1; }
                if (y > 0 && m[c - w] == 0 && vis[c - w] == 0 && comp[c - w] == 0) { comp[c - w] = id; q[tail++] = c - w; }
                if (y + 1 < h && m[c + w] == 0 && vis[c + w] == 0 && comp[c + w] == 0) { comp[c + w] = id; q[tail++] = c + w; }
            }
            holes.Add((s0, tail));
        }
        if (holes.Count == 0) return 0;

        var order = new List<int>();
        for (int i = 0; i < holes.Count; i++) order.Add(i);
        order.Sort((a, b) => holes[b].Size.CompareTo(holes[a].Size));
        var keep = new bool[holes.Count + 1];
        int kept = 0;
        foreach (int i in order)
        {
            if (kept >= maxKeep || holes[i].Size < minArea) break;
            keep[i + 1] = true;
            kept++;
        }
        for (int i = 0; i < n; i++)
            if (comp[i] != 0 && !keep[comp[i]]) m[i] = 1;
        return kept;
    }

    // ------------------------------------------------------------------ contour: crack following, smoothing, simplification

    private static float PtSeg(Vector2 p, Vector2 a, Vector2 b)
    {
        float abx = b.X - a.X, aby = b.Y - a.Y, l2 = abx * abx + aby * aby;
        if (l2 < 1e-12f) return MathF.Sqrt((p.X - a.X) * (p.X - a.X) + (p.Y - a.Y) * (p.Y - a.Y));
        float t = Math.Clamp(((p.X - a.X) * abx + (p.Y - a.Y) * aby) / l2, 0f, 1f);
        float dx = p.X - (a.X + t * abx), dy = p.Y - (a.Y + t * aby);
        return MathF.Sqrt(dx * dx + dy * dy);
    }

    private static void DpMark(List<Vector2> pts, int first, int last, float eps, bool[] keep)
    {
        // iterative Douglas-Peucker (explicit stack, so long contours cannot overflow the call stack)
        var stack = new Stack<(int First, int Last)>();
        stack.Push((first, last));
        while (stack.Count > 0)
        {
            (int f, int l) = stack.Pop();
            if (l <= f + 1) continue;
            float md = -1f;
            int idx = -1;
            for (int i = f + 1; i < l; i++)
            {
                float d = PtSeg(pts[i], pts[f], pts[l]);
                if (d > md) { md = d; idx = i; }
            }
            if (md > eps)
            {
                keep[idx] = true;
                stack.Push((f, idx));
                stack.Push((idx, l));
            }
        }
    }

    /// <summary>Closed polyline simplification: split at the point farthest from point 0, then Douglas-Peucker on both halves.</summary>
    private static List<Vector2> SimplifyClosed(List<Vector2> pts, float eps)
    {
        int n = pts.Count;
        if (n <= 4) return new List<Vector2>(pts);
        int far = 0;
        float fd = -1f;
        for (int i = 1; i < n; i++)
        {
            float dx = pts[i].X - pts[0].X, dy = pts[i].Y - pts[0].Y;
            float d = dx * dx + dy * dy;
            if (d > fd) { fd = d; far = i; }
        }
        var ext = new List<Vector2>(pts) { pts[0] };
        var keep = new bool[n + 1];
        keep[0] = keep[far] = keep[n] = true;
        DpMark(ext, 0, far, eps, keep);
        DpMark(ext, far, n, eps, keep);
        var r = new List<Vector2>();
        for (int i = 0; i < n; i++)
            if (keep[i]) r.Add(pts[i]);
        return r;
    }

    private static List<Vector2> FitPoints(List<Vector2> dense, int maxPoints)
    {
        float lo = 0.02f, hi = 40f;
        List<Vector2> fine = SimplifyClosed(dense, lo);
        if (fine.Count <= maxPoints) return fine;
        List<Vector2> best = SimplifyClosed(dense, hi);
        for (int it = 0; it < 18; it++)
        {
            float mid = MathF.Sqrt(lo * hi);
            List<Vector2> s = SimplifyClosed(dense, mid);
            if (s.Count <= maxPoints) { best = s; hi = mid; }
            else lo = mid;
        }
        return best;
    }

    /// <summary>
    /// Every closed boundary loop of the mask (pixel-corner coordinates, one point per boundary crack) with its shoelace area. With the foreground on the right of travel
    /// (y down) an outer boundary has a positive area and the boundary of a hole a negative one.
    /// </summary>
    private static List<(double Area, List<Vector2> Loop)> TraceLoops(byte[] m, int w, int h)
    {
        int w1 = w + 1;
        int nv = w1 * (h + 1);
        var outMask = new byte[nv];
        var used = new bool[nv * 4];
        bool Fg(int x, int y) => x >= 0 && x < w && y >= 0 && y < h && m[y * w + x] != 0;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                if (m[y * w + x] == 0) continue;
                if (!Fg(x, y - 1)) outMask[y * w1 + x] |= 1;                // top: (x,y) -> right
                if (!Fg(x + 1, y)) outMask[y * w1 + x + 1] |= 2;            // right: (x+1,y) -> down
                if (!Fg(x, y + 1)) outMask[(y + 1) * w1 + x + 1] |= 4;      // bottom: (x+1,y+1) -> left
                if (!Fg(x - 1, y)) outMask[(y + 1) * w1 + x] |= 8;          // left: (x,y+1) -> up
            }
        }

        int[] dxs = [1, 0, -1, 0];
        int[] dys = [0, 1, 0, -1];
        var loops = new List<(double Area, List<Vector2> Loop)>();
        for (int v0 = 0; v0 < nv; v0++)
        {
            for (int d0 = 0; d0 < 4; d0++)
            {
                if ((outMask[v0] & (1 << d0)) == 0 || used[v0 * 4 + d0]) continue;
                var loop = new List<Vector2>();
                int v = v0, d = d0;
                double area = 0;
                bool closed = false;
                for (; ; )
                {
                    used[v * 4 + d] = true;
                    int vx = v % w1, vy = v / w1;
                    int nx = vx + dxs[d], ny = vy + dys[d];
                    loop.Add(new Vector2(vx + 0.5f * dxs[d], vy + 0.5f * dys[d]));   // midpoint of the crack
                    area += (double)vx * ny - (double)nx * vy;
                    int nv2 = ny * w1 + nx;
                    int nd = -1;
                    // right turn, straight, left turn
                    int o0 = (d + 1) & 3, o1 = d, o2 = (d + 3) & 3;
                    if ((outMask[nv2] & (1 << o0)) != 0) nd = o0;
                    else if ((outMask[nv2] & (1 << o1)) != 0) nd = o1;
                    else if ((outMask[nv2] & (1 << o2)) != 0) nd = o2;
                    v = nv2;
                    d = nd;
                    if (nd < 0) break;
                    if (v == v0 && d == d0) { closed = true; break; }
                }
                if (closed) loops.Add((area, loop));
            }
        }
        return loops;
    }

    /// <summary>Periodic gaussian smoothing of a closed polyline.</summary>
    private static List<Vector2> SmoothLoop(List<Vector2> p, float sigma)
    {
        int n = p.Count;
        if (n < 8) return p;
        int r = (int)MathF.Ceiling(sigma * 3f);
        var k = new float[2 * r + 1];
        float s = 0;
        for (int i = -r; i <= r; i++)
        {
            k[i + r] = MathF.Exp(-0.5f * i * i / (sigma * sigma));
            s += k[i + r];
        }
        for (int i = 0; i < k.Length; i++) k[i] /= s;
        var o = new List<Vector2>(n);
        for (int i = 0; i < n; i++)
        {
            float x = 0, y = 0;
            for (int j = -r; j <= r; j++)
            {
                Vector2 q = p[(((i + j) % n) + n) % n];
                x += k[j + r] * q.X;
                y += k[j + r] * q.Y;
            }
            o.Add(new Vector2(x, y));
        }
        return o;
    }

    /// <summary>Smallest area (pixels of the working grid) of a hole of the cutout that is kept open: smaller ones are speckle and get filled.</summary>
    private static int MinHoleArea(int w, int h) => Math.Max(24, (int)(0.0006 * w * h));

    /// <summary>Most holes a cutout keeps open (each costs a few of the contour's points).</summary>
    private const int MaxHoles = 3;

    /// <summary>
    /// Cleans a copy of <paramref name="m"/> (components touching <paramref name="core"/> only; speckle holes filled) and traces it into a closed UV contour of exactly
    /// <paramref name="maxPoints"/> points (outer boundary canonicalized from the top-most vertex). Returns null when nothing usable is left.
    /// A real hole (the gap between an arm and the body) is kept: it is joined to the outer boundary by a zero width bridge, see <see cref="RotoMask.HasBridges"/>
    /// (the outer boundary, the bridge out, the hole walked once, the bridge back), so the whole cutout is still ONE polygon of the same point count.
    /// </summary>
    public static Vector2[]? MaskToContour(byte[] m, byte[]? core, int w, int h, int maxPoints, float holeFraction = 0.0006f)
    {
        var work = (byte[])m.Clone();
        if (core != null) KeepConnected(work, core, w, h);
        else KeepLargest(work, w, h);
        bool holesAllowed = maxPoints >= 32;
        float smoothSigma = 0.75f * Math.Max(1f, w / 512f * 0.6f); // a finer grid is smoothed over more of its pixels, but less in the picture
        int minHole = Math.Max(24, (int)(holeFraction * w * h)); // fine edits keep much smaller gaps (between an arm and a hand, between fingers) open
        if (holesAllowed) FillSmallHoles(work, w, h, minHole, MaxHoles);
        else FillHoles(work, w, h);

        List<(double Area, List<Vector2> Loop)> loops = TraceLoops(work, w, h);
        List<Vector2>? outerLoop = null;
        double bestArea = 0;
        foreach ((double area, List<Vector2> loop) in loops)
        {
            if (area > bestArea) { bestArea = area; outerLoop = loop; }
        }
        if (outerLoop == null || outerLoop.Count < 8) return null;
        if (maxPoints < 3) return null;

        // holes: the other loops with a negative area, largest first
        var holeFits = new List<List<Vector2>>();
        if (holesAllowed)
        {
            var holeLoops = new List<(double Area, List<Vector2> Loop)>();
            foreach ((double area, List<Vector2> loop) in loops)
            {
                if (area < 0 && loop.Count >= 8) holeLoops.Add((-area, loop));
            }
            holeLoops.Sort((a, b) => b.Area.CompareTo(a.Area));
            if (holeLoops.Count > MaxHoles) holeLoops.RemoveRange(MaxHoles, holeLoops.Count - MaxHoles);

            // a hole costs its own points plus 4 (the bridge needs the attach points twice more)
            int holeShare = Math.Max(0, (maxPoints * 35) / 100);
            int perHole = holeLoops.Count == 0 ? 0 : Math.Clamp(holeShare / holeLoops.Count - 4, 5, 28);
            foreach (var holeLoop in holeLoops)
            {
                List<Vector2> holeFit = FitPoints(SmoothLoop(holeLoop.Loop, smoothSigma), perHole);
                if (holeFit.Count >= 3 && holeFit.Count <= perHole) holeFits.Add(holeFit);
            }
        }
        int holePoints = 0;
        foreach (List<Vector2> hf in holeFits) holePoints += hf.Count + 4;
        int outerBudget = maxPoints - holePoints;
        if (outerBudget < 12)
        {
            holeFits.Clear();
            outerBudget = maxPoints;
        }

        List<Vector2> fitOuter = FitPoints(SmoothLoop(outerLoop, smoothSigma), outerBudget);
        if (fitOuter.Count < 3) return null;

        int topIdx = 0;
        for (int i = 1; i < fitOuter.Count; i++)
        {
            if (fitOuter[i].Y < fitOuter[topIdx].Y || (fitOuter[i].Y == fitOuter[topIdx].Y && fitOuter[i].X < fitOuter[topIdx].X))
                topIdx = i;
        }
        if (topIdx > 0)
        {
            var rotated = new List<Vector2>(outerBudget);
            for (int i = 0; i < fitOuter.Count; i++)
                rotated.Add(fitOuter[(topIdx + i) % fitOuter.Count]);
            fitOuter = rotated;
        }

        // pad the outer boundary with midpoints of its longest edges until it has exactly the points left for it
        while (fitOuter.Count < outerBudget)
        {
            int bestEdge = 0;
            float bestLen2 = -1f;
            int n = fitOuter.Count;
            for (int i = 0; i < n; i++)
            {
                Vector2 a = fitOuter[i];
                Vector2 b = fitOuter[(i + 1) % n];
                float dx = b.X - a.X, dy = b.Y - a.Y;
                float len2 = (dx * dx) + (dy * dy);
                if (len2 > bestLen2)
                {
                    bestLen2 = len2;
                    bestEdge = i;
                }
            }
            Vector2 mid = (fitOuter[bestEdge] + fitOuter[(bestEdge + 1) % n]) * 0.5f;
            fitOuter.Insert(bestEdge + 1, mid);
        }

        // join every hole to the nearest outer vertex: outer vertex O, O again (marks the next edge as a bridge), the hole from its nearest vertex H0 round to H0 again, H0 once more, back to O
        var blocks = new Dictionary<int, List<Vector2>>();
        foreach (List<Vector2> hole in holeFits)
        {
            int bo = 0, bh = 0;
            float bd = float.MaxValue;
            for (int i = 0; i < fitOuter.Count; i++)
            {
                for (int j = 0; j < hole.Count; j++)
                {
                    float d = Vector2.DistanceSquared(fitOuter[i], hole[j]);
                    if (d < bd) { bd = d; bo = i; bh = j; }
                }
            }
            Vector2 o = fitOuter[bo];
            Vector2 h0 = hole[bh];
            if (!blocks.TryGetValue(bo, out List<Vector2>? block))
                blocks[bo] = block = [];
            block.Add(o);
            for (int j = 0; j < hole.Count; j++)
                block.Add(hole[(bh + j) % hole.Count]);
            block.Add(h0);
            block.Add(h0);
            block.Add(o);
        }

        var joined = new List<Vector2>(maxPoints);
        for (int i = 0; i < fitOuter.Count; i++)
        {
            joined.Add(fitOuter[i]);
            if (blocks.TryGetValue(i, out List<Vector2>? attached))
                joined.AddRange(attached);
        }

        var uv = new Vector2[joined.Count];
        for (int i = 0; i < uv.Length; i++) uv[i] = new Vector2(joined[i].X / w, joined[i].Y / h);
        return uv;
    }

    // ------------------------------------------------------------------ Smart Brush solve

    /// <summary>Segments the foreground painted by <paramref name="strokes"/>. Returns null without a foreground stroke.</summary>
    public static Output? SolveStrokes(FrameRgb fr, IReadOnlyList<BrushStroke> strokes, int maxPoints)
    {
        int w = fr.Width, h = fr.Height, n = w * h;

        // 1. seeds: 1 hard fg, 2 soft fg, -1 hard bg, -2 soft bg
        var st = new sbyte[n];
        bool hasFg = false;
        float rFgMax = 0f;
        foreach (BrushStroke s in strokes)
        {
            if (s.Uvs.Length == 0) continue;
            float r = Math.Max(1.5f, s.RadiusUv * w);
            float hardFrac = r < 3f ? 1f : 0.55f;
            sbyte hv = s.IsForeground ? (sbyte)1 : (sbyte)-1;
            sbyte sv = s.IsForeground ? (sbyte)2 : (sbyte)-2;
            if (s.IsForeground) { hasFg = true; rFgMax = Math.Max(rFgMax, r); }
            for (int k = 0; k < s.Uvs.Length; k++)
            {
                Vector2 a = s.Uvs[k];
                Vector2 b = k + 1 < s.Uvs.Length ? s.Uvs[k + 1] : a;
                float x0 = a.X * w, y0 = a.Y * h, x1 = b.X * w, y1 = b.Y * h;
                int bx0 = Math.Max(0, (int)MathF.Floor(Math.Min(x0, x1) - r)), by0 = Math.Max(0, (int)MathF.Floor(Math.Min(y0, y1) - r));
                int bx1 = Math.Min(w - 1, (int)MathF.Ceiling(Math.Max(x0, x1) + r)), by1 = Math.Min(h - 1, (int)MathF.Ceiling(Math.Max(y0, y1) + r));
                float dx = x1 - x0, dy = y1 - y0, len2 = dx * dx + dy * dy;
                for (int y = by0; y <= by1; y++)
                {
                    for (int x = bx0; x <= bx1; x++)
                    {
                        float t = len2 > 1e-6f ? Math.Clamp(((x - x0) * dx + (y - y0) * dy) / len2, 0f, 1f) : 0f;
                        float px = x0 + t * dx, py = y0 + t * dy;
                        float ex = x - px, ey = y - py;
                        float d = MathF.Sqrt(ex * ex + ey * ey) / r;
                        int i = y * w + x;
                        if (d <= hardFrac) st[i] = hv;
                        else if (d <= 1f && (st[i] == 0 || st[i] == 2 || st[i] == -2)) st[i] = sv;
                    }
                }
            }
        }
        if (!hasFg) return null;

        // 2. region of interest around the foreground strokes (everything outside is hard background)
        var fgSeed = new byte[n];
        for (int i = 0; i < n; i++) fgSeed[i] = (st[i] == 1 || st[i] == 2) ? (byte)1 : (byte)0;
        float[] dFg = Distance(fgSeed, w, h);
        float roi = Math.Max(2.4f * rFgMax + 0.035f * w, 12f);
        float ring = Math.Max(8f, 0.05f * w);
        var lab = new sbyte[n];
        for (int i = 0; i < n; i++)
        {
            if (st[i] == 1) lab[i] = 1;
            else if (st[i] == -1) lab[i] = -1;
            else if (dFg[i] <= roi) lab[i] = 0;
            else lab[i] = -1;
        }

        // 3. colour samples + graph cut (optionally re-estimating the models from the previous cut)
        void BuildModels(byte[]? prevCut, float[] fgRaw, float[] bgRaw)
        {
            Array.Clear(fgRaw);
            Array.Clear(bgRaw);
            int nb = 0;
            for (int i = 0; i < n; i++)
            {
                if (st[i] == 1) AddHist(fgRaw, fr, i, 3f);
                else if (st[i] == 2) AddHist(fgRaw, fr, i, 1f);
                else if (st[i] == -1) { AddHist(bgRaw, fr, i, 3f); nb++; }
                else if (st[i] == -2) { AddHist(bgRaw, fr, i, 1f); nb++; }
                else if (dFg[i] > roi && dFg[i] <= roi + ring) { AddHist(bgRaw, fr, i, 1f); nb++; }
                else if (prevCut != null && lab[i] == 0)
                {
                    if (prevCut[i] != 0) AddHist(fgRaw, fr, i, 1f);
                    else AddHist(bgRaw, fr, i, 1f);
                }
            }
            if (nb < 50)
            {
                for (int i = 0; i < n; i++)
                {
                    int x = i % w, y = i / w;
                    if (x < 2 || y < 2 || x >= w - 2 || y >= h - 2) AddHist(bgRaw, fr, i, 1f);
                }
            }
        }

        var fgRawHist = new float[HistSize];
        var bgRawHist = new float[HistSize];
        BuildModels(null, fgRawHist, bgRawHist);
        byte[] cut = new byte[n];
        for (int it = 0; it < GraphCutIterations; it++)
        {
            float[] pf = SmoothNormalize(fgRawHist);
            float[] pb = SmoothNormalize(bgRawHist);
            var un = new float[n];
            for (int i = 0; i < n; i++)
            {
                if (lab[i] != 0) continue;
                float v = Llr(pf, pb, Bin(fr.Rgb, i));
                float dn = dFg[i] / roi;
                v += PriorWeight * (1.5f - 3f * dn * dn);
                if (st[i] == 2) v += 2f;
                else if (st[i] == -2) v -= 2f;
                un[i] = v;
            }
            cut = CutUnknown(fr, lab, un, Gamma);
            if (it + 1 < GraphCutIterations) BuildModels(cut, fgRawHist, bgRawHist);
        }

        // 4. clean up + contour
        var core = new byte[n];
        for (int i = 0; i < n; i++) core[i] = st[i] == 1 ? (byte)1 : (byte)0;
        Vector2[]? contour = MaskToContour(cut, core, w, h, maxPoints);
        if (contour == null) return null;

        // models handed to the propagation: foreground = the whole cutout, background = the ring around the region
        var fgHist = new float[HistSize];
        var bgHist = new float[HistSize];
        for (int i = 0; i < n; i++)
        {
            if (cut[i] != 0) AddHist(fgHist, fr, i, st[i] == 1 ? 3f : 1f);
            else if (dFg[i] <= roi + ring || st[i] == -1) AddHist(bgHist, fr, i, st[i] == -1 ? 3f : 1f);
        }
        return new Output { Contour = contour, Mask = cut, FgHist = fgHist, BgHist = bgHist };
    }

    /// <summary>Colour models for a finished mask: foreground = its interior, background = a ring just outside it (picture border as fallback).</summary>
    public static void MaskModels(FrameRgb fr, byte[] m, out float[] fgHist, out float[] bgHist)
    {
        int w = fr.Width, h = fr.Height, n = w * h;
        var outside = new byte[n];
        var inside = new byte[n];
        for (int i = 0; i < n; i++)
        {
            inside[i] = m[i];
            outside[i] = m[i] != 0 ? (byte)0 : (byte)1;
        }
        float[] dOut = Distance(outside, w, h);   // inside the mask: distance to the nearest background pixel
        float[] dIn = Distance(inside, w, h);     // outside the mask: distance to the nearest mask pixel
        float ring = Math.Max(12f, 0.08f * w);
        fgHist = new float[HistSize];
        bgHist = new float[HistSize];
        int nb = 0;
        for (int i = 0; i < n; i++)
        {
            if (m[i] != 0) { if (dOut[i] > 2f) AddHist(fgHist, fr, i, 1f); }
            else if (dIn[i] > 2f && dIn[i] <= ring) { AddHist(bgHist, fr, i, 1f); nb++; }
        }
        if (nb < 50)
        {
            for (int i = 0; i < n; i++)
            {
                int x = i % w, y = i / w;
                if (m[i] == 0 && (x < 2 || y < 2 || x >= w - 2 || y >= h - 2)) AddHist(bgHist, fr, i, 1f);
            }
        }
    }

    /// <summary>
    /// Converts an existing mask (for example a hand drawn polygon rasterised on the working grid) into a contour and
    /// colour models. The largest component is kept and holes are filled.
    /// </summary>
    public static Output? FromMask(FrameRgb fr, float[] prior, int maxPoints)
    {
        int w = fr.Width, h = fr.Height, n = w * h;
        if (prior.Length != n) return null;
        var m = new byte[n];
        for (int i = 0; i < n; i++) m[i] = prior[i] > 0.5f ? (byte)1 : (byte)0;
        Vector2[]? contour = MaskToContour(m, null, w, h, maxPoints);
        if (contour == null) return null;

        MaskModels(fr, m, out float[] fgHist, out float[] bgHist);
        return new Output { Contour = contour, Mask = m, FgHist = fgHist, BgHist = bgHist };
    }

    /// <summary>
    /// A correction painted on top of an outline that already exists (the one a paused Track had found): the outline is KEPT and only changes near the strokes.
    /// A green stroke grows it over similar colours next to the stroke, a red stroke cuts away, and everything farther from the strokes than a limited distance stays exactly as it was.
    /// (Solving from the strokes alone would throw the rest of the object away, which is what a correction must never do.)
    /// </summary>
    public static Output? RefineWithPrior(FrameRgb fr, IReadOnlyList<BrushStroke> strokes, float[] prior, int maxPoints, bool fine = false)
    {
        int w = fr.Width, h = fr.Height, n = w * h;
        if (prior.Length != n) return null;
        var pri = new byte[n];
        bool anyPrior = false;
        for (int i = 0; i < n; i++)
        {
            if (prior[i] > 0.5f) { pri[i] = 1; anyPrior = true; }
        }
        if (!anyPrior) return null;

        // 1 hard fg, 2 soft fg, -1 hard bg, -2 soft bg
        var st = new sbyte[n];
        bool hasStroke = false;
        float rMax = 0f;
        foreach (BrushStroke s in strokes)
        {
            if (s.Uvs.Length == 0) continue;
            hasStroke = true;
            float r = Math.Max(1.5f, s.RadiusUv * w);
            rMax = Math.Max(rMax, r);
            float hardFrac = r < 3f ? 1f : 0.55f;
            sbyte hv = s.IsForeground ? (sbyte)1 : (sbyte)-1;
            sbyte sv = s.IsForeground ? (sbyte)2 : (sbyte)-2;
            for (int k = 0; k < s.Uvs.Length; k++)
            {
                Vector2 a = s.Uvs[k];
                Vector2 b = k + 1 < s.Uvs.Length ? s.Uvs[k + 1] : a;
                float x0 = a.X * w, y0 = a.Y * h, x1 = b.X * w, y1 = b.Y * h;
                int bx0 = Math.Max(0, (int)MathF.Floor(Math.Min(x0, x1) - r)), by0 = Math.Max(0, (int)MathF.Floor(Math.Min(y0, y1) - r));
                int bx1 = Math.Min(w - 1, (int)MathF.Ceiling(Math.Max(x0, x1) + r)), by1 = Math.Min(h - 1, (int)MathF.Ceiling(Math.Max(y0, y1) + r));
                float dx = x1 - x0, dy = y1 - y0, len2 = dx * dx + dy * dy;
                for (int y = by0; y <= by1; y++)
                {
                    for (int x = bx0; x <= bx1; x++)
                    {
                        float t = len2 > 1e-6f ? Math.Clamp(((x - x0) * dx + (y - y0) * dy) / len2, 0f, 1f) : 0f;
                        float ex = x - (x0 + t * dx), ey = y - (y0 + t * dy);
                        float d = MathF.Sqrt(ex * ex + ey * ey) / r;
                        int i = y * w + x;
                        if (d <= hardFrac) st[i] = hv;
                        else if (d <= 1f && (st[i] == 0 || st[i] == 2 || st[i] == -2)) st[i] = sv;
                    }
                }
            }
        }
        if (!hasStroke) return FromMask(fr, prior, maxPoints);

        var anySeed = new byte[n];
        var fgSeed = new byte[n];
        var bgSeed = new byte[n];
        for (int i = 0; i < n; i++)
        {
            if (st[i] != 0) anySeed[i] = 1;
            if (st[i] > 0) fgSeed[i] = 1;
            else if (st[i] < 0) bgSeed[i] = 1;
        }
        float[] dAny = Distance(anySeed, w, h);
        float[] dFg = Distance(fgSeed, w, h);
        float[] dBg = Distance(bgSeed, w, h);
        float roi = Math.Max(2.0f * rMax + 0.03f * w, 12f);

        // far from every stroke the outline stays as it was; near them the graph cut decides
        var lab = new sbyte[n];
        for (int i = 0; i < n; i++)
        {
            if (st[i] == 1) lab[i] = 1;
            else if (st[i] == -1) lab[i] = -1;
            else if (dAny[i] <= roi) lab[i] = 0;
            else lab[i] = pri[i] != 0 ? (sbyte)1 : (sbyte)-1;
        }

        // colour models: the outline's interior and the ring around it, plus the strokes (weighted heavier)
        MaskModels(fr, pri, out float[] fgRaw, out float[] bgRaw);
        for (int i = 0; i < n; i++)
        {
            if (st[i] == 1) AddHist(fgRaw, fr, i, 4f);
            else if (st[i] == 2) AddHist(fgRaw, fr, i, 1.5f);
            else if (st[i] == -1) AddHist(bgRaw, fr, i, 4f);
            else if (st[i] == -2) AddHist(bgRaw, fr, i, 1.5f);
        }
        float[] pf = SmoothNormalize(fgRaw);
        float[] pb = SmoothNormalize(bgRaw);

        var un = new float[n];
        for (int i = 0; i < n; i++)
        {
            if (lab[i] != 0) continue;
            float v = Llr(pf, pb, Bin(fr.Rgb, i));
            v += pri[i] != 0 ? 1.2f : -1.2f; // the outline found so far counts: only a clear colour difference or a stroke changes it
            float nf = Math.Min(1f, dFg[i] / roi), nb = Math.Min(1f, dBg[i] / roi);
            if (dFg[i] <= roi) v += PriorWeight * (1.5f - 3f * nf * nf);
            if (dBg[i] <= roi) v -= PriorWeight * (1.5f - 3f * nb * nb);
            if (st[i] == 2) v += 2f;
            else if (st[i] == -2) v -= 2f;
            un[i] = v;
        }
        byte[] cut = CutUnknown(fr, lab, un, Gamma);

        var core = new byte[n];
        for (int i = 0; i < n; i++) core[i] = lab[i] == 1 ? (byte)1 : (byte)0;
        Vector2[]? contour = MaskToContour(cut, core, w, h, maxPoints, fine ? 0.00012f : 0.0006f);
        if (contour == null) return null;

        MaskModels(fr, cut, out float[] fgHist, out float[] bgHist);
        return new Output { Contour = contour, Mask = cut, FgHist = fgHist, BgHist = bgHist };
    }
}
