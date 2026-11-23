namespace SparkyEdit.Dev.Perf;

using Microsoft.Diagnostics.NETCore.Client;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Etlx;
using System;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

/// <summary>One profiler sample of one thread: the CPU window of that thread it fell into (-1 = none known) and the stack (index into <see cref="TraceResult.Stacks"/>).</summary>
internal readonly record struct Sample(int Win, int Stack);

/// <summary>One distinct call stack. All names are ids into <see cref="TraceResult.Names"/>.</summary>
internal sealed class StackInfo
{
    public int Self;   // the frame that was executing ("[native code] called from X" inside native code, "blocking call  <- caller" in a wait)
    public int Path;   // the top 8 frames, leaf first
    public int Root;   // the outermost frame
    public int[] Frames = Array.Empty<int>();
}

internal sealed class DetailThread
{
    public readonly List<Sample> Samples = new();
}

internal sealed class TraceResult
{
    public string? Error, Note;
    public long TotalSamples;

    // interned names and stacks, and the samples of the threads that are worth a profile (the UI thread and every thread above ~3% of a core)
    public readonly List<string> Names = new();
    public readonly List<StackInfo> Stacks = new();
    public readonly Dictionary<int, DetailThread> Detail = new();
    public readonly DetailThread UiHitch = new();       // the UI thread's samples taken while a probe was late; Sample.Win = index into RecordingSession.Hitches
    public long UiHitchOutsideSamples;
    public readonly Dictionary<int, string> RootFrame = new(); // outermost frame per thread (names an unnamed thread)

    // GC and the recorder's own pauses
    public double GcPauseMs, GcMaxPauseMs, GcMaxPauseAtMs, ProfilerSuspensionMs;
    public long GcSuspensions, ProfilerSuspensions;

    public readonly Dictionary<string, long> EventCounts = new();
    public readonly Dictionary<string, (long Count, double Ms, double MaxMs)> ContentionByStack = new();
    public double ContentionMs, UiContentionMs, UiContentionMaxMs;

    public readonly Dictionary<string, long> Exceptions = new();   // "Type @ frame" -> count
    public long ExceptionTotal;
    public double ExceptionDispatchMs, UiExceptionDispatchMs;      // time from the throw to the catch, summed

    public readonly Dictionary<string, (long Ticks, double Bytes)> AllocByType = new();
    public readonly Dictionary<string, double> AllocBySite = new();  // "Type @ frame" -> bytes
    public double AllocBytesSeen, OwnAllocBytes;                     // OwnAllocBytes: allocated by the recorder itself, not in the tables
}

/// <summary>
/// The runtime's own sampling profiler, started in-process through EventPipe (the same thing "dotnet-trace" uses, no tool needed): every managed thread's call stack
/// is captured many times a second, plus GC, allocation, lock contention and exception events WITH stacks. Nothing here knows a single method of the app, so
/// new code is profiled the moment it runs. After the recording the .nettrace is read back with TraceEvent and reduced to the numbers of the report.
/// Everything the recorder itself does (its threads, its allocations, the profiler's own stop-the-world pauses) is recognised and kept out of the app's numbers.
/// </summary>
internal sealed class PerfTrace
{
    // 0x1 GC | 0x8 Loader | 0x10 Jit | 0x4000 Contention | 0x8000 Exception | 0x10000 Threading | 0x40000000 Stack (stacks on those events)
    private const long RuntimeKeywords = 0x1L | 0x8L | 0x10L | 0x4000L | 0x8000L | 0x10000L | 0x40000000L;

    private readonly string _path;
    private EventPipeSession? _session;
    private FileStream? _file;
    private Thread? _copy;
    private string? _startError;
    private Exception? _copyError;

    public PerfTrace(string path) => _path = path;

    public void Start()
    {
        try
        {
            var providers = new[]
            {
                new EventPipeProvider("Microsoft-DotNETCore-SampleProfiler", EventLevel.Informational, 0),
                new EventPipeProvider("Microsoft-Windows-DotNETRuntime", EventLevel.Verbose, RuntimeKeywords),
            };
            var client = new DiagnosticsClient(Environment.ProcessId);
            _session = client.StartEventPipeSession(providers, requestRundown: true, circularBufferMB: 256);
            _file = new FileStream(_path, FileMode.Create, FileAccess.Write, FileShare.Read);
            _copy = new Thread(() =>
            {
                PerfRecorder.RegisterOwnThread();
                try { _session.EventStream.CopyTo(_file); }
                catch (Exception ex) { _copyError = ex; }
            }) { IsBackground = true, Name = "PerfRecorder trace writer" };
            _copy.Start();
        }
        catch (Exception ex)
        {
            _startError = ex.GetType().Name + ": " + ex.Message + " (is DOTNET_EnableDiagnostics=0 set, or a debugger / tool attached in a way that blocks the diagnostics port?)";
            _session = null;
        }
    }

    /// <summary>Stops the session and waits until the file is complete (the runtime writes its rundown = the method names last).</summary>
    public void Stop()
    {
        if (_session == null)
            return;
        try { _session.Stop(); } catch { }
        _copy?.Join(60_000);
        try { _file?.Flush(); _file?.Dispose(); } catch { }
        try { _session.Dispose(); } catch { }
    }

    /// <summary>Stops (if still running) and deletes the trace file.</summary>
    public void Discard()
    {
        Stop();
        try { if (File.Exists(_path)) File.Delete(_path); } catch { }
    }

    // ================================================================================================================ analysis

    public TraceResult Analyze(RecordingSession rec)
    {
        var r = new TraceResult();
        if (_startError != null) { r.Error = _startError; return r; }
        if (_copyError != null) { r.Error = "writing the trace failed: " + _copyError.Message; return r; }
        if (_session == null || !File.Exists(_path)) { r.Error = "no trace file"; return r; }

        string? etlx = null;
        try
        {
            etlx = TraceLog.CreateFromEventPipeDataFile(_path);
            using var log = new TraceLog(etlx);
            new Pass(r, rec).Run(log);
        }
        catch (Exception ex)
        {
            r.Error = "reading the trace failed: " + ex.GetType().Name + ": " + ex.Message;
        }
        finally
        {
            try { if (etlx != null) File.Delete(etlx); } catch { }
        }
        return r;
    }

    /// <summary>One walk over all events of the trace.</summary>
    private sealed class Pass
    {
        private readonly TraceResult _r;
        private readonly RecordingSession _rec;
        private readonly long _startUtcTicks;
        private readonly double _ticksPerUtcTick;
        private readonly string _ownNamespace;
        private readonly Dictionary<string, int> _nameIds = new(StringComparer.Ordinal);
        private readonly Dictionary<CallStackIndex, int> _stackCache = new();
        private readonly Dictionary<int, CpuSeries?> _detailSeries = new();
        private readonly List<string> _frames = new(64);
        private readonly Dictionary<int, (long T, string Stack)> _contentionStart = new();
        private readonly Dictionary<int, long> _throwAt = new();
        private long _suspendAt;
        private bool _suspendIsGc, _sawCatch;

        public Pass(TraceResult r, RecordingSession rec)
        {
            _r = r;
            _rec = rec;
            _startUtcTicks = rec.StartUtc.Ticks;
            _ticksPerUtcTick = System.Diagnostics.Stopwatch.Frequency / 10_000_000.0;
            _ownNamespace = (typeof(PerfTrace).Namespace ?? "Perf") + ".";
        }

        public void Run(TraceLog log)
        {
            double durSec = Math.Max((_rec.EndTicks - _rec.StartTicks) / (double)System.Diagnostics.Stopwatch.Frequency, 0.001);

            // which threads get a full profile: the UI thread and every app thread above ~3% of a core (the report shows exactly these)
            foreach (ThreadAcc a in _rec.Threads.Values)
            {
                if (a.Own)
                    continue;
                if (a.Id == _rec.UiThreadId || a.CpuMs / 1000.0 / durSec >= 0.03)
                {
                    _r.Detail[a.Id] = new DetailThread();
                    _detailSeries[a.Id] = a.Series;
                }
            }
            if (!_detailSeries.ContainsKey(_rec.UiThreadId))
            {
                _r.Detail[_rec.UiThreadId] = new DetailThread();
                _detailSeries[_rec.UiThreadId] = null;
            }

            foreach (TraceEvent e in log.Events)
            {
                string provider = e.ProviderName ?? "";
                if (provider == "Microsoft-DotNETCore-SampleProfiler")
                    OnSample(e);
                else if (provider == "Microsoft-Windows-DotNETRuntime")
                    OnRuntimeEvent(e);
            }

            if (_r.TotalSamples == 0)
                _r.Note = "The profiler delivered no samples. (A very short recording, DOTNET_EnableDiagnostics=0, or a TraceEvent version that cannot read this runtime's trace format: update the Microsoft.Diagnostics.Tracing.TraceEvent package.)";
            if (_r.ExceptionTotal > 0 && !_sawCatch)
                AddNote("the runtime delivered no exception-catch events, so the unwinding cost of exceptions is UNKNOWN (the 0 ms in the exception lines is not a measurement).");
            if (_r.GcSuspensions == 0 && _rec.Gen0Total + _rec.Gen1Total + _rec.Gen2Total > 0)
                AddNote("the runtime delivered no GC suspension events, so the longest single GC pause is UNKNOWN (only the total pause time is measured).");
        }

        private void AddNote(string text) => _r.Note = _r.Note == null ? text : _r.Note + " " + text;

        /// <summary>Event time as Stopwatch ticks, the clock everything else in the recording uses.</summary>
        private long Ticks(TraceEvent e) => _rec.StartTicks + (long)((e.TimeStamp.ToUniversalTime().Ticks - _startUtcTicks) * _ticksPerUtcTick);

        private double Ms(long ticks) => ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

        // ---------------------------------------------------------------------------------------------------- samples

        private void OnSample(TraceEvent e)
        {
            int tid = e.ThreadID;
            if (!_detailSeries.TryGetValue(tid, out CpuSeries? series))
            {
                // a thread that gets no profile: count it, and remember where it starts (to name an unnamed thread)
                _r.TotalSamples++;
                if (!_r.RootFrame.ContainsKey(tid))
                {
                    ReadStack(e, _frames, 64);
                    if (_frames.Count > 0)
                        _r.RootFrame[tid] = _frames[_frames.Count - 1];
                }
                return;
            }

            long t = Ticks(e);
            if (t < _rec.StartTicks || t > _rec.EndTicks)
                return;
            _r.TotalSamples++;
            int sid = StackOf(e, tid);
            if (sid < 0)
                return;

            int win = series != null ? series.WindowOf(t) : -1;
            _r.Detail[tid].Samples.Add(new Sample(win, sid));

            if (tid == _rec.UiThreadId)
            {
                int hw = FindHitch(t);
                if (hw >= 0)
                    _r.UiHitch.Samples.Add(new Sample(hw, sid));
                else
                    _r.UiHitchOutsideSamples++;
            }
        }

        /// <summary>The late probe whose window holds time <paramref name="t"/>, or -1. The probes are in time order and never overlap.</summary>
        private int FindHitch(long t)
        {
            List<Hitch> h = _rec.Hitches;
            int lo = 0, hi = h.Count - 1, best = -1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                if (h[mid].PostedTicks <= t) { best = mid; lo = mid + 1; }
                else hi = mid - 1;
            }
            return best >= 0 && t <= h[best].RanTicks ? best : -1;
        }

        private int StackOf(TraceEvent e, int tid)
        {
            CallStackIndex ci = e.CallStackIndex();
            if (!_stackCache.TryGetValue(ci, out int sid))
            {
                ReadStack(e, _frames, 64);
                sid = _frames.Count == 0 ? -1 : InternStack(_frames);
                _stackCache[ci] = sid;
            }
            if (sid >= 0 && !_r.RootFrame.ContainsKey(tid))
                _r.RootFrame[tid] = _r.Names[_r.Stacks[sid].Root];
            return sid;
        }

        private int Name(string s)
        {
            if (!_nameIds.TryGetValue(s, out int id))
            {
                id = _r.Names.Count;
                _r.Names.Add(s);
                _nameIds[s] = id;
            }
            return id;
        }

        private static bool IsNativeFrame(string f) => f.Contains("UNMANAGED_CODE_TIME", StringComparison.Ordinal);

        private int InternStack(List<string> frames) // leaf first
        {
            bool native = IsNativeFrame(frames[0]);
            int waitAt = -1;
            for (int i = 0; i < frames.Count && i < 6; i++)
                if (IsWaitFrame(frames[i])) { waitAt = i; break; }

            string self;
            if (waitAt >= 0)
            {
                string caller = "?";
                for (int i = 0; i < frames.Count; i++)
                    if (!IsWaitFrame(frames[i]) && !IsNativeFrame(frames[i])) { caller = frames[i]; break; }
                self = frames[waitAt] + "  <- " + caller;
            }
            else if (native)
                self = "[native code] called from " + (frames.Count > 1 ? frames[1] : "?");
            else
                self = frames[0];

            var info = new StackInfo { Self = Name(self), Path = Name(Short(frames, 8)) };
            info.Frames = new int[frames.Count];
            for (int i = 0; i < frames.Count; i++)
                info.Frames[i] = Name(IsNativeFrame(frames[i]) ? "[native]" : frames[i]);
            info.Root = info.Frames[frames.Count - 1];
            _r.Stacks.Add(info);
            return _r.Stacks.Count - 1;
        }

        // ---------------------------------------------------------------------------------------------------- runtime events

        private void OnRuntimeEvent(TraceEvent e)
        {
            long t = Ticks(e);
            if (t < _rec.StartTicks || t > _rec.EndTicks)
                return;
            string name = e.EventName ?? "";
            _r.EventCounts[name] = _r.EventCounts.GetValueOrDefault(name) + 1;
            int tid = e.ThreadID;

            if (name.StartsWith("GC/SuspendEEStart", StringComparison.Ordinal))
            {
                _suspendAt = t;
                _suspendIsGc = IsGcSuspension(SafePayload(e, "Reason"));
            }
            else if (name.StartsWith("GC/RestartEEStop", StringComparison.Ordinal))
            {
                if (_suspendAt != 0)
                {
                    double ms = Ms(t - _suspendAt);
                    if (_suspendIsGc)
                    {
                        _r.GcSuspensions++;
                        _r.GcPauseMs += ms;
                        if (ms > _r.GcMaxPauseMs)
                        {
                            _r.GcMaxPauseMs = ms;
                            _r.GcMaxPauseAtMs = _rec.MsSinceStart(_suspendAt);
                        }
                    }
                    else
                    {
                        // not a GC: the sampling profiler stops the whole process to read the stacks. That is the recorder's cost, not the app's.
                        _r.ProfilerSuspensions++;
                        _r.ProfilerSuspensionMs += ms;
                    }
                    _suspendAt = 0;
                }
            }
            else if (name.StartsWith("Contention/Start", StringComparison.Ordinal))
            {
                if (PerfRecorder.IsOwnThread(tid))
                    return;
                ReadStack(e, _frames, 12);
                _contentionStart[tid] = (t, Short(_frames, 5));
            }
            else if (name.StartsWith("Contention/Stop", StringComparison.Ordinal))
            {
                if (_contentionStart.Remove(tid, out var st))
                {
                    double ms = Ms(t - st.T);
                    if (ms < 0 || ms > 60_000)
                        return;
                    _r.ContentionMs += ms;
                    if (tid == _rec.UiThreadId)
                    {
                        _r.UiContentionMs += ms;
                        if (ms > _r.UiContentionMaxMs) _r.UiContentionMaxMs = ms;
                    }
                    var cur = _r.ContentionByStack.GetValueOrDefault(st.Stack);
                    _r.ContentionByStack[st.Stack] = (cur.Count + 1, cur.Ms + ms, Math.Max(cur.MaxMs, ms));
                }
            }
            else if (name.StartsWith("Exception/Start", StringComparison.Ordinal))
            {
                if (PerfRecorder.IsOwnThread(tid))
                    return;
                ReadStack(e, _frames, 12);
                string type = Convert.ToString(SafePayload(e, "ExceptionType")) ?? "?";
                string key = type + " @ " + ThrowSite(_frames);
                _r.Exceptions[key] = _r.Exceptions.GetValueOrDefault(key) + 1;
                _r.ExceptionTotal++;
                _throwAt[tid] = t;
            }
            else if (name.StartsWith("ExceptionCatch/Start", StringComparison.Ordinal))
            {
                _sawCatch = true;
                if (_throwAt.Remove(tid, out long thrown))
                {
                    double ms = Ms(t - thrown);
                    if (ms >= 0 && ms < 60_000)
                    {
                        _r.ExceptionDispatchMs += ms;
                        if (tid == _rec.UiThreadId)
                            _r.UiExceptionDispatchMs += ms;
                    }
                }
            }
            else if (name.StartsWith("GC/AllocationTick", StringComparison.Ordinal))
            {
                string type = Convert.ToString(SafePayload(e, "TypeName")) ?? "?";
                double bytes = 0;
                try { bytes = Convert.ToDouble(SafePayload(e, "AllocationAmount64") ?? SafePayload(e, "AllocationAmount") ?? 0); } catch { }
                ReadStack(e, _frames, 10);
                if (PerfRecorder.IsOwnThread(tid) || _frames.Any(f => f.StartsWith(_ownNamespace, StringComparison.Ordinal) || f.StartsWith("Microsoft.Diagnostics.", StringComparison.Ordinal)))
                {
                    _r.OwnAllocBytes += bytes; // the recorder's own garbage must not show up as the app's allocation
                    return;
                }
                string site = _frames.FirstOrDefault(f => !f.StartsWith("System.", StringComparison.Ordinal) && !f.StartsWith("Microsoft.", StringComparison.Ordinal)) ?? (_frames.Count > 0 ? _frames[0] : "?");
                _r.AllocBytesSeen += bytes;
                var cur = _r.AllocByType.GetValueOrDefault(type);
                _r.AllocByType[type] = (cur.Ticks + 1, cur.Bytes + bytes);
                string siteKey = type + " @ " + site;
                _r.AllocBySite[siteKey] = _r.AllocBySite.GetValueOrDefault(siteKey) + bytes;
            }
        }

        private static object? SafePayload(TraceEvent e, string field)
        {
            try { return e.PayloadByName(field); }
            catch { return null; }
        }

        /// <summary>The runtime suspends threads for the GC and for the sampling profiler; only the first is a GC pause.</summary>
        private static bool IsGcSuspension(object? reason)
        {
            if (reason == null)
                return false;
            string s = reason.ToString() ?? "";
            if (s.Contains("GC", StringComparison.Ordinal))
                return true; // SuspendForGC, SuspendForGCPrep
            try
            {
                int v = Convert.ToInt32(reason);
                return v == 1 || v == 6;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>The frame that threw: the first one that is not the runtime's throw / dispatch machinery.</summary>
        private static string ThrowSite(List<string> frames)
        {
            foreach (string f in frames)
            {
                if (f.StartsWith("System.Runtime.EH", StringComparison.Ordinal) || f.StartsWith("System.Runtime.ExceptionServices", StringComparison.Ordinal)
                    || f.StartsWith("System.Exception", StringComparison.Ordinal) || f.StartsWith("System.ThrowHelper", StringComparison.Ordinal)
                    || IsNativeFrame(f) || f.Contains("!0x", StringComparison.Ordinal))
                    continue;
                return f;
            }
            return frames.Count > 0 ? frames[0] : "?";
        }
    }

    // ================================================================================================================ stacks

    private static readonly string[] WaitMarkers =
    {
        "WaitHandle.Wait", "WaitHandle.WaitOne", "WaitHandle.WaitAny", "WaitHandle.WaitAll", "Monitor.Wait", "Monitor.Enter", "Monitor.ReliableEnter", "Monitor.TryEnter", "Thread.Sleep", "Thread.Join",
        "SemaphoreSlim.Wait", "ManualResetEventSlim.Wait", "ManualResetEvent", "AutoResetEvent", "LowLevelLifoSemaphore", "LowLevelMonitor", "BlockingCollection", "Task.Wait", "Task.InternalWait",
        "GetAwaiter().GetResult", "TaskAwaiter.GetResult", "ValueTaskAwaiter", "Monitor.ObjWait", "Condition.Wait", "CancellationToken.WaitHandle",
    };

    /// <summary>Only NAMES a blocking frame for the report; whether the thread really was parked is decided by its OS CPU time, not by this list.</summary>
    private static bool IsWaitFrame(string f)
    {
        foreach (string m in WaitMarkers)
            if (f.Contains(m, StringComparison.Ordinal))
                return true;
        return false;
    }

    private static void ReadStack(TraceEvent e, List<string> into, int max)
    {
        into.Clear();
        TraceCallStack? cs = e.CallStack(); // leaf first
        for (; cs != null && into.Count < max; cs = cs.Caller)
        {
            TraceCodeAddress a = cs.CodeAddress;
            string m = a.FullMethodName;
            if (string.IsNullOrEmpty(m) || m == "?")
                m = (string.IsNullOrEmpty(a.ModuleName) ? "?" : a.ModuleName) + "!0x" + a.Address.ToString("x");
            into.Add(m.Length > 140 ? m.Substring(0, 140) + "..." : m);
        }
    }

    private static string Short(List<string> frames, int n)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < frames.Count && i < n; i++)
        {
            if (i > 0) sb.Append(" <- ");
            sb.Append(IsNativeFrame(frames[i]) ? "[native]" : frames[i]);
        }
        return sb.ToString();
    }

    private static bool IsNativeFrame(string f) => f.Contains("UNMANAGED_CODE_TIME", StringComparison.Ordinal);
}
