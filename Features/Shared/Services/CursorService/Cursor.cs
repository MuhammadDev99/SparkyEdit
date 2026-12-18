namespace SparkyEdit.Features.Cursors;

using Avalonia;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using System;

public class Cursor : Avalonia.Input.Cursor
{
    public string Name { get; }

    public Avalonia.Input.Cursor AvaloniaCursor => this;

    /// <summary>
    /// The Windows cursor handle (HCURSOR) of this cursor, or zero when there is none (other platforms, or creation
    /// failed). Used by native child windows that Avalonia does not manage. Owned by this cursor: do not destroy it.
    /// </summary>
    public IntPtr NativeHandle { get; internal set; }

    public Cursor(StandardCursorType cursorType, string name = "")
        : base(cursorType)
    {
        Name = string.IsNullOrEmpty(name) ? cursorType.ToString() : name;
        if (OperatingSystem.IsWindows())
            NativeHandle = WindowsCursors.LoadStandard(cursorType);
    }

    public Cursor(Bitmap bitmap, PixelPoint hotSpot, string name = "")
        : base(bitmap, hotSpot)
    {
        Name = name;
    }

    public static Cursor FromStandard(StandardCursorType type, string name = "") =>
        new(type, name);

    public static Cursor FromBitmap(Bitmap bitmap, PixelPoint hotSpot, string name = "") =>
        new(bitmap, hotSpot, name);

    public override string ToString() =>
        string.IsNullOrEmpty(Name) ? base.ToString() ?? "Cursor" : Name;
}
