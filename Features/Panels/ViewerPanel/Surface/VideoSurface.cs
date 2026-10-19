namespace SparkyEdit.ViewerPanel;

using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;
using System.Collections.Generic;
using System.Diagnostics;
using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using SparkyEdit.PlaybackPipeline.FrameScheduling;
using SparkyEdit.PlaybackPipeline.GpuRendering;
using SparkyEdit.PlaybackPipeline.SceneComposition;

/// <summary>State of the GPU viewer surface.</summary>
public enum SurfaceState
{
    /// <summary>The native window does not exist yet (the control is not on screen).</summary>
    Pending,
    /// <summary>The renderer is running: pictures can be uploaded.</summary>
    Ready,
    /// <summary>The renderer could not be started (<see cref="VideoSurface.FailureReason"/> says why, e.g. VideoDecoder.dll or the GPU is missing).</summary>
    Failed,
}

/// <summary>A mouse position over the viewer's native window, in the window's own device pixels (origin top left), plus the Shift and Ctrl keys.</summary>
public readonly record struct SurfacePointer(float X, float Y, bool Shift, bool Ctrl = false, bool Alt = false);

/// <summary>
/// A native child window (like the timeline canvas) that shows decoded pictures through an <see cref="IPreviewRenderer"/>: the GPU textures of
/// <see cref="SparkyEdit.PlaybackPipeline.VideoAndImageDecoding.VideoDecoderService"/>, drawn without a copy.
/// Because it is a real window, Avalonia controls cannot be drawn over it: put text next to it, not on top. On-screen controls are therefore drawn
/// by the renderer itself (<see cref="SetOverlay"/>) and the mouse is read from the window directly (<see cref="OnPress"/> and friends).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class VideoSurface : NativeControlHost
{
    private IntPtr _hwnd = IntPtr.Zero;
    private IPreviewRenderer? _renderer;
    private uint _pixelW, _pixelH;

    public SurfaceState State { get; private set; } = SurfaceState.Pending;
    public string? FailureReason { get; private set; }

    /// <summary>Name of the backend that is drawing ("Diligent D3D11"); empty until the surface is ready.</summary>
    public string BackendName { get; private set; } = string.Empty;

    /// <summary>Name of the GPU that decodes (cached when the renderer starts, so the UI thread never has to ask the decoder service); empty until ready.</summary>
    public string DecoderName { get; private set; } = string.Empty;

    /// <summary>Raised on the UI thread when <see cref="State"/> changes.</summary>
    public event Action? StateChanged;

    // The renderer AND the video decoder share one D3D11 device and one immediate context (zero copy), so decoding a picture and drawing it
    // must never interleave with another thread's decode or draw. Every call into the renderer holds this lock, and so does the decoding that
    // feeds it (DecodeAndPresent). The thread that draws is the preview worker while scrubbing and the playback engine's presenter while playing
    // (PresenterOwns); the UI thread only takes the lock for a resize, a clear or tearing the window down. Nobody ever waits for another thread
    // to do something while holding it, so it cannot deadlock.
    private static readonly object _renderLock = new(); // ONE lock for every surface: the camera viewer and the scene viewer share the decoder's device and context
    private volatile bool _presenterOwns;

    /// <summary>
    /// True while the playback engine's presenter thread draws. The UI thread then leaves the swapchain alone (no resize, no draw): the presenter
    /// follows the window's size itself, so a resize never makes the UI thread wait for a Present.
    /// </summary>
    public bool PresenterOwns
    {
        get => _presenterOwns;
        set => _presenterOwns = value;
    }

    /// <summary>Size of the native window in device pixels (what the swap chain follows). (0, 0) while there is no window. Safe on any thread.</summary>
    public (int Width, int Height) PixelSize
    {
        get
        {
            IntPtr hwnd = _hwnd;
            if (hwnd != IntPtr.Zero && GetClientRect(hwnd, out RECT rect))
                return (Math.Max(0, rect.right - rect.left), Math.Max(0, rect.bottom - rect.top));
            return (0, 0);
        }
    }

    /// <summary>Device pixels per Avalonia unit of the window's monitor (1.0 at 96 dpi): on-screen controls scale their line widths with it.</summary>
    public float PixelScale
    {
        get
        {
            IntPtr hwnd = _hwnd;
            return hwnd != IntPtr.Zero && GetDpiForWindow(hwnd) is uint dpi and > 0 ? dpi / 96f : 1f;
        }
    }

    /// <summary>
    /// Sets the on-screen controls (see <see cref="IPreviewRenderer.SetOverlay"/>). It is drawn with the NEXT picture; call <see cref="RedrawOverlay"/>
    /// to show it on the picture that is already there. UI thread (waits for a frame that is being drawn right now).
    /// </summary>
    public void SetOverlay(IReadOnlyList<OverlayQuad> quads)
    {
        lock (_renderLock)
        {
            if (_renderer == null || State != SurfaceState.Ready)
                return;
            _renderer.SetOverlay(quads);
            _appliedOverlay = quads;
        }
    }

    // The overlay list the renderer holds right now (compared by reference: the viewer builds a new list whenever the controls change)
    private IReadOnlyList<OverlayQuad>? _appliedOverlay;

    /// <summary>True when the renderer already holds exactly this overlay list. No lock: safe to ask from the UI thread while a frame is drawn.</summary>
    public bool HoldsOverlay(IReadOnlyList<OverlayQuad> quads) => ReferenceEquals(Volatile.Read(ref _appliedOverlay), quads);

    private double _refreshHz;
    private long _refreshAt;

    /// <summary>Refresh rate of the monitor the viewer is on, in Hz (cached for a second or two). 240 when Windows does not say.</summary>
    public double RefreshRate
    {
        get
        {
            long now = Environment.TickCount64;
            if (_refreshHz > 0 && now - _refreshAt < 2000)
                return _refreshHz;

            double hz = 0;
            IntPtr hwnd = _hwnd;
            if (hwnd != IntPtr.Zero)
            {
                IntPtr dc = GetDC(hwnd);
                if (dc != IntPtr.Zero)
                {
                    hz = GetDeviceCaps(dc, VREFRESH);
                    ReleaseDC(hwnd, dc);
                }
            }

            _refreshHz = hz > 1 ? hz : 240; // 0 / 1 = "the display's default"
            _refreshAt = now;
            return _refreshHz;
        }
    }

    /// <summary>
    /// Draws the picture that is on screen again so a changed overlay shows up. Does nothing while the playback presenter draws (its next picture
    /// has the overlay). UI thread.
    /// </summary>
    public void RedrawOverlay()
    {
        if (_presenterOwns)
            return;

        lock (_renderLock)
        {
            if (_renderer == null || State != SurfaceState.Ready)
                return;
            SyncSize();
            _renderer.Redraw();
        }
    }

    /// <summary>
    /// Raised (on the drawing thread, inside the render lock, right after the picture was drawn) with what the camera viewer just showed: the scene and the
    /// pictures that were drawn. The scene viewer mirrors them. Null scene = the viewer was cleared. Handlers must only copy what they need.
    /// </summary>
    public static event Action<RenderScene?, IReadOnlyList<RenderItem>>? FramePresented;

    /// <summary>false for a surface that only mirrors (the scene viewer): its frames are not published.</summary>
    public bool PublishesFrames { get; set; } = true;

    /// <summary>Runs <paramref name="action"/> with the Diligent renderer under the render lock, after fitting the swap chain to the window. False when there is none (yet). UI thread.</summary>
    public bool WithRenderer(Action<DiligentRenderer> action)
    {
        lock (_renderLock)
        {
            if (_renderer is not DiligentRenderer diligent || State != SurfaceState.Ready)
                return false;
            SyncSize();
            action(diligent);
            return true;
        }
    }

    #region Mouse

    // The window is native, so Avalonia never sees the mouse over it: the window procedure below turns the Win32 messages into these callbacks.
    // They run on the UI thread. A press is only captured (so moves and the release keep arriving outside the window) when OnPress says it
    // wants it; otherwise the click goes on as before.

    /// <summary>The left button went down. Return true to take the mouse (capture) until the button is released.</summary>
    public Func<SurfacePointer, bool>? OnPress { get; set; }

    /// <summary>The mouse moved over the window, or (while captured) anywhere on screen.</summary>
    public Action<SurfacePointer>? OnMove { get; set; }

    /// <summary>The left button went up after a press that was captured.</summary>
    public Action<SurfacePointer>? OnRelease { get; set; }

    /// <summary>Something else took the mouse away during a captured press (another window, Alt+Tab...): treat it as a cancel.</summary>
    public Action? OnCaptureLost { get; set; }

    /// <summary>The right (1) or middle (2) button went down (true) / up (false). The surface captures the mouse between the two.</summary>
    public Action<int, bool, SurfacePointer>? OnButton { get; set; }

    /// <summary>The wheel turned: notches (positive = away from the user) and the mouse position in window pixels.</summary>
    public Action<float, SurfacePointer>? OnWheel { get; set; }

    private int _buttonCapture; // bit 1 = right, bit 2 = middle

    /// <summary>The mouse left the window (and is not captured).</summary>
    public Action? OnLeave { get; set; }

    /// <summary>Which mouse cursor the window shows (only touched while it is not <see cref="ViewerCursor.Arrow"/>).</summary>
    public ViewerCursor CursorShape { get; set; }

    /// <summary>true: show the four-arrow "move" cursor over the window. Shortcut for <see cref="CursorShape"/>.</summary>
    public bool MoveCursor
    {
        get => CursorShape == ViewerCursor.Move;
        set => CursorShape = value ? ViewerCursor.Move : ViewerCursor.Arrow;
    }

    /// <summary>Gives the mouse back (no callback). Use it when the thing the press started was cancelled some other way (Esc).</summary>
    public void EndCapture()
    {
        if (!_captured)
            return;
        _captured = false;
        ReleaseCapture();
    }

    private bool _captured;
    private bool _trackingLeave;

    private static SurfacePointer PointerOf(IntPtr wParam, IntPtr lParam)
    {
        long l = lParam.ToInt64();
        return new SurfacePointer((short)(l & 0xFFFF), (short)((l >> 16) & 0xFFFF), (wParam.ToInt64() & MK_SHIFT) != 0, (wParam.ToInt64() & MK_CONTROL) != 0, AltDown());
    }

    private static void Guard(Action action)
    {
        // This runs inside a window procedure: an exception would take the whole application down
        try
        {
            action();
        }
        catch (Exception ex)
        {
            Debug.WriteLine("Viewer mouse handler failed: " + ex);
        }
    }

    private bool _cursorIsMove;
    private ViewerCursor _lastMoveShape;

    // Only touches the cursor while the move cursor is wanted (and once more to put the arrow back), so other cursors keep working
    private void ApplyCursor()
    {
        if (CursorShape != ViewerCursor.Arrow)
        {
            IntPtr id = CursorShape switch
            {
                ViewerCursor.SizeNwSe => IDC_SIZENWSE,
                ViewerCursor.SizeNeSw => IDC_SIZENESW,
                ViewerCursor.SizeNs => IDC_SIZENS,
                ViewerCursor.SizeWe => IDC_SIZEWE,
                ViewerCursor.Rotate => IDC_HAND,
                _ => IDC_SIZEALL,
            };
            SetCursor(LoadCursor(IntPtr.Zero, id));
            _cursorIsMove = true;
        }
        else if (_cursorIsMove)
        {
            SetCursor(LoadCursor(IntPtr.Zero, IDC_ARROW));
            _cursorIsMove = false;
        }
    }

    #endregion

    /// <summary>Black. UI thread.</summary>
    public void Clear()
    {
        lock (_renderLock)
        {
            if (State != SurfaceState.Ready || _renderer == null)
                return;
            SyncSize();
            _renderer.Clear();
            if (PublishesFrames)
                FramePresented?.Invoke(null, Array.Empty<RenderItem>());
        }
    }

    /// <summary>
    /// WORKER / PRESENTER THREAD (never the UI thread: it follows the window size with GetClientRect, not Avalonia's Bounds).
    /// Decodes every layer of <paramref name="scene"/> and draws them, in ONE critical section: the decoded textures are borrowed from the decoder
    /// and shared with the renderer's device, so nothing else may decode or draw between the two steps.
    /// <paramref name="stillWanted"/> is asked after decoding and before drawing; when it says no (the plan changed meanwhile) nothing is drawn and
    /// false is returned. Also false when the renderer is gone. With no layer decoded the surface is cleared to black.
    /// </summary>
    public bool DecodeAndPresent(RenderScene scene, IReadOnlyList<LayerSource> sources, List<RenderItem> items, Func<bool>? stillWanted, out DecodeSummary summary, IReadOnlyList<OverlayQuad>? overlay = null)
    {
        lock (_renderLock)
        {
            summary = default;
            if (_renderer == null || State != SurfaceState.Ready)
                return false;

            summary = LayerDecoder.DecodeScene(scene, sources, items);
            if (stillWanted != null && !stillWanted())
                return false;

            // The on-screen controls of THIS picture, set here (inside the lock we already hold) instead of by the UI thread
            if (overlay != null && !ReferenceEquals(_appliedOverlay, overlay))
            {
                _renderer.SetOverlay(overlay);
                _appliedOverlay = overlay;
            }

            SyncSizeFromWindow();
            if (items.Count == 0)
                _renderer.Clear();
            else
                _renderer.Render(scene.CanvasWidth, scene.CanvasHeight, items, scene.Environment);
            if (PublishesFrames)
                FramePresented?.Invoke(scene, items);
            return true;
        }
    }

    /// <summary>Presenter thread: resizes the swapchain to the native window (GetClientRect is safe on any thread). Caller holds the lock.</summary>
    private void SyncSizeFromWindow()
    {
        IntPtr hwnd = _hwnd;
        if (_renderer == null || hwnd == IntPtr.Zero || !GetClientRect(hwnd, out RECT rect))
            return;
        int w = rect.right - rect.left;
        int h = rect.bottom - rect.top;
        if (w <= 0 || h <= 0 || ((uint)w == _pixelW && (uint)h == _pixelH))
            return;
        _renderer.Resize((uint)w, (uint)h);
        _pixelW = (uint)w;
        _pixelH = (uint)h;
    }

    private bool EnsureRenderer()
    {
        if (State == SurfaceState.Failed || _hwnd == IntPtr.Zero)
            return false;
        if (_renderer != null)
            return true;

        (uint w, uint h) = NativeSize();
        IPreviewRenderer renderer = CreateRenderer();
        try
        {
            renderer.Initialize(_hwnd, w, h);
        }
        catch (Exception ex)
        {
            // No fallback viewer: say why in the viewer's message strip (CameraViewerWindow shows FailureReason) instead of ending the application
            try { renderer.Dispose(); } catch { /* already failing */ }
            SparkyLogger.Log($"{renderer.Name} failed to start: {ex}", renderer.Name, "Viewer");
            SetState(SurfaceState.Failed, ex.Message);
            return false;
        }

        lock (_renderLock)
        {
            _renderer = renderer;
            _appliedOverlay = null;
            _pixelW = w;
            _pixelH = h;
        }
        BackendName = renderer.Name;
        DecoderName = SparkyEdit.PlaybackPipeline.VideoAndImageDecoding.VideoDecoderService.Instance.GpuName ?? string.Empty; // already started by the renderer: no wait
        SetState(SurfaceState.Ready, null);
        return true;
    }

    /// <summary>The one place that creates the renderer: Diligent on Direct3D 11, attached to the video decoder's device.</summary>
    private static IPreviewRenderer CreateRenderer() => new DiligentRenderer();

    private void SetState(SurfaceState state, string? reason)
    {
        State = state;
        FailureReason = reason;
        StateChanged?.Invoke();
    }

    private (uint Width, uint Height) NativeSize()
    {
        if (_hwnd != IntPtr.Zero && GetClientRect(_hwnd, out RECT rect))
        {
            int w = rect.right - rect.left;
            int h = rect.bottom - rect.top;
            if (w > 0 && h > 0)
                return ((uint)w, (uint)h);
        }

        double scale = _hwnd != IntPtr.Zero && GetDpiForWindow(_hwnd) is uint dpi and > 0 ? dpi / 96.0 : 1.0;
        return ((uint)Math.Max(1, (int)Math.Round(Bounds.Width * scale)), (uint)Math.Max(1, (int)Math.Round(Bounds.Height * scale)));
    }

    /// <summary>Keeps the swapchain exactly as big as the native window.</summary>
    private void SyncSize()
    {
        if (_renderer == null)
            return;
        (uint w, uint h) = NativeSize();
        if (w == _pixelW && h == _pixelH)
            return;
        _renderer.Resize(w, h);
        _pixelW = w;
        _pixelH = h;
    }

    #region Native window

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        IPlatformHandle handle = base.CreateNativeControlCore(parent);
        _hwnd = handle.Handle;

        _wndProcDelegate = HookWndProc;
        _prevWndProc = SetWindowLongPtr(_hwnd, GWLP_WNDPROC, Marshal.GetFunctionPointerForDelegate(_wndProcDelegate));

        // Start Direct3D as soon as the window exists, so the viewer can switch to the GPU path
        Dispatcher.UIThread.Post(() => EnsureRenderer(), DispatcherPriority.Loaded);
        return handle;
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        if (_prevWndProc != IntPtr.Zero)
        {
            SetWindowLongPtr(_hwnd, GWLP_WNDPROC, _prevWndProc);
            _prevWndProc = IntPtr.Zero;
        }

        _presenterOwns = false;
        _captured = false;
        _buttonCapture = 0;
        _wrapX = _wrapY = 0;
        _trackingLeave = false;
        lock (_renderLock) // waits for a frame the presenter is drawing right now; after this it sees no renderer and stops drawing
        {
            _renderer?.Dispose();
            _renderer = null;
            _appliedOverlay = null;
            _hwnd = IntPtr.Zero;
            _pixelW = _pixelH = 0;
        }
        BackendName = string.Empty;
        if (State == SurfaceState.Ready)
            State = SurfaceState.Pending;

        base.DestroyNativeControlCore(control);
    }

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private WndProcDelegate? _wndProcDelegate;
    private IntPtr _prevWndProc = IntPtr.Zero;

    private const int GWLP_WNDPROC = -4;
    private const uint WM_ERASEBKGND = 0x0014;
    private const uint WM_SIZE = 0x0005;
    private const uint WM_SETCURSOR = 0x0020;
    private const uint WM_MOUSEMOVE = 0x0200;
    private const uint WM_LBUTTONDOWN = 0x0201;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_CAPTURECHANGED = 0x0215;
    private const uint WM_RBUTTONDOWN = 0x0204;
    private const uint WM_RBUTTONUP = 0x0205;
    private const uint WM_MBUTTONDOWN = 0x0207;
    private const uint WM_MBUTTONUP = 0x0208;
    private const uint WM_MOUSEWHEEL = 0x020A;
    private const uint WM_MOUSELEAVE = 0x02A3;
    private const long MK_SHIFT = 0x0004;
    private const long MK_CONTROL = 0x0008;
    private const uint TME_LEAVE = 0x0002;
    private const int HTCLIENT = 1;
    private static readonly IntPtr IDC_ARROW = (IntPtr)32512;
    private static readonly IntPtr IDC_SIZEALL = (IntPtr)32646;
    private static readonly IntPtr IDC_SIZENWSE = (IntPtr)32642;
    private static readonly IntPtr IDC_SIZENESW = (IntPtr)32643;
    private static readonly IntPtr IDC_SIZENS = (IntPtr)32645;
    private static readonly IntPtr IDC_SIZEWE = (IntPtr)32644;
    private static readonly IntPtr IDC_HAND = (IntPtr)32649;

    private IntPtr HookWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_ERASEBKGND)
            return (IntPtr)1; // never let Windows blank the swapchain

        if (msg == WM_SIZE && !_presenterOwns)
        {
            // Resize with the window, then draw the current picture again so a resize never shows a stale or empty frame.
            // (While the presenter thread draws it picks the new size up itself before its next frame.)
            int w = (short)(lParam.ToInt64() & 0xFFFF);
            int h = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
            lock (_renderLock)
            {
                if (_renderer != null && w > 0 && h > 0 && ((uint)w != _pixelW || (uint)h != _pixelH))
                {
                    _renderer.Resize((uint)w, (uint)h);
                    _pixelW = (uint)w;
                    _pixelH = (uint)h;
                    _renderer.Redraw();
                }
            }
        }

        switch (msg)
        {
            case WM_LBUTTONDOWN:
                // The window is native, so Avalonia never sees this press: tell the app that the viewport owns the keyboard now (the shortcuts of
                // every other panel go quiet, see SparkyContext.FocusedPanel)
                Guard(() => SparkyContext.FocusedPanel = AppPanel.Viewport);
                if (OnPress is { } press)
                {
                    SurfacePointer pointer = PointerOf(wParam, lParam);
                    bool take = false;
                    Guard(() => take = press(pointer));
                    if (take)
                    {
                        _captured = true;
                        SetCapture(hWnd);
                        return IntPtr.Zero;
                    }
                }
                break;

            case WM_MOUSEMOVE:
                if (!_trackingLeave)
                {
                    TRACKMOUSEEVENT track = new() { cbSize = (uint)Marshal.SizeOf<TRACKMOUSEEVENT>(), dwFlags = TME_LEAVE, hwndTrack = hWnd };
                    _trackingLeave = TrackMouseEvent(ref track);
                }
                if (OnMove is { } move)
                {
                    SurfacePointer pointer = PointerOf(wParam, lParam);
                    if (_buttonCapture != 0)
                        pointer = WrapDrag(pointer);
                    Guard(() => move(pointer));
                    // WM_SETCURSOR already puts the cursor back after every move; only touch it here when the wanted shape changed
                    if (CursorShape != _lastMoveShape)
                    {
                        _lastMoveShape = CursorShape;
                        ApplyCursor();
                    }
                }
                break;

            case WM_LBUTTONUP:
                if (_captured)
                {
                    _captured = false;
                    if (_buttonCapture == 0) // a right / middle drag (orbit, pan) may still be going: it keeps the mouse
                        ReleaseCapture();
                    if (OnRelease is { } release)
                    {
                        SurfacePointer pointer = PointerOf(wParam, lParam);
                        Guard(() => release(pointer));
                    }
                    return IntPtr.Zero;
                }
                break;

            case WM_RBUTTONDOWN:
            case WM_MBUTTONDOWN:
                if (OnButton is { } buttonDown)
                {
                    int button = msg == WM_RBUTTONDOWN ? 1 : 2;
                    Guard(() => SparkyContext.FocusedPanel = AppPanel.Viewport);
                    SurfacePointer pointer = PointerOf(wParam, lParam);
                    _buttonCapture |= 1 << button;
                    SetCapture(hWnd);
                    Guard(() => buttonDown(button, true, pointer));
                    return IntPtr.Zero;
                }
                break;

            case WM_RBUTTONUP:
            case WM_MBUTTONUP:
                {
                    int button = msg == WM_RBUTTONUP ? 1 : 2;
                    if ((_buttonCapture & (1 << button)) != 0)
                    {
                        _buttonCapture &= ~(1 << button);
                        if (_buttonCapture == 0)
                            _wrapX = _wrapY = 0;
                        if (_buttonCapture == 0 && !_captured)
                            ReleaseCapture();
                        if (OnButton is { } buttonUp)
                        {
                            SurfacePointer pointer = PointerOf(wParam, lParam);
                            Guard(() => buttonUp(button, false, pointer));
                        }
                        return IntPtr.Zero;
                    }
                }
                break;

            case WM_MOUSEWHEEL:
                if (OnWheel is { } wheel)
                {
                    long wp = wParam.ToInt64();
                    float notches = (short)((wp >> 16) & 0xFFFF) / 120f;
                    long lp = lParam.ToInt64();
                    POINT pt = new() { x = (short)(lp & 0xFFFF), y = (short)((lp >> 16) & 0xFFFF) };
                    ScreenToClient(hWnd, ref pt); // the wheel message carries SCREEN coordinates
                    SurfacePointer pointer = new(pt.x, pt.y, (wp & MK_SHIFT) != 0, (wp & MK_CONTROL) != 0, AltDown());
                    Guard(() => wheel(notches, pointer));
                    return IntPtr.Zero;
                }
                break;

            case WM_CAPTURECHANGED:
                if (_buttonCapture != 0)
                {
                    int held = _buttonCapture;
                    _buttonCapture = 0;
                    _wrapX = _wrapY = 0;
                    if (OnButton is { } buttonLost)
                    {
                        for (int b = 1; b <= 2; b++)
                        {
                            if ((held & (1 << b)) != 0)
                            {
                                int which = b;
                                Guard(() => buttonLost(which, false, default));
                            }
                        }
                    }
                }
                if (_captured)
                {
                    _captured = false;
                    if (OnCaptureLost is { } lost)
                        Guard(lost);
                }
                break;

            case WM_MOUSELEAVE:
                _trackingLeave = false;
                if (!_captured && OnLeave is { } leave)
                    Guard(leave);
                break;

            case WM_SETCURSOR:
                if (CursorShape != ViewerCursor.Arrow && (lParam.ToInt64() & 0xFFFF) == HTCLIENT)
                {
                    ApplyCursor();
                    return (IntPtr)1;
                }
                break;
        }

        return CallWindowProc(_prevWndProc, hWnd, msg, wParam, lParam);
    }

    private int _wrapX, _wrapY; // how far the cursor was warped during the current right / middle drag (screen = client pixels)

    /// <summary>
    /// A right / middle drag (orbit, pan) must not stop when the cursor reaches the edge of the screen. At the edge the cursor jumps to the opposite side
    /// and the pointer positions handed to the app are shifted by the jump, so they carry on as if the cursor had kept going.
    /// </summary>
    private SurfacePointer WrapDrag(SurfacePointer p)
    {
        SurfacePointer reported = new(p.X + _wrapX, p.Y + _wrapY, p.Shift, p.Ctrl, p.Alt);
        if (!GetCursorPos(out POINT cur))
            return reported;
        IntPtr monitor = MonitorFromPoint(cur, 2 /* MONITOR_DEFAULTTONEAREST */);
        MONITORINFO info = new() { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info))
            return reported;

        const int edge = 1, inset = 4;
        int nx = cur.x, ny = cur.y;
        if (cur.x <= info.rcMonitor.left + edge)
            nx = info.rcMonitor.right - inset;
        else if (cur.x >= info.rcMonitor.right - 1 - edge)
            nx = info.rcMonitor.left + inset;
        if (cur.y <= info.rcMonitor.top + edge)
            ny = info.rcMonitor.bottom - inset;
        else if (cur.y >= info.rcMonitor.bottom - 1 - edge)
            ny = info.rcMonitor.top + inset;

        if ((nx != cur.x || ny != cur.y) && SetCursorPos(nx, ny))
        {
            _wrapX += cur.x - nx;
            _wrapY += cur.y - ny;
        }
        return reported;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor, rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int nVirtKey);

    /// <summary>Alt is not part of the mouse message flags: ask the keyboard state (Unity-style navigation: Alt + drag orbits / zooms).</summary>
    private static bool AltDown() => (GetKeyState(0x12 /* VK_MENU */) & 0x8000) != 0;

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [StructLayout(LayoutKind.Sequential)]
    private struct TRACKMOUSEEVENT
    {
        public uint cbSize;
        public uint dwFlags;
        public IntPtr hwndTrack;
        public uint dwHoverTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int x, y;
    }

    [DllImport("user32.dll")]
    private static extern bool ScreenToClient(IntPtr hWnd, ref POINT lpPoint);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int left, top, right, bottom;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll")]
    private static extern IntPtr CallWindowProc(IntPtr lpPrevWndFunc, IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    private const int VREFRESH = 116;

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern int GetDeviceCaps(IntPtr hdc, int index);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCapture(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr hCursor);

    [DllImport("user32.dll", EntryPoint = "LoadCursorW")]
    private static extern IntPtr LoadCursor(IntPtr hInstance, IntPtr lpCursorName);

    [DllImport("user32.dll")]
    private static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT lpEventTrack);

    #endregion
}
