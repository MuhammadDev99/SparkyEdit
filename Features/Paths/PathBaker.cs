namespace SparkyEdit.Paths;

using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

/// <summary>How a path becomes keyframes. Frames are CLIP-LOCAL (frame 0 = the first frame of the clip).</summary>
public sealed record PathAttachOptions
{
    /// <summary>First frame of the move (clamped into the clip). Before it the object waits at the start of the path.</summary>
    public int StartFrame { get; init; }

    /// <summary>Last frame of the move; null = the last frame of the clip. After it the object stays at the end of the path.</summary>
    public int? EndFrame { get; init; }

    /// <summary>False: the path's own coordinates are the Position values (the object jumps onto the path). True: the path is an offset, the object starts where it is now and moves by what the path moves.</summary>
    public bool Relative { get; init; }

    /// <summary>Travel from the end of the path to its start.</summary>
    public bool Reverse { get; init; }

    /// <summary>How many times the path is travelled in the time given (2 = there and then again from the start; a closed path just goes round twice).</summary>
    public int Loops { get; init; } = 1;

    /// <summary>With Loops above 1: go there and back instead of jumping back to the start.</summary>
    public bool PingPong { get; init; }

    /// <summary>The pace of the whole move over time (null = constant speed along the path). Same curves as the keyframe speed curves.</summary>
    public SpeedCurve? Ease { get; init; }

    /// <summary>Also key the Rotation so the object faces where it is going: its +X side (the right edge of a flat layer) leads. 2D: Rotation Z. 3D: Rotation Y (yaw) and Rotation Z (pitch up / down); Rotation X (roll) stays as it was.</summary>
    public bool OrientToPath { get; init; }

    /// <summary>Added to the heading (degrees): turn the object so another side leads. 2D: -90 makes the TOP of a layer lead. 3D: turns the object about the vertical axis.</summary>
    public double ForwardOffsetDegrees { get; init; }

    /// <summary>True: ONE key per path point (Position, and Rotation with OrientToPath), spaced in time by the distance between the points, Linear between them: the clip moves in straight lines from point to point, so more points = a smoother curve. Ease and the tolerances are not used. False: the exact curve is walked frame by frame and simplified (see <see cref="PathBaker.Bake"/>).</summary>
    public bool KeyPerKnot { get; init; }

    /// <summary>How far (in pixels of the project's frame) the baked motion may stray from the exact curve: fewer keys for a bigger number.</summary>
    public double TolerancePixels { get; init; } = 0.25;

    /// <summary>How far (degrees) the baked heading may stray from the exact one.</summary>
    public double ToleranceDegrees { get; init; } = 0.5;
}

/// <summary>The keys a path turns into for ONE clip (clip-local frames, Linear interpolation).</summary>
public sealed record BakedPath(IReadOnlyList<Keyframe> Position, IReadOnlyList<Keyframe>? Rotation);

/// <summary>
/// Path -> keyframes. Pure maths (no clips, no undo): <see cref="PathAttach"/> is what edits clips. The path is walked frame by frame at constant speed
/// (or the Ease curve's pace), then every frame that the straight line between its neighbouring keys already hits (within the tolerance) is dropped, so a straight run is
/// two keys and a curve gets as many as it needs. Because the keys are plain Linear keys, the result keeps working with every keyframe tool (move, copy, speed curves, graph).
/// </summary>
public static class PathBaker
{
    public static BakedPath Bake(
        MotionPath path,
        PathAttachOptions options,
        int clipDuration,
        double canvasWorldW,
        double canvasWorldH,
        int canvasPixelHeight,
        bool flat,
        ParamValue basePosition,
        ParamValue baseRotation
    )
    {
        if (!path.IsValid)
            throw new ArgumentException("A path needs at least two knots.", nameof(path));
        if (clipDuration < 1)
            throw new ArgumentException("The clip has no frames.", nameof(clipDuration));

        var sampler = new PathSampler(path, canvasWorldW, canvasWorldH);
        int first = Math.Clamp(options.StartFrame, 0, clipDuration - 1);
        int last = Math.Clamp(options.EndFrame ?? (clipDuration - 1), first, clipDuration - 1);
        int count = last - first + 1;
        int loops = Math.Max(1, options.Loops);

        // 1. Walk the path: one sample per frame
        var points = new Vector3[count];
        var forward = new bool[count];
        var fractions = new double[count];
        for (int i = 0; i < count; i++)
        {
            double t = count == 1 ? 1.0 : i / (double)(count - 1);
            double progress = options.Ease != null ? options.Ease.Ease(t) : t;
            double frac = Fraction(progress, loops, options.PingPong, path.Closed, out bool goingForward);
            if (options.Reverse)
            {
                frac = 1.0 - frac;
                goingForward = !goingForward;
            }
            fractions[i] = frac;
            forward[i] = goingForward;
            points[i] = sampler.PositionAtFraction(frac);
        }

        // 2. Position values
        Vector3 start = points[0];
        var values = new Vector3[count];
        for (int i = 0; i < count; i++)
        {
            Vector3 p = points[i];
            float x = options.Relative ? (float)basePosition.X + (p.X - start.X) : p.X;
            float y = options.Relative ? (float)basePosition.Y + (p.Y - start.Y) : p.Y;
            float z = flat ? (float)basePosition.Z : (options.Relative ? (float)basePosition.Z + (p.Z - start.Z) : p.Z);
            values[i] = new Vector3(x, y, z);
        }

        double worldPerPixel = canvasPixelHeight > 0 ? canvasWorldH / canvasPixelHeight : canvasWorldH / 1080.0;
        double tolerance = Math.Max(0.0, options.TolerancePixels) * worldPerPixel;
        List<int> keep = Simplify(count, (i, j, k) =>
        {
            float u = (k - i) / (float)(j - i);
            Vector3 chord = Vector3.Lerp(values[i], values[j], u);
            return sampler.ToWorldDelta(values[k] - chord).Length();
        }, tolerance);

        var position = new List<Keyframe>(keep.Count);
        foreach (int i in keep)
            position.Add(new Keyframe(first + i, new ParamValue(values[i].X, values[i].Y, values[i].Z), Interpolation.Linear));

        // 3. Heading (optional)
        List<Keyframe>? rotation = null;
        if (options.OrientToPath)
        {
            var heading = new Vector3[count]; // X = roll (kept), Y = yaw, Z = Rotation Z
            Vector3 previous = new((float)baseRotation.X, (float)baseRotation.Y, (float)baseRotation.Z);
            bool haveHeading = false;
            for (int i = 0; i < count; i++)
            {
                Vector3? dir = sampler.WorldDirectionAt(fractions[i] * sampler.Length);
                Vector3 h = previous;
                if (dir is { } d)
                {
                    if (!forward[i])
                        d = -d;
                    h = Heading(d, flat, baseRotation, options.ForwardOffsetDegrees);
                    haveHeading = true;
                }
                // Unwrap: never jump by a whole turn between frames. The first value is the turn nearest to the rotation the clip has now.
                h.Y = Unwrap(h.Y, previous.Y);
                h.Z = Unwrap(h.Z, previous.Z);
                heading[i] = h;
                previous = h;
            }

            if (haveHeading)
            {
                List<int> keepHeading = Simplify(count, (i, j, k) =>
                {
                    float u = (k - i) / (float)(j - i);
                    Vector3 chord = Vector3.Lerp(heading[i], heading[j], u);
                    Vector3 diff = heading[k] - chord;
                    return Math.Max(Math.Abs(diff.Y), Math.Abs(diff.Z));
                }, Math.Max(0.0, options.ToleranceDegrees));

                rotation = new List<Keyframe>(keepHeading.Count);
                foreach (int i in keepHeading)
                    rotation.Add(new Keyframe(first + i, new ParamValue(baseRotation.X, heading[i].Y, heading[i].Z), Interpolation.Linear));
            }
        }

        return new BakedPath(position, rotation);
    }

    /// <summary>
    /// One key per path point instead of a walk along the curve: the stops are the knots (a closed path ends back on its first knot), the time between two stops
    /// is proportional to the world distance between them (constant speed), the keys are Linear. Reverse, Loops and PingPong repeat / flip the list of stops
    /// (an open path travelled again snaps back to its start in one frame). Orientation keys use the path's direction AT each knot.
    /// </summary>
    public static BakedPath BakeKnots(
        MotionPath path,
        PathAttachOptions options,
        int clipDuration,
        double canvasWorldW,
        double canvasWorldH,
        bool flat,
        ParamValue basePosition,
        ParamValue baseRotation
    )
    {
        if (!path.IsValid)
            throw new ArgumentException("A path needs at least two knots.", nameof(path));
        if (clipDuration < 1)
            throw new ArgumentException("The clip has no frames.", nameof(clipDuration));

        var sampler = new PathSampler(path, canvasWorldW, canvasWorldH);
        IReadOnlyList<PathKnot> knots = path.Knots;
        int n = knots.Count;

        // one pass over the path: where the stops are and which way the path points there
        var pos = new List<Vector3>(n + 1);
        var dir = new List<Vector3?>(n + 1);
        for (int i = 0; i < n; i++)
        {
            pos.Add(knots[i].Position);
            dir.Add(TangentAt(path, sampler, i));
        }
        if (path.Closed)
        {
            pos.Add(knots[0].Position);
            dir.Add(dir[0]);
        }
        if (options.Reverse)
        {
            pos.Reverse();
            dir.Reverse();
            for (int i = 0; i < dir.Count; i++)
                dir[i] = dir[i] is { } d ? (Vector3?)(-d) : null;
        }

        // the passes (Loops, PingPong): the stops of every pass in order; Snap = reached by a jump (no travel time)
        int loops = Math.Max(1, options.Loops);
        var stopPos = new List<Vector3>();
        var stopDir = new List<Vector3?>();
        var stopSnap = new List<bool>();
        for (int pass = 0; pass < loops; pass++)
        {
            bool back = options.PingPong && pass % 2 == 1;
            bool continuous = pass > 0 && (back || path.Closed); // this pass starts where the last one ended
            for (int i = 0; i < pos.Count; i++)
            {
                int at = back ? pos.Count - 1 - i : i;
                if (i == 0 && continuous)
                    continue;
                stopPos.Add(pos[at]);
                stopDir.Add(back && dir[at] is { } flip ? (Vector3?)(-flip) : (back ? null : dir[at]));
                stopSnap.Add(i == 0 && pass > 0);
            }
        }

        // time: frames proportional to the distance travelled
        int first = Math.Clamp(options.StartFrame, 0, clipDuration - 1);
        int last = Math.Clamp(options.EndFrame ?? (clipDuration - 1), first, clipDuration - 1);
        int span = last - first;
        int stops = stopPos.Count;
        var cumulative = new double[stops];
        for (int i = 1; i < stops; i++)
            cumulative[i] = cumulative[i - 1] + (stopSnap[i] ? 0.0 : sampler.ToWorldDelta(stopPos[i] - stopPos[i - 1]).Length());
        double total = cumulative[stops - 1];

        var frames = new int[stops];
        for (int i = 0; i < stops; i++)
        {
            double f = total > 1e-9 ? cumulative[i] / total : i / (double)Math.Max(1, stops - 1);
            frames[i] = first + (int)Math.Round(f * span);
        }
        // at most one key per frame: push later keys on (then earlier ones back from the end); with more stops than frames the extra stops are dropped
        var keep = new List<int>(stops);
        for (int i = 0; i < stops; i++)
            keep.Add(i);
        if (stops > span + 1)
        {
            keep.Clear();
            for (int k = 0; k <= span; k++)
                keep.Add((int)Math.Round(k * (stops - 1) / (double)Math.Max(1, span)));
            keep = keep.Distinct().ToList();
        }
        var final = new int[keep.Count];
        for (int k = 0; k < keep.Count; k++)
            final[k] = k == 0 ? frames[keep[0]] : Math.Max(frames[keep[k]], final[k - 1] + 1);
        for (int k = keep.Count - 1; k >= 0; k--)
            final[k] = Math.Min(final[k], last - (keep.Count - 1 - k));
        for (int k = 1; k < keep.Count; k++)
            final[k] = Math.Max(final[k], final[k - 1] + 1);

        // Position values
        Vector3 start = stopPos[0];
        var position = new List<Keyframe>(keep.Count);
        for (int k = 0; k < keep.Count; k++)
        {
            Vector3 p = stopPos[keep[k]];
            float x = options.Relative ? (float)basePosition.X + (p.X - start.X) : p.X;
            float y = options.Relative ? (float)basePosition.Y + (p.Y - start.Y) : p.Y;
            float z = flat ? (float)basePosition.Z : (options.Relative ? (float)basePosition.Z + (p.Z - start.Z) : p.Z);
            position.Add(new Keyframe(final[k], new ParamValue(x, y, z), Interpolation.Linear));
        }

        // Heading at every stop
        List<Keyframe>? rotation = null;
        if (options.OrientToPath)
        {
            rotation = new List<Keyframe>(keep.Count);
            Vector3 previous = new((float)baseRotation.X, (float)baseRotation.Y, (float)baseRotation.Z);
            for (int k = 0; k < keep.Count; k++)
            {
                Vector3 h = previous;
                if (stopDir[keep[k]] is { } d)
                    h = Heading(d, flat, baseRotation, options.ForwardOffsetDegrees);
                h.Y = Unwrap(h.Y, previous.Y);
                h.Z = Unwrap(h.Z, previous.Z);
                previous = h;
                rotation.Add(new Keyframe(final[k], new ParamValue(baseRotation.X, h.Y, h.Z), Interpolation.Linear));
            }
        }
        return new BakedPath(position, rotation);
    }

    /// <summary>The unit world direction the path points in at knot <paramref name="i"/> (its out handle; the last knot of an open path: its in handle reversed). Null: no direction (all on one point).</summary>
    private static Vector3? TangentAt(MotionPath path, PathSampler sampler, int i)
    {
        IReadOnlyList<PathKnot> knots = path.Knots;
        int n = knots.Count;
        PathKnot k = knots[i];
        Vector3 v;
        if (path.Closed || i < n - 1)
            v = k.HandleOut != Vector3.Zero ? k.HandleOut : knots[(i + 1) % n].Position - k.Position;
        else
            v = k.HandleIn != Vector3.Zero ? -k.HandleIn : k.Position - knots[i - 1].Position;
        Vector3 world = sampler.ToWorldDelta(v);
        float len = world.Length();
        return len < 1e-6f ? null : world / len;
    }

    /// <summary>
    /// Where on the path (0..1 of its length) the move is after <paramref name="progress"/> (0..1 of the time), for N loops. A path travelled once ends exactly at its end,
    /// a repeated one starts over (or goes back, with ping-pong) and ends exactly at the end of the last pass.
    /// </summary>
    internal static double Fraction(double progress, int loops, bool pingPong, bool closed, out bool goingForward)
    {
        goingForward = true;
        progress = Math.Clamp(progress, 0.0, 1.0);
        if (loops <= 1)
            return progress;

        double cycles = progress * loops;
        if (pingPong)
        {
            int pass = (int)Math.Floor(Math.Min(cycles, loops - 1e-9));
            double within = cycles - pass;
            goingForward = pass % 2 == 0;
            return goingForward ? within : 1.0 - within;
        }

        double frac = cycles - Math.Floor(cycles);
        if (frac <= 1e-12 && cycles > 0.0)
            frac = 1.0; // the end of a pass is the END of the path, not the start of the next one
        return frac;
    }

    /// <summary>The Rotation (X kept, Y = yaw, Z) that makes the object's +X side lead along the world direction <paramref name="d"/> (unit vector).</summary>
    internal static Vector3 Heading(Vector3 d, bool flat, ParamValue baseRotation, double forwardOffset)
    {
        double sign = ScenePolicy.RotationZClockwise ? -1.0 : 1.0; // Rotation Z + turns clockwise on screen: in the Y-up world that is a negative angle

        if (flat)
        {
            // On screen: angle of the direction, counter-clockwise from +X, turned into the Rotation Z convention
            double angle = Math.Atan2(d.Y, d.X) * 180.0 / Math.PI;
            double rz = (angle * sign) + forwardOffset;
            return new Vector3((float)baseRotation.X, (float)baseRotation.Y, (float)rz);
        }

        // 3D: the transform is Rz * Rx * Ry (Z first). Rz tips +X up or down inside the XY plane, Rx (roll) does not move +X at all, Ry then swings it about the vertical axis.
        // So elevation comes from Rotation Z and yaw from Rotation Y: dir = (cos e * cos yaw, sin e, -cos e * sin yaw)
        double elevation = Math.Asin(Math.Clamp(d.Y, -1f, 1f)) * 180.0 / Math.PI;
        double yaw = Math.Atan2(-d.Z, d.X) * 180.0 / Math.PI;
        return new Vector3((float)baseRotation.X, (float)(yaw + forwardOffset), (float)(elevation * sign));
    }

    /// <summary>The angle equal to <paramref name="value"/> (mod 360) that is nearest to <paramref name="reference"/>.</summary>
    internal static float Unwrap(float value, float reference)
    {
        double turns = Math.Round((reference - value) / 360.0);
        return (float)(value + (turns * 360.0));
    }

    /// <summary>
    /// Ramer-Douglas-Peucker over TIME: the indices (always the first and the last) that have to stay so that straight lines between them are never further than
    /// <paramref name="tolerance"/> from any dropped sample. <paramref name="error"/>(i, j, k) = how far sample k is from the straight line between samples i and j at k's time.
    /// Iterative (a long clip has thousands of samples).
    /// </summary>
    internal static List<int> Simplify(int count, Func<int, int, int, double> error, double tolerance)
    {
        var keep = new List<int>();
        if (count <= 0)
            return keep;
        if (count == 1)
        {
            keep.Add(0);
            return keep;
        }

        var kept = new bool[count];
        kept[0] = true;
        kept[count - 1] = true;
        var stack = new Stack<(int, int)>();
        stack.Push((0, count - 1));
        while (stack.Count > 0)
        {
            (int i, int j) = stack.Pop();
            if (j - i < 2)
                continue;

            double worst = -1.0;
            int worstAt = -1;
            for (int k = i + 1; k < j; k++)
            {
                double e = error(i, j, k);
                if (e > worst)
                {
                    worst = e;
                    worstAt = k;
                }
            }
            if (worst > tolerance && worstAt >= 0)
            {
                kept[worstAt] = true;
                stack.Push((i, worstAt));
                stack.Push((worstAt, j));
            }
        }

        for (int i = 0; i < count; i++)
        {
            if (kept[i])
                keep.Add(i);
        }
        return keep;
    }
}
