namespace SparkyEdit.TimelinePanel.Features;

public class TrackSessions : ITrackSessions, ISingleton<TrackSessions>
{
    public static TrackSessions Instance { get; } = new();

    bool ITrackSessions.IsActive => throw new System.NotImplementedException();

    TrackHeightResizeSession? ITrackSessions.HeightResize => throw new System.NotImplementedException();

    void ITrackSessions.Cancel()
    {
        throw new System.NotImplementedException();
    }
}
