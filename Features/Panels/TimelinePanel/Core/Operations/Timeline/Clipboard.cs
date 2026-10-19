using SparkyEdit.AssetPanel;
using System;
using System.Collections.Generic;

namespace SparkyEdit.TimelinePanel.Core;

internal static class TimelineClipboard
{
    internal readonly record struct ClipEntry(
        int TrackIndex,
        int Offset,
        int Duration,
        ClipType Type,
        Asset? Asset,
        LabelColor? Color,
        double Speed,
        bool IsReversed,
        int SourceIn,
        bool IsEnabled,
        int? LinkId,
        int? GroupId,
        bool FxEnabled,
        ClipEffects? Effects
    );

    internal readonly record struct TransitionEntry(
        TransitionType Type,
        Asset Asset,
        int LeftIndex,
        int RightIndex,
        int LeftDuration,
        int RightDuration
    );

    internal sealed record Snapshot(ClipEntry[] Clips, TransitionEntry[] Transitions);

    internal static Snapshot? Current;
}

public partial class TimelineOperations
{
    public void Copy()
    {
        TimelineClipboard.Snapshot? snapshot = BuildSnapshot(TimelineEditor.Clips.GetSelected(), out _);
        if (snapshot != null)
            TimelineClipboard.Current = snapshot;
    }

    /// <summary>
    /// Alt-drag: copies <paramref name="clips"/> (with their effects and the transitions between them) to
    /// (track + trackDelta, start + frameDelta) as one undo step, and selects the copies. The originals stay untouched.
    /// Does not touch the clipboard or the playhead.
    /// </summary>
    public void DuplicateClips(IReadOnlyList<Clip> clips, int trackDelta, int frameDelta)
    {
        TimelineClipboard.Snapshot? snapshot = BuildSnapshot(clips, out int anchor);
        if (snapshot == null)
            return;

        PasteSnapshot(snapshot, anchor + frameDelta, trackDelta, "Duplicate Clips", movePlayhead: false);
    }

    private static TimelineClipboard.Snapshot? BuildSnapshot(IReadOnlyList<Clip> selected, out int anchor)
    {
        anchor = int.MaxValue;
        if (selected.Count == 0)
            return null;

        anchor = int.MaxValue;
        for (int i = 0; i < selected.Count; i++)
        {
            if (selected[i].Start < anchor)
                anchor = selected[i].Start;
        }

        var clipEntries = new TimelineClipboard.ClipEntry[selected.Count];
        var indexOf = new Dictionary<Clip, int>(selected.Count);
        var tracks = new HashSet<Track>();

        for (int i = 0; i < selected.Count; i++)
        {
            Clip c = selected[i];
            clipEntries[i] = new TimelineClipboard.ClipEntry(
                c.Track.Index,
                c.Start - anchor,
                c.Duration,
                c.Type,
                c.Asset,
                c.Color,
                c.Speed,
                c.IsReversed,
                c.SourceIn,
                c.IsEnabled,
                c.LinkId,
                c.GroupId,
                c.FxEnabled,
                c.Effects
            );

            indexOf[c] = i;
            tracks.Add(c.Track);
        }

        var transitionEntries = new List<TimelineClipboard.TransitionEntry>();
        foreach (Track track in tracks)
        {
            foreach (Transition tr in track.Transitions)
            {
                int left = -1,
                    right = -1;

                bool leftOk = tr.ClipLeft == null || indexOf.TryGetValue(tr.ClipLeft, out left);
                bool rightOk = tr.ClipRight == null || indexOf.TryGetValue(tr.ClipRight, out right);
                if (!leftOk || !rightOk)
                    continue;

                if (tr.ClipLeft == null)
                    left = -1;
                if (tr.ClipRight == null)
                    right = -1;

                transitionEntries.Add(
                    new TimelineClipboard.TransitionEntry(
                        tr.Type,
                        tr.Asset,
                        left,
                        right,
                        tr.LeftDuration,
                        tr.RightDuration
                    )
                );
            }
        }

        return new TimelineClipboard.Snapshot(clipEntries, [.. transitionEntries]);
    }

    public void Paste()
    {
        var snapshot = TimelineClipboard.Current;
        if (snapshot == null || snapshot.Clips.Length == 0)
            return;

        PasteSnapshot(snapshot, ActiveTimeline.PlayheadPosition, 0, "Paste", movePlayhead: true);
    }

    private void PasteSnapshot(
        TimelineClipboard.Snapshot snapshot,
        int origin,
        int trackDelta,
        string label,
        bool movePlayhead
    )
    {
        TimelineClipboard.ClipEntry[] entries = snapshot.Clips;
        Timeline timeline = ActiveTimeline;

        Dictionary<int, int> linkMap = [];
        Dictionary<int, int> groupMap = [];

        List<Clip> clips = new(entries.Length);
        List<int> optionToEntry = new(entries.Length);
        int pasteEnd = origin;

        for (int i = 0; i < entries.Length; i++)
        {
            var e = entries[i];
            int trackIndex = e.TrackIndex + trackDelta;
            if (trackIndex < 0 || trackIndex >= Limits.TrackCount)
                continue;

            Track track = timeline.EnsureTrackExists(trackIndex);
            if (track.IsLocked)
                continue;

            int start = origin + e.Offset;
            int end = start + e.Duration;
            if (end > Limits.TimelineMaxFrames)
                continue;

            clips.Add(
                new Clip
                {
                    TrackIndex = trackIndex,
                    Type = e.Type,
                    Start = start,
                    Duration = e.Duration,
                    Asset = e.Asset,
                    Color = e.Color,
                    Speed = e.Speed,
                    IsReversed = e.IsReversed,
                    SourceIn = e.SourceIn,
                    IsEnabled = e.IsEnabled,
                    LinkId = Remap(linkMap, e.LinkId),
                    GroupId = Remap(groupMap, e.GroupId),
                    FxEnabled = e.FxEnabled,
                    Effects = e.Effects,
                }
            );
            optionToEntry.Add(i);

            if (end > pasteEnd)
                pasteEnd = end;
        }

        if (clips.Count == 0)
            throw ClipErrors.NothingPasted();

        using var _ = ChangeTracker.Track(label: label);

        TimelineEditor.Clips.Deselect();
        TimelineEditor.Clips.Add(clips);
        IReadOnlyList<Clip> created = clips;

        Clip?[] byEntry = new Clip?[entries.Length];
        List<SelectClip> selects = new(created.Count);
        for (int k = 0; k < created.Count; k++)
        {
            if (!ClipOperations.IsClipAlive(created[k]))
                continue;
            byEntry[optionToEntry[k]] = created[k];
            selects.Add(new SelectClip(created[k], ClipSelectType.Full));
        }
        TimelineEditor.Clips.Select(selects);

        PasteTransitions(snapshot.Transitions, byEntry);

        if (movePlayhead)
            timeline.PlayheadPosition = pasteEnd;
    }

    private static void PasteTransitions(
        TimelineClipboard.TransitionEntry[] entries,
        Clip?[] byEntry
    )
    {
        if (entries.Length == 0)
            return;

        List<Transition> toCreate = new(entries.Length);
        HashSet<Track> touched = [];

        for (int i = 0; i < entries.Length; i++)
        {
            var e = entries[i];

            Clip? left = e.LeftIndex >= 0 ? byEntry[e.LeftIndex] : null;
            Clip? right = e.RightIndex >= 0 ? byEntry[e.RightIndex] : null;

            if (e.LeftIndex >= 0 && left == null)
                continue;
            if (e.RightIndex >= 0 && right == null)
                continue;

            if (e.Type == TransitionType.Between)
            {
                if (left == null || right == null)
                    continue;
                if (left.Track != right.Track || left.End != right.Start)
                    continue;
            }

            int ld = left != null ? Math.Min(e.LeftDuration, left.Duration) : 0;
            int rd = right != null ? Math.Min(e.RightDuration, right.Duration) : 0;
            if (ld + rd <= 0)
                continue;
            if (e.Type == TransitionType.Head && rd <= 0)
                continue;
            if (e.Type == TransitionType.Tail && ld <= 0)
                continue;

            toCreate.Add(
                new Transition
                {
                    Asset = e.Asset,
                    Type = e.Type,
                    ClipLeft = left,
                    ClipRight = right,
                    LeftDuration = ld,
                    RightDuration = rd,
                }
            );

            touched.Add((left ?? right)!.Track);
        }

        if (toCreate.Count == 0)
            return;

        TimelineEditor.Transitions.Add(toCreate);

        foreach (Track track in touched)
        {
            ClipOperations.UpdateTransitionsForTrack(track);
        }
    }

    private static int? Remap(Dictionary<int, int> map, int? oldId)
    {
        if (!oldId.HasValue)
            return null;
        if (!map.TryGetValue(oldId.Value, out int newId))
        {
            newId = Clip.GenerateNextId();
            map[oldId.Value] = newId;
        }
        return newId;
    }
}
