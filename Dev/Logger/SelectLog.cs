namespace SparkyEdit;

using Avalonia.Threading;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

/// <summary>
/// Clip highlighting / selection diagnostics. Every line goes to <see cref="SparkyLogger"/> in the group "Select".
///
/// What is measured (only while "active": a marquee drag, and 2 s after any selection change or release, so it costs nothing the rest of the time):
///   - Scopes: the marquee update (and its parts), the release commit, <c>Clips.Select</c> and the panels' refreshes that selection triggers.
///   - Event handlers: for every event wired through <see cref="Invoke{T}"/> (session updates, timeline state changes) each subscriber is timed on its own,
///     so a slow panel shows up by name.
///   - A UI-thread probe: while active, a timer asks the UI thread to answer every few ms. A late answer is logged as "UI stall" together with the scope
///     the UI thread was inside when the stall was noticed (empty = not in an instrumented scope: queued work, layout or rendering).
///   - A summary when the drag ends ("drag") and 1.5 s after the release ("after release"): per scope count / total / average / worst, biggest first.
///
/// Only slow things are written line by line (see <see cref="ThresholdMs"/>). Set <see cref="Enabled"/> to false (or env SPARKY_SELECTLOG=0) to silence it.
/// </summary>
public static class SelectLog
{
    public const string Group = "Select";

    /// <summary>A scope / handler at least this slow (ms) gets its own line.</summary>
    public static double ThresholdMs { get; set; } = 1.0;

    /// <summary>A UI thread that does not answer for this long (ms) is logged as a stall.</summary>
    public static double StallMs { get; set; } = 20.0;

    public static bool Enabled { get; set; } = Environment.GetEnvironmentVariable("SPARKY_SELECTLOG") != "0";

    private const int MaxPerSecond = 120;
    private const long ActiveWindowMs = 2000;
    private const int ProbeIntervalMs = 8;

    private static volatile bool s_inGesture;
    private static long s_activeUntil;
    private static string s_gestureName = string.Empty;
    private static long s_gestureStart;

    // line rate limit
    private static long s_second;
    private static int s_count;
    private static int s_suppressed;

    // per-scope statistics (UI thread only, except the summary which reads under the lock)
    private static readonly object StatsLock = new();
    private static readonly Dictionary<string, Stat> Stats = new();

    private sealed class Stat
    {
        public int Count;
        public double Sum;
        public double Max;
    }

    // what the UI thread is inside right now (written by the UI thread, sampled by the probe: a diagnostic, races are fine)
    private static readonly string[] UiStack = new string[48];
    private static volatile int s_depth;

    /// <summary>True while selection is being measured.</summary>
    public static bool Active => Enabled && (s_inGesture || Environment.TickCount64 < Volatile.Read(ref s_activeUntil));

    /// <summary>A selection is changing (or about to): measure for the next 2 s.</summary>
    public static void Touch()
    {
        if (!Enabled)
            return;
        Volatile.Write(ref s_activeUntil, Environment.TickCount64 + ActiveWindowMs);
        EnsureProbe();
    }

    // ------------------------------------------------------------------ gesture

    public static void GestureBegin(string name)
    {
        if (!Enabled)
            return;
        lock (StatsLock)
            Stats.Clear();
        s_gestureName = name;
        s_gestureStart = Stopwatch.GetTimestamp();
        s_inGesture = true;
        Touch();
        Write(name, "started (log lines follow only for things slower than " + ThresholdMs.ToString("0.#") + " ms)");
    }

    public static void GestureEnd(string note = "released")
    {
        if (!s_inGesture)
            return;
        s_inGesture = false;
        Touch();

        double total = Ms(s_gestureStart);
        Write(s_gestureName, $"{note} after {total:F0} ms");
        DumpSummary("drag");

        // The work the release sets off (state changes, panel refreshes) runs after this method returns: report it a moment later
        Timer? timer = null;
        timer = new Timer(_ =>
        {
            timer?.Dispose();
            if (Enabled)
                DumpSummary("after release");
        }, null, 1500, Timeout.Infinite);
    }

    private static void DumpSummary(string phase)
    {
        List<KeyValuePair<string, Stat>> rows;
        lock (StatsLock)
        {
            rows = [.. Stats.OrderByDescending(p => p.Value.Sum).Take(12)];
            if (phase == "drag")
                Stats.Clear();
        }
        if (rows.Count == 0)
        {
            Write("Summary " + phase, "nothing measured");
            return;
        }

        foreach (KeyValuePair<string, Stat> row in rows)
        {
            Stat s = row.Value;
            Write("Summary " + phase, $"{row.Key}: {s.Count}x, total {s.Sum:F1} ms, avg {s.Sum / Math.Max(1, s.Count):F2} ms, worst {s.Max:F1} ms", force: true);
        }
        if (phase != "drag")
        {
            lock (StatsLock)
                Stats.Clear();
        }
    }

    // ------------------------------------------------------------------ scopes

    /// <summary>Times the block until Dispose. Free when not active.</summary>
    public static Scope Begin(string name) => Active ? new Scope(name) : default;

    /// <summary>Same as <see cref="Begin"/>; reads naturally in a using statement.</summary>
    public static Scope Time(string name) => Begin(name);

    public readonly struct Scope : IDisposable
    {
        private readonly string? _name;
        private readonly long _start;
        private readonly int _depth;
        private readonly bool _onUi;

        internal Scope(string name)
        {
            _name = name;
            _start = Stopwatch.GetTimestamp();
            _onUi = Dispatcher.UIThread.CheckAccess();
            _depth = s_depth;
            if (_onUi && _depth < UiStack.Length)
            {
                UiStack[_depth] = name;
                s_depth = _depth + 1;
            }
        }

        public void Dispose()
        {
            if (_name == null)
                return;

            double ms = Ms(_start);
            if (_onUi && _depth < UiStack.Length)
                s_depth = _depth;

            Record(_name, ms);
            if (ms >= ThresholdMs)
                Write(new string(' ', Math.Min(_depth, 6) * 2) + _name, $"{ms:F1} ms");
        }
    }

    /// <summary>Writes a line built only when active (use for counts and other details).</summary>
    public static void Note(Func<string> text)
    {
        if (Active)
            Write("Note", text());
    }

    // ------------------------------------------------------------------ events

    /// <summary>
    /// Raises the event; while active each subscriber is timed on its own and named (type + method) when slow.
    /// Behaves exactly like <c>ev?.Invoke(arg)</c> otherwise.
    /// </summary>
    public static void Invoke<T>(string eventName, Action<T>? ev, T arg)
    {
        if (ev == null)
            return;
        if (!Active)
        {
            ev(arg);
            return;
        }

        // Runs for every UI event while a drag is measured (hundreds a second): no array of delegates and no new name string per call
        using Scope all = new(eventName);
        foreach (Action<T> d in Delegate.EnumerateInvocationList(ev))
        {
            using Scope one = new(HandlerName(eventName, d.Method));
            d(arg);
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Event, System.Reflection.MethodInfo Method), string> HandlerNames = new();

    private static string HandlerName(string eventName, System.Reflection.MethodInfo method)
        => HandlerNames.GetOrAdd((eventName, method), static k => $"{k.Event} -> {k.Method.DeclaringType?.Name}.{k.Method.Name}");

    // ------------------------------------------------------------------ internals

    private static void Record(string name, double ms)
    {
        lock (StatsLock)
        {
            if (!Stats.TryGetValue(name, out Stat? s))
                Stats[name] = s = new Stat();
            s.Count++;
            s.Sum += ms;
            if (ms > s.Max)
                s.Max = ms;
        }
    }

    private static double Ms(long from) => Stopwatch.GetElapsedTime(from).TotalMilliseconds;

    private static void Write(string what, string detail, bool force = false)
    {
        if (!Enabled)
            return;

        if (!force)
        {
            long second = Stopwatch.GetTimestamp() / Stopwatch.Frequency;
            if (Interlocked.Exchange(ref s_second, second) != second)
            {
                int dropped = Interlocked.Exchange(ref s_suppressed, 0);
                Interlocked.Exchange(ref s_count, 0);
                if (dropped > 0)
                    SparkyLogger.Log($"({dropped} more select lines suppressed in the last second)", "Select", Group);
            }
            if (Interlocked.Increment(ref s_count) > MaxPerSecond)
            {
                Interlocked.Increment(ref s_suppressed);
                return;
            }
        }

        SparkyLogger.Log($"T{Environment.CurrentManagedThreadId} | {detail}", what, Group);
    }

    // ------------------------------------------------------------------ UI-thread probe

    private static Timer? s_probe;
    private static int s_pending;
    private static long s_postedAt;
    private static string s_sampled = string.Empty;
    private static int s_probeLock;

    private static void EnsureProbe()
    {
        if (s_probe != null)
            return;
        if (Interlocked.Exchange(ref s_probeLock, 1) == 1)
            return;
        s_probe = new Timer(ProbeTick, null, ProbeIntervalMs, ProbeIntervalMs);
        Interlocked.Exchange(ref s_probeLock, 0);
    }

    private static string CurrentPath()
    {
        int depth = Math.Min(s_depth, UiStack.Length);
        return depth <= 0 ? string.Empty : string.Join(" > ", UiStack.Take(depth).Where(s => s != null));
    }

    private static void ProbeTick(object? _)
    {
        if (!Active)
        {
            Timer? p = Interlocked.Exchange(ref s_probe, null);
            p?.Dispose();
            return;
        }

        if (Volatile.Read(ref s_pending) == 1)
        {
            // The UI thread has not answered yet: note what it is inside (once per stall)
            if (s_sampled.Length == 0 && Ms(Volatile.Read(ref s_postedAt)) > StallMs / 2)
                s_sampled = CurrentPath();
            return;
        }

        Volatile.Write(ref s_postedAt, Stopwatch.GetTimestamp());
        s_sampled = string.Empty;
        Volatile.Write(ref s_pending, 1);
        Dispatcher.UIThread.Post(s_probeAnswer ??= ProbeAnswer, DispatcherPriority.Normal); // one cached delegate: the probe runs every 8 ms
    }

    private static Action? s_probeAnswer;

    private static void ProbeAnswer()
    {
        double ms = Ms(Volatile.Read(ref s_postedAt));
        Volatile.Write(ref s_pending, 0);
        if (ms >= StallMs)
        {
            string where = s_sampled.Length > 0 ? s_sampled : "(not inside an instrumented scope: queued work, layout or rendering)";
            Write("UI stall", $"UI thread did not answer for {ms:F0} ms; it was in: {where}");
        }
    }
}
