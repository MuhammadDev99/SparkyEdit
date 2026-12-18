namespace SparkyEdit.TimelinePanel.Core;

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

public partial class ClipOperations : IClipOperations
{
    /// <summary>
    /// Lift / Extract: removes [start, end) from the targeted, unlocked tracks as one undo step named
    /// <paramref name="label"/>. Clips that straddle an edge of the range are trimmed, a clip that straddles all of it
    /// is cut in two. With <paramref name="ripple"/> (Extract) the hole is closed, and sync-locked tracks that are not
    /// targeted ripple along; without (Lift) it stays as a gap.
    ///
    /// Throws when there is no targeted, unlocked track to cut from. Does nothing, and records nothing, when the range
    /// holds no clip (and, for a ripple, nothing lies behind it either).
    /// </summary>
    internal static void RemoveRange(Timeline timeline, int start, int end, bool ripple, string label)
    {
        ReadOnlySpan<Track> tracks = CollectionsMarshal.AsSpan(timeline.Tracks);

        bool anyTarget = false;
        bool changesAnything = false;
        int cutsInTwo = 0; // each one adds a clip

        for (int t = 0; t < tracks.Length; t++)
        {
            Track track = tracks[t];
            bool isTarget = IsTrimTarget(track);
            anyTarget |= isTarget;

            if (!isTarget && !(ripple && IsRippleFollower(track)))
                continue;

            List<Clip> clips = track.Clips;
            for (int i = 0; i < clips.Count; i++)
            {
                Clip c = clips[i];
                if (isTarget && c.Start < end && c.End > start)
                {
                    changesAnything = true;
                    if (c.Start < start && c.End > end)
                        cutsInTwo++;
                }
                else if (ripple && c.End > start)
                {
                    changesAnything = true; // lies behind the range: it moves left
                }
            }
        }

        if (!anyTarget)
            throw ClipErrors.NoTargetedTracks();

        if (!changesAnything)
            return;

        if (timeline.ClipCount + cutsInTwo > Limits.ClipsCount)
            throw ClipErrors.LimitExceeded(Limits.ClipsCount);

        using var _ = ChangeTracker.Track(timeline, label);
        ExciseAndRippleTimelineSlice(timeline, start, end, ripple, new SplitIdRemap());
    }
}
