namespace SparkyEdit.TimelinePanel;

/// <summary>
/// What the Selection tool picks, for clicks, marquee drags and Select All:
/// whole clips, a clip's edges (head / tail), the gaps between clips, or the cuts between clips that were split from one
/// clip (and can be deleted again). Switched with the ToggleSelectType command (T).
/// </summary>
public enum TimelineSelectType
{
    FullClip,
    ClipEdges,
    Gap,
    Cut,
}
