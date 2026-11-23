namespace SparkyEdit.EffectsPanel;

using System;
using System.Collections.Generic;

/// <summary>What the Chroma Key brushes learned: the numbers that go into the effect (Key Color is sRGB 0..1 here, the caller converts it to the linear value the picker stores).</summary>
public readonly record struct PaintedKeyModel(
    double KeyR, double KeyG, double KeyB, // the average colour of the painted background (display values 0..1)
    double LumaRange,                      // how far the background's brightness usually strays from that average
    double ChromaRange,                    // the same for its colour (chroma per unit of brightness)
    double Similarity,                     // percent, 0..100
    double Smoothness,                     // percent, 0..100
    double SubjectLost);                   // share of the painted SUBJECT pixels the matte would still make (partly) transparent: 0 = the two colour sets are clearly apart, high = they overlap

/// <summary>
/// Learns the painted Chroma Key model from the pixels under the two brushes. A numpy copy of this class and of the shader's painted mode is tests/emulate_paintedkey.py:
/// change one and change the other. Colours are display (gamma) values 0..1, the same numbers the shader sees in the picture.
/// </summary>
public static class PaintedKeyTrainer
{
    public const int MinBackground = 12; // fewer painted pixels than this teach nothing
    public const int MinSubject = 8;

    private const double Units = 6.0;    // the shader reads Similarity / Smoothness in units of 6 background deviations
    private const double MinLuma = 0.008, MinChroma = 0.008;

    private static double Luma(double r, double g, double b) => (r * 0.299) + (g * 0.587) + (b * 0.114);

    private static (double Cb, double Cr) Vivid(double r, double g, double b)
    {
        double cb = (r * -0.168736) + (g * -0.331264) + (b * 0.5);
        double cr = (r * 0.5) + (g * -0.418688) + (b * -0.081312);
        double k = Math.Max(r, Math.Max(g, b)) + 0.04;
        return (cb / k, cr / k);
    }

    /// <summary>The model, or null when there is too little painted background. <paramref name="subject"/> may be empty (then Similarity / Smoothness get safe defaults).</summary>
    public static PaintedKeyModel? Train(IReadOnlyList<(byte R, byte G, byte B)> background, IReadOnlyList<(byte R, byte G, byte B)> subject)
    {
        if (background.Count < MinBackground)
            return null;

        double mr = 0, mg = 0, mb = 0;
        foreach ((byte r, byte g, byte b) in background)
        {
            mr += r;
            mg += g;
            mb += b;
        }
        mr /= background.Count * 255.0;
        mg /= background.Count * 255.0;
        mb /= background.Count * 255.0;
        double ky = Luma(mr, mg, mb);
        (double kcb, double kcr) = Vivid(mr, mg, mb);

        double vy = 0, vc = 0;
        foreach ((byte r, byte g, byte b) in background)
        {
            double R = r / 255.0, G = g / 255.0, B = b / 255.0;
            double dy = Luma(R, G, B) - ky;
            (double cb, double cr) = Vivid(R, G, B);
            vy += dy * dy;
            vc += ((cb - kcb) * (cb - kcb)) + ((cr - kcr) * (cr - kcr));
        }
        double sy = Math.Max(Math.Sqrt(vy / background.Count), MinLuma);
        double sc = Math.Max(Math.Sqrt(vc / background.Count), MinChroma);

        double Dist(byte r, byte g, byte b)
        {
            double R = r / 255.0, G = g / 255.0, B = b / 255.0;
            double dy = (Luma(R, G, B) - ky) / sy;
            (double cb, double cr) = Vivid(R, G, B);
            double dc = Math.Sqrt(((cb - kcb) * (cb - kcb)) + ((cr - kcr) * (cr - kcr))) / sc;
            return Math.Sqrt((dy * dy) + (dc * dc));
        }

        double[] db = new double[background.Count];
        for (int i = 0; i < db.Length; i++)
            db[i] = Dist(background[i].R, background[i].G, background[i].B);
        Array.Sort(db);
        double bg = Percentile(db, 99.0); // nearly all the painted background lies inside this distance

        double tol, soft;
        double[] ds = [];
        if (subject.Count >= MinSubject)
        {
            ds = new double[subject.Count];
            for (int i = 0; i < ds.Length; i++)
                ds[i] = Dist(subject[i].R, subject[i].G, subject[i].B);
            Array.Sort(ds);
            double se = Percentile(ds, 2.0); // the nearest edge of the subject (2 % are let go: a stray stroke over the screen)
            double gap = se - bg;
            if (gap > 0.6)
            {
                tol = bg + (0.1 * gap); // clearly apart: fade across the middle of the gap
                soft = 0.75 * gap;
            }
            else if (gap > 0.0)
            {
                tol = bg + 0.05;
                soft = Math.Max(0.3, gap * 0.9);
            }
            else
            {
                tol = Math.Max(0.5, (bg + Math.Max(se, 0.5)) * 0.5); // they overlap: cut in between, the lost share says so
                soft = 0.6;
            }
        }
        else
        {
            tol = bg + 0.35;
            soft = Math.Max(0.8, tol * 0.5);
        }
        tol = Math.Clamp(tol, 0.5, Units - 0.3);
        soft = Math.Clamp(soft, 0.3, Units - tol);

        double lost = 0.0;
        if (ds.Length > 0)
        {
            int n = 0;
            double limit = tol + (soft * 0.5);
            foreach (double d in ds)
            {
                if (d < limit)
                    n++;
            }
            lost = (double)n / ds.Length;
        }

        return new PaintedKeyModel(mr, mg, mb, Math.Min(sy, 1.0), Math.Min(sc, 1.0), tol / Units * 100.0, soft / Units * 100.0, lost);
    }

    /// <summary>Linear-interpolated percentile of a SORTED array (the same as numpy.percentile).</summary>
    private static double Percentile(double[] sorted, double p)
    {
        if (sorted.Length == 1)
            return sorted[0];
        double pos = p / 100.0 * (sorted.Length - 1);
        int lo = (int)Math.Floor(pos);
        int hi = Math.Min(lo + 1, sorted.Length - 1);
        return sorted[lo] + ((sorted[hi] - sorted[lo]) * (pos - lo));
    }
}
