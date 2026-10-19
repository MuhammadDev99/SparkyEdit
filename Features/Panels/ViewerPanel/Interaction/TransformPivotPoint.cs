namespace SparkyEdit.ViewerPanel;

/// <summary>
/// Where the viewer's Rotate and Resize controls pivot when SEVERAL clips are selected (the "Individual Origins | Median Point" switch in the viewer strip).
/// Move always moves the whole selection together. With a single clip both values behave the same (the clip pivots around its own origin).
/// </summary>
public enum TransformPivotPoint
{
    /// <summary>Every clip turns / scales around ITS OWN origin (anchor): each keeps its place, only its own Rotation / Scale changes. The selection box stays axis-aligned.</summary>
    IndividualOrigins,

    /// <summary>
    /// The selection is ONE element: it is wrapped by the smallest possible (rotated) box, the clips turn / scale around that box (rotating turns the box with them),
    /// so their positions change along with Rotation / Scale. Shown in the UI as "Median Point".
    /// </summary>
    BoundingBoxCenter
}
