using System;
using System.Collections.Generic;

namespace SparkyEdit.TimelinePanel.Core;

/// <summary>Two neighbouring clips of one track (nothing between them) that are both in the request, and the empty space between them.</summary>
public readonly record struct ClipGapPair(Clip Previous, Clip Next, int Gap);

public partial class ClipOperations : IClipOperations
{
    /// <summary>
    /// True when <see cref="SetLengthAndGap"/> can give the clip a new length: every clip on an unlocked track can. A clip with a
    /// source range (video, audio, sequence) changes its speed to play the same source in the new length; every other clip
    /// is simply made longer / shorter.
    /// </summary>
    public static bool CanSetLength(Clip clip)
    {
        ArgumentNullException.ThrowIfNull(clip);
        return clip.Track != null && !clip.Track.IsLocked;
    }

    /// <summary>The lengths (frames) one clip accepts: any length from 1 frame to the end of the timeline. There is no speed limit here.</summary>
    public static (int Min, int Max) GetLengthRange(Clip clip)
    {
        ArgumentNullException.ThrowIfNull(clip);
        return (1, Limits.TimelineMaxFrames);
    }

    /// <summary>
    /// The speed a clip with a source range gets when it is <paramref name="duration"/> frames long: the whole source it plays
    /// now, spread over the new length. Always greater than 0, even for a clip whose stored speed / source length is broken
    /// (it is then treated as playing one source frame per timeline frame).
    /// </summary>
    public static double GetSpeedForLength(Clip clip, int duration)
    {
        ArgumentNullException.ThrowIfNull(clip);
        if (duration < 1)
            throw new ArgumentOutOfRangeException(nameof(duration), duration, "Length must be at least 1 frame.");

        double span = clip.Speed > 0.0 && clip.SourceDuration > 0 ? clip.SourceDuration : Math.Max(1, clip.Duration);
        return span / duration;
    }

    /// <summary>
    /// The length (frames) a clip with a source range gets when it plays at <paramref name="speed"/> (1 = normal, 2 = twice as
    /// fast): the whole source it plays now, divided by the speed. At least 1 frame, at most the timeline limit. The inverse of
    /// <see cref="GetSpeedForLength"/> (up to whole-frame rounding).
    /// </summary>
    public static int GetLengthForSpeed(Clip clip, double speed)
    {
        ArgumentNullException.ThrowIfNull(clip);
        if (speed <= 0.0 || !double.IsFinite(speed))
            throw new ArgumentOutOfRangeException(nameof(speed), speed, "Speed must be greater than 0.");

        double span = clip.Speed > 0.0 && clip.SourceDuration > 0 ? clip.SourceDuration : Math.Max(1, clip.Duration);
        double frames = Math.Round(span / speed, MidpointRounding.AwayFromZero);
        return (int)Math.Clamp(frames, 1.0, Limits.TimelineMaxFrames);
    }

    /// <summary>
    /// The unlocked tracks the layout work looks at: every unlocked track of the active timeline (a linked / grouped clip
    /// can sit on a track nobody asked for) plus the tracks of the requested clips.
    /// </summary>
    private static List<Track> CollectLayoutTracks(IReadOnlyList<Clip> clips)
    {
        HashSet<Track> seen = [];
        List<Track> list = [];

        var active = TimelineOperations.ActiveTimelineOrNull?.Tracks;
        if (active != null)
        {
            for (int i = 0; i < active.Count; i++)
            {
                if (!active[i].IsLocked && seen.Add(active[i]))
                    list.Add(active[i]);
            }
        }

        for (int i = 0; i < clips.Count; i++)
        {
            if (clips[i].Track is { IsLocked: false } track && seen.Add(track))
                list.Add(track);
        }

        return list;
    }

    /// <summary>
    /// Groups the clips into rigid blocks: clips that share a LinkId or a GroupId (directly or through other clips) are one
    /// block. Returns, for each clip, the id of its block (clips with neither are a block of their own).
    /// </summary>
    private static Dictionary<Clip, int> BuildBlocks(IReadOnlyList<Clip> universe)
    {
        int n = universe.Count;
        int[] parent = new int[n];
        for (int i = 0; i < n; i++)
            parent[i] = i;

        int Find(int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }
            return x;
        }

        void Union(int a, int b)
        {
            int ra = Find(a);
            int rb = Find(b);
            if (ra != rb)
                parent[rb] = ra;
        }

        Dictionary<int, int> links = [];
        Dictionary<int, int> groups = [];
        for (int i = 0; i < n; i++)
        {
            Clip clip = universe[i];
            if (clip.LinkId is int link)
            {
                if (links.TryGetValue(link, out int other))
                    Union(other, i);
                else
                    links[link] = i;
            }
            if (clip.GroupId is int group)
            {
                if (groups.TryGetValue(group, out int other))
                    Union(other, i);
                else
                    groups[group] = i;
            }
        }

        Dictionary<Clip, int> result = new(n);
        for (int i = 0; i < n; i++)
            result[universe[i]] = Find(i);
        return result;
    }

    /// <summary>
    /// The gaps <see cref="SetLengthAndGap"/> sets: for each unlocked track, every pair of requested clips that are neighbours
    /// (no other clip between them). Clips with other clips between them have no gap of their own. Linked / grouped clips are
    /// one rigid block, so two neighbours of the same block have no gap of their own either: the block moves as one piece.
    /// </summary>
    public static IReadOnlyList<ClipGapPair> GetAdjacentGaps(IReadOnlyList<Clip> clips)
    {
        ArgumentNullException.ThrowIfNull(clips);

        HashSet<Clip> selected = [];
        for (int i = 0; i < clips.Count; i++)
        {
            if (clips[i].Track is { IsLocked: false })
                selected.Add(clips[i]);
        }
        if (selected.Count == 0)
            return [];

        List<Track> tracks = CollectLayoutTracks(clips);
        List<Clip> universe = [];
        foreach (Track track in tracks)
            universe.AddRange(track.Clips);
        Dictionary<Clip, int> blocks = BuildBlocks(universe);

        List<ClipGapPair> pairs = [];
        foreach (Track track in tracks)
        {
            List<Clip> list = track.Clips;
            for (int i = 1; i < list.Count; i++)
            {
                Clip a = list[i - 1];
                Clip b = list[i];
                if (selected.Contains(a) && selected.Contains(b) && blocks[a] != blocks[b])
                    pairs.Add(new ClipGapPair(a, b, b.Start - a.End));
            }
        }

        return pairs;
    }

    /// <summary>
    /// Gives the clips a length and / or sets the empty space between them. Either value null = leave it alone.
    ///
    /// Length (frames): EVERY requested clip on an unlocked track gets exactly this length. A clip with a source range
    /// (video, audio, sequence) keeps its in and out points and changes its speed to fill the new length
    /// (<see cref="GetSpeedForLength"/>, never 0); other clips are simply made longer or shorter. Gap (frames): the space between each pair of requested clips that are neighbours
    /// (<see cref="GetAdjacentGaps"/>) is set to this value.
    ///
    /// Clips that are linked or grouped (same LinkId / GroupId) are ONE rigid block: they always move together by the same
    /// amount (on every track), so a gap is set between blocks, never inside one. Everything behind a change ripples: the
    /// first clip keeps its start and everything behind it moves by the change in front of it, so no clip is overwritten and
    /// the spaces nobody asked to change are kept. If the members of a block are pushed by different amounts, the largest push
    /// wins (nothing overlaps; some spaces then end up wider than asked).
    /// Locked tracks are skipped. Nothing is changed (and an error is thrown) if something would end up past the timeline limit.
    /// </summary>
    public void SetLengthAndGap(IReadOnlyList<Clip> clips, int? length, int? gap, double? speed = null)
    {
        using var _ = ChangeTracker.Track(label: "Clip Length");
        ArgumentNullException.ThrowIfNull(clips);

        if (length is < 1)
            throw new ArgumentOutOfRangeException(nameof(length), length, "Length must be at least 1 frame.");
        if (gap is < 0)
            throw new ArgumentOutOfRangeException(nameof(gap), gap, "Gap cannot be negative.");
        if (speed is { } sp && (sp <= 0.0 || !double.IsFinite(sp)))
            throw new ArgumentOutOfRangeException(nameof(speed), speed, "Speed must be greater than 0.");
        if (clips.Count == 0 || (length == null && gap == null && speed == null))
            return;

        HashSet<Clip> requested = [];
        for (int i = 0; i < clips.Count; i++)
        {
            Clip clip = clips[i];
            Track track = clip.Track ?? throw ClipErrors.MissingTrack(clip.Id);
            if (!track.IsLocked)
                requested.Add(clip);
        }

        if (requested.Count == 0)
            throw ClipErrors.AllClipsLocked();

        // Work everything out first, so a failure leaves the timeline untouched.
        // The universe is every clip on an unlocked track: a block can reach tracks nobody asked for, and whatever sits
        // behind a moved clip has to ripple with it.
        List<Track> tracks = CollectLayoutTracks(clips);
        List<Clip> universe = [];
        foreach (Track track in tracks)
            universe.AddRange(track.Clips);

        int n = universe.Count;
        Dictionary<Clip, int> blockRoot = BuildBlocks(universe);

        // Compact block ids, members and the previous clip on the same track
        Dictionary<Clip, int> indexOf = new(n);
        for (int i = 0; i < n; i++)
            indexOf[universe[i]] = i;

        Dictionary<int, int> blockIndexByRoot = [];
        List<List<int>> members = [];
        int[] block = new int[n];
        for (int i = 0; i < n; i++)
        {
            int root = blockRoot[universe[i]];
            if (!blockIndexByRoot.TryGetValue(root, out int b))
            {
                b = members.Count;
                blockIndexByRoot[root] = b;
                members.Add([]);
            }
            block[i] = b;
            members[b].Add(i);
        }

        int[] prev = new int[n];
        {
            int at = 0;
            foreach (Track track in tracks)
            {
                for (int i = 0; i < track.Clips.Count; i++, at++)
                    prev[at] = i == 0 ? -1 : at - 1;
            }
        }

        bool[] isSelected = new bool[n];
        int[] duration = new int[n];
        int[] lengthDelta = new int[n];
        for (int i = 0; i < n; i++)
        {
            Clip c = universe[i];
            isSelected[i] = requested.Contains(c);
            duration[i] = !isSelected[i] ? c.Duration
                : speed is double spd && CanSlip(c) ? GetLengthForSpeed(c, spd) // a speed only applies to clips that have a source range
                : length is int l ? l
                : c.Duration;
            lengthDelta[i] = duration[i] - c.Duration;
        }

        // Inside a block, clips that follow each other on one track keep their spacing, so a changed length of the first one
        // pushes the next one of the same block: that push is part of the block's shape, not of its shift
        long[] intra = new long[n];
        for (int i = 0; i < n; i++)
            intra[i] = prev[i] >= 0 && block[prev[i]] == block[i] ? intra[prev[i]] + lengthDelta[prev[i]] : 0;

        // Blocks are worked through from the front of the timeline
        int[] order = new int[members.Count];
        int[] blockStart = new int[members.Count];
        for (int b = 0; b < members.Count; b++)
        {
            order[b] = b;
            int min = int.MaxValue;
            foreach (int i in members[b])
                min = Math.Min(min, universe[i].Start);
            blockStart[b] = min;
        }
        Array.Sort(order, (x, y) =>
        {
            int cmp = blockStart[x].CompareTo(blockStart[y]);
            return cmp != 0 ? cmp : x.CompareTo(y);
        });

        // shift[i] = how far clip i moves. One shift per block (plus the intra-block part), found by sweeping the blocks
        // until nothing changes: a block's shift depends on the clips in front of its members, which can belong to blocks
        // further down the sweep order when blocks interleave across tracks.
        long[] shift = new long[n];
        bool settled = false;
        int maxPasses = members.Count + 4;
        for (int pass = 0; pass < maxPasses && !settled; pass++)
        {
            settled = true;
            foreach (int b in order)
            {
                long best = long.MinValue;
                foreach (int i in members[b])
                {
                    int p = prev[i];
                    if (p < 0 || block[p] == block[i])
                        continue; // nothing in front, or its neighbour moves with it

                    long required;
                    if (gap is int g && isSelected[i] && isSelected[p])
                        required = (long)universe[p].Start + shift[p] + duration[p] + g - universe[i].Start;
                    else
                        required = shift[p] + lengthDelta[p]; // keep the space that was there

                    best = Math.Max(best, required - intra[i]);
                }

                if (best == long.MinValue)
                    best = 0; // nothing in front of any member: the block stays where it is

                foreach (int i in members[b])
                {
                    long value = best + intra[i];
                    if (shift[i] != value)
                    {
                        shift[i] = value;
                        settled = false;
                    }
                }
            }
        }

        if (!settled)
            throw ClipErrors.BlocksCannotMove();

        List<(Clip Clip, int Start, int Duration, double Speed)> plan = [];
        for (int i = 0; i < n; i++)
        {
            Clip c = universe[i];
            long newStart = c.Start + shift[i];
            if (newStart < 0 || newStart + duration[i] > Limits.TimelineMaxFrames)
                throw ClipErrors.LayoutOutOfRange();

            double speedNow = c.Speed;
            if (isSelected[i] && CanSlip(c) && duration[i] != c.Duration)
                speedNow = GetSpeedForLength(c, duration[i]); // from the source span, before the length changes

            if (newStart != c.Start || duration[i] != c.Duration || speedNow != c.Speed)
                plan.Add((c, (int)newStart, duration[i], speedNow));
        }

        if (plan.Count == 0)
            return;

        HashSet<Track> touched = [];
        for (int i = 0; i < plan.Count; i++)
        {
            (Clip c, int start, int dur, double newSpeed) = plan[i];
            c.Start = start;
            c.Duration = dur;
            c.Speed = newSpeed;
            touched.Add(c.Track);
        }

        foreach (Track track in touched)
            track.Clips.Sort(static (a, b) => a.Start.CompareTo(b.Start));

        RevalidateTransitions(touched);
    }
}
