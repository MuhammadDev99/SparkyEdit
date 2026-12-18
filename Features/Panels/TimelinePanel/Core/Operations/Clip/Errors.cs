using System;
using System.Collections.Generic;

namespace SparkyEdit.TimelinePanel.Core;

public static class ClipErrors
{
    // State error: Timeline is full
    public static InvalidOperationException LimitExceeded(int maxLimit) =>
        new($"The number of clips cannot exceed {maxLimit}.");

    // State error: Playhead isn't over a clip to split
    public static InvalidOperationException NoClipAtPlayhead(int frame) =>
        new($"Cannot split: No clip found at playhead frame {frame}.");

    // Illegal operation: none of the requested cuts can be made (locked track, or the frame is not inside the clip)
    public static InvalidOperationException NothingToSplit() =>
        new("Cannot split: the clips are on locked tracks or the cut is not inside them.");

    // Illegal operation: Lift / Extract cut from the targeted tracks and there are none that can be edited
    public static InvalidOperationException NoTargetedTracks() =>
        new("Nothing to do: there are no targeted, unlocked tracks.");

    // Lookup error: ID doesn't exist
    public static KeyNotFoundException NotFound(int clipId) =>
        new($"Clip with id:{clipId} was not found.");

    // Argument Range error: Frame must be positive
    public static ArgumentOutOfRangeException NegativeFrame(int frame) =>
        new(nameof(frame), frame, "Frame index cannot be negative.");

    // Argument error: Speed cannot be zero or negative
    public static ArgumentException InvalidSpeed(double speed) =>
        new($"Speed must be greater than 0, but was {speed}.");

    // Illegal operation: ripple delete would push remaining clips out of range or on top of each other
    public static InvalidOperationException RippleDeleteBlocked() =>
        new("Cannot ripple delete: the remaining clips would overlap or move before the start.");

    // Illegal operation: a new length / gap would push clips past the end of the timeline
    public static InvalidOperationException LayoutOutOfRange() =>
        new("Cannot change the length or gap: the clips would end up past the end of the timeline.");

    // Illegal operation: linked / grouped clips interleave in a way that lets them chase each other along the tracks
    public static InvalidOperationException BlocksCannotMove() =>
        new("Cannot change the gap: the linked or grouped clips are interleaved across tracks and cannot be moved together.");

    // Illegal operation: stacking / lining up would push clips past the end of the timeline
    public static InvalidOperationException ArrangeOutOfRange() =>
        new("Cannot arrange the clips: clips would end up past the end of the timeline.");

    // Illegal operation: linked / grouped clips in the way chase each other and never get clear
    public static InvalidOperationException ArrangeBlocked() =>
        new("Cannot arrange the clips: the linked or grouped clips in the way cannot be moved together.");

    // Illegal operation: nothing to nest, or no unlocked track has room for the sequence clip
    public static InvalidOperationException NestBlocked() =>
        new("Cannot nest: there is no unlocked track with room for the sequence clip(s).");

    // Illegal operation: save to assets needs clips (of the open timeline) that cover some time
    public static InvalidOperationException NothingToSave() =>
        new("Nothing to save: select one or more clips.");

    // Illegal operation: unnest needs sequence clips
    public static InvalidOperationException NoSequenceClips() =>
        new("Nothing to unnest: select one or more sequence clips on unlocked tracks.");

    // Illegal operation: a reversed sequence clip cannot be turned back into its clips
    public static InvalidOperationException UnnestReversed() =>
        new("Cannot unnest a reversed sequence clip. Un-reverse it first.");

    // Illegal operation: a sequence cannot contain itself
    public static InvalidOperationException SequenceInsideItself() =>
        new("A sequence cannot be placed inside itself.");

    // Illegal operation: the inflated clips (or the clips pushed up for them) would pass the last track
    public static InvalidOperationException UnnestOutOfTracks() =>
        new("Cannot unnest: the clips would end up above the last track.");

    // Illegal operation: no selected sequence clip shares its sequence with another clip
    public static InvalidOperationException NothingToMakeUnique() =>
        new("Nothing to do: none of the selected sequence clips shares its sequence with another clip.");

    // Illegal operation: every clip involved sits on a locked track
    public static InvalidOperationException AllClipsLocked() =>
        new("Nothing to do: the clips are on locked tracks.");

    // Illegal operation: no edit point in the requested direction
    public static InvalidOperationException NoEditPoint() =>
        new("Cannot ripple trim: there is no edit point in that direction.");

    // Illegal operation: link rejected because two clips share a track
    public static InvalidOperationException CannotLinkSameTrack() =>
        new("Cannot link: clips on the same track cannot be linked together.");

    // Illegal operation: paste had nowhere to go
    public static InvalidOperationException NothingPasted() =>
        new("Cannot paste: the target tracks are locked or the clips do not fit.");

    // Track error: Clip has no assigned track
    public static InvalidOperationException MissingTrack(int clipId) =>
        new($"Clip with id:{clipId} has no assigned track.");

    // State error: Track is locked
    public static InvalidOperationException TrackLocked(string trackLabel) =>
        new($"Track '{trackLabel}' is locked.");

    // Argument Range error: Track delta moves track index out of valid range [0..511]
    public static ArgumentOutOfRangeException TrackIndexOutOfBounds(int trackIndex) =>
        new(
            nameof(trackIndex),
            trackIndex,
            $"Track index {trackIndex} is out of bounds [0..{Limits.TrackCount - 1}]."
        );

    // Illegal operation: a ripple resize would leave the sync-locked tracks out of sync
    public static InvalidOperationException RippleResizeSyncLocked(string trackLabel) =>
        new($"Cannot ripple resize: sync lock is on for track '{trackLabel}'. Turn sync lock off to ripple.");
}
