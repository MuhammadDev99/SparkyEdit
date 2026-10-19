namespace SparkyEdit.TimelinePanel.Features;

public class TransitionSessions : ITransitionSessions, ISingleton<TransitionSessions>
{
    public static TransitionSessions Instance { get; } = new();

    public bool IsActive => Drag != null || Resize != null;

    public TransitionDragSession? Drag => SessionManager.Instance.Current as TransitionDragSession;

    public TransitionResizeSession? Resize => SessionManager.Instance.Current as TransitionResizeSession;

    public void Cancel()
    {
        if (IsActive)
            SessionManager.Instance.Cancel();
    }
}
