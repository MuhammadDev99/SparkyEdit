namespace SparkyEdit.ViewerPanel;

using Avalonia.Threading;
using SparkyEdit.Features;
using System;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

/// <summary>
/// Right click on the picture: a small menu with "Copy frame" (the picture on screen, at the project's resolution, as an image on the clipboard) and
/// "Export...". The viewer is a native window that covers every Avalonia popup, so the menu is the Windows one.
/// </summary>
public sealed partial class CameraViewerWindow
{
    private const int CmdCopyFrame = 1;
    private const int CmdExport = 2;

    /// <summary>The surface reported a mouse button (1 right, 2 middle). The right button UP opens the menu (a press that was lost reports a default pointer: ignored).</summary>
    private void OnSurfaceButton(int button, bool down, SurfacePointer pointer)
    {
        if (button == 2)
        {
            // the middle button pans the picture (the moves arrive in OnGizmoMove while it is held; the surface keeps the mouse meanwhile)
            if (down && _drag == null && _pick == null && _pathGrab == null && _pathBand == null)
            {
                if (IsMiddleDoubleClick(pointer))
                {
                    ResetView(); // a double click of the middle button fits the picture to the window again (like Home); no pan starts
                    return;
                }
                _panning = true;
                _panLast = (pointer.X, pointer.Y);
                if (_surface != null)
                    _surface.CursorShape = ViewerCursor.Move;
            }
            else if (!down)
            {
                _panning = false;
                if (_surface != null)
                    _surface.CursorShape = ViewerCursor.Arrow;
            }
            return;
        }
        if (button != 1 || down || pointer == default || !OperatingSystem.IsWindows())
            return;
        if (_drag != null || _pick != null || ExportJob.IsRunning)
            return;

        // Not inside the window procedure: the menu runs its own message loop
        Dispatcher.UIThread.Post(ShowFrameMenu);
    }

    [SupportedOSPlatform("windows")]
    private void ShowFrameMenu()
    {
        IntPtr owner = FrameMenu.ForegroundWindow();
        if (owner == IntPtr.Zero)
            return;

        int command = FrameMenu.Show(owner, [(CmdCopyFrame, "Copy frame to clipboard"), (CmdExport, "Export...")]);
        if (command == CmdCopyFrame)
            CopyFrameToClipboard(owner);
        else if (command == CmdExport)
            ExportWindow.Instance.Show();
    }

    /// <summary>Copies the current rendered canvas frame into BGRA8888 bytes at project resolution.</summary>
    public bool TryCopyCurrentFrame(ref byte[]? bgra, out int width, out int height, out string? error)
    {
        width = 0;
        height = 0;
        if (_surface == null)
        {
            error = "The viewer is not ready.";
            return false;
        }
        return _surface.TryCopyCanvas(ref bgra, out width, out height, out error);
    }

    /// <summary>Puts the picture the viewer shows on the clipboard: the project's resolution, no letterbox, no on-screen controls.</summary>
    [SupportedOSPlatform("windows")]
    public void CopyFrameToClipboard(IntPtr owner)
    {
        byte[]? bgra = null;
        string? error = null;
        int width = 0, height = 0;
        if (_surface == null || !_surface.TryCopyCanvas(ref bgra, out width, out height, out error))
        {
            Toast(NotificationType.Error, "The frame could not be copied: " + (error ?? "there is no viewer."));
            return;
        }

        if (!ViewerClipboard.SetImage(owner, bgra!, width, height, out error))
        {
            Toast(NotificationType.Error, "The frame could not be copied: " + error);
            return;
        }

        Toast(NotificationType.Information, $"Frame copied ({width} x {height}).");
    }

    private static void Toast(NotificationType type, string content) =>
        NotificationPortal.Instance.Show(new Notification { Type = type, Title = "Copy frame", Content = content, DurationMs = 2500 });
}

/// <summary>The Windows popup menu (works above a native window, unlike an Avalonia popup).</summary>
[SupportedOSPlatform("windows")]
internal static class FrameMenu
{
    private const uint MF_STRING = 0x0000;
    private const uint TPM_RIGHTBUTTON = 0x0002;
    private const uint TPM_RETURNCMD = 0x0100;
    private const uint WM_NULL = 0x0000;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X, Y;
    }

    [DllImport("user32.dll")] private static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool AppendMenuW(IntPtr menu, uint flags, UIntPtr id, string? text);
    [DllImport("user32.dll")] private static extern int TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr hwnd, IntPtr tpm);
    [DllImport("user32.dll")] private static extern bool DestroyMenu(IntPtr menu);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT point);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool PostMessageW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();

    /// <summary>The window that has the focus: the editor's, because the user just clicked in it.</summary>
    public static IntPtr ForegroundWindow() => GetForegroundWindow();

    /// <summary>Shows the items at the mouse and returns the id of the chosen one (0: none). Ids must be above 0.</summary>
    public static int Show(IntPtr owner, (int Id, string Text)[] items)
    {
        IntPtr menu = CreatePopupMenu();
        if (menu == IntPtr.Zero)
            return 0;
        try
        {
            foreach ((int id, string text) in items)
                AppendMenuW(menu, MF_STRING, (UIntPtr)(uint)id, text);

            GetCursorPos(out POINT p);
            SetForegroundWindow(owner); // without it the menu does not close when the user clicks elsewhere
            int chosen = TrackPopupMenuEx(menu, TPM_RETURNCMD | TPM_RIGHTBUTTON, p.X, p.Y, owner, IntPtr.Zero);
            PostMessageW(owner, WM_NULL, IntPtr.Zero, IntPtr.Zero);
            return chosen;
        }
        finally
        {
            DestroyMenu(menu);
        }
    }
}

/// <summary>An image on the Windows clipboard: as a bitmap (CF_DIB, what Paint, Office, Photoshop... paste) and as PNG (what browsers, Discord, Slack... prefer).</summary>
[SupportedOSPlatform("windows")]
internal static class ViewerClipboard
{
    private const uint CF_DIB = 8;
    private const uint GMEM_MOVEABLE = 0x0002;

    [DllImport("user32.dll", SetLastError = true)] private static extern bool OpenClipboard(IntPtr owner);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool CloseClipboard();
    [DllImport("user32.dll", SetLastError = true)] private static extern bool EmptyClipboard();
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetClipboardData(uint format, IntPtr memory);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern uint RegisterClipboardFormatW(string name);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalLock(IntPtr memory);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GlobalUnlock(IntPtr memory);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalFree(IntPtr memory);

    /// <summary><paramref name="bgra"/>: BGRA8, top row first, width * 4 bytes per row. Alpha is ignored (the canvas is opaque).</summary>
    public static bool SetImage(IntPtr owner, byte[] bgra, int width, int height, out string? error)
    {
        error = null;
        IntPtr dib = IntPtr.Zero;
        IntPtr pngMemory = IntPtr.Zero;
        try
        {
            dib = MakeDib(bgra, width, height);
            pngMemory = MakeGlobal(EncodePng(bgra, width, height));

            bool opened = false;
            for (int attempt = 0; attempt < 10 && !opened; attempt++)
            {
                opened = OpenClipboard(owner);
                if (!opened)
                    System.Threading.Thread.Sleep(20); // another program holds it for a moment
            }
            if (!opened)
            {
                error = "the clipboard is in use by another program.";
                return false;
            }

            try
            {
                EmptyClipboard();
                // After a successful SetClipboardData the system owns the memory
                if (SetClipboardData(CF_DIB, dib) == IntPtr.Zero)
                {
                    error = "Windows refused the bitmap (error " + Marshal.GetLastWin32Error() + ").";
                    return false;
                }
                dib = IntPtr.Zero;

                uint pngFormat = RegisterClipboardFormatW("PNG");
                if (pngFormat != 0 && SetClipboardData(pngFormat, pngMemory) != IntPtr.Zero)
                    pngMemory = IntPtr.Zero; // the bitmap alone is on the clipboard otherwise: still useful
                return true;
            }
            finally
            {
                CloseClipboard();
            }
        }
        catch (Exception ex) when (ex is OutOfMemoryException or ArgumentException or IOException or InvalidOperationException)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            // whatever the clipboard did not take
            if (dib != IntPtr.Zero)
                GlobalFree(dib);
            if (pngMemory != IntPtr.Zero)
                GlobalFree(pngMemory);
        }
    }

    /// <summary>A BITMAPINFOHEADER and the pixels, bottom row first (the layout every program understands), in movable global memory.</summary>
    private static IntPtr MakeDib(byte[] bgra, int width, int height)
    {
        int rowBytes = width * 4;
        long size = 40 + (long)rowBytes * height;
        IntPtr handle = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)(ulong)size);
        if (handle == IntPtr.Zero)
            throw new OutOfMemoryException("Not enough memory for the picture.");

        IntPtr ptr = GlobalLock(handle);
        if (ptr == IntPtr.Zero)
        {
            GlobalFree(handle);
            throw new OutOfMemoryException("Not enough memory for the picture.");
        }

        try
        {
            byte[] header = new byte[40];
            BitConverter.TryWriteBytes(header.AsSpan(0), 40);          // biSize
            BitConverter.TryWriteBytes(header.AsSpan(4), width);       // biWidth
            BitConverter.TryWriteBytes(header.AsSpan(8), height);      // biHeight (positive: bottom-up)
            BitConverter.TryWriteBytes(header.AsSpan(12), (short)1);   // biPlanes
            BitConverter.TryWriteBytes(header.AsSpan(14), (short)32);  // biBitCount
            BitConverter.TryWriteBytes(header.AsSpan(20), rowBytes * height); // biSizeImage
            Marshal.Copy(header, 0, ptr, 40);

            byte[] row = new byte[rowBytes];
            for (int y = 0; y < height; y++)
            {
                Buffer.BlockCopy(bgra, (height - 1 - y) * rowBytes, row, 0, rowBytes);
                for (int i = 3; i < rowBytes; i += 4)
                    row[i] = 255;
                Marshal.Copy(row, 0, ptr + 40 + y * rowBytes, rowBytes);
            }
        }
        finally
        {
            GlobalUnlock(handle);
        }
        return handle;
    }

    private static IntPtr MakeGlobal(byte[] data)
    {
        IntPtr handle = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)(ulong)data.Length);
        if (handle == IntPtr.Zero)
            throw new OutOfMemoryException("Not enough memory for the picture.");
        IntPtr ptr = GlobalLock(handle);
        if (ptr == IntPtr.Zero)
        {
            GlobalFree(handle);
            throw new OutOfMemoryException("Not enough memory for the picture.");
        }
        Marshal.Copy(data, 0, ptr, data.Length);
        GlobalUnlock(handle);
        return handle;
    }

    // ---------------------------------------------------------------- PNG (RGB, 8 bit, no filter, deflate: small enough and needs no library)

    private static byte[] EncodePng(byte[] bgra, int width, int height)
    {
        int rowLength = 1 + width * 3;
        long rawSize = (long)rowLength * height;
        if (rawSize > int.MaxValue)
            throw new OutOfMemoryException("The picture is too big for a PNG.");

        byte[] raw = new byte[rawSize];
        for (int y = 0; y < height; y++)
        {
            int o = y * rowLength;
            raw[o++] = 0; // filter: none
            int i = y * width * 4;
            for (int x = 0; x < width; x++, i += 4)
            {
                raw[o++] = bgra[i + 2];
                raw[o++] = bgra[i + 1];
                raw[o++] = bgra[i];
            }
        }

        using MemoryStream png = new();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        byte[] ihdr = new byte[13];
        WriteBigEndian(ihdr, 0, width);
        WriteBigEndian(ihdr, 4, height);
        ihdr[8] = 8;  // bit depth
        ihdr[9] = 2;  // colour type: RGB
        WriteChunk(png, "IHDR", ihdr);

        using (MemoryStream compressed = new())
        {
            using (ZLibStream z = new(compressed, CompressionLevel.Fastest, leaveOpen: true))
                z.Write(raw, 0, raw.Length);
            WriteChunk(png, "IDAT", compressed.ToArray());
        }

        WriteChunk(png, "IEND", []);
        return png.ToArray();
    }

    private static void WriteChunk(Stream s, string type, byte[] data)
    {
        byte[] length = new byte[4];
        WriteBigEndian(length, 0, data.Length);
        s.Write(length);

        byte[] typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
        s.Write(typeBytes);
        s.Write(data);

        uint crc = Crc32(typeBytes, 0xFFFFFFFFu);
        crc = Crc32(data, crc) ^ 0xFFFFFFFFu;
        byte[] crcBytes = new byte[4];
        WriteBigEndian(crcBytes, 0, (int)crc);
        s.Write(crcBytes);
    }

    private static void WriteBigEndian(byte[] b, int offset, int value)
    {
        b[offset] = (byte)(value >> 24);
        b[offset + 1] = (byte)(value >> 16);
        b[offset + 2] = (byte)(value >> 8);
        b[offset + 3] = (byte)value;
    }

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        uint[] table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }

    private static uint Crc32(byte[] data, uint crc)
    {
        foreach (byte b in data)
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }
}
