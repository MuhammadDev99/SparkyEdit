namespace SparkyEdit.TimelinePanel;

using System;

public sealed class SessionManager
{
    public static SessionManager Instance { get; } = new();

    public ISession? Current { get; private set; }
    public bool IsActive => Current != null;
    public DateTime? StartedAt { get; private set; }

    public event Action<ISession>? Started;
    public event Action<ISession>? Updated;
    public event Action<ISession>? Ended;
    public event Action<ISession>? Cancelled;
    public event Action<ISession?>? Changed;

    private SessionManager() { }

    public void Initialize() { }

    public void Start(ISession session)
    {
        ArgumentNullException.ThrowIfNull(session);

        if (IsActive && Current != null)
        {
            Cancel();
        }

        Current = session;
        StartedAt = DateTime.UtcNow;

        SelectLog.Invoke("Session.Started", Started, session);
        SelectLog.Invoke("Session.Changed", Changed, (ISession?)session);
    }

    /// <summary>Replaces the active session with a newer snapshot (sessions are immutable records) without cancelling it.</summary>
    public void Update(ISession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (Current == null)
        {
            Start(session);
            return;
        }

        Current = session;
        SelectLog.Invoke("Session.Updated", Updated, session);
        SelectLog.Invoke("Session.Changed", Changed, (ISession?)session);
    }

    public void NotifyUpdate()
    {
        if (Current == null) return;
        SelectLog.Invoke("Session.Updated", Updated, Current);
        SelectLog.Invoke("Session.Changed", Changed, (ISession?)Current);
    }

    public void End()
    {
        if (Current == null) return;

        var endingSession = Current;
        Current = null;
        StartedAt = null;

        SelectLog.Invoke("Session.Ended", Ended, endingSession);
        SelectLog.Invoke("Session.Changed", Changed, (ISession?)null);
    }

    public void Cancel()
    {
        if (Current == null) return;

        var cancellingSession = Current;
        Current = null;
        StartedAt = null;

        SelectLog.Invoke("Session.Cancelled", Cancelled, cancellingSession);
        SelectLog.Invoke("Session.Changed", Changed, (ISession?)null);
    }

}