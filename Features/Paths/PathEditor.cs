namespace SparkyEdit.Paths;

using SparkyEdit.PlaybackPipeline.GpuRendering;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using System;
using System.Collections.Generic;
using System.Numerics;

/// <summary>Where the canvas sits inside the window (window pixels) and the mapping between a window pixel and a flat Position value (percent of the canvas, Y down, Z = 0).</summary>
public readonly record struct PathCanvas(double Left, double Top, double Width, double Height)
{
    private static double YSign => ScenePolicy.PositionYPointsDown ? 1.0 : -1.0;

    public Vector2 ToWindow(Vector3 position)
        => new((float)(Left + ((position.X * ScenePolicy.PositionPercentOfCanvas / 100.0) + 0.5) * Width),
               (float)(Top + ((position.Y * YSign * ScenePolicy.PositionPercentOfCanvas / 100.0) + 0.5) * Height));

    public Vector3 FromWindow(Vector2 pixel)
        => new((float)(((pixel.X - Left) / Math.Max(1.0, Width) - 0.5) * 100.0 / ScenePolicy.PositionPercentOfCanvas),
               (float)(((pixel.Y - Top) / Math.Max(1.0, Height) - 0.5) * 100.0 / ScenePolicy.PositionPercentOfCanvas * YSign),
               0f);
}

/// <summary>
/// The state of the path being drawn in the 2D viewer, and everything the mouse does to it: click on empty space adds a knot at the end, click on the curve inserts one,
/// drag a knot to move it, drag a handle to bend the curve, Alt+click a knot to switch Smooth / Corner, click the first knot of an open path to close the loop.
/// Pure maths on window pixels (no Avalonia, no GPU): the viewer feeds it pixels and draws <see cref="AppendQuads"/>.
/// </summary>
public sealed class PathEditor
{
    private enum Grab { None, Knot, HandleIn, HandleOut }

    private const int CurveSteps = 24;

    private static readonly Vector4 CurveColor = new(1.0f, 0.72f, 0.20f, 0.95f);
    private static readonly Vector4 HandleColor = new(0.55f, 0.85f, 1.0f, 0.95f);
    private static readonly Vector4 KnotColor = new(1f, 1f, 1f, 1f);
    private static readonly Vector4 StartColor = new(0.30f, 0.90f, 0.45f, 1f);
    private static readonly Vector4 EndColor = new(1.0f, 0.35f, 0.35f, 1f);
    private static readonly Vector4 SelectedColor = new(0.27f, 0.62f, 1.0f, 1f);
    private static readonly Vector4 Outline = new(0f, 0f, 0f, 0.85f);

    private Grab _grab;
    private Vector2 _pressAt;
    private int _selectedBeforePress = -1;
    private bool _moved;

    public MotionPath Path { get; private set; } = new() { Name = "Path", Is3D = false };

    public int Selected { get; private set; } = -1;

    public PathCanvas Canvas { get; set; }

    /// <summary>Counts every change that alters what is drawn (the viewer redraws its overlay when it changes).</summary>
    public int Version { get; private set; }

    public bool IsDragging => _grab != Grab.None;

    public bool HasPath => Path.Knots.Count > 0;

    public void Clear()
    {
        Path = new MotionPath { Name = "Path", Is3D = false };
        Selected = -1;
        _grab = Grab.None;
        Version++;
    }

    public void ToggleClosed()
    {
        if (Path.Knots.Count < 3)
            return;
        Path = Path.WithClosed(!Path.Closed);
        Version++;
    }

    public void RemoveSelected()
    {
        if (Selected < 0)
            return;
        Path = Path.WithKnotRemoved(Selected);
        if (Path.Knots.Count < 3)
            Path = Path.WithClosed(false);
        Selected = Math.Min(Selected, Path.Knots.Count - 1);
        Version++;
    }

    /// <summary>A mouse press (window pixels, <paramref name="scale"/> = the surface's pixel scale). Always consumed: in path mode a click never picks a picture.</summary>
    public void Press(Vector2 pixel, float scale, bool alt)
    {
        if (scale <= 0f)
            scale = 1f;
        _pressAt = pixel;
        _moved = false;
        _selectedBeforePress = Selected;
        _grab = Grab.None;
        IReadOnlyList<PathKnot> knots = Path.Knots;

        // 1. the handles of the selected knot
        if (Selected >= 0 && Selected < knots.Count)
        {
            PathKnot k = knots[Selected];
            if (Vector2.Distance(pixel, Canvas.ToWindow(k.Position + k.HandleOut)) <= 8f * scale && k.HandleOut != Vector3.Zero)
            {
                _grab = Grab.HandleOut;
                return;
            }
            if (Vector2.Distance(pixel, Canvas.ToWindow(k.Position + k.HandleIn)) <= 8f * scale && k.HandleIn != Vector3.Zero)
            {
                _grab = Grab.HandleIn;
                return;
            }
        }

        // 2. a knot (the last one drawn wins where they overlap)
        for (int i = knots.Count - 1; i >= 0; i--)
        {
            if (Vector2.Distance(pixel, Canvas.ToWindow(knots[i].Position)) > 9f * scale)
                continue;
            if (alt)
            {
                Path = Path.WithKind(i, knots[i].Kind == PathKnotKind.Corner ? PathKnotKind.Smooth : PathKnotKind.Corner);
                Selected = i;
                Version++;
                return;
            }
            Selected = i;
            _grab = Grab.Knot;
            Version++;
            return;
        }

        // 3. the curve: a new knot on it
        if (TryHitSegment(pixel, 7f * scale, out int segment, out Vector3 onCurve))
        {
            int at = segment + 1;
            Path = Path.WithKnotInserted(at, PathKnot.Smooth(onCurve));
            Selected = Math.Min(at, Path.Knots.Count - 1);
            _grab = Grab.Knot;
            Version++;
            return;
        }

        // 4. empty space: a new knot at the end
        Path = Path.WithKnotAdded(PathKnot.Smooth(Canvas.FromWindow(pixel)));
        Selected = Path.Knots.Count - 1;
        _grab = Grab.Knot;
        Version++;
    }

    public void Drag(Vector2 pixel, float scale)
    {
        if (_grab == Grab.None)
            return;
        if (scale <= 0f)
            scale = 1f;
        if (!_moved && Vector2.Distance(pixel, _pressAt) < 3f * scale)
            return;
        _moved = true;

        Vector3 p = Canvas.FromWindow(pixel);
        if (_grab == Grab.Knot)
        {
            Path = Path.WithKnotMoved(Selected, p);
        }
        else if (Selected >= 0 && Selected < Path.Knots.Count)
        {
            Vector3 offset = p - Path.Knots[Selected].Position;
            Path = _grab == Grab.HandleOut ? Path.WithHandles(Selected, -offset, offset) : Path.WithHandles(Selected, offset, -offset);
        }
        Version++;
    }

    /// <summary>The mouse was taken away (capture lost, Esc): the grab ends, nothing else changes.</summary>
    public void Cancel() => _grab = Grab.None;

    /// <summary>The button is up. A plain click (no move) on the first knot of an open path with three or more knots closes the loop.</summary>
    public void Release()
    {
        if (_grab == Grab.Knot && !_moved && Selected == 0 && _selectedBeforePress > 0 && !Path.Closed && Path.Knots.Count >= 3)
        {
            Path = Path.WithClosed(true);
            Version++;
        }
        _grab = Grab.None;
    }

    private bool TryHitSegment(Vector2 pixel, float radius, out int segment, out Vector3 point)
    {
        segment = -1;
        point = default;
        float best = radius;
        for (int s = 0; s < Path.SegmentCount; s++)
        {
            (Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3) = Path.Segment(s);
            Vector3 prev = p0;
            for (int i = 1; i <= CurveSteps; i++)
            {
                Vector3 cur = Bezier(p0, p1, p2, p3, i / (float)CurveSteps);
                Vector2 a = Canvas.ToWindow(prev), b = Canvas.ToWindow(cur);
                Vector2 ab = b - a;
                float len2 = ab.LengthSquared();
                float t = len2 < 1e-6f ? 0f : Math.Clamp(Vector2.Dot(pixel - a, ab) / len2, 0f, 1f);
                float d = Vector2.Distance(pixel, a + ab * t);
                if (d < best)
                {
                    best = d;
                    segment = s;
                    point = Vector3.Lerp(prev, cur, t);
                }
                prev = cur;
            }
        }
        return segment >= 0;
    }

    private static Vector3 Bezier(Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3, float t)
    {
        float u = 1f - t;
        return (u * u * u * p0) + (3f * u * u * t * p1) + (3f * u * t * t * p2) + (t * t * t * p3);
    }

    // ---------------------------------------------------------------- drawing ----------------------------------------------------------------

    /// <summary>The curve, the knots and the handles of the selected knot, as overlay quads (window pixels).</summary>
    public void AppendQuads(List<OverlayQuad> into, float scale)
    {
        if (scale <= 0f)
            scale = 1f;
        IReadOnlyList<PathKnot> knots = Path.Knots;
        if (knots.Count == 0)
            return;

        // the curve (a dark line under a bright one: readable on any picture)
        for (int s = 0; s < Path.SegmentCount; s++)
        {
            (Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3) = Path.Segment(s);
            Vector2 prev = Canvas.ToWindow(p0);
            for (int i = 1; i <= CurveSteps; i++)
            {
                Vector2 cur = Canvas.ToWindow(Bezier(p0, p1, p2, p3, i / (float)CurveSteps));
                AppendLine(into, prev, cur, 4f * scale, Outline);
                prev = cur;
            }
        }
        for (int s = 0; s < Path.SegmentCount; s++)
        {
            (Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3) = Path.Segment(s);
            Vector2 prev = Canvas.ToWindow(p0);
            for (int i = 1; i <= CurveSteps; i++)
            {
                Vector2 cur = Canvas.ToWindow(Bezier(p0, p1, p2, p3, i / (float)CurveSteps));
                AppendLine(into, prev, cur, 2f * scale, CurveColor);
                prev = cur;
            }
        }

        // the handles of the selected knot
        if (Selected >= 0 && Selected < knots.Count)
        {
            PathKnot k = knots[Selected];
            Vector2 centre = Canvas.ToWindow(k.Position);
            foreach (Vector3 h in new[] { k.HandleIn, k.HandleOut })
            {
                if (h == Vector3.Zero)
                    continue;
                Vector2 end = Canvas.ToWindow(k.Position + h);
                AppendLine(into, centre, end, 1.5f * scale, HandleColor);
                AppendSquare(into, end, 4f * scale, HandleColor, true);
            }
        }

        // the knots (diamond = Corner, square = Smooth); the first is green, the last red, the selected one blue
        for (int i = 0; i < knots.Count; i++)
        {
            Vector4 color = i == Selected ? SelectedColor : i == 0 ? StartColor : i == knots.Count - 1 && !Path.Closed ? EndColor : KnotColor;
            AppendSquare(into, Canvas.ToWindow(knots[i].Position), 6.5f * scale, Outline, knots[i].Kind == PathKnotKind.Corner);
            AppendSquare(into, Canvas.ToWindow(knots[i].Position), 4.5f * scale, color, knots[i].Kind == PathKnotKind.Corner);
        }
    }

    private static void AppendSquare(List<OverlayQuad> into, Vector2 c, float half, Vector4 color, bool diamond)
    {
        if (diamond)
        {
            half *= 1.35f;
            into.Add(new OverlayQuad(c + new Vector2(0, -half), c + new Vector2(half, 0), c + new Vector2(0, half), c + new Vector2(-half, 0), color.X, color.Y, color.Z, color.W));
            return;
        }
        into.Add(new OverlayQuad(c + new Vector2(-half, -half), c + new Vector2(half, -half), c + new Vector2(half, half), c + new Vector2(-half, half), color.X, color.Y, color.Z, color.W));
    }

    private static void AppendLine(List<OverlayQuad> into, Vector2 a, Vector2 b, float thickness, Vector4 color)
    {
        Vector2 d = b - a;
        float length = d.Length();
        if (length < 0.001f)
            return;
        d /= length;
        Vector2 n = new Vector2(-d.Y, d.X) * (thickness * 0.5f);
        Vector2 ext = d * (thickness * 0.5f);
        Vector2 a2 = a - ext, b2 = b + ext;
        into.Add(new OverlayQuad(a2 + n, b2 + n, b2 - n, a2 - n, color.X, color.Y, color.Z, color.W));
    }
}
