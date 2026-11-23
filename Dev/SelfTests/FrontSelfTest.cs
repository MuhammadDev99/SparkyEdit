namespace SparkyEdit.Dev.SelfTests;

using SparkyEdit.PlaybackPipeline.SceneComposition;
using System;
using System.Runtime.Versioning;

/// <summary>
/// <c>SparkyEdit.exe --fx-front-test</c> checks VFX Unlock Stage 09 (the picture front shared by the Dissolve Front effect and the Picture particle emitter). Pure maths, no GPU, no editor: the C# twin
/// (<see cref="PictureFront"/>) must behave as the HLSL text it mirrors (SpFront* in SparkyStd.hlsl, compared textually by tests/test_pixel_particles.py): the picture is whole at progress 0 and gone at 1, the front only
/// moves forward, a point the emitter picks on the front really is on it (Time = T), and everything is deterministic. The HLSL side itself is checked by --fx-compile-test (it must compile into both the effect
/// and the emitter's vertex shader). Exit code 0 = all passed.
/// </summary>
[SupportedOSPlatform("windows")]
public static class FrontSelfTest
{
    public const string Flag = "--fx-front-test";

    private static int _failures;

    private static void Check(string name, bool ok, string detail = "")
    {
        Console.WriteLine((ok ? "ok   " : "FAIL ") + name + (detail.Length > 0 ? "  (" + detail + ")" : ""));
        if (!ok)
            _failures++;
    }

    // (mode, angle in radians, roughness, scale, seed, aspect)
    private static readonly (int mode, float angle, float rough, float scale, float seed, float aspect)[] Cases =
    {
        (1, 0f, 0f, 5f, 0f, 16f / 9f),
        (1, MathF.PI / 2, 0f, 5f, 3f, 1f),
        (2, 0.6f, 0.35f, 5f, 12f, 16f / 9f),
        (2, 3.4f, 0.85f, 9f, 99f, 9f / 16f),
        (3, 0f, 0.2f, 6f, 7f, 16f / 9f),
        (3, MathF.PI, 0.5f, 4f, 40f, 4f / 3f),
    };

    public static int Run(string[] args)
    {
        Deterministic();
        Ends();
        Monotonic();
        PointsOnFront();
        Threshold();

        Console.WriteLine(_failures == 0 ? "fx-front-test: all passed" : $"fx-front-test: {_failures} FAILED");
        return _failures == 0 ? 0 : 1;
    }

    private static void Deterministic()
    {
        bool same = true;
        foreach (var c in Cases)
            for (int i = 0; i < 50; i++)
            {
                float u = (i * 0.37f) % 1f, v = (i * 0.61f) % 1f;
                same &= PictureFront.Time(u, v, c.aspect, c.mode, c.angle, c.rough, c.scale, c.seed) == PictureFront.Time(u, v, c.aspect, c.mode, c.angle, c.rough, c.scale, c.seed);
            }
        Check("Time is a pure function of its arguments", same);
        float n0 = PictureFront.Noise(0.3f, 0.7f, 1.78f, 5f, 4f);
        Check("Noise stays inside 0..1", n0 is >= 0f and <= 1f, n0.ToString("0.0000"));
        Check("seed moves the noise", Math.Abs(PictureFront.Noise(0.3f, 0.7f, 1.78f, 5f, 4f) - PictureFront.Noise(0.3f, 0.7f, 1.78f, 5f, 40f)) > 1e-4f);
    }

    private static void Ends()
    {
        foreach (var c in Cases)
        {
            float maxAt0 = 0f, minAt1 = 1f;
            for (int j = 0; j <= 20; j++)
                for (int i = 0; i <= 20; i++)
                {
                    float u = i / 20f, v = j / 20f;
                    maxAt0 = MathF.Max(maxAt0, PictureFront.Mask(u, v, c.aspect, c.mode, c.angle, c.rough, c.scale, c.seed, 0f, 0.05f));
                    minAt1 = MathF.Min(minAt1, PictureFront.Mask(u, v, c.aspect, c.mode, c.angle, c.rough, c.scale, c.seed, 1f, 0.05f));
                }
            Check($"mode {c.mode} angle {c.angle:0.0} rough {c.rough:0.00}: progress 0 = picture whole, progress 1 = picture gone", maxAt0 < 1e-4f && minAt1 > 1f - 1e-4f, $"max@0 {maxAt0:0.00000} min@1 {minAt1:0.00000}");
        }
    }

    private static void Monotonic()
    {
        foreach (var c in Cases)
        {
            bool ok = true;
            for (int i = 0; i < 80 && ok; i++)
            {
                float u = (i * 0.173f) % 1f, v = (i * 0.311f) % 1f, last = 0f;
                for (int s = 0; s <= 40; s++)
                {
                    float m = PictureFront.Mask(u, v, c.aspect, c.mode, c.angle, c.rough, c.scale, c.seed, s / 40f, 0.08f);
                    if (m < last - 1e-6f)
                        ok = false;
                    last = m;
                }
            }
            Check($"mode {c.mode} rough {c.rough:0.00}: a pixel never comes back once the front passed", ok);
        }
    }

    private static void PointsOnFront()
    {
        foreach (var c in Cases)
        {
            // the emitter is born at PictureFront.Point(T, q): that point must have Time ~ T (the fixed-point iteration of 4 steps; the smoother the front, the closer)
            double worst = 0;
            int inside = 0, total = 0;
            var errs = new System.Collections.Generic.List<double>();
            for (int t = 1; t < 20; t++)
                for (int q = 0; q < 16; q++)
                {
                    float T = t / 20f, qq = (q + 0.5f) / 16f;
                    total++;
                    if (!PictureFront.Point(T, qq, c.aspect, c.mode, c.angle, c.rough, c.scale, c.seed, out float u, out float v))
                        continue;
                    inside++;
                    float got = PictureFront.Time(u, v, c.aspect, c.mode, c.angle, c.rough, c.scale, c.seed);
                    errs.Add(Math.Abs(got - T));
                    worst = Math.Max(worst, errs[^1]);
                }
            errs.Sort();
            double median = errs.Count > 0 ? errs[errs.Count / 2] : 1.0;
            // a ragged front is a noisy surface: 4 fixed-point steps land NEAR it (median small, worst bounded); a straight front (rough 0) is exact. Points outside the picture are rejected (the emitter skips them).
            bool ok = (c.rough <= 0f ? worst <= 1e-3 : median <= 0.1 && worst <= 0.35) && inside >= 10;
            Check($"mode {c.mode} rough {c.rough:0.00}: points picked on the front are on it", ok, $"median {median:0.0000}, worst {worst:0.0000}, {inside}/{total} inside the picture");
        }
    }

    private static void Threshold()
    {
        Check("Threshold(0) is below 0 and Threshold(1) above 1 (the soft edge is fully off the picture at both ends)", PictureFront.Threshold(0f, 0.1f) <= -0.1f + 1e-6f && PictureFront.Threshold(1f, 0.1f) >= 1.1f - 1e-6f);
        Check("Threshold is clamped for progress outside 0..1", PictureFront.Threshold(-3f, 0.1f) == PictureFront.Threshold(0f, 0.1f) && PictureFront.Threshold(9f, 0.1f) == PictureFront.Threshold(1f, 0.1f));
    }
}
