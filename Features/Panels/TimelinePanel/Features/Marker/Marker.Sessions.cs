namespace SparkyEdit.TimelinePanel.Features;

public class MarkerSessions : IMarkerSessions, ISingleton<MarkerSessions>
{
    public static MarkerSessions Instance { get; } = new();

    public bool IsActive => Drag != null;

    public MarkerDragSession? Drag => SessionManager.Instance.Current as MarkerDragSession;

    public void Cancel()
    {
        if (IsActive)
            SessionManager.Instance.Cancel();
    }
}
