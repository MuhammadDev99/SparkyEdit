namespace SparkyEdit.TimelinePanel.Core;

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

public partial class ClipOperations : IClipOperations
{
    public void Delete(IReadOnlyList<Clip> clips, bool ripple = false)
    {
        if (clips == null || clips.Count == 0)
            return;

        Timeline timeline = TimelineOperations.ActiveTimeline;

        List<Clip> validDeletes = new(clips.Count);
        HashSet<int> deleteIds = new(clips.Count);
        Dictionary<Track, List<Clip>> trackDeletedClips = [];

        for (int i = 0; i < clips.Count; i++)
        {
            Clip clip = clips[i];
            if (clip != null && clip.Track != null && !clip.Track.IsLocked)
            {
                validDeletes.Add(clip);
                deleteIds.Add(clip.Id);

                if (!trackDeletedClips.TryGetValue(clip.Track, out var list))
                {
                    list = [];
                    trackDeletedClips[clip.Track] = list;
                }
                list.Add(clip);
            }
        }

        if (validDeletes.Count == 0)
            throw ClipErrors.AllClipsLocked();

        List<TimeInterval> globalIntervals = MergeIntervals(validDeletes);
        ReadOnlySpan<Track> allTracks = CollectionsMarshal.AsSpan(timeline.Tracks);

        if (ripple)
        {
            for (int t = 0; t < allTracks.Length; t++)
            {
                Track track = allTracks[t];
                if (track.IsLocked || track.Clips.Count == 0)
                    continue;

                bool hasDeletedClips = trackDeletedClips.TryGetValue(
                    track,
                    out var deletedOnThisTrack
                );

                List<TimeInterval>? intervals = null;
                if (track.IsSyncLocked)
                {
                    intervals = globalIntervals;
                }
                else if (hasDeletedClips && deletedOnThisTrack != null)
                {
                    intervals = MergeIntervals(deletedOnThisTrack);
                }

                if (intervals == null || intervals.Count == 0)
                    continue;

                List<(int Start, int End)> projected = [];
                for (int c = 0; c < track.Clips.Count; c++)
                {
                    Clip clip = track.Clips[c];
                    if (deleteIds.Contains(clip.Id))
                        continue;

                    int start = clip.Start;
                    int end = clip.End;

                    for (int r = intervals.Count - 1; r >= 0; r--)
                    {
                        var interval = intervals[r];
                        if (start >= interval.End)
                        {
                            start -= interval.Duration;
                            end -= interval.Duration;
                        }
                    }

                    if (start < 0)
                        throw ClipErrors.RippleDeleteBlocked();
                    projected.Add((start, end));
                }

                for (int i = 0; i < projected.Count - 1; i++)
                {
                    if (projected[i].End > projected[i + 1].Start)
                    {
                        throw ClipErrors.RippleDeleteBlocked();
                    }
                }
            }
        }

        using var _ = ChangeTracker.Track(label: ripple ? "Ripple Delete" : "Delete Clips");

        for (int t = 0; t < allTracks.Length; t++)
        {
            Track track = allTracks[t];
            if (track.IsLocked)
                continue;

            bool hasDeletedClips = trackDeletedClips.TryGetValue(track, out var deletedOnThisTrack);

            if (hasDeletedClips)
            {
                track.Clips.RemoveAll(c => deleteIds.Contains(c.Id));
            }

            if (ripple)
            {
                List<TimeInterval>? intervalsToApply = null;
                if (track.IsSyncLocked)
                {
                    intervalsToApply = globalIntervals;
                }
                else if (hasDeletedClips && deletedOnThisTrack != null)
                {
                    intervalsToApply = MergeIntervals(deletedOnThisTrack);
                }

                if (intervalsToApply != null && intervalsToApply.Count > 0 && track.Clips.Count > 0)
                {
                    for (int r = intervalsToApply.Count - 1; r >= 0; r--)
                    {
                        var interval = intervalsToApply[r];
                        for (int c = 0; c < track.Clips.Count; c++)
                        {
                            Clip clip = track.Clips[c];
                            if (clip.Start >= interval.End)
                            {
                                clip.Start -= interval.Duration;
                            }
                        }
                    }
                }
            }

            if (hasDeletedClips || ripple)
            {
                UpdateTransitionsForTrack(track);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void UpdateTransitionsForTrack(Track track)
    {
        if (track.Transitions.Count == 0)
            return;

        List<Transition> candidates = [.. track.Transitions];
        track.Transitions.Clear();

        List<Transition> validTransitions = new(candidates.Count);
        for (int j = 0; j < candidates.Count; j++)
        {
            Transition tr = candidates[j];
            if (ValidateAndUpdateTransition(tr))
            {
                validTransitions.Add(tr);
            }
        }

        ResolveDualTransitionOverlaps(validTransitions);

        for (int j = 0; j < validTransitions.Count; j++)
        {
            Transition tr = validTransitions[j];
            if (IsTransitionStillValid(tr))
            {
                track.Transitions.Add(tr);
            }
        }

        if (track.Transitions.Count > 1)
        {
            track.Transitions.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        }
    }

    private readonly record struct TimeInterval(int Start, int End)
    {
        public int Duration => End - Start;
    }

    private static List<TimeInterval> MergeIntervals(List<Clip> clips)
    {
        if (clips.Count == 0)
            return [];

        List<TimeInterval> raw = new(clips.Count);
        for (int i = 0; i < clips.Count; i++)
        {
            raw.Add(new TimeInterval(clips[i].Start, clips[i].End));
        }

        raw.Sort((a, b) => a.Start.CompareTo(b.Start));

        List<TimeInterval> merged = new(raw.Count);
        TimeInterval current = raw[0];

        for (int i = 1; i < raw.Count; i++)
        {
            TimeInterval next = raw[i];
            if (next.Start <= current.End)
            {
                current = new TimeInterval(current.Start, Math.Max(current.End, next.End));
            }
            else
            {
                merged.Add(current);
                current = next;
            }
        }

        merged.Add(current);
        return merged;
    }
}
