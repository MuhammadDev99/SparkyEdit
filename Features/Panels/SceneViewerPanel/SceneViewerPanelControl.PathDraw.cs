namespace SparkyEdit.SceneViewerPanel;

using SparkyEdit.Paths;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Numerics;

/// <summary>
/// How the Motion Path tool DRAWS the paths in the Scene Viewer. It is the flat viewer's <see cref="PathOverlay"/> drawing, shape for shape: the same ribbon (a dark
/// edge under an amber line, with the way already travelled as a light line inside it), the same darts on every leg, the same points (a circle where the path bends, a
/// square where it does not; green first, red last, blue at the playhead; a ring round the selected ones, a halo round the hovered one), the same facing line at every key,
/// the same handles (a line and a round grip on each side, never closer to the point than <see cref="PathMinGripPixels"/>) and the same red dot where the object is now.
/// Everything is drawn in WINDOW pixels from the projected points, so it has the same size on screen wherever the camera is. Pure drawing: nothing is read from the mouse here.
/// </summary>
public sealed partial class SceneViewerPanelControl
{
    private static readonly Vector4 PathArrowColor = new(1.0f, 1.0f, 1.0f, 1.0f);
    private static readonly Vector4 PathHeadingColor = new(0.45f, 0.90f, 1.0f, 1.0f);
    private static readonly Vector4 PathKnotColor = new(1f, 1f, 1f, 1f);

    /// <summary>A handle is never shown (or grabbed) closer to its point than this many window pixels (the flat viewer's rule, <see cref="PathOverlay.MinGripPixels"/>).</summary>
    private const float PathMinGripPixels = PathOverlay.MinGripPixels;

    /// <summary>The surface's pixel scale: every size of the path drawing is multiplied by it, like in the flat viewer.</summary>
    private float PathScale => _surface.PixelScale > 0f ? _surface.PixelScale : 1f;

    // ---------------------------------------------------------------- drawing ----------------------------------------------------------------

    /// <summary>Draws the paths into the scene (the overlay geometry, on top of the pictures) and the marquee over the points.</summary>
    private void BuildPathGeometry()
    {
        if (!_pathMode)
            return;

        float scale = PathScale;
        foreach (Trail3D trail in _pathOverlay.Trails)
        {
            Clip clip = trail.Clip;
            bool three = PathThreeD(clip); // (once per clip, not once per point)
            Vector3 W(Vector3 position) => WorldOf(new ParamValue(position.X, position.Y, position.Z), three);
            Vector2? P(Vector3 position) => _cam.Project(W(position));

            DrawPathCurve(trail, W, scale);

            // an arrow in the middle of every leg, pointing the way the object goes (a dark outline under it)
            for (int i = 0; i < trail.ArrowFrom.Length; i++)
            {
                if (P(trail.ArrowFrom[i]) is not { } arrowFrom || P(trail.ArrowTo[i]) is not { } arrowTo)
                    continue;
                AppendPathArrow(arrowFrom, arrowTo, 7.5f * scale, PathEdgeColor);
                AppendPathArrow(arrowFrom, arrowTo, 5.5f * scale, PathArrowColor);
            }

            // the way the object faces at each key, longer for a bigger Scale
            for (int i = 0; i < trail.Knots.Length; i++)
            {
                Vector3 knot = W(trail.Knots[i]);
                Matrix4x4 turn = SceneMath.RotationOf(trail.Rotations[i].X, trail.Rotations[i].Y, trail.Rotations[i].Z, three);
                Vector3 facing = Vector3.TransformNormal(Vector3.UnitX, turn);
                if (facing.LengthSquared() < 1e-12f)
                    continue;
                facing = Vector3.Normalize(facing);
                float length = _cam.WorldPerPixel(knot) * 24f * trail.Reach[i] * scale;
                _geo1.Line(knot, knot + (facing * length), PathHeadingColor, 3f * scale);
            }

            // the handles of the clicked point: a line from the point to a grip on each side (drag a grip to bend the curve on that side)
            for (int i = 0; i < trail.Knots.Length; i++)
            {
                if (!trail.Editable[i] || trail.Corner[i])
                    continue; // a sharp point has no handles
                if (P(trail.Knots[i]) is not { } knotAt)
                    continue;
                Vector2? inAt = PathGripWindow(trail, i, false, scale);
                Vector2? outAt = PathGripWindow(trail, i, true, scale);
                if (inAt is { } inPoint)
                {
                    AppendPathLine(knotAt, inPoint, 2f * scale, PathHandleColor);
                    AppendPathGrip(inPoint, scale, trail.HoverIndex == i && trail.HoverKind == PathGrabKind.HandleIn);
                }
                if (outAt is { } outPoint)
                {
                    AppendPathLine(knotAt, outPoint, 2f * scale, PathHandleColor);
                    AppendPathGrip(outPoint, scale, trail.HoverIndex == i && trail.HoverKind == PathGrabKind.HandleOut);
                }
            }

            // the points
            for (int i = 0; i < trail.Knots.Length; i++)
            {
                if (P(trail.Knots[i]) is not { } c)
                    continue;
                Vector4 color = trail.AtPlayhead[i] ? PathNowColor : i == 0 ? PathStartColor : i == trail.Knots.Length - 1 ? PathEndColor : PathKnotColor;
                bool hot = trail.HoverIndex == i && trail.HoverKind == PathGrabKind.Knot;
                float half = ((trail.AtPlayhead[i] ? 9f : 8f) + (hot ? 2f : 0f)) * scale;
                if (hot)
                    AppendPathKnot(c, half + (8f * scale), PathHoverColor, trail.Round[i]); // under the pointer: a bright halo around it
                if (trail.Selected[i])
                    AppendPathKnot(c, half + (5f * scale), PathHandleColor, trail.Round[i]); // the clicked point: a ring in the handle colour
                AppendPathKnot(c, half + (2.5f * scale), PathEdgeColor, trail.Round[i]);
                AppendPathKnot(c, half, color, trail.Round[i]);
            }
        }

        // a small red dot where each object is on its path right now (the playhead), over everything else
        foreach (Trail3D trail in _pathOverlay.Trails)
        {
            bool three = PathThreeD(trail.Clip);
            if (_cam.Project(WorldOf(new ParamValue(trail.NowPoint.X, trail.NowPoint.Y, trail.NowPoint.Z), three)) is not { } c)
                continue;
            AppendPathKnot(c, 6.5f * scale, PathEdgeColor, true);
            AppendPathKnot(c, 4.5f * scale, PathNowDotColor, true);
        }

        if (_mode == Mode.PathBand && _pathBandActive)
        {
            float x0 = MathF.Min(_marqueeStart.X, _marqueeEnd.X), x1 = MathF.Max(_marqueeStart.X, _marqueeEnd.X);
            float y0 = MathF.Min(_marqueeStart.Y, _marqueeEnd.Y), y1 = MathF.Max(_marqueeStart.Y, _marqueeEnd.Y);
            _geo1.ScreenRect(x0, y0, x1, y1, new Vector4(SelectColor.X, SelectColor.Y, SelectColor.Z, 0.15f));
            _geo1.ScreenRectOutline(x0, y0, x1, y1, new Vector4(SelectColor.X, SelectColor.Y, SelectColor.Z, 0.95f), 1.5f);
        }
    }

    /// <summary>
    /// The curve of one trail: a dark edge, the amber line on it and the light line of the way already travelled inside it (the same widths as the flat viewer).
    /// The curve is projected, thinned to the points that matter (Douglas-Peucker in window pixels, every key stays) and drawn as ribbons with mitered joints.
    /// A piece that crosses the camera's near plane cannot be projected: it is drawn as a clipped world line instead, so a path never loses its ends behind the camera.
    /// </summary>
    private void DrawPathCurve(Trail3D trail, Func<Vector3, Vector3> world, float scale)
    {
        int n = trail.Curve.Length;
        if (n == 0)
            return;

        var worldCurve = new Vector3[n];
        var screen = new Vector2?[n];
        for (int i = 0; i < n; i++)
        {
            worldCurve[i] = world(trail.Curve[i]);
            screen[i] = _cam.Project(worldCurve[i]);
        }

        var keep = new bool[n];
        keep[0] = true;
        keep[n - 1] = true;
        foreach (int k in trail.KeyAt)
            keep[k] = true;
        float tolerance = 0.3f * scale;
        for (int leg = 0; leg + 1 < trail.KeyAt.Length; leg++)
            ReducePath(screen, keep, trail.KeyAt[leg], trail.KeyAt[leg + 1], tolerance);
        int travelled = Math.Min(trail.PassedSamples, n);
        if (travelled > 0)
            keep[travelled - 1] = true; // the travelled line ends exactly where the curve was last sampled before the playhead

        // the kept samples, split into runs that are all on the screen (a sample behind the camera ends a run)
        var runs = new List<List<Vector2>>();
        var passedRuns = new List<List<Vector2>>();
        var bridges = new List<(Vector3 From, Vector3 To, bool Passed)>();
        List<Vector2>? run = null, passedRun = null;
        int previous = -1;
        for (int i = 0; i < n; i++)
        {
            if (!keep[i])
                continue;
            bool passed = i < travelled;
            if (screen[i] is { } at)
            {
                if (previous >= 0 && screen[previous] == null)
                    bridges.Add((worldCurve[previous], worldCurve[i], passed));
                if (run == null)
                {
                    run = [];
                    runs.Add(run);
                }
                run.Add(at);
                if (passed)
                {
                    if (passedRun == null)
                    {
                        passedRun = [];
                        passedRuns.Add(passedRun);
                    }
                    passedRun.Add(at);
                }
            }
            else
            {
                if (previous >= 0 && screen[previous] != null)
                    bridges.Add((worldCurve[previous], worldCurve[i], passed));
                run = null;
                if (passed)
                    passedRun = null; // (a sample behind the camera past the playhead does not cut the travelled line)
            }
            previous = i;
        }
        if (travelled > 0 && passedRun != null)
        {
            Vector3 now = world(trail.NowPoint);
            if (_cam.Project(now) is { } nowAt)
                passedRun.Add(nowAt); // the point the object is at now closes the travelled line
        }

        foreach (List<Vector2> points in runs)
            AppendPathRibbon(points, 9f * scale, PathEdgeColor);
        foreach (var bridge in bridges)
            _geo1.Line(bridge.From, bridge.To, PathEdgeColor, 9f * scale);
        foreach (List<Vector2> points in runs)
            AppendPathRibbon(points, 5f * scale, PathCurveColor);
        foreach (var bridge in bridges)
            _geo1.Line(bridge.From, bridge.To, PathCurveColor, 5f * scale);
        foreach (List<Vector2> points in passedRuns)
            AppendPathRibbon(points, 3.2f * scale, PathPassedColor);
        foreach (var bridge in bridges)
        {
            if (bridge.Passed)
                _geo1.Line(bridge.From, bridge.To, PathPassedColor, 3.2f * scale);
        }
    }

    /// <summary>Douglas-Peucker between <paramref name="lo"/> and <paramref name="hi"/> on projected samples. A stretch with a sample behind the camera is kept whole.</summary>
    private static void ReducePath(Vector2?[] w, bool[] keep, int lo, int hi, float tolerance)
    {
        if (hi - lo < 2)
            return;
        for (int i = lo; i <= hi; i++)
        {
            if (w[i] == null)
            {
                for (int k = lo; k <= hi; k++)
                    keep[k] = true;
                return;
            }
        }
        Vector2 a = w[lo]!.Value;
        Vector2 d = w[hi]!.Value - a;
        float length = d.Length();
        float worst = 0f;
        int at = -1;
        for (int i = lo + 1; i < hi; i++)
        {
            Vector2 p = w[i]!.Value;
            float distance = length < 0.001f ? Vector2.Distance(p, a) : MathF.Abs((d.X * (p.Y - a.Y)) - (d.Y * (p.X - a.X))) / length;
            if (distance > worst)
            {
                worst = distance;
                at = i;
            }
        }
        if (at < 0 || worst <= tolerance)
            return;
        keep[at] = true;
        ReducePath(w, keep, lo, at, tolerance);
        ReducePath(w, keep, at, hi, tolerance);
    }

    // ---------------------------------------------------------------- handles ----------------------------------------------------------------

    /// <summary>
    /// Where the grip of one side of a point is SHOWN, in window pixels: where the handle is, but at least <see cref="PathMinGripPixels"/> from the point (same direction).
    /// A side with no length (a corner) points toward its neighbouring point. Null when the point or the handle is behind the camera.
    /// </summary>
    private Vector2? PathGripWindow(Trail3D trail, int i, bool outSide, float scale)
    {
        if (_cam.Project(PathWorld(trail.Clip, trail.Knots[i])) is not { } knot)
            return null;
        Vector3 real = outSide ? trail.HandlesOut[i] : trail.HandlesIn[i];
        float min = PathMinGripPixels * scale;
        if (_cam.Project(PathWorld(trail.Clip, real)) is { } realAt)
        {
            Vector2 d = realAt - knot;
            float length = d.Length();
            if (length >= min)
                return knot + d;
            if (length > 0.5f)
                return knot + (d / length * min);
        }

        int count = trail.Knots.Length;
        int neighbour = outSide ? i + 1 : i - 1;
        float sign = 1f;
        if (neighbour < 0 || neighbour >= count)
        {
            neighbour = outSide ? i - 1 : i + 1;
            sign = -1f;
        }
        Vector2 dir = Vector2.Zero;
        if (neighbour >= 0 && neighbour < count && _cam.Project(PathWorld(trail.Clip, trail.Knots[neighbour])) is { } neighbourAt)
            dir = (neighbourAt - knot) * sign;
        float dl = dir.Length();
        dir = dl > 0.001f ? dir / dl : (outSide ? new Vector2(1f, 0f) : new Vector2(-1f, 0f));
        return knot + (dir * min);
    }

    // ---------------------------------------------------------------- shapes (window pixels) ----------------------------------------------------------------

    /// <summary>A line through <paramref name="points"/> as a ribbon of this thickness: ONE quad per piece, neighbouring pieces share their corner on the bisector of the joint (a miter, limited on sharp turns).</summary>
    private void AppendPathRibbon(List<Vector2> points, float thickness, Vector4 color)
    {
        var p = new List<Vector2>(points.Count);
        foreach (Vector2 v in points)
        {
            if (p.Count == 0 || Vector2.DistanceSquared(p[p.Count - 1], v) > 0.01f)
                p.Add(v);
        }
        if (p.Count < 2)
            return;
        float half = thickness * 0.5f;
        var off = new Vector2[p.Count];
        for (int i = 0; i < p.Count; i++)
        {
            Vector2 before = Vector2.Normalize(i > 0 ? p[i] - p[i - 1] : p[1] - p[0]);
            Vector2 after = i + 1 < p.Count ? Vector2.Normalize(p[i + 1] - p[i]) : before;
            Vector2 nBefore = new(-before.Y, before.X);
            Vector2 nAfter = new(-after.Y, after.X);
            Vector2 m = nBefore + nAfter;
            float ml = m.Length();
            if (ml < 0.001f)
            {
                off[i] = nAfter * half; // a U-turn
                continue;
            }
            m /= ml;
            float k = MathF.Max(Vector2.Dot(m, nAfter), 0.35f);
            off[i] = m * (half / k);
        }
        for (int i = 0; i + 1 < p.Count; i++)
            _geo1.ScreenQuad(p[i] + off[i], p[i + 1] + off[i + 1], p[i + 1] - off[i + 1], p[i] - off[i], color);
    }

    /// <summary>A line of this thickness. ONE quad, a little longer at both ends so that the joints have no gaps.</summary>
    private void AppendPathLine(Vector2 a, Vector2 b, float thickness, Vector4 color)
    {
        Vector2 d = b - a;
        float length = d.Length();
        if (length < 0.001f)
            return;
        d /= length;
        Vector2 n = new Vector2(-d.Y, d.X) * (thickness * 0.5f);
        Vector2 ext = d * (thickness * 0.5f);
        Vector2 a2 = a - ext, b2 = b + ext;
        _geo1.ScreenQuad(a2 + n, b2 + n, b2 - n, a2 - n, color);
    }

    /// <summary>A dart in the middle of <paramref name="from"/> and <paramref name="to"/> pointing from the first to the second; nothing when they are the same point. ONE quad.</summary>
    private void AppendPathArrow(Vector2 from, Vector2 to, float size, Vector4 color)
    {
        Vector2 d = to - from;
        float length = d.Length();
        if (length < 0.01f)
            return;
        d /= length;
        Vector2 c = (from + to) * 0.5f;
        Vector2 n = new(-d.Y, d.X);
        Vector2 tip = c + (d * size);
        Vector2 left = c - (d * size * 0.7f) + (n * size * 0.85f);
        Vector2 notch = c - (d * size * 0.2f);
        Vector2 right = c - (d * size * 0.7f) - (n * size * 0.85f);
        _geo1.ScreenQuad(tip, right, notch, left, color);
    }

    /// <summary>The grip at the end of a handle; bigger and white, with a dark outline, while the mouse is over it.</summary>
    private void AppendPathGrip(Vector2 at, float scale, bool hot)
    {
        if (!hot)
        {
            AppendPathKnot(at, 6f * scale, PathHandleColor, true);
            return;
        }
        AppendPathKnot(at, 9f * scale, PathEdgeColor, true);
        AppendPathKnot(at, 7.5f * scale, PathHoverColor, true);
    }

    /// <summary>A point of the path: a circle (an octagon: THREE quads) where the path bends, a square (ONE quad) where it has no curve.</summary>
    private void AppendPathKnot(Vector2 c, float half, Vector4 color, bool round)
    {
        if (!round)
        {
            _geo1.ScreenQuad(c + new Vector2(-half, -half), c + new Vector2(half, -half), c + new Vector2(half, half), c + new Vector2(-half, half), color);
            return;
        }
        float r = half * 1.12f;
        Span<Vector2> v = stackalloc Vector2[8];
        for (int k = 0; k < 8; k++)
        {
            double a = (Math.PI / 8.0) + (k * Math.PI / 4.0);
            v[k] = c + (new Vector2((float)Math.Cos(a), (float)Math.Sin(a)) * r);
        }
        _geo1.ScreenQuad(v[0], v[1], v[2], v[3], color);
        _geo1.ScreenQuad(v[0], v[3], v[4], v[5], color);
        _geo1.ScreenQuad(v[0], v[5], v[6], v[7], color);
    }
}
