namespace SparkyEdit.TimelinePanel.Features;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;

/// <summary>
/// The ONE place that decides what the pointer is hovering on the timeline canvas.
///
/// Everything that reacts to hover (the clip edge highlight, the trim cursor, the debug panel, later transitions /
/// markers / tracks) reads <see cref="Current"/> instead of hit-testing on its own, so they can never disagree.
///
/// Flow
///   pointer move  -> <see cref="Hover"/> -> hit test -> <see cref="Current"/> -> view-state flags (ClipViewState.HoverEdge)
///   drag begins   -> hover is cleared and stays cleared until the gesture ends (the gesture owns the visuals)
///   drag ends     -> hover is recomputed at the release position
///   scroll / zoom / engine change / window leave -> <see cref="Refresh"/> / <see cref="Clear"/>
///
/// Every <see cref="GlobalHover"/> slot is filled from the canvas hit (timeline, track, clip, transition); markers have no hit test yet.
/// </summary>
public sealed class TimelineHoverState : IInputListener, ISingleton<TimelineHoverState>
{
    public static TimelineHoverState Instance { get; } = new();

    /// <summary>Priority it must be registered with: before every other listener, so they read fresh state.</summary>
    public const int ListenerPriority = 100;

    private static readonly TimelineView SharedView = new();

    private ClipViewState? _highlighted;
    private TransitionViewState? _highlightedTransition; // the view whose Highlight we currently own // the view whose HoverEdge we currently own
    private bool _initialized;
    private bool _suppressed;

    private TimelineHoverState() { }

    // =====================================================================
    // Published state
    // =====================================================================

    /// <summary>What is hovered right now (<see cref="GlobalHover.Empty"/> when nothing / while a gesture runs).</summary>
    public GlobalHover Current { get; private set; } = GlobalHover.Empty;

    /// <summary>Raw canvas hit at the last evaluation (debug + anything that needs frame / local position).</summary>
    public TimelineCanvasHit Hit { get; private set; } = TimelineCanvasHit.Empty;

    /// <summary>Canvas-local pointer position at the last evaluation, null when outside the canvas.</summary>
    public Point? Pointer { get; private set; }

    /// <summary>True while a drag gesture owns the pointer; hover is empty during that time.</summary>
    public bool IsSuppressed => _suppressed;

    /// <summary>Why the last evaluation produced what it did (debug only).</summary>
    public string Reason { get; private set; } = "idle";

    /// <summary>Incremented every time <see cref="Current"/> changes.</summary>
    public int Version { get; private set; }

    /// <summary>Raised when the hovered target (clip / edge) changes.</summary>
    public event Action<GlobalHover>? Changed;

    /// <summary>Raised after every evaluation, even when the target is the same (pointer / frame moved).</summary>
    public event Action? Updated;

    // =====================================================================
    // Setup
    // =====================================================================

    /// <summary>Registers the listener. Call once, after <c>InputDispatcher.Initialize()</c>.</summary>
    public void Initialize()
    {
        if (_initialized)
            return;

        _initialized = true;
        InputDispatcher.Instance.Register(this, ListenerPriority);
        InputDispatcher.Instance.PointerLeft += Clear;
    }

    // =====================================================================
    // IInputListener
    // =====================================================================

    public void Hover(InputPhase phase, InputContext ctx)
    {
        if (phase != InputPhase.Update)
            return;

        _suppressed = false;
        Evaluate(ctx);
    }

    public void Drag(InputPhase phase, InputContext ctx)
    {
        switch (phase)
        {
            case InputPhase.Begin:
                // The press may start a gesture (resize / move / marquee). While it runs the gesture owns the visuals.
                // Hover is NOT dispatched during a drag, so we stay cleared until End / Cancel.
                _suppressed = true;
                Apply(GlobalHover.Empty, TimelineCanvasHit.Empty, null, "gesture");
                break;

            case InputPhase.End:
            case InputPhase.Cancel:
                _suppressed = false;
                Evaluate(ctx);
                break;
        }
    }

    public void Wheel(double delta, InputContext ctx)
    {
        // TimelineInput scrolls / zooms in its own Wheel; we run first, so look again once it is done.
        Dispatcher.UIThread.Post(Refresh, DispatcherPriority.Input);
    }

    // =====================================================================
    // Refresh / clear
    // =====================================================================

    /// <summary>
    /// Re-evaluates at the last known pointer position. Use after anything that moves content under a stationary
    /// pointer: scroll, zoom, engine changes (a clip was trimmed, moved or deleted).
    /// </summary>
    public void Refresh()
    {
        if (_suppressed)
            return;

        Evaluate(InputDispatcher.Instance.CreateCurrentInputContext(MouseButton.None));
    }

    /// <summary>Nothing is hovered (pointer left the window, canvas replaced, ...).</summary>
    public void Clear() => Apply(GlobalHover.Empty, TimelineCanvasHit.Empty, null, "cleared");

    // =====================================================================
    // Evaluation
    // =====================================================================

    private void Evaluate(InputContext ctx)
    {
        if (!TryProbe(ctx, out var canvas, out Point local, out var hit, out string reason))
        {
            Apply(GlobalHover.Empty, TimelineCanvasHit.Empty, null, reason);
            return;
        }

        Apply(BuildGlobalHover(hit), hit, local, "ok");
    }

    /// <summary>
    /// Single hit test used by hover AND by the interactions that act on a press (so what is highlighted is
    /// exactly what a press would grab). Fails when the pointer is not over the timeline canvas.
    /// </summary>
    private static bool TryProbe(
        InputContext ctx,
        out ITimelineCanvas canvas,
        out Point local,
        out TimelineCanvasHit hit,
        out string reason
    )
    {
        canvas = null!;
        local = default;
        hit = TimelineCanvasHit.Empty;

        if (TimelineContext.Instance.ActiveCanvas is not { } c || c is not Control control)
        {
            reason = "no canvas";
            return false;
        }

        // Pointer events from another window (e.g. the debug panel) carry that window's coordinates.
        var top = TopLevel.GetTopLevel(control);
        var active = InputDispatcher.Instance.ActiveTopLevel;
        if (top != null && active != null && !ReferenceEquals(top, active))
        {
            reason = "other window";
            return false;
        }

        if (!TimelineInput.TryGetCanvasLocalPoint(ctx, out local))
        {
            reason = "outside canvas";
            return false;
        }

        canvas = c;
        hit = c.HitTest((float)local.X, (float)local.Y);
        reason = "ok";
        return true;
    }

    /// <summary>
    /// Hit -> the unified hover record. Every slot that has a hit is filled at the same time (the canvas hit test
    /// reports all of them), e.g. a clip edge under a transition fills Track + Clip + Transition together.
    /// </summary>
    private static GlobalHover BuildGlobalHover(TimelineCanvasHit hit)
    {
        // Ruler / empty canvas: only the canvas-level hover exists
        var timeline = hit.HasHit ? new TimelineHover(SharedView, hit) : null;

        TrackHover? track = hit.TrackLaneHit is { } lane ? new TrackHover(lane, null) : null;

        TransitionHover? transition = null;
        if (hit.TransitionHit is { } th)
        {
            // Edges / hotspot only count when a press would really act on them: Selection tool + unlocked track.
            bool canAct =
                TimelineContext.Instance.SelectedTool == TimelineTool.Selection
                && th.Transition.Track is { IsLocked: false };

            if (!canAct)
                th = th with { Edge = null, EdgeZone = null, IsOverHotspot = false };

            transition = new TransitionHover(th, hit.IsTransition);
        }
        MarkerHover? marker = hit.MarkerHit is { } mh ? new MarkerHover(mh) : null;

        ClipHover? clip = null;
        if (hit.ClipHit is { } clipHit)
        {
            // The clip owns the press unless a transition edge / hotspot sits on top of this spot
            bool isPrimary = hit.IsClip;

            // An edge only counts when pressing it would really start an edit: Selection tool (trim), Ripple edit
            // tool (ripple trim) or Rate stretch tool (only clips with a source range), on an unlocked track.
            var tool = TimelineContext.Instance.SelectedTool;
            bool canTrim =
                clipHit.Edge.HasValue
                && (tool is TimelineTool.Selection or TimelineTool.RippleEdit
                    || (tool == TimelineTool.RateStretch && ClipOperations.CanRateStretch(clipHit.Clip)))
                && clipHit.Clip.Track is { IsLocked: false };

            if (!canTrim)
                clipHit = clipHit with { Edge = null, EdgeZone = null };

            clip = new ClipHover(clipHit, isPrimary);
        }

        return new GlobalHover(timeline, track, clip, transition, marker);
    }

    /// <summary>
    /// The clip edge a press at <paramref name="ctx"/> would trim (fresh hit test, same rules as hover).
    /// </summary>
    internal static bool TryGetEdgeUnder(
        InputContext ctx,
        out ITimelineCanvas canvas,
        out ClipHover hover,
        out Point local
    )
    {
        hover = null!;
        if (!TryProbe(ctx, out canvas, out local, out var hit, out _))
            return false;

        if (BuildGlobalHover(hit).Clip is { IsOverEdge: true } clipHover)
        {
            hover = clipHover;
            return true;
        }

        return false;
    }

    /// <summary>
    /// The transition edge / select hotspot a press at <paramref name="ctx"/> would act on (fresh hit test, same
    /// rules as hover). The click-through body never matches.
    /// </summary>
    internal static bool TryGetTransitionUnder(
        InputContext ctx,
        out ITimelineCanvas canvas,
        out TransitionHover hover,
        out Point local
    )
    {
        hover = null!;
        if (!TryProbe(ctx, out canvas, out local, out var hit, out _))
            return false;

        if (BuildGlobalHover(hit).Transition is { IsPrimary: true } th && (th.IsOverEdge || th.IsOverHotspot))
        {
            hover = th;
            return true;
        }

        return false;
    }

    /// <summary>The marker flag a press at <paramref name="ctx"/> would grab (fresh hit test, same rules as hover).</summary>
    internal static bool TryGetMarkerUnder(
        InputContext ctx,
        out ITimelineCanvas canvas,
        out MarkerHover hover,
        out Point local
    )
    {
        hover = null!;
        if (!TryProbe(ctx, out canvas, out local, out var hit, out _))
            return false;

        if (BuildGlobalHover(hit).Marker is { } markerHover)
        {
            hover = markerHover;
            return true;
        }

        return false;
    }

    // =====================================================================
    // Apply
    // =====================================================================

    private void Apply(GlobalHover next, TimelineCanvasHit hit, Point? pointer, string reason)
    {
        bool changed = !Equals(Current.Clip, next.Clip);
        bool transitionChanged = !Equals(Current.Transition, next.Transition);
        bool markerChanged = !Equals(Current.Marker, next.Marker);

        Current = next;
        Hit = hit;
        Pointer = pointer;
        Reason = reason;

        SyncSelectTypeHover(hit);

        if (changed)
        {
            Version++;
            SyncViews(next);
            Changed?.Invoke(next);
        }

        if (transitionChanged)
            SyncTransitionView(next);

        if (markerChanged && TimelineContext.Instance.ActiveState is { } viewState)
        {
            viewState.HoveredMarker = next.Marker?.Hit.Marker;
            TimelineContext.Instance.ActiveCanvas?.Invalidate();
        }

        Updated?.Invoke();
    }

    private ClipViewState? _selectHoverView; // Edges mode: the view whose HoverEdge the select type owns

    /// <summary>
    /// Hover feedback of the select types that are not Clips: Edges mode glows the clip edge a click would select (the
    /// head for the left half of the clip, the tail for the right half), Gap mode lightens the gap a click would select, Cut mode the cut.
    /// </summary>
    private void SyncSelectTypeHover(TimelineCanvasHit hit)
    {
        if (TimelineContext.Instance.ActiveState is not { } state)
            return;

        bool canSelect = TimelineContext.Instance.SelectedTool == TimelineTool.Selection;

        // Edges
        ClipViewState? edgeView = null;
        ClipEdge? edge = null;
        if (canSelect
            && TimelineContext.Instance.SelectType == TimelineSelectType.ClipEdges
            && hit.IsClip
            && hit.ClipHit is { } clipHit
            && !clipHit.Clip.Track.IsLocked
            && ClipSync.Instance.TryGetView(clipHit.Clip, out var view))
        {
            edgeView = view;
            edge = hit.Frame * 2 < clipHit.Clip.Start + clipHit.Clip.End ? ClipEdge.Head : ClipEdge.Tail;
        }

        bool changed = false;
        if (!ReferenceEquals(_selectHoverView, edgeView) && _selectHoverView != null)
        {
            _selectHoverView.HoverEdge = null;
            changed = true;
        }

        if (edgeView != null && edgeView.HoverEdge != edge)
        {
            edgeView.HoverEdge = edge;
            changed = true;
        }
        _selectHoverView = edgeView;

        // Gaps
        Gap? gap = canSelect && TimelineContext.Instance.SelectType == TimelineSelectType.Gap && hit.IsGap && hit.Gap is { } g && !g.Track.IsLocked ? g : null;
        if (!(gap == null ? state.HoveredGap == null : gap.Matches(state.HoveredGap)))
        {
            state.HoveredGap = gap;
            changed = true;
        }

        // Cuts
        Cut? cut = canSelect && TimelineContext.Instance.SelectType == TimelineSelectType.Cut ? TimelineInput.CutUnder(hit) : null;
        if (!(cut == null ? state.HoveredCut == null : cut.Matches(state.HoveredCut)))
        {
            state.HoveredCut = cut;
            changed = true;
        }

        if (changed)
            TimelineContext.Instance.ActiveCanvas?.Invalidate();
    }

    private readonly List<ClipViewState> _rippleHighlighted = []; // Ripple edit: the other clips whose edge glows with the hovered one

    /// <summary>Mirrors the hovered edge onto the clip's view state (what the shader draws).</summary>
    private void SyncViews(GlobalHover next)
    {
        ClipViewState? target = null;
        ClipEdge? edge = null;
        Clip? hovered = null;

        if (TimelineContext.Instance.ActiveState is not { CanEditClips: false } && next.Clip is { IsOverEdge: true } hover && ClipSync.Instance.TryGetView(hover.Clip, out var view))
        {
            target = view;
            edge = hover.Hit.Edge;
            hovered = hover.Clip;
        }

        if (!ReferenceEquals(_highlighted, target) && _highlighted != null)
            _highlighted.HoverEdge = null;

        if (target != null)
            target.HoverEdge = edge;

        _highlighted = target;

        SyncRippleHover(hovered, edge);
        TimelineContext.Instance.ActiveCanvas?.Invalidate();
    }

    /// <summary>
    /// Ripple edit / Rate stretch: hovering an edge of a selected clip glows that edge on every clip a press would edit
    /// (all selected clips and the clips linked to them), so the user sees what will move together.
    /// </summary>
    private void SyncRippleHover(Clip? hovered, ClipEdge? edge)
    {
        for (int i = 0; i < _rippleHighlighted.Count; i++)
            _rippleHighlighted[i].HoverEdge = null;
        _rippleHighlighted.Clear();

        var tool = TimelineContext.Instance.SelectedTool;
        if (hovered == null || edge is not { } e || tool is not (TimelineTool.RippleEdit or TimelineTool.RateStretch))
            return;

        if (hovered.SelectType == ClipSelectType.None)
            return;

        // Rate stretch edits one clip per track (the pressed one, else the outermost for the edge): glow exactly those
        if (tool == TimelineTool.RateStretch)
        {
            var editSet = RateStretchInteractions.BuildEditSet(hovered, e);
            for (int i = 0; i < editSet.Count; i++)
            {
                Clip c = editSet[i];
                if (ReferenceEquals(c, hovered) || !ClipSync.Instance.TryGetView(c, out var rv))
                    continue;

                rv.HoverEdge = e;
                _rippleHighlighted.Add(rv);
            }
            return;
        }

        HashSet<int> linkIds = [];
        var all = TimelineEditor.Clips.GetAll();
        var selected = TimelineEditor.Clips.GetSelected();
        for (int i = 0; i < selected.Count; i++)
        {
            if (selected[i].LinkId is int id)
                linkIds.Add(id);
        }
        if (hovered.LinkId is int hoveredLink)
            linkIds.Add(hoveredLink);

        for (int i = 0; i < all.Count; i++)
        {
            Clip c = all[i];
            if (ReferenceEquals(c, hovered) || c.Track == null || c.Track.IsLocked)
                continue;

            bool part = c.SelectType != ClipSelectType.None || (c.LinkId is int id && linkIds.Contains(id));
            if (!part || !ClipSync.Instance.TryGetView(c, out var v))
                continue;

            v.HoverEdge = e;
            _rippleHighlighted.Add(v);
        }
    }

    /// <summary>
    /// Mirrors the hovered transition part onto its view state: a resizable edge or the select hotspot.
    /// The click-through body (not primary) highlights nothing.
    /// </summary>
    private void SyncTransitionView(GlobalHover next)
    {
        TransitionViewState? target = null;
        TransitionHighlight highlight = TransitionHighlight.None;

        if (next.Transition is { IsPrimary: true } hover && TransitionSync.Instance.TryGetView(hover.Transition, out var view))
        {
            highlight = hover.Hit.Edge switch
            {
                TransitionEdge.Left => TransitionHighlight.LeftEdge,
                TransitionEdge.Right => TransitionHighlight.RightEdge,
                _ => hover.IsOverHotspot ? TransitionHighlight.Hotspot : TransitionHighlight.None,
            };

            if (highlight != TransitionHighlight.None)
                target = view;
        }

        if (_highlightedTransition != null && !ReferenceEquals(_highlightedTransition, target))
            _highlightedTransition.Highlight = TransitionHighlight.None;

        if (target != null)
            target.Highlight = highlight;

        _highlightedTransition = target;
        TimelineContext.Instance.ActiveCanvas?.Invalidate();
    }
}
