namespace SparkyEdit.SceneViewerPanel;

using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

/// <summary>
/// The refresh rate of the monitor a window is on (Hz). The Scene Viewer's "Cap frame rate" setting uses it to never draw faster than the monitor can show,
/// even when the display pacing (vsync / the desktop compositor) does not hold the loop back by itself.
/// </summary>
internal static class DisplayRefresh
{
    private const int EnumCurrentSettings = -1;
    private const uint MonitorDefaultToNearest = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoEx
    {
        public int Size;
        public Rect Monitor, Work;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
    }

    // DEVMODEW, display flavour (the union of the printer / display fields is the display one: position, orientation, fixed output)
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        public ushort SpecVersion, DriverVersion, Size, DriverExtra;
        public uint Fields;
        public int PositionX, PositionY;
        public uint DisplayOrientation, DisplayFixedOutput;
        public short Color, Duplex, YResolution, TtOption, Collate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string FormName;
        public ushort LogPixels;
        public uint BitsPerPel, PelsWidth, PelsHeight, DisplayFlags, DisplayFrequency;
        public uint IcmMethod, IcmIntent, MediaType, DitherType, Reserved1, Reserved2, PanningWidth, PanningHeight;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr monitor, ref MonitorInfoEx info);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsW(string? device, int mode, ref DevMode devMode);

    private static double s_cached;
    private static long s_cachedAt;

    /// <summary>The refresh rate (Hz) of the monitor the window is mostly on, or 0 when it cannot be told. Cached for a second (the pacer asks on every frame).</summary>
    public static double Hz(IntPtr hwnd)
    {
        long now = Environment.TickCount64;
        if (s_cached > 0 && now - s_cachedAt < 1000)
            return s_cached;
        double hz = Query(hwnd);
        s_cached = hz;
        s_cachedAt = now;
        return hz;
    }

    private static double Query(IntPtr hwnd)
    {
        if (OperatingSystem.IsLinux())
            return SparkyEdit.Features.LinuxX11.TryGetMonitorRefreshRate(hwnd, out double linuxHz) && linuxHz > 1 ? linuxHz : 60.0;
        if (!OperatingSystem.IsWindows())
            return 60.0;
        try
        {
            string? device = null;
            if (hwnd != IntPtr.Zero)
            {
                IntPtr monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
                MonitorInfoEx info = new() { Size = Marshal.SizeOf<MonitorInfoEx>(), Device = string.Empty };
                if (monitor != IntPtr.Zero && GetMonitorInfoW(monitor, ref info))
                    device = info.Device;
            }
            DevMode mode = new() { DeviceName = string.Empty, FormName = string.Empty, Size = (ushort)Marshal.SizeOf<DevMode>() };
            if (EnumDisplaySettingsW(device, EnumCurrentSettings, ref mode) && mode.DisplayFrequency > 1)
                return mode.DisplayFrequency; // (0 and 1 mean "the hardware's default": no number to cap to)
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or MarshalDirectiveException)
        {
        }
        return 0;
    }
}
