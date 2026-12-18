using System;
using System.Collections.Generic;
using System.Linq;

namespace SparkyEdit.TimelinePanel.Core;

/// <summary>
/// Keeps clip <see cref="Clip.Duration"/>, linked audio/video siblings, and downstream track neighbors in sync
/// whenever <c>fx.speedramp</c> is added, edited, toggled, or removed. Must be called inside <see cref="ChangeTracker.Track"/>.
/// </summary>
internal static class SpeedRampTimeline
{
    /// <summary>True for the effects whose edits can change a clip's speed: the ramp itself, and a Link that may drive it.</summary>
    public static bool Affects(EffectRef fx) =>
        string.Equals(fx.DefId, SpeedRamp.DefId, StringComparison.Ordinal) || string.Equals(fx.DefId, ClipEffects.LinkDefId, StringComparison.Ordinal);

    public static Dictionary<Clip, int>? CaptureSpans(IReadOnlyList<Clip> clips)
    {
        Dictionary<Clip, int>? spans = null;
        for (int i = 0; i < clips.Count; i++)
        {
            Clip clip = clips[i];
            if (SpeedRamp.TryGetInstance(clip.Effects, out EffectInstance inst))
            {
                int span = SpeedRamp.GetStoredSourceSpan(inst);
                if (span > 0)
                {
                    spans ??= [];
                    spans[clip] = span;
                }
            }
        }
        return spans;
    }

    public static void OnAdded(IReadOnlyList<(Clip Clip, int SourceSpan)> added, EffectRef fx)
    {
        if (added.Count == 0)
            return;

        var touched = new List<Clip>(added.Count * 2);
        var seen = new HashSet<Clip>();

        foreach ((Clip clip, int span) in added)
        {
            seen.Add(clip);
            touched.Add(clip);
            SetSourceSpan(clip, fx, Math.Max(1, span));
        }

        foreach ((Clip clip, _) in added)
        {
            if (!SpeedRamp.TryGetInstance(clip.Effects, out EffectInstance srcInst))
                continue;

            foreach (Clip sib in FindLinkedSiblings(clip))
            {
                if (!seen.Add(sib) || ClipEffects.HasEffect(sib.Effects, fx.DefId))
                    continue;
                if (SparkyEdit.EffectsPanel.EffectLibrary.IsFull(sib, SparkyEdit.EffectsPanel.EffectLibrary.Find(fx.DefId)))
                    continue;

                int sibSpan = Math.Max(1, sib.SourceDuration);
                sib.Effects = ClipEffects.WithEffect(sib.Effects, fx);
                SetSourceSpan(sib, fx, sibSpan);
                MirrorSpeedInstance(srcInst, sib, fx);
                touched.Add(sib);
            }
        }

        SyncDurations(touched);
    }

    public static void OnRemoved(IReadOnlyList<Clip> clips, IReadOnlyDictionary<Clip, int>? restoredSpans, EffectRef fx)
    {
        if (clips.Count == 0)
            return;

        var touched = new List<Clip>(clips.Count * 2);
        var seen = new HashSet<Clip>();
        var allRestored = restoredSpans != null ? new Dictionary<Clip, int>(restoredSpans) : new Dictionary<Clip, int>();

        for (int i = 0; i < clips.Count; i++)
        {
            Clip clip = clips[i];
            if (seen.Add(clip))
                touched.Add(clip);

            foreach (Clip sib in FindLinkedSiblings(clip))
            {
                if (!seen.Add(sib))
                    continue;
                touched.Add(sib);
                if (SpeedRamp.TryGetInstance(sib.Effects, out EffectInstance sibInst))
                {
                    int span = SpeedRamp.GetStoredSourceSpan(sibInst);
                    if (span > 0)
                        allRestored[sib] = span;
                    sib.Effects = ClipEffects.WithoutEffect(sib.Effects, fx);
                }
            }
        }

        SyncDurations(touched, allRestored);
    }

    public static void MirrorAndSync(IReadOnlyList<Clip> clips, IReadOnlyDictionary<Clip, int>? restoredSpans = null)
    {
        if (clips.Count == 0)
            return;

        var touched = new List<Clip>(clips.Count * 2);
        var seen = new HashSet<Clip>();
        var allRestored = restoredSpans != null ? new Dictionary<Clip, int>(restoredSpans) : new Dictionary<Clip, int>();

        for (int i = 0; i < clips.Count; i++)
        {
            Clip clip = clips[i];
            if (seen.Add(clip))
                touched.Add(clip);

            if (!SpeedRamp.TryGetInstance(clip.Effects, out EffectInstance srcInst))
                continue;

            foreach (Clip sib in FindLinkedSiblings(clip))
            {
                if (!seen.Add(sib))
                    continue;
                touched.Add(sib);

                if (SpeedRamp.TryGetInstance(sib.Effects, out EffectInstance sibInst))
                {
                    int span = SpeedRamp.GetStoredSourceSpan(sibInst);
                    if (span > 0 && !allRestored.ContainsKey(sib))
                        allRestored[sib] = span;
                    MirrorSpeedInstance(srcInst, sib, sibInst.Ref);
                }
            }
        }

        SyncDurations(touched, allRestored);
    }

    public static void SyncDurations(IReadOnlyList<Clip> clips, IReadOnlyDictionary<Clip, int>? restoredSpans = null)
    {
        if (clips.Count == 0)
            return;

        var seen = new HashSet<Clip>();
        var modifiedTracks = new HashSet<Track>();

        for (int i = 0; i < clips.Count; i++)
        {
            Clip clip = clips[i];
            if (!seen.Add(clip) || clip.Track == null || clip.Track.IsLocked)
                continue;

            int newDuration;
            if (SpeedLink.DriverOf(clip) is { } driver && !SpeedLink.FitsLength(driver))
                continue; // a linked speed keeps the clip's length unless the ramp asks for it to follow
            if (SpeedRamp.TryGetActive(clip, out EffectInstance inst))
            {
                int span = SpeedRamp.GetStoredSourceSpan(inst);
                if (span <= 0)
                {
                    span = Math.Max(1, (int)Math.Round(clip.Duration * (clip.Speed > 0.0 ? clip.Speed : 1.0)));
                    SetSourceSpan(clip, inst.Ref, span);
                }
                newDuration = SpeedRamp.ComputeDuration(clip, inst, span);
            }
            else if (restoredSpans != null && restoredSpans.TryGetValue(clip, out int oldSpan) && oldSpan > 0)
            {
                double baseSpeed = clip.Speed > 0.0 ? clip.Speed : 1.0;
                newDuration = Math.Clamp((int)Math.Round(oldSpan / baseSpeed), 1, Limits.TimelineMaxFrames);
            }
            else
            {
                continue;
            }

            newDuration = Math.Clamp(newDuration, 1, Math.Max(1, Limits.TimelineMaxFrames - clip.Start));
            if (newDuration == clip.Duration)
                continue;

            int oldEnd = clip.End;
            clip.Duration = newDuration;
            modifiedTracks.Add(clip.Track);

            if (clip.End > oldEnd)
                PushFollowingOnTrack(clip.Track, clip, oldEnd, seen, modifiedTracks);
        }

        foreach (Track track in modifiedTracks)
        {
            track.Clips.Sort(static (a, b) => a.Start.CompareTo(b.Start));
            ClipOperations.UpdateTransitionsForTrack(track);
        }
    }

    private static void PushFollowingOnTrack(
        Track track,
        Clip grown,
        int oldEnd,
        HashSet<Clip> protectedClips,
        HashSet<Track> modifiedTracks)
    {
        var following = new List<Clip>();
        foreach (Clip other in track.Clips)
        {
            if (!ReferenceEquals(other, grown) && other.Start >= oldEnd)
                following.Add(other);
        }
        if (following.Count == 0)
            return;

        following.Sort(static (a, b) => a.Start.CompareTo(b.Start));

        int minStart = grown.End;
        var shifted = new HashSet<Clip>(protectedClips);
        var linkedQueue = new Queue<(Clip Clip, int Shift)>();

        for (int i = 0; i < following.Count; i++)
        {
            Clip other = following[i];
            if (other.Start < minStart)
            {
                int shift = minStart - other.Start;
                int maxShift = Math.Max(0, Limits.TimelineMaxFrames - other.End);
                if (shift > maxShift)
                    shift = maxShift;
                if (shift > 0)
                {
                    other.Start += shift;
                    shifted.Add(other);
                    modifiedTracks.Add(track);
                    if (other.LinkId is int)
                        linkedQueue.Enqueue((other, shift));
                }
            }
            minStart = other.End;
        }

        while (linkedQueue.Count > 0)
        {
            (Clip moved, int shift) = linkedQueue.Dequeue();
            if (moved.LinkId is not int linkId || moved.Track?.Timeline is not { } timeline)
                continue;

            foreach (Track t in timeline.Tracks)
            {
                if (t.IsLocked)
                    continue;
                for (int i = 0; i < t.Clips.Count; i++)
                {
                    Clip partner = t.Clips[i];
                    if (partner.LinkId != linkId || shifted.Contains(partner))
                        continue;

                    int oldPartnerEnd = partner.End;
                    int applied = Math.Min(shift, Math.Max(0, Limits.TimelineMaxFrames - partner.End));
                    if (applied > 0)
                    {
                        partner.Start += applied;
                        shifted.Add(partner);
                        modifiedTracks.Add(t);
                        PushFollowingOnTrack(t, partner, oldPartnerEnd, shifted, modifiedTracks);
                    }
                }
            }
        }
    }

    internal static void SetSourceSpan(Clip clip, EffectRef fx, int span)
    {
        clip.Effects = ClipEffects.WithValue(
            clip.Effects,
            fx,
            SpeedRamp.SourceSpanKey,
            new ParamValue(Math.Max(1, span)),
            Components.X,
            0,
            Interpolation.Linear);
    }

    internal static void ShiftSpeedKeys(Clip clip, EffectRef fx, int delta)
    {
        if (delta == 0 || !SpeedRamp.TryGetInstance(clip.Effects, out EffectInstance inst))
            return;
        ParamEntry? speedEntry = SpeedRamp.FindEntry(inst, SpeedRamp.SpeedKey);
        if (speedEntry?.Track == null || speedEntry.Track.Keys.Count == 0)
            return;

        var shifted = new List<Keyframe>(speedEntry.Track.Keys.Count);
        foreach (Keyframe k in speedEntry.Track.Keys)
        {
            int frame = k.Frame + delta;
            if (frame >= 0)
                shifted.Add(k with { Frame = frame });
        }
        if (shifted.Count == 0)
        {
            double val = speedEntry.Track.Evaluate(-delta).X;
            shifted.Add(new Keyframe(0, new ParamValue(val), Interpolation.Linear));
        }

        var nextEntry = speedEntry with { Track = new KeyframeTrack(shifted) };
        ReplaceEntry(clip, fx, nextEntry);
    }

    private static void MirrorSpeedInstance(EffectInstance srcInst, Clip target, EffectRef fx)
    {
        if (!SpeedRamp.TryGetInstance(target.Effects, out EffectInstance dstInst))
            return;

        ParamEntry? srcSpeed = SpeedRamp.FindEntry(srcInst, SpeedRamp.SpeedKey);
        var entries = new List<ParamEntry>(dstInst.Entries.Count + 2);

        ParamEntry? dstSpan = SpeedRamp.FindEntry(dstInst, SpeedRamp.SourceSpanKey);
        if (dstSpan != null)
            entries.Add(dstSpan);

        if (srcSpeed != null)
            entries.Add(srcSpeed);

        // Preserve any non-speed parameters (such as smooth and interpmode) already on the target clip
        foreach (ParamEntry existing in dstInst.Entries)
        {
            if (!string.Equals(existing.Key, SpeedRamp.SourceSpanKey, StringComparison.Ordinal)
                && !string.Equals(existing.Key, SpeedRamp.SpeedKey, StringComparison.Ordinal))
            {
                entries.Add(existing);
            }
        }

        var nextInst = new EffectInstance(fx, srcInst.Enabled, entries);
        var items = new List<EffectInstance>(target.Effects!.Items.Count);
        foreach (EffectInstance item in target.Effects.Items)
        {
            if (item.Ref.Instance == fx.Instance && string.Equals(item.Ref.DefId, fx.DefId, StringComparison.Ordinal))
                items.Add(nextInst);
            else
                items.Add(item);
        }
        ClipEffects? next = ClipEffects.Create(items);
        if (!Equals(next, target.Effects))
            target.Effects = next;
    }

    private static void ReplaceEntry(Clip clip, EffectRef fx, ParamEntry nextEntry)
    {
        if (clip.Effects == null || !SpeedRamp.TryGetInstance(clip.Effects, out EffectInstance inst))
            return;

        var entries = new List<ParamEntry>(inst.Entries.Count);
        bool replaced = false;
        foreach (ParamEntry e in inst.Entries)
        {
            if (string.Equals(e.Key, nextEntry.Key, StringComparison.Ordinal))
            {
                entries.Add(nextEntry);
                replaced = true;
            }
            else
            {
                entries.Add(e);
            }
        }
        if (!replaced)
            entries.Add(nextEntry);

        var nextInst = new EffectInstance(fx, inst.Enabled, entries);
        var items = new List<EffectInstance>(clip.Effects.Items.Count);
        foreach (EffectInstance item in clip.Effects.Items)
        {
            if (item.Ref.Instance == fx.Instance && string.Equals(item.Ref.DefId, fx.DefId, StringComparison.Ordinal))
                items.Add(nextInst);
            else
                items.Add(item);
        }
        clip.Effects = ClipEffects.Create(items);
    }

    private static List<Clip> FindLinkedSiblings(Clip clip)
    {
        var result = new List<Clip>();
        if (clip.LinkId is not int linkId || clip.Track?.Timeline is not { } timeline)
            return result;

        foreach (Track track in timeline.Tracks)
        {
            if (track.IsLocked)
                continue;
            for (int i = 0; i < track.Clips.Count; i++)
            {
                Clip other = track.Clips[i];
                if (!ReferenceEquals(other, clip)
                    && other.LinkId == linkId
                    && other.Type is ClipType.Video or ClipType.Audio or ClipType.Sequence or ClipType.Project)
                {
                    result.Add(other);
                }
            }
        }
        return result;
    }
}
