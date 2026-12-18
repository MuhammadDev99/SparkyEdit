namespace SparkyEdit.TimelinePanel.Features;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;
using SparkyEdit.Features;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

public class VeldridTimelineCanvas : TimelineCanvas
{
    private IntPtr _hwnd = IntPtr.Zero;
    private readonly TimelineLayout _layout = new();
    private VeldridTimelineRenderer? _renderer;

    // ⚡ Pixel-perfect bookkeeping: swapchain must always equal HWND client size
    private uint _lastPixelW;
    private uint _lastPixelH;

    public override float DpiScale => GetDpiScale();

    public VeldridTimelineCanvas(TimelineViewState? initialState = null)
        : base(initialState ?? CreatePlaceholderState())
    {
        ClipToBounds = true;

        // ⚡ Invalidate automatically once the control is loaded
        Loaded += (_, _) => Invalidate();
    }

    /// <summary>The media cache was rebuilt: the renderer forgets thumbnails / waveforms it found missing, then redraws.</summary>
    public void RefreshCachedMedia()
    {
        _renderer?.ForgetMissingMedia();
        Invalidate();
    }

    /// <summary>Temporary pictures (a drop's ghost clips) are gone: the renderer gives their thumbnail layers back.</summary>
    public void ReleaseMedia(IEnumerable<string> paths)
    {
        _renderer?.ReleaseThumbs(paths);
        Invalidate();
    }

    public override TimelineCanvasHit HitTest(float localX, float localY) =>
        _layout.HitTest(localX, localY, State);

    public override void GetClipsInRect(CanvasRect rect, List<Clip> results) =>
        _layout.GetClipsInRect(rect, results, State);

    public override float TrackIndexToLocalY(int trackIndex) =>
        _layout.TrackIndexToLocalY(trackIndex);

    public override int LocalYToTrackIndex(float localY) =>
        _layout.LocalYToTrackIndex(localY);

    // ================================================================
    // ⚡ PIXEL-PERFECT SIZING
    // ================================================================

    /// <summary>
    /// Returns the TRUE physical pixel size of the native HWND client area.
    /// Never trust Bounds × DPI math alone — Windows truncates/rounds independently.
    /// </summary>
    private (uint Width, uint Height) GetNativePixelSize()
    {
        if (_hwnd != IntPtr.Zero)
        {
            if (OperatingSystem.IsWindows() && GetClientRect(_hwnd, out RECT rect))
            {
                int w = rect.right - rect.left;
                int h = rect.bottom - rect.top;
                if (w > 0 && h > 0)
                    return ((uint)w, (uint)h);
            }
            else if (OperatingSystem.IsLinux())
            {
                if (_linuxPixelW > 0 && _linuxPixelH > 0)
                    return ((uint)_linuxPixelW, (uint)_linuxPixelH);
                if (SparkyEdit.Features.LinuxX11.TryGetWindowSize(_hwnd, out int lw, out int lh))
                {
                    _linuxPixelW = lw;
                    _linuxPixelH = lh;
                    return ((uint)lw, (uint)lh);
                }
            }
        }

        double dpi = DpiScale; // implicit float → double widening, no cast needed
        return (
            (uint)Math.Max(1, (int)Math.Round(Bounds.Width * dpi)),
            (uint)Math.Max(1, (int)Math.Round(Bounds.Height * dpi))
        );
    }

    /// <summary>
    /// Resizes the swapchain ONLY when the native pixel size actually changed.
    /// </summary>
    private void SyncSwapchainToNativeSize()
    {
        if (_renderer == null) return;

        var (w, h) = GetNativePixelSize();
        // Linux with an oversized window: the swap chain keeps the window's size, only the visible part follows the control (no resize while a panel is dragged)
        SparkyEdit.Features.LinuxRenderChild? child = _renderChild;
        var (sw, sh) = child != null ? child.AllocSize : (w, h);
        if (sw != _lastPixelW || sh != _lastPixelH)
        {
            long probe = SparkyEdit.Dev.DevProbe.Begin();
            _renderer.Resize(sw, sh);
            SparkyEdit.Dev.DevProbe.End("timeline.swapchain-resize", probe);
            _lastPixelW = sw;
            _lastPixelH = sh;
        }
        if (child != null)
            _renderer.SetVisibleSize(w, h);
    }

    /// <summary>Raised after every rendered frame (viewport size, scroll offsets and layout are up to date). Drives the scrollbars.</summary>
    public event Action? Rendered;

    private bool _renderQueued;
    private long _lastRenderTicks;
    private DispatcherTimer? _paceTimer;
    private int _linuxPixelW, _linuxPixelH;
    private static readonly int s_linuxMaxFps = InitLinuxMaxFps();

    private static int InitLinuxMaxFps()
    {
        if (!OperatingSystem.IsLinux())
            return 0;
        string? env = Environment.GetEnvironmentVariable("SPARKYEDIT_TIMELINE_MAX_FPS");
        // 60 was a ceiling under every display: on a 144 / 165 Hz monitor the timeline (scroll, playhead, drag) ran at 60 while the rest of the window ran at the display's rate.
        // Rendering is demand driven (Invalidate coalesces to one frame per request burst), so a high ceiling costs nothing while idle; it only stops a very fast input stream
        // from rendering more frames than any display shows. 0 = no cap.
        return int.TryParse(env, out int fps) && fps >= 0 ? fps : 240;
    }

    /// <summary>
    /// Coalesces render requests: a single input event can call Invalidate() several times
    /// (scroll + marquee + selection...). Only one frame is rendered, right after the handler returns.
    /// </summary>
    public override void Invalidate()
    {
        if (_renderQueued) return;
        _renderQueued = true;

        int maxFps = s_linuxMaxFps;
        if (maxFps > 0 && _lastRenderTicks != 0)
        {
            double minIntervalMs = 1000.0 / maxFps;
            double elapsedMs = System.Diagnostics.Stopwatch.GetElapsedTime(_lastRenderTicks).TotalMilliseconds;
            double remainingMs = minIntervalMs - elapsedMs;
            if (remainingMs >= 1.0)
            {
                _paceTimer ??= new DispatcherTimer(DispatcherPriority.Render);
                _paceTimer.Interval = TimeSpan.FromMilliseconds(remainingMs);
                _paceTimer.Tick -= OnPaceTimerTick;
                _paceTimer.Tick += OnPaceTimerTick;
                _paceTimer.Start();
                return;
            }
        }

        Dispatcher.UIThread.Post(() =>
        {
            _renderQueued = false;
            RenderNow();
        }, DispatcherPriority.Render);
    }

    private void OnPaceTimerTick(object? sender, EventArgs e)
    {
        _paceTimer?.Stop();
        _renderQueued = false;
        RenderNow();
    }

    /// <summary>Immediate, synchronous render (used for resize so a stale frame is never shown).</summary>
    private void RenderNow()
    {
        if (_hwnd == IntPtr.Zero || Bounds.Width <= 0 || Bounds.Height <= 0)
            return;

        _lastRenderTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        EnsureRenderer();
        if (_renderer == null)
            return;

        // ⚡ Lock GPU viewport to exact native pixels before every frame
        SyncSwapchainToNativeSize();

        // ⚡ Ensure viewport dimensions are synced with control bounds for shader & ruler
        State.ViewportWidth = (float)Bounds.Width;
        State.ViewportHeight = (float)Bounds.Height;

        _layout.Recompute(State);
        _renderer.Render(State, _layout, DpiScale);
        Rendered?.Invoke();
    }

    private void EnsureRenderer()
    {
        if (_hwnd == IntPtr.Zero || Bounds.Width <= 0 || Bounds.Height <= 0)
            return;

        var (w, h) = GetNativePixelSize();

        if (_renderer == null)
        {
            EnsureRenderChild();
            SparkyEdit.Features.LinuxRenderChild? child = _renderChild;
            var (sw, sh) = child != null ? child.AllocSize : (w, h);
            _renderer = new VeldridTimelineRenderer();
            _renderer.Initialize(child?.Xid ?? _hwnd, sw, sh, DpiScale);
            _renderer.WaveformDataLoaded += () => Dispatcher.UIThread.Post(() => Invalidate(), DispatcherPriority.Render);
            if (child != null)
                _renderer.SetVisibleSize(w, h);
            _lastPixelW = sw;
            _lastPixelH = sh;
        }
        else
        {
            SyncSwapchainToNativeSize();
        }
    }

    #region Avalonia NativeControlHost Lifecycle

    private TopLevel? _linuxTopLevel;
    private SparkyEdit.Features.LinuxRenderChild? _renderChild; // Linux: the oversized X window the swap chain presents into (see LinuxRenderChild); null = _hwnd itself

    /// <summary>Linux, before the renderer exists: the window its swap chain will belong to.</summary>
    private void EnsureRenderChild()
    {
        if (_renderChild != null || _renderer != null || !SparkyEdit.Features.LinuxRenderChild.Enabled || _hwnd == IntPtr.Zero || _linuxPixelW <= 0 || _linuxPixelH <= 0)
            return;
        (int capW, int capH) = SparkyEdit.Features.LinuxRenderChild.TopLevelPixels(this);
        _renderChild = SparkyEdit.Features.LinuxRenderChild.Create(_hwnd, _linuxPixelW, _linuxPixelH, capW, capH, timelineDiag: true);
    }
    private SettleRedraw? _settle; // repairs a first frame lost while the X11 window was still settling (see SettleRedraw)

    private void OnLinuxLayoutOrScaleChanged(object? sender, EventArgs e)
    {
        if (OperatingSystem.IsLinux() && _hwnd != IntPtr.Zero)
        {
            bool changed = SparkyEdit.Features.LinuxX11.SyncControlHost(this, _hwnd);
            if (changed || _linuxPixelW <= 0 || _linuxPixelH <= 0)
            {
                // The size we just gave the window needs no round trip to the X server (Xwayland: to the compositor); ask it only when we never set one
                if (SparkyEdit.Features.LinuxX11.TryGetLastHostSize(_hwnd, out int lw, out int lh)
                    || SparkyEdit.Features.LinuxX11.TryGetWindowSize(_hwnd, out lw, out lh))
                {
                    _linuxPixelW = lw;
                    _linuxPixelH = lh;
                }
            }
            if (_renderChild != null && _linuxPixelW > 0 && _linuxPixelH > 0)
            {
                (int capW, int capH) = SparkyEdit.Features.LinuxRenderChild.TopLevelPixels(this);
                if (_renderChild.Update(_linuxPixelW, _linuxPixelH, capW, capH))
                    changed = true; // outgrown (or the top level shrank): the swap chain follows in RenderNow
            }
            if (changed)
                _settle?.Kick(); // the window just moved / resized: the frames right after that can be lost

            // The window now has its new size and _linuxPixelW/H say so: this is the one moment a frame of the new size can be drawn. Draw it now, not through Invalidate():
            // that one waits for the frame-rate ceiling, so a panel being dragged showed every size a frame late. A renderer that does not exist yet is still created
            // through Invalidate (see OnSizeChanged: not on an unmapped surface).
            if (changed && _renderer != null)
            {
                using (SparkyEdit.Dev.Perf.PerfRecorder.Span("Timeline.ResizeRender")) // UI thread: swapchain resize + a full frame, once per layout step
                    RenderNow();
            }
            else if (changed || _renderer == null)
                Invalidate();
        }
    }

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        var handle = base.CreateNativeControlCore(parent);
        _hwnd = handle.Handle;

        if (OperatingSystem.IsWindows())
        {
            _wndProcDelegate = HookWndProc;
            _prevWndProc = SetWindowLongPtr(
                _hwnd,
                GWLP_WNDPROC,
                Marshal.GetFunctionPointerForDelegate(_wndProcDelegate)
            );

            // The cursor can change without any mouse message (e.g. Shift pressed / released): push it to the HWND
            CursorService.Instance.CursorChanged += OnServiceCursorChanged;
        }
        else if (OperatingSystem.IsLinux())
        {
            LayoutUpdated += OnLinuxLayoutOrScaleChanged;
            _linuxTopLevel = TopLevel.GetTopLevel(this);
            if (_linuxTopLevel != null)
                _linuxTopLevel.ScalingChanged += OnLinuxLayoutOrScaleChanged;
            SparkyEdit.Features.LinuxX11.SyncControlHost(this, _hwnd);
            if (SparkyEdit.Features.LinuxX11.TryGetWindowSize(_hwnd, out int lw, out int lh))
            {
                _linuxPixelW = lw;
                _linuxPixelH = lh;
            }
        }

        // The timeline is drawn on the GPU (TimelinePalette): redraw in the new colours when the light / dark theme changes
        global::SparkyEdit.Themes.ThemeColors.Changed += OnThemeChanged;

        // ⚡ Trigger first render immediately once the native HWND handle is created. On Linux the window is created again every time the
        // panel is re-parented (a dock operation) and the first frames can be drawn before it is mapped: a few more redraws repair that.
        Dispatcher.UIThread.Post(() => Invalidate(), DispatcherPriority.Loaded);
        if (OperatingSystem.IsLinux())
            (_settle ??= new SettleRedraw(Invalidate)).Kick();
        return handle;
    }

    private void OnThemeChanged() => Invalidate();

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        global::SparkyEdit.Themes.ThemeColors.Changed -= OnThemeChanged;

        if (OperatingSystem.IsWindows())
            CursorService.Instance.CursorChanged -= OnServiceCursorChanged;

        if (OperatingSystem.IsWindows() && _prevWndProc != IntPtr.Zero)
        {
            SetWindowLongPtr(_hwnd, GWLP_WNDPROC, _prevWndProc);
            _prevWndProc = IntPtr.Zero;
        }
        else if (OperatingSystem.IsLinux())
        {
            LayoutUpdated -= OnLinuxLayoutOrScaleChanged;
            if (_linuxTopLevel != null)
            {
                _linuxTopLevel.ScalingChanged -= OnLinuxLayoutOrScaleChanged;
                _linuxTopLevel = null;
            }
        }

        _paceTimer?.Stop();
        _paceTimer = null;
        _settle?.Cancel();
        _renderer?.Dispose();
        _renderer = null;
        _renderChild?.Destroy(); // after the renderer (and its swap chain) is gone
        _renderChild = null;
        _renderQueued = false;
        _lastPixelW = 0;
        _lastPixelH = 0;
        _linuxPixelW = 0;
        _linuxPixelH = 0;
        _hwnd = IntPtr.Zero;

        base.DestroyNativeControlCore(control);
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);

        if (_hwnd == IntPtr.Zero || e.NewSize.Width <= 0 || e.NewSize.Height <= 0)
            return;

        // OnSizeChanged can fire during the initial layout pass before the native window is shown/mapped;
        // deferring the first renderer creation via Invalidate() avoids initializing Vulkan on an unmapped surface.
        if (_renderer == null)
            Invalidate();
        else if (OperatingSystem.IsLinux())
            return; // the X window is not resized yet, so a frame drawn now is at the OLD size (a wasted frame, and a swapchain resize to nothing). OnLinuxLayoutOrScaleChanged runs right after this layout pass, resizes the window and draws the frame of the new size.
        else
            RenderNow();
    }

    #endregion

    #region Win32 Message Hook

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private WndProcDelegate? _wndProcDelegate;
    private IntPtr _prevWndProc = IntPtr.Zero;

    private const int GWLP_WNDPROC = -4;
    private const uint WM_MOUSEMOVE = 0x0200;
    private const uint WM_LBUTTONDOWN = 0x0201;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_LBUTTONDBLCLK = 0x0203;
    private const uint WM_RBUTTONDOWN = 0x0204;
    private const uint WM_RBUTTONUP = 0x0205;
    private const uint WM_RBUTTONDBLCLK = 0x0206;
    private const uint WM_MBUTTONDOWN = 0x0207;
    private const uint WM_MBUTTONUP = 0x0208;
    private const uint WM_MBUTTONDBLCLK = 0x0209;
    private const uint WM_MOUSEWHEEL = 0x020A;
    private const int MK_LBUTTON = 0x0001;
    private const int MK_RBUTTON = 0x0002;
    private const int MK_SHIFT = 0x0004;
    private const int MK_CONTROL = 0x0008;
    private const int MK_MBUTTON = 0x0010;
    private const int VK_MENU = 0x12;
    private const int VK_LWIN = 0x5B;
    private const int VK_RWIN = 0x5C;

    // Manual click counting (the native host window class has no CS_DBLCLKS)
    private long _lastClickTick;
    private MouseButton _lastClickButton;
    private Point _lastClickPos;
    private int _clickCount;
    private const uint WM_ERASEBKGND = 0x0014;
    private const uint WM_SETCURSOR = 0x0020;   // Windows asks the window under the pointer which cursor to show
    private const long HTCLIENT = 1;
    private const int IDC_ARROW = 32512;
    private const uint WM_SIZE = 0x0005;        // ⚡ NEW: live resize sync
    private const uint WM_DPICHANGED = 0x02E0;  // ⚡ NEW: monitor/DPI scale changes

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int left, top, right, bottom;
    }

    private float GetDpiScale()
    {
        if (OperatingSystem.IsWindows())
        {
            if (_hwnd == IntPtr.Zero)
                return 1.0f;
            uint dpi = GetDpiForWindow(_hwnd);
            return (dpi == 0 ? 1.0f : dpi / 96.0f) * (float)UiScale.Of(this); // x the interface scale: the layout size is in unscaled units
        }
        return (float)((TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0) * UiScale.Of(this));
    }

    private IntPtr HookWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_MOUSEMOVE)
        {
            float dpi = DpiScale;
            int rawX = (short)(lParam.ToInt64() & 0xFFFF);
            int rawY = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
            CursorLocalX = rawX / dpi;
            CursorLocalY = rawY / dpi;
            ForwardMouse(msg, wParam, lParam);
            // The hover handlers above may just have picked (or released) a cursor: show it right away
            TryApplyServiceCursor();
        }
        else if (msg == WM_SETCURSOR && (lParam.ToInt64() & 0xFFFF) == HTCLIENT)
        {
            // This HWND is a native child window, so Avalonia never sees the pointer here and TopLevel.Cursor has no
            // effect: answer the cursor request ourselves with whatever CursorService currently holds.
            if (TryApplyServiceCursor())
                return (IntPtr)1;
        }
        else if (msg is WM_LBUTTONDOWN or WM_LBUTTONUP or WM_LBUTTONDBLCLK
                     or WM_RBUTTONDOWN or WM_RBUTTONUP or WM_RBUTTONDBLCLK
                     or WM_MBUTTONDOWN or WM_MBUTTONUP or WM_MBUTTONDBLCLK
                     or WM_MOUSEWHEEL)
        {
            ForwardMouse(msg, wParam, lParam);
            // Wheel/buttons are fully handled by SparkyEdit's dispatcher; don't pass to the default proc
            if (msg == WM_MOUSEWHEEL) return IntPtr.Zero;
        }
        else if (msg == WM_ERASEBKGND)
        {
            // Prevent Windows from blanking out the DirectX swapchain
            return (IntPtr)1;
        }
        // ⚡ CRITICAL FIX: resize swapchain synchronously with the native HWND
        else if (msg == WM_SIZE)
        {
            int w = (short)(lParam.ToInt64() & 0xFFFF);
            int h = (short)((lParam.ToInt64() >> 16) & 0xFFFF);

            if (w > 0 && h > 0 && _renderer != null)
            {
                uint uw = (uint)w;
                uint uh = (uint)h;

                if (uw != _lastPixelW || uh != _lastPixelH)
                {
                    long probe = SparkyEdit.Dev.DevProbe.Begin();
                    _renderer.Resize(uw, uh);
                    SparkyEdit.Dev.DevProbe.End("timeline.swapchain-resize", probe);
                    _lastPixelW = uw;
                    _lastPixelH = uh;
                }

                Dispatcher.UIThread.Post(() => Invalidate(), DispatcherPriority.Render);
            }
        }
        // ⚡ Monitor / DPI scale changes: re-render at the new DPI
        else if (msg == WM_DPICHANGED)
        {
            Dispatcher.UIThread.Post(() => Invalidate(), DispatcherPriority.Render);
        }

        return CallWindowProc(_prevWndProc, hWnd, msg, wParam, lParam);
    }

    private bool _nativeCursorActive; // we have put a CursorService cursor on this HWND

    /// <summary>
    /// CursorService changed its cursor outside of a mouse message (keyboard modifier change, tool change, ...).
    /// Windows only asks for the cursor on WM_SETCURSOR / mouse move, so without this the new cursor would only show
    /// once the mouse moves. If the pointer is over the canvas, set it right now.
    /// </summary>
    private void OnServiceCursorChanged(SparkyEdit.Features.Cursors.Cursor? _)
    {
        if (_hwnd == IntPtr.Zero)
            return;

        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnServiceCursorChanged(null));
            return;
        }

        if (!GetCursorPos(out POINT screen) || WindowFromPoint(screen) != _hwnd)
            return;

        TryApplyServiceCursor();
    }

    /// <summary>
    /// Shows the cursor held by <see cref="CursorService"/> on the native canvas window.
    /// Returns true when a service cursor is set (the message is then fully handled).
    /// </summary>
    private bool TryApplyServiceCursor()
    {
        var current = CursorService.Instance.Current;
        if (current == null)
        {
            // The service released its cursor: go back to the normal arrow right away
            if (_nativeCursorActive)
            {
                _nativeCursorActive = false;
                NativeSetCursor(LoadCursorW(IntPtr.Zero, (IntPtr)IDC_ARROW));
            }
            return false;
        }

        // Every cursor of ours carries its own Windows cursor handle (see Cursor.NativeHandle)
        IntPtr handle = current.NativeHandle;
        if (handle == IntPtr.Zero)
            return false;

        NativeSetCursor(handle);
        _nativeCursorActive = true;
        return true;
    }

    /// <summary>
    /// The HWND child swallows Win32 mouse input, so Avalonia never raises pointer events for it.
    /// Translate the message into TopLevel-relative DIPs and feed it to the InputDispatcher.
    /// </summary>
    private void ForwardMouse(uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (TopLevel.GetTopLevel(this) is not { } top)
            return;

        long lp = lParam.ToInt64();
        int x = (short)(lp & 0xFFFF);
        int y = (short)((lp >> 16) & 0xFFFF);

        if (msg == WM_MOUSEWHEEL)
        {
            // WM_MOUSEWHEEL carries SCREEN coordinates
            var pt = new POINT { x = x, y = y };
            ScreenToClient(_hwnd, ref pt);
            x = pt.x;
            y = pt.y;
        }

        float dpi = DpiScale;
        var local = new Point(x / dpi, y / dpi);
        if (this.TranslatePoint(local, top) is not { } topPos)
            return;

        int flags = (int)(wParam.ToInt64() & 0xFFFF);
        var mods = Modifiers.None;
        if ((flags & MK_SHIFT) != 0) mods |= Modifiers.Shift;
        if ((flags & MK_CONTROL) != 0) mods |= Modifiers.Ctrl;
        if ((GetKeyState(VK_MENU) & 0x8000) != 0) mods |= Modifiers.Alt;
        if ((GetKeyState(VK_LWIN) & 0x8000) != 0 || (GetKeyState(VK_RWIN) & 0x8000) != 0) mods |= Modifiers.Meta;

        var dispatcher = InputDispatcher.Instance;

        switch (msg)
        {
            case WM_MOUSEMOVE:
                {
                    var held = (flags & MK_LBUTTON) != 0 ? MouseButton.Primary
                             : (flags & MK_RBUTTON) != 0 ? MouseButton.Secondary
                             : (flags & MK_MBUTTON) != 0 ? MouseButton.Middle
                             : MouseButton.None;
                    dispatcher.InjectMove(top, topPos, held, mods);
                    break;
                }

            case WM_LBUTTONDOWN or WM_LBUTTONDBLCLK:
                BeginNativePress(top, topPos, MouseButton.Primary, mods);
                break;
            case WM_RBUTTONDOWN or WM_RBUTTONDBLCLK:
                BeginNativePress(top, topPos, MouseButton.Secondary, mods);
                break;
            case WM_MBUTTONDOWN or WM_MBUTTONDBLCLK:
                BeginNativePress(top, topPos, MouseButton.Middle, mods);
                break;

            case WM_LBUTTONUP or WM_RBUTTONUP or WM_MBUTTONUP:
                dispatcher.InjectRelease(top, topPos, mods);
                // Release the mouse capture once every button is up
                if ((flags & (MK_LBUTTON | MK_RBUTTON | MK_MBUTTON)) == 0)
                    ReleaseCapture();
                break;

            case WM_MOUSEWHEEL:
                {
                    short wheel = (short)((wParam.ToInt64() >> 16) & 0xFFFF);
                    dispatcher.InjectWheel(top, topPos, mods, wheel / 120.0);
                    break;
                }
        }
    }

    private void BeginNativePress(TopLevel top, Point topPos, MouseButton button, Modifiers mods)
    {
        // Keep receiving WM_MOUSEMOVE / button-up even when the cursor leaves the HWND
        // (marquee drag past the canvas edge, auto-scroll, etc.)
        SetCapture(_hwnd);
        Focus(); // keep Avalonia keyboard focus so shortcuts (Escape, Delete, ...) still work

        long now = Environment.TickCount64;
        bool isRepeat = button == _lastClickButton
            && now - _lastClickTick <= GetDoubleClickTime()
            && Math.Abs(topPos.X - _lastClickPos.X) <= 4
            && Math.Abs(topPos.Y - _lastClickPos.Y) <= 4;
        _clickCount = isRepeat ? _clickCount + 1 : 1;
        _lastClickTick = now;
        _lastClickButton = button;
        _lastClickPos = topPos;

        InputDispatcher.Instance.InjectPress(top, topPos, button, mods, _clickCount);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int x, y;
    }

    [DllImport("user32.dll", EntryPoint = "SetCursor")]
    private static extern IntPtr NativeSetCursor(IntPtr hCursor);

    [DllImport("user32.dll", EntryPoint = "LoadCursorW")]
    private static extern IntPtr LoadCursorW(IntPtr hInstance, IntPtr lpCursorName);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCapture(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int nVirtKey);

    [DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT point);

    [DllImport("user32.dll")]
    private static extern bool ScreenToClient(IntPtr hWnd, ref POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll")]
    private static extern IntPtr CallWindowProc(
        IntPtr lpPrevWndFunc,
        IntPtr hWnd,
        uint msg,
        IntPtr wParam,
        IntPtr lParam
    );

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

    private static TimelineViewState CreatePlaceholderState() =>
        new()
        {
            Timeline = new Timeline { Id = 0, Name = "Placeholder" },
        };

    public void SetCaptureBackBuffer(bool enabled) => _renderer?.SetCaptureBackBuffer(enabled);

    public bool TryCopyBackBuffer(ref byte[]? bgra, out int width, out int height)
    {
        if (_renderer != null)
            return _renderer.TryCopyBackBuffer(ref bgra, out width, out height);
        width = height = 0;
        return false;
    }

    #endregion
}