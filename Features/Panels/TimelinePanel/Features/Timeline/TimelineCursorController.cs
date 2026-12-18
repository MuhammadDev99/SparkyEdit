namespace SparkyEdit.TimelinePanel.Features;

using SparkyEdit.Features;
using SparkyEdit.TimelinePanel.Core;

/// <summary>
/// The ONE place that decides which cursor the timeline canvas shows.
///
/// Before, every interaction set and cleared the cursor on its own, so they fought each other: pressing on a clip edge
/// made the global hover state go empty, the hover listener read that as "left the edge" and cleared the trim cursor
/// in the middle of the resize. Now the interactions only say "a gesture owns the cursor" (<see cref="BeginGesture"/> /
/// <see cref="EndGesture"/>) and everything else is derived from the hover state and the active tool.
///
/// Priority
///   1. a running gesture (trim / transition resize): its cursor stays for the whole drag, wherever the pointer goes
///   2. another gesture owns the pointer (clip move, marquee, ...): the cursor is left as it is
///   3. hover: transition edge, then clip edge (the same edges a press would grab)
///   4. the active tool (anything but Selection), everywhere on the canvas except the ruler. Track select follows
///      Shift (one track instead of all tracks)
///   5. nothing: the normal arrow
/// </summary>
public sealed class TimelineCursorController : ISingleton<TimelineCursorController>
{
    public static TimelineCursorController Instance { get; } = new();

    private bool _initialized;
    private TimelineCursor? _gesture; // cursor of the running gesture, null = none
    private TimelineCursor? _applied; // cursor we currently own on CursorService, null = none
    private double _appliedScaling;

    private TimelineCursorController() { }

    /// <summary>Call once, after <see cref="TimelineHoverState.Initialize"/>.</summary>
    public void Initialize()
    {
        if (_initialized)
            return;

        _initialized = true;

        // Raised after every hover evaluation (pointer moves, scroll, zoom, engine changes, pointer leaving the window)
        TimelineHoverState.Instance.Updated += Refresh;

        // Tool changed (button, shortcut): hover rules depend on the tool too, so look again at the pointer first
        TimelineContext.Instance.Changed += () =>
        {
            TimelineHoverState.Instance.Refresh();
            Refresh();
        };

        // Shift switches the track select cursors between all tracks and one track, without a mouse move
        InputDispatcher.Instance.ModifiersChanged += Refresh;
    }

    /// <summary>A gesture (trim, transition resize) starts: its cursor is shown until <see cref="EndGesture"/>.</summary>
    public void BeginGesture(TimelineCursor cursor)
    {
        _gesture = cursor;
        Refresh();
    }

    /// <summary>The gesture ended or was cancelled: back to hover / tool cursors.</summary>
    public void EndGesture()
    {
        _gesture = null;
        Refresh();
    }

    /// <summary>Works out the wanted cursor and applies it when it changed.</summary>
    public void Refresh()
    {
        TimelineCursor? wanted = _gesture ?? Resolve();
        double scaling = CursorService.Instance.RenderScaling;

        // Same cursor at the same display scaling: nothing to do (this runs on every pointer move)
        if (wanted == _applied && (wanted == null || scaling == _appliedScaling))
            return;

        _applied = wanted;
        _appliedScaling = scaling;

        if (wanted is { } cursor)
            CursorService.Instance.Set(TimelineCursors.Get(cursor));
        else
            CursorService.Instance.Clear();
    }

    private TimelineCursor? Resolve()
    {
        var hover = TimelineHoverState.Instance;

        // A gesture we do not own (clip move, marquee...) has the pointer: hover is empty, keep what is shown
        if (hover.IsSuppressed)
            return _applied;

        var current = hover.Current;

        if (current.Transition is { IsOverEdge: true })
            return TimelineCursor.TransitionResize;

        // Cut mode selects cuts only: an edge there is a cut to click, not a trim handle, so it keeps the arrow
        bool selectingCuts = TimelineContext.Instance.SelectedTool == TimelineTool.Selection
            && TimelineContext.Instance.SelectType == TimelineSelectType.Cut;

        if (!selectingCuts && current.Clip is { IsOverEdge: true, Hit.Edge: { } edge })
        {
            // Ripple edit: the edge glows, the cursor stays the ripple cursor (the press ripples instead of just trimming)
            if (TimelineContext.Instance.SelectedTool == TimelineTool.RippleEdit)
                return edge == ClipEdge.Head ? TimelineCursor.RippleEditHead : TimelineCursor.RippleEditTail;

            // Rate stretch: same, the press changes the clip's speed instead of trimming it
            if (TimelineContext.Instance.SelectedTool == TimelineTool.RateStretch)
                return TimelineCursor.RateStretch;

            return edge == ClipEdge.Head ? TimelineCursor.ClipTrimHead : TimelineCursor.ClipTrimTail;
        }

        // Pointer on the canvas (not on the ruler, where a click seeks): the active tool's cursor
        if (hover.Pointer != null && !hover.Hit.IsRuler)
            return ForTool(TimelineContext.Instance.SelectedTool);

        return null;
    }

    /// <summary>
    /// The cursor of a tool. Null for the Selection tool: it uses the normal arrow. The ripple tool shows its neutral
    /// cursor here; over a clip edge <see cref="Resolve"/> picks head or tail from the edge. The track select tools
    /// show the single-track cursor while Shift is held (a click then selects on the clicked track only).
    /// </summary>
    private static TimelineCursor? ForTool(TimelineTool tool)
    {
        bool singleTrack = InputDispatcher.Instance.CurrentModifiers.HasFlag(Modifiers.Shift);

        return tool switch
        {
            TimelineTool.Razor => TimelineCursor.Razor,
            TimelineTool.Slip => TimelineCursor.Slip,
            TimelineTool.Slide => TimelineCursor.Slide,
            TimelineTool.RippleEdit => TimelineCursor.RippleEdit,
            TimelineTool.RollingEdit => TimelineCursor.RollingEdit,
            TimelineTool.RateStretch => TimelineCursor.RateStretch,
            TimelineTool.TrackSelectForward => singleTrack
                ? TimelineCursor.TrackSelectForwardSingle
                : TimelineCursor.TrackSelectForward,
            TimelineTool.TrackSelectBackward => singleTrack
                ? TimelineCursor.TrackSelectBackwardSingle
                : TimelineCursor.TrackSelectBackward,
            _ => null,
        };
    }
}
