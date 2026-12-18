namespace SparkyEdit.TimelinePanel;

/// <summary>
/// Every cursor the timeline asks for. Resolve one to a real cursor with
/// <see cref="Features.TimelineCursors.Get"/> and show it through <see cref="SparkyEdit.Features.CursorService"/>.
/// The artwork for each value lives in <c>TimelineCursorShapes</c>.
/// </summary>
public enum TimelineCursor
{
    // Clips
    /// <summary>Hover over a clip's head (left) edge: trim it.</summary>
    ClipTrimHead,
    /// <summary>Hover over a clip's tail (right) edge: trim it.</summary>
    ClipTrimTail,
    /// <summary>A clip is being dragged.</summary>
    ClipMove,

    // Tracks / layout
    /// <summary>Track height handle.</summary>
    TrackResize,
    /// <summary>Handle between panels (vertical resize).</summary>
    PanelResize,

    // Transitions
    /// <summary>Hover over (or drag) a transition's edge: resize its duration.</summary>
    TransitionResize,

    // Tools (shown over the canvas while that tool is active; the Selection tool uses the normal arrow)
    /// <summary>Razor tool: cut at the pointer.</summary>
    Razor,
    /// <summary>Slip tool: move a clip's source in / out points without moving the clip.</summary>
    Slip,
    /// <summary>Slide tool: move a clip and trim its neighbours.</summary>
    Slide,
    /// <summary>Ripple edit tool, idle (not over an edge): neutral cursor favoring neither side.</summary>
    RippleEdit,
    /// <summary>Ripple edit tool over (or dragging) a clip's head (left) edge: trim it and shift everything after it.</summary>
    RippleEditHead,
    /// <summary>Ripple edit tool over (or dragging) a clip's tail (right) edge: trim it and shift everything after it.</summary>
    RippleEditTail,
    /// <summary>Rolling edit tool: move the cut between two clips.</summary>
    RollingEdit,
    /// <summary>Rate stretch tool: change a clip's speed by resizing it.</summary>
    RateStretch,
    /// <summary>Track select forward tool: select every clip from the pointer onwards, on every track.</summary>
    TrackSelectForward,
    /// <summary>Track select backward tool: select every clip up to the pointer, on every track.</summary>
    TrackSelectBackward,
    /// <summary>Track select forward tool with Shift held: the same, on the track under the pointer only.</summary>
    TrackSelectForwardSingle,
    /// <summary>Track select backward tool with Shift held: the same, on the track under the pointer only.</summary>
    TrackSelectBackwardSingle,

    // Feedback
    /// <summary>The action under the pointer is not possible (e.g. a trim at its limit).</summary>
    NotAllowed,
}
