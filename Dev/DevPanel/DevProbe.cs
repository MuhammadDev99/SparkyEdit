namespace SparkyEdit.Dev;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

/// <summary>What one probe measured: how often a piece of code ran and how long each run took.</summary>
/// <summary>How much of one CPU core a thread used during the measure phase (100 % = one core fully busy).</summary>
internal sealed record DevThreadCpu(string Name, int Tid, double CpuPercent);

internal sealed record DevProbeStat(string Name, int Calls, double CallsPerSecond, double AvgMs, double P95Ms, double MaxMs, int Over8Ms, int Over16Ms, double TotalMs);

/// <summary>
/// Timing probes for the dev harness: a few lines in the code under test (<c>long t = DevProbe.Begin(); ...; DevProbe.End("viewer.resize", t);</c>) that
/// count how often it runs and how long it takes, while the benchmark's measure phase is on. Off (one volatile read) the rest of the time and in the shipped
/// binary. Thread safe; the probe may be called from any thread.
/// </summary>
internal static class DevProbe
{
    private sealed class Series
    {
        public readonly List<double> Ms = new();
    }

    private static readonly ConcurrentDictionary<string, Series> s_series = new();
    private static volatile bool s_active;
    private static long s_startTicks;

    public static bool Active => s_active;

    /// <summary>Clears everything and starts counting.</summary>
    public static void Start()
    {
        s_series.Clear();
        s_startTicks = Stopwatch.GetTimestamp();
        s_active = DevPanel.IsEnabled;
    }

    /// <summary>Stops counting and returns what was measured since <see cref="Start"/>, slowest total first.</summary>
    public static List<DevProbeStat> Stop()
    {
        s_active = false;
        double seconds = Math.Max(0.001, (Stopwatch.GetTimestamp() - s_startTicks) / (double)Stopwatch.Frequency);
        var result = new List<DevProbeStat>();
        foreach (KeyValuePair<string, Series> pair in s_series)
        {
            double[] ms;
            lock (pair.Value)
                ms = pair.Value.Ms.OrderBy(v => v).ToArray();
            if (ms.Length == 0)
                continue;
            result.Add(new DevProbeStat(
                pair.Key,
                ms.Length,
                ms.Length / seconds,
                ms.Average(),
                ms[Math.Min(ms.Length - 1, (int)(ms.Length * 0.95))],
                ms[^1],
                ms.Count(v => v > 8.0),
                ms.Count(v => v > 16.7),
                ms.Sum()));
        }
        return result.OrderByDescending(s => s.TotalMs).ToList();
    }

    /// <summary>Returns a timestamp, or 0 when the probes are off (then <see cref="End"/> does nothing).</summary>
    public static long Begin() => s_active ? Stopwatch.GetTimestamp() : 0;

    public static void End(string name, long begin)
    {
        if (begin == 0 || !s_active)
            return;
        double ms = (Stopwatch.GetTimestamp() - begin) * 1000.0 / Stopwatch.Frequency;
        Series series = s_series.GetOrAdd(name, _ => new Series());
        lock (series)
            series.Ms.Add(ms);
    }

    private static Dictionary<int, (string Name, long Ticks)> ReadThreads()
    {
        var map = new Dictionary<int, (string, long)>();
        if (!OperatingSystem.IsLinux())
            return map;
        try
        {
            foreach (string dir in System.IO.Directory.GetDirectories("/proc/self/task"))
            {
                try
                {
                    string stat = System.IO.File.ReadAllText(System.IO.Path.Combine(dir, "stat"));
                    int open = stat.IndexOf('('), close = stat.LastIndexOf(')');
                    string name = stat.Substring(open + 1, close - open - 1);
                    string[] f = stat.Substring(close + 2).Split(' ');
                    long ticks = long.Parse(f[11]) + long.Parse(f[12]); // utime + stime (fields 14, 15)
                    map[int.Parse(System.IO.Path.GetFileName(dir))] = (name, ticks);
                }
                catch { }
            }
        }
        catch { }
        return map;
    }

    private static Dictionary<int, (string Name, long Ticks)>? s_threadsAtStart;

    /// <summary>Remembers the CPU time of every thread now; <see cref="ThreadCpuSinceMark"/> reports what each used since.</summary>
    public static void MarkThreads() => s_threadsAtStart = ReadThreads();

    public static List<DevThreadCpu> ThreadCpuSinceMark(double seconds)
    {
        var result = new List<DevThreadCpu>();
        var start = s_threadsAtStart;
        if (start == null || seconds <= 0)
            return result;
        double hz = 100.0; // USER_HZ
        foreach (var pair in ReadThreads())
        {
            long before = start.TryGetValue(pair.Key, out var b) ? b.Ticks : 0;
            double pct = 100.0 * (pair.Value.Ticks - before) / hz / seconds;
            if (pct >= 1.0)
                result.Add(new DevThreadCpu(pair.Value.Name, pair.Key, pct));
        }
        return result.OrderByDescending(t => t.CpuPercent).Take(10).ToList();
    }
}
