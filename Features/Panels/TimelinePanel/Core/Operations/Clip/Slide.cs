using System;
using System.Collections.Generic;

namespace SparkyEdit.TimelinePanel.Core;

/// <summary>
/// What <see cref="ClipOperations.Slide"/> leaves a clip looking like: the values the clip will have after a slide.
/// Shared with the UI so the live preview and the committed result always agree.
/// </summary>
public readonly record struct SlideResult(Clip Clip, int Start, int Duration, int SourceIn);

public partial class ClipOperations : IClipOperations
{
    /// <summary>
    /// Any clip on an unlocked track can slide: the clip keeps its content and length, so (unlike slip) it does not
    /// need a source range. Its neighbours are the ones that get trimmed / extended.
    /// </summary>
    public static bool CanSlide(Clip clip)
    {
        ArgumentNullException.ThrowIfNull(clip);
        return clip.Track != null && !clip.Track.IsLocked;
    }

    /// <summary>
    /// The range of deltas <see cref="Slide"/> applies to the whole set exactly as requested. A delta is in timeline
    /// frames (positive = to the right) and the range always contains 0, so a UI can clamp a live drag to it and be
    /// certain the engine honours the committed value.
    ///
    /// The clips of the set move together (their spacing never changes); the clips next to the set are what give:
    ///  - the neighbour in the direction of travel is trimmed once the gap in front of the sliding clip is used up,
    ///    and always keeps at least one frame;
    ///  - the neighbour on the other side is extended to follow the clip, but only when it was touching it (a gap
    ///    just gets bigger), and only as far as its own source media reaches.
    /// A clip with no neighbour in the direction of travel can go as far as frame 0 / the timeline end.
    /// </summary>
    public static (int Min, int Max) GetSlideLimits(IReadOnlyList<Clip> clips)
    {
        ArgumentNullException.ThrowIfNull(clips);

        HashSet<Clip> set = new(clips);
        int right = int.MaxValue; // furthest to the right (positive magnitude)
        int left = int.MaxValue; // furthest to the left (positive magnitude)

        foreach (Clip c in set)
        {
            if (!CanSlide(c))
                return (0, 0);

            List<Clip> list = c.Track.Clips;
            int idx = IndexOfClip(list, c);
            if (idx < 0)
                return (0, 0);

            Clip? prev = idx > 0 ? list[idx - 1] : null;
            Clip? next = idx < list.Count - 1 ? list[idx + 1] : null;
            bool prevMoves = prev != null && set.Contains(prev);
            bool nextMoves = next != null && set.Contains(next);

            // Towards the right: the next clip is eaten into; the previous one has to follow
            if (next == null)
            {
                right = Math.Min(right, Limits.TimelineMaxFrames - c.End);
            }
            else if (!nextMoves)
            {
                right = Math.Min(right, (next.Start - c.End) + next.Duration - 1);
            }

            if (prev != null && !prevMoves && prev.End == c.Start)
                right = Math.Min(right, Math.Max(0, GetTailMaxDelta(prev)));

            // Towards the left: the previous clip is eaten into; the next one has to follow
            if (prev == null)
            {
                left = Math.Min(left, c.Start);
            }
            else if (!prevMoves)
            {
                left = Math.Min(left, (c.Start - prev.End) + prev.Duration - 1);
            }

            if (next != null && !nextMoves && next.Start == c.End)
                left = Math.Min(left, Math.Max(0, -GetHeadMinDelta(next)));
        }

        if (right == int.MaxValue)
            right = 0;
        if (left == int.MaxValue)
            left = 0;

        return (-Math.Max(0, left), Math.Max(0, right));
    }

    /// <summary>
    /// Every clip a slide by <paramref name="delta"/> changes, with the values it ends up with (the delta is clamped
    /// to <see cref="GetSlideLimits"/>). The sliding clips move; the neighbours get a new start / length / source
    /// in-point with the same maths as <see cref="Resize"/>. Nothing is written to the clips.
    /// </summary>
    public static List<SlideResult> GetSlideResults(IReadOnlyList<Clip> clips, int delta)
    {
        ArgumentNullException.ThrowIfNull(clips);

        List<SlideResult> results = [];
        if (clips.Count == 0)
            return results;

        (int min, int max) = GetSlideLimits(clips);
        int d = Math.Clamp(delta, min, max);
        if (d == 0)
            return results;

        HashSet<Clip> set = new(clips);

        // How far each neighbour's head / tail moves (head: + trims, - extends; tail: + extends, - trims)
        Dictionary<Clip, (int Head, int Tail)> edits = [];

        void Edit(Clip clip, int head, int tail)
        {
            edits.TryGetValue(clip, out var e);
            edits[clip] = (e.Head + head, e.Tail + tail);
        }

        foreach (Clip c in set)
        {
            List<Clip> list = c.Track.Clips;
            int idx = IndexOfClip(list, c);
            Clip? prev = idx > 0 ? list[idx - 1] : null;
            Clip? next = idx < list.Count - 1 ? list[idx + 1] : null;
            bool prevStays = prev != null && !set.Contains(prev);
            bool nextStays = next != null && !set.Contains(next);

            if (d > 0)
            {
                if (nextStays)
                {
                    int gap = next!.Start - c.End;
                    if (d > gap)
                        Edit(next, head: d - gap, tail: 0);
                }

                if (prevStays && prev!.End == c.Start)
                    Edit(prev, head: 0, tail: d);
            }
            else
            {
                int a = -d;

                if (prevStays)
                {
                    int gap = c.Start - prev!.End;
                    if (a > gap)
                        Edit(prev, head: 0, tail: -(a - gap));
                }

                if (nextStays && next!.Start == c.End)
                    Edit(next, head: -a, tail: 0);
            }

            results.Add(new SlideResult(c, c.Start + d, c.Duration, c.SourceIn));
        }

        AppendEditedResults(edits, results);
        return results;
    }

    /// <summary>
    /// Turns "how far did each clip's head / tail move" (head: + trims, - extends; tail: + extends, - trims) into the
    /// values the clip ends up with: same maths as <see cref="Resize"/> (the source in-point moves with the head).
    /// </summary>
    private static void AppendEditedResults(Dictionary<Clip, (int Head, int Tail)> edits, List<SlideResult> results)
    {
        foreach (var (clip, e) in edits)
        {
            int sourceIn = e.Head == 0
                ? clip.SourceIn
                : Math.Max(0, clip.SourceIn + (int)Math.Round(e.Head * clip.Speed));
            results.Add(new SlideResult(clip, clip.Start + e.Head, clip.Duration - e.Head + e.Tail, sourceIn));
        }
    }

    /// <summary>Writes slide / rolling results into the clips, keeps the touched tracks sorted and revalidates their transitions.</summary>
    private static void CommitResults(List<SlideResult> results)
    {
        HashSet<Track> touched = [];
        for (int i = 0; i < results.Count; i++)
        {
            SlideResult r = results[i];
            r.Clip.Start = r.Start;
            r.Clip.Duration = r.Duration;
            r.Clip.SourceIn = r.SourceIn;
            touched.Add(r.Clip.Track);
        }

        // The clips never pass each other, but a track is kept sorted by start (hit tests binary-search it)
        foreach (Track track in touched)
            track.Clips.Sort(static (a, b) => a.Start.CompareTo(b.Start));

        RevalidateTransitions(touched);
    }

    public void Slide(IReadOnlyList<Clip> clips, int delta)
    {
        using var _ = ChangeTracker.Track(label: "Slide Clips");
        ArgumentNullException.ThrowIfNull(clips);
        if (clips.Count == 0 || delta == 0)
            return;

        // Validate the request as given: a clip without a track or on a locked track is a caller error
        for (int i = 0; i < clips.Count; i++)
        {
            Clip clip = clips[i];
            Track track = clip.Track ?? throw ClipErrors.MissingTrack(clip.Id);
            if (track.IsLocked)
                throw ClipErrors.TrackLocked(track.Label);
        }

        List<SlideResult> results = GetSlideResults(clips, delta);
        if (results.Count == 0)
            return;

        CommitResults(results);
    }

    /// <summary>Drops / trims the transitions of the tracks whose clips were slid (a gap in front of a clip ends a "between" transition).</summary>
    private static void RevalidateTransitions(HashSet<Track> tracks)
    {
        foreach (Track track in tracks)
        {
            if (track.Transitions.Count == 0)
                continue;

            List<Transition> candidates = [.. track.Transitions];
            track.Transitions.Clear();

            List<Transition> valid = new(candidates.Count);
            for (int i = 0; i < candidates.Count; i++)
            {
                if (ValidateAndUpdateTransition(candidates[i]))
                    valid.Add(candidates[i]);
            }

            ResolveDualTransitionOverlaps(valid);

            for (int i = 0; i < valid.Count; i++)
            {
                if (IsTransitionStillValid(valid[i]))
                    track.Transitions.Add(valid[i]);
            }

            if (track.Transitions.Count > 1)
                track.Transitions.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        }
    }

    /// <summary>Index of a clip in its (start-sorted) track, or -1.</summary>
    private static int IndexOfClip(List<Clip> list, Clip clip)
    {
        int low = 0;
        int high = list.Count - 1;
        while (low <= high)
        {
            int mid = (low + high) >> 1;
            Clip m = list[mid];
            if (ReferenceEquals(m, clip))
                return mid;

            if (m.Start < clip.Start)
                low = mid + 1;
            else if (m.Start > clip.Start)
                high = mid - 1;
            else
                return list.IndexOf(clip);
        }

        return list.IndexOf(clip);
    }
}
