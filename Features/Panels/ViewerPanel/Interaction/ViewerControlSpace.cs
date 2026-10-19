namespace SparkyEdit.ViewerPanel;

/// <summary>Which set of on-screen controls the viewer offers (the 2D / 3D toggle in the viewer strip).</summary>
public enum ViewerControlSpace
{
    /// <summary>The flat controls: Move = Position X / Y, Resize = Scale, Rotate = Rotation Z.</summary>
    TwoD,

    /// <summary>The 2D controls plus the depth ones: Move gets X / Y / Z axis arrows (Position Z = depth), Rotate gets yaw and pitch handles (Rotation Y / X).</summary>
    ThreeD
}
