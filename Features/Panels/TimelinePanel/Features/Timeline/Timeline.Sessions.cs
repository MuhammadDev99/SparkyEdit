namespace SparkyEdit.TimelinePanel.Features;

public class TimelineSessions : ITimelineSessions, ISingleton<TimelineSessions>
{
    public static TimelineSessions Instance { get; } = new();

    public bool IsActive => Scrub != null || MarqueeDrag != null;

    public TimelineScrubSession? Scrub => SessionManager.Instance.Current as TimelineScrubSession;

    public MarqueeDragSession? MarqueeDrag => SessionManager.Instance.Current as MarqueeDragSession;

    public void Cancel()
    {
        if (IsActive)
            SessionManager.Instance.Cancel();
    }
}