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
    /// new one, and so do the clips of that link / group that lie wholly right of the cut (captions linked to a cut
    /// audio clip), so the cut leaves a left set and a right set that are not linked to each other.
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
            int cutOffset = frame - clip.Start;
            bool hasRamp = SpeedRamp.TryGetActive(clip, out EffectInstance rampInst);
            int oldRampSpan = hasRamp ? SpeedRamp.GetStoredSourceSpan(rampInst) : 0;

            Clip right = Clip.CloneWith(
                clip,
                start: frame,
                duration: clip.End - frame,
                sourceIn: SourceInAfter(clip, cutOffset)
            );
            remap.Apply(right, frame);
            clip.Duration = cutOffset;

            if (clip.Type == ClipType.Template && clip.Effects != null)
            {
                (ClipEffects? leftFx, ClipEffects? rightFx) = ClipTemplates.SplitEffectsAt(clip.Effects, cutOffset);
                clip.Effects = leftFx;
                right.Effects = rightFx;
            }

            if (hasRamp)
            {
                double baseCut = SpeedRamp.TimelineToBaseFrame(rampInst, cutOffset);
                int leftSpan = Math.Max(1, (int)Math.Round(SpeedRamp.SourceOffsetAt(clip, rampInst, cutOffset)));
                int rightSpan = Math.Max(1, (oldRampSpan > 0 ? oldRampSpan : Math.Max(1, clip.SourceDuration)) - leftSpan);
                SpeedRampTimeline.SetSourceSpan(clip, rampInst.Ref, leftSpan);
                SpeedRampTimeline.SetSourceSpan(right, rampInst.Ref, rightSpan);
                SpeedRampTimeline.ShiftSpeedKeys(right, rampInst.Ref, -(int)Math.Round(baseCut));
            }

            // The selection moves to the right piece: the clone copied it, so without this both halves stay selected
            if (clip.SelectType != ClipSelectType.None)
                clip.SelectType = ClipSelectType.None;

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

        // Clips that were not cut but sit wholly right of the cut (e.g. caption clips linked to a cut audio clip) must
        // follow the right side too, otherwise they stay linked / grouped to the left pieces and the cut is not clean
        remap.MoveClipsRightOfCut(timeline);
    }

    /// <summary>
    /// Called after a drop / move / import has carved existing clips in two (the dropped clip landed in the middle of
    /// them). Each right-hand half is a clone of the clip it was cut from and so still shares its LinkId / GroupId
    /// with the left half, which makes the two sides of the cut move together even though another clip now sits
    /// between them. A cut separates: the right halves (and everything linked to them that starts at or after the
    /// cut) move to one new id per cut, exactly like the Split command does.
    /// </summary>
    internal static void SeparateCarvedHalves(Timeline timeline, IEnumerable<Dictionary<Clip, Clip>?> splitMaps)
    {
        SortedDictionary<int, List<Clip>> rightsByCutFrame = [];
        foreach (Dictionary<Clip, Clip>? map in splitMaps)
        {
            if (map == null)
                continue;

            foreach (Clip right in map.Values)
            {
                if (right.LinkId == null && right.GroupId == null)
                    continue;

                if (!rightsByCutFrame.TryGetValue(right.Start, out List<Clip>? list))
                {
                    list = [];
                    rightsByCutFrame[right.Start] = list;
                }
                list.Add(right);
            }
        }

        // Ascending cut frames, one remap per frame: a clip carved twice in one operation ends up with a different id
        // in every piece instead of its later pieces sharing one new id.
        foreach ((int cutFrame, List<Clip> rights) in rightsByCutFrame)
        {
            SplitIdRemap remap = new();
            for (int i = 0; i < rights.Count; i++)
                remap.Apply(rights[i], cutFrame);

            remap.MoveClipsRightOfCut(timeline);
        }
    }

    /// <summary>
    /// Source-in of the piece that starts <paramref name="cutDelta"/> timeline frames into the clip. Same rule as
    /// every other cut in the engine (resize, ripple trim, overwrite): the source advances by the cut length times
    /// the speed. Reversal is not taken into account anywhere yet, so it is not here either.
    /// </summary>
    internal static int SourceInAfter(Clip clip, int cutDelta) =>
        SpeedRamp.TryGetActive(clip, out EffectInstance inst)
            ? clip.SourceIn + (int)Math.Round(SpeedRamp.SourceOffsetAt(clip, inst, cutDelta))
            : clip.SourceIn + (int)Math.Round(cutDelta * clip.Speed);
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
    private readonly Dictionary<int, int> _linkCutFrame = [];
    private readonly Dictionary<int, int> _groupCutFrame = [];

    /// <summary>Remaps the right piece's ids without recording a cut frame (used by ripple trim / excise, which keep their old behaviour).</summary>
    public void Apply(Clip rightPiece)
    {
        if (rightPiece.LinkId is int link)
            rightPiece.LinkId = Map(_links, null, link, 0);

        if (rightPiece.GroupId is int group)
            rightPiece.GroupId = Map(_groups, null, group, 0);
    }

    public void Apply(Clip rightPiece, int cutFrame)
    {
        if (rightPiece.LinkId is int link)
            rightPiece.LinkId = Map(_links, _linkCutFrame, link, cutFrame);

        if (rightPiece.GroupId is int group)
            rightPiece.GroupId = Map(_groups, _groupCutFrame, group, cutFrame);
    }

    /// <summary>
    /// Finishes the cut for the clips that were not cut themselves (captions sitting in the gaps next to the cut audio).
    /// Everything that shares a link with a cut clip, or a group with such a clip, is split into a left set (keeps the
    /// old ids) and a right set (starts at or after the cut: moves to one new id). A group that spans the cut without
    /// any of its clips crossing it (caption clips are one group for the whole transcript, and the cut usually falls in
    /// a gap between two captions) is split too, otherwise the two sides stay joined through the group.
    /// </summary>
    public void MoveClipsRightOfCut(Timeline timeline)
    {
        if (_linkCutFrame.Count == 0 && _groupCutFrame.Count == 0)
            return;

        List<Track> tracks = timeline.Tracks;

        // 1. Groups of the clips that share a link with a cut clip are part of the cut as well (same frame as that link)
        for (int t = 0; t < tracks.Count; t++)
        {
            List<Clip> clips = tracks[t].Clips;
            for (int i = 0; i < clips.Count; i++)
            {
                Clip clip = clips[i];
                if (clip.LinkId is int link && clip.GroupId is int group
                    && _linkCutFrame.TryGetValue(link, out int frame))
                    _groupCutFrame.TryAdd(group, frame);
            }
        }

        // 2. A group is only split when something of it stays on the left
        HashSet<int> groupHasLeft = [];
        for (int t = 0; t < tracks.Count; t++)
        {
            List<Clip> clips = tracks[t].Clips;
            for (int i = 0; i < clips.Count; i++)
            {
                if (clips[i].GroupId is int group
                    && _groupCutFrame.TryGetValue(group, out int frame)
                    && clips[i].Start < frame)
                    groupHasLeft.Add(group);
            }
        }

        // 3. Everything that starts at or after the cut moves to the new ids
        for (int t = 0; t < tracks.Count; t++)
        {
            List<Clip> clips = tracks[t].Clips;
            for (int i = 0; i < clips.Count; i++)
            {
                Clip clip = clips[i];

                if (clip.LinkId is int link
                    && _links.TryGetValue(link, out int newLink)
                    && _linkCutFrame.TryGetValue(link, out int linkFrame)
                    && clip.Start >= linkFrame)
                    clip.LinkId = newLink;

                if (clip.GroupId is int group
                    && _groupCutFrame.TryGetValue(group, out int groupFrame)
                    && clip.Start >= groupFrame
                    && groupHasLeft.Contains(group))
                    clip.GroupId = Map(_groups, _groupCutFrame, group, groupFrame);
            }
        }
    }

    private static int Map(Dictionary<int, int> map, Dictionary<int, int>? frames, int oldId, int cutFrame)
    {
        if (!map.TryGetValue(oldId, out int newId))
        {
            newId = Clip.GenerateNextId();
            map[oldId] = newId;
            frames?.TryAdd(oldId, cutFrame);
        }

        return newId;
    }
}
