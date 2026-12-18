namespace SparkyEdit.TimelinePanel.Features;

public class TrackInteractions : IInputListener, ISingleton<TrackInteractions>
{
    public static TrackInteractions Instance { get; } = new();
}
