namespace SparkyEdit.Paths;

using System;
using System.Collections.Generic;
using System.Numerics;

/// <summary>How a knot gets its handles: Corner keeps the handles it was given (zero = a sharp corner), Smooth gets them computed from its neighbours (<see cref="MotionPath.AutoSmoothed"/>).</summary>
public enum PathKnotKind : byte
{
    Corner,
    Smooth,
}

/// <summary>
/// One point of a path. Position is in the units of the Transform "Position" parameter (X / Y: percent of the canvas width / height, Y points DOWN, Z: scene units),
/// so a path point IS the value a keyframe will hold. HandleIn / HandleOut are OFFSETS from Position (same units): the Bezier control points are
/// Position + HandleOut of this knot and Position + HandleIn of the next one. A 2D path keeps Z = 0 everywhere.
/// </summary>
public readonly record struct PathKnot(Vector3 Position, Vector3 HandleIn, Vector3 HandleOut, PathKnotKind Kind = PathKnotKind.Smooth)
{
    public static PathKnot Corner(Vector3 position) => new(position, Vector3.Zero, Vector3.Zero, PathKnotKind.Corner);

    public static PathKnot Smooth(Vector3 position) => new(position, Vector3.Zero, Vector3.Zero, PathKnotKind.Smooth);
}

/// <summary>
/// A motion path: a chain of cubic Bezier segments through <see cref="Knots"/>, open or closed. IMMUTABLE: an edit builds a new path (the same rule as ClipEffects).
/// Paths never move anything by themselves: attaching a path to a clip (see <see cref="PathAttach"/>) writes ordinary keyframes onto its Transform, so the
/// result can be edited like any other animation and does not depend on the path afterwards.
/// File format: ids, names and knot numbers are part of the project file once paths are saved: never rename, only add.
/// </summary>
public sealed record MotionPath
{
    public const int MinKnots = 2;
    public const int MaxKnots = 4096;

    public int Id { get; init; } = IdGenerator<MotionPath>.Next();
    public string Name { get; init; } = "Path";

    /// <summary>True: the path uses Z (drawn in the Scene Viewer, may move 3D clips in depth). False: a flat path of the camera viewer, Z stays 0.</summary>
    public bool Is3D { get; init; }

    /// <summary>True: the last knot connects back to the first one (a loop).</summary>
    public bool Closed { get; init; }

    public IReadOnlyList<PathKnot> Knots { get; init; } = [];

    /// <summary>Number of Bezier segments: knots - 1 for an open path, knots for a closed one.</summary>
    public int SegmentCount => Knots.Count < MinKnots ? 0 : (Closed ? Knots.Count : Knots.Count - 1);

    public bool IsValid => Knots.Count >= MinKnots;

    /// <summary>The four Bezier points of segment <paramref name="segment"/> (0 .. SegmentCount - 1), already with the handles of this path applied.</summary>
    public (Vector3 P0, Vector3 P1, Vector3 P2, Vector3 P3) Segment(int segment)
    {
        PathKnot a = Knots[segment];
        PathKnot b = Knots[(segment + 1) % Knots.Count];
        return (a.Position, a.Position + a.HandleOut, b.Position + b.HandleIn, b.Position);
    }

    public MotionPath WithKnots(IReadOnlyList<PathKnot> knots) => this with { Knots = knots };

    public MotionPath WithKnotAdded(PathKnot knot)
    {
        if (Knots.Count >= MaxKnots)
            return this;
        var list = new List<PathKnot>(Knots) { Is3D ? knot : Flatten(knot) };
        return (this with { Knots = list }).AutoSmoothed();
    }

    /// <summary>Inserts a knot so that it becomes knot number <paramref name="index"/> (0 .. Knots.Count; Knots.Count appends).</summary>
    public MotionPath WithKnotInserted(int index, PathKnot knot)
    {
        if (Knots.Count >= MaxKnots)
            return this;
        var list = new List<PathKnot>(Knots);
        list.Insert(Math.Clamp(index, 0, list.Count), Is3D ? knot : Flatten(knot));
        return (this with { Knots = list }).AutoSmoothed();
    }

    public MotionPath WithClosed(bool closed) => (this with { Closed = closed }).AutoSmoothed();

    /// <summary>Switches a knot between Smooth (handles computed) and Corner (sharp, handles zero).</summary>
    public MotionPath WithKind(int index, PathKnotKind kind)
    {
        if ((uint)index >= (uint)Knots.Count)
            return this;
        var list = new List<PathKnot>(Knots);
        list[index] = kind == PathKnotKind.Corner ? PathKnot.Corner(list[index].Position) : list[index] with { Kind = PathKnotKind.Smooth };
        return (this with { Knots = list }).AutoSmoothed();
    }

    public MotionPath WithKnotMoved(int index, Vector3 position)
    {
        if ((uint)index >= (uint)Knots.Count)
            return this;
        var list = new List<PathKnot>(Knots);
        PathKnot old = list[index];
        list[index] = old with { Position = Is3D ? position : position with { Z = 0f } };
        return (this with { Knots = list }).AutoSmoothed();
    }

    public MotionPath WithKnotRemoved(int index)
    {
        if ((uint)index >= (uint)Knots.Count)
            return this;
        var list = new List<PathKnot>(Knots);
        list.RemoveAt(index);
        return (this with { Knots = list }).AutoSmoothed();
    }

    /// <summary>The handles of a knot set by hand (a Corner stays a corner with these handles; a Smooth knot dragged by its handle becomes a Corner with a mirrored pair).</summary>
    public MotionPath WithHandles(int index, Vector3 handleIn, Vector3 handleOut, PathKnotKind kind = PathKnotKind.Corner)
    {
        if ((uint)index >= (uint)Knots.Count)
            return this;
        var list = new List<PathKnot>(Knots);
        list[index] = list[index] with { HandleIn = Is3D ? handleIn : handleIn with { Z = 0f }, HandleOut = Is3D ? handleOut : handleOut with { Z = 0f }, Kind = kind };
        return this with { Knots = list };
    }

    private static PathKnot Flatten(PathKnot k) => k with { Position = k.Position with { Z = 0f }, HandleIn = k.HandleIn with { Z = 0f }, HandleOut = k.HandleOut with { Z = 0f } };

    /// <summary>
    /// The path with the handles of every Smooth knot computed from its neighbours (a Catmull-Rom spline turned into Bezier handles: the curve flows through the
    /// knot along the line between its neighbours, handles one third of the way to them). An end knot of an open path points at its only neighbour.
    /// Corner knots keep the handles they have.
    /// </summary>
    public MotionPath AutoSmoothed()
    {
        int n = Knots.Count;
        if (n < MinKnots)
            return this;

        var list = new List<PathKnot>(n);
        for (int i = 0; i < n; i++)
        {
            PathKnot k = Knots[i];
            if (k.Kind != PathKnotKind.Smooth)
            {
                list.Add(k);
                continue;
            }

            bool hasPrev = Closed || i > 0;
            bool hasNext = Closed || i < n - 1;
            Vector3 prev = hasPrev ? Knots[(i - 1 + n) % n].Position : k.Position;
            Vector3 next = hasNext ? Knots[(i + 1) % n].Position : k.Position;

            // Direction through the knot: from the previous to the next neighbour (an end knot: towards its single neighbour)
            Vector3 along = hasPrev && hasNext ? (next - prev) / 6f : (hasNext ? (next - k.Position) / 3f : (k.Position - prev) / 3f);
            // The handle is one third of the Catmull-Rom tangent, but never longer than a third of the distance to the closer neighbour (no overshoot loops)
            float inLimit = hasPrev ? Vector3.Distance(prev, k.Position) / 3f : float.MaxValue;
            float outLimit = hasNext ? Vector3.Distance(next, k.Position) / 3f : float.MaxValue;
            Vector3 hIn = Clamp(-along, hasPrev ? inLimit : 0f);
            Vector3 hOut = Clamp(along, hasNext ? outLimit : 0f);
            if (!Is3D)
            {
                hIn = hIn with { Z = 0f };
                hOut = hOut with { Z = 0f };
            }
            list.Add(k with { HandleIn = hIn, HandleOut = hOut });
        }
        return this with { Knots = list };

        static Vector3 Clamp(Vector3 v, float max)
        {
            float len = v.Length();
            return len > max && len > 1e-9f ? v * (max / len) : v;
        }
    }

    /// <summary>A straight (or smooth) path through these points.</summary>
    public static MotionPath Through(string name, bool is3D, bool closed, IEnumerable<Vector3> points, PathKnotKind kind = PathKnotKind.Smooth)
    {
        var knots = new List<PathKnot>();
        foreach (Vector3 p in points)
            knots.Add(new PathKnot(is3D ? p : p with { Z = 0f }, Vector3.Zero, Vector3.Zero, kind));
        return new MotionPath { Name = name, Is3D = is3D, Closed = closed, Knots = knots }.AutoSmoothed();
    }
}
