namespace SparkyEdit.ScriptPanel.Api;

using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>An eased move of one parameter, written with <c>EffectHandle.Animate</c>. Times are seconds from the START OF THE CLIP.</summary>
internal sealed record MotionMove(string Effect, string Param, double T0, double[] From, double T1, double[] To, string Ease);

/// <summary>A plain value written once (not animated), for example the angle of a motion blur.</summary>
internal sealed record MotionSet(string Effect, string Param, double[] Values);

/// <summary>A polyline of keys written in one go with straight lines between them (the shake). Times are seconds from the START OF THE CLIP.</summary>
internal sealed record MotionRun(string Effect, string Param, double[] Times, double[][] Values);

/// <summary>What one motion writes: eased moves, plain values, polylines. Built by <see cref="MotionMath"/>, written by <see cref="MotionApi"/>.</summary>
internal sealed class MotionPlan
{
    public List<MotionMove> Moves { get; } = [];
    public List<MotionSet> Sets { get; } = [];
    public List<MotionRun> Runs { get; } = [];
}

/// <summary>The error a bad argument to a motion gives (the message is written for the AI that wrote the script).</summary>
internal sealed class MotionException(string message) : ArgumentException(message);

/// <summary>
/// The PLANNING half of <c>Sparky.Motion</c>: which keyframes each move writes, from plain numbers (clip-local seconds, the values read from the clip, the frame rate).
/// No editor types, so <c>--recipes-test</c> can check it without a project. Mirrors <c>Dev/Reference/motion_ref.py</c> line by line: change the maths there first.
/// </summary>
internal static class MotionMath
{
    /// <summary>The shortest segment the engine can key (two keys need at least one frame between them; two frames keep it visible).</summary>
    public const int MinFrames = 2;

    private static readonly Dictionary<string, (double X, double Y)> Directions = new()
    {
        ["left"] = (-1.0, 0.0),
        ["right"] = (1.0, 0.0),
        ["top"] = (0.0, -1.0),
        ["up"] = (0.0, -1.0),
        ["bottom"] = (0.0, 1.0),
        ["down"] = (0.0, 1.0),
    };

    public static readonly string[] StaggerOrders = ["forward", "reverse", "center", "edges"];

    /// <summary>Seconds to whole frames, rounded like <c>ApiUtil.ToFrames</c> (banker's rounding, the same as Python's round()).</summary>
    public static int Frames(double seconds, double fps) => (int)Math.Round(seconds * fps);

    private static double MinSeconds(double fps) => MinFrames / fps;

    private static void CheckDuration(string name, double duration, double fps, int framesNeeded = MinFrames)
    {
        if (!double.IsFinite(duration) || (duration * fps) < framesNeeded - 1e-9)
            throw new MotionException($"{name}: a duration of {duration:0.###}s is too short, it needs at least {framesNeeded} frames ({framesNeeded / fps:0.000}s at {fps:0.###} fps).");
    }

    private static void CheckBase(string name, double[] values)
    {
        if (values == null || values.Length != 3 || values.Any(static v => !double.IsFinite(v)))
            throw new MotionException($"{name}: internal error, the base value needs 3 finite numbers.");
    }

    private static double[] Copy(double[] values) => (double[])values.Clone();

    private static double[] Times(double[] values, double factor) => values.Select(v => v * factor).ToArray();

    // ------------------------------------------------------------------ punch in

    /// <summary>Scale jumps from the base to base * amount and (settle) comes back: 30 % of the time for the hit (outExpo), the rest to settle (inOutCubic).</summary>
    public static MotionPlan PunchIn(double[] baseScale, double at, double amount, double duration, bool settle, double fps)
    {
        CheckBase("PunchIn", baseScale);
        if (!double.IsFinite(amount) || amount <= 0)
            throw new MotionException("PunchIn: amount is a factor above 0 (1.15 = 15 % bigger).");

        double[] peak = Times(baseScale, amount);
        var plan = new MotionPlan();
        if (!settle)
        {
            CheckDuration("PunchIn", duration, fps);
            plan.Moves.Add(new MotionMove("transform", "scale", at, Copy(baseScale), at + duration, peak, "outExpo"));
            return plan;
        }

        CheckDuration("PunchIn", duration, fps, 2 * MinFrames);
        double up = Math.Min(Math.Max(MinSeconds(fps), 0.3 * duration), duration - MinSeconds(fps));
        plan.Moves.Add(new MotionMove("transform", "scale", at, Copy(baseScale), at + up, peak, "outExpo"));
        plan.Moves.Add(new MotionMove("transform", "scale", at + up, Copy(peak), at + duration, Copy(baseScale), "inOutCubic"));
        return plan;
    }

    // ------------------------------------------------------------------ pop / slam

    /// <summary>Scale 0 to the base with an overshoot (outBack) while the opacity fades up in the first 40 % of the time.</summary>
    public static MotionPlan PopIn(double[] baseScale, double baseOpacity, double at, double duration, double fps)
    {
        CheckBase("PopIn", baseScale);
        CheckDuration("PopIn", duration, fps);
        double fade = Math.Max(MinSeconds(fps), 0.4 * duration);
        var plan = new MotionPlan();
        plan.Moves.Add(new MotionMove("transform", "scale", at, [0.0, 0.0, 0.0], at + duration, Copy(baseScale), "outBack"));
        plan.Moves.Add(new MotionMove("opacity", "opacity", at, [0.0], at + fade, [baseOpacity], "outQuad"));
        return plan;
    }

    /// <summary>Starts big (base * fromFactor) and slams down to the base with outExpo; the opacity is up after 2 frames.</summary>
    public static MotionPlan SlamIn(double[] baseScale, double baseOpacity, double at, double fromFactor, double duration, double fps)
    {
        CheckBase("SlamIn", baseScale);
        CheckDuration("SlamIn", duration, fps);
        if (!double.IsFinite(fromFactor) || fromFactor <= 0)
            throw new MotionException("SlamIn: from is a factor above 0 (1.6 = starts 60 % bigger).");

        var plan = new MotionPlan();
        plan.Moves.Add(new MotionMove("transform", "scale", at, Times(baseScale, fromFactor), at + duration, Copy(baseScale), "outExpo"));
        plan.Moves.Add(new MotionMove("opacity", "opacity", at, [0.0], at + Math.Min(duration, MinSeconds(fps)), [baseOpacity], "linear"));
        return plan;
    }

    // ------------------------------------------------------------------ slide / whip

    private static (double X, double Y) Direction(string name, string? direction)
    {
        string key = new((direction ?? string.Empty).ToLowerInvariant().Where(char.IsLetter).ToArray());
        if (!Directions.TryGetValue(key, out (double X, double Y) d))
            throw new MotionException($"{name}: unknown direction '{direction}'. Use left, right, top or bottom: it is where the clip comes FROM (in) or goes TO (out).");
        return d;
    }

    /// <summary>Position moves between the base and base + distance (percent of the picture) toward the named side. In: from the side to the base; out: the other way.</summary>
    public static MotionPlan Slide(bool entering, double[] basePos, double at, double duration, string direction, double distance, string? ease, double fps)
    {
        string name = entering ? "SlideIn" : "SlideOut";
        CheckBase(name, basePos);
        CheckDuration(name, duration, fps);
        if (!double.IsFinite(distance) || distance <= 0)
            throw new MotionException($"{name}: distance is a percent of the picture size above 0 (110 = fully off screen).");

        (double dx, double dy) = Direction(name, direction);
        double[] off = [basePos[0] + (dx * distance), basePos[1] + (dy * distance), basePos[2]];
        string chosen = string.IsNullOrWhiteSpace(ease) ? (entering ? "outCubic" : "inCubic") : ease;
        var plan = new MotionPlan();
        plan.Moves.Add(entering
            ? new MotionMove("transform", "position", at, off, at + duration, Copy(basePos), chosen)
            : new MotionMove("transform", "position", at, Copy(basePos), at + duration, off, chosen));
        return plan;
    }

    /// <summary>A very fast slide (outExpo in, inExpo out) with a directional motion blur that is strongest while it moves.</summary>
    public static MotionPlan WhipPan(bool entering, double[] basePos, double at, double duration, string direction, double distance, double blur, double fps)
    {
        MotionPlan plan = Slide(entering, basePos, at, duration, direction, distance, entering ? "outExpo" : "inExpo", fps);
        if (!double.IsFinite(blur) || blur < 0 || blur > 100)
            throw new MotionException("WhipPan: blur is 0 to 100 (40 = a strong smear, 0 = none).");
        if (blur > 0)
        {
            (double dx, _) = Direction("WhipPan", direction);
            plan.Sets.Add(new MotionSet("motionblur", "angle", [dx != 0.0 ? 0.0 : 90.0]));
            string ease = entering ? "outExpo" : "inExpo";
            plan.Moves.Add(entering
                ? new MotionMove("motionblur", "amount", at, [blur], at + duration, [0.0], ease)
                : new MotionMove("motionblur", "amount", at, [0.0], at + duration, [blur], ease));
        }
        return plan;
    }

    // ------------------------------------------------------------------ shake

    /// <summary>Tiny deterministic generator (32-bit LCG): the same numbers in C# and Python, so a shake is repeatable.</summary>
    internal struct Rng
    {
        private uint _s;

        public Rng(int seed, int index)
        {
            _s = unchecked(((uint)seed * 2654435761u) + ((uint)index * 40503u) + 12345u);
        }

        /// <summary>-1 up to just under 1.</summary>
        public double Next()
        {
            _s = unchecked((_s * 1664525u) + 1013904223u);
            return (((_s >> 8) / 16777216.0) * 2.0) - 1.0;
        }
    }

    /// <summary>
    /// One hit: a key on the base at the beat, the full hit one frame later, then a rattle every 2 frames, back and forth, fading with (1 - u)^2,
    /// and a last key exactly on the base at the end. The hit is cut short by the next beat (<paramref name="nextGap"/>) and by the end of the clip.
    /// Returns null when less than 4 frames are left (a hit needs the base key, one hit and the end key).
    /// </summary>
    public static MotionPlan? Shake(double[] basePos, double[] baseRot, double t, double duration, double amount, double rotate, int seed, int index,
        double fps, double clipDuration, double? nextGap)
    {
        CheckBase("ShakeOnBeats", basePos);
        CheckBase("ShakeOnBeats", baseRot);
        double d = duration;
        if (nextGap.HasValue)
            d = Math.Min(d, nextGap.Value);
        d = Math.Min(d, clipDuration - t);
        int total = Frames(d, fps);
        if (total < 2 * MinFrames)
            return null;

        int f0 = Frames(t, fps);
        int n = (total - 1) / 2; // hits, at f0 + 1, f0 + 3, f0 + 5 ...
        var rng = new Rng(seed, index);
        var times = new List<double> { f0 / fps };
        var pos = new List<double[]> { Copy(basePos) };
        var rot = new List<double[]> { Copy(baseRot) };
        for (int i = 1; i <= n; i++)
        {
            double u = (i - 1) / (double)n;
            double env = (1.0 - u) * (1.0 - u);
            double dx = rng.Next();
            double dy = rng.Next();
            double r = rng.Next();
            double length = Math.Sqrt((dx * dx) + (dy * dy));
            if (length < 1e-3)
            {
                dx = 1.0;
                dy = 0.0;
                length = 1.0;
            }
            dx /= length;
            dy /= length;
            double sign = i % 2 == 1 ? 1.0 : -1.0;
            pos.Add([basePos[0] + (sign * amount * env * dx), basePos[1] + (sign * amount * env * dy), basePos[2]]);
            rot.Add([baseRot[0], baseRot[1], baseRot[2] + (sign * rotate * env * r)]);
            times.Add((f0 + (2 * i) - 1) / fps);
        }
        times.Add((f0 + total) / fps);
        pos.Add(Copy(basePos));
        rot.Add(Copy(baseRot));

        var plan = new MotionPlan();
        plan.Runs.Add(new MotionRun("transform", "position", [.. times], [.. pos]));
        if (rotate > 0)
            plan.Runs.Add(new MotionRun("transform", "rotation", [.. times], [.. rot]));
        return plan;
    }

    // ------------------------------------------------------------------ flash

    /// <summary>A coloured flash: the Solid Color effect's alpha goes 0 to peak in 2 frames, then fades back to 0 (outQuad). <paramref name="rgbLinear"/> is linear light, as colour parameters store it.</summary>
    public static MotionPlan Flash(double at, double duration, double[] rgbLinear, double peak, double fps)
    {
        CheckDuration("FlashCut", duration, fps, 2 * MinFrames);
        if (!double.IsFinite(peak) || peak <= 0 || peak > 1)
            throw new MotionException("FlashCut: peak is how strong the flash gets, above 0 and at most 1.");

        double attack = MinSeconds(fps);
        double r = rgbLinear[0];
        double g = rgbLinear[1];
        double b = rgbLinear[2];
        var plan = new MotionPlan();
        plan.Moves.Add(new MotionMove("solidcolor", "color", at, [r, g, b, 0.0], at + attack, [r, g, b, peak], "linear"));
        plan.Moves.Add(new MotionMove("solidcolor", "color", at + attack, [r, g, b, peak], at + duration, [r, g, b, 0.0], "outQuad"));
        return plan;
    }

    // ------------------------------------------------------------------ speed ramp

    /// <summary>
    /// Pieces of equal SOURCE length with speeds that follow a smooth dip (or rise) to <paramref name="speed"/> in the middle: factor = 1 + (speed - 1) * sin^2(pi * u).
    /// Every piece is at least 3 frames long before it changes speed, so the step count may come out lower than asked.
    /// </summary>
    public static (int Steps, double[] Factors) Ramp(double duration, double speed, int steps, double fps)
    {
        if (!double.IsFinite(speed) || speed <= 0)
            throw new MotionException("SpeedRamp: speed is a factor above 0 (0.25 = quarter speed in the middle, 2 = twice as fast).");
        if (steps < 3 || steps > 12)
            throw new MotionException("SpeedRamp: steps is 3 to 12.");

        steps = Math.Min(steps, (int)Math.Floor(duration * fps / 3.0));
        if (steps < 3)
            throw new MotionException($"SpeedRamp: {duration:0.###}s is too short for a ramp at {fps:0.###} fps (it needs at least 9 frames).");

        var factors = new double[steps];
        for (int i = 0; i < steps; i++)
        {
            double u = (i + 0.5) / steps;
            double bell = Math.Pow(Math.Sin(Math.PI * u), 2.0);
            factors[i] = 1.0 + ((speed - 1.0) * bell);
        }
        return (steps, factors);
    }

    /// <summary>The piece boundaries on the timeline before anything changes speed: steps + 1 times from <paramref name="at"/> to at + duration.</summary>
    public static double[] RampBounds(double at, double duration, int steps)
    {
        var bounds = new double[steps + 1];
        for (int i = 0; i <= steps; i++)
            bounds[i] = at + (duration * i / steps);
        return bounds;
    }

    /// <summary>How long the ramp section takes on the timeline afterwards (everything behind it moves by the difference).</summary>
    public static double RampTimelineLength(double duration, double[] factors)
    {
        double each = duration / factors.Length;
        return factors.Sum(f => each / f);
    }

    // ------------------------------------------------------------------ stagger / words

    /// <summary>Which place in the line each clip takes: 0 goes first. forward, reverse, center (middle first) or edges (outside first).</summary>
    public static int[] StaggerRanks(int count, string? order)
    {
        if (count < 0)
            throw new MotionException("Stagger: count cannot be negative.");

        string key = new((order ?? string.Empty).ToLowerInvariant().Where(char.IsLetter).ToArray());
        switch (key)
        {
            case "forward":
                return Enumerable.Range(0, count).ToArray();
            case "reverse":
                return Enumerable.Range(0, count).Select(i => count - 1 - i).ToArray();
            case "center":
            case "edges":
                double mid = (count - 1) / 2.0;
                int[] byDistance = Enumerable.Range(0, count).OrderBy(i => Math.Abs(i - mid)).ThenBy(i => i).ToArray(); // OrderBy is stable
                var rank = new int[count];
                for (int r = 0; r < count; r++)
                    rank[byDistance[r]] = key == "center" ? r : count - 1 - r;
                return rank;
            default:
                throw new MotionException($"Stagger: unknown order '{order}'. Use {string.Join(", ", StaggerOrders)}.");
        }
    }

    public static double[] StaggerTimes(int count, double start, double step, string? order)
    {
        if (!double.IsFinite(step) || step < 0)
            throw new MotionException("Stagger: step is the delay between two clips in seconds (0 or more).");
        return StaggerRanks(count, order).Select(r => start + (r * step)).ToArray();
    }

    /// <summary>(word index, start, duration) for KineticWords: a word is on screen from its time to the next one (the last until <paramref name="end"/>). Slots under 3 frames are dropped.</summary>
    public static List<(int Index, double Start, double Duration)> WordSlots(IReadOnlyList<double> times, double end, double fps)
    {
        if (times.Count == 0)
            throw new MotionException("KineticWords: give at least one time.");
        for (int i = 1; i < times.Count; i++)
        {
            if (!(times[i] > times[i - 1]))
                throw new MotionException("KineticWords: the times have to be increasing.");
        }
        if (!(end > times[^1]))
            throw new MotionException("KineticWords: end has to be after the last time.");

        var slots = new List<(int, double, double)>();
        for (int i = 0; i < times.Count; i++)
        {
            double e = i + 1 < times.Count ? times[i + 1] : end;
            if (((e - times[i]) * fps) >= 3 - 1e-9)
                slots.Add((i, times[i], e - times[i]));
        }
        return slots;
    }
}
