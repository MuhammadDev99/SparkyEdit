namespace SparkyEdit.SceneViewerPanel;

using Avalonia.Threading;
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

/// <summary>
/// Finds out WHAT stalls the app for ~20 ms now and then while the Scene Viewer is used (the frames themselves are cheap: ~3 ms). Two probes, both logged to the
/// Logger window (group "SceneViewer", titles "canary" and "ui stall"). They run only while the viewer is being used (<see cref="Touch"/>) and stop a second after,
/// because the watcher thread spins (it burns one core while it runs).
///
///   canary:   a thread that does nothing but read the clock in a tight loop. A gap of more than 8 ms between two reads means the OS did not run it: the whole
///             process was stalled (CPU power throttling, core migration, a driver or antivirus, everything suspended). If the canary stalls when a HITCH happens,
///             the cause is outside the render code. If it never stalls, the stall is in the UI thread, the render lock, the D3D11 context or the desktop compositor.
///   ui stall: every few ms a tiny job is posted to the UI thread (same priority as the frames). When it needs more than 10 ms to start, the UI thread was busy;
///             the log says how much CPU the UI thread used meanwhile (about the whole time = it was computing; almost nothing = it was blocked waiting for a
///             lock, the GPU / driver, Present or I/O) and whether the canary stalled at the same moment (a process-wide stall).
/// </summary>
internal static class StallWatch
{
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentThread();
    [DllImport("kernel32.dll")] private static extern IntPtr OpenThread(uint access, bool inherit, uint threadId);
    [DllImport("kernel32.dll")] private static extern bool GetThreadTimes(IntPtr thread, out long create, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentProcessorNumber();

    /// <summary>Off unless SPARKYEDIT_STALLWATCH=1: the watcher spins a core at above normal priority and posts a job to the UI thread every few ms, which is itself a cost while scrubbing.</summary>
    private static readonly bool Enabled = Environment.GetEnvironmentVariable("SPARKYEDIT_STALLWATCH") == "1";

    private const string Group = "SceneViewer";
    private const double CanaryGapMs = 8.0, UiStallMs = 10.0;

    private static readonly object Gate = new();
    private static Thread? _thread;
    private static IntPtr _uiThread;
    private static long _activeUntil;           // Stopwatch ticks: the watcher runs until then

    // the probe job
    private static int _probeState;             // 0 free, 1 posted, 2 delivered (the watcher reads the numbers, then frees it)
    private static long _probePostedAt, _probeDeliveredAt, _probeCpuAtPost, _probeCpuAtDelivery;

    // the canary
    private static long _canaryStallEnd;
    private static double _canaryStallMs;

    /// <summary>Call from the UI thread whenever the viewer is being used (a frame was drawn, the mouse did something). Cheap.</summary>
    public static void Touch()
    {
        if (!Enabled || !OperatingSystem.IsWindows())
            return;
        long now = Stopwatch.GetTimestamp();
        Volatile.Write(ref _activeUntil, now + Stopwatch.Frequency);
        if (_thread != null)
            return;
        lock (Gate)
        {
            if (_thread != null)
                return;
            _uiThread = OpenThread(0x0800 /* THREAD_QUERY_LIMITED_INFORMATION */, false, GetCurrentThreadId());
            _thread = new Thread(Run) { IsBackground = true, Name = "SceneViewer stall watch", Priority = ThreadPriority.AboveNormal };
            _thread.Start();
        }
    }

    private static long Cpu(IntPtr thread) => GetThreadTimes(thread, out _, out _, out long kernel, out long user) ? kernel + user : 0; // 100 ns units

    private static void Probe() // UI thread
    {
        _probeCpuAtDelivery = Cpu(GetCurrentThread());
        _probeDeliveredAt = Stopwatch.GetTimestamp();
        Volatile.Write(ref _probeState, 2);
    }

    private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    private static void Run()
    {
        long prev = 0, lastPost = 0, lastRateReset = 0;
        uint prevCore = 0;
        int logged = 0;
        TimeSpan prevPause = TimeSpan.Zero;
        int prevGc0 = 0;

        while (true)
        {
            long now = Stopwatch.GetTimestamp();
            if (now > Volatile.Read(ref _activeUntil))
            {
                prev = 0;
                Thread.Sleep(20);
                continue;
            }

            if (now - lastRateReset > Stopwatch.Frequency)
            {
                lastRateReset = now;
                logged = 0;
            }

            // ---- canary ----
            uint core = GetCurrentProcessorNumber();
            if (prev != 0)
            {
                double gap = Ms(now - prev);
                if (gap > CanaryGapMs)
                {
                    _canaryStallEnd = now;
                    _canaryStallMs = gap;
                    TimeSpan pause = GC.GetTotalPauseDuration();
                    int gc0 = GC.CollectionCount(0);
                    if (logged++ < 30)
                    {
                        SparkyLogger.Log(
                            $"the canary thread (does nothing but read the clock) was not run for {gap:0.0} ms | GC pause meanwhile {(pause - prevPause).TotalMilliseconds:0.0} ms, {gc0 - prevGc0} collections | " +
                            $"CPU core {prevCore} -> {core}{(core != prevCore ? " (moved to another core)" : "")} => the WHOLE PROCESS was stalled, not just the render code: OS scheduling / power throttling / a driver / security software / a GC suspension",
                            "canary", Group);
                    }
                    prevPause = pause;
                    prevGc0 = gc0;
                }
                else
                {
                    prevPause = GC.GetTotalPauseDuration();
                    prevGc0 = GC.CollectionCount(0);
                }
            }
            prev = now;
            prevCore = core;

            // ---- ui probe ----
            int state = Volatile.Read(ref _probeState);
            if (state == 2)
            {
                double latency = Ms(_probeDeliveredAt - _probePostedAt);
                double cpuMs = (_probeCpuAtDelivery - _probeCpuAtPost) / 10000.0;
                if (latency > UiStallMs && logged++ < 30)
                {
                    bool canaryToo = _canaryStallEnd >= _probePostedAt && _canaryStallEnd <= _probeDeliveredAt + Stopwatch.Frequency / 200;
                    string what = cpuMs > latency * 0.6
                        ? "the UI thread was COMPUTING for almost all of it (some handler / layout / render pass of the app took that long)"
                        : cpuMs < latency * 0.25
                            ? "the UI thread was BLOCKED, waiting (a lock, the GPU / the D3D11 driver, Present, the compositor, I/O)"
                            : "the UI thread was partly computing, partly waiting";
                    /*SparkyLogger.Log(
                        $"the UI thread needed {latency:0.0} ms to start a small job | UI thread CPU time in that period: {cpuMs:0.0} ms => {what} | " +
                        (canaryToo ? $"the canary thread stalled at the same time ({_canaryStallMs:0.0} ms): process-wide stall" : "the canary thread kept running: the stall is inside the UI thread"),
                        "ui stall", Group);*/
                }
                Volatile.Write(ref _probeState, 0);
                state = 0;
            }
            if (state == 0 && now - lastPost >= Stopwatch.Frequency / 500) // every 2 ms
            {
                lastPost = now;
                _probeCpuAtPost = Cpu(_uiThread);
                _probePostedAt = Stopwatch.GetTimestamp();
                Volatile.Write(ref _probeState, 1);
                Dispatcher.UIThread.Post(Probe, DispatcherPriority.Normal);
            }

            Thread.SpinWait(40);
        }
    }
}
