using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace SparkyEdit.TimelinePanel.Core.Dev;

public class ResizeClip : ITest
{
    private const int ExistingClipsCount = 30_000;
    private const int ResizingClipsCount = 30_000;
    private const int Seed = 42;

    public static void Test()
    {
        TestLogic();
        TestPerformance();
    }

    public static void TestLogic()
    {
        SparkyLogger.Log("==============================================", group: "Tests");
        SparkyLogger.Log("🧪 Running 4 Resize() Logic Tests", group: "Tests");
        SparkyLogger.Log("==============================================\n", group: "Tests");

        // 1. Tail Shrink
        RunCase(
            caseNumber: 1,
            title: "Tail Shrink (Clip duration reduces by 20 frames)",
            initialClips: [
                new() { Id = 1, Start = 100, Duration = 60, Type = ClipType.Video, Track = null! }
            ],
            action: track => TimelineEditor.Clips.Resize([track.Clips[0]], ClipEdge.Tail, delta: -20, ripple: false),
            expected: [(1, 100, 140)]
        );

        // 2. Tail Expand with Overwrite
        RunCase(
            caseNumber: 2,
            title: "Tail Expand Overwrite (Clip 1 expands right, trimming Clip 2)",
            initialClips: [
                new() { Id = 1, Start = 100, Duration = 50, Type = ClipType.Video, Track = null! },
                new() { Id = 2, Start = 170, Duration = 50, Type = ClipType.Video, Track = null! }
            ],
            action: track => TimelineEditor.Clips.Resize([track.Clips[0]], ClipEdge.Tail, delta: 40, ripple: false),
            expected: [(1, 100, 190), (2, 190, 220)]
        );

        // 3. Head Shrink
        RunCase(
            caseNumber: 3,
            title: "Head Shrink (Clip 1 head trims right by 15 frames)",
            initialClips: [
                new() { Id = 1, Start = 100, Duration = 50, Type = ClipType.Video, Track = null! }
            ],
            action: track => TimelineEditor.Clips.Resize([track.Clips[0]], ClipEdge.Head, delta: 15, ripple: false),
            expected: [(1, 115, 150)]
        );

        // 4. Head Expand with Overwrite
        RunCase(
            caseNumber: 4,
            title: "Head Expand Overwrite (Clip 2 head expands left, trimming Clip 1)",
            initialClips: [
                new() { Id = 1, Start = 50, Duration = 50, Type = ClipType.Video, Track = null! },
                new() { Id = 2, Start = 120, Duration = 50, Type = ClipType.Video, Track = null! }
            ],
            action: track => TimelineEditor.Clips.Resize([track.Clips[1]], ClipEdge.Head, delta: -40, ripple: false),
            expected: [(1, 50, 80), (2, 80, 170)]
        );

        // 5. Tail Resize to 0 Duration (Clip Deleted)
        RunCase(
            caseNumber: 5,
            title: "Tail Resize to 0 Duration (Clip is deleted from track)",
            initialClips: [
                new() { Id = 1, Start = 100, Duration = 50, Type = ClipType.Video, Track = null! }
            ],
            action: track => TimelineEditor.Clips.Resize([track.Clips[0]], ClipEdge.Tail, delta: -50, ripple: false),
            expected: []
        );

        // 6. Head Resize to 0 Duration (Clip Deleted)
        RunCase(
            caseNumber: 6,
            title: "Head Resize to 0 Duration (Clip is deleted from track)",
            initialClips: [
                new() { Id = 1, Start = 100, Duration = 50, Type = ClipType.Video, Track = null! }
            ],
            action: track => TimelineEditor.Clips.Resize([track.Clips[0]], ClipEdge.Head, delta: 50, ripple: false),
            expected: []
        );

        // 6b. Regression: two selected clips on the SAME track must not grow into each other.
        //     Only the outermost clip of the dragged edge is resized (Tail -> last clip).
        RunCase(
            caseNumber: 61,
            title: "Multi-clip Tail Expand, same track (only the last clip resizes, no overlap)",
            initialClips: [
                new() { Id = 1, Start = 0, Duration = 50, Type = ClipType.Video, Track = null! },
                new() { Id = 2, Start = 100, Duration = 50, Type = ClipType.Video, Track = null! }
            ],
            action: track => TimelineEditor.Clips.Resize([track.Clips[0], track.Clips[1]], ClipEdge.Tail, delta: 80, ripple: false),
            expected: [(1, 0, 50), (2, 100, 230)]
        );

        // 6c. Same for Head (Head -> first clip).
        RunCase(
            caseNumber: 62,
            title: "Multi-clip Head Expand, same track (only the first clip resizes, no overlap)",
            initialClips: [
                new() { Id = 1, Start = 100, Duration = 50, Type = ClipType.Video, Track = null! },
                new() { Id = 2, Start = 200, Duration = 50, Type = ClipType.Video, Track = null! }
            ],
            action: track => TimelineEditor.Clips.Resize([track.Clips[0], track.Clips[1]], ClipEdge.Head, delta: -80, ripple: false),
            expected: [(1, 20, 150), (2, 200, 250)]
        );

        // 7. GetResizableClips: 2 Clips on the Same Track
        Timeline testTimeline = new() { Id = 7, FrameRate = FrameRate.Fps30 };
        TimelineEditor.Timeline.SetActive(testTimeline);
        Track v1 = testTimeline.Tracks[0];

        Clip clipA = new() { Id = 10, Start = 100, Duration = 50, Track = v1, Type = ClipType.Video };
        Clip clipB = new() { Id = 20, Start = 300, Duration = 50, Track = v1, Type = ClipType.Video };

        var headResultSameTrack = TimelineEditor.Clips.GetResizableClips([clipA, clipB], ClipEdge.Head);
        var tailResultSameTrack = TimelineEditor.Clips.GetResizableClips([clipA, clipB], ClipEdge.Tail);

        Debug.Assert(headResultSameTrack.Count == 1 && headResultSameTrack[0].Id == 10, "Head must pick the first clip (Clip A)");
        Debug.Assert(tailResultSameTrack.Count == 1 && tailResultSameTrack[0].Id == 20, "Tail must pick the last clip (Clip B)");

        // 8. GetResizableClips: Triangle of clips (1 on top, 3 on bottom)
        testTimeline.EnsureTrackExists(1);
        Track v2 = testTimeline.Tracks[1];
        Clip topClip = new() { Id = 1, Start = 150, Duration = 100, Track = v2, Type = ClipType.Video };
        Clip bottom1 = new() { Id = 2, Start = 0, Duration = 100, Track = v1, Type = ClipType.Video };
        Clip bottom2 = new() { Id = 3, Start = 100, Duration = 100, Track = v1, Type = ClipType.Video };
        Clip bottom3 = new() { Id = 4, Start = 200, Duration = 100, Track = v1, Type = ClipType.Video };

        var headResultTriangle = TimelineEditor.Clips.GetResizableClips([topClip, bottom1, bottom2, bottom3], ClipEdge.Head);
        var tailResultTriangle = TimelineEditor.Clips.GetResizableClips([topClip, bottom1, bottom2, bottom3], ClipEdge.Tail);

        Debug.Assert(headResultTriangle.Count == 2, "Must return 1 clip per track (2 total)");
        Debug.Assert(headResultTriangle.Contains(topClip) && headResultTriangle.Contains(bottom1), "Head must return Top + bottom1 (first of the 3)");

        Debug.Assert(tailResultTriangle.Count == 2, "Must return 1 clip per track (2 total)");
        Debug.Assert(tailResultTriangle.Contains(topClip) && tailResultTriangle.Contains(bottom3), "Tail must return Top + bottom3 (last clip of the 3)");

        SparkyLogger.Log("\nAll Resize() logic test scenarios completed.\n", group: "Tests");
    }

    public static void TestPerformance()
    {
        SparkyLogger.Log("==============================================", group: "Tests");
        SparkyLogger.Log("🚀 Running Resize() Benchmark (Extreme Stress)", group: "Tests");
        SparkyLogger.Log("==============================================", group: "Tests");

        SparkyLogger.Log("Warming up JIT...", group: "Tests");
        RunBenchmarkPass(100, 100, isWarmup: true);

        SparkyLogger.Log($"Benchmarking: Resizing {ResizingClipsCount:N0} clips expanding over {ExistingClipsCount:N0} existing clips (60,000 clips total)...", group: "Tests");
        RunBenchmarkPass(ExistingClipsCount, ResizingClipsCount, isWarmup: false);

        SparkyLogger.Log("==============================================\n", group: "Tests");
    }

    private static void RunBenchmarkPass(int existingCount, int resizingCount, bool isWarmup)
    {
        Random rng = new(Seed);

        Timeline benchmarkTimeline = new()
        {
            Id = 7777,
            FrameRate = FrameRate.Fps30,
            Name = "Benchmark Resize Timeline"
        };
        TimelineEditor.Timeline.SetActive(benchmarkTimeline);

        int tracksUsed = 16;
        for (int i = 0; i < tracksUsed; i++)
        {
            benchmarkTimeline.EnsureTrackExists(i);
        }
        Track[] activeTracks = benchmarkTimeline.Tracks.Take(tracksUsed).ToArray();
        int pairsPerTrack = resizingCount / tracksUsed;

        List<Clip> clipsToResize = new(resizingCount);

        foreach (Track track in activeTracks)
        {
            int currentFrame = 100;
            for (int i = 0; i < pairsPerTrack; i++)
            {
                Clip clipA = new()
                {
                    Track = track,
                    Type = ClipType.Video,
                    Start = currentFrame,
                    Duration = 50
                };
                track.Clips.Add(clipA);
                clipsToResize.Add(clipA);

                int gap = 15;
                int startB = currentFrame + 50 + gap;

                Clip clipB = new()
                {
                    Track = track,
                    Type = ClipType.Video,
                    Start = startB,
                    Duration = 60
                };
                track.Clips.Add(clipB);

                currentFrame = startB + 60 + 30;
            }
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long bytesStart = GC.GetAllocatedBytesForCurrentThread();
        long tStart = Stopwatch.GetTimestamp();

        TimelineEditor.Clips.Resize(clipsToResize, ClipEdge.Tail, delta: 35, ripple: false);

        long tEnd = Stopwatch.GetTimestamp();
        long bytesEnd = GC.GetAllocatedBytesForCurrentThread();

        if (isWarmup) return;

        double totalMs = (tEnd - tStart) * (1_000.0 / Stopwatch.Frequency);
        long allocatedBytes = bytesEnd - bytesStart;
        var p = ClipOperations.LastResizeProfile;

        SparkyLogger.Log("\n--- Resize() Results ---", group: "Tests");
        SparkyLogger.Log($"Total Resize Time : {totalMs:F2} ms", group: "Tests");
        SparkyLogger.Log($"Core Algorithm    : {p.TotalNs / 1_000_000.0:F2} ms", group: "Tests");
        SparkyLogger.Log($"Allocated Memory  : {allocatedBytes:N0} bytes ({allocatedBytes / (1024.0 * 1024.0):F2} MB)", group: "Tests");
        SparkyLogger.Log($"Clips in Timeline : {benchmarkTimeline.ClipCount:N0}", group: "Tests");

        var tp = ChangeTracker.LastProfile;
        SparkyLogger.Log("\n--- ChangeTracker Sub-Breakdown ---", group: "Tests");
        SparkyLogger.Log($"  • Snapshot (Begin) : {tp.SnapshotAllocNs,10:N0} ns ({tp.SnapshotAllocNs / 1_000_000.0,6:F2} ms)", group: "Tests");
        SparkyLogger.Log($"  • Clip Diffing     : {tp.DiffTracksNs,10:N0} ns ({tp.DiffTracksNs / 1_000_000.0,6:F2} ms)", group: "Tests");
        SparkyLogger.Log($"  • Deleted Scan     : {tp.DeletedScanNs,10:N0} ns ({tp.DeletedScanNs / 1_000_000.0,6:F2} ms)", group: "Tests");
        SparkyLogger.Log($"  • Track Diffing    : {tp.TrackDiffNs,10:N0} ns ({tp.TrackDiffNs / 1_000_000.0,6:F2} ms)", group: "Tests");
        SparkyLogger.Log($"  • Event Emission   : {tp.EmitNs,10:N0} ns ({tp.EmitNs / 1_000_000.0,6:F2} ms)", group: "Tests");
        SparkyLogger.Log($"  TOTAL TRACKER      : {tp.TotalTrackerNs,10:N0} ns ({tp.TotalTrackerNs / 1_000_000.0,6:F2} ms)", group: "Tests");
        SparkyLogger.Log("---------------------------------------------------------", group: "Tests");
    }

    private static void RunCase(
        int caseNumber,
        string title,
        List<Clip> initialClips,
        Action<Track> action,
        (int ExpectedId, int ExpectedStart, int ExpectedEnd)[] expected)
    {
        Timeline timeline = new() { Id = caseNumber, FrameRate = FrameRate.Fps30 };
        TimelineEditor.Timeline.SetActive(timeline);
        Track track = timeline.Tracks[0];

        foreach (var c in initialClips)
        {
            c.Track = track;
            track.Clips.Add(c);
        }

        action(track);

        bool passed = true;
        List<string> errors = [];

        if (track.Clips.Count != expected.Length)
        {
            passed = false;
            errors.Add($"Expected {expected.Length} clips, got {track.Clips.Count}");
        }
        else
        {
            for (int i = 0; i < expected.Length; i++)
            {
                var actual = track.Clips[i];
                var exp = expected[i];

                if (actual.Id != exp.ExpectedId) errors.Add($"Clip #{i}: Id mismatch (Expected {exp.ExpectedId}, got {actual.Id})");
                if (actual.Start != exp.ExpectedStart) errors.Add($"Clip #{i}: Start mismatch (Expected {exp.ExpectedStart}, got {actual.Start})");
                if (actual.End != exp.ExpectedEnd) errors.Add($"Clip #{i}: End mismatch (Expected {exp.ExpectedEnd}, got {actual.End})");
            }
            if (errors.Count > 0) passed = false;
        }

        string caseHeader = $"Case {caseNumber}: {title} ... ";
        if (passed)
        {
            SparkyLogger.Log(caseHeader + "PASSED ✓", group: "Tests");
        }
        else
        {
            SparkyLogger.Log(caseHeader + "FAILED ✗", group: "Tests");
            foreach (var err in errors) SparkyLogger.Log($"   └── ⚠️ {err}", group: "Tests");
        }
    }
}
