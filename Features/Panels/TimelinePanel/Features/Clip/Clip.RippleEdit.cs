namespace SparkyEdit.TimelinePanel.Features;

using Avalonia;
using SparkyEdit.Features;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;

/// <summary>
/// Ripple edit tool: dragging a clip edge trims or extends that clip, and everything behind the edit point moves by
/// the same amount, so no gap is left when trimming and nothing is overwritten when extending. A tail edit keeps the
/// clip where it is and moves its end; a head edit keeps the clip's start where it is, moves its source in-point and
/// pulls (or pushes) the rest of the timeline (see <see cref="ClipOperations.GetRippleLimits"/> for the exact limits).
///
/// Press   : on a clip edge (the edge zone on either side of the clip works; never on a locked track). The tool selects
///           WHOLE clips (marquee, click), never edges; the edge is only hover feedback. A press on an edge of an
///           unselected clip selects that clip (and the clips linked to it; Shift / Ctrl add to the current selection),
///           a press on an edge of a selected clip keeps the selection. A press anywhere else (empty space, a clip body)
///           is not ours: it starts the marquee, see TimelineInput.BeginMarquee.
/// Drag    : after a small threshold the pressed edge follows the pointer, and so does the same edge of EVERY selected
///           clip (and of the clips linked to them): they all ripple by the SAME distance, limited by what every clip
///           involved can give. Several clips per track are fine: the clips between / behind the edit points move along,
///           so the gaps stay. Only the tracks that have an edited clip change, every other track is never touched.
///           Only the view state changes while dragging (every clip that changes or moves is previewed with the values
///           <see cref="ClipOperations.GetRippleResults"/> will commit, plus a ClipRippleEditSession), so the committed
///           RippleEdit can never differ from the preview. The edge glow turns red when the pointer asks for more than
///           the clips can give.
/// Snapping: while dragging, the dragged edges is pulled onto nearby snap targets (frame 0, playhead, work area, markers and the
///           edges of clips that are not part of the edit or moved along by it, see <see cref="SnapSession"/>) and an amber guide shows where it
///           landed. Holding Ctrl while dragging ignores snapping.
/// Release : exactly one engine RippleEdit. Escape cancels and nothing has changed.
///
/// The pointer is tracked in content space (frame), so wheel scrolling and zooming keep the edge under the cursor.
/// </summary>
public sealed class RippleEditInteractions : IInputListener, ISingleton<RippleEditInteractions>
{
    public static RippleEditInteractions Instance { get; } = new();

    private readonly EdgeSnap _snap = new(); // magnetic snapping of the dragged edge (Ctrl ignores it)
    private const double DragThreshold = 2.0; // logical px before a press becomes a drag

    private bool _pending; // pressed on an edge, threshold not crossed yet
    private bool _active; // the edge follows the pointer
    private Point _pressLocal;
    private Point _lastRaw; // last canvas-local pointer position (unclamped)
    private float _anchorFrame; // frame under the pointer at press (float, content space)
    private ClipEdge _edge; // the edge of every clip in _clips that is being edited

    private readonly List<Clip> _clips = []; // the edited clips: one per track, the pressed clip first
    private readonly HashSet<Clip> _edited = [];
    private readonly List<ClipViewState> _previewed = []; // every view currently showing a preview
    private int _minDelta; // the committed delta stays inside [min, max]
    private int _maxDelta;
    private int _frameDelta;
    private bool _atLimit;

    private RippleEditInteractions() { }

    private static bool IsRippleTool => TimelineContext.Instance.SelectedTool == TimelineTool.RippleEdit;

    // =====================================================================
    // IInputListener
    // =====================================================================

    public void Drag(InputPhase phase, InputContext ctx)
    {
        switch (phase)
        {
            case InputPhase.Begin:
                Begin(ctx);
                break;
            case InputPhase.Update:
                Update(ctx);
                break;
            case InputPhase.End:
                End(ctx);
                break;
            case InputPhase.Cancel:
                Cancel();
                break;
        }
    }

    public bool Shortcut(ShortcutAction action)
    {
        if ((_pending || _active) && action is ShortcutAction.CancelDrag or ShortcutAction.CancelInteraction)
        {
            Cancel();
            return true;
        }
        return false;
    }

    public void Wheel(double delta, InputContext ctx)
    {
        // Registered after TimelineInput, so the viewport has already scrolled / zoomed by now:
        // the frame under the stationary pointer changed.
        if (_active && TimelineContext.Instance.ActiveCanvas is { } canvas)
        {
            ApplyRipple(canvas, _lastRaw, force: true);
            canvas.Invalidate();
        }
    }

    // =====================================================================
    // Press
    // =====================================================================

    private void Begin(InputContext ctx)
    {
        Reset();

        if (ctx.Button != MouseButton.Primary || !IsRippleTool)
            return;

        if (TimelineContext.Instance.ActiveCanvas is not { } canvas || !TimelineInput.TryGetCanvasLocalPoint(ctx, out Point p))
            return;

        // No select type check: this tool decides what its marquee selects itself (see TimelineInput.BeginMarquee)

        var hit = canvas.HitTest((float)p.X, (float)p.Y);

        // Only a clip edge counts (the edge zones are never reported on a locked track)
        if (!hit.IsClip || hit.ClipHit is not { Edge: { } edge } clipHit)
            return;

        Clip pressed = clipHit.Clip;
        if (pressed.Track == null || pressed.Track.IsLocked)
            return;

        bool shift = ctx.Modifiers.HasFlag(Modifiers.Shift);
        bool ctrl = ctx.Modifiers.HasFlag(Modifiers.Ctrl);

        // The pressed clip and the clips linked to it (the audio of a video clip)
        HashSet<Clip> pressedSet = [pressed];
        AddLinked(pressedSet);

        // Gaps and clips are never selected together
        TimelineEditor.Gaps.Deselect();

        // A press on an edge of a selected clip keeps the selection: the same edge of every selected clip ripples
        if (pressed.SelectType == ClipSelectType.None)
        {
            // Otherwise the pressed clip (and the clips linked to it) becomes the selection. Shift / Ctrl add to the
            // current selection.
            Dictionary<Clip, ClipSelectType> types = [];
            if (!shift && !ctrl)
            {
                var selected = TimelineEditor.Clips.GetSelected();
                for (int i = 0; i < selected.Count; i++)
                    types[selected[i]] = ClipSelectType.None;
            }

            foreach (Clip c in pressedSet)
                types[c] = ClipSelectType.Full;

            List<SelectClip> changes = [];
            foreach (var (clip, selectType) in types)
                changes.Add(new SelectClip(clip, selectType));
            TimelineEditor.Clips.Select(changes);

            if (!shift && !ctrl)
            {
                TransitionInteractions.ClearSelection();
                MarkerInteractions.ClearSelection();
            }
        }

        // The edit set: the pressed clip, every selected clip, and all the clips linked to any of them
        HashSet<Clip> set = [pressed];
        var all = TimelineEditor.Clips.GetSelected();
        for (int i = 0; i < all.Count; i++)
            set.Add(all[i]);

        AddLinked(set);

        // A clip on a locked track cannot be edited
        set.RemoveWhere(c => c.Track == null || c.Track.IsLocked);
        if (!set.Contains(pressed))
            return;

        // Every clip of the edit set takes part, several on the same track too: the engine keeps the gaps between them
        // (the preview uses the very same GetRippleResults). The pressed clip comes first.
        _edge = edge;
        _clips.Clear();
        _clips.Add(pressed);
        foreach (Clip c in set)
        {
            if (!ReferenceEquals(c, pressed))
                _clips.Add(c);
        }

        _edited.Clear();
        _edited.UnionWith(_clips);

        (_minDelta, _maxDelta) = ClipOperations.GetRippleLimits(_clips, edge);

        _pressLocal = p;
        _lastRaw = p;
        _anchorFrame = canvas.LocalXToFrame((float)p.X);
        _pending = true;

        // The press made the hover state go empty (a drag owns the pointer): keep the ripple cursor of the pressed edge
        // for the gesture
        TimelineCursorController.Instance.BeginGesture(
            edge == ClipEdge.Head ? TimelineCursor.RippleEditHead : TimelineCursor.RippleEditTail);

        // Capture: Escape (CancelDrag) reaches us and moves / release keep coming past the canvas edge
        InputDispatcher.Instance.CaptureDrag(this);
    }

    /// <summary>Adds the clips linked to any clip of the set (e.g. the audio of a video clip), so they stay in sync.</summary>
    private static void AddLinked(HashSet<Clip> set)
    {
        HashSet<int> linkIds = [];
        foreach (Clip c in set)
        {
            if (c.LinkId is int id)
                linkIds.Add(id);
        }

        if (linkIds.Count == 0)
            return;

        var all = TimelineEditor.Clips.GetAll();
        for (int i = 0; i < all.Count; i++)
        {
            if (all[i].LinkId is int id && linkIds.Contains(id))
                set.Add(all[i]);
        }
    }

    // =====================================================================
    // Drag
    // =====================================================================

    private void Update(InputContext ctx)
    {
        if (!_pending && !_active)
            return;

        if (TimelineContext.Instance.ActiveCanvas is not { } canvas || !TimelineInput.TryGetCanvasPointUnchecked(ctx, out Point raw))
            return;

        _lastRaw = raw;
        _snap.Bypass = ctx.Modifiers.HasFlag(Modifiers.Ctrl);

        if (_pending)
        {
            double dx = raw.X - _pressLocal.X;
            double dy = raw.Y - _pressLocal.Y;
            if (dx * dx + dy * dy < DragThreshold * DragThreshold)
                return;

            _pending = false;
            _active = true;
            _frameDelta = 0;
            _atLimit = false;

            canvas.State.IsPreview = true;
            _snap.Begin(canvas, EdgeSnap.WithRippleFollowers(_clips), EdgeSnap.EdgeFrames(_clips, _edge));
            SessionManager.Instance.Start(new ClipRippleEditSession(_clips, _edge, 0));
        }

        TimelineInput.AutoScroll(raw, canvas.State);
        ApplyRipple(canvas, raw, force: false);
        canvas.Invalidate();
    }

    /// <summary>Maps the pointer to a frame delta and publishes it as preview + session.</summary>
    private void ApplyRipple(ITimelineCanvas canvas, Point raw, bool force)
    {
        float curFrame = canvas.LocalXToFrame((float)raw.X);
        int requested = (int)MathF.Round(curFrame - _anchorFrame); // where the pointer wants the edge, before any limit
        int clamped = Math.Clamp(requested, _minDelta, _maxDelta);
        bool atLimit = requested != clamped; // the pointer asks for more than the clips can give: red edge
        int delta = _snap.Apply(canvas, clamped, _minDelta, _maxDelta); // magnetic snapping (Ctrl bypasses it)

        if (!force && delta == _frameDelta && atLimit == _atLimit)
            return;

        _frameDelta = delta;
        _atLimit = atLimit;

        // Start from a clean slate: the previewed views go back to their real values first
        ClearViews();

        // The very values the engine will commit: the edited clips and every clip that moves with them
        var results = ClipOperations.GetRippleResults(_clips, _edge, delta);
        if (results.Count == 0 && atLimit)
        {
            // Pinned at a limit with nothing to preview: stay normal clips, just the red edges
            for (int i = 0; i < _clips.Count; i++)
                MarkAtLimit(_clips[i]);
        }

        for (int i = 0; i < results.Count; i++)
        {
            var r = results[i];
            if (!ClipSync.Instance.TryGetView(r.Clip, out var view))
                continue;

            bool isEdited = _edited.Contains(r.Clip);

            view.IsPreview = true;
            view.IsDragging = false;
            view.IsResizing = true; // drawn as a ghost at the preview position, on its own track
            view.IsDeletePreview = false;
            view.ResizeAtLimit = isEdited && atLimit;
            view.TrackIndexPreview = r.Clip.Track.Index;
            view.StartFramePreview = r.Start;
            view.EndFramePreview = r.Start + r.Duration;
            view.SourceInPreview = r.SourceIn;
            view.ResizeEdge = isEdited ? _edge : null; // only the edited edge glows; the clips that just move do not
            _previewed.Add(view);
        }

        SessionManager.Instance.Update(new ClipRippleEditSession(_clips, _edge, delta));
    }

    /// <summary>A clip that cannot change at all still shows the red edge (it stays a normal clip, no ghost).</summary>
    private void MarkAtLimit(Clip clip)
    {
        if (!ClipSync.Instance.TryGetView(clip, out var view))
            return;

        view.IsPreview = false;
        view.IsResizing = true;
        view.IsDragging = false;
        view.ResizeAtLimit = true;
        view.ResizeEdge = _edge;
        _previewed.Add(view);
    }

    // =====================================================================
    // Release / cancel
    // =====================================================================

    private void End(InputContext ctx)
    {
        var canvas = TimelineContext.Instance.ActiveCanvas;

        if (_active)
        {
            // Honour the release position (it may differ from the last move event)
            _snap.Bypass = ctx.Modifiers.HasFlag(Modifiers.Ctrl);
            if (canvas != null && TimelineInput.TryGetCanvasPointUnchecked(ctx, out Point raw))
                ApplyRipple(canvas, raw, force: false);

            int delta = _frameDelta;
            var clips = new List<Clip>(_clips);
            ClipEdge edge = _edge;

            ClearPreview(canvas);
            SessionManager.Instance.End();
            Reset();

            if (delta != 0)
                CommitRipple(clips, edge, delta);
        }
        else if (_pending)
        {
            // A click without a drag: just the (already applied) selection
            Reset();
        }

        canvas?.Invalidate();

        // The pointer may no longer be over the same spot after the edit: refresh the hover against the final clip
        // positions, then hand the cursor back to the hover
        TimelineHoverState.Instance.Refresh();
        TimelineCursorController.Instance.EndGesture();
    }

    private void Cancel()
    {
        if (!_pending && !_active)
            return;

        bool wasActive = _active;
        ClearPreview(TimelineContext.Instance.ActiveCanvas);
        if (wasActive)
            SessionManager.Instance.Cancel();

        Reset();
        TimelineContext.Instance.ActiveCanvas?.Invalidate();
        TimelineHoverState.Instance.Refresh();
        TimelineCursorController.Instance.EndGesture();
    }

    private static void CommitRipple(List<Clip> clips, ClipEdge edge, int delta)
    {
        try
        {
            // The one engine write of the whole gesture (a single StateChange)
            TimelineEditor.Clips.RippleEdit(clips, edge, delta);
        }
        catch (Exception ex)
        {
            NotificationPortal.Instance.Show(
                new Notification
                {
                    Type = NotificationType.Error,
                    Title = "Could not ripple edit",
                    Content = ex.Message,
                    DurationMs = 6000,
                }
            );
        }
    }

    private void ClearViews()
    {
        for (int i = 0; i < _previewed.Count; i++)
        {
            var view = _previewed[i];
            view.IsPreview = false;
            view.IsDragging = false;
            view.IsResizing = false;
            view.ResizeAtLimit = false;
            view.ResizeEdge = null;
        }

        _previewed.Clear();
    }

    private void ClearPreview(ITimelineCanvas? canvas)
    {
        _snap.Clear(canvas);
        ClearViews();

        if (canvas != null)
            canvas.State.IsPreview = false;
    }

    private void Reset()
    {
        _snap.Reset();
        _pending = false;
        _active = false;
        _atLimit = false;
        _frameDelta = 0;
        _minDelta = 0;
        _maxDelta = 0;
        _edge = ClipEdge.Tail;
        _clips.Clear();
        _edited.Clear();
        _previewed.Clear();
    }
}
