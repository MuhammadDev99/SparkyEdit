using System;
using System.Collections.Generic;

namespace SparkyEdit.TimelinePanel.Core;

public partial class ClipOperations : IClipOperations
{
    /// <summary>
    /// What a ripple edit works on: the edited clips (several per track are fine), the tracks that move (only the
    /// tracks of the edited clips) and for each of them the sorted end frames of its edited clips.
    ///
    /// Every edited clip changes its length by the same amount (the "shift"). A clip that sits behind k edited clips of
    /// its own track moves by k * shift, so the clips between two edit points on the same track close up (or open up)
    /// cumulatively, which keeps the gaps between the edited clips. Tracks without an edited clip are never touched.
    /// </summary>
    private sealed class RippleModel
    {
        public readonly List<Clip> Edited = [];
        public readonly HashSet<Clip> EditedSet = [];
        public readonly Dictionary<Track, List<int>> EndsByTrack = [];
        public readonly List<Track> Tracks = [];

        /// <summary>
        /// Every track that can have a moving clip: the tracks of the edited clips plus (with block sync) the tracks of
        /// linked / grouped partners that are pulled along. Equal to <see cref="Tracks"/> without block sync.
        /// </summary>
        public readonly List<Track> AllTracks = [];

        /// <summary>
        /// Block sync only: for every NOT edited clip of a linked / grouped block that moves, how many edit points it moves
        /// with, so the whole block moves by the same distance and keeps its sync. Null when nothing is pulled along.
        /// </summary>
        public Dictionary<Clip, int>? BlockMultiplier;

        /// <summary>
        /// Sync-locked tracks without an edited clip that ripple along (see <see cref="AddSyncLockedFollowers"/>). Their
        /// clips behind the first edit point move like the clips of an edited track, but they are overwritten rather
        /// than stopped when a moving clip lands on them.
        /// </summary>
        public readonly HashSet<Track> FollowerTracks = [];

        /// <summary>How many edit points a clip moves with (0 = it stays where it is).</summary>
        public int MultiplierOf(Track track, Clip clip)
        {
            // An edited clip always follows the edit points of its own track (its own edit comes first)
            if (EditedSet.Contains(clip))
                return CountBefore(track, clip.Start);

            if (BlockMultiplier != null && BlockMultiplier.TryGetValue(clip, out int block))
                return block;

            return EndsByTrack.ContainsKey(track) || FollowerTracks.Contains(track) ? CountBefore(track, clip.Start) : 0;
        }

        /// <summary>How many edit points lie in front of a clip that starts at <paramref name="start"/> on <paramref name="track"/>.</summary>
        public int CountBefore(Track track, int start)
        {
            if (EndsByTrack.TryGetValue(track, out List<int>? own))
                return CountEndsAtOrBefore(own, start);

            int best = 0;
            foreach (List<int> ends in EndsByTrack.Values)
                best = Math.Max(best, CountEndsAtOrBefore(ends, start));
            return best;
        }

        private static int CountEndsAtOrBefore(List<int> ends, int start)
        {
            int n = 0;
            for (int i = 0; i < ends.Count && ends[i] <= start; i++)
                n++;
            return n;
        }
    }

    /// <summary>True for one clip, or for clips that all belong to the same link group (a video clip and its audio).</summary>
    private static bool IsSingleRippleEdit(List<Clip> edited)
    {
        if (edited.Count == 1)
            return true;

        if (edited[0].LinkId is not int link)
            return false;

        for (int i = 1; i < edited.Count; i++)
        {
            if (edited[i].LinkId != link)
                return false;
        }

        return true;
    }

    /// <summary>
    /// Builds the ripple model of a request: EVERY clip on an unlocked track (duplicates ignored) is edited, several per
    /// track are fine. Only the tracks that have an edited clip take part: the clips of every other track (also the
    /// sync-locked ones) are never touched. Returns null when nothing can be edited.
    /// </summary>
    private static RippleModel? BuildRippleModel(IReadOnlyList<Clip> clips, bool syncBlocks = false)
    {
        RippleModel model = new();

        for (int i = 0; i < clips.Count; i++)
        {
            Clip clip = clips[i];
            Track? track = clip.Track;
            if (track == null || track.IsLocked || !model.EditedSet.Add(clip))
                continue;

            model.Edited.Add(clip);
            if (!model.EndsByTrack.TryGetValue(track, out List<int>? ends))
            {
                ends = [];
                model.EndsByTrack[track] = ends;
                model.Tracks.Add(track);
            }
            ends.Add(clip.End);
        }

        if (model.Edited.Count == 0)
            return null;

        foreach (List<int> ends in model.EndsByTrack.Values)
            ends.Sort();

        model.AllTracks.AddRange(model.Tracks);
        if (syncBlocks)
        {
            AddSyncLockedFollowers(model);
            AddBlockMultipliers(model);
        }

        return model;
    }

    /// <summary>
    /// Sync lock: when one of the edited tracks is sync-locked, every other sync-locked, unlocked track ripples along, so
    /// the tracks stay aligned (the same rule as deleting a gap: a sync-locked track ripples every sync-locked track, any
    /// other track only its own). The clips behind the first edit point move by the same amount as on the edited tracks.
    /// Nothing stops them there: a moving clip that lands on another clip overwrites it (see <see cref="CommitRippleResults"/>).
    /// </summary>
    private static void AddSyncLockedFollowers(RippleModel model)
    {
        bool anySyncLocked = false;
        for (int i = 0; i < model.Tracks.Count; i++)
        {
            if (model.Tracks[i].IsSyncLocked)
            {
                anySyncLocked = true;
                break;
            }
        }

        if (!anySyncLocked)
            return;

        foreach (Track track in model.Tracks[0].Timeline.Tracks)
        {
            if (track.IsLocked || !track.IsSyncLocked || model.EndsByTrack.ContainsKey(track))
                continue;

            model.FollowerTracks.Add(track);
            model.AllTracks.Add(track);
        }
    }

    /// <summary>
    /// Keeps linked / grouped clips in sync: a block (clips that share a LinkId or GroupId, directly or through other
    /// clips) in which at least one clip moves moves as a whole, every NOT edited member by the same number of edit points
    /// (the largest of the block, so nothing of it is left behind). That also pulls in the members on tracks without an
    /// edited clip, which a plain ripple never touches. Members on locked tracks stay where they are: nothing can be
    /// done about those, so that block may end up out of sync. Edited clips keep following their own track.
    /// </summary>
    private static void AddBlockMultipliers(RippleModel model)
    {
        Timeline timeline = model.Tracks[0].Timeline;

        List<Clip> linked = [];
        foreach (Track track in timeline.Tracks)
        {
            List<Clip> list = track.Clips;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].LinkId.HasValue || list[i].GroupId.HasValue)
                    linked.Add(list[i]);
            }
        }

        if (linked.Count < 2)
            return;

        Dictionary<Clip, int> blockOf = BuildBlocks(linked);
        Dictionary<int, List<Clip>> blocks = [];
        for (int i = 0; i < linked.Count; i++)
        {
            int root = blockOf[linked[i]];
            if (!blocks.TryGetValue(root, out List<Clip>? members))
                blocks[root] = members = [];
            members.Add(linked[i]);
        }

        foreach (List<Clip> members in blocks.Values)
        {
            if (members.Count < 2)
                continue;

            int push = 0;
            for (int i = 0; i < members.Count; i++)
            {
                Track track = members[i].Track;
                if (track is { IsLocked: false } && (model.EndsByTrack.ContainsKey(track) || model.FollowerTracks.Contains(track)))
                    push = Math.Max(push, model.CountBefore(track, members[i].Start));
            }

            if (push == 0)
                continue;

            for (int i = 0; i < members.Count; i++)
            {
                Clip member = members[i];
                if (member.Track is not { IsLocked: false } track || model.EditedSet.Contains(member))
                    continue;

                (model.BlockMultiplier ??= [])[member] = push;
                if (!model.AllTracks.Contains(track))
                    model.AllTracks.Add(track);
            }
        }
    }

    /// <summary>
    /// How far the head of a clip can be extended (to the left) before it runs out of source media, in timeline
    /// frames. Unlike <see cref="GetHeadMinDelta"/> the clip's start does not matter: a ripple head edit keeps the
    /// clip where it is and pushes everything behind it, so frame 0 is never in the way. Like the other limits it is
    /// only enforced when the asset's native duration is known.
    /// </summary>
    private static int GetHeadExtendMax(Clip clip)
    {
        int nativeDuration = GetAssetNativeDurationFrames(clip.Asset);
        if (nativeDuration > 0 && clip.Speed > 0)
            return Math.Max(0, (int)Math.Floor(clip.SourceIn / clip.Speed));

        return int.MaxValue;
    }

    /// <summary>
    /// How much the timeline content behind the edit points can move: <c>Shrink</c> frames to the left (the edited
    /// clips get shorter), <c>Grow</c> frames to the right (they get longer). Both are magnitudes &gt;= 0.
    ///
    /// With <paramref name="stretch"/> (a rate stretch with ripple) the edited clips keep their source range and change
    /// their speed instead, so they are limited by the speed range rather than by the media; everything else is the same.
    /// </summary>
    private static (int Shrink, int Grow) GetRippleShiftLimits(RippleModel model, ClipEdge edge, bool stretch = false)
    {
        int shrink = int.MaxValue;
        int grow = int.MaxValue;

        // The edited clips themselves: they keep one frame, and they stop at the end of their source media
        for (int i = 0; i < model.Edited.Count; i++)
        {
            Clip c = model.Edited[i];
            if (stretch)
            {
                shrink = Math.Min(shrink, Math.Max(0, c.Duration - GetMinStretchDuration(c)));
                grow = Math.Min(grow, Math.Max(0, GetMaxStretchDuration(c) - c.Duration));
                continue;
            }

            shrink = Math.Min(shrink, Math.Max(0, c.Duration - 1));
            grow = Math.Min(grow, edge == ClipEdge.Tail ? Math.Max(0, GetTailMaxDelta(c)) : GetHeadExtendMax(c));
        }

        // Every track that moves. A clip ends up at Start + shift * k (k = edit points in front of it) and an edited
        // clip also changes its length by shift, so for two neighbours a (before) and b the new gap is
        //   gap + shift * (kb - ka - [a is edited])
        // which only closes when the shift is negative and the factor is positive. The last clip of the track may
        // not leave the timeline.
        for (int t = 0; t < model.AllTracks.Count; t++)
        {
            Track track = model.AllTracks[t];
            List<Clip> list = [.. track.Clips];
            if (list.Count == 0)
                continue;

            // A track without an edited clip (a sync-locked follower, or the track of a linked partner) overwrites what
            // its moving clips land on, so only frame 0 and the end of the timeline limit it
            if (!model.EndsByTrack.ContainsKey(track))
            {
                for (int k = 0; k < list.Count; k++)
                {
                    int moves = model.MultiplierOf(track, list[k]);
                    if (moves <= 0)
                        continue;

                    shrink = Math.Min(shrink, Math.Max(0, list[k].Start) / moves);
                    grow = Math.Min(grow, Math.Max(0, Limits.TimelineMaxFrames - list[k].End) / moves);
                }

                continue;
            }

            list.Sort(static (x, y) => x.Start.CompareTo(y.Start));

            int prevEnd = 0; // frame 0 is the wall in front of the first clip
            int prevCount = 0;
            int prevEdited = 0;
            int lastEnd = 0;
            int lastFactor = 0;

            for (int k = 0; k < list.Count; k++)
            {
                Clip c = list[k];
                int count = model.MultiplierOf(track, c);
                int factor = count - prevCount - prevEdited;
                if (factor > 0)
                    shrink = Math.Min(shrink, Math.Max(0, c.Start - prevEnd) / factor);
                else if (factor < 0)
                    grow = Math.Min(grow, Math.Max(0, c.Start - prevEnd) / -factor); // a block member moves toward a clip that stays

                bool isEdited = model.EditedSet.Contains(c);
                prevEnd = c.End;
                prevCount = count;
                prevEdited = isEdited ? 1 : 0;

                lastEnd = c.End;
                lastFactor = count + prevEdited;
            }

            if (lastFactor > 0)
                grow = Math.Min(grow, Math.Max(0, Limits.TimelineMaxFrames - lastEnd) / lastFactor);
        }

        if (shrink == int.MaxValue)
            shrink = 0;
        if (grow == int.MaxValue)
            grow = 0;

        return (shrink, grow);
    }

    /// <summary>The shift of the content behind the edit points for a (clamped) edge delta: a Tail delta extends, a Head delta trims.</summary>
    private static int RippleShiftOf(ClipEdge edge, int delta) => edge == ClipEdge.Tail ? delta : -delta;

    /// <summary>
    /// The range of deltas <see cref="RippleEdit"/> applies exactly as requested. Same sign convention as
    /// <see cref="Resize"/>: a Head delta &gt; 0 trims the start, a Tail delta &gt; 0 extends the end; the range always
    /// contains 0, so a UI can clamp a live drag to it and be certain the engine honours the committed value.
    ///
    /// A ripple edit changes the length of every edited clip by the same amount and moves everything behind the edit
    /// point by that amount, so the range is limited by:
    ///  - the edited clips: they always keep at least one frame, and a clip cannot be extended past the start / end of
    ///    its source media (only enforced when the asset's native duration is known);
    ///  - the timeline end: the last clip of every track that moves has to stay inside it;
    ///  - the clips of an edited track that move: they cannot be closed up further than the gap in front of them;
    ///  - frame 0 and the end of the timeline for the clips that move along on other tracks (sync-locked tracks and linked /
    ///    grouped partners). Those tracks have no gap limit: a clip that lands on another clip overwrites it.
    /// </summary>
    public static (int Min, int Max) GetRippleLimits(IReadOnlyList<Clip> clips, ClipEdge edge)
    {
        ArgumentNullException.ThrowIfNull(clips);

        RippleModel? model = BuildRippleModel(clips, syncBlocks: true);
        if (model == null)
            return (0, 0);

        (int shrink, int grow) = GetRippleShiftLimits(model, edge);

        // Tail: delta == shift. Head: delta == -shift (trimming the head shortens the clip and pulls the rest in)
        return edge == ClipEdge.Tail ? (-shrink, grow) : (-grow, shrink);
    }

    /// <summary>
    /// Every clip a ripple edit by <paramref name="delta"/> changes, with the values it ends up with (the delta is
    /// clamped to <see cref="GetRippleLimits"/>). The edited clips keep their start and get a new length (a head edit
    /// also moves the source in-point, same maths as <see cref="Resize"/>); every clip behind an edit point just
    /// moves by the same amount. A linked / grouped clip that moves takes the rest of its block with it (by the same
    /// amount, on every track), so audio and video stay in sync; members on locked tracks stay. Nothing is written to the clips.
    /// </summary>
    public static List<SlideResult> GetRippleResults(IReadOnlyList<Clip> clips, ClipEdge edge, int delta)
    {
        ArgumentNullException.ThrowIfNull(clips);

        List<SlideResult> results = [];

        RippleModel? model = BuildRippleModel(clips, syncBlocks: true);
        if (model == null)
            return results;

        (int shrink, int grow) = GetRippleShiftLimits(model, edge);
        (int min, int max) = edge == ClipEdge.Tail ? (-shrink, grow) : (-grow, shrink);

        int d = Math.Clamp(delta, min, max);
        if (d == 0)
            return results;

        int shift = RippleShiftOf(edge, d);

        // Every edited clip: it moves with the edit points in front of it (on its own track) and changes its length
        for (int i = 0; i < model.Edited.Count; i++)
        {
            Clip c = model.Edited[i];
            int start = c.Start + shift * model.CountBefore(c.Track, c.Start);

            if (edge == ClipEdge.Tail)
            {
                results.Add(new SlideResult(c, start, c.Duration + d, c.SourceIn));
            }
            else
            {
                int sourceIn = Math.Max(0, c.SourceIn + (int)Math.Round(d * c.Speed));
                results.Add(new SlideResult(c, start, c.Duration - d, sourceIn));
            }
        }

        // Every other clip behind an edit point just moves, and so does every linked / grouped partner of a clip that
        // moves (also on tracks without an edited clip), so a block never loses its sync
        for (int t = 0; t < model.AllTracks.Count; t++)
        {
            Track track = model.AllTracks[t];
            List<Clip> list = track.Clips;
            for (int k = 0; k < list.Count; k++)
            {
                Clip c = list[k];
                if (model.EditedSet.Contains(c))
                    continue;

                int count = model.MultiplierOf(track, c);
                if (count > 0)
                    results.Add(new SlideResult(c, c.Start + shift * count, c.Duration, c.SourceIn));
            }
        }

        return results;
    }

    /// <summary>
    /// Ripple edit: trims or extends one edge of each of <paramref name="clips"/> (every unlocked clip takes part, also
    /// several on the same track) and moves the clips behind each edit point by the same amount, so the gaps between the
    /// clips are kept and nothing is overwritten. Only the tracks of the edited clips are changed; every other track
    /// stays exactly as it is. Same sign convention as <see cref="Resize"/>: a Head delta
    /// &gt; 0 trims the start, a Tail delta &gt; 0 extends the end. The delta is clamped to
    /// <see cref="GetRippleLimits"/>.
    /// </summary>
    public void RippleEdit(IReadOnlyList<Clip> clips, ClipEdge edge, int delta)
    {
        using var _ = ChangeTracker.Track(label: "Ripple Edit");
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

        List<SlideResult> results = GetRippleResults(clips, edge, delta);
        if (results.Count == 0)
            return;

        CommitRippleResults(results);
    }

    /// <summary>
    /// Writes ripple results into the clips. The moved clips are taken out of their track and merged back in, which
    /// overwrites (trims, splits or removes) whatever they landed on, the same way <see cref="Resize"/> does when a clip
    /// grows into its neighbour. That only happens on the tracks that ripple along: the edited tracks are limited by
    /// <see cref="GetRippleLimits"/> so nothing overlaps there.
    /// </summary>
    private static void CommitRippleResults(List<SlideResult> results)
    {
        Dictionary<Track, List<Clip>> byTrack = [];
        for (int i = 0; i < results.Count; i++)
        {
            SlideResult r = results[i];
            r.Clip.Start = r.Start;
            r.Clip.Duration = r.Duration;
            r.Clip.SourceIn = r.SourceIn;

            if (!byTrack.TryGetValue(r.Clip.Track, out List<Clip>? list))
                byTrack[r.Clip.Track] = list = [];
            list.Add(r.Clip);
        }

        Timeline timeline = TimelineOperations.ActiveTimeline;
        int[] trackKeys = new int[byTrack.Count];
        Dictionary<Clip, Clip>?[] splitMaps = new Dictionary<Clip, Clip>?[byTrack.Count];

        int index = 0;
        foreach ((Track track, List<Clip> moved) in byTrack)
        {
            moved.Sort(static (a, b) => a.Start.CompareTo(b.Start));

            HashSet<Clip> movedSet = [.. moved];
            track.Clips.RemoveAll(movedSet.Contains);
            MergeMovedTracks(track.Clips, moved.ToArray(), ref splitMaps[index]);

            trackKeys[index] = track.Index;
            index++;
        }

        UpdateTransitionsAfterResize(timeline, trackKeys, index, splitMaps);
    }
}
