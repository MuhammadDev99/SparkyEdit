namespace SparkyEdit.SceneViewerPanel;

using Avalonia.Threading;
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using SparkyEdit.PlaybackPipeline.SceneComposition;

/// <summary>
/// The frame loop of the WASD flight.
///
/// Why it is not a chain of dispatcher posts: the log showed every hitch as "between frames", in multiples of 15.6 ms (15.6, 31, 46, 62, 78 ... the Windows
/// timer tick). Avalonia's dispatcher runs jobs of priority Input and below only when no input message is pending, and otherwise hands them to a timer. A
/// key that is held repeats, the mouse reports: there is nearly always an input message pending, so the next frame of the chain waited for the next timer tick.
///
/// So a small thread does the pacing instead: it waits for the display (DwmFlush returns when the desktop compositor has put a new frame on the screen,
/// once per refresh) and then posts ONE frame to the UI thread at Normal priority (above the Input level that the dispatcher defers). A frame that is still being drawn when the next refresh comes
/// makes that refresh's post a no-op (the frame is skipped, not queued), so the UI thread never gets a backlog.
/// </summary>
public sealed partial class SceneViewerPanelControl
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();

    private volatile bool _flyLoop;     // a flight is running: the pacer thread posts the frames (OnAnimationFrame leaves the drawing to it)
    private int _flyGen;                // which flight the running pacer thread belongs to
    private int _tickPending;           // 1 while a posted frame has not finished yet
    private long _postedAt;             // Stopwatch timestamp of the post that is pending (for the delivery latency in the debug log)
    private int _dbgDropped;            // refreshes that came while the previous frame was not finished
    private readonly AutoResetEvent _frameDone = new(false); // uncapped loop: the UI thread finished a frame, the pacer may post the next one
    private readonly ManualResetEventSlim _uiTurn = new(false); // uncapped loop: set by a marker that runs after the UI thread's pending layout / input jobs
    private int _keepVersion = -1;      // SceneSettings.Version the last full rebuild saw (keep rendering)
    private double _keepFullAt;         // when the last full rebuild ran (keep rendering)

    /// <summary>
    /// Whether this frame only redoes the camera and the lines (like a drag), or rebuilds the whole scene. While the camera flies it is camera only (unless the playhead moved).
    /// With Keep rendering and a still camera it is camera only too, so the measured frame is the draw and not the work of resolving and hashing the scene again; the scene is
    /// still rebuilt as soon as a setting changed and every half second, so edits in the timeline show up.
    /// </summary>
    private bool CameraOnlyFrame(bool flying)
    {
        if (PlayheadMoved())
            return false;
        if (flying)
            return true;
        if (!SceneSettings.KeepRendering)
            return false;
        int version = SceneSettings.Version;
        double now = _clock.Elapsed.TotalSeconds;
        if (version != _keepVersion || _timelineDirty || now - _keepFullAt > 0.5)
        {
            _timelineDirty = false; // an edit or a selection change: the next frame resolves the scene at once, not up to half a second later
            _keepVersion = version;
            _keepFullAt = now;
            return false;
        }
        return true;
    }

    private void StartFlyLoop()
    {
        if (_flyLoop)
            return;
        _flyLoop = true;
        Volatile.Write(ref _tickPending, 0);
        FlyDebugStart();
        Thread pacer = new(FlyPacer)
        {
            IsBackground = true,
            Name = "SceneViewer display pacer",
            Priority = ThreadPriority.AboveNormal,
        };
        pacer.Start(++_flyGen);
    }

    /// <summary>Pacer thread: once per display refresh, ask the UI thread for one frame.</summary>
    private void FlyPacer(object? state)
    {
        int gen = (int)state!;
        int slowFlushes = 0;
        long lastPost = 0;
        long nextPost = 0;
        while (_running && _flyLoop && gen == _flyGen)
        {
            long flushStart = Stopwatch.GetTimestamp();
            if (SceneSettings.UncappedFrameRate || OperatingSystem.IsLinux())
            {
                nextPost = 0;
                _uiTurn.Reset();
                if (_frameDone.WaitOne(20)) // uncapped: the last frame is done ...
                    _uiTurn.Wait(3);        // ... and now give the UI thread its turn for layout / input before the next one (see FlyTick); 3 ms at most
            }
            else if (OperatingSystem.IsWindows() && DwmFlush() == 0)
            {
                nextPost = 0;
                CapToRefresh(ref lastPost);
            }
            else
            {
                PaceToRefresh(ref nextPost);
                if (OperatingSystem.IsLinux() && lastPost != 0)
                    _uiTurn.Wait(2);
            }
            double flushMs = Stopwatch.GetElapsedTime(flushStart).TotalMilliseconds;
            if (OperatingSystem.IsWindows() && flushMs > 14 && slowFlushes++ < 40)
                SparkyLogger.Log($"DwmFlush (waiting for the desktop compositor's next frame) took {flushMs:0.0} ms, a refresh is about 6-7 ms: the compositor, not our drawing, delivered the next frame late", "pacer", DbgGroup);
            if (!_flyLoop || gen != _flyGen)
                break;
            if (Interlocked.CompareExchange(ref _tickPending, 1, 0) == 0)
            {
                _postedAt = Stopwatch.GetTimestamp();
                lastPost = _postedAt;
                if (OperatingSystem.IsLinux() && !SceneSettings.UncappedFrameRate)
                    _uiTurn.Reset();
                Dispatcher.UIThread.Post(FlyTick, DispatcherPriority.Normal);
            }
            else
                Interlocked.Increment(ref _dbgDropped);
        }
    }

    /// <summary>
    /// Settings > Viewport > Cap frame rate: the pacer never posts frames faster than the monitor refreshes. The desktop compositor's flush normally does that by itself; this
    /// is the guard for when it returns early (a second monitor, a compositor that is busy, no compositor): it waits until one refresh period (minus a little slack, so the
    /// real refresh is never missed) has passed since the last post. Does nothing when the monitor's rate cannot be told.
    /// </summary>
    private void CapToRefresh(ref long lastPost)
    {
        if (lastPost == 0)
            return;
        double hz = DisplayRefresh.Hz(_surface.WindowHandle);
        if (hz <= 1)
            return;
        double periodMs = 1000.0 / hz * 0.92;
        while (_running && _flyLoop)
        {
            double elapsedMs = Stopwatch.GetElapsedTime(lastPost).TotalMilliseconds;
            if (elapsedMs >= periodMs)
                return;
            double leftMs = periodMs - elapsedMs;
            if (leftMs > 2.0)
                Thread.Sleep(1);
            else
                Thread.SpinWait(200);
        }
    }

    /// <summary>Deadline-based pacer for Linux (or when DwmFlush is unavailable) targeting the monitor's refresh rate.</summary>
    private void PaceToRefresh(ref long nextPost)
    {
        double hz = DisplayRefresh.Hz(_surface.WindowHandle);
        if (hz <= 1)
        {
            Thread.Sleep(16);
            nextPost = 0;
            return;
        }
        long periodTicks = (long)Math.Round(Stopwatch.Frequency / hz);
        long now = Stopwatch.GetTimestamp();
        if (nextPost == 0 || now - nextPost > periodTicks * 2)
            nextPost = now + periodTicks;
        else
            nextPost += periodTicks;
        while (_running && _flyLoop)
        {
            long leftTicks = nextPost - Stopwatch.GetTimestamp();
            if (leftTicks <= 0)
                return;
            double leftMs = leftTicks * 1000.0 / Stopwatch.Frequency;
            if (leftMs > 2.0)
                Thread.Sleep(1);
            else
                Thread.SpinWait(200);
        }
    }

    /// <summary>UI thread: one frame of the flight.</summary>
    private void FlyTick()
    {
        try
        {
            if (!_running)
            {
                _flyLoop = false;
                return;
            }
            if (!_flyLoop)
                return; // a frame posted just before the flight ended

            double t0 = _clock.Elapsed.TotalSeconds;
            _statLatency = Stopwatch.GetElapsedTime(_postedAt).TotalSeconds; // how long the post waited for the UI thread
            long a0 = GC.GetAllocatedBytesForCurrentThread();
            _statLock = _statRender = 0;
            bool flying = AdvanceFly();
            Frame(cameraOnly: CameraOnlyFrame(flying));
            FlyStat(t0, a0);
            if (!flying && !SceneSettings.KeepRendering)
            {
                _flyLoop = false; // the camera stopped: back to the display loop
                FlyDebugStop();
            }
        }
        finally
        {
            Volatile.Write(ref _tickPending, 0);
            if (SceneSettings.UncappedFrameRate || OperatingSystem.IsLinux())
            {
                // Uncapped: do NOT let the pacer post the next frame right away. Frames are posted at Normal priority, above Avalonia's Render / Input / Loaded jobs, so
                // back-to-back frames (130+ per second) keep the UI thread permanently busy and starve layout, input and the UI composition: the counter says 130 fps
                // while the rest of the app is laggy. Instead the pacer is held back until a marker has run, which happens only after the jobs that were queued meanwhile (pending
                // layout/render work and input) have run. The pacer's 3 ms wait is the fallback when the dispatcher defers Input jobs (it does while input messages pend).
                Dispatcher.UIThread.Post(static state => ((ManualResetEventSlim)state!).Set(), _uiTurn, DispatcherPriority.Input);
            }
            // (_frameDone is set by the RENDER thread when the frame this tick posted was drawn: the uncapped loop is paced by the GPU, not by how fast the UI thread can build frames)
        }
    }
}
