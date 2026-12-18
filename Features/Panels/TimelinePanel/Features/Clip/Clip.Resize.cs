namespace SparkyEdit.TimelinePanel.Features;

using Avalonia;
using Avalonia.Threading;
using SparkyEdit.Features;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;

/// <summary>
/// Drag-resize (trim) of a clip's head or tail edge (Selection tool, press on a clip edge).
///
/// Hover   : the trim cursor ('[' for the head, ']' for the tail) shows while the pointer is over an edge
///           (see <see cref="TimelineCursorController"/>). It stays for the whole drag.
/// Press   : selects the clip if it is not selected yet (plain = only this clip, Shift / Ctrl = add). An already
///           selected clip keeps the current selection.
/// Drag    : after a small threshold the edge follows the pointer. Only the view state changes while dragging
///           (ghost preview + a ClipResizeSession). The pressed clip and the clips linked to it (e.g. the audio of
///           a video clip) are resized by the SAME delta so they stay in sync. The delta is clamped to what the
///           engine honours for every clip involved (frame 0, source media length, timeline limit, at least one
///           frame left - see <see cref="ClipOperations.GetResizeLimits"/>), so the committed Resize can never
///           differ from the preview.
/// Snapping: while dragging, the dragged edges is pulled onto nearby snap targets (frame 0, playhead, work area, markers and the
///           edges of clips that are not part of the edit, see <see cref="SnapSession"/>) and an amber guide shows where it
///           landed. Holding Ctrl while dragging ignores snapping.
/// Ripple  : holding Shift while dragging ripples: the clips behind the edit point move by the length change, so the gap
///           between the resized clip and the clips after it is kept (the same maths and limits as the ripple edit tool,
///           see <see cref="ClipOperations.GetRippleLimits"/>). Sync-locked tracks ripple along with it; a clip that lands
///           on another clip of such a track overwrites it. Shift can be pressed and released at any time during the drag.
/// Release : exactly one engine Resize. Escape cancels and nothing has changed.
///           Dragging an edge past the clip's whole length deletes the clip on release (shown faded red).
/// The pointer is tracked in content space (frame), so wheel scrolling, zooming and edge auto-scroll keep the
/// edge under the cursor.
/// </summary>
public class ClipResizeInteractions : IInputListener, ISingleton<ClipResizeInteractions>
{
    public static ClipResizeInteractions Instance { get; } = new();

    private readonly EdgeSnap _snap = new(); // magnetic snapping of the dragged edge (Ctrl ignores it)
    private const double DragThreshold = 2.0; // logical px before a press on an edge becomes a resize
    private static readonly TimeSpan AutoScrollInterval = TimeSpan.FromMilliseconds(16);

    private bool _pending; // pressed on an edge, threshold not crossed yet
    private bool _active; // the edge is following the pointer
    private Point _pressLocal;
    private Point _lastRaw; // last canvas-local pointer position (unclamped)
    private float _anchorFrame; // frame under the pointer at press (float, content space)
    private ClipEdge _edge;
    private Clip? _pressedClip;

    private readonly List<Clip> _clips = [];
    private readonly List<ClipViewState?> _views = [];
    private readonly List<(int Min, int Max)> _limits = [];
    private int _minDelta;
    private int _maxDelta;
    private int _frameDelta;
    private int _limitSignature; // which clips are currently pushed against their limit (see AtLimit)
    private bool _ripple; // Shift held and allowed: the clips behind the edit point move along (gaps are kept)
    private bool _rippleAllowed; // none of the resized clips sits on a sync-locked track
    private bool _rippleBuzzed; // the "not allowed" buzz already played for this Shift press
    private int _plainMin; // the delta range of a plain resize
    private int _plainMax;
    private int _rippleMin; // the delta range of a ripple resize
    private int _rippleMax;
    private readonly List<ClipViewState> _previewed = []; // views of the clips that only move along (ripple preview)
    private DispatcherTimer? _autoScrollTimer;

    public ClipResizeInteractions() { }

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
            ApplyResize(canvas, _lastRaw, force: true);
            canvas.Invalidate();
        }
    }

    // =====================================================================
    // Hit testing
    // =====================================================================

    /// <summary>True when the pointer is over a resizable clip edge (same rules as the hover highlight).</summary>
    private static bool TryHitEdge(
        InputContext ctx,
        out ITimelineCanvas canvas,
        out Clip clip,
        out ClipEdge edge,
        out Point local
    )
    {
        clip = null!;
        edge = default;
        canvas = null!;
        local = default;

        // The plain trim belongs to the Selection tool: the hover also reports edges for the Ripple edit tool, which
        // has its own interaction (both would otherwise grab the same press)
        if (TimelineContext.Instance.SelectedTool != TimelineTool.Selection)
            return false;

        // Gap / Edges select types are for selecting only: no trimming
        if (TimelineContext.Instance.ActiveState is { CanEditClips: false })
            return false;

        if (!TimelineHoverState.TryGetEdgeUnder(ctx, out canvas, out var hover, out local))
            return false;

        clip = hover.Clip;
        edge = hover.Hit.Edge!.Value;
        return true;
    }

    // =====================================================================
    // Press
    // =====================================================================

    private void Begin(InputContext ctx)
    {
        Reset();

        if (ctx.Button != MouseButton.Primary)
            return;

        if (!TryHitEdge(ctx, out var canvas, out var clip, out var edge, out Point p))
            return;

        bool shift = ctx.Modifiers.HasFlag(Modifiers.Shift);
        bool ctrl = ctx.Modifiers.HasFlag(Modifiers.Ctrl);

        // Make it visible which clip is being trimmed: an unselected clip becomes selected, an already
        // selected one leaves the selection untouched.
        if (clip.SelectType == ClipSelectType.None)
        {
            List<SelectClip> changes = [];
            if (!shift && !ctrl)
            {
                var selected = TimelineEditor.Clips.GetSelected();
                for (int i = 0; i < selected.Count; i++)
                    changes.Add(new SelectClip(selected[i], ClipSelectType.None));
            }
            changes.Add(new SelectClip(clip, ClipSelectType.Full));
            TimelineEditor.Clips.Select(changes);
            if (!shift && !ctrl)
            {
                TransitionInteractions.ClearSelection();
                MarkerInteractions.ClearSelection();
            }
        }

        _pressedClip = clip;
        _edge = edge;
        _pressLocal = p;
        _lastRaw = p;
        _anchorFrame = canvas.LocalXToFrame((float)p.X);
        _pending = true;

        // The press made the hover state go empty (a drag owns the pointer), which would drop the trim cursor:
        // keep it until the gesture ends
        TimelineCursorController.Instance.BeginGesture(edge == ClipEdge.Head ? TimelineCursor.ClipTrimHead : TimelineCursor.ClipTrimTail);

        // Capture: Escape (CancelDrag) reaches us and moves/release keep coming past the canvas edge
        InputDispatcher.Instance.CaptureDrag(this);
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
            if (dx * dx < DragThreshold * DragThreshold)
                return;

            if (!StartResize(canvas))
            {
                // Nothing resizable: behave like a plain click that never turns into a drag
                _pending = false;
                return;
            }
        }

        // Shift = ripple. It can change at any moment of the drag, a change re-previews even if the delta did not move.
        bool modeChanged = UpdateRippleMode(ctx.Modifiers.HasFlag(Modifiers.Shift), buzz: true);

        TimelineInput.AutoScroll(raw, canvas.State);
        ApplyResize(canvas, raw, force: modeChanged);
        canvas.Invalidate();
    }

    /// <summary>True when the clip's given edge is part of its selection (whole clip, both edges, or that edge).</summary>
    private static bool IsEdgeSelected(Clip clip, ClipEdge edge) =>
        clip.SelectType switch
        {
            ClipSelectType.Full or ClipSelectType.Edges => true,
            ClipSelectType.Head => edge == ClipEdge.Head,
            ClipSelectType.Tail => edge == ClipEdge.Tail,
            _ => false,
        };

    /// <summary>Builds the resize set (selected clips + linked partners), its common delta range, and enters the active state.</summary>
    private bool StartResize(ITimelineCanvas canvas)
    {
        if (_pressedClip is not { } pressed)
            return false;

        HashSet<Clip> set = [pressed];

        // The pressed clip is part of the selection: every selected clip whose dragged edge is selected too
        // (Full / Edges / the same edge) is resized together with it.
        if (pressed.SelectType != ClipSelectType.None)
        {
            var selected = TimelineEditor.Clips.GetSelected();
            for (int i = 0; i < selected.Count; i++)
            {
                if (IsEdgeSelected(selected[i], _edge))
                    set.Add(selected[i]);
            }
        }

        // Linked clips (e.g. the audio of a video clip) are trimmed together to stay in sync
        HashSet<int> linkIds = [];
        foreach (var c in set)
        {
            if (c.LinkId is int id)
                linkIds.Add(id);
        }

        if (linkIds.Count > 0)
        {
            var all = TimelineEditor.Clips.GetAll();
            for (int i = 0; i < all.Count; i++)
            {
                if (all[i].LinkId is int id && linkIds.Contains(id))
                    set.Add(all[i]);
            }
        }

        // Only eligible clips take part: on a locked track a clip cannot be resized
        set.RemoveWhere(c => c.Track == null || c.Track.IsLocked);
        if (!set.Contains(pressed))
            return false;

        // Only ONE clip per track can be resized (the engine enforces the same rule inside Resize, so the
        // preview must match it). The pressed clip always wins on its own track - it is the edge under the
        // pointer - and every other track contributes its outermost clip for the dragged edge.
        Track pressedTrack = pressed.Track!;
        List<Clip> others = [];
        foreach (var c in set)
        {
            if (c.Track != pressedTrack)
                others.Add(c);
        }

        set = [pressed, .. TimelineEditor.Clips.GetResizableClips(others, _edge)];

        _clips.Clear();
        _views.Clear();
        _limits.Clear();

        // Shared delta range. Shrinking a clip by its whole length (or more) deletes it - the engine does exactly
        // that on Resize - so the shrinking side reaches up to the LONGEST clip's duration. The side bounded by the
        // timeline / source media is limited per clip only: a clip that hits its own limit simply stops (exactly
        // what the engine does), the others keep following the pointer.
        int lo = int.MaxValue;
        int hi = int.MinValue;
        foreach (var c in set)
        {
            _clips.Add(c);
            _views.Add(ClipSync.Instance.TryGetView(c, out var view) ? view : null);

            var (min, max) = ClipOperations.GetResizeLimits(c, _edge); // shrinking side stops at 1 frame left
            _limits.Add((min, max));

            if (_edge == ClipEdge.Head)
            {
                lo = Math.Min(lo, min); // furthest any clip can still extend
                hi = Math.Max(hi, c.Duration); // furthest any clip can be shrunk, up to deleting it
            }
            else
            {
                lo = Math.Min(lo, -c.Duration);
                hi = Math.Max(hi, max);
            }
        }

        // Every individual range contains 0, so the shared range does too
        _plainMin = Math.Min(lo, 0);
        _plainMax = Math.Max(hi, 0);
        _minDelta = _plainMin;
        _maxDelta = _plainMax;

        // The range of a ripple (Shift): only available while no resized clip is on a sync-locked track
        _ripple = false;
        _rippleBuzzed = false;
        _rippleAllowed = ClipOperations.CanRippleResize(_clips);
        (_rippleMin, _rippleMax) = _rippleAllowed ? ClipOperations.GetRippleLimits(_clips, _edge) : (0, 0);

        _frameDelta = 0;
        _limitSignature = 0;
        _pending = false;
        _active = true;

        canvas.State.IsPreview = true;
        _snap.Begin(canvas, [.. _clips], EdgeSnap.EdgeFrames(_clips, _edge));
        SessionManager.Instance.Start(new ClipResizeSession(_clips, _edge, 0));
        StartAutoScroll();
        return true;
    }

    /// <summary>
    /// Switches between a plain and a ripple resize when Shift goes down / up. Ripple is refused (the playhead buzzes once
    /// per Shift press and the drag stays plain) while a resized clip sits on a sync-locked track. Returns true when the
    /// mode changed, so the caller re-publishes the preview.
    /// </summary>
    private bool UpdateRippleMode(bool shift, bool buzz)
    {
        if (!shift)
        {
            _rippleBuzzed = false;
        }
        else if (!_rippleAllowed && buzz && !_rippleBuzzed)
        {
            _rippleBuzzed = true;
            Playhead.Buzz();
        }

        bool ripple = shift && _rippleAllowed;
        if (ripple == _ripple)
            return false;

        _ripple = ripple;
        (_minDelta, _maxDelta) = ripple ? (_rippleMin, _rippleMax) : (_plainMin, _plainMax);
        _limitSignature = 0;
        ResetPreviewViews();

        // The snap targets differ: the clips behind the edit point move along in a ripple, so their edges are no targets
        if (TimelineContext.Instance.ActiveCanvas is { } canvas)
        {
            HashSet<Clip> excluded = ripple ? EdgeSnap.WithRippleFollowers(_clips) : new HashSet<Clip>(_clips);
            _snap.Begin(canvas, excluded, EdgeSnap.EdgeFrames(_clips, _edge));
        }

        return true;
    }

    /// <summary>
    /// Ripple (Shift): the same pointer mapping, previewed with the very values the ripple engine commits (the resized
    /// clips and every clip that moves along), so the committed Resize can never differ from the preview.
    /// </summary>
    private void ApplyRipple(ITimelineCanvas canvas, Point raw, bool force)
    {
        float curFrame = canvas.LocalXToFrame((float)raw.X);
        int requested = (int)MathF.Round(curFrame - _anchorFrame);
        int clamped = Math.Clamp(requested, _minDelta, _maxDelta);
        bool atLimit = requested != clamped; // the pointer asks for more than the clips can give: red edge
        int delta = _snap.Apply(canvas, clamped, _minDelta, _maxDelta); // magnetic snapping (Ctrl bypasses it)

        int signature = atLimit ? 1 : 0;
        if (!force && delta == _frameDelta && signature == _limitSignature)
            return;

        _frameDelta = delta;
        _limitSignature = signature;

        ResetPreviewViews();

        var results = ClipOperations.GetRippleResults(_clips, _edge, delta);
        if (results.Count == 0 && atLimit)
        {
            // Pinned at a limit with nothing to preview: stay normal clips, just the red edges
            for (int i = 0; i < _clips.Count; i++)
            {
                if (!ClipSync.Instance.TryGetView(_clips[i], out var limitView))
                    continue;

                limitView.IsPreview = false;
                limitView.IsResizing = true;
                limitView.IsDragging = false;
                limitView.ResizeAtLimit = true;
                limitView.ResizeEdge = _edge;
                _previewed.Add(limitView);
            }
        }

        for (int i = 0; i < results.Count; i++)
        {
            var r = results[i];
            if (!ClipSync.Instance.TryGetView(r.Clip, out var view))
                continue;

            bool isEdited = _clips.Contains(r.Clip);

            view.IsPreview = true;
            view.IsDragging = false;
            view.IsResizing = true; // drawn as a ghost at the preview position, on its own track
            view.IsDeletePreview = false;
            view.ResizeAtLimit = isEdited && atLimit;
            view.TrackIndexPreview = r.Clip.Track.Index;
            view.StartFramePreview = r.Start;
            view.EndFramePreview = r.Start + r.Duration;
            view.SourceInPreview = r.SourceIn;
            view.ResizeEdge = isEdited ? _edge : null; // only the resized edge glows; the clips that just move do not
            _previewed.Add(view);
        }

        SessionManager.Instance.Update(new ClipResizeSession(_clips, _edge, delta));
    }

    /// <summary>Puts every previewed view (resized clips and clips that only move along) back to its real values.</summary>
    private void ResetPreviewViews()
    {
        for (int i = 0; i < _views.Count; i++)
        {
            var view = _views[i];
            if (view == null)
                continue;

            view.IsPreview = false;
            view.IsResizing = false;
            view.IsDeletePreview = false;
            view.ResizeAtLimit = false;
            view.ResizeEdge = null;
        }

        for (int i = 0; i < _previewed.Count; i++)
        {
            var view = _previewed[i];
            view.IsPreview = false;
            view.IsDragging = false;
            view.IsResizing = false;
            view.IsDeletePreview = false;
            view.ResizeAtLimit = false;
            view.ResizeEdge = null;
        }

        _previewed.Clear();
    }

    /// <summary>Maps the pointer to a clamped frame delta and publishes it as preview + session.</summary>
    private void ApplyResize(ITimelineCanvas canvas, Point raw, bool force)
    {
        if (_ripple)
        {
            ApplyRipple(canvas, raw, force);
            return;
        }

        float curFrame = canvas.LocalXToFrame((float)raw.X);
        int requested = (int)MathF.Round(curFrame - _anchorFrame); // where the pointer wants the edge, before any limit
        int delta = Math.Clamp(requested, _minDelta, _maxDelta);
        delta = _snap.Apply(canvas, delta, _minDelta, _maxDelta); // magnetic snapping (Ctrl bypasses it)

        // A clip already at its limit never changes the delta (it stays clamped), but it still has to show the red
        // edge, so a change in who is at a limit counts as a change too.
        int limitSignature = 0;
        for (int i = 0; i < _clips.Count; i++)
        {
            if (AtLimit(i, requested))
                limitSignature = unchecked(limitSignature * 31 + i + 1);
        }

        if (!force && delta == _frameDelta && limitSignature == _limitSignature)
            return;

        _frameDelta = delta;
        _limitSignature = limitSignature;

        for (int i = 0; i < _clips.Count; i++)
        {
            var view = _views[i];
            if (view == null)
                continue;

            var clip = _clips[i];
            int clipDelta = Math.Clamp(delta, _limits[i].Min, _limits[i].Max); // this clip's own limit

            // Shrunk by its whole length or more: the engine deletes it on release (same test as ApplyStandardResize)
            bool deleting = _edge == ClipEdge.Head ? delta >= clip.Duration : delta <= -clip.Duration;
            view.IsDeletePreview = deleting;
            if (deleting)
                clipDelta = 0; // shown at its original size, faded red

            // Extending (head left / tail right) and the pointer is at or past what this clip can still grow: red edge
            view.ResizeAtLimit = !deleting && AtLimit(i, requested);

            // Pinned at its limit with nothing to preview: stay a normal clip (no faded ghost), just the red edge
            view.IsPreview = !(view.ResizeAtLimit && clipDelta == 0);
            view.IsResizing = true;
            view.ResizeEdge = _edge;
            view.IsDragging = false;
            view.TrackIndexPreview = clip.Track.Index;

            if (_edge == ClipEdge.Head)
            {
                // Same maths as the engine: the start moves, the source in-point moves with it (scaled by speed)
                view.StartFramePreview = clip.Start + clipDelta;
                view.EndFramePreview = clip.End;
                view.SourceInPreview = Math.Max(0, clip.SourceIn + (int)Math.Round(clipDelta * clip.Speed));
            }
            else
            {
                view.StartFramePreview = clip.Start;
                view.EndFramePreview = clip.End + clipDelta;
                view.SourceInPreview = clip.SourceIn;
            }
        }

        SessionManager.Instance.Update(new ClipResizeSession(_clips, _edge, delta));
    }

    /// <summary>
    /// Extending (head left / tail right) and the pointer is at or past what clip <paramref name="i"/> can still
    /// grow. True even when the clip is already at its maximum (limit 0) and the pointer pushes the other way.
    /// </summary>
    private bool AtLimit(int i, int requested) =>
        _edge == ClipEdge.Head
            ? requested < 0 && requested <= _limits[i].Min
            : requested > 0 && requested >= _limits[i].Max;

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
            bool modeChanged = UpdateRippleMode(ctx.Modifiers.HasFlag(Modifiers.Shift), buzz: false);
            if (canvas != null && TimelineInput.TryGetCanvasPointUnchecked(ctx, out Point raw))
                ApplyResize(canvas, raw, force: modeChanged);

            int delta = _frameDelta;
            var edge = _edge;
            bool ripple = _ripple;
            var clips = new List<Clip>(_clips);

            ClearPreview(canvas);
            SessionManager.Instance.End();
            Reset();

            if (delta != 0)
                CommitResize(clips, edge, delta, ripple);
        }
        else if (_pending)
        {
            // A click on an edge without a drag: just the (already applied) selection
            Reset();
        }

        canvas?.Invalidate();

        // The pointer may no longer be over an edge after the resize. The hover state re-evaluated before the
        // commit, so refresh it against the final clip positions, then hand the cursor back to the hover.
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

    private static void CommitResize(List<Clip> clips, ClipEdge edge, int delta, bool ripple)
    {
        try
        {
            // The one engine write of the whole gesture (a single StateChange)
            TimelineEditor.Clips.Resize(clips, edge, delta, ripple);
        }
        catch (Exception ex)
        {
            NotificationPortal.Instance.Show(
                new Notification
                {
                    Type = NotificationType.Error,
                    Title = "Could not resize clips",
                    Content = ex.Message,
                    DurationMs = 6000,
                }
            );
        }
    }

    private void ClearPreview(ITimelineCanvas? canvas)
    {
        _snap.Clear(canvas);
        ResetPreviewViews();

        if (canvas != null)
            canvas.State.IsPreview = false;
    }

    private void Reset()
    {
        StopAutoScroll();
        _snap.Reset();

        _pending = false;
        _active = false;
        _pressedClip = null;
        _frameDelta = 0;
        _limitSignature = 0;
        _minDelta = 0;
        _maxDelta = 0;
        _ripple = false;
        _rippleAllowed = false;
        _rippleBuzzed = false;
        _plainMin = 0;
        _plainMax = 0;
        _rippleMin = 0;
        _rippleMax = 0;
        _previewed.Clear();
        _clips.Clear();
        _views.Clear();
        _limits.Clear();
    }

    // =====================================================================
    // Edge auto-scroll that keeps going while the pointer rests at the edge
    // =====================================================================

    private void StartAutoScroll()
    {
        _autoScrollTimer ??= new DispatcherTimer(AutoScrollInterval, DispatcherPriority.Input, OnAutoScrollTick);
        _autoScrollTimer.Start();
    }

    private void StopAutoScroll() => _autoScrollTimer?.Stop();

    private void OnAutoScrollTick(object? sender, EventArgs e)
    {
        if (!_active || TimelineContext.Instance.ActiveCanvas is not { } canvas)
        {
            StopAutoScroll();
            return;
        }

        var state = canvas.State;
        float beforeX = state.ScrollOffsetX;
        float beforeY = state.ScrollOffsetY;

        TimelineInput.AutoScroll(_lastRaw, state);

        if (state.ScrollOffsetX != beforeX || state.ScrollOffsetY != beforeY)
        {
            ApplyResize(canvas, _lastRaw, force: true);
            canvas.Invalidate();
        }
    }
}
