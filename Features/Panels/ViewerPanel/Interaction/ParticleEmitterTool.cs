namespace SparkyEdit.ViewerPanel;

using SparkyEdit.AssetPanel;
using SparkyEdit.PlaybackPipeline.GpuRendering;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Numerics;

/// <summary>One selected particle clip with the emitter as it is now (a drag in progress included) and the mapping between its picture and the window.</summary>
internal sealed class EmitterTarget
{
    public Clip Clip { get; }
    public int LocalFrame { get; }
    public ParticleSettings Look { get; }
    private readonly Homography _toWindow;
    private readonly Homography _toUnit;

    private EmitterTarget(Clip clip, int localFrame, ParticleSettings look, Homography toWindow, Homography toUnit)
    {
        Clip = clip;
        LocalFrame = localFrame;
        Look = look;
        _toWindow = toWindow;
        _toUnit = toUnit;
    }

    /// <summary>The target of a picture whose four corners (top left, top right, bottom right, bottom left, window pixels) are given. Null when the picture is edge-on (nothing to draw on).</summary>
    public static EmitterTarget? Make(Clip clip, int localFrame, Vector2[] frameCorners, ParticleSettings look)
    {
        if (frameCorners.Length < 4)
            return null;
        Homography? toWindow = Homography.SquareToQuad(frameCorners[0], frameCorners[1], frameCorners[2], frameCorners[3]);
        if (toWindow is not { } forward || forward.Inverse() is not { } backward)
            return null;
        return new EmitterTarget(clip, localFrame, look, forward, backward);
    }

    /// <summary>A point in picture units as a window pixel.</summary>
    public Vector2? Window(double px, double py) => _toWindow.Apply(px / ParticleSettings.Aspect, py);

    /// <summary>A window pixel as a point in picture units.</summary>
    public Vector2? Picture(float x, float y) => _toUnit.Apply(x, y) is { } u ? new Vector2((float)(u.X * ParticleSettings.Aspect), u.Y) : null;
}

/// <summary>A handle of an emitter being dragged: what was grabbed, where, and the emitter as the drag has shaped it so far.</summary>
internal sealed class EmitterDrag
{
    public EmitterTarget Target { get; }
    public int Handle { get; }
    /// <summary>The emitter when the press happened (every move is worked out from this, never from the previous move).</summary>
    public ParticleSettings Start { get; }
    /// <summary>The press as a point in picture units.</summary>
    public Vector2 StartPicture { get; }
    /// <summary>The press in window pixels.</summary>
    public float StartX { get; }
    public float StartY { get; }
    /// <summary>False until the mouse has really moved (a click is not a drag).</summary>
    public bool Moved { get; set; }
    /// <summary>The emitter as it is now.</summary>
    public ParticleSettings Current { get; set; }

    public EmitterDrag(EmitterTarget target, int handle, Vector2 startPicture, float startX, float startY)
    {
        Target = target;
        Handle = handle;
        Start = target.Look;
        Current = target.Look;
        StartPicture = startPicture;
        StartX = startX;
        StartY = startY;
    }
}

/// <summary>
/// The Particle tool of the 2D viewer. A particle clip is not a rectangle: it is an emitter (a point, a line, a circle, a box, a sphere or a cone) that sends particles in a
/// direction, spread over a cone. While the tool is on, the emitter of every selected particle clip is drawn on the picture and can be shaped by dragging:
/// the body moves it, the squares size it, the diamond at the end of the arrow turns the direction, the small diamonds on the cone open and close the spread.
/// All the maths is done in "picture units" (1 = the height of the clip's picture, the picture is 16 : 9), the unit the emitter settings are in.
/// The tool keeps no state: the viewer holds the <see cref="EmitterTarget"/>s, the hover and the <see cref="EmitterDrag"/> and hands them in.
/// A drag shows live (<see cref="ParticleStyling.SetLive"/>) and is written as ONE undo step on release (<see cref="ParticleStyling.CommitEmitter"/>) by the viewer.
/// </summary>
internal static class ParticleEmitterTool
{
    // ---- handle codes
    public const int NoHandle = -1;
    public const int BodyHandle = 0;
    public const int DirectionHandle = 1;
    public const int SpreadHandleA = 2;
    public const int SpreadHandleB = 3;
    /// <summary>The three grips of a cone: the width of its near end, the width of its far end, its length.</summary>
    public const int ConeBaseHandle = 4;
    public const int ConeFarHandle = 5;
    public const int ConeLengthHandle = 6;
    /// <summary>Size handles are SizeHandleBase + 0..7: top left, top, top right, right, bottom right, bottom, bottom left, left.</summary>
    public const int SizeHandleBase = 10;

    private static readonly int[] SignX = [-1, 0, 1, 1, 1, 0, -1, -1];
    private static readonly int[] SignY = [-1, -1, -1, 0, 1, 1, 1, 0];

    private const double Aspect = ParticleSettings.Aspect;
    /// <summary>Length of the direction arrow in picture units.</summary>
    private const double ArrowLength = 0.28;
    private const double MinSize = 0.01;
    private const float ConeArrowMargin = 0.1f;
    private const float ConeMinFarGrip = 0.05f;
    /// <summary>The emitters stop adding quads past this many (the renderer keeps a fixed number: the path overlay and the selection band need room too).</summary>
    private const int QuadBudget = 4096;

    private static readonly Vector4 Tint = new(1.0f, 0.66f, 0.22f, 1f);
    private static readonly Vector4 TintSoft = new(1.0f, 0.66f, 0.22f, 0.16f);
    private static readonly Vector4 Hot = new(1f, 1f, 1f, 1f);
    private static readonly Vector4 Shadow = new(0f, 0f, 0f, 0.6f);

    // ------------------------------------------------------------------ geometry of one emitter

    private static Vector2 Centre(ParticleSettings s) => new((float)(s.EmitX * Aspect), (float)s.EmitY);

    /// <summary>A circle in the picture: the Circle (Disc), the Ring and the Sphere (seen from the front) all show as one and are sized by one radius.</summary>
    private static bool IsRound(ParticleEmitterShape shape) => shape is ParticleEmitterShape.Disc or ParticleEmitterShape.Ring or ParticleEmitterShape.Sphere;

    /// <summary>Half extents of the emitter in picture units (a point has none, a line only a width, a circle a radius both ways, a cone is drawn from its own grips).</summary>
    private static Vector2 HalfSize(ParticleSettings s) => s.Shape switch
    {
        ParticleEmitterShape.Line => new Vector2((float)(s.EmitWidth * 0.5), 0f),
        ParticleEmitterShape.Disc or ParticleEmitterShape.Ring or ParticleEmitterShape.Sphere => new Vector2((float)(s.EmitWidth * 0.5), (float)(s.EmitWidth * 0.5)),
        ParticleEmitterShape.Box => new Vector2((float)(s.EmitWidth * 0.5), (float)(s.EmitHeight * 0.5)),
        _ => Vector2.Zero,
    };

    /// <summary>Which of the eight size handles an emitter shape has.</summary>
    private static bool HasSizeHandle(ParticleEmitterShape shape, int i) => shape switch
    {
        ParticleEmitterShape.Line => i is 3 or 7,
        ParticleEmitterShape.Disc or ParticleEmitterShape.Ring or ParticleEmitterShape.Sphere => i is 1 or 3 or 5 or 7,
        ParticleEmitterShape.Box => true,
        _ => false,          // (a point has nothing to size, a cone has its own three grips)
    };

    /// <summary>A direction in degrees (0 = up, 90 = right) as a unit vector of the picture (y down).</summary>
    private static Vector2 Along(double degrees)
    {
        double r = degrees * Math.PI / 180.0;
        return new Vector2((float)Math.Sin(r), (float)-Math.Cos(r));
    }

    /// <summary>The angle (degrees, 0 = up, 90 = right) of a vector of the picture.</summary>
    private static double AngleOf(Vector2 v) => Math.Atan2(v.X, -v.Y) * 180.0 / Math.PI;

    private static double Wrap180(double degrees)
    {
        degrees %= 360.0;
        if (degrees > 180.0)
            degrees -= 360.0;
        else if (degrees <= -180.0)
            degrees += 360.0;
        return degrees;
    }

    /// <summary>How long the arrow is. A cone is drawn along the arrow, so its arrow reaches a little past the far end (the two grips never sit on top of each other).</summary>
    private static float ArrowLen(ParticleSettings s)
        => s.Shape == ParticleEmitterShape.Cone ? Math.Max((float)ArrowLength, (float)s.EmitHeight + ConeArrowMargin) : (float)ArrowLength;

    private static Vector2 DirectionTip(ParticleSettings s) => Centre(s) + (Along(s.Direction) * ArrowLen(s));

    private static Vector2 SpreadPoint(ParticleSettings s, bool second)
    {
        double half = s.Spread * 0.5;
        return Centre(s) + (Along(s.Direction + (second ? half : -half)) * (ArrowLen(s) * 0.8f));
    }

    // ---- the cone: near circle on the centre, far circle Length along the direction (all in picture units, y down)
    private static Vector2 ConeAxis(ParticleSettings s) => Along(s.Direction);
    private static Vector2 ConeSide(ParticleSettings s) => Along(s.Direction + 90.0);
    private static Vector2 ConeFarCentre(ParticleSettings s) => Centre(s) + (ConeAxis(s) * (float)s.EmitHeight);
    private static Vector2 ConeBasePoint(ParticleSettings s) => Centre(s) + (ConeSide(s) * (float)(s.EmitWidth * 0.5));
    /// <summary>The far-width grip sits on the far rim, but at least a little off the axis, so a pointed cone still has a grip to pull open that does not hide the length grip.</summary>
    private static Vector2 ConeFarPoint(ParticleSettings s) => ConeFarCentre(s) + (ConeSide(s) * Math.Max((float)(s.EmitTopWidth * 0.5), ConeMinFarGrip));
    private static Vector2 ConeLengthPoint(ParticleSettings s) => ConeFarCentre(s);

    /// <summary>Is a point of the picture inside the cone (as seen from the side)?</summary>
    private static bool InsideCone(ParticleSettings s, Vector2 p)
    {
        Vector2 d = p - Centre(s);
        double along = Vector2.Dot(d, ConeAxis(s));
        double length = Math.Max(s.EmitHeight, 1e-6);
        if (along < 0 || along > length)
            return false;
        double radius = (s.EmitWidth * 0.5) + (((s.EmitTopWidth - s.EmitWidth) * 0.5) * (along / length));
        return Math.Abs(Vector2.Dot(d, ConeSide(s))) <= Math.Max(radius, 0.01);
    }

    private static Vector2 SizePoint(ParticleSettings s, int i)
    {
        Vector2 half = HalfSize(s);
        return Centre(s) + new Vector2(SignX[i] * half.X, SignY[i] * half.Y);
    }

    // ------------------------------------------------------------------ hit test

    private static float Distance(Vector2 a, Vector2 b) => Vector2.Distance(a, b);

    private static float DistanceToSegment(Vector2 p, Vector2 a, Vector2 b)
    {
        Vector2 ab = b - a;
        float len2 = ab.LengthSquared();
        if (len2 < 1e-9f)
            return Distance(p, a);
        float t = Math.Clamp(Vector2.Dot(p - a, ab) / len2, 0f, 1f);
        return Distance(p, a + (ab * t));
    }

    /// <summary>What a press (or the mouse) at this window pixel would grab: the target and the handle. Null for nothing. Handles of any emitter win over the body of another.</summary>
    public static (EmitterTarget Target, int Handle)? HitTest(IReadOnlyList<EmitterTarget> targets, float x, float y, float scale)
    {
        float reach = 10f * scale;
        // 1. handles of any emitter win over the body of another
        foreach (EmitterTarget t in targets)
        {
            ParticleSettings s = t.Look;
            if (s.Shape == ParticleEmitterShape.Cone)
            {
                // the length grip is tested before the far-width grip: a pointed cone puts them close together
                if (Near(t, ConeLengthPoint(s), x, y, reach))
                    return (t, ConeLengthHandle);
                if (Near(t, ConeFarPoint(s), x, y, reach))
                    return (t, ConeFarHandle);
                if (Near(t, ConeBasePoint(s), x, y, reach))
                    return (t, ConeBaseHandle);
            }
            if (Near(t, DirectionTip(s), x, y, reach))
                return (t, DirectionHandle);
            if (Near(t, SpreadPoint(s, false), x, y, reach))
                return (t, SpreadHandleA);
            if (Near(t, SpreadPoint(s, true), x, y, reach))
                return (t, SpreadHandleB);
            for (int i = 0; i < 8; i++)
            {
                if (HasSizeHandle(s.Shape, i) && Near(t, SizePoint(s, i), x, y, reach))
                    return (t, SizeHandleBase + i);
            }
        }

        // 2. the body: inside the shape, or near the centre mark (a point and a line are thin: the centre and the line itself count)
        foreach (EmitterTarget t in targets)
        {
            ParticleSettings s = t.Look;
            Vector2 c = Centre(s);
            if (Near(t, c, x, y, reach * 1.2f))
                return (t, BodyHandle);

            Vector2? at = t.Picture(x, y);
            Vector2 half = HalfSize(s);
            if (at is not { } p)
                continue;
            switch (s.Shape)
            {
                case ParticleEmitterShape.Box:
                    if (Math.Abs(p.X - c.X) <= half.X && Math.Abs(p.Y - c.Y) <= half.Y)
                        return (t, BodyHandle);
                    break;
                case ParticleEmitterShape.Disc:
                case ParticleEmitterShape.Ring:
                case ParticleEmitterShape.Sphere:
                    if (Distance(p, c) <= half.X)
                        return (t, BodyHandle);
                    break;
                case ParticleEmitterShape.Cone:
                    if (InsideCone(s, p))
                        return (t, BodyHandle);
                    break;
                case ParticleEmitterShape.Line:
                    if (t.Window(c.X - half.X, c.Y) is { } a && t.Window(c.X + half.X, c.Y) is { } b
                        && DistanceToSegment(new Vector2(x, y), a, b) <= 8f * scale)
                        return (t, BodyHandle);
                    break;
            }
        }
        return null;
    }

    private static bool Near(EmitterTarget t, Vector2 picturePoint, float x, float y, float reach)
        => t.Window(picturePoint.X, picturePoint.Y) is { } w && Distance(w, new Vector2(x, y)) <= reach;

    /// <summary>The mouse cursor to show over (or while dragging) a handle.</summary>
    public static ViewerCursor CursorFor(int handle)
    {
        if (handle == BodyHandle)
            return ViewerCursor.Move;
        if (handle is DirectionHandle or SpreadHandleA or SpreadHandleB)
            return ViewerCursor.Rotate;
        if (handle is ConeBaseHandle or ConeFarHandle or ConeLengthHandle)
            return ViewerCursor.Move;
        if (handle >= SizeHandleBase)
        {
            int i = handle - SizeHandleBase;
            if (i < 0 || i >= SignX.Length)
                return ViewerCursor.Arrow;
            if (SignX[i] == 0)
                return ViewerCursor.SizeNs;
            if (SignY[i] == 0)
                return ViewerCursor.SizeWe;
            return SignX[i] == SignY[i] ? ViewerCursor.SizeNwSe : ViewerCursor.SizeNeSw;
        }
        return ViewerCursor.Arrow;
    }

    /// <summary>A hash of everything the overlay shows (so the viewer redraws it only when it changed).</summary>
    public static int Fingerprint(IReadOnlyList<EmitterTarget> targets, (int ClipId, int Handle)? hover, float scale)
    {
        HashCode h = new();
        h.Add((int)MathF.Round(scale * 100f));
        h.Add(hover?.ClipId ?? -1);
        h.Add(hover?.Handle ?? NoHandle);
        foreach (EmitterTarget t in targets)
        {
            h.Add(t.Clip.Id);
            // where the picture is in the window (its four corners)
            for (int k = 0; k < 4; k++)
            {
                Vector2 corner = t.Window((k == 1 || k == 2) ? Aspect : 0.0, (k >= 2) ? 1.0 : 0.0) ?? Vector2.Zero;
                h.Add((int)MathF.Round(corner.X * 2f));
                h.Add((int)MathF.Round(corner.Y * 2f));
            }
            ParticleSettings s = t.Look;
            h.Add((int)s.Shape);
            h.Add(Q(s.EmitX));
            h.Add(Q(s.EmitY));
            h.Add(Q(s.EmitWidth));
            h.Add(Q(s.EmitHeight));
            h.Add(Q(s.EmitTopWidth));
            h.Add(Q(s.Direction * 0.01));
            h.Add(Q(s.Spread * 0.01));
        }
        return h.ToHashCode();
    }

    private static int Q(double v) => (int)Math.Round(v * 10000.0);

    // ------------------------------------------------------------------ drag

    /// <summary>The emitter a drag has made so far, given the mouse as a point in picture units (Shift snaps / locks an axis, Alt sizes a box around its middle).</summary>
    public static ParticleSettings Drag(EmitterDrag drag, Vector2 at, bool shift, bool alt) => Shaped(drag, at, shift, alt).Sanitized();

    private static ParticleSettings Shaped(EmitterDrag d, Vector2 at, bool shift, bool alt)
    {
        ParticleSettings s = d.Start;
        Vector2 c0 = Centre(s);

        if (d.Handle == BodyHandle)
        {
            Vector2 move = at - d.StartPicture;
            if (shift)
            {
                if (Math.Abs(move.X) >= Math.Abs(move.Y))
                    move.Y = 0f;
                else
                    move.X = 0f;
            }
            Vector2 c = c0 + move;
            return s with { EmitX = c.X / Aspect, EmitY = c.Y };
        }

        if (d.Handle == DirectionHandle)
        {
            Vector2 v = at - c0;
            if (v.LengthSquared() < 1e-8f)
                return s;
            double angle = AngleOf(v);
            if (shift)
                angle = Math.Round(angle / 15.0) * 15.0;
            return s with { Direction = angle };
        }

        if (d.Handle is SpreadHandleA or SpreadHandleB)
        {
            Vector2 v = at - c0;
            if (v.LengthSquared() < 1e-8f)
                return s;
            double off = Math.Abs(Wrap180(AngleOf(v) - s.Direction)); // 0..180 away from the arrow
            double spread = off * 2.0;
            if (shift)
                spread = Math.Round(spread / 5.0) * 5.0;
            return s with { Spread = spread };
        }

        if ((d.Handle is ConeBaseHandle or ConeFarHandle or ConeLengthHandle) && s.Shape == ParticleEmitterShape.Cone)
        {
            Vector2 axis = ConeAxis(s), side = ConeSide(s);
            switch (d.Handle)
            {
                case ConeBaseHandle:
                    return s with { EmitWidth = Math.Max(MinSize, Math.Abs(Vector2.Dot(at - c0, side)) * 2.0) };
                case ConeFarHandle:
                {
                    double width = Math.Abs(Vector2.Dot(at - ConeFarCentre(s), side)) * 2.0;
                    if (shift && width < 0.04)
                        width = 0.0;          // Shift pulls it to a point
                    return s with { EmitTopWidth = width };
                }
                default:
                    return s with { EmitHeight = Math.Max(MinSize, Vector2.Dot(at - c0, axis)) };
            }
        }

        if (d.Handle >= SizeHandleBase)
        {
            int i = d.Handle - SizeHandleBase;
            switch (s.Shape)
            {
                case ParticleEmitterShape.Line:
                    return s with { EmitWidth = Math.Max(MinSize, Math.Abs(at.X - c0.X) * 2.0) };
                case ParticleEmitterShape.Disc:
                case ParticleEmitterShape.Ring:
                case ParticleEmitterShape.Sphere:
                    return s with { EmitWidth = Math.Max(MinSize, Distance(at, c0) * 2.0) };
                case ParticleEmitterShape.Box:
                    return SizedBox(s, c0, i, at, alt);
            }
        }
        return s;
    }

    /// <summary>A box handle moves its side (or corner); the opposite side stays, or with Alt the box grows around its middle.</summary>
    private static ParticleSettings SizedBox(ParticleSettings s, Vector2 c0, int i, Vector2 at, bool aroundMiddle)
    {
        double width = s.EmitWidth, height = s.EmitHeight, cx = c0.X, cy = c0.Y;
        double halfW = s.EmitWidth * 0.5, halfH = s.EmitHeight * 0.5;
        int sx = SignX[i], sy = SignY[i];

        if (sx != 0)
        {
            if (aroundMiddle)
            {
                width = Math.Max(MinSize, Math.Abs(at.X - c0.X) * 2.0);
            }
            else
            {
                double fixedEdge = c0.X - (sx * halfW);
                width = Math.Max(MinSize, Math.Abs(at.X - fixedEdge));
                cx = (fixedEdge + (fixedEdge + (sx * width))) * 0.5;
            }
        }
        if (sy != 0)
        {
            if (aroundMiddle)
            {
                height = Math.Max(MinSize, Math.Abs(at.Y - c0.Y) * 2.0);
            }
            else
            {
                double fixedEdge = c0.Y - (sy * halfH);
                height = Math.Max(MinSize, Math.Abs(at.Y - fixedEdge));
                cy = (fixedEdge + (fixedEdge + (sy * height))) * 0.5;
            }
        }
        return s with { EmitWidth = width, EmitHeight = height, EmitX = cx / Aspect, EmitY = cy };
    }

    // ------------------------------------------------------------------ drawing

    /// <summary>Appends the overlay of every emitter: its shape, the cone of the particles, the arrow of the direction and the handles (the one under the mouse is lit).</summary>
    public static void AppendQuads(List<OverlayQuad> into, IReadOnlyList<EmitterTarget> targets, (int ClipId, int Handle)? hover, float scale)
    {
        foreach (EmitterTarget t in targets)
        {
            if (into.Count > QuadBudget - 150)
                return;
            AppendTarget(into, t, hover, scale);
        }
    }

    private static void AppendTarget(List<OverlayQuad> into, EmitterTarget t, (int ClipId, int Handle)? hover, float scale)
    {
        ParticleSettings s = t.Look;
        Vector2 c = Centre(s);
        Vector2 half = HalfSize(s);
        int clip = t.Clip.Id;
        bool Lit(int handle) => hover is { } hv && hv.ClipId == clip && hv.Handle == handle;

        // the cone: two edges and a soft fill (a wide cone only gets the edges)
        float len = ArrowLen(s);
        double half2 = s.Spread * 0.5;
        if (t.Window(c.X, c.Y) is { } centreWindow)
        {
            Vector2? left = Window(t, c + (Along(s.Direction - half2) * len));
            Vector2? right = Window(t, c + (Along(s.Direction + half2) * len));
            Vector2? middle = Window(t, c + (Along(s.Direction) * (len / (float)Math.Max(0.35, Math.Cos(Math.Min(half2, 69.0) * Math.PI / 180.0)))));
            if (s.Spread > 0.5 && half2 < 85.0 && left is { } l && right is { } r && middle is { } m)
                into.Add(new OverlayQuad(centreWindow, l, m, r, TintSoft.X, TintSoft.Y, TintSoft.Z, TintSoft.W));
            if (left is { } le)
            {
                Line(into, centreWindow, le, 4f * scale, Shadow);
                Line(into, centreWindow, le, 1.5f * scale, Tint);
            }
            if (right is { } ri)
            {
                Line(into, centreWindow, ri, 4f * scale, Shadow);
                Line(into, centreWindow, ri, 1.5f * scale, Tint);
            }
            // the arc between the edges
            int steps = (int)Math.Clamp(Math.Ceiling(s.Spread / 12.0), 2, 30);
            Vector2? previous = null;
            for (int i = 0; i <= steps; i++)
            {
                double a = s.Direction - half2 + (s.Spread * i / steps);
                Vector2? p = Window(t, c + (Along(a) * len));
                if (previous is { } from && p is { } to)
                    Line(into, from, to, 1.5f * scale, new Vector4(Tint.X, Tint.Y, Tint.Z, 0.7f));
                previous = p;
            }

            // the arrow of the direction
            if (Window(t, DirectionTip(s)) is { } tip)
            {
                Line(into, centreWindow, tip, 5f * scale, Shadow);
                Line(into, centreWindow, tip, 2.5f * scale, Lit(DirectionHandle) ? Hot : Tint);
                Diamond(into, tip, 7f * scale, Lit(DirectionHandle));
            }
        }

        // the shape
        switch (s.Shape)
        {
            case ParticleEmitterShape.Box:
                Polyline(into, t, scale,
                    [new Vector2(c.X - half.X, c.Y - half.Y), new Vector2(c.X + half.X, c.Y - half.Y), new Vector2(c.X + half.X, c.Y + half.Y), new Vector2(c.X - half.X, c.Y + half.Y)], true);
                break;
            case ParticleEmitterShape.Disc:
            case ParticleEmitterShape.Ring:
            case ParticleEmitterShape.Sphere:
            {
                const int Segments = 36;
                Vector2[] ring = new Vector2[Segments];
                for (int i = 0; i < Segments; i++)
                {
                    double a = Math.PI * 2.0 * i / Segments;
                    ring[i] = c + new Vector2((float)Math.Cos(a) * half.X, (float)Math.Sin(a) * half.X);
                }
                Polyline(into, t, scale, ring, true);
                break;
            }
            case ParticleEmitterShape.Line:
                Polyline(into, t, scale, [new Vector2(c.X - half.X, c.Y), new Vector2(c.X + half.X, c.Y)], false);
                break;
            case ParticleEmitterShape.Cone:
            {
                // the outline seen from the side: near rim, far rim, the two walls
                Vector2 side = ConeSide(s), far = ConeFarCentre(s);
                float r0 = (float)(s.EmitWidth * 0.5), r1 = (float)(s.EmitTopWidth * 0.5);
                Polyline(into, t, scale, [c - (side * r0), c + (side * r0), far + (side * r1), far - (side * r1)], true);
                break;
            }
        }
        if (s.Shape == ParticleEmitterShape.Sphere)
        {
            // a ball is told from a flat circle by a second ring (its equator)
            const int Segments = 36;
            Vector2[] equator = new Vector2[Segments];
            for (int i = 0; i < Segments; i++)
            {
                double a = Math.PI * 2.0 * i / Segments;
                equator[i] = c + new Vector2((float)Math.Cos(a) * half.X, (float)Math.Sin(a) * half.X * 0.35f);
            }
            Polyline(into, t, scale, equator, true);
        }

        // the centre mark (the grip of the body)
        if (t.Window(c.X, c.Y) is { } mid)
        {
            bool lit = Lit(BodyHandle);
            Square(into, mid, 6f * scale, lit);
            Line(into, mid - new Vector2(10f * scale, 0f), mid + new Vector2(10f * scale, 0f), 1.5f * scale, lit ? Hot : Tint);
            Line(into, mid - new Vector2(0f, 10f * scale), mid + new Vector2(0f, 10f * scale), 1.5f * scale, lit ? Hot : Tint);
        }

        // the spread grips (small diamonds on the cone) and the size grips (squares)
        for (int second = 0; second < 2; second++)
        {
            int code = second == 0 ? SpreadHandleA : SpreadHandleB;
            if (Window(t, SpreadPoint(s, second == 1)) is { } sp)
                Diamond(into, sp, 5f * scale, Lit(code));
        }
        for (int i = 0; i < 8; i++)
        {
            if (HasSizeHandle(s.Shape, i) && Window(t, SizePoint(s, i)) is { } sz)
                Square(into, sz, 5f * scale, Lit(SizeHandleBase + i));
        }
        if (s.Shape == ParticleEmitterShape.Cone)
        {
            if (Window(t, ConeBasePoint(s)) is { } bp)
                Square(into, bp, 5f * scale, Lit(ConeBaseHandle));
            if (Window(t, ConeFarPoint(s)) is { } fp)
                Square(into, fp, 5f * scale, Lit(ConeFarHandle));
            if (Window(t, ConeLengthPoint(s)) is { } lp)
                Square(into, lp, 5f * scale, Lit(ConeLengthHandle));
        }
    }

    private static Vector2? Window(EmitterTarget t, Vector2 picture) => t.Window(picture.X, picture.Y);

    private static void Polyline(List<OverlayQuad> into, EmitterTarget t, float scale, Vector2[] points, bool closed)
    {
        int count = closed ? points.Length : points.Length - 1;
        for (int i = 0; i < count; i++)
        {
            Vector2 a = points[i], b = points[(i + 1) % points.Length];
            if (t.Window(a.X, a.Y) is { } wa && t.Window(b.X, b.Y) is { } wb)
            {
                Line(into, wa, wb, 4f * scale, Shadow);
                Line(into, wa, wb, 2f * scale, Tint);
            }
        }
    }

    private static void Line(List<OverlayQuad> into, Vector2 a, Vector2 b, float thickness, Vector4 color)
    {
        Vector2 d = b - a;
        float len = d.Length();
        if (len < 0.01f)
            return;
        Vector2 n = new Vector2(-d.Y, d.X) / len * (thickness * 0.5f);
        into.Add(new OverlayQuad(a + n, b + n, b - n, a - n, color.X, color.Y, color.Z, color.W));
    }

    private static void Square(List<OverlayQuad> into, Vector2 c, float half, bool lit)
    {
        Quad(into, c, half + (1.5f * (half / 5f)), Shadow, false);
        Quad(into, c, half, lit ? Hot : Tint, false);
    }

    private static void Diamond(List<OverlayQuad> into, Vector2 c, float r, bool lit)
    {
        Quad(into, c, r + (1.5f * (r / 5f)), Shadow, true);
        Quad(into, c, r, lit ? Hot : Tint, true);
    }

    private static void Quad(List<OverlayQuad> into, Vector2 c, float r, Vector4 color, bool diamond)
    {
        if (diamond)
        {
            into.Add(new OverlayQuad(new Vector2(c.X, c.Y - r), new Vector2(c.X + r, c.Y), new Vector2(c.X, c.Y + r), new Vector2(c.X - r, c.Y), color.X, color.Y, color.Z, color.W));
            return;
        }
        into.Add(new OverlayQuad(new Vector2(c.X - r, c.Y - r), new Vector2(c.X + r, c.Y - r), new Vector2(c.X + r, c.Y + r), new Vector2(c.X - r, c.Y + r), color.X, color.Y, color.Z, color.W));
    }
}
