namespace SparkyEdit.TimelinePanel.Core;

using System;
using System.Collections.Generic;

public class GapOperations : IGapOperations
{
    private readonly List<Gap> _selectedGaps = [];

    public event Action? SelectionChanged;

    /// <summary>
    /// Scans all active tracks and computes all empty gaps between clips.
    /// Since track.Clips is already sorted, this runs in O(N) time!
    /// </summary>
    public IReadOnlyList<Gap> GetAll(Timeline? timeline = null)
    {
        Timeline target = timeline ?? TimelineOperations.ActiveTimeline;
        List<Gap> gaps = [];

        for (int t = 0; t < target.Tracks.Count; t++)
        {
            Track track = target.Tracks[t];
            List<Clip> clips = track.Clips;
            if (clips.Count == 0)
                continue;

            // 1. Gap from frame 0 to the first clip (if any)
            if (clips[0].Start > 0)
            {
                gaps.Add(
                    new Gap
                    {
                        Track = track,
                        Start = 0,
                        Duration = clips[0].Start,
                    }
                );
            }

            // 2. Gaps between consecutive clips
            for (int i = 0; i < clips.Count - 1; i++)
            {
                int gapStart = clips[i].End;
                int gapEnd = clips[i + 1].Start;

                if (gapEnd > gapStart)
                {
                    gaps.Add(
                        new Gap
                        {
                            Track = track,
                            Start = gapStart,
                            Duration = gapEnd - gapStart,
                        }
                    );
                }
            }
        }

        return gaps;
    }

    /// <summary>
    /// Quick hit-test for clicking empty space in the UI.
    /// </summary>
    public Gap? GetAt(Track track, int frame)
    {
        if (track == null || frame < 0 || track.Clips.Count == 0)
            return null;

        List<Clip> clips = track.Clips;

        if (frame < clips[0].Start)
        {
            return new Gap
            {
                Track = track,
                Start = 0,
                Duration = clips[0].Start,
            };
        }

        for (int i = 0; i < clips.Count - 1; i++)
        {
            if (frame >= clips[i].End && frame < clips[i + 1].Start)
            {
                return new Gap
                {
                    Track = track,
                    Start = clips[i].End,
                    Duration = clips[i + 1].Start - clips[i].End,
                };
            }
        }

        return null;
    }

    private readonly record struct Span(int Start, int End)
    {
        public int Length => End - Start;
    }

    /// <summary>
    /// Deleting a gap is a ripple delete: everything to the right of it shifts left by the gap's length.
    ///
    /// Several gaps are applied together, from the ORIGINAL clip positions: each clip moves left by the total
    /// length of the (merged) gap ranges that end at or before its start. Applying them one after the other
    /// against already shifted clips would use stale thresholds and could stack clips on top of each other.
    ///
    /// Which tracks move: a gap on a sync-locked track ripples every sync-locked track, a gap on any other track
    /// only ripples its own track. Locked tracks never move. When a shift would push a clip before frame 0 or
    /// onto its neighbour (a sync-locked track that has content where another track's gap is), nothing changes
    /// and the operation is refused.
    /// </summary>
    public void Delete(IReadOnlyList<Gap> gaps)
    {
        if (gaps == null || gaps.Count == 0)
            return;

        Timeline timeline = TimelineOperations.ActiveTimeline;

        // 1. Keep only gaps that still exist exactly like this on an editable track
        List<Gap> valid = new(gaps.Count);
        for (int i = 0; i < gaps.Count; i++)
        {
            Gap gap = gaps[i];
            if (gap?.Track == null || gap.Duration <= 0 || gap.Track.IsLocked || !timeline.Tracks.Contains(gap.Track))
                continue;

            if (!gap.Matches(GetAt(gap.Track, gap.Start)))
                continue;

            valid.Add(gap);
        }

        if (valid.Count == 0)
            throw GapErrors.NothingToDelete();

        // 2. Per track: the ranges that are cut out of it
        List<(Track Track, List<Span> Spans)> plan = [];
        for (int t = 0; t < timeline.Tracks.Count; t++)
        {
            Track track = timeline.Tracks[t];
            if (track.IsLocked || track.Clips.Count == 0)
                continue;

            List<Span>? raw = null;
            for (int g = 0; g < valid.Count; g++)
            {
                Gap gap = valid[g];
                bool applies = gap.Track.IsSyncLocked ? track.IsSyncLocked : ReferenceEquals(track, gap.Track);
                if (applies)
                    (raw ??= []).Add(new Span(gap.Start, gap.End));
            }

            if (raw != null)
                plan.Add((track, Merge(raw)));
        }

        // 3. Validate every track BEFORE touching anything, so a refused delete leaves the timeline untouched
        for (int p = 0; p < plan.Count; p++)
        {
            (Track track, List<Span> spans) = plan[p];
            int previousEnd = int.MinValue;
            for (int c = 0; c < track.Clips.Count; c++)
            {
                Clip clip = track.Clips[c];
                int start = clip.Start - ShiftFor(spans, clip.Start);
                if (start < 0 || start < previousEnd)
                    throw GapErrors.Blocked();

                previousEnd = start + clip.Duration;
            }
        }

        // 4. Apply
        using var _ = ChangeTracker.Track(label: "Delete Gaps");

        for (int p = 0; p < plan.Count; p++)
        {
            (Track track, List<Span> spans) = plan[p];
            for (int c = 0; c < track.Clips.Count; c++)
            {
                Clip clip = track.Clips[c];
                int shift = ShiftFor(spans, clip.Start);
                if (shift > 0)
                    clip.Start -= shift;
            }

            ClipOperations.UpdateTransitionsForTrack(track);
        }

        // The gaps are gone
        Deselect();
    }

    /// <summary>
    /// Closes every gap on each of the given tracks, one track at a time: its clips slide left, in order and
    /// without changing their lengths, until none of them has empty space in front of it (that includes the space
    /// before the first clip). Unlike <see cref="Delete"/> nothing ripples between tracks, so sync-locked tracks are
    /// treated like any other, and the operation cannot be blocked: clips only ever move left, over space that is
    /// empty on their own track. Locked tracks are skipped.
    /// </summary>
    public void Close(IReadOnlyList<Track> tracks)
    {
        if (tracks == null || tracks.Count == 0)
            return;

        Timeline timeline = TimelineOperations.ActiveTimeline;

        // 1. Keep the editable tracks of this timeline that really have a gap
        List<Track> targets = new(tracks.Count);
        for (int i = 0; i < tracks.Count; i++)
        {
            Track track = tracks[i];
            if (track == null || track.IsLocked || targets.Contains(track) || !timeline.Tracks.Contains(track))
                continue;

            if (HasGap(track))
                targets.Add(track);
        }

        if (targets.Count == 0)
            throw GapErrors.NothingToClose();

        // 2. Apply
        using var _ = ChangeTracker.Track(label: "Close Gaps");

        for (int t = 0; t < targets.Count; t++)
        {
            Track track = targets[t];
            int cursor = 0;
            for (int c = 0; c < track.Clips.Count; c++)
            {
                Clip clip = track.Clips[c];
                if (clip.Start > cursor)
                    clip.Start = cursor;
                cursor = clip.End;
            }

            ClipOperations.UpdateTransitionsForTrack(track);
        }

        // The gaps are gone
        Deselect();
    }

    private static bool HasGap(Track track)
    {
        List<Clip> clips = track.Clips;
        if (clips.Count == 0)
            return false;

        if (clips[0].Start > 0)
            return true;

        for (int i = 0; i < clips.Count - 1; i++)
        {
            if (clips[i + 1].Start > clips[i].End)
                return true;
        }

        return false;
    }

    /// <summary>Total length of the ranges that lie completely before <paramref name="start"/>.</summary>
    private static int ShiftFor(List<Span> spans, int start)
    {
        int shift = 0;
        for (int i = 0; i < spans.Count; i++)
        {
            if (spans[i].End <= start)
                shift += spans[i].Length;
            else
                break; // sorted
        }
        return shift;
    }

    private static List<Span> Merge(List<Span> raw)
    {
        raw.Sort((a, b) => a.Start.CompareTo(b.Start));

        List<Span> merged = new(raw.Count);
        Span current = raw[0];
        for (int i = 1; i < raw.Count; i++)
        {
            Span next = raw[i];
            if (next.Start <= current.End)
                current = new Span(current.Start, Math.Max(current.End, next.End));
            else
            {
                merged.Add(current);
                current = next;
            }
        }
        merged.Add(current);
        return merged;
    }

    // =====================================================================
    // Selection
    // =====================================================================

    public IReadOnlyList<Gap> GetSelected()
    {
        Prune();
        return [.. _selectedGaps];
    }

    public bool IsSelected(Gap gap)
    {
        for (int i = 0; i < _selectedGaps.Count; i++)
        {
            if (_selectedGaps[i].Matches(gap))
                return true;
        }
        return false;
    }

    public void Select(IReadOnlyList<Gap> gaps)
    {
        bool changed = ClearInternal();
        changed |= AddInternal(gaps);
        if (changed)
            SelectionChanged?.Invoke();
    }

    public void Add(IReadOnlyList<Gap> gaps)
    {
        if (AddInternal(gaps))
            SelectionChanged?.Invoke();
    }

    public void Toggle(Gap gap)
    {
        if (gap == null)
            return;

        for (int i = 0; i < _selectedGaps.Count; i++)
        {
            if (_selectedGaps[i].Matches(gap))
            {
                _selectedGaps[i].IsSelected = false;
                _selectedGaps.RemoveAt(i);
                SelectionChanged?.Invoke();
                return;
            }
        }

        AddInternal([gap]);
        SelectionChanged?.Invoke();
    }

    public void Deselect()
    {
        if (ClearInternal())
            SelectionChanged?.Invoke();
    }

    private bool ClearInternal()
    {
        if (_selectedGaps.Count == 0)
            return false;

        for (int i = 0; i < _selectedGaps.Count; i++)
            _selectedGaps[i].IsSelected = false;
        _selectedGaps.Clear();
        return true;
    }

    private bool AddInternal(IReadOnlyList<Gap> gaps)
    {
        bool added = false;
        for (int i = 0; i < gaps.Count; i++)
        {
            Gap gap = gaps[i];
            if (gap == null || gap.Track == null || IsSelected(gap))
                continue;

            gap.IsSelected = true;
            _selectedGaps.Add(gap);
            added = true;
        }
        return added;
    }

    /// <summary>Drops selected gaps that an edit has since filled, resized or removed.</summary>
    private void Prune()
    {
        if (_selectedGaps.Count == 0)
            return;

        Timeline timeline = TimelineOperations.ActiveTimeline;
        bool removed = false;
        for (int i = _selectedGaps.Count - 1; i >= 0; i--)
        {
            Gap gap = _selectedGaps[i];
            if (timeline.Tracks.Contains(gap.Track) && gap.Matches(GetAt(gap.Track, gap.Start)))
                continue;

            gap.IsSelected = false;
            _selectedGaps.RemoveAt(i);
            removed = true;
        }

        if (removed)
            SelectionChanged?.Invoke();
    }
}

public static class GapErrors
{
    // Illegal operation: the gaps are gone or sit on locked tracks
    public static InvalidOperationException NothingToDelete() =>
        new("Nothing to do: the gaps no longer exist or are on locked tracks.");

    // Illegal operation: closing the gaps would push clips onto each other or before the start
    public static InvalidOperationException Blocked() =>
        new("Cannot delete the gaps: the remaining clips would overlap or move before the start.");

    // Illegal operation: no unlocked track has a gap
    public static InvalidOperationException NothingToClose() =>
        new("Nothing to do: there are no gaps to close on unlocked tracks.");
}
