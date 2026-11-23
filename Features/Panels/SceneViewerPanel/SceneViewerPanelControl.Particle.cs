namespace SparkyEdit.SceneViewerPanel;

using SparkyEdit.AssetPanel;
using SparkyEdit.PlaybackPipeline.GpuRendering;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.ViewerPanel;
using System;
using System.Collections.Generic;
using System.Numerics;

/// <summary>
/// Particle mode of the scene viewer (the Particle button of the toolbar, key J like the Camera Viewer's Particle tool).
/// A particle clip is NOT a rectangle: it is an emitter (a point, a line, a circle, a box, a sphere or a cone) that sends particles in a direction, spread over a cone.
/// While the mode is on, the blue picture rectangle of a selected particle clip is replaced by the emitter itself, drawn in the 3D world with the clip's own Transform:
/// the body (centre square) moves it, the squares on the axes size it (a box and a sphere have six, a circle four, a line two; a cone has three of its own: near width, far width, length), the square at the end of the arrow turns the direction,
/// the two small squares on the cone open and close the spread. Shift snaps (15 degrees / 5 degrees) or locks an axis, Alt sizes a box around its middle, Esc leaves the mode.
/// All the maths is done in the emitter's LOCAL space (1 unit = one frame height, origin = the middle of the picture, +X right, +Y up, +Z towards the viewer),
/// the space <see cref="ParticleSimulation3D"/> works in: the mouse ray is carried into it with the inverse of <see cref="RenderLayer.ParticleWorld"/>.
/// A drag shows live (<see cref="ParticleStyling.SetLive"/>) and is written as ONE undo step on release (<see cref="ParticleStyling.CommitEmitter"/>).
/// </summary>
public sealed partial class SceneViewerPanelControl
{
    private const int EmitNoHandle = -1;
    private const int EmitBody = 0;
    private const int EmitDirection = 1;
    private const int EmitSpreadA = 2;
    private const int EmitSpreadB = 3;
    /// <summary>The three grips of a cone: the width of its near end, the width of its far end, its length.</summary>
    private const int EmitConeBase = 4;
    private const int EmitConeFar = 5;
    private const int EmitConeLength = 6;
    /// <summary>Size handles are EmitSizeBase + 0..5: +X, -X, +Y, -Y, +Z, -Z (the emitter's own axes).</summary>
    private const int EmitSizeBase = 10;

    private const double EmitAspect = ParticleSettings.Aspect;
    private const float EmitArrowLength = 0.28f;
    private const double EmitMinSize = 0.01;
    private const float EmitConeArrowMargin = 0.1f;
    private const float EmitConeMinFarGrip = 0.05f;

    private static readonly Vector3[] EmitAxes = [Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, -Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ];
    private static readonly Vector4 EmitTint = new(1.0f, 0.66f, 0.22f, 1f);

    private bool _particleMode;
    private EmitterDrag3D? _emitDrag;
    private (int ClipId, int Handle)? _emitHover;

    /// <summary>A drag of an emitter handle: everything the mouse is measured against is fixed when the press happens.</summary>
    private sealed class EmitterDrag3D
    {
        public required Item Item { get; init; }
        public required int Handle { get; init; }
        public required ParticleSettings Start { get; init; }
        public required Matrix4x4 World { get; init; }
        public required Matrix4x4 InvWorld { get; init; }
        public Vector3 StartLocal;          // where the press was, in the emitter's plane (local space)
        public Vector2 StartMouse;
        public bool Moved;
        public ParticleSettings Current { get; set; } = new();
    }

    /// <summary>True for a clip this mode can shape: a particle clip that is drawn in the 3D scene (it has its emitter-to-world matrix).</summary>
    private static bool IsEmitterItem(Item item)
        => !item.IsLight && !item.IsCamera && !item.IsSpeaker && item.Layer.ParticleWorld.HasValue && ParticleStyling.IsParticleClip(item.Clip);

    /// <summary>The normal gizmo is off while the mode is on and a particle clip is selected (the emitter has its own handles).</summary>
    private bool ParticleToolActive
    {
        get
        {
            if (!_particleMode)
                return false;
            foreach (Item item in _sel)
            {
                if (IsEmitterItem(item))
                    return true;
            }
            return false;
        }
    }

    private void SetParticleMode(bool on)
    {
        if (_particleMode == on)
            return;

        AbortDrag();
        _particleMode = on;
        _emitHover = null;
        _hoverHandle = -1;
        if (on)
        {
            SetTextMode(false); // one mode at a time: Text, Pose and Motion Path turn off
            SetPoseMode(false);
            PathMode = false;
        }
        _needFull = true;
        _geoUploaded = false;
        Frame();
    }

    // ------------------------------------------------------------------ the emitter in its own space

    private ParticleSettings LookOfItem(Item item)
        => _emitDrag is { } d && d.Item.Clip.Id == item.Clip.Id ? d.Current // (by clip id: every rebuild of the scene makes new Item objects)
         : ParticleStyling.LookOf(item.Clip, item.Local);

    private static Vector3 EmitCentre(ParticleSettings s) => new((float)((s.EmitX - 0.5) * EmitAspect), (float)(0.5 - s.EmitY), 0f);

    /// <summary>Half extents of the emitter about its centre (a point has none, a line only a width, a circle / ring a radius along X and Z, a sphere a radius all round, a box width / height / depth; a cone is not centred: see <see cref="EmitBounds"/>).</summary>
    private static Vector3 EmitHalf(ParticleSettings s) => s.Shape switch
    {
        ParticleEmitterShape.Line => new Vector3((float)(s.EmitWidth * 0.5), 0f, 0f),
        ParticleEmitterShape.Disc or ParticleEmitterShape.Ring => new Vector3((float)(s.EmitWidth * 0.5), 0f, (float)(s.EmitWidth * 0.5)),
        ParticleEmitterShape.Sphere => new Vector3((float)(s.EmitWidth * 0.5)),
        ParticleEmitterShape.Box => new Vector3((float)(s.EmitWidth * 0.5), (float)(s.EmitHeight * 0.5), (float)(s.EmitDepth * 0.5)),
        _ => Vector3.Zero,
    };

    /// <summary>Which of the six size handles a shape has (a cone has its own three, see <see cref="EmitConeBase"/>).</summary>
    private static bool EmitHasSize(ParticleEmitterShape shape, int i) => shape switch
    {
        ParticleEmitterShape.Line => i < 2,
        ParticleEmitterShape.Disc or ParticleEmitterShape.Ring => i is < 2 or 4 or 5,
        ParticleEmitterShape.Sphere => true,
        ParticleEmitterShape.Box => true,
        _ => false,
    };

    // ---- the cone (local space, +Y up): near circle on the centre, far circle Length along the direction. Same axes as EmitterShapes.Cone.
    private static Vector3 EmitConeAxis(ParticleSettings s) => EmitAlong(s.Direction);
    private static Vector3 EmitConeSide(ParticleSettings s)
    {
        double r = s.Direction * Math.PI / 180.0;
        return new Vector3((float)Math.Cos(r), (float)-Math.Sin(r), 0f);
    }
    private static Vector3 EmitConeFarCentre(ParticleSettings s) => EmitCentre(s) + (EmitConeAxis(s) * (float)s.EmitHeight);
    private static Vector3 EmitConeBasePoint(ParticleSettings s) => EmitCentre(s) + (EmitConeSide(s) * (float)(s.EmitWidth * 0.5));
    /// <summary>The far-width grip sits on the far rim but at least a little off the axis, so a pointed cone still has a grip to pull open.</summary>
    private static Vector3 EmitConeFarPoint(ParticleSettings s) => EmitConeFarCentre(s) + (EmitConeSide(s) * Math.Max((float)(s.EmitTopWidth * 0.5), EmitConeMinFarGrip));
    private static Vector3 EmitConeLengthPoint(ParticleSettings s) => EmitConeFarCentre(s);

    /// <summary>The cone's two rims (near, far) as polylines in local space.</summary>
    private static (Vector3[] Near, Vector3[] Far) EmitConeRims(ParticleSettings s, int segments)
    {
        Vector3 c = EmitCentre(s), far = EmitConeFarCentre(s), side = EmitConeSide(s);
        float r0 = (float)(s.EmitWidth * 0.5), r1 = (float)(s.EmitTopWidth * 0.5);
        Vector3[] near = new Vector3[segments], farRim = new Vector3[segments];
        for (int i = 0; i < segments; i++)
        {
            float a = MathF.Tau * i / segments;
            Vector3 radial = (side * MathF.Cos(a)) + (Vector3.UnitZ * MathF.Sin(a));
            near[i] = c + (radial * r0);
            farRim[i] = far + (radial * r1);
        }
        return (near, farRim);
    }

    /// <summary>The box around the emitter itself (what the selection shows while no particle is alive): centred on the emitter, except for the cone, which reaches along its own axis.</summary>
    private static void EmitBounds(ParticleSettings s, out Vector3 lo, out Vector3 hi)
    {
        Vector3 c = EmitCentre(s);
        if (s.Shape == ParticleEmitterShape.Cone)
        {
            Vector3 side = EmitConeSide(s), far = EmitConeFarCentre(s);
            float r0 = (float)(s.EmitWidth * 0.5), r1 = (float)(s.EmitTopWidth * 0.5);
            // a circle in the plane of `side` and Z reaches |side| * r along X and Y, r along Z
            Vector3 h0 = new(MathF.Abs(side.X) * r0, MathF.Abs(side.Y) * r0, r0), h1 = new(MathF.Abs(side.X) * r1, MathF.Abs(side.Y) * r1, r1);
            lo = Vector3.Min(c - h0, far - h1) - new Vector3(0.02f);
            hi = Vector3.Max(c + h0, far + h1) + new Vector3(0.02f);
            return;
        }
        Vector3 half = Vector3.Max(EmitHalf(s), new Vector3(0.05f));
        lo = c - half;
        hi = c + half;
    }

    /// <summary>How long the arrow is. A cone is drawn along the arrow, so its arrow reaches a little past the far end.</summary>
    private static float EmitArrowLen(ParticleSettings s)
        => s.Shape == ParticleEmitterShape.Cone ? Math.Max(EmitArrowLength, (float)s.EmitHeight + EmitConeArrowMargin) : EmitArrowLength;

    /// <summary>A direction in degrees (0 = up, 90 = right) as a unit vector in the picture plane (+Y up).</summary>
    private static Vector3 EmitAlong(double degrees)
    {
        double r = degrees * Math.PI / 180.0;
        return new Vector3((float)Math.Sin(r), (float)Math.Cos(r), 0f);
    }

    private static double EmitAngleOf(Vector3 v) => Math.Atan2(v.X, v.Y) * 180.0 / Math.PI;

    private static double EmitWrap180(double degrees)
    {
        degrees %= 360.0;
        if (degrees > 180.0)
            degrees -= 360.0;
        else if (degrees <= -180.0)
            degrees += 360.0;
        return degrees;
    }

    private static Vector3 EmitTip(ParticleSettings s) => EmitCentre(s) + (EmitAlong(s.Direction) * EmitArrowLen(s));

    private static Vector3 EmitSpreadPoint(ParticleSettings s, bool second)
    {
        double half = s.Spread * 0.5;
        return EmitCentre(s) + (EmitAlong(s.Direction + (second ? half : -half)) * (EmitArrowLen(s) * 0.8f));
    }

    private static Vector3 EmitSizePoint(ParticleSettings s, int i) => EmitCentre(s) + (EmitAxes[i] * EmitHalf(s));

    private static Vector3 ToWorld(Matrix4x4 m, Vector3 local) => Vector3.Transform(local, m);

    // ------------------------------------------------------------------ drawing

    // the last bounds worked out (a plume of thousands of particles is not simulated again for every redraw of the same moment)
    private (int ClipId, string Json, double Seconds, Vector3 Min, Vector3 Max, bool Any) _plumeBounds;

    /// <summary>The box around the particles alive at this moment, in the emitter's local space (every puff with its radius). False when none is alive.</summary>
    private bool TryPlumeBounds(Item item, out Vector3 min, out Vector3 max)
    {
        min = max = Vector3.Zero;
        if (item.Layer.Source.Asset is not ImageAsset { ParticleJson: { } json })
            return false;
        double seconds = item.Layer.Source.SourceSeconds;
        if (_plumeBounds.ClipId != item.Clip.Id || _plumeBounds.Seconds != seconds || !string.Equals(_plumeBounds.Json, json, StringComparison.Ordinal))
        {
            ParticleCloud cloud = ParticleSimulation3D.Build(ParticleSettings.FromJson(json), seconds);
            Vector3 lo = new(float.MaxValue), hi = new(float.MinValue);
            bool any = false;
            for (int i = 0; i < cloud.Count; i++)
            {
                CloudParticle q = cloud.Particles[i];
                if (q.Alpha < 0.02f)
                    continue; // faded out: not seen
                Vector3 r = new(q.Radius);
                lo = Vector3.Min(lo, q.Position - r);
                hi = Vector3.Max(hi, q.Position + r);
                any = true;
            }
            _plumeBounds = (item.Clip.Id, json, seconds, lo, hi, any);
        }
        min = _plumeBounds.Min;
        max = _plumeBounds.Max;
        return _plumeBounds.Any;
    }

    /// <summary>
    /// The selection outline of a particle clip: a box around the PARTICLES themselves (what is alive at the playhead), not the flat rectangle of a picture.
    /// It follows the plume as it grows and drifts; with nothing alive yet it is the box of the emitter.
    /// </summary>
    private void BuildParticleBox(Item item)
    {
        Matrix4x4 m = item.Layer.ParticleWorld!.Value;
        Vector3 lo, hi;
        if (!TryPlumeBounds(item, out lo, out hi))
        {
            EmitBounds(ParticleStyling.LookOf(item.Clip, item.Local), out lo, out hi);
        }
        Vector3[] corners = new Vector3[8];
        for (int i = 0; i < 8; i++) // bit 0 = +X, bit 1 = +Y, bit 2 = +Z (the order BoxEdges expects)
            corners[i] = ToWorld(m, new Vector3((i & 1) != 0 ? hi.X : lo.X, (i & 2) != 0 ? hi.Y : lo.Y, (i & 4) != 0 ? hi.Z : lo.Z));
        BoxEdges(_geo1, corners, SelectColor, 1.6f);
    }

    private bool EmitLit(Item item, int handle)
        => (_emitDrag is { } d && d.Item.Clip.Id == item.Clip.Id && d.Handle == handle)
        || (_emitDrag == null && _emitHover is { } h && h.ClipId == item.Clip.Id && h.Handle == handle);

    /// <summary>The emitter of every selected particle clip: its shape, the cone of the particles, the arrow of the direction and the handles.</summary>
    private void BuildParticleGeometry()
    {
        if (!_particleMode)
            return;

        foreach (Item item in _sel)
        {
            if (IsEmitterItem(item))
                BuildEmitter(item);
        }
    }

    private void BuildEmitter(Item item)
    {
        Matrix4x4 m = item.Layer.ParticleWorld!.Value;
        ParticleSettings s = LookOfItem(item);
        Vector3 c = EmitCentre(s);
        Vector3 half = EmitHalf(s);
        Vector3 cw = ToWorld(m, c);
        Vector4 faint = EmitTint with { W = 0.45f };
        Vector4 hot = HoverColor;

        // the cone: a ring at the end of the arrow and four edges to the emitter (the particles fly inside it)
        Vector3 axis = EmitAlong(s.Direction);
        float halfCone = (float)(Math.Clamp(s.Spread, 0.0, 360.0) * 0.5 * Math.PI / 180.0);
        if (halfCone > 0.01f)
        {
            Vector3 side = new(MathF.Cos((float)(s.Direction * Math.PI / 180.0)), -MathF.Sin((float)(s.Direction * Math.PI / 180.0)), 0f);
            Vector3 depth = Vector3.UnitZ;
            float arrow = EmitArrowLen(s);
            float ringDistance = arrow * MathF.Cos(MathF.Min(halfCone, 1.45f));
            float ringRadius = arrow * MathF.Sin(MathF.Min(halfCone, MathF.PI));
            Vector3 ringCentre = c + (axis * ringDistance);
            const int Segments = 40;
            Vector3[] ring = new Vector3[Segments];
            for (int i = 0; i < Segments; i++)
            {
                float a = MathF.Tau * i / Segments;
                ring[i] = ToWorld(m, ringCentre + (((side * MathF.Cos(a)) + (depth * MathF.Sin(a))) * ringRadius));
            }
            _geo1.Loop(ring, faint, 1.2f);
            for (int i = 0; i < Segments; i += Segments / 4)
                _geo1.Line(cw, ring[i], faint, 1.2f);
        }

        // the shape of the emitter (not a rectangle: a point, a line, a flat disc, a box)
        switch (s.Shape)
        {
            case ParticleEmitterShape.Box:
            {
                Vector3[] corners = new Vector3[8];
                for (int i = 0; i < 8; i++) // bit 0 = +X, bit 1 = +Y, bit 2 = +Z
                {
                    Vector3 sign = new((i & 1) != 0 ? 1f : -1f, (i & 2) != 0 ? 1f : -1f, (i & 4) != 0 ? 1f : -1f);
                    corners[i] = ToWorld(m, c + (sign * half));
                }
                foreach (int[] edge in BitBoxEdgeList)
                    _geo1.Line(corners[edge[0]], corners[edge[1]], EmitTint, 2f);
                break;
            }
            case ParticleEmitterShape.Disc:
            case ParticleEmitterShape.Ring:
            {
                const int Segments = 48;
                Vector3[] ring = new Vector3[Segments];
                for (int i = 0; i < Segments; i++)
                {
                    float a = MathF.Tau * i / Segments;
                    ring[i] = ToWorld(m, c + new Vector3(MathF.Cos(a) * half.X, 0f, MathF.Sin(a) * half.X)); // lying flat, like the mouth of a chimney
                }
                _geo1.Loop(ring, EmitTint, 2f);
                break;
            }
            case ParticleEmitterShape.Sphere:
            {
                // three great circles (one in each plane)
                const int Segments = 48;
                for (int plane = 0; plane < 3; plane++)
                {
                    Vector3[] ring = new Vector3[Segments];
                    for (int i = 0; i < Segments; i++)
                    {
                        float a = MathF.Tau * i / Segments, ca = MathF.Cos(a) * half.X, sa = MathF.Sin(a) * half.X;
                        Vector3 local = plane == 0 ? new Vector3(ca, sa, 0f) : plane == 1 ? new Vector3(ca, 0f, sa) : new Vector3(0f, ca, sa);
                        ring[i] = ToWorld(m, c + local);
                    }
                    _geo1.Loop(ring, EmitTint, 2f);
                }
                break;
            }
            case ParticleEmitterShape.Cone:
            {
                // the two rims and four walls
                const int Segments = 40;
                (Vector3[] near, Vector3[] far) = EmitConeRims(s, Segments);
                Vector3[] nearW = new Vector3[Segments], farW = new Vector3[Segments];
                for (int i = 0; i < Segments; i++)
                {
                    nearW[i] = ToWorld(m, near[i]);
                    farW[i] = ToWorld(m, far[i]);
                }
                _geo1.Loop(nearW, EmitTint, 2f);
                _geo1.Loop(farW, EmitTint, 2f);
                for (int i = 0; i < Segments; i += Segments / 4)
                    _geo1.Line(nearW[i], farW[i], EmitTint, 2f);
                break;
            }
            case ParticleEmitterShape.Line:
                _geo1.Line(ToWorld(m, c - new Vector3(half.X, 0f, 0f)), ToWorld(m, c + new Vector3(half.X, 0f, 0f)), EmitTint, 2.4f);
                break;
            default:
            {
                // a point: a small three axis cross
                const float R = 0.02f;
                _geo1.Line(ToWorld(m, c - (Vector3.UnitX * R)), ToWorld(m, c + (Vector3.UnitX * R)), EmitTint, 1.6f);
                _geo1.Line(ToWorld(m, c - (Vector3.UnitY * R)), ToWorld(m, c + (Vector3.UnitY * R)), EmitTint, 1.6f);
                _geo1.Line(ToWorld(m, c - (Vector3.UnitZ * R)), ToWorld(m, c + (Vector3.UnitZ * R)), EmitTint, 1.6f);
                break;
            }
        }

        // the arrow of the direction
        Vector3 tip = ToWorld(m, EmitTip(s));
        bool tipLit = EmitLit(item, EmitDirection);
        _geo1.Line(cw, tip, tipLit ? hot : EmitTint, 2.6f);
        _geo1.Handle(tip, 12f, tipLit ? hot : EmitTint);

        // the spread grips and the size grips
        for (int second = 0; second < 2; second++)
        {
            int code = second == 0 ? EmitSpreadA : EmitSpreadB;
            _geo1.Handle(ToWorld(m, EmitSpreadPoint(s, second == 1)), 9f, EmitLit(item, code) ? hot : EmitTint);
        }
        for (int i = 0; i < 6; i++)
        {
            if (EmitHasSize(s.Shape, i))
                _geo1.Handle(ToWorld(m, EmitSizePoint(s, i)), 9f, EmitLit(item, EmitSizeBase + i) ? hot : EmitTint);
        }
        if (s.Shape == ParticleEmitterShape.Cone)
        {
            _geo1.Handle(ToWorld(m, EmitConeBasePoint(s)), 9f, EmitLit(item, EmitConeBase) ? hot : EmitTint);
            _geo1.Handle(ToWorld(m, EmitConeFarPoint(s)), 9f, EmitLit(item, EmitConeFar) ? hot : EmitTint);
            _geo1.Handle(ToWorld(m, EmitConeLengthPoint(s)), 9f, EmitLit(item, EmitConeLength) ? hot : EmitTint);
        }

        // the centre mark (the grip of the body)
        _geo1.Handle(cw, 14f, EmitLit(item, EmitBody) ? hot : EmitTint);
    }

    /// <summary>A hash of everything the emitter overlay shows (so the viewer redraws the geometry only when it changed).</summary>
    private int ParticleGeoSignature()
    {
        HashCode h = new();
        h.Add(_particleMode);
        if (!_particleMode)
            return h.ToHashCode();

        h.Add(_emitHover?.ClipId ?? -1);
        h.Add(_emitHover?.Handle ?? EmitNoHandle);
        h.Add(_emitDrag?.Handle ?? -2);
        foreach (Item item in _sel)
        {
            if (!IsEmitterItem(item))
                continue;
            ParticleSettings s = LookOfItem(item);
            h.Add(item.Clip.Id);
            h.Add(item.Layer.ParticleWorld);
            h.Add((int)s.Shape);
            h.Add(s.EmitX);
            h.Add(s.EmitY);
            h.Add(s.EmitWidth);
            h.Add(s.EmitHeight);
            h.Add(s.EmitDepth);
            h.Add(s.EmitTopWidth);
            h.Add(s.Direction);
            h.Add(s.Spread);
        }
        return h.ToHashCode();
    }

    // ------------------------------------------------------------------ hit test

    private static float DistanceToSegment(Vector2 p, Vector2 a, Vector2 b)
    {
        Vector2 ab = b - a;
        float len2 = ab.LengthSquared();
        if (len2 < 1e-9f)
            return Vector2.Distance(p, a);
        float t = Math.Clamp(Vector2.Dot(p - a, ab) / len2, 0f, 1f);
        return Vector2.Distance(p, a + (ab * t));
    }

    private bool NearScreen(Matrix4x4 m, Vector3 local, Vector2 mouse, float reach)
        => _cam.Project(ToWorld(m, local)) is { } at && Vector2.Distance(at, mouse) <= reach;

    /// <summary>What a press (or the mouse) at this pixel would grab: the clip and the handle. Handles win over the body.</summary>
    private (Item Item, int Handle)? HitEmitter(float x, float y)
    {
        if (!_particleMode)
            return null;
        Vector2 mouse = new(x, y);

        // 1. the handles of any selected emitter
        foreach (Item item in _sel)
        {
            if (!IsEmitterItem(item))
                continue;
            Matrix4x4 m = item.Layer.ParticleWorld!.Value;
            ParticleSettings s = LookOfItem(item);
            if (s.Shape == ParticleEmitterShape.Cone)
            {
                // the length grip is tested before the far-width grip: a pointed cone puts them close together
                if (NearScreen(m, EmitConeLengthPoint(s), mouse, 11f))
                    return (item, EmitConeLength);
                if (NearScreen(m, EmitConeFarPoint(s), mouse, 11f))
                    return (item, EmitConeFar);
                if (NearScreen(m, EmitConeBasePoint(s), mouse, 11f))
                    return (item, EmitConeBase);
            }
            if (NearScreen(m, EmitTip(s), mouse, 13f))
                return (item, EmitDirection);
            if (NearScreen(m, EmitSpreadPoint(s, false), mouse, 11f))
                return (item, EmitSpreadA);
            if (NearScreen(m, EmitSpreadPoint(s, true), mouse, 11f))
                return (item, EmitSpreadB);
            for (int i = 0; i < 6; i++)
            {
                if (EmitHasSize(s.Shape, i) && NearScreen(m, EmitSizePoint(s, i), mouse, 11f))
                    return (item, EmitSizeBase + i);
            }
        }

        // 2. the body: the centre mark, or the shape itself (a point and a line are thin: the centre and the line count)
        (Vector3 ro, Vector3 rd) = _cam.Ray(x, y);
        foreach (Item item in _sel)
        {
            if (!IsEmitterItem(item))
                continue;
            Matrix4x4 m = item.Layer.ParticleWorld!.Value;
            ParticleSettings s = LookOfItem(item);
            Vector3 c = EmitCentre(s);
            Vector3 half = EmitHalf(s);
            if (NearScreen(m, c, mouse, 16f))
                return (item, EmitBody);

            switch (s.Shape)
            {
                case ParticleEmitterShape.Line:
                    if (_cam.Project(ToWorld(m, c - new Vector3(half.X, 0f, 0f))) is { } la && _cam.Project(ToWorld(m, c + new Vector3(half.X, 0f, 0f))) is { } lb
                        && DistanceToSegment(mouse, la, lb) <= 8f)
                        return (item, EmitBody);
                    break;
                case ParticleEmitterShape.Sphere:
                    if (Matrix4x4.Invert(m, out Matrix4x4 invBall))
                    {
                        // the ray in local space meets the ball
                        Vector3 oc = Vector3.Transform(ro, invBall) - c, ld = Vector3.TransformNormal(rd, invBall);
                        float a2 = Vector3.Dot(ld, ld), b2 = Vector3.Dot(oc, ld), c2 = Vector3.Dot(oc, oc) - (half.X * half.X);
                        if (a2 > 1e-12f && (b2 * b2) - (a2 * c2) >= 0f)
                            return (item, EmitBody);
                    }
                    break;
                case ParticleEmitterShape.Cone:
                {
                    // near an edge of the cone on the screen (the two rims and four walls)
                    (Vector3[] near, Vector3[] far) = EmitConeRims(s, 36);
                    Vector2? pn = null, pf = null;
                    for (int i = 0; i <= 36; i++)
                    {
                        int k = i % 36;
                        Vector2? n = _cam.Project(ToWorld(m, near[k]));
                        Vector2? f = _cam.Project(ToWorld(m, far[k]));
                        if (pn is { } n0 && n is { } n1 && DistanceToSegment(mouse, n0, n1) <= 8f)
                            return (item, EmitBody);
                        if (pf is { } f0 && f is { } f1 && DistanceToSegment(mouse, f0, f1) <= 8f)
                            return (item, EmitBody);
                        if (i % 9 == 0 && n is { } nw && f is { } fw && DistanceToSegment(mouse, nw, fw) <= 8f)
                            return (item, EmitBody);
                        pn = n;
                        pf = f;
                    }
                    break;
                }
                case ParticleEmitterShape.Disc:
                case ParticleEmitterShape.Ring:
                {
                    // near the ring on the screen, or through the flat disc
                    Vector2? previous = null;
                    for (int i = 0; i <= 36; i++)
                    {
                        float a = MathF.Tau * i / 36f;
                        Vector2? p = _cam.Project(ToWorld(m, c + new Vector3(MathF.Cos(a) * half.X, 0f, MathF.Sin(a) * half.X)));
                        if (previous is { } from && p is { } to && DistanceToSegment(mouse, from, to) <= 8f)
                            return (item, EmitBody);
                        previous = p;
                    }
                    break;
                }
                case ParticleEmitterShape.Box:
                    if (Matrix4x4.Invert(m, out Matrix4x4 inv))
                    {
                        Vector3 lo = Vector3.Transform(ro, inv), ld = Vector3.TransformNormal(rd, inv);
                        if (RayAabb(lo, ld, c - half, c + half))
                            return (item, EmitBody);
                    }
                    break;
            }
        }
        return null;
    }

    private static bool RayAabb(Vector3 o, Vector3 d, Vector3 lo, Vector3 hi)
    {
        float t0 = 0f, t1 = float.MaxValue;
        for (int k = 0; k < 3; k++)
        {
            float ok = k == 0 ? o.X : k == 1 ? o.Y : o.Z, dk = k == 0 ? d.X : k == 1 ? d.Y : d.Z;
            float a = k == 0 ? lo.X : k == 1 ? lo.Y : lo.Z, b = k == 0 ? hi.X : k == 1 ? hi.Y : hi.Z;
            if (MathF.Abs(dk) < 1e-9f)
            {
                if (ok < a || ok > b)
                    return false;
                continue;
            }
            float ta = (a - ok) / dk, tb = (b - ok) / dk;
            if (ta > tb)
                (ta, tb) = (tb, ta);
            t0 = MathF.Max(t0, ta);
            t1 = MathF.Min(t1, tb);
            if (t0 > t1)
                return false;
        }
        return true;
    }

    private void UpdateEmitterHover(SurfacePointer pointer, bool overToolbar)
    {
        (int, int)? now = null;
        if (!overToolbar && _emitDrag == null && HitEmitter(pointer.X, pointer.Y) is { } hit)
            now = (hit.Item.Clip.Id, hit.Handle);
        if (now != _emitHover)
            _emitHover = now;
    }

    // ------------------------------------------------------------------ mouse

    /// <summary>The ray under a pixel in the emitter's local space.</summary>
    private (Vector3 Origin, Vector3 Dir) LocalRay(Matrix4x4 inverseWorld, float x, float y)
    {
        (Vector3 o, Vector3 d) = _cam.Ray(x, y);
        return (Vector3.Transform(o, inverseWorld), Vector3.TransformNormal(d, inverseWorld));
    }

    /// <summary>Where the mouse ray meets the picture plane of the emitter (local Z = 0 at the emitter's centre), in local space. Null when the plane is edge on.</summary>
    private Vector3? PicturePoint(EmitterDrag3D d, float x, float y)
    {
        (Vector3 o, Vector3 dir) = LocalRay(d.InvWorld, x, y);
        if (MathF.Abs(dir.Z) < 1e-6f)
            return null;
        float t = -o.Z / dir.Z;
        if (t <= 0f)
            return null;
        return o + (dir * t);
    }

    /// <summary>How far along an axis through a point the mouse ray comes closest to it (local space). Null when the ray is parallel to the axis.</summary>
    private float? AlongAxis(EmitterDrag3D d, float x, float y, Vector3 through, Vector3 axis)
    {
        (Vector3 o, Vector3 dir) = LocalRay(d.InvWorld, x, y);
        Vector3 w0 = through - o;
        float a = Vector3.Dot(axis, axis), b = Vector3.Dot(axis, dir), c = Vector3.Dot(dir, dir);
        float dd = Vector3.Dot(axis, w0), e = Vector3.Dot(dir, w0);
        float denom = (a * c) - (b * b);
        if (MathF.Abs(denom) < 1e-9f)
            return null;
        return ((b * e) - (c * dd)) / denom;
    }

    /// <summary>A press while Particle mode is on. True when it grabbed a handle of an emitter (the mouse stays captured).</summary>
    private bool ParticlePress(SurfacePointer pointer)
    {
        if (HitEmitter(pointer.X, pointer.Y) is not { } hit)
            return false;
        Item item = hit.Item;
        Matrix4x4 world = item.Layer.ParticleWorld!.Value;
        if (!Matrix4x4.Invert(world, out Matrix4x4 inverse))
            return false;

        EmitterDrag3D drag = new()
        {
            Item = item,
            Handle = hit.Handle,
            Start = ParticleStyling.LookOf(item.Clip, item.Local),
            World = world,
            InvWorld = inverse,
            StartMouse = new Vector2(pointer.X, pointer.Y),
        };
        drag.Current = drag.Start;
        if (PicturePoint(drag, pointer.X, pointer.Y) is { } at)
            drag.StartLocal = at;
        else if (hit.Handle is EmitBody or EmitDirection or EmitSpreadA or EmitSpreadB)
            return false; // the picture is seen edge on: nothing to drag on

        _emitDrag = drag;
        _emitHover = (item.Clip.Id, hit.Handle);
        _mode = Mode.Dead; // nothing else (orbit, marquee, gizmo) may start while the emitter is dragged
        _needFull = true;
        return true;
    }

    private void DragEmitter(SurfacePointer pointer)
    {
        if (_emitDrag is not { } drag)
            return;
        if (!drag.Moved && Vector2.Distance(new Vector2(pointer.X, pointer.Y), drag.StartMouse) < 2f)
            return; // a click without a drag changes nothing

        ParticleSettings? shaped = ShapeEmitter(drag, pointer.X, pointer.Y, pointer.Shift, pointer.Alt);
        if (shaped is not { } next)
            return;
        drag.Moved = true;
        drag.Current = next.Sanitized();
        ParticleStyling.SetLive(new Dictionary<int, ParticleSettings> { [drag.Item.Clip.Id] = drag.Current });
        _needFull = true; // the plume follows the mouse
        Frame();
    }

    private ParticleSettings? ShapeEmitter(EmitterDrag3D d, float x, float y, bool shift, bool alt)
    {
        ParticleSettings s = d.Start;
        Vector3 c0 = EmitCentre(s);

        if (d.Handle == EmitBody)
        {
            if (PicturePoint(d, x, y) is not { } at)
                return null;
            Vector3 move = at - d.StartLocal;
            if (shift)
            {
                if (MathF.Abs(move.X) >= MathF.Abs(move.Y))
                    move.Y = 0f;
                else
                    move.X = 0f;
            }
            Vector3 c = c0 + new Vector3(move.X, move.Y, 0f);
            return s with { EmitX = (c.X / EmitAspect) + 0.5, EmitY = 0.5 - c.Y };
        }

        if (d.Handle == EmitDirection)
        {
            if (PicturePoint(d, x, y) is not { } at)
                return null;
            Vector3 v = at - c0;
            if ((v.X * v.X) + (v.Y * v.Y) < 1e-8f)
                return s;
            double angle = EmitAngleOf(v);
            if (shift)
                angle = Math.Round(angle / 15.0) * 15.0;
            return s with { Direction = angle };
        }

        if (d.Handle is EmitSpreadA or EmitSpreadB)
        {
            if (PicturePoint(d, x, y) is not { } at)
                return null;
            Vector3 v = at - c0;
            if ((v.X * v.X) + (v.Y * v.Y) < 1e-8f)
                return s;
            double off = Math.Abs(EmitWrap180(EmitAngleOf(v) - s.Direction)); // 0..180 away from the arrow
            double spread = off * 2.0;
            if (shift)
                spread = Math.Round(spread / 5.0) * 5.0;
            return s with { Spread = spread };
        }

        if (d.Handle is EmitConeBase or EmitConeFar or EmitConeLength)
        {
            if (s.Shape != ParticleEmitterShape.Cone)
                return s;
            switch (d.Handle)
            {
                case EmitConeBase:
                    return AlongAxis(d, x, y, c0, EmitConeSide(s)) is { } nearReach ? s with { EmitWidth = Math.Max(EmitMinSize, Math.Abs(nearReach) * 2.0) } : null;
                case EmitConeFar:
                {
                    if (AlongAxis(d, x, y, EmitConeFarCentre(s), EmitConeSide(s)) is not { } farReach)
                        return null;
                    double width = Math.Abs(farReach) * 2.0;
                    if (shift && width < 0.04)
                        width = 0.0;          // Shift pulls it to a point
                    return s with { EmitTopWidth = width };
                }
                default:
                    return AlongAxis(d, x, y, c0, EmitConeAxis(s)) is { } length ? s with { EmitHeight = Math.Max(EmitMinSize, length) } : null;
            }
        }

        if (d.Handle >= EmitSizeBase)
        {
            int i = d.Handle - EmitSizeBase;
            if (i < 0 || i >= EmitAxes.Length)
                return s;
            Vector3 axis = EmitAxes[i];
            if (AlongAxis(d, x, y, c0, axis) is not { } along)
                return null;
            double reach = Math.Max(EmitMinSize, along); // how far out the handle is dragged, always positive towards the handle's side
            int axisIndex = i / 2;                       // 0 = X, 1 = Y, 2 = Z

            switch (s.Shape)
            {
                case ParticleEmitterShape.Line:
                    return s with { EmitWidth = Math.Max(EmitMinSize, reach * 2.0) };
                case ParticleEmitterShape.Disc:
                case ParticleEmitterShape.Ring:
                case ParticleEmitterShape.Sphere:
                    return s with { EmitWidth = Math.Max(EmitMinSize, reach * 2.0) };
                case ParticleEmitterShape.Box:
                    return SizedEmitterBox(s, axisIndex, i % 2 == 0 ? 1 : -1, along, alt);
            }
        }
        return s;
    }

    /// <summary>A box handle moves its face: the opposite face stays (or, with Alt, the box grows around its middle). Depth has no offset (the emitter sits in the picture plane): it is always symmetric.</summary>
    private static ParticleSettings SizedEmitterBox(ParticleSettings s, int axisIndex, int sign, float along, bool aroundMiddle)
    {
        // `along` is measured from the centre along the handle's own direction (towards the handle = positive)
        double edge = along;
        if (axisIndex == 2 || aroundMiddle)
        {
            double size = Math.Max(EmitMinSize, Math.Abs(edge) * 2.0);
            return axisIndex == 0 ? s with { EmitWidth = size } : axisIndex == 1 ? s with { EmitHeight = size } : s with { EmitDepth = size };
        }

        double halfNow = axisIndex == 0 ? s.EmitWidth * 0.5 : s.EmitHeight * 0.5;
        double fixedFace = -halfNow;                       // the opposite face, measured along the handle's direction
        double newSize = Math.Max(EmitMinSize, edge - fixedFace);
        double shiftOfCentre = (fixedFace + edge) * 0.5 * sign; // the centre moves by half of the change, along the axis (sign: +X / +Y or the opposite)
        if (axisIndex == 0)
            return s with { EmitWidth = newSize, EmitX = s.EmitX + (shiftOfCentre / EmitAspect) };
        return s with { EmitHeight = newSize, EmitY = s.EmitY - shiftOfCentre };
    }

    /// <summary>
    /// While an emitter is dragged its plume is simulated HERE from the live look (the scene's own layer already carries it, see ParticleStyling.Resolve), exactly as the
    /// decoder does, so the particles follow the mouse at once instead of waiting for the camera viewer to decode the frame again (which it may not do at all when it is hidden).
    /// </summary>
    private RenderItem? TryLiveEmitterItem(RenderLayer layer)
    {
        if (_emitDrag is not { } drag || layer.Source.Clip.Id != drag.Item.Clip.Id || !layer.ParticleWorld.HasValue)
            return null;
        if (layer.Source.Asset is not ImageAsset { ParticleJson: { } json } || !DiligentRenderer.ParticlesSupported)
            return null;

        ParticleSettings look = ParticleSettings.FromJson(json);
        if (DiligentRenderer.EmittersSupported && !look.NeedsHostSimulation)
        {
            ParticleEmitter? emitter = ParticleEmitterGpu.Build(look, layer.Source.SourceSeconds);
            return emitter == null ? new RenderItem(layer, default) : new RenderItem(layer, default, Emitter: emitter);
        }
        return new RenderItem(layer, default, Cloud: ParticleSimulation3D.Build(look, layer.Source.SourceSeconds));
    }

    private void EndEmitterDrag()
    {
        if (_emitDrag is not { } drag)
            return;
        _emitDrag = null;
        if (drag.Moved)
            ParticleStyling.CommitEmitter([(drag.Item.Clip, drag.Item.Local, drag.Current)], "Particle emitter");
        ParticleStyling.SetLive(null); // (after the commit: the picture never jumps back)
        _needFull = true;
        Frame();
    }

    /// <summary>Esc, a tool change, the window closing: the emitter goes back to what it was, nothing is written.</summary>
    private void AbortEmitterDrag()
    {
        if (_emitDrag == null)
            return;
        _emitDrag = null;
        ParticleStyling.SetLive(null);
        _needFull = true;
    }
}
