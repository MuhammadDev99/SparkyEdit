namespace SparkyEdit;

using System;
using System.Diagnostics;
using System.Threading;

/// <summary>
/// Drag hitch diagnostics, group "Hitch" (and "Select" for the per-scope numbers). Active from the press of a viewer drag (move / scale / rotate / pin) to its release.
///
/// While a drag runs it writes, once a second, one "Drag pulse" line:
///   * ticks   : how often the viewer tick ran on the UI thread, its average and worst time (a worst of 100+ ms with a small average = one stall, not a steady cost)
///   * GC      : collections of gen 0 / 1 / 2 in that second, the time the process spent paused for GC, MB allocated per second, heap size (a gen 2 or a big pause = the hitch is the GC)
///   * memory  : working set and managed heap, the thread pool's busy threads and queued items, the number of entries in the SparkyLogger store
///   * since the last pulse: the longest time between two ticks (a gap = the UI thread was busy somewhere else: layout, another panel, a timer)
/// and, through <see cref="SelectLog"/> (gesture "Viewer drag"): every UI event handler of the session update by name with its time, every phase of the tick (resolve, scene build, gizmo, signature,
/// overlay redraw) and a "UI stall" line naming the scope the UI thread was in when it did not answer for 20 ms. A summary per scope is written when the drag ends.
/// Switch off with env SPARKY_HITCHLOG=0 (the pulse) or SPARKY_SELECTLOG=0 (the scopes).
/// </summary>
public static class DragDiag
{
    private static Timer? s_timer;
    private static volatile bool s_active;
    private static readonly object Gate = new();

    // per pulse (written by the UI thread, read by the timer: a diagnostic, small races are fine)
    private static long s_ticks, s_tickTicksSum, s_tickMax, s_lastTickStart, s_gapMax;

    // previous pulse
    private static int s_g0, s_g1, s_g2;
    private static long s_alloc;
    private static TimeSpan s_pause;
    private static long s_pulseAt;
    private static string s_what = "";

    public static bool Active => s_active;

    public static void Begin(string what)
    {
        if (!HitchLog.Enabled)
            return;
        lock (Gate)
        {
            s_what = what;
            s_ticks = s_tickTicksSum = s_tickMax = s_gapMax = 0;
            s_lastTickStart = 0;
            s_g0 = GC.CollectionCount(0);
            s_g1 = GC.CollectionCount(1);
            s_g2 = GC.CollectionCount(2);
            s_alloc = GC.GetTotalAllocatedBytes(false);
            s_pause = GC.GetTotalPauseDuration();
            s_pulseAt = Stopwatch.GetTimestamp();
            s_active = true;
            s_timer ??= new Timer(Pulse, null, 1000, 1000);
        }
        SelectLog.GestureBegin("Viewer drag");
        SparkyLogger.Log($"drag started: {what}. Lines follow once a second (\"Drag pulse\"); the Select group names slow UI handlers and UI stalls.", "Drag", HitchLog.Group);
    }

    public static void End()
    {
        if (!s_active)
            return;
        Pulse(null); // the last partial second
        s_active = false;
        SelectLog.GestureEnd("drag released");
        SparkyLogger.Log("drag ended", "Drag", HitchLog.Group);
    }

    /// <summary>Called by the viewer tick (UI thread) with its start and end time (Stopwatch ticks).</summary>
    public static void TickDone(long start, long end)
    {
        if (!s_active)
            return;
        long dur = end - start;
        s_ticks++;
        s_tickTicksSum += dur;
        if (dur > s_tickMax)
            s_tickMax = dur;
        if (s_lastTickStart != 0)
        {
            long gap = start - s_lastTickStart;
            if (gap > s_gapMax)
                s_gapMax = gap;
        }
        s_lastTickStart = start;
    }

    private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    private static void Pulse(object? state)
    {
        if (!s_active)
            return;
        try
        {
            long now = Stopwatch.GetTimestamp();
            double secs = Math.Max(0.001, (now - s_pulseAt) / (double)Stopwatch.Frequency);
            s_pulseAt = now;

            int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
            long alloc = GC.GetTotalAllocatedBytes(false);
            TimeSpan pause = GC.GetTotalPauseDuration();
            long ticks = s_ticks, sum = s_tickTicksSum, max = s_tickMax, gap = s_gapMax;
            s_ticks = s_tickTicksSum = s_tickMax = s_gapMax = 0;

            GCMemoryInfo info = GC.GetGCMemoryInfo();
            ThreadPool.GetAvailableThreads(out int availWorkers, out int availIo);
            ThreadPool.GetMaxThreads(out int maxWorkers, out int maxIo);

            string line =
                $"ticks {ticks / secs:F0}/s avg {(ticks > 0 ? Ms(sum) / ticks : 0):F2} ms worst {Ms(max):F1} ms, longest gap between ticks {Ms(gap):F1} ms"
                + $" | GC gen0 +{g0 - s_g0}, gen1 +{g1 - s_g1}, gen2 +{g2 - s_g2}, paused {(pause - s_pause).TotalMilliseconds:F1} ms, allocated {(alloc - s_alloc) / 1048576.0 / secs:F1} MB/s, heap {GC.GetTotalMemory(false) / 1048576.0:F0} MB"
                + $" (last GC: gen {info.Generation}, pause {(info.PauseDurations.Length > 0 ? info.PauseDurations[0].TotalMilliseconds : 0):F1} ms, fragmented {info.FragmentedBytes / 1048576.0:F0} MB)"
                + $" | working set {Environment.WorkingSet / 1048576.0:F0} MB | thread pool busy {maxWorkers - availWorkers}, queued {ThreadPool.PendingWorkItemCount}, threads {ThreadPool.ThreadCount}"
                + $" | logger entries {LogStore.Instance.Count}";
            s_g0 = g0; s_g1 = g1; s_g2 = g2; s_alloc = alloc; s_pause = pause;

            SparkyLogger.Log(line, "Drag pulse", HitchLog.Group);
        }
        catch
        {
            // a diagnostic must never break the app
        }
    }
}
