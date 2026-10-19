using System;
using System.Collections.Generic;

namespace SparkyEdit.TimelinePanel.Core;

/// <summary>An edit point: the cut between two touching clips on one track (<see cref="Left"/>.End == <see cref="Right"/>.Start).</summary>
public readonly record struct RollingCut(Clip Left, Clip Right);

public partial class ClipOperations : IClipOperations
{
    /// <summary>
    /// The cuts a rolling edit on <paramref name="edge"/> of <paramref name="clips"/> acts on: for a Tail edge the cut
    /// between the clip and the clip touching its end, for a Head edge the cut between the clip touching its start and
    /// the clip. An edge with no touching neighbour (a gap, the end of the track) has no cut to roll and is skipped, and
    /// so are cuts with a clip on a locked track.
    /// </summary>
    public static List<RollingCut> GetRollingCuts(IReadOnlyList<Clip> clips, ClipEdge edge)
    {
        ArgumentNullException.ThrowIfNull(clips);

        List<RollingCut> cuts = [];
        HashSet<(Clip, Clip)> seen = [];

        for (int i = 0; i < clips.Count; i++)
        {
            Clip c = clips[i];
            if (c.Track == null)
                continue;

            List<Clip> list = c.Track.Clips;
            int idx = IndexOfClip(list, c);
            if (idx < 0)
                continue;

            Clip left;
            Clip right;
            if (edge == ClipEdge.Tail)
            {
                if (idx >= list.Count - 1)
                    continue;
                left = c;
                right = list[idx + 1];
            }
            else
            {
                if (idx == 0)
                    continue;
                left = list[idx - 1];
                right = c;
            }

            if (left.End != right.Start || left.Track.IsLocked || right.Track.IsLocked)
                continue;

            if (seen.Add((left, right)))
                cuts.Add(new RollingCut(left, right));
        }

        return cuts;
    }

    /// <summary>
    /// The range of deltas <see cref="RollingEdit"/> applies to all the cuts exactly as requested (positive = the cuts
    /// move to the right). The range always contains 0, so a UI can clamp a live drag to it and be certain the
    /// engine honours the committed value. Moving a cut trims one clip and extends the other: the clip being trimmed
    /// keeps at least one frame, the clip being extended stops at the start / end of its source media (only enforced
    /// when the asset's native duration is known) and at frame 0 / the timeline end. A clip between two rolling cuts
    /// (A|B|C with both cuts moving) is neither trimmed nor extended overall: it just shifts, so only the source media
    /// of its extending edge limits it.
    /// </summary>
    public static (int Min, int Max) GetRollingLimits(IReadOnlyList<RollingCut> cuts)
    {
        ArgumentNullException.ThrowIfNull(cuts);

        if (cuts.Count == 0)
            return (0, 0);

        // Which edges of each clip move with the cuts (a clip's tail is the left side of a cut, its head the right side)
        Dictionary<Clip, (bool Head, bool Tail)> moving = [];
        for (int i = 0; i < cuts.Count; i++)
        {
            moving.TryGetValue(cuts[i].Left, out var l);
            moving[cuts[i].Left] = (l.Head, true);
            moving.TryGetValue(cuts[i].Right, out var r);
            moving[cuts[i].Right] = (true, r.Tail);
        }

        int right = int.MaxValue;
        int left = int.MaxValue;

        foreach (var (clip, edges) in moving)
        {
            // To the right: a tail extends (limited by its source), a head is trimmed - unless the tail moves too
            if (edges.Tail)
                right = Math.Min(right, Math.Max(0, GetTailMaxDelta(clip)));
            else
                right = Math.Min(right, clip.Duration - 1);

            // To the left: a head extends (limited by its source / frame 0), a tail is trimmed - unless the head moves too
            if (edges.Head)
                left = Math.Min(left, Math.Max(0, -GetHeadMinDelta(clip)));
            else
                left = Math.Min(left, clip.Duration - 1);
        }

        return (-Math.Max(0, left), Math.Max(0, right));
    }

    /// <summary>
    /// Every clip a rolling edit by <paramref name="delta"/> changes, with the values it ends up with (the delta is
    /// clamped to <see cref="GetRollingLimits"/>). Nothing is written to the clips.
    /// </summary>
    public static List<SlideResult> GetRollingResults(IReadOnlyList<RollingCut> cuts, int delta)
    {
        ArgumentNullException.ThrowIfNull(cuts);

        List<SlideResult> results = [];
        (int min, int max) = GetRollingLimits(cuts);
        int d = Math.Clamp(delta, min, max);
        if (d == 0)
            return results;

        // A clip can sit in two cuts (its tail in one, its head in the other): the edits add up
        Dictionary<Clip, (int Head, int Tail)> edits = [];

        void Edit(Clip clip, int head, int tail)
        {
            edits.TryGetValue(clip, out var e);
            edits[clip] = (e.Head + head, e.Tail + tail);
        }

        for (int i = 0; i < cuts.Count; i++)
        {
            Edit(cuts[i].Left, head: 0, tail: d);
            Edit(cuts[i].Right, head: d, tail: 0);
        }

        AppendEditedResults(edits, results);
        return results;
    }

    /// <summary>
    /// Rolling edit: moves the cut between two touching clips. <paramref name="edge"/> says which edge of each of
    /// <paramref name="clips"/> is the cut (Tail: the cut at the clip's end, Head: the cut at its start), so the
    /// clips of several tracks (a video clip and its linked audio) can roll their cuts together. The clip on one side
    /// is trimmed by exactly as much as the clip on the other side is extended, so nothing else moves and the track
    /// keeps its length. A positive delta moves the cut to the right.
    /// </summary>
    public void RollingEdit(IReadOnlyList<Clip> clips, ClipEdge edge, int delta)
    {
        using var _ = ChangeTracker.Track(label: "Rolling Edit");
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

        List<RollingCut> cuts = GetRollingCuts(clips, edge);
        if (cuts.Count == 0)
            return;

        List<SlideResult> results = GetRollingResults(cuts, delta);
        if (results.Count == 0)
            return;

        CommitResults(results);
    }
}
