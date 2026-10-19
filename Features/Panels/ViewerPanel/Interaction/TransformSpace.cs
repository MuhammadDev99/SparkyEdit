namespace SparkyEdit.ViewerPanel;

/// <summary>Which axes the viewer's Move / Rotate controls work along (the "Global | Local" switch in the viewer strip).</summary>
public enum TransformSpace
{
    /// <summary>Moves / rotates relative to the canvas / world axes (X = always right, Y = always up).</summary>
    Global,

    /// <summary>Moves / rotates relative to the object's own rotated orientation.</summary>
    Local
}
