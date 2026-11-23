namespace SparkyEdit.ViewerPanel;

/// <summary>The mouse cursor the viewer window shows over the on-screen controls.</summary>
public enum ViewerCursor
{
    /// <summary>The normal arrow (the surface leaves the cursor alone).</summary>
    Arrow,

    /// <summary>Four arrows: dragging moves the picture.</summary>
    Move,

    /// <summary>Diagonal arrow, top left / bottom right corner handle.</summary>
    SizeNwSe,

    /// <summary>Diagonal arrow, top right / bottom left corner handle.</summary>
    SizeNeSw,

    /// <summary>Vertical double arrow: a top / bottom side handle.</summary>
    SizeNs,

    /// <summary>Horizontal double arrow: a left / right side handle.</summary>
    SizeWe,

    /// <summary>A hand: over the rotate handle.</summary>
    Rotate,

    /// <summary>A crosshair: drawing a motion path.</summary>
    Cross
}
