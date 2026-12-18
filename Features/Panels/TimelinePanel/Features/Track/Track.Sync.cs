using SparkyEdit.TimelinePanel.Core;
using System.Collections.Generic;
using System.Linq;

namespace SparkyEdit.TimelinePanel.Features;

public class TrackSync : IUISyncable<Track>, ISingleton<TrackSync>
{
    public static TrackSync Instance { get; } = new();

    private TrackSync() { }

    public void Add(IReadOnlyList<Track> items) => Rebuild();

    public void Remove(IReadOnlyList<Track> items) => Rebuild();

    // Lock / mute / target flags are read straight from the model by the renderer.
    public void Refresh(IReadOnlyList<Track> items) { }

    public static void Rebuild()
    {
        if (TimelineContext.Instance.ActiveState is { } state)
            Rebuild(state);
    }

    /// <summary>
    /// Rebuilds state.Tracks from state.Timeline.Tracks (index order, as TimelineLayout expects),
    /// reusing existing view states so per-track height survives.
    /// </summary>
    public static void Rebuild(TimelineViewState state)
    {
        var existing = state.Tracks.ToDictionary(t => t.Model);
        var tracks = state.Timeline.Tracks;
        var list = new List<TrackViewState>(tracks.Count);

        for (int i = 0; i < tracks.Count; i++)
        {
            list.Add(
                existing.TryGetValue(tracks[i], out var tv)
                    ? tv
                    : new TrackViewState { Model = tracks[i], Height = Config.DefaultTrackHeight }
            );
        }

        state.Tracks = list;
    }
}
