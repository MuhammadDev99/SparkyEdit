namespace SparkyEdit.TimelinePanel.Features;

using Avalonia;
using Avalonia.Threading;
using SparkyEdit.Features;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;

/// <summary>
/// Mouse interaction with markers (Selection tool). Only the flag at the bottom of the ruler takes part (see
/// <see cref="TimelineLayout.HitTest"/>); the line through the lanes is visual only. A marker press wins over the
/// playhead scrub because the hit test reports a marker instead of the ruler.
///
/// Click        : plain = select only this marker, Shift = add, Ctrl = toggle. Selecting a marker clears the clip and
///                transition selection (and the reverse, see <see cref="ClearSelection"/>).
/// Drag         : horizontal only. The pressed marker and every selected marker move by the SAME frame delta. Snaps to the
///                playhead, work-area points, clip edges and the markers that are not moving (Ctrl bypasses snapping).
///                Auto-scrolls at the left / right edge and stops at frame 0.
/// Double-click : opens the marker options window. Right-click opens the context menu (also has "Marker Options...").
///
/// While dragging only the view state changes (<see cref="TimelineViewState.MarkerDragSet"/> + a MarkerDragSession).
/// Release = exactly one engine write (Markers.Move). Escape cancels and nothing has changed.
/// Two markers may sit on the same frame.
/// </summary>
public class MarkerInteractions : IInputListener, ISingleton<MarkerInteractions>
{
    public static MarkerInteractions Instance { get; } = new();

    private const double DragThreshold = 2.0; // logical px before a press becomes a drag
    private static readonly TimeSpan AutoScrollInterval = TimeSpan.FromMilliseconds(16);

    private bool _pending; // pressed, threshold not crossed yet
    private bool _active; // the drag is running
    private Point _pressLocal;
    private Point _lastRaw; // last canvas-local pointer position (unclamped)
    private float _anchorFrame; // frame under the pointer at press (content space)
    private Marker? _pressed;
    private bool _collapseOnClick; // pressed an already selected marker of a multi-selection

    private readonly List<Marker> _items = [];
    private HashSet<Marker>? _movingSet;
    private SnapSession? _snap;
    private readonly List<int> _snapGuides = [];
    private bool _snapBypass;
    private int _minDelta; // -(earliest moving marker): nothing goes before frame 0
    private int _frameDelta;
    private DispatcherTimer? _autoScrollTimer;

    private MarkerInteractions() { }

    /// <summary>Selecting a clip / transition replaces any marker selection (called by their interactions on a plain select).</summary>
    public static void ClearSelection() => TimelineEditor.Markers.Deselect();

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

    public void Wheel(double delta, InputContext ctx)
    {
        // Registered after TimelineInput: the viewport has already scrolled / zoomed, the frame under the pointer changed
        if (_active && TimelineContext.Instance.ActiveCanvas is { } canvas)
        {
            Apply(canvas, _lastRaw);
            canvas.Invalidate();
        }
    }

    public bool Shortcut(ShortcutAction action)
    {
        if (_pending || _active)
        {
            if (action is ShortcutAction.CancelDrag or ShortcutAction.CancelInteraction)
            {
                Cancel();
                return true;
            }
            return false;
        }

        IMarkerCommands commands = MarkerCommands.Instance;
        bool anySelected = TimelineEditor.Markers.GetSelected().Count > 0;

        switch (action)
        {
            // Ctrl+A is shared with clips: it only means "all markers" while the pointer is over the ruler / a flag
            case ShortcutAction.SelectAll when IsPointerOverRuler():
                commands.SelectAll();
                return true;

            case ShortcutAction.DeselectAll when anySelected:
                commands.Deselect();
                return true;

            case ShortcutAction.Delete when anySelected:
                commands.Delete();
                return true;

            case ShortcutAction.Copy when anySelected:
                commands.Copy();
                return true;

            case ShortcutAction.Cut when anySelected:
                commands.Cut();
                return true;

            // Over the ruler Ctrl+V pastes markers, but only when markers are what was copied last. Otherwise the
            // shortcut must fall through to the clip paste (consuming it here with nothing to paste broke clip paste).
            case ShortcutAction.Paste when ShouldPasteMarkers():
                commands.Paste();
                return true;
        }

        return false;
    }

    private static bool ShouldPasteMarkers() =>
        SparkyContext.FocusedPanel == AppPanel.Timeline
        && SparkyContext.LastCopied == ClipboardKind.Markers
        && MarkerCommands.HasClipboard
        && IsPointerOverRuler();

    private static bool IsPointerOverRuler()
    {
        var hit = TimelineHoverState.Instance.Hit;
        return hit.IsRuler || hit.IsMarker;
    }

    // =====================================================================
    // Double-click / context menu
    // =====================================================================

    public void DoubleClick(InputContext ctx)
    {
        if (!TimelineHoverState.TryGetMarkerUnder(ctx, out _, out var hover, out _))
            return;

        // The press that started this double-click begun a pending drag: drop it so the window does not open mid-gesture
        Cancel();
        InputDispatcher.Instance.ReleaseDrag(this);

        if (!hover.Hit.Marker.IsSelected)
            SelectMarker(hover.Hit.Marker, additive: false);

        // Let the button release be processed before the dialog takes over
        Dispatcher.UIThread.Post(() => ((IMarkerCommands)MarkerCommands.Instance).Customize(), DispatcherPriority.Background);
    }

    public void ContextMenu(InputContext ctx)
    {
        // A right-click on an entry of an open menu belongs to the menu, not to the timeline underneath it
        if (ContextMenuInput.IsOverMenu(ctx))
            return;

        if (!TimelineHoverState.TryGetMarkerUnder(ctx, out _, out var hover, out _))
            return;

        Marker marker = hover.Hit.Marker;
        if (!marker.IsSelected)
            SelectMarker(marker, additive: false);

        TimelineMenus.ShowMarker(ctx.ScreenPoint, marker);
    }

    // =====================================================================
    // Press
    // =====================================================================

    private void Begin(InputContext ctx)
    {
        Reset();

        if (ctx.Button != MouseButton.Primary)
            return;

        if (TimelineContext.Instance.SelectedTool != TimelineTool.Selection)
            return;

        if (!TimelineHoverState.TryGetMarkerUnder(ctx, out var canvas, out var hover, out Point p))
            return;

        Marker marker = hover.Hit.Marker;
        bool shift = ctx.Modifiers.HasFlag(Modifiers.Shift);
        bool ctrl = ctx.Modifiers.HasFlag(Modifiers.Ctrl);
        bool wasSelected = marker.IsSelected;

        if (ctrl && wasSelected)
        {
            // Ctrl+click on a selected marker toggles it off; nothing to drag
            DeselectMarker(marker);
            return;
        }

        _collapseOnClick = wasSelected && !shift && TimelineEditor.Markers.GetSelected().Count > 1;
        if (!wasSelected)
            SelectMarker(marker, shift || ctrl);

        _pressed = marker;
        _pressLocal = p;
        _lastRaw = p;
        _anchorFrame = canvas.LocalXToFrame((float)p.X);
        _pending = true;

        // Capture: Escape reaches us and moves / release keep coming past the canvas edge
        InputDispatcher.Instance.CaptureDrag(this);
        canvas.Invalidate();
    }

    /// <summary>Selects the marker (plus the current marker selection when additive). Clips and transitions are always deselected.</summary>
    private static void SelectMarker(Marker marker, bool additive)
    {
        TimelineEditor.Clips.Deselect();
        TimelineEditor.Transitions.Deselect();

        List<Marker> set = [];
        if (additive)
            set.AddRange(TimelineEditor.Markers.GetSelected());
        if (!set.Contains(marker))
            set.Add(marker);

        TimelineEditor.Markers.Select(set);
    }

    private static void DeselectMarker(Marker marker)
    {
        List<Marker> rest = [];
        foreach (Marker m in TimelineEditor.Markers.GetSelected())
        {
            if (m != marker)
                rest.Add(m);
        }

        // Select() ignores an empty list, so "nothing left" is a Deselect
        if (rest.Count == 0)
            TimelineEditor.Markers.Deselect();
        else
            TimelineEditor.Markers.Select(rest);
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
        _snapBypass = ctx.Modifiers.HasFlag(Modifiers.Ctrl);

        if (_pending)
        {
            double dx = raw.X - _pressLocal.X;
            if (dx * dx < DragThreshold * DragThreshold)
                return;

            if (!StartDrag(canvas))
            {
                _pending = false;
                return;
            }
        }

        // Horizontal only: the vertical edge auto-scroll of the clip drag would scroll the lanes while the pointer sits in the ruler
        TimelineInput.AutoScrollHorizontal((float)raw.X, canvas.State);
        Apply(canvas, raw);
        canvas.Invalidate();
    }

    private bool StartDrag(ITimelineCanvas canvas)
    {
        if (_pressed is not { } pressed)
            return false;

        HashSet<Marker> set = [pressed];
        if (pressed.IsSelected)
        {
            foreach (Marker m in TimelineEditor.Markers.GetSelected())
                set.Add(m);
        }

        _items.Clear();
        int earliest = int.MaxValue;
        foreach (Marker m in set)
        {
            _items.Add(m);
            earliest = Math.Min(earliest, m.Start);
        }

        _movingSet = set;
        _snap = null;
        _snapGuides.Clear();
        _minDelta = -earliest;
        _frameDelta = 0;
        _collapseOnClick = false; // it became a drag
        _pending = false;
        _active = true;

        canvas.State.MarkerDragSet = set;
        canvas.State.MarkerDragDelta = 0;

        SessionManager.Instance.Start(new MarkerDragSession(_items, 0));
        StartAutoScroll();
        return true;
    }

    /// <summary>Maps the pointer to a snapped, clamped frame delta and publishes it as preview + session.</summary>
    private void Apply(ITimelineCanvas canvas, Point raw)
    {
        var state = canvas.State;

        float curFrame = canvas.LocalXToFrame((float)raw.X);
        int delta = Math.Max(_minDelta, (int)MathF.Round(curFrame - _anchorFrame));

        // Snap targets: playhead, work area, clip edges, markers that are not moving. Ctrl bypasses it.
        if (TimelineContext.Instance.IsSnapping && !_snapBypass && _movingSet != null)
        {
            _snap ??= SnapSession.CreateForMarkers(state.Timeline, _movingSet);
            int snapped = _snap.Snap(delta, SnapSession.ThresholdFrames(state.Zoom), _snapGuides);

            delta = Math.Max(_minDelta, snapped);
            if (delta != snapped)
                _snapGuides.Clear(); // clamped at frame 0: the guide would not match where the markers end up
        }
        else
        {
            _snapGuides.Clear();
        }

        state.SnapGuideFrames = _snapGuides; // empty = no guide

        if (delta == _frameDelta && state.MarkerDragDelta == delta)
            return;

        _frameDelta = delta;
        state.MarkerDragDelta = delta;
        SessionManager.Instance.Update(new MarkerDragSession(_items, delta));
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
            if (canvas != null && TimelineInput.TryGetCanvasPointUnchecked(ctx, out Point raw))
            {
                _snapBypass = ctx.Modifiers.HasFlag(Modifiers.Ctrl);
                Apply(canvas, raw);
            }

            int delta = _frameDelta;
            var items = new List<Marker>(_items);

            ClearPreview();
            SessionManager.Instance.End();
            Reset();

            if (delta != 0)
                Commit(items, delta);
        }
        else if (_pending)
        {
            // A click without a drag: a plain click on an already selected marker narrows the selection to it
            if (_collapseOnClick && _pressed is { } keep)
                TimelineEditor.Markers.Select([keep]);

            Reset();
        }

        canvas?.Invalidate();

        // The pointer may be over something else after the edit: refresh the hover against the final geometry
        TimelineHoverState.Instance.Refresh();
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
    }

    private static void Commit(List<Marker> items, int delta)
    {
        try
        {
            // The one engine write of the whole gesture (a single StateChange / undo step)
            TimelineEditor.Markers.Move(items, delta);
        }
        catch (Exception ex)
        {
            CommandFailure.Report("Could not move markers", ex);
        }
    }

    private static void ClearPreview()
    {
        if (TimelineContext.Instance.ActiveCanvas is not { } canvas)
            return;

        canvas.State.MarkerDragSet = null;
        canvas.State.MarkerDragDelta = 0;
        canvas.State.SnapGuideFrames = [];
    }

    private void Reset()
    {
        StopAutoScroll();

        _pending = false;
        _active = false;
        _pressed = null;
        _collapseOnClick = false;
        _frameDelta = 0;
        _minDelta = 0;
        _movingSet = null;
        _snap = null;
        _snapBypass = false;
        _snapGuides.Clear();
        _items.Clear();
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
        float before = state.ScrollOffsetX;

        TimelineInput.AutoScrollHorizontal((float)_lastRaw.X, state);

        if (state.ScrollOffsetX != before)
        {
            Apply(canvas, _lastRaw);
            canvas.Invalidate();
        }
    }
}
