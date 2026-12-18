using SparkyEdit.TimelinePanel.Core;
using System.Collections.Generic;

namespace SparkyEdit.TimelinePanel.Features;

/// <summary>
/// Keeps TimelineViewState.Markers in lockstep with the engine.
/// Called by SyncManager on the UI thread with the diff from ChangeTracker.
/// </summary>
public class MarkerSync : IUISyncable<Marker>, ISingleton<MarkerSync>
{
    public static MarkerSync Instance { get; } = new();

    private readonly List<MarkerViewState> _views = [];
    private readonly Dictionary<Marker, MarkerViewState> _byMarker = [];

    private MarkerSync() { }

    public void Add(IReadOnlyList<Marker> items)
    {
        var state = TimelineContext.Instance.ActiveState;
        if (state == null)
            return;

        for (int i = 0; i < items.Count; i++)
        {
            Marker marker = items[i];
            if (_byMarker.ContainsKey(marker))
                continue;

            var view = new MarkerViewState { Model = marker };
            _byMarker[marker] = view;
            _views.Add(view);
        }

        state.Markers = _views;
    }

    /// <summary>Forgets every view (project open: the next <see cref="Add"/> builds them for the new timeline).</summary>
    public void Reset()
    {
        _views.Clear();
        _byMarker.Clear();
        if (TimelineContext.Instance.ActiveState is { } state)
            state.Markers = _views;
    }

    public void Remove(IReadOnlyList<Marker> items)
    {
        var state = TimelineContext.Instance.ActiveState;
        if (state == null)
            return;

        HashSet<MarkerViewState> gone = new(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            if (_byMarker.Remove(items[i], out var view))
                gone.Add(view);
        }

        if (gone.Count > 0)
            _views.RemoveAll(gone.Contains);

        state.Markers = _views;
    }

    // Name / colour / position / selection are read straight from the model; SyncManager invalidates the canvas after every change.
    public void Refresh(IReadOnlyList<Marker> items) { }
}
