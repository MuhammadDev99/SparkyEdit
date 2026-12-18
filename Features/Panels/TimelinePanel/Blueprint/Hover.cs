using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.TimelinePanel.Features;

namespace SparkyEdit.TimelinePanel;


/// <summary>
/// <paramref name="IsPrimary"/> is false when something else (e.g. a transition) wins the press at this spot: the clip
/// is still hovered (and listed), but its edge must not drive the trim cursor / glow / resize.
/// </summary>
public record ClipHover(
    ClipHit Hit,
    bool IsPrimary = true
)
{
    public Clip Clip => Hit.Clip;
    public bool IsOverEdge => IsPrimary && Hit.Edge.HasValue;
    public bool IsHead => IsPrimary && Hit.Edge == ClipEdge.Head;
    public bool IsTail => IsPrimary && Hit.Edge == ClipEdge.Tail;
}

/// <summary>
/// <paramref name="IsPrimary"/> is false for the click-through transition body: it is under the pointer (listed) but
/// only its edges and hotspot take part in hover / press.
/// </summary>
public record TransitionHover(
    TransitionHit Hit,
    bool IsPrimary = true
)
{
    public Transition Transition => Hit.Transition;
    public bool IsOverEdge => IsPrimary && Hit.Edge.HasValue;
    public bool IsOverHotspot => IsPrimary && Hit.IsOverHotspot;
}

public record TrackHover(
    TrackLaneHit? LaneHit,
    TrackViewHeader? TrackViewHeader,
    bool IsResizeHandle = false
)
{
    bool IsHeader = TrackViewHeader != null;
    bool IsLane = LaneHit != null;
    public Track? Track => LaneHit?.Track ?? TrackViewHeader?.Model;
}

public record TimelineHover(
    TimelineView TimelineView,
    TimelineCanvasHit? TimelineCanvasHit
);

public record MarkerHover(
    MarkerHit Hit
);

// ==========================================
// 3. UNIFIED GLOBAL HOVER STATE
// ==========================================

public record GlobalHover(
    TimelineHover? Timeline = null,
    TrackHover? Track = null,
    ClipHover? Clip = null,
    TransitionHover? Transition = null,
    MarkerHover? Marker = null
)
{
    public static readonly GlobalHover Empty = new();

    public bool HasAnyHover =>
        Timeline != null ||
        Track != null ||
        Clip != null ||
        Transition != null ||
        Marker != null;
}