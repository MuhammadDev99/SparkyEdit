namespace SparkyEdit.EffectControlsPanel;

using SparkyEdit.Features;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

// NATIVE HOST
//   The lanes are a Win32 child window with a Veldrid swapchain (like the timeline canvas). Windows delivers the mouse to that child, not to
//   Avalonia, so this file hooks its window procedure, turns the Win32 messages into plain values (point in DIPs, buttons, modifiers,
//   click count) and calls the Handle* methods of the input logic. It also runs the frame loop:
//     Invalidate()  ->  one coalesced RenderNow()  ->  KeyframeSceneBuilder fills the scene  ->  VeldridKeyframeRenderer draws it.
internal sealed partial class KeyframeLaneCanvas
{
    private IntPtr _hwnd = IntPtr.Zero;
    private IKeyframeRenderer? _renderer;
    private readonly KeyframeSceneBuilder _builder = new();
    private readonly KeyframeScene _scene = new();

    private uint _lastPixelW;
    private uint _lastPixelH;
    private bool _renderQueued;
    private bool _wantHandCursor;
    private bool _trackingLeave;
    private IPointer? _linuxCapturedPointer;
    private bool _lastLinuxHandCursor;

    /// <summary>The set of selected keys changed (raised a moment after the input event that changed it).</summary>
    public event Action? SelectionChanged;

    private int _lastSelCount = -1;
    private int _lastSelHash;

    private void CheckSelectionChanged()
    {
        int hash = 0;
        foreach (KeyRef k in _selected)
            hash ^= k.GetHashCode();
        if (_selected.Count == _lastSelCount && hash == _lastSelHash)
            return;
        _lastSelCount = _selected.Count;
        _lastSelHash = hash;
        Dispatcher.UIThread.Post(() => SelectionChanged?.Invoke(), DispatcherPriority.Input);
    }

    private void InitHost() => Loaded += (_, _) => Invalidate();

    private float DpiScale
    {
        get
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
    }

    // ---- frame loop ----

    /// <summary>Asks for a redraw. A single input event can call this several times: only one frame is rendered, right after the handler returns.</summary>
    public void Invalidate()
    {
        CheckSelectionChanged();
        if (_renderQueued)
            return;
        _renderQueued = true;
        Dispatcher.UIThread.Post(
            () =>
            {
                _renderQueued = false;
                RenderNow();
            },
            DispatcherPriority.Render
        );
    }

    private void RenderNow()
    {
        if (_hwnd == IntPtr.Zero || Bounds.Width <= 0 || Bounds.Height <= 0)
            return;

        if (OperatingSystem.IsLinux())
            SparkyEdit.Features.LinuxX11.SyncControlHost(this, _hwnd);

        EnsureRenderer();
        if (_renderer == null)
            return;

        SyncSwapchainToNativeSize();
        SyncSize();

        _builder.Build(_s, _scene);
        _renderer.Render(_scene, DpiScale);
    }

    private void EnsureRenderer()
    {
        if (_hwnd == IntPtr.Zero || Bounds.Width <= 0 || Bounds.Height <= 0)
            return;

        (uint w, uint h) = GetNativePixelSize();
        if (_renderer == null)
        {
            _renderer = new VeldridKeyframeRenderer();
            _renderer.Initialize(_hwnd, w, h, DpiScale);
            _lastPixelW = w;
            _lastPixelH = h;
        }
    }

    internal void SetCaptureBackBuffer(bool enable)
    {
        (_renderer as VeldridKeyframeRenderer)?.SetCaptureBackBuffer(enable);
        if (enable)
            Invalidate();
    }

    internal bool TryCopyBackBuffer(ref byte[]? dst, out int width, out int height)
    {
        if (_renderer is VeldridKeyframeRenderer r)
            return r.TryCopyBackBuffer(ref dst, out width, out height);
        width = 0;
        height = 0;
        return false;
    }

    /// <summary>The true physical size of the native window's client area (never trust Bounds x DPI alone: Windows rounds on its own).</summary>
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
            else if (OperatingSystem.IsLinux() && SparkyEdit.Features.LinuxX11.TryGetWindowSize(_hwnd, out int lw, out int lh))
            {
                return ((uint)lw, (uint)lh);
            }
        }

        double dpi = DpiScale;
        return ((uint)Math.Max(1, (int)Math.Round(Bounds.Width * dpi)), (uint)Math.Max(1, (int)Math.Round(Bounds.Height * dpi)));
    }

    private void SyncSwapchainToNativeSize()
    {
        if (_renderer == null)
            return;
        (uint w, uint h) = GetNativePixelSize();
        if (w == _lastPixelW && h == _lastPixelH)
            return;
        _renderer.Resize(w, h);
        _lastPixelW = w;
        _lastPixelH = h;
    }

    // ---- NativeControlHost lifecycle ----

    private TopLevel? _linuxTopLevel;
    private SparkyEdit.Features.SettleRedraw? _settle; // repairs a first frame lost while the X11 window was still settling

    private void OnLinuxLayoutOrScaleChanged(object? sender, EventArgs e)
    {
        if (!OperatingSystem.IsLinux() || _hwnd == IntPtr.Zero)
            return;

        bool moved = SparkyEdit.Features.LinuxX11.SyncControlHost(this, _hwnd);
        if (moved)
            _settle?.Kick();
        if (moved || _renderer == null)
            Invalidate();
    }

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        IPlatformHandle handle = base.CreateNativeControlCore(parent);
        _hwnd = handle.Handle;

        if (OperatingSystem.IsWindows())
        {
            _wndProcDelegate = HookWndProc;
            _prevWndProc = SetWindowLongPtr(_hwnd, GWLP_WNDPROC, Marshal.GetFunctionPointerForDelegate(_wndProcDelegate));
        }
        else if (OperatingSystem.IsLinux())
        {
            LayoutUpdated += OnLinuxLayoutOrScaleChanged;
            _linuxTopLevel = TopLevel.GetTopLevel(this);
            if (_linuxTopLevel != null)
                _linuxTopLevel.ScalingChanged += OnLinuxLayoutOrScaleChanged;
            SparkyEdit.Features.LinuxX11.SyncControlHost(this, _hwnd);
        }

        global::SparkyEdit.Themes.ThemeColors.Changed += OnThemeChanged; // the lanes are drawn on the GPU: redraw in the new colours
        Dispatcher.UIThread.Post(Invalidate, DispatcherPriority.Loaded);
        if (OperatingSystem.IsLinux())
            (_settle ??= new SparkyEdit.Features.SettleRedraw(Invalidate)).Kick();
        return handle;
    }

    private void OnThemeChanged() => Invalidate();

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        global::SparkyEdit.Themes.ThemeColors.Changed -= OnThemeChanged;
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

        _settle?.Cancel();
        _renderer?.Dispose();
        _renderer = null;
        _lastPixelW = 0;
        _lastPixelH = 0;
        _hwnd = IntPtr.Zero;

        base.DestroyNativeControlCore(control);
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        if (_hwnd == IntPtr.Zero || e.NewSize.Width <= 0 || e.NewSize.Height <= 0)
            return;
        RenderNow(); // synchronous: a resize never shows a stale frame
    }

    private void ReleaseMouse()
    {
        if (OperatingSystem.IsWindows())
            ReleaseCapture();
        else if (OperatingSystem.IsLinux())
        {
            _linuxCapturedPointer?.Capture(null);
            _linuxCapturedPointer = null;
        }
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (OperatingSystem.IsLinux())
            context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
    }

    private void ApplyLinuxCursor()
    {
        if (_wantHandCursor == _lastLinuxHandCursor)
            return;
        _lastLinuxHandCursor = _wantHandCursor;
        Cursor = _wantHandCursor ? new Cursor(StandardCursorType.Hand) : null;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (!OperatingSystem.IsLinux())
        {
            base.OnPointerPressed(e);
            return;
        }

        PointerUpdateKind kind = e.GetCurrentPoint(this).Properties.PointerUpdateKind;
        MouseButton? button = kind switch
        {
            PointerUpdateKind.LeftButtonPressed => MouseButton.Left,
            PointerUpdateKind.RightButtonPressed => MouseButton.Right,
            PointerUpdateKind.MiddleButtonPressed => MouseButton.Middle,
            _ => null,
        };
        if (button is not { } btn)
        {
            base.OnPointerPressed(e);
            return;
        }

        Focus();
        _linuxCapturedPointer = e.Pointer;
        e.Pointer.Capture(this);
        HandlePress(e.GetPosition(this), btn, e.KeyModifiers, e.ClickCount);
        ApplyLinuxCursor();
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        if (!OperatingSystem.IsLinux())
        {
            base.OnPointerMoved(e);
            return;
        }

        HandleMove(e.GetPosition(this), e.KeyModifiers);
        ApplyLinuxCursor();
        base.OnPointerMoved(e);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (!OperatingSystem.IsLinux())
        {
            base.OnPointerReleased(e);
            return;
        }

        PointerPointProperties props = e.GetCurrentPoint(this).Properties;
        if (props.PointerUpdateKind is PointerUpdateKind.LeftButtonReleased or PointerUpdateKind.RightButtonReleased or PointerUpdateKind.MiddleButtonReleased)
        {
            HandleRelease(e.KeyModifiers);
            if (!props.IsLeftButtonPressed && !props.IsRightButtonPressed && !props.IsMiddleButtonPressed)
            {
                _linuxCapturedPointer?.Capture(null);
                _linuxCapturedPointer = null;
            }
            ApplyLinuxCursor();
            e.Handled = true;
            return;
        }

        base.OnPointerReleased(e);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        if (!OperatingSystem.IsLinux())
        {
            base.OnPointerWheelChanged(e);
            return;
        }

        HandleWheel(e.GetPosition(this), e.Delta.X, e.Delta.Y, e.KeyModifiers);
        e.Handled = true;
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        if (!OperatingSystem.IsLinux())
        {
            base.OnPointerExited(e);
            return;
        }

        HandlePointerLeft();
        ApplyLinuxCursor();
        base.OnPointerExited(e);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        if (!OperatingSystem.IsLinux())
        {
            base.OnPointerCaptureLost(e);
            return;
        }

        _linuxCapturedPointer = null;
        HandleCaptureLost();
        ApplyLinuxCursor();
        base.OnPointerCaptureLost(e);
    }

    // ---- Win32 messages ----

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private WndProcDelegate? _wndProcDelegate;
    private IntPtr _prevWndProc = IntPtr.Zero;

    private const int GWLP_WNDPROC = -4;
    private const uint WM_SIZE = 0x0005;
    private const uint WM_ERASEBKGND = 0x0014;
    private const uint WM_SETCURSOR = 0x0020;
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
    private const uint WM_MOUSEHWHEEL = 0x020E;
    private const uint WM_CAPTURECHANGED = 0x0215;
    private const uint WM_MOUSELEAVE = 0x02A3;
    private const uint WM_DPICHANGED = 0x02E0;
    private const int MK_LBUTTON = 0x0001;
    private const int MK_RBUTTON = 0x0002;
    private const int MK_SHIFT = 0x0004;
    private const int MK_CONTROL = 0x0008;
    private const int MK_MBUTTON = 0x0010;
    private const int VK_MENU = 0x12;
    private const long HTCLIENT = 1;
    private const int IDC_ARROW = 32512;
    private const int IDC_HAND = 32649;
    private const uint TME_LEAVE = 0x00000002;

    // Manual click counting (the native window class has no CS_DBLCLKS)
    private long _lastClickTick;
    private MouseButton _lastClickButton;
    private POINT _lastClickPos;
    private int _clickCount;

    private IntPtr HookWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_MOUSEMOVE:
            {
                if (!_trackingLeave)
                {
                    var track = new TRACKMOUSEEVENT { cbSize = (uint)Marshal.SizeOf<TRACKMOUSEEVENT>(), dwFlags = TME_LEAVE, hwndTrack = _hwnd };
                    _trackingLeave = TrackMouseEvent(ref track);
                }
                HandleMove(LocalPoint(lParam), Mods(wParam));
                return CallWindowProc(_prevWndProc, hWnd, msg, wParam, lParam);
            }

            case WM_MOUSELEAVE:
                _trackingLeave = false;
                HandlePointerLeft();
                break;

            case WM_SETCURSOR when (lParam.ToInt64() & 0xFFFF) == HTCLIENT:
                NativeSetCursor(LoadCursorW(IntPtr.Zero, (IntPtr)(_wantHandCursor ? IDC_HAND : IDC_ARROW)));
                return (IntPtr)1;

            case WM_LBUTTONDOWN or WM_LBUTTONDBLCLK:
                BeginNativePress(lParam, wParam, MouseButton.Left);
                return IntPtr.Zero;
            case WM_RBUTTONDOWN or WM_RBUTTONDBLCLK:
                BeginNativePress(lParam, wParam, MouseButton.Right);
                return IntPtr.Zero;
            case WM_MBUTTONDOWN or WM_MBUTTONDBLCLK:
                BeginNativePress(lParam, wParam, MouseButton.Middle);
                return IntPtr.Zero;

            case WM_LBUTTONUP or WM_RBUTTONUP or WM_MBUTTONUP:
            {
                HandleRelease(Mods(wParam));
                // The capture is let go once every button is up
                int flags = (int)(wParam.ToInt64() & 0xFFFF);
                int still = flags & (MK_LBUTTON | MK_RBUTTON | MK_MBUTTON);
                int released = msg == WM_LBUTTONUP ? MK_LBUTTON : msg == WM_RBUTTONUP ? MK_RBUTTON : MK_MBUTTON;
                if ((still & ~released) == 0)
                    ReleaseCapture();
                return IntPtr.Zero;
            }

            case WM_MOUSEWHEEL or WM_MOUSEHWHEEL:
            {
                // Wheel messages carry SCREEN coordinates
                var pt = new POINT { x = (short)(lParam.ToInt64() & 0xFFFF), y = (short)((lParam.ToInt64() >> 16) & 0xFFFF) };
                ScreenToClient(_hwnd, ref pt);
                float dpi = DpiScale;
                short wheel = (short)((wParam.ToInt64() >> 16) & 0xFFFF);
                double notches = wheel / 120.0;
                var local = new Point(pt.x / dpi, pt.y / dpi);
                if (msg == WM_MOUSEWHEEL)
                    HandleWheel(local, 0, notches, Mods(wParam));
                else
                    HandleWheel(local, notches, 0, Mods(wParam));
                return IntPtr.Zero;
            }

            case WM_CAPTURECHANGED:
                // Another window took the capture mid-drag (a normal release lets go AFTER the drag has finished, so this is a no-op then)
                HandleCaptureLost();
                break;

            case WM_ERASEBKGND:
                return (IntPtr)1; // never blank the swapchain

            case WM_SIZE:
            {
                int w = (short)(lParam.ToInt64() & 0xFFFF);
                int h = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                if (w > 0 && h > 0 && _renderer != null)
                {
                    if ((uint)w != _lastPixelW || (uint)h != _lastPixelH)
                    {
                        _renderer.Resize((uint)w, (uint)h);
                        _lastPixelW = (uint)w;
                        _lastPixelH = (uint)h;
                    }
                    Dispatcher.UIThread.Post(Invalidate, DispatcherPriority.Render);
                }
                break;
            }

            case WM_DPICHANGED:
                Dispatcher.UIThread.Post(Invalidate, DispatcherPriority.Render);
                break;
        }

        return CallWindowProc(_prevWndProc, hWnd, msg, wParam, lParam);
    }

    private Point LocalPoint(IntPtr lParam)
    {
        long lp = lParam.ToInt64();
        float dpi = DpiScale;
        return new Point((short)(lp & 0xFFFF) / dpi, (short)((lp >> 16) & 0xFFFF) / dpi);
    }

    private static KeyModifiers Mods(IntPtr wParam)
    {
        int flags = (int)(wParam.ToInt64() & 0xFFFF);
        var mods = KeyModifiers.None;
        if ((flags & MK_SHIFT) != 0)
            mods |= KeyModifiers.Shift;
        if ((flags & MK_CONTROL) != 0)
            mods |= KeyModifiers.Control;
        if ((GetKeyState(VK_MENU) & 0x8000) != 0)
            mods |= KeyModifiers.Alt;
        return mods;
    }

    private void BeginNativePress(IntPtr lParam, IntPtr wParam, MouseButton button)
    {
        // Keep receiving moves and button-ups when the pointer leaves the window (marquee drag past the edge)
        SetCapture(_hwnd);
        Focus(); // keep Avalonia keyboard focus so Delete / Esc / Ctrl+A still work

        long lp = lParam.ToInt64();
        var raw = new POINT { x = (short)(lp & 0xFFFF), y = (short)((lp >> 16) & 0xFFFF) };
        long now = Environment.TickCount64;
        bool repeat = button == _lastClickButton
            && now - _lastClickTick <= GetDoubleClickTime()
            && Math.Abs(raw.x - _lastClickPos.x) <= 4
            && Math.Abs(raw.y - _lastClickPos.y) <= 4;
        _clickCount = repeat ? _clickCount + 1 : 1;
        _lastClickTick = now;
        _lastClickButton = button;
        _lastClickPos = raw;

        HandlePress(LocalPoint(lParam), button, Mods(wParam), _clickCount);
    }

    // ---- P/Invoke ----

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int x,
            y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int left,
            top,
            right,
            bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TRACKMOUSEEVENT
    {
        public uint cbSize;
        public uint dwFlags;
        public IntPtr hwndTrack;
        public uint dwHoverTime;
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
    private static extern bool ScreenToClient(IntPtr hWnd, ref POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT lpEventTrack);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll")]
    private static extern IntPtr CallWindowProc(IntPtr lpPrevWndFunc, IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
}
