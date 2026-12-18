namespace SparkyEdit.TimelinePanel.Features;

using Avalonia.Threading;
using System;
using System.Diagnostics;

/// <summary>
/// Playhead feedback. <see cref="Buzz"/> is the "you can't do that" signal: the needle and its cap
/// shake sideways and turn red for a moment. Use it for illegal operations instead of an error message.
/// </summary>
public static class Playhead
{
    private const double DurationMs = 260.0;
    private const float AmplitudePx = 4.0f; // logical pixels, at the start of the shake
    private const double Cycles = 4.0; // full left-right swings over the duration
    private const float RedFadeFraction = 0.4f; // the final 40% of the shake fades red back to normal

    private static DispatcherTimer? _timer;
    private static long _startTimestamp;

    /// <summary>
    /// Shakes the playhead needle (a decaying horizontal oscillation, ~0.25 s) and tints it red. Purely visual: the real
    /// playhead position is never changed. Calling it again while it runs restarts the shake. Safe to
    /// call from any thread.
    /// </summary>
    public static void Buzz()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(Buzz);
            return;
        }

        if (TimelineContext.Instance.ActiveState == null)
            return;

        _startTimestamp = Stopwatch.GetTimestamp();

        if (_timer == null)
        {
            _timer = new DispatcherTimer(DispatcherPriority.Render)
            {
                Interval = TimeSpan.FromMilliseconds(16),
            };
            _timer.Tick += (_, _) => Step();
        }

        if (!_timer.IsEnabled)
            _timer.Start();

        Step();
    }

    private static void Step()
    {
        var state = TimelineContext.Instance.ActiveState;
        double t = Stopwatch.GetElapsedTime(_startTimestamp).TotalMilliseconds / DurationMs;

        if (state == null || t >= 1.0)
        {
            _timer?.Stop();
            if (state != null)
            {
                state.PlayheadOffsetPx = 0.0f;
                state.PlayheadAlert = 0.0f;
            }
            TimelineContext.Instance.ActiveCanvas?.Invalidate();
            return;
        }

        float decay = (float)(1.0 - t);
        state.PlayheadOffsetPx = AmplitudePx * decay * MathF.Sin((float)(2.0 * Math.PI * Cycles * t));

        // Fully red for most of the shake, then fades back to the normal colour over the last stretch
        state.PlayheadAlert = MathF.Min(1.0f, decay / RedFadeFraction);
        TimelineContext.Instance.ActiveCanvas?.Invalidate();
    }
}
