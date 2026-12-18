namespace SparkyEdit.TimelinePanel;

/// <summary>What a marquee drag (and a click on empty space) selects: whole clips, the clip edges (head / tail) inside the band, or the gaps between clips.</summary>
public enum MarqueeSelectMode
{
    FullClip,
    ClipEdges,
    Gap,
}
