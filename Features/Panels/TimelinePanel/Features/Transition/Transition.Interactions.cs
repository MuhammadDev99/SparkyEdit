namespace SparkyEdit.TimelinePanel.Features;

using Avalonia;
using Avalonia.Threading;
using SparkyEdit.Features;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;

/// <summary>
/// Mouse interaction with transitions (Selection tool). Only two parts of a transition take part; its body is
/// click-through (see <see cref="TimelineHoverState"/>), so clips underneath stay fully usable.
///
/// Edge  (resizable edge)  : drag = resize. The pressed transition and every selected transition that has the same
///                           edge are resized by the SAME delta (each one stops at its own limit, exactly like the
///                           engine clamps it, see <see cref="TransitionOperations.GetResizeLimits"/>).
///                           A Between transition is resized from BOTH ends (it grows / shrinks by the same amount on
///                           each side of its cut); holding Shift resizes only the dragged edge. Head and Tail
///                           transitions only have one edge, so Shift changes nothing for them.
/// Hotspot (centre handle) : click = select (plain = only this one, Shift = add, Ctrl = toggle). Drag = slide the
///                           cut between the two clips of a Between transition
///                           (<see cref="TransitionOperations.GetSlideLimits"/>). The slide snaps to the centre (the
///                           transition centred on the cut, an amber guide marks the cut); holding Ctrl ignores that.
///
/// Resizing an edge snaps it onto nearby snap targets (frame 0, playhead, work area, markers and clip edges, see
/// <see cref="SnapSession"/>); holding Ctrl while dragging ignores snapping.
///
/// While dragging only the view state changes (preview durations + a Transition*Session). Release = exactly one
/// engine write (Resize / Slide). Escape cancels and nothing has changed.
/// </summary>
public class TransitionInteractions : IInputListener, ISingleton<TransitionInteractions>
{
    public static TransitionInteractions Instance { get; } = new();

    private enum Mode
    {
        None,
        Resize,
        Slide,
    }

    private const double DragThreshold = 2.0; // logical px before a press becomes a drag
    private static readonly TimeSpan AutoScrollInterval = TimeSpan.FromMilliseconds(16);

    private bool _pending; // pressed, threshold not crossed yet
    private bool _active; // the drag is running
    private Mode _mode;
    private Point _pressLocal;
    private Point _lastRaw; // last canvas-local pointer position (unclamped)
    private float _anchorFrame; // frame under the pointer at press (content space)
    private TransitionEdge _edge;
    private Transition? _pressed;
    private bool _collapseOnClick; // pressed an already selected transition of a multi-selection

    private readonly List<Transition> _items = [];
    private readonly List<TransitionViewState?> _views = [];
    private readonly List<(int Min, int Max)> _limits = [];
    private int _minDelta;
    private int _maxDelta;
    private int _frameDelta;
    private readonly EdgeSnap _snap = new(); // magnetic snapping of a resized edge (Ctrl ignores it)
    private readonly List<int> _slideGuides = []; // the cut the slide snapped its centre onto
    private bool _bothEnds = true; // resize: a Between transition changes on both sides of its cut (Shift = only the dragged edge)
    private DispatcherTimer? _autoScrollTimer;

    private TransitionInteractions() { }

    /// <summary>Selecting a clip replaces any transition selection (called by the clip interactions on a plain select).</summary>
    public static void ClearSelection()
    {
        if (TimelineEditor.Transitions.GetSelected().Count > 0)
            TimelineEditor.Transitions.Deselect();
    }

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

        // Delete (R / Delete / Backspace) and Deselect (Esc / Ctrl+Shift+A) act on selected transitions. Without this
        // the key falls through to the clip commands, which know nothing about transitions.
        if (action is ShortcutAction.Delete or ShortcutAction.DeselectAll && !_pending && !_active)
        {
            if (TimelineEditor.Transitions.GetSelected().Count == 0)
                return false;

            if (action == ShortcutAction.Delete)
                TransitionCommands.Instance.Delete();
            else
                TransitionCommands.Instance.Deselect();

            // Clips selected as well (Shift-added): let the clip commands handle them too
            bool clipsSelected = TimelineEditor.Clips.GetSelected().Count > 0;
            TimelineContext.Instance.ActiveCanvas?.Invalidate();
            return !clipsSelected;
        }

        return false;
    }

    public void Wheel(double delta, InputContext ctx)
    {
        // Registered after TimelineInput: the viewport has already scrolled / zoomed, the frame under the pointer changed
        if (_active && TimelineContext.Instance.ActiveCanvas is { } canvas)
        {
            Apply(canvas, _lastRaw, force: true);
            canvas.Invalidate();
        }
    }

    // =====================================================================
    // Press
    // =====================================================================

    private void Begin(InputContext ctx)
    {
        Reset();

        if (ctx.Button != MouseButton.Primary)
            return;

        if (!TimelineHoverState.TryGetTransitionUnder(ctx, out var canvas, out var hover, out Point p))
            return;

        var tr = hover.Transition;
        if (tr.Track is not { IsLocked: false })
            return;

        bool shift = ctx.Modifiers.HasFlag(Modifiers.Shift);
        bool ctrl = ctx.Modifiers.HasFlag(Modifiers.Ctrl);
        bool wasSelected = tr.IsSelected;

        if (hover.IsOverEdge)
        {
            _mode = Mode.Resize;
            _edge = hover.Hit.Edge!.Value;

            // Make it visible which transition is being trimmed; an already selected one keeps the selection
            if (!wasSelected)
                SelectTransition(tr, shift || ctrl);
        }
        else
        {
            _mode = Mode.Slide;

            if (ctrl && wasSelected)
            {
                // Ctrl+click on a selected transition toggles it off; nothing to drag
                TimelineEditor.Transitions.Deselect([tr]);
                _mode = Mode.None;
                return;
            }

            _collapseOnClick = wasSelected && !shift && TimelineEditor.Transitions.GetSelected().Count > 1;
            if (!wasSelected)
                SelectTransition(tr, shift || ctrl);
        }

        _pressed = tr;
        _pressLocal = p;
        _lastRaw = p;
        _anchorFrame = canvas.LocalXToFrame((float)p.X);
        _pending = true;

        // The press made the hover state go empty (a drag owns the pointer): keep the resize cursor until the gesture ends
        if (_mode == Mode.Resize)
            TimelineCursorController.Instance.BeginGesture(TimelineCursor.TransitionResize);

        // Capture: Escape reaches us and moves / release keep coming past the canvas edge
        InputDispatcher.Instance.CaptureDrag(this);
        canvas.Invalidate();
    }

    /// <summary>Selects the transition; unless additive, every other transition and every clip is deselected first.</summary>
    private static void SelectTransition(Transition tr, bool additive)
    {
        if (!additive)
        {
            var clips = TimelineEditor.Clips.GetSelected();
            if (clips.Count > 0)
            {
                List<SelectClip> changes = new(clips.Count);
                for (int i = 0; i < clips.Count; i++)
                    changes.Add(new SelectClip(clips[i], ClipSelectType.None));
                TimelineEditor.Clips.Select(changes);
            }

            TimelineEditor.Transitions.Deselect();
            MarkerInteractions.ClearSelection();
        }

        TimelineEditor.Transitions.Select([tr]);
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
        bool bothEndsChanged = SetBothEnds(!ctx.Modifiers.HasFlag(Modifiers.Shift));

        if (_pending)
        {
            double dx = raw.X - _pressLocal.X;
            if (dx * dx < DragThreshold * DragThreshold)
                return;

            if (!StartDrag(canvas))
            {
                // Nothing to move: behaves like a plain click that never turns into a drag
                _pending = false;
                return;
            }
        }

        TimelineInput.AutoScroll(raw, canvas.State);
        Apply(canvas, raw, force: bothEndsChanged);
        canvas.Invalidate();
    }

    /// <summary>
    /// Shift is read live: pressing / releasing it while dragging switches a Between resize between both ends and only the dragged edge. The limits
    /// differ between the two, so they are rebuilt. Returns true when the mode changed during a running resize (the preview has to be redone).
    /// </summary>
    private bool SetBothEnds(bool bothEnds)
    {
        if (_bothEnds == bothEnds)
            return false;

        _bothEnds = bothEnds;
        if (!_active || _mode != Mode.Resize)
            return false;

        ComputeLimits();
        return true;
    }

    /// <summary>The limits of every item for the current mode, and the shared range (the union: a transition that hits its own limit stops, the others keep following).</summary>
    private void ComputeLimits()
    {
        _limits.Clear();

        int lo = int.MaxValue;
        int hi = int.MinValue;
        for (int i = 0; i < _items.Count; i++)
        {
            var tr = _items[i];
            (int Min, int Max) limit = _mode == Mode.Resize
                ? TransitionOperations.GetResizeLimits(tr, _edge, _bothEnds)
                : TransitionOperations.GetSlideLimits(tr);

            _limits.Add(limit);
            lo = Math.Min(lo, limit.Min);
            hi = Math.Max(hi, limit.Max);
        }

        if (_items.Count == 0)
        {
            lo = 0;
            hi = 0;
        }

        _minDelta = Math.Min(lo, 0);
        _maxDelta = Math.Max(hi, 0);
    }

    /// <summary>Builds the set of transitions that move together, their limits, and enters the active state.</summary>
    private bool StartDrag(ITimelineCanvas canvas)
    {
        if (_pressed is not { } pressed)
            return false;

        HashSet<Transition> set = [pressed];
        if (pressed.IsSelected)
        {
            var selected = TimelineEditor.Transitions.GetSelected();
            for (int i = 0; i < selected.Count; i++)
                set.Add(selected[i]);
        }

        _items.Clear();
        _views.Clear();
        _limits.Clear();

        foreach (var tr in set)
        {
            if (tr.Track is not { IsLocked: false })
                continue;

            // Eligible = it really has this edge (resize) / can slide (Between with both clips)
            if (_mode == Mode.Resize)
            {
                if (!TransitionOperations.CanResizeEdge(tr, _edge))
                    continue;
            }
            else if (tr.Type != TransitionType.Between || tr.ClipLeft == null || tr.ClipRight == null)
            {
                continue;
            }

            _items.Add(tr);
            _views.Add(TransitionSync.Instance.TryGetView(tr, out var view) ? view : null);
        }

        if (_items.Count == 0 || !_items.Contains(pressed))
        {
            _items.Clear();
            _views.Clear();
            _limits.Clear();
            return false;
        }

        ComputeLimits();
        _frameDelta = 0;
        _collapseOnClick = false; // it became a drag
        _pending = false;
        _active = true;

        // Resize: the dragged edge of every transition can be pulled onto a snap target
        if (_mode == Mode.Resize)
        {
            List<int> edgeFrames = [];
            for (int i = 0; i < _items.Count; i++)
                edgeFrames.Add(_edge == TransitionEdge.Right ? _items[i].End : _items[i].Start);

            _snap.Begin(canvas, [], edgeFrames);
        }

        ISession session = _mode == Mode.Resize
            ? new TransitionResizeSession(_items, _edge, 0)
            : new TransitionDragSession(_items, 0);
        SessionManager.Instance.Start(session);
        StartAutoScroll();
        return true;
    }

    /// <summary>Maps the pointer to a clamped frame delta and publishes it as preview + session.</summary>
    private void Apply(ITimelineCanvas canvas, Point raw, bool force)
    {
        float curFrame = canvas.LocalXToFrame((float)raw.X);
        int delta = Math.Clamp((int)MathF.Round(curFrame - _anchorFrame), _minDelta, _maxDelta);
        if (_mode == Mode.Resize)
            delta = _snap.Apply(canvas, delta, _minDelta, _maxDelta); // magnetic snapping (Ctrl bypasses it)
        else
            delta = SnapSlideToCentre(canvas, delta); // the transition centred on its cut (Ctrl bypasses it)

        if (!force && delta == _frameDelta)
            return;

        _frameDelta = delta;

        for (int i = 0; i < _items.Count; i++)
        {
            var view = _views[i];
            if (view == null)
                continue;

            var tr = _items[i];
            int d = Math.Clamp(delta, _limits[i].Min, _limits[i].Max); // this transition's own limit

            // Same maths as the engine (TransitionOperations.Resize / Slide)
            int left;
            int right;
            if (_mode == Mode.Slide)
            {
                left = tr.LeftDuration - d;
                right = tr.RightDuration + d;
            }
            else
            {
                (left, right) = TransitionOperations.GetResizeResult(tr, _edge, d, _bothEnds);
            }

            view.IsPreview = true;
            view.IsResizing = _mode == Mode.Resize;
            view.IsDragging = _mode == Mode.Slide;
            view.LeftDurationPreview = left;
            view.RightDurationPreview = right;

            // Keeps the hover look while the gesture runs (hover itself is suppressed during a drag)
            view.Highlight = _mode == Mode.Slide
                ? TransitionHighlight.Hotspot
                : (_edge == TransitionEdge.Left ? TransitionHighlight.LeftEdge : TransitionHighlight.RightEdge);
        }

        ISession session = _mode == Mode.Resize
            ? new TransitionResizeSession(_items, _edge, delta)
            : new TransitionDragSession(_items, delta);
        SessionManager.Instance.Update(session);
    }

    /// <summary>
    /// Slide: pulls <paramref name="delta"/> onto the delta that puts the pressed transition exactly in the middle of its cut (as much before the cut as after it;
    /// with an odd length the nearest of the two middle positions). The amber guide marks the cut. Ctrl, or snapping turned off, leaves the delta alone,
    /// and so does a centre that lies outside what the engine honours (the committed slide must match the preview).
    /// </summary>
    private int SnapSlideToCentre(ITimelineCanvas canvas, int delta)
    {
        var state = canvas.State;
        _slideGuides.Clear();
        state.SnapGuideFrames = _slideGuides;

        if (_snap.Bypass || !TimelineContext.Instance.IsSnapping)
            return delta;
        if (_pressed is not { ClipRight: { } rightClip, ClipLeft: not null } pressed)
            return delta;

        int index = _items.IndexOf(pressed);
        if (index < 0)
            return delta;

        // Sliding by d leaves Left - d before the cut and Right + d after it: centred when d = (Left - Right) / 2
        int diff = pressed.LeftDuration - pressed.RightDuration;
        int lower = (int)MathF.Floor(diff / 2f);
        int upper = (diff & 1) != 0 ? lower + 1 : lower;
        int centre = Math.Abs(delta - lower) <= Math.Abs(delta - upper) ? lower : upper;

        if (Math.Abs(delta - centre) > SnapSession.ThresholdFrames(state.Zoom))
            return delta;

        (int min, int max) = _limits[index];
        if (centre < Math.Max(min, _minDelta) || centre > Math.Min(max, _maxDelta))
            return delta;

        _slideGuides.Add(rightClip.Start); // the cut
        return centre;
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
            bool bothEndsChanged = SetBothEnds(!ctx.Modifiers.HasFlag(Modifiers.Shift));
            if (canvas != null && TimelineInput.TryGetCanvasPointUnchecked(ctx, out Point raw))
                Apply(canvas, raw, force: bothEndsChanged);

            int delta = _frameDelta;
            var mode = _mode;
            var edge = _edge;
            bool bothEnds = _bothEnds;
            var items = new List<Transition>(_items);

            ClearPreview();
            SessionManager.Instance.End();
            Reset();

            if (delta != 0)
                Commit(mode, items, edge, delta, bothEnds);
        }
        else if (_pending)
        {
            // A click without a drag: a plain click on an already selected one narrows the selection to it
            if (_collapseOnClick && _pressed is { } keep)
            {
                var selected = TimelineEditor.Transitions.GetSelected();
                List<Transition> others = [];
                for (int i = 0; i < selected.Count; i++)
                {
                    if (selected[i] != keep)
                        others.Add(selected[i]);
                }
                if (others.Count > 0)
                    TimelineEditor.Transitions.Deselect(others);
            }

            Reset();
        }

        canvas?.Invalidate();

        // The pointer may be over something else after the edit: refresh the hover against the final geometry
        TimelineHoverState.Instance.Refresh();
        TimelineCursorController.Instance.EndGesture();
    }

    private void Cancel()
    {
        if (!_pending && !_active)
            return;

        bool wasActive = _active;
        ClearPreview();
        if (wasActive)
            SessionManager.Instance.Cancel();

        Reset();
        TimelineContext.Instance.ActiveCanvas?.Invalidate();
        TimelineHoverState.Instance.Refresh();
        TimelineCursorController.Instance.EndGesture();
    }

    private static void Commit(Mode mode, List<Transition> items, TransitionEdge edge, int delta, bool bothEnds)
    {
        try
        {
            // The one engine write of the whole gesture (a single StateChange)
            if (mode == Mode.Resize)
                TimelineEditor.Transitions.Resize(items, edge, delta, bothEnds);
            else
                TimelineEditor.Transitions.Slide(items, delta);
        }
        catch (Exception ex)
        {
            NotificationPortal.Instance.Show(
                new Notification
                {
                    Type = NotificationType.Error,
                    Title = mode == Mode.Resize ? "Could not resize transitions" : "Could not slide transitions",
                    Content = ex.Message,
                    DurationMs = 6000,
                }
            );
        }
    }

    private void ClearPreview()
    {
        _snap.Clear(TimelineContext.Instance.ActiveCanvas);

        for (int i = 0; i < _views.Count; i++)
        {
            var view = _views[i];
            if (view == null)
                continue;

            view.IsPreview = false;
            view.IsResizing = false;
            view.IsDragging = false;
            view.Highlight = TransitionHighlight.None;
        }
    }

    private void Reset()
    {
        StopAutoScroll();
        _snap.Reset();
        _slideGuides.Clear();
        _bothEnds = true;

        _pending = false;
        _active = false;
        _mode = Mode.None;
        _pressed = null;
        _collapseOnClick = false;
        _frameDelta = 0;
        _minDelta = 0;
        _maxDelta = 0;
        _items.Clear();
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
            Apply(canvas, _lastRaw, force: true);
            canvas.Invalidate();
        }
    }
}
