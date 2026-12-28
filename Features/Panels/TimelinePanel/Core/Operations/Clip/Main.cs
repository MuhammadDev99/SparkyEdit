using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

namespace SparkyEdit.TimelinePanel.Core;

public partial class ClipOperations : IClipOperations
{
    public void Insert(IReadOnlyList<Clip> clips, int frame) { }

    public IReadOnlyList<Clip> GetResizableClips(IReadOnlyList<Clip> clips, ClipEdge edge) =>
        PickResizableClips(clips, edge);

    /// <summary>
    /// The one-clip-per-track rule shared by Resize and RateStretch: of the clips on each unlocked track only the
    /// outermost one for the edge (first for Head, last for Tail) can be edited. Static so the static rate stretch
    /// queries (limits / results) apply the very same rule as <see cref="GetResizableClips"/>.
    /// </summary>
    private static IReadOnlyList<Clip> PickResizableClips(IReadOnlyList<Clip> clips, ClipEdge edge)
    {
        if (clips == null || clips.Count == 0)
            return [];

        if (clips.Count == 1)
        {
            var single = clips[0];
            return (single.Track != null && !single.Track.IsLocked) ? [single] : [];
        }

        Dictionary<Track, Clip> candidateByTrack = new(Math.Min(clips.Count, 16));

        for (int i = 0; i < clips.Count; i++)
        {
            Clip clip = clips[i];
            Track track = clip.Track;
            if (track == null || track.IsLocked)
                continue;

            if (!candidateByTrack.TryGetValue(track, out var existing))
            {
                candidateByTrack[track] = clip;
            }
            else
            {
                if (edge == ClipEdge.Head)
                {
                    if (
                        clip.Start < existing.Start
                        || (clip.Start == existing.Start && clip.End < existing.End)
                    )
                    {
                        candidateByTrack[track] = clip;
                    }
                }
                else
                {
                    if (
                        clip.End > existing.End
                        || (clip.End == existing.End && clip.Start > existing.Start)
                    )
                    {
                        candidateByTrack[track] = clip;
                    }
                }
            }
        }

        if (candidateByTrack.Count == 0)
            return [];

        List<Clip> result = new(candidateByTrack.Count);
        foreach (var clip in candidateByTrack.Values)
        {
            result.Add(clip);
        }

        return result;
    }

    public IReadOnlyList<Clip> GetInInterval(IReadOnlyList<Track> tracks, int inFrame, int outFrame)
    {
        if (tracks.Count == 0)
            return [];

        int start = Math.Min(inFrame, outFrame);
        int end = Math.Max(inFrame, outFrame);

        ReadOnlySpan<Track> trackSpan = tracks is List<Track> l
            ? CollectionsMarshal.AsSpan(l)
            : [.. tracks];

        List<Clip> result = [];

        for (int t = 0; t < trackSpan.Length; t++)
        {
            List<Clip> trackClips = trackSpan[t].Clips;
            if (trackClips.Count == 0)
                continue;

            ReadOnlySpan<Clip> clips = CollectionsMarshal.AsSpan(trackClips);

            int low = 0;
            int high = clips.Length - 1;
            int firstIdx = clips.Length;

            while (low <= high)
            {
                int mid = (low + high) >> 1;
                if (clips[mid].End > start)
                {
                    firstIdx = mid;
                    high = mid - 1;
                }
                else
                {
                    low = mid + 1;
                }
            }

            for (int i = firstIdx; i < clips.Length; i++)
            {
                Clip clip = clips[i];
                if (clip.Start > end)
                    break;
                result.Add(clip);
            }
        }

        return result;
    }

    /// <summary>
    /// Selecting (or deselecting) a clip that is linked or grouped does the same for every clip sharing its LinkId or
    /// GroupId. Only whole-clip selection is propagated (edge selections stay on the clip that was picked). The
    /// expanded entries come first, so anything that was asked for explicitly overrides them.
    /// </summary>
    private static IReadOnlyList<SelectClip> ExpandToLinkedAndGrouped(IReadOnlyList<SelectClip> selects)
    {
        HashSet<int>? links = null;
        HashSet<int>? groups = null;
        for (int i = 0; i < selects.Count; i++)
        {
            var item = selects[i];
            if (item.SelectType != ClipSelectType.Full && item.SelectType != ClipSelectType.None)
                continue;

            if (item.Clip.LinkId is int link)
                (links ??= []).Add(link);
            if (item.Clip.GroupId is int group)
                (groups ??= []).Add(group);
        }

        if (links == null && groups == null)
            return selects;

        // A link / group id asked for with both Full and None (e.g. "deselect the old selection, select this clip"
        // where both belong to one link): Full wins, so the whole link / group ends up selected
        Dictionary<int, ClipSelectType> linkTypes = [];
        Dictionary<int, ClipSelectType> groupTypes = [];
        for (int i = 0; i < selects.Count; i++)
        {
            var item = selects[i];
            if (item.SelectType != ClipSelectType.Full && item.SelectType != ClipSelectType.None)
                continue;

            if (item.Clip.LinkId is int link)
                { if (!linkTypes.TryGetValue(link, out var lt) || lt == ClipSelectType.None) linkTypes[link] = item.SelectType; }
            if (item.Clip.GroupId is int group)
                { if (!groupTypes.TryGetValue(group, out var gt) || gt == ClipSelectType.None) groupTypes[group] = item.SelectType; }
        }

        List<SelectClip> expanded = [];
        ReadOnlySpan<Track> tracks = CollectionsMarshal.AsSpan(TimelineOperations.ActiveTimeline.Tracks);
        for (int t = 0; t < tracks.Length; t++)
        {
            ReadOnlySpan<Clip> clips = CollectionsMarshal.AsSpan(tracks[t].Clips);
            for (int i = 0; i < clips.Length; i++)
            {
                Clip clip = clips[i];
                if (clip.LinkId is int link && linkTypes.TryGetValue(link, out var byLink))
                    expanded.Add(new SelectClip(clip, byLink));
                else if (clip.GroupId is int group && groupTypes.TryGetValue(group, out var byGroup))
                    expanded.Add(new SelectClip(clip, byGroup));
            }
        }

        for (int i = 0; i < selects.Count; i++)
        {
            var item = selects[i];
            // A deselect of a clip whose link / group is being selected is superseded by the expansion above
            if (item.SelectType == ClipSelectType.None
                && ((item.Clip.LinkId is int l && linkTypes.TryGetValue(l, out var lt) && lt == ClipSelectType.Full)
                    || (item.Clip.GroupId is int g && groupTypes.TryGetValue(g, out var gt) && gt == ClipSelectType.Full)))
                continue;

            expanded.Add(item);
        }
        return expanded;
    }

    public void Select(IReadOnlyList<SelectClip> selects)
    {
        if (selects.Count == 0)
            return;
        SelectLog.Touch();
        using var selectLogScope = SelectLog.Begin("Clips.Select");
        int requested = selects.Count;
        SelectLog.Note(() => $"Clips.Select: {requested} requested");
        using var _ = ChangeTracker.Track(label: "Select Clips");

        using (SelectLog.Begin("Clips.ExpandToLinkedAndGrouped"))
            selects = ExpandToLinkedAndGrouped(selects);
        SelectLog.Note(() => $"Clips.Select: expanded to {selects.Count} (link / group members included)");

        for (int i = 0; i < selects.Count; i++)
        {
            var item = selects[i];

            if (item.Clip.Track.IsLocked && item.SelectType != ClipSelectType.None)
            {
                continue;
            }

            item.Clip.SelectType = item.SelectType;
        }
    }

    public void Deselect()
    {
        using var _ = ChangeTracker.Track(label: "Deselect Clips");

        // Walks the tracks directly (same order as GetAll) instead of copying every clip into a temporary list
        Span<Track> tracks = CollectionsMarshal.AsSpan(TimelineOperations.ActiveTimeline.Tracks);
        for (int t = 0; t < tracks.Length; t++)
        {
            Span<Clip> clips = CollectionsMarshal.AsSpan(tracks[t].Clips);
            for (int i = 0; i < clips.Length; i++)
            {
                if (clips[i].SelectType != ClipSelectType.None)
                {
                    clips[i].SelectType = ClipSelectType.None;
                }
            }
        }
    }

    /// <summary>
    /// Selects the topmost clip on targeted, unlocked tracks covering the given frame (or the playhead when null),
    /// expanded to linked and grouped clips (skipping locked tracks), and deselects everything else.
    /// Returns false without opening a ChangeTracker scope if the selection already matches.
    /// </summary>
    public bool SelectAtPlayhead(int? frame = null)
    {
        Timeline timeline = TimelineOperations.ActiveTimeline;
        int targetFrame = frame ?? timeline.PlayheadPosition;
        ReadOnlySpan<Track> tracks = CollectionsMarshal.AsSpan(timeline.Tracks);

        Clip? hit = null;
        for (int t = tracks.Length - 1; t >= 0 && hit == null; t--)
        {
            Track track = tracks[t];
            if (track.IsLocked || !track.IsTargeted)
                continue;

            ReadOnlySpan<Clip> clips = CollectionsMarshal.AsSpan(track.Clips);
            for (int i = 0; i < clips.Length; i++)
            {
                Clip clip = clips[i];
                if (clip.Start > targetFrame)
                    break;
                if (clip.End > targetFrame)
                {
                    hit = clip;
                    break;
                }
            }
        }

        HashSet<Clip> desired = [];
        if (hit != null)
        {
            var expanded = ExpandToLinkedAndGrouped([new SelectClip(hit, ClipSelectType.Full)]);
            for (int i = 0; i < expanded.Count; i++)
            {
                Clip c = expanded[i].Clip;
                if (!c.Track.IsLocked)
                    desired.Add(c);
            }
        }

        bool needsChange = false;
        for (int t = 0; t < tracks.Length && !needsChange; t++)
        {
            ReadOnlySpan<Clip> clips = CollectionsMarshal.AsSpan(tracks[t].Clips);
            for (int i = 0; i < clips.Length; i++)
            {
                Clip c = clips[i];
                ClipSelectType targetType = desired.Contains(c) ? ClipSelectType.Full : ClipSelectType.None;
                if (c.SelectType != targetType)
                {
                    needsChange = true;
                    break;
                }
            }
        }

        if (!needsChange)
            return false;

        using var _ = ChangeTracker.Track(label: "Select Clips");
        for (int t = 0; t < tracks.Length; t++)
        {
            ReadOnlySpan<Clip> clips = CollectionsMarshal.AsSpan(tracks[t].Clips);
            for (int i = 0; i < clips.Length; i++)
            {
                Clip c = clips[i];
                ClipSelectType targetType = desired.Contains(c) ? ClipSelectType.Full : ClipSelectType.None;
                if (c.SelectType != targetType)
                    c.SelectType = targetType;
            }
        }

        return true;
    }

    public IReadOnlyList<Clip> GetSelected()
    {
        // Walks the tracks directly (same order as GetAll) instead of copying every clip into a temporary list
        List<Clip> selected = [];
        ReadOnlySpan<Track> tracks = CollectionsMarshal.AsSpan(TimelineOperations.ActiveTimeline.Tracks);
        for (int t = 0; t < tracks.Length; t++)
        {
            ReadOnlySpan<Clip> clips = CollectionsMarshal.AsSpan(tracks[t].Clips);
            for (int i = 0; i < clips.Length; i++)
            {
                if (clips[i].SelectType != ClipSelectType.None)
                {
                    selected.Add(clips[i]);
                }
            }
        }
        return selected;
    }

    public IReadOnlyList<Clip> GetAll(Timeline? timeline = null)
    {
        Timeline target = timeline ?? TimelineOperations.ActiveTimeline;
        int total = target.ClipCount;

        if (total == 0)
            return [];

        List<Clip> result = new(total);
        CollectionsMarshal.SetCount(result, total);
        Span<Clip> destination = CollectionsMarshal.AsSpan(result);

        Span<Track> tracks = CollectionsMarshal.AsSpan(target.Tracks);
        int offset = 0;

        for (int i = 0; i < tracks.Length; i++)
        {
            List<Clip> trackClips = tracks[i].Clips;
            int count = trackClips.Count;
            if (count == 0)
                continue;

            ReadOnlySpan<Clip> trackSpan = CollectionsMarshal.AsSpan(trackClips);
            trackSpan.CopyTo(destination.Slice(offset, count));
            offset += count;
        }

        return result;
    }

    /// <summary>
    /// Link / Unlink. When every selected clip (on an unlocked track) is already linked, whether to the same link or to different ones,
    /// they are all unlinked; otherwise they all become one new link. Clips on the same track can be linked together.
    /// </summary>
    public void ToggleLink(IReadOnlyList<Clip> clips)
    {
        if (clips.Count < 2)
            return;
        using var _ = ChangeTracker.Track(label: "Link Clips");

        bool anyEditable = false;
        bool allLinked = true;
        for (int i = 0; i < clips.Count; i++)
        {
            if (clips[i].Track.IsLocked)
                continue;

            anyEditable = true;
            if (!clips[i].LinkId.HasValue)
                allLinked = false;
        }

        if (!anyEditable)
            return;

        if (allLinked)
        {
            for (int i = 0; i < clips.Count; i++)
            {
                if (!clips[i].Track.IsLocked)
                    clips[i].LinkId = null;
            }
            return;
        }

        int newLinkId = Clip.GenerateNextId();
        for (int i = 0; i < clips.Count; i++)
        {
            if (!clips[i].Track.IsLocked)
                clips[i].LinkId = newLinkId;
        }
    }

    public void ToggleGroup(IReadOnlyList<Clip> clips)
    {
        if (clips.Count < 2)
            return;
        using var _ = ChangeTracker.Track(label: "Group Clips");

        int? firstGroupId = clips[0].GroupId;
        bool allShareSameGroup = firstGroupId.HasValue;

        if (allShareSameGroup)
        {
            for (int i = 1; i < clips.Count; i++)
            {
                if (clips[i].GroupId != firstGroupId)
                {
                    allShareSameGroup = false;
                    break;
                }
            }
        }

        if (allShareSameGroup)
        {
            for (int i = 0; i < clips.Count; i++)
            {
                if (!clips[i].Track.IsLocked)
                {
                    clips[i].GroupId = null;
                }
            }
            return;
        }

        int newGroupId = Clip.GenerateNextId();
        for (int i = 0; i < clips.Count; i++)
        {
            if (!clips[i].Track.IsLocked)
            {
                clips[i].GroupId = newGroupId;
            }
        }
    }

    public void SetSpeed(IReadOnlyList<SpeedClip> speeds) { }

    /// <summary>Moves the playhead to the next edit point (a clip start or end); does nothing when there is none.</summary>
    public void GoToNext()
    {
        if (FindEditPoint(forward: true) is int frame)
            TimelineEditor.Timeline.SetPlayhead(frame);
    }

    /// <summary>
    /// Moves the playhead to the previous edit point. Frame 0 counts as an edit point, so from the first
    /// clip the playhead returns to the start of the timeline.
    /// </summary>
    public void GoToPrevious()
    {
        if (FindEditPoint(forward: false) is int frame)
            TimelineEditor.Timeline.SetPlayhead(frame);
    }

    /// <summary>
    /// Closest clip edge in the given direction on the targeted tracks (every track when none is targeted).
    /// Locked tracks still count: navigating is not editing.
    /// </summary>
    private static int? FindEditPoint(bool forward)
    {
        Timeline timeline = TimelineOperations.ActiveTimeline;
        int playhead = timeline.PlayheadPosition;
        ReadOnlySpan<Track> tracks = CollectionsMarshal.AsSpan(timeline.Tracks);

        bool anyTargeted = false;
        for (int t = 0; t < tracks.Length; t++)
        {
            if (tracks[t].IsTargeted)
            {
                anyTargeted = true;
                break;
            }
        }

        int best = forward ? int.MaxValue : -1;
        for (int t = 0; t < tracks.Length; t++)
        {
            Track track = tracks[t];
            if (anyTargeted && !track.IsTargeted)
                continue;

            List<Clip> clips = track.Clips;
            for (int i = 0; i < clips.Count; i++)
            {
                Clip c = clips[i];
                if (forward)
                {
                    if (c.Start > playhead && c.Start < best)
                        best = c.Start;
                    if (c.End > playhead && c.End < best)
                        best = c.End;
                }
                else
                {
                    if (c.Start < playhead && c.Start > best)
                        best = c.Start;
                    if (c.End < playhead && c.End > best)
                        best = c.End;
                }
            }
        }

        if (forward)
            return best == int.MaxValue ? null : best;

        if (best < 0 && playhead > 0)
            best = 0;
        return best < 0 ? null : best;
    }

    /// <summary>Sets the label color of the given clips (null = back to the default color for the clip type). Locked tracks are skipped.</summary>
    public void SetColor(IReadOnlyList<Clip> clips, LabelColor? color)
    {
        if (clips.Count == 0)
            return;
        using var _ = ChangeTracker.Track(label: "Label Color");

        for (int i = 0; i < clips.Count; i++)
        {
            Clip clip = clips[i];
            if (clip.Track.IsLocked)
                continue;
            clip.Color = color;
        }
    }

    public void Print()
    {
        Timeline timeline = TimelineOperations.ActiveTimeline;
        var clipSummaries = timeline.Clips.Select(c => new
        {
            c.Id,
            c.Start,
            c.End,
        });
        Utils.PrintJson(clipSummaries);
    }

    public void SetEnabled(IReadOnlyList<Clip> clips, bool isEnabled)
    {
        if (clips.Count == 0)
            return;
        using var _ = ChangeTracker.Track(label: "Enable Clips");

        for (int i = 0; i < clips.Count; i++)
        {
            Clip clip = clips[i];
            if (clip.Track.IsLocked)
                continue;
            clip.IsEnabled = isEnabled;
        }
    }

    public void SetFxEnabled(IReadOnlyList<Clip> clips, bool isEnabled)
    {
        if (clips.Count == 0)
            return;
        using var _ = ChangeTracker.Track(label: "Toggle Effects");
        var rampSpans = SpeedRampTimeline.CaptureSpans(clips);

        for (int i = 0; i < clips.Count; i++)
        {
            Clip clip = clips[i];
            if (clip.Track.IsLocked)
                continue;
            clip.FxEnabled = isEnabled;
        }

        if (rampSpans != null)
            SpeedRampTimeline.SyncDurations(clips, rampSpans);
    }

    public void ToggleViewLockSelected(IReadOnlyList<Clip> clips)
    {
        if (clips.Count == 0)
            return;

        // Any locked: unlock all; else lock all (same rule as Enable). A track lock does not matter: this changes how the viewers treat the clip, not the clip's place or content
        bool anyLocked = false;
        for (int i = 0; i < clips.Count; i++)
        {
            if (clips[i].IsViewLocked)
            {
                anyLocked = true;
                break;
            }
        }

        using var _ = ChangeTracker.Track(label: anyLocked ? "Unlock Clips in Viewers" : "Lock Clips in Viewers");
        for (int i = 0; i < clips.Count; i++)
            clips[i].IsViewLocked = !anyLocked;
    }

    public void ToggleEnableSelected(IReadOnlyList<Clip> clips)
    {
        if (clips.Count == 0)
            return;
        using var _ = ChangeTracker.Track(label: "Enable Clips");

        bool anyEnabled = false;
        for (int i = 0; i < clips.Count; i++)
        {
            Clip clip = clips[i];
            if (!clip.Track.IsLocked && clip.IsEnabled)
            {
                anyEnabled = true;
                break;
            }
        }

        bool targetState = !anyEnabled;

        for (int i = 0; i < clips.Count; i++)
        {
            Clip clip = clips[i];
            if (clip.Track.IsLocked)
                continue;
            clip.IsEnabled = targetState;
        }
    }
}
