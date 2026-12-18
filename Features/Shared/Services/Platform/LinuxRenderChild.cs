namespace SparkyEdit.Features;

using System;
using System.Runtime.InteropServices;
using System.Threading;

/// <summary>
/// LINUX: an OVERSIZED X11 window that a GPU canvas (viewer, timeline) presents into, created as a child of the Avalonia NativeControlHost window.
/// <para>
/// Why: on X11 a Vulkan swap chain must have exactly the size of its window, and recreating it costs ~10 ms (the driver waits for the GPU). While a panel
/// splitter was dragged every layout step resized the window, so every step paid that wait (on the UI thread for the timeline, on the render thread
/// for the viewers): the UI ran at ~60-70 fps on a 165 Hz monitor, and the newly exposed strips showed black until the swap chain caught up.
/// </para>
/// <para>
/// Now this window is sized to cover the whole top-level window (or more), and the Avalonia window it lives in (sized to the control) clips it, as
/// X11 clips every child to its parent. The renderer draws only the top-left <i>visible</i> part. A splitter drag then only changes the clip: the swap
/// chain is not touched, and the area that a growing panel reveals already holds pixels of the last frame. The window is resized only when the
/// visible size outgrows it, or the top-level window shrinks a lot.
/// </para>
/// It selects no input events, so pointer events still go to the windows above it exactly as before. SPARKYEDIT_OVERSIZE_SURFACES=0 switches it off.
/// UI thread only, except <see cref="AllocSize"/> (any thread).
/// </summary>
internal sealed class LinuxRenderChild
{
    private const string LibX11 = "libX11.so.6";

    /// <summary>False when SPARKYEDIT_OVERSIZE_SURFACES=0 (or not Linux): canvases then present into the Avalonia window at its exact size, as before.</summary>
    public static readonly bool Enabled = OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("SPARKYEDIT_OVERSIZE_SURFACES") != "0";

    // EXPERIMENT ONLY (scrub GPU investigation): SPARKYEDIT_DIAG_TIMELINE_CHILD=WxH forces the TIMELINE's X window (= its swap chain) to a fixed small size, so a present
    // moves few pixels. The drawing is then clipped/wrong on purpose; only the GPU cost of the present is being measured. Remove when the investigation ends.
    public static readonly (int W, int H)? DiagForcedSize = ParseDiagSize(Environment.GetEnvironmentVariable("SPARKYEDIT_DIAG_TIMELINE_CHILD"));
    private bool _diagForced;

    private static (int, int)? ParseDiagSize(string? s)
    {
        if (string.IsNullOrEmpty(s)) return null;
        string[] p = s.Split('x');
        return p.Length == 2 && int.TryParse(p[0], out int w) && int.TryParse(p[1], out int h) && w > 0 && h > 0 ? (w, h) : null;
    }

    private long _alloc; // (width << 32) | height of the X window, read on the render thread
    private IntPtr _xid;

    /// <summary>The X window the swap chain belongs to.</summary>
    public IntPtr Xid => _xid;

    /// <summary>Size of the X window (= the swap chain size) in device pixels. Any thread.</summary>
    public (uint Width, uint Height) AllocSize
    {
        get
        {
            long v = Volatile.Read(ref _alloc);
            return ((uint)(v >> 32), (uint)(v & 0xFFFFFFFF));
        }
    }

    private LinuxRenderChild(IntPtr xid, int w, int h)
    {
        _xid = xid;
        Volatile.Write(ref _alloc, ((long)w << 32) | (uint)h);
    }

    /// <summary>Creates the window inside <paramref name="parentXid"/> (the NativeControlHost child), mapped, sized for <paramref name="visW"/> x <paramref name="visH"/>
    /// visible pixels and a top-level window of <paramref name="capW"/> x <paramref name="capH"/>. Null when switched off or X fails.</summary>
    public static LinuxRenderChild? Create(IntPtr parentXid, int visW, int visH, int capW, int capH, bool timelineDiag = false)
    {
        if (!Enabled || parentXid == IntPtr.Zero)
            return null;
        IntPtr dpy = LinuxX11.Display;
        if (dpy == IntPtr.Zero)
            return null;
        bool forced = timelineDiag && DiagForcedSize.HasValue;
        (int w, int h) = forced ? DiagForcedSize!.Value : Want(visW, visH, capW, capH);
        IntPtr xid = XCreateSimpleWindow(dpy, parentXid, 0, 0, (uint)w, (uint)h, 0, 0, 0);
        if (xid == IntPtr.Zero)
            return null;
        XSetWindowBackgroundPixmap(dpy, xid, IntPtr.Zero); // None: the X server never paints the window black before a frame lands (an exposed strip keeps the old pixels)
        XMapWindow(dpy, xid);
        XFlush(dpy);
        return new LinuxRenderChild(xid, w, h) { _diagForced = forced };
    }

    private static (int W, int H) Want(int visW, int visH, int capW, int capH)
    {
        // The whole top-level window: no splitter drag can make the control bigger than that. Unknown top level: some room to grow.
        int w = capW > 0 ? Math.Max(visW, capW) : visW + 512;
        int h = capH > 0 ? Math.Max(visH, capH) : visH + 512;
        return (Math.Clamp(w, 1, 16384), Math.Clamp(h, 1, 16384));
    }

    /// <summary>UI thread, after every layout change: resizes the X window when the visible part no longer fits or it is much larger than needed.
    /// True when it was resized (the swap chain must follow).</summary>
    public bool Update(int visW, int visH, int capW, int capH)
    {
        if (_xid == IntPtr.Zero || visW <= 0 || visH <= 0 || _diagForced)
            return false;
        (uint aw, uint ah) = AllocSize;
        (int ww, int wh) = Want(visW, visH, capW, capH);
        bool fits = aw >= visW && ah >= visH;
        bool tooBig = aw > ww + 256 || ah > wh + 256; // the top-level window shrank (un-maximised): give the memory back
        if (fits && !tooBig)
            return false;
        IntPtr dpy = LinuxX11.Display;
        if (dpy == IntPtr.Zero)
            return false;
        XResizeWindow(dpy, _xid, (uint)ww, (uint)wh);
        XFlush(dpy);
        Volatile.Write(ref _alloc, ((long)ww << 32) | (uint)wh);
        return true;
    }

    /// <summary>UI thread, after the renderer that presents into it is gone.</summary>
    public void Destroy()
    {
        IntPtr xid = _xid;
        _xid = IntPtr.Zero;
        IntPtr dpy = LinuxX11.Display;
        if (xid == IntPtr.Zero || dpy == IntPtr.Zero)
            return;
        XDestroyWindow(dpy, xid);
        XFlush(dpy);
    }

    /// <summary>Size of the top-level window of <paramref name="host"/> in device pixels; (0, 0) when unknown.</summary>
    public static (int W, int H) TopLevelPixels(Avalonia.Controls.Control host)
    {
        Avalonia.Controls.TopLevel? top = Avalonia.Controls.TopLevel.GetTopLevel(host);
        if (top == null)
            return (0, 0);
        double s = top.RenderScaling;
        return ((int)Math.Ceiling(top.ClientSize.Width * s), (int)Math.Ceiling(top.ClientSize.Height * s));
    }

    [DllImport(LibX11)]
    private static extern IntPtr XCreateSimpleWindow(IntPtr display, IntPtr parent, int x, int y, uint width, uint height, uint borderWidth, ulong border, ulong background);

    [DllImport(LibX11)]
    private static extern int XSetWindowBackgroundPixmap(IntPtr display, IntPtr w, IntPtr pixmap);

    [DllImport(LibX11)]
    private static extern int XMapWindow(IntPtr display, IntPtr w);

    [DllImport(LibX11)]
    private static extern int XResizeWindow(IntPtr display, IntPtr w, uint width, uint height);

    [DllImport(LibX11)]
    private static extern int XDestroyWindow(IntPtr display, IntPtr w);

    [DllImport(LibX11)]
    private static extern int XFlush(IntPtr display);
}
