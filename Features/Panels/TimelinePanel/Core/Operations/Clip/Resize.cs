using SparkyEdit.AssetPanel; // Added to access VideoAsset, AudioAsset, and their Metadata
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace SparkyEdit.TimelinePanel.Core;

public struct ResizeProfileTelemetry
{
    public double TotalNs;
    public long AllocatedBytes;
}

public partial class ClipOperations : IClipOperations
{
    public static ResizeProfileTelemetry LastResizeProfile;

    /// <summary>
    /// Helper to calculate the native source duration in frames from the Asset's metadata.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetAssetNativeDurationFrames(Asset? asset)
    {
        if (asset == null) return 0;
        if (GifMedia.IsGif(asset)) return 0; // 0 = "length unknown": no clamp, the clip loops

        TimeSpan duration = TimeSpan.Zero;
        if (asset is VideoAsset v && v.Metadata != null)
            duration = v.Metadata.Duration;
        else if (asset is AudioAsset a && a.Metadata != null)
            duration = a.Metadata.Duration;

        if (duration <= TimeSpan.Zero) return 0;

        var timeline = TimelineOperations.ActiveTimeline;
        if (timeline == null) return 0;

        double fps = timeline.FrameRate.ToFps();
        if (fps <= 0) fps = 30.0;

        return (int)Math.Round(duration.TotalSeconds * fps);
    }

    /// <summary>
    /// Furthest a clip's head can move left (most negative delta): not before frame 0, and not past the start
    /// of the source media (only enforced when the asset's native duration is known).
    /// </summary>
    private static int GetHeadMinDelta(Clip clip)
    {
        int nativeDuration = GetAssetNativeDurationFrames(clip.Asset);
        int minDelta = -clip.Start;

        // Only clamp by asset duration if NativeDuration is known (> 0)
        if (nativeDuration > 0 && clip.Speed > 0)
        {
            minDelta = Math.Max(minDelta, -(int)Math.Floor(clip.SourceIn / clip.Speed));
        }

        return minDelta;
    }

    /// <summary>
    /// Furthest a clip's tail can move right (largest positive delta): not past the timeline limit, and not past
    /// the end of the source media (only enforced when the asset's native duration is known).
    /// </summary>
    private static int GetTailMaxDelta(Clip clip)
    {
        int nativeDuration = GetAssetNativeDurationFrames(clip.Asset);
        int maxDelta = Limits.TimelineMaxFrames - (clip.Start + clip.Duration);

        // Only clamp by asset duration if NativeDuration is known (> 0)
        if (nativeDuration > 0 && clip.Speed > 0)
        {
            int maxSourceDuration = nativeDuration - clip.SourceIn;
            int maxTimelineDuration = (int)Math.Floor(maxSourceDuration / clip.Speed);
            maxDelta = Math.Min(maxDelta, maxTimelineDuration - clip.Duration);
        }

        return maxDelta;
    }

    /// <summary>
    /// The range of deltas <see cref="Resize"/> applies to one clip edge exactly as requested and without removing
    /// the clip (it always keeps at least one frame). Same sign convention as <see cref="Resize"/>: a Head delta
    /// &gt; 0 trims the start, a Tail delta &gt; 0 extends the end. The range always contains 0, so a UI can clamp
    /// a live drag to it and be certain the engine will honour the committed value.
    /// </summary>
    public static (int Min, int Max) GetResizeLimits(Clip clip, ClipEdge edge)
    {
        ArgumentNullException.ThrowIfNull(clip);

        if (edge == ClipEdge.Head)
            return (Math.Min(0, GetHeadMinDelta(clip)), Math.Max(0, clip.Duration - 1));

        return (Math.Min(0, -(clip.Duration - 1)), Math.Max(0, GetTailMaxDelta(clip)));
    }

    /// <summary>
    /// True when a ripple resize (<see cref="Resize"/> with ripple) of these clips is allowed. Sync lock no longer
    /// forbids it: the sync-locked tracks ripple along (see <see cref="GetRippleResults"/>). A UI can still ask this
    /// before it previews a ripple.
    /// </summary>
    public static bool CanRippleResize(IReadOnlyList<Clip> clips)
    {
        ArgumentNullException.ThrowIfNull(clips);
        return true;
    }

    public void Resize(IReadOnlyList<Clip> clips, ClipEdge edge, int delta, bool ripple)
    {
        using var _ = ChangeTracker.Track(label: "Resize Clips");
        ArgumentNullException.ThrowIfNull(clips);
        int count = clips.Count;
        if (count == 0 || delta == 0)
            return;

        double nsPerTick = 1_000_000_000.0 / Stopwatch.Frequency;
        long bytesStart = GC.GetAllocatedBytesForCurrentThread();
        long t0 = Stopwatch.GetTimestamp();

        // Validate the request as given: a clip without a track or on a locked track is a caller error.
        for (int i = 0; i < count; i++)
        {
            Clip clip = clips[i];
            Track track = clip.Track ?? throw ClipErrors.MissingTrack(clip.Id);
            if (track.IsLocked)
                throw ClipErrors.TrackLocked(track.Label);
        }

        // The engine owns this invariant, not the caller: on a track only ONE clip per edge can be resized
        // (the outermost one of the group). Resizing several clips of the same track at once lets them grow
        // into each other, and nothing downstream resolves overlaps between the resized clips themselves.
        IReadOnlyList<Clip> resizable = GetResizableClips(clips, edge);
        count = resizable.Count;
        if (count == 0)
            return;

        // Ripple: the clips behind each edit point move by the length change, so the gaps are kept. The tracks of the
        // resized clips move, and so do the other sync-locked tracks (clips that land on something overwrite it). Shares the
        // exact maths and limits of the ripple edit (GetRippleLimits / GetRippleResults).
        if (ripple)
        {
            List<SlideResult> rippleResults = GetRippleResults(resizable, edge, delta);
            if (rippleResults.Count > 0)
                CommitRippleResults(rippleResults);

            return;
        }

        ReadOnlySpan<Clip> inputSpan = resizable is List<Clip> l
            ? CollectionsMarshal.AsSpan(l)
            : CollectionsMarshal.AsSpan(resizable.ToList());

        Span<int> trackCounts = stackalloc int[Limits.TrackCount];
        for (int i = 0; i < count; i++)
            trackCounts[inputSpan[i].Track!.Index]++;

        Span<int> trackOffsets = stackalloc int[Limits.TrackCount];
        Span<int> cursorOffsets = stackalloc int[Limits.TrackCount];
        Span<int> activeKeys = stackalloc int[Limits.TrackCount];
        int runningOffset = 0;
        int activeCount = 0;

        for (int i = 0; i < Limits.TrackCount; i++)
        {
            int c = trackCounts[i];
            if (c > 0)
            {
                activeKeys[activeCount++] = i;
                trackOffsets[i] = runningOffset;
                cursorOffsets[i] = runningOffset;
                runningOffset += c;
            }
        }

        int[] activeKeysArray = activeKeys.Slice(0, activeCount).ToArray();
        int[] trackOffsetsCopy = trackOffsets.ToArray();
        int[] trackCountsCopy = trackCounts.ToArray();

        Clip[] partitioned = ArrayPool<Clip>.Shared.Rent(count);

        try
        {
            for (int i = 0; i < count; i++)
            {
                Clip clip = inputSpan[i];
                partitioned[cursorOffsets[clip.Track.Index]++] = clip;
            }

            Timeline timeline = TimelineOperations.ActiveTimeline;
            Dictionary<Clip, Clip>?[] trackSplitMaps = new Dictionary<Clip, Clip>?[activeCount];

            Parallel.For(
                0,
                activeCount,
                idx =>
                {
                    int trackIdx = activeKeysArray[idx];
                    int trackCount = trackCountsCopy[trackIdx];
                    int offset = trackOffsetsCopy[trackIdx];

                    Span<Clip> trackClips = partitioned.AsSpan(offset, trackCount);
                    Track track = timeline.Tracks[trackIdx];

                    if (ripple)
                    {
                        ApplyRippleResize(track, trackClips, edge, delta, ref trackSplitMaps[idx]);
                    }
                    else
                    {
                        ApplyStandardResize(
                            track,
                            trackClips,
                            edge,
                            delta,
                            ref trackSplitMaps[idx]
                        );
                    }
                }
            );

            UpdateTransitionsAfterResize(timeline, activeKeysArray, activeCount, trackSplitMaps);

            long tEnd = Stopwatch.GetTimestamp();
            LastResizeProfile = new ResizeProfileTelemetry
            {
                TotalNs = (tEnd - t0) * nsPerTick,
                AllocatedBytes = GC.GetAllocatedBytesForCurrentThread() - bytesStart,
            };
        }
        finally
        {
            ArrayPool<Clip>.Shared.Return(partitioned, clearArray: false);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void UpdateTransitionsAfterResize(
        Timeline timeline,
        int[] activeKeysArray,
        int activeCount,
        Dictionary<Clip, Clip>?[] trackSplitMaps
    )
    {
        bool anyTransitions = false;
        for (int i = 0; i < activeCount; i++)
        {
            int trackIdx = activeKeysArray[i];
            Track track = timeline.Tracks[trackIdx];
            if (track.Transitions.Count > 0)
            {
                anyTransitions = true;
                break;
            }
        }

        if (!anyTransitions)
            return;

        for (int i = 0; i < activeCount; i++)
        {
            int trackIdx = activeKeysArray[i];
            Track track = timeline.Tracks[trackIdx];

            if (track.Transitions.Count == 0)
                continue;

            List<Transition> candidates = [.. track.Transitions];
            track.Transitions.Clear();

            var splitMap = trackSplitMaps[i];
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

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ApplyStandardResize(
        Track track,
        Span<Clip> resizingClips,
        ClipEdge edge,
        int requestedDelta,
        ref Dictionary<Clip, Clip>? splitMap
    )
    {
        bool hasExpansion = false;
        int deleteCount = 0;

        for (int i = 1; i < resizingClips.Length; i++)
        {
            if (resizingClips[i].Start < resizingClips[i - 1].Start)
            {
                resizingClips.Sort(static (a, b) => a.Start.CompareTo(b.Start));
                break;
            }
        }

        Span<bool> isDeleted = stackalloc bool[resizingClips.Length];

        for (int i = 0; i < resizingClips.Length; i++)
        {
            Clip clip = resizingClips[i];

            if (edge == ClipEdge.Head)
            {
                int minDelta = GetHeadMinDelta(clip);

                if (requestedDelta >= clip.Duration)
                {
                    isDeleted[i] = true;
                    deleteCount++;
                    continue;
                }

                int effectiveDelta = Math.Max(requestedDelta, minDelta);
                if (effectiveDelta == 0)
                    continue;

                if (effectiveDelta < 0)
                    hasExpansion = true;

                if (SpeedRamp.TryGetActive(clip, out EffectInstance rampInst))
                {
                    int oldSpan = SpeedRamp.GetStoredSourceSpan(rampInst);
                    double baseDelta = SpeedRamp.TimelineToBaseFrame(rampInst, effectiveDelta);
                    int consumed = (int)Math.Round(SpeedRamp.SourceOffsetAt(clip, rampInst, effectiveDelta));
                    clip.Start += effectiveDelta;
                    clip.Duration -= effectiveDelta;
                    clip.SourceIn = Math.Max(0, clip.SourceIn + consumed);
                    int newSpan = Math.Max(1, (oldSpan > 0 ? oldSpan : clip.SourceDuration) - consumed);
                    SpeedRampTimeline.SetSourceSpan(clip, rampInst.Ref, newSpan);
                    SpeedRampTimeline.ShiftSpeedKeys(clip, rampInst.Ref, -(int)Math.Round(baseDelta));
                }
                else
                {
                    clip.Start += effectiveDelta;
                    clip.Duration -= effectiveDelta;
                    clip.SourceIn = Math.Max(
                        0,
                        clip.SourceIn + (int)Math.Round(effectiveDelta * clip.Speed)
                    );
                }
            }
            else
            {
                int maxDelta = GetTailMaxDelta(clip);

                if (requestedDelta <= -clip.Duration)
                {
                    isDeleted[i] = true;
                    deleteCount++;
                    continue;
                }

                int effectiveDelta = Math.Min(requestedDelta, maxDelta);
                if (effectiveDelta == 0)
                    continue;

                if (effectiveDelta > 0)
                    hasExpansion = true;

                clip.Duration += effectiveDelta;
                if (SpeedRamp.TryGetActive(clip, out EffectInstance rampInst))
                {
                    int newSpan = Math.Max(1, (int)Math.Round(SpeedRamp.SourceOffsetAt(clip, rampInst, clip.Duration)));
                    SpeedRampTimeline.SetSourceSpan(clip, rampInst.Ref, newSpan);
                }
            }
        }

        List<Clip> sourceList = track.Clips;
        Span<Clip> sourceSpan = CollectionsMarshal.AsSpan(sourceList);

        if (
            sourceSpan.Length == resizingClips.Length
            && ReferenceEquals(sourceSpan[0], resizingClips[0])
        )
        {
            sourceList.Clear();
        }
        else
        {
            int writeIdx = 0;
            int moveIdx = 0;

            for (int j = 0; j < sourceSpan.Length; j++)
            {
                Clip c = sourceSpan[j];
                if (moveIdx < resizingClips.Length && ReferenceEquals(c, resizingClips[moveIdx]))
                {
                    moveIdx++;
                }
                else
                {
                    sourceSpan[writeIdx++] = c;
                }
            }

            if (writeIdx == 0)
            {
                sourceList.Clear();
            }
            else if (writeIdx < sourceList.Count)
            {
                sourceList.RemoveRange(writeIdx, sourceList.Count - writeIdx);
            }
        }

        int survivingCount = resizingClips.Length - deleteCount;
        if (survivingCount > 0)
        {
            Clip[] survivors = ArrayPool<Clip>.Shared.Rent(survivingCount);
            int sIdx = 0;
            for (int i = 0; i < resizingClips.Length; i++)
            {
                if (!isDeleted[i])
                {
                    survivors[sIdx++] = resizingClips[i];
                }
            }

            Span<Clip> survivorSpan = survivors.AsSpan(0, survivingCount);
            if (survivingCount > 1)
            {
                survivorSpan.Sort(static (a, b) => a.Start.CompareTo(b.Start));
            }

            if (hasExpansion)
            {
                MergeMovedTracks(track.Clips, survivorSpan, ref splitMap);
            }
            else
            {
                track.Clips.AddRange(survivorSpan);
                track.Clips.Sort(static (a, b) => a.Start.CompareTo(b.Start));
            }

            ArrayPool<Clip>.Shared.Return(survivors, clearArray: false);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ApplyRippleResize(
        Track track,
        Span<Clip> resizingClips,
        ClipEdge edge,
        int delta,
        ref Dictionary<Clip, Clip>? splitMap
    )
    {
        ApplyStandardResize(track, resizingClips, edge, delta, ref splitMap);

        int shiftDelta = edge == ClipEdge.Head ? -delta : delta;
        int boundaryFrame = 0;
        for (int i = 0; i < resizingClips.Length; i++)
        {
            int end = resizingClips[i].End;
            if (end > boundaryFrame)
                boundaryFrame = end;
        }

        for (int i = 0; i < track.Clips.Count; i++)
        {
            Clip c = track.Clips[i];
            if (c.Start >= boundaryFrame)
            {
                c.Start = Math.Max(0, c.Start + shiftDelta);
            }
        }
    }
}