namespace SparkyEdit.ViewerPanel;

/// <summary>How the viewer's Rotate and Resize controls treat SEVERAL selected clips (the Group toggle in the viewer strip). Move always moves them together.</summary>
public enum ViewerGroupMode
{
    /// <summary>Every clip turns / scales around ITSELF (its own anchor): each keeps its place, only its own Rotation / Scale changes.</summary>
    Individual,

    /// <summary>The selection behaves as ONE element: the clips turn / scale around the centre of the group's box, so their positions move too (Position changes along with Rotation / Scale).</summary>
    Together
}
