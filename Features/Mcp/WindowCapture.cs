namespace SparkyEdit.Mcp;

using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Threading.Tasks;

/// <summary>
/// Screenshots of the editor's own windows (panels, timeline, dialogs) for the AI. Only windows of THIS process can be captured: it never looks at other programs.
/// PrintWindow draws the window even when something covers it, but the native video surface (a Direct3D swap chain) often comes out black; copying the screen shows it but needs the window in front.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WindowCapture
{
    // ---------------------------------------------------------------- Win32

    private delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public int biSize, biWidth, biHeight;
        public short biPlanes, biBitCount;
        public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
    }

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc proc, IntPtr lParam);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextW(IntPtr hwnd, StringBuilder text, int max);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int w, int h);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);
    [DllImport("gdi32.dll")] private static extern int GetDIBits(IntPtr hdc, IntPtr bmp, uint start, uint lines, byte[]? bits, ref BITMAPINFOHEADER info, uint usage);

    private const int SW_RESTORE = 9;
    private const uint PW_RENDERFULLCONTENT = 2;
    private const uint SRCCOPY = 0x00CC0020;
    private const uint CAPTUREBLT = 0x40000000;
    private const int MaxSide = 8192;

    private readonly record struct Win(IntPtr Handle, string Title, RECT Rect);

    private static List<Win> OwnWindows()
    {
        uint self = (uint)Environment.ProcessId;
        var found = new List<Win>();
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out uint pid);
            if (pid != self || !IsWindowVisible(h))
                return true;
            var title = new StringBuilder(256);
            GetWindowTextW(h, title, title.Capacity);
            if (title.Length == 0 || !GetWindowRect(h, out RECT r) || r.Right - r.Left < 40 || r.Bottom - r.Top < 40)
                return true;
            found.Add(new Win(h, title.ToString(), r));
            return true;
        }, IntPtr.Zero);
        return found;
    }

    // ---------------------------------------------------------------- public

    public static Task<string> ListAsync() => Task.Run(() =>
    {
        List<Win> windows = OwnWindows();
        if (windows.Count == 0)
            return "No editor window is visible.";
        var sb = new StringBuilder("Windows of the editor (use a part of the title for screenshot_window):\n");
        foreach (Win w in windows)
            sb.AppendLine($"- \"{w.Title}\"  {w.Rect.Right - w.Rect.Left}x{w.Rect.Bottom - w.Rect.Top} at ({w.Rect.Left}, {w.Rect.Top}){(IsIconic(w.Handle) ? " [minimized]" : string.Empty)}");
        return sb.ToString().TrimEnd();
    });

    /// <summary>The handle of the main editor window (asked on the UI thread), or zero.</summary>
    internal static IntPtr MainWindowHandle()
    {
        return Dispatcher.UIThread.Invoke(() =>
        {
            var desktop = Avalonia.Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
            return desktop?.MainWindow?.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        });
    }

    /// <summary>Finds a window of this process by part of its title (default: the main editor window). Null when there is none.</summary>
    private static IntPtr Find(string? titlePart, out string title, out string? problem)
    {
        title = string.Empty;
        problem = null;
        List<Win> windows = OwnWindows();

        if (string.IsNullOrWhiteSpace(titlePart))
        {
            IntPtr main = MainWindowHandle();
            foreach (Win w in windows)
            {
                if (w.Handle == main)
                {
                    title = w.Title;
                    return w.Handle;
                }
            }
            if (windows.Count == 0)
            {
                problem = "No editor window is visible.";
                return IntPtr.Zero;
            }
            title = windows[0].Title;
            return windows[0].Handle;
        }

        foreach (Win w in windows)
        {
            if (w.Title.Contains(titlePart, StringComparison.OrdinalIgnoreCase))
            {
                title = w.Title;
                return w.Handle;
            }
        }
        problem = $"No visible editor window has \"{titlePart}\" in its title. Use list_windows.";
        return IntPtr.Zero;
    }

    public static async Task<ShotResult> CaptureAsync(string? titlePart, int maxWidth, string method, bool bringToFront)
    {
        IntPtr hwnd = Find(titlePart, out string title, out string? problem);
        if (hwnd == IntPtr.Zero)
            return ShotResult.Fail(problem ?? "No window.");

        return await Task.Run(() =>
        {
            if (bringToFront)
            {
                if (IsIconic(hwnd))
                    ShowWindow(hwnd, SW_RESTORE);
                SetForegroundWindow(hwnd);
                System.Threading.Thread.Sleep(250);
            }

            if (IsIconic(hwnd))
                return ShotResult.Fail("The window is minimized. Pass bring_to_front: true.");
            if (!GetWindowRect(hwnd, out RECT rect))
                return ShotResult.Fail("The window's size could not be read.");

            int w = rect.Right - rect.Left, h = rect.Bottom - rect.Top;
            if (w <= 0 || h <= 0 || w > MaxSide || h > MaxSide)
                return ShotResult.Fail($"The window has an unusable size ({w}x{h}).");

            string used = method == "screen" ? "screen" : "print";
            byte[]? bgra = method == "screen" ? FromScreen(rect, w, h) : FromPrint(hwnd, w, h);
            if (bgra != null && method == "auto" && LooksBlack(bgra, w, h))
            {
                byte[]? screen = FromScreen(rect, w, h);
                if (screen != null && !LooksBlack(screen, w, h))
                {
                    bgra = screen;
                    used = "screen (print gave a black picture)";
                }
            }
            if (bgra == null)
                return ShotResult.Fail("The window could not be captured.");

            byte[] rgb = FrameCapture.BgraToRgb(bgra, w, h, Math.Min(maxWidth, w), out int outW, out int outH);
            byte[] png = Png.EncodeRgb(rgb, outW, outH);

            string text = string.Format(CultureInfo.InvariantCulture, "Window \"{0}\", {1}x{2}{3}, captured with {4}.", title, w, h, outW != w ? $" (shown at {outW}x{outH})" : string.Empty, used);
            if (used.StartsWith("screen", StringComparison.Ordinal))
                text += " (A screen copy also shows anything lying over the window.)";
            else if (LooksBlack(bgra, w, h))
                text += " The picture is black: try method screen with bring_to_front.";
            return new ShotResult(png, text, null);
        });
    }


    // ---------------------------------------------------------------- for the input tools

    /// <summary>True when the window that has the keyboard focus belongs to this process (input must never land in another program).</summary>
    internal static bool ForegroundIsOurs()
    {
        GetWindowThreadProcessId(GetForegroundWindow(), out uint pid);
        return pid == (uint)Environment.ProcessId;
    }

    /// <summary>
    /// Raises the window (default: the main editor window) and returns where it is on the screen. Fails when the window is not ours, is minimized and cannot be restored,
    /// or when Windows would not give it the focus (so a click or a key can never go to another program).
    /// </summary>
    internal static bool TryFocus(string? titlePart, out int left, out int top, out int width, out int height, out string? error)
    {
        left = top = width = height = 0;
        IntPtr hwnd = Find(titlePart, out _, out error);
        if (hwnd == IntPtr.Zero)
            return false;

        if (IsIconic(hwnd))
            ShowWindow(hwnd, SW_RESTORE);
        SetForegroundWindow(hwnd);
        for (int i = 0; i < 10 && !ForegroundIsOurs(); i++)
            System.Threading.Thread.Sleep(50);
        if (!ForegroundIsOurs())
        {
            error = "Windows would not bring the editor to the front (another program has the focus), so no input was sent.";
            return false;
        }
        if (!GetWindowRect(hwnd, out RECT r))
        {
            error = "The window's position could not be read.";
            return false;
        }
        left = r.Left;
        top = r.Top;
        width = r.Right - r.Left;
        height = r.Bottom - r.Top;
        return true;
    }

    // ---------------------------------------------------------------- capture back ends

    private static byte[]? FromPrint(IntPtr hwnd, int w, int h)
    {
        IntPtr screenDc = GetDC(IntPtr.Zero);
        IntPtr memDc = CreateCompatibleDC(screenDc);
        IntPtr bmp = CreateCompatibleBitmap(screenDc, w, h);
        IntPtr old = SelectObject(memDc, bmp);
        try
        {
            if (!PrintWindow(hwnd, memDc, PW_RENDERFULLCONTENT))
                return null;
            SelectObject(memDc, old);
            old = IntPtr.Zero; // GetDIBits needs the bitmap out of every DC
            return ReadBits(screenDc, bmp, w, h);
        }
        finally
        {
            if (old != IntPtr.Zero)
                SelectObject(memDc, old);
            DeleteObject(bmp);
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private static byte[]? FromScreen(RECT rect, int w, int h)
    {
        IntPtr screenDc = GetDC(IntPtr.Zero);
        IntPtr memDc = CreateCompatibleDC(screenDc);
        IntPtr bmp = CreateCompatibleBitmap(screenDc, w, h);
        IntPtr old = SelectObject(memDc, bmp);
        try
        {
            if (!BitBlt(memDc, 0, 0, w, h, screenDc, rect.Left, rect.Top, SRCCOPY | CAPTUREBLT))
                return null;
            SelectObject(memDc, old);
            old = IntPtr.Zero; // GetDIBits needs the bitmap out of every DC
            return ReadBits(screenDc, bmp, w, h);
        }
        finally
        {
            if (old != IntPtr.Zero)
                SelectObject(memDc, old);
            DeleteObject(bmp);
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    /// <summary>The bitmap as top-down 32 bit BGRA (the alpha byte is not meaningful and is ignored by the converter).</summary>
    private static byte[]? ReadBits(IntPtr dc, IntPtr bmp, int w, int h)
    {
        var info = new BITMAPINFOHEADER
        {
            biSize = Marshal.SizeOf<BITMAPINFOHEADER>(),
            biWidth = w,
            biHeight = -h, // negative: top row first
            biPlanes = 1,
            biBitCount = 32,
        };
        var bits = new byte[w * h * 4];
        int lines = GetDIBits(dc, bmp, 0, (uint)h, bits, ref info, 0);
        return lines == h ? bits : null;
    }

    /// <summary>True when (almost) every sampled pixel is black: a failed capture.</summary>
    private static bool LooksBlack(byte[] bgra, int w, int h)
    {
        int stepX = Math.Max(1, w / 40), stepY = Math.Max(1, h / 25);
        for (int y = 0; y < h; y += stepY)
        {
            for (int x = 0; x < w; x += stepX)
            {
                int i = (y * w + x) * 4;
                if (bgra[i] > 6 || bgra[i + 1] > 6 || bgra[i + 2] > 6)
                    return false;
            }
        }
        return true;
    }
}
