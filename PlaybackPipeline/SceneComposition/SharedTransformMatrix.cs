namespace SparkyEdit.PlaybackPipeline.SceneComposition;

using SparkyEdit.AssetPanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Numerics;

/// <summary>
/// The matrix of a <see cref="SharedTransformAsset"/> at one frame of the timeline its members sit in. A member is drawn with its own matrix first and this one on top
/// (<c>model *= SharedTransformMatrix.At(...)</c>), so it keeps its own layer height, blend mode, trim and animation and still moves with the group.
///
/// World space, not layer space: the same matrix is applied to every member, so they all turn and scale about ONE point of the canvas (the group's pivot).
/// Order, row-vector convention (as <see cref="SceneBuilder.ClipTransform"/>): pivot to origin -> scale -> rotate -> move back to the pivot plus Position.
/// Anchor is the pivot and never moves the members by itself; Position is how far the group has moved from where it started. With everything at its default the
/// result is the identity: a group nobody has edited changes nothing.
/// Time is the TIMELINE's: <paramref name="frame"/> is the frame of the timeline the member sits in, never the member's local frame, so every member gets exactly
/// the same movement at the same moment, whenever it starts.
/// </summary>
public static class SharedTransformMatrix
{
    /// <summary>
    /// The group's matrix at <paramref name="frame"/> (a frame of the member's own timeline), or null when the clip has no shared transform / the group does nothing
    /// (callers skip the multiplication then, which keeps every clip without a group byte for byte as it was).
    /// <paramref name="flat"/>: a 2D layer. Z of position and pivot, Z of scale and the X / Y rotation are ignored (they stay stored), like a clip's own Transform.
    /// </summary>
    public static Matrix4x4? At(Clip clip, int frame, double canvasWorldW, double canvasWorldH, bool flat, Matrix4x4? own = null)
    {
        SharedTransformAsset? shared = clip.SharedTransform;
        ClipEffects? fx = shared?.Effects;
        if (shared == null || fx == null)
            return null;

        EffectRef transform = EffectRegistry.Transform.Ref;
        if (!ClipEffects.IsEnabled(fx, transform))
            return null;

        ParamValue position = ClipEffects.Get(fx, transform, "position", frame);
        ParamValue rotation = ClipEffects.Get(fx, transform, "rotation", frame);
        ParamValue scale = ClipEffects.Get(fx, transform, "scale", frame);
        ParamValue anchor = ClipEffects.Get(fx, transform, "anchor", frame);
        // Individual origins: every member turns and scales about its OWN origin (where its own matrix puts the layer's centre), not the group's pivot
        Vector3? origin = shared.PivotMode == SharedPivotMode.Individual && own.HasValue
            ? new Vector3(own.Value.M41, own.Value.M42, own.Value.M43)
            : null;
        return From(position, rotation, scale, anchor, canvasWorldW, canvasWorldH, flat, origin);
    }

    /// <summary>
    /// Where the group's pivot is in the world once the group has moved: the Anchor (the pivot) carried by Position, i.e. the one point the group's matrix maps to Anchor + Position
    /// (a turn or a stretch leaves it where it is). This is the point the viewers draw their pivot at, so what is drawn and what the renderer turns about can never differ.
    /// <paramref name="withDepth"/> false = a flat plane (Z of pivot and position ignored: the 2D Viewer, and 2D members); true = the 3D scene (Z counts).
    /// Null when the clip has no group or the group does nothing (its Transform is off). In Individual Origins mode there is no single pivot: use <see cref="MemberOrigin"/> per member.
    /// </summary>
    public static Vector3? PivotWorld(SharedTransformAsset? shared, int frame, double canvasWorldW, double canvasWorldH, bool withDepth)
    {
        ClipEffects? fx = shared?.Effects;
        if (shared == null || fx == null)
            return null;

        EffectRef transform = EffectRegistry.Transform.Ref;
        if (!ClipEffects.IsEnabled(fx, transform))
            return null;

        ParamValue position = ClipEffects.Get(fx, transform, "position", frame);
        ParamValue anchor = ClipEffects.Get(fx, transform, "anchor", frame);
        return PivotWorld(position, anchor, canvasWorldW, canvasWorldH, withDepth);
    }

    /// <summary>The pivot for explicit values (see the overload above).</summary>
    public static Vector3 PivotWorld(ParamValue position, ParamValue anchor, double canvasWorldW, double canvasWorldH, bool withDepth)
    {
        double down = ScenePolicy.PositionYPointsDown ? -1.0 : 1.0;
        double unitX = ScenePolicy.PositionPercentOfCanvas / 100.0 * canvasWorldW;
        double unitY = ScenePolicy.PositionPercentOfCanvas / 100.0 * canvasWorldH * down;
        double unitZ = withDepth ? ScenePolicy.PositionZWorldPerUnit : 0.0;
        return new Vector3(
            (float)((anchor.X + position.X) * unitX),
            (float)((anchor.Y + position.Y) * unitY),
            (float)((anchor.Z + position.Z) * unitZ));
    }

    /// <summary>
    /// Where a member turns and scales from in Individual Origins mode, after the group has moved: the member's own origin (where its own matrix <paramref name="own"/> puts the layer's centre),
    /// carried by the group's matrix. Same origin <see cref="At"/> uses.
    /// </summary>
    public static Vector3 MemberOrigin(Matrix4x4 own, Matrix4x4? group) =>
        group.HasValue ? Vector3.Transform(new Vector3(own.M41, own.M42, own.M43), group.Value) : new Vector3(own.M41, own.M42, own.M43);

    /// <summary>The group's matrix for explicit values (what <see cref="At"/> builds from the group's keys at a frame). Null when the values move nothing.</summary>
    public static Matrix4x4? From(ParamValue position, ParamValue rotation, ParamValue scale, ParamValue anchor, double canvasWorldW, double canvasWorldH, bool flat, Vector3? pivotWorld = null)
    {
        double down = ScenePolicy.PositionYPointsDown ? -1.0 : 1.0;
        double unitX = ScenePolicy.PositionPercentOfCanvas / 100.0 * canvasWorldW;
        double unitY = ScenePolicy.PositionPercentOfCanvas / 100.0 * canvasWorldH * down;
        double unitZ = flat ? 0.0 : ScenePolicy.PositionZWorldPerUnit;

        double ax = anchor.X * unitX, ay = anchor.Y * unitY, az = anchor.Z * unitZ;
        if (pivotWorld is { } fixedPivot)
            (ax, ay, az) = (fixedPivot.X, fixedPivot.Y, flat ? 0.0 : fixedPivot.Z);
        double px = position.X * unitX, py = position.Y * unitY, pz = position.Z * unitZ;
        double sx = scale.X / 100.0, sy = scale.Y / 100.0, sz = flat ? 1.0 : scale.Z / 100.0;

        double rz = ToRad(rotation.Z) * (ScenePolicy.RotationZClockwise ? -1.0 : 1.0);
        double rx = flat ? 0.0 : ToRad(rotation.X);
        double ry = flat ? 0.0 : ToRad(rotation.Y);

        // Nothing edited: no matrix at all, so a member of an untouched group is drawn exactly like a clip without one
        if (px == 0.0 && py == 0.0 && pz == 0.0 && sx == 1.0 && sy == 1.0 && sz == 1.0 && rz == 0.0 && rx == 0.0 && ry == 0.0)
            return null;

        return Matrix4x4.CreateTranslation((float)-ax, (float)-ay, (float)-az)
            * Matrix4x4.CreateScale((float)sx, (float)sy, (float)sz)
            * Matrix4x4.CreateRotationZ((float)rz)
            * Matrix4x4.CreateRotationX((float)rx)
            * Matrix4x4.CreateRotationY((float)ry)
            * Matrix4x4.CreateTranslation((float)(ax + px), (float)(ay + py), (float)(az + pz));
    }

    private static double ToRad(double degrees) => degrees * Math.PI / 180.0;
}
