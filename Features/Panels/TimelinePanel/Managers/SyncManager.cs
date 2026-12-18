namespace SparkyEdit.TimelinePanel;

using Avalonia.Threading;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.TimelinePanel.Features;
using System;

public sealed class SyncManager
{
    public static SyncManager Instance { get; } = new();

    public event Action<StateChange>? StateChangeApplied;

    private SyncManager()
    {
        TimelineEditor.OnChange += HandleStateChange;
    }

    public void Initialize()
    {
        // Explicitly triggers static construction to ensure event hooks are subscribed
    }

    private void HandleStateChange(StateChange change)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => ApplyStateChange(change));
            return;
        }

        ApplyStateChange(change);
    }

    private void ApplyStateChange(StateChange change)
    {
        using var selectLogSync = SelectLog.Begin("Sync.ApplyStateChange");
        SelectLog.Note(() => $"state change: clips +{change.AddedClips.Count} -{change.DeletedClips.Count} ~{change.UpdatedClips.Count}, tracks ~{change.UpdatedTracks.Count}, timelines ~{change.UpdatedTimelines.Count}");
        // 1. Clips
        if (change.AddedClips.Count > 0)
            ClipSync.Instance.Add(change.AddedClips);
        if (change.DeletedClips.Count > 0)
            ClipSync.Instance.Remove(change.DeletedClips);
        if (change.UpdatedClips.Count > 0)
        {
            using (SelectLog.Begin("Sync.ClipSync.Refresh"))
                ClipSync.Instance.Refresh(change.UpdatedClips);
        }

        // 2. Transitions
        if (change.AddedTransitions.Count > 0)
            TransitionSync.Instance.Add(change.AddedTransitions);
        if (change.DeletedTransitions.Count > 0)
            TransitionSync.Instance.Remove(change.DeletedTransitions);
        if (change.UpdatedTransitions.Count > 0)
            TransitionSync.Instance.Refresh(change.UpdatedTransitions);

        // 3. Tracks
        if (change.AddedTracks.Count > 0)
            TrackSync.Instance.Add(change.AddedTracks);
        if (change.DeletedTracks.Count > 0)
            TrackSync.Instance.Remove(change.DeletedTracks);
        if (change.UpdatedTracks.Count > 0)
            TrackSync.Instance.Refresh(change.UpdatedTracks);

        // Safety net: a track that was created outside a tracker scope is in nobody's AddedTracks. Without this the canvas keeps a stale
        // track list and clips on the new track are not drawn (until some later edit happens to rebuild it).
        if (TimelineContext.Instance.ActiveState is { } trackState && trackState.Timeline != null
            && trackState.Tracks.Count != trackState.Timeline.Tracks.Count)
        {
            TrackSync.Rebuild(trackState);
        }

        // 4. Timelines
        if (change.AddedTimelines.Count > 0)
            TimelineSync.Instance.Add(change.AddedTimelines);
        if (change.DeletedTimelines.Count > 0)
            TimelineSync.Instance.Remove(change.DeletedTimelines);
        if (change.UpdatedTimelines.Count > 0)
            TimelineSync.Instance.Refresh(change.UpdatedTimelines);

        // 5. Markers
        if (change.AddedMarkers.Count > 0)
            MarkerSync.Instance.Add(change.AddedMarkers);
        if (change.DeletedMarkers.Count > 0)
            MarkerSync.Instance.Remove(change.DeletedMarkers);
        if (change.UpdatedMarkers.Count > 0)
            MarkerSync.Instance.Refresh(change.UpdatedMarkers);

        // 6. Notify UI observers (Canvas, TrackHeaders, Debug tools)
        SelectLog.Invoke("Sync.StateChangeApplied", StateChangeApplied, change);
    }
}