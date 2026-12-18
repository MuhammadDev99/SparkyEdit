namespace SparkyEdit.TimelinePanel.Helpers;


using Avalonia.Threading;
using System;

/// <summary>
/// A true debouncer: delays execution until calls stop for the specified duration.
/// </summary>
public sealed class Debouncer
{
    private readonly DispatcherTimer _timer;
    private readonly Action _action;
    private bool _hasPending;

    /// <summary>
    /// Change this single number to adjust the speed in milliseconds.
    /// </summary>
    public double Milliseconds
    {
        get => _timer.Interval.TotalMilliseconds;
        set => _timer.Interval = TimeSpan.FromMilliseconds(Math.Max(1, value));
    }

    public Debouncer(Action action, double milliseconds = 60, DispatcherPriority? priority = null)
    {
        _action = action ?? throw new ArgumentNullException(nameof(action));

        _timer = new DispatcherTimer(priority ?? DispatcherPriority.Input)
        {
            Interval = TimeSpan.FromMilliseconds(milliseconds)
        };
        _timer.Tick += OnTick;
    }

    /// <summary>
    /// Resets the timer. Will NOT execute until calls pause for the duration.
    /// </summary>
    public void Trigger()
    {
        _hasPending = true;
        _timer.Stop();
        _timer.Start();
    }

    /// <summary>
    /// Forces immediate execution of any pending call (e.g. on mouse button release).
    /// </summary>
    public void Flush()
    {
        if (!_hasPending) return;

        _timer.Stop();
        _hasPending = false;
        _action();
    }

    /// <summary>
    /// Cancels any queued execution.
    /// </summary>
    public void Cancel()
    {
        _timer.Stop();
        _hasPending = false;
    }

    private void OnTick(object? sender, EventArgs e)
    {
        _timer.Stop();
        _hasPending = false;
        _action();
    }
}