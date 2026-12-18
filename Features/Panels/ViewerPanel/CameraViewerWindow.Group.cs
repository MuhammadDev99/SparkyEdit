namespace SparkyEdit.ViewerPanel;

using SparkyEdit.AssetPanel;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

/// <summary>
/// "Edit group" mode of the viewer: while it is on and a selected clip belongs to a shared transform (<see cref="SharedTransformAsset"/>), the viewer's controls act on the GROUP
/// instead of on one clip. One box wraps every member that is on screen, Move / Rotate / Resize (the handles and G / S / R) change the group's Position / Rotation / Scale, and the
/// pivot dot is the group's pivot. The members keep their own movement underneath.
///
/// The pivot switch of the toolbar decides what a turn or a stretch is about: Median Point = the middle of the box, Individual Origins = the group's own pivot (the dot).
/// The math is <see cref="GroupDragMath"/> (checked in SharedTransformSelfTest); this file only connects it to the mouse.
/// A drag shows its values live without an undo step (<see cref="SharedTransforms.PreviewParams"/>) and writes ONE step on release.
/// An (empty) clip scrub session runs along with it, so Esc, "the session ended" and the busy checks of G / S / R work exactly as for a clip drag; it never writes anything.
/// </summary>
public sealed partial class CameraViewerWindow
{
    private bool _editGroup;

    /// <summary>Edit the shared transform of the selection instead of one clip (only has an effect while a selected clip has one).</summary>
    public bool EditGroup
    {
        get => _editGroup;
        set
        {
            if (_editGroup == value)
                return;
            _editGroup = value;
            AbortDrag();
            _hudKey = string.Empty;
            _overlayFingerprint = 0;
            _hasSignature = false;
        }
    }

    /// <summary>One drag of a group: the group's values when it began and what the mouse has made of them so far.</summary>
    private sealed class GroupDragState
    {
        public required SharedTransformAsset Asset { get; init; }
        public required ClipEffects? Basis { get; init; }          // the group's movement before the drag (put back when it ends, so the real "before" is recorded)
        public required GroupPose Start { get; init; }
        public required int Frame { get; init; }                  // a frame of the timeline: the group's keys are on the timeline's clock
        public required Vector2 CenterWorld { get; init; }        // the point a turn / stretch is about
        public required Vector2 CenterScreen { get; init; }
        public required double StartDistance { get; init; }       // Resize: how far the grab point was from the centre, window pixels
        public required double CanvasW { get; init; }
        public required double CanvasH { get; init; }
        public required MemberSpace Info { get; init; }
        public IReadOnlyList<SharedTransforms.ParamChange>? Last { get; set; }
        public string Label { get; set; } = "Edit group";
    }

    /// <summary>The shared transform of the first selected clip that has one (what the toolbar's Group button is about), or null.</summary>
    private static SharedTransformAsset? SelectedGroup()
    {
        foreach (Clip clip in TimelineEditor.Clips.GetSelected())
        {
            if (clip.SharedTransform != null)
                return clip.SharedTransform;
        }
        return null;
    }

    /// <summary>The group the controls act on right now, or null: the mode is off, or no selected clip has a group.</summary>
    private SharedTransformAsset? GroupModeAsset => _editGroup ? SelectedGroup() : null;

    /// <summary>-1: no Group button (nothing selected has a group), 0: off, 1: on.</summary>
    private int GroupHudState() => SelectedGroup() == null ? -1 : _editGroup ? 1 : 0;

    /// <summary>-1: no toggle (the Pivot tool is off, nothing selected has a Median Point shared transform, or Edit group mode already edits the group's pivot), 0: the Pivot tool edits the element's own pivot, 1: the shared transform's.</summary>
    private int PivotTargetHudState()
    {
        if ((_controls & ScreenElementControlType.Pivot) == 0 || _editGroup)
            return -1;
        return SelectedGroup() is { PivotMode: SharedPivotMode.Median } ? (_pivotShared ? 1 : 0) : -1;
    }

    /// <summary>Median Point + the Pivot tool: does the mouse edit the shared transform's pivot (true) or the selected element's own pivot (false)?</summary>
    private bool _pivotShared = true;

    private void SetPivotTarget(bool shared)
    {
        if (_pivotShared == shared)
            return;
        AbortDrag();
        _pivotShared = shared;
        _overlayFingerprint = 0;
        _hasSignature = false;
    }

    private static HashSet<int> GroupMemberIds(SharedTransformAsset asset)
    {
        HashSet<int> ids = [];
        foreach (Clip clip in SharedTransforms.MembersOf(asset))
            ids.Add(clip.Id);
        return ids;
    }

    /// <summary>The group every member of the gizmo belongs to, or null (a clip without a group, or members of different groups).</summary>
    private static SharedTransformAsset? GroupOf(ViewerGizmo gizmo)
    {
        SharedTransformAsset? shared = null;
        foreach (GizmoMember member in gizmo.Members)
        {
            if (member.Clip.SharedTransform is not { } own || (shared != null && !ReferenceEquals(shared, own)))
                return null;
            shared = own;
        }
        return shared;
    }

    private static GroupPose ReadPose(ClipEffects? effects, int frame) => new(
        SharedTransforms.GetParamFrom(effects, "position", frame),
        SharedTransforms.GetParamFrom(effects, "rotation", frame),
        SharedTransforms.GetParamFrom(effects, "scale", frame),
        SharedTransforms.GetParamFrom(effects, "anchor", frame));

    /// <summary>Puts the group's pivot (where its Anchor ends up on screen) on the boxes of the group, so the pivot dot is drawn, hit and dragged like a clip's own.</summary>
    private static void AttachGroupPivot(List<ViewerGizmo> gizmos, SharedTransformAsset asset, int frame)
    {
        foreach (ViewerGizmo gizmo in gizmos)
        {
            if (!ReferenceEquals(GroupOf(gizmo), asset) || gizmo.Members[0].Info is not { Flat: true } info)
                continue;
            // The same point the renderer turns about and the Scene Viewer draws (SharedTransformMatrix.PivotWorld), on the flat plane of this viewer: a hybrid group's 3D members are not boxed here, their depth is ignored
            if (SharedTransformMatrix.PivotWorld(asset, frame, info.CanvasW, info.CanvasH, withDepth: false) is { } world)
                gizmo.GroupPivotScreen = info.Map.ToWindow(world);
        }
    }

    /// <summary>
    /// Median Point + the Pivot tool: the members of a shared transform turn and scale about ONE point (its Anchor carried by Position), so with the Pivot tool on that point is shown on every box whose
    /// members all belong to one such group, in Edit group mode or not, and it is dragged like the group's pivot (<see cref="BeginDragCore"/> sends it to the group drag). Individual Origins has no single point.
    /// </summary>
    private void AttachSharedPivot(List<ViewerGizmo> gizmos, int frame)
    {
        if ((_controls & ScreenElementControlType.Pivot) == 0 || !_pivotShared)
            return;
        foreach (ViewerGizmo gizmo in gizmos)
        {
            if (GroupOf(gizmo) is not { PivotMode: SharedPivotMode.Median } asset || gizmo.Members[0].Info is not { Flat: true } info)
                continue;
            if (SharedTransformMatrix.PivotWorld(asset, frame, info.CanvasW, info.CanvasH, withDepth: false) is { } world)
                gizmo.GroupPivotScreen = info.Map.ToWindow(world);
        }
    }

    private bool BeginGroupDrag(ViewerGizmo gizmo, SharedTransformAsset shared, ScreenElementControlType type, int handle, SurfacePointer pointer)
    {
        if (type is not (ScreenElementControlType.Move or ScreenElementControlType.Resize or ScreenElementControlType.Rotate or ScreenElementControlType.Pivot))
            return false; // a corner pin or text edit has no meaning for a group
        if (gizmo.Members[0].Info is not { Flat: true } info)
            return false;

        int frame = Commands.PlayheadFrame;
        ClipEffects? basis = shared.Effects;
        GroupPose pose = ReadPose(basis, frame);
        double cw = info.CanvasW, ch = info.CanvasH;

        // Median Point: about the middle of the box. Individual Origins: about the group's own pivot (where its Anchor is drawn).
        Vector2 groupPivot = GroupDragMath.ToWorld(pose.Anchor, cw, ch) + GroupDragMath.ToWorld(pose.Position, cw, ch);
        Vector3 boxMiddle = info.Map.FromWindow(gizmo.Center, 0f);
        Vector2 centerWorld = _pivot == TransformPivotPoint.BoundingBoxCenter ? new Vector2(boxMiddle.X, boxMiddle.Y) : groupPivot;
        if (info.Map.ToWindow(new Vector3(centerWorld, 0f)) is not { } centerScreen)
            return false;

        List<Clip> clips = [.. gizmo.Members.Select(m => m.Clip)];
        Commands.BeginScrub(clips, EffectRegistry.Transform.Ref, "position");
        if (SessionManager.Instance.Current is not EffectScrubSession)
            return false;

        Dictionary<int, ParamValue> starts = [];
        foreach (Clip clip in clips)
            starts[clip.Id] = default;

        Vector2 grab = type == ScreenElementControlType.Resize && handle >= 0 ? gizmo.HandlePoint(handle) : new Vector2(pointer.X, pointer.Y);
        _drag = new GizmoDrag
        {
            PrimaryId = gizmo.Clip.Id,
            ClipIds = new HashSet<int>(starts.Keys),
            Starts = starts,
            ControlType = type,
            Start = pointer,
            StartValue = default,
            Handle = handle,
            Gizmo = gizmo,
            Center = centerScreen,
            LastAngle = AngleDegrees(centerScreen, pointer.X, pointer.Y),
            CanvasPixelWidth = Math.Max(1.0, gizmo.CanvasPixelWidth),
            CanvasPixelHeight = Math.Max(1.0, gizmo.CanvasPixelHeight),
            Group = new GroupDragState
            {
                Asset = shared,
                Basis = basis,
                Start = pose,
                Frame = frame,
                CenterWorld = centerWorld,
                CenterScreen = centerScreen,
                StartDistance = Math.Max(1.0, Vector2.Distance(grab, centerScreen)),
                CanvasW = cw,
                CanvasH = ch,
                Info = info,
            },
        };
        return true;
    }

    /// <summary>One mouse move of a group drag: the new values are shown live (no undo step).</summary>
    private void UpdateGroupDrag(GizmoDrag drag, SurfacePointer pointer)
    {
        GroupDragState g = drag.Group!;
        GroupPose s = g.Start;
        double cw = g.CanvasW, ch = g.CanvasH;
        List<SharedTransforms.ParamChange> changes;

        switch (drag.ControlType)
        {
            case ScreenElementControlType.Move:
                {
                    double dx = pointer.X - drag.Start.X, dy = pointer.Y - drag.Start.Y;
                    if (_modalKind == ScreenElementControlType.Move && _modalAxis != ModalAxis.None)
                    {
                        if (_modalAxis == ModalAxis.X)
                            dy = 0;
                        else
                            dx = 0;
                    }
                    else if (pointer.Shift)
                    {
                        if (Math.Abs(dx) >= Math.Abs(dy))
                            dy = 0;
                        else
                            dx = 0;
                    }
                    ParamValue position = GroupDragMath.Move(s.Position, dx, dy, drag.CanvasPixelWidth, drag.CanvasPixelHeight);
                    changes = [new("position", position, Components.X | Components.Y)];
                    g.Label = "Move group";
                    break;
                }
            case ScreenElementControlType.Rotate:
                {
                    // Added up move by move, so the turn keeps counting past 180 degrees (same as a clip's turn)
                    double angle = AngleDegrees(g.CenterScreen, pointer.X, pointer.Y);
                    double step = angle - drag.LastAngle;
                    step -= 360.0 * Math.Round(step / 360.0);
                    drag.TurnedDegrees += step;
                    drag.LastAngle = angle;
                    double turn = drag.TurnedDegrees * (ScenePolicy.RotationZClockwise ? 1.0 : -1.0);
                    if (pointer.Shift)
                        turn = Math.Round(turn / 15.0) * 15.0;
                    GroupPose r = GroupDragMath.RotateAbout(s, g.CenterWorld, turn, cw, ch);
                    changes = [new("rotation", r.Rotation, Components.Z), new("position", r.Position, Components.X | Components.Y)];
                    g.Label = "Rotate group";
                    break;
                }
            case ScreenElementControlType.Resize:
                {
                    double factor = Math.Max(0.01, Vector2.Distance(new Vector2(pointer.X, pointer.Y), g.CenterScreen) / g.StartDistance);
                    double fx = factor, fy = factor;
                    if (_modalKind == ScreenElementControlType.Resize && _modalAxis != ModalAxis.None)
                    {
                        if (_modalAxis == ModalAxis.X)
                            fy = 1.0;
                        else
                            fx = 1.0;
                    }
                    else if (drag.Handle is 4 or 6)
                    {
                        fx = 1.0; // the top / bottom side: only the height
                    }
                    else if (drag.Handle is 5 or 7)
                    {
                        fy = 1.0; // the right / left side: only the width
                    }
                    GroupPose r = GroupDragMath.ScaleAbout(s, g.CenterWorld, fx, fy, cw, ch);
                    changes = [new("scale", r.Scale, Components.X | Components.Y), new("position", r.Position, Components.X | Components.Y)];
                    g.Label = "Resize group";
                    break;
                }
            default: // Pivot: the dot goes where the mouse is, nothing the group draws moves
                {
                    Vector3 target = g.Info.Map.FromWindow(new Vector2(pointer.X, pointer.Y), 0f);
                    GroupPose r = GroupDragMath.MovePivot(s, new Vector2(target.X, target.Y), cw, ch);
                    changes = [new("anchor", r.Anchor, Components.X | Components.Y), new("position", r.Position, Components.X | Components.Y)];
                    g.Label = "Move group pivot";
                    break;
                }
        }

        g.Last = changes;
        SharedTransforms.PreviewParams(g.Asset, g.Basis, changes, g.Frame);
    }

    /// <summary>The mouse was let go: the group goes back to what it was, then the drag's result is written as ONE undo step (a click that did not move writes nothing).</summary>
    private void EndGroupDrag(GizmoDrag drag)
    {
        GroupDragState g = drag.Group!;
        Commands.EndScrub(false); // the anchor session wrote nothing and has nothing to write: it just ends
        SharedTransforms.EndPreview(g.Asset, g.Basis);
        if (drag.Moved && g.Last is { } changes)
            SharedTransforms.SetParams(g.Asset, g.Label, changes, g.Frame);
        _overlayFingerprint = 0;
        _hasSignature = false;
    }

    /// <summary>Esc / the mouse was lost: the group goes back to what it was (the anchor session is ended by the caller).</summary>
    private static void CancelGroupDrag(GizmoDrag? drag)
    {
        if (drag?.Group is { } g)
            SharedTransforms.EndPreview(g.Asset, g.Basis);
    }
}
