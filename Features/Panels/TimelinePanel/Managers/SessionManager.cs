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

        Started?.Invoke(session);
        Changed?.Invoke(session);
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
        Updated?.Invoke(session);
        Changed?.Invoke(session);
    }

    public void NotifyUpdate()
    {
        if (Current == null) return;
        Updated?.Invoke(Current);
        Changed?.Invoke(Current);
    }

    public void End()
    {
        if (Current == null) return;

        var endingSession = Current;
        Current = null;
        StartedAt = null;

        Ended?.Invoke(endingSession);
        Changed?.Invoke(null);
    }

    public void Cancel()
    {
        if (Current == null) return;

        var cancellingSession = Current;
        Current = null;
        StartedAt = null;

        Cancelled?.Invoke(cancellingSession);
        Changed?.Invoke(null);
    }

}