namespace SparkyEdit.Dev.SelfTests;

using SparkyEdit.AssetPanel;
using SparkyEdit.Features;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

/// <summary>
/// <c>SparkyEdit --phase6-test</c> checks Phase 6 editorial & interchange features without a window or GPU:
/// OTIO export/import round-trip, 3-point InsertAt/OverwriteAt + undo, MulticamOps, and BakeManifest.
/// </summary>
public static class Phase6SelfTest
{
    public const string Flag = "--phase6-test";

    public static int Run(string[] args)
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "sparky-phase6-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            TestOtioRoundTrip();
            TestInsertAndOverwrite();
            TestMulticam();
            TestBakeManifest(tempRoot);
            Console.WriteLine("Phase6SelfTest: all passed");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Phase6SelfTest FAILED: {ex.Message}\n{ex}");
            return 1;
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static void Check(string name, bool ok)
    {
        if (!ok)
            throw new InvalidOperationException($"Check failed: {name}");
    }

    private static void TestOtioRoundTrip()
    {
        var tl = new Timeline { Name = "Edit1", FrameRate = FrameRate.Fps30 };
        var asset = new VideoAsset { Id = 10, Name = "cam.mp4", SourcePath = "/media/cam.mp4" };
        Track t0 = tl.EnsureTrackExists(0);
        t0.Clips.Add(new Clip { Type = ClipType.Video, Asset = asset, Track = t0, Start = 30, Duration = 60, SourceIn = 15, Speed = 2.0 });
        tl.Markers.Add(new Marker { Start = 45, Name = "Beat" });

        string json = OtioInterchange.ExportToOtioJson(tl, new Dictionary<int, Asset> { [10] = asset });
        OtioImportResult imported = OtioInterchange.ImportFromOtioJson(json);

        Check("OTIO name preserved", imported.Name == "Edit1");
        Check("OTIO 1 track", imported.Tracks.Count == 1);
        Check("OTIO 1 clip", imported.Tracks[0].Clips.Count == 1);
        Check("OTIO clip start after 1s gap", Math.Abs(imported.Tracks[0].Clips[0].StartSec - 1.0) < 0.01);
        Check("OTIO clip speed 2.0", Math.Abs(imported.Tracks[0].Clips[0].Speed - 2.0) < 0.01);
        Check("OTIO marker preserved", imported.Tracks[0].Markers.Count == 1 && imported.Tracks[0].Markers[0].Name == "Beat");
    }

    private static void TestInsertAndOverwrite()
    {
        var tl = new Timeline { Name = "Editorial", FrameRate = FrameRate.Fps30 };
        TimelineEditor.Timeline.ReplaceAll([tl], tl);
        TimelineEditor.History.ClearAll();

        Track t0 = tl.EnsureTrackExists(0);
        var c1 = new Clip { Type = ClipType.Text, Asset = new TextAsset { Name = "A" }, Start = 0, Duration = 100 };
        TimelineEditor.Clips.Add([c1]);

        var insert = new Clip { Type = ClipType.Text, Asset = new TextAsset { Name = "B" }, Start = 0, Duration = 40 };
        ((ClipOperations)TimelineEditor.Clips).InsertAt(insert, 0, 50);
        Check("InsertAt split A and shifted tail to 90", t0.Clips.Count == 3 && t0.Clips.Any(c => c.Start == 90 && c.Duration == 50));

        TimelineEditor.History.Undo();
        Check("Undo InsertAt restores single clip A", t0.Clips.Count == 1 && t0.Clips[0].Duration == 100);

        var overwrite = new Clip { Type = ClipType.Text, Asset = new TextAsset { Name = "C" }, Start = 0, Duration = 30 };
        ((ClipOperations)TimelineEditor.Clips).OverwriteAt(overwrite, 0, 20);
        Check("OverwriteAt places C at 20", t0.Clips.Any(c => c.Asset?.Name == "C" && c.Start == 20 && c.Duration == 30));
    }

    private static void TestMulticam()
    {
        var cam1 = new VideoAsset { Id = 101, Name = "Cam1.mp4" };
        var cam2 = new VideoAsset { Id = 102, Name = "Cam2.mp4" };
        SequenceAsset seq = MulticamOps.CreateMulticamSequence("MC1", [(cam1, 120, 0), (cam2, 120, 0)]);
        Check("Multicam has at least 2 tracks with 1 clip each", seq.Timeline.Tracks.Count >= 2 && seq.Timeline.Tracks[0].Clips.Count == 1 && seq.Timeline.Tracks[1].Clips.Count == 1);

        MulticamOps.SwitchAngle(seq.Timeline, frame: 60, activeTrackIndex: 1);
        Check("Track 0 disabled after 60", seq.Timeline.Tracks[0].Clips.Count == 2 && !seq.Timeline.Tracks[0].Clips[1].IsEnabled);
        Check("Track 1 enabled after 60", seq.Timeline.Tracks[1].Clips.Count == 2 && seq.Timeline.Tracks[1].Clips[1].IsEnabled);
    }

    private static void TestBakeManifest(string root)
    {
        string path = Path.Combine(root, "proj.baked.json");
        var m = new BakeManifest();
        m.RegisterBake(new BakedRangeEntry(7, "/tmp/bake7.mov", 10, 50, "/src/a.mp4"));
        m.Save(path);

        BakeManifest loaded = BakeManifest.Load(path);
        Check("bake entry loaded", loaded.TryGetBake(7)?.BakedMediaPath == "/tmp/bake7.mov");
        Check("unbake removes entry", loaded.Unbake(7) && loaded.TryGetBake(7) == null);
    }
}
