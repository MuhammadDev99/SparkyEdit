namespace SparkyEdit.Dev.Perf;

using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>What one key (a frame, a stack) got: samples that had it, and how many of them could have been / must have been on a core.</summary>
internal readonly record struct Rank(int Key, double Wall, double Lo, double Hi)
{
    /// <summary>Best single estimate of the on-CPU samples: the middle of the range.</summary>
    public double Mid => (Lo + Hi) / 2.0;
}

/// <summary>
/// WHY THIS EXISTS. The runtime's sampling profiler takes a stack of every managed thread at a fixed rate, running or not. A thread that sits in a message pump or in a
/// native wait that the runtime cannot recognise as a wait is sampled as "managed code running": in a real recording the UI thread showed 97% "cpu" samples while the OS said
/// it used 19% of a core. Reporting those stacks as the CPU cost would name an idle loop as the bottleneck.
///
/// WHAT IT DOES. The OS tells exactly how much CPU a thread used in each short window (the recorder polls busy threads every ~20 ms, the UI thread too). For one window with
/// n samples of which c = busy fraction, a frame that appeared in k of them was on a core in AT MOST min(k, n*c) and AT LEAST max(0, k - n*(1-c)) of them:
/// the other samples can only have been taken while the thread was parked (c = 0 proves "parked", c = 1 proves "running"). Summed over all windows this gives a range per frame,
/// with no guessing: a frame is reported as CPU cost only as far as the OS CPU time backs it.
/// Limits: the windows are ~20 ms wide, the profiler's clock and the recorder's clock agree to about 1-2 ms, and a thread sampled ~500 times per second has ~10 samples per window,
/// so a range is an estimate that is tight when the thread switches between running and parked slower than the window width, and wide where it does not.
/// </summary>
internal static class PerfAttribution
{
    /// <summary>
    /// <paramref name="samples"/> are sorted by window here. <paramref name="busyOf"/> returns the busy fraction (0..1) of a window or NaN when unknown (then the range stays 0..all: no claim).
    /// <paramref name="keysOf"/> writes the keys one sample counts for (one for self frames, many for inclusive).
    /// </summary>
    public static List<Rank> Compute(List<Sample> samples, Func<int, double> busyOf, Action<int, List<int>> keysOf)
    {
        samples.Sort((a, b) => a.Win.CompareTo(b.Win));
        var wall = new Dictionary<int, double>();
        var lo = new Dictionary<int, double>();
        var hi = new Dictionary<int, double>();
        var counts = new Dictionary<int, int>();
        var keys = new List<int>();

        int i = 0;
        while (i < samples.Count)
        {
            int win = samples[i].Win;
            int j = i;
            counts.Clear();
            while (j < samples.Count && samples[j].Win == win)
            {
                keys.Clear();
                keysOf(samples[j].Stack, keys);
                foreach (int k in keys)
                    counts[k] = counts.GetValueOrDefault(k) + 1;
                j++;
            }
            int n = j - i;
            double c = win >= 0 ? busyOf(win) : double.NaN;
            foreach (var kv in counts)
            {
                wall[kv.Key] = wall.GetValueOrDefault(kv.Key) + kv.Value;
                if (double.IsNaN(c))
                    hi[kv.Key] = hi.GetValueOrDefault(kv.Key) + kv.Value;
                else
                {
                    lo[kv.Key] = lo.GetValueOrDefault(kv.Key) + Math.Max(0.0, kv.Value - n * (1.0 - c));
                    hi[kv.Key] = hi.GetValueOrDefault(kv.Key) + Math.Min((double)kv.Value, n * c);
                }
            }
            i = j;
        }

        var result = new List<Rank>(wall.Count);
        foreach (var kv in wall)
            result.Add(new Rank(kv.Key, kv.Value, lo.GetValueOrDefault(kv.Key), hi.GetValueOrDefault(kv.Key)));
        return result;
    }
}

/// <summary>The three views of one thread's samples, computed once.</summary>
internal sealed class ThreadProfile
{
    public int Id;
    public int Samples;
    public List<Rank> Self = new();        // sorted by estimated on-CPU samples, descending
    public List<Rank> Paths = new();
    public List<Rank> Inclusive = new();
    public double OnCpu;                   // sum of the estimates over the self frames = the thread's estimated on-CPU samples

    public static ThreadProfile Build(int id, List<Sample> samples, Func<int, double> busyOf, TraceResult tr)
    {
        var p = new ThreadProfile { Id = id, Samples = samples.Count };
        if (samples.Count == 0)
            return p;

        p.Self = PerfAttribution.Compute(samples, busyOf, (s, keys) => keys.Add(tr.Stacks[s].Self));
        p.Paths = PerfAttribution.Compute(samples, busyOf, (s, keys) => keys.Add(tr.Stacks[s].Path));

        var seen = new HashSet<int>();
        p.Inclusive = PerfAttribution.Compute(samples, busyOf, (s, keys) =>
        {
            seen.Clear();
            foreach (int f in tr.Stacks[s].Frames)
                if (seen.Add(f))
                    keys.Add(f);
        });

        p.Self = p.Self.OrderByDescending(x => x.Mid).ThenByDescending(x => x.Wall).ToList();
        p.Paths = p.Paths.OrderByDescending(x => x.Mid).ThenByDescending(x => x.Wall).ToList();
        p.Inclusive = p.Inclusive.OrderByDescending(x => x.Mid).ThenByDescending(x => x.Wall).ToList();
        p.OnCpu = p.Self.Sum(x => x.Mid);
        return p;
    }
}
