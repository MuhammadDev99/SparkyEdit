using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace SparkyEdit.TimelinePanel.Core;

public struct AddProfileTelemetry
{
    public double LimitCheckNs;
    public double GlobalSortNs;
    public double BucketingNs;
    public double ParallelMergeNs;
    public double TotalNs;

    public long AllocatedBytes;
    public int Gen0Collections;
    public int Gen1Collections;
    public int Gen2Collections;

    public int PunchHolesCloned;
}

public partial class ClipOperations : IClipOperations
{
    public static AddProfileTelemetry LastProfile;

    private static void PrepareNew(Clip clip, Timeline timeline)
    {
        ArgumentNullException.ThrowIfNull(clip);

        clip.Track ??= timeline.EnsureTrackExists(clip.TrackIndex);
        if (clip.Duration < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(clip),
                clip.Duration,
                "Duration cannot be negative."
            );
        }
        if (clip.Start < 0)
        {
            throw ClipErrors.NegativeFrame(clip.Start);
        }
    }

    public void Add(IReadOnlyList<Clip> addedClips)
    {
        using var _ = ChangeTracker.Track(label: "Add Clips");
        ArgumentNullException.ThrowIfNull(addedClips);
        int addedCount = addedClips.Count;
        if (addedCount == 0)
            return;

        for (int i = 0; i < addedCount; i++)
        {
            PrepareNew(addedClips[i], TimelineOperations.ActiveTimeline);
        }

        double nsPerTick = 1_000_000_000.0 / Stopwatch.Frequency;
        Timeline timeline = TimelineOperations.ActiveTimeline;

        int gen0Start = GC.CollectionCount(0);
        int gen1Start = GC.CollectionCount(1);
        int gen2Start = GC.CollectionCount(2);
        long bytesStart = GC.GetAllocatedBytesForCurrentThread();
        int totalPunchHoles = 0;

        long t0 = Stopwatch.GetTimestamp();

        if (timeline.ClipCount + addedCount > Limits.ClipsCount)
        {
            throw ClipErrors.LimitExceeded(Limits.ClipsCount);
        }

        long t1 = Stopwatch.GetTimestamp();

        ReadOnlySpan<Clip> inputSpan = addedClips is List<Clip> l
            ? CollectionsMarshal.AsSpan(l)
            : CollectionsMarshal.AsSpan(addedClips.ToList());

        Clip[] sortedIncoming = new Clip[addedCount];
        Clip[] radixScratch = new Clip[addedCount];
        inputSpan.CopyTo(sortedIncoming);

        GlobalRadixSort(sortedIncoming, radixScratch);

        long t2 = Stopwatch.GetTimestamp();

        // Direct Index keying [0..511]
        Span<int> trackCounts = stackalloc int[Limits.TrackCount];
        Span<int> trackOffsets = stackalloc int[Limits.TrackCount];
        Span<int> cursorOffsets = stackalloc int[Limits.TrackCount];

        for (int i = 0; i < addedCount; i++)
        {
            Track tr = sortedIncoming[i].Track;
            if (tr.IsLocked)
                continue;
            trackCounts[tr.Index]++;
        }

        int runningOffset = 0;
        int activeCount = 0;
        Span<int> activeKeys = stackalloc int[Limits.TrackCount];

        for (int i = 0; i < Limits.TrackCount; i++)
        {
            int c = trackCounts[i];
            if (c > 0)
            {
                activeKeys[activeCount++] = i;
            }
            trackOffsets[i] = runningOffset;
            cursorOffsets[i] = runningOffset;
            runningOffset += c;
        }

        Clip[] partitionedClips = radixScratch;
        for (int i = 0; i < addedCount; i++)
        {
            Clip clip = sortedIncoming[i];
            Track tr = clip.Track;
            if (tr.IsLocked)
                continue;
            partitionedClips[cursorOffsets[tr.Index]++] = clip;
        }

        long t3 = Stopwatch.GetTimestamp();

        int[] activeKeysArray = activeKeys.Slice(0, activeCount).ToArray();
        int[] offsetsCopy = trackOffsets.ToArray();
        int[] countsCopy = trackCounts.ToArray();

        Dictionary<Clip, Clip>?[] trackSplitMaps = new Dictionary<Clip, Clip>?[activeCount];

        Parallel.For(
            0,
            activeCount,
            () => 0,
            (idx, state, localPunchHoles) =>
            {
                int trackIdx = activeKeysArray[idx];
                int count = countsCopy[trackIdx];
                int offset = offsetsCopy[trackIdx];

                ReadOnlySpan<Clip> trackIncoming = partitionedClips.AsSpan(offset, count);
                Track track = timeline.Tracks[trackIdx];

                List<Clip> flatIncoming = FlattenIncoming(trackIncoming, ref localPunchHoles);
                List<Clip> merged = MergeTracks(
                    track.Clips,
                    flatIncoming,
                    ref localPunchHoles,
                    ref trackSplitMaps[idx]
                );

                track.Clips.Clear();
                track.Clips.AddRange(merged);

                return localPunchHoles;
            },
            localResult => Interlocked.Add(ref totalPunchHoles, localResult)
        );

        SeparateCarvedHalves(timeline, trackSplitMaps);

        UpdateTransitionsAfterAdd(timeline, activeKeysArray, activeCount, trackSplitMaps);

        long tEnd = Stopwatch.GetTimestamp();

        if (timeline.ClipCount > Limits.ClipsCount)
        {
            throw ClipErrors.LimitExceeded(Limits.ClipsCount);
        }

        LastProfile = new AddProfileTelemetry
        {
            LimitCheckNs = (t1 - t0) * nsPerTick,
            GlobalSortNs = (t2 - t1) * nsPerTick,
            BucketingNs = (t3 - t2) * nsPerTick,
            ParallelMergeNs = (tEnd - t3) * nsPerTick,
            TotalNs = (tEnd - t0) * nsPerTick,

            AllocatedBytes = GC.GetAllocatedBytesForCurrentThread() - bytesStart,
            Gen0Collections = GC.CollectionCount(0) - gen0Start,
            Gen1Collections = GC.CollectionCount(1) - gen1Start,
            Gen2Collections = GC.CollectionCount(2) - gen2Start,
            PunchHolesCloned = totalPunchHoles,
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void UpdateTransitionsAfterAdd(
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
    private static void GlobalRadixSort(Clip[] a, Clip[] b)
    {
        int length = a.Length;
        const int R = 2048;
        const int Mask = 2047;

        Span<int> count0 = stackalloc int[R];
        Span<int> count1 = stackalloc int[R];

        for (int i = 0; i < length; i++)
        {
            uint val = (uint)a[i].Start;
            count0[(int)(val & Mask)]++;
            count1[(int)((val >> 11) & Mask)]++;
        }

        int s0 = 0,
            s1 = 0;
        for (int i = 0; i < R; i++)
        {
            int c0 = count0[i];
            count0[i] = s0;
            s0 += c0;
            int c1 = count1[i];
            count1[i] = s1;
            s1 += c1;
        }

        for (int i = 0; i < length; i++)
        {
            Clip clip = a[i];
            b[count0[(int)((uint)clip.Start & Mask)]++] = clip;
        }

        for (int i = 0; i < length; i++)
        {
            Clip clip = b[i];
            a[count1[(int)(((uint)clip.Start >> 11) & Mask)]++] = clip;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static List<Clip> FlattenIncoming(ReadOnlySpan<Clip> incoming, ref int punchHolesCount)
    {
        int length = incoming.Length;
        if (length == 0)
            return new List<Clip>(0);
        if (length == 1)
            return new List<Clip>(1) { incoming[0] };

        List<Clip> result = new(length);
        Clip prev = incoming[0];

        for (int k = 1; k < length; k++)
        {
            Clip curr = incoming[k];

            if (curr.Start >= prev.End)
            {
                result.Add(prev);
                prev = curr;
                continue;
            }

            if (curr.Start == prev.Start && curr.End >= prev.End)
            {
                prev = curr;
                continue;
            }

            int prevOriginalEnd = prev.End;
            int leftDuration = curr.Start - prev.Start;
            if (leftDuration > 0)
            {
                prev.Duration = leftDuration;
                result.Add(prev);
            }

            if (prevOriginalEnd > curr.End)
            {
                result.Add(curr);
                int cutDelta = curr.End - prev.Start;
                int rightSourceIn = prev.SourceIn + (int)Math.Round(cutDelta * prev.Speed);
                punchHolesCount++;
                prev = Clip.CloneWith(
                    prev,
                    start: curr.End,
                    duration: prevOriginalEnd - curr.End,
                    sourceIn: rightSourceIn
                );
            }
            else
            {
                prev = curr;
            }
        }

        result.Add(prev);
        return result;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static List<Clip> MergeTracks(
        List<Clip> existing,
        List<Clip> incoming,
        ref int punchHolesCount,
        ref Dictionary<Clip, Clip>? splitMap
    )
    {
        int exCount = existing.Count;
        int incCount = incoming.Count;

        if (exCount == 0)
            return incoming;
        if (incCount == 0)
            return existing;

        ReadOnlySpan<Clip> exSpan = CollectionsMarshal.AsSpan(existing);
        ReadOnlySpan<Clip> incSpan = CollectionsMarshal.AsSpan(incoming);

        List<Clip> result = new(exCount + incCount + 64);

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
                    result.Add(ex);
                    ex = null;
                }
                while (i < exCount)
                    result.Add(exSpan[i++]);
                break;
            }

            if (ex == null)
            {
                while (j < incCount)
                    result.Add(incSpan[j++]);
                break;
            }

            Clip inc = incSpan[j];

            if (ex.End <= inc.Start)
            {
                result.Add(ex);
                ex = null;
                continue;
            }

            if (inc.End <= ex.Start)
            {
                result.Add(inc);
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
                result.Add(ex);

                if (exEnd > incEnd)
                {
                    result.Add(inc);
                    j++;
                    int cutDelta = incEnd - exStart;
                    int rightSourceIn = ex.SourceIn + (int)Math.Round(cutDelta * ex.Speed);
                    punchHolesCount++;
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
                result.Add(inc);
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

        return result;
    }
}
