namespace SparkyEdit.TimelinePanel.Core;

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

public partial class ClipOperations : IClipOperations
{
    public void RippleTrimPrevious()
    {
        using var _ = ChangeTracker.Track(label: "Ripple Trim Previous");
        Timeline timeline = TimelineOperations.ActiveTimeline;
        int playhead = timeline.PlayheadPosition;
        if (playhead <= 0)
            throw ClipErrors.NoEditPoint();

        int prevEdit = -1;
        ReadOnlySpan<Track> allTracks = CollectionsMarshal.AsSpan(timeline.Tracks);

        for (int t = 0; t < allTracks.Length; t++)
        {
            Track track = allTracks[t];
            if (!IsTrimTarget(track))
                continue;

            List<Clip> clips = track.Clips;
            for (int i = 0; i < clips.Count; i++)
            {
                Clip c = clips[i];
                if (c.Start < playhead && c.Start > prevEdit)
                {
                    prevEdit = c.Start;
                }
                if (c.End < playhead && c.End > prevEdit)
                {
                    prevEdit = c.End;
                }
            }
        }

        if (prevEdit < 0)
            throw ClipErrors.NoEditPoint();

        ExciseAndRippleTimelineSlice(timeline, prevEdit, playhead);
        timeline.PlayheadPosition = prevEdit;
    }

    public void RippleTrimNext()
    {
        using var _ = ChangeTracker.Track(label: "Ripple Trim Next");
        Timeline timeline = TimelineOperations.ActiveTimeline;
        int playhead = timeline.PlayheadPosition;
        if (playhead < 0)
            return;

        int nextEdit = int.MaxValue;
        ReadOnlySpan<Track> allTracks = CollectionsMarshal.AsSpan(timeline.Tracks);

        for (int t = 0; t < allTracks.Length; t++)
        {
            Track track = allTracks[t];
            if (!IsTrimTarget(track))
                continue;

            List<Clip> clips = track.Clips;
            for (int i = 0; i < clips.Count; i++)
            {
                Clip c = clips[i];
                if (c.Start > playhead && c.Start < nextEdit)
                {
                    nextEdit = c.Start;
                }
                if (c.End > playhead && c.End < nextEdit)
                {
                    nextEdit = c.End;
                }
            }
        }

        if (nextEdit == int.MaxValue)
            throw ClipErrors.NoEditPoint();

        ExciseAndRippleTimelineSlice(timeline, playhead, nextEdit);
    }

    /// <summary>Tracks whose edit points are searched and whose clips are cut: unlocked and targeted.</summary>
    private static bool IsTrimTarget(Track track) => !track.IsLocked && track.IsTargeted;

    /// <summary>Tracks that ripple along without being cut: unlocked, not targeted, sync-locked.</summary>
    private static bool IsRippleFollower(Track track) =>
        !track.IsLocked && !track.IsTargeted && track.IsSyncLocked;

    /// <summary>
    /// Cuts [intervalStart, intervalEnd) out of every targeted, unlocked track. With <paramref name="ripple"/> the
    /// clips behind it close the hole (and sync-locked, untargeted tracks ripple along); without, the hole stays as a
    /// gap and only the targeted tracks are touched. A clip that gets cut in two keeps its link / group ids on both
    /// pieces, unless a <paramref name="remap"/> is given: it hands the right-hand piece ids of its own.
    /// </summary>
    internal static void ExciseAndRippleTimelineSlice(
        Timeline timeline,
        int intervalStart,
        int intervalEnd,
        bool ripple = true,
        SplitIdRemap? remap = null
    )
    {
        int duration = intervalEnd - intervalStart;
        if (duration <= 0)
            return;

        ReadOnlySpan<Track> allTracks = CollectionsMarshal.AsSpan(timeline.Tracks);

        for (int t = 0; t < allTracks.Length; t++)
        {
            Track track = allTracks[t];
            bool isTarget = IsTrimTarget(track);
            if ((!isTarget && (!ripple || !IsRippleFollower(track))) || track.Clips.Count == 0)
                continue;

            // Sync-locked, non-targeted track: ripples along (shift only), nothing is cut.
            // Clips that start inside or before the trimmed range are ignored (they stay where they
            // are, as if they were not part of the trim). Clips after the range shift left by the full
            // duration, or by as much as fits before they would run into an ignored clip.
            if (!isTarget)
            {
                int lastEndBefore = int.MinValue; // end of the furthest clip that stays put
                int firstStartAfter = int.MaxValue; // start of the first clip that shifts
                for (int i = 0; i < track.Clips.Count; i++)
                {
                    Clip c = track.Clips[i];
                    if (c.Start >= intervalEnd)
                        firstStartAfter = Math.Min(firstStartAfter, c.Start);
                    else
                        lastEndBefore = Math.Max(lastEndBefore, c.End);
                }

                int shift =
                    firstStartAfter == int.MaxValue ? 0
                    : lastEndBefore == int.MinValue ? duration
                    : Math.Clamp(firstStartAfter - lastEndBefore, 0, duration);

                if (shift > 0)
                {
                    for (int i = 0; i < track.Clips.Count; i++)
                    {
                        Clip c = track.Clips[i];
                        if (c.Start >= intervalEnd)
                            c.Start -= shift;
                    }
                }

                UpdateTransitionsAfterRippleTrim(track, null);
                continue;
            }

            List<Clip> trackClips = track.Clips;
            List<Clip> clipsToAdd = [];
            List<Clip> clipsToRemove = [];
            Dictionary<Clip, Clip>? splitMap = null;

            for (int i = 0; i < trackClips.Count; i++)
            {
                Clip c = trackClips[i];

                if (c.End <= intervalStart)
                {
                    continue;
                }

                if (c.Start >= intervalEnd)
                {
                    if (ripple)
                        c.Start -= duration;
                    continue;
                }

                if (c.Start >= intervalStart && c.End <= intervalEnd)
                {
                    clipsToRemove.Add(c);
                    continue;
                }

                if (c.Start < intervalStart && c.End > intervalEnd)
                {
                    int rightDuration = c.End - intervalEnd;
                    int cutDelta = intervalEnd - c.Start;
                    int rightSourceIn = c.SourceIn + (int)Math.Round(cutDelta * c.Speed);

                    Clip rightClip = Clip.CloneWith(
                        c,
                        start: ripple ? intervalStart : intervalEnd,
                        duration: rightDuration,
                        sourceIn: rightSourceIn
                    );
                    remap?.Apply(rightClip);
                    clipsToAdd.Add(rightClip);

                    splitMap ??= new Dictionary<Clip, Clip>();
                    splitMap[c] = rightClip;

                    c.Duration = intervalStart - c.Start;
                    continue;
                }

                if (c.Start < intervalStart && c.End <= intervalEnd)
                {
                    c.Duration = intervalStart - c.Start;
                    continue;
                }

                if (c.Start >= intervalStart && c.End > intervalEnd)
                {
                    int cutDelta = intervalEnd - c.Start;
                    c.SourceIn += (int)Math.Round(cutDelta * c.Speed);
                    c.Duration = c.End - intervalEnd;
                    c.Start = ripple ? intervalStart : intervalEnd;
                    continue;
                }
            }

            if (clipsToRemove.Count > 0)
            {
                for (int r = 0; r < clipsToRemove.Count; r++)
                {
                    trackClips.Remove(clipsToRemove[r]);
                }
            }

            if (clipsToAdd.Count > 0)
            {
                trackClips.AddRange(clipsToAdd);
            }

            if (clipsToRemove.Count > 0 || clipsToAdd.Count > 0)
            {
                trackClips.Sort(static (a, b) => a.Start.CompareTo(b.Start));
            }

            UpdateTransitionsAfterRippleTrim(track, splitMap);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void UpdateTransitionsAfterRippleTrim(
        Track track,
        Dictionary<Clip, Clip>? splitMap
    )
    {
        if (track.Transitions.Count == 0)
            return;

        List<Transition> candidates = [.. track.Transitions];
        track.Transitions.Clear();

        if (splitMap != null)
        {
            for (int j = 0; j < candidates.Count; j++)
            {
                Transition tr = candidates[j];
                if (tr.ClipLeft != null)
                {
                    Clip current = tr.ClipLeft;
                    while (splitMap.TryGetValue(current, out var next))
                    {
                        current = next;
                    }
                    tr.ClipLeft = current;
                }
            }
        }

        List<Transition> validTransitions = new(candidates.Count);
        for (int j = 0; j < candidates.Count; j++)
        {
            Transition tr = candidates[j];
            if (ValidateAndUpdateTransition(tr))
            {
                validTransitions.Add(tr);
            }
        }

        ResolveDualTransitionOverlaps(validTransitions);

        for (int j = 0; j < validTransitions.Count; j++)
        {
            Transition tr = validTransitions[j];
            if (IsTransitionStillValid(tr))
            {
                track.Transitions.Add(tr);
            }
        }

        if (track.Transitions.Count > 1)
        {
            track.Transitions.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        }
    }
}