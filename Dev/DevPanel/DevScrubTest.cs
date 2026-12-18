namespace SparkyEdit.Dev;

using Avalonia.Controls;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.TimelinePanel.Features;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Diagnostics;
using System.Linq;
using System.Threading;

/// <summary>
/// Scrubs the playhead over the whole clip, back and forth, through the same view state a mouse drag on the ruler uses
/// (<see cref="TimelineViewState.IsScrubbing"/> + <see cref="TimelineViewState.PlayheadFramePreview"/>, which the viewers follow). The project is made by
/// tools/make_scrub_project.py: ONE synthetic H.264 video (1080p60, 1 s GOP, B-frames) with a different picture on every frame, so every step needs a new decode.
/// The project itself is never changed: the playhead stays where it was and the scrub is switched off when the test stops.
///
/// Timeline of a run: the editor sits idle for <see cref="IdleLeadSeconds"/> (the GPU baseline: the desktop, the compositor and SparkyEdit doing nothing),
/// then scrubs; the measure phase starts <see cref="WarmUpSeconds"/> after the first scrub step, so the decoder is open and warm.
///
/// Goal, and what the report checks:
///   - the Viewer draws 700+ frames a second while scrubbing (counted in PreviewWorker, per frame decoded + drawn + submitted; the POC reaches 705 on this card, see devout/scrub/poc),
///   - the GPU 3D number the viewer HUD shows stays within what the POC needs for that rate (the card's utilization scaled by clock; 0 % on an idle desktop),
///   - the picture really changes (the recording shows a new picture between captures), and the UI thread keeps its frame rate.
/// The playhead is moved by a thread of its own at ~1 kHz (a fast drag on the ruler: pointer events come faster than the display refreshes), NOT once per UI frame:
/// the viewer has to pick up every new position as fast as the worker can draw it.
/// <c>python run.py --autotest scrub</c> runs it by itself and writes devout/scrub/.
/// </summary>
internal sealed class ScrubTest : IDevTest
{
    /// <summary>Seconds for one pass over the whole clip. 2 s over 1800 frames = 900 frames a second asked for: more than the goal, so the viewer is never starved and has to skip a few.</summary>
    private const double SweepSeconds = 2.0;

    /// <summary>Idle time at the start of the run: the GPU baseline is taken here.</summary>
    private const double IdleLeadSeconds = 2.5;

    /// <summary>Scrubbing time before the measure phase starts (video decoder opens, caches fill).</summary>
    private const double WarmUpSeconds = 1.5;

    /// <summary>The goal in frames a second (the POC draws 705 on this card with the same decoder). The check passes from the goal itself.</summary>
    private const double GoalFps = 700.0;
    private const double Tolerance = 1.0;

    /// <summary>The goal for the GPU: percent. The POC at 705 fps shows 25.6 % in HUD terms (28 % whole card, NVDEC 83 %): drawing 4x more pictures than a 165 Hz display needs cannot cost less than the POC's own figure.</summary>
    private const double GpuLimitPercent = 30.0;

    /// <summary>How often the playhead driver thread moves the playhead (ms).</summary>
    private const int DriverIntervalMs = 1;

    private static readonly bool s_diagNoCanvas = Environment.GetEnvironmentVariable("SPARKYEDIT_DIAG_SCRUB_NO_CANVAS") == "1"; // experiment only

    /// <summary>SPARKYEDIT_SCRUB_EMPTY=1: scrub the EMPTY part of the timeline (past the end of the clip, same number of frames, nothing to decode), to see what the viewer + 3D cost without any video.</summary>
    private static readonly bool s_empty = Environment.GetEnvironmentVariable("SPARKYEDIT_SCRUB_EMPTY") == "1";

    private const int EmptyGapFrames = 60;

    /// <summary>The sweep length when the timeline has no clips (a project made with tools/make_scrub_project.py --empty).</summary>
    private const int EmptyTimelineSpanFrames = 1800;

    /// <summary>
    /// How the playhead moves. SPARKYEDIT_SCRUB_MODE: "mixed" (default) cycles through all four patterns below, <see cref="SegmentSeconds"/> each (the 6 s measure phase sees each once),
    /// "sweep" is the old steady back-and-forth over the clip (2 s a pass), "aggressive" cycles only the fast patterns (fast sweep, jitter, random jumps).
    /// slow   : one pass over the clip in 6 s, like a careful drag.
    /// fast   : one pass in 2 s (900 frames a second asked for).
    /// jitter : the pointer shakes +-40 frames at ~40 Hz while it drifts along the clip, so the direction changes every 12 ms (back-and-forth inside a GOP).
    /// jump   : a new random frame anywhere in the clip every 5 ms (200 seeks a second), the worst case for the decoder (every step is a seek into another GOP).
    /// </summary>
    private static readonly string s_mode = (Environment.GetEnvironmentVariable("SPARKYEDIT_SCRUB_MODE") ?? "mixed").Trim().ToLowerInvariant();

    private const double SegmentSeconds = 1.5;
    private static readonly string[] s_mixedPatterns = { "slow", "fast", "jitter", "jump" };
    private static readonly string[] s_aggressivePatterns = { "fast", "jitter", "jump" };

    private const string ScrubProbe = "viewer.scrub-frame";

    private TimelineViewState? _state;
    private ITimelineCanvas? _canvas;
    private bool _savedScrubbing;
    private int _savedPreview;
    private int _lastFrame;
    private TimeSpan _t0;
    private bool _first;
    private Thread? _driver;
    private volatile bool _driverRun;
    private long _driverStartTicks;
    private DevGpuSampler? _gpu;
    private DevGpuSummary? _gpuSummary;
    private double _measureFrom;
    private int _clipFrames;
    private int _scrubBase;   // first frame of the sweep: 0 over the clip, past the clip's end when scrubbing the empty part

    public string Key => "scrub";
    public string Name => "Scrubbing (700+ fps)";
    public string Description => "Moves the playhead back and forth over a synthetic 1080p60 video, forever, like dragging the ruler faster than the viewer can draw. " +
        "Watch the viewer fps and GPU 3D in its HUD. Click again to stop. Use the benchmark button (or python run.py --autotest scrub) for the pass / fail report.";
    public string PassHeadline => "scrubbing is smooth and cheap";
    public double SettleSeconds => IdleLeadSeconds + WarmUpSeconds;

    public void Start(Window main)
    {
        TimelineContext context = TimelineContext.Instance;
        _state = context.ActiveState;
        _canvas = context.ActiveCanvas;
        Timeline? timeline = context.ActiveTimeline;
        if (_state == null || timeline == null)
        {
            Console.Error.WriteLine("[dev] scrub test: no timeline is open");
            return;
        }
        PlaybackManager.Instance.StopPlayback();
        _savedScrubbing = _state.IsScrubbing;
        _savedPreview = _state.PlayheadFramePreview;
        _clipFrames = timeline.Clips.Select(c => c.Start + c.Duration).DefaultIfEmpty(0).Max();
        _lastFrame = Math.Max(1, (_clipFrames > 0 ? _clipFrames : EmptyTimelineSpanFrames) - 1); // no clips at all: sweep as many frames as the video project does
        _scrubBase = s_empty ? _clipFrames + EmptyGapFrames : 0;
        _first = true;

        // Sampling starts now, with the editor idle: the first seconds are the baseline
        _gpuSummary = null;
        _gpu?.Dispose();
        _gpu = new DevGpuSampler();
        if (!_gpu.Start())
        {
            _gpu.Dispose();
            _gpu = null; // no nvidia-smi: the GPU checks say so
        }
    }

    public void OnFrame(Window main, TimeSpan time)
    {
        if (_state == null)
            return;
        if (_first)
        {
            _t0 = time;
            _first = false;
            StartDriver();
        }
        double t = (time - _t0).TotalSeconds;
        if (t < IdleLeadSeconds)
            return; // idle: the baseline

        // The playhead itself is moved by the driver thread; the UI frame only redraws the needle
        if (!s_diagNoCanvas)
            _canvas?.Invalidate(); // like ApplyScrub: the needle follows
    }

    /// <summary>Starts the thread that moves the playhead (the pointer of a fast scrub: ~1 kHz, independent of the UI frame rate).</summary>
    private void StartDriver()
    {
        TimelineViewState? state = _state;
        if (state == null)
            return;
        _driverStartTicks = Stopwatch.GetTimestamp();
        _driverRun = true;
        int lastFrame = _lastFrame;
        int scrubBase = _scrubBase;
        _driver = new Thread(() =>
        {
            var rng = new Random(12345); // fixed seed: every run jumps to the same frames
            double nextJumpAt = 0, jumpU = 0;
            while (_driverRun)
            {
                double t = Stopwatch.GetElapsedTime(_driverStartTicks).TotalSeconds;
                if (t >= IdleLeadSeconds)
                {
                    double ts = t - IdleLeadSeconds;
                    string pattern = s_mode == "sweep" ? "fast"
                        : (s_mode == "aggressive" ? s_aggressivePatterns : s_mixedPatterns)[(int)(ts / SegmentSeconds) % (s_mode == "aggressive" ? s_aggressivePatterns.Length : s_mixedPatterns.Length)];
                    double u; // 0..1 over the clip
                    switch (pattern)
                    {
                        case "slow":
                            u = TriangleWave(ts / 6.0);
                            break;
                        case "jitter":
                        {
                            double drift = TriangleWave(ts / 8.0);
                            double shake = Math.Sin(ts * 2 * Math.PI * 40.0) * 40.0 / Math.Max(1, lastFrame);
                            u = Math.Clamp(drift + shake, 0.0, 1.0);
                            break;
                        }
                        case "jump":
                            if (ts >= nextJumpAt)
                            {
                                jumpU = rng.NextDouble();
                                nextJumpAt = ts + 0.005;
                            }
                            u = jumpU;
                            break;
                        default: // "fast" and "sweep"
                            u = TriangleWave(ts / SweepSeconds / 2.0);
                            break;
                    }
                    state.PlayheadFramePreview = scrubBase + (int)Math.Round(u * lastFrame);
                    state.IsScrubbing = true;
                }
                Thread.Sleep(DriverIntervalMs);
            }
        })
        { IsBackground = true, Name = "Scrub test playhead driver" };
        _driver.Start();
    }

    /// <summary>0 -> 1 -> 0 with period 1 (x in periods).</summary>
    private static double TriangleWave(double x)
    {
        double ph = x % 1.0 * 2.0;
        return ph <= 1.0 ? ph : 2.0 - ph;
    }

    private void StopDriver()
    {
        _driverRun = false;
        _driver?.Join(500);
        _driver = null;
    }

    public void Stop(Window main)
    {
        StopDriver(); // before the saved position is put back: the driver must not write over it
        if (_state != null)
        {
            _state.IsScrubbing = _savedScrubbing;
            _state.PlayheadFramePreview = _savedPreview;
            _canvas?.Invalidate();
        }
        _state = null;
        _canvas = null;
        _gpu?.Dispose();
        _gpu = null;
    }

    public void MeasureStarted(Window main) => _measureFrom = _gpu?.Now ?? 0;

    public void MeasureEnded(Window main)
    {
        if (_gpu == null)
            return;
        double to = _gpu.Now;
        _gpu.Stop();
        // Baseline: the idle seconds, without the first 0.4 s (nvidia-smi's first readings are averages over the time before we started)
        _gpuSummary = _gpu.Summarize(_measureFrom, to, 0.4, IdleLeadSeconds - 0.1);
        _gpu.Dispose();
        _gpu = null;
    }

    /// <summary>Writes gpu.csv next to the report: one row per nvidia-smi sample of the measure phase (seconds, core clock MHz, HUD-style 3D %, raw utilization %), with the idle
    /// baseline (%, MHz) repeated on every row so a plot can draw it as a flat line. Dev output only; a failure here must never fail the test.</summary>
    private static void DumpGpuSeries(string folder, DevGpuSummary? g)
    {
        if (g == null || string.IsNullOrEmpty(folder))
            return;
        try
        {
            var inv = CultureInfo.InvariantCulture;
            var sb = new System.Text.StringBuilder("seconds,clock_mhz,gpu3d_hud_pct,util_raw_pct,idle_baseline_pct,idle_clock_mhz,top_clock_mhz\n");
            int n = Math.Min(Math.Min(g.SeriesT.Length, g.SeriesClk.Length), Math.Min(g.SeriesHud.Length, g.SeriesUtil.Length));
            for (int i = 0; i < n; i++)
                sb.Append(g.SeriesT[i].ToString("0.000", inv)).Append(',').Append(g.SeriesClk[i].ToString("0", inv)).Append(',')
                  .Append(g.SeriesHud[i].ToString("0.0", inv)).Append(',').Append(g.SeriesUtil[i].ToString("0.0", inv)).Append(',')
                  .Append(g.BaselineAvg.ToString("0.00", inv)).Append(',').Append(g.IdleClkAvg.ToString("0", inv)).Append(',')
                  .Append(g.ClkTop.ToString("0", inv)).Append('\n');
            System.IO.File.WriteAllText(System.IO.Path.Combine(folder, "gpu.csv"), sb.ToString());
        }
        catch
        {
        }
    }

    public List<DevCheck>? Checks(DevReport r)
    {
        var inv = CultureInfo.InvariantCulture;
        string F(double v, string f = "0.0") => v.ToString(f, inv);
        double hz = r.MonitorHz > 1 ? r.MonitorHz : 60;
        var list = new List<DevCheck>();
        void Add(string name, string value, string target, bool pass) => list.Add(new DevCheck(name, value, target, pass));
        r.Gpu = _gpuSummary;
        DumpGpuSeries(r.Folder, _gpuSummary);

        double needFps = GoalFps * Tolerance;
        DevProbeStat? scrub = r.Probes.FirstOrDefault(p => p.Name.StartsWith(ScrubProbe));
        double fps = scrub?.CallsPerSecond ?? 0;
        Add("Viewer frames drawn while scrubbing", scrub != null ? $"{F(fps)} fps" : "none drawn", $">= {F(needFps, "0")} fps (goal {GoalFps:0})", fps >= needFps);

        if (_gpuSummary is { } g)
        {
            // The number the viewer HUD shows as "GPU 3D": the card's utilization scaled by clock. This is the goal's number. nvidia-smi pmon's per-process share is NOT
            // used for pass / fail: it read ~1 % while the HUD showed 11 %, so it does not see all the work the scrub causes.
            Add("GPU 3D as the viewer HUD shows it, average", $"{F(g.HudAvg)} % (worst sample {F(g.HudMax, "0")} %, idle desktop {F(g.BaselineAvg)} %)",
                $"<= {GpuLimitPercent:0} %", g.HudAvg <= GpuLimitPercent);
            Add("GPU 3D as the viewer HUD shows it, worst sample", $"{F(g.HudMax, "0")} %", $"<= {GpuLimitPercent:0} %", g.HudMax <= GpuLimitPercent);
        }
        else
        {
            Add("GPU 3D as the viewer HUD shows it", "no nvidia-smi", $"<= {GpuLimitPercent:0} %", false);
        }

        Add("UI frame rate", $"{F(r.AvgFps)} fps", $">= {F(hz * 0.95, "0")} fps", r.AvgFps >= hz * 0.95);
        Add("Slow UI frame p99", $"{F(r.P99)} ms", $"<= {F(1000.0 / hz * 1.5)} ms", r.P99 <= 1000.0 / hz * 1.5);

        // WHICH decoder each video really used. Read from the native per-clip state (recomputed at every open / fallback), not from a label, so a clip that silently fell back to
        // FFmpeg or the CPU fails this check instead of passing as "NVDEC".
        if (OperatingSystem.IsLinux() && !s_empty && _clipFrames > 0)
        {
            var used = SparkyEdit.PlaybackPipeline.VideoAndImageDecoding.VideoDecoderService.Instance.ClipDecoders().Where(c => c.IdleMs >= 0).ToList();
            if (used.Count == 0)
            {
                Add("Every decoded video is on NVDEC direct", "no video was decoded", "all on NVDEC direct", false);
            }
            else
            {
                int direct = used.Count(c => c.Kind == SparkyEdit.PlaybackPipeline.VideoAndImageDecoding.ClipDecoderKind.NvdecDirect);
                string detail = string.Join("; ", used.Select(c => System.IO.Path.GetFileName(c.Path) + ": " + SparkyEdit.PlaybackPipeline.VideoAndImageDecoding.ClipDecoderInfo.KindName(c.Kind) + (c.Reason.Length > 0 ? " (" + c.Reason + ")" : "")));
                Add("Every decoded video is on NVDEC direct", $"{direct} of {used.Count}: {detail}", "all", direct == used.Count);
            }
        }

        DevRecording? rec = r.Recording;
        if (rec != null && rec.Frames > 0)
        {
            double share = 100.0 * rec.UniqueFrames / rec.Frames;
            Add("Picture changes between captures", $"{F(share, "0")} % of {F(rec.Frames / rec.Seconds)} captured fps", ">= 90 %", share >= 90.0);
            Add("Longest freeze of the picture", $"{F(rec.LongestFreezeMs)} ms", "<= 50 ms", rec.LongestFreezeMs <= 50.0);
        }
        else
        {
            Add("Recording", "none", "a recording", false);
        }
        return list;
    }

    public IEnumerable<string> ReportLines(DevReport r)
    {
        var inv = CultureInfo.InvariantCulture;
        string F(double v, string f = "0.0") => v.ToString(f, inv);
        yield return $"scrub: {_clipFrames} frames (1080p60 H.264, 1 s GOP, B-frames), one pass over the clip in {SweepSeconds:0.#} s = {F(_clipFrames / SweepSeconds, "0")} frames a second asked for, " +
            $"goal {GoalFps:0} fps drawn (pass from {GoalFps * Tolerance:0}), GPU under {GpuLimitPercent:0} %";
        if (_clipFrames == 0)
            yield return $"EMPTY TIMELINE: the project has no clips; the playhead sweeps {_lastFrame + 1} frames of nothing, no video is decoded";
        if (s_empty)
            yield return $"EMPTY MODE: the playhead sweeps frames {_scrubBase}..{_scrubBase + _lastFrame}, past the end of the clip ({_clipFrames} frames): no video is decoded, only the empty scene is drawn";
        yield return s_mode == "sweep"
            ? "playhead: steady sweep, 2 s a pass"
            : $"playhead: {s_mode} - patterns {SegmentSeconds:0.#} s each, in this order: {string.Join(", ", s_mode == "aggressive" ? s_aggressivePatterns : s_mixedPatterns)} (slow = 6 s a pass, fast = 2 s a pass, jitter = +-40 frames at 40 Hz, jump = random frame every 5 ms)";
        yield return $"run: {IdleLeadSeconds:0.#} s idle (GPU baseline), then scrubbing, measure phase after {WarmUpSeconds:0.#} s of warm-up";
        DevProbeStat? scrub = r.Probes.FirstOrDefault(p => p.Name.StartsWith(ScrubProbe));
        if (scrub != null)
            yield return $"viewer frames: {scrub.Calls} in the measure phase, decode + draw + submit avg {F(scrub.AvgMs)} ms, p95 {F(scrub.P95Ms)} ms, max {F(scrub.MaxMs)} ms";
        if (_gpuSummary is { } g)
        {
            yield return $"gpu ({g.Name}): idle baseline {F(g.BaselineAvg)} % ({g.BaselineSamples} samples); while scrubbing {g.Samples} samples: whole card avg {F(g.UtilAvg)} %, p95 {F(g.UtilP95, "0")} %, max {F(g.UtilMax, "0")} %; " +
                $"HUD style (scaled by clock) avg {F(g.HudAvg)} %, max {F(g.HudMax, "0")} %; decoder avg {F(g.DecoderAvg)} %; power avg {F(g.PowerAvgW, "0")} W";
            yield return $"gpu core clock while scrubbing: avg {F(g.ClkAvg, "0")} MHz, min {F(g.ClkMin, "0")}, max {F(g.ClkMax, "0")} (card's top clock {F(g.ClkTop, "0")} MHz = {F(g.ClkTop > 0 ? 100.0 * g.ClkAvg / g.ClkTop : 0, "0")} % of it); " +
                $"idle clock {(g.IdleClkAvg > 0 ? F(g.IdleClkAvg, "0") + " MHz" : "n/a")}; utilization at the top clock (util x clock / top clock) avg {F(g.UtilAtTopClkAvg)} % vs raw {F(g.UtilAvg)} %";
            yield return $"info only, not checked (pmon undercounts: it read far less than the HUD number): SparkyEdit process SM share ({g.ProcSamples} samples, one per second) avg {F(g.ProcSmAvg)} %, max {F(g.ProcSmMax, "0")} %; decoder avg {F(g.ProcDecAvg)} %";
        }
        else
        {
            yield return "gpu: nvidia-smi gave no samples (NVIDIA + nvidia-smi are needed to check the GPU goal)";
        }
        yield return "env: " + string.Join(" ", new[] { "SPARKYEDIT_SCRUB_MAX_FPS", "SPARKYEDIT_UI_FPS", "SPARKYEDIT_X11_RENDERING", "SPARKYEDIT_NO_SCENE_VIEWER" }
            .Select(k => k + "=" + (Environment.GetEnvironmentVariable(k) ?? "-")));
    }
}
