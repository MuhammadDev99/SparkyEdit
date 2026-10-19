namespace SparkyEdit.SceneViewerPanel;

using System;
using System.Runtime;
using System.Threading;

/// <summary>
/// Flight debugger: while the camera flies (WASD) every frame is measured, and the Logger window (group "SceneViewer", title "fly") gets
///   - a line when the flight starts / stops (with the runtime's GC settings),
///   - a "HITCH" line for every frame that took clearly longer than usual, with the reason: our own work, the render lock, the draw + present, a GC pause,
///     or "between frames" (the UI thread was busy with something else),
///   - a summary line once a second (fps, hitches, GC, whether the present waits for the display = vsync is really on).
/// The logger window polls on the UI thread: open it AFTER flying (the entries are kept) so it does not disturb the measurement.
/// </summary>
public sealed partial class SceneViewerPanelControl
{
    private const string DbgGroup = "SceneViewer", DbgTitle = "fly";

    private double _statLock, _statRender;   // set by Frame for the frame just drawn (time waiting for the render lock / time in the draw + present)
    private double _statLatency;             // set by FlyTick: how long the posted frame waited for the UI thread
    private double _dbgSumLat, _dbgMaxLat, _dbgMaxRender;
    private int _dbgSlowPresent;

    private bool _dbgRunning;
    private double _dbgPrevStart, _dbgPrevDur, _dbgPrevOwn, _dbgPrevLock, _dbgPrevRender, _dbgTypical, _dbgLastPause, _dbgWinStart;
    private int _dbgLastGc0, _dbgLastGc1, _dbgLastGc2, _dbgFrames, _dbgSuppressed, _dbgHitches, _dbgSecHitchLines;
    private double _dbgSumGap, _dbgSumRender, _dbgSumOwn, _dbgSumLock, _dbgMaxGap, _dbgSumBetween, _dbgSumPause;
    private long _dbgAlloc;
    private int _dbgWinGc0, _dbgWinGc1, _dbgWinGc2;

    private void FlyDebugStart()
    {
        _dbgRunning = false; // the first frame of the flight only sets the baseline
        SparkyLogger.Log(
            $"flight started | keys held: {string.Join(' ', _fly)} | GC: {(GCSettings.IsServerGC ? "server" : "workstation")}, latency mode {GCSettings.LatencyMode}, " +
            $"{Environment.ProcessorCount} cores | surface {_surface.PixelSize.Width}x{_surface.PixelSize.Height} px",
            DbgTitle, DbgGroup);
    }

    private void FlyDebugStop()
    {
        if (_dbgFrames > 0)
            FlyDebugSummary(_clock.Elapsed.TotalSeconds);
        SparkyLogger.Log("flight stopped", DbgTitle, DbgGroup);
        _dbgRunning = false;
        _dbgFrames = 0;
    }

    /// <summary>Called after every frame of the flight. <paramref name="tickStart"/>: clock time the frame started, <paramref name="allocStart"/>: bytes allocated by this thread at that moment.</summary>
    private void FlyStat(double tickStart, long allocStart)
    {
        double end = _clock.Elapsed.TotalSeconds;
        double dur = end - tickStart, lockT = _statLock, render = _statRender, own = Math.Max(0, dur - lockT - render);
        double pause = GC.GetTotalPauseDuration().TotalSeconds;
        int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);

        if (!_dbgRunning)
        {
            _dbgRunning = true;
            _dbgFrames = 0;
            _dbgTypical = 0;
            _dbgWinStart = end;
            _dbgSumGap = _dbgSumRender = _dbgSumOwn = _dbgSumLock = _dbgMaxGap = _dbgSumBetween = _dbgSumPause = 0;
            _dbgHitches = _dbgSuppressed = _dbgSecHitchLines = 0;
            _dbgAlloc = 0;
            _dbgSumLat = _dbgMaxLat = _dbgMaxRender = 0;
            _dbgSlowPresent = 0;
            Interlocked.Exchange(ref _dbgDropped, 0);
            _dbgWinGc0 = g0; _dbgWinGc1 = g1; _dbgWinGc2 = g2;
        }
        else
        {
            double gap = tickStart - _dbgPrevStart;            // start of the previous frame -> start of this one
            double between = Math.Max(0, gap - _dbgPrevDur);   // time the UI thread spent on something else between the two frames
            double pauseDelta = pause - _dbgLastPause;         // GC pause time since the previous frame ended
            int gcDelta = g0 - _dbgLastGc0;

            _dbgFrames++;
            _dbgSumGap += gap;
            _dbgMaxGap = Math.Max(_dbgMaxGap, gap);
            _dbgSumRender += render;
            _dbgSumOwn += own;
            _dbgSumLock += lockT;
            _dbgSumBetween += between;
            _dbgSumLat += _statLatency;
            _dbgMaxLat = Math.Max(_dbgMaxLat, _statLatency);
            _dbgMaxRender = Math.Max(_dbgMaxRender, render);
            if (render > 0.003)
                _dbgSlowPresent++;
            _dbgSumPause += pauseDelta;
            _dbgAlloc += GC.GetAllocatedBytesForCurrentThread() - allocStart;

            // typical frame time = moving average; a hitch is clearly longer than that
            bool hitch = _dbgTypical > 0 && gap > _dbgTypical * 1.5 && gap > 0.004;
            _dbgTypical = _dbgTypical == 0 ? gap : _dbgTypical + (gap - _dbgTypical) * 0.05;
            if (hitch)
            {
                _dbgHitches++;
                if (_dbgSecHitchLines < 12)
                {
                    _dbgSecHitchLines++;
                    string cause =
                        pauseDelta > 0.5 * (gap - _dbgTypical) ? "GC pause" :
                        _statLatency > 0.5 * (gap - _dbgTypical) ? "the UI thread was busy: the posted frame waited to be delivered" :
                        between > 0.5 * (gap - _dbgTypical) ? "UI thread busy elsewhere (between frames)" :
                        _dbgPrevLock > 0.5 * (gap - _dbgTypical) ? "render lock held by another thread" :
                        _dbgPrevRender > 0.5 * (gap - _dbgTypical) + _dbgTypical ? "draw / present took long" :
                        _dbgPrevOwn > 0.5 * (gap - _dbgTypical) ? "our own work (geometry, hashing, uploads)" : "unclear";
                    SparkyLogger.Log(
                        $"HITCH {gap * 1000:0.0} ms (typical {_dbgTypical * 1000:0.0}) -> {cause} | previous frame took {_dbgPrevDur * 1000:0.00} ms: own {_dbgPrevOwn * 1000:0.00}, " +
                        $"lock wait {_dbgPrevLock * 1000:0.00}, draw+present {_dbgPrevRender * 1000:0.00} | between frames {between * 1000:0.00} ms | tick delivery {_statLatency * 1000:0.00} ms | " +
                        $"GC since last frame: {gcDelta} collections (gen1 +{g1 - _dbgLastGc1}, gen2 +{g2 - _dbgLastGc2}), pause {pauseDelta * 1000:0.00} ms | stages of the PREVIOUS frame: build {_navPrevBuild * 1000:0.00} ms, geometry {_navPrevGeo * 1000:0.00} ms, items {_navPrevItems * 1000:0.00} ms | native, previous frame: {NavNativeText(_navPrevNative, _navPrevHasNative)}",
                        DbgTitle, DbgGroup);
                }
                else
                    _dbgSuppressed++;
            }
        }

        _dbgPrevStart = tickStart;
        _dbgPrevDur = dur;
        _dbgPrevOwn = own;
        _dbgPrevLock = lockT;
        _dbgPrevRender = render;
        _dbgLastPause = pause;
        _dbgLastGc0 = g0; _dbgLastGc1 = g1; _dbgLastGc2 = g2;
        _navPrevBuild = _navBuild; _navPrevGeo = _navGeo; _navPrevItems = _navItems; _navPrevNative = _navNative; _navPrevHasNative = _navHasNative;

        if (end - _dbgWinStart >= 1.0 && _dbgFrames > 0)
            FlyDebugSummary(end);
    }

    private void FlyDebugSummary(double now)
    {
        double n = _dbgFrames, secs = Math.Max(1e-3, now - _dbgWinStart);
        double avgGap = _dbgSumGap / n, avgRender = _dbgSumRender / n;
        // when the present waits for the display, the draw + present of a frame takes most of the frame time; when it returns at once, vsync is NOT active
        string vsync = $"draw+present max {_dbgMaxRender * 1000:0.0} ms, over 3 ms in {_dbgSlowPresent} frames | tick delivery avg {_dbgSumLat / n * 1000:0.00} ms, max {_dbgMaxLat * 1000:0.0} ms | refreshes skipped (frame still busy) {Interlocked.Exchange(ref _dbgDropped, 0)}";
        SparkyLogger.Log(
            $"{n / secs:0} fps | gap avg {avgGap * 1000:0.0} ms, max {_dbgMaxGap * 1000:0.0} ms | hitches {_dbgHitches}{(_dbgSuppressed > 0 ? $" ({_dbgSuppressed} not listed)" : "")} | " +
            $"avg per frame: own {_dbgSumOwn / n * 1000:0.00} ms, lock wait {_dbgSumLock / n * 1000:0.00} ms, draw+present {avgRender * 1000:0.00} ms, between frames {_dbgSumBetween / n * 1000:0.00} ms | " +
            $"{vsync} | garbage {_dbgAlloc / n / 1024:0.0} KB/frame | GCs gen0/1/2 {GC.CollectionCount(0) - _dbgWinGc0}/{GC.CollectionCount(1) - _dbgWinGc1}/{GC.CollectionCount(2) - _dbgWinGc2}, " +
            $"pause total {_dbgSumPause * 1000:0.0} ms",
            DbgTitle, DbgGroup);

        _dbgWinStart = now;
        _dbgFrames = 0;
        _dbgHitches = _dbgSuppressed = _dbgSecHitchLines = 0;
        _dbgSumGap = _dbgSumRender = _dbgSumOwn = _dbgSumLock = _dbgMaxGap = _dbgSumBetween = _dbgSumPause = 0;
        _dbgAlloc = 0;
        _dbgSumLat = _dbgMaxLat = _dbgMaxRender = 0;
        _dbgSlowPresent = 0;
        _dbgWinGc0 = GC.CollectionCount(0); _dbgWinGc1 = GC.CollectionCount(1); _dbgWinGc2 = GC.CollectionCount(2);
    }
}
