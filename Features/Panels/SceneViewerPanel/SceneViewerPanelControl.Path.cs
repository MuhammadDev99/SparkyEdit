namespace SparkyEdit.SceneViewerPanel;

using Avalonia.Input;
using SparkyEdit.Paths;
using SparkyEdit.PlaybackPipeline.GpuRendering;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.ViewerPanel;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

/// <summary>
/// The Motion Path tool in the 3D Scene Viewer (the camera viewer's K tool, here on M). With it on, placing an object (move / turn / scale, G / S / R included) keys its
/// whole pose at the playhead (see <see cref="PathPose"/>), and the way the selected objects travel is drawn IN the scene: the curve their Position keys make (with Z),
/// an arrow on every leg, a mark on every key (green first, red last, blue where the playhead is), drawn exactly like the flat viewer draws its path (see PathDraw). With the tool on, every point
/// and every bezier handle can be grabbed and dragged in the scene (a point moves its key, a handle bends the curve), a marquee over empty space selects points, and G / S / R move /
/// scale / turn the selected POINTS; the edit mode (E) only switches the objects' own controls off so a click on empty space always means the points.
/// The keys stay the only truth (<see cref="PathOverlay3D"/> only reads them); nothing is written until a drag is released (one undo step).
/// </summary>
public sealed partial class SceneViewerPanelControl
{
    private static readonly Vector4 PathEdgeColor = new(0.04f, 0.03f, 0.0f, 1.0f);
    private static readonly Vector4 PathCurveColor = new(1.0f, 0.72f, 0.12f, 1.0f);
    private static readonly Vector4 PathPassedColor = new(1.0f, 1.0f, 1.0f, 1.0f);
    private static readonly Vector4 PathHandleColor = new(0.30f, 0.85f, 1.0f, 1.0f);
    private static readonly Vector4 PathStartColor = new(0.30f, 0.95f, 0.45f, 1f);
    private static readonly Vector4 PathEndColor = new(1.0f, 0.35f, 0.35f, 1f);
    private static readonly Vector4 PathNowColor = new(0.30f, 0.65f, 1.0f, 1f);
    private static readonly Vector4 PathNowDotColor = new(1.0f, 0.12f, 0.12f, 1f);
    private static readonly Vector4 PathHoverColor = new(1f, 1f, 1f, 1f);

    private const float PathHitReach = 13f; // window pixels (times the surface's pixel scale): how close the mouse must be to grab a point or a handle, as in the flat viewer

    private bool _pathMode;                                  // the Motion Path tool is on
    private bool _pathEdit;                                  // ... in its edit mode: the points / handles of the paths are what the mouse grabs
    private bool _pathModal;                                 // G / S / R is moving the selected PATH POINTS (not the objects)
    private double _pathCornerAt;
    private bool _pathCornerKeyDown;                         // W is held: it toggled sharp / smooth once, its key repeat must not toggle again
    private bool _pathRounding;                              // the V is running: the mouse sets how round the corners of the selected points get (_pathRoundShare)
    private double _pathRoundShare;
    private bool _pathRound = true;                          // the keys the tool makes round the path (Interpolation.Smooth)
    private int _pathStartFrame;                             // the timeline frame where the recording began
    private readonly PathOverlay3D _pathOverlay = new();
    private List<Clip> _pathClips = [];                      // the clips whose path was shown last (it stays while the path is edited, even if the selection is lost)
    private readonly HashSet<PathSelection> _pathSelected = [];
    private PathHover? _pathHover;
    private PathGrab? _pathGrab;                             // the point / handle under the mouse button (or the first selected point, for a G / S / R)
    private List<(Clip Clip, int KeyFrame, Vector3 Knot)> _pathGroupStart = []; // the selected points as they were when the grab began
    private PathEditPreview? _pathPreview;                   // what is SHOWN while the button is down (written on release)
    private Vector2 _pathGrabAt;                             // where the mouse was when the grab (or the key) began
    private bool _pathGrabMoved;
    private bool _pathGrabReset;                             // Alt+click on a handle: automatic again, on release (an Alt+DRAG is fine control)
    private bool _pathBandClick;                             // the marquee started on empty space outside the edit mode: a plain click (no drag) is still the normal click on the scene
    private bool _pathBandActive;                            // a marquee over the points is being dragged (not just a click)
    private bool _pathBandShift, _pathBandCtrl;
    private HashSet<PathSelection> _pathBandInitial = [];
    private Vector3 _pathModalPivot;                         // G / S / R on points: the middle of the selected points (world)
    private Vector2 _pathModalPivotScreen;
    private float _pathModalStartDistance, _pathModalLastAngle, _pathModalTurned;

    // ---------------------------------------------------------------- the tool ----------------------------------------------------------------

    /// <summary>True while the Motion Path tool is on.</summary>
    public bool PathMode
    {
        get => _pathMode;
        set
        {
            if (_pathMode == value)
                return;
            AbortDrag();
            _pathMode = value;
            if (!value)
            {
                _pathEdit = false;
                _pathClips = [];
                _pathSelected.Clear();
                _pathHover = null;
            }
            else
            {
                _pathStartFrame = Commands.PlayheadFrame; // the recording begins where the playhead is now
                SetParticleMode(false);
                SetPoseMode(false);
            }
            _needFull = true;
            _geoUploaded = false;
            Frame();
        }
    }

    /// <summary>The edit mode of the tool (E): the objects' controls are off and the points and handles of the selected paths can be dragged.</summary>
    public bool PathEdit
    {
        get => _pathEdit;
        set
        {
            value &= _pathMode;
            if (_pathEdit == value)
                return;
            AbortDrag();
            _pathEdit = value;
            _pathHover = null;
            _hoverHandle = -1;
            _needFull = true;
            _geoUploaded = false;
            Frame();
        }
    }

    /// <summary>
    /// Keys of the tool (only while it is on): B rounds / straightens the path, W (edit mode) makes the selected points sharp or smooth, V rounds their corners (move the mouse for how much), E toggles the edit mode,
    /// Ctrl+A / Ctrl+Shift+A select / drop every point, Delete removes the selected points' keys, Esc leaves the edit mode, then the tool. They never reach the clips.
    /// </summary>
    private bool HandlePathKey(Key key, KeyModifiers modifiers)
    {
        if (!_pathMode)
            return false;
        switch (key)
        {
            case Key.B when modifiers == KeyModifiers.None:
                TogglePathRound();
                return true;
            case Key.W when modifiers == KeyModifiers.None && _pathSelected.Count > 0:
                // W is a toggle: a held key repeats, which would flip the points back and forth (and pile up undo steps), so only the press counts (see HandleKeyUp)
                // (the guard also lets go after 2 s, so a lost key-up can never leave W dead)
                if (!_pathCornerKeyDown || _clock.Elapsed.TotalSeconds - _pathCornerAt > 2.0)
                {
                    _pathCornerKeyDown = true;
                    _pathCornerAt = _clock.Elapsed.TotalSeconds;
                    TogglePathCorners();
                }
                return true;
            case Key.V when modifiers == KeyModifiers.None && _pathSelected.Count > 0:
                BeginPathRound();
                return true;
            case Key.E when modifiers == KeyModifiers.None:
                PathEdit = !_pathEdit;
                return true;
            case Key.A when modifiers == KeyModifiers.Control:
                UpdatePathTrails();
                _pathSelected.Clear();
                _pathSelected.UnionWith(_pathOverlay.AllKnots());
                Frame();
                return true;
            case Key.A when modifiers == (KeyModifiers.Control | KeyModifiers.Shift):
                _pathSelected.Clear();
                Frame();
                return true;
            case Key.Delete or Key.Back:
                if (_pathSelected.Count > 0)
                    DeletePathPoints();
                return true;
            case Key.Escape:
                if (_pathEdit)
                    PathEdit = false; // first back to placing, then out of the tool
                else
                    PathMode = false;
                return true;
            default:
                return false;
        }
    }

    /// <summary>Round &lt;-&gt; straight: the setting for the keys to come, and the Position keys of the selected clips right now (ONE undo step).</summary>
    private void TogglePathRound()
    {
        _pathRound = !_pathRound;
        try
        {
            List<Clip> clips = [.. TimelineEditor.Clips.GetSelected()];
            PathPose.SetRound(clips, _pathRound);
        }
        catch (Exception ex)
        {
            SparkyEdit.TimelinePanel.Features.CommandFailure.Report("Could not change the path", ex);
        }
        _needFull = true;
        Frame();
    }

    private List<(Clip Clip, int KeyFrame)> SelectedPathPoints()
    {
        List<(Clip Clip, int KeyFrame)> points = [];
        if (TimelineContext.Instance.ActiveTimeline is not { } timeline)
            return points;
        foreach (Clip clip in timeline.Clips)
        {
            foreach (PathSelection point in _pathSelected)
            {
                if (point.ClipId == clip.Id)
                    points.Add((clip, point.KeyFrame));
            }
        }
        return points;
    }

    /// <summary>W: the selected points become sharp (no handles, no curve), or smooth again when they all were sharp. ONE undo step.</summary>
    private void TogglePathCorners()
    {
        List<(Clip Clip, int KeyFrame)> points = SelectedPathPoints();
        SparkyLogger.Log($"TogglePathCorners: {points.Count} point(s) of {_pathSelected.Count} selected found in the timeline", "W", "ScenePath");
        PathPose.SetCorners(points);
        _needFull = true;
        Frame();
    }

    /// <summary>
    /// V with path points selected: like G / S / R, no button is held; the further the mouse goes from where V was pressed the rounder the corners of the selected points get
    /// (shown live), a click or Enter confirms (ONE undo step), Esc or the right button cancels, Alt = fine control.
    /// </summary>
    private bool BeginPathRound()
    {
        if (!_pathMode || _pathSelected.Count == 0)
            return false;
        if (_pathRounding)
            return true; // already running (a held key repeats)
        if (_modal != ModalKind.None)
            AbortDrag(); // G, then V: the second key starts over with the first one put back
        if (!BeginPathModal(ModalKind.Grab))
            return false;
        _pathRounding = true;
        _pathRoundShare = PathPose.RoundShareMin;
        ShowPathRound();
        return true;
    }

    private List<(Clip Clip, int KeyFrame)> RoundPoints()
    {
        List<(Clip Clip, int KeyFrame)> points = [];
        foreach ((Clip clip, int keyFrame, Vector3 _) in _pathGroupStart)
            points.Add((clip, keyFrame));
        return points;
    }

    private void ShowPathRound()
    {
        PathPose.SetLiveRound(RoundPoints(), _pathRoundShare);
        _needFull = true;
        Frame();
    }

    /// <summary>The mouse moved during V: 250 pixels away from where V was pressed is the roundest.</summary>
    private void UpdatePathRound(SurfacePointer pointer)
    {
        float scale = _surface.PixelScale;
        if (scale <= 0f)
            scale = 1f;
        double distance = (new Vector2(pointer.X, pointer.Y) - _pathGrabAt).Length() / scale;
        if (pointer.Alt)
            distance *= 0.1;
        _pathRoundShare = Math.Clamp(distance / 250.0 * PathPose.RoundShareMax, PathPose.RoundShareMin, PathPose.RoundShareMax);
        ShowPathRound();
    }

    /// <summary>Delete: the selected points are removed (their pose keys at that frame), ONE undo step.</summary>
    private void DeletePathPoints()
    {
        PathPose.DeletePoints(SelectedPathPoints());
        _pathSelected.Clear();
        _pathHover = null;
        _needFull = true;
        Frame();
    }

    /// <summary>Drops everything a path drag / marquee / G-S-R had in progress, with nothing written (called by <see cref="AbortDrag"/>).</summary>
    private void AbortPathInteraction()
    {
        bool had = _pathGrab != null || _pathModal || _pathBandActive || _pathPreview != null;
        if (_pathModal)
            _surface.EndCapture(); // (a G / S / R on points that something else ended: the mouse is let go)
        _pathRounding = false;
        _pathModal = false;
        _pathGrab = null;
        _pathGroupStart = [];
        _pathPreview = null;
        _pathGrabMoved = false;
        _pathGrabReset = false;
        _pathBandActive = false;
        _pathBandClick = false;
        PathPose.SetLive(null);
        if (had)
            _needFull = true; // the objects are drawn again where their keys say
    }

    // ---------------------------------------------------------------- reading the paths ----------------------------------------------------------------

    /// <summary>Reads the selected clips' keys into the 3D path overlay (nothing, when the tool is off).</summary>
    private void UpdatePathTrails()
    {
        List<Clip> clips = [];
        if (_pathMode)
        {
            clips = [.. TimelineEditor.Clips.GetSelected()];
            if (clips.Count > 0)
                _pathClips = clips;
            else if (_pathEdit && _pathClips.Count > 0)
                clips = _pathClips; // nothing selected, but the path is being edited: it stays

            // The selected clips are the intent. With nothing selected the path of every object that moves at the playhead is shown
            if (clips.Count == 0 && TimelineContext.Instance.ActiveTimeline is { } timeline)
            {
                foreach (Clip candidate in timeline.Clips)
                {
                    if (candidate.Start <= _frame && _frame < candidate.End && PathPose.HasMotion(candidate))
                        clips.Add(candidate);
                }
            }
        }
        else if (!_pathOverlay.HasPath)
        {
            return;
        }

        double fps = TimelineContext.Instance.ActiveTimeline?.FrameRate.ToFps() ?? 30.0;
        PathView view = new(_frame, _pathStartFrame, fps, _pathRound, _pathEdit, SessionManager.Instance.Current as EffectScrubSession, _pathPreview,
            _pathSelected.Count > 0 ? _pathSelected : null, _pathHover);
        _pathOverlay.Update(clips, view);
    }

    /// <summary>The geometry hash must change whenever what the path tool draws changes.</summary>
    private int PathGeoSignature()
        => HashCode.Combine(_pathMode, _pathEdit, _pathModal, _pathOverlay.Version, _pathHover, _pathBandActive, _modalAxis);

    private bool PathThreeD(Clip clip)
    {
        foreach (Item item in _items)
        {
            if (item.Clip.Id == clip.Id)
                return item.ThreeD;
        }
        return true; // not on the screen at the playhead: shown with its Z (a flat clip simply ignores it)
    }

    private Vector3 PathWorld(Clip clip, Vector3 position) => WorldOf(new ParamValue(position.X, position.Y, position.Z), PathThreeD(clip));

    private Vector3 PathPosition(Clip clip, Vector3 world, Vector3 start)
    {
        ParamValue p = PositionOf(world, new ParamValue(start.X, start.Y, start.Z), PathThreeD(clip));
        return new Vector3((float)p.X, (float)p.Y, (float)p.Z);
    }

    // ---------------------------------------------------------------- picking ----------------------------------------------------------------

    /// <summary>
    /// The point or handle under the mouse (window pixels). The handles are those of the SELECTED points only (a click on a point selects it), where they are SHOWN (never closer
    /// to the point than <see cref="PathMinGripPixels"/>); a handle wins over a point where they overlap (a fresh handle lies on its point). Every point can be grabbed.
    /// The same rules as <see cref="PathOverlay.HitTest"/>.
    /// </summary>
    private PathGrab? PathHitTest(float x, float y)
    {
        Vector2 mouse = new(x, y);
        float scale = PathScale;
        float reach = PathHitReach * scale;
        float best = reach * reach;
        PathGrab? hit = null;

        // 1. the handles of the selected points
        foreach (Trail3D trail in _pathOverlay.Trails)
        {
            for (int i = 0; i < trail.Knots.Length; i++)
            {
                if (!trail.Editable[i] || trail.Corner[i])
                    continue;
                if (PathGripWindow(trail, i, true, scale) is { } outAt)
                {
                    float d = Vector2.DistanceSquared(mouse, outAt);
                    if (d <= best)
                    {
                        best = d;
                        hit = new PathGrab(trail.Clip, trail.KeyFrames[i], PathGrabKind.HandleOut, trail.Knots[i], PathUnproject(trail.Clip, outAt, trail.HandlesOut[i]), trail.HandlesIn[i]);
                    }
                }
                if (PathGripWindow(trail, i, false, scale) is { } inAt)
                {
                    float d = Vector2.DistanceSquared(mouse, inAt);
                    if (d < best)
                    {
                        best = d;
                        hit = new PathGrab(trail.Clip, trail.KeyFrames[i], PathGrabKind.HandleIn, trail.Knots[i], PathUnproject(trail.Clip, inAt, trail.HandlesIn[i]), trail.HandlesOut[i]);
                    }
                }
            }
        }
        if (hit != null)
            return hit;

        // 2. a point
        best = reach * reach;
        foreach (Trail3D trail in _pathOverlay.Trails)
        {
            for (int i = 0; i < trail.Knots.Length; i++)
            {
                if (_cam.Project(PathWorld(trail.Clip, trail.Knots[i])) is not { } at)
                    continue;
                float d = Vector2.DistanceSquared(mouse, at);
                if (d <= best)
                {
                    best = d;
                    hit = new PathGrab(trail.Clip, trail.KeyFrames[i], PathGrabKind.Knot, trail.Knots[i], trail.Knots[i]);
                }
            }
        }
        return hit;
    }

    /// <summary>The position of the point a window pixel shows, on the plane that faces the camera through <paramref name="near"/> (a position): where a grip that is SHOWN away from its real place really is.</summary>
    private Vector3 PathUnproject(Clip clip, Vector2 window, Vector3 near)
    {
        (Vector3 origin, Vector3 direction) = _cam.Ray(window.X, window.Y);
        if (!SceneMath.RayPlane(origin, direction, PathWorld(clip, near), _cam.Forward, out Vector3 hit))
            return near;
        return PathPosition(clip, hit, near);
    }

    /// <summary>The mouse moved with nothing grabbed (path tool on): finds the point / handle under it, which then lights up.</summary>
    private void UpdatePathHover(SurfacePointer pointer, bool overToolbar)
    {
        PathHover? next = null;
        if (!overToolbar && PathHitTest(pointer.X, pointer.Y) is { } hit)
            next = new PathHover(hit.Clip.Id, hit.KeyFrame, hit.Kind);
        if (next == _pathHover)
            return;
        _pathHover = next;
        Frame();
    }

    // ---------------------------------------------------------------- the mouse ----------------------------------------------------------------

    /// <summary>
    /// A press with the path tool on: a point / handle under the mouse is grabbed (and a point selected; Shift adds, Ctrl toggles), in the edit mode and outside it, like in the flat viewer.
    /// A miss in the edit mode starts a marquee over the points; outside it the press goes on as an ordinary press (see <see cref="PathBeginBand"/> for the marquee on empty space).
    /// True = the mouse is kept.
    /// </summary>
    private bool PathPress(SurfacePointer pointer)
    {
        if (SessionManager.Instance.IsActive)
            return false;
        if (PlaybackManager.Instance.IsPlaying)
            PlaybackManager.Instance.StopPlayback(); // a click while the project plays stops it ON THIS FRAME (the flat viewer does the same), the press then goes on

        UpdatePathTrails();
        if (PathHitTest(pointer.X, pointer.Y) is { } grab)
        {
            BeginPathGrab(grab, pointer);
            return true;
        }
        if (!_pathEdit)
            return false;

        // a miss in the edit mode: a click drops the selected points, a drag draws a marquee over the points
        PathBeginBand(pointer, click: false);
        return true;
    }

    /// <summary>Alt + press on a HANDLE (the only Alt press the path tool takes before the camera orbit): the click makes it automatic again, a drag is fine control. False for anything else.</summary>
    private bool PathAltPress(SurfacePointer pointer)
    {
        if (SessionManager.Instance.IsActive || PlaybackManager.Instance.IsPlaying)
            return false;
        UpdatePathTrails();
        if (PathHitTest(pointer.X, pointer.Y) is not { Kind: not PathGrabKind.Knot } grab)
            return false;
        BeginPathGrab(grab, pointer);
        return true;
    }

    private void BeginPathGrab(PathGrab grab, SurfacePointer pointer)
    {
        if (grab.Kind == PathGrabKind.Knot)
        {
            PathSelection point = new(grab.Clip.Id, grab.KeyFrame);
            if (pointer.Ctrl)
            {
                if (!_pathSelected.Remove(point))
                    _pathSelected.Add(point);
            }
            else if (pointer.Shift)
            {
                _pathSelected.Add(point);
            }
            else if (!_pathSelected.Contains(point))
            {
                _pathSelected.Clear();
                _pathSelected.Add(point);
            }
        }
        _pathGrab = grab;
        _pathGroupStart = grab.Kind == PathGrabKind.Knot ? _pathOverlay.KnotsOf(_pathSelected) : [];
        _pathPreview = null;
        PathPose.SetLive(null);
        _pathGrabMoved = false;
        _pathGrabReset = pointer.Alt && grab.Kind != PathGrabKind.Knot;
        _pathHover = new PathHover(grab.Clip.Id, grab.KeyFrame, grab.Kind);
        _pathGrabAt = new Vector2(pointer.X, pointer.Y);
        _mode = Mode.PathGrab;
        Frame();
    }

    /// <summary>
    /// A press on empty space with the path tool on: a click drops the selected points, a drag draws a marquee over the points (Shift adds, Ctrl toggles).
    /// <paramref name="click"/>: outside the edit mode a plain click (no drag) still does what a click on the scene always does (picks / drops the objects).
    /// </summary>
    private void PathBeginBand(SurfacePointer pointer, bool click)
    {
        _marqueeStart = _marqueeEnd = new Vector2(pointer.X, pointer.Y);
        _press = pointer;
        _pressBody = false;
        _pathBandInitial = [.. _pathSelected];
        _pathBandShift = pointer.Shift;
        _pathBandCtrl = pointer.Ctrl;
        _pathBandActive = false;
        _pathBandClick = click;
        _mode = Mode.PathBand;
    }

    /// <summary>
    /// A point / handle is dragged (or, with a G key, follows the mouse). The thing moves on the plane that faces the camera through where it was (or, with X / Y / Z, along that
    /// world axis), by how far the mouse went. POINT: snaps to the world grid when the snap is on (Ctrl inverts it), Shift = keep to the one world axis the mouse follows, Alt = fine control.
    /// HANDLE: Shift = move only this handle (the other side stays where it is; without Shift both move together, mirrored), Ctrl = keep its length (only the direction changes),
    /// Alt = fine control (an Alt+click without a move resets it to automatic). A handle keeps a minimum distance from its point on the screen, so it never hides under it.
    /// The same modifiers as the flat viewer's <c>DragPathGrab</c>.
    /// </summary>
    private void DragPathGrab(SurfacePointer pointer)
    {
        if (_pathGrab is not { } grab)
            return;
        float slack = 3f;
        if (!_pathGrabMoved && MathF.Abs(pointer.X - _pathGrabAt.X) < slack && MathF.Abs(pointer.Y - _pathGrabAt.Y) < slack)
            return; // still a click
        _pathGrabMoved = true;
        _pathGrabReset = false; // an Alt+DRAG is fine control; only an Alt+click resets

        bool three = PathThreeD(grab.Clip);
        Components mask = three ? Components.X | Components.Y | Components.Z : Components.X | Components.Y;
        Vector3 gripWorld = PathWorld(grab.Clip, grab.Grip);
        Vector3 delta = PathDelta(pointer, gripWorld, pointer.Alt ? 0.1f : 1f);
        if (grab.Kind == PathGrabKind.Knot && pointer.Shift)
            delta = PathShiftAxis(delta, gripWorld, new Vector2(pointer.X, pointer.Y) - _pathGrabAt, three);
        Vector3 target = gripWorld + delta;
        if (grab.Kind == PathGrabKind.Knot && (_snap ^ pointer.Ctrl) && !pointer.Alt)
            target = KeepLocked(SnapToWorld(target, MathF.Max(1e-4f, _snapMove)), gripWorld);
        if (!three)
            target.Z = gripWorld.Z;
        if (grab.Kind != PathGrabKind.Knot)
            target = PathHandleTarget(grab, gripWorld, target, pointer.Ctrl);

        Vector3 at = PathPosition(grab.Clip, target, grab.Grip);
        Vector3 knot = grab.Knot, other = grab.Other;
        _pathPreview = grab.Kind switch
        {
            PathGrabKind.Knot => new PathEditPreview(grab.Clip, grab.KeyFrame, new ParamValue(at.X, at.Y, at.Z), null, null, GroupMoves(grab, at), mask),
            PathGrabKind.HandleOut => new PathEditPreview(grab.Clip, grab.KeyFrame, null, new ParamValue(at.X - knot.X, at.Y - knot.Y, at.Z - knot.Z),
                pointer.Shift ? new ParamValue(knot.X - other.X, knot.Y - other.Y, knot.Z - other.Z) : null, null, mask),
            _ => pointer.Shift
                ? new PathEditPreview(grab.Clip, grab.KeyFrame, null, new ParamValue(other.X - knot.X, other.Y - knot.Y, other.Z - knot.Z),
                    new ParamValue(knot.X - at.X, knot.Y - at.Y, knot.Z - at.Z), null, mask)
                : new PathEditPreview(grab.Clip, grab.KeyFrame, null, new ParamValue(knot.X - at.X, knot.Y - at.Y, knot.Z - at.Z), null, null, mask),
        };
        PathPose.SetLive(_pathPreview); // the object follows the point (and the handle) while it is dragged
        _needFull = true;
    }

    /// <summary>
    /// Shift on a dragged point: it keeps to ONE world axis, the one whose line on the screen the mouse follows best (the flat viewer keeps to the horizontal or the vertical line;
    /// here the three world axes are the lines). <paramref name="moved"/> is how far the mouse went on the screen.
    /// </summary>
    private Vector3 PathShiftAxis(Vector3 delta, Vector3 anchor, Vector2 moved, bool three)
    {
        if (moved.LengthSquared() < 1e-6f || _cam.Project(anchor) is not { } origin)
            return delta;
        Vector2 heading = Vector2.Normalize(moved);
        float reach = _cam.WorldPerPixel(anchor) * 60f;
        Vector3 best = delta;
        float bestFit = -1f;
        for (int axis = 0; axis < (three ? 3 : 2); axis++)
        {
            Vector3 direction = axis == 0 ? Vector3.UnitX : axis == 1 ? Vector3.UnitY : Vector3.UnitZ;
            if (_cam.Project(anchor + (direction * reach)) is not { } tip)
                continue;
            Vector2 line = tip - origin;
            if (line.LengthSquared() < 1e-6f)
                continue;
            float fit = MathF.Abs(Vector2.Dot(Vector2.Normalize(line), heading));
            if (fit > bestFit)
            {
                bestFit = fit;
                best = direction * Vector3.Dot(delta, direction);
            }
        }
        return best;
    }

    /// <summary>
    /// Where a dragged HANDLE really goes: Ctrl keeps its length (only the direction changes), and it never sits closer to its point than <see cref="PathMinGripPixels"/> on the screen
    /// (it would hide under the point; W makes a point sharp, with no handles at all).
    /// </summary>
    private Vector3 PathHandleTarget(PathGrab grab, Vector3 gripWorld, Vector3 target, bool keepLength)
    {
        Vector3 knot = PathWorld(grab.Clip, grab.Knot);
        Vector3 offset = target - knot;
        if (keepLength)
        {
            float length = offset.Length();
            if (length > 1e-6f)
                offset *= (gripWorld - knot).Length() / length;
        }
        float least = PathMinGripPixels * PathScale;
        if (_cam.Project(knot) is { } knotAt && _cam.Project(knot + offset) is { } gripAt)
        {
            float shown = Vector2.Distance(knotAt, gripAt);
            if (shown < least)
            {
                if (shown > 0.01f)
                    offset *= least / shown;
                else
                {
                    Vector3 heading = gripWorld - knot;
                    heading = heading.LengthSquared() > 1e-12f ? Vector3.Normalize(heading) : Vector3.UnitX;
                    offset = heading * (_cam.WorldPerPixel(knot) * least);
                }
            }
        }
        return knot + offset;
    }

    /// <summary>The world offset the mouse has gone since the grab began, on the plane facing the camera through <paramref name="anchor"/> (or along / off the axis picked with X / Y / Z).</summary>
    private Vector3 PathDelta(SurfacePointer now, Vector3 anchor, float fine)
    {
        (Vector3 o0, Vector3 d0) = _cam.Ray(_pathGrabAt.X, _pathGrabAt.Y);
        (Vector3 o1, Vector3 d1) = _cam.Ray(now.X, now.Y);

        int axis = _modalAxis switch { ModalAxis.X => 0, ModalAxis.Y => 1, ModalAxis.Z => 2, _ => -1 };
        if (axis >= 0)
        {
            Vector3 direction = axis == 0 ? Vector3.UnitX : axis == 1 ? Vector3.UnitY : Vector3.UnitZ;
            if (SceneMath.LineParam(anchor, direction, o0, d0, out float t0) && SceneMath.LineParam(anchor, direction, o1, d1, out float t1))
                return direction * ((t1 - t0) * fine);
            return Vector3.Zero;
        }

        Vector3 normal = _cam.Forward;
        if (!SceneMath.RayPlane(o0, d0, anchor, normal, out Vector3 hit0) || !SceneMath.RayPlane(o1, d1, anchor, normal, out Vector3 hit1))
            return Vector3.Zero;
        Vector3 delta = (hit1 - hit0) * fine;
        return _modalAxis switch
        {
            ModalAxis.NotX => new Vector3(0f, delta.Y, delta.Z),
            ModalAxis.NotY => new Vector3(delta.X, 0f, delta.Z),
            ModalAxis.NotZ => new Vector3(delta.X, delta.Y, 0f),
            _ => delta,
        };
    }

    /// <summary>After snapping: the components the picked axis keeps are put back to where the thing was.</summary>
    private Vector3 KeepLocked(Vector3 snapped, Vector3 start) => _modalAxis switch
    {
        ModalAxis.X => new Vector3(snapped.X, start.Y, start.Z),
        ModalAxis.Y => new Vector3(start.X, snapped.Y, start.Z),
        ModalAxis.Z => new Vector3(start.X, start.Y, snapped.Z),
        ModalAxis.NotX => new Vector3(start.X, snapped.Y, snapped.Z),
        ModalAxis.NotY => new Vector3(snapped.X, start.Y, snapped.Z),
        ModalAxis.NotZ => new Vector3(snapped.X, snapped.Y, start.Z),
        _ => snapped,
    };

    /// <summary>A point that is part of a selection of several is dragged WITH the others: each gets the same offset as the grabbed one (null when only this point moves).</summary>
    private List<PathKnotMove>? GroupMoves(PathGrab grab, Vector3 at)
    {
        if (_pathSelected.Count < 2 || !_pathSelected.Contains(new PathSelection(grab.Clip.Id, grab.KeyFrame)))
            return null;
        Vector3 delta = at - grab.Knot;
        List<PathKnotMove> moves = [];
        foreach ((Clip clip, int keyFrame, Vector3 knot) in _pathGroupStart)
        {
            if (!_pathSelected.Contains(new PathSelection(clip.Id, keyFrame)))
                continue;
            if (clip.Id == grab.Clip.Id && keyFrame == grab.KeyFrame)
                continue;
            moves.Add(new PathKnotMove(clip, keyFrame, new ParamValue(knot.X + delta.X, knot.Y + delta.Y, knot.Z + delta.Z)));
        }
        return moves.Count > 0 ? moves : null;
    }

    /// <summary>The button went up on a point / handle: ONE undo step (or nothing, for a click).</summary>
    private void EndPathGrab(SurfacePointer pointer)
    {
        PathGrab? grab = _pathGrab;
        PathEditPreview? preview = _pathPreview;
        _pathGrab = null;
        _pathPreview = null;
        _pathGrabMoved = false;
        _pathHover = null; // found again with the next mouse move
        PathPose.SetLive(null);
        bool reset = _pathGrabReset;
        _pathGrabReset = false;
        if (reset && grab is { } resetGrab)
        {
            PathPose.CommitEdit(resetGrab.Clip, resetGrab.KeyFrame, null, true, null); // Alt+click on a handle: automatic again
        }
        else if (grab is { } g && preview is { } shown)
        {
            if (shown is { Group: { Count: > 0 } group } && shown.Position is { } position && shown.Handle == null)
            {
                // several points dragged together: ONE undo step for all of them
                List<(Clip Clip, int KeyFrame, ParamValue Position)> all = [(g.Clip, g.KeyFrame, position)];
                foreach (PathKnotMove move in group)
                    all.Add((move.Clip, move.KeyFrame, move.Position));
                PathPose.CommitMoves(all, shown.Mask);
            }
            else
            {
                PathPose.CommitEdit(g.Clip, g.KeyFrame, shown.Position, shown.Handle != null, shown.Handle, shown.HandleIn, shown.Mask);
            }
        }
        _needFull = true; // the objects are drawn again with the new keys
        Frame();
    }

    /// <summary>The mouse moved with a marquee over the points started: the points inside the band are selected as it grows (Shift adds to the ones selected before, Ctrl toggles them).</summary>
    private void DragPathBand(SurfacePointer pointer)
    {
        _marqueeEnd = new Vector2(pointer.X, pointer.Y);
        if (!_pathBandActive && Vector2.Distance(_marqueeEnd, _marqueeStart) < 4f)
            return; // still a click
        _pathBandActive = true;

        Vector2 min = Vector2.Min(_marqueeStart, _marqueeEnd), max = Vector2.Max(_marqueeStart, _marqueeEnd);
        List<PathSelection> inside = [];
        foreach (Trail3D trail in _pathOverlay.Trails)
        {
            for (int i = 0; i < trail.Knots.Length; i++)
            {
                if (_cam.Project(PathWorld(trail.Clip, trail.Knots[i])) is { } at && at.X >= min.X && at.X <= max.X && at.Y >= min.Y && at.Y <= max.Y)
                    inside.Add(new PathSelection(trail.Clip.Id, trail.KeyFrames[i]));
            }
        }
        _pathSelected.Clear();
        if (_pathBandCtrl)
        {
            _pathSelected.UnionWith(_pathBandInitial);
            foreach (PathSelection point in inside)
            {
                if (!_pathSelected.Remove(point))
                    _pathSelected.Add(point);
            }
        }
        else
        {
            if (_pathBandShift)
                _pathSelected.UnionWith(_pathBandInitial);
            _pathSelected.UnionWith(inside);
        }
        Frame();
    }

    /// <summary>The button went up after a marquee (or a click on empty space, which drops the selected points).</summary>
    private void EndPathBand(SurfacePointer pointer)
    {
        bool plainClick = !_pathBandActive;
        if (plainClick && !_pathBandShift && !_pathBandCtrl)
            _pathSelected.Clear(); // a click on empty space takes the handles away
        bool clickOnScene = plainClick && _pathBandClick;
        _pathBandActive = false;
        _pathBandClick = false;
        _pathBandInitial = [];
        if (clickOnScene)
            ClickPick(pointer); // outside the edit mode the click is still the normal click on the scene
        Frame();
    }

    // ---------------------------------------------------------------- G / S / R on the selected points ----------------------------------------------------------------

    /// <summary>
    /// G / S / R with path points selected: every selected point is moved / scaled / turned by the mouse (no button held), measured from where the key went down.
    /// S and R work around the middle of the selected points; X / Y / Z keep it to that axis. Nothing is written until it is confirmed (see <see cref="EndPathModal"/>).
    /// </summary>
    private bool BeginPathModal(ModalKind kind)
    {
        if (_drag != null || _pathGrab != null || _mode != Mode.None || SessionManager.Instance.IsActive || PlaybackManager.Instance.IsPlaying)
            return false;

        UpdatePathTrails();
        List<(Clip Clip, int KeyFrame, Vector3 Knot)> knots = _pathOverlay.KnotsOf(_pathSelected);
        if (knots.Count == 0)
            return false; // the selection is stale (those points are not shown): the key moves the objects as before

        Vector2 at = _lastMouse;
        Vector3 sum = Vector3.Zero;
        int primary = 0;
        float best = float.MaxValue;
        for (int i = 0; i < knots.Count; i++)
        {
            Vector3 world = PathWorld(knots[i].Clip, knots[i].Knot);
            sum += world;
            if (_cam.Project(world) is { } screen)
            {
                float d = Vector2.DistanceSquared(screen, at);
                if (d < best)
                {
                    best = d;
                    primary = i;
                }
            }
        }
        _pathModalPivot = sum / knots.Count;
        _pathModalPivotScreen = _cam.Project(_pathModalPivot) ?? (at - new Vector2(120f, 0f));
        Vector2 offset = at - _pathModalPivotScreen;
        _pathModalStartDistance = offset.Length();
        _pathModalLastAngle = MathF.Atan2(offset.Y, offset.X);
        _pathModalTurned = 0f;

        (Clip clip, int keyFrame, Vector3 knot) = knots[primary];
        _pathGrab = new PathGrab(clip, keyFrame, PathGrabKind.Knot, knot, knot);
        _pathGroupStart = knots;
        _pathPreview = null;
        PathPose.SetLive(null);
        _pathGrabMoved = true; // no click slack: the points follow the mouse from the first pixel
        _pathGrabAt = at;
        _pathHover = null;

        _pathModal = true;
        _modal = kind;
        _modalAxis = ModalAxis.None;
        _mode = Mode.PathModal;
        _surface.BeginCapture(); // the mouse keeps steering even outside the window
        _needFull = true;
        Frame();
        return true;
    }

    /// <summary>The mouse moved during a G / S / R on points: shows the points as they will be (nothing is written yet).</summary>
    private void UpdatePathModal(SurfacePointer pointer)
    {
        if (!_pathModal || _pathGrab is not { } grab)
            return;
        if (_pathRounding)
        {
            UpdatePathRound(pointer);
            return;
        }

        Vector2 mouse = new(pointer.X, pointer.Y);
        Vector3 pivot = _pathModalPivot;
        Func<Vector3, Vector3> map;
        switch (_modal)
        {
            case ModalKind.Rotate:
            {
                Vector2 m = mouse - _pathModalPivotScreen;
                if (m.LengthSquared() > 1f)
                {
                    float now = MathF.Atan2(m.Y, m.X);
                    float step = now - _pathModalLastAngle;
                    while (step > MathF.PI)
                        step -= 2f * MathF.PI;
                    while (step < -MathF.PI)
                        step += 2f * MathF.PI;
                    _pathModalTurned += step; // (added up, so it can be turned round more than once)
                    _pathModalLastAngle = now;
                }
                Vector3 toEye = Vector3.Normalize(_cam.Eye - pivot);
                int picked = _modalAxis switch { ModalAxis.X => 0, ModalAxis.Y => 1, ModalAxis.Z => 2, _ => -1 };
                Vector3 axis = picked == 0 ? Vector3.UnitX : picked == 1 ? Vector3.UnitY : picked == 2 ? Vector3.UnitZ : toEye;
                float facing = Vector3.Dot(axis, toEye);
                float side = picked >= 0 && MathF.Abs(facing) > 0.05f ? MathF.Sign(facing) : 1f; // an axis that points away from the viewer turns the other way round
                Matrix4x4 turn = Matrix4x4.CreateFromAxisAngle(axis, -_pathModalTurned * side);
                map = p => pivot + Vector3.Transform(p - pivot, turn);
                break;
            }
            case ModalKind.Scale:
            {
                const float Soft = 30f;
                float f = (Vector2.Distance(mouse, _pathModalPivotScreen) + Soft) / (_pathModalStartDistance + Soft);
                Vector3 s = _modalAxis switch
                {
                    ModalAxis.X => new Vector3(f, 1f, 1f),
                    ModalAxis.Y => new Vector3(1f, f, 1f),
                    ModalAxis.Z => new Vector3(1f, 1f, f),
                    ModalAxis.NotX => new Vector3(1f, f, f),
                    ModalAxis.NotY => new Vector3(f, 1f, f),
                    ModalAxis.NotZ => new Vector3(f, f, 1f),
                    _ => new Vector3(f, f, f),
                };
                map = p => pivot + ((p - pivot) * s);
                break;
            }
            default:
            {
                Vector3 primaryWorld = PathWorld(grab.Clip, grab.Knot);
                Vector3 delta = PathDelta(pointer, primaryWorld, pointer.Alt ? 0.1f : 1f);
                if (pointer.Shift && _modalAxis == ModalAxis.None)
                    delta = PathShiftAxis(delta, primaryWorld, mouse - _pathGrabAt, PathThreeD(grab.Clip));
                if ((_snap ^ pointer.Ctrl) && !pointer.Alt)
                    delta = KeepLocked(SnapToWorld(primaryWorld + delta, MathF.Max(1e-4f, _snapMove)), primaryWorld) - primaryWorld;
                map = p => p + delta;
                break;
            }
        }

        Vector3 Place(Clip owner, Vector3 start) => PathPosition(owner, map(PathWorld(owner, start)), start);

        Vector3 primaryAt = Place(grab.Clip, grab.Knot);
        List<PathKnotMove> moves = [];
        foreach ((Clip clip, int keyFrame, Vector3 knot) in _pathGroupStart)
        {
            if (clip.Id == grab.Clip.Id && keyFrame == grab.KeyFrame)
                continue;
            Vector3 to = Place(clip, knot);
            moves.Add(new PathKnotMove(clip, keyFrame, new ParamValue(to.X, to.Y, to.Z)));
        }
        Components all = Components.X | Components.Y | Components.Z; // (a flat clip's Z is put back as it was: PathPosition keeps it)
        _pathPreview = new PathEditPreview(grab.Clip, grab.KeyFrame, new ParamValue(primaryAt.X, primaryAt.Y, primaryAt.Z), null, null, moves.Count > 0 ? moves : null, all);
        PathPose.SetLive(_pathPreview);
        _needFull = true;
    }

    /// <summary>Ends the G / S / R on points: <paramref name="commit"/> writes the new positions (ONE undo step), otherwise everything is put back.</summary>
    private void EndPathModal(bool commit)
    {
        PathGrab? grab = _pathGrab;
        PathEditPreview? preview = _pathPreview;
        bool rounding = _pathRounding;
        double roundShare = _pathRoundShare;
        List<(Clip Clip, int KeyFrame)> roundPoints = rounding ? RoundPoints() : [];
        _pathRounding = false;
        _pathModal = false;
        _pathGrab = null;
        _pathPreview = null;
        _pathGrabMoved = false;
        _pathHover = null;
        PathPose.SetLive(null);
        if (commit && rounding)
            PathPose.CommitRound(roundPoints, roundShare);
        else if (commit && grab is { } g && preview is { Position: { } position } shown)
        {
            List<(Clip Clip, int KeyFrame, ParamValue Position)> all = [(g.Clip, g.KeyFrame, position)];
            if (shown.Group != null)
            {
                foreach (PathKnotMove move in shown.Group)
                    all.Add((move.Clip, move.KeyFrame, move.Position));
            }
            PathPose.CommitMoves(all, shown.Mask);
        }
        _needFull = true;
    }
}
