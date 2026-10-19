namespace SparkyEdit.TimelinePanel.Core;

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

public partial class ClipOperations : IClipOperations
{
    /// <summary>
    /// Cuts the clips under the playhead in two ("Add Edit"). When some of them are selected only those are cut;
    /// otherwise every unlocked clip under the playhead on a targeted track is. A cut at a clip's edge is not a cut.
    /// </summary>
    public void SplitAtPlayhead()
    {
        Timeline timeline = TimelineOperations.ActiveTimeline;
        int frame = timeline.PlayheadPosition;

        List<SplitClip> selected = [];
        List<SplitClip> targeted = [];

        ReadOnlySpan<Track> tracks = CollectionsMarshal.AsSpan(timeline.Tracks);
        for (int t = 0; t < tracks.Length; t++)
        {
            Track track = tracks[t];
            if (track.IsLocked)
                continue;

            List<Clip> clips = track.Clips;
            for (int i = 0; i < clips.Count; i++)
            {
                Clip clip = clips[i];
                if (clip.Start >= frame)
                    break; // sorted: nothing further along can contain the playhead
                if (clip.End <= frame)
                    continue;

                SplitClip cut = new(clip, frame);
                if (clip.SelectType != ClipSelectType.None)
                    selected.Add(cut);
                if (track.IsTargeted)
                    targeted.Add(cut);
            }
        }

        List<SplitClip> cuts = selected.Count > 0 ? selected : targeted;
        if (cuts.Count == 0)
            throw ClipErrors.NoClipAtPlayhead(frame);

        Split(cuts);
    }

    /// <summary>
    /// Cuts each clip in two at the given timeline frame. The left piece keeps the clip (its id, its head, its
    /// head transition); the right piece is a new clip that carries the rest, with its source-in advanced by the
    /// cut length. A transition that hung off the clip's tail follows the right piece. Cuts on locked tracks, and
    /// cuts whose frame is not strictly inside the clip, are ignored. Nothing moves and no track ripples.
    ///
    /// A clip's link and group ids stay with its left piece; the right pieces of clips that shared an id share a
    /// new one, so cutting a linked video / audio pair leaves two linked pairs rather than four clips in one link.
    /// </summary>
    public void Split(IReadOnlyList<SplitClip> splits)
    {
        if (splits == null || splits.Count == 0)
            return;

        // 1. Keep the cuts that are legal right now; a clip is cut once
        List<SplitClip> valid = new(splits.Count);
        HashSet<Clip> seen = new(splits.Count);
        for (int i = 0; i < splits.Count; i++)
        {
            SplitClip? split = splits[i];
            Clip? clip = split?.Clip;
            if (split == null || clip == null || clip.Track == null || clip.Track.IsLocked)
                continue;

            if (split.Frame <= clip.Start || split.Frame >= clip.End)
                continue;

            if (!IsClipAlive(clip) || !seen.Add(clip))
                continue;

            valid.Add(split);
        }

        if (valid.Count == 0)
            throw ClipErrors.NothingToSplit();

        Timeline timeline = TimelineOperations.ActiveTimeline;
        if (timeline.ClipCount + valid.Count > Limits.ClipsCount)
            throw ClipErrors.LimitExceeded(Limits.ClipsCount);

        // 2. Apply
        using var _ = ChangeTracker.Track(label: valid.Count > 1 ? "Split Clips" : "Split Clip");

        SplitIdRemap remap = new();
        Dictionary<Track, List<Clip>> rightPieces = [];
        Dictionary<Track, Dictionary<Clip, Clip>> splitMaps = [];

        for (int i = 0; i < valid.Count; i++)
        {
            Clip clip = valid[i].Clip;
            int frame = valid[i].Frame;
            Track track = clip.Track;

            // Both pieces are worked out from the clip as it is now, before it is shortened
            Clip right = Clip.CloneWith(
                clip,
                start: frame,
                duration: clip.End - frame,
                sourceIn: SourceInAfter(clip, frame - clip.Start)
            );
            remap.Apply(right);
            clip.Duration = frame - clip.Start;

            if (!rightPieces.TryGetValue(track, out List<Clip>? pieces))
            {
                pieces = [];
                rightPieces[track] = pieces;
                splitMaps[track] = [];
            }

            pieces.Add(right);
            splitMaps[track][clip] = right;
        }

        foreach ((Track track, List<Clip> pieces) in rightPieces)
        {
            track.Clips.AddRange(pieces);
            track.Clips.Sort(static (a, b) => a.Start.CompareTo(b.Start));
            UpdateTransitionsAfterRippleTrim(track, splitMaps[track]);
        }
    }

    /// <summary>
    /// Source-in of the piece that starts <paramref name="cutDelta"/> timeline frames into the clip. Same rule as
    /// every other cut in the engine (resize, ripple trim, overwrite): the source advances by the cut length times
    /// the speed. Reversal is not taken into account anywhere yet, so it is not here either.
    /// </summary>
    internal static int SourceInAfter(Clip clip, int cutDelta) => clip.SourceIn + (int)Math.Round(cutDelta * clip.Speed);
}

/// <summary>
/// Link / group ids for the right-hand pieces of clips that were cut in two within one operation. Right pieces of
/// clips that shared an id share one new id, so the pieces on each side of the cut stay linked / grouped among
/// themselves and not with the other side.
/// </summary>
internal sealed class SplitIdRemap
{
    private readonly Dictionary<int, int> _links = [];
    private readonly Dictionary<int, int> _groups = [];

    public void Apply(Clip rightPiece)
    {
        if (rightPiece.LinkId is int link)
            rightPiece.LinkId = Map(_links, link);

        if (rightPiece.GroupId is int group)
            rightPiece.GroupId = Map(_groups, group);
    }

    private static int Map(Dictionary<int, int> map, int oldId)
    {
        if (!map.TryGetValue(oldId, out int newId))
        {
            newId = Clip.GenerateNextId();
            map[oldId] = newId;
        }

        return newId;
    }
}
