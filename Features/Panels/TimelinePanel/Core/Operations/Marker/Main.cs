using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace SparkyEdit.TimelinePanel.Core;

public partial class MarkerOperations : IMarkerOperations
{
    public void Add(IReadOnlyList<Marker> markers)
    {
        if (markers.Count == 0)
            return;

        Timeline timeline = TimelineOperations.ActiveTimeline;
        if (timeline.Markers.Count + markers.Count > Limits.MarkerCount)
            throw MarkerErrors.LimitExceeded(Limits.MarkerCount);

        // Validate everything first so a bad marker cannot leave a half-applied batch behind
        for (int i = 0; i < markers.Count; i++)
        {
            if (markers[i].Start < 0)
                throw MarkerErrors.NegativeFrame(markers[i].Start);
        }

        using var _ = ChangeTracker.Track(timeline, "Add Markers");
        for (int i = 0; i < markers.Count; i++)
        {
            if (!timeline.Markers.Contains(markers[i]))
                timeline.Markers.Add(markers[i]);
        }

        SortByStart(timeline.Markers);
    }

    /// <summary>Places <paramref name="marker"/> at the playhead (its Start is overwritten) and adds it.</summary>
    public void AddAtPlayhead(Marker marker)
    {
        Timeline timeline = TimelineOperations.ActiveTimeline;
        using var _ = ChangeTracker.Track(timeline, "Add Marker");

        marker.Start = timeline.PlayheadPosition;
        Add([marker]);
    }

    public void Delete(IReadOnlyList<Marker> markers)
    {
        if (markers.Count == 0)
            return;

        Timeline timeline = TimelineOperations.ActiveTimeline;
        using var _ = ChangeTracker.Track(timeline, "Delete Markers");

        HashSet<Marker> gone = new(markers);
        timeline.Markers.RemoveAll(gone.Contains);
    }

    public void Clear()
    {
        Timeline timeline = TimelineOperations.ActiveTimeline;
        if (timeline.Markers.Count == 0)
            return;

        using var _ = ChangeTracker.Track(timeline, "Clear Markers");
        timeline.Markers.Clear();
    }

    /// <summary>Moves markers by <paramref name="frameDelta"/>; the move is clamped so no marker goes before frame 0.</summary>
    public void Move(IReadOnlyList<Marker> markers, int frameDelta)
    {
        if (markers.Count == 0 || frameDelta == 0)
            return;

        int earliest = int.MaxValue;
        for (int i = 0; i < markers.Count; i++)
            earliest = Math.Min(earliest, markers[i].Start);

        if (earliest + frameDelta < 0)
            frameDelta = -earliest;
        if (frameDelta == 0)
            return;

        Timeline timeline = TimelineOperations.ActiveTimeline;
        using var _ = ChangeTracker.Track(timeline, "Move Markers");
        for (int i = 0; i < markers.Count; i++)
            markers[i].Start += frameDelta;

        SortByStart(timeline.Markers);
    }

    public void SetColor(IReadOnlyList<Marker> markers, LabelColor color)
    {
        if (markers.Count == 0)
            return;

        using var _ = ChangeTracker.Track(TimelineOperations.ActiveTimeline, "Marker Color");
        for (int i = 0; i < markers.Count; i++)
            markers[i].Color = color;
    }

    /// <summary>Selects exactly <paramref name="markers"/>; every other marker is deselected.</summary>
    public void Select(IReadOnlyList<Marker> markers)
    {
        if (markers.Count == 0)
            return;

        Timeline timeline = TimelineOperations.ActiveTimeline;
        using var _ = ChangeTracker.Track(timeline, "Select Markers");

        List<Marker> all = timeline.Markers;
        for (int i = 0; i < all.Count; i++)
            all[i].IsSelected = false;

        for (int i = 0; i < markers.Count; i++)
            markers[i].IsSelected = true;
    }

    public void Deselect()
    {
        Timeline timeline = TimelineOperations.ActiveTimeline;
        List<Marker> all = timeline.Markers;

        bool anySelected = false;
        for (int i = 0; i < all.Count; i++)
        {
            if (all[i].IsSelected)
            {
                anySelected = true;
                break;
            }
        }

        if (!anySelected)
            return;

        using var _ = ChangeTracker.Track(timeline, "Deselect Markers");
        for (int i = 0; i < all.Count; i++)
            all[i].IsSelected = false;
    }

    public IReadOnlyList<Marker> GetSelected()
    {
        List<Marker> all = TimelineOperations.ActiveTimeline.Markers;
        List<Marker> selected = [];
        for (int i = 0; i < all.Count; i++)
        {
            if (all[i].IsSelected)
                selected.Add(all[i]);
        }
        return selected;
    }

    public IReadOnlyList<Marker> GetAll()
    {
        return [.. TimelineOperations.ActiveTimeline.Markers];
    }

    public void SetName(IReadOnlyList<SetNameMarker> setNames)
    {
        if (setNames.Count == 0)
            return;

        using var _ = ChangeTracker.Track(TimelineOperations.ActiveTimeline, "Rename Markers");
        for (int i = 0; i < setNames.Count; i++)
            setNames[i].Marker.Name = setNames[i].Name ?? string.Empty;
    }

    /// <summary>Moves the playhead to the next marker after it; does nothing when there is none.</summary>
    public void GoToNext()
    {
        Timeline timeline = TimelineOperations.ActiveTimeline;
        int playhead = timeline.PlayheadPosition;

        int target = int.MaxValue;
        List<Marker> all = timeline.Markers;
        for (int i = 0; i < all.Count; i++)
        {
            int start = all[i].Start;
            if (start > playhead && start < target)
                target = start;
        }

        if (target != int.MaxValue)
            TimelineEditor.Timeline.SetPlayhead(target);
    }

    /// <summary>Moves the playhead to the closest marker before it; does nothing when there is none.</summary>
    public void GoToPrevious()
    {
        Timeline timeline = TimelineOperations.ActiveTimeline;
        int playhead = timeline.PlayheadPosition;

        int target = -1;
        List<Marker> all = timeline.Markers;
        for (int i = 0; i < all.Count; i++)
        {
            int start = all[i].Start;
            if (start < playhead && start > target)
                target = start;
        }

        if (target >= 0)
            TimelineEditor.Timeline.SetPlayhead(target);
    }

    public void GoToFirst()
    {
        List<Marker> all = TimelineOperations.ActiveTimeline.Markers;
        if (all.Count == 0)
            return;

        int target = int.MaxValue;
        for (int i = 0; i < all.Count; i++)
            target = Math.Min(target, all[i].Start);

        TimelineEditor.Timeline.SetPlayhead(target);
    }

    public void GoToLast()
    {
        List<Marker> all = TimelineOperations.ActiveTimeline.Markers;
        if (all.Count == 0)
            return;

        int target = int.MinValue;
        for (int i = 0; i < all.Count; i++)
            target = Math.Max(target, all[i].Start);

        TimelineEditor.Timeline.SetPlayhead(target);
    }

    public IReadOnlyList<Marker> GetInInterval(int inFrame, int outFrame, Timeline? timeline = null)
    {
        Timeline target = timeline ?? TimelineOperations.ActiveTimeline;
        List<Marker> markers = target.Markers;
        if (markers.Count == 0)
            return [];

        int start = Math.Min(inFrame, outFrame);
        int end = Math.Max(inFrame, outFrame);

        ReadOnlySpan<Marker> span = CollectionsMarshal.AsSpan(markers);
        List<Marker> result = [];

        for (int i = 0; i < span.Length; i++)
        {
            Marker m = span[i];
            if (m.Start >= start && m.Start <= end)
            {
                result.Add(m);
            }
        }

        return result;
    }

    /// <summary>Keeps Timeline.Markers ordered by position (ties by id, so the order is deterministic).</summary>
    private static void SortByStart(List<Marker> markers)
    {
        markers.Sort(
            (a, b) =>
            {
                int byStart = a.Start.CompareTo(b.Start);
                return byStart != 0 ? byStart : a.Id.CompareTo(b.Id);
            }
        );
    }
}
