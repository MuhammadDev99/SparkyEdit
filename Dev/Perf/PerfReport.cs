namespace SparkyEdit.Dev.Perf;

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text;

/// <summary>
/// Turns a finished <see cref="RecordingSession"/> into ONE plain text file written for an AI to read: findings first, evidence after.
/// Uses nothing but the recording itself: no app log, no app types.
/// </summary>
internal static class PerfReport
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static string F(double v, int d = 1) => double.IsNaN(v) || double.IsInfinity(v) ? "-" : v.ToString("F" + d, Inv);
    private static string Cut(string s, int n) => s.Length <= n ? s : s.Substring(0, n) + "...";
    private static double Pct(double[] sorted, double p) => sorted.Length == 0 ? 0 : sorted[(int)Math.Min(sorted.Length - 1, Math.Floor(p * (sorted.Length - 1) + 0.5))];
    private static double Share(double part, double whole) => whole <= 0 ? 0 : 100.0 * part / whole;

    private enum Sev { Warning, Problem, Note, Info }
    private sealed record Finding(Sev Severity, string Text);

    /// <summary>The recording plus the per-thread attribution, computed once and shared by the sections.</summary>
    private sealed class Analysis
    {
        public readonly RecordingSession R;
        public readonly TraceResult? Tr;
        public readonly double Dur;
        private readonly Dictionary<int, ThreadProfile?> _threads = new();
        private ThreadProfile? _stall;
        private bool _stallDone;

        public Analysis(RecordingSession r, TraceResult? tr, double dur) { R = r; Tr = tr; Dur = dur; }

        public bool HasProfiler => Tr != null && Tr.Error == null && Tr.TotalSamples > 0;

        public string N(int nameId) => Tr!.Names[nameId];

        public ThreadProfile? ThreadView(int tid)
        {
            if (!HasProfiler)
                return null;
            if (_threads.TryGetValue(tid, out ThreadProfile? cached))
                return cached;
            ThreadProfile? p = null;
            if (Tr!.Detail.TryGetValue(tid, out DetailThread? dt) && R.Threads.TryGetValue(tid, out ThreadAcc? a))
            {
                CpuSeries s = a.Series;
                p = ThreadProfile.Build(tid, dt.Samples, w => s.Busy(w), Tr);
            }
            _threads[tid] = p;
            return p;
        }

        /// <summary>The UI thread's samples inside the stall windows. The busy fraction of a window is what the UI thread's OS CPU time says about that very stall.</summary>
        public ThreadProfile? StallView()
        {
            if (_stallDone)
                return _stall;
            _stallDone = true;
            if (!HasProfiler || Tr!.UiHitch.Samples.Count == 0)
                return null;
            _stall = ThreadProfile.Build(R.UiThreadId, Tr.UiHitch.Samples, w =>
            {
                if (w < 0 || w >= R.Hitches.Count) return double.NaN;
                Hitch h = R.Hitches[w];
                if (h.LatencyMs <= 0) return double.NaN;
                double b = h.UiCpuMs / h.LatencyMs;
                return b < 0 ? 0 : b > 1 ? 1 : b;
            }, Tr);
            return _stall;
        }
    }

    public static string Build(RecordingSession r)
    {
        var sb = new StringBuilder(64 * 1024);
        double dur = (r.EndTicks - r.StartTicks) / (double)Stopwatch.Frequency;
        TraceResult? tr = r.Trace;
        var an = new Analysis(r, tr, dur);

        sb.AppendLine(PerfRecorder.AppName.ToUpperInvariant() + " PERFORMANCE RECORDING");
        sb.AppendLine($"recorded {r.StartUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}, duration {F(dur)} s, {r.Cores} logical cores");
        sb.AppendLine();
        Guide(sb);

        var findings = Findings(an);
        Section(sb, "1. FINDINGS (computed by rules from the data below, each backed by a section: start here, verify in the sections that follow)");
        int problems = findings.Count(x => x.Severity == Sev.Problem);
        if (problems > 0)
            sb.AppendLine($"VERDICT: {problems} PROBLEM(S) FOUND. They are the [PROBLEM] lines; [NOTE] and [INFO] lines are context, [WARNING] lines say how far the numbers can be trusted.");
        else
            sb.AppendLine("VERDICT: no performance problem was measured in the recorded interval. [NOTE] and [INFO] lines are observations, not problems. If it still felt slow while recording, see 'WHAT THIS REPORT CANNOT SEE' above.");
        foreach (Sev sev in new[] { Sev.Warning, Sev.Problem, Sev.Note, Sev.Info })
            foreach (Finding item in findings.Where(q => q.Severity == sev))
                sb.AppendLine($" * [{sev.ToString().ToUpperInvariant()}] {item.Text}");

        Section(sb, "2. ENVIRONMENT AND THE RECORDER'S OWN COST");
        Environment_(sb, an);

        Section(sb, "3. UI THREAD RESPONSIVENESS (probe: a tiny job posted to the UI thread about every 2 ms; its wait = how long the UI thread was too busy to serve a frame)");
        UiSection(sb, r);

        Section(sb, "4. FRAME SOURCES, NAMED SPANS, DISCOVERED METRICS (only what the code or the runtime labelled itself; may be empty)");
        LabelSections(sb, r);

        Section(sb, "4b. GPU UTILIZATION & RENDERING NOTES (nvidia-smi + runtime notes)");
        GpuSection(sb, r);

        Section(sb, "5. WHAT THE UI THREAD WAS DOING *WHILE IT WAS STALLED* (profiler samples of the UI thread inside the late-probe windows)");
        if (!an.HasProfiler)
            sb.AppendLine("(no profiler data: " + (tr?.Error ?? tr?.Note ?? "profiler did not run") + ")");
        else if (an.StallView() is not { } stall)
            sb.AppendLine(r.Hitches.Count == 0
                ? "(there were no stalls)"
                : $"(no UI thread samples fell into a stall window; UI samples outside stalls: {tr!.UiHitchOutsideSamples})");
        else
        {
            double stalledMs = r.Hitches.Sum(h => h.LatencyMs);
            double uiCpu = r.Hitches.Sum(h => h.UiCpuMs);
            ProfileBlock(sb, an, stall, "UI thread during stalls", $"{r.Hitches.Count} stall windows, {F(stalledMs, 0)} ms stalled, UI thread CPU in them {F(uiCpu, 0)} ms ({F(Share(uiCpu, stalledMs), 0)}%)", 14);
        }

        Section(sb, "6. THREADS BY CPU (OS thread times over the recording, the recorder's own threads left out; 100% = one core fully busy)");
        ThreadTable(sb, an);

        Section(sb, "7. CALL-STACK PROFILE PER THREAD (the UI thread and every thread above ~3% of a core; see 'ON CPU' vs 'OFF CPU' in the guide)");
        if (!an.HasProfiler)
            sb.AppendLine("(no profiler data: " + (tr?.Error ?? tr?.Note ?? "profiler did not run") + ")");
        else
            foreach (ThreadAcc a in ProfileThreads(an))
            {
                ThreadProfile? v = an.ThreadView(a.Id);
                if (v == null || v.Samples == 0)
                    continue;
                double cpuMs = a.CpuMs;
                ProfileBlock(sb, an, v, ThreadLabel(an, a.Id), $"OS CPU {F(cpuMs, 0)} ms = {F(100 * cpuMs / 1000.0 / Math.Max(an.Dur, 0.001), 0)}% of one core", 12);
            }

        Section(sb, "8. GC AND ALLOCATIONS");
        GcSection(sb, an);

        Section(sb, "9. LOCK CONTENTION, EXCEPTIONS, RUNTIME EVENT COUNTS");
        ContentionSection(sb, an);

        Section(sb, "10. TIMELINE, one row per second (find WHEN it went wrong, then compare with the frame counts of that second)");
        Timeline(sb, r, dur);

        return sb.ToString();
    }

    private static void Section(StringBuilder sb, string title)
    {
        sb.AppendLine();
        sb.AppendLine("================================================================================");
        sb.AppendLine(title);
        sb.AppendLine("================================================================================");
    }

    private static void Guide(StringBuilder sb)
    {
        sb.AppendLine("HOW TO READ THIS FILE (for the AI analysing it)");
        sb.AppendLine("  Goal: name the performance bottleneck of the recorded moment, or say that there is none. Section 1 has rule-based findings with a severity; every claim there is backed by a later section, check it.");
        sb.AppendLine("  The recorder is generic: it knows no feature of the app and does not read the app's log. Everything comes from the process itself, so code added later shows up under its own method names.");
        sb.AppendLine("  UI latency      = how long a tiny job posted to the UI thread waited before it ran. >= 16 ms means a 60 Hz frame was missed; the UI thread was busy or blocked.");
        sb.AppendLine("                    A stall can be under-reported by about the 'probe gap' of section 3 (time between two probes), never over-reported.");
        sb.AppendLine("  CPU ms          = OS-measured thread CPU time. This is the ground truth for 'is this thread actually computing'.");
        sb.AppendLine("  stack samples   = the profiler samples every thread whether it runs or is parked, so a sample only says WHERE the thread was. A thread parked in a message pump or a native wait");
        sb.AppendLine("                    can look like 'managed code running'. Therefore every stack share is split with the OS CPU time of that thread (measured in ~20 ms windows):");
        sb.AppendLine("                      ON CPU  = share of the thread's wall time spent on a core in that frame: 'est' = best estimate, 'range' = proven minimum-maximum.");
        sb.AppendLine("                      OFF CPU = share of the thread's wall time that is PROVEN parked / waiting in that frame (a lower bound). A hot-looking frame with a high OFF CPU share is NOT a CPU cost.");
        sb.AppendLine("                    Only ON CPU numbers say where CPU time goes. A wide range means the OS numbers cannot tell; do not read more into it than the range.");
        sb.AppendLine("  stack notation  = 'A <- B <- C' is leaf first: A was running, called by B, called by C. '[native code] called from X' = inside native code (renderer / driver / OS call) below managed X.");
        sb.AppendLine("  BUSY-WAITING    = a thread that burns a core in a spin loop (PollGC / SpinWait / Yield) does no work in that time: it is not a speed limit, but it takes a core.");
        sb.AppendLine("  Percentages in profiles are of that thread's samples = of its wall time, not of the whole recording.");
        sb.AppendLine("  Severity        = PROBLEM: measured cost large enough to hurt (a UI stall, a frame source that cannot keep up, GC / lock / exception time that is a real share of the time).");
        sb.AppendLine("                    NOTE: true and worth knowing, not by itself a problem. INFO: evidence that something is fine. WARNING: the measurement itself is limited.");
        sb.AppendLine("  WHAT THIS REPORT CANNOT SEE: GPU execution time (only the CPU waiting for it, as native time under Present / Draw), other processes, disk / network latency (only as waits), and anything");
        sb.AppendLine("                    before the start or after the stop key. Time spent by threads of the recorder itself is excluded from the findings and listed as overhead in section 2.");
    }

    // ================================================================================================================ findings

    private static bool IsSpinLabel(string s) =>
        s.Contains("PollGC", StringComparison.Ordinal) || s.Contains("SpinWait", StringComparison.Ordinal) || s.Contains("Thread.Yield", StringComparison.Ordinal)
        || s.Contains("SwitchToThread", StringComparison.Ordinal) || s.Contains("SpinOnce", StringComparison.Ordinal);

    private static string ThreadLabel(Analysis an, int id)
    {
        RecordingSession r = an.R;
        if (id == r.UiThreadId) return $"UI thread (main, id {id})";
        if (r.Threads.TryGetValue(id, out ThreadAcc? a) && a.Name.Length > 0) return $"'{a.Name}' (id {id})";
        if (an.Tr != null && an.Tr.RootFrame.TryGetValue(id, out string? root))
            return $"(id {id}, unnamed, outermost frame {Cut(root, 90)})";
        return $"(id {id}, unnamed native/pool thread)";
    }

    private static string RangeText(Rank k, double total) => $"{F(Share(k.Mid, total), 0)}% (range {F(Share(k.Lo, total), 0)}-{F(Share(k.Hi, total), 0)}%)";

    private static List<Finding> Findings(Analysis an)
    {
        RecordingSession r = an.R;
        TraceResult? tr = an.Tr;
        double dur = an.Dur;
        double durMs = Math.Max(dur * 1000.0, 1.0);
        var f = new List<Finding>();
        void Add(Sev s, string t) => f.Add(new Finding(s, t));

        // ---- how far the numbers can be trusted
        if (IsDebugBuild())
            Add(Sev.Warning, "this is a DEBUG build (JIT optimisation off). Absolute numbers are misleading; profile a Release build before optimising anything.");
        if (Debugger.IsAttached)
            Add(Sev.Warning, "a debugger was attached; it slows the process and distorts timings.");
        if (dur < 2.0)
            Add(Sev.Warning, $"the recording is only {F(dur)} s long: too short for reliable numbers.");
        if (tr?.Error != null)
            Add(Sev.Warning, "the call-stack profiler FAILED (" + tr.Error + "). Findings that need stacks are missing; frame timing and thread CPU below are still valid.");
        else if (tr?.Note != null)
            Add(Sev.Warning, tr.Note);

        double ownCpuMs = r.Threads.Values.Where(a => a.Own).Sum(a => a.CpuMs);
        double profPct = tr != null && tr.Error == null ? 100.0 * tr.ProfilerSuspensionMs / durMs : 0;
        if (ownCpuMs / durMs >= 0.05 || profPct >= 2.0)
            Add(Sev.Warning, $"recorder overhead is noticeable: its own threads used {F(ownCpuMs, 0)} ms of CPU ({F(100 * ownCpuMs / durMs, 1)}% of one core) and the profiler stopped the whole process for {F(tr?.ProfilerSuspensionMs ?? 0, 0)} ms ({F(profPct, 1)}% of the time) to read stacks. Timings are slightly worse than without the recorder.");

        // ---- UI thread
        double[] lat = r.UiLatencies.Select(x => (double)x).OrderBy(x => x).ToArray();
        double[] blind = r.ProbeBlindMs.Select(x => (double)x).OrderBy(x => x).ToArray();
        if (lat.Length == 0)
            Add(Sev.Info, "no UI probe data (recording too short).");
        else if (r.Hitches.Count == 0)
            Add(Sev.Info, $"the UI thread stayed responsive: probe latency p99 {F(Pct(lat, .99))} ms, max {F(lat[^1])} ms, no stall >= 16 ms (a stall can be under-reported by up to ~{F(Pct(blind, .99))} ms, the gap between probes). UI-thread stalls are NOT the problem here; if it still feels slow, look at frame sources (4), threads (6) and native / GPU waiting (7).");
        else
        {
            int h16 = r.Hitches.Count, h33 = r.Hitches.Count(h => h.LatencyMs >= 33), h100 = r.Hitches.Count(h => h.LatencyMs >= 100);
            Hitch w = r.Hitches.OrderByDescending(h => h.LatencyMs).First();
            double stalled = r.Hitches.Sum(h => h.LatencyMs) / 1000.0;
            double stalledPct = 100.0 * stalled / Math.Max(dur, 0.001);
            bool open = r.Hitches.Any(h => h.Open);
            bool problem = h33 > 0 || stalledPct >= 1.0 || h16 >= 3;
            Add(problem ? Sev.Problem : Sev.Note,
                $"UI THREAD STALLS: {h16} probes were >= 16 ms late ({h33} >= 33 ms, {h100} >= 100 ms). Worst {F(w.LatencyMs)} ms at t={F(r.MsSinceStart(w.PostedTicks) / 1000.0)} s. Stalled time adds up to {F(stalled)} s = {F(stalledPct)}% of the recording."
                + (open ? " The UI thread was STILL FROZEN when the recording ended (the last stall is open-ended: its real length is longer)." : "")
                + (problem ? "" : " That is isolated and small; not by itself a problem."));
            var big = r.Hitches.Where(h => h.LatencyMs >= 33).ToList();
            if (big.Count == 0) big = r.Hitches.ToList();
            double totLat = big.Sum(h => h.LatencyMs), totCpu = big.Sum(h => h.UiCpuMs);
            double ratio = totLat > 0 ? totCpu / totLat : 0;
            Add(Sev.Info, "   During the stalls the UI thread's own CPU time was " + F(100 * ratio, 0) + "% of the stalled time => " +
                  (ratio > 0.6 ? "it was COMPUTING (code on the UI thread is too slow: see the stacks below)"
                   : ratio < 0.25 ? "it was BLOCKED / WAITING (a lock, the GPU / driver / Present, a synchronous call, I/O): see the OFF CPU stacks below"
                   : "partly computing, partly waiting") + ".");
            if (an.StallView() is { } sv && sv.Samples > 0)
            {
                foreach (Rank k in sv.Self.OrderByDescending(x => x.Wall).Take(3))
                    Add(Sev.Info, $"   UI thread while stalled: {F(Share(k.Wall, sv.Samples), 0)}% of the samples in {Cut(an.N(k.Key), 170)} (on a core {F(Share(k.Lo, sv.Samples), 0)}-{F(Share(k.Hi, sv.Samples), 0)}% of them)");
                if (sv.Paths.Count > 0)
                {
                    Rank hot = sv.Paths.OrderByDescending(x => x.Wall).First();
                    Add(Sev.Info, $"   Hottest stack during stalls ({F(Share(hot.Wall, sv.Samples), 0)}%): {Cut(an.N(hot.Key), 400)}");
                }
            }
        }

        // ---- frame sources
        foreach (var kv in r.Frames.OrderByDescending(k => k.Value.T.Count))
        {
            FrameSeries fs = kv.Value;
            double[] t, wk;
            lock (fs.Lock) { t = fs.T.ToArray(); wk = fs.Work.ToArray(); }
            if (t.Length < 3) { Add(Sev.Note, $"frame source '{kv.Key}' produced only {t.Length} frames."); continue; }
            double[] gaps = new double[t.Length - 1];
            for (int i = 1; i < t.Length; i++) gaps[i - 1] = t[i] - t[i - 1];
            var sg = gaps.OrderBy(x => x).ToArray();
            double med = Pct(sg, .5);
            double stutterLimit = Math.Max(2.0 * med, 33.0);
            int stutter = gaps.Count(g => g > stutterLimit);
            double span = Math.Max((t[^1] - t[0]) / 1000.0, 0.001);
            double fps = t.Length / span;
            var ww = wk.Where(x => x >= 0).OrderBy(x => x).ToArray();
            string work = ww.Length > 0 ? $", work per frame avg {F(ww.Average())} / p95 {F(Pct(ww, .95))} / max {F(ww[^1])} ms" : "";
            double busy = ww.Length > 0 && med > 0 ? ww.Average() / med : 0;
            bool limited = busy > 0.8;
            Sev sev = limited || stutter >= Math.Max(1, t.Length / 100) ? Sev.Problem : stutter > 0 ? Sev.Note : Sev.Info;
            string verdict = limited ? $" => the source is BUSY {F(100 * busy, 0)}% of its frame interval: its own work limits the frame rate"
                           : ww.Length > 0 && busy < 0.3 ? " => its own work is a small part of the interval: the time between frames is spent elsewhere (waiting, other work on the same thread, display sync)"
                           : "";
            string active = span < dur - 1.0 ? $" Active from t={F(t[0] / 1000.0)} s to t={F(t[^1] / 1000.0)} s of the {F(dur)} s (the source was idle outside that: not counted as a stutter)." : "";
            Add(sev, $"frame source '{kv.Key}': {F(fps, 0)} fps, interval p50 {F(med)} / p99 {F(Pct(sg, .99))} / max {F(sg[^1])} ms, {stutter} stutter gaps (> {F(stutterLimit, 0)} ms = more than 2x the median or 33 ms){work}{verdict}.{active}");
        }

        // ---- busy threads (the recorder's own threads are not the app's)
        if (dur > 0.5)
        {
            foreach (ThreadAcc a in r.Threads.Values.Where(a => !a.Own).OrderByDescending(a => a.CpuMs).Take(3))
            {
                double busy = a.CpuMs / 1000.0 / dur;
                if (busy < 0.5) continue;
                string label = ThreadLabel(an, a.Id);
                ThreadProfile? v = an.ThreadView(a.Id);
                Rank? topR = v != null && v.Self.Count > 0 ? v.Self[0] : null;
                string where = "";
                bool spin = false;
                if (topR is { } top && v!.OnCpu > 0)
                {
                    string nm = an.N(top.Key);
                    spin = IsSpinLabel(nm) && Share(top.Lo, v.OnCpu) >= 50;
                    where = $" Its CPU time is mostly in {Cut(nm, 150)} ({F(Share(top.Mid, v.OnCpu), 0)}% of its CPU, certainly at least {F(Share(top.Lo, v.OnCpu), 0)}%).";
                }
                if (spin)
                    Add(Sev.Note, $"thread {label} BUSY-WAITS: it holds {F(100 * busy, 0)}% of a core spinning, and that time is not work.{where} It is not a speed limit, but it permanently takes a core (and power) from everything else. Check that the spin is intended.");
                else if (busy > 0.85)
                    Add(Sev.Note, $"thread {label} is SATURATED: {F(100 * busy, 0)}% of one core.{where} If the thing that feels slow runs on this thread, it cannot go faster without doing less work or moving work off it.");
                else
                    Add(Sev.Info, $"thread {label} used {F(100 * busy, 0)}% of one core.{where}");
            }
            double cores = r.ProcessCpuMs / 1000.0 / dur;
            if (cores > 0.8 * r.Cores)
                Add(Sev.Note, $"the process used {F(cores)} of {r.Cores} cores: the machine itself is close to saturated.");
        }

        // ---- GPU utilization (nvidia-smi)
        if (r.GpuSamples.Count > 0)
        {
            double avgDec = r.GpuSamples.Average(s => s.DecUtilPct);
            var selfProcs = r.GpuSamples.SelectMany(s => s.Processes).Where(p => p.Pid == Environment.ProcessId).ToList();
            var xwayProcs = r.GpuSamples.SelectMany(s => s.Processes).Where(p => p.Name.Contains("Xwayland", StringComparison.OrdinalIgnoreCase)).ToList();
            double selfAvg = selfProcs.Count > 0 ? selfProcs.Average(p => p.SmPct) : 0;
            double xwayAvg = xwayProcs.Count > 0 ? xwayProcs.Average(p => p.SmPct) : 0;
            if (avgDec < 0.5 && (selfAvg >= 8.0 || xwayAvg >= 8.0))
                Add(Sev.Problem, $"GPU 3D/SM is high with 0% NVDEC: SparkyEdit avg {F(selfAvg, 1)}% SM, Xwayland avg {F(xwayAvg, 1)}% SM (see section 4b).");
        }

        // ---- native dominated busy threads (share of the thread's ON-CPU time, not of its samples)
        if (an.HasProfiler)
            foreach (ThreadAcc a in r.Threads.Values.Where(a => !a.Own && a.CpuMs / 1000.0 / Math.Max(dur, 0.001) >= 0.15).OrderByDescending(a => a.CpuMs).Take(3))
            {
                ThreadProfile? v = an.ThreadView(a.Id);
                if (v == null || v.OnCpu <= 0) continue;
                var native = v.Self.Where(x => an.N(x.Key).StartsWith("[native code]", StringComparison.Ordinal)).ToList();
                double nat = native.Sum(x => x.Mid);
                if (Share(nat, v.OnCpu) < 60 || native.Count == 0) continue;
                Rank top = native.OrderByDescending(x => x.Mid).First();
                Add(Sev.Note, $"thread {ThreadLabel(an, a.Id)} spends {F(Share(nat, v.OnCpu), 0)}% of its CPU time inside NATIVE code (top: {Cut(an.N(top.Key), 140)}: {F(Share(top.Mid, v.OnCpu), 0)}%). If this thread is the slow one, the cost is below .NET (renderer / driver / decoder), not in managed code.");
            }

        // ---- GC (pause time, not collection count)
        double pauseMs = r.GcPauseTotal.TotalMilliseconds;
        double pausePct = 100.0 * pauseMs / durMs;
        double maxPause = tr != null && tr.Error == null ? tr.GcMaxPauseMs : 0;
        double allocRate = r.AllocBytesTotal / 1048576.0 / Math.Max(dur, 0.001);
        string gcText = $"GC: collections gen0/1/2 = {r.Gen0Total}/{r.Gen1Total}/{r.Gen2Total}, total pause {F(pauseMs, 0)} ms ({F(pausePct, 1)}% of the time)"
                      + (maxPause > 0 ? $", longest single pause {F(maxPause)} ms at t={F(tr!.GcMaxPauseAtMs / 1000.0)} s" : "")
                      + $", allocation rate {F(allocRate)} MB/s.";
        if (pausePct >= 2.0 || maxPause >= 33.0)
            Add(Sev.Problem, gcText + " Pauses of this size drop frames; section 8 lists what allocates.");
        else if (maxPause >= 8.0 || allocRate > 100)
            Add(Sev.Note, gcText + (allocRate > 100 ? " The allocation rate is high: it costs CPU and will cause GC hitches later." : " A pause that long can cost a frame if it lands on a render."));
        else
            Add(Sev.Info, gcText + " GC is not a factor here.");
        if (tr != null && tr.Error == null)
        {
            if (tr.AllocBySite.Count > 0 && allocRate > 20)
            {
                var top = tr.AllocBySite.OrderByDescending(x => x.Value).First();
                Add(Sev.Note, $"top allocation site: {Cut(top.Key, 170)} (~{F(top.Value / 1048576.0)} MB, {F(100 * top.Value / Math.Max(tr.AllocBytesSeen, 1), 0)}% of sampled allocation).");
            }

            // ---- lock contention on the UI thread
            double uiLockPct = 100.0 * tr.UiContentionMs / durMs;
            if (tr.UiContentionMs > 0 && (uiLockPct >= 1.0 || tr.UiContentionMaxMs >= 8.0))
            {
                var topLock = tr.ContentionByStack.OrderByDescending(x => x.Value.Ms).FirstOrDefault();
                Add(uiLockPct >= 5.0 || tr.UiContentionMaxMs >= 33.0 ? Sev.Problem : Sev.Note,
                    $"the UI thread waited {F(tr.UiContentionMs)} ms on contended locks ({F(uiLockPct)}% of the recording, longest single wait {F(tr.UiContentionMaxMs)} ms)."
                    + (topLock.Key != null ? $" Biggest wait site overall: {Cut(topLock.Key, 220)} ({F(topLock.Value.Ms)} ms in {topLock.Value.Count} waits)." : "") + " Section 9 lists where.");
            }

            // ---- exceptions: by what they cost, not by how many there are
            if (tr.ExceptionTotal > 0)
            {
                double exPct = 100.0 * tr.ExceptionDispatchMs / durMs;
                double rate = tr.ExceptionTotal / Math.Max(dur, 0.001);
                var topEx = tr.Exceptions.OrderByDescending(x => x.Value).First();
                string exText = $"{tr.ExceptionTotal} exceptions were thrown ({F(rate, 0)}/s), unwinding them took {F(tr.ExceptionDispatchMs)} ms ({F(exPct, 2)}% of the recording, {F(tr.UiExceptionDispatchMs)} ms of it on the UI thread). Most common: {Cut(topEx.Key, 170)} x{topEx.Value}.";
                if (exPct >= 2.0 || tr.UiExceptionDispatchMs >= 33.0)
                    Add(Sev.Problem, exText + " Exceptions used as control flow are slow; see section 9 for the throw sites.");
                else if (rate >= 20 || exPct >= 0.5)
                    Add(Sev.Note, exText + " Cheap in total here, but exceptions cost tens of microseconds each and more with deep stacks.");
            }
        }

        if (f.All(x => x.Severity == Sev.Warning))
            Add(Sev.Info, "nothing else stands out in the recorded interval.");
        return f;
    }

    private static bool IsDebugBuild()
    {
        var d = Assembly.GetEntryAssembly()?.GetCustomAttribute<DebuggableAttribute>();
        return d != null && d.IsJITOptimizerDisabled;
    }

    // ================================================================================================================ sections

    private static void Environment_(StringBuilder sb, Analysis an)
    {
        RecordingSession r = an.R;
        TraceResult? tr = an.Tr;
        string concurrent = AppContext.TryGetSwitch("System.GC.Concurrent", out bool c) ? c.ToString() : "default";
        sb.AppendLine($"OS {RuntimeInformation.OSDescription} | {RuntimeInformation.FrameworkDescription} | {RuntimeInformation.ProcessArchitecture} | {(IsDebugBuild() ? "DEBUG build (optimiser off)" : "optimised build")} | debugger attached: {Debugger.IsAttached}");
        sb.AppendLine($"GC: {(GCSettings.IsServerGC ? "server" : "workstation")}, latency mode {GCSettings.LatencyMode}, concurrent {concurrent} | at the END of the recording: working set {Process.GetCurrentProcess().WorkingSet64 / 1048576} MB, managed heap {GC.GetTotalMemory(false) / 1048576} MB");
        sb.AppendLine($"process CPU during recording {F(r.ProcessCpuMs / 1000.0)} s | allocated {F(r.AllocBytesTotal / 1048576.0)} MB | GC pause {F(r.GcPauseTotal.TotalMilliseconds, 0)} ms | gen0/1/2 {r.Gen0Total}/{r.Gen1Total}/{r.Gen2Total} | lock contentions {r.LockContentionTotal}");
        sb.AppendLine("UI thread OS id: " + r.UiThreadId);

        // settings that change how the runtime or the app behaves, found generically: the runtime's own switches and the app's own prefix
        var env = new List<string>();
        foreach (DictionaryEntry de in System.Environment.GetEnvironmentVariables())
        {
            string k = de.Key?.ToString() ?? "";
            if (k.StartsWith("DOTNET_", StringComparison.OrdinalIgnoreCase) || k.StartsWith("COMPlus_", StringComparison.OrdinalIgnoreCase) || k.StartsWith(PerfRecorder.EnvPrefix, StringComparison.OrdinalIgnoreCase))
                env.Add(k + "=" + Cut(de.Value?.ToString() ?? "", 80));
        }
        if (env.Count > 0)
            sb.AppendLine("environment variables that change behaviour: " + string.Join(", ", env.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).Take(30)));

        // the recorder's own cost, so a reader can judge how much the measurement disturbed what it measured
        double own = r.Threads.Values.Where(a => a.Own).Sum(a => a.CpuMs);
        string ownNames = string.Join(", ", r.Threads.Values.Where(a => a.Own && a.CpuMs >= 1).OrderByDescending(a => a.CpuMs).Take(4).Select(a => $"'{a.Name}' {F(a.CpuMs, 0)} ms"));
        sb.AppendLine($"recorder overhead: its own threads used {F(own, 0)} ms of CPU ({F(100 * own / Math.Max(an.Dur * 1000.0, 1.0), 1)}% of one core){(ownNames.Length > 0 ? ": " + ownNames : "")}");
        sb.AppendLine($"recorder overhead: UI probes {r.UiLatencies.Count} ({F(r.UiLatencies.Count / Math.Max(an.Dur, 0.001), 0)}/s), each a tiny job on the UI thread");
        if (tr != null && tr.Error == null)
        {
            sb.AppendLine($"recorder overhead: the sampling profiler stopped the whole process {tr.ProfilerSuspensions}x for {F(tr.ProfilerSuspensionMs, 0)} ms in total ({F(100 * tr.ProfilerSuspensionMs / Math.Max(an.Dur * 1000.0, 1.0), 1)}% of the time) to read stacks; these pauses are NOT GC pauses and are not in the GC numbers");
            sb.AppendLine($"recorder overhead: {F(tr.OwnAllocBytes / 1048576.0)} MB allocated by the recorder itself (sampled), left out of the allocation tables");
        }
    }

    private static void UiSection(StringBuilder sb, RecordingSession r)
    {
        double[] lat = r.UiLatencies.Select(x => (double)x).OrderBy(x => x).ToArray();
        if (lat.Length == 0) { sb.AppendLine("(no probe samples)"); return; }
        sb.AppendLine($"probes {lat.Length} | latency ms: p50 {F(Pct(lat, .5), 2)}, p90 {F(Pct(lat, .9), 2)}, p99 {F(Pct(lat, .99), 2)}, p99.9 {F(Pct(lat, .999), 2)}, max {F(lat[^1], 2)}");
        double[] blind = r.ProbeBlindMs.Select(x => (double)x).OrderBy(x => x).ToArray();
        if (blind.Length > 0)
            sb.AppendLine($"probe gap (time between a probe being served and the next one posted; a stall that starts in this gap is under-reported by up to this much): p50 {F(Pct(blind, .5), 2)}, p99 {F(Pct(blind, .99), 2)}, max {F(blind[^1], 2)} ms");
        double[] edges = { 2, 4, 8, 16, 33, 66, 100, 250 };
        var line = new StringBuilder("histogram (ms): ");
        double lo = 0;
        foreach (double e in edges)
        {
            int c = lat.Count(x => x >= lo && x < e);
            line.Append($"[{lo:0}-{e:0}) {c}  ");
            lo = e;
        }
        line.Append($"[{lo:0}+) {lat.Count(x => x >= lo)}");
        sb.AppendLine(line.ToString());
        sb.AppendLine($"stall windows (>= {RecordingSession.HitchMs:0} ms): {r.Hitches.Count}");
        if (r.Hitches.Count == 0) return;
        sb.AppendLine("worst 15 stalls:   at t(s) | late by (ms) | UI thread CPU during it (ms) | verdict");
        foreach (Hitch h in r.Hitches.OrderByDescending(h => h.LatencyMs).Take(15).OrderBy(h => h.PostedTicks))
        {
            double ratio = h.LatencyMs > 0 ? h.UiCpuMs / h.LatencyMs : 0;
            sb.AppendLine($"  {F(r.MsSinceStart(h.PostedTicks) / 1000.0, 2),8} | {F(h.LatencyMs),8} | {F(h.UiCpuMs),8} | {(ratio > 0.6 ? "computing" : ratio < 0.25 ? "blocked/waiting" : "mixed")}{(h.Open ? " | STILL FROZEN at the end of the recording" : "")}");
        }
    }

    private static void LabelSections(StringBuilder sb, RecordingSession r)
    {
        if (r.Frames.Count == 0) sb.AppendLine("frame sources: none labelled (PerfRecorder.Frame(\"name\", workMs) in a draw path adds one)");
        foreach (var kv in r.Frames.OrderByDescending(k => k.Value.T.Count))
        {
            double[] t, w;
            lock (kv.Value.Lock) { t = kv.Value.T.ToArray(); w = kv.Value.Work.ToArray(); }
            sb.AppendLine($"frame source '{kv.Key}': {t.Length} frames");
            if (t.Length < 3) continue;
            var gaps = new List<(double At, double Gap)>();
            for (int i = 1; i < t.Length; i++) gaps.Add((t[i - 1] / 1000.0, t[i] - t[i - 1]));
            var sg = gaps.Select(g => g.Gap).OrderBy(x => x).ToArray();
            sb.AppendLine($"  interval ms: avg {F(sg.Average())}, p50 {F(Pct(sg, .5))}, p95 {F(Pct(sg, .95))}, p99 {F(Pct(sg, .99))}, max {F(sg[^1])}");
            var ww = w.Where(x => x >= 0).OrderBy(x => x).ToArray();
            if (ww.Length > 0) sb.AppendLine($"  work ms:     avg {F(ww.Average(), 2)}, p50 {F(Pct(ww, .5), 2)}, p95 {F(Pct(ww, .95), 2)}, p99 {F(Pct(ww, .99), 2)}, max {F(ww[^1], 2)}");
            sb.AppendLine("  longest gaps (at t s: gap ms): " + string.Join(", ", gaps.OrderByDescending(g => g.Gap).Take(8).OrderBy(g => g.At).Select(g => $"{F(g.At, 2)}: {F(g.Gap)}")));
        }

        if (r.Spans.Count > 0)
        {
            sb.AppendLine("named spans / activities (name | count | total ms | avg ms | max ms at t s):");
            foreach (var kv in r.Spans.OrderByDescending(k => k.Value.TotalMs).Take(40))
                sb.AppendLine($"  {Cut(kv.Key, 90),-90} | {kv.Value.Count,6} | {F(kv.Value.TotalMs),9} | {F(kv.Value.TotalMs / Math.Max(kv.Value.Count, 1), 3),8} | {F(kv.Value.MaxMs),8} at {F(kv.Value.MaxAtMs / 1000.0)}");
        }

        if (r.Metrics.Count > 0)
        {
            sb.AppendLine("metrics discovered in the process (instrument [unit] {tags} | kind | what it did DURING the recording):");
            foreach (var kv in r.Metrics.OrderBy(k => k.Key, StringComparer.Ordinal).Take(60))
            {
                MetricStat m = kv.Value;
                string what;
                if (m.Kind == "ObservableCounter")
                    what = $"grew by {F(m.Last - m.First, 2)} (running total {F(m.First, 2)} -> {F(m.Last, 2)})";
                else if (m.Observable)
                    what = $"level {F(m.First, 2)} -> {F(m.Last, 2)} (min {F(m.Min, 2)}, max {F(m.Max, 2)})";
                else if (m.Kind == "Counter")
                    what = $"sum {F(m.Sum, 2)} in {m.Count} measurements (largest single {F(m.Max, 2)})";
                else if (m.Kind == "UpDownCounter")
                    what = $"net change {F(m.Sum, 2)} in {m.Count} changes";
                else if (m.Kind == "Histogram")
                    what = $"{m.Count} values, sum {F(m.Sum, 2)}, avg {F(m.Sum / Math.Max(m.Count, 1), 3)}, max {F(m.Max, 2)}";
                else
                    what = $"{m.Count} readings, last {F(m.Last, 2)}, min {F(m.Min, 2)}, max {F(m.Max, 2)}";
                sb.AppendLine($"  {Cut(kv.Key, 100),-100} | {m.Kind} | {what}");
            }
        }
    }

    private static void GpuSection(StringBuilder sb, RecordingSession r)
    {
        var notes = PerfRecorder.GetNotes();
        if (notes.Count > 0)
        {
            sb.AppendLine("runtime notes:");
            foreach (var kv in notes)
                sb.AppendLine($"  {kv.Key} = {kv.Value}");
        }
        else
        {
            sb.AppendLine("runtime notes: (none)");
        }

        if (r.GpuSamples.Count == 0)
        {
            sb.AppendLine("nvidia-smi samples: (none collected)");
            return;
        }

        foreach (var gpuGroup in r.GpuSamples.GroupBy(s => (s.GpuIndex, s.PciBusId)).OrderBy(g => g.Key.GpuIndex))
        {
            var list = gpuGroup.ToList();
            double[] utils = list.Select(s => (double)s.GpuUtilPct).OrderBy(x => x).ToArray();
            double[] decs = list.Select(s => (double)s.DecUtilPct).OrderBy(x => x).ToArray();
            double[] powers = list.Select(s => s.PowerW).OrderBy(x => x).ToArray();
            double[] clks = list.Select(s => (double)s.ClockMhz).OrderBy(x => x).ToArray();
            double vramMax = list.Max(s => s.VramMiB);
            sb.AppendLine($"GPU {gpuGroup.Key.GpuIndex} ({gpuGroup.Key.PciBusId}, {list.Count} samples): 3D/SM avg {F(utils.Average(), 1)}% p50 {F(Pct(utils, 0.5), 0)}% max {F(utils[^1], 0)}% | NVDEC avg {F(decs.Average(), 1)}% max {F(decs[^1], 0)}% | power avg {F(powers.Average(), 1)}W max {F(powers[^1], 1)}W | clock avg {F(clks.Average(), 0)}MHz | VRAM max {F(vramMax, 0)} MiB");
        }

        // Per-process summary across all samples (deduplicated per timestamp by taking the most active / primary GPU)
        var bySampleTime = r.GpuSamples
            .GroupBy(s => s.AtMs)
            .Select(g => g.OrderByDescending(x => x.VramMiB).ThenByDescending(x => x.GpuUtilPct).First())
            .ToList();
        var procAgg = bySampleTime
            .SelectMany(s => s.Processes)
            .GroupBy(p => (p.Pid, p.Name))
            .Select(g => (
                g.Key.Name,
                g.Key.Pid,
                Samples: g.Count(),
                AvgSm: g.Average(x => x.SmPct),
                MaxSm: g.Max(x => x.SmPct),
                AvgDec: g.Average(x => x.DecPct),
                MaxDec: g.Max(x => x.DecPct)))
            .OrderByDescending(x => x.AvgSm)
            .ThenByDescending(x => x.MaxSm)
            .ToList();

        if (procAgg.Count > 0)
        {
            sb.AppendLine("per-process GPU SM% (process | pid | samples | avg sm% | max sm% | avg dec% | max dec%):");
            foreach (var p in procAgg.Take(15))
                sb.AppendLine($"  {Cut(p.Name, 24),-24} | {p.Pid,7} | {p.Samples,7} | {F(p.AvgSm, 1),7} | {p.MaxSm,7} | {F(p.AvgDec, 1),8} | {p.MaxDec,8}");
        }

        sb.AppendLine("GPU timeline (t(s) | gpu% | dec% | powerW | SparkyEdit% | Xwayland% | other):");
        int selfPid = Environment.ProcessId;
        foreach (var s in bySampleTime.Take(60))
        {
            int selfSm = s.Processes.Where(p => p.Pid == selfPid).Select(p => p.SmPct).DefaultIfEmpty(0).Max();
            int xwaySm = s.Processes.Where(p => p.Name.Contains("Xwayland", StringComparison.OrdinalIgnoreCase)).Select(p => p.SmPct).DefaultIfEmpty(0).Max();
            var others = s.Processes
                .Where(p => p.Pid != selfPid && !p.Name.Contains("Xwayland", StringComparison.OrdinalIgnoreCase) && p.SmPct > 0)
                .Select(p => $"{p.Name}:{p.SmPct}%");
            sb.AppendLine($"  {F(s.AtMs / 1000.0, 2),6} | {s.GpuUtilPct,4} | {s.DecUtilPct,4} | {F(s.PowerW, 1),6} | {selfSm,11} | {xwaySm,9} | {string.Join(", ", others)}");
        }
    }

    private static void ThreadTable(StringBuilder sb, Analysis an)
    {
        RecordingSession r = an.R;
        sb.AppendLine("cpu ms | % of one core | % of 1 s snapshots in OS wait | most common wait reason | thread");
        foreach (ThreadAcc a in r.Threads.Values.Where(a => !a.Own).OrderByDescending(a => a.CpuMs).Take(25))
        {
            double cpu = a.CpuMs;
            string reason = a.WaitReasons.Count > 0 ? a.WaitReasons.OrderByDescending(x => x.Value).First().Key : "-";
            sb.AppendLine($"{F(cpu, 0),8} | {F(100 * cpu / 1000.0 / Math.Max(an.Dur, 0.001), 0),5}% | {F(Share(a.WaitSnapshots, a.Snapshots), 0),4}% | {reason,-18} | {ThreadLabel(an, a.Id)}");
        }
        int app = r.Threads.Values.Count(a => !a.Own);
        int idle = r.Threads.Values.Count(a => !a.Own && a.CpuMs < 1);
        sb.AppendLine($"({app} app threads seen, {idle} used < 1 ms of CPU; the recorder's own {r.Threads.Values.Count(a => a.Own)} threads are left out, see section 2)");
    }

    private static IEnumerable<ThreadAcc> ProfileThreads(Analysis an)
    {
        RecordingSession r = an.R;
        var chosen = new List<ThreadAcc>();
        if (r.Threads.TryGetValue(r.UiThreadId, out ThreadAcc? ui)) chosen.Add(ui);
        foreach (ThreadAcc a in r.Threads.Values.Where(a => !a.Own).OrderByDescending(a => a.CpuMs))
        {
            if (a.Id == r.UiThreadId || a.CpuMs / 1000.0 / Math.Max(an.Dur, 0.001) < 0.03) continue;
            chosen.Add(a);
            if (chosen.Count >= 8) break;
        }
        return chosen;
    }

    private static void ProfileBlock(StringBuilder sb, Analysis an, ThreadProfile v, string label, string header, int top)
    {
        double total = Math.Max(v.Samples, 1);
        sb.AppendLine();
        sb.AppendLine($"--- {label}: {v.Samples} samples | {header} ---");

        sb.AppendLine("ON CPU, by the frame that was executing (est = best estimate, range = proven minimum-maximum, as % of this thread's wall time):");
        var on = v.Self.Where(x => Share(x.Hi, total) >= 0.2).Take(top).ToList();
        if (on.Count == 0)
            sb.AppendLine("  (no frame was provably on a core: the thread was parked in this window)");
        foreach (Rank x in on)
            sb.AppendLine($"  est {F(Share(x.Mid, total), 1),5}%  (range {F(Share(x.Lo, total), 1)}-{F(Share(x.Hi, total), 1)}%)  {Cut(an.N(x.Key), 170)}");

        sb.AppendLine("OFF CPU, the thread was parked / waiting / blocked in (at least this share of its wall time; a frame that is high here is NOT a CPU cost):");
        var off = v.Self.Select(x => (X: x, Off: x.Wall - x.Hi)).Where(x => Share(x.Off, total) >= 0.5).OrderByDescending(x => x.Off).Take(Math.Max(top / 2, 5)).ToList();
        if (off.Count == 0)
            sb.AppendLine("  (nothing is provably parked)");
        foreach (var x in off)
            sb.AppendLine($"  at least {F(Share(x.Off, total), 1),5}%  {Cut(an.N(x.X.Key), 170)}");

        sb.AppendLine("HOTTEST STACKS ON CPU (leaf <- callers):");
        foreach (Rank x in v.Paths.Where(x => Share(x.Hi, total) >= 0.5).Take(Math.Max(top / 2, 6)))
            sb.AppendLine($"  est {F(Share(x.Mid, total), 1),5}%  (range {F(Share(x.Lo, total), 1)}-{F(Share(x.Hi, total), 1)}%)  {Cut(an.N(x.Key), 520)}");

        sb.AppendLine("INCLUSIVE ON CPU (frame anywhere on the stack; frames on >= 98% of the samples = process start frames omitted):");
        foreach (Rank x in v.Inclusive.Where(x => (v.Samples < 20 || Share(x.Wall, total) < 98) && Share(x.Hi, total) >= 0.5).Take(top))
            sb.AppendLine($"  est {F(Share(x.Mid, total), 1),5}%  (range {F(Share(x.Lo, total), 1)}-{F(Share(x.Hi, total), 1)}%)  {Cut(an.N(x.Key), 170)}");
    }

    private static void GcSection(StringBuilder sb, Analysis an)
    {
        RecordingSession r = an.R;
        TraceResult? tr = an.Tr;
        double dur = an.Dur;
        sb.AppendLine($"collections gen0/1/2: {r.Gen0Total}/{r.Gen1Total}/{r.Gen2Total} | total pause {F(r.GcPauseTotal.TotalMilliseconds, 1)} ms ({F(100.0 * r.GcPauseTotal.TotalSeconds / Math.Max(dur, 0.001), 2)}% of the time) | allocated {F(r.AllocBytesTotal / 1048576.0)} MB = {F(r.AllocBytesTotal / 1048576.0 / Math.Max(dur, 0.001))} MB/s");
        if (tr == null || tr.Error != null)
            return;
        if (tr.GcMaxPauseMs > 0)
            sb.AppendLine($"longest single GC pause {F(tr.GcMaxPauseMs)} ms at t={F(tr.GcMaxPauseAtMs / 1000.0)} s ({tr.GcSuspensions} GC suspensions seen by the profiler)");
        if (tr.AllocByType.Count == 0)
            return;
        sb.AppendLine("(allocation by type / call site comes from the runtime's allocation ticks, one per ~100 KB allocated: a sample, accurate for big contributors; the recorder's own allocations are left out)");
        sb.AppendLine("top allocated types (MB | type):");
        foreach (var x in tr.AllocByType.OrderByDescending(x => x.Value.Bytes).Take(12))
            sb.AppendLine($"  {F(x.Value.Bytes / 1048576.0, 1),8} | {Cut(x.Key, 150)}");
        sb.AppendLine("top allocation sites (MB | type @ first non-System frame):");
        foreach (var x in tr.AllocBySite.OrderByDescending(x => x.Value).Take(12))
            sb.AppendLine($"  {F(x.Value / 1048576.0, 1),8} | {Cut(x.Key, 190)}");
    }

    private static void ContentionSection(StringBuilder sb, Analysis an)
    {
        TraceResult? tr = an.Tr;
        if (tr == null || tr.Error != null) { sb.AppendLine("(no profiler data)"); return; }
        sb.AppendLine($"lock contention: {F(tr.ContentionMs)} ms waited in total, {F(tr.UiContentionMs)} ms of it on the UI thread (longest UI wait {F(tr.UiContentionMaxMs)} ms)");
        sb.AppendLine("  total ms |  count | longest ms | wait site (blocked call <- callers)");
        foreach (var x in tr.ContentionByStack.OrderByDescending(x => x.Value.Ms).Take(8))
            sb.AppendLine($"  {F(x.Value.Ms),8} | {x.Value.Count,5}x | {F(x.Value.MaxMs),9} | {Cut(x.Key, 330)}");
        sb.AppendLine($"exceptions thrown: {tr.ExceptionTotal} (unwinding cost {F(tr.ExceptionDispatchMs)} ms, {F(tr.UiExceptionDispatchMs)} ms of it on the UI thread)");
        foreach (var x in tr.Exceptions.OrderByDescending(x => x.Value).Take(8))
            sb.AppendLine($"  {x.Value,6}x | {Cut(x.Key, 200)}");
        sb.AppendLine($"process pauses: {tr.GcSuspensions} for GC ({F(tr.GcPauseMs)} ms), {tr.ProfilerSuspensions} by the recorder's own profiler ({F(tr.ProfilerSuspensionMs)} ms)");
        sb.AppendLine("runtime event counts (top 12, suspend / restart events left out, they are the line above): " +
                      string.Join(", ", tr.EventCounts.Where(x => !x.Key.StartsWith("GC/SuspendEE", StringComparison.Ordinal) && !x.Key.StartsWith("GC/RestartEE", StringComparison.Ordinal))
                          .OrderByDescending(x => x.Value).Take(12).Select(x => $"{x.Key}={x.Value}")));
    }

    private static void Timeline(StringBuilder sb, RecordingSession r, double dur)
    {
        sb.AppendLine("sec | cores busy | UI worst ms | UI stalls | GC g0/g1/g2 | GC pause ms | alloc MB | lock waits | pool queue | frames produced by label");
        var rows = r.Rows;
        IEnumerable<SecondRow> show = rows.Count <= 120 ? rows : rows.Where(x => x.UiHitches > 0 || x.GcPauseMs > 5 || x.Gen2 > 0).Take(120);
        foreach (SecondRow x in show)
            sb.AppendLine($"{x.Second,3} | {F(x.CoresBusy),5} | {F(x.UiMaxLatencyMs),7} | {x.UiHitches,4} | {x.Gen0}/{x.Gen1}/{x.Gen2} | {F(x.GcPauseMs),6} | {F(x.AllocMb),7} | {x.LockContentions,5} | {x.PoolQueue,4} | " + string.Join(", ", x.Frames.Select(f => $"{f.Key}:{f.Value}")));
        if (rows.Count > 120) sb.AppendLine($"(recording is {rows.Count} s long: only seconds with UI stalls / GC pauses are listed)");
        double tail = dur - rows.Count;
        if (tail >= 0.25)
            sb.AppendLine($"(the last {F(tail, 1)} s after the final full second are not in this table; every total in this file covers the whole {F(dur)} s)");
    }
}
