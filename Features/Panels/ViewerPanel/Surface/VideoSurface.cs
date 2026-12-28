namespace SparkyEdit.ViewerPanel;

using SparkyEdit.Features;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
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

/// <summary>The outcome of <see cref="VideoSurface.RenderAndRead"/>.</summary>
public enum FrameReadResult
{
    Done,
    /// <summary>A still image of the frame is still loading: nothing was drawn, try again.</summary>
    ImagesLoading,
    Failed,
}

/// <summary>
/// A native child window (like the timeline canvas) that shows decoded pictures through an <see cref="IPreviewRenderer"/>: the GPU textures of
/// <see cref="SparkyEdit.PlaybackPipeline.VideoAndImageDecoding.VideoDecoderService"/>, drawn without a copy.
/// Because it is a real window, Avalonia controls cannot be drawn over it: put text next to it, not on top. On-screen controls are therefore drawn
/// by the renderer itself (<see cref="SetOverlay"/>) and the mouse is read from the window directly (<see cref="OnPress"/> and friends).
/// </summary>
public sealed class VideoSurface : NativeControlHost
{
    private IntPtr _hwnd = IntPtr.Zero;

    /// <summary>The native window the surface draws into (zero before it exists). For asking which monitor it is on.</summary>
    public IntPtr WindowHandle => _hwnd;
    private IPreviewRenderer? _renderer;
    private uint _pixelW, _pixelH;
    private volatile int _linuxPixelW, _linuxPixelH;
    private uint _swapW, _swapH; // size the swap chain was last given (render thread). Linux with a LinuxRenderChild: the oversized window, larger than _pixelW/_pixelH
    private SparkyEdit.Features.LinuxRenderChild? _renderChild; // Linux: the oversized X window the swap chain presents into (see LinuxRenderChild); null = _hwnd itself

    public SurfaceState State { get; private set; } = SurfaceState.Pending;
    public string? FailureReason { get; private set; }

    /// <summary>Name of the backend that is drawing ("Diligent D3D12" or "Diligent D3D11"); empty until the surface is ready.</summary>
    public string BackendName { get; private set; } = string.Empty;

    /// <summary>Name of the GPU that decodes (cached when the renderer starts, so the UI thread never has to ask the decoder service); empty until ready.</summary>
    private string _decoderDevice = string.Empty;
    /// <summary>The decoder line of the viewer's overlay: the LIVE state of every video being decoded (which ones are on NVDEC direct and which fell back), not a name fixed at start-up.</summary>
    public string DecoderName => SparkyEdit.PlaybackPipeline.VideoAndImageDecoding.VideoDecoderService.Instance.DecoderStatusText(_decoderDevice);

    /// <summary>Raised on the UI thread when <see cref="State"/> changes.</summary>
    public event Action? StateChanged;

    // ONE thread owns the GPU: RenderThread. Every call into the renderer, and the decoding that feeds it (DecodeAndPresent), runs there as one job, so there is no lock
    // any more and nothing ever waits for "the other viewer": the camera viewer's worker / presenter hand a whole frame to the render thread (Invoke), the UI thread hands
    // it state and never waits for a frame (Post), and the Scene Viewer's frames go through a latest-wins slot (SceneViewerPanelControl). The fields below that the
    // renderer touches (_renderer, _canvasBlank, _rendererOverlay, _pixelW/_pixelH) are only read or written on the render thread.
    private bool _canvasBlank = true; // what the canvas holds is NOT a finished picture (cleared / nothing drawn): Copy Frame then returns black. Render thread only.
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
            if (hwnd == IntPtr.Zero)
                return (0, 0);
            if (OperatingSystem.IsWindows() && GetClientRect(hwnd, out RECT rect))
                return (Math.Max(0, rect.right - rect.left), Math.Max(0, rect.bottom - rect.top));
            if (OperatingSystem.IsLinux())
            {
                int cw = _linuxPixelW, ch = _linuxPixelH;
                if (cw > 0 && ch > 0)
                    return (cw, ch);
                if (SparkyEdit.Features.LinuxX11.TryGetWindowSize(hwnd, out int w, out int h))
                {
                    _linuxPixelW = w;
                    _linuxPixelH = h;
                    return (w, h);
                }
            }
            return (0, 0);
        }
    }

    /// <summary>Device pixels per Avalonia unit of the window's monitor (1.0 at 96 dpi): on-screen controls scale their line widths with it.</summary>
    public float PixelScale
    {
        get
        {
            IntPtr hwnd = _hwnd;
            if (OperatingSystem.IsWindows())
                return (hwnd != IntPtr.Zero && GetDpiForWindow(hwnd) is uint dpi and > 0 ? dpi / 96f : 1f) * (float)UiScale.Of(this); // x the interface scale: the layout size is in unscaled units
            return (float)((TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0) * UiScale.Of(this));
        }
    }

    /// <summary>
    /// Sets the on-screen controls (see <see cref="IPreviewRenderer.SetOverlay"/>). It is drawn with the NEXT picture; call <see cref="RedrawOverlay"/>
    /// to show it on the picture that is already there. UI thread: returns at once, the render thread applies it.
    /// </summary>
    public void SetOverlay(IReadOnlyList<OverlayQuad> quads)
    {
        Volatile.Write(ref _appliedOverlay, quads);
        RenderThread.Post(ApplyWantedOverlay);
    }

    // Render thread: gives the renderer the newest overlay the viewer asked for (when it does not hold it yet)
    private void ApplyWantedOverlay()
    {
        IReadOnlyList<OverlayQuad>? wanted = Volatile.Read(ref _appliedOverlay);
        if (_renderer == null || State != SurfaceState.Ready || wanted == null || ReferenceEquals(_rendererOverlay, wanted))
            return;
        _renderer.SetOverlay(wanted);
        _rendererOverlay = wanted;
    }

    /// <summary>The viewer's zoom and pan (see <see cref="IPreviewRenderer.SetViewTransform"/>); shown with the next picture or <see cref="RedrawOverlay"/>. Returns at once.</summary>
    public void SetViewTransform(double zoom, double panX, double panY)
    {
        RenderThread.Post(() =>
        {
            if (_renderer == null || State != SurfaceState.Ready)
                return;
            _renderer.SetViewTransform(zoom, panX, panY);
        });
    }

    // The overlay list the viewer asked for last (compared by reference: the viewer builds a new list whenever the controls change). Any thread.
    private IReadOnlyList<OverlayQuad>? _appliedOverlay;
    // The overlay list the renderer really holds. Render thread only.
    private IReadOnlyList<OverlayQuad>? _rendererOverlay;

    /// <summary>True when this is the overlay list the viewer asked for last (the renderer gets it before its next draw). Safe to ask from any thread.</summary>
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
            if (OperatingSystem.IsLinux())
            {
                SparkyEdit.Features.LinuxX11.TryGetMonitorRefreshRate(hwnd, out hz);
            }
            else if (OperatingSystem.IsWindows() && hwnd != IntPtr.Zero)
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
    /// has the overlay). UI thread: returns at once; many calls before the render thread gets to it become one redraw.
    /// </summary>
    public void RedrawOverlay()
    {
        if (_presenterOwns)
            return;
        if (Interlocked.Exchange(ref _redrawQueued, 1) != 0)
            return;

        RenderThread.Post(() =>
        {
            Volatile.Write(ref _redrawQueued, 0);
            if (_renderer == null || State != SurfaceState.Ready)
                return;
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            using (SparkyEdit.Dev.Perf.PerfRecorder.Span("Viewer.RedrawOverlay"))
            {
                ApplyWantedOverlay();
                SyncSizeFromWindow();
                _renderer.Redraw();
            }
            SparkyEdit.Dev.Perf.PerfRecorder.Frame("Viewer.RedrawOverlay", System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
        });
    }

    private int _redrawQueued;

    /// <summary>
    /// Raised (on the drawing thread, inside the render lock, right after the picture was drawn) with what the camera viewer just showed: the scene and the
    /// pictures that were drawn. The scene viewer mirrors them. Null scene = the viewer was cleared. Handlers must only copy what they need.
    /// </summary>
    public static event Action<RenderScene?, IReadOnlyList<RenderItem>>? FramePresented;

    /// <summary>false for a surface that only mirrors (the scene viewer): its frames are not published.</summary>
    public bool PublishesFrames { get; set; } = true;

    /// <summary>Which panel owns keyboard focus when this surface is pressed.</summary>
    public AppPanel FocusPanel { get; set; } = AppPanel.Viewport;

    /// <summary>
    /// PLAYBACK ENGINE (any thread): uploads an imported 3D model to this viewer's renderer as its own small render thread job, ahead of the clip that draws it,
    /// so the scene change does not pay for the upload (vertex buffers + texture + mip chain) inside a frame. Not urgent: a frame waiting for the thread goes first.
    /// </summary>
    public void WarmModel(SparkyEdit.PlaybackPipeline.SceneComposition.ModelData model)
    {
        RenderThread.Invoke(() =>
        {
            if (_renderer is DiligentRenderer diligent && State == SurfaceState.Ready)
                diligent.WarmModel(model);
        }, urgent: false);
    }

    private static readonly List<VideoSurface> s_liveSurfaces = [];   // surfaces that have a renderer (registered in EnsureRenderer, removed when it is disposed)

    /// <summary>
    /// ANY THREAD, does not wait: uploads part of an imported model on the render thread for about <paramref name="budgetMs"/> ms (a slice), then calls <paramref name="done"/>
    /// on a pool thread with true when the model is fully resident, false when it needs another slice (or the renderer is not ready). Not urgent: queued behind the viewers' own frames.
    /// </summary>
    public void PostWarmModelStep(SparkyEdit.PlaybackPipeline.SceneComposition.ModelData target, double budgetMs, Action<bool> done)
    {
        RenderThread.Post(() =>
        {
            // EVERY viewer that has a renderer (camera viewer + Scene Viewer): each keeps its own GPU copy of a model and uploads it on its first draw otherwise, and both draw on this one render thread
            bool complete = true, any = false;
            try
            {
                VideoSurface[] all;
                lock (s_liveSurfaces)
                    all = [.. s_liveSurfaces];
                foreach (VideoSurface surface in all)
                {
                    if (surface._renderer is DiligentRenderer diligent && surface.State == SurfaceState.Ready)
                    {
                        any = true;
                        complete &= diligent.WarmModelStep(target, budgetMs);
                    }
                }
                if (!any)
                    complete = false;
            }
            catch (Exception ex)
            {
                SparkyLogger.Log("Warming a 3D model failed: " + ex.Message, "Renderer", HitchLog.Group);
                complete = true; // do not retry a model that throws
            }
            ThreadPool.QueueUserWorkItem(_ => done(complete));
        }, urgent: false);
    }

    /// <summary>Runs <paramref name="action"/> with the Diligent renderer on the render thread (and waits for it), after fitting the swap chain to the window. False when there is none (yet). UI thread.</summary>
    public bool WithRenderer(Action<DiligentRenderer> action)
    {
        return RenderThread.Invoke(() =>
        {
            if (_renderer is not DiligentRenderer diligent || State != SurfaceState.Ready)
                return false;
            SyncSizeFromWindow();
            action(diligent);
            return true;
        });
    }

    /// <summary>
    /// Runs <paramref name="action"/> with the Diligent renderer on the render thread WITHOUT waiting for it: the caller (the Scene Viewer's display callback on the UI
    /// thread) goes on at once. <paramref name="action"/> is not called when there is no renderer (yet); <paramref name="skipped"/> is then called instead. Both run on the render thread.
    /// </summary>
    public void PostToRenderer(Action<DiligentRenderer> action, Action? skipped = null)
    {
        RenderThread.Post(() =>
        {
            if (_renderer is not DiligentRenderer diligent || State != SurfaceState.Ready)
            {
                skipped?.Invoke();
                return;
            }
            SyncSizeFromWindow();
            ApplyWantedOverlay();
            action(diligent);
        });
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
        if (OperatingSystem.IsWindows())
            ReleaseCapture();
        else if (OperatingSystem.IsLinux() && _buttonCapture == 0)
        {
            _linuxCapturedPointer?.Capture(null);
            _linuxCapturedPointer = null;
        }
    }

    /// <summary>
    /// Takes the mouse WITHOUT a button being down (the Blender-style G / S / R transforms follow the mouse until a click): moves keep arriving even
    /// outside the window. The click that ends it is reported as a normal press (<see cref="OnPress"/>), so the owner calls <see cref="EndCapture"/> there.
    /// </summary>
    public void BeginCapture()
    {
        if (_captured || _hwnd == IntPtr.Zero)
            return;
        _captured = true;
        if (OperatingSystem.IsWindows())
            SetCapture(_hwnd);
        else if (OperatingSystem.IsLinux() && _lastLinuxPointer != null)
        {
            _linuxCapturedPointer = _lastLinuxPointer;
            _lastLinuxPointer.Capture(this);
        }
    }

    private bool _captured;
    private bool _trackingLeave;
    private IPointer? _linuxCapturedPointer;
    private IPointer? _lastLinuxPointer;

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

    private int _resizeQueued;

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
                ViewerCursor.Cross => IDC_CROSS,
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

    /// <summary>Black. UI thread: returns at once.</summary>
    public void Clear()
    {
        RenderThread.Post(() =>
        {
            if (State != SurfaceState.Ready || _renderer == null)
                return;
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            using (SparkyEdit.Dev.Perf.PerfRecorder.Span("Viewer.Clear"))
            {
                SyncSizeFromWindow();
                _renderer.Clear();
                _canvasBlank = true;
                if (PublishesFrames)
                    FramePresented?.Invoke(null, Array.Empty<RenderItem>());
            }
            SparkyEdit.Dev.Perf.PerfRecorder.Frame("Viewer.Clear", System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
        });
    }

    /// <summary>
    /// WORKER / PRESENTER THREAD (never the UI thread: it follows the window size with GetClientRect, not Avalonia's Bounds).
    /// Decodes every layer of <paramref name="scene"/> and draws them, as ONE render thread job: the decoded textures are borrowed from the decoder
    /// and shared with the renderer's device, so nothing else may decode or draw between the two steps. The caller waits for the job.
    /// <paramref name="stillWanted"/> is asked after decoding and before drawing; when it says no (the plan changed meanwhile) nothing is drawn and
    /// false is returned. Also false when the renderer is gone. With no layer decoded the surface is cleared to black.
    /// </summary>
    public bool DecodeAndPresent(RenderScene scene, IReadOnlyList<LayerSource> sources, List<RenderItem> items, Func<bool>? stillWanted, out DecodeSummary summary, IReadOnlyList<OverlayQuad>? overlay = null, bool asyncPresent = false)
    {
        long probeWaitFrom = LockProbe.On ? Stopwatch.GetTimestamp() : 0;
        DecodeSummary decoded = default;
        long hitchQueued = Stopwatch.GetTimestamp();
        long devQueued = SparkyEdit.Dev.DevProbe.Begin(); // dev benchmark only: where the time of one scrub frame goes (hop to the render thread / decode / draw + submit)
        double hitchQueueMs = 0, hitchDecodeMs = 0, hitchDrawMs = 0;
        bool result = RenderThread.Invoke(() =>
        {
            SparkyEdit.Dev.DevProbe.End("viewer.job-hop (worker -> render thread, until it runs)", devQueued);
            hitchQueueMs = HitchLog.Ms(hitchQueued);   // how long this job waited for the render thread (another job was running: Scene Viewer, an upload, a readback...)
            long hitchStart = Stopwatch.GetTimestamp();
            long devJobStart = SparkyEdit.Dev.DevProbe.Begin();
            long probeInside = LockProbe.On ? Stopwatch.GetTimestamp() : 0;
            decoded = default;
            if (_renderer == null || State != SurfaceState.Ready)
                return false;
            if (stillWanted != null && !stillWanted())
                return false; // the plan changed while this job waited for the render thread: do not decode for nothing

            // The preview worker (asyncPresent) never waits for a text look that needs new glyph pictures: it shows the old one and the look is built in the background.
            // The playback presenter and the export wait for it. (The flag belongs to the thread that decodes, which is the render thread now.)
            TextRasterizer.AllowStaleOnThisThread = asyncPresent;
            decoded = LayerDecoder.DecodeScene(scene, sources, items, keepLoadingStills: true, renderer: _renderer); // the viewer: a text being typed keeps its old picture until the new one is loaded
            hitchDecodeMs = HitchLog.Ms(hitchStart);
            SparkyEdit.Dev.DevProbe.End("viewer.job-decode (DecodeScene)", devJobStart);
            long hitchDrawStart = Stopwatch.GetTimestamp();
            long devDrawStart = SparkyEdit.Dev.DevProbe.Begin();
            long probeDecoded = LockProbe.On ? Stopwatch.GetTimestamp() : 0;
            if (stillWanted != null && !stillWanted())
                return false;

            // The on-screen controls of THIS picture, set here (in the same job) instead of by a separate one
            if (overlay != null && !ReferenceEquals(_rendererOverlay, overlay))
            {
                _renderer.SetOverlay(overlay);
                _rendererOverlay = overlay;
                Volatile.Write(ref _appliedOverlay, overlay); // the renderer holds it now: HoldsOverlay says so (a newer SetOverlay of the viewer simply asks again)
            }

            SyncSizeFromWindow();
            // asyncPresent (the preview worker while scrubbing): the swap chain Present runs on the renderer's presenter thread, so this job ends as soon as the
            // frame is recorded and submitted. A synchronous Present waited for the display on the render thread (measured 4-9 ms of a 9-11 ms hold), and the Scene Viewer's frame, which
            // runs on the same thread now, had to wait for it. Everything else (playback pacing, export, overlay redraws) keeps presenting synchronously.
            DiligentRenderer? asyncRenderer = asyncPresent ? _renderer as DiligentRenderer : null;
            bool asyncOn = asyncRenderer != null && asyncRenderer.SetAsyncPresent(true);
            try
            {
                // A Sky clip paints the whole picture by itself: a frame with only a camera and a sky (no layers) is still drawn, not cleared to black
                if (IsBlankScene(scene, items))
                    _renderer.Clear();
                else
                    _renderer.Render(scene.CanvasWidth, scene.CanvasHeight, items, scene.Environment);
            }
            finally
            {
                if (asyncOn)
                    asyncRenderer!.SetAsyncPresent(false);
            }
            hitchDrawMs = HitchLog.Ms(hitchDrawStart);
            SparkyEdit.Dev.DevProbe.End("viewer.job-draw (Render + submit)", devDrawStart);
            _canvasBlank = IsBlankScene(scene, items);
            _shownScene = scene;
            _shownSources = [.. sources]; // what the viewer shows now, so a background read (Track) can put it back on the canvas
            if (LockProbe.On)
            {
                double present = 0;
                if (asyncOn)
                {
                    asyncRenderer!.TakeAsyncPresentStats(out double pSum, out _, out int pCount); // the Presents that finished on the presenter thread since the last frame
                    present = pCount > 0 ? pSum / pCount : 0;
                }
                else if (_renderer is DiligentRenderer probed && probed.TryGetFrameStats(out DiligentRenderer.FrameStats stats))
                    present = stats.PresentMs;
                LockProbe.Worker(ProbeMs(probeInside - probeWaitFrom), ProbeMs(probeDecoded - probeInside), ProbeMs(Stopwatch.GetTimestamp() - probeDecoded), present);
            }
            if (PublishesFrames)
                FramePresented?.Invoke(scene, items);
            return true;
        }, urgent: false);
        summary = decoded;
        double hitchTotal = HitchLog.Ms(hitchQueued);
        if (hitchTotal > 20.0)
        {
            string present = _renderer is DiligentRenderer hitchRenderer && hitchRenderer.TryGetFrameStats(out DiligentRenderer.FrameStats hitchStats)
                ? $", Present {hitchStats.PresentMs:F1} ms; native CPU: shadow setup {hitchStats.ShadowMs:F1}, canvas pass {hitchStats.CanvasMs:F1}, overlay {hitchStats.OverlayMs:F1}, GPU wait {hitchStats.WaitMs:F1}, SR_EndFrame {hitchStats.TotalMs:F1}, {hitchStats.Draws} draws"
                  + (hitchStats.GpuState == 2 ? $"; GPU (a few frames ago): scene {hitchStats.GpuSceneMs:F2}, blit {hitchStats.GpuBlitMs:F2}, total {hitchStats.GpuTotalMs:F2} ms" : "")
                : "";
            HitchLog.Write("Slow frame job", $"total {hitchTotal:F1} ms = waited for the render thread {hitchQueueMs:F1} + decode/prepare {hitchDecodeMs:F1} + draw/present {hitchDrawMs:F1}{present}; "
                + $"{scene.Layers.Count} layers; async present {asyncPresent}");
        }
        if (result)
            SparkyEdit.Dev.Perf.PerfRecorder.Frame("Viewer.DecodeAndPresent", Stopwatch.GetElapsedTime(hitchQueued).TotalMilliseconds);
        return result;
    }

    private RenderScene? _shownScene;
    private LayerSource[]? _shownSources;

    /// <summary>
    /// True when the frame has nothing to draw at all: no picture items AND no Sky clip. A Sky paints the backdrop (and the weather) by itself, so a timeline with only a
    /// Camera and a Sky clip is a finished picture, not a black frame.
    /// </summary>
    private static bool IsBlankScene(RenderScene scene, IReadOnlyCollection<RenderItem> items) => items.Count == 0 && scene.Environment.Sky == null;

    /// <summary>
    /// Render thread, inside the job of <see cref="RenderAndRead"/>: draws the picture the viewer was showing again, because the read just drew ANOTHER frame into the same canvas
    /// (Track follows the subject through other moments of the video) and the next present or overlay redraw would show that frame: a glitching, unmasked preview.
    /// </summary>
    private void RestoreShownPicture(DiligentRenderer renderer)
    {
        if (_shownScene is not { } scene || _shownSources is not { } sources)
            return;
        try
        {
            var back = new List<RenderItem>();
            TextRasterizer.AllowStaleOnThisThread = true;
            LayerDecoder.DecodeScene(scene, sources, back, keepLoadingStills: true, renderer: renderer);
            if (IsBlankScene(scene, back))
                renderer.Clear();
            else
                renderer.Render(scene.CanvasWidth, scene.CanvasHeight, back, scene.Environment);
            _canvasBlank = IsBlankScene(scene, back);
        }
        catch (Exception)
        {
            // the next normal frame of the viewer replaces the canvas anyway
        }
    }

    private static double ProbeMs(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    private int _presentWaiters; // threads inside WaitPresentIdle: the renderer must not be disposed while one of them is in the native wait

    /// <summary>
    /// PREVIEW WORKER, WITHOUT the render lock: waits until the last frame it presented asynchronously has finished presenting (at most 25 ms). The worker calls it before it takes the lock
    /// for its next frame, so the wait for the display happens here, with the lock free for the Scene Viewer, instead of inside the lock. Cheap when nothing is pending.
    /// </summary>
    public void WaitPresentIdle()
    {
        Interlocked.Increment(ref _presentWaiters);
        try
        {
            if (Volatile.Read(ref _renderer) is DiligentRenderer diligent && diligent.PresentBusy())
                diligent.WaitPresentIdle(25);
        }
        finally
        {
            Interlocked.Decrement(ref _presentWaiters);
        }
    }

    /// <summary>
    /// EXPORT (worker thread, never the UI thread): decodes and draws <paramref name="scene"/> like <see cref="DecodeAndPresent"/>, then reads the
    /// finished canvas back into <paramref name="bgra"/> (BGRA8, top row first, width * 4 bytes per row), all in ONE render thread job so nothing else
    /// can draw between the picture and its readback. A frame without any layer is black. The viewer's controls are not part of the canvas.
    /// <see cref="FrameReadResult.ImagesLoading"/>: a still image of the frame is not loaded yet and nothing was drawn (ask again in a moment), unless
    /// <paramref name="drawWhileLoading"/> says to draw the frame without it.
    /// </summary>
    public FrameReadResult RenderAndRead(RenderScene scene, IReadOnlyList<LayerSource> sources, List<RenderItem> items, bool drawWhileLoading,
                                         ref byte[]? bgra, out int width, out int height, out DecodeSummary summary, out string? error, bool restoreShownPicture = false, bool finalQuality = false)
    {
        byte[]? buffer = bgra;
        int w = scene.CanvasWidth, h = scene.CanvasHeight;
        string? err = null;
        DecodeSummary decoded = default;

        FrameReadResult outcome = RenderThread.Invoke(() =>
        {
            if (_renderer is not DiligentRenderer renderer || State != SurfaceState.Ready)
            {
                err = "The viewer is not ready (Direct3D is not running), so nothing can be rendered.";
                return FrameReadResult.Failed;
            }

            TextRasterizer.AllowStaleOnThisThread = false; // an export waits for every glyph picture
            decoded = LayerDecoder.DecodeScene(scene, sources, items, renderer: renderer);
            if (!drawWhileLoading && decoded.FirstError != null && decoded.FirstError.StartsWith("Loading image", StringComparison.Ordinal))
                return FrameReadResult.ImagesLoading;

            SyncSizeFromWindow();

            if (IsBlankScene(scene, items))
            {
                bool offscreenBlank = restoreShownPicture && renderer.SetOffscreen(true);
                try
                {
                    renderer.Clear();
                    _canvasBlank = true;
                    bool filled = FillBlack(renderer, ref buffer, scene, out w, out h, out err);
                    if (restoreShownPicture)
                        RestoreShownPicture(renderer);
                    return filled ? FrameReadResult.Done : FrameReadResult.Failed;
                }
                finally
                {
                    if (offscreenBlank)
                        renderer.SetOffscreen(false);
                }
            }

            // A background read (Track): the other moment of the video is drawn into the canvas only. Nothing is blitted to the window, so the viewer never shows it (it flickered
            // between the tracked frames and the picture shown before). The canvas is put back afterwards, also off screen, so the next normal present shows the right picture.
            bool offscreen = restoreShownPicture && renderer.SetOffscreen(true);
            bool finalOn   = finalQuality && renderer.SetFinalQuality(true); // export: the multi pass effect chain runs at the source's own size
            try
            {
                renderer.Render(scene.CanvasWidth, scene.CanvasHeight, items, scene.Environment);
                _canvasBlank = false;
                if (!renderer.TryReadCanvas(ref buffer, out w, out h))
                {
                    err = renderer.ReadbackError;
                    if (restoreShownPicture)
                        RestoreShownPicture(renderer);
                    return FrameReadResult.Failed;
                }
                if (restoreShownPicture)
                    RestoreShownPicture(renderer);
            }
            finally
            {
                if (offscreen)
                    renderer.SetOffscreen(false);
                if (finalOn)
                    renderer.SetFinalQuality(false);
            }
            return FrameReadResult.Done;
        }, urgent: false);

        bgra = buffer;
        width = w;
        height = h;
        error = err;
        summary = decoded;
        return outcome;
    }

    public bool AsyncReadbackSupported => _renderer is DiligentRenderer r && r.AsyncReadbackSupported;

    /// <summary>
    /// EXPORT (worker thread): decodes and draws <paramref name="scene"/>, then queues an async GPU readback (optionally converting BGRA -> NV12 BT.709 TV range and downscaling on the GPU)
    /// without waiting for GPU idle. Pair with <see cref="FinishRead"/> to wait only on the fence for this slot once newer frames are in flight.
    /// </summary>
    public FrameReadResult RenderAndBeginRead(RenderScene scene, IReadOnlyList<LayerSource> sources, List<RenderItem> items, bool drawWhileLoading,
                                              bool offscreen, bool nv12, int outW, int outH,
                                              out int slot, out int width, out int height, out DecodeSummary summary, out string? error, bool finalQuality = true)
    {
        int s = -1, w = outW > 0 ? outW : scene.CanvasWidth, h = outH > 0 ? outH : scene.CanvasHeight;
        string? err = null;
        DecodeSummary decoded = default;

        FrameReadResult outcome = RenderThread.Invoke(() =>
        {
            if (_renderer is not DiligentRenderer renderer || State != SurfaceState.Ready)
            {
                err = "The viewer is not ready (renderer is not running), so nothing can be rendered.";
                return FrameReadResult.Failed;
            }

            TextRasterizer.AllowStaleOnThisThread = false;
            decoded = LayerDecoder.DecodeScene(scene, sources, items, renderer: renderer);
            if (!drawWhileLoading && decoded.FirstError != null && decoded.FirstError.StartsWith("Loading image", StringComparison.Ordinal))
                return FrameReadResult.ImagesLoading;

            if (!offscreen)
                SyncSizeFromWindow();

            bool offscreenOn = offscreen && renderer.SetOffscreenPipelined(true);
            bool finalOn = finalQuality && renderer.SetFinalQuality(true);
            try
            {
                renderer.Render(scene.CanvasWidth, scene.CanvasHeight, items, scene.Environment);
                _canvasBlank = IsBlankScene(scene, items);

                if (!renderer.TryBeginReadCanvas(nv12, outW, outH, out s, out w, out h))
                {
                    err = renderer.ReadbackError;
                    return FrameReadResult.Failed;
                }
            }
            finally
            {
                if (offscreenOn)
                    renderer.SetOffscreenPipelined(false);
                if (finalOn)
                    renderer.SetFinalQuality(false);
            }
            return FrameReadResult.Done;
        }, urgent: false);

        slot = s;
        width = w;
        height = h;
        error = err;
        summary = decoded;
        return outcome;
    }

    public bool FinishRead(int slot, byte[] dst, int byteCount, out string? error)
    {
        error = null;
        if (_renderer is not DiligentRenderer renderer || State != SurfaceState.Ready)
        {
            error = "The viewer is not ready.";
            return false;
        }
        if (!renderer.TryFinishReadCanvas(slot, dst, byteCount))
        {
            error = renderer.ReadbackError;
            return false;
        }
        return true;
    }

    public void ResetAsyncReadback()
    {
        if (_renderer is DiligentRenderer renderer)
            renderer.ResetAsyncReadback();
    }

    /// <summary>
    /// COPY FRAME (UI thread, waits for the render thread): the picture the viewer shows right now, at the project's resolution, without the on-screen controls. Reads the canvas
    /// that the last draw produced; no new frame is drawn. Black when the viewer shows nothing.
    /// </summary>
    public bool TryCopyCanvas(ref byte[]? bgra, out int width, out int height, out string? error)
    {
        byte[]? buffer = bgra;
        int w = 0, h = 0;
        string? err = null;

        bool ok = RenderThread.Invoke(() =>
        {
            if (_renderer is not DiligentRenderer renderer || State != SurfaceState.Ready)
            {
                err = "The viewer is not ready (Direct3D is not running).";
                return false;
            }

            if (!_canvasBlank)
            {
                if (renderer.TryReadCanvas(ref buffer, out w, out h))
                    return true;
                err = renderer.ReadbackError;
                return false;
            }

            if (!renderer.TryGetCanvasSize(out w, out h))
            {
                err = "Nothing has been drawn yet.";
                return false;
            }
            return FillBlack(renderer, ref buffer, null, out w, out h, out err);
        });

        bgra = buffer;
        width = w;
        height = h;
        error = err;
        return ok;
    }

    public void SetCaptureBackBuffer(bool enabled)
    {
        RenderThread.Invoke(() =>
        {
            if (_renderer is DiligentRenderer renderer && State == SurfaceState.Ready)
                renderer.SetCaptureBackBuffer(enabled);
        });
    }

    public bool TryCopyBackBuffer(ref byte[]? bgra, out int width, out int height)
    {
        byte[]? buffer = bgra;
        int w = 0, h = 0;
        bool ok = RenderThread.Invoke(() =>
        {
            if (_renderer is not DiligentRenderer renderer || State != SurfaceState.Ready)
                return false;
            return renderer.TryReadBackBuffer(ref buffer, out w, out h);
        });
        bgra = buffer;
        width = w;
        height = h;
        return ok;
    }

    private static bool FillBlack(DiligentRenderer renderer, ref byte[]? bgra, RenderScene? scene, out int width, out int height, out string? error)
    {
        error = null;
        if (scene != null)
        {
            width = Math.Clamp(scene.CanvasWidth, 1, 8192);
            height = Math.Clamp(scene.CanvasHeight, 1, 8192);
        }
        else if (!renderer.TryGetCanvasSize(out width, out height))
        {
            error = renderer.ReadbackError;
            return false;
        }

        long needed = (long)width * height * 4;
        if (needed > int.MaxValue)
        {
            error = "The picture is too big.";
            return false;
        }
        if (bgra == null || bgra.Length < needed)
            bgra = new byte[needed];
        MemoryMarshal.Cast<byte, uint>(bgra.AsSpan(0, (int)needed)).Fill(0xFF000000u); // opaque black (BGRA, little endian)
        return true;
    }

    /// <summary>Render thread: resizes the swapchain to the native window (GetClientRect is safe on any thread). True when it was resized.</summary>
    private bool SyncSizeFromWindow()
    {
        IntPtr hwnd = _hwnd;
        if (_renderer == null || hwnd == IntPtr.Zero)
            return false;
        int w = 0, h = 0;
        if (OperatingSystem.IsWindows())
        {
            if (!GetClientRect(hwnd, out RECT rect))
                return false;
            w = rect.right - rect.left;
            h = rect.bottom - rect.top;
        }
        else if (OperatingSystem.IsLinux())
        {
            w = _linuxPixelW;
            h = _linuxPixelH;
            if ((w <= 0 || h <= 0) && !SparkyEdit.Features.LinuxX11.TryGetWindowSize(hwnd, out w, out h))
                return false;
        }
        if (w <= 0 || h <= 0)
            return false;
        // With an oversized window (Linux) the swap chain keeps the window's size and only the visible part changes: no swap chain resize while a panel is dragged
        SparkyEdit.Features.LinuxRenderChild? child = _renderChild;
        (uint sw, uint sh) = child != null ? child.AllocSize : ((uint)w, (uint)h);
        bool swapChanged = sw != _swapW || sh != _swapH;
        if (!swapChanged && (uint)w == _pixelW && (uint)h == _pixelH)
            return false;
        if (swapChanged)
        {
            long probe = SparkyEdit.Dev.DevProbe.Begin();
            _renderer.Resize(sw, sh);
            SparkyEdit.Dev.DevProbe.End("viewer.swapchain-resize (render thread)", probe);
            _swapW = sw;
            _swapH = sh;
        }
        if (child != null && _renderer is DiligentRenderer output)
            output.SetOutputSize((uint)w, (uint)h);
        _pixelW = (uint)w;
        _pixelH = (uint)h;
        return true;
    }

    private bool EnsureRenderer()
    {
        if (State == SurfaceState.Failed || _hwnd == IntPtr.Zero)
            return false;
        if (_renderer != null)
            return true;

        SyncLinuxNativeBounds();
        (uint w, uint h) = NativeSize();
        SparkyEdit.Features.LinuxRenderChild? child = _renderChild;
        (uint sw, uint sh) = child != null ? child.AllocSize : (w, h);
        IPreviewRenderer renderer = CreateRenderer();
        try
        {
            if (!OperatingSystem.IsWindows() && renderer is DiligentRenderer dr)
            {
                dr.Initialize(SparkyEdit.Features.LinuxX11.Display, child?.Xid ?? _hwnd, sw, sh);
                if (child != null)
                    dr.SetOutputSize(w, h);
            }
            else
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

        // Stage 8: this renderer draws the viewer (and the export through it): new effect pipelines compile in the background, a clip shows without the effect until it is ready (the export waits, see SetFinalQuality)
        if (renderer is DiligentRenderer pipelineRenderer)
            pipelineRenderer.SetAsyncPipelines(true);

        RenderThread.Invoke(() =>
        {
            _renderer = renderer;
            _appliedOverlay = null;
            _rendererOverlay = null;
            _pixelW = w;
            _pixelH = h;
            _swapW = sw;
            _swapH = sh;
        });
        lock (s_liveSurfaces)
        {
            if (!s_liveSurfaces.Contains(this))
                s_liveSurfaces.Add(this);
        }
        BackendName = renderer.Name;
        _decoderDevice = SparkyEdit.PlaybackPipeline.VideoAndImageDecoding.VideoDecoderService.Instance.GpuName ?? string.Empty; // already started by the renderer: no wait
        SetState(SurfaceState.Ready, null);
        if (OperatingSystem.IsLinux())
            (_settle ??= new SparkyEdit.Features.SettleRedraw(RedrawSettled)).Kick(); // first frames of a fresh window can be lost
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

        double scale = PixelScale;
        return ((uint)Math.Max(1, (int)Math.Round(Bounds.Width * scale)), (uint)Math.Max(1, (int)Math.Round(Bounds.Height * scale)));
    }

    #region Native window

    private TopLevel? _linuxTopLevel;
    private SparkyEdit.Features.SettleRedraw? _settle; // repairs a first frame lost while the X11 window was still settling

    /// <summary>
    /// A dock operation destroys and re-creates this native window; the first frames can be drawn before the X11 window is mapped,
    /// moved and sized, and are then lost (black until a scrub). Called a few times right after that: draws the current picture again.
    /// </summary>
    private void RedrawSettled()
    {
        if (!OperatingSystem.IsLinux() || _hwnd == IntPtr.Zero)
            return;

        SparkyEdit.Features.LinuxX11.SyncControlHost(this, _hwnd, force: true);
        UpdateLinuxCachedSize(authoritative: true); // the settle pass exists to catch a window that is not where we think it is: ask the server
        RenderThread.Post(() =>
        {
            if (_renderer != null && State == SurfaceState.Ready && !_presenterOwns)
            {
                SyncSizeFromWindow();
                _renderer.Redraw();
            }
        });
    }

    /// <param name="authoritative">Ask the X server for the real window size (a synchronous round trip). Layout passes leave it false: they run many times per frame while a panel is
    /// being dragged, and the size <see cref="SparkyEdit.Features.LinuxX11.SyncControlHost"/> just gave the window is the size it has.</param>
    private void UpdateLinuxCachedSize(bool authoritative = false)
    {
        if (!OperatingSystem.IsLinux() || _hwnd == IntPtr.Zero)
            return;
        if (!authoritative && SparkyEdit.Features.LinuxX11.TryGetLastHostSize(_hwnd, out int cw, out int ch))
        {
            _linuxPixelW = cw;
            _linuxPixelH = ch;
            return;
        }
        if (SparkyEdit.Features.LinuxX11.TryGetWindowSize(_hwnd, out int w, out int h))
        {
            _linuxPixelW = w;
            _linuxPixelH = h;
            return;
        }
        double scale = ((_linuxTopLevel ?? TopLevel.GetTopLevel(this))?.RenderScaling ?? 1.0) * UiScale.Of(this);
        int bw = (int)Math.Round(Bounds.Width * scale);
        int bh = (int)Math.Round(Bounds.Height * scale);
        if (bw > 0 && bh > 0)
        {
            _linuxPixelW = bw;
            _linuxPixelH = bh;
        }
    }

    private void SyncLinuxNativeBounds()
    {
        if (!OperatingSystem.IsLinux() || _hwnd == IntPtr.Zero)
            return;
        bool changed = SparkyEdit.Features.LinuxX11.SyncControlHost(this, _hwnd);
        UpdateLinuxCachedSize();
        if (_linuxPixelW > 0 && _linuxPixelH > 0)
        {
            (int capW, int capH) = SparkyEdit.Features.LinuxRenderChild.TopLevelPixels(this);
            if (_renderChild == null && _renderer == null && SparkyEdit.Features.LinuxRenderChild.Enabled)
                _renderChild = SparkyEdit.Features.LinuxRenderChild.Create(_hwnd, _linuxPixelW, _linuxPixelH, capW, capH); // before the renderer: its swap chain belongs to this window
            else if (_renderChild != null && _renderChild.Update(_linuxPixelW, _linuxPixelH, capW, capH))
                changed = true; // outgrown (or the top level shrank): the swap chain must follow the new window size
        }
        // The cached size can differ from the swapchain even when the host window itself did not move (layout settled after the renderer was created)
        bool sizeStale = _linuxPixelW > 0 && _linuxPixelH > 0 && ((uint)_linuxPixelW != _pixelW || (uint)_linuxPixelH != _pixelH);
        if ((changed || sizeStale) && _renderer != null && !_presenterOwns)
        {
            // Same as WM_SIZE on Windows: resize the swapchain, then draw the current picture again. Resizing clears / misplaces the back buffer,
            // so without the redraw the viewer stays stale (wrong size, black) until something else repaints it, e.g. a scrub.
            (_settle ??= new SparkyEdit.Features.SettleRedraw(RedrawSettled)).Kick(); // and again a few times: the window may still be settling

            // Coalesced, as the WM_SIZE path on Windows is: while a panel is dragged this runs on every layout pass, and each queued job is a swapchain resize (a wait for the
            // GPU) plus a full frame. Queued one per pass they pile up on the render thread and the viewer falls behind the pointer. Now at most one is waiting, and it reads the
            // newest size when it runs, so a burst of size changes costs one resize.
            if (Interlocked.Exchange(ref _linuxResizeQueued, 1) == 0)
            {
                RenderThread.Post(() =>
                {
                    Volatile.Write(ref _linuxResizeQueued, 0); // before reading the size: a change that lands from here on queues the next job
                    using (SparkyEdit.Dev.Perf.PerfRecorder.Span("Viewer.NativeResize")) // swapchain resize + redraw: what one step of a panel drag costs the render thread
                    {
                        if (_renderer != null && State == SurfaceState.Ready && !_presenterOwns && SyncSizeFromWindow())
                            _renderer.Redraw();
                    }
                });
            }
        }
    }

    private int _linuxResizeQueued;

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        if (OperatingSystem.IsLinux())
            SyncLinuxNativeBounds();
    }

    private void OnLinuxLayoutUpdated(object? sender, EventArgs e) => SyncLinuxNativeBounds();
    private void OnLinuxScalingChanged(object? sender, EventArgs e) => SyncLinuxNativeBounds();

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (OperatingSystem.IsLinux())
            context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
    }

    private SurfacePointer PointerOfLinux(PointerEventArgs e)
    {
        Point pos = e.GetPosition(this);
        double scale = ((_linuxTopLevel ?? TopLevel.GetTopLevel(this))?.RenderScaling ?? 1.0) * UiScale.Of(this);
        KeyModifiers mods = e.KeyModifiers;
        return new SurfacePointer(
            (float)(pos.X * scale),
            (float)(pos.Y * scale),
            (mods & KeyModifiers.Shift) != 0,
            (mods & KeyModifiers.Control) != 0,
            (mods & KeyModifiers.Alt) != 0);
    }

    private void ApplyLinuxCursor()
    {
        Cursor = CursorShape switch
        {
            ViewerCursor.Arrow => null,
            ViewerCursor.SizeNwSe => new Cursor(StandardCursorType.TopLeftCorner),
            ViewerCursor.SizeNeSw => new Cursor(StandardCursorType.TopRightCorner),
            ViewerCursor.SizeNs => new Cursor(StandardCursorType.SizeNorthSouth),
            ViewerCursor.SizeWe => new Cursor(StandardCursorType.SizeWestEast),
            ViewerCursor.Rotate => new Cursor(StandardCursorType.Hand),
            ViewerCursor.Cross => new Cursor(StandardCursorType.Cross),
            _ => new Cursor(StandardCursorType.SizeAll),
        };
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (!OperatingSystem.IsLinux())
        {
            base.OnPointerPressed(e);
            return;
        }

        _lastLinuxPointer = e.Pointer;
        PointerUpdateKind kind = e.GetCurrentPoint(this).Properties.PointerUpdateKind;
        if (kind == PointerUpdateKind.LeftButtonPressed)
        {
            Guard(() => SparkyContext.FocusedPanel = FocusPanel);
            if (OnPress is { } press)
            {
                SurfacePointer pointer = PointerOfLinux(e);
                bool take = false;
                Guard(() => take = press(pointer));
                if (take)
                {
                    _captured = true;
                    _linuxCapturedPointer = e.Pointer;
                    e.Pointer.Capture(this);
                    e.Handled = true;
                    return;
                }
            }
        }
        else if ((kind == PointerUpdateKind.RightButtonPressed || kind == PointerUpdateKind.MiddleButtonPressed) && OnButton is { } buttonDown)
        {
            int button = kind == PointerUpdateKind.RightButtonPressed ? 1 : 2;
            Guard(() => SparkyContext.FocusedPanel = FocusPanel);
            SurfacePointer pointer = PointerOfLinux(e);
            _buttonCapture |= 1 << button;
            _linuxCapturedPointer = e.Pointer;
            e.Pointer.Capture(this);
            Guard(() => buttonDown(button, true, pointer));
            e.Handled = true;
            return;
        }

        base.OnPointerPressed(e);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        if (!OperatingSystem.IsLinux())
        {
            base.OnPointerMoved(e);
            return;
        }

        _lastLinuxPointer = e.Pointer;
        if (OnMove is { } move)
        {
            SurfacePointer pointer = PointerOfLinux(e);
            Guard(() => move(pointer));
            if (CursorShape != _lastMoveShape)
            {
                _lastMoveShape = CursorShape;
                ApplyLinuxCursor();
            }
        }
        base.OnPointerMoved(e);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (!OperatingSystem.IsLinux())
        {
            base.OnPointerReleased(e);
            return;
        }

        PointerUpdateKind kind = e.GetCurrentPoint(this).Properties.PointerUpdateKind;
        if (kind == PointerUpdateKind.LeftButtonReleased && _captured)
        {
            _captured = false;
            if (_buttonCapture == 0)
            {
                _linuxCapturedPointer?.Capture(null);
                _linuxCapturedPointer = null;
            }
            if (OnRelease is { } release)
            {
                SurfacePointer pointer = PointerOfLinux(e);
                Guard(() => release(pointer));
            }
            e.Handled = true;
            return;
        }
        if (kind == PointerUpdateKind.RightButtonReleased || kind == PointerUpdateKind.MiddleButtonReleased)
        {
            int button = kind == PointerUpdateKind.RightButtonReleased ? 1 : 2;
            if ((_buttonCapture & (1 << button)) != 0)
            {
                _buttonCapture &= ~(1 << button);
                if (_buttonCapture == 0 && !_captured)
                {
                    _linuxCapturedPointer?.Capture(null);
                    _linuxCapturedPointer = null;
                }
                if (OnButton is { } buttonUp)
                {
                    SurfacePointer pointer = PointerOfLinux(e);
                    Guard(() => buttonUp(button, false, pointer));
                }
                e.Handled = true;
                return;
            }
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

        if (OnWheel is { } wheel)
        {
            SurfacePointer pointer = PointerOfLinux(e);
            Guard(() => wheel((float)e.Delta.Y, pointer));
            e.Handled = true;
            return;
        }

        base.OnPointerWheelChanged(e);
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        if (!OperatingSystem.IsLinux())
        {
            base.OnPointerExited(e);
            return;
        }

        if (!_captured && _buttonCapture == 0 && OnLeave is { } leave)
            Guard(leave);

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
        if (_buttonCapture != 0)
        {
            int held = _buttonCapture;
            _buttonCapture = 0;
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

        base.OnPointerCaptureLost(e);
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
            LayoutUpdated += OnLinuxLayoutUpdated;
            _linuxTopLevel = TopLevel.GetTopLevel(this);
            if (_linuxTopLevel != null)
                _linuxTopLevel.ScalingChanged += OnLinuxScalingChanged;
            SyncLinuxNativeBounds();
        }

        // Start renderer as soon as the window exists
        Dispatcher.UIThread.Post(() => EnsureRenderer(), DispatcherPriority.Loaded);
        return handle;
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        if (OperatingSystem.IsWindows() && _prevWndProc != IntPtr.Zero)
        {
            SetWindowLongPtr(_hwnd, GWLP_WNDPROC, _prevWndProc);
            _prevWndProc = IntPtr.Zero;
        }
        else if (OperatingSystem.IsLinux())
        {
            _settle?.Cancel();
            LayoutUpdated -= OnLinuxLayoutUpdated;
            if (_linuxTopLevel != null)
            {
                _linuxTopLevel.ScalingChanged -= OnLinuxScalingChanged;
                _linuxTopLevel = null;
            }
        }

        _presenterOwns = false;
        _captured = false;
        _buttonCapture = 0;
        _linuxCapturedPointer = null;
        _lastLinuxPointer = null;
        _wrapX = _wrapY = 0;
        _trackingLeave = false;
        lock (s_liveSurfaces)
            s_liveSurfaces.Remove(this);
        RenderThread.Invoke(() => // runs between two frames; after this the render thread sees no renderer and stops drawing
        {
            IPreviewRenderer? old = Interlocked.Exchange(ref _renderer, null); // (a full fence: a worker that started WaitPresentIdle before this sees the count below)
            SpinWait.SpinUntil(() => Volatile.Read(ref _presentWaiters) == 0, 500); // a thread in WaitPresentIdle is in the native wait with this renderer: let it leave first (it waits at most 25 ms and needs no render thread)
            old?.Dispose();
            _appliedOverlay = null;
            _rendererOverlay = null;
            _hwnd = IntPtr.Zero;
            _pixelW = _pixelH = 0;
            _swapW = _swapH = 0;
            _linuxPixelW = _linuxPixelH = 0;
        });
        _renderChild?.Destroy(); // after the renderer (and its swap chain) is gone
        _renderChild = null;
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
    private static readonly IntPtr IDC_CROSS = (IntPtr)32515;

    private IntPtr HookWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_ERASEBKGND)
            return (IntPtr)1; // never let Windows blank the swapchain

        if (msg == WM_SIZE && !_presenterOwns)
        {
            // Resize with the window, then draw the current picture again so a resize never shows a stale or empty frame. The render thread does both (the window
            // procedure never waits for it); it reads the new size from the window itself, so a burst of WM_SIZE messages becomes one resize.
            // (While the presenter thread draws it picks the new size up itself before its next frame.)
            if (Interlocked.Exchange(ref _resizeQueued, 1) == 0)
            {
                RenderThread.Post(() =>
                {
                    Volatile.Write(ref _resizeQueued, 0);
                    if (_renderer != null && State == SurfaceState.Ready && SyncSizeFromWindow())
                        _renderer.Redraw();
                });
            }
        }

        switch (msg)
        {
            case WM_LBUTTONDOWN:
                // The window is native, so Avalonia never sees this press: tell the app that the viewport owns the keyboard now (the shortcuts of
                // every other panel go quiet, see SparkyContext.FocusedPanel)
                Guard(() => SparkyContext.FocusedPanel = FocusPanel);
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
                    Guard(() => SparkyContext.FocusedPanel = FocusPanel);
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
