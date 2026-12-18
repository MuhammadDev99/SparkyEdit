using Avalonia.Threading;
using System;
using System.Collections.Generic;

namespace SparkyEdit.Features;

public class NotificationPortal : INotificationOperations, ISingleton<NotificationPortal>
{
    public static NotificationPortal Instance { get; } = new();

    private readonly List<Notification> _active = [];
    private readonly Dictionary<Notification, DispatcherTimer> _timers = [];

    public IReadOnlyList<Notification> Active => _active;

    public event Action<Notification>? Opened;
    public event Action<Notification>? Closed;
    public event Action? Cleared;

    private NotificationPortal() { }

    public void Show(Notification notification)
    {
        _active.Add(notification);
        Opened?.Invoke(notification);
        StartAutoDismiss(notification);
    }

    public void Show(IReadOnlyList<Notification> notifications)
    {
        foreach (var n in notifications)
            Show(n);
    }

    public void Close(Notification notification)
    {
        if (!_active.Remove(notification))
            return;

        StopTimer(notification);
        Closed?.Invoke(notification);
    }

    public void Clear()
    {
        foreach (var timer in _timers.Values)
            timer.Stop();

        _timers.Clear();
        _active.Clear();
        Cleared?.Invoke();
    }

    private void StartAutoDismiss(Notification notification)
    {
        if (notification.DurationMs <= 0)
            return;

        var timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(notification.DurationMs)
        };

        timer.Tick += (_, _) =>
        {
            timer.Stop();
            Close(notification);
        };

        _timers[notification] = timer;
        timer.Start();
    }

    private void StopTimer(Notification notification)
    {
        if (_timers.Remove(notification, out var timer))
            timer.Stop();
    }

    /// <summary>
    /// Called by NotificationInput when the user hovers a toast.
    /// Pauses the auto-dismiss countdown.
    /// </summary>
    internal void PauseDismiss(Notification notification)
    {
        if (_timers.TryGetValue(notification, out var timer))
            timer.Stop();
    }

    /// <summary>
    /// Called by NotificationInput when the user stops hovering a toast.
    /// Resumes the auto-dismiss countdown.
    /// </summary>
    internal void ResumeDismiss(Notification notification)
    {
        if (_timers.TryGetValue(notification, out var timer))
            timer.Start();
    }
}