using System;
using System.Collections.Generic;
using System.Linq;

namespace SparkyEdit.TimelinePanel.Core.Dev;

public static class Benchmark
{
    private const int ExistingClipsCount = 30_000;
    private const int IncomingClipsCount = 30_000;
    private const int Seed = 42;

    public static void Test()
    {
        SparkyLogger.Log("\n==============================================", group: "Tests");
        SparkyLogger.Log("🚀 Running Add() Benchmark (Worst-Case Stress)", group: "Tests");
        SparkyLogger.Log("==============================================", group: "Tests");

        SparkyLogger.Log("Warming up JIT...", group: "Tests");
        RunBenchmarkPass(100, 100, isWarmup: true);

        SparkyLogger.Log(
            $"Benchmarking: {ExistingClipsCount:N0} existing clips vs {IncomingClipsCount:N0} incoming clips...", group: "Tests"
        );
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
            Name = "Benchmark Timeline",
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

                track.Clips.Add(
                    new Clip
                    {
                        Track = track,
                        Type = ClipType.Video,
                        Start = currentFrame,
                        Duration = duration,
                    }
                );

                currentFrame += duration + gap;
            }
        }

        List<Clip> incomingClips = new(incomingCount);
        for (int i = 0; i < incomingCount; i++)
        {
            Track targetTrack = activeTracks[rng.Next(tracksUsed)];
            int start = rng.Next(100, 500_000);
            int duration = rng.Next(30, 200);

            incomingClips.Add(
                new Clip
                {
                    Track = targetTrack,
                    Type = ClipType.Video,
                    Start = start,
                    Duration = duration,
                }
            );
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        TimelineEditor.Clips.Add(incomingClips);

        if (isWarmup)
            return;

        var p = ClipOperations.LastProfile;

        SparkyLogger.Log("\n--- Detailed Phase Breakdown ---", group: "Tests");
        SparkyLogger.Log(
            $"0. Limit Check    : {p.LimitCheckNs,12:N0} ns ({p.LimitCheckNs / 1_000_000.0,6:F2} ms) | {(p.LimitCheckNs / p.TotalNs) * 100,5:F1}%", group: "Tests"
        );
        SparkyLogger.Log(
            $"1. Global Radix   : {p.GlobalSortNs,12:N0} ns ({p.GlobalSortNs / 1_000_000.0,6:F2} ms) | {(p.GlobalSortNs / p.TotalNs) * 100,5:F1}%", group: "Tests"
        );
        SparkyLogger.Log(
            $"2. Bucketing      : {p.BucketingNs,12:N0} ns ({p.BucketingNs / 1_000_000.0,6:F2} ms) | {(p.BucketingNs / p.TotalNs) * 100,5:F1}%", group: "Tests"
        );
        SparkyLogger.Log(
            $"3. Parallel Merge : {p.ParallelMergeNs,12:N0} ns ({p.ParallelMergeNs / 1_000_000.0,6:F2} ms) | {(p.ParallelMergeNs / p.TotalNs) * 100,5:F1}%", group: "Tests"
        );
        SparkyLogger.Log($"---------------------------------------------------------", group: "Tests");
        SparkyLogger.Log(
            $"TOTAL TIME        : {p.TotalNs,12:N0} ns ({p.TotalNs / 1_000_000.0,6:F2} ms)", group: "Tests"
        );
        SparkyLogger.Log($"---------------------------------------------------------", group: "Tests");

        SparkyLogger.Log("\n--- Memory & GC Telemetry ---", group: "Tests");
        SparkyLogger.Log(
            $"Allocated Memory: {p.AllocatedBytes:N0} bytes ({p.AllocatedBytes / (1024.0 * 1024.0):F2} MB)", group: "Tests"
        );
        SparkyLogger.Log($"GC Gen 0 Colls  : {p.Gen0Collections}", group: "Tests");
        SparkyLogger.Log($"GC Gen 1 Colls  : {p.Gen1Collections}", group: "Tests");
        SparkyLogger.Log($"GC Gen 2 Colls  : {p.Gen2Collections}", group: "Tests");
        SparkyLogger.Log($"Punch-Hole Clones: {p.PunchHolesCloned:N0} objects instantiated", group: "Tests");
        SparkyLogger.Log($"Clips in Timeline: {benchmarkTimeline.ClipCount:N0}", group: "Tests");
    }
}
