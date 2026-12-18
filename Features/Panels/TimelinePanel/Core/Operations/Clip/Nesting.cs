using SparkyEdit.AssetPanel;
using System;
using System.Collections.Generic;
using System.Linq;
using AssetCore = SparkyEdit.AssetPanel.Core;

namespace SparkyEdit.TimelinePanel.Core;

/// <summary>
/// Nesting: clips become a sequence clip that plays a sequence (a timeline stored as a <see cref="SequenceAsset"/> in the
/// asset panel), and a sequence clip can be turned back into the clips it plays.
///
/// Like a video file with sound, a sequence that has both picture and sound is nested as TWO linked clips: a
/// <see cref="ClipType.Sequence"/> clip (the picture) and a <see cref="ClipType.Audio"/> clip of the same sequence directly under it (the sound).
/// A sequence with only picture or only sound gets just the one clip. A sequence clip is always picture only: only the audio clip plays the sequence's
/// sound (and shows its waveform), so unlinking the two or deleting one never brings the sound back on the other.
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

        // Picture and sound each get a clip of their own (a sequence that only has one of them gets just that clip)
        bool hasVisual = source.Any(static c => c.Type != ClipType.Audio);
        bool hasAudio = source.Any(static c => ContainsAudio(c, 0));

        // The clips go on the lowest tracks (from the lowest clip up) where they fit: the pair as audio track + the video track right above it
        int videoTrack = -1;
        int audioTrack = -1;
        if (hasVisual && hasAudio)
        {
            audioTrack = FindFreePair(timeline, minTrack, minStart, maxEnd, sourceSet);
            videoTrack = audioTrack + 1;
        }
        else if (hasAudio)
        {
            audioTrack = FindFreeTrack(timeline, minTrack, minStart, maxEnd, sourceSet);
        }
        else
        {
            videoTrack = FindFreeTrack(timeline, minTrack, minStart, maxEnd, sourceSet);
        }

        // ---- the new sequence ----
        SequenceAsset asset = BuildSequence(timeline, source, minStart, minTrack);

        // ---- swap the clips for the sequence clip ----
        TimelineEditor.Clips.Delete(source);

        // The picture and the sound share a link, so they select, move and cut together
        int? pairLink = videoTrack >= 0 && audioTrack >= 0 ? Clip.GenerateNextId() : null;
        List<Clip> placed = [];
        Clip? videoClip = null;
        if (videoTrack >= 0)
        {
            videoClip = new Clip
            {
                Type = ClipType.Sequence,
                TrackIndex = videoTrack,
                Start = minStart,
                Duration = maxEnd - minStart,
                Asset = asset,
                LinkId = pairLink,
            };
            placed.Add(videoClip);
        }

        Clip? audioClip = null;
        if (audioTrack >= 0)
        {
            audioClip = new Clip
            {
                Type = ClipType.Audio,
                TrackIndex = audioTrack,
                Start = minStart,
                Duration = maxEnd - minStart,
                Asset = asset,
                LinkId = pairLink,
            };
            placed.Add(audioClip);
        }

        TimelineEditor.Clips.Deselect();
        TimelineEditor.Clips.Add(placed);
        TimelineEditor.Clips.Select([.. placed.Select(c => new SelectClip(c, ClipSelectType.Full))]);
        return videoClip ?? audioClip!;
    }

    // =====================================================================
    // Save to assets
    // =====================================================================

    public EditedClipAsset SaveToAssets(IReadOnlyList<Clip> clips)
    {
        using var _ = ChangeTracker.Track(label: "Save to Assets");
        ArgumentNullException.ThrowIfNull(clips);

        Timeline timeline = TimelineOperations.ActiveTimeline;

        // Unlike Nest nothing is taken away, so clips on locked tracks are fine: they are only read
        List<Clip> source = [];
        HashSet<Clip> sourceSet = [];
        for (int i = 0; i < clips.Count; i++)
        {
            Clip clip = clips[i];
            if (clip.Track == null || !ReferenceEquals(clip.Track.Timeline, timeline))
                continue;
            if (sourceSet.Add(clip))
                source.Add(clip);
        }

        if (source.Count == 0)
            throw ClipErrors.NothingToSave();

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
            throw ClipErrors.NothingToSave();

        // Every call makes a new edited clip (the name is the next free one), saving the same clips twice never replaces the first copy.
        // The timeline, the selection and the clips stay exactly as they are. What is stored is the snapshot of the clips; it is NOT played as a sequence (see EditedClipAsset).
        return (EditedClipAsset)BuildSequence(timeline, source, minStart, minTrack, editedClip: true);
    }

    /// <summary>
    /// Copies <paramref name="source"/> into a brand new sequence (a new timeline, stored as a <see cref="SequenceAsset"/> in the asset panel) and returns it.
    /// The clips keep their relative time (<paramref name="minStart"/> becomes frame 0) and track order (<paramref name="minTrack"/> becomes track 0). Links, groups and the
    /// transitions whose clips all go along are carried over. The source clips are NOT touched: Nest deletes them afterwards, Save to Assets leaves them where they are.
    /// With <paramref name="editedClip"/> the result is an <see cref="EditedClipAsset"/> (named after the clip) instead of a plain sequence.
    /// </summary>
    private static SequenceAsset BuildSequence(Timeline timeline, List<Clip> source, int minStart, int minTrack, bool editedClip = false)
    {
        string name = editedClip ? NextEditedClipName(source) : NextSequenceName();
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
                Look = clip.Look,
                LinkId = clip.LinkId is int l && linkCounts[l] > 1 ? l : null,
                GroupId = clip.GroupId is int g && groupCounts[g] > 1 ? g : null,
            };
            // A shared transform's keys are on the clock of the timeline the clips sit in. The inner timeline starts at frame 0 while these clips came from minStart,
            // so keeping the group would play its movement minStart frames off: the clips leave the group (as they always did) instead of moving at the wrong time.
            copy.SharedTransform = null;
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
                    Settings = tr.Settings,
                });
            }
        }

        SequenceAsset asset = editedClip ? new EditedClipAsset { Name = name, Timeline = inner } : new SequenceAsset { Name = name, Timeline = inner };
        TimelineEditor.Timeline.Add(inner);
        AssetCore.Instance.Add(asset);

        return asset;
    }

    /// <summary>
    /// The name of a new edited clip: the name of the media it was cut from (without its extension) + " (edited)", " (edited 2)" ... the first one no sequence asset or timeline uses yet.
    /// Several clips of different media are called "Edited Clips"; a video and its own sound count as one media.
    /// </summary>
    private static string NextEditedClipName(List<Clip> source)
    {
        // The media the clips play: the picture clips' assets, or the sound clips' assets when there is no picture
        List<Asset> media = [.. source.Where(static c => c.Type != ClipType.Audio && c.Asset != null).Select(static c => c.Asset!).Distinct()];
        if (media.Count == 0)
            media = [.. source.Where(static c => c.Asset != null).Select(static c => c.Asset!).Distinct()];

        string baseName = media.Count switch
        {
            0 => "Edited Clip",
            1 => string.IsNullOrWhiteSpace(media[0].Name) ? "Edited Clip" : System.IO.Path.GetFileNameWithoutExtension(media[0].Name),
            _ => "Edited Clips",
        };
        if (string.IsNullOrWhiteSpace(baseName))
            baseName = "Edited Clip";

        HashSet<string> used = new(StringComparer.OrdinalIgnoreCase);
        foreach (SequenceAsset s in AssetCore.Instance.GetProjectItems().Sequences)
            used.Add(s.Name);
        foreach (Timeline t in TimelineEditor.Timeline.GetAll())
            used.Add(t.Name);

        string name = media.Count > 1 ? baseName : $"{baseName} (edited)";
        for (int n = 2; used.Contains(name); n++)
            name = media.Count > 1 ? $"{baseName} {n}" : $"{baseName} (edited {n})";
        return name;
    }

    /// <summary>True when the clip makes sound: an audio clip, or a sequence clip with sound somewhere inside (<paramref name="depth"/> stops a sequence that contains itself).</summary>
    private static bool ContainsAudio(Clip clip, int depth)
    {
        if (clip.Type == ClipType.Audio)
            return true;
        if (clip.Type != ClipType.Sequence || clip.Asset is not SequenceAsset sequence || depth > 8)
            return false;

        foreach (Clip inner in sequence.Timeline.Clips)
        {
            if (ContainsAudio(inner, depth + 1))
                return true;
        }
        return false;
    }

    /// <summary>The audio clips that carry the sound of <paramref name="videoClip"/>: audio clips of the same sequence that share its link (see <c>AudioPlanBuilder.HasAudioTwin</c>).</summary>
    private static List<Clip> FindAudioTwins(Timeline timeline, Clip videoClip)
    {
        List<Clip> twins = [];
        if (videoClip.Type != ClipType.Sequence || videoClip.Asset is not SequenceAsset sequence || videoClip.LinkId is not int link)
            return twins;

        foreach (Clip other in timeline.Clips)
        {
            if (other.Type == ClipType.Audio && other.LinkId == link && ReferenceEquals(other.Asset, sequence))
                twins.Add(other);
        }
        return twins;
    }

    /// <summary>The sequence clip an audio clip of a sequence is the sound of (null when the audio clip stands alone).</summary>
    private static Clip? FindVideoTwin(Timeline timeline, Clip audioClip)
    {
        if (audioClip.Type != ClipType.Audio || audioClip.Asset is not SequenceAsset sequence || audioClip.Asset is ProjectAsset || audioClip.LinkId is not int link)
            return null;

        foreach (Clip other in timeline.Clips)
        {
            if (other.Type == ClipType.Sequence && other.LinkId == link && ReferenceEquals(other.Asset, sequence))
                return other;
        }
        return null;
    }

    /// <summary>The lowest unlocked track from <paramref name="firstTrack"/> up with nothing in [start, end) except the clips in <paramref name="ignore"/>.</summary>
    private static int FindFreeTrack(Timeline timeline, int firstTrack, int start, int end, HashSet<Clip> ignore)
    {
        for (int index = firstTrack; index < Limits.TrackCount; index++)
        {
            if (IsTrackFree(timeline, index, start, end, ignore))
                return index;
        }

        throw ClipErrors.NestBlocked();
    }

    /// <summary>The lowest track from <paramref name="firstTrack"/> up that is free together with the track right above it (picture over sound). Returns the lower one.</summary>
    private static int FindFreePair(Timeline timeline, int firstTrack, int start, int end, HashSet<Clip> ignore)
    {
        for (int index = firstTrack; index + 1 < Limits.TrackCount; index++)
        {
            if (IsTrackFree(timeline, index, start, end, ignore) && IsTrackFree(timeline, index + 1, start, end, ignore))
                return index;
        }

        throw ClipErrors.NestBlocked();
    }

    /// <summary>An unlocked track with nothing in [start, end) except the clips in <paramref name="ignore"/>. A track that does not exist yet is empty.</summary>
    private static bool IsTrackFree(Timeline timeline, int index, int start, int end, HashSet<Clip> ignore)
    {
        if (index >= timeline.Tracks.Count)
            return true;

        Track track = timeline.Tracks[index];
        if (track.IsLocked)
            return false;

        foreach (Clip other in track.Clips)
        {
            if (other.Start < end && other.End > start && !ignore.Contains(other))
                return false;
        }
        return true;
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
            // The sound of a sequence clip is an audio clip of its own: picking either one of the pair unnests the sequence, and the pair is replaced as a whole.
            // An audio clip of a sequence that has no picture clip is a sequence of its own.
            Clip clip = clips[i];
            if (clip.Type == ClipType.Audio && clip.Asset is SequenceAsset and not ProjectAsset)   // (the sound of a project is not unnested: a project stays one world)
                clip = FindVideoTwin(timeline, clip) ?? clip;
            else if (clip.Type != ClipType.Sequence || clip.Asset is not SequenceAsset)
                continue;

            if (clip.Track == null || clip.Track.IsLocked || !ReferenceEquals(clip.Track.Timeline, timeline))
                continue;
            if (FindAudioTwins(timeline, clip).Any(static twin => twin.Track.IsLocked))
                continue; // the sound could not be taken away, so it would play twice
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

        // The sound of the sequence clip goes with it. The clips inflate upward from the lowest track of the pair, as they were before nesting.
        List<Clip> twins = FindAudioTwins(timeline, sequenceClip);
        int baseTrack = sequenceClip.Track.Index;
        foreach (Clip twin in twins)
            baseTrack = Math.Min(baseTrack, twin.Track.Index);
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
                    Look = ic.Look with { IsEnabled = ic.IsEnabled && sequenceClip.IsEnabled, SharedTransform = null }, // a group of the inner timeline runs on that timeline's clock, not on this one
                    LinkId = ic.LinkId is int l ? Remap(links, l) : null,
                    GroupId = ic.GroupId is int g ? Remap(groups, g) : null,
                };
                pieces.Add(new UnnestPiece(ic, clip, level));
                created[ic] = clip;
            }
        }

        // The sequence clip (and its sound) goes first: its track is the bottom row of the inflated clips
        TimelineEditor.Clips.Delete([sequenceClip, .. twins]);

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
                    Settings = tr.Settings,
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
                // The audio clip that carries the sound of a sequence clip belongs to it: the pair is ONE user of the sequence
                if (c.Asset is SequenceAsset s && FindVideoTwin(t, c) == null)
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

                // Its sound follows (an audio twin of the old sequence would no longer be one, and the sound would play twice)
                foreach (Clip twin in FindAudioTwins(users[i].Track.Timeline, users[i]))
                    twin.Asset = copy;
                users[i].Asset = copy;
            }
        }
    }

    /// <summary>How many clips play <paramref name="text"/>, over every timeline of the project.</summary>
    private static int CountTextUsers(TextAsset text)
    {
        int count = 0;
        foreach (Timeline t in TimelineEditor.Timeline.GetAll())
        {
            foreach (Clip c in t.Clips)
            {
                if (ReferenceEquals(c.Asset, text))
                    count++;
            }
        }
        return count;
    }

    public bool MakeTextUnique(Clip clip)
    {
        ArgumentNullException.ThrowIfNull(clip);
        if (clip.Asset is not TextAsset original || clip.Track == null || clip.Track.IsLocked || CountTextUsers(original) < 2)
            return false;

        using var _ = ChangeTracker.Track(label: "Make Text Unique");
        TextAsset copy = original.Duplicate();
        AssetCore.Instance.Add(copy);
        clip.Asset = copy;
        return true;
    }

    /// <summary>Duplicate in the Assets panel: a new sequence asset with its own copy of the timeline (one undo step).</summary>
    public static SequenceAsset DuplicateSequenceAsset(SequenceAsset original)
    {
        ArgumentNullException.ThrowIfNull(original);
        using var _ = ChangeTracker.Track(label: "Duplicate Sequence");
        return CopySequence(original);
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
                    Look = c.Look, // same timeline clock as the original, so the clip stays in its shared transform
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
                    Settings = tr.Settings,
                });
            }
        }

        foreach (Marker m in source.Markers)
            inner.Markers.Add(new Marker { Start = m.Start, Name = m.Name, Color = m.Color });

        // (a copy of a project is a project: the copy is stored in this file, even when the original is linked to another one)
        // (a copy of an edited clip is an edited clip)
        SequenceAsset asset = original is ProjectAsset ? new ProjectAsset { Name = name, Timeline = inner }
            : original is EditedClipAsset ? new EditedClipAsset { Name = name, Timeline = inner }
            : new SequenceAsset { Name = name, Timeline = inner };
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
