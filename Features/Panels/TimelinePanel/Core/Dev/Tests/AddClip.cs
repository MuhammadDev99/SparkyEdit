using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace SparkyEdit.TimelinePanel.Core.Dev;

public class AddClip : ITest
{
    private const int ExistingClipsCount = 30_000;
    private const int IncomingClipsCount = 30_000;
    private const int Seed = 42;

    public static void Test()
    {
        TestLogic();
        TestPerformance();
    }

    public static void TestLogic()
    {
        SparkyLogger.Log("==============================================", group: "Tests");
        SparkyLogger.Log("🧪 Running 6 Interval Collision Tests", group: "Tests");
        SparkyLogger.Log("==============================================\n", group: "Tests");

        RunCase(
            caseNumber: 1,
            title: "Disjoint / No Overlap (Clips remain untouched)",
            existingClips: [
                new() { Id = 1, Start = 100, Duration = 50, Type = ClipType.Video, Track = null! }
            ],
            incomingClips: [
                new() { Id = 2, Start = 200, Duration = 50, Type = ClipType.Video, Track = null! }
            ],
            expected: [(1, 100, 150), (2, 200, 250)]
        );

        RunCase(
            caseNumber: 2,
            title: "Tail Overlap (Incoming trims tail of Existing)",
            existingClips: [
                new() { Id = 1, Start = 100, Duration = 60, Type = ClipType.Video, Track = null! }
            ],
            incomingClips: [
                new() { Id = 2, Start = 140, Duration = 50, Type = ClipType.Video, Track = null! }
            ],
            expected: [(1, 100, 140), (2, 140, 190)]
        );

        RunCase(
            caseNumber: 3,
            title: "Head Overlap (Incoming trims head of Existing)",
            existingClips: [
                new() { Id = 1, Start = 100, Duration = 60, SourceIn = 0, Type = ClipType.Video, Track = null! }
            ],
            incomingClips: [
                new() { Id = 2, Start = 80, Duration = 40, Type = ClipType.Video, Track = null! }
            ],
            expected: [(2, 80, 120), (1, 120, 160)]
        );

        RunCase(
            caseNumber: 4,
            title: "Punch-Hole (Incoming splits Existing into 2 clips)",
            existingClips: [
                new() { Id = 1, Start = 100, Duration = 100, SourceIn = 0, Type = ClipType.Video, Track = null! }
            ],
            incomingClips: [
                new() { Id = 2, Start = 130, Duration = 30, Type = ClipType.Video, Track = null! }
            ],
            expected: [(1, 100, 130), (2, 130, 160), (-1, 160, 200)]
        );

        RunCase(
            caseNumber: 5,
            title: "Total Overwrite (Incoming completely envelops Existing)",
            existingClips: [
                new() { Id = 1, Start = 120, Duration = 40, Type = ClipType.Video, Track = null! }
            ],
            incomingClips: [
                new() { Id = 2, Start = 100, Duration = 80, Type = ClipType.Video, Track = null! }
            ],
            expected: [(2, 100, 180)]
        );

        RunCase(
            caseNumber: 6,
            title: "Exact Match Overwrite (Incoming has exact same Start & End)",
            existingClips: [
                new() { Id = 1, Start = 100, Duration = 50, Type = ClipType.Video, Track = null! }
            ],
            incomingClips: [
                new() { Id = 2, Start = 100, Duration = 50, Type = ClipType.Video, Track = null! }
            ],
            expected: [(2, 100, 150)]
        );

        SparkyLogger.Log("\nAll collision test scenarios evaluated.\n", group: "Tests");
    }

    public static void TestPerformance()
    {
        SparkyLogger.Log("==============================================", group: "Tests");
        SparkyLogger.Log("🚀 Running Add() Benchmark (Worst-Case Stress)", group: "Tests");
        SparkyLogger.Log("==============================================", group: "Tests");

        SparkyLogger.Log("Warming up JIT...", group: "Tests");
        RunBenchmarkPass(100, 100, isWarmup: true);

        SparkyLogger.Log($"Benchmarking: {ExistingClipsCount:N0} existing clips vs {IncomingClipsCount:N0} incoming clips...", group: "Tests");
        RunBenchmarkPass(ExistingClipsCount, IncomingClipsCount, isWarmup: false);

        SparkyLogger.Log("==============================================\n", group: "Tests");
    }

    private static void RunBenchmarkPass(int existingCount, int incomingCount, bool isWarmup)
    {
        Random rng = new(Seed);

        Timeline benchmarkTimeline = new()
        {
            Id = 9999,
            FrameRate = FrameRate.Fps30,
            Name = "Benchmark Timeline"
        };
        TimelineEditor.Timeline.SetActive(benchmarkTimeline);

        int tracksUsed = 16;
        for (int i = 0; i < tracksUsed; i++)
        {
            benchmarkTimeline.EnsureTrackExists(i);
        }
        Track[] activeTracks = benchmarkTimeline.Tracks.Take(tracksUsed).ToArray();

        int clipsPerTrack = existingCount / tracksUsed;
        foreach (Track track in activeTracks)
        {
            int currentFrame = 100;
            for (int i = 0; i < clipsPerTrack; i++)
            {
                int duration = rng.Next(30, 150);
                int gap = rng.Next(10, 60);

                track.Clips.Add(new Clip
                {
                    Track = track,
                    Type = ClipType.Video,
                    Start = currentFrame,
                    Duration = duration
                });

                currentFrame += duration + gap;
            }
        }

        List<Clip> incomingClips = new(incomingCount);
        for (int i = 0; i < incomingCount; i++)
        {
            Track targetTrack = activeTracks[rng.Next(tracksUsed)];
            int start = rng.Next(100, 500_000);
            int duration = rng.Next(30, 200);

            incomingClips.Add(new Clip
            {
                Track = targetTrack,
                Type = ClipType.Video,
                Start = start,
                Duration = duration
            });
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long bytesStart = GC.GetAllocatedBytesForCurrentThread();
        int gen0Start = GC.CollectionCount(0);
        int gen1Start = GC.CollectionCount(1);
        int gen2Start = GC.CollectionCount(2);
        long tStart = Stopwatch.GetTimestamp();

        TimelineEditor.Clips.Add(incomingClips);

        long tEnd = Stopwatch.GetTimestamp();
        long bytesEnd = GC.GetAllocatedBytesForCurrentThread();

        if (isWarmup) return;

        double totalMs = (tEnd - tStart) * (1_000.0 / Stopwatch.Frequency);
        long allocatedBytes = bytesEnd - bytesStart;
        var p = ClipOperations.LastProfile;

        SparkyLogger.Log("\n--- Detailed Phase Breakdown ---", group: "Tests");
        SparkyLogger.Log($"0. Limit Check    : {p.LimitCheckNs,12:N0} ns ({p.LimitCheckNs / 1_000_000.0,6:F2} ms) | {(p.LimitCheckNs / p.TotalNs) * 100,5:F1}%", group: "Tests");
        SparkyLogger.Log($"1. Global Radix   : {p.GlobalSortNs,12:N0} ns ({p.GlobalSortNs / 1_000_000.0,6:F2} ms) | {(p.GlobalSortNs / p.TotalNs) * 100,5:F1}%", group: "Tests");
        SparkyLogger.Log($"2. Bucketing      : {p.BucketingNs,12:N0} ns ({p.BucketingNs / 1_000_000.0,6:F2} ms) | {(p.BucketingNs / p.TotalNs) * 100,5:F1}%", group: "Tests");
        SparkyLogger.Log($"3. Parallel Merge : {p.ParallelMergeNs,12:N0} ns ({p.ParallelMergeNs / 1_000_000.0,6:F2} ms) | {(p.ParallelMergeNs / p.TotalNs) * 100,5:F1}%", group: "Tests");
        SparkyLogger.Log($"---------------------------------------------------------", group: "Tests");
        SparkyLogger.Log($"CORE ALGORITHM    : {p.TotalNs,12:N0} ns ({p.TotalNs / 1_000_000.0,6:F2} ms)", group: "Tests");
        SparkyLogger.Log($"TOTAL (Start-End) : {totalMs,12:F2} ms", group: "Tests");
        SparkyLogger.Log($"---------------------------------------------------------", group: "Tests");

        SparkyLogger.Log("\n--- Memory & GC Telemetry ---", group: "Tests");
        SparkyLogger.Log($"Allocated Memory: {allocatedBytes:N0} bytes ({allocatedBytes / (1024.0 * 1024.0):F2} MB)", group: "Tests");
        SparkyLogger.Log($"GC Gen 0 Colls  : {GC.CollectionCount(0) - gen0Start}", group: "Tests");
        SparkyLogger.Log($"GC Gen 1 Colls  : {GC.CollectionCount(1) - gen1Start}", group: "Tests");
        SparkyLogger.Log($"GC Gen 2 Colls  : {GC.CollectionCount(2) - gen2Start}", group: "Tests");
        SparkyLogger.Log($"Punch-Hole Clones: {p.PunchHolesCloned:N0} objects instantiated", group: "Tests");
        SparkyLogger.Log($"Clips in Timeline: {benchmarkTimeline.ClipCount:N0}", group: "Tests");

        var tp = ChangeTracker.LastProfile;
        SparkyLogger.Log("\n--- ChangeTracker Sub-Breakdown ---", group: "Tests");
        SparkyLogger.Log($"  • Snapshot (Begin) : {tp.SnapshotAllocNs,10:N0} ns ({tp.SnapshotAllocNs / 1_000_000.0,6:F2} ms)", group: "Tests");
        SparkyLogger.Log($"  • Clip Diffing     : {tp.DiffTracksNs,10:N0} ns ({tp.DiffTracksNs / 1_000_000.0,6:F2} ms)", group: "Tests");
        SparkyLogger.Log($"  • Deleted Scan     : {tp.DeletedScanNs,10:N0} ns ({tp.DeletedScanNs / 1_000_000.0,6:F2} ms)", group: "Tests");
        SparkyLogger.Log($"  • Track Diffing    : {tp.TrackDiffNs,10:N0} ns ({tp.TrackDiffNs / 1_000_000.0,6:F2} ms)", group: "Tests");
        SparkyLogger.Log($"  • Event Emission   : {tp.EmitNs,10:N0} ns ({tp.EmitNs / 1_000_000.0,6:F2} ms)", group: "Tests");
        SparkyLogger.Log($"  TOTAL TRACKER      : {tp.TotalTrackerNs,10:N0} ns ({tp.TotalTrackerNs / 1_000_000.0,6:F2} ms)", group: "Tests");
        SparkyLogger.Log($"---------------------------------------------------------", group: "Tests");
    }

    private static void RunCase(
        int caseNumber,
        string title,
        List<Clip> existingClips,
        List<Clip> incomingClips,
        (int ExpectedId, int ExpectedStart, int ExpectedEnd)[] expected)
    {
        Timeline timeline = new()
        {
            Id = caseNumber,
            FrameRate = FrameRate.Fps30,
            Name = $"Test Case {caseNumber}"
        };
        TimelineEditor.Timeline.SetActive(timeline);
        Track track = timeline.Tracks[0];

        foreach (var c in existingClips)
        {
            c.Track = track;
            track.Clips.Add(c);
        }

        foreach (var c in incomingClips)
        {
            c.Track = track;
        }

        TimelineEditor.Clips.Add(incomingClips);

        bool passed = true;
        List<string> errors = [];

        if (track.Clips.Count != expected.Length)
        {
            passed = false;
            errors.Add($"Expected {expected.Length} clips, but got {track.Clips.Count}.");
        }
        else
        {
            for (int i = 0; i < expected.Length; i++)
            {
                var actual = track.Clips[i];
                var exp = expected[i];

                if (exp.ExpectedId != -1 && actual.Id != exp.ExpectedId)
                {
                    passed = false;
                    errors.Add($"Clip #{i}: Expected Id={exp.ExpectedId}, got Id={actual.Id}");
                }
                if (actual.Start != exp.ExpectedStart)
                {
                    passed = false;
                    errors.Add($"Clip #{i}: Expected Start={exp.ExpectedStart}, got Start={actual.Start}");
                }
                if (actual.End != exp.ExpectedEnd)
                {
                    passed = false;
                    errors.Add($"Clip #{i}: Expected End={exp.ExpectedEnd}, got End={actual.End}");
                }
            }
        }

        string caseHeader = $"Case {caseNumber}: {title} ... ";
        if (passed)
        {
            SparkyLogger.Log(caseHeader + "PASSED ✓", group: "Tests");
        }
        else
        {
            SparkyLogger.Log(caseHeader + "FAILED ✗", group: "Tests");
            foreach (var err in errors)
            {
                SparkyLogger.Log($"   └── ⚠️ {err}", group: "Tests");
            }
        }

        var resultSummary = track.Clips.Select(c => new
        {
            c.Id,
            c.Start,
            c.End,
            c.Duration,
            c.SourceIn
        });
        Utils.PrintJson(resultSummary);
        SparkyLogger.Log(new string('-', 50), group: "Tests");
    }
}
