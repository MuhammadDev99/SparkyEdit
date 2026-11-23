namespace SparkyEdit.ViewerPanel;

using System;

/// <summary>
/// What a mouse drag on the viewer's on-screen controls (<see cref="ViewerGizmo"/>) does to the clip.
/// A set of flags: the viewer has one toggle per type and any combination can be switched on at the same time
/// (only <see cref="Move"/>, only <see cref="Resize"/>, both, or <see cref="None"/> = no controls at all).
/// Exception: <see cref="Resize"/> and <see cref="CornerPin"/> cannot be on together (both own the corner handles); the viewer keeps only the one switched on last.
/// </summary>
[Flags]
public enum ScreenElementControlType
{
    /// <summary>No on-screen controls.</summary>
    None = 0,

    /// <summary>Drags the picture around (Position of the Transform effect): drag inside the box.</summary>
    Move = 1,

    /// <summary>Scales the element (Scale of the Transform effect): drag a handle. A 3D object gets a real 3D box: corners scale all three axes, face centres one axis.</summary>
    Resize = 2,

    /// <summary>Turns the picture (Rotation Z of the Transform effect): drag the round handle above the box.</summary>
    Rotate = 4,

    /// <summary>Corner Pin: drag any corner handle on its own to change that corner's Pin point of the Transform effect (relative to the element's box, 0..1). 4 corners on a flat element, the 8 corners of the box on a 3D object.</summary>
    CornerPin = 8,

    /// <summary>Pivot: drag the pivot marker to move the element's pivot (Anchor Point) without moving the picture (Position compensates). Shift snaps it to the bounding box's corners, edge middles, face centres and centre. One element at a time.</summary>
    Pivot = 16,

    /// <summary>Text: clicking a text layer starts typing on the picture (its letters, caret and selection). While it is off, texts are never edited in the viewer. Draws no handles of its own.</summary>
    Text = 32
}
