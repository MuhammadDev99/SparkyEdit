namespace SparkyEdit.SceneViewerPanel;

using Avalonia.Threading;
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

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
        while (_running && _flyLoop && gen == _flyGen)
        {
            long flushStart = Stopwatch.GetTimestamp();
            if (DwmFlush() != 0)
                Thread.Sleep(4); // no desktop compositor to wait for: a plain short wait, so the loop never spins
            double flushMs = Stopwatch.GetElapsedTime(flushStart).TotalMilliseconds;
            if (flushMs > 14 && slowFlushes++ < 40)
                SparkyLogger.Log($"DwmFlush (waiting for the desktop compositor's next frame) took {flushMs:0.0} ms, a refresh is about 6-7 ms: the compositor, not our drawing, delivered the next frame late", "pacer", DbgGroup);
            if (!_flyLoop || gen != _flyGen)
                break;
            if (Interlocked.CompareExchange(ref _tickPending, 1, 0) == 0)
            {
                _postedAt = Stopwatch.GetTimestamp();
                Dispatcher.UIThread.Post(FlyTick, DispatcherPriority.Normal);
            }
            else
                Interlocked.Increment(ref _dbgDropped);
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
            Frame(cameraOnly: flying && !PlayheadMoved());
            FlyStat(t0, a0);
            if (!flying)
            {
                _flyLoop = false; // the camera stopped: back to the display loop
                FlyDebugStop();
            }
        }
        finally
        {
            Volatile.Write(ref _tickPending, 0);
        }
    }
}
