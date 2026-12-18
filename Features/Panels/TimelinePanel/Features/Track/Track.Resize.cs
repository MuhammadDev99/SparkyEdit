namespace SparkyEdit.TimelinePanel.Features;

using System;

/// <summary>
/// One track-height drag. Drag the top edge of a header UP to grow the track, DOWN to shrink it.
/// Shift = every track gets the dragged track's height.
///
/// The layout is top-anchored, so growing a track would push everything below it down. To keep the
/// dragged edge under the pointer we scroll by the growth of the dragged track (plus the tracks above
/// it when Shift is held), which keeps everything below the edge where it was.
/// </summary>
public sealed class TrackResize
{
    private readonly TimelineViewState _state;
    private readonly int _index;
    private readonly double[] _initialHeights;
    private readonly float _initialScrollY;
    private readonly double _startPointerY;
    private readonly Action _heightsChanged;

    public TrackResize(
        TimelineViewState state,
        TrackViewState track,
        double startPointerY,
        Action heightsChanged
    )
    {
        _state = state;
        _index = IndexOf(state, track);
        _startPointerY = startPointerY;
        _heightsChanged = heightsChanged;
        _initialScrollY = state.ScrollOffsetY;
        _initialHeights = new double[state.Tracks.Count];
        for (int i = 0; i < _initialHeights.Length; i++)
            _initialHeights[i] = state.Tracks[i].Height;
    }

    public bool IsValid => _index >= 0;

    public void Update(double pointerY, bool matchAll)
    {
        if (!IsValid)
            return;

        double delta = _startPointerY - pointerY; // up = grow
        double newHeight = Math.Clamp(
            _initialHeights[_index] + delta,
            Config.MinTrackHeight,
            Config.MaxTrackHeight
        );

        // New heights, and the growth of the dragged track and everything above it (higher index).
        double growthAtOrAbove = 0;
        for (int i = 0; i < _state.Tracks.Count; i++)
        {
            double h = (i == _index || matchAll) ? newHeight : _initialHeights[i];
            _state.Tracks[i].Height = h;

            if (i >= _index)
                growthAtOrAbove += h - _initialHeights[i];
        }

        float totalHeight = TimelineLayout.TopPaddingLogical; // includes the empty strip above the top track
        for (int i = 0; i < _state.Tracks.Count; i++)
            totalHeight += (float)_state.Tracks[i].Height;

        float visibleHeight = MathF.Max(0f, _state.ViewportHeight - TimelineLayout.RulerHeightLogical);
        float maxScrollY = MathF.Max(0f, totalHeight - visibleHeight);

        _state.ScrollOffsetY = Math.Clamp(_initialScrollY + (float)growthAtOrAbove, 0f, maxScrollY);

        TimelineCommands.OnVerticalScrollChanged?.Invoke(_state.ScrollOffsetY);
        _heightsChanged();
    }

    /// <summary>Puts every height and the scroll position back as they were when the drag started.</summary>
    public void Cancel()
    {
        for (int i = 0; i < _initialHeights.Length && i < _state.Tracks.Count; i++)
            _state.Tracks[i].Height = _initialHeights[i];

        _state.ScrollOffsetY = _initialScrollY;
        TimelineCommands.OnVerticalScrollChanged?.Invoke(_state.ScrollOffsetY);
        _heightsChanged();
    }

    private static int IndexOf(TimelineViewState state, TrackViewState track)
    {
        for (int i = 0; i < state.Tracks.Count; i++)
        {
            if (ReferenceEquals(state.Tracks[i], track))
                return i;
        }
        return -1;
    }
}
