namespace SparkyEdit;

using System;
using System.Diagnostics;
using System.Threading;

/// <summary>
/// Playback hitch diagnostics: every line goes to <see cref="SparkyLogger"/> in the group "Hitch" and starts with the playback clock (seconds) and the thread,
/// so a stall can be matched with the timeline. Only slow things are logged (see the thresholds at the call sites), at most <see cref="MaxPerSecond"/> lines a second.
/// Set <see cref="Enabled"/> to false (or env SPARKY_HITCHLOG=0) to silence it.
/// </summary>
public static class HitchLog
{
    public const string Group = "Hitch";
    private const int MaxPerSecond = 40;

    public static bool Enabled { get; set; } = Environment.GetEnvironmentVariable("SPARKY_HITCHLOG") != "0";

    /// <summary>Playback clock in seconds, kept up to date by the PlaybackEngine (NaN when not playing).</summary>
    public static double ClockSeconds = double.NaN;

    private static long s_second;
    private static int s_count;
    private static int s_suppressed;

    public static void Write(string what, string detail)
    {
        if (!Enabled)
            return;

        long second = Stopwatch.GetTimestamp() / Stopwatch.Frequency;
        if (Interlocked.Exchange(ref s_second, second) != second)
        {
            int dropped = Interlocked.Exchange(ref s_suppressed, 0);
            Interlocked.Exchange(ref s_count, 0);
            if (dropped > 0)
                SparkyLogger.Log($"({dropped} more hitch lines suppressed in the last second)", "Hitch", Group);
        }
        if (Interlocked.Increment(ref s_count) > MaxPerSecond)
        {
            Interlocked.Increment(ref s_suppressed);
            return;
        }

        string clock = double.IsNaN(ClockSeconds) ? "-" : ClockSeconds.ToString("F2") + "s";
        SparkyLogger.Log($"t={clock} T{Environment.CurrentManagedThreadId} | {detail}", what, Group);
    }

    public static double Ms(long fromTimestamp) => Stopwatch.GetElapsedTime(fromTimestamp).TotalMilliseconds;
}
