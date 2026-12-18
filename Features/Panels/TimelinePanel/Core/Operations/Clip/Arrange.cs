using System;
using System.Collections.Generic;

namespace SparkyEdit.TimelinePanel.Core;

public partial class ClipOperations : IClipOperations
{
    /// <summary>One thing to arrange: a clip with the clips linked to it. The anchor is the clip whose track places the unit.</summary>
    private sealed class ArrangeUnit
    {
        public readonly List<Clip> Clips = [];
        public Clip Anchor = null!;
        public int Start;
        public int End;
    }

    /// <summary>
    /// The units of a request: the clips plus everything linked to them (a video and its audio are one unit). A unit with a
    /// clip on a locked track is left out. Ordered by start, then from the bottom track up.
    /// </summary>
    private static List<ArrangeUnit> BuildArrangeUnits(IReadOnlyList<Clip> clips)
    {
        HashSet<Clip> requested = [.. clips];
        HashSet<int> linkIds = [];
        foreach (Clip c in requested)
        {
            if (c.LinkId is int id)
                linkIds.Add(id);
        }

        if (linkIds.Count > 0 && TimelineOperations.ActiveTimelineOrNull is { } active)
        {
            foreach (Track track in active.Tracks)
            {
                foreach (Clip c in track.Clips)
                {
                    if (c.LinkId is int id && linkIds.Contains(id))
                        requested.Add(c);
                }
            }
        }

        Dictionary<int, ArrangeUnit> linked = [];
        List<ArrangeUnit> units = [];
        foreach (Clip c in requested)
        {
            if (c.Track == null)
                throw ClipErrors.MissingTrack(c.Id);

            ArrangeUnit? unit = null;
            if (c.LinkId is int id && !linked.TryGetValue(id, out unit))
                linked[id] = unit = AddUnit();
            unit ??= AddUnit();
            unit.Clips.Add(c);
        }

        units.RemoveAll(static u => u.Clips.Exists(static c => c.Track.IsLocked));

        foreach (ArrangeUnit unit in units)
        {
            unit.Clips.Sort(static (a, b) => a.Track.Index != b.Track.Index ? a.Track.Index.CompareTo(b.Track.Index) : a.Start.CompareTo(b.Start));
            // The lowest picture clip places the unit; a unit with only sound is placed by its lowest clip
            unit.Anchor = unit.Clips.Find(static c => c.Type != ClipType.Audio) ?? unit.Clips[0];
            unit.Start = int.MaxValue;
            foreach (Clip c in unit.Clips)
            {
                unit.Start = Math.Min(unit.Start, c.Start);
                unit.End = Math.Max(unit.End, c.End);
            }
        }

        units.Sort(static (a, b) =>
        {
            int cmp = a.Start.CompareTo(b.Start);
            if (cmp != 0)
                return cmp;
            cmp = a.Anchor.Track.Index.CompareTo(b.Anchor.Track.Index);
            return cmp != 0 ? cmp : a.Anchor.Id.CompareTo(b.Anchor.Id);
        });
        return units;

        ArrangeUnit AddUnit()
        {
            ArrangeUnit unit = new();
            units.Add(unit);
            return unit;
        }
    }

    private static bool AllStartTogether(List<ArrangeUnit> units) => units.TrueForAll(u => u.Start == units[0].Start);

    public bool CanArrange(IReadOnlyList<Clip> clips)
    {
        ArgumentNullException.ThrowIfNull(clips);
        return BuildArrangeUnits(clips).Count > 1;
    }

    public bool AreStacked(IReadOnlyList<Clip> clips)
    {
        ArgumentNullException.ThrowIfNull(clips);
        List<ArrangeUnit> units = BuildArrangeUnits(clips);
        return units.Count > 1 && AllStartTogether(units);
    }

    /// <summary>
    /// Stacked clips (all starting on the same frame) are laid next to each other; any other layout is stacked. Both start at
    /// the earliest selected frame, on the lowest selected track. The order is kept: first in time = bottom of the stack.
    /// Clips that are not part of the request are never trimmed or replaced. When stacking, whatever is in the way moves up to
    /// a higher track and keeps its time. When laying side by side, it moves later on its own track, together with the clips
    /// linked or grouped to it.
    /// </summary>
    public void ToggleStack(IReadOnlyList<Clip> clips)
    {
        using var _ = ChangeTracker.Track(label: "Arrange Clips");
        ArgumentNullException.ThrowIfNull(clips);

        List<ArrangeUnit> units = BuildArrangeUnits(clips);
        if (units.Count < 2)
            return;

        Timeline timeline = TimelineOperations.ActiveTimeline;

        // Work everything out first, so a failure leaves the timeline untouched.
        bool sideBySide = AllStartTogether(units);
        Dictionary<Clip, (int Track, int Start)> placed = sideBySide ? PlanSideBySide(timeline, units) : PlanStack(timeline, units);

        Dictionary<Clip, int> pushed = sideBySide ? PlanPushes(timeline, placed) : []; // new starts
        Dictionary<Clip, int> lifted = sideBySide ? [] : PlanLifts(timeline, placed); // new track indices

        // Commit
        int highest = 0;
        HashSet<Track> touched = [];
        foreach ((Clip clip, (int track, int _)) in placed)
        {
            highest = Math.Max(highest, track);
            touched.Add(clip.Track);
        }
        foreach ((Clip clip, int track) in lifted)
        {
            highest = Math.Max(highest, track);
            touched.Add(clip.Track);
        }
        timeline.EnsureTrackExists(highest);

        foreach (Clip clip in placed.Keys)
            clip.Track.Clips.Remove(clip);
        foreach (Clip clip in lifted.Keys)
            clip.Track.Clips.Remove(clip);

        foreach ((Clip clip, int index) in lifted)
        {
            Track target = timeline.Tracks[index];
            clip.Track = target;
            target.Clips.Add(clip);
            touched.Add(target);
        }

        foreach ((Clip clip, int start) in pushed)
        {
            clip.Start = start;
            touched.Add(clip.Track);
        }

        foreach ((Clip clip, (int index, int start)) in placed)
        {
            Track target = timeline.Tracks[index];
            clip.Start = start;
            clip.Track = target;
            target.Clips.Add(clip);
            touched.Add(target);
        }

        foreach (Track track in touched)
            track.Clips.Sort(static (a, b) => a.Start.CompareTo(b.Start));

        RevalidateMovedTransitions(touched);
    }

    private static Dictionary<Clip, (int Track, int Start)> PlanStack(Timeline timeline, List<ArrangeUnit> units)
    {
        int start = units[0].Start;
        int lowest = int.MaxValue;
        foreach (ArrangeUnit unit in units)
            lowest = Math.Min(lowest, unit.Anchor.Track.Index);

        Dictionary<Clip, (int Track, int Start)> placed = [];
        int next = lowest;
        foreach (ArrangeUnit unit in units)
        {
            // The first track from "next" up where the whole unit is on unlocked tracks and clear of the units below it
            int anchor = next;
            while (!Fits(unit, anchor))
                anchor++;

            foreach (Clip c in unit.Clips)
                placed[c] = (anchor + c.Track.Index - unit.Anchor.Track.Index, start + c.Start - unit.Start);
            next = anchor + 1;
        }
        CheckArrangeRange(placed);
        return placed;

        bool Fits(ArrangeUnit unit, int anchor)
        {
            foreach (Clip c in unit.Clips)
            {
                int index = anchor + c.Track.Index - unit.Anchor.Track.Index;
                if (index >= Limits.TrackCount)
                    throw ClipErrors.TrackIndexOutOfBounds(index);
                if (index < 0 || (index < timeline.Tracks.Count && timeline.Tracks[index].IsLocked))
                    return false;

                int from = start + c.Start - unit.Start;
                foreach ((Clip other, (int track, int otherStart)) in placed)
                {
                    if (track == index && from < otherStart + other.Duration && otherStart < from + c.Duration)
                        return false;
                }
            }
            return true;
        }
    }

    private static Dictionary<Clip, (int Track, int Start)> PlanSideBySide(Timeline timeline, List<ArrangeUnit> units)
    {
        int anchor = int.MaxValue;
        int below = 0; // how far under its anchor a unit reaches (the audio of a video clip)
        foreach (ArrangeUnit unit in units)
        {
            anchor = Math.Min(anchor, unit.Anchor.Track.Index);
            below = Math.Max(below, unit.Anchor.Track.Index - unit.Clips[0].Track.Index);
        }
        anchor = Math.Max(anchor, below);

        Dictionary<Clip, (int Track, int Start)> placed = [];
        long cursor = units[0].Start;
        foreach (ArrangeUnit unit in units)
        {
            foreach (Clip c in unit.Clips)
            {
                int index = anchor + c.Track.Index - unit.Anchor.Track.Index;
                if (index >= Limits.TrackCount)
                    throw ClipErrors.TrackIndexOutOfBounds(index);
                if (index < timeline.Tracks.Count && timeline.Tracks[index].IsLocked)
                    throw ClipErrors.TrackLocked(timeline.Tracks[index].Label);

                long start = cursor + c.Start - unit.Start;
                if (start + c.Duration > Limits.TimelineMaxFrames)
                    throw ClipErrors.ArrangeOutOfRange();
                placed[c] = (index, (int)start);
            }
            cursor += unit.End - unit.Start;
        }
        CheckArrangeRange(placed);
        return placed;
    }

    private static void CheckArrangeRange(Dictionary<Clip, (int Track, int Start)> placed)
    {
        foreach ((Clip clip, (int _, int start)) in placed)
        {
            if ((long)start + clip.Duration > Limits.TimelineMaxFrames)
                throw ClipErrors.ArrangeOutOfRange();
        }
    }

    /// <summary>
    /// The new track of every clip that has to make room for a stack. A clip in the way moves up to the first unlocked track
    /// where it is clear, and pushes up whatever it lands on, so overlapping clips keep their top / bottom order. Times do
    /// not change (linked clips stay in sync). Clips on locked tracks stay.
    /// </summary>
    private static Dictionary<Clip, int> PlanLifts(Timeline timeline, Dictionary<Clip, (int Track, int Start)> placed)
    {
        List<(int Track, int From, int To)> stack = [];
        foreach ((Clip clip, (int track, int start)) in placed)
            stack.Add((track, start, start + clip.Duration));

        Dictionary<Clip, int> result = [];
        List<(Clip Clip, int Track)> settled = []; // the other clips, bottom track first
        foreach (Track track in timeline.Tracks)
        {
            if (track.IsLocked)
                continue;

            foreach (Clip c in track.Clips)
            {
                if (placed.ContainsKey(c))
                    continue;

                // Stay above every overlapping clip that was below
                int target = track.Index;
                foreach ((Clip other, int at) in settled)
                {
                    if (other.Track.Index < track.Index && c.Start < other.End && other.Start < c.End)
                        target = Math.Max(target, at + 1);
                }

                while (IsBlocked(c, target))
                    target++;
                if (target >= Limits.TrackCount)
                    throw ClipErrors.TrackIndexOutOfBounds(target);

                settled.Add((c, target));
                if (target != track.Index)
                    result[c] = target;
            }
        }
        return result;

        bool IsBlocked(Clip c, int index)
        {
            if (index >= Limits.TrackCount)
                return false;
            if (index < timeline.Tracks.Count && timeline.Tracks[index].IsLocked)
                return true;
            return stack.Exists(s => s.Track == index && c.Start < s.To && s.From < c.End)
                || settled.Exists(o => o.Track == index && c.Start < o.Clip.End && o.Clip.Start < c.End);
        }
    }

    /// <summary>
    /// The new start of every clip that has to make room for clips laid side by side. Clips only move later and keep their order on
    /// their track; linked / grouped clips move by the same amount. Clips on locked tracks stay.
    /// </summary>
    private static Dictionary<Clip, int> PlanPushes(Timeline timeline, Dictionary<Clip, (int Track, int Start)> placed)
    {
        List<Clip> others = [];
        List<List<Clip>> lanes = [];
        List<List<(int Start, int End)>> taken = [];
        foreach (Track track in timeline.Tracks)
        {
            if (track.IsLocked)
                continue;

            List<(int Start, int End)> fixedSpans = [];
            foreach ((Clip clip, (int index, int start)) in placed)
            {
                if (index == track.Index)
                    fixedSpans.Add((start, start + clip.Duration));
            }
            fixedSpans.Sort(static (a, b) => a.Start.CompareTo(b.Start));

            List<Clip> lane = track.Clips.FindAll(c => !placed.ContainsKey(c));
            others.AddRange(lane);
            lanes.Add(lane);
            taken.Add(fixedSpans);
        }

        Dictionary<Clip, int> blocks = BuildBlocks(others);
        Dictionary<int, long> shift = [];
        foreach (int block in blocks.Values)
            shift[block] = 0;

        // Shifts only grow, so sweep until nothing moves
        bool settled = false;
        int maxPasses = others.Count + placed.Count + 4;
        for (int pass = 0; pass < maxPasses && !settled; pass++)
        {
            settled = true;
            for (int t = 0; t < lanes.Count; t++)
            {
                List<Clip> lane = lanes[t];
                for (int i = 0; i < lane.Count; i++)
                {
                    Clip c = lane[i];
                    int block = blocks[c];
                    long need = shift[block];

                    if (i > 0 && blocks[lane[i - 1]] != block)
                        need = Math.Max(need, lane[i - 1].End + shift[blocks[lane[i - 1]]] - c.Start);

                    foreach ((int from, int to) in taken[t])
                    {
                        if (c.Start + need < to && from < c.End + need)
                            need = to - c.Start;
                    }

                    if (need > shift[block])
                    {
                        shift[block] = need;
                        settled = false;
                    }
                }
            }
        }

        if (!settled)
            throw ClipErrors.ArrangeBlocked();

        Dictionary<Clip, int> result = [];
        foreach (Clip c in others)
        {
            long by = shift[blocks[c]];
            if (by == 0)
                continue;
            if (c.End + by > Limits.TimelineMaxFrames)
                throw ClipErrors.ArrangeOutOfRange();
            result[c] = (int)(c.Start + by);
        }
        return result;
    }

    /// <summary>Like <see cref="RevalidateTransitions"/>, for clips that changed tracks: each transition follows its clips.</summary>
    private static void RevalidateMovedTransitions(HashSet<Track> tracks)
    {
        List<Transition> candidates = [];
        foreach (Track track in tracks)
        {
            candidates.AddRange(track.Transitions);
            track.Transitions.Clear();
        }
        if (candidates.Count == 0)
            return;

        candidates.RemoveAll(static tr => !ValidateAndUpdateTransition(tr));
        ResolveDualTransitionOverlaps(candidates);

        foreach (Transition tr in candidates)
        {
            if (IsTransitionStillValid(tr))
                (tr.ClipLeft?.Track ?? tr.ClipRight?.Track)?.Transitions.Add(tr);
        }

        foreach (Track track in tracks)
        {
            if (track.Transitions.Count > 1)
                track.Transitions.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        }
    }
}
