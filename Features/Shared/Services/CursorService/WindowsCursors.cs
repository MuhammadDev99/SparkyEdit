namespace SparkyEdit.Features.Cursors;

using Avalonia.Input;
using System;
using System.Runtime.InteropServices;

/// <summary>
/// Real Windows cursor handles (HCURSOR) for our cursors. Needed by native child windows (such as the timeline
/// canvas), which Avalonia does not control: they must call SetCursor themselves. Call these only on Windows.
/// </summary>
internal static class WindowsCursors
{
    /// <summary>The system cursor that matches a standard cursor type (the arrow for types without a match).</summary>
    public static IntPtr LoadStandard(StandardCursorType type)
    {
        int id = type switch
        {
            StandardCursorType.Ibeam => 32513,
            StandardCursorType.Wait => 32514,
            StandardCursorType.Cross => 32515,
            StandardCursorType.UpArrow => 32516,
            StandardCursorType.SizeWestEast or StandardCursorType.LeftSide or StandardCursorType.RightSide => 32644,
            StandardCursorType.SizeNorthSouth or StandardCursorType.TopSide or StandardCursorType.BottomSide => 32645,
            StandardCursorType.TopLeftCorner or StandardCursorType.BottomRightCorner => 32642,
            StandardCursorType.TopRightCorner or StandardCursorType.BottomLeftCorner => 32643,
            StandardCursorType.SizeAll or StandardCursorType.DragMove => 32646,
            StandardCursorType.No => 32648,
            StandardCursorType.Hand => 32649,
            StandardCursorType.AppStarting => 32650,
            StandardCursorType.Help => 32651,
            _ => 32512, // arrow
        };

        return LoadCursorW(IntPtr.Zero, (IntPtr)id);
    }

    /// <summary>Creates a color cursor from top-down premultiplied BGRA pixels. Returns zero on failure.</summary>
    public static IntPtr CreateFromPremultipliedBgra(int[] pixels, int size, int hotX, int hotY)
    {
        var info = new BITMAPINFO
        {
            Header = new BITMAPINFOHEADER
            {
                Size = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                Width = size,
                Height = -size, // negative = top-down rows
                Planes = 1,
                BitCount = 32,
                Compression = 0, // BI_RGB
            },
        };

        IntPtr color = CreateDIBSection(IntPtr.Zero, ref info, 0, out IntPtr bits, IntPtr.Zero, 0);
        if (color == IntPtr.Zero || bits == IntPtr.Zero)
            return IntPtr.Zero;

        Marshal.Copy(pixels, 0, bits, size * size);

        // The mask is required but ignored for a 32-bit bitmap that carries its own alpha
        IntPtr mask = CreateBitmap(size, size, 1, 1, IntPtr.Zero);

        var iconInfo = new ICONINFO
        {
            IsIcon = false, // false = cursor
            HotspotX = (uint)hotX,
            HotspotY = (uint)hotY,
            Mask = mask,
            Color = color,
        };

        IntPtr cursor = CreateIconIndirect(ref iconInfo);

        // The cursor owns copies of the bitmaps
        DeleteObject(color);
        if (mask != IntPtr.Zero)
            DeleteObject(mask);

        return cursor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public uint ClrUsed;
        public uint ClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER Header;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        [MarshalAs(UnmanagedType.Bool)]
        public bool IsIcon;
        public uint HotspotX;
        public uint HotspotY;
        public IntPtr Mask;
        public IntPtr Color;
    }

    [DllImport("user32.dll", EntryPoint = "LoadCursorW")]
    private static extern IntPtr LoadCursorW(IntPtr hInstance, IntPtr lpCursorName);

    [DllImport("user32.dll")]
    private static extern IntPtr CreateIconIndirect(ref ICONINFO piconinfo);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateBitmap(int width, int height, uint planes, uint bitsPerPixel, IntPtr bits);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);
}
