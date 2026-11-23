namespace SparkyEdit.ViewerPanel;

using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

/// <summary>Who holds the shared render lock (<c>VideoSurface._renderLock</c>) right now. UiOther = every other UI-thread caller (overlay, resize, copy frame, mouse handlers...).</summary>
internal enum LockWho
{
    None = 0,
    Worker = 1,
    Scene = 2,
    UiOther = 3,
    Export = 4,
}

/// <summary>What one display tick of the Scene Viewer ended in.</summary>
internal enum SceneOutcome
{
    /// <summary>The surface is not ready / has no size / nothing was decided (the default before a tick runs).</summary>
    NotReady = 0,
    ExportRunning = 1,
    /// <summary>ScrubThrottled() skipped the tick before anything was built.</summary>
    Throttled = 2,
    /// <summary>The scene was resolved and hashed, nothing changed, nothing drawn.</summary>
    Idle = 3,
    Drawn = 4,
    /// <summary>Everything was built, then TryWithRenderer could not get the render lock in time: the built scene was thrown away.</summary>
    LockBusy = 5,
    /// <summary>Everything was built and the lock was taken, but the previous async Present was still running: nothing drawn.</summary>
    PresentBusy = 6,
}

/// <summary>Dispose = the render lock is about to be released. Declared with <c>using ScrubHold hold = ScrubTrace.Hold(...)</c> as the first statement inside the lock.</summary>
internal readonly struct ScrubHold : IDisposable
{
    private readonly LockWho _who;
    private readonly long _since;

    internal ScrubHold(LockWho who, long since)
    {
        _who = who;
        _since = since;
    }

    public void Dispose()
    {
        if (_who != LockWho.None)
            ScrubTrace.EndHold(_who, _since);
    }
}

/// <summary>
/// ALWAYS ON (set SPARKYEDIT_SCRUBTRACE=0 to switch it off). Answers, with measured numbers and no guessing, why the Scene Viewer's frame rate is low and why it costs the
/// camera viewer (viewport) frame rate while the playhead is scrubbed.
///
/// Once per second, while anything is being drawn, ONE report is written to
///   - the file  sparkyedit-scrubtrace-YYYYMMDD-HHMMSS.txt  (in the project folder, or next to the exe; SPARKYEDIT_SCRUBTRACE_DIR overrides), and
///   - the Logger window, group "ScrubTrace".
///
/// What is measured (every number is a real timestamp, nothing is estimated):
///   1. WHO HOLDS THE RENDER LOCK and for how long (worker / scene viewer / other UI callers / export), as a share of wall time: the lock budget.
///   2. WHY THE SCENE VIEWER DID NOT DRAW a display tick (throttle / lock busy / previous Present still running / nothing changed), and how much UI-thread time
///      each outcome cost (including the build work that was thrown away).
///   3. For every FAILED TryEnter: who held the lock, for how long it had been held, and whether the lock was RELEASED AND TAKEN AGAIN by somebody else while the
///      Scene Viewer waited (= the lock does not hand over: the waiter starves although the lock is free between two worker frames).
///   4. HOW THE CAMERA VIEWER'S WORKER IS FED: requests posted / replaced before they started, time the worker sat idle waiting for a request, and how quickly the
///      worker asks for the lock again after releasing it (a gap histogram).
///   5. WHAT THE UI THREAD DOES: time per Scene Viewer tick and per camera viewer Tick() as a share of wall time, and the interval between ticks.
///   6. How long the native Presents take (camera viewer: inside the lock; scene viewer: on its presenter thread, outside the lock).
/// The recording itself costs a few timestamps and one tiny lock per event; the report is written on a thread pool thread, never inside the render lock.
/// </summary>
internal static class ScrubTrace
{
    public static readonly bool On = Environment.GetEnvironmentVariable("SPARKYEDIT_SCRUBTRACE") != "0";

    /// <summary>Set by the Scene Viewer: one line of its settings (throttle constants, refresh rate...), written into the file's header.</summary>
    public static Func<string>? ConfigProvider;

    /// <summary>How long the last Scene Viewer TryEnter waited (ms). UI thread only: reset by the caller before a tick, read after it.</summary>
    public static double LastSceneWaitMs;

    private const int Slots = 5; // LockWho values

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly double TickMs = 1000.0 / Stopwatch.Frequency;
    private static readonly long Start = Stopwatch.GetTimestamp();
    private static readonly DateTime StartTime = DateTime.Now;

    private static readonly object Gate = new();
    private static readonly object FileGate = new();
    private static Acc _a = new();
    private static string? _path;

    // ---- who holds the render lock right now: written by the holder (inside the lock), read by anybody (racy on purpose: it is only ever used for the report) ----
    private static int _holder;
    private static long _holderSince;
    private static long _releases;
    private static long _workerReleasedAt;
    private static long _lastSceneStart, _lastCamStart;

    public static long Now() => Stopwatch.GetTimestamp();

    /// <summary>Number of times the render lock was released so far (by any labelled holder). Read before a TryEnter, compared after it.</summary>
    public static long Releases => Interlocked.Read(ref _releases);

    private static double Ms(long ticks) => ticks * TickMs;

    /// <summary>One second of numbers. A fresh one replaces it every second; the old one is formatted outside every lock.</summary>
    private sealed class Acc
    {
        public readonly long Since = Stopwatch.GetTimestamp();
        public bool Scrub;

        // lock holds / waits per LockWho
        public readonly int[] HoldN = new int[Slots];
        public readonly double[] HoldMs = new double[Slots];
        public readonly double[] HoldMax = new double[Slots];
        public readonly int[] WaitN = new int[Slots];
        public readonly double[] WaitMs = new double[Slots];
        public readonly double[] WaitMax = new double[Slots];

        // camera viewer worker
        public int WFrames, WDiscarded, WReqPosted, WReqSuperseded, WLatN, WGapN;
        public double WDecodeMs, WDrawMs, WPresentMs, WPublishMs, WLatMs, WLatMax, WIdleMs;
        public readonly int[] WGap = new int[4]; // <0.1 ms, <1 ms, <5 ms, >= 5 ms between releasing the lock and asking for it again

        // camera viewer Tick() on the UI thread
        public int CamTicks, CamIvN;
        public double CamUiMs, CamUiMax, CamIvSum, CamIvMax, CamHz;

        // scene viewer: one display tick = one entry
        public int STicks, SIvN, SThrottleN, SThrRetry, SThrGap, SBuildN;
        public readonly int[] SOut = new int[7];
        public double SUiMs, SUiMax, SIvSum, SIvMax, SGapSum, SHoldEmaSum, SBuildMs, SWastedMs, SWaitMs, SInsideMs;

        // scene viewer TryEnter
        public int SOk, SFail, SOkRelN, SFailRelN;
        public long SOkRel, SFailRel, SFailRelMax;
        public double SOkWaitMs, SOkWaitMax, SFailWaitMs, SFailHolderAgeMs;
        public readonly int[] SFailHolder = new int[Slots];

        // the scene viewer's presenter thread (native)
        public int PCount;
        public double PSum, PMax;

        // presenter thread diagnostics, [0] = camera viewer, [1] = scene viewer: wake sum / max, overlapping Presents, their ms, duration buckets (<1, <4, <8, >=8 ms)
        public readonly double[][] Diag = { new double[24], new double[24] };
        public readonly double[] DiagWakeMax = new double[2];
    }

    // ================================================================ the render lock ================================================================

    /// <summary>
    /// Call as the FIRST statement inside <c>lock (_renderLock)</c> (or right after a successful <c>Monitor.TryEnter</c>). <paramref name="waitFrom"/> = timestamp taken just before
    /// asking for the lock (0 = unknown). <paramref name="releasesBefore"/> = <see cref="Releases"/> at that moment (-1 = unknown): the difference is how many times the lock changed hands while we waited.
    /// </summary>
    internal static ScrubHold Hold(LockWho who, long waitFrom = 0, long releasesBefore = -1)
    {
        if (!On)
            return default;

        long now = Stopwatch.GetTimestamp();
        long handoffs = releasesBefore >= 0 ? Interlocked.Read(ref _releases) - releasesBefore : 0;
        Volatile.Write(ref _holderSince, now);
        Volatile.Write(ref _holder, (int)who);

        if (waitFrom != 0)
        {
            double wait = Ms(now - waitFrom);
            if (who == LockWho.Scene)
                LastSceneWaitMs = wait;
            lock (Gate)
            {
                Acc a = _a;
                int i = (int)who;
                a.WaitN[i]++;
                a.WaitMs[i] += wait;
                if (wait > a.WaitMax[i])
                    a.WaitMax[i] = wait;
                if (who == LockWho.Scene)
                {
                    a.SOk++;
                    a.SOkWaitMs += wait;
                    if (wait > a.SOkWaitMax)
                        a.SOkWaitMax = wait;
                    a.SOkRel += handoffs;
                    if (handoffs > 0)
                        a.SOkRelN++;
                }
            }
        }
        return new ScrubHold(who, now);
    }

    internal static void EndHold(LockWho who, long since)
    {
        long now = Stopwatch.GetTimestamp();
        Volatile.Write(ref _holder, 0);
        Interlocked.Increment(ref _releases);
        double held = Ms(now - since);
        lock (Gate)
        {
            Acc a = _a;
            int i = (int)who;
            a.HoldN[i]++;
            a.HoldMs[i] += held;
            if (held > a.HoldMax[i])
                a.HoldMax[i] = held;
            if (who == LockWho.Worker)
                _workerReleasedAt = now;
        }
    }

    /// <summary>The Scene Viewer's TryEnter timed out. Records who held the lock, for how long, and whether the lock changed hands during the wait.</summary>
    internal static void SceneTryFailed(long waitFrom, long releasesBefore)
    {
        if (!On)
            return;
        long now = Stopwatch.GetTimestamp();
        double wait = Ms(now - waitFrom);
        LastSceneWaitMs = wait;
        int holder = Volatile.Read(ref _holder); // racy: the holder may have changed since; good enough for a count over thousands of failures
        double age = holder != 0 ? Ms(now - Volatile.Read(ref _holderSince)) : 0;
        long handoffs = Interlocked.Read(ref _releases) - releasesBefore;
        lock (Gate)
        {
            Acc a = _a;
            a.SFail++;
            a.SFailWaitMs += wait;
            a.SFailHolder[holder >= 0 && holder < Slots ? holder : 0]++;
            a.SFailHolderAgeMs += age;
            a.SFailRel += handoffs;
            if (handoffs > a.SFailRelMax)
                a.SFailRelMax = handoffs;
            if (handoffs > 0)
                a.SFailRelN++;
        }
    }

    // ================================================================ camera viewer worker ================================================================

    /// <summary>Worker thread, just BEFORE asking for the render lock. Returns the timestamp to hand to <see cref="Hold"/> (0 when off). Also records how long the worker took to ask again after its last release.</summary>
    internal static long WorkerWaitBegin()
    {
        if (!On)
            return 0;
        long now = Stopwatch.GetTimestamp();
        lock (Gate)
        {
            if (_workerReleasedAt != 0)
            {
                double gap = Ms(now - _workerReleasedAt);
                if (gap < 50.0)
                {
                    Acc a = _a;
                    a.WGap[gap < 0.1 ? 0 : gap < 1.0 ? 1 : gap < 5.0 ? 2 : 3]++;
                    a.WGapN++;
                }
            }
        }
        return now;
    }

    /// <summary>Worker thread, inside the lock, after the frame was drawn.</summary>
    internal static void WorkerFrame(double decodeMs, double drawMs, double presentMs, double publishMs)
    {
        if (!On)
            return;
        lock (Gate)
        {
            Acc a = _a;
            a.WFrames++;
            a.WDecodeMs += decodeMs;
            a.WDrawMs += drawMs;
            a.WPresentMs += presentMs;
            a.WPublishMs += publishMs;
        }
    }

    /// <summary>Worker thread: the frame was decoded but not drawn (the plan changed meanwhile).</summary>
    internal static void WorkerDiscard()
    {
        if (!On)
            return;
        lock (Gate)
            _a.WDiscarded++;
    }

    /// <summary>UI thread (PreviewWorker.Request): the camera viewer asked for a picture. superseded = the previous request had not even started.</summary>
    internal static void RequestPosted(bool superseded)
    {
        if (!On)
            return;
        lock (Gate)
        {
            _a.WReqPosted++;
            if (superseded)
                _a.WReqSuperseded++;
        }
    }

    /// <summary>Worker thread: it sat in WaitOne (nothing to do) for this long. Capped at 50 ms per wait so one long idle period does not distort a second.</summary>
    internal static void WorkerIdle(long ticks)
    {
        if (!On)
            return;
        double ms = Math.Min(Ms(ticks), 50.0);
        lock (Gate)
            _a.WIdleMs += ms;
    }

    /// <summary>Worker thread: a request starts being decoded; createdTicks = when the UI thread posted it.</summary>
    internal static void WorkerStart(long createdTicks)
    {
        if (!On || createdTicks == 0)
            return;
        double ms = Ms(Stopwatch.GetTimestamp() - createdTicks);
        lock (Gate)
        {
            Acc a = _a;
            a.WLatN++;
            a.WLatMs += ms;
            if (ms > a.WLatMax)
                a.WLatMax = ms;
        }
    }

    // ================================================================ UI thread ticks ================================================================

    /// <summary>UI thread: one camera viewer Tick() (the code that posts the scrub request to the worker) ran from <paramref name="t0"/> to <paramref name="t1"/>.</summary>
    internal static void CameraTick(long t0, long t1, bool scrubbing, double refreshHz)
    {
        if (!On)
            return;
        Acc? done = null;
        lock (Gate)
        {
            Acc a = _a;
            if (_lastCamStart != 0)
            {
                double iv = Ms(t0 - _lastCamStart);
                if (iv < 1000.0)
                {
                    a.CamIvN++;
                    a.CamIvSum += iv;
                    if (iv > a.CamIvMax)
                        a.CamIvMax = iv;
                }
            }
            _lastCamStart = t0;
            double ui = Ms(t1 - t0);
            a.CamTicks++;
            a.CamUiMs += ui;
            if (ui > a.CamUiMax)
                a.CamUiMax = ui;
            a.CamHz = refreshHz;
            a.Scrub |= scrubbing;
            if (Ms(t1 - a.Since) >= 1000.0)
            {
                done = a;
                _a = new Acc();
            }
        }
        if (done != null)
            Report(done, t1);
    }

    /// <summary>The Scene Viewer's presenter thread (native): Presents finished since the last draw, their total and worst duration (ms).</summary>
    internal static void Presenter(double sumMs, double maxMs, int count)
    {
        if (!On || count <= 0)
            return;
        lock (Gate)
        {
            Acc a = _a;
            a.PCount += count;
            a.PSum += sumMs;
            if (maxMs > a.PMax)
                a.PMax = maxMs;
        }
    }

    /// <summary>Presenter thread diagnostics (native) of one renderer since its last call: v = wake sum, wake max, overlapping count, overlapping ms, 4 duration buckets.</summary>
    internal static void PresentDiag(bool scene, double[] v)
    {
        if (!On)
            return;
        int i = scene ? 1 : 0;
        lock (Gate)
        {
            Acc a = _a;
            for (int k = 0; k < 22; k++)
            {
                if (k == 1)
                    a.DiagWakeMax[i] = Math.Max(a.DiagWakeMax[i], v[1]);
                else if (k >= 18)
                    a.Diag[i][k] = v[k]; // the swap chain's own settings: not summed
                else
                    a.Diag[i][k] += v[k];
            }
        }
    }

    /// <summary>UI thread: one Scene Viewer display tick (OnAnimationFrame) ran from <paramref name="t0"/> to <paramref name="t1"/> and ended in <paramref name="outcome"/>.</summary>
    internal static void SceneTick(long t0, long t1, SceneOutcome outcome, bool scrubbing, int throttleWhy, double gapMs, double holdEmaMs, double buildMs, double insideMs)
    {
        if (!On)
            return;
        Acc? done = null;
        lock (Gate)
        {
            Acc a = _a;
            if (_lastSceneStart != 0)
            {
                double iv = Ms(t0 - _lastSceneStart);
                if (iv < 1000.0)
                {
                    a.SIvN++;
                    a.SIvSum += iv;
                    if (iv > a.SIvMax)
                        a.SIvMax = iv;
                }
            }
            _lastSceneStart = t0;

            double ui = Ms(t1 - t0);
            a.STicks++;
            a.SOut[(int)outcome]++;
            a.SUiMs += ui;
            if (ui > a.SUiMax)
                a.SUiMax = ui;
            a.Scrub |= scrubbing;

            if (scrubbing)
            {
                a.SThrottleN++;
                a.SGapSum += gapMs;
                a.SHoldEmaSum += holdEmaMs;
            }

            if (outcome == SceneOutcome.Throttled)
            {
                if (throttleWhy == 1)
                    a.SThrRetry++;
                else
                    a.SThrGap++;
            }
            else if (outcome is SceneOutcome.Idle or SceneOutcome.Drawn or SceneOutcome.LockBusy or SceneOutcome.PresentBusy)
            {
                a.SBuildN++;
                a.SBuildMs += buildMs;
                if (outcome is SceneOutcome.LockBusy or SceneOutcome.PresentBusy)
                    a.SWastedMs += buildMs; // the scene was resolved, built and hashed for nothing
                if (outcome != SceneOutcome.Idle)
                    a.SWaitMs += LastSceneWaitMs;
                if (outcome == SceneOutcome.Drawn)
                    a.SInsideMs += insideMs;
            }

            if (Ms(t1 - a.Since) >= 1000.0)
            {
                done = a;
                _a = new Acc();
            }
        }
        if (done != null)
            Report(done, t1);
    }

    // ================================================================ the report ================================================================

    private static string N0(double v) => v.ToString("0", Inv);
    private static string N1(double v) => v.ToString("0.0", Inv);
    private static string N2(double v) => v.ToString("0.00", Inv);
    private static double Avg(double sum, double n) => n > 0 ? sum / n : 0;
    private static string Pct(double part, double whole) => whole > 0 ? N0(100.0 * part / whole) : "0";

    private static void Report(Acc a, long now)
    {
        double wallMs = Ms(now - a.Since);
        if (wallMs <= 0)
            return;
        double secs = wallMs / 1000.0;

        int sceneDraws = a.SOut[(int)SceneOutcome.Drawn];
        int sceneActive = sceneDraws + a.SOut[(int)SceneOutcome.LockBusy] + a.SOut[(int)SceneOutcome.PresentBusy] + a.SOut[(int)SceneOutcome.Throttled];
        if (a.WFrames == 0 && sceneActive == 0)
            return; // nothing was being drawn: no line

        int w = (int)LockWho.Worker, s = (int)LockWho.Scene, u = (int)LockWho.UiOther, x = (int)LockWho.Export;
        StringBuilder sb = new();

        sb.Append("t+").Append(N1(Ms(now - Start) / 1000.0)).Append("s  window ").Append(N2(secs)).Append("s  |  ")
          .Append(a.Scrub ? "PLAYHEAD SCRUBBING" : "not scrubbing").Append("  |  scene viewer ").Append(a.STicks > 0 ? "OPEN" : "closed").Append('\n');

        // ---- camera viewer ----
        sb.Append("CAMERA VIEWER (viewport)  worker frames ").Append(N0(a.WFrames / secs)).Append("/s")
          .Append(" | requests posted ").Append(N0(a.WReqPosted / secs)).Append("/s, replaced before they started ").Append(N0(a.WReqSuperseded / secs)).Append("/s")
          .Append(" | frames decoded but dropped ").Append(N0(a.WDiscarded / secs)).Append("/s")
          .Append(" | worker idle, waiting for a request: ").Append(Pct(a.WIdleMs, wallMs)).Append("% of time\n");
        sb.Append("   per frame (ms): lock wait ").Append(N1(Avg(a.WaitMs[w], a.WaitN[w])))
          .Append(" (max ").Append(N1(a.WaitMax[w])).Append(") | decode ").Append(N1(Avg(a.WDecodeMs, a.WFrames)))
          .Append(" | draw+Present ").Append(N1(Avg(a.WDrawMs, a.WFrames))).Append(" (native Present alone ").Append(N1(Avg(a.WPresentMs, a.WFrames)))
          .Append(") | publish-to-scene-viewer ").Append(N2(Avg(a.WPublishMs, a.WFrames)))
          .Append(" | lock held per frame avg ").Append(N1(Avg(a.HoldMs[w], a.HoldN[w]))).Append(" max ").Append(N1(a.HoldMax[w]))
          .Append(" | request posted -> decode starts: avg ").Append(N1(Avg(a.WLatMs, a.WLatN))).Append(" max ").Append(N1(a.WLatMax)).Append('\n');
        sb.Append("   after releasing the lock the worker asks for it again within: <0.1 ms ").Append(Pct(a.WGap[0], a.WGapN))
          .Append("%, <1 ms ").Append(Pct(a.WGap[1], a.WGapN)).Append("%, <5 ms ").Append(Pct(a.WGap[2], a.WGapN))
          .Append("%, >=5 ms ").Append(Pct(a.WGap[3], a.WGapN)).Append("%  (n=").Append(a.WGapN).Append(")\n");
        sb.Append("   camera viewer Tick() on the UI thread: ").Append(N0(a.CamTicks / secs)).Append("/s, avg ").Append(N2(Avg(a.CamUiMs, a.CamTicks)))
          .Append(" ms, max ").Append(N1(a.CamUiMax)).Append(" ms | start-to-start interval avg ").Append(N1(Avg(a.CamIvSum, a.CamIvN)))
          .Append(" max ").Append(N1(a.CamIvMax)).Append(" ms | camera viewer monitor ").Append(N0(a.CamHz)).Append(" Hz\n");

        // ---- scene viewer ----
        if (a.STicks > 0)
        {
            sb.Append("SCENE VIEWER  display ticks ").Append(N0(a.STicks / secs)).Append("/s (interval avg ").Append(N1(Avg(a.SIvSum, a.SIvN))).Append(" max ").Append(N1(a.SIvMax))
              .Append(" ms) | per second: DREW ").Append(N0(sceneDraws / secs))
              .Append(" | lock busy (scene built then thrown away) ").Append(N0(a.SOut[(int)SceneOutcome.LockBusy] / secs))
              .Append(" | previous Present still running ").Append(N0(a.SOut[(int)SceneOutcome.PresentBusy] / secs))
              .Append(" | throttled ").Append(N0(a.SOut[(int)SceneOutcome.Throttled] / secs)).Append(" (retry back-off ").Append(N0(a.SThrRetry / secs))
              .Append(", lock-share gap ").Append(N0(a.SThrGap / secs)).Append(")")
              .Append(" | nothing changed ").Append(N0(a.SOut[(int)SceneOutcome.Idle] / secs))
              .Append(" | not ready / export running ").Append(N0((a.SOut[(int)SceneOutcome.NotReady] + a.SOut[(int)SceneOutcome.ExportRunning]) / secs)).Append('\n');
            sb.Append("   throttle inputs while scrubbing: required gap between draws avg ").Append(N1(Avg(a.SGapSum, a.SThrottleN)))
              .Append(" ms (-> at most ").Append(N0(Avg(a.SGapSum, a.SThrottleN) > 0 ? 1000.0 / Avg(a.SGapSum, a.SThrottleN) : 0))
              .Append(" draws/s), smoothed lock hold of one scene draw avg ").Append(N1(Avg(a.SHoldEmaSum, a.SThrottleN))).Append(" ms\n");
            sb.Append("   TryEnter on the render lock: succeeded ").Append(N0(a.SOk / secs)).Append("/s, TIMED OUT ").Append(N0(a.SFail / secs)).Append("/s\n");
            if (a.SFail > 0)
            {
                sb.Append("      on TIMEOUT: holder was worker ").Append(a.SFailHolder[w]).Append(", scene viewer ").Append(a.SFailHolder[s])
                  .Append(", other UI caller ").Append(a.SFailHolder[u]).Append(", export ").Append(a.SFailHolder[x])
                  .Append(", nobody/unlabelled ").Append(a.SFailHolder[0])
                  .Append(" | that holder had held it for avg ").Append(N1(Avg(a.SFailHolderAgeMs, a.SFail))).Append(" ms")
                  .Append(" | waited avg ").Append(N1(Avg(a.SFailWaitMs, a.SFail))).Append(" ms\n");
                sb.Append("      during the failed wait the lock was RELEASED and taken again (hand-offs that did not go to us) in ").Append(Pct(a.SFailRelN, a.SFail))
                  .Append("% of the timeouts (avg ").Append(N1(Avg(a.SFailRel, a.SFail))).Append(", max ").Append(a.SFailRelMax).Append(" hand-offs)\n");
            }
            if (a.SOk > 0)
            {
                sb.Append("      on SUCCESS: waited avg ").Append(N1(Avg(a.SOkWaitMs, a.SOk))).Append(" max ").Append(N1(a.SOkWaitMax))
                  .Append(" ms | lock changed hands before we got it in ").Append(Pct(a.SOkRelN, a.SOk)).Append("% of the successes (avg ").Append(N1(Avg(a.SOkRel, a.SOk))).Append(")")
                  .Append(" | one scene draw held the lock avg ").Append(N1(Avg(a.HoldMs[s], a.HoldN[s]))).Append(" max ").Append(N1(a.HoldMax[s])).Append(" ms\n");
            }
            double uiOther = a.SUiMs - a.SBuildMs - a.SWaitMs - a.SInsideMs;
            sb.Append("   UI thread in the scene viewer's tick: ").Append(N0(a.SUiMs / secs)).Append(" ms per second (").Append(Pct(a.SUiMs, wallMs)).Append("% of wall time) = scene build ")
              .Append(N0(a.SBuildMs / secs)).Append(" + waiting for the render lock ").Append(N0(a.SWaitMs / secs)).Append(" + inside the lock (draw calls, queueing the Present) ")
              .Append(N0(a.SInsideMs / secs)).Append(" + other ").Append(N0(Math.Max(0, uiOther) / secs)).Append(" | build work THROWN AWAY (not drawn) ").Append(N0(a.SWastedMs / secs)).Append(" ms/s")
              .Append(" | longest single tick ").Append(N1(a.SUiMax)).Append(" ms\n");
            sb.Append("   scene viewer presenter thread (native Present, outside the lock): ").Append(N0(a.PCount / secs)).Append(" Presents/s, avg ")
              .Append(N1(Avg(a.PSum, a.PCount))).Append(" ms, max ").Append(N1(a.PMax)).Append(" ms\n");
        }

        // ---- why does a Present take long? (presenter threads) ----
        for (int who = 0; who < 2; who++)
        {
            double[] d = a.Diag[who];
            double n = d[4] + d[5] + d[6] + d[7];
            if (n <= 0)
                continue;
            sb.Append(who == 0 ? "CAMERA VIEWER presenter thread: " : "SCENE VIEWER presenter thread: ").Append(N0(n / secs)).Append(" Presents/s | duration <1 ms ").Append(N0(d[4])).Append(", <4 ms ").Append(N0(d[5]))
              .Append(", <8 ms ").Append(N0(d[6])).Append(", >=8 ms ").Append(N0(d[7])).Append(" | queued -> Present started avg ").Append(N2(d[0] / n)).Append(" max ").Append(N1(a.DiagWakeMax[who]))
              .Append(" ms | began while the OTHER viewer's Present was running: ").Append(N0(d[2])).Append(" of ").Append(N0(n)).Append(" (their avg ").Append(N1(d[2] > 0 ? d[3] / d[2] : 0)).Append(" ms)\n");
            sb.Append("   frames already queued for the display when Present was called (all Presents / those that took >= 4 ms): statistics not available ").Append(N0(d[8])).Append('/').Append(N0(d[13]))
              .Append(" | 0 queued ").Append(N0(d[9])).Append('/').Append(N0(d[14])).Append(" | 1 queued ").Append(N0(d[10])).Append('/').Append(N0(d[15]))
              .Append(" | 2 queued ").Append(N0(d[11])).Append('/').Append(N0(d[16])).Append(" | 3+ queued ").Append(N0(d[12])).Append('/').Append(N0(d[17]))
              .Append(" | swap chain: ").Append(N0(d[18])).Append(" buffers, DXGI_SWAP_EFFECT ").Append(N0(d[19])).Append(", flags 0x").Append(((int)d[20]).ToString("X", Inv)).Append(", max frame latency ").Append(N0(d[21])).Append('\n');
        }

        // ---- the budget ----
        double held = a.HoldMs[w] + a.HoldMs[s] + a.HoldMs[u] + a.HoldMs[x];
        sb.Append("RENDER LOCK OCCUPANCY (share of wall time the lock was held): worker ").Append(Pct(a.HoldMs[w], wallMs)).Append("% | scene viewer ").Append(Pct(a.HoldMs[s], wallMs))
          .Append("% | other UI callers ").Append(Pct(a.HoldMs[u], wallMs)).Append("% | export ").Append(Pct(a.HoldMs[x], wallMs))
          .Append("% | FREE ").Append(N0(Math.Max(0, 100.0 - 100.0 * held / wallMs))).Append("%\n");
        sb.Append("UI THREAD BUSY WITH VIEWER TICKS: scene viewer ").Append(Pct(a.SUiMs, wallMs)).Append("% + camera viewer ").Append(Pct(a.CamUiMs, wallMs))
          .Append("% = ").Append(Pct(a.SUiMs + a.CamUiMs, wallMs)).Append("% of wall time");

        Emit(sb.ToString());
    }

    private static void Emit(string text)
    {
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                SparkyLogger.Log(text, "scrub trace", "ScrubTrace");
                WriteFile(text);
            }
            catch
            {
                // a trace must never break the app
            }
        });
    }

    private static string TraceDirectory()
    {
        string? env = Environment.GetEnvironmentVariable("SPARKYEDIT_SCRUBTRACE_DIR");
        if (!string.IsNullOrWhiteSpace(env))
        {
            Directory.CreateDirectory(env);
            return env;
        }
        for (DirectoryInfo? d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "SparkyEdit.csproj")))
                return d.FullName;
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string fallback = string.IsNullOrWhiteSpace(localAppData)
            ? Path.Combine(Path.GetTempPath(), "SparkyEdit", "Logs")
            : Path.Combine(localAppData, "SparkyEdit", "Logs");
        Directory.CreateDirectory(fallback);
        return fallback;
    }

    private static void WriteFile(string text)
    {
        lock (FileGate)
        {
            if (_path == null)
            {
                _path = Path.Combine(TraceDirectory(), $"sparkyedit-scrubtrace-{StartTime:yyyyMMdd-HHmmss}.txt");
                File.AppendAllText(_path, Header(), new UTF8Encoding(false));
                SparkyLogger.Log("The scrub trace is written to " + _path, "scrub trace", "ScrubTrace");
            }
            File.AppendAllText(_path, text + "\r\n\r\n", new UTF8Encoding(false));
        }
    }

    private static string Header()
    {
        string config;
        try
        {
            config = ConfigProvider?.Invoke() ?? "(the scene viewer has not been opened yet)";
        }
        catch (Exception ex)
        {
            config = "(config unavailable: " + ex.Message + ")";
        }

        StringBuilder sb = new();
        sb.Append("SPARKYEDIT SCRUB TRACE  ").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", Inv)).Append("  pid ").Append(Environment.ProcessId)
          .Append("  ").Append(Environment.OSVersion).Append("  ").Append(Environment.ProcessorCount).Append(" logical cores\r\n");
        sb.Append("scene viewer settings: ").Append(config).Append("\r\n");
        sb.Append("environment: ");
        foreach (string name in new[] { "SPARKYEDIT_STALLWATCH", "SPARKYEDIT_LOCKPROBE", "SPARKYEDIT_VIEW_ASYNC_PRESENT", "SPARKYEDIT_VIEW_PRESENT_INTERVAL", "SPARKYEDIT_PRESENT_INTERVAL", "SPARKYEDIT_GPU_WAIT", "SPARKYEDIT_GPU_TIMING", "SPARKYEDIT_CAM_PRESENT_TEARING", "SPARKYEDIT_CAM_MAX_LATENCY" })
            sb.Append(name).Append('=').Append(Environment.GetEnvironmentVariable(name) ?? "(unset)").Append("  ");
        sb.Append("\r\n\r\n");
        sb.Append("HOW TO READ (one block per second while something is drawn)\r\n");
        sb.Append("  RENDER LOCK OCCUPANCY   the lock is ONE resource shared by the camera viewer's worker and the scene viewer; the shares + FREE add up to 100%.\r\n");
        sb.Append("  on TIMEOUT: holder      who held the lock when the scene viewer gave up waiting (the scene viewer blocks the UI thread for the whole wait).\r\n");
        sb.Append("  RELEASED and taken again  >0% means the lock WAS free at least once while the scene viewer waited, yet somebody else got it first (it does not hand over).\r\n");
        sb.Append("  after releasing ... asks again within  small values = the worker re-requests the lock at once (no free window for the scene viewer).\r\n");
        sb.Append("  worker idle, waiting for a request  large = the worker is starved of requests (the UI thread is not feeding it), not of the lock.\r\n");
        sb.Append("  UI THREAD BUSY WITH VIEWER TICKS  both viewers' ticks run on the ONE UI thread, one after the other.\r\n");
        sb.Append("  scene viewer fps shown in its HUD = DREW per second.\r\n");
        sb.Append("  Compare: scrub with the scene viewer CLOSED (baseline), then OPEN.\r\n\r\n");
        return sb.ToString();
    }
}
