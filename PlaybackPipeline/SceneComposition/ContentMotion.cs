namespace SparkyEdit.PlaybackPipeline.SceneComposition;

using System;
using System.Collections.Generic;

/// <summary>
/// Finds how the PICTURE of a video moves between two frames (a camera pan, tilt, zoom or roll), from the two pictures alone: the movement Auto Motion Blur blurs along.
/// <para>
/// The content at pixel x of the previous frame sits at x + d(x) in the current one, with the displacement written in picture units (uv), like the shader's field
/// <c>V(uv) = t + A (uv - 0.5)</c> (see <see cref="MotionBlurMotion"/>): <c>d_x / w = tu + a00 U + a01 V</c>, <c>d_y / h = tv + a10 U + a11 V</c> (U, V = position in the picture - 0.5).
/// Six numbers (tu, tv, a00, a01, a10, a11): slide, zoom, turn and shear, in uv per SOURCE frame. Something that moves right gives tu > 0.
/// </para>
/// Method: both pictures are shrunk (box filter) to about <see cref="AnalysisWidth"/> pixels wide and made into a pyramid. The smallest level gets a whole pixel search for the slide
/// (catches a fast pan), then Gauss-Newton (Lucas-Kanade) refines the six numbers on every level, re-weighted (Tukey) so that a subject that moves on its own does not drag the fit away from
/// the background. The answer is refused (all zeros, <c>false</c>) for a cut, a flash, or a picture with nothing to hold on to: a wrong blur is worse than none.
/// <para>
/// Pure maths: no GPU, no UI, no static state (any thread). It is a line for line port of tests/contentmotion_ref.py, which tests/test_contentmotion.py checks against footage with a known answer.
/// Keep the two in step (and the tuning constants).
/// </para>
/// </summary>
public static class ContentMotion
{
    /// <summary>The picture is shrunk to about this many pixels wide before it is analysed.</summary>
    public const int AnalysisWidth = 256;

    private const int MinCoarseWidth = 24;      // the pyramid stops before a level gets narrower than this
    private const int MaxLevels = 5;
    private const int SearchRadius = 6;         // whole pixels, on the smallest level
    private const double CutError = 18.0;       // mean |difference| (0..255) the best fit may leave: above it the two frames are not the same shot
    private const double GainNeeded = 0.92;     // the fit must leave less than this part of the error of "nothing moved", else it is not trusted
    private const double Floor = 0.0004;        // |t| and |A| below this (uv per frame) are noise: no movement
    private const double MaxT = 0.5;
    private const double MaxA = 1.0;

    private sealed class Level
    {
        public float[] Pix = [];
        public int W, H;
    }

    /// <summary>
    /// Shrinks 8-bit luma (<paramref name="w"/> x <paramref name="h"/>, tightly packed) with a whole-number box filter to about <see cref="AnalysisWidth"/> pixels wide.
    /// </summary>
    public static float[] Shrink(byte[] luma, int w, int h, out int sw, out int sh)
    {
        int f = Math.Max(1, (int)Math.Round(w / (double)AnalysisWidth));
        sw = Math.Max(1, w / f);
        sh = Math.Max(1, h / f);
        var dst = new float[sw * sh];
        float inv = 1f / (f * f);
        for (int y = 0; y < sh; y++)
        {
            for (int x = 0; x < sw; x++)
            {
                int sum = 0;
                for (int fy = 0; fy < f; fy++)
                {
                    int row = (y * f + fy) * w + x * f;
                    for (int fx = 0; fx < f; fx++)
                        sum += luma[row + fx];
                }
                dst[y * sw + x] = sum * inv;
            }
        }
        return dst;
    }

    /// <summary>
    /// The movement between two shrunk pictures of the same size (<see cref="Shrink"/>): <paramref name="result"/> (6 floats) = tu, tv, a00, a01, a10, a11, uv per frame.
    /// Returns false (and all zeros) when the answer cannot be trusted; true with zeros when nothing moves.
    /// </summary>
    public static bool Estimate(float[] prev, float[] cur, int w, int h, float[] result)
    {
        Array.Clear(result, 0, 6);
        if (w < 16 || h < 16 || prev.Length < w * h || cur.Length < w * h)
            return false;

        Level[] pp = Pyramid(prev, w, h);
        Level[] pc = Pyramid(cur, w, h);
        int n = Math.Min(pp.Length, pc.Length);

        double[] zero = new double[6];
        double e0 = MeanAbsError(pp[0], pc[0], zero, 0);
        if (double.IsInfinity(e0) || double.IsNaN(e0))
            return false;
        if (e0 < 0.6)
            return true;        // nothing moved (or nothing to see): a frozen or flat picture

        double[] p = new double[6];
        SearchSlide(pp[n - 1], pc[n - 1], out p[0], out p[1]);
        for (int lv = n - 1; lv >= 0; lv--)
            RefineLevel(pp[lv], pc[lv], p, lv == 0 ? 2 : lv == 1 ? 3 : 6);   // the coarse levels do the work, the fine ones only polish

        const int margin = 2;
        double e1 = MeanAbsError(pp[0], pc[0], p, margin);
        double e0m = MeanAbsError(pp[0], pc[0], zero, margin);
        for (int i = 0; i < 6; i++)
        {
            if (!double.IsFinite(p[i]))
                return false;
        }
        if (!double.IsFinite(e1) || !double.IsFinite(e0m))
            return false;
        if (e1 > CutError)                  // a cut (or a flash): not the same shot
            return false;
        if (e1 > GainNeeded * e0m)          // barely better than "nothing moved": do not trust it
            return false;
        if (Math.Abs(p[0]) > MaxT || Math.Abs(p[1]) > MaxT)
            return false;
        double big = 0.0;
        for (int i = 2; i < 6; i++)
            big = Math.Max(big, Math.Abs(p[i]));
        if (big > MaxA)
            return false;

        double all = Math.Max(Math.Abs(p[0]), Math.Max(Math.Abs(p[1]), big));
        if (all < Floor)
            return true;                    // noise only: no movement

        for (int i = 0; i < 6; i++)
            result[i] = (float)p[i];
        return true;
    }

    // ---------------------------------------------------------------- pyramid

    private static Level[] Pyramid(float[] img, int w, int h)
    {
        var levels = new List<Level> { new Level { Pix = img, W = w, H = h } };
        while (levels.Count < MaxLevels)
        {
            Level top = levels[levels.Count - 1];
            if (top.W / 2 < MinCoarseWidth || top.H / 2 < 8)
                break;
            levels.Add(Halve(top));
        }
        return levels.ToArray();
    }

    private static Level Halve(Level src)
    {
        int w2 = src.W / 2, h2 = src.H / 2;
        var dst = new float[w2 * h2];
        for (int y = 0; y < h2; y++)
        {
            int r0 = (2 * y) * src.W, r1 = (2 * y + 1) * src.W;
            for (int x = 0; x < w2; x++)
                dst[y * w2 + x] = 0.25f * (src.Pix[r0 + 2 * x] + src.Pix[r0 + 2 * x + 1] + src.Pix[r1 + 2 * x] + src.Pix[r1 + 2 * x + 1]);
        }
        return new Level { Pix = dst, W = w2, H = h2 };
    }

    // ---------------------------------------------------------------- sampling

    /// <summary>Bilinear sample at pixel coordinates (centres at whole numbers). False outside the picture.</summary>
    private static bool Sample(float[] img, int w, int h, float x, float y, out float v)
    {
        if (!(x >= 0f && x <= w - 1f && y >= 0f && y <= h - 1f))   // (also false for NaN)
        {
            v = 0f;
            return false;
        }
        float xc = Math.Min(x, w - 1.0001f);
        float yc = Math.Min(y, h - 1.0001f);
        int x0 = (int)xc, y0 = (int)yc;
        float fx = xc - x0, fy = yc - y0;
        int i = y0 * w + x0;
        v = img[i] * (1f - fx) * (1f - fy) + img[i + 1] * fx * (1f - fy) + img[i + w] * (1f - fx) * fy + img[i + w + 1] * fx * fy;
        return true;
    }

    /// <summary>Central differences per pixel (borders one sided).</summary>
    private static void Gradients(float[] img, int w, int h, float[] gx, float[] gy)
    {
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            for (int x = 0; x < w; x++)
            {
                int i = row + x;
                gx[i] = x == 0 ? img[i + 1] - img[i] : x == w - 1 ? img[i] - img[i - 1] : 0.5f * (img[i + 1] - img[i - 1]);
                gy[i] = y == 0 ? img[i + w] - img[i] : y == h - 1 ? img[i] - img[i - w] : 0.5f * (img[i + w] - img[i - w]);
            }
        }
    }

    // ---------------------------------------------------------------- error, search, refinement

    /// <summary>Mean |cur(x + d(x)) - prev(x)| over the pixels whose warped position is inside the picture (and <paramref name="margin"/> pixels from its edge). Infinity when fewer than a quarter qualify.</summary>
    private static double MeanAbsError(Level prev, Level cur, double[] p, int margin)
    {
        int w = prev.W, h = prev.H;
        double sum = 0.0;
        int count = 0;
        for (int y = 0; y < h; y++)
        {
            float V = (y + 0.5f) / h - 0.5f;
            for (int x = 0; x < w; x++)
            {
                if (margin > 0 && (x < margin || x >= w - margin || y < margin || y >= h - margin))
                    continue;
                float U = (x + 0.5f) / w - 0.5f;
                float wx = x + (float)(w * (p[0] + p[2] * U + p[3] * V));
                float wy = y + (float)(h * (p[1] + p[4] * U + p[5] * V));
                if (!Sample(cur.Pix, w, h, wx, wy, out float s))
                    continue;
                sum += Math.Abs(s - prev.Pix[y * w + x]);
                count++;
            }
        }
        if (count < 0.25 * w * h)
            return double.PositiveInfinity;
        return sum / count;
    }

    /// <summary>Whole pixel slide of the smallest level: the shift with the smallest mean |difference| over the overlap (prev(x) ~ cur(x + s)). Returns (tu, tv).</summary>
    private static void SearchSlide(Level prev, Level cur, out double tu, out double tv)
    {
        int w = prev.W, h = prev.H;
        double best = double.PositiveInfinity;
        int bx = 0, by = 0;
        for (int sy = -SearchRadius; sy <= SearchRadius; sy++)
        {
            for (int sx = -SearchRadius; sx <= SearchRadius; sx++)
            {
                int x0 = Math.Max(0, -sx), x1 = Math.Min(w, w - sx);
                int y0 = Math.Max(0, -sy), y1 = Math.Min(h, h - sy);
                if (x1 - x0 < w / 2 || y1 - y0 < h / 2)
                    continue;
                double sum = 0.0;
                for (int y = y0; y < y1; y++)
                {
                    int a = y * w, b = (y + sy) * w + sx;
                    for (int x = x0; x < x1; x++)
                        sum += Math.Abs(prev.Pix[a + x] - cur.Pix[b + x]);
                }
                // a tiny pull toward "no shift" so a flat picture does not pick a corner
                double e = sum / ((double)(x1 - x0) * (y1 - y0)) + 1e-4 * (Math.Abs(sx) + Math.Abs(sy));
                if (e < best)
                {
                    best = e;
                    bx = sx;
                    by = sy;
                }
            }
        }
        tu = bx / (double)w;
        tv = by / (double)h;
    }

    /// <summary>Gauss-Newton on the six numbers at one level (Tukey weights). <paramref name="p"/> is updated in place; uv units, so it carries from level to level unchanged.</summary>
    private static void RefineLevel(Level prev, Level cur, double[] p, int iterations)
    {
        int w = prev.W, h = prev.H, total = w * h;
        var gx = new float[total];
        var gy = new float[total];
        Gradients(cur.Pix, w, h, gx, gy);

        var res = new float[total];
        var ga = new float[total];
        var gb = new float[total];
        var us = new float[total];
        var vs = new float[total];
        var tmp = new float[total];
        var H6 = new double[36];
        var g6 = new double[6];
        var J = new double[6];
        var dp = new double[6];

        for (int iter = 0; iter < iterations; iter++)
        {
            int count = 0;
            for (int y = 0; y < h; y++)
            {
                float V = (y + 0.5f) / h - 0.5f;
                for (int x = 0; x < w; x++)
                {
                    float U = (x + 0.5f) / w - 0.5f;
                    float wx = x + (float)(w * (p[0] + p[2] * U + p[3] * V));
                    float wy = y + (float)(h * (p[1] + p[4] * U + p[5] * V));
                    if (!Sample(cur.Pix, w, h, wx, wy, out float s) || !Sample(gx, w, h, wx, wy, out float sgx) || !Sample(gy, w, h, wx, wy, out float sgy))
                        continue;
                    res[count] = s - prev.Pix[y * w + x];
                    ga[count] = sgx;
                    gb[count] = sgy;
                    us[count] = U;
                    vs[count] = V;
                    count++;
                }
            }
            if (count < 0.25 * total)
                break;

            // Tukey weights from the median absolute residual
            for (int i = 0; i < count; i++)
                tmp[i] = Math.Abs(res[i]);
            Array.Sort(tmp, 0, count);
            double median = (count & 1) == 1 ? tmp[count / 2] : 0.5 * (tmp[count / 2 - 1] + tmp[count / 2]);
            double sigma = Math.Max(1.4826 * median, 1.5);
            double c = 4.685 * sigma;

            Array.Clear(H6, 0, 36);
            Array.Clear(g6, 0, 6);
            for (int i = 0; i < count; i++)
            {
                double r = res[i];
                if (Math.Abs(r) >= c)
                    continue;
                double t = r / c;
                double wt = (1.0 - t * t) * (1.0 - t * t);
                double a = ga[i], b = gb[i], u = us[i], v = vs[i];
                J[0] = a * w;
                J[1] = b * h;
                J[2] = a * w * u;
                J[3] = a * w * v;
                J[4] = b * h * u;
                J[5] = b * h * v;
                for (int m = 0; m < 6; m++)
                {
                    double jm = J[m] * wt;
                    for (int k = m; k < 6; k++)
                        H6[m * 6 + k] += jm * J[k];
                    g6[m] += jm * r;
                }
            }
            for (int m = 0; m < 6; m++)
            {
                for (int k = 0; k < m; k++)
                    H6[m * 6 + k] = H6[k * 6 + m];
            }
            double trace = 0.0;
            for (int m = 0; m < 6; m++)
                trace += H6[m * 6 + m];
            double damp = 1e-6 * Math.Max(1.0, trace / 6.0);   // a whisper of damping: a flat patch must not make the system singular
            for (int m = 0; m < 6; m++)
                H6[m * 6 + m] += damp;

            for (int m = 0; m < 6; m++)
                g6[m] = -g6[m];
            if (!Solve6(H6, g6, dp))
                break;

            bool finite = true;
            for (int m = 0; m < 6; m++)
                finite &= double.IsFinite(dp[m]);
            if (!finite)
                break;

            for (int m = 0; m < 6; m++)
                p[m] += dp[m];

            double dt = Math.Max(Math.Abs(dp[0]), Math.Abs(dp[1]));
            double da = 0.0;
            for (int m = 2; m < 6; m++)
                da = Math.Max(da, Math.Abs(dp[m]));
            if (dt < 2e-5 && da < 2e-5)
                break;
        }
    }

    /// <summary>Solves the 6 x 6 system A x = b (Gaussian elimination, partial pivoting). A and b are destroyed. False when it is singular.</summary>
    private static bool Solve6(double[] A, double[] b, double[] x)
    {
        const int n = 6;
        for (int col = 0; col < n; col++)
        {
            int piv = col;
            double best = Math.Abs(A[col * n + col]);
            for (int r = col + 1; r < n; r++)
            {
                double v = Math.Abs(A[r * n + col]);
                if (v > best)
                {
                    best = v;
                    piv = r;
                }
            }
            if (best < 1e-30)
                return false;
            if (piv != col)
            {
                for (int k = 0; k < n; k++)
                    (A[col * n + k], A[piv * n + k]) = (A[piv * n + k], A[col * n + k]);
                (b[col], b[piv]) = (b[piv], b[col]);
            }
            for (int r = col + 1; r < n; r++)
            {
                double f = A[r * n + col] / A[col * n + col];
                if (f == 0.0)
                    continue;
                for (int k = col; k < n; k++)
                    A[r * n + k] -= f * A[col * n + k];
                b[r] -= f * b[col];
            }
        }
        for (int r = n - 1; r >= 0; r--)
        {
            double sum = b[r];
            for (int k = r + 1; k < n; k++)
                sum -= A[r * n + k] * x[k];
            x[r] = sum / A[r * n + r];
        }
        return true;
    }
}
