namespace SparkyEdit.Tracking;

using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using TlClip = global::SparkyEdit.TimelinePanel.Core.Clip;

/// <summary>What dropping a track on clips did.</summary>
public sealed class TrackApplyResult
{
    /// <summary>Clips that now carry the track.</summary>
    public int Applied { get; init; }

    /// <summary>Position keys written (all clips together).</summary>
    public int Keys { get; init; }

    /// <summary>Why nothing (or not everything) was applied; null when all went well.</summary>
    public string? Problem { get; init; }
}

/// <summary>
/// Putting a <see cref="TrackAsset"/> on clips, like an effect. The clip gets the built-in Tracking effect (which remembers the track and the "Match Source Video" switch) and its Position
/// keyframes are written from the track, so the viewer, the export and the scripts see plain keys. One call = ONE undo step. Locked tracks and clips that cannot move are skipped silently
/// (the rule of every effect edit, see EffectOperations).
/// </summary>
public static class TrackLinks
{
    public const string PositionKey = "position";
    public const string MatchKey = "match";
    public const string TrackKey = "track";

    /// <summary>Two point tracks only: turn the clip with the line between the two tracked points (part of the file format: never rename).</summary>
    public const string RotateKey = "trackRotation";

    /// <summary>Two point tracks only: scale the clip with the distance between the two tracked points (part of the file format: never rename).</summary>
    public const string ScaleKey = "trackScale";

    private static EffectRef LinkRef => EffectRegistry.TrackLink.Ref;

    private static EffectRef TransformRef => EffectRegistry.Transform.Ref;

    /// <summary>True when this clip can carry a track: a picture clip (video, image, text ...) with a Transform, in the timeline.</summary>
    public static bool CanApply(TlClip clip) => clip.Track != null && EffectRegistry.TrackLink.AppliesToType(clip.Type) && EffectRegistry.Transform.AppliesToClip(clip);

    /// <summary>The clip a track was made on, in the same timeline as <paramref name="inTimeline"/>; null when it is gone.</summary>
    public static TlClip? FindSource(Timeline inTimeline, int clipId)
    {
        if (clipId <= 0)
            return null;
        foreach (TlClip clip in inTimeline.Clips)
        {
            if (clip.Id == clipId)
                return clip;
        }
        return null;
    }

    /// <summary>The track a clip carries, or null.</summary>
    public static TrackAsset? AssetOf(TlClip clip)
    {
        if (!ClipEffects.HasEffect(clip.Effects, EffectRegistry.TrackLinkId))
            return null;
        int id = (int)Math.Round(ClipEffects.Get(clip.Effects, LinkRef, TrackKey, 0).X);
        return TrackLibrary.Find(id);
    }

    /// <summary>True when <paramref name="clip"/> is the source clip of <paramref name="asset"/> or plays the same video asset (non-camera track).</summary>
    internal static bool IsSelfTarget(TlClip clip, TrackAsset asset)
    {
        if (asset.IsCamera)
            return false;
        if (clip.Id == asset.SourceClipId)
            return true;
        return clip.Type == ClipType.Video
            && clip.Asset is SparkyEdit.AssetPanel.VideoAsset video
            && asset.Footage is { AssetId: > 0 } footage
            && footage.AssetId == video.Id;
    }

    /// <summary>True when the clip carries its own non-camera track or a track from the same video asset (used to keep the tracked subject centered via Transform &gt; Scale Within Bounds).</summary>
    public static bool IsSelfTrack(TlClip clip) => AssetOf(clip) is { } asset && IsSelfTarget(clip, asset);

    /// <summary>True when the keys of this clip follow the tracked video (Match Source Video is on).</summary>
    public static bool MatchesSource(TlClip clip) => ClipEffects.Get(clip.Effects, LinkRef, MatchKey, 0).AsBool;

    /// <summary>
    /// Puts <paramref name="asset"/> on every clip of <paramref name="clips"/> that can take it and writes its Position keys. <paramref name="matchSource"/> on: the keys follow the tracked
    /// clip's timing (and are written again when either clip moves); off: plain keys that start with the clip. UI thread.
    /// </summary>
    public static TrackApplyResult Apply(IReadOnlyList<TlClip> clips, TrackAsset asset, bool matchSource)
    {
        var plan = new List<(TlClip Clip, ClipEffects? Next, int Keys, ulong Signature)>();
        string? problem = null;
        Timeline? timeline = null;

        foreach (TlClip clip in clips)
        {
            if (clip.Track?.Timeline is not Timeline clipTimeline || clip.Track.IsLocked || !CanApply(clip) || clip.Duration < 1)
                continue;
            timeline ??= clipTimeline;
            if (clipTimeline != timeline)
                continue;
            if (clip.Id == asset.SourceClipId && asset.IsCamera)
            {
                problem ??= "A video cannot follow its own camera track: drop it on a 3D object or sticker instead.";
                continue;
            }

            TlClip? source = FindSource(clipTimeline, asset.SourceClipId);
            // No check that the track reaches the clip: it is applied wherever it is dropped, and moves the clip as soon as the two overlap (or the Time Offset brings them together)
            ClipEffects? next = Build(clip, asset, source, matchSource || asset.IsCamera || IsSelfTarget(clip, asset), out int keys);   // a camera track or self-track uses the video's own timing
            plan.Add((clip, next, keys, TrackLinkSync.Off));
        }

        if (plan.Count == 0 || timeline == null)
            return new TrackApplyResult { Applied = 0, Keys = 0, Problem = problem ?? "No clip here can follow a track." };

        int total = 0;
        using (ChangeTracker.Track(timeline, "Apply track"))
        {
            foreach ((TlClip clip, ClipEffects? next, int keys, ulong signature) in plan)
            {
                if (!Equals(next, clip.Effects))
                    clip.Effects = next;
                TrackLinkSync.Remember(clip.Id, signature);
                total += keys;
            }
        }
        return new TrackApplyResult { Applied = plan.Count, Keys = total, Problem = problem };
    }

    /// <summary>
    /// The clip's effects with the Tracking effect on it (this track, this switch) and its Position keys written from the track. <paramref name="keys"/> 0 = nothing could be written and the result
    /// is the clip's effects unchanged.
    /// </summary>
    internal static ClipEffects? Build(TlClip clip, TrackAsset asset, TlClip? source, bool matchSource, out int keys)
    {
        // Only to learn how many tracked frames fall on this clip (nothing is written into Position any more: the motion is added when the clip is drawn, see TrackOffset)
        TrackBaker.LinkKeys covered = TrackBaker.BuildPositionKeys(asset, source, clip, matchSource, 0.0);
        keys = covered.Samples;

        ClipEffects? fx = ClipEffects.WithEffect(clip.Effects, LinkRef);
        fx = ClipEffects.WithValue(fx, LinkRef, TrackKey, new ParamValue(asset.Id), Components.X, 0, Interpolation.Linear);
        fx = ClipEffects.WithValue(fx, LinkRef, MatchKey, ParamValue.Of(matchSource), Components.X, 0, Interpolation.Linear);
        fx = ClipEffects.WithValue(fx, LinkRef, AdditiveKey, ParamValue.Of(true), Components.X, 0, Interpolation.Linear);
        if (IsSelfTarget(clip, asset))
        {
            fx = ClipEffects.WithValue(fx, TransformRef, "scaleWithinBounds", ParamValue.Of(true), Components.X, 0, Interpolation.Linear);
            if (!ClipEffects.IsAnimated(fx, TransformRef, "scaleOffset"))
                fx = ClipEffects.WithValue(fx, TransformRef, "scaleOffset", new ParamValue(0, 0), Components.X | Components.Y, 0, Interpolation.Linear);
        }
        return fx;
    }

    public const string AdditiveKey = "additive";

    /// <summary>True when the clip's track is added on top of its Position (the new way); false = the Position keys were written from the track (clips tracked in older projects).</summary>
    public static bool IsAdditive(TlClip clip) => ClipEffects.HasEffect(clip.Effects, EffectRegistry.TrackLinkId) && ClipEffects.Get(clip.Effects, LinkRef, AdditiveKey, 0).AsBool;

    /// <summary>
    /// Everything the keys of a matched clip depend on, as one number (never saved, so it only has to be stable within a run): the two clips' places and lengths, the track, the canvas and the
    /// tracked clip's own Transform (the keys follow how the picture is seen).
    /// </summary>
    internal static ulong Signature(TlClip target, TrackAsset asset, TlClip? source)
    {
        ulong h = 14695981039346656037UL;
        void Mix(long v)
        {
            h ^= unchecked((ulong)v);
            h *= 1099511628211UL;
        }

        void MixValue(ParamValue v)
        {
            Mix(BitConverter.DoubleToInt64Bits(v.X));
            Mix(BitConverter.DoubleToInt64Bits(v.Y));
            Mix(BitConverter.DoubleToInt64Bits(v.Z));
        }

        Mix(asset.Id);
        Mix(target.Start);
        Mix(target.Duration);
        if (target.Track?.Timeline is Timeline timeline)
        {
            Mix(timeline.Width);
            Mix(timeline.Height);
        }
        if (source != null)
        {
            Mix(source.Start);
            Mix(source.Duration);
            EffectInstance? transform = FindInstance(source.Effects, TransformRef);
            if (transform != null)
            {
                foreach (ParamEntry entry in transform.Entries)
                {
                    int part = entry.Key switch { "position" => 1, "scale" => 2, "rotation" => 3, "anchor" => 4, _ => 0 };
                    if (part == 0)
                        continue;
                    Mix(part);
                    MixValue(entry.Static);
                    Mix(entry.KeysOn ? 1 : 0);
                    if (entry.Track != null)
                    {
                        foreach (Keyframe k in entry.Track.Keys)
                        {
                            Mix(k.Frame);
                            MixValue(k.Value);
                        }
                    }
                }
            }
        }
        return h;
    }

    private static EffectInstance? FindInstance(ClipEffects? effects, EffectRef fx)
    {
        if (effects == null)
            return null;
        foreach (EffectInstance inst in effects.Items)
        {
            if (inst.Ref == fx)
                return inst;
        }
        return null;
    }
}

/// <summary>
/// Keeps the keys of the clips that carry a track with "Match Source Video" on in step with the tracked clip. Called by <see cref="ChangeTracker"/> right before an edit is closed, so the new keys
/// belong to the SAME undo step as the move that made them necessary. A clip is only written again when something its keys depend on changed since the last time (a hand edit of the keys is left
/// alone until then). Undo / redo bring back the keys together with the move, so nothing runs for them.
/// </summary>
public static class TrackLinkSync
{
    /// <summary>"Match Source Video is off for this clip" (never equal to a real signature in practice).</summary>
    internal const ulong Off = 0;

    // clip id -> what its keys were written for. Not saved: a project that is opened is taken as it is (see Run).
    private static readonly Dictionary<int, ulong> Synced = [];
    private static bool _running;

    internal static void Remember(int clipId, ulong signature) => Synced[clipId] = signature;

    /// <summary>A project was opened: forget what was written for the old one.</summary>
    public static void Forget() => Synced.Clear();

    /// <summary>
    /// A project was opened: remembers what the keys of its clips are taken to be written for (nothing is written), so a clip whose switch is turned on later is brought in step by that very edit.
    /// UI thread.
    /// </summary>
    public static void Prime(Timeline timeline) => Run(timeline, prime: true);

    /// <summary>Writes the keys of every matched clip of the timeline that is out of step. UI thread, inside an open transaction. Never throws.</summary>
    internal static void Run(Timeline timeline) => Run(timeline, prime: false);

    private static void Run(Timeline timeline, bool prime)
    {
        if (_running || TrackLibrary.Count == 0)
            return;

        _running = true;
        try
        {
            Dictionary<int, TlClip>? byId = null;
            foreach (TlClip clip in timeline.Clips)
            {
                if (!ClipEffects.HasEffect(clip.Effects, EffectRegistry.TrackLinkId))
                    continue;

                if (TrackLinks.IsAdditive(clip))
                    continue; // nothing to keep in step: the motion is added when the clip is drawn

                if (!TrackLinks.MatchesSource(clip))
                {
                    Synced[clip.Id] = Off;
                    continue;
                }

                TrackAsset? asset = TrackLinks.AssetOf(clip);
                if (asset == null || clip.Duration < 1)
                    continue;

                byId ??= Index(timeline);
                byId.TryGetValue(asset.SourceClipId, out TlClip? source);
                if (source == null || ReferenceEquals(source, clip))
                    continue; // the tracked video is gone: the keys stay as they are

                ulong now = TrackLinks.Signature(clip, asset, source);
                if (prime)
                {
                    Synced[clip.Id] = now;
                    continue;
                }
                if (!Synced.TryGetValue(clip.Id, out ulong before))
                {
                    Synced[clip.Id] = now; // just opened (or first seen): the keys on the clip are taken as right
                    continue;
                }
                if (before == now)
                    continue;

                Synced[clip.Id] = now;
                if (clip.Track == null || clip.Track.IsLocked)
                    continue;
                ClipEffects? next = TrackLinks.Build(clip, asset, source, matchSource: true, out int keys);
                if (keys > 0 && !Equals(next, clip.Effects))
                    clip.Effects = next;
            }
        }
        catch (Exception)
        {
            // a failed re-sync must never break the edit that triggered it: the keys simply stay as they were
        }
        finally
        {
            _running = false;
        }
    }

    private static Dictionary<int, TlClip> Index(Timeline timeline)
    {
        var map = new Dictionary<int, TlClip>();
        foreach (TlClip clip in timeline.Clips)
            map[clip.Id] = clip;
        return map;
    }
}
