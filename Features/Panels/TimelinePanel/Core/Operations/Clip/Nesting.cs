using SparkyEdit.AssetPanel;
using System;
using System.Collections.Generic;
using System.Linq;
using AssetCore = SparkyEdit.AssetPanel.Core;

namespace SparkyEdit.TimelinePanel.Core;

/// <summary>
/// Nesting: clips become ONE sequence clip that plays a sequence (a timeline stored as a <see cref="SequenceAsset"/> in the
/// asset panel), and a sequence clip can be turned back into the clips it plays.
///
/// Every clip that plays a sequence shares the same asset (and so the same timeline): copy / paste and duplicate keep
/// sharing it, a change to the sequence shows everywhere. <see cref="MakeSequencesUnique"/> gives clips their own copy.
/// </summary>
public partial class ClipOperations : IClipOperations
{
    // =====================================================================
    // Nest
    // =====================================================================

    public Clip Nest(IReadOnlyList<Clip> clips)
    {
        using var _ = ChangeTracker.Track(label: "Nest Clips");
        ArgumentNullException.ThrowIfNull(clips);

        Timeline timeline = TimelineOperations.ActiveTimeline;

        List<Clip> source = [];
        HashSet<Clip> sourceSet = [];
        for (int i = 0; i < clips.Count; i++)
        {
            Clip clip = clips[i];
            if (clip.Track == null || clip.Track.IsLocked || !ReferenceEquals(clip.Track.Timeline, timeline))
                continue;
            if (sourceSet.Add(clip))
                source.Add(clip);
        }

        if (source.Count == 0)
            throw ClipErrors.AllClipsLocked();

        int minStart = int.MaxValue;
        int maxEnd = int.MinValue;
        int minTrack = int.MaxValue;
        foreach (Clip clip in source)
        {
            minStart = Math.Min(minStart, clip.Start);
            maxEnd = Math.Max(maxEnd, clip.End);
            minTrack = Math.Min(minTrack, clip.Track.Index);
        }

        if (maxEnd <= minStart)
            throw ClipErrors.NestBlocked();

        // The sequence clip is one clip: it goes on the lowest track (from the lowest clip up) where it fits
        int targetTrack = FindFreeTrack(timeline, minTrack, minStart, maxEnd, sourceSet);

        // ---- the new sequence ----
        string name = NextSequenceName();
        var inner = new Timeline { Name = name, FrameRate = timeline.FrameRate, Width = timeline.Width, Height = timeline.Height, SampleRate = timeline.SampleRate };
        Dictionary<Clip, Clip> copies = [];

        // A link / group that only one nested clip belongs to would be a marker of nothing
        Dictionary<int, int> linkCounts = [];
        Dictionary<int, int> groupCounts = [];
        foreach (Clip clip in source)
        {
            if (clip.LinkId is int link)
                linkCounts[link] = linkCounts.GetValueOrDefault(link) + 1;
            if (clip.GroupId is int group)
                groupCounts[group] = groupCounts.GetValueOrDefault(group) + 1;
        }

        foreach (Clip clip in source)
        {
            Track innerTrack = inner.EnsureTrackExists(clip.Track.Index - minTrack);
            var copy = new Clip
            {
                Type = clip.Type,
                Track = innerTrack,
                Start = clip.Start - minStart,
                Duration = clip.Duration,
                Asset = clip.Asset,
                Speed = clip.Speed,
                IsReversed = clip.IsReversed,
                SourceIn = clip.SourceIn,
                Color = clip.Color,
                IsEnabled = clip.IsEnabled,
                FxEnabled = clip.FxEnabled,
                Effects = clip.Effects,
                LinkId = clip.LinkId is int l && linkCounts[l] > 1 ? l : null,
                GroupId = clip.GroupId is int g && groupCounts[g] > 1 ? g : null,
            };
            innerTrack.Clips.Add(copy);
            copies[clip] = copy;
        }
        foreach (Track track in inner.Tracks)
            track.Clips.Sort(static (a, b) => a.Start.CompareTo(b.Start));

        // Transitions whose clips all go along go along too
        HashSet<Track> seenTracks = [];
        foreach (Clip clip in source)
        {
            if (!seenTracks.Add(clip.Track))
                continue;
            foreach (Transition tr in clip.Track.Transitions)
            {
                Clip? left = null;
                Clip? right = null;
                bool ok = (tr.ClipLeft == null || copies.TryGetValue(tr.ClipLeft, out left))
                    && (tr.ClipRight == null || copies.TryGetValue(tr.ClipRight, out right))
                    && (tr.ClipLeft != null || tr.ClipRight != null);
                if (!ok)
                    continue;

                Track target = (left ?? right)!.Track;
                target.Transitions.Add(new Transition
                {
                    Asset = tr.Asset,
                    Type = tr.Type,
                    ClipLeft = left,
                    ClipRight = right,
                    LeftDuration = tr.LeftDuration,
                    RightDuration = tr.RightDuration,
                });
            }
        }

        var asset = new SequenceAsset { Name = name, Timeline = inner };
        TimelineEditor.Timeline.Add(inner);
        AssetCore.Instance.Add(asset);

        // ---- swap the clips for the sequence clip ----
        TimelineEditor.Clips.Delete(source);

        var nested = new Clip
        {
            Type = ClipType.Sequence,
            TrackIndex = targetTrack,
            Start = minStart,
            Duration = maxEnd - minStart,
            Asset = asset,
        };
        TimelineEditor.Clips.Deselect();
        TimelineEditor.Clips.Add([nested]);
        TimelineEditor.Clips.Select([new SelectClip(nested, ClipSelectType.Full)]);
        return nested;
    }

    /// <summary>The lowest unlocked track from <paramref name="firstTrack"/> up with nothing in [start, end) except the clips in <paramref name="ignore"/>.</summary>
    private static int FindFreeTrack(Timeline timeline, int firstTrack, int start, int end, HashSet<Clip> ignore)
    {
        for (int index = firstTrack; index < Limits.TrackCount; index++)
        {
            if (index >= timeline.Tracks.Count)
                return index; // a track that does not exist yet is empty

            Track track = timeline.Tracks[index];
            if (track.IsLocked)
                continue;

            bool free = true;
            foreach (Clip other in track.Clips)
            {
                if (other.Start < end && other.End > start && !ignore.Contains(other))
                {
                    free = false;
                    break;
                }
            }
            if (free)
                return index;
        }

        throw ClipErrors.NestBlocked();
    }

    /// <summary>"Sequence 2", "Sequence 3" ... the first name no sequence asset or timeline uses yet.</summary>
    private static string NextSequenceName()
    {
        HashSet<string> used = new(StringComparer.OrdinalIgnoreCase);
        foreach (SequenceAsset s in AssetCore.Instance.GetProjectItems().Sequences)
            used.Add(s.Name);
        foreach (Timeline t in TimelineEditor.Timeline.GetAll())
            used.Add(t.Name);

        for (int n = 1; ; n++)
        {
            string name = $"Sequence {n}";
            if (!used.Contains(name))
                return name;
        }
    }

    // =====================================================================
    // Unnest
    // =====================================================================

    /// <summary>One clip of the sequence, placed on the outer timeline.</summary>
    private sealed record UnnestPiece(Clip Source, Clip Created, int Level);

    public IReadOnlyList<Clip> UnNest(IReadOnlyList<Clip> clips)
    {
        using var _ = ChangeTracker.Track(label: "Unnest Sequence");
        ArgumentNullException.ThrowIfNull(clips);

        Timeline timeline = TimelineOperations.ActiveTimeline;

        List<Clip> targets = [];
        HashSet<Clip> seen = [];
        for (int i = 0; i < clips.Count; i++)
        {
            Clip clip = clips[i];
            if (clip.Type != ClipType.Sequence || clip.Asset is not SequenceAsset)
                continue;
            if (clip.Track == null || clip.Track.IsLocked || !ReferenceEquals(clip.Track.Timeline, timeline))
                continue;
            if (seen.Add(clip))
                targets.Add(clip);
        }

        if (targets.Count == 0)
            throw ClipErrors.NoSequenceClips();

        targets.Sort(static (a, b) => a.Start.CompareTo(b.Start));

        List<Clip> created = [];
        foreach (Clip target in targets)
            created.AddRange(UnNestOne(timeline, target));

        TimelineEditor.Clips.Deselect();
        if (created.Count > 0)
        {
            List<SelectClip> selects = [.. created.Select(c => new SelectClip(c, ClipSelectType.Full))];
            TimelineEditor.Clips.Select(selects);
        }
        return created;
    }

    private static List<Clip> UnNestOne(Timeline timeline, Clip sequenceClip)
    {
        var asset = (SequenceAsset)sequenceClip.Asset!;
        if (sequenceClip.IsReversed)
            throw ClipErrors.UnnestReversed();
        if (asset.Contains(timeline))
            throw ClipErrors.SequenceInsideItself();

        Timeline inner = asset.Timeline;
        int baseTrack = sequenceClip.Track.Index;
        double speed = sequenceClip.Speed > 0.0 ? sequenceClip.Speed : 1.0;

        // The part of the sequence the clip shows (inner frames)
        int lo = sequenceClip.SourceIn;
        int hi = sequenceClip.SourceIn + Math.Max(1, (int)Math.Round(sequenceClip.Duration * speed));

        // New links / groups: the sequence may still be used by other clips, which keep theirs
        Dictionary<int, int> links = [];
        Dictionary<int, int> groups = [];
        static int Remap(Dictionary<int, int> map, int old)
        {
            if (!map.TryGetValue(old, out int id))
                map[old] = id = Clip.GenerateNextId();
            return id;
        }

        List<UnnestPiece> pieces = [];
        Dictionary<Clip, Clip> created = [];
        int maxLevel = 0;
        foreach (Track innerTrack in inner.Tracks)
        {
            foreach (Clip ic in innerTrack.Clips)
            {
                int s = Math.Max(ic.Start, lo);
                int e = Math.Min(ic.End, hi);
                if (e <= s)
                    continue;

                int outerStart = sequenceClip.Start + (int)Math.Round((s - lo) / speed);
                int outerEnd = Math.Min(sequenceClip.End, sequenceClip.Start + (int)Math.Round((e - lo) / speed));
                int duration = Math.Max(1, outerEnd - outerStart);

                int level = innerTrack.Index;
                if (baseTrack + level >= Limits.TrackCount)
                    throw ClipErrors.UnnestOutOfTracks();
                maxLevel = Math.Max(maxLevel, level);

                var clip = new Clip
                {
                    Type = ic.Type,
                    TrackIndex = baseTrack + level,
                    Start = outerStart,
                    Duration = duration,
                    Asset = ic.Asset,
                    Speed = ic.Speed * speed,
                    IsReversed = ic.IsReversed,
                    SourceIn = ic.SourceIn + (int)Math.Round((s - ic.Start) * ic.Speed),
                    Color = ic.Color,
                    IsEnabled = ic.IsEnabled && sequenceClip.IsEnabled,
                    FxEnabled = ic.FxEnabled,
                    Effects = ic.Effects,
                    LinkId = ic.LinkId is int l ? Remap(links, l) : null,
                    GroupId = ic.GroupId is int g ? Remap(groups, g) : null,
                };
                pieces.Add(new UnnestPiece(ic, clip, level));
                created[ic] = clip;
            }
        }

        // The sequence clip goes first: its track is the bottom row of the inflated clips
        TimelineEditor.Clips.Delete([sequenceClip]);

        PushClipsUp(timeline, pieces, baseTrack, maxLevel, sequenceClip.Start, sequenceClip.End);

        List<Clip> result = [.. pieces.Select(p => p.Created)];
        if (result.Count == 0)
            return result;

        TimelineEditor.Clips.Add(result);

        // Transitions inside the sequence come along when every clip they touch is still there
        HashSet<Track> touched = [];
        foreach (Track innerTrack in inner.Tracks)
        {
            foreach (Transition tr in innerTrack.Transitions)
            {
                Clip? left = null;
                Clip? right = null;
                bool ok = (tr.ClipLeft == null || created.TryGetValue(tr.ClipLeft, out left))
                    && (tr.ClipRight == null || created.TryGetValue(tr.ClipRight, out right))
                    && (tr.ClipLeft != null || tr.ClipRight != null);
                if (!ok || !ClipOperations.IsClipAlive(left ?? right))
                    continue;

                Track track = (left ?? right)!.Track;
                track.Transitions.Add(new Transition
                {
                    Asset = tr.Asset,
                    Type = tr.Type,
                    ClipLeft = left,
                    ClipRight = right,
                    LeftDuration = Math.Max(0, (int)Math.Round(tr.LeftDuration / speed)),
                    RightDuration = Math.Max(0, (int)Math.Round(tr.RightDuration / speed)),
                });
                touched.Add(track);
            }
        }
        if (touched.Count > 0)
            RevalidateTransitions(touched);

        return result;
    }

    /// <summary>
    /// Makes room for the inflating clips: rows baseTrack .. baseTrack + maxLevel are taken from <paramref name="start"/> to
    /// <paramref name="end"/>. Clips on the rows above the first one that would overlap an inflated clip are pushed up to
    /// the nearest track with room, keeping their time. Clips joined by a transition move together.
    /// </summary>
    private static void PushClipsUp(Timeline timeline, List<UnnestPiece> pieces, int baseTrack, int maxLevel, int start, int end)
    {
        if (maxLevel == 0 || pieces.Count == 0)
            return;

        // What the inflated clips take, per track
        Dictionary<int, List<Clip>> planned = [];
        foreach (UnnestPiece p in pieces)
        {
            int index = baseTrack + p.Level;
            if (!planned.TryGetValue(index, out List<Clip>? list))
                planned[index] = list = [];
            list.Add(p.Created);
        }

        bool Overlaps(Clip existing, int index)
        {
            if (!planned.TryGetValue(index, out List<Clip>? list))
                return false;
            foreach (Clip c in list)
            {
                if (existing.Start < c.End && existing.End > c.Start)
                    return true;
            }
            return false;
        }

        // Existing clips in the way, with the clips they are tied to by transitions
        List<List<Clip>> chains = [];
        HashSet<Clip> assigned = [];
        for (int index = baseTrack + 1; index <= baseTrack + maxLevel && index < timeline.Tracks.Count; index++)
        {
            Track track = timeline.Tracks[index];
            foreach (Clip existing in track.Clips)
            {
                if (assigned.Contains(existing) || !Overlaps(existing, index))
                    continue;

                List<Clip> chain = [];
                Queue<Clip> queue = new();
                queue.Enqueue(existing);
                assigned.Add(existing);
                while (queue.Count > 0)
                {
                    Clip c = queue.Dequeue();
                    chain.Add(c);
                    foreach (Transition tr in c.Track.Transitions)
                    {
                        Clip? other = ReferenceEquals(tr.ClipLeft, c) ? tr.ClipRight : ReferenceEquals(tr.ClipRight, c) ? tr.ClipLeft : null;
                        if (other != null && assigned.Add(other))
                            queue.Enqueue(other);
                    }
                }
                chains.Add(chain);
            }
        }

        if (chains.Count == 0)
            return;

        // Highest first, so the clips above keep their order
        chains.Sort(static (a, b) => b[0].Track.Index.CompareTo(a[0].Track.Index));

        foreach (List<Clip> chain in chains)
        {
            int from = chain[0].Track.Index;
            int destination = -1;
            for (int index = from + maxLevel; index < Limits.TrackCount; index++)
            {
                if (index < timeline.Tracks.Count && timeline.Tracks[index].IsLocked)
                    continue;
                if (index <= baseTrack + maxLevel)
                    continue;

                bool free = true;
                if (index < timeline.Tracks.Count)
                {
                    foreach (Clip c in chain)
                    {
                        foreach (Clip other in timeline.Tracks[index].Clips)
                        {
                            if (c.Start < other.End && c.End > other.Start)
                            {
                                free = false;
                                break;
                            }
                        }
                        if (!free)
                            break;
                    }
                }
                if (free)
                {
                    destination = index;
                    break;
                }
            }

            if (destination < 0)
                throw ClipErrors.UnnestOutOfTracks();

            Track source = chain[0].Track;
            Track target = timeline.EnsureTrackExists(destination);
            foreach (Clip c in chain)
            {
                source.Clips.Remove(c);
                c.Track = target;
                target.Clips.Add(c);
            }
            foreach (Transition tr in source.Transitions.ToList())
            {
                Clip? one = tr.ClipLeft ?? tr.ClipRight;
                if (one != null && ReferenceEquals(one.Track, target))
                {
                    source.Transitions.Remove(tr);
                    target.Transitions.Add(tr);
                }
            }
            target.Clips.Sort(static (a, b) => a.Start.CompareTo(b.Start));
            target.Transitions.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        }
    }

    // =====================================================================
    // Make unique
    // =====================================================================

    /// <summary>How many clips play each sequence, over every timeline of the project.</summary>
    private static Dictionary<SequenceAsset, int> CountSequenceUsers()
    {
        Dictionary<SequenceAsset, int> counts = [];
        foreach (Timeline t in TimelineEditor.Timeline.GetAll())
        {
            foreach (Clip c in t.Clips)
            {
                if (c.Asset is SequenceAsset s)
                    counts[s] = counts.GetValueOrDefault(s) + 1;
            }
        }
        return counts;
    }

    public bool CanMakeSequencesUnique(IReadOnlyList<Clip> clips)
    {
        ArgumentNullException.ThrowIfNull(clips);

        Dictionary<SequenceAsset, int>? counts = null;
        for (int i = 0; i < clips.Count; i++)
        {
            Clip clip = clips[i];
            if (clip.Type != ClipType.Sequence || clip.Asset is not SequenceAsset s || clip.Track == null || clip.Track.IsLocked)
                continue;

            counts ??= CountSequenceUsers();
            if (counts.GetValueOrDefault(s) > 1)
                return true;
        }
        return false;
    }

    public void MakeSequencesUnique(IReadOnlyList<Clip> clips)
    {
        using var _ = ChangeTracker.Track(label: "Make Sequence Unique");
        ArgumentNullException.ThrowIfNull(clips);

        Dictionary<SequenceAsset, int> counts = CountSequenceUsers();

        // The selected clips per sequence, only for sequences that more than one clip plays
        Dictionary<SequenceAsset, List<Clip>> groups = [];
        for (int i = 0; i < clips.Count; i++)
        {
            Clip clip = clips[i];
            if (clip.Type != ClipType.Sequence || clip.Asset is not SequenceAsset s || clip.Track == null || clip.Track.IsLocked)
                continue;
            if (counts.GetValueOrDefault(s) < 2)
                continue;

            if (!groups.TryGetValue(s, out List<Clip>? list))
                groups[s] = list = [];
            if (!list.Contains(clip))
                list.Add(clip);
        }

        if (groups.Count == 0)
            throw ClipErrors.NothingToMakeUnique();

        foreach ((SequenceAsset original, List<Clip> users) in groups)
        {
            // When every clip that plays the sequence is selected, one of them keeps the original
            int first = users.Count == counts[original] ? 1 : 0;
            for (int i = first; i < users.Count; i++)
            {
                SequenceAsset copy = CopySequence(original);
                users[i].Asset = copy;
            }
        }
    }

    /// <summary>A new sequence asset with its own copy of the timeline. Sequences nested inside it stay shared.</summary>
    private static SequenceAsset CopySequence(SequenceAsset original)
    {
        string name = NextCopyName(original.Name);
        Timeline source = original.Timeline;
        var inner = new Timeline
        {
            Name = name,
            FrameRate = source.FrameRate,
            Width = source.Width,
            Height = source.Height,
            SampleRate = source.SampleRate,
            WorkAreaIn = source.WorkAreaIn,
            WorkAreaOut = source.WorkAreaOut,
        };

        Dictionary<int, int> links = [];
        Dictionary<int, int> groups = [];
        static int Remap(Dictionary<int, int> map, int old)
        {
            if (!map.TryGetValue(old, out int id))
                map[old] = id = Clip.GenerateNextId();
            return id;
        }

        Dictionary<Clip, Clip> copies = [];
        foreach (Track track in source.Tracks)
        {
            Track target = inner.EnsureTrackExists(track.Index);
            target.IsEnabled = track.IsEnabled;
            target.IsLocked = track.IsLocked;
            target.IsTargeted = track.IsTargeted;
            target.IsSyncLocked = track.IsSyncLocked;

            foreach (Clip c in track.Clips)
            {
                var copy = new Clip
                {
                    Type = c.Type,
                    Track = target,
                    Start = c.Start,
                    Duration = c.Duration,
                    Asset = c.Asset,
                    Speed = c.Speed,
                    IsReversed = c.IsReversed,
                    SourceIn = c.SourceIn,
                    Color = c.Color,
                    IsEnabled = c.IsEnabled,
                    FxEnabled = c.FxEnabled,
                    Effects = c.Effects,
                    LinkId = c.LinkId is int l ? Remap(links, l) : null,
                    GroupId = c.GroupId is int g ? Remap(groups, g) : null,
                };
                target.Clips.Add(copy);
                copies[c] = copy;
            }
        }

        foreach (Track track in source.Tracks)
        {
            foreach (Transition tr in track.Transitions)
            {
                Clip? left = null;
                Clip? right = null;
                bool ok = (tr.ClipLeft == null || copies.TryGetValue(tr.ClipLeft, out left))
                    && (tr.ClipRight == null || copies.TryGetValue(tr.ClipRight, out right))
                    && (tr.ClipLeft != null || tr.ClipRight != null);
                if (!ok)
                    continue;

                (left ?? right)!.Track.Transitions.Add(new Transition
                {
                    Asset = tr.Asset,
                    Type = tr.Type,
                    ClipLeft = left,
                    ClipRight = right,
                    LeftDuration = tr.LeftDuration,
                    RightDuration = tr.RightDuration,
                });
            }
        }

        foreach (Marker m in source.Markers)
            inner.Markers.Add(new Marker { Start = m.Start, Name = m.Name, Color = m.Color });

        var asset = new SequenceAsset { Name = name, Timeline = inner };
        TimelineEditor.Timeline.Add(inner);
        AssetCore.Instance.Add(asset);
        return asset;
    }

    /// <summary>"Name (2)", "Name (3)" ... the first one no sequence uses yet (the number of an existing copy is not stacked).</summary>
    private static string NextCopyName(string name)
    {
        string baseName = name;
        int open = name.LastIndexOf(" (", StringComparison.Ordinal);
        if (open > 0 && name.EndsWith(')') && int.TryParse(name.AsSpan(open + 2, name.Length - open - 3), out _))
            baseName = name[..open];

        HashSet<string> used = new(StringComparer.OrdinalIgnoreCase);
        foreach (SequenceAsset s in AssetCore.Instance.GetProjectItems().Sequences)
            used.Add(s.Name);
        foreach (Timeline t in TimelineEditor.Timeline.GetAll())
            used.Add(t.Name);

        for (int n = 2; ; n++)
        {
            string candidate = $"{baseName} ({n})";
            if (!used.Contains(candidate))
                return candidate;
        }
    }
}
