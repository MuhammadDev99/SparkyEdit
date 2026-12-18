using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace SparkyEdit.TimelinePanel.Core.Dev;

public class MoveClip : ITest
{
    private const int ExistingClipsCount = 30_000;
    private const int MovingClipsCount = 30_000;
    private const int Seed = 42;

    public static void Test()
    {
        TestLogic();
        TestPerformance();
    }

    public static void TestLogic()
    {
        SparkyLogger.Log("==============================================", group: "Tests");
        SparkyLogger.Log("🧪 Running 7 Move() Logic Tests", group: "Tests");
        SparkyLogger.Log("==============================================\n", group: "Tests");

        RunCase(
            caseNumber: 1,
            title: "Disjoint Shift (Clip shifts forward into empty space)",
            trackSetup: (t0, t1) =>
            {
                t0.Clips.Add(new() { Id = 1, Start = 100, Duration = 50, Type = ClipType.Video, Track = t0 });
                t0.Clips.Add(new() { Id = 2, Start = 300, Duration = 50, Type = ClipType.Video, Track = t0 });
            },
            moveAction: (t0, t1) =>
            {
                TimelineEditor.Clips.Move([t0.Clips[0]], trackDelta: 0, frameDelta: 50);
            },
            verify: (t0, t1) =>
            {
                AssertTrack("T1", t0, [(1, 150, 200), (2, 300, 350)]);
                AssertTrack("T2", t1, []);
            }
        );

        RunCase(
            caseNumber: 2,
            title: "Self-Overlap Shift (Clip shifts forward by partial duration)",
            trackSetup: (t0, t1) =>
            {
                t0.Clips.Add(new() { Id = 1, Start = 100, Duration = 100, Type = ClipType.Video, Track = t0 });
            },
            moveAction: (t0, t1) =>
            {
                TimelineEditor.Clips.Move([t0.Clips[0]], trackDelta: 0, frameDelta: 30);
            },
            verify: (t0, t1) =>
            {
                AssertTrack("T1", t0, [(1, 130, 230)]);
            }
        );

        RunCase(
            caseNumber: 3,
            title: "Cross-Track Move (Clip moves vertically from T1 to T2)",
            trackSetup: (t0, t1) =>
            {
                t0.Clips.Add(new() { Id = 1, Start = 100, Duration = 60, Type = ClipType.Video, Track = t0 });
            },
            moveAction: (t0, t1) =>
            {
                TimelineEditor.Clips.Move([t0.Clips[0]], trackDelta: 1, frameDelta: 0);
            },
            verify: (t0, t1) =>
            {
                AssertTrack("T1", t0, []);
                AssertTrack("T2", t1, [(1, 100, 160)]);
            }
        );

        RunCase(
            caseNumber: 4,
            title: "Move with Punch-Hole (Clip on T1 moves onto T2, splitting existing clip)",
            trackSetup: (t0, t1) =>
            {
                t0.Clips.Add(new() { Id = 1, Start = 100, Duration = 40, Type = ClipType.Video, Track = t0 });
                t1.Clips.Add(new() { Id = 2, Start = 200, Duration = 100, Type = ClipType.Video, Track = t1 });
            },
            moveAction: (t0, t1) =>
            {
                TimelineEditor.Clips.Move([t0.Clips[0]], trackDelta: 1, frameDelta: 130);
            },
            verify: (t0, t1) =>
            {
                AssertTrack("T1", t0, []);
                AssertTrack("T2", t1, [(2, 200, 230), (1, 230, 270), (-1, 270, 300)]);
            }
        );

        RunCase(
            caseNumber: 5,
            title: "Multi-Clip Move (Moving multiple clips simultaneously across tracks)",
            trackSetup: (t0, t1) =>
            {
                t0.Clips.Add(new() { Id = 1, Start = 100, Duration = 50, Type = ClipType.Video, Track = t0 });
                t0.Clips.Add(new() { Id = 2, Start = 200, Duration = 50, Type = ClipType.Video, Track = t0 });
            },
            moveAction: (t0, t1) =>
            {
                TimelineEditor.Clips.Move([t0.Clips[0], t0.Clips[1]], trackDelta: 1, frameDelta: 50);
            },
            verify: (t0, t1) =>
            {
                AssertTrack("T1", t0, []);
                AssertTrack("T2", t1, [(1, 150, 200), (2, 250, 300)]);
            }
        );

        RunValidationCases();
        RunAutoTrackCase();

        SparkyLogger.Log("\nAll Move() logic test scenarios completed.\n", group: "Tests");
    }

    public static void TestPerformance()
    {
        SparkyLogger.Log("==============================================", group: "Tests");
        SparkyLogger.Log("🚀 Running Move() Benchmark (High Stress)", group: "Tests");
        SparkyLogger.Log("==============================================", group: "Tests");

        SparkyLogger.Log("Warming up JIT...", group: "Tests");
        RunBenchmarkPass(100, 50, isWarmup: true);

        SparkyLogger.Log($"Benchmarking: {ExistingClipsCount:N0} existing clips, moving {MovingClipsCount:N0} clips...", group: "Tests");
        RunBenchmarkPass(ExistingClipsCount, MovingClipsCount, isWarmup: false);

        SparkyLogger.Log("==============================================\n", group: "Tests");
    }

    private static void RunBenchmarkPass(int totalExisting, int toMoveCount, bool isWarmup)
    {
        Random rng = new(Seed);

        Timeline benchmarkTimeline = new()
        {
            Id = 8888,
            FrameRate = FrameRate.Fps30,
            Name = "Benchmark Move Timeline"
        };
        TimelineEditor.Timeline.SetActive(benchmarkTimeline);

        int tracksUsed = 16;
        for (int i = 0; i < tracksUsed; i++)
        {
            benchmarkTimeline.EnsureTrackExists(i);
        }
        Track[] activeTracks = benchmarkTimeline.Tracks.Take(tracksUsed).ToArray();
        int clipsPerTrack = totalExisting / tracksUsed;

        List<Clip> allClips = new(totalExisting);

        foreach (Track track in activeTracks)
        {
            int currentFrame = 100;
            for (int i = 0; i < clipsPerTrack; i++)
            {
                int duration = rng.Next(30, 150);
                int gap = rng.Next(10, 60);

                Clip c = new()
                {
                    Track = track,
                    Type = ClipType.Video,
                    Start = currentFrame,
                    Duration = duration
                };
                track.Clips.Add(c);
                allClips.Add(c);

                currentFrame += duration + gap;
            }
        }

        List<Clip> candidatesToMove = allClips
            .Where(c => c.Track.Index < tracksUsed - 1)
            .Take(toMoveCount)
            .ToList();

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long bytesStart = GC.GetAllocatedBytesForCurrentThread();
        long tStart = Stopwatch.GetTimestamp();

        TimelineEditor.Clips.Move(candidatesToMove, trackDelta: 1, frameDelta: 45);

        long tEnd = Stopwatch.GetTimestamp();
        long bytesEnd = GC.GetAllocatedBytesForCurrentThread();

        if (isWarmup) return;

        double totalMs = (tEnd - tStart) * (1_000.0 / Stopwatch.Frequency);
        long allocatedBytes = bytesEnd - bytesStart;

        SparkyLogger.Log($"\n--- Move() Results ---", group: "Tests");
        SparkyLogger.Log($"Total Move Time   : {totalMs:F2} ms", group: "Tests");
        SparkyLogger.Log($"Allocated Memory  : {allocatedBytes:N0} bytes ({allocatedBytes / (1024.0 * 1024.0):F2} MB)", group: "Tests");
        SparkyLogger.Log($"Clips in Timeline : {benchmarkTimeline.ClipCount:N0}", group: "Tests");
    }

    private static void RunCase(
        int caseNumber,
        string title,
        Action<Track, Track> trackSetup,
        Action<Track, Track> moveAction,
        Action<Track, Track> verify)
    {
        Timeline timeline = new()
        {
            Id = caseNumber,
            FrameRate = FrameRate.Fps30,
            Name = $"Move Case {caseNumber}"
        };
        TimelineEditor.Timeline.SetActive(timeline);

        Track t0 = timeline.Tracks[0];
        Track t1 = timeline.Tracks[1];

        trackSetup(t0, t1);

        bool passed = true;
        List<string> errors = [];

        try
        {
            moveAction(t0, t1);
            verify(t0, t1);
        }
        catch (Exception ex)
        {
            passed = false;
            errors.Add(ex.Message);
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

        SparkyLogger.Log("T1 Clips:", group: "Tests");
        PrintTrackSummary(t0);
        SparkyLogger.Log("T2 Clips:", group: "Tests");
        PrintTrackSummary(t1);
        SparkyLogger.Log(new string('-', 50), group: "Tests");
    }

    /// <summary>
    /// Dragging clips above the top track creates the missing tracks (the UI previews them at the default
    /// height); moving the clips back down makes the engine prune the emptied top tracks again.
    /// </summary>
    private static void RunAutoTrackCase()
    {
        string caseHeader = "Case 7: Auto-create tracks above the top, prune them when emptied ... ";
        Timeline timeline = new() { Id = 7, FrameRate = FrameRate.Fps30 };
        TimelineEditor.Timeline.SetActive(timeline);

        int baseCount = timeline.Tracks.Count;
        Track top = timeline.Tracks[baseCount - 1];
        Clip c1 = new() { Id = 1, Start = 100, Duration = 50, Type = ClipType.Video, Track = top };
        top.Clips.Add(c1);

        List<string> errors = [];

        void Expect(string step, int expectedTrackCount, int expectedClipTrackIndex)
        {
            if (timeline.Tracks.Count != expectedTrackCount)
                errors.Add($"{step}: expected {expectedTrackCount} tracks, found {timeline.Tracks.Count}.");
            if (c1.Track.Index != expectedClipTrackIndex)
                errors.Add($"{step}: expected clip on track index {expectedClipTrackIndex}, found {c1.Track.Index}.");
            for (int i = 0; i < timeline.Tracks.Count; i++)
            {
                if (timeline.Tracks[i].Index != i)
                    errors.Add($"{step}: track at position {i} has Index {timeline.Tracks[i].Index}.");
            }
        }

        try
        {
            // Three tracks past the top
            TimelineEditor.Clips.Move([c1], trackDelta: 3, frameDelta: 0);
            Expect("move up 3", baseCount + 3, baseCount + 2);

            // Back down two: the two emptied top tracks are deleted
            TimelineEditor.Clips.Move([c1], trackDelta: -2, frameDelta: 0);
            Expect("move down 2", baseCount + 1, baseCount);

            // Back onto the original top track: nothing above it is left
            TimelineEditor.Clips.Move([c1], trackDelta: -1, frameDelta: 0);
            Expect("move down 1", baseCount, baseCount - 1);
        }
        catch (Exception ex)
        {
            errors.Add(ex.Message);
        }

        if (errors.Count == 0)
        {
            SparkyLogger.Log(caseHeader + "PASSED ✓", group: "Tests");
        }
        else
        {
            SparkyLogger.Log(caseHeader + "FAILED ✗", group: "Tests");
            foreach (var err in errors)
                SparkyLogger.Log($"   └── ⚠️ {err}", group: "Tests");
        }
    }

    private static void RunValidationCases()
    {
        string caseHeader = "Case 6: Constraint Validations ... ";
        Timeline timeline = new() { Id = 6, FrameRate = FrameRate.Fps30 };
        TimelineEditor.Timeline.SetActive(timeline);
        Track t0 = timeline.Tracks[0];

        Clip c1 = new() { Id = 1, Start = 50, Duration = 30, Type = ClipType.Video, Track = t0 };
        t0.Clips.Add(c1);

        bool caughtNegative = false;
        try
        {
            TimelineEditor.Clips.Move([c1], trackDelta: 0, frameDelta: -100);
        }
        catch (ArgumentOutOfRangeException)
        {
            caughtNegative = true;
        }

        bool caughtTrackBounds = false;
        try
        {
            TimelineEditor.Clips.Move([c1], trackDelta: Limits.TrackCount + 5, frameDelta: 0);
        }
        catch (ArgumentOutOfRangeException)
        {
            caughtTrackBounds = true;
        }

        t0.IsLocked = true;
        bool caughtLocked = false;
        try
        {
            TimelineEditor.Clips.Move([c1], trackDelta: 0, frameDelta: 10);
        }
        catch (InvalidOperationException)
        {
            caughtLocked = true;
        }
        finally
        {
            t0.IsLocked = false;
        }

        if (caughtNegative && caughtTrackBounds && caughtLocked)
        {
            SparkyLogger.Log(caseHeader + "PASSED ✓", group: "Tests");
        }
        else
        {
            SparkyLogger.Log(caseHeader + "FAILED ✗", group: "Tests");
            if (!caughtNegative) SparkyLogger.Log("   └── ⚠️ Did not reject negative frame move.", group: "Tests");
            if (!caughtTrackBounds) SparkyLogger.Log("   └── ⚠️ Did not reject out-of-bounds track move.", group: "Tests");
            if (!caughtLocked) SparkyLogger.Log("   └── ⚠️ Did not reject locked track move.", group: "Tests");
        }
    }

    private static void AssertTrack(string trackName, Track track, (int ExpectedId, int ExpectedStart, int ExpectedEnd)[] expected)
    {
        if (track.Clips.Count != expected.Length)
        {
            throw new Exception($"Track {trackName}: Expected {expected.Length} clips, but found {track.Clips.Count}.");
        }

        for (int i = 0; i < expected.Length; i++)
        {
            Clip actual = track.Clips[i];
            var exp = expected[i];

            if (exp.ExpectedId != -1 && actual.Id != exp.ExpectedId)
            {
                throw new Exception($"Track {trackName} Clip #{i}: Expected Id={exp.ExpectedId}, got Id={actual.Id}");
            }
            if (actual.Start != exp.ExpectedStart)
            {
                throw new Exception($"Track {trackName} Clip #{i}: Expected Start={exp.ExpectedStart}, got Start={actual.Start}");
            }
            if (actual.End != exp.ExpectedEnd)
            {
                throw new Exception($"Track {trackName} Clip #{i}: Expected End={exp.ExpectedEnd}, got End={actual.End}");
            }
        }
    }

    private static void PrintTrackSummary(Track track)
    {
        var summary = track.Clips.Select(c => new
        {
            c.Id,
            c.Start,
            c.End,
            c.Duration
        });
        Utils.PrintJson(summary);
    }
}
