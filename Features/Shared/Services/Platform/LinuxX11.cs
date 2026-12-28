namespace SparkyEdit.Features;

using Avalonia;
using System;
using System.Runtime.InteropServices;

/// <summary>Minimal libX11 helpers for Avalonia NativeControlHost surfaces on Linux X11.</summary>
internal static class LinuxX11
{
    private const string LibX11 = "libX11.so.6";
    private const string LibXrandr = "libXrandr.so.2";
    private const nuint RRDoubleScan = 0x20;
    private const nuint RRInterlace = 0x10;
    private static readonly object s_gate = new();
    private static readonly System.Collections.Generic.Dictionary<IntPtr, (int Px, int Py, int Pw, int Ph)> s_lastHostBounds = new();
    private static IntPtr s_display;
    private static bool s_hookedExit;

    public static IntPtr Display
    {
        get
        {
            if (!OperatingSystem.IsLinux())
                return IntPtr.Zero;
            lock (s_gate)
            {
                if (s_display == IntPtr.Zero)
                {
                    s_display = XOpenDisplay(IntPtr.Zero);
                    if (s_display != IntPtr.Zero && !s_hookedExit)
                    {
                        s_hookedExit = true;
                        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
                        {
                            lock (s_gate)
                            {
                                if (s_display != IntPtr.Zero)
                                {
                                    XCloseDisplay(s_display);
                                    s_display = IntPtr.Zero;
                                }
                            }
                        };
                    }
                }
                return s_display;
            }
        }
    }

    public static bool TryGetWindowSize(IntPtr windowXid, out int width, out int height)
    {
        width = 0;
        height = 0;
        IntPtr dpy = Display;
        if (dpy == IntPtr.Zero || windowXid == IntPtr.Zero)
            return false;
        lock (s_gate)
        {
            if (XGetGeometry(dpy, windowXid, out _, out _, out _, out uint w, out uint h, out _, out _) == 0)
                return false;
            width = (int)w;
            height = (int)h;
            return width > 0 && height > 0;
        }
    }

    public static bool TryGetWindowGeometry(IntPtr windowXid, out int x, out int y, out int width, out int height)
    {
        x = 0;
        y = 0;
        width = 0;
        height = 0;
        IntPtr dpy = Display;
        if (dpy == IntPtr.Zero || windowXid == IntPtr.Zero)
            return false;
        lock (s_gate)
        {
            if (XGetGeometry(dpy, windowXid, out _, out x, out y, out uint w, out uint h, out _, out _) == 0)
                return false;
            width = (int)w;
            height = (int)h;
            return width > 0 && height > 0;
        }
    }

    /// <summary>
    /// The size <see cref="SyncControlHost"/> last gave this child window. No X server round trip (unlike <see cref="TryGetWindowSize"/>): the layout handlers run on
    /// every layout pass, and a synchronous XGetGeometry there is a wait for the X server (Xwayland: for the compositor) that buys nothing when the size is our own.
    /// </summary>
    public static bool TryGetLastHostSize(IntPtr childXid, out int width, out int height)
    {
        lock (s_gate)
        {
            if (s_lastHostBounds.TryGetValue(childXid, out var b) && b.Pw > 0 && b.Ph > 0)
            {
                width = b.Pw;
                height = b.Ph;
                return true;
            }
        }
        width = height = 0;
        return false;
    }

    /// <summary>
    /// On Linux HiDPI, Avalonia's X11NativeControlHost can position and size the holder/child X11 windows
    /// in unscaled 1x coordinates. This moves and resizes both to the exact physical pixel bounds relative
    /// to the TopLevel window. Returns true if X11 window geometry was updated.
    /// </summary>
    public static bool SyncControlHost(Avalonia.Controls.Control host, IntPtr childXid, bool force = false)
    {
        if (!OperatingSystem.IsLinux() || childXid == IntPtr.Zero || !host.IsVisible)
            return false;

        if (host.Bounds.Width <= 0 || host.Bounds.Height <= 0)
            return false;

        Avalonia.Controls.TopLevel? topLevel = Avalonia.Controls.TopLevel.GetTopLevel(host);
        if (topLevel == null)
            return false;

        Avalonia.Point? origin = host.TranslatePoint(new Avalonia.Point(0, 0), topLevel);
        if (origin == null)
            return false;

        double scale = topLevel.RenderScaling;
        int px = (int)Math.Round(origin.Value.X * scale);
        int py = (int)Math.Round(origin.Value.Y * scale);
        // The origin above is already in window units (it includes the interface scale); the size is the layout size, so it needs the interface scale too
        double sizeScale = scale * SparkyEdit.Features.UiScale.Of(host);
        int pw = Math.Max(1, (int)Math.Round(host.Bounds.Width * sizeScale));
        int ph = Math.Max(1, (int)Math.Round(host.Bounds.Height * sizeScale));

        IntPtr dpy = Display;
        if (dpy == IntPtr.Zero)
            return false;

        lock (s_gate)
        {
            if (!force && s_lastHostBounds.TryGetValue(childXid, out var prev) && prev == (px, py, pw, ph))
                return false;

            IntPtr holder = IntPtr.Zero;
            IntPtr root = IntPtr.Zero;
            if (XQueryTree(dpy, childXid, out root, out holder, out IntPtr children, out _) != 0 && children != IntPtr.Zero)
                XFree(children);

            bool hasHolder = holder != IntPtr.Zero && holder != root;
            bool holderOk = !hasHolder || (XGetGeometry(dpy, holder, out _, out int hx, out int hy, out uint hw, out uint hh, out _, out _) != 0
                && hx == px && hy == py && hw == (uint)pw && hh == (uint)ph);
            bool childOk = XGetGeometry(dpy, childXid, out _, out int cx, out int cy, out uint cw, out uint ch, out _, out _) != 0
                && cx == 0 && cy == 0 && cw == (uint)pw && ch == (uint)ph;

            s_lastHostBounds[childXid] = (px, py, pw, ph);
            if (holderOk && childOk)
                return false;

            if (hasHolder)
                XMoveResizeWindow(dpy, holder, px, py, (uint)pw, (uint)ph);
            XMoveResizeWindow(dpy, childXid, 0, 0, (uint)pw, (uint)ph);
            XFlush(dpy);
            return true;
        }
    }

    public static IntPtr CreateHiddenWindow(int width, int height)
    {
        IntPtr dpy = Display;
        if (dpy == IntPtr.Zero)
            return IntPtr.Zero;
        lock (s_gate)
        {
            IntPtr root = XDefaultRootWindow(dpy);
            IntPtr win = XCreateSimpleWindow(dpy, root, 0, 0, (uint)Math.Max(1, width), (uint)Math.Max(1, height), 0, 0, 0);
            XFlush(dpy);
            return win;
        }
    }

    /// <summary>
    /// Marks an Avalonia window as a drag-and-drop overlay for the window manager, on the X window itself and before it is mapped: window type
    /// <c>_NET_WM_WINDOW_TYPE_DND</c> (never focused, never announced) and <c>WM_TRANSIENT_FOR</c> the owner (never an ownerless top-level window).
    /// Without it GNOME shows a "... is ready" notification each time the overlay is mapped. Call it before every Show and once more after it,
    /// because Avalonia rewrites the window type while it maps the window. Harmless when the window manager ignores it. UI thread.
    /// </summary>
    public static void PrepareOverlayWindow(IntPtr overlayXid, IntPtr ownerXid)
    {
        IntPtr dpy = Display;
        if (dpy == IntPtr.Zero || overlayXid == IntPtr.Zero)
            return;
        lock (s_gate)
        {
            IntPtr typeAtom = XInternAtom(dpy, "_NET_WM_WINDOW_TYPE", 0);
            IntPtr dndAtom = XInternAtom(dpy, "_NET_WM_WINDOW_TYPE_DND", 0);
            if (typeAtom != IntPtr.Zero && dndAtom != IntPtr.Zero)
            {
                // Format 32 data is an array of C longs (8 bytes on 64 bit); the window manager takes the first type it knows.
                IntPtr normalAtom = XInternAtom(dpy, "_NET_WM_WINDOW_TYPE_NORMAL", 0);
                nint[] types = [dndAtom, normalAtom];
                XChangeProperty(dpy, overlayXid, typeAtom, 4 /* XA_ATOM */, 32, 0 /* PropModeReplace */, types, types.Length);
            }
            if (ownerXid != IntPtr.Zero)
                XSetTransientForHint(dpy, overlayXid, ownerXid);
            XFlush(dpy);
        }
    }

    public static void DestroyWindow(IntPtr windowXid)
    {
        IntPtr dpy = Display;
        if (dpy != IntPtr.Zero && windowXid != IntPtr.Zero)
        {
            lock (s_gate)
            {
                s_lastHostBounds.Remove(windowXid);
                XDestroyWindow(dpy, windowXid);
                XFlush(dpy);
            }
        }
    }

    /// <summary>
    /// Reads what is on screen in a window, child windows included (so the native viewer is part of it), as BGRA with the top row first.
    /// Dev harness only (Dev/DevPanel): XGetImage is a round trip to the X server and copies the whole window.
    /// </summary>
    public static bool TryCaptureWindow(IntPtr windowXid, out byte[] bgra, out int width, out int height)
    {
        bgra = Array.Empty<byte>();
        width = 0;
        height = 0;
        IntPtr dpy = Display;
        if (dpy == IntPtr.Zero || windowXid == IntPtr.Zero || IntPtr.Size != 8)
            return false;

        lock (s_gate)
        {
            if (XGetGeometry(dpy, windowXid, out _, out _, out _, out uint w, out uint h, out _, out _) == 0 || w == 0 || h == 0)
                return false;

            IntPtr image = XGetImage(dpy, windowXid, 0, 0, w, h, unchecked((nuint)(-1)), 2 /* ZPixmap */);
            if (image == IntPtr.Zero)
                return false;
            try
            {
                // XImage (64 bit): width @0, height @4, data @16, bytes_per_line @44, bits_per_pixel @48
                int iw = Marshal.ReadInt32(image, 0), ih = Marshal.ReadInt32(image, 4);
                IntPtr data = Marshal.ReadIntPtr(image, 16);
                int stride = Marshal.ReadInt32(image, 44), bpp = Marshal.ReadInt32(image, 48);
                if (data == IntPtr.Zero || bpp != 32 || iw <= 0 || ih <= 0)
                    return false;

                var result = new byte[iw * ih * 4];
                for (int y = 0; y < ih; y++)
                    Marshal.Copy(data + y * stride, result, y * iw * 4, iw * 4);
                bgra = result;
                width = iw;
                height = ih;
                return true;
            }
            finally
            {
                XDestroyImage(image);
            }
        }
    }

    /// <summary>
    /// Window recorder for the dev harness: its own X connection, used from ONE thread only, so grabbing 60 times a second never waits for (or holds)
    /// the lock the UI thread uses for its X calls. Reads the window as it is on screen, child windows (the native viewer) included.
    /// </summary>
    internal sealed class WindowRecorder : IDisposable
    {
        private IntPtr _dpy;

        public WindowRecorder()
        {
            if (OperatingSystem.IsLinux())
                _dpy = XOpenDisplay(IntPtr.Zero);
        }

        public bool IsOpen => _dpy != IntPtr.Zero;

        public bool TryGetSize(IntPtr xid, out int width, out int height)
        {
            width = height = 0;
            if (_dpy == IntPtr.Zero || xid == IntPtr.Zero || XGetGeometry(_dpy, xid, out _, out _, out _, out uint w, out uint h, out _, out _) == 0)
                return false;
            width = (int)w;
            height = (int)h;
            return width > 0 && height > 0;
        }

        /// <summary>Copies the window's pixels (BGRA, top row first) into <paramref name="buffer"/> (at least width x height x 4 bytes).</summary>
        public bool TryGrab(IntPtr xid, byte[] buffer, out int width, out int height)
        {
            width = height = 0;
            if (IntPtr.Size != 8 || !TryGetSize(xid, out int w, out int h) || buffer.Length < w * h * 4)
                return false;

            IntPtr image = XGetImage(_dpy, xid, 0, 0, (uint)w, (uint)h, unchecked((nuint)(-1)), 2 /* ZPixmap */);
            if (image == IntPtr.Zero)
                return false;
            try
            {
                int iw = Marshal.ReadInt32(image, 0), ih = Marshal.ReadInt32(image, 4);
                IntPtr data = Marshal.ReadIntPtr(image, 16);
                int stride = Marshal.ReadInt32(image, 44), bpp = Marshal.ReadInt32(image, 48);
                if (data == IntPtr.Zero || bpp != 32 || iw <= 0 || ih <= 0 || iw * ih * 4 > buffer.Length)
                    return false;

                if (stride == iw * 4)
                    Marshal.Copy(data, buffer, 0, iw * ih * 4);
                else
                    for (int y = 0; y < ih; y++)
                        Marshal.Copy(data + y * stride, buffer, y * iw * 4, iw * 4);
                width = iw;
                height = ih;
                return true;
            }
            finally
            {
                XDestroyImage(image);
            }
        }

        public void Dispose()
        {
            if (_dpy != IntPtr.Zero)
            {
                XCloseDisplay(_dpy);
                _dpy = IntPtr.Zero;
            }
        }
    }

    public static void BlitBgra(IntPtr windowXid, int width, int height, byte[] bgraPixels)
    {
        IntPtr dpy = Display;
        if (dpy == IntPtr.Zero || windowXid == IntPtr.Zero || width <= 0 || height <= 0)
            return;

        lock (s_gate)
        {
            int screen = XDefaultScreen(dpy);
            IntPtr visual = XDefaultVisual(dpy, screen);
            int depth = XDefaultDepth(dpy, screen);
            IntPtr gc = XCreateGC(dpy, windowXid, 0, IntPtr.Zero);
            if (gc == IntPtr.Zero)
                return;

            var handle = GCHandle.Alloc(bgraPixels, GCHandleType.Pinned);
            IntPtr ximage = IntPtr.Zero;
            try
            {
                ximage = XCreateImage(dpy, visual, (uint)depth, 2 /* ZPixmap */, 0, handle.AddrOfPinnedObject(), (uint)width, (uint)height, 32, width * 4);
                if (ximage != IntPtr.Zero)
                {
                    XPutImage(dpy, windowXid, gc, ximage, 0, 0, 0, 0, (uint)width, (uint)height);
                    XFlush(dpy);
                }
            }
            finally
            {
                if (ximage != IntPtr.Zero)
                {
                    // Clear XImage->data before XDestroyImage so Xlib does not free() our pinned managed buffer.
                    Marshal.WriteIntPtr(ximage, IntPtr.Size == 8 ? 16 : 12, IntPtr.Zero);
                    XDestroyImage(ximage);
                }
                handle.Free();
                XFreeGC(dpy, gc);
            }
        }
    }

    [DllImport(LibX11)]
    private static extern IntPtr XOpenDisplay(IntPtr displayName);

    [DllImport(LibX11)]
    private static extern IntPtr XGetImage(IntPtr display, IntPtr d, int x, int y, uint width, uint height, nuint planeMask, int format);

    [DllImport(LibX11)]
    private static extern int XCloseDisplay(IntPtr display);

    [DllImport(LibX11)]
    private static extern IntPtr XDefaultRootWindow(IntPtr display);

    [DllImport(LibX11)]
    private static extern IntPtr XCreateSimpleWindow(IntPtr display, IntPtr parent, int x, int y, uint width, uint height, uint borderWidth, ulong border, ulong background);

    [DllImport(LibX11)]
    private static extern int XDestroyWindow(IntPtr display, IntPtr w);

    [DllImport(LibX11)]
    private static extern IntPtr XInternAtom(IntPtr display, [MarshalAs(UnmanagedType.LPStr)] string atomName, int onlyIfExists);

    [DllImport(LibX11)]
    private static extern int XChangeProperty(IntPtr display, IntPtr w, IntPtr property, IntPtr type, int format, int mode, nint[] data, int nelements);

    [DllImport(LibX11)]
    private static extern int XSetTransientForHint(IntPtr display, IntPtr w, IntPtr propWindow);

    [DllImport(LibX11)]
    private static extern int XFlush(IntPtr display);

    [DllImport(LibX11)]
    private static extern int XGetGeometry(IntPtr display, IntPtr d, out IntPtr root, out int x, out int y, out uint width, out uint height, out uint borderWidth, out uint depth);

    [DllImport(LibX11)]
    private static extern int XMoveResizeWindow(IntPtr display, IntPtr w, int x, int y, uint width, uint height);

    [DllImport(LibX11)]
    private static extern int XQueryTree(IntPtr display, IntPtr w, out IntPtr root, out IntPtr parent, out IntPtr children, out uint nchildren);

    [DllImport(LibX11)]
    private static extern int XFree(IntPtr data);

    [DllImport(LibX11)]
    private static extern int XDefaultScreen(IntPtr display);

    [DllImport(LibX11)]
    private static extern IntPtr XDefaultVisual(IntPtr display, int screenNumber);

    [DllImport(LibX11)]
    private static extern int XDefaultDepth(IntPtr display, int screenNumber);

    [DllImport(LibX11)]
    private static extern IntPtr XCreateGC(IntPtr display, IntPtr drawable, ulong valuemask, IntPtr values);

    [DllImport(LibX11)]
    private static extern int XFreeGC(IntPtr display, IntPtr gc);

    [DllImport(LibX11)]
    private static extern IntPtr XCreateImage(IntPtr display, IntPtr visual, uint depth, int format, int offset, IntPtr data, uint width, uint height, int bitmapPad, int bytesPerLine);

    [DllImport(LibX11)]
    private static extern int XPutImage(IntPtr display, IntPtr drawable, IntPtr gc, IntPtr image, int srcX, int srcY, int destX, int destY, uint width, uint height);

    [DllImport(LibX11)]
    private static extern int XDestroyImage(IntPtr ximage);

    [DllImport(LibX11)]
    private static extern int XTranslateCoordinates(IntPtr display, IntPtr srcWindow, IntPtr destWindow, int srcX, int srcY, out int destX, out int destY, out IntPtr child);

    [StructLayout(LayoutKind.Sequential)]
    private struct XRRModeInfo
    {
        public nuint Id;
        public uint Width;
        public uint Height;
        public nuint DotClock;
        public uint HSyncStart;
        public uint HSyncEnd;
        public uint HTotal;
        public uint HSkew;
        public uint VSyncStart;
        public uint VSyncEnd;
        public uint VTotal;
        public IntPtr Name;
        public uint NameLength;
        public nuint ModeFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XRRScreenResources
    {
        public nuint Timestamp;
        public nuint ConfigTimestamp;
        public int Ncrtc;
        public IntPtr Crtcs;
        public int Noutput;
        public IntPtr Outputs;
        public int Nmode;
        public IntPtr Modes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XRRCrtcInfo
    {
        public nuint Timestamp;
        public int X;
        public int Y;
        public uint Width;
        public uint Height;
        public nuint Mode;
        public ushort Rotation;
        public int Noutput;
        public IntPtr Outputs;
        public ushort Rotations;
        public int Npossible;
        public IntPtr Possible;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XRROutputInfo
    {
        public nuint Timestamp;
        public nuint Crtc;
        public IntPtr Name;
        public int NameLen;
        public nuint MmWidth;
        public nuint MmHeight;
        public ushort Connection;
        public ushort SubpixelOrder;
        public int Ncrtc;
        public IntPtr Crtcs;
        public int Nclone;
        public IntPtr Clones;
        public int Nmode;
        public int Npreferred;
        public IntPtr Modes;
    }

    [DllImport(LibXrandr)]
    private static extern IntPtr XRRGetScreenResourcesCurrent(IntPtr display, IntPtr window);

    [DllImport(LibXrandr)]
    private static extern void XRRFreeScreenResources(IntPtr resources);

    [DllImport(LibXrandr)]
    private static extern IntPtr XRRGetCrtcInfo(IntPtr display, IntPtr resources, nuint crtc);

    [DllImport(LibXrandr)]
    private static extern void XRRFreeCrtcInfo(IntPtr crtcInfo);

    [DllImport(LibXrandr)]
    private static extern nuint XRRGetOutputPrimary(IntPtr display, IntPtr window);

    [DllImport(LibXrandr)]
    private static extern IntPtr XRRGetOutputInfo(IntPtr display, IntPtr resources, nuint output);

    [DllImport(LibXrandr)]
    private static extern void XRRFreeOutputInfo(IntPtr outputInfo);

    private static double ModeRefreshHz(in XRRModeInfo mode)
    {
        if (mode.DotClock == 0 || mode.HTotal == 0 || mode.VTotal == 0)
            return 0;
        double vTotal = mode.VTotal;
        if ((mode.ModeFlags & RRDoubleScan) != 0)
            vTotal *= 2.0;
        if ((mode.ModeFlags & RRInterlace) != 0)
            vTotal /= 2.0;
        return (double)mode.DotClock / (mode.HTotal * vTotal);
    }

    /// <summary>
    /// Returns the refresh rate (Hz) of the monitor containing <paramref name="windowXid"/> via XRandR,
    /// falling back to the primary output or highest active CRTC when the window position is unavailable.
    /// </summary>
    public static bool TryGetMonitorRefreshRate(IntPtr windowXid, out double hz)
    {
        hz = 0;
        if (!OperatingSystem.IsLinux())
            return false;

        IntPtr dpy = Display;
        if (dpy == IntPtr.Zero)
            return false;

        try
        {
            lock (s_gate)
            {
                IntPtr root = XDefaultRootWindow(dpy);
                bool hasPoint = false;
                int rootX = 0, rootY = 0;
                if (windowXid != IntPtr.Zero
                    && XGetGeometry(dpy, windowXid, out _, out _, out _, out uint ww, out uint wh, out _, out _) != 0
                    && ww > 0 && wh > 0
                    && XTranslateCoordinates(dpy, windowXid, root, (int)(ww / 2), (int)(wh / 2), out rootX, out rootY, out _) != 0)
                {
                    hasPoint = true;
                }

                IntPtr resPtr = XRRGetScreenResourcesCurrent(dpy, root);
                if (resPtr == IntPtr.Zero)
                    return false;

                try
                {
                    XRRScreenResources res = Marshal.PtrToStructure<XRRScreenResources>(resPtr);
                    if (res.Nmode <= 0 || res.Modes == IntPtr.Zero || res.Ncrtc <= 0 || res.Crtcs == IntPtr.Zero)
                        return false;

                    int modeSize = Marshal.SizeOf<XRRModeInfo>();
                    double FindModeRate(nuint modeId)
                    {
                        if (modeId == 0)
                            return 0;
                        for (int i = 0; i < res.Nmode; i++)
                        {
                            XRRModeInfo m = Marshal.PtrToStructure<XRRModeInfo>(res.Modes + i * modeSize);
                            if (m.Id == modeId)
                                return ModeRefreshHz(in m);
                        }
                        return 0;
                    }

                    double primaryHz = 0;
                    nuint primaryOutput = XRRGetOutputPrimary(dpy, root);
                    if (primaryOutput != 0)
                    {
                        IntPtr outPtr = XRRGetOutputInfo(dpy, resPtr, primaryOutput);
                        if (outPtr != IntPtr.Zero)
                        {
                            try
                            {
                                XRROutputInfo outInfo = Marshal.PtrToStructure<XRROutputInfo>(outPtr);
                                if (outInfo.Crtc != 0)
                                {
                                    IntPtr crtcPtr = XRRGetCrtcInfo(dpy, resPtr, outInfo.Crtc);
                                    if (crtcPtr != IntPtr.Zero)
                                    {
                                        try
                                        {
                                            XRRCrtcInfo crtc = Marshal.PtrToStructure<XRRCrtcInfo>(crtcPtr);
                                            primaryHz = FindModeRate(crtc.Mode);
                                        }
                                        finally { XRRFreeCrtcInfo(crtcPtr); }
                                    }
                                }
                            }
                            finally { XRRFreeOutputInfo(outPtr); }
                        }
                    }

                    double maxHz = 0;
                    for (int i = 0; i < res.Ncrtc; i++)
                    {
                        nuint crtcId = (nuint)Marshal.ReadIntPtr(res.Crtcs, i * IntPtr.Size);
                        if (crtcId == 0)
                            continue;
                        IntPtr crtcPtr = XRRGetCrtcInfo(dpy, resPtr, crtcId);
                        if (crtcPtr == IntPtr.Zero)
                            continue;
                        try
                        {
                            XRRCrtcInfo crtc = Marshal.PtrToStructure<XRRCrtcInfo>(crtcPtr);
                            if (crtc.Mode == 0 || crtc.Width == 0 || crtc.Height == 0)
                                continue;
                            double rate = FindModeRate(crtc.Mode);
                            if (rate <= 1)
                                continue;
                            if (rate > maxHz)
                                maxHz = rate;
                            if (hasPoint
                                && rootX >= crtc.X && rootX < crtc.X + (int)crtc.Width
                                && rootY >= crtc.Y && rootY < crtc.Y + (int)crtc.Height)
                            {
                                hz = rate;
                                return true;
                            }
                        }
                        finally { XRRFreeCrtcInfo(crtcPtr); }
                    }

                    if (primaryHz > 1)
                    {
                        hz = primaryHz;
                        return true;
                    }
                    if (maxHz > 1)
                    {
                        hz = maxHz;
                        return true;
                    }
                    return false;
                }
                finally
                {
                    XRRFreeScreenResources(resPtr);
                }
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }
}
