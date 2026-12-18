namespace SparkyEdit.Dev;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using SkiaSharp;
using SparkyEdit.Features;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

/// <summary>One pass/fail line of the report: what was measured, what it has to be, and whether it is.</summary>
internal sealed record DevCheck(string Name, string Value, string Target, bool Pass);

/// <summary>What one dev benchmark measured and wrote. Shown in the dev panel and written to disk for the AI harness (same data, same pictures).</summary>
internal sealed class DevReport
{
    public string TestName = "";
    public string Key = "";
    public DateTime When = DateTime.Now;
    public double MonitorHz;
    public int WindowWidth, WindowHeight;
    public double RenderScaling;

    /// <summary>One entry per UI frame of the whole run: time since the run started (s) and time since the frame before it (ms).</summary>
    public double[] Times = Array.Empty<double>();
    public double[] FrameMs = Array.Empty<double>();
    public double MeasureStartSeconds, CaptureStartSeconds;

    // Statistics of the measure phase only (nothing is recorded then, so nothing disturbs it)
    public int Frames;
    public double AvgFps, P50, P95, P99, WorstMs;
    public int Hitches33, LateFrames;

    public DevRecording? Recording;
    public List<DevProbeStat> Probes = new();
    public List<DevCheck> Checks = new();
    public List<DevThreadCpu> Threads = new();
    public string Folder = "";
    public string Text = "";
    public string? Problem;
    public Bitmap? ChartBitmap;

    /// <summary>What report.txt says when every check passes (the test decides: "resizing is smooth", "scrubbing is smooth"...).</summary>
    public string PassHeadline = "resizing is smooth";

    /// <summary>Filled by tests that sample the GPU (see <see cref="DevGpuSampler"/>); null for the others and without nvidia-smi.</summary>
    public DevGpuSummary? Gpu;

    /// <summary>Lines a test adds to report.txt under the RESULT list.</summary>
    public List<string> ExtraLines = new();
}

/// <summary>
/// The harness: runs a test (<see cref="IDevTest"/>), first measuring every UI frame for a few seconds (measure phase, nothing else running), then
/// recording the window at 60 fps with <see cref="DevRecorder"/> (record phase). Writes frames.csv, chart.png, recording_N.jpg, frames/, report.txt
/// to devout/&lt;test&gt;/ in the project folder. Needs a UI thread; the test is driven by the window's own frame callback, the clock that lays
/// out and draws the panels.
/// </summary>
internal static class DevBenchmark
{
    public const double SettleSeconds = 1.0;
    public const double MeasureSeconds = 6.0;

    /// <summary>Recording length in seconds: a multiple of 5 (one picture per 5 s). SPARKYEDIT_DEV_RECORD_SECONDS changes it (5..30).</summary>
    public static double RecordSeconds
    {
        get
        {
            double s = double.TryParse(Environment.GetEnvironmentVariable("SPARKYEDIT_DEV_RECORD_SECONDS"), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : 10;
            return Math.Clamp(Math.Round(s / 5.0) * 5.0, 5, 30);
        }
    }

    public static Task<DevReport> RunAsync(Window main, IDevTest test, Action<string>? status = null)
    {
        var tcs = new TaskCompletionSource<DevReport>();
        new Runner(main, test, status, tcs).Begin();
        return tcs.Task;
    }

    /// <summary>RGB to JPEG (Skia ships with Avalonia). Photographs as PNG are several MB; the pictures have to stay small enough to be read quickly.</summary>
    internal static byte[] Jpeg(byte[] rgb, int width, int height, int quality)
    {
        var rgba = new byte[width * height * 4];
        for (int i = 0, o = 0; i < rgb.Length; i += 3, o += 4)
        {
            rgba[o] = rgb[i];
            rgba[o + 1] = rgb[i + 1];
            rgba[o + 2] = rgb[i + 2];
            rgba[o + 3] = 255;
        }
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque));
        Marshal.Copy(rgba, 0, bitmap.GetPixels(), rgba.Length);
        using SKImage image = SKImage.FromBitmap(bitmap);
        using SKData data = image.Encode(SKEncodedImageFormat.Jpeg, quality);
        return data.ToArray();
    }

    /// <summary>devout/&lt;key&gt; in the project folder (found from the exe upwards), else a temp folder.</summary>
    public static string OutputFolder(string key)
    {
        string? dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir) && !File.Exists(Path.Combine(dir, "SparkyEdit.csproj")))
            dir = Path.GetDirectoryName(dir.TrimEnd(Path.DirectorySeparatorChar));
        string root = string.IsNullOrEmpty(dir) ? Path.Combine(Path.GetTempPath(), "sparkyedit-dev") : dir;
        string folder = Path.Combine(root, "devout", key);
        Directory.CreateDirectory(folder);
        return folder;
    }

    private sealed class Runner
    {
        private enum Phase { Settle, Measure, Record, Done }

        private readonly Window _main;
        private readonly IDevTest _test;
        private readonly Action<string>? _status;
        private readonly TaskCompletionSource<DevReport> _tcs;

        private readonly List<double> _times = new();
        private readonly List<double> _ms = new();
        private Phase _phase = Phase.Settle;
        private TimeSpan _t0 = TimeSpan.MinValue;
        private TimeSpan _last = TimeSpan.MinValue;
        private double _measureStart, _recordStart;
        private IntPtr _xid;
        private DevRecorder? _recorder;
        private int _frameIndexAtMeasureStart;
        private List<DevProbeStat> _probes = new();
        private List<DevThreadCpu> _threads = new();

        public Runner(Window main, IDevTest test, Action<string>? status, TaskCompletionSource<DevReport> tcs)
        {
            _main = main;
            _test = test;
            _status = status;
            _tcs = tcs;
        }

        public void Begin()
        {
            _xid = _main.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            _test.Start(_main);
            _main.RequestAnimationFrame(Frame);
        }

        private void Frame(TimeSpan time)
        {
            try
            {
                if (_t0 == TimeSpan.MinValue)
                    _t0 = time;
                double t = (time - _t0).TotalSeconds;
                if (_last != TimeSpan.MinValue)
                {
                    _times.Add(t);
                    _ms.Add((time - _last).TotalMilliseconds);
                }
                _last = time;

                _test.OnFrame(_main, time);

                switch (_phase)
                {
                    case Phase.Settle:
                        _status?.Invoke("Settling...");
                        if (t >= _test.SettleSeconds)
                        {
                            _phase = Phase.Measure;
                            _measureStart = t;
                            _frameIndexAtMeasureStart = _times.Count;
                            DevProbe.Start();
                            DevProbe.MarkThreads();
                            _test.MeasureStarted(_main);
                        }
                        break;
                    case Phase.Measure:
                        _status?.Invoke($"Measuring {t - _measureStart:0.0} / {MeasureSeconds:0} s");
                        if (t - _measureStart >= MeasureSeconds)
                        {
                            _probes = DevProbe.Stop();
                            _threads = DevProbe.ThreadCpuSinceMark(t - _measureStart);
                            _test.MeasureEnded(_main);
                            _phase = Phase.Record;
                            _recordStart = t;
                            _recorder = new DevRecorder(_xid, RecordSeconds, OutputFolder(_test.Key));
                            _recorder.Start();
                        }
                        break;
                    case Phase.Record:
                        _status?.Invoke($"Recording at 60 fps: {t - _recordStart:0.0} / {RecordSeconds:0} s");
                        if (_recorder!.IsDone || t - _recordStart > RecordSeconds + 60)
                            _phase = Phase.Done;
                        break;
                }

                if (_phase == Phase.Done)
                {
                    _test.Stop(_main);
                    _status?.Invoke("Writing the report...");
                    _ = FinishAsync();
                    return;
                }
                _main.RequestAnimationFrame(Frame);
            }
            catch (Exception ex)
            {
                try { _test.Stop(_main); } catch { }
                _tcs.TrySetException(ex);
            }
        }

        private async Task FinishAsync()
        {
            try
            {
                DevRecording? recording = _recorder != null ? await _recorder.Result : null;
                var r = new DevReport
                {
                    TestName = _test.Name,
                    Key = _test.Key,
                    WindowWidth = (int)(_main.Bounds.Width * _main.RenderScaling),
                    WindowHeight = (int)(_main.Bounds.Height * _main.RenderScaling),
                    RenderScaling = _main.RenderScaling,
                    Times = _times.ToArray(),
                    FrameMs = _ms.ToArray(),
                    MeasureStartSeconds = _measureStart,
                    CaptureStartSeconds = _recordStart,
                    Recording = recording,
                    Probes = _probes,
                    Threads = _threads,
                    Problem = recording?.Problem,
                    Folder = OutputFolder(_test.Key),
                };
                if (OperatingSystem.IsLinux() && LinuxX11.TryGetMonitorRefreshRate(_xid, out double hz))
                    r.MonitorHz = hz;

                Statistics(r);
                r.PassHeadline = _test.PassHeadline;
                r.Checks = _test.Checks(r) ?? Evaluate(r);
                r.ExtraLines = _test.ReportLines(r).ToList();

                // chart.png: the control the panel shows, drawn to a bitmap
                var chart = new DevChart(r);
                int chartH = DevChart.HeightFor(r);
                chart.Measure(new Size(DevChart.PixelWidth, chartH));
                chart.Arrange(new Rect(0, 0, DevChart.PixelWidth, chartH));
                var bitmap = new RenderTargetBitmap(new PixelSize(DevChart.PixelWidth, chartH), new Vector(96, 96));
                bitmap.Render(chart);
                bitmap.Save(Path.Combine(r.Folder, "chart.png"));
                r.ChartBitmap = bitmap;

                WriteText(r);
                _tcs.TrySetResult(r);
            }
            catch (Exception ex)
            {
                _tcs.TrySetException(ex);
            }
        }

        private void Statistics(DevReport r)
        {
            // Measure phase: frames from its start until the record phase begins
            var ms = new List<double>();
            for (int i = _frameIndexAtMeasureStart; i < r.Times.Length && r.Times[i] < _recordStart; i++)
                ms.Add(r.FrameMs[i]);
            if (ms.Count == 0)
                return;
            ms.Sort();
            r.Frames = ms.Count;
            r.AvgFps = ms.Count / (ms.Sum() / 1000.0);
            r.P50 = ms[ms.Count / 2];
            r.P95 = ms[Math.Min(ms.Count - 1, (int)(ms.Count * 0.95))];
            r.P99 = ms[Math.Min(ms.Count - 1, (int)(ms.Count * 0.99))];
            r.WorstMs = ms[^1];
            r.Hitches33 = ms.Count(v => v > 33.4);
            double targetMs = 1000.0 / (r.MonitorHz > 1 ? r.MonitorHz : 60);
            r.LateFrames = ms.Count(v => v > targetMs * 1.5);
        }

        /// <summary>The pass/fail list. "Resizing is great" means every line passes.</summary>
        private static List<DevCheck> Evaluate(DevReport r)
        {
            var inv = CultureInfo.InvariantCulture;
            string F(double v, string f = "0.0") => v.ToString(f, inv);
            double hz = r.MonitorHz > 1 ? r.MonitorHz : 60;
            double interval = 1000.0 / hz;
            DevRecording? rec = r.Recording;
            var list = new List<DevCheck>();
            void Add(string name, string value, string target, bool pass) => list.Add(new DevCheck(name, value, target, pass));

            Add("UI frame rate", $"{F(r.AvgFps)} fps", $">= {F(hz * 0.95, "0")} fps", r.AvgFps >= hz * 0.95);
            double latePct = r.Frames > 0 ? 100.0 * r.LateFrames / r.Frames : 100;
            Add("Late UI frames (> 1.5 x refresh)", $"{F(latePct)} %", "<= 2 %", latePct <= 2.0);
            Add("Slow UI frame p99", $"{F(r.P99)} ms", $"<= {F(interval * 1.5)} ms", r.P99 <= interval * 1.5);

            DevProbeStat? viewerResize = r.Probes.FirstOrDefault(p => p.Name.StartsWith("viewer.swapchain-resize"));
            DevProbeStat? timelineResize = r.Probes.FirstOrDefault(p => p.Name.StartsWith("timeline.swapchain-resize"));
            double worstResize = Math.Max(viewerResize?.MaxMs ?? 0, timelineResize?.MaxMs ?? 0);
            double p95Resize = Math.Max(viewerResize?.P95Ms ?? 0, timelineResize?.P95Ms ?? 0);
            bool haveResize = viewerResize != null || timelineResize != null;
            Add("Swapchain resize on the UI thread, p95 / worst", haveResize ? $"{F(p95Resize)} / {F(worstResize)} ms" : "no resize happened",
                "p95 <= 2 ms, worst <= 8 ms", haveResize && p95Resize <= 2.0 && worstResize <= 8.0);

            DevProbeStat? render = r.Probes.FirstOrDefault(p => p.Name.StartsWith("viewer.render"));
            double perUi = render != null && r.AvgFps > 0 ? render.CallsPerSecond / r.AvgFps : 0;
            Add("Viewer renders per UI frame", render != null ? $"{F(perUi, "0.00")} ({F(render.CallsPerSecond)} per s)" : "no viewer render", ">= 0.90", perUi >= 0.9);

            if (rec != null && rec.Frames > 0)
            {
                double grabbed = rec.Frames / rec.Seconds;
                double share = rec.Frames > 0 ? 100.0 * rec.UniqueFrames / rec.Frames : 0;
                Add("Window changes between captures", $"{F(share, "0")} % of {F(grabbed)} captured fps", ">= 90 %", share >= 90.0);
                Add("Longest freeze of the picture", $"{F(rec.LongestFreezeMs)} ms", "<= 50 ms", rec.LongestFreezeMs <= 50.0);
                Add("Black bars / black viewers (top half)", $"{rec.BadTopFrames} bad frames, worst {F(rec.BlackMaxTop)} % (usual {F(rec.BlackMedianTop)} %)", "0 bad frames", rec.BadTopFrames == 0);
                Add("Black timeline (bottom half)", $"{rec.BadBottomFrames} bad frames, worst {F(rec.BlackMaxBottom)} % (usual {F(rec.BlackMedianBottom)} %)", "0 bad frames", rec.BadBottomFrames == 0);
            }
            else
            {
                Add("Recording", "none", "a recording", false);
            }
            return list;
        }

        private static void WriteText(DevReport r)
        {
            var inv = CultureInfo.InvariantCulture;
            string F(double v, string f = "0.0") => v.ToString(f, inv);
            var sb = new StringBuilder();
            sb.AppendLine($"{r.TestName}   {r.When:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine($"window {r.WindowWidth}x{r.WindowHeight} px (scale {r.RenderScaling:0.##}), monitor {(r.MonitorHz > 1 ? F(r.MonitorHz, "0.#") + " Hz" : "unknown Hz")}");
            sb.AppendLine($"UI frames in the {MeasureSeconds:0} s measure phase: {r.Frames}  ->  {F(r.AvgFps)} fps average");
            sb.AppendLine($"frame ms: p50 {F(r.P50)}   p95 {F(r.P95)}   p99 {F(r.P99)}   worst {F(r.WorstMs)}");
            sb.AppendLine($"frames over 33 ms: {r.Hitches33}   frames later than 1.5 x the refresh interval: {r.LateFrames}");
            sb.AppendLine();

            sb.AppendLine($"RESULT: {r.Checks.Count(c => c.Pass)} of {r.Checks.Count} checks pass" + (r.Checks.All(c => c.Pass) ? "  -> " + r.PassHeadline : ""));
            foreach (DevCheck c in r.Checks)
                sb.AppendLine($"  [{(c.Pass ? "PASS" : "FAIL")}] {c.Name}: {c.Value}   (target {c.Target})");
            sb.AppendLine();
            foreach (string extra in r.ExtraLines)
                sb.AppendLine(extra);
            if (r.ExtraLines.Count > 0)
                sb.AppendLine();

            if (r.Probes.Count > 0)
            {
                sb.AppendLine("timing probes during the measure phase (ms per call; \"waited\" = the UI thread was blocked that long):");
                sb.AppendLine("  calls  per s    avg    p95    max  >8ms  >16.7ms  probe");
                foreach (DevProbeStat p in r.Probes)
                    sb.AppendLine($"  {p.Calls,5}  {F(p.CallsPerSecond),5}  {F(p.AvgMs),5}  {F(p.P95Ms),5}  {F(p.MaxMs),5}  {p.Over8Ms,4}  {p.Over16Ms,7}  {p.Name}");
                sb.AppendLine();
            }

            if (r.Threads.Count > 0)
            {
                sb.AppendLine("busiest threads in the measure phase (% of one CPU core; a thread near 100 % is the bottleneck, a low one is waiting):");
                foreach (DevThreadCpu th in r.Threads)
                    sb.AppendLine($"  {F(th.CpuPercent, "0"),4} %  {th.Name} (tid {th.Tid})");
                sb.AppendLine();
            }

            DevRecording? rec = r.Recording;
            double worstBlack = 0;
            if (rec != null && rec.Picks.Count > 0)
            {
                double fps = rec.Frames / rec.Seconds;
                sb.AppendLine($"recording: {rec.Frames} frames in {F(rec.Seconds, "0")} s = {F(fps)} fps captured (target {DevRecorder.TargetFps:0}), missed 60 Hz slots {rec.MissedSlots}, longest gap {F(rec.LongestGapMs)} ms, one grab {F(rec.CaptureAvgMs)} ms");
                sb.AppendLine($"{rec.Images.Count} picture(s) of {DevRecorder.CellsPerImage} cells: each cell is the frame that differs most from the previous cell's frame within its {F(DevRecorder.SegmentMs, "0.0")} ms of recording");
                double median = rec.Picks.Select(p => p.BlackPercent).OrderBy(v => v).ElementAt(rec.Picks.Count / 2);
                worstBlack = rec.Picks.Max(p => p.BlackPercent);
                sb.AppendLine($"changed grabs: {rec.UniqueFrames} of {rec.Frames} ({F(rec.UniqueFps)} per s), longest freeze {F(rec.LongestFreezeMs)} ms");
                sb.AppendLine($"black pixels: median cell {F(median)} %, worst cell {F(worstBlack)} %");
                sb.AppendLine();
                sb.AppendLine("picture cell  time(s)  diff%  black%  file");
                foreach (DevPick p in rec.Picks)
                    sb.AppendLine($"  {p.Image}     {p.Cell,2}   {F(p.Ms / 1000.0, "0.00"),6}  {F(p.DiffPercent),5}  {F(p.BlackPercent),5}   {p.File}");
                sb.AppendLine();
            }
            if (r.Problem != null)
                sb.AppendLine("PROBLEM: " + r.Problem);
            sb.AppendLine("files: chart.png (frame time and fps), recording_N.jpg (16 cells = 5 s each, 4 per row, left to right), frames/ (every chosen frame at full size), frames.csv");
            sb.AppendLine("env: " + string.Join(" ", new[] { "SPARKYEDIT_PRESENT_INTERVAL", "SPARKYEDIT_CANVAS_VSYNC", "SPARKYEDIT_TIMELINE_MAX_FPS" }
                .Select(k => k + "=" + (Environment.GetEnvironmentVariable(k) ?? "-"))));
            r.Text = sb.ToString();

            File.WriteAllText(Path.Combine(r.Folder, "report.txt"), r.Text);

            var csv = new StringBuilder("frame,seconds,ms,phase\n");
            for (int i = 0; i < r.Times.Length; i++)
            {
                string phase = r.Times[i] < r.MeasureStartSeconds ? "settle" : r.Times[i] < r.CaptureStartSeconds ? "measure" : "record";
                csv.Append(i).Append(',').Append(F(r.Times[i], "0.0000")).Append(',').Append(F(r.FrameMs[i], "0.000")).Append(',').Append(phase).Append('\n');
            }
            File.WriteAllText(Path.Combine(r.Folder, "frames.csv"), csv.ToString());

            // One line per run, so progress between code changes can be read at a glance
            string history = Path.Combine(Path.GetDirectoryName(r.Folder.TrimEnd(Path.DirectorySeparatorChar))!, "history.tsv");
            if (!File.Exists(history))
                File.WriteAllText(history, "when\ttest\tavg_fps\tp99_ms\tworst_ms\tlate_frames\tworst_black_pct\trecorded_fps\tchecks_passed\tbad_black_frames\tresize_worst_ms\n");
            File.AppendAllText(history, string.Join('\t',
                r.When.ToString("yyyy-MM-dd HH:mm:ss", inv), r.Key, F(r.AvgFps), F(r.P99), F(r.WorstMs), r.LateFrames.ToString(inv), F(worstBlack),
                rec != null && rec.Seconds > 0 ? F(rec.Frames / rec.Seconds) : "-",
                $"{r.Checks.Count(c => c.Pass)}/{r.Checks.Count}", rec != null ? (rec.BadTopFrames + rec.BadBottomFrames).ToString(inv) : "-",
                F(r.Probes.Where(p => p.Name.Contains("swapchain-resize")).Select(p => p.MaxMs).DefaultIfEmpty(0).Max())) + "\n");
        }
    }
}
