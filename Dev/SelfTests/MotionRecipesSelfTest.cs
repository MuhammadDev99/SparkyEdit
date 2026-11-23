namespace SparkyEdit.Dev.SelfTests;

using SparkyEdit.ScriptPanel.Api;
using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// <c>SparkyEdit.exe --recipes-test</c> checks the planning half of <c>Sparky.Motion</c> (<see cref="MotionMath"/>) without media files, a project or a GPU:
/// which keys each move writes, that every move ends where it started, that errors say what to fix, and (golden numbers) that the C# gives the same
/// numbers as <c>Dev/Reference/motion_ref.py</c>. It does NOT write to a clip: that half is checked by running the example in README_STAGE4.md.
/// Exit code 0 = all passed.
/// </summary>
public static class MotionRecipesSelfTest
{
    public const string Flag = "--recipes-test";

    private const double Fps = 30.0;
    private static int _failures;

    public static int Run(string[] args)
    {
        _ = args;
        PunchTests();
        PopSlamTests();
        SlideWhipTests();
        ShakeTests();
        FlashTests();
        RampTests();
        StaggerWordTests();
        GoldenTests();

        Console.WriteLine(_failures == 0 ? "recipes-test: all passed" : $"recipes-test: {_failures} FAILED");
        return _failures == 0 ? 0 : 1;
    }

    // ------------------------------------------------------------------ helpers

    private static void Check(string name, bool ok)
    {
        if (ok)
            return;
        _failures++;
        Console.WriteLine("FAIL: " + name);
    }

    private static bool Near(double a, double b, double tolerance = 1e-9) => Math.Abs(a - b) <= tolerance;

    private static bool Same(double[] a, params double[] b) => a.Length == b.Length && a.Zip(b).All(p => Near(p.First, p.Second));

    private static bool Throws(Action action)
    {
        try
        {
            action();
        }
        catch (MotionException)
        {
            return true;
        }
        return false;
    }

    // ------------------------------------------------------------------ tests

    private static void PunchTests()
    {
        MotionPlan p = MotionMath.PunchIn([100, 100, 100], 2.0, 1.15, 0.25, true, Fps);
        Check("punch: two moves", p.Moves.Count == 2);
        MotionMove a = p.Moves[0];
        MotionMove b = p.Moves[1];
        Check("punch: starts at the base", Same(a.From, 100, 100, 100) && Near(a.T0, 2.0));
        Check("punch: peak is base * amount", Same(a.To, 115, 115, 115));
        Check("punch: contiguous", Near(a.T1, b.T0) && Same(b.From, 115, 115, 115));
        Check("punch: returns to exactly the base", Same(b.To, 100, 100, 100) && Near(b.T1, 2.25));
        Check("punch: hit then settle eases", a.Ease == "outExpo" && b.Ease == "inOutCubic");
        Check("punch: hit is 30 percent", Near(a.T1 - a.T0, 0.075));
        Check("punch: hit is at least 2 frames", (a.T1 - a.T0) * Fps >= 2 - 1e-9);

        MotionPlan q = MotionMath.PunchIn([50, 80, 100], 0.0, 2.0, 0.5, false, Fps);
        Check("punch no settle: one move, stays", q.Moves.Count == 1 && Same(q.Moves[0].To, 100, 160, 200));
        Check("punch: too short", Throws(() => MotionMath.PunchIn([100, 100, 100], 0, 1.2, 0.1, true, Fps)));
        Check("punch: bad amount", Throws(() => MotionMath.PunchIn([100, 100, 100], 0, 0, 0.3, true, Fps)));
        MotionPlan tiny = MotionMath.PunchIn([100, 100, 100], 0, 1.2, 4 / Fps, true, Fps);
        Check("punch: 4 frames still has 2 + 2", tiny.Moves.Count == 2 && Near(tiny.Moves[0].T1, 2 / Fps));
    }

    private static void PopSlamTests()
    {
        MotionPlan p = MotionMath.PopIn([100, 100, 100], 80.0, 1.0, 0.4, Fps);
        MotionMove sc = p.Moves[0];
        MotionMove op = p.Moves[1];
        Check("pop: scale 0 to base with overshoot", Same(sc.From, 0, 0, 0) && Same(sc.To, 100, 100, 100) && sc.Ease == "outBack");
        Check("pop: opacity 0 to base in 40 percent", Same(op.From, 0) && Same(op.To, 80) && Near(op.T1 - op.T0, 0.16) && op.Ease == "outQuad");
        Check("pop: spans the duration", Near(sc.T1, 1.4));

        MotionPlan s = MotionMath.SlamIn([100, 100, 100], 100.0, 0.0, 1.6, 0.2, Fps);
        Check("slam: starts 60 percent bigger", Same(s.Moves[0].From, 160, 160, 160) && Same(s.Moves[0].To, 100, 100, 100) && s.Moves[0].Ease == "outExpo");
        Check("slam: opacity up in 2 frames", Near(s.Moves[1].T1, 2 / Fps));
    }

    private static void SlideWhipTests()
    {
        MotionMove m = MotionMath.Slide(true, [0, 0, 0], 0.0, 0.5, "left", 110, null, Fps).Moves[0];
        Check("slide in from left", Same(m.From, -110, 0, 0) && Same(m.To, 0, 0, 0) && m.Ease == "outCubic");
        m = MotionMath.Slide(false, [5, 10, 0], 1.0, 0.5, "Bottom", 110, null, Fps).Moves[0];
        Check("slide out to bottom (y is down)", Same(m.From, 5, 10, 0) && Same(m.To, 5, 120, 0) && m.Ease == "inCubic");
        Check("slide: alias up", Same(MotionMath.Slide(true, [0, 0, 0], 0, 0.3, "up", 100, null, Fps).Moves[0].From, 0, -100, 0));
        Check("slide: custom ease", MotionMath.Slide(true, [0, 0, 0], 0, 0.3, "right", 100, "outBack", Fps).Moves[0].Ease == "outBack");
        Check("slide: bad direction", Throws(() => MotionMath.Slide(true, [0, 0, 0], 0, 0.3, "sideways", 100, null, Fps)));
        Check("slide: bad distance", Throws(() => MotionMath.Slide(true, [0, 0, 0], 0, 0.3, "left", 0, null, Fps)));

        MotionPlan w = MotionMath.WhipPan(true, [0, 0, 0], 0.0, 0.3, "right", 110, 40, Fps);
        Check("whip in: expo slide + blur 40 -> 0", w.Moves[0].Ease == "outExpo" && Same(w.Moves[1].From, 40) && Same(w.Moves[1].To, 0));
        Check("whip: horizontal angle 0", w.Sets[0].Param == "angle" && Same(w.Sets[0].Values, 0));
        w = MotionMath.WhipPan(false, [0, 0, 0], 0.0, 0.3, "top", 110, 40, Fps);
        Check("whip out: inExpo + blur 0 -> 40, vertical angle 90", w.Moves[0].Ease == "inExpo" && Same(w.Moves[1].To, 40) && Same(w.Sets[0].Values, 90));
        Check("whip: no blur, no blur moves", MotionMath.WhipPan(true, [0, 0, 0], 0, 0.3, "left", 110, 0, Fps).Moves.Count == 1);
        Check("whip: blur range", Throws(() => MotionMath.WhipPan(true, [0, 0, 0], 0, 0.3, "left", 110, 150, Fps)));
    }

    private static void ShakeTests()
    {
        double[] baseP = [10.0, -5.0, 0.0];
        double[] baseR = [0.0, 0.0, 3.0];
        MotionPlan sh = MotionMath.Shake(baseP, baseR, 1.0, 0.2, 1.5, 0.8, 1, 0, Fps, 10.0, null)!;
        MotionRun run = sh.Runs[0];
        int n = (MotionMath.Frames(0.2, Fps) - 1) / 2;
        Check("shake: key count (base, hits, end)", run.Times.Length == n + 2);
        Check("shake: starts and ends exactly on the base", Same(run.Values[0], baseP) && Same(run.Values[^1], baseP));
        Check("shake: first hit one frame after the beat", Near((run.Times[1] - run.Times[0]) * Fps, 1.0, 1e-6));
        bool spacing = true;
        for (int i = 1; i < run.Times.Length - 2; i++)
            spacing &= Near((run.Times[i + 1] - run.Times[i]) * Fps, 2.0, 1e-6);
        Check("shake: then a hit every 2 frames", spacing);
        Check("shake: first hit has the full amount", Near(Math.Sqrt(Math.Pow(run.Values[1][0] - baseP[0], 2) + Math.Pow(run.Values[1][1] - baseP[1], 2)), 1.5));
        Check("shake: ends at t + duration", Near(run.Times[^1], 1.2));
        bool envelope = true;
        for (int i = 1; i <= n; i++)
        {
            double dist = Math.Sqrt(Math.Pow(run.Values[i][0] - baseP[0], 2) + Math.Pow(run.Values[i][1] - baseP[1], 2));
            envelope &= dist <= (1.5 * Math.Pow(1 - ((i - 1) / (double)n), 2)) + 1e-9;
        }
        Check("shake: offsets within the envelope", envelope);
        Check("shake: z of position untouched", run.Values.All(v => v[2] == 0.0));
        Check("shake: rotation run on z only", sh.Runs.Count == 2 && sh.Runs[1].Values.All(v => v[0] == 0 && v[1] == 0) && Same(sh.Runs[1].Values[^1], baseR));
        Check("shake: rotate 0 gives no rotation run", MotionMath.Shake(baseP, baseR, 1.0, 0.2, 1.5, 0, 1, 0, Fps, 10.0, null)!.Runs.Count == 1);

        MotionPlan again = MotionMath.Shake(baseP, baseR, 1.0, 0.2, 1.5, 0.8, 1, 0, Fps, 10.0, null)!;
        Check("shake: same seed, same shake", again.Runs[0].Values.Zip(run.Values).All(p => Same(p.First, p.Second)));
        MotionPlan other = MotionMath.Shake(baseP, baseR, 1.0, 0.2, 1.5, 0.8, 2, 0, Fps, 10.0, null)!;
        Check("shake: other seed, other shake", !other.Runs[0].Values.Zip(run.Values).All(p => Same(p.First, p.Second)));
        MotionPlan beat2 = MotionMath.Shake(baseP, baseR, 1.0, 0.2, 1.5, 0.8, 1, 1, Fps, 10.0, null)!;
        Check("shake: other beat index, other shake", !beat2.Runs[0].Values.Zip(run.Values).All(p => Same(p.First, p.Second)));

        MotionPlan cut = MotionMath.Shake(baseP, baseR, 1.0, 0.2, 1.5, 0, 1, 0, Fps, 10.0, 5 / Fps)!;
        Check("shake: cut short by the next beat", Near(cut.Runs[0].Times[^1], 1.0 + (5 / Fps)));
        Check("shake: next beat 3 frames away skips", MotionMath.Shake(baseP, baseR, 1.0, 0.2, 1.5, 0, 1, 0, Fps, 10.0, 3 / Fps) == null);
        MotionPlan atEnd = MotionMath.Shake(baseP, baseR, 1.0, 0.2, 1.5, 0, 1, 0, Fps, 1.0 + (6 / Fps), null)!;
        Check("shake: cut short by the clip end", Near(atEnd.Runs[0].Times[^1], 1.0 + (6 / Fps)));
        Check("shake: under 4 frames left is skipped", MotionMath.Shake(baseP, baseR, 1.0, 0.2, 1.5, 0, 1, 0, Fps, 1.0 + (3 / Fps), null) == null);
    }

    private static void FlashTests()
    {
        MotionPlan f = MotionMath.Flash(2.0, 0.2, [1, 1, 1], 1.0, Fps);
        MotionMove up = f.Moves[0];
        MotionMove down = f.Moves[1];
        Check("flash: alpha 0 -> 1 in 2 frames, rgb constant", Same(up.From, 1, 1, 1, 0) && Same(up.To, 1, 1, 1, 1) && Near(up.T1 - up.T0, 2 / Fps));
        Check("flash: fades out to 0 at the duration", Same(down.To, 1, 1, 1, 0) && Near(down.T1, 2.2) && down.Ease == "outQuad");
        Check("flash: too short", Throws(() => MotionMath.Flash(0, 0.05, [1, 1, 1], 1.0, Fps)));
        Check("flash: bad peak", Throws(() => MotionMath.Flash(0, 0.2, [1, 1, 1], 1.5, Fps)));
    }

    private static void RampTests()
    {
        (int steps, double[] factors) = MotionMath.Ramp(2.0, 0.25, 7, Fps);
        Check("ramp: 7 steps", steps == 7 && factors.Length == 7);
        Check("ramp: middle is the slowest and close to the target", factors[3] == factors.Min() && factors[3] < 0.26);
        Check("ramp: symmetric", Enumerable.Range(0, 7).All(i => Near(factors[i], factors[6 - i])));
        Check("ramp: ends are nearly normal", factors[0] > 0.9 && factors[6] > 0.9);
        Check("ramp: slow-mo makes the section longer", MotionMath.RampTimelineLength(2.0, factors) > 2.0);
        (_, double[] fast) = MotionMath.Ramp(2.0, 3.0, 5, Fps);
        Check("ramp: speed-up makes it shorter", MotionMath.RampTimelineLength(2.0, fast) < 2.0 && fast.Max() <= 3.0);
        Check("ramp: steps are lowered for a short ramp", MotionMath.Ramp(0.5, 0.5, 12, Fps).Steps == 5);
        Check("ramp: too short", Throws(() => MotionMath.Ramp(0.2, 0.5, 6, Fps)));
        Check("ramp: bad speed", Throws(() => MotionMath.Ramp(2.0, 0, 6, Fps)));
        Check("ramp: bad steps", Throws(() => MotionMath.Ramp(2.0, 0.5, 2, Fps)));
        double[] bounds = MotionMath.RampBounds(10.0, 2.0, 4);
        Check("ramp: bounds", Same(bounds, 10.0, 10.5, 11.0, 11.5, 12.0));
    }

    private static void StaggerWordTests()
    {
        Check("stagger forward", MotionMath.StaggerRanks(4, "forward").SequenceEqual([0, 1, 2, 3]));
        Check("stagger reverse", MotionMath.StaggerRanks(4, "reverse").SequenceEqual([3, 2, 1, 0]));
        Check("stagger center (even)", MotionMath.StaggerRanks(4, "center").SequenceEqual([2, 0, 1, 3]));
        Check("stagger center (odd)", MotionMath.StaggerRanks(5, "center").SequenceEqual([3, 1, 0, 2, 4]));
        Check("stagger edges", MotionMath.StaggerRanks(5, "edges").SequenceEqual([1, 3, 4, 2, 0]));
        Check("stagger times", Same(MotionMath.StaggerTimes(3, 1.0, 0.1, "forward"), 1.0, 1.1, 1.2));
        Check("stagger: empty", MotionMath.StaggerRanks(0, "forward").Length == 0);
        Check("stagger: bad order", Throws(() => MotionMath.StaggerRanks(3, "random")));
        Check("stagger: bad step", Throws(() => MotionMath.StaggerTimes(3, 0, -1, "forward")));

        List<(int Index, double Start, double Duration)> slots = MotionMath.WordSlots([0.0, 0.5, 1.0, 1.05], 2.0, Fps);
        Check("words: slots", slots.Select(s => s.Index).SequenceEqual([0, 1, 3]) && Near(slots[0].Duration, 0.5) && Near(slots[2].Duration, 0.95));
        Check("words: last slot runs to end", Near(slots[^1].Start + slots[^1].Duration, 2.0));
        Check("words: unsorted", Throws(() => MotionMath.WordSlots([1.0, 0.5], 2.0, Fps)));
        Check("words: end before last", Throws(() => MotionMath.WordSlots([0.0, 1.0], 1.0, Fps)));
        Check("words: empty", Throws(() => MotionMath.WordSlots([], 1.0, Fps)));
    }

    /// <summary>Numbers printed by <c>python test_motion_ref.py --golden</c>: the C# has to give the same ones.</summary>
    private static void GoldenTests()
    {
        var rng = new MotionMath.Rng(1, 0);
        Check("golden: rng", Near(rng.Next(), -0.9155330657958984) && Near(rng.Next(), 0.8461737632751465) && Near(rng.Next(), -0.01123046875));

        MotionPlan g = MotionMath.Shake([10.0, -5.0, 0.0], [0.0, 0.0, 3.0], 1.0, 0.2, 1.5, 0.8, 1, 0, Fps, 10.0, null)!;
        double[] times = [1.0, 1.0333333333333334, 1.1, 1.2];
        Check("golden: shake times", Same(g.Runs[0].Times, times));
        Check("golden: shake x", NearAll(g.Runs[0].Values.Select(v => v[0]).ToArray(), [10.0, 8.898434495849, 10.259375276505, 10.0], 1e-9));
        Check("golden: shake y", NearAll(g.Runs[0].Values.Select(v => v[1]).ToArray(), [-5.0, -3.981887314653, -4.729168934688, -5.0], 1e-9));
        Check("golden: shake rotation z", NearAll(g.Runs[1].Values.Select(v => v[2]).ToArray(), [3.0, 2.991015625, 2.962005138397, 3.0], 1e-9));

        (_, double[] factors) = MotionMath.Ramp(2.0, 0.25, 7, Fps);
        Check("golden: ramp factors", NearAll(factors, [0.9628633254634071, 0.708445350233618, 0.3911913243029749, 0.25, 0.3911913243029749, 0.7084453502336179, 0.9628633254634071], 1e-12));
        Check("golden: ramp length", Near(MotionMath.RampTimelineLength(2.0, factors), 4.003659652333028, 1e-9));
    }

    private static bool NearAll(double[] a, double[] b, double tolerance) => a.Length == b.Length && a.Zip(b).All(p => Near(p.First, p.Second, tolerance));
}
