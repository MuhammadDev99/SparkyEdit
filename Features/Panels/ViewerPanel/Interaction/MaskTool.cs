namespace SparkyEdit.ViewerPanel;

using SparkyEdit.EffectsPanel;
using SparkyEdit.TimelinePanel;
using SparkyEdit.PlaybackPipeline.GpuRendering;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Numerics;

/// <summary>
/// One mask the Mask tool shows: the mask of ONE effect of ONE selected clip as it is now (a drag in progress included), and the mapping between the clip's picture (u, v in 0..1, y down: the
/// units of the mask's centre, size and points) and the window. The shape is measured the way the shader does it (<c>SparkyMaskCoverage</c>): x is scaled by the picture's aspect, so a circle is round
/// and a rotation is a real rotation.
/// </summary>
internal sealed class MaskTarget
{
    public Clip Clip { get; }
    public int LocalFrame { get; }
    public EffectRef Fx { get; }
    public float Aspect { get; }
    public int Mode { get; }
    public bool Smooth { get; }
    public Vector2 Centre { get; }
    /// <summary>Half the size of a rectangle / ellipse, as fractions of the picture's width and height.</summary>
    public Vector2 Half { get; }
    public double RotationDegrees { get; }
    /// <summary>Corner radius of a rectangle, 0..1 of its smaller half side.</summary>
    public double Round { get; }
    public Vector2[] Points { get; }
    private readonly Homography _toWindow;
    private readonly Homography _toUv;

    private MaskTarget(Clip clip, int localFrame, EffectRef fx, float aspect, Func<string, ParamValue> value, Homography toWindow, Homography toUv)
    {
        Clip = clip;
        LocalFrame = localFrame;
        Fx = fx;
        Aspect = aspect > 0.0001f ? aspect : 1f;
        _toWindow = toWindow;
        _toUv = toUv;
        Mode = (int)Math.Round(value(EffectMask.ModeKey).X);
        Smooth = value(EffectMask.SmoothKey).X != 0.0;
        ParamValue c = value(EffectMask.Prefix + "center"), s = value(EffectMask.Prefix + "size");
        Centre = new Vector2((float)c.X, (float)c.Y);
        Half = new Vector2((float)(Math.Max(0.0, s.X) * 0.5), (float)(Math.Max(0.0, s.Y) * 0.5));
        RotationDegrees = value(EffectMask.Prefix + "rotation").X;
        Round = Math.Clamp(value(EffectMask.Prefix + "round").X, 0.0, 100.0) / 100.0;
        int maxPts = fx.DefId == SparkyEdit.RotoPanel.RotoMask.DefId ? SparkyEdit.RotoPanel.RotoMask.MaxPoints : EffectMask.MaxPoints;
        int count = Mode == EffectMask.ModeCustom ? Math.Clamp((int)Math.Round(value(EffectMask.CountKey).X), 3, maxPts) : 0;
        Points = new Vector2[count];
        for (int i = 0; i < count; i++)
        {
            ParamValue p = value(EffectMask.PointKey(i));
            Points[i] = new Vector2((float)p.X, (float)p.Y);
        }
    }

    /// <summary>The target of a picture whose four corners (top left, top right, bottom right, bottom left, window pixels) are given. Null when the picture is edge-on.</summary>
    public static MaskTarget? Make(Clip clip, int localFrame, EffectRef fx, Vector2[] frameCorners, float aspect, Func<string, ParamValue> value)
    {
        if (frameCorners.Length < 4)
            return null;
        Homography? toWindow = Homography.SquareToQuad(frameCorners[0], frameCorners[1], frameCorners[2], frameCorners[3]);
        if (toWindow is not { } forward || forward.Inverse() is not { } backward)
            return null;
        return new MaskTarget(clip, localFrame, fx, aspect, value, forward, backward);
    }

    public Vector2? Window(Vector2 uv) => _toWindow.Apply(uv.X, uv.Y);

    public Vector2? Uv(float x, float y) => _toUv.Apply(x, y);

    private double Rad => RotationDegrees * Math.PI / 180.0;

    /// <summary>Half size in "picture heights" (x scaled by the aspect): the units the shader measures the shape in.</summary>
    public Vector2 HalfA => new(Half.X * Aspect, Half.Y);

    /// <summary>A point of the shape's own frame (picture heights, before the rotation) as a point of the picture (u, v).</summary>
    public Vector2 ToUv(Vector2 local)
    {
        float cs = (float)Math.Cos(Rad), sn = (float)Math.Sin(Rad);
        return new Vector2(Centre.X + (((local.X * cs) - (local.Y * sn)) / Aspect), Centre.Y + (local.X * sn) + (local.Y * cs));
    }

    /// <summary>A point of the picture (u, v) in the shape's own frame.</summary>
    public Vector2 ToLocal(Vector2 uv)
    {
        float cs = (float)Math.Cos(Rad), sn = (float)Math.Sin(Rad);
        Vector2 p = new((uv.X - Centre.X) * Aspect, uv.Y - Centre.Y);
        return new Vector2((p.X * cs) + (p.Y * sn), (-p.X * sn) + (p.Y * cs));
    }

    /// <summary>The corner radius in picture heights.</summary>
    public float RadiusA => (float)(Round * Math.Min(HalfA.X, HalfA.Y));
}

/// <summary>A handle of a mask being dragged: what was grabbed, where, and the changes the drag has made so far.</summary>
internal sealed class MaskDrag
{
    /// <summary>The mask when the press happened (every move is worked out from this, never from the previous move).</summary>
    public MaskTarget Target { get; }
    public int Handle { get; }
    public Vector2 StartUv { get; }
    public float StartX { get; }
    public float StartY { get; }
    public bool Moved { get; set; }
    /// <summary>What the drag has changed (empty until it moved). Written as ONE undo step when the mouse is released.</summary>
    public List<(string Key, ParamValue Value)> Changes { get; set; } = [];
    /// <summary>The parameter the scrub session was begun on (its first change).</summary>
    public string? SessionKey { get; set; }

    public MaskDrag(MaskTarget target, int handle, Vector2 startUv, float startX, float startY)
    {
        Target = target;
        Handle = handle;
        StartUv = startUv;
        StartX = startX;
        StartY = startY;
    }
}

/// <summary>
/// The Mask tool of the 2D viewer. While it is on, the mask of the first masked effect of every selected clip is drawn on the picture and can be shaped by dragging: the inside moves it, the squares size it
/// (Ctrl or Alt: around the middle, Shift: keep the proportions of a rectangle / make an ellipse a circle), the knob above rotates it (Shift: 15 degrees steps), the diamond on the bottom edge rounds a rectangle's corners, every point of a Custom mask is a diamond of its own
/// (Alt+click on the picture adds a point). Every change goes through the same scrub session as a field of the Effect Controls panel, so it keys the parameter when it is animated and is one undo step.
/// The tool keeps no state: the viewer holds the <see cref="MaskTarget"/>s, the hover and the <see cref="MaskDrag"/>.
/// </summary>
internal static class MaskTool
{
    public const int NoHandle = -1;
    public const int BodyHandle = 0;
    public const int RotateHandle = 1;
    public const int RadiusHandle = 2;
    /// <summary>Size handles are SizeHandleBase + 0..7: top left, top, top right, right, bottom right, bottom, bottom left, left.</summary>
    public const int SizeHandleBase = 10;
    /// <summary>The points of a Custom mask are PointHandleBase + index.</summary>
    public const int PointHandleBase = 100;

    private static readonly int[] SignX = [-1, 0, 1, 1, 1, 0, -1, -1];
    private static readonly int[] SignY = [-1, -1, -1, 0, 1, 1, 1, 0];

    private const float MinHalf = 0.004f;
    private const float KnobDistance = 0.07f;   // how far above the top edge the rotation knob sits (picture heights)
    private const float RadiusInset = 0.05f;    // how far left of the bottom right corner the radius diamond sits (picture heights)
    private const int QuadBudget = 1500;

    private static readonly Vector4 Tint = new(0.35f, 0.85f, 1.0f, 1f);
    private static readonly Vector4 Hot = new(1f, 1f, 1f, 1f);
    private static readonly Vector4 Shadow = new(0f, 0f, 0f, 0.6f);

    // ------------------------------------------------------------------ which mask

    /// <summary>The effect whose mask the tool shows for a clip: the first one whose mask is on, else the first one that has a mask at all (so the shape buttons can switch it on). Null when none can.</summary>
    public static (ShaderEffectDefinition Def, EffectRef Ref)? PickEffect(Clip clip, Func<EffectRef, string, ParamValue> valueOf)
    {
        List<(ShaderEffectDefinition Def, EffectRef Ref)>? chain = EffectLibrary.ChainOf(clip);
        if (chain == null)
            return null;
        (ShaderEffectDefinition, EffectRef)? firstMasked = null;
        foreach ((ShaderEffectDefinition def, EffectRef fx) in chain)
        {
            if (!def.HasMask || def.IsInternal)
                continue;
            firstMasked ??= (def, fx);
            if ((int)Math.Round(valueOf(fx, EffectMask.ModeKey).X) != EffectMask.ModeOff)
                return (def, fx);
        }
        return firstMasked;
    }

    // ------------------------------------------------------------------ geometry

    /// <summary>The outline of the mask in picture units (u, v): a closed polygon. Empty when the mask is off.</summary>
    public static Vector2[] Outline(MaskTarget t)
    {
        switch (t.Mode)
        {
            case EffectMask.ModeRectangle:
            {
                Vector2 h = t.HalfA;
                float r = t.RadiusA;
                const int Steps = 6;
                (int Sx, int Sy, double From)[] corners = [(-1, -1, Math.PI), (1, -1, Math.PI * 1.5), (1, 1, 0.0), (-1, 1, Math.PI * 0.5)];
                List<Vector2> result = new(4 * (Steps + 1));
                foreach ((int sx, int sy, double from) in corners)
                {
                    if (r < 0.0005f)
                    {
                        result.Add(t.ToUv(new Vector2(sx * h.X, sy * h.Y)));
                        continue;
                    }
                    Vector2 c = new(sx * (h.X - r), sy * (h.Y - r));
                    for (int i = 0; i <= Steps; i++)
                    {
                        double a = from + (Math.PI * 0.5 * i / Steps);
                        result.Add(t.ToUv(c + new Vector2((float)Math.Cos(a) * r, (float)Math.Sin(a) * r)));
                    }
                }
                return [.. result];
            }
            case EffectMask.ModeEllipse:
            {
                const int Segments = 48;
                Vector2 h = t.HalfA;
                Vector2[] ring = new Vector2[Segments];
                for (int i = 0; i < Segments; i++)
                {
                    double a = Math.PI * 2.0 * i / Segments;
                    ring[i] = t.ToUv(new Vector2((float)Math.Cos(a) * h.X, (float)Math.Sin(a) * h.Y));
                }
                return ring;
            }
            case EffectMask.ModeCustom:
                return t.Fx.DefId == SparkyEdit.RotoPanel.RotoMask.DefId
                    ? SparkyEdit.RotoPanel.RotoMask.Outline(t.Points, t.Smooth)
                    : EffectMask.Outline(t.Points, t.Smooth);
            default:
                return [];
        }
    }

    private static Vector2 SizePoint(MaskTarget t, int i) => t.ToUv(new Vector2(SignX[i] * t.HalfA.X, SignY[i] * t.HalfA.Y));
    private static Vector2 KnobPoint(MaskTarget t) => t.ToUv(new Vector2(0f, -t.HalfA.Y - KnobDistance));
    private static Vector2 RadiusPoint(MaskTarget t) => t.ToUv(new Vector2(t.HalfA.X - t.RadiusA - RadiusInset, t.HalfA.Y));

    private static bool InsidePolygon(Vector2[] polygon, Vector2 p)
    {
        bool inside = false;
        for (int i = 0, j = polygon.Length - 1; i < polygon.Length; j = i++)
        {
            Vector2 a = polygon[i], b = polygon[j];
            if ((a.Y > p.Y) != (b.Y > p.Y) && p.X < ((b.X - a.X) * (p.Y - a.Y) / (b.Y - a.Y)) + a.X)
                inside = !inside;
        }
        return inside;
    }

    // ------------------------------------------------------------------ hit test

    private static bool Near(MaskTarget t, Vector2 uv, float x, float y, float reach)
        => t.Window(uv) is { } w && Vector2.Distance(w, new Vector2(x, y)) <= reach;

    /// <summary>What a press (or the mouse) at this window pixel would grab: the mask and the handle. Null for nothing. Handles of any mask win over the body of another.</summary>
    public static (MaskTarget Target, int Handle)? HitTest(IReadOnlyList<MaskTarget> targets, float x, float y, float scale)
    {
        float reach = 10f * scale;
        foreach (MaskTarget t in targets)
        {
            if (t.Mode is EffectMask.ModeRectangle or EffectMask.ModeEllipse)
            {
                if (Near(t, KnobPoint(t), x, y, reach))
                    return (t, RotateHandle);
                if (t.Mode == EffectMask.ModeRectangle && Near(t, RadiusPoint(t), x, y, reach))
                    return (t, RadiusHandle);
                for (int i = 0; i < 8; i++)
                {
                    if (Near(t, SizePoint(t, i), x, y, reach))
                        return (t, SizeHandleBase + i);
                }
            }
            else if (t.Mode == EffectMask.ModeCustom)
            {
                for (int i = t.Points.Length - 1; i >= 0; i--)
                {
                    if (Near(t, t.Points[i], x, y, reach))
                        return (t, PointHandleBase + i);
                }
            }
        }

        foreach (MaskTarget t in targets)
        {
            if (t.Mode == EffectMask.ModeOff || t.Uv(x, y) is not { } p)
                continue;
            bool inside = false;
            if (t.Mode == EffectMask.ModeRectangle)
            {
                Vector2 l = t.ToLocal(p);
                inside = Math.Abs(l.X) <= t.HalfA.X && Math.Abs(l.Y) <= t.HalfA.Y;
            }
            else if (t.Mode == EffectMask.ModeEllipse && t.HalfA.X > 0.0001f && t.HalfA.Y > 0.0001f)
            {
                Vector2 l = t.ToLocal(p);
                inside = ((l.X / t.HalfA.X) * (l.X / t.HalfA.X)) + ((l.Y / t.HalfA.Y) * (l.Y / t.HalfA.Y)) <= 1.0;
            }
            else if (t.Mode == EffectMask.ModeCustom && t.Points.Length >= 3)
            {
                inside = InsidePolygon(EffectMask.Outline(t.Points, t.Smooth), p);
            }
            if (inside || (t.Mode != EffectMask.ModeCustom && Near(t, t.Centre, x, y, reach * 1.2f)))
                return (t, BodyHandle);
        }
        return null;
    }

    /// <summary>The mouse cursor to show over (or while dragging) a handle.</summary>
    public static ViewerCursor CursorFor(int handle)
    {
        if (handle == RotateHandle)
            return ViewerCursor.Rotate;
        if (handle is BodyHandle or RadiusHandle || handle >= PointHandleBase)
            return ViewerCursor.Move;
        int i = handle - SizeHandleBase;
        if (i < 0 || i >= SignX.Length)
            return ViewerCursor.Arrow;
        if (SignX[i] == 0)
            return ViewerCursor.SizeNs;
        if (SignY[i] == 0)
            return ViewerCursor.SizeWe;
        return SignX[i] == SignY[i] ? ViewerCursor.SizeNwSe : ViewerCursor.SizeNeSw;
    }

    /// <summary>A hash of everything the overlay shows (so the viewer redraws it only when it changed).</summary>
    public static int Fingerprint(IReadOnlyList<MaskTarget> targets, (int ClipId, int Handle)? hover, float scale)
    {
        HashCode h = new();
        h.Add((int)MathF.Round(scale * 100f));
        h.Add(hover?.ClipId ?? -1);
        h.Add(hover?.Handle ?? NoHandle);
        foreach (MaskTarget t in targets)
        {
            h.Add(t.Clip.Id);
            h.Add(t.Mode);
            if (t.Mode == EffectMask.ModeOff)
                continue;
            for (int k = 0; k < 4; k++)
            {
                Vector2 corner = t.Window(new Vector2((k == 1 || k == 2) ? 1f : 0f, (k >= 2) ? 1f : 0f)) ?? Vector2.Zero;
                h.Add((int)MathF.Round(corner.X * 2f));
                h.Add((int)MathF.Round(corner.Y * 2f));
            }
            h.Add(Q(t.Centre.X));
            h.Add(Q(t.Centre.Y));
            h.Add(Q(t.Half.X));
            h.Add(Q(t.Half.Y));
            h.Add(Q(t.RotationDegrees * 0.01));
            h.Add(Q(t.Round));
            h.Add(t.Smooth);
            foreach (Vector2 p in t.Points)
            {
                h.Add(Q(p.X));
                h.Add(Q(p.Y));
            }
        }
        return h.ToHashCode();
    }

    private static int Q(double v) => (int)Math.Round(v * 10000.0);

    // ------------------------------------------------------------------ drag

    private static double Wrap180(double degrees)
    {
        degrees %= 360.0;
        if (degrees > 180.0)
            degrees -= 360.0;
        else if (degrees <= -180.0)
            degrees += 360.0;
        return degrees;
    }

    private static ParamValue V2(Vector2 v) => new(v.X, v.Y);

    /// <summary>
    /// What the drag changes, given the mouse as a point of the picture (u, v). Modifiers (read live, so they can be pressed and released during the drag; every move is worked out from the press):
    /// Shift locks an axis (a move of the inside or of a point), keeps the proportions of a rectangle or makes an ellipse a circle (a size handle) or snaps to 15 degrees (the knob);
    /// Ctrl or Alt sizes around the middle. Shift + Ctrl together size proportionally around the middle.
    /// </summary>
    public static List<(string Key, ParamValue Value)> Drag(MaskDrag drag, Vector2 at, bool shift, bool ctrl, bool alt)
    {
        MaskTarget t = drag.Target;
        List<(string Key, ParamValue Value)> changes = [];
        bool centre = ctrl || alt;

        if (drag.Handle >= PointHandleBase)
        {
            int index = drag.Handle - PointHandleBase;
            if (index < t.Points.Length)
            {
                if (shift)
                {
                    // slide along the axis the mouse has moved furthest on, from where the point was when it was grabbed (measured in picture heights, so the lock is true to the screen)
                    Vector2 origin = t.Points[index];
                    Vector2 move = at - origin;
                    if (Math.Abs(move.X * t.Aspect) >= Math.Abs(move.Y))
                        at = new Vector2(at.X, origin.Y);
                    else
                        at = new Vector2(origin.X, at.Y);
                }
                changes.Add((EffectMask.PointKey(index), V2(at)));
            }
            return changes;
        }

        if (drag.Handle == BodyHandle)
        {
            Vector2 move = at - drag.StartUv;
            if (shift)
            {
                if (Math.Abs(move.X * t.Aspect) >= Math.Abs(move.Y))
                    move.Y = 0f;
                else
                    move.X = 0f;
            }
            if (t.Mode == EffectMask.ModeCustom)
            {
                for (int i = 0; i < t.Points.Length; i++)
                    changes.Add((EffectMask.PointKey(i), V2(t.Points[i] + move)));
            }
            else
            {
                changes.Add((EffectMask.Prefix + "center", V2(t.Centre + move)));
            }
            return changes;
        }

        if (drag.Handle == RotateHandle)
        {
            Vector2 v = new((at.X - t.Centre.X) * t.Aspect, at.Y - t.Centre.Y);
            if (v.LengthSquared() < 1e-8f)
                return changes;
            double pointer = Math.Atan2(v.X, -v.Y) * 180.0 / Math.PI;
            double value = t.RotationDegrees + Wrap180(pointer - Wrap180(t.RotationDegrees));
            if (shift)
                value = Math.Round(value / 15.0) * 15.0;
            changes.Add((EffectMask.Prefix + "rotation", new ParamValue(value)));
            return changes;
        }

        Vector2 local = t.ToLocal(at);
        if (drag.Handle == RadiusHandle)
        {
            float smaller = Math.Min(t.HalfA.X, t.HalfA.Y);
            if (smaller < 0.0001f)
                return changes;
            float r = Math.Clamp(t.HalfA.X - RadiusInset - local.X, 0f, smaller);
            changes.Add((EffectMask.Prefix + "round", new ParamValue(Math.Round(r / smaller * 100.0, 1))));
            return changes;
        }

        int handle = drag.Handle - SizeHandleBase;
        if (handle < 0 || handle >= SignX.Length)
            return changes;

        // a side or a corner moves; the opposite one stays (Ctrl / Alt: the shape grows around its middle; Shift: the shape keeps its proportions)
        Vector2 start = t.HalfA;
        Vector2 halfA = start;
        Vector2 offset = Vector2.Zero;
        int sx = SignX[handle], sy = SignY[handle];
        if (sx != 0)
        {
            if (centre)
            {
                halfA.X = Math.Max(MinHalf, Math.Abs(local.X));
            }
            else
            {
                float fixedEdge = -sx * start.X;
                float width = Math.Max(MinHalf * 2f, sx * (local.X - fixedEdge));
                halfA.X = width * 0.5f;
                offset.X = fixedEdge + (sx * halfA.X);
            }
        }
        if (sy != 0)
        {
            if (centre)
            {
                halfA.Y = Math.Max(MinHalf, Math.Abs(local.Y));
            }
            else
            {
                float fixedEdge = -sy * start.Y;
                float height = Math.Max(MinHalf * 2f, sy * (local.Y - fixedEdge));
                halfA.Y = height * 0.5f;
                offset.Y = fixedEdge + (sy * halfA.Y);
            }
        }

        if (shift && t.Mode == EffectMask.ModeEllipse)
        {
            // an ellipse becomes a circle: both half sizes (picture heights, so it is round on screen) are the one the mouse pulled furthest; the side or corner opposite the handle stays put
            float r = Math.Max(MinHalf, Math.Max(sx != 0 ? halfA.X : 0f, sy != 0 ? halfA.Y : 0f));
            halfA = new Vector2(r, r);
            offset = Vector2.Zero;
            if (!centre)
            {
                if (sx != 0)
                    offset.X = (-sx * start.X) + (sx * r);
                if (sy != 0)
                    offset.Y = (-sy * start.Y) + (sy * r);
            }
        }
        else if (shift && start.X > 0.0001f && start.Y > 0.0001f)
        {
            // one factor for both axes: a corner follows whichever axis the mouse has pulled further, a side scales the whole shape by what it pulled
            float fx = sx != 0 ? halfA.X / start.X : 0f;
            float fy = sy != 0 ? halfA.Y / start.Y : 0f;
            float scale = Math.Max(fx, fy);
            scale = Math.Max(scale, MinHalf / Math.Min(start.X, start.Y));
            halfA = start * scale;
            offset = Vector2.Zero;
            if (!centre)
            {
                // the side or corner opposite the handle stays where it was; the axis the handle does not touch grows evenly around the middle
                if (sx != 0)
                    offset.X = sx * start.X * (scale - 1f);
                if (sy != 0)
                    offset.Y = sy * start.Y * (scale - 1f);
            }
        }
        changes.Add((EffectMask.Prefix + "size", new ParamValue((halfA.X / t.Aspect) * 2.0, halfA.Y * 2.0)));
        changes.Add((EffectMask.Prefix + "center", V2(t.ToUv(offset))));
        return changes;
    }

    // ------------------------------------------------------------------ drawing

    /// <summary>Appends the overlay of every mask: its outline and its handles (the one under the mouse is lit).</summary>
    public static void AppendQuads(List<OverlayQuad> into, IReadOnlyList<MaskTarget> targets, (int ClipId, int Handle)? hover, float scale, bool drawHandles = true)
    {
        foreach (MaskTarget t in targets)
        {
            if (into.Count > QuadBudget - 400)
                return;
            AppendTarget(into, t, hover, scale, drawHandles);
        }
    }

    private static void AppendTarget(List<OverlayQuad> into, MaskTarget t, (int ClipId, int Handle)? hover, float scale, bool drawHandles)
    {
        if (t.Mode == EffectMask.ModeOff)
            return;
        int clip = t.Clip.Id;
        bool Lit(int handle) => hover is { } hv && hv.ClipId == clip && hv.Handle == handle;

        Vector2[] outline = Outline(t);
        int step = Math.Max(1, outline.Length / 140);
        bool thin = outline.Length > 60 || !drawHandles; // a long smoothed curve or Smart Brush outline: single thin line so it stays within the quad budget
        Vector4 lineColor = !drawHandles ? BrushBgColor : Tint;
        float lineThickness = (!drawHandles ? 1.6f : 2f) * scale;
        bool skipBridges = t.Mode == EffectMask.ModeCustom && step == 1 && SparkyEdit.RotoPanel.RotoMask.HasBridges(outline);
        for (int i = 0; i < outline.Length; i += step)
        {
            int next = (i + step) < outline.Length ? (i + step) : 0;
            if (skipBridges && SparkyEdit.RotoPanel.RotoMask.IsBridgeEdge(outline, i))
                continue; // the zero width seam to a hole is not part of the border
            if (t.Window(outline[i]) is { } a && t.Window(outline[next]) is { } b)
            {
                if (!thin)
                    Line(into, a, b, 4f * scale, Shadow);
                Line(into, a, b, lineThickness, lineColor);
            }
        }

        if (!drawHandles)
            return;

        if (t.Mode == EffectMask.ModeCustom)
        {
            if (t.Smooth)
            {
                // the points the curve passes through, joined by a faint straight line so the polygon being edited is readable
                for (int i = 0; i < t.Points.Length; i++)
                {
                    if (t.Window(t.Points[i]) is { } a && t.Window(t.Points[(i + 1) % t.Points.Length]) is { } b)
                        Line(into, a, b, 1f * scale, new Vector4(Tint.X, Tint.Y, Tint.Z, 0.35f));
                }
            }
            for (int i = 0; i < t.Points.Length; i++)
            {
                if (t.Window(t.Points[i]) is { } w)
                    Diamond(into, w, 6f * scale, Lit(PointHandleBase + i));
            }
            return;
        }

        if (t.Window(t.Centre) is { } mid)
        {
            bool lit = Lit(BodyHandle);
            Line(into, mid - new Vector2(9f * scale, 0f), mid + new Vector2(9f * scale, 0f), 1.5f * scale, lit ? Hot : Tint);
            Line(into, mid - new Vector2(0f, 9f * scale), mid + new Vector2(0f, 9f * scale), 1.5f * scale, lit ? Hot : Tint);
        }

        if (t.Window(t.ToUv(new Vector2(0f, -t.HalfA.Y))) is { } stemFoot && t.Window(KnobPoint(t)) is { } knob)
        {
            Line(into, stemFoot, knob, 1.5f * scale, Tint);
            Diamond(into, knob, 6f * scale, Lit(RotateHandle));
        }
        if (t.Mode == EffectMask.ModeRectangle && t.Window(RadiusPoint(t)) is { } rp)
            Diamond(into, rp, 5f * scale, Lit(RadiusHandle));
        for (int i = 0; i < 8; i++)
        {
            if (t.Window(SizePoint(t, i)) is { } sz)
                Square(into, sz, 5f * scale, Lit(SizeHandleBase + i));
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

    private static readonly Vector4 BrushFgColor = new(0.22f, 0.92f, 0.42f, 0.85f);
    private static readonly Vector4 BrushBgColor = new(0.95f, 0.28f, 0.28f, 0.85f);
    private static readonly Vector4 EraserColor = new(0.92f, 0.92f, 0.95f, 0.9f);

    /// <summary>Draws Smart Brush strokes (green = foreground, red = background) and the live brush circle cursor.</summary>
    public static void AppendBrushOverlay(
        List<OverlayQuad> into,
        MaskTarget? target,
        IReadOnlyList<SparkyEdit.RotoPanel.BrushStroke> strokes,
        IReadOnlyList<Vector2>? activeStrokeUvs,
        bool activeIsFg,
        Vector2? cursorWindowPos,
        float brushRadiusWindowPx,
        bool brushIsFg,
        float scale,
        bool eraser = false)
    {
        if (target != null)
        {
            foreach (SparkyEdit.RotoPanel.BrushStroke s in strokes)
            {
                if (into.Count > QuadBudget - 60) break;
                DrawStroke(into, target, s.Uvs, s.IsForeground ? BrushFgColor : BrushBgColor, scale);
            }
            if (activeStrokeUvs is { Count: > 0 })
                DrawStroke(into, target, activeStrokeUvs, eraser ? EraserColor : activeIsFg ? BrushFgColor : BrushBgColor, scale);
        }

        if (cursorWindowPos is { } c && brushRadiusWindowPx > 1f && into.Count < QuadBudget - 24)
        {
            Vector4 col = eraser ? EraserColor : brushIsFg ? BrushFgColor : BrushBgColor;
            const int Segs = 20;
            for (int i = 0; i < Segs; i++)
            {
                float a0 = MathF.PI * 2f * i / Segs;
                float a1 = MathF.PI * 2f * (i + 1) / Segs;
                Vector2 p0 = c + new Vector2(MathF.Cos(a0) * brushRadiusWindowPx, MathF.Sin(a0) * brushRadiusWindowPx);
                Vector2 p1 = c + new Vector2(MathF.Cos(a1) * brushRadiusWindowPx, MathF.Sin(a1) * brushRadiusWindowPx);
                Line(into, p0, p1, 1.8f * scale, col);
            }
        }
    }

    /// <summary>The Chroma Key brushes: each stroke is a soft wide line of the brush's size (red = background, green = subject), plus the brush circle at the cursor. Window pixel positions.</summary>
    public static void AppendKeyBrushOverlay(List<OverlayQuad> into, IReadOnlyList<(Vector2[] Points, float Thickness, bool Subject)> strokes, Vector2? cursorWindowPos, float brushRadiusWindowPx, bool cursorIsSubject, float scale)
    {
        foreach ((Vector2[] pts, float thickness, bool subject) in strokes)
        {
            Vector4 col = subject ? BrushFgColor : BrushBgColor;
            col.W = 0.28f;
            if (pts.Length == 1)
            {
                Line(into, pts[0], pts[0] + new Vector2(0.5f, 0f), Math.Max(thickness, 2f), col);
                continue;
            }
            int step = Math.Max(1, pts.Length / 40);
            for (int i = 0; i + step < pts.Length; i += step)
            {
                if (into.Count > QuadBudget - 80)
                    return;
                Line(into, pts[i], pts[i + step], Math.Max(thickness, 2f), col);
            }
            Line(into, pts[^2], pts[^1], Math.Max(thickness, 2f), col);
        }

        if (cursorWindowPos is { } c && brushRadiusWindowPx > 1f && into.Count < QuadBudget - 24)
        {
            Vector4 col = cursorIsSubject ? BrushFgColor : BrushBgColor;
            const int Segs = 20;
            for (int i = 0; i < Segs; i++)
            {
                float a0 = MathF.PI * 2f * i / Segs;
                float a1 = MathF.PI * 2f * (i + 1) / Segs;
                Vector2 p0 = c + new Vector2(MathF.Cos(a0) * brushRadiusWindowPx, MathF.Sin(a0) * brushRadiusWindowPx);
                Vector2 p1 = c + new Vector2(MathF.Cos(a1) * brushRadiusWindowPx, MathF.Sin(a1) * brushRadiusWindowPx);
                Line(into, p0, p1, 1.8f * scale, col);
            }
        }
    }

    private static void DrawStroke(List<OverlayQuad> into, MaskTarget target, IReadOnlyList<Vector2> uvs, Vector4 color, float scale)
    {
        if (uvs.Count == 1)
        {
            if (target.Window(uvs[0]) is { } p)
                Quad(into, p, 3.5f * scale, color, false);
            return;
        }
        int step = Math.Max(1, uvs.Count / 24);
        for (int i = 0; i + step < uvs.Count; i += step)
        {
            if (into.Count > QuadBudget - 40) return;
            if (target.Window(uvs[i]) is { } a && target.Window(uvs[i + step]) is { } b)
                Line(into, a, b, 3.5f * scale, color);
        }
        if (uvs.Count >= 2 && target.Window(uvs[^2]) is { } lastA && target.Window(uvs[^1]) is { } lastB)
            Line(into, lastA, lastB, 3.5f * scale, color);
    }
}
