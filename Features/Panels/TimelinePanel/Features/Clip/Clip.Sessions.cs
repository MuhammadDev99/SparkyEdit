namespace SparkyEdit.TimelinePanel.Features;

public class ClipSessions : IClipSessions, ISingleton<ClipSessions>
{
    public static ClipSessions Instance { get; } = new();

    public bool IsActive =>
        Drag != null
        || Resize != null
        || SelectForward != null
        || SelectBackward != null
        || RateStretch != null
        || RollingEdit != null
        || RippleEdit != null
        || Slide != null
        || Slip != null;

    public ClipDragSession? Drag => SessionManager.Instance.Current as ClipDragSession;

    public ClipResizeSession? Resize => SessionManager.Instance.Current as ClipResizeSession;

    public ClipSelectForwardSession? SelectForward => SessionManager.Instance.Current as ClipSelectForwardSession;

    public ClipSelectBackwardSession? SelectBackward => SessionManager.Instance.Current as ClipSelectBackwardSession;

    public ClipRateStretchSession? RateStretch => SessionManager.Instance.Current as ClipRateStretchSession;

    public ClipRollingEditSession? RollingEdit => SessionManager.Instance.Current as ClipRollingEditSession;

    public ClipRippleEditSession? RippleEdit => SessionManager.Instance.Current as ClipRippleEditSession;

    public ClipSlideSession? Slide => SessionManager.Instance.Current as ClipSlideSession;

    public ClipSlipSession? Slip => SessionManager.Instance.Current as ClipSlipSession;

    public void Cancel()
    {
        if (IsActive)
            SessionManager.Instance.Cancel();
    }
}
