namespace SparkyEdit.ViewerPanel;

using SparkyEdit.PlaybackPipeline.GpuRendering;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.TrackPanel;
using SparkyEdit.TimelinePanel;
using SparkyEdit.Tracking;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;

/// <summary>
/// The Track tool of the viewer (the Track tab of the left panel drives it, see <see cref="TrackingSession"/>): while it is on, the Add buttons of the panel put a marker at the centre of the picture, a click on an existing marker selects it (Shift: adds it to the selection) and a drag draws a rubber band that selects the markers inside it. The picked point, the patch and the track are drawn over the picture whenever the Track tab is on screen.
/// </summary>
public sealed partial class CameraViewerWindow
{
    private bool _trackMode;                              // the Track tool is on: the next click on a selected video clip's picture picks the point
    private List<TrackTarget> _tracks = [];               // the pictures the tool works on (rebuilt every tick while the tool or the Track tab is on)
    private TrackTool.Drag? _trackDrag;                   // the point or a grip of the patch box is being dragged
    private int _trackHover = TrackTool.HandleNone;       // the grip under the mouse
    private TrackMarquee? _trackMarquee;                  // a press on the empty picture (or Shift on a marker) that is not let go yet: a click, or a rubber band when it moves

    /// <summary>A press with the Track tool on that did not land on a grip: let go without moving it drops the selection (or, with <see cref="Toggle"/>, flips a marker's selection); moved, it is a rubber band that selects.</summary>
    private sealed class TrackMarquee
    {
        public TrackMarquee(TrackTarget target, float x, float y, float u, float v, bool additive, TrackPoint? toggle)
        {
            Target = target;
            X0 = X1 = x;
            Y0 = Y1 = y;
            U = u;
            V = v;
            Additive = additive;
            Toggle = toggle;
        }

        public TrackTarget Target { get; }
        public float X0 { get; }
        public float Y0 { get; }
        public float X1 { get; set; }
        public float Y1 { get; set; }
        public float U { get; }
        public float V { get; }
        public bool Additive { get; }
        public TrackPoint? Toggle { get; }
        public bool Moved { get; set; }
    }

    /// <summary>The rubber band to draw (window pixels), or null.</summary>
    private System.Numerics.Vector4? TrackBand => _trackMarquee is { Moved: true } m ? new System.Numerics.Vector4(m.X0, m.Y0, m.X1, m.Y1) : null;

    /// <summary>The grip the overlay lights up: the one that is held, else the one under the mouse.</summary>
    private int TrackHotHandle => _trackDrag?.Handle ?? _trackHover;

    /// <summary>The Track tool: while on, a click on the picture of a selected video clip picks the point to track (the normal controls are off meanwhile).</summary>
    public bool TrackMode
    {
        get => _trackMode;
        set
        {
            if (_trackMode == value)
                return;
            AbortDrag();
            _trackMode = value;
            if (value)
            {
                PathMode = false;
                ParticleMode = false;
                MaskMode = false;
            }
            TrackingSession.Instance.SetPicking(value);
            _overlayFingerprint = 0;
            _hudKey = string.Empty;
            if (_surface != null)
                _surface.CursorShape = value ? ViewerCursor.Cross : ViewerCursor.Arrow;
        }
    }

    /// <summary>The Track tab asked for the tool to go on or off.</summary>
    private void OnTrackPickingChanged() => TrackMode = TrackingSession.Instance.Picking;

    /// <summary>The Track tab opened or closed / the pick changed: the overlay has to be drawn again.</summary>
    private void OnTrackSessionChanged()
    {
        _overlayFingerprint = 0;
    }

    /// <summary>
    /// Esc leaves the Track tool (or drops a grip or a rubber band that is held). With the tool on, Ctrl + A / Ctrl + Shift + A select / deselect the markers, Ctrl + C / X / V copy, cut and
    /// paste them and Delete removes them (see <see cref="TrackMarkerCommands"/>). With a picked point on screen the arrow keys move it one picture pixel (Shift: 10), Ctrl + Up / Down changes
    /// the patch size by 4, Tab switches between the two points of a 2-point marker. False when the key is none of these.
    /// </summary>
    public bool HandleTrackKey(Avalonia.Input.KeyEventArgs e)
    {
        if (e.Key == Avalonia.Input.Key.Escape)
        {
            if (_trackDrag != null || _trackMarquee != null)
            {
                AbortTrackDrag();
                return true;
            }
            if (!_trackMode)
                return false;
            TrackMode = false;
            return true;
        }

        TrackingSession session = TrackingSession.Instance;
        if (_trackDrag == null && _trackMarquee == null && _trackMode && TrackMarkerCommands.TryHandleKey(e))
            return true;

        if (_trackDrag != null || _trackMarquee != null || !(_trackMode || session.PanelOpen) || !session.HasPick || session.IsRunning || TrackEditableTarget() is not { } editable)
            return false;

        bool ctrl = (e.KeyModifiers & Avalonia.Input.KeyModifiers.Control) != 0;
        double step = (e.KeyModifiers & Avalonia.Input.KeyModifiers.Shift) != 0 ? 10.0 : 1.0;

        bool Nudge(double dx, double dy)
        {
            session.RebaseActiveToFrame(editable.Clip, editable.LocalFrame); // a marker that was not tracked moves to the frame it is nudged on
            session.NudgePick(dx, dy);
            return true;
        }

        switch (e.Key)
        {
            case Avalonia.Input.Key.Tab when !ctrl && session.HasSecond: session.SetAnchor(1 - session.Anchor); return true;
            case Avalonia.Input.Key.Left when !ctrl: return Nudge(-step, 0);
            case Avalonia.Input.Key.Right when !ctrl: return Nudge(step, 0);
            case Avalonia.Input.Key.Up when !ctrl: return Nudge(0, -step);
            case Avalonia.Input.Key.Down when !ctrl: return Nudge(0, step);
            case Avalonia.Input.Key.Up when ctrl: session.SetPatchSize(session.PatchSize + 4); return true;
            case Avalonia.Input.Key.Down when ctrl: session.SetPatchSize(session.PatchSize - 4); return true;
            default: return false;
        }
    }

    /// <summary>The picture where the active marker's point and box can be edited (the playhead is on its frame, or it was never tracked), or null.</summary>
    private TrackTarget? TrackEditableTarget()
    {
        TrackingSession session = TrackingSession.Instance;
        foreach (TrackTarget t in _tracks)
        {
            if (TrackTool.IsEditable(t, session))
                return t;
        }
        return null;
    }

    /// <summary>True when the tool needs the pictures of the selected clips this tick: it is on, or the Track tab shows a picked point.</summary>
    private bool TracksWanted => _trackMode || (TrackingSession.Instance.PanelOpen && TrackingSession.Instance.HasPick);

    /// <summary>
    /// The video clips of the selection AND the tracked clip (even when something else, like the pinned sticker, is selected: its point, box and path stay on the picture)
    /// with the window mapping of their picture at this frame.
    /// </summary>
    private List<TrackTarget> BuildTracks(RenderScene scene, int width, int height, EffectScrubSession? scrub)
    {
        List<TrackTarget> result = [];
        HashSet<int> seen = [];

        void Collect(List<ViewerGizmo> gizmos)
        {
            foreach (ViewerGizmo gizmo in gizmos)
            {
                foreach (GizmoMember member in gizmo.Members)
                {
                    Clip clip = member.Clip;
                    if (clip.Type != ClipType.Video || !seen.Add(clip.Id))
                        continue;

                    int sourceWidth = 1920, sourceHeight = 1080;
                    foreach (RenderLayer layer in scene.Layers)
                    {
                        if (layer.Source.Clip.Id == clip.Id && layer.SourceHeight > 0)
                        {
                            sourceWidth = layer.SourceWidth;
                            sourceHeight = layer.SourceHeight;
                            break;
                        }
                    }

                    if (TrackTarget.Make(clip, member.LocalFrame, member.FrameCorners, sourceWidth, sourceHeight) is { } target)
                        result.Add(target);
                }
            }
        }

        Collect(ViewerGizmo.FindAll(scene, width, height, null, _pivot, _transformSpace, _boxMemory, scrub));
        int tracked = TrackingSession.Instance.SourceClipId;
        if (TrackingSession.Instance.HasPick && !seen.Contains(tracked))
            Collect(ViewerGizmo.FindAll(scene, width, height, new HashSet<int> { tracked }, _pivot, _transformSpace, _boxMemory, scrub));
        return result;
    }

    /// <summary>
    /// A press while the Track tool is on: a click on a video clip's picture picks the point and leaves the tool. The mouse stays held, so the point can still be slid
    /// into place before letting go. False when the press hit no picture (it selects like usual).
    /// </summary>
    private bool TryPickTrackPoint(SurfacePointer pointer)
    {
        TrackingSession session = TrackingSession.Instance;
        if (session.IsRunning)
            return false;

        // the grips of the active marker first, then another marker's cross (it becomes the active one), then the empty picture (a new marker)
        if (TryGrabTrackHandle(pointer))
            return true;

        float scale = _surface?.PixelScale > 0f ? _surface.PixelScale : 1f;
        if (TrackTool.HitPoint(_tracks, session, pointer.X, pointer.Y, scale) is { } existing)
        {
            if (existing.Target.Clip.Track is { IsLocked: true })
                return false;
            if (pointer.Shift)
            {
                // Shift on a marker: it joins the selection (or leaves it) when the mouse is let go
                _trackMarquee = new TrackMarquee(existing.Target, pointer.X, pointer.Y, 0f, 0f, additive: true, existing.Marker);
                return true;
            }
            session.SelectPoint(existing.Marker);
            session.SetAnchor(existing.Anchor);
            int handle = existing.Center ? TrackTool.HandleCenter : TrackTool.Handle(TrackTool.HandleBody, existing.Anchor);
            _trackDrag = new TrackTool.Drag(existing.Target, handle, pointer.X, pointer.Y, session);
            _trackHover = handle;
            _overlayFingerprint = 0;
            return true;
        }

        if (TrackTool.HitPicture(_tracks, pointer.X, pointer.Y) is not { } hit)
            return false;
        if (hit.Target.Clip.Track is { IsLocked: true })
            return false;

        // the empty picture: a click drops the selection when the mouse is let go, a drag draws a rubber band that selects
        _trackMarquee = new TrackMarquee(hit.Target, pointer.X, pointer.Y, hit.U, hit.V, pointer.Shift, toggle: null);
        _overlayFingerprint = 0;
        return true;
    }

    /// <summary>A press with a picked point on screen: a grip of the patch box (or the box itself) under the mouse is taken. False when the press is none of those (the normal controls get it).</summary>
    private bool TryGrabTrackHandle(SurfacePointer pointer)
    {
        TrackingSession session = TrackingSession.Instance;
        if (!(_trackMode || session.PanelOpen) || !session.HasPick || session.IsRunning || _surface == null)
            return false;
        if (TrackTool.HitTest(_tracks, session, pointer.X, pointer.Y, _surface.PixelScale) is not { } grab)
            return false;
        if (grab.Target.Clip.Track is { IsLocked: true })
            return false;

        // grabbing a point (or a grip of its box) makes it the one that is edited; the diamond and the line belong to the whole marker
        if (!TrackTool.IsMarkerHandle(grab.Handle))
            session.SetAnchor(TrackTool.AnchorOf(grab.Handle));
        _trackDrag = new TrackTool.Drag(grab.Target, grab.Handle, pointer.X, pointer.Y, session);
        _trackHover = grab.Handle;
        _overlayFingerprint = 0;
        PumpDrag();
        return true;
    }

    /// <summary>The mouse is over the picture without a button: the grip under it lights up and the cursor says what a drag would do. True when a grip is under the mouse.</summary>
    private bool UpdateTrackHover(SurfacePointer pointer)
    {
        TrackingSession session = TrackingSession.Instance;
        int now = TrackTool.HandleNone;
        if ((_trackMode || session.PanelOpen) && session.HasPick && !session.IsRunning && _surface != null
            && TrackTool.HitTest(_tracks, session, pointer.X, pointer.Y, _surface.PixelScale) is { } over)
            now = over.Handle;

        if (_surface != null && now != TrackTool.HandleNone)
            _surface.CursorShape = TrackTool.CursorFor(now);
        if (now != _trackHover)
        {
            _trackHover = now;
            _overlayFingerprint = 0;
            PumpDrag();
        }
        return now != TrackTool.HandleNone;
    }

    private void DragTrack(TrackTool.Drag drag, SurfacePointer pointer)
    {
        float scale = _surface?.PixelScale > 0f ? _surface.PixelScale : 1f;
        if (!drag.Moved && Math.Abs(pointer.X - drag.StartX) < 2f * scale && Math.Abs(pointer.Y - drag.StartY) < 2f * scale)
            return; // a click without a drag changes nothing
        bool firstMove = !drag.Moved;
        drag.Moved = true;

        // the picture may have been rebuilt since the press: use the freshest mapping of the same clip
        TrackTarget target = drag.Target;
        foreach (TrackTarget t in _tracks)
        {
            if (t.Clip.Id == target.Clip.Id)
            {
                target = t;
                break;
            }
        }
        if (firstMove)
            TrackingSession.Instance.RebaseActiveToFrame(target.Clip, target.LocalFrame); // a marker that was not tracked is put down on the frame it is moved on
        // Alt: swing both points of a two point marker about their middle (rotate + scale); Alt + Shift: rotate only
        TrackTool.ApplyDrag(drag.WithTarget(target), TrackingSession.Instance, pointer.X, pointer.Y, pointer.Alt, pointer.Shift);
        _overlayFingerprint = 0;
        PumpDrag();
    }

    /// <summary>The mouse moves with the press held on the empty picture: past a few pixels it is a rubber band.</summary>
    private void DragTrackMarquee(TrackMarquee marquee, SurfacePointer pointer)
    {
        float scale = _surface?.PixelScale > 0f ? _surface.PixelScale : 1f;
        marquee.X1 = pointer.X;
        marquee.Y1 = pointer.Y;
        if (!marquee.Moved && Math.Abs(pointer.X - marquee.X0) < 4f * scale && Math.Abs(pointer.Y - marquee.Y0) < 4f * scale)
            return;
        if (marquee.Toggle == null)
            marquee.Moved = true; // a Shift press on a marker is only a click: it never becomes a band
        _overlayFingerprint = 0;
        PumpDrag();
    }

    /// <summary>The press was let go: a click drops the selection, or flips the selection of the marker Shift was held on; a rubber band selects the markers inside it.</summary>
    private void EndTrackMarquee(TrackMarquee marquee)
    {
        _trackMarquee = null;
        TrackingSession session = TrackingSession.Instance;
        if (!session.IsRunning)
        {
            if (marquee.Toggle is { } marker)
            {
                session.ToggleSelect(marker);
            }
            else if (marquee.Moved)
            {
                // the clip's picture may have been rebuilt since the press: use the freshest mapping
                TrackTarget target = marquee.Target;
                foreach (TrackTarget t in _tracks)
                {
                    if (t.Clip.Id == target.Clip.Id)
                    {
                        target = t;
                        break;
                    }
                }
                session.SelectMarkers(TrackTool.MarkersInBand(target, session, new System.Numerics.Vector4(marquee.X0, marquee.Y0, marquee.X1, marquee.Y1)), marquee.Additive);
            }
            else if (!marquee.Additive)
            {
                // a click on the empty picture adds nothing (markers come from the Add buttons of the panel, at the centre of the picture): it drops the selection
                session.Deselect();
            }
        }
        _overlayFingerprint = 0;
        PumpDrag();
    }

    private void EndTrackDrag(TrackTool.Drag drag)
    {
        _trackDrag = null;
        if (drag.Moved)
            TrackingSession.Instance.CommitPick(); // the spot is checked once, here
        _overlayFingerprint = 0;
        PumpDrag();
    }

    /// <summary>Drops a grip that is held (Esc, a tool switch, a lost mouse): the point and the box go back to what they were.</summary>
    private void AbortTrackDrag()
    {
        if (_trackMarquee != null)
        {
            _trackMarquee = null; // the band is dropped, nothing is selected or added
            _surface?.EndCapture();
            _overlayFingerprint = 0;
        }
        if (_trackDrag is not { } drag)
            return;
        _trackDrag = null;
        if (drag.Moved)
        {
            TrackTool.RestoreDrag(drag, TrackingSession.Instance);
            TrackingSession.Instance.CommitPick();
        }
        _surface?.EndCapture();
        _overlayFingerprint = 0;
    }
}
