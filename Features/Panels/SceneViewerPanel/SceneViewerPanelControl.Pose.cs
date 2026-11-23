namespace SparkyEdit.SceneViewerPanel;

using SparkyEdit.AssetPanel;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.ViewerPanel;
using System;
using System.Collections.Generic;
using System.Numerics;

/// <summary>
/// Pose mode of the scene viewer (the Pose button of the toolbar, key H). A rigged imported model (a glTF with a skeleton) has a bone for every joint of its skin: while the mode is on, the
/// skeleton of a selected model is drawn over it (a stick from every bone to its parent, a square on every joint). Click a joint to select that bone. The toolbar tool decides what a drag does:
/// Move = drag the joint and its parent bone swings round its own joint to follow the mouse (a one bone IK drag, written to the parent's Rotation row); Rotate = three rings appear round the selected bone,
/// one per axis of the bone's own rest frame (red X, green Y, blue Z) and a white one that turns it about the viewing direction: drag a ring to turn the bone (Shift snaps to 15 degrees).
/// With no bone selected the normal Move / Rotate gizmo moves the whole model. Esc deselects the bone, then leaves the mode.
/// A drag shows live and is written as ONE undo step on release (the same scrub session the Effect Controls use), into the Rotation row of that bone in the Pose effect:
/// with the stopwatch of that row on, the release sets a keyframe at the playhead.
/// All the maths is done in the model's own space (the file's units, the space the skeleton lives in); <see cref="PoseRig.ToWorld"/> carries it into the world.
/// </summary>
public sealed partial class SceneViewerPanelControl
{
    private const int PoseRingX = 0;
    private const int PoseRingY = 1;
    private const int PoseRingZ = 2;
    private const int PoseRingView = 3;
    private const int PoseJoint = -1;

    private const float PoseJointReach = 12f;
    private const float PoseRingReach = 7f;
    private const float PoseRingPixels = 58f;
    private const float PoseSnapDegrees = 15f;

    private static readonly Vector4 PoseBoneTint = new(0.36f, 0.86f, 0.52f, 1f);
    private static readonly Vector4 PoseRingColorX = new(0.94f, 0.27f, 0.27f, 1f);
    private static readonly Vector4 PoseRingColorY = new(0.13f, 0.77f, 0.37f, 1f);
    private static readonly Vector4 PoseRingColorZ = new(0.23f, 0.51f, 0.96f, 1f);
    private static readonly Vector4 PoseRingColorView = new(0.92f, 0.94f, 0.96f, 1f);

    private bool _poseMode;
    private int _poseClipId = -1;
    private int _poseBone = -1;
    private PoseDrag? _poseDrag;
    private (int ClipId, int Bone, int Ring)? _poseHover;

    /// <summary>A rigged model clip with its bones put where the current pose has them, in model space and in the world.</summary>
    private sealed class PoseRig
    {
        public required Item Item { get; init; }
        public required ModelSkeleton Skeleton { get; init; }
        public required Matrix4x4 ToWorld { get; init; }       // model space (the file's units) -> world
        public required Matrix4x4[] Globals { get; init; }     // the world matrix of every bone in model space, with the pose
        public required Vector3[] Joints { get; init; }        // where every bone starts, in the world

        public int Count => Skeleton.PosableCount;
    }

    /// <summary>A drag of one ring: everything the mouse is measured against is fixed when the press happens, so the pose is worked out from the start every time and never drifts.</summary>
    private sealed class PoseDrag
    {
        public required Item Item { get; init; }
        public required int Bone { get; init; }
        public required Vector2 Centre { get; init; }           // the joint on the screen
        public required Vector3 AxisModel { get; init; }        // the axis the bone turns about, in model space
        public required float Sign { get; init; }               // +1 when the mouse going round the joint (screen angle growing) is a positive turn about the axis
        public required Matrix4x4 StartLocalPose { get; init; } // RotationOf(the bone's Euler at the press)
        public required Vector3 StartEuler { get; init; }
        public required Matrix4x4 BindRotation { get; init; }   // the bone's rest rotation
        public required Matrix4x4 ParentRotation { get; init; } // the parent's world rotation (no scale) in model space
        public required Vector2 StartMouse { get; init; }
        public int Grabbed;                                     // the joint under the mouse (for a ring drag the bone itself; for a Move drag its CHILD: Bone is then the parent that swings)
        public bool IsMove;                                     // Move tool: the mouse drags the joint, the parent bone swings round its own joint to follow
        public Vector3 Pivot;                                   // Move: the parent's joint in the world (what the bone swings round)
        public Vector3 StartDir;                                // Move: unit vector from the pivot to the grabbed joint at the press (world)
        public Vector3 PlanePoint;                              // Move: the plane facing the camera through the grabbed joint, where the mouse is read
        public Matrix4x4 InverseWorld;                          // world -> model space
        public Matrix4x4 Linear = Matrix4x4.Identity;           // model -> world without translation (a turn is carried between the two spaces by conjugation, which stays right even when the matrix mirrors)
        public Matrix4x4 LinearInverse = Matrix4x4.Identity;
        public Vector3 AxisWorld;                               // ring drag: the axis in the world
        public float LastAngle;
        public float Accumulated;                               // radians the mouse went round the joint since the press (unwrapped)
        public bool Moved;
    }

    private static bool IsPoseItem(Item item)
        => !item.IsLight && !item.IsCamera && !item.IsSpeaker && item.Layer.MeshWorld.HasValue
        && EffectRegistry.Pose.AppliesToClip(item.Clip) && EffectRegistry.SkeletonOf(item.Clip) is { PosableCount: > 0 };

    /// <summary>The normal gizmo is off while a bone of the selected rigged model is selected and the Move or Rotate tool is on (the bone has its own handles then).</summary>
    private bool PoseToolActive
    {
        get
        {
            if (!_poseMode || _tool is not (Tool.Move or Tool.Rotate))
                return false;
            foreach (Item item in _sel)
            {
                if (IsPoseItem(item) && SelectedBoneOf(item) >= 0)
                    return true; // (with no bone selected the normal Move / Rotate gizmo moves the whole model)
            }
            return false;
        }
    }

    private void SetPoseMode(bool on)
    {
        if (_poseMode == on)
            return;

        AbortDrag();
        _poseMode = on;
        _poseHover = null;
        _hoverHandle = -1;
        if (on)
        {
            SetParticleMode(false); // one mode at a time: Particle, Text and Motion Path turn off
            SetTextMode(false);
            PathMode = false;
        }
        _needFull = true;
        _geoUploaded = false;
        Frame();
    }

    // ------------------------------------------------------------------ the skeleton in the scene

    /// <summary>The bones of a rigged model clip as the scene draws them now (null when the model is not parsed yet or has no usable mesh space).</summary>
    private PoseRig? RigOf(Item item)
    {
        if (!IsPoseItem(item) || item.Clip.Asset is not ModelAsset asset)
            return null;
        ModelData? model = ModelImporter.TryGetParsed(asset.ModelPath);
        if (model?.Skeleton is not { } skeleton || skeleton.Count == 0)
            return null;

        Matrix4x4 toWorld = Matrix4x4.CreateTranslation(-model.Center) * Matrix4x4.CreateScale(model.UnitScale) * item.Layer.MeshWorld!.Value;
        Matrix4x4[] globals = new Matrix4x4[skeleton.Count];
        skeleton.ComputeGlobals(item.Layer.Pose, globals);

        Vector3[] joints = new Vector3[skeleton.PosableCount];
        for (int i = 0; i < joints.Length; i++)
            joints[i] = Vector3.Transform(globals[i].Translation, toWorld);

        return new PoseRig { Item = item, Skeleton = skeleton, ToWorld = toWorld, Globals = globals, Joints = joints };
    }

    /// <summary>The rotation part of a matrix (rows normalised, so a scale in it does not matter), without translation.</summary>
    private static Matrix4x4 PureRotation(Matrix4x4 m)
    {
        Vector3 x = new(m.M11, m.M12, m.M13), y = new(m.M21, m.M22, m.M23), z = new(m.M31, m.M32, m.M33);
        x = x.LengthSquared() > 1e-18f ? Vector3.Normalize(x) : Vector3.UnitX;
        y = y.LengthSquared() > 1e-18f ? Vector3.Normalize(y) : Vector3.UnitY;
        z = z.LengthSquared() > 1e-18f ? Vector3.Normalize(z) : Vector3.UnitZ;
        return new Matrix4x4(x.X, x.Y, x.Z, 0f, y.X, y.Y, y.Z, 0f, z.X, z.Y, z.Z, 0f, 0f, 0f, 0f, 1f);
    }

    private static Matrix4x4 ParentRotationOf(PoseRig rig, int bone)
    {
        int parent = rig.Skeleton.Parents[bone];
        return parent >= 0 ? PureRotation(rig.Globals[parent]) : Matrix4x4.Identity;
    }

    /// <summary>The axes of the bone's own rest frame (X, Y, Z) in the world: what the three rings turn about.</summary>
    private static Vector3[] PoseAxesOf(PoseRig rig, int bone)
    {
        Matrix4x4 frame = Matrix4x4.CreateFromQuaternion(rig.Skeleton.BindRotation[bone]) * ParentRotationOf(rig, bone);
        Vector3[] axes = new Vector3[3];
        Vector3[] units = [Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ];
        for (int k = 0; k < 3; k++)
        {
            Vector3 world = Vector3.TransformNormal(Vector3.TransformNormal(units[k], frame), rig.ToWorld);
            axes[k] = world.LengthSquared() > 1e-18f ? Vector3.Normalize(world) : units[k];
        }
        return axes;
    }

    /// <summary>Esc with a bone selected: no bone is selected any more (the Move / Rotate gizmo of the whole model is back).</summary>
    private bool ClearPoseBone()
    {
        if (_poseBone < 0)
            return false;
        _poseBone = -1;
        _poseClipId = -1;
        _poseHover = null;
        _needFull = true;
        _geoUploaded = false;
        Frame();
        return true;
    }

    private int SelectedBoneOf(Item item) => item.Clip.Id == _poseClipId ? _poseBone : -1;

    /// <summary>The axis (world space) a ring turns about.</summary>
    private Vector3 PoseRingAxis(PoseRig rig, int bone, int ring)
    {
        if (ring == PoseRingView)
        {
            Vector3 toEye = _cam.Eye - rig.Joints[bone];
            return toEye.LengthSquared() > 1e-18f ? Vector3.Normalize(toEye) : Vector3.UnitZ;
        }
        return PoseAxesOf(rig, bone)[Math.Clamp(ring, 0, 2)];
    }

    private const int PoseRingSegments = 56;

    /// <summary>The points of a ring about the joint of <paramref name="bone"/>: a circle of about <see cref="PoseRingPixels"/> pixels (a little bigger for the view ring) perpendicular to its axis.</summary>
    private Vector3[] PoseRingPoints(PoseRig rig, int bone, int ring)
    {
        Vector3 centre = rig.Joints[bone];
        Vector3 axis = PoseRingAxis(rig, bone, ring);
        Vector3 helper = MathF.Abs(axis.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
        Vector3 u = Vector3.Normalize(Vector3.Cross(axis, helper));
        Vector3 v = Vector3.Cross(axis, u);
        float radius = _cam.WorldPerPixel(centre) * PoseRingPixels * (ring == PoseRingView ? 1.2f : 1f);

        Vector3[] points = new Vector3[PoseRingSegments];
        for (int i = 0; i < points.Length; i++)
        {
            float a = MathF.Tau * i / points.Length;
            points[i] = centre + (((u * MathF.Cos(a)) + (v * MathF.Sin(a))) * radius);
        }
        return points;
    }

    private static Vector4 PoseRingColor(int ring) => ring switch
    {
        PoseRingX => PoseRingColorX,
        PoseRingY => PoseRingColorY,
        PoseRingZ => PoseRingColorZ,
        _ => PoseRingColorView,
    };

    private bool PoseLit(int clipId, int bone, int ring)
        => (_poseDrag is { } d && d.Item.Clip.Id == clipId && (d.IsMove ? d.Grabbed : d.Bone) == bone && _poseDragRing == ring)
        || (_poseDrag == null && _poseHover is { } h && h.ClipId == clipId && h.Bone == bone && h.Ring == ring);

    private int _poseDragRing = -2;

    // ------------------------------------------------------------------ drawing

    /// <summary>The skeleton of every selected rigged model, and the rings of its selected bone.</summary>
    private void BuildPoseGeometry()
    {
        if (!_poseMode)
            return;

        Vector4 hot = HoverColor;
        foreach (Item item in _sel)
        {
            if (RigOf(item) is not { } rig)
                continue;

            int selected = SelectedBoneOf(item);
            Vector4 faint = PoseBoneTint with { W = 0.75f };

            for (int i = 0; i < rig.Count; i++)
            {
                int parent = rig.Skeleton.Parents[i];
                if (parent >= 0 && parent < rig.Count)
                    _geo1.Line(rig.Joints[parent], rig.Joints[i], faint, 2f);
            }

            for (int i = 0; i < rig.Count; i++)
            {
                bool isSelected = i == selected;
                bool lit = PoseLit(item.Clip.Id, i, PoseJoint);
                _geo1.Handle(rig.Joints[i], isSelected ? 13f : 9f, isSelected || lit ? hot : PoseBoneTint);
            }

            if (selected >= 0 && selected < rig.Count && _tool == Tool.Rotate)
            {
                for (int ring = PoseRingX; ring <= PoseRingView; ring++)
                {
                    Vector4 color = PoseLit(item.Clip.Id, selected, ring) ? hot : PoseRingColor(ring);
                    _geo1.Loop(PoseRingPoints(rig, selected, ring), color, PoseLit(item.Clip.Id, selected, ring) ? 3f : 2f);
                }
            }
        }
    }

    /// <summary>A hash of everything the Pose overlay shows (so the viewer redraws the geometry only when it changed).</summary>
    private int PoseGeoSignature()
    {
        HashCode h = new();
        h.Add(_poseMode);
        if (!_poseMode)
            return h.ToHashCode();

        h.Add(_poseClipId);
        h.Add(_poseBone);
        h.Add(_poseHover?.ClipId ?? -1);
        h.Add(_poseHover?.Bone ?? -1);
        h.Add(_poseHover?.Ring ?? -2);
        h.Add(_poseDrag != null);
        foreach (Item item in _sel)
        {
            if (!IsPoseItem(item))
                continue;
            h.Add(item.Clip.Id);
            h.Add(item.Layer.MeshWorld);
            h.Add(item.Layer.Pose);
        }
        return h.ToHashCode();
    }

    // ------------------------------------------------------------------ hit test

    /// <summary>What a press (or the mouse) at this pixel would grab: the clip, the bone and the ring (<see cref="PoseJoint"/> = the joint itself). Rings of the selected bone win over joints.</summary>
    private (Item Item, int Bone, int Ring)? HitPose(float x, float y)
    {
        if (!_poseMode)
            return null;
        Vector2 mouse = new(x, y);

        // 1. the rings of the selected bone
        foreach (Item item in _sel)
        {
            int selected = SelectedBoneOf(item);
            if (_tool != Tool.Rotate || selected < 0 || RigOf(item) is not { } rig || selected >= rig.Count)
                continue;

            int bestRing = -2;
            float best = PoseRingReach;
            for (int ring = PoseRingX; ring <= PoseRingView; ring++)
            {
                float distance = DistanceToRing(PoseRingPoints(rig, selected, ring), mouse);
                if (distance <= best)
                {
                    best = distance;
                    bestRing = ring;
                }
            }
            if (bestRing >= 0)
                return (item, selected, bestRing);
        }

        // 2. the joints: the nearest one within reach (the nearer to the camera wins a tie)
        (Item Item, int Bone, int Ring)? nearest = null;
        float nearestDistance = PoseJointReach;
        foreach (Item item in _sel)
        {
            if (RigOf(item) is not { } rig)
                continue;
            for (int i = 0; i < rig.Count; i++)
            {
                if (_cam.Project(rig.Joints[i]) is not { } at)
                    continue;
                float distance = Vector2.Distance(at, mouse);
                if (distance <= nearestDistance)
                {
                    nearestDistance = distance;
                    nearest = (item, i, PoseJoint);
                }
            }
        }
        return nearest;
    }

    private float DistanceToRing(Vector3[] points, Vector2 mouse)
    {
        float best = float.MaxValue;
        Vector2? previous = _cam.Project(points[^1]);
        for (int i = 0; i < points.Length; i++)
        {
            Vector2? at = _cam.Project(points[i]);
            if (previous is { } a && at is { } b)
                best = MathF.Min(best, DistanceToSegment(mouse, a, b));
            previous = at;
        }
        return best;
    }

    private void UpdatePoseHover(SurfacePointer pointer, bool overToolbar)
    {
        (int, int, int)? now = null;
        if (!overToolbar && _poseDrag == null && HitPose(pointer.X, pointer.Y) is { } hit)
            now = (hit.Item.Clip.Id, hit.Bone, hit.Ring);
        if (now != _poseHover)
            _poseHover = now;
    }

    // ------------------------------------------------------------------ mouse

    private static float WrapPi(float radians)
    {
        while (radians > MathF.PI)
            radians -= MathF.Tau;
        while (radians <= -MathF.PI)
            radians += MathF.Tau;
        return radians;
    }

    /// <summary>
    /// A press while Pose mode is on. True when it grabbed a joint (selects the bone) or a ring (starts turning it): the mouse stays captured.
    /// A press elsewhere works as usual, so another model can still be selected.
    /// </summary>
    private bool PosePress(SurfacePointer pointer)
    {
        if (HitPose(pointer.X, pointer.Y) is not { } hit)
            return false;

        Item item = hit.Item;
        if (RigOf(item) is not { } rig || hit.Bone >= rig.Count)
            return false;

        _poseClipId = item.Clip.Id;
        _poseBone = hit.Bone;
        _poseHover = (item.Clip.Id, hit.Bone, hit.Ring);
        _mode = Mode.Dead; // nothing else (orbit, marquee, gizmo) may start while a bone is dragged
        _needFull = true;

        if (hit.Ring == PoseJoint)
        {
            if (_tool == Tool.Move)
                BeginPoseMove(pointer, rig, hit.Bone); // Move tool: dragging the joint swings its parent bone (a click without a drag only selects)
            Frame();
            return true;
        }

        BeginPoseDrag(pointer, rig, hit.Bone, hit.Ring); // (a ring that cannot be dragged still swallows the click)
        return true;
    }

    /// <summary>
    /// Move tool: the mouse drags the joint <paramref name="joint"/>. The poses are rotations only, so the joint follows by turning its PARENT bone about the parent's own joint (the shortest turn that
    /// aims the bone at the mouse, on the plane facing the camera through the joint): the turn is written to the parent's Rotation row. A root bone has no parent: it can only be selected.
    /// </summary>
    private bool BeginPoseMove(SurfacePointer pointer, PoseRig rig, int joint)
    {
        if (!Matrix4x4.Invert(rig.ToWorld, out Matrix4x4 inverse) || !LinearOf(rig.ToWorld, out Matrix4x4 linear, out Matrix4x4 linearInverse))
            return false;

        // The bone that swings is the nearest ancestor whose joint is not on top of the grabbed one (twist / helper bones often share a position, and a bone of no length cannot aim anywhere)
        Vector3 start = rig.Joints[joint];
        float minArm = _cam.WorldPerPixel(start) * 2f;
        int parent = rig.Skeleton.Parents[joint];
        while (parent >= 0 && parent < rig.Count && Vector3.Distance(rig.Joints[parent], start) <= minArm)
            parent = rig.Skeleton.Parents[parent];
        if (parent < 0 || parent >= rig.Count)
            return false;

        Vector3 pivot = rig.Joints[parent];
        Vector3 arm = start - pivot;
        if (arm.LengthSquared() < 1e-12f)
            return false;

        Vector3 startEuler = rig.Item.Layer.Pose is { } pose && parent < pose.Count ? pose.Euler[parent] : Vector3.Zero;
        Commands.BeginScrub([rig.Item.Clip], EffectRegistry.Pose.Ref, EffectRegistry.PoseKey(parent));
        if (SessionManager.Instance.Current is not EffectScrubSession)
            return false;

        _poseDrag = new PoseDrag
        {
            Item = rig.Item,
            Bone = parent,
            Centre = Vector2.Zero,
            AxisModel = Vector3.UnitX,
            Sign = 1f,
            StartLocalPose = PoseMath.RotationOf(startEuler),
            StartEuler = startEuler,
            BindRotation = Matrix4x4.CreateFromQuaternion(rig.Skeleton.BindRotation[parent]),
            ParentRotation = ParentRotationOf(rig, parent),
            StartMouse = new Vector2(pointer.X, pointer.Y),
            Grabbed = joint,
            IsMove = true,
            Pivot = pivot,
            StartDir = Vector3.Normalize(arm),
            PlanePoint = start,
            InverseWorld = inverse,
            Linear = linear,
            LinearInverse = linearInverse,
        };
        _poseDragRing = PoseJoint;
        return true;
    }

    /// <summary>The linear part of a model -> world matrix and its inverse (no translation), for carrying a world turn into model space.</summary>
    private static bool LinearOf(Matrix4x4 toWorld, out Matrix4x4 linear, out Matrix4x4 inverse)
    {
        linear = toWorld;
        linear.M41 = linear.M42 = linear.M43 = 0f;
        linear.M44 = 1f;
        return Matrix4x4.Invert(linear, out inverse);
    }

    private bool BeginPoseDrag(SurfacePointer pointer, PoseRig rig, int bone, int ring)
    {
        if (!Matrix4x4.Invert(rig.ToWorld, out Matrix4x4 inverse))
            return false;
        if (_cam.Project(rig.Joints[bone]) is not { } centre)
            return false;

        Vector2 mouse = new(pointer.X, pointer.Y);
        Vector3 axisWorld = PoseRingAxis(rig, bone, ring);

        // The grabbed spot: the point of the drawn ring nearest to the mouse. The way it moves on the screen for a positive turn says which way round the mouse has to go.
        Vector3[] points = PoseRingPoints(rig, bone, ring);
        Vector3? grab = null;
        float best = float.MaxValue;
        for (int i = 0; i < points.Length; i++)
        {
            if (_cam.Project(points[i]) is { } at && Vector2.Distance(at, mouse) < best)
            {
                best = Vector2.Distance(at, mouse);
                grab = points[i];
            }
        }
        if (grab is not { } spot || _cam.Project(spot) is not { } s0)
            return false;

        const float Probe = 0.2f;
        Vector3 turned = rig.Joints[bone] + Vector3.Transform(spot - rig.Joints[bone], Matrix4x4.CreateFromAxisAngle(axisWorld, Probe));
        float sign;
        if (_cam.Project(turned) is { } s1)
        {
            Vector2 r0 = s0 - centre, r1 = s1 - centre;
            float cross = (r0.X * r1.Y) - (r0.Y * r1.X);
            sign = MathF.Abs(cross) > 1e-3f ? MathF.Sign(cross) : (Vector3.Dot(axisWorld, _cam.Eye - rig.Joints[bone]) > 0f ? -1f : 1f);
        }
        else
        {
            sign = Vector3.Dot(axisWorld, _cam.Eye - rig.Joints[bone]) > 0f ? -1f : 1f;
        }

        Vector3 axisModel = Vector3.TransformNormal(axisWorld, inverse);
        if (axisModel.LengthSquared() < 1e-18f || !LinearOf(rig.ToWorld, out Matrix4x4 ringLinear, out Matrix4x4 ringLinearInverse))
            return false;
        axisModel = Vector3.Normalize(axisModel);

        Vector3 startEuler = rig.Item.Layer.Pose is { } pose && bone < pose.Count ? pose.Euler[bone] : Vector3.Zero;

        // The same session the Effect Controls panel uses while a field is dragged: nothing is written to the clip until release (one undo step)
        Commands.BeginScrub([rig.Item.Clip], EffectRegistry.Pose.Ref, EffectRegistry.PoseKey(bone));
        if (SessionManager.Instance.Current is not EffectScrubSession)
            return false;

        _poseDrag = new PoseDrag
        {
            Item = rig.Item,
            Bone = bone,
            Centre = centre,
            AxisModel = axisModel,
            Sign = sign,
            StartLocalPose = PoseMath.RotationOf(startEuler),
            StartEuler = startEuler,
            BindRotation = Matrix4x4.CreateFromQuaternion(rig.Skeleton.BindRotation[bone]),
            ParentRotation = ParentRotationOf(rig, bone),
            StartMouse = mouse,
            Grabbed = bone,
            InverseWorld = inverse,
            AxisWorld = axisWorld,
            Linear = ringLinear,
            LinearInverse = ringLinearInverse,
            LastAngle = MathF.Atan2(mouse.Y - centre.Y, mouse.X - centre.X),
        };
        _poseDragRing = ring;
        return true;
    }

    /// <summary>The Euler angles (degrees) that give the same turn as <paramref name="e"/> and lie nearest to <paramref name="reference"/>: a turn has two sets of angles, and each can be shifted by whole turns.</summary>
    private static Vector3 NearestEuler(Vector3 e, Vector3 reference)
    {
        static float Near(float value, float around)
        {
            float shifted = value - (360f * MathF.Round((value - around) / 360f));
            return shifted;
        }

        Vector3 a = new(Near(e.X, reference.X), Near(e.Y, reference.Y), Near(e.Z, reference.Z));
        Vector3 alternative = new(180f - e.X, e.Y + 180f, e.Z + 180f); // the same rotation, the other way round the pitch
        Vector3 b = new(Near(alternative.X, reference.X), Near(alternative.Y, reference.Y), Near(alternative.Z, reference.Z));
        return Vector3.DistanceSquared(a, reference) <= Vector3.DistanceSquared(b, reference) ? a : b;
    }

    private void DragPose(SurfacePointer pointer)
    {
        if (_poseDrag is not { } drag)
            return;

        if (SessionManager.Instance.Current is not EffectScrubSession)
        {
            AbortPoseDrag(); // Esc (or anything else that ended the scrub session) cancels the drag
            return;
        }

        Vector2 mouse = new(pointer.X, pointer.Y);
        if (!drag.Moved && Vector2.Distance(mouse, drag.StartMouse) < 3f)
            return; // a click without a drag changes nothing

        Vector3 axisWorld;
        float angle;
        if (drag.IsMove)
        {
            // Move: aim the bone (pivot -> joint) at where the mouse ray meets the plane through the joint that faces the camera: the shortest turn from where it pointed at the press
            (Vector3 origin, Vector3 direction) = _cam.Ray(pointer.X, pointer.Y);
            if (!SceneMath.RayPlane(origin, direction, drag.PlanePoint, _cam.Forward, out Vector3 hit))
                return;
            Vector3 aim = hit - drag.Pivot;
            if (aim.LengthSquared() < 1e-12f)
                return;
            aim = Vector3.Normalize(aim);

            Vector3 cross = Vector3.Cross(drag.StartDir, aim);
            float sine = cross.Length();
            float cosine = Vector3.Dot(drag.StartDir, aim);
            if (sine < 1e-6f)
            {
                if (cosine > 0f)
                    angle = 0f; // still pointing the same way: back to the start pose
                else
                    return;     // exactly opposite: no unique turn, wait for the next move
                axisWorld = Vector3.UnitX;
            }
            else
            {
                angle = MathF.Atan2(sine, cosine);
                axisWorld = cross / sine;
            }
            drag.Moved = true;
        }
        else
        {
            // How far round the joint the mouse has gone since the press (unwrapped, so several turns work)
            float now = MathF.Atan2(mouse.Y - drag.Centre.Y, mouse.X - drag.Centre.X);
            drag.Accumulated += WrapPi(now - drag.LastAngle);
            drag.LastAngle = now;
            drag.Moved = true;

            angle = drag.Accumulated * drag.Sign;
            if (pointer.Shift)
            {
                float step = PoseSnapDegrees * MathF.PI / 180f;
                angle = MathF.Round(angle / step) * step;
            }
            axisWorld = drag.AxisWorld;
        }

        // The turn W is made about a WORLD axis; it is carried into model space by conjugation (L W L^-1), which is right for any model -> world matrix, a mirrored one included.
        // Then into the bone's own frame: the bone's new local rotation is its old one turned by the parent frame's version of the turn.
        Matrix4x4 turn = PureRotation(drag.Linear * Matrix4x4.CreateFromAxisAngle(axisWorld, angle) * drag.LinearInverse);
        Matrix4x4 localTurn = drag.ParentRotation * turn * Matrix4x4.Transpose(drag.ParentRotation);
        Matrix4x4 newPose = drag.StartLocalPose * drag.BindRotation * localTurn * Matrix4x4.Transpose(drag.BindRotation);
        Vector3 euler = NearestEuler(PoseMath.EulerOf(newPose), drag.StartEuler);

        Commands.UpdateScrub(new ParamValue(euler.X, euler.Y, euler.Z), Components.All);
        _needFull = true; // the model is skinned again with the new pose
        Frame();
    }

    private void EndPoseDrag()
    {
        if (_poseDrag is not { } drag)
            return;
        _poseDrag = null;
        _poseDragRing = -2;
        Commands.EndScrub(drag.Moved); // written as ONE undo step (a keyframe when the row's stopwatch is on)
        _needFull = true;
        Frame();
    }

    /// <summary>Esc, a tool change, the window closing: the bone goes back to what it was, nothing is written.</summary>
    private void AbortPoseDrag()
    {
        if (_poseDrag == null)
            return;
        _poseDrag = null;
        _poseDragRing = -2;
        if (SessionManager.Instance.Current is EffectScrubSession)
            Commands.EndScrub(false);
        _needFull = true;
    }
}
