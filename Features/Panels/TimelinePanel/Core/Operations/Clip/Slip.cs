using System;
using System.Collections.Generic;

namespace SparkyEdit.TimelinePanel.Core;

public partial class ClipOperations : IClipOperations
{
    /// <summary>
    /// True for clips that play a stretch of a longer source (video, audio, nested sequence). Images, text,
    /// adjustment layers, 3D and vector clips have no source range to slip.
    /// </summary>
    public static bool CanSlip(Clip clip)
    {
        ArgumentNullException.ThrowIfNull(clip);
        return clip.Type is ClipType.Video or ClipType.Project or ClipType.Audio or ClipType.Sequence;
    }

    /// <summary>
    /// The range of deltas <see cref="Slip"/> applies to one clip exactly as requested. A delta is in timeline
    /// frames and means "the content moves this far to the right inside the clip" (the clip itself stays put), so a
    /// positive delta shows earlier source material. The range always contains 0, so a UI can clamp a live drag to
    /// it and be certain the engine honours the committed value. The in-point never goes before the start of the
    /// source, and the out-point never past its end (only enforced when the asset's native duration is known).
    /// </summary>
    public static (int Min, int Max) GetSlipLimits(Clip clip)
    {
        ArgumentNullException.ThrowIfNull(clip);

        if (!CanSlip(clip))
            return (0, 0);

        double speed = clip.Speed > 0.0 ? clip.Speed : 1.0;
        int native = GetAssetNativeDurationFrames(clip.Asset);

        // How far the source in-point can still move back / forward, in source frames
        double back = Math.Max(0, clip.SourceIn);
        double forward = native > 0
            ? Math.Max(0, native - clip.SourceIn - clip.SourceDuration)
            : (double)Limits.TimelineMaxFrames * speed;

        // A reversed clip reads its source backwards: the content moves the other way relative to the in-point
        double towardsRight = clip.IsReversed ? forward : back; // room for a positive delta
        double towardsLeft = clip.IsReversed ? back : forward; // room for a negative delta

        int max = (int)Math.Floor(towardsRight / speed);
        int min = -(int)Math.Floor(towardsLeft / speed);
        return (Math.Min(0, min), Math.Max(0, max));
    }

    /// <summary>
    /// The source in-point <see cref="Slip"/> gives <paramref name="clip"/> for <paramref name="delta"/> (clamped to
    /// <see cref="GetSlipLimits"/>). Shared with the UI so the live preview and the committed result always agree.
    /// </summary>
    public static int GetSlippedSourceIn(Clip clip, int delta)
    {
        ArgumentNullException.ThrowIfNull(clip);

        if (!CanSlip(clip))
            return clip.SourceIn;

        (int min, int max) = GetSlipLimits(clip);
        int d = Math.Clamp(delta, min, max);
        if (d == 0)
            return clip.SourceIn;

        double speed = clip.Speed > 0.0 ? clip.Speed : 1.0;
        int shift = (int)Math.Round(d * speed, MidpointRounding.AwayFromZero);
        long newIn = clip.IsReversed ? (long)clip.SourceIn + shift : (long)clip.SourceIn - shift;

        int native = GetAssetNativeDurationFrames(clip.Asset);
        long maxIn = native > 0 ? Math.Max(clip.SourceIn, native - clip.SourceDuration) : int.MaxValue;
        return (int)Math.Clamp(newIn, 0L, maxIn);
    }

    public void Slip(IReadOnlyList<Clip> clips, int delta)
    {
        using var _ = ChangeTracker.Track(label: "Slip Clips");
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

        // Every clip slips by the requested amount, limited by its own source (a clip with no room stays put)
        for (int i = 0; i < clips.Count; i++)
        {
            Clip clip = clips[i];
            if (!CanSlip(clip))
                continue;

            clip.SourceIn = GetSlippedSourceIn(clip, delta);
        }
    }
}
