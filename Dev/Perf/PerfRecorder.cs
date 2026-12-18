namespace SparkyEdit.Dev.Perf;

using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

/// <summary>
/// Press F7 (SPARKYEDIT_PERF_KEY=&lt;Avalonia Key name&gt; changes it) to start recording, press it again to stop: ONE text file lands in the project folder
/// (SPARKYEDIT_PERF_DIR overrides it). The little badge in the top right corner shows the state and, when done, the path. Give that file to an AI: section 1 names the bottleneck.
///
/// SEPARATE FROM THE APP LOG BY DESIGN: this recorder never writes to SparkyLogger and never reads it. Nothing it does can show up in the app's log, and nothing in the
/// app's log can end up in the report. It reports through its badge, a beep, and the report file.
///
/// DYNAMIC BY DESIGN: nothing in here knows a feature. It records what the PROCESS does:
///   * every thread's CPU (OS counters, polled every ~20 ms), every managed call stack (the runtime's sampling profiler, via EventPipe, in-process),
///   * UI thread responsiveness (a probe job posted to the UI thread: a late probe = a dropped frame), and which stack the UI thread was in while it was late,
///   * GC pauses / allocations (by type and call site) / lock contention / exceptions (runtime events),
///   * every System.Diagnostics.Metrics instrument and ActivitySource that exists in the process (discovered at runtime).
/// A feature you add next month shows up in the stacks, the thread table and the stall analysis on its own.
///
/// OPTIONAL labels (one line each, never required, no cost while not recording):
///   PerfRecorder.Frame("MyViewer", workMs);       // "one frame of source X was produced" -> fps, frame pacing and work time per source
///   using (PerfRecorder.Span("Export.Encode")) {} // a named duration -> count / total / max per name
/// </summary>
public static class PerfRecorder
{
    /// <summary>Taken from the entry assembly, so this folder of files can move to another app unchanged.</summary>
    public static readonly string AppName = Assembly.GetEntryAssembly()?.GetName().Name ?? "App";

    /// <summary>"SPARKYEDIT_" for SparkyEdit. Environment variables of the recorder (PERF_KEY, PERF_DIR) and of the app start with it.</summary>
    public static readonly string EnvPrefix = AppName.ToUpperInvariant().Replace(' ', '_') + "_";

    public static string KeyEnv => EnvPrefix + "PERF_KEY";

    public const double AutoStopSeconds = 90.0; // a safety net: the profiler's trace grows with the recording time

    private static int _state; // 0 idle, 1 recording, 2 writing the report, 3 starting
    private static RecordingSession? _session;
    private static bool _hooked;
    private static long _lastToggle;
    private static PerfIndicator? _indicator;
    private static string _keyName = "F7";
    private static readonly HashSet<int> s_own = new();
    private static readonly ConcurrentDictionary<string, string> s_notes = new(StringComparer.Ordinal);

    public static bool IsRecording => Volatile.Read(ref _state) == 1;

    /// <summary>Records a persistent runtime note (e.g. backend/surface mode) included in every performance report.</summary>
    public static void Note(string key, string value)
    {
        if (!string.IsNullOrEmpty(key))
            s_notes[key] = value ?? string.Empty;
    }

    internal static IReadOnlyList<KeyValuePair<string, string>> GetNotes()
    {
        var list = new List<KeyValuePair<string, string>>(s_notes);
        list.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
        return list;
    }

    /// <summary>The calling thread belongs to the recorder: its CPU is reported as overhead, not as the app's.</summary>
    internal static void RegisterOwnThread()
    {
        int id = PerfNative.CurrentThreadId();
        lock (s_own)
            s_own.Add(id);
    }

    internal static bool IsOwnThread(int id)
    {
        lock (s_own)
            return s_own.Contains(id);
    }

    /// <summary>
    /// Call once at startup. Two independent triggers, so the key works wherever the focus is:
    ///   1. an Avalonia tunnel handler on every window (works for any key name),
    ///   2. a Win32 key poll (function keys only), which also works while a native surface such as the renderer's window has the keyboard focus.
    /// Both call <see cref="OnHotkey"/>, which ignores a second trigger within 0.4 s.
    /// </summary>
    public static void InstallHotkey()
    {
        if (_hooked)
            return;
        _hooked = true;

        Key key = Key.F7;
        if (Enum.TryParse(Environment.GetEnvironmentVariable(KeyEnv), true, out Key custom))
            key = custom;
        _keyName = key.ToString();

        InputElement.KeyDownEvent.AddClassHandler<TopLevel>(
            (top, e) =>
            {
                if (e.Key != key || e.KeyModifiers != KeyModifiers.None)
                    return;
                e.Handled = true;
                OnHotkey();
            },
            RoutingStrategies.Tunnel,
            handledEventsToo: true);

        int vk = key >= Key.F1 && key <= Key.F24 ? 0x70 + (key - Key.F1) : 0;
        if (OperatingSystem.IsWindows() && vk != 0)
        {
            var poll = new Thread(() => PollKey(vk)) { IsBackground = true, Name = "PerfRecorder hotkey poll" };
            poll.Start();
        }
    }

    private static void PollKey(int vk)
    {
        RegisterOwnThread();
        bool wasDown = false;
        uint pid = (uint)Environment.ProcessId;
        while (true)
        {
            try
            {
                bool down = (PerfNative.GetAsyncKeyState(vk) & 0x8000) != 0;
                if (down && !wasDown
                    && (PerfNative.GetAsyncKeyState(0x11) & 0x8000) == 0 && (PerfNative.GetAsyncKeyState(0x10) & 0x8000) == 0 && (PerfNative.GetAsyncKeyState(0x12) & 0x8000) == 0 // no Ctrl / Shift / Alt
                    && PerfNative.GetWindowThreadProcessId(PerfNative.GetForegroundWindow(), out uint owner) != 0 && owner == pid)                                            // one of OUR windows is in front
                    OnHotkey();
                wasDown = down;
            }
            catch
            {
            }
            Thread.Sleep(15);
        }
    }

    private static void OnHotkey()
    {
        long now = Stopwatch.GetTimestamp();
        long last = Volatile.Read(ref _lastToggle);
        if (now - last < Stopwatch.Frequency * 4 / 10 || Interlocked.CompareExchange(ref _lastToggle, now, last) != last)
            return; // key repeat, or the other trigger already handled this press

        // Stopping does not need the UI thread: this way a UI thread that is frozen at this very moment is still caught as "frozen at the end".
        if (Volatile.Read(ref _state) == 1)
            Stop();
        else
            Dispatcher.UIThread.Post(Toggle);
    }

    public static void Toggle()
    {
        int s = Volatile.Read(ref _state);
        if (s == 1)
        {
            Stop();
            return;
        }
        if (s != 0)
            return; // starting, or the previous report is still being written
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(Toggle);
            return;
        }
        Start();
    }

    private static void Start()
    {
        if (Interlocked.CompareExchange(ref _state, 3, 0) != 0)
            return;
        RecordingSession? s = null;
        try
        {
            s = new RecordingSession();
            s.AutoStop = Stop;
            s.Start(); // UI thread: it needs the UI thread's id and handle
            _session = s;
            Volatile.Write(ref _state, 1);
            PerfNative.Beep(0x40);
            _indicator?.Close();
            _indicator = new PerfIndicator();
            _indicator.ShowRecording(_keyName);
        }
        catch (Exception ex)
        {
            try { s?.Abort(); } catch { }
            _session = null;
            Volatile.Write(ref _state, 0);
            PerfNative.Beep(0x10);
            _indicator?.Close();
            _indicator = new PerfIndicator();
            _indicator.ShowFailed("could not start: " + ex.Message);
        }
    }

    private static void Stop()
    {
        if (Interlocked.CompareExchange(ref _state, 2, 1) != 1)
            return;
        RecordingSession? s = _session;
        if (s == null)
        {
            Volatile.Write(ref _state, 0);
            return;
        }
        PerfNative.Beep(0);
        Dispatcher.UIThread.Post(() => _indicator?.ShowAnalysing());

        // Its own thread (not the thread pool: a starved pool must not delay the end of the recording).
        var worker = new Thread(() =>
        {
            RegisterOwnThread();
            try
            {
                string path = s.StopAndWriteReport();
                PerfNative.Beep(0x40);
                Dispatcher.UIThread.Post(() => _indicator?.ShowDone(path));
            }
            catch (Exception ex)
            {
                string message = ex.Message;
                PerfNative.Beep(0x10);
                Dispatcher.UIThread.Post(() => _indicator?.ShowFailed(message));
            }
            finally
            {
                _session = null;
                Volatile.Write(ref _state, 0);
            }
        }) { IsBackground = true, Name = "PerfRecorder report" };
        worker.Start();
    }

    /// <summary>One frame of <paramref name="source"/> was produced. <paramref name="workMs"/>: how long producing it took (optional, -1 = unknown). Near free while not recording.</summary>
    public static void Frame(string source, double workMs = -1.0)
    {
        if (Volatile.Read(ref _state) == 1)
            _session?.AddFrame(source, workMs);
    }

    /// <summary>A named duration: <c>using (PerfRecorder.Span("Name")) { ... }</c>. Near free while not recording.</summary>
    public static PerfSpan Span(string name) => Volatile.Read(ref _state) == 1 ? new PerfSpan(name, Stopwatch.GetTimestamp()) : default;

    internal static void EndSpan(string name, long start)
    {
        if (Volatile.Read(ref _state) == 1)
        {
            long end = Stopwatch.GetTimestamp();
            _session?.AddSpan(name, (end - start) * 1000.0 / Stopwatch.Frequency, end);
        }
    }
}

public readonly struct PerfSpan : IDisposable
{
    private readonly string? _name;
    private readonly long _t0;
    internal PerfSpan(string name, long t0) { _name = name; _t0 = t0; }
    public void Dispose()
    {
        if (_name != null)
            PerfRecorder.EndSpan(_name, _t0);
    }
}

// ================================================================================================================================ native

internal static class PerfNative
{
    [DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll")] public static extern IntPtr OpenThread(uint access, bool inherit, uint threadId);
    [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll")] public static extern bool GetThreadTimes(IntPtr thread, out long create, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll")] public static extern bool QueryThreadCycleTime(IntPtr thread, out ulong cycles);
    [DllImport("kernel32.dll")] public static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] public static extern bool GetProcessTimes(IntPtr process, out long create, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll")] public static extern int GetThreadDescription(IntPtr thread, out IntPtr description);
    [DllImport("kernel32.dll")] public static extern IntPtr LocalFree(IntPtr mem);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr CreateWaitableTimerExW(IntPtr attributes, string? name, uint flags, uint access);
    [DllImport("kernel32.dll")] public static extern bool SetWaitableTimer(IntPtr timer, ref long dueTime, int period, IntPtr routine, IntPtr arg, bool resume);
    [DllImport("kernel32.dll")] public static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
    [DllImport("user32.dll")] public static extern bool MessageBeep(uint type);
    [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("libc", EntryPoint = "syscall", SetLastError = false)]
    private static extern long LinuxSyscall0(long number);

    [DllImport("libc", EntryPoint = "sysconf")]
    private static extern long LinuxSysconf(int name);

    private static readonly long s_linuxTicksPerSec = InitLinuxTicksPerSec();

    private static long InitLinuxTicksPerSec()
    {
        if (!OperatingSystem.IsLinux())
            return 100;
        try
        {
            long v = LinuxSysconf(2); // _SC_CLK_TCK
            return v > 0 ? v : 100;
        }
        catch
        {
            return 100;
        }
    }

    public static void Beep(uint type)
    {
        if (!OperatingSystem.IsWindows())
            return;
        try { MessageBeep(type); } catch { }
    }

    public static int CurrentThreadId()
    {
        if (OperatingSystem.IsWindows())
            return (int)GetCurrentThreadId();
        if (OperatingSystem.IsLinux())
        {
            try
            {
                // SYS_gettid: 186 on x86_64, 178 on arm64
                long nr = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? 178 : 186;
                long tid = LinuxSyscall0(nr);
                if (tid > 0)
                    return (int)tid;
            }
            catch { }
        }
        return Environment.CurrentManagedThreadId;
    }

    public static double ProcessCpuMs()
    {
        if (OperatingSystem.IsWindows())
            return GetProcessTimes(GetCurrentProcess(), out _, out _, out long k, out long u) ? (k + u) / 10000.0 : 0.0;
        try
        {
            using Process p = Process.GetCurrentProcess();
            return p.TotalProcessorTime.TotalMilliseconds;
        }
        catch
        {
            return 0.0;
        }
    }

    public static bool TryReadLinuxThreadStat(int tid, out long time100ns, out string name)
    {
        time100ns = 0;
        name = "";
        try
        {
            string stat = System.IO.File.ReadAllText($"/proc/self/task/{tid}/stat");
            int rparen = stat.LastIndexOf(')');
            if (rparen < 0 || rparen + 2 >= stat.Length)
                return false;
            int lparen = stat.IndexOf('(');
            if (lparen >= 0 && rparen > lparen)
                name = stat.Substring(lparen + 1, rparen - lparen - 1);
            string[] rest = stat.Substring(rparen + 2).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            // rest[0] = state (field 3), utime = field 14 -> index 11, stime = field 15 -> index 12
            if (rest.Length > 12 &&
                long.TryParse(rest[11], out long utime) &&
                long.TryParse(rest[12], out long stime))
            {
                time100ns = (utime + stime) * (10_000_000L / Math.Max(1L, s_linuxTicksPerSec));
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static long ThreadTimes100ns(int tid, IntPtr handle)
    {
        if (OperatingSystem.IsWindows())
            return Times(handle);
        return TryReadLinuxThreadStat(tid, out long t, out _) ? t : 0;
    }

    public static string ThreadNameFor(int tid, IntPtr handle)
    {
        if (OperatingSystem.IsWindows())
            return ThreadName(handle);
        return TryReadLinuxThreadStat(tid, out _, out string n) ? n : "";
    }

    /// <summary>Kernel + user time of a thread in 100 ns units (tick based: coarse, only used as a fallback and for the scale), 0 on failure.</summary>
    public static long Times(IntPtr thread) => thread != IntPtr.Zero && GetThreadTimes(thread, out _, out _, out long k, out long u) ? k + u : 0;

    /// <summary>The thread's CPU cycle counter (exact, not tick based), 0 on failure.</summary>
    public static ulong Cycles(IntPtr thread) => thread != IntPtr.Zero && QueryThreadCycleTime(thread, out ulong c) ? c : 0UL;

    public static string ThreadName(IntPtr h)
    {
        if (h == IntPtr.Zero)
            return "";
        try
        {
            if (GetThreadDescription(h, out IntPtr d) >= 0 && d != IntPtr.Zero)
            {
                string s = Marshal.PtrToStringUni(d) ?? "";
                LocalFree(d);
                return s;
            }
        }
        catch
        {
        }
        return "";
    }
}

/// <summary>A sleep that is accurate to about half a millisecond (a high resolution waitable timer; Thread.Sleep is only as fine as the system timer, often 15.6 ms).</summary>
internal sealed class PerfTimer : IDisposable
{
    private IntPtr _h;

    public PerfTimer()
    {
        if (!OperatingSystem.IsWindows())
        {
            _h = IntPtr.Zero;
            return;
        }
        try { _h = PerfNative.CreateWaitableTimerExW(IntPtr.Zero, null, 0x00000002 /* CREATE_WAITABLE_TIMER_HIGH_RESOLUTION */, 0x1F0003 /* TIMER_ALL_ACCESS */); }
        catch { _h = IntPtr.Zero; }
    }

    public void Wait(double ms)
    {
        if (_h != IntPtr.Zero)
        {
            long due = -(long)(ms * 10000.0); // negative = relative, 100 ns units
            if (PerfNative.SetWaitableTimer(_h, ref due, 0, IntPtr.Zero, IntPtr.Zero, false))
            {
                PerfNative.WaitForSingleObject(_h, (uint)(ms + 100.0));
                return;
            }
        }
        Thread.Sleep(Math.Max(1, (int)ms));
    }

    public void Dispose()
    {
        if (_h != IntPtr.Zero)
        {
            PerfNative.CloseHandle(_h);
            _h = IntPtr.Zero;
        }
    }
}

// ================================================================================================================================ data

internal sealed class FrameSeries
{
    public readonly object Lock = new();
    public readonly List<double> T = new();    // ms since the recording started
    public readonly List<double> Work = new(); // ms of work (or -1)
}

internal sealed class SpanStat
{
    public long Count;
    public double TotalMs, MaxMs, MaxAtMs;
}

internal sealed class MetricStat
{
    public long Count;
    public double Sum, First = double.NaN, Last = double.NaN, Min = double.NaN, Max = double.NaN;
    public string Kind = "";
    public bool Observable;
}

/// <summary>
/// One thread's CPU cycle counter over time, polled every ~20 ms. The profiler's samples are laid over it: "in this window the thread used X% of a core".
/// Idle stretches are stored as one point (the time of the last unchanged reading is moved forward), so the memory stays small and every window is exact.
/// Cycles are exact; the OS's thread TIME is only counted per clock tick (15.6 ms), too coarse for 20 ms windows. <see cref="MsPerCycle"/> converts one into the other
/// (one factor for the whole process, found from the totals of all threads).
/// </summary>
internal sealed class CpuSeries
{
    private readonly List<long> _t = new();    // Stopwatch ticks
    private readonly List<ulong> _cyc = new(); // the thread's cycle counter at that time

    public bool Usable = true;
    public double MsPerCycle;

    public double TotalCycles => _cyc.Count < 2 ? 0.0 : (double)(_cyc[_cyc.Count - 1] - _cyc[0]);

    public void Add(long t, ulong cycles)
    {
        int n = _t.Count;
        if (n > 0 && t < _t[n - 1])
            t = _t[n - 1];
        if (n >= 2 && _cyc[n - 1] == cycles && _cyc[n - 2] == cycles)
        {
            _t[n - 1] = t; // still idle: stretch the idle window instead of adding a point
            return;
        }
        _t.Add(t);
        _cyc.Add(cycles);
    }

    /// <summary>The window (index) that holds time <paramref name="t"/>, or -1 when the series does not cover it.</summary>
    public int WindowOf(long t)
    {
        int n = _t.Count;
        if (!Usable || n < 2 || t < _t[0] || t > _t[n - 1])
            return -1;
        int lo = 0, hi = n - 1; // the last point at or before t
        while (lo < hi)
        {
            int mid = (lo + hi + 1) >> 1;
            if (_t[mid] <= t) lo = mid; else hi = mid - 1;
        }
        return lo >= n - 1 ? n - 2 : lo;
    }

    /// <summary>The fraction (0..1) of window <paramref name="w"/> the thread was on a core, NaN when unknown.</summary>
    public double Busy(int w)
    {
        if (!Usable || MsPerCycle <= 0.0 || w < 0 || w >= _t.Count - 1)
            return double.NaN;
        double wallMs = (_t[w + 1] - _t[w]) * 1000.0 / Stopwatch.Frequency;
        if (wallMs <= 0.0 || _cyc[w + 1] < _cyc[w])
            return double.NaN;
        double cpuMs = (double)(_cyc[w + 1] - _cyc[w]) * MsPerCycle;
        double b = cpuMs / wallMs;
        return b < 0.0 ? 0.0 : b > 1.0 ? 1.0 : b;
    }
}

internal sealed class ThreadAcc
{
    public int Id;
    public string Name = "";
    public bool Own, Ended;
    public IntPtr Handle;
    public long FirstTimes, LastTimes;   // GetThreadTimes kernel + user, 100 ns units (0 at the first reading for a thread created during the recording)
    public double CpuMs;                 // the thread's CPU time over the recording, set when the recording ends
    public int Snapshots, WaitSnapshots;
    public readonly Dictionary<string, int> WaitReasons = new();
    public readonly CpuSeries Series = new();
}

internal sealed class SecondRow
{
    public int Second;
    public double CoresBusy, UiMaxLatencyMs, GcPauseMs, AllocMb;
    public int UiHitches, Gen0, Gen1, Gen2, PoolQueue;
    public long LockContentions;
    public Dictionary<string, int> Frames = new();
}

/// <summary>One late UI probe. <see cref="Open"/>: the UI thread had not answered yet when the recording ended (the real stall is longer).</summary>
internal readonly record struct Hitch(long PostedTicks, long RanTicks, double LatencyMs, double UiCpuMs, bool Open);

// ================================================================================================================================ the session

internal sealed class RecordingSession
{
    public const double HitchMs = 16.0;      // a UI thread that needs longer than this to start a tiny job has missed a 60 Hz frame
    private const double ProbePeriodMs = 2.0;

    public Action? AutoStop;
    public DateTime StartUtc, EndUtc;
    public long StartTicks, EndTicks;
    public int UiThreadId;
    public readonly ConcurrentDictionary<string, FrameSeries> Frames = new();
    public readonly ConcurrentDictionary<string, SpanStat> Spans = new();
    public readonly ConcurrentDictionary<string, MetricStat> Metrics = new();
    public readonly Dictionary<int, ThreadAcc> Threads = new();
    public readonly List<SecondRow> Rows = new();
    public readonly List<float> UiLatencies = new();   // every probe
    public readonly List<float> ProbeBlindMs = new();  // time between a probe being served and the next one posted
    public readonly List<Hitch> Hitches = new();       // in time order, never overlapping
    public List<GpuSample> GpuSamples = new();
    public int Cores = Environment.ProcessorCount;
    public double ProcessCpuMs;
    public TimeSpan GcPauseTotal;
    public long AllocBytesTotal, LockContentionTotal;
    public int Gen0Total, Gen1Total, Gen2Total;
    public TraceResult? Trace;

    private IntPtr _uiHandle;
    private Process? _proc;
    private Thread? _heartbeat, _collector;
    private PerfGpuSampler? _gpuSampler;
    private volatile bool _stop;
    private PerfTrace? _trace;
    private MeterListener? _meters;
    private ActivityListener? _activities;
    private Action? _beat;

    // probe state: 0 free, 1 posted, 2 served (the probe thread reads the numbers, then frees it)
    private int _hbState;
    private long _hbPosted, _hbRan, _lastRan;
    private long _hbTimesPost, _hbTimesRan;
    private ulong _hbCycPost, _hbCycRan;
    private readonly object _hbLock = new();
    private double _secondMaxLatency;
    private int _secondHitches;
    private readonly List<ulong> _hitchCycles = new();
    private readonly List<long> _hitchTimes = new();

    // baselines at the start, and of the previous second
    private double _startProcCpuMs, _prevCpuMs;
    private long _startAlloc, _prevAlloc, _startLock, _prevLock, _prevRowTicks;
    private TimeSpan _startPause, _prevPause;
    private int _sg0, _sg1, _sg2, _pg0, _pg1, _pg2;
    private readonly Dictionary<string, int> _prevFrames = new();

    public double MsSinceStart(long ticks) => (ticks - StartTicks) * 1000.0 / Stopwatch.Frequency;
    public DateTime TicksToUtc(long ticks) => StartUtc.AddTicks((long)((ticks - StartTicks) * 10_000_000.0 / Stopwatch.Frequency));

    private static double ProcCpuMs() => PerfNative.ProcessCpuMs();

    public void Start()
    {
        UiThreadId = PerfNative.CurrentThreadId();
        _uiHandle = OperatingSystem.IsWindows() ? PerfNative.OpenThread(0x0800 /* THREAD_QUERY_LIMITED_INFORMATION */, false, (uint)UiThreadId) : IntPtr.Zero;

        _trace = new PerfTrace(System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"{PerfRecorder.AppName.ToLowerInvariant()}-perf-{Environment.ProcessId}.nettrace"));
        _trace.Start(); // never throws: a failure is reported in the file

        StartMeters();

        _proc = Process.GetCurrentProcess();
        StartUtc = DateTime.UtcNow;
        StartTicks = Stopwatch.GetTimestamp();
        _startProcCpuMs = _prevCpuMs = ProcCpuMs();
        _startAlloc = _prevAlloc = GC.GetTotalAllocatedBytes(false);
        _startLock = _prevLock = Monitor.LockContentionCount;
        _startPause = _prevPause = GC.GetTotalPauseDuration();
        _sg0 = _pg0 = GC.CollectionCount(0);
        _sg1 = _pg1 = GC.CollectionCount(1);
        _sg2 = _pg2 = GC.CollectionCount(2);
        _prevRowTicks = StartTicks;
        Discover(initial: true, sampleWait: true);
        try { _meters?.RecordObservableInstruments(); } catch { }

        _beat = BeatOnUi;
        _heartbeat = new Thread(HeartbeatLoop) { IsBackground = true, Name = "PerfRecorder probe", Priority = ThreadPriority.AboveNormal };
        _collector = new Thread(CollectorLoop) { IsBackground = true, Name = "PerfRecorder collector" };
        _gpuSampler = new PerfGpuSampler(StartTicks);
        _heartbeat.Start();
        _collector.Start();
        _gpuSampler.Start();
    }

    /// <summary>A start that failed half way: stop everything and throw the partial data away.</summary>
    public void Abort()
    {
        _stop = true;
        try { _gpuSampler?.Stop(); } catch { }
        try { _meters?.Dispose(); } catch { }
        try { _activities?.Dispose(); } catch { }
        try { _trace?.Discard(); } catch { }
    }

    public string StopAndWriteReport()
    {
        // 1. end the loops, then take the end of the recording
        _stop = true;
        _heartbeat?.Join(3000);
        _collector?.Join(3000);
        _gpuSampler?.Stop();
        if (_gpuSampler != null)
            GpuSamples = _gpuSampler.Snapshot();
        ProcessProbe(post: false);
        long end = Stopwatch.GetTimestamp();
        EndTicks = end;
        EndUtc = DateTime.UtcNow;

        // 2. a probe that was never answered: the UI thread is STILL stalled. Without this the worst stall of all (a freeze that lasts to the end) would be invisible.
        if (Volatile.Read(ref _hbState) == 1)
        {
            double lat = (end - _hbPosted) * 1000.0 / Stopwatch.Frequency;
            if (lat >= HitchMs)
            {
                Hitches.Add(new Hitch(_hbPosted, end, lat, 0.0, true));
                _hitchCycles.Add(OperatingSystem.IsWindows() ? PerfNative.Cycles(_uiHandle) - _hbCycPost : 0UL);
                _hitchTimes.Add(PerfNative.ThreadTimes100ns(UiThreadId, _uiHandle) - _hbTimesPost);
                UiLatencies.Add((float)lat); // a probe that is still unanswered is only counted once it is a stall (a young one says nothing)
            }
        }

        // 3. exact totals at the end (not the last full second)
        Discover(initial: false, sampleWait: false);
        PollThreads();
        try { _meters?.RecordObservableInstruments(); } catch { }
        try { _meters?.Dispose(); } catch { }
        try { _activities?.Dispose(); } catch { }
        ProcessCpuMs = ProcCpuMs() - _startProcCpuMs;
        GcPauseTotal = GC.GetTotalPauseDuration() - _startPause;
        AllocBytesTotal = GC.GetTotalAllocatedBytes(false) - _startAlloc;
        LockContentionTotal = Monitor.LockContentionCount - _startLock;
        Gen0Total = GC.CollectionCount(0) - _sg0;
        Gen1Total = GC.CollectionCount(1) - _sg1;
        Gen2Total = GC.CollectionCount(2) - _sg2;
        FinishThreads();

        // 4. the profiler's trace, read back with the CPU windows above
        _trace?.Stop();
        Trace = _trace?.Analyze(this);
        _trace?.Discard();

        string dir = ReportDirectory();
        string file = System.IO.Path.Combine(dir, $"{PerfRecorder.AppName.ToLowerInvariant()}-perf-{StartUtc.ToLocalTime():yyyyMMdd-HHmmss}.txt");
        System.IO.File.WriteAllText(file, PerfReport.Build(this), new UTF8Encoding(false));
        return file;
    }

    /// <summary>{PREFIX}PERF_DIR if set; otherwise the project folder (the first folder above the exe that holds a .csproj named like the app); otherwise next to the exe.</summary>
    private static string ReportDirectory()
    {
        string? env = Environment.GetEnvironmentVariable(PerfRecorder.EnvPrefix + "PERF_DIR");
        if (!string.IsNullOrWhiteSpace(env))
        {
            System.IO.Directory.CreateDirectory(env);
            return env;
        }
        for (var d = new System.IO.DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (System.IO.File.Exists(System.IO.Path.Combine(d.FullName, PerfRecorder.AppName + ".csproj")))
                return d.FullName;
        return AppContext.BaseDirectory;
    }

    // ------------------------------------------------------------------------------------------------ frame labels / spans / meters

    public void AddFrame(string source, double workMs)
    {
        FrameSeries fs = Frames.GetOrAdd(source, _ => new FrameSeries());
        double t = MsSinceStart(Stopwatch.GetTimestamp());
        lock (fs.Lock)
        {
            if (fs.T.Count < 400_000)
            {
                fs.T.Add(t);
                fs.Work.Add(workMs);
            }
        }
    }

    public void AddSpan(string name, double ms, long atTicks)
    {
        SpanStat st = Spans.GetOrAdd(name, _ => new SpanStat());
        lock (st)
        {
            st.Count++;
            st.TotalMs += ms;
            if (ms > st.MaxMs) { st.MaxMs = ms; st.MaxAtMs = MsSinceStart(atTicks); }
        }
    }

    private void StartMeters()
    {
        try
        {
            _meters = new MeterListener();
            _meters.InstrumentPublished = (inst, listener) => listener.EnableMeasurementEvents(inst);
            _meters.SetMeasurementEventCallback<byte>((i, m, tags, _) => Measure(i, m, tags));
            _meters.SetMeasurementEventCallback<short>((i, m, tags, _) => Measure(i, m, tags));
            _meters.SetMeasurementEventCallback<int>((i, m, tags, _) => Measure(i, m, tags));
            _meters.SetMeasurementEventCallback<long>((i, m, tags, _) => Measure(i, m, tags));
            _meters.SetMeasurementEventCallback<float>((i, m, tags, _) => Measure(i, m, tags));
            _meters.SetMeasurementEventCallback<double>((i, m, tags, _) => Measure(i, m, tags));
            _meters.SetMeasurementEventCallback<decimal>((i, m, tags, _) => Measure(i, (double)m, tags));
            _meters.Start();

            _activities = new ActivityListener
            {
                ShouldListenTo = _ => true,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStopped = a =>
                {
                    try { AddSpan("[activity] " + a.Source.Name + "/" + a.OperationName, a.Duration.TotalMilliseconds, Stopwatch.GetTimestamp()); }
                    catch { }
                },
            };
            ActivitySource.AddActivityListener(_activities);
        }
        catch
        {
            // metrics are a bonus
        }
    }

    private void Measure(Instrument i, double v, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        try
        {
            string key = i.Meter.Name + "/" + i.Name + (string.IsNullOrEmpty(i.Unit) ? "" : " [" + i.Unit + "]") + TagText(tags);
            if (!Metrics.TryGetValue(key, out MetricStat? st))
            {
                if (Metrics.Count >= 300)
                    return; // a tag with unbounded values must not grow the table forever
                st = Metrics.GetOrAdd(key, _ => new MetricStat { Kind = i.GetType().Name.Replace("`1", ""), Observable = i.IsObservable });
            }
            lock (st)
            {
                if (st.Count == 0) { st.First = v; st.Min = v; st.Max = v; }
                else
                {
                    if (v < st.Min) st.Min = v;
                    if (v > st.Max) st.Max = v;
                }
                st.Count++;
                st.Sum += v;
                st.Last = v;
            }
        }
        catch
        {
        }
    }

    private static string TagText(ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        if (tags.Length == 0)
            return "";
        var sb = new StringBuilder(" {");
        for (int k = 0; k < tags.Length && k < 4; k++)
        {
            if (k > 0) sb.Append(',');
            sb.Append(tags[k].Key).Append('=').Append(tags[k].Value);
        }
        if (tags.Length > 4) sb.Append(",...");
        return sb.Append('}').ToString();
    }

    // ------------------------------------------------------------------------------------------------ UI probe

    private void BeatOnUi() // UI thread
    {
        if (_stop)
            return;
        _hbTimesRan = PerfNative.ThreadTimes100ns(UiThreadId, _uiHandle);
        _hbCycRan = OperatingSystem.IsWindows() ? PerfNative.Cycles(_uiHandle) : 0UL;
        _hbRan = Stopwatch.GetTimestamp();
        Volatile.Write(ref _hbState, 2);
    }

    private void HeartbeatLoop()
    {
        PerfRecorder.RegisterOwnThread();
        using var timer = new PerfTimer();
        while (!_stop)
        {
            ProcessProbe(post: true);
            timer.Wait(ProbePeriodMs);
        }
    }

    /// <summary>Takes the result of a served probe and, when <paramref name="post"/>, sends the next one. Only one probe is ever in flight.</summary>
    private void ProcessProbe(bool post)
    {
        int s = Volatile.Read(ref _hbState);
        if (s == 2)
        {
            double lat = (_hbRan - _hbPosted) * 1000.0 / Stopwatch.Frequency;
            lock (_hbLock)
            {
                if (UiLatencies.Count < 600_000)
                    UiLatencies.Add((float)lat);
                if (lat > _secondMaxLatency)
                    _secondMaxLatency = lat;
                if (lat >= HitchMs)
                {
                    _secondHitches++;
                    if (Hitches.Count < 20_000)
                    {
                        Hitches.Add(new Hitch(_hbPosted, _hbRan, lat, 0.0, false)); // the CPU time is filled in at the end (it needs the cycle scale)
                        _hitchCycles.Add(_hbCycRan - _hbCycPost);
                        _hitchTimes.Add(_hbTimesRan - _hbTimesPost);
                    }
                }
            }
            _lastRan = _hbRan;
            Volatile.Write(ref _hbState, 0);
            s = 0;
        }
        if (s == 0 && post && !_stop)
        {
            _hbTimesPost = PerfNative.ThreadTimes100ns(UiThreadId, _uiHandle);
            _hbCycPost = OperatingSystem.IsWindows() ? PerfNative.Cycles(_uiHandle) : 0UL;
            long now = Stopwatch.GetTimestamp();
            if (_lastRan != 0)
                lock (_hbLock)
                    if (ProbeBlindMs.Count < 600_000)
                        ProbeBlindMs.Add((float)((now - _lastRan) * 1000.0 / Stopwatch.Frequency));
            _hbPosted = now;
            Volatile.Write(ref _hbState, 1);
            Dispatcher.UIThread.Post(_beat!, DispatcherPriority.Normal);
        }
    }

    // ------------------------------------------------------------------------------------------------ threads: discovery and 20 ms CPU polling

    /// <summary>
    /// Finds new threads and takes the one-per-second wait snapshots. A thread that appears during the recording gets its CPU series from its creation time
    /// (a new thread starts at 0 cycles), so even a short-lived worker is measured from its first instruction.
    /// </summary>
    private void Discover(bool initial, bool sampleWait)
    {
        if (OperatingSystem.IsLinux())
        {
            DiscoverLinux(initial);
            return;
        }
        try
        {
            _proc!.Refresh();
            foreach (ProcessThread t in _proc.Threads)
            {
                int id = t.Id;
                if (!Threads.TryGetValue(id, out ThreadAcc? a))
                {
                    IntPtr h = PerfNative.OpenThread(0x0800, false, (uint)id);
                    if (h == IntPtr.Zero)
                        continue;
                    long now = Stopwatch.GetTimestamp();
                    long nowFt = DateTime.UtcNow.ToFileTimeUtc();
                    if (!PerfNative.GetThreadTimes(h, out long created, out _, out long k, out long u))
                    {
                        PerfNative.CloseHandle(h);
                        continue;
                    }
                    a = new ThreadAcc { Id = id, Handle = h, LastTimes = k + u };
                    ulong cyc = 0;
                    if (!PerfNative.QueryThreadCycleTime(h, out cyc))
                        a.Series.Usable = false;

                    long createdTicks = now - (long)((nowFt - created) * (Stopwatch.Frequency / 10_000_000.0));
                    bool bornDuringRecording = !initial && created > 0 && createdTicks >= StartTicks;
                    if (bornDuringRecording)
                    {
                        a.FirstTimes = 0;
                        if (a.Series.Usable)
                            a.Series.Add(Math.Min(createdTicks, now), 0UL);
                    }
                    else
                        a.FirstTimes = k + u;
                    if (a.Series.Usable)
                        a.Series.Add(now, cyc);
                    Threads[id] = a;
                }

                if (sampleWait)
                {
                    a.Snapshots++;
                    try
                    {
                        if (t.ThreadState == System.Diagnostics.ThreadState.Wait)
                        {
                            a.WaitSnapshots++;
                            string reason = t.WaitReason.ToString();
                            a.WaitReasons[reason] = a.WaitReasons.GetValueOrDefault(reason) + 1;
                        }
                    }
                    catch
                    {
                    }
                }
                if (a.Name.Length == 0 && (sampleWait || initial))
                    a.Name = PerfNative.ThreadName(a.Handle);
            }
        }
        catch
        {
        }
    }

    private void DiscoverLinux(bool initial)
    {
        try
        {
            foreach (string dir in System.IO.Directory.EnumerateDirectories("/proc/self/task"))
            {
                if (!int.TryParse(System.IO.Path.GetFileName(dir), out int id))
                    continue;
                if (!Threads.TryGetValue(id, out ThreadAcc? a))
                {
                    if (!PerfNative.TryReadLinuxThreadStat(id, out long t100ns, out string name))
                        continue;
                    a = new ThreadAcc
                    {
                        Id = id,
                        Name = name,
                        FirstTimes = initial ? t100ns : 0L,
                        LastTimes = t100ns,
                    };
                    a.Series.Usable = false;
                    Threads[id] = a;
                }
            }
        }
        catch
        {
        }
    }

    private void PollThreads()
    {
        if (OperatingSystem.IsLinux())
        {
            foreach (ThreadAcc a in Threads.Values)
            {
                if (a.Ended)
                    continue;
                if (PerfNative.TryReadLinuxThreadStat(a.Id, out long t100ns, out string name))
                {
                    a.LastTimes = t100ns;
                    if (a.Name.Length == 0 && name.Length > 0)
                        a.Name = name;
                }
                else
                {
                    a.Ended = true;
                }
            }
            return;
        }
        foreach (ThreadAcc a in Threads.Values)
        {
            if (a.Ended || a.Handle == IntPtr.Zero)
                continue;
            long t = Stopwatch.GetTimestamp();
            if (!PerfNative.GetThreadTimes(a.Handle, out _, out long exit, out long k, out long u))
                continue;
            a.LastTimes = k + u;
            if (exit != 0)
            {
                // the thread has ended: its last CPU happened before the exit, not before this reading
                long te = t - (long)((DateTime.UtcNow.ToFileTimeUtc() - exit) * (Stopwatch.Frequency / 10_000_000.0));
                if (te < t)
                    t = te;
                a.Ended = true;
            }
            if (a.Series.Usable)
            {
                if (PerfNative.QueryThreadCycleTime(a.Handle, out ulong c))
                    a.Series.Add(t, c);
                else
                    a.Series.Usable = false;
            }
        }
    }

    private void CollectorLoop()
    {
        PerfRecorder.RegisterOwnThread();
        using var timer = new PerfTimer();
        long freq = Stopwatch.Frequency;
        long nextDiscover = StartTicks + freq / 4, nextWait = StartTicks + freq, nextRow = StartTicks + freq;
        while (!_stop)
        {
            timer.Wait(20.0);
            if (_stop)
                break;
            long now = Stopwatch.GetTimestamp();
            PollThreads();
            if (now >= nextDiscover)
            {
                bool wait = now >= nextWait;
                Discover(initial: false, sampleWait: wait);
                nextDiscover = now + freq / 4;
                if (wait)
                    nextWait = now + freq;
            }
            if (now >= nextRow)
            {
                MakeRow(now);
                nextRow += freq;
                if (nextRow <= now)
                    nextRow = now + freq; // the machine was away (sleep, a long stall): do not catch up with a burst of rows
            }
            if (MsSinceStart(now) > PerfRecorder.AutoStopSeconds * 1000.0)
            {
                AutoStop?.Invoke();
                break;
            }
        }
    }

    private void MakeRow(long now)
    {
        double secs = (now - _prevRowTicks) / (double)Stopwatch.Frequency;
        _prevRowTicks = now;
        double cpuMs = ProcCpuMs();
        TimeSpan pause = GC.GetTotalPauseDuration();
        long alloc = GC.GetTotalAllocatedBytes(false), lk = Monitor.LockContentionCount;
        int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
        var row = new SecondRow
        {
            Second = Rows.Count + 1,
            CoresBusy = (cpuMs - _prevCpuMs) / 1000.0 / Math.Max(secs, 0.001),
            GcPauseMs = (pause - _prevPause).TotalMilliseconds,
            AllocMb = (alloc - _prevAlloc) / 1048576.0,
            Gen0 = g0 - _pg0,
            Gen1 = g1 - _pg1,
            Gen2 = g2 - _pg2,
            LockContentions = lk - _prevLock,
            PoolQueue = (int)ThreadPool.PendingWorkItemCount,
        };
        _prevCpuMs = cpuMs; _prevPause = pause; _prevAlloc = alloc; _prevLock = lk;
        _pg0 = g0; _pg1 = g1; _pg2 = g2;

        lock (_hbLock)
        {
            double inFlight = Volatile.Read(ref _hbState) == 1 ? (now - _hbPosted) * 1000.0 / Stopwatch.Frequency : 0.0; // a stall that is still going on counts now
            row.UiMaxLatencyMs = Math.Max(_secondMaxLatency, inFlight);
            row.UiHitches = _secondHitches;
            _secondMaxLatency = 0;
            _secondHitches = 0;
        }
        foreach (var kv in Frames)
        {
            int n;
            lock (kv.Value.Lock)
                n = kv.Value.T.Count;
            int d = n - _prevFrames.GetValueOrDefault(kv.Key);
            _prevFrames[kv.Key] = n;
            if (d > 0)
                row.Frames[kv.Key] = d;
        }
        try { _meters?.RecordObservableInstruments(); } catch { }
        Rows.Add(row);
    }

    // ------------------------------------------------------------------------------------------------ end of the recording

    /// <summary>
    /// Fixes the numbers that need the whole recording: the cycles-to-milliseconds factor, every thread's CPU time, the CPU time of every stall, who is the recorder's own.
    /// </summary>
    private void FinishThreads()
    {
        foreach (ThreadAcc a in Threads.Values)
        {
            if (a.Name.Length == 0)
                a.Name = PerfNative.ThreadNameFor(a.Id, a.Handle);
            a.Own = PerfRecorder.IsOwnThread(a.Id) || a.Name.StartsWith("PerfRecorder", StringComparison.Ordinal);
        }

        // One factor for the whole process: the sum of the OS's thread times (tick based, but unbiased over many threads and seconds) over the sum of the cycles.
        double sumMs = 0.0, sumCycles = 0.0;
        foreach (ThreadAcc a in Threads.Values)
        {
            double cyc = a.Series.Usable ? a.Series.TotalCycles : 0.0;
            if (cyc > 0.0)
            {
                sumMs += (a.LastTimes - a.FirstTimes) / 10000.0;
                sumCycles += cyc;
            }
        }
        double scale = sumCycles > 0.0 && sumMs >= 50.0 ? sumMs / sumCycles : 0.0; // under 50 ms of CPU in total there is nothing worth attributing
        foreach (ThreadAcc a in Threads.Values)
        {
            a.Series.MsPerCycle = scale;
            a.CpuMs = a.Series.Usable && scale > 0.0 ? a.Series.TotalCycles * scale : (a.LastTimes - a.FirstTimes) / 10000.0;
        }
        for (int i = 0; i < Hitches.Count; i++)
        {
            double cpu = scale > 0.0 ? _hitchCycles[i] * scale : _hitchTimes[i] / 10000.0;
            Hitches[i] = Hitches[i] with { UiCpuMs = Math.Min(cpu, Hitches[i].LatencyMs) };
        }

        foreach (ThreadAcc a in Threads.Values)
            if (a.Handle != IntPtr.Zero)
            {
                PerfNative.CloseHandle(a.Handle);
                a.Handle = IntPtr.Zero;
            }
        try { _proc?.Dispose(); } catch { }
    }
}
