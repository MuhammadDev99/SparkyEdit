using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace SparkyEdit.TimelinePanel.Core;

public struct MoveProfileTelemetry
{
    public double ValidationNs;
    public double PartitionNs;
    public double LiftNs;
    public double ParallelMergeNs;
    public double TotalNs;
    public long AllocatedBytes;
}

public partial class ClipOperations : IClipOperations
{
    public static MoveProfileTelemetry LastMoveProfile;

    public void Move(IReadOnlyList<Clip> clips, int trackDelta, int frameDelta)
    {
        using var _ = ChangeTracker.Track(label: "Move Clips");
        ArgumentNullException.ThrowIfNull(clips);
        int count = clips.Count;
        if (count == 0)
            return;
        if (trackDelta == 0 && frameDelta == 0)
            return;

        Timeline timeline = TimelineOperations.ActiveTimeline;

        ReadOnlySpan<Clip> inputSpan = clips is List<Clip> l
            ? CollectionsMarshal.AsSpan(l)
            : CollectionsMarshal.AsSpan(clips.ToList());

        double nsPerTick = 1_000_000_000.0 / Stopwatch.Frequency;
        long bytesStart = GC.GetAllocatedBytesForCurrentThread();
        long t0 = Stopwatch.GetTimestamp();

        // 1. Validation & Auto-Expansion of tracks
        int minStart = int.MaxValue;
        int maxTargetTrackIndex = -1;
        Span<bool> trackValidated = stackalloc bool[Limits.TrackCount];
        Span<int> trackCounts = stackalloc int[Limits.TrackCount];

        for (int i = 0; i < count; i++)
        {
            Clip clip = inputSpan[i];
            int s = clip.Start;
            if (s < minStart)
                minStart = s;

            Track sourceTrack = clip.Track ?? throw ClipErrors.MissingTrack(clip.Id);
            int key = sourceTrack.Index;
            trackCounts[key]++;

            if (!trackValidated[key])
            {
                trackValidated[key] = true;

                if (sourceTrack.IsLocked)
                {
                    throw ClipErrors.TrackLocked(sourceTrack.Label);
                }

                int newTrackIndex = sourceTrack.Index + trackDelta;
                if (newTrackIndex < 0 || newTrackIndex >= Limits.TrackCount)
                {
                    throw ClipErrors.TrackIndexOutOfBounds(newTrackIndex);
                }

                if (newTrackIndex > maxTargetTrackIndex)
                {
                    maxTargetTrackIndex = newTrackIndex;
                }
            }
        }

        if (minStart + frameDelta < 0)
        {
            for (int i = 0; i < count; i++)
            {
                int newStart = inputSpan[i].Start + frameDelta;
                if (newStart < 0)
                    throw ClipErrors.NegativeFrame(newStart);
            }
        }

        // Auto-expand tracks if moving clips down past current track count
        if (maxTargetTrackIndex >= timeline.Tracks.Count)
        {
            timeline.EnsureTrackExists(maxTargetTrackIndex);
        }

        // Validate target track locks
        for (int i = 0; i < count; i++)
        {
            int targetIdx = inputSpan[i].Track.Index + trackDelta;
            Track targetTrack = timeline.Tracks[targetIdx];
            if (targetTrack.IsLocked)
            {
                throw ClipErrors.TrackLocked(targetTrack.Label);
            }
        }

        long t1 = Stopwatch.GetTimestamp();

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

            long t2 = Stopwatch.GetTimestamp();

            for (int idx = 0; idx < activeCount; idx++)
            {
                int trackIdx = activeKeysArray[idx];
                int trackCount = trackCountsCopy[trackIdx];
                int offset = trackOffsetsCopy[trackIdx];

                Span<Clip> movingSlice = partitioned.AsSpan(offset, trackCount);

                for (int i = 1; i < movingSlice.Length; i++)
                {
                    if (movingSlice[i].Start < movingSlice[i - 1].Start)
                    {
                        movingSlice.Sort(static (a, b) => a.Start.CompareTo(b.Start));
                        break;
                    }
                }

                Track sourceTrack = timeline.Tracks[trackIdx];
                Track targetTrack = timeline.Tracks[trackIdx + trackDelta];

                List<Clip> sourceList = sourceTrack.Clips;
                Span<Clip> sourceSpan = CollectionsMarshal.AsSpan(sourceList);

                if (
                    sourceSpan.Length == trackCount
                    && ReferenceEquals(sourceSpan[0], movingSlice[0])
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
                        if (
                            moveIdx < movingSlice.Length
                            && ReferenceEquals(c, movingSlice[moveIdx])
                        )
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

                for (int j = 0; j < movingSlice.Length; j++)
                {
                    Clip c = movingSlice[j];
                    c.Start += frameDelta;
                    c.Track = targetTrack;
                }
            }

            long t3 = Stopwatch.GetTimestamp();

            Dictionary<Clip, Clip>?[] trackSplitMaps = new Dictionary<Clip, Clip>?[activeCount];

            Parallel.For(
                0,
                activeCount,
                idx =>
                {
                    int trackIdx = activeKeysArray[idx];
                    int trackCount = trackCountsCopy[trackIdx];
                    int offset = trackOffsetsCopy[trackIdx];

                    ReadOnlySpan<Clip> movingSlice = partitioned.AsSpan(offset, trackCount);
                    Track targetTrack = timeline.Tracks[trackIdx + trackDelta];

                    MergeMovedTracks(targetTrack.Clips, movingSlice, ref trackSplitMaps[idx]);
                }
            );

            SeparateCarvedHalves(timeline, trackSplitMaps);

            UpdateTransitionsAfterMove(
                timeline,
                activeKeysArray,
                activeCount,
                trackDelta,
                trackSplitMaps
            );

            long tEnd = Stopwatch.GetTimestamp();

            LastMoveProfile = new MoveProfileTelemetry
            {
                ValidationNs = (t1 - t0) * nsPerTick,
                PartitionNs = (t2 - t1) * nsPerTick,
                LiftNs = (t3 - t2) * nsPerTick,
                ParallelMergeNs = (tEnd - t3) * nsPerTick,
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
    private static void UpdateTransitionsAfterMove(
        Timeline timeline,
        int[] activeKeysArray,
        int activeCount,
        int trackDelta,
        Dictionary<Clip, Clip>?[] trackSplitMaps
    )
    {
        Span<bool> affectedTracks = stackalloc bool[Limits.TrackCount];
        for (int idx = 0; idx < activeCount; idx++)
        {
            int sourceIdx = activeKeysArray[idx];
            affectedTracks[sourceIdx] = true;
            affectedTracks[sourceIdx + trackDelta] = true;
        }

        bool anyTransitions = false;
        for (int i = 0; i < timeline.Tracks.Count; i++)
        {
            if (affectedTracks[i] && timeline.Tracks[i].Transitions.Count > 0)
            {
                anyTransitions = true;
                break;
            }
        }

        if (!anyTransitions)
            return;

        Dictionary<Clip, Clip>? combinedSplitMap = null;
        for (int i = 0; i < activeCount; i++)
        {
            var m = trackSplitMaps[i];
            if (m != null)
            {
                if (combinedSplitMap == null)
                {
                    combinedSplitMap = m;
                }
                else
                {
                    foreach (var kvp in m)
                    {
                        combinedSplitMap[kvp.Key] = kvp.Value;
                    }
                }
            }
        }

        List<Transition> candidates = [];
        for (int i = 0; i < timeline.Tracks.Count; i++)
        {
            if (affectedTracks[i])
            {
                Track t = timeline.Tracks[i];
                if (t.Transitions.Count > 0)
                {
                    candidates.AddRange(t.Transitions);
                    t.Transitions.Clear();
                }
            }
        }

        if (combinedSplitMap != null)
        {
            for (int i = 0; i < candidates.Count; i++)
            {
                Transition tr = candidates[i];
                if (tr.ClipLeft != null)
                {
                    Clip current = tr.ClipLeft;
                    while (combinedSplitMap.TryGetValue(current, out var next))
                    {
                        current = next;
                    }
                    tr.ClipLeft = current;
                }
            }
        }

        List<Transition> validTransitions = new(candidates.Count);
        for (int i = 0; i < candidates.Count; i++)
        {
            Transition tr = candidates[i];
            if (ValidateAndUpdateTransition(tr))
            {
                validTransitions.Add(tr);
            }
        }

        ResolveDualTransitionOverlaps(validTransitions);

        for (int i = 0; i < validTransitions.Count; i++)
        {
            Transition tr = validTransitions[i];
            if (IsTransitionStillValid(tr))
            {
                Track? destTrack = tr.ClipLeft?.Track ?? tr.ClipRight?.Track;
                destTrack?.Transitions.Add(tr);
            }
        }

        for (int i = 0; i < timeline.Tracks.Count; i++)
        {
            if (affectedTracks[i])
            {
                Track t = timeline.Tracks[i];
                if (t.Transitions.Count > 1)
                {
                    t.Transitions.Sort(static (a, b) => a.Start.CompareTo(b.Start));
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ResolveDualTransitionOverlaps(List<Transition> transitions)
    {
        if (transitions.Count < 2)
            return;

        Dictionary<Clip, Transition> headMap = new(transitions.Count);
        Dictionary<Clip, Transition> tailMap = new(transitions.Count);

        for (int i = 0; i < transitions.Count; i++)
        {
            Transition tr = transitions[i];
            if (tr.ClipRight != null)
                headMap[tr.ClipRight] = tr;
            if (tr.ClipLeft != null)
                tailMap[tr.ClipLeft] = tr;
        }

        foreach (var (clip, headTr) in headMap)
        {
            if (tailMap.TryGetValue(clip, out var tailTr))
            {
                int h = headTr.RightDuration;
                int t = tailTr.LeftDuration;

                if (h + t > clip.Duration)
                {
                    int avail = Math.Max(0, clip.Duration);
                    int sum = h + t;

                    int newH = sum > 0 ? (int)Math.Round((double)avail * h / sum) : 0;
                    int newT = avail - newH;

                    headTr.RightDuration = newH;
                    tailTr.LeftDuration = newT;
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsTransitionStillValid(Transition tr)
    {
        return tr.Type switch
        {
            TransitionType.Between => tr.LeftDuration + tr.RightDuration > 0,
            TransitionType.Head => tr.RightDuration > 0 && tr.LeftDuration + tr.RightDuration > 0,
            TransitionType.Tail => tr.LeftDuration > 0 && tr.LeftDuration + tr.RightDuration > 0,
            _ => false,
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ValidateAndUpdateTransition(Transition tr)
    {
        if (tr == null)
            return false;

        switch (tr.Type)
        {
            case TransitionType.Between:
                {
                    if (tr.ClipLeft == null || tr.ClipRight == null)
                        return false;
                    if (!IsClipAlive(tr.ClipLeft) || !IsClipAlive(tr.ClipRight))
                        return false;

                    if (tr.ClipLeft.Track != tr.ClipRight.Track)
                        return false;
                    if (tr.ClipLeft.End != tr.ClipRight.Start)
                        return false;

                    if (tr.LeftDuration > tr.ClipLeft.Duration)
                        tr.LeftDuration = tr.ClipLeft.Duration;
                    if (tr.RightDuration > tr.ClipRight.Duration)
                        tr.RightDuration = tr.ClipRight.Duration;

                    tr.LeftDuration = Math.Max(0, tr.LeftDuration);
                    tr.RightDuration = Math.Max(0, tr.RightDuration);

                    return tr.LeftDuration + tr.RightDuration > 0;
                }

            case TransitionType.Head:
                {
                    if (tr.ClipRight == null || !IsClipAlive(tr.ClipRight))
                        return false;

                    if (tr.RightDuration > tr.ClipRight.Duration)
                        tr.RightDuration = tr.ClipRight.Duration;
                    tr.RightDuration = Math.Max(0, tr.RightDuration);

                    return tr.RightDuration > 0 && tr.LeftDuration + tr.RightDuration > 0;
                }

            case TransitionType.Tail:
                {
                    if (tr.ClipLeft == null || !IsClipAlive(tr.ClipLeft))
                        return false;

                    if (tr.LeftDuration > tr.ClipLeft.Duration)
                        tr.LeftDuration = tr.ClipLeft.Duration;
                    tr.LeftDuration = Math.Max(0, tr.LeftDuration);

                    return tr.LeftDuration > 0 && tr.LeftDuration + tr.RightDuration > 0;
                }

            default:
                return false;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsClipAlive(Clip? clip)
    {
        if (clip == null || clip.Duration <= 0 || clip.Track == null)
            return false;

        List<Clip> trackClips = clip.Track.Clips;
        int count = trackClips.Count;
        if (count == 0)
            return false;

        ReadOnlySpan<Clip> span = CollectionsMarshal.AsSpan(trackClips);
        int low = 0;
        int high = count - 1;
        int targetStart = clip.Start;

        while (low <= high)
        {
            int mid = (low + high) >> 1;
            int midStart = span[mid].Start;
            if (midStart == targetStart)
            {
                return ReferenceEquals(span[mid], clip);
            }
            if (midStart < targetStart)
            {
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void MergeMovedTracks(List<Clip> targetList, ReadOnlySpan<Clip> incSpan)
    {
        Dictionary<Clip, Clip>? dummy = null;
        MergeMovedTracks(targetList, incSpan, ref dummy);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void MergeMovedTracks(
        List<Clip> targetList,
        ReadOnlySpan<Clip> incSpan,
        ref Dictionary<Clip, Clip>? splitMap
    )
    {
        if (incSpan.Length == 0)
            return;

        // Incoming clips must not overlap each other. Callers are expected to guarantee that, but this is the
        // last line of defence for the track invariant, so verify (one cheap linear pass) and repair if needed.
        Clip[]? sanitized = null;
        if (HasIncomingOverlap(incSpan))
        {
            sanitized = SanitizeIncoming(incSpan, out int sanitizedCount);
            incSpan = sanitized.AsSpan(0, sanitizedCount);
        }

        try
        {
            MergeSanitized(targetList, incSpan, ref splitMap);
        }
        finally
        {
            if (sanitized != null)
                ArrayPool<Clip>.Shared.Return(sanitized, clearArray: true);
        }
    }

    private static bool HasIncomingOverlap(ReadOnlySpan<Clip> inc)
    {
        for (int i = 1; i < inc.Length; i++)
        {
            if (inc[i].Start < inc[i - 1].End)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Makes the incoming clips mutually non-overlapping: sorted by start, and where two overlap the later one
    /// wins (the earlier one is trimmed at its tail, or dropped when nothing of it is left).
    /// </summary>
    private static Clip[] SanitizeIncoming(ReadOnlySpan<Clip> inc, out int count)
    {
        Clip[] result = ArrayPool<Clip>.Shared.Rent(inc.Length);
        inc.CopyTo(result);
        Span<Clip> span = result.AsSpan(0, inc.Length);
        span.Sort(static (a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : a.End.CompareTo(b.End));

        int write = 0;
        for (int i = 0; i < span.Length; i++)
        {
            Clip next = span[i];
            while (write > 0 && span[write - 1].End > next.Start)
            {
                Clip prev = span[write - 1];
                int newDuration = next.Start - prev.Start;
                if (newDuration <= 0)
                {
                    write--; // nothing of it is left
                    continue;
                }
                prev.Duration = newDuration;
                break;
            }
            span[write++] = next;
        }

        count = write;
        return result;
    }

    private static void MergeSanitized(
        List<Clip> targetList,
        ReadOnlySpan<Clip> incSpan,
        ref Dictionary<Clip, Clip>? splitMap
    )
    {
        int incCount = incSpan.Length;
        int exCount = targetList.Count;

        if (exCount == 0)
        {
            if (targetList.Capacity < incCount)
            {
                targetList.Capacity = incCount;
            }
            CollectionsMarshal.SetCount(targetList, incCount);
            incSpan.CopyTo(CollectionsMarshal.AsSpan(targetList));
            return;
        }

        ReadOnlySpan<Clip> exSpan = CollectionsMarshal.AsSpan(targetList);
        int maxPossible = exCount + incCount + 64;
        Clip[] buffer = ArrayPool<Clip>.Shared.Rent(maxPossible);

        try
        {
            int writeIdx = 0;
            int i = 0;
            int j = 0;
            Clip? ex = null;

            while (i < exCount || ex != null || j < incCount)
            {
                if (ex == null && i < exCount)
                {
                    ex = exSpan[i++];
                }

                if (j == incCount)
                {
                    if (ex != null)
                    {
                        buffer[writeIdx++] = ex;
                        ex = null;
                    }
                    while (i < exCount)
                        buffer[writeIdx++] = exSpan[i++];
                    break;
                }

                if (ex == null)
                {
                    while (j < incCount)
                        buffer[writeIdx++] = incSpan[j++];
                    break;
                }

                Clip inc = incSpan[j];

                if (ex.End <= inc.Start)
                {
                    buffer[writeIdx++] = ex;
                    ex = null;
                    continue;
                }

                if (inc.End <= ex.Start)
                {
                    buffer[writeIdx++] = inc;
                    j++;
                    continue;
                }

                int exStart = ex.Start;
                int exEnd = ex.End;
                int incStart = inc.Start;
                int incEnd = inc.End;

                if (exStart < incStart)
                {
                    ex.Duration = incStart - exStart;
                    buffer[writeIdx++] = ex;

                    if (exEnd > incEnd)
                    {
                        buffer[writeIdx++] = inc;
                        j++;
                        int cutDelta = incEnd - exStart;
                        int rightSourceIn = ex.SourceIn + (int)Math.Round(cutDelta * ex.Speed);
                        Clip rightClip = Clip.CloneWith(
                            ex,
                            start: incEnd,
                            duration: exEnd - incEnd,
                            sourceIn: rightSourceIn
                        );

                        splitMap ??= new Dictionary<Clip, Clip>();
                        splitMap[ex] = rightClip;

                        ex = rightClip;
                    }
                    else
                    {
                        ex = null;
                    }
                    continue;
                }

                if (exEnd > incEnd)
                {
                    buffer[writeIdx++] = inc;
                    j++;
                    int cutDelta = incEnd - exStart;
                    ex.Start = incEnd;
                    ex.Duration = exEnd - incEnd;
                    ex.SourceIn += (int)Math.Round(cutDelta * ex.Speed);
                }
                else
                {
                    ex = null;
                }
            }

            targetList.Clear();
            if (targetList.Capacity < writeIdx)
            {
                targetList.Capacity = writeIdx;
            }
            CollectionsMarshal.SetCount(targetList, writeIdx);
            buffer.AsSpan(0, writeIdx).CopyTo(CollectionsMarshal.AsSpan(targetList));
        }
        finally
        {
            ArrayPool<Clip>.Shared.Return(buffer, clearArray: false);
        }
    }
}
