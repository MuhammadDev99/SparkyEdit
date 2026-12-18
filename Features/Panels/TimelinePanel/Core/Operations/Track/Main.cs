namespace SparkyEdit.TimelinePanel.Core;

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

public partial class TrackOperations : ITrackOperations
{
    public void SetEnabled(IReadOnlyList<Track> tracks, bool isEnabled)
    {
        if (tracks.Count == 0)
            return;
        using var _ = ChangeTracker.Track(label: "Enable Tracks");
        ReadOnlySpan<Track> span = AsSpan(tracks);
        for (int i = 0; i < span.Length; i++)
        {
            span[i].IsEnabled = isEnabled;
        }
    }

    public void SetLocked(IReadOnlyList<Track> tracks, bool isLocked)
    {
        if (tracks.Count == 0)
            return;
        using var _ = ChangeTracker.Track(label: "Lock Tracks");
        ReadOnlySpan<Track> span = AsSpan(tracks);
        for (int i = 0; i < span.Length; i++)
        {
            Track t = span[i];
            t.IsLocked = isLocked;

            if (isLocked)
                DeselectClips(t);
        }
    }

    public void SetTargeted(IReadOnlyList<Track> tracks, bool isTargeted)
    {
        if (tracks.Count == 0)
            return;
        using var _ = ChangeTracker.Track(label: "Target Tracks");
        ReadOnlySpan<Track> span = AsSpan(tracks);
        for (int i = 0; i < span.Length; i++)
        {
            span[i].IsTargeted = isTargeted;
        }
    }

    public void SetSyncLocked(IReadOnlyList<Track> tracks, bool isSyncLocked)
    {
        if (tracks.Count == 0)
            return;
        using var _ = ChangeTracker.Track(label: "Sync Lock Tracks");
        ReadOnlySpan<Track> span = AsSpan(tracks);
        for (int i = 0; i < span.Length; i++)
        {
            span[i].IsSyncLocked = isSyncLocked;
        }
    }

    public void ToggleAllEnabled()
    {
        using var _ = ChangeTracker.Track(label: "Enable Tracks");
        ReadOnlySpan<Track> tracks = GetAll();

        bool newState = false;
        for (int i = 0; i < tracks.Length; i++)
        {
            if (tracks[i].IsEnabled)
            {
                newState = false;
                break;
            }
            newState = true;
        }

        for (int i = 0; i < tracks.Length; i++)
        {
            tracks[i].IsEnabled = newState;
        }
    }

    public void ToggleAllTargeted()
    {
        using var _ = ChangeTracker.Track(label: "Target Tracks");
        ReadOnlySpan<Track> tracks = GetAll();

        bool newState = false;
        for (int i = 0; i < tracks.Length; i++)
        {
            if (tracks[i].IsTargeted)
            {
                newState = false;
                break;
            }
            newState = true;
        }

        for (int i = 0; i < tracks.Length; i++)
        {
            tracks[i].IsTargeted = newState;
        }
    }

    public void ToggleAllSyncLocked()
    {
        using var _ = ChangeTracker.Track(label: "Sync Lock Tracks");
        ReadOnlySpan<Track> tracks = GetAll();

        bool newState = false;
        for (int i = 0; i < tracks.Length; i++)
        {
            if (tracks[i].IsSyncLocked)
            {
                newState = false;
                break;
            }
            newState = true;
        }

        for (int i = 0; i < tracks.Length; i++)
        {
            tracks[i].IsSyncLocked = newState;
        }
    }

    public void ToggleAllLocked()
    {
        using var _ = ChangeTracker.Track(label: "Lock Tracks");
        ReadOnlySpan<Track> tracks = GetAll();

        bool newState = false;
        for (int i = 0; i < tracks.Length; i++)
        {
            if (tracks[i].IsLocked)
            {
                newState = false;
                break;
            }
            newState = true;
        }

        for (int i = 0; i < tracks.Length; i++)
        {
            tracks[i].IsLocked = newState;
            if (newState)
                DeselectClips(tracks[i]); // a locked track cannot hold a selection (same rule as SetLocked)
        }
    }

    private static void DeselectClips(Track track)
    {
        for (int c = 0; c < track.Clips.Count; c++)
        {
            track.Clips[c].SelectType = ClipSelectType.None;
        }
    }

    public ReadOnlySpan<Track> GetAll()
    {
        Timeline timeline = TimelineOperations.ActiveTimeline;
        return CollectionsMarshal.AsSpan(timeline.Tracks);
    }

    public IReadOnlyList<Track> GetTargeted()
    {
        ReadOnlySpan<Track> tracks = GetAll();
        List<Track> result = new(capacity: tracks.Length);

        for (int i = 0; i < tracks.Length; i++)
        {
            if (tracks[i].IsTargeted)
                result.Add(tracks[i]);
        }

        return result;
    }

    public IReadOnlyList<Track> GetLocked()
    {
        ReadOnlySpan<Track> tracks = GetAll();
        List<Track> result = new(capacity: tracks.Length);

        for (int i = 0; i < tracks.Length; i++)
        {
            if (tracks[i].IsLocked)
                result.Add(tracks[i]);
        }

        return result;
    }

    public void Clear(IReadOnlyList<Track> tracks)
    {
        if (tracks.Count == 0)
            return;
        using var _ = ChangeTracker.Track(label: "Clear Tracks");
        ReadOnlySpan<Track> span = AsSpan(tracks);

        for (int i = 0; i < span.Length; i++)
        {
            Track t = span[i];
            if (t.IsLocked)
                continue;

            t.Clips.Clear();
            t.Transitions.Clear();
        }
    }

    private static ReadOnlySpan<Track> AsSpan(IReadOnlyList<Track> tracks) =>
        tracks is List<Track> list ? CollectionsMarshal.AsSpan(list)
        : tracks is Track[] arr ? arr
        : [.. tracks];
}
