namespace SparkyEdit.Dev.SelfTests;

using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using SparkyEdit.AssetPanel;
using SparkyEdit.Features;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using AssetCore = SparkyEdit.AssetPanel.Core;

/// <summary>
/// <c>SparkyEdit.exe --timeline-fuzz-test [--seed N] [--steps M]</c> runs targeted edge-case checks and a seeded randomized
/// invariant fuzzer across <see cref="TimelineEditor"/>, <see cref="History"/>, <see cref="SparkyMapper"/>, and <see cref="SparkyIo"/>
/// without a window or GPU. Verifies structural invariants, undo/redo DTO round-trips, and .sparky save/load round-trips.
/// </summary>
public static class TimelineFuzzSelfTest
{
    public const string Flag = "--timeline-fuzz-test";

    private static int _failures;

    private static readonly JsonSerializerSettings CanonicalJsonSettings = new()
    {
        Formatting = Formatting.Indented,
        Converters = { new StringEnumConverter() },
        DateTimeZoneHandling = DateTimeZoneHandling.Utc,
    };

    public static int Run(string[] args)
    {
        _failures = 0;

        int? explicitSeed = null;
        int steps = 200;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--seed" && i + 1 < args.Length && int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int s))
                explicitSeed = s;
            else if (args[i] == "--steps" && i + 1 < args.Length && int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int st) && st > 0)
                steps = st;
        }

        string tempDir = Path.Combine(Path.GetTempPath(), "sparky_timeline_fuzz_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            RunEdgeCaseTests(tempDir);
            RunArrangeTests(tempDir);
            RunSelectAtPlayheadTests(tempDir);

            int[] seeds = explicitSeed.HasValue ? [explicitSeed.Value] : [1, 2, 3, 4, 5];
            foreach (int seed in seeds)
                RunFuzzSeed(seed, steps, tempDir);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }

        Console.WriteLine(_failures == 0
            ? "timeline fuzz test: all passed"
            : $"timeline fuzz test: {_failures} FAILED");
        return _failures == 0 ? 0 : 1;
    }

    private static void RunEdgeCaseTests(string tempDir)
    {
        ImageAsset img = NewImageAsset(tempDir, "edge.png");
        ResetProject(img);
        Timeline tl = TimelineEditor.Timeline.GetActive();

        // 1. Empty timeline operations & empty history
        TimelineEditor.Clips.Delete([]);
        Check("empty history CanUndo is false", !TimelineEditor.History.CanUndo());
        Check("empty history Undo returns false", !TimelineEditor.History.Undo());
        Check("empty history Redo returns false", !TimelineEditor.History.Redo());

        string emptyPath = Path.Combine(tempDir, "empty.sparky");
        SparkyFile emptyFile = SnapshotNormalized(emptyPath);
        SparkyIo.Write(emptyPath, emptyFile);
        SparkyFile readEmpty = NormalizeFile(SparkyIo.Read(emptyPath));
        Check("empty project save/load DTO matches", CanonicalJson(emptyFile) == CanonicalJson(readEmpty));

        var warnings = new List<LoadWarning>();
        LoadedProject loadedEmpty = SparkyMapper.Build(readEmpty, emptyPath, warnings);
        Check("empty project build has no warnings", warnings.Count == 0);
        Check("empty project build has 1 timeline and 0 clips", loadedEmpty.Timelines.Count == 1 && !loadedEmpty.Timelines[0].Clips.Any());

        // 2. Malformed .sparky file throws SparkyFileException cleanly
        string badPath = Path.Combine(tempDir, "bad.sparky");
        File.WriteAllText(badPath, "{ not valid json");
        bool threwSparkyEx = false;
        try
        {
            SparkyIo.Read(badPath);
        }
        catch (SparkyFileException)
        {
            threwSparkyEx = true;
        }
        Check("malformed .sparky throws SparkyFileException", threwSparkyEx);

        // 3. Undo after deleting a clip restores the exact clip instance & ID
        Clip c = MakeClip(img, trackIndex: 0, start: 10, duration: 50);
        TimelineEditor.Clips.Add([c]);
        int addedId = c.Id;
        string beforeDeleteJson = CanonicalJson(SnapshotNormalized(emptyPath));
        TimelineEditor.Clips.Delete([c]);
        Check("clip deleted", !tl.Clips.Any());
        Check("undo delete returns true", TimelineEditor.History.Undo());
        Clip? restored = tl.Clips.FirstOrDefault();
        Check("undo delete restores same clip instance and id", ReferenceEquals(restored, c) && restored?.Id == addedId);
        Check("undo delete restores DTO state", CanonicalJson(SnapshotNormalized(emptyPath)) == beforeDeleteJson);
    }

    private static void RunSelectAtPlayheadTests(string tempDir)
    {
        ImageAsset img = NewImageAsset(tempDir, "follow.png");
        ResetProject(img);
        Timeline tl = TimelineEditor.Timeline.GetActive();

        Clip a0 = MakeClip(img, trackIndex: 0, start: 0, duration: 50);
        Clip b0 = MakeClip(img, trackIndex: 0, start: 50, duration: 50);
        Clip top1 = MakeClip(img, trackIndex: 1, start: 20, duration: 40);
        Clip linked0 = MakeClip(img, trackIndex: 0, start: 120, duration: 40);
        Clip linked1 = MakeClip(img, trackIndex: 1, start: 120, duration: 40);
        linked0.LinkId = 777;
        linked1.LinkId = 777;
        TimelineEditor.Clips.Add([a0, b0, top1, linked0, linked1]);
        TimelineEditor.History.Clear();

        // 1. Selects topmost targeted unlocked clip covering playhead
        TimelineEditor.Timeline.SetPlayhead(30);
        Check("SelectAtPlayhead changes selection at 30", TimelineEditor.Clips.SelectAtPlayhead());
        IReadOnlyList<Clip> sel = TimelineEditor.Clips.GetSelected();
        Check("SelectAtPlayhead picks top clip at 30", sel.Count == 1 && ReferenceEquals(sel[0], top1));

        // 2. No-op when called again at another frame on the same clip
        TimelineEditor.Timeline.SetPlayhead(35);
        Check("SelectAtPlayhead returns false when same clip", !TimelineEditor.Clips.SelectAtPlayhead());

        // 3. Half-open boundary: at clipA.End == clipB.Start (50), selects b0 (top1 covers [20,60), so test at 100 or move)
        TimelineEditor.Tracks.SetTargeted([tl.Tracks[1]], false);
        TimelineEditor.Timeline.SetPlayhead(50);
        Check("SelectAtPlayhead changes selection at boundary 50", TimelineEditor.Clips.SelectAtPlayhead());
        sel = TimelineEditor.Clips.GetSelected();
        Check("SelectAtPlayhead respects half-open boundary (picks b0, skips untargeted track)", sel.Count == 1 && ReferenceEquals(sel[0], b0));

        // 4. Skips locked tracks
        TimelineEditor.Tracks.SetTargeted([tl.Tracks[1]], true);
        TimelineEditor.Tracks.SetLocked([tl.Tracks[1]], true);
        TimelineEditor.Timeline.SetPlayhead(30);
        Check("SelectAtPlayhead changes selection with locked top track", TimelineEditor.Clips.SelectAtPlayhead());
        sel = TimelineEditor.Clips.GetSelected();
        Check("SelectAtPlayhead skips locked top track and picks a0", sel.Count == 1 && ReferenceEquals(sel[0], a0));

        // 5. Expands to linked clips (unlock track 1 first)
        TimelineEditor.Tracks.SetLocked([tl.Tracks[1]], false);
        TimelineEditor.Timeline.SetPlayhead(130);
        Check("SelectAtPlayhead changes selection on linked clip", TimelineEditor.Clips.SelectAtPlayhead());
        sel = TimelineEditor.Clips.GetSelected();
        Check("SelectAtPlayhead expands to linked clips", sel.Count == 2 && sel.Contains(linked0) && sel.Contains(linked1));

        // 6. Deselects when playhead is over a gap
        TimelineEditor.Timeline.SetPlayhead(110);
        Check("SelectAtPlayhead deselects over gap", TimelineEditor.Clips.SelectAtPlayhead());
        Check("SelectAtPlayhead leaves nothing selected over gap", TimelineEditor.Clips.GetSelected().Count == 0);

        // 7. No undo entry created by SelectAtPlayhead
        TimelineEditor.History.Clear();
        TimelineEditor.Timeline.SetPlayhead(130);
        Check("SelectAtPlayhead selects linked clip again", TimelineEditor.Clips.SelectAtPlayhead());
        Check("SelectAtPlayhead creates no undo history", !TimelineEditor.History.CanUndo());

        // 8. Explicit frame override selects without moving playhead
        int playheadBefore = tl.PlayheadPosition;
        Check("SelectAtPlayhead(30) changes selection", TimelineEditor.Clips.SelectAtPlayhead(30));
        sel = TimelineEditor.Clips.GetSelected();
        Check("SelectAtPlayhead(30) picks top1 without moving playhead",
            sel.Count == 1 && ReferenceEquals(sel[0], top1) && tl.PlayheadPosition == playheadBefore);
    }

    private static void RunArrangeTests(string tempDir)
    {
        ImageAsset img = NewImageAsset(tempDir, "arrange.png");
        ResetProject(img);
        Timeline tl = TimelineEditor.Timeline.GetActive();
        string path = Path.Combine(tempDir, "arrange.sparky");

        Clip a = MakeClip(img, 0, 100, 50);
        Clip b = MakeClip(img, 0, 150, 40);
        Clip c = MakeClip(img, 0, 190, 30);
        Clip inTheWay = MakeClip(img, 1, 90, 40);
        Clip behind = MakeClip(img, 1, 145, 20);
        Clip far = MakeClip(img, 0, 400, 25);
        Clip above = MakeClip(img, 3, 80, 25);
        TimelineEditor.Clips.Add([a, b, c, inTheWay, behind, far, above]);
        List<Clip> picked = [c, a, b];
        string beforeJson = CanonicalJson(SnapshotNormalized(path));

        Check("arrange: a row is not stacked", !TimelineEditor.Clips.AreStacked(picked));
        TimelineEditor.Clips.ToggleStack(picked);
        Check("arrange: stacked bottom up at the first start", a.TrackIndex == 0 && b.TrackIndex == 1 && c.TrackIndex == 2 && a.Start == 100 && b.Start == 100 && c.Start == 100);
        Check("arrange: stacking pushes the clip in the way up, same time", inTheWay.TrackIndex == 3 && inTheWay.Start == 90 && inTheWay.Duration == 40);
        Check("arrange: the push carries on upward", above.TrackIndex == 4 && above.Start == 80);
        Check("arrange: clips that are clear stay", behind.TrackIndex == 1 && behind.Start == 145 && far.TrackIndex == 0 && far.Start == 400 && tl.ClipCount == 7);
        AssertTimelineInvariants(tl, "arrange stack");

        Check("arrange: undo is one step", TimelineEditor.History.Undo() && CanonicalJson(SnapshotNormalized(path)) == beforeJson);
        Check("arrange: redo", TimelineEditor.History.Redo() && b.TrackIndex == 1);

        Clip onRow = MakeClip(img, 0, 160, 30);
        TimelineEditor.Clips.Add([onRow]);
        Check("arrange: reports stacked", TimelineEditor.Clips.AreStacked(picked));
        TimelineEditor.Clips.ToggleStack(picked);
        Check("arrange: next to each other again", a.TrackIndex == 0 && b.TrackIndex == 0 && c.TrackIndex == 0 && a.Start == 100 && b.Start == 150 && c.Start == 190);
        Check("arrange: row pushes the clip in the way", onRow.Start == 220 && onRow.Duration == 30 && far.Start == 400);
        AssertTimelineInvariants(tl, "arrange row");

        // Mixed (two start together, one does not) is stacked
        TimelineEditor.Clips.Move([c], 3, -90);
        TimelineEditor.Clips.Move([b], 4, -20); // starts at 130, the other two at 100
        TimelineEditor.Clips.ToggleStack(picked);
        Check("arrange: mixed layout is stacked", picked.All(x => x.Start == 100) && picked.Select(x => x.TrackIndex).Distinct().Count() == 3);
        AssertTimelineInvariants(tl, "arrange mixed");

        RunSpreadTests(img);

        for (int seed = 1; seed <= 300; seed++)
            RunArrangeFuzz(seed, img, path);
        Check("arrange: 300 random layouts checked", true);
    }

    private static void RunSpreadTests(ImageAsset img)
    {
        ResetProject(img);
        // Heights with empty tracks between them, two clips sharing the middle one
        Clip low = MakeClip(img, 1, 0, 50);
        Clip mid = MakeClip(img, 4, 0, 50);
        Clip midToo = MakeClip(img, 4, 60, 50);
        Clip top = MakeClip(img, 9, 0, 50);
        List<Clip> picked = [top, low, midToo, mid];
        TimelineEditor.Clips.Add(picked);

        EffectRef fx = new("transform");
        ParamDef position = EffectRegistry.FindParam(fx.DefId, "position")!;
        TimelineEditor.Effects.SetParam([top], fx, "position", new ParamValue(5, 7, 0), Components.X | Components.Y, 0);

        Dictionary<int, int> ranks = ParamSpread.TrackRanks(picked, fx);
        Check("spread: empty tracks do not count", ranks[low.Id] == 0 && ranks[mid.Id] == 1 && ranks[midToo.Id] == 1 && ranks[top.Id] == 2);

        var values = ParamSpread.Values(picked, fx, position, 0, shared: 1, step: 10, _ => 0);
        Check("spread: each clip moves from its own value by step x rank",
            values[low.Id].X == 1 && values[mid.Id].X == 11 && values[midToo.Id].X == 11 && values[top.Id].X == 26 && values[top.Id].Y == 7);
        Check("spread: needs two heights", ParamSpread.CanSpread(picked, fx) && !ParamSpread.CanSpread([mid, midToo], fx));

        // By size (Ctrl + Shift): sizes 10 / 20 / 40 -> centres 15 and 15 + 30 = 45 from the lowest clip, whatever the clips' own values were
        Func<Clip, double> size = c => c.Id == low.Id ? 10 : c.Id == top.Id ? 40 : 20;
        Dictionary<int, double> edge = ParamSpread.EdgeDistances(picked, fx, size);
        Check("spread by size: centres sit edge to edge", edge[low.Id] == 0 && edge[mid.Id] == 15 && edge[midToo.Id] == 15 && edge[top.Id] == 45);
        var sized = ParamSpread.Values(picked, fx, position, 0, shared: 1, step: 0, _ => 0, sizeGap: 0, extent: size);
        Check("spread by size: gap 0 = touching, grown from the lowest clip (not from each clip's old value)",
            sized[low.Id].X == 1 && sized[mid.Id].X == 16 && sized[top.Id].X == 46 && sized[top.Id].Y == 7);
        var gapped = ParamSpread.Values(picked, fx, position, 0, shared: 0, step: 0, _ => 0, sizeGap: 2, extent: size);
        Check("spread by size: every neighbouring pair is exactly the gap apart",
            gapped[mid.Id].X - gapped[low.Id].X - (10 + 20) / 2.0 == 2 && gapped[top.Id].X - gapped[mid.Id].X - (20 + 40) / 2.0 == 2);
    }

    private static void RunArrangeFuzz(int seed, ImageAsset img, string path)
    {
        ResetProject(img);
        Timeline tl = TimelineEditor.Timeline.GetActive();
        var rng = new Random(seed);
        List<Clip> all = [];
        for (int track = 0; track < 4; track++)
        {
            int at = rng.Next(0, 40);
            for (int i = rng.Next(1, 6); i > 0; i--)
            {
                Clip clip = MakeClip(img, track, at, rng.Next(5, 60));
                at += clip.Duration + (rng.Next(2) == 0 ? 0 : rng.Next(1, 30));
                all.Add(clip);
            }
        }
        TimelineEditor.Clips.Add(all);
        for (int i = 0; i < 2 && all.Count >= 4; i++)
        {
            List<Clip> pair = all.OrderBy(_ => rng.Next()).Take(2).ToList();
            if (i == 0)
                TimelineEditor.Clips.ToggleLink(pair);
            else
                TimelineEditor.Clips.ToggleGroup(pair);
        }

        List<Clip> selected = all.OrderBy(_ => rng.Next()).Take(rng.Next(2, all.Count + 1)).ToList();
        for (int round = 0; round < 3; round++)
        {
            string ctx = $"arrange seed={seed} round={round}";
            string before = CanonicalJson(SnapshotNormalized(path));
            var shapes = all.Select(x => (x.Id, x.Duration, x.SourceIn)).OrderBy(x => x).ToList();
            bool sideBySide = TimelineEditor.Clips.AreStacked(selected);
            HashSet<int> links = [.. selected.Where(x => x.LinkId != null).Select(x => x.LinkId!.Value)];
            var others = all
                .Where(x => !selected.Contains(x) && !(x.LinkId is int id && links.Contains(id)))
                .Select(x => (Clip: x, x.TrackIndex, x.Start))
                .ToList();
            try
            {
                TimelineEditor.Clips.ToggleStack(selected);
            }
            catch (InvalidOperationException ex)
            {
                if (CanonicalJson(SnapshotNormalized(path)) != before)
                    Fail($"{ctx}: rejected ({ex.Message}) left a partial change");
                continue;
            }
            AssertTimelineInvariants(tl, ctx);
            // Other clips only go sideways when laying side by side, and only upward when stacking
            if (others.Any(o => sideBySide
                    ? o.Clip.TrackIndex != o.TrackIndex || o.Clip.Start < o.Start
                    : o.Clip.Start != o.Start || o.Clip.TrackIndex < o.TrackIndex))
                Fail($"{ctx}: another clip was pushed in the wrong direction");
            if (!tl.Clips.Select(x => (x.Id, x.Duration, x.SourceIn)).OrderBy(x => x).SequenceEqual(shapes))
                Fail($"{ctx}: a clip was trimmed, split or removed");
            string after = CanonicalJson(SnapshotNormalized(path));
            if (after == before)
                continue;
            if (!TimelineEditor.History.Undo() || CanonicalJson(SnapshotNormalized(path)) != before)
                Fail($"{ctx}: undo did not restore");
            if (!TimelineEditor.History.Redo() || CanonicalJson(SnapshotNormalized(path)) != after)
                Fail($"{ctx}: redo did not restore");
        }
    }

    private static void RunFuzzSeed(int seed, int steps, string tempDir)
    {
        ImageAsset img = NewImageAsset(tempDir, $"fuzz_{seed}.png");
        ResetProject(img);
        Timeline tl = TimelineEditor.Timeline.GetActive();
        string sparkyPath = Path.Combine(tempDir, $"fuzz_{seed}.sparky");
        var rng = new Random(seed);
        int mutatingOps = 0;

        for (int step = 0; step < steps; step++)
        {
            string ctx = $"seed={seed} step={step}";
            string beforeJson = CanonicalJson(SnapshotNormalized(sparkyPath));
            bool expectHistoryEntry = false;

            int op = rng.Next(100);
            try
            {
            if (op < 25 || !tl.Clips.Any())
            {
                // Add clip
                int track = rng.Next(0, 4);
                int start = rng.Next(0, 400);
                int dur = rng.Next(15, 120);
                Clip c = MakeClip(img, track, start, dur);
                TimelineEditor.Clips.Add([c]);
                expectHistoryEntry = true;
            }
            else if (op < 42)
            {
                // Move clip
                List<Clip> clips = tl.Clips.ToList();
                Clip c = clips[rng.Next(clips.Count)];
                int trackDelta = rng.Next(-2, 3);
                if (c.TrackIndex + trackDelta < 0)
                    trackDelta = -c.TrackIndex;
                int frameDelta = rng.Next(-60, 61);
                if (c.Start + frameDelta < 0)
                    frameDelta = -c.Start;
                TimelineEditor.Clips.Move([c], trackDelta, frameDelta);
                expectHistoryEntry = true;
            }
            else if (op < 57)
            {
                // Resize clip
                List<Clip> clips = tl.Clips.ToList();
                Clip c = clips[rng.Next(clips.Count)];
                ClipEdge edge = rng.Next(2) == 0 ? ClipEdge.Head : ClipEdge.Tail;
                int delta = rng.Next(-30, 31);
                bool ripple = rng.Next(2) == 0;
                TimelineEditor.Clips.Resize([c], edge, delta, ripple);
                expectHistoryEntry = true;
            }
            else if (op < 68)
            {
                // Split clip
                List<Clip> splittable = tl.Clips.Where(x => x.Duration >= 6).ToList();
                if (splittable.Count > 0)
                {
                    Clip c = splittable[rng.Next(splittable.Count)];
                    int splitFrame = rng.Next(c.Start + 2, c.End - 1);
                    TimelineEditor.Clips.Split([new SplitClip(c, splitFrame)]);
                    expectHistoryEntry = true;
                }
            }
            else if (op < 78)
            {
                // Delete clip
                List<Clip> clips = tl.Clips.ToList();
                Clip c = clips[rng.Next(clips.Count)];
                bool ripple = rng.Next(2) == 0;
                TimelineEditor.Clips.Delete([c], ripple);
                expectHistoryEntry = true;
            }
            else if (op < 88)
            {
                // SetEnabled / SetColor / SetSpeed
                List<Clip> clips = tl.Clips.ToList();
                Clip c = clips[rng.Next(clips.Count)];
                int sub = rng.Next(3);
                if (sub == 0)
                    TimelineEditor.Clips.SetEnabled([c], !c.IsEnabled);
                else if (sub == 1)
                {
                    LabelColor[] colors = Enum.GetValues<LabelColor>();
                    TimelineEditor.Clips.SetColor([c], colors[rng.Next(colors.Length)]);
                }
                else
                {
                    double[] speeds = [0.5, 1.0, 2.0];
                    double spd = speeds[rng.Next(speeds.Length)];
                    TimelineEditor.Clips.SetSpeed([new SpeedClip(c, spd, false)]);
                }
                expectHistoryEntry = true;
            }
            else if (op < 94)
            {
                // Markers
                List<Marker> markers = tl.Markers.ToList();
                int sub = markers.Count == 0 ? 0 : rng.Next(3);
                if (sub == 0)
                {
                    TimelineEditor.Markers.Add([new Marker { Start = rng.Next(0, 500), Name = $"M{step}" }]);
                    expectHistoryEntry = true;
                }
                else if (sub == 1)
                {
                    Marker m = markers[rng.Next(markers.Count)];
                    int delta = rng.Next(-40, 41);
                    if (m.Start + delta < 0)
                        delta = -m.Start;
                    TimelineEditor.Markers.Move([m], delta);
                    expectHistoryEntry = true;
                }
                else
                {
                    Marker m = markers[rng.Next(markers.Count)];
                    TimelineEditor.Markers.Delete([m]);
                    expectHistoryEntry = true;
                }
            }
            else
            {
                // Undo / Redo burst
                int burst = rng.Next(1, 5);
                int undone = 0;
                for (int u = 0; u < burst && TimelineEditor.History.CanUndo(); u++)
                {
                    if (!TimelineEditor.History.Undo())
                        Fail($"{ctx}: Undo() returned false despite CanUndo()");
                    AssertTimelineInvariants(tl, $"{ctx} undo#{u}");
                    undone++;
                }
                for (int r = 0; r < undone; r++)
                {
                    if (!TimelineEditor.History.Redo())
                        Fail($"{ctx}: Redo() returned false after Undo()");
                    AssertTimelineInvariants(tl, $"{ctx} redo#{r}");
                }
                string afterBurstJson = CanonicalJson(SnapshotNormalized(sparkyPath));
                if (afterBurstJson != beforeJson)
                    Fail($"{ctx}: Undo+Redo burst did not restore exact DTO state");
            }
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException or ArgumentException)
            {
                // Expected domain validation rejection (e.g. invalid ripple delete/resize): verify no partial mutation occurred.
                expectHistoryEntry = false;
                string afterRejectJson = CanonicalJson(SnapshotNormalized(sparkyPath));
                if (afterRejectJson != beforeJson)
                    Fail($"{ctx}: rejected op ({ex.GetType().Name}) left partial mutation");
            }

            AssertTimelineInvariants(tl, ctx);

            if (expectHistoryEntry)
            {
                string afterJson = CanonicalJson(SnapshotNormalized(sparkyPath));
                if (afterJson != beforeJson)
                {
                    mutatingOps++;
                    if (!TimelineEditor.History.Undo())
                    {
                        Fail($"{ctx}: Undo() returned false after mutating op");
                    }
                    else
                    {
                        AssertTimelineInvariants(tl, $"{ctx} post-undo");
                        string undoneJson = CanonicalJson(SnapshotNormalized(sparkyPath));
                        if (undoneJson != beforeJson)
                            Fail($"{ctx}: Undo did not restore pre-op DTO state");

                        if (!TimelineEditor.History.Redo())
                        {
                            Fail($"{ctx}: Redo() returned false after Undo");
                        }
                        else
                        {
                            AssertTimelineInvariants(tl, $"{ctx} post-redo");
                            string redoneJson = CanonicalJson(SnapshotNormalized(sparkyPath));
                            if (redoneJson != afterJson)
                                Fail($"{ctx}: Redo did not restore post-op DTO state");
                        }
                    }
                }
            }

            if (step % 25 == 0 || step == steps - 1)
                AssertSaveLoadRoundTrip(tl, sparkyPath, ctx);
        }

        Check($"seed {seed}: {steps} steps ({mutatingOps} mutating ops) passed", true);
    }

    private static void AssertTimelineInvariants(Timeline tl, string ctx)
    {
        foreach (Track track in tl.Tracks)
        {
            if (track.Index < 0)
                Fail($"{ctx}: negative track index {track.Index}");

            int prevEnd = -1;
            foreach (Clip c in track.Clips)
            {
                if (c.Duration <= 0)
                    Fail($"{ctx}: clip #{c.Id} has non-positive duration {c.Duration}");
                if (c.Start < 0)
                    Fail($"{ctx}: clip #{c.Id} has negative start {c.Start}");
                if (c.End != c.Start + c.Duration)
                    Fail($"{ctx}: clip #{c.Id} End {c.End} != Start+Duration {c.Start + c.Duration}");
                if (c.SourceIn < 0)
                    Fail($"{ctx}: clip #{c.Id} negative SourceIn {c.SourceIn}");
                if (!double.IsFinite(c.Speed) || c.Speed <= 0)
                    Fail($"{ctx}: clip #{c.Id} invalid Speed {c.Speed}");
                if (c.Track == null || c.Track.Index != track.Index)
                    Fail($"{ctx}: clip #{c.Id} Track mismatch");
                if (c.Start < prevEnd)
                    Fail($"{ctx}: overlapping or unsorted clips on track {track.Index}: prevEnd={prevEnd}, start={c.Start}");
                prevEnd = c.End;
            }
        }

        HashSet<int> clipIds = [.. tl.Clips.Select(c => c.Id)];
        foreach (Transition tr in tl.Transitions)
        {
            if (tr.TotalDuration <= 0)
                Fail($"{ctx}: transition #{tr.Id} has non-positive duration {tr.TotalDuration}");
            if (tr.ClipLeft != null && !clipIds.Contains(tr.ClipLeft.Id))
                Fail($"{ctx}: transition #{tr.Id} references missing ClipLeft #{tr.ClipLeft.Id}");
            if (tr.ClipRight != null && !clipIds.Contains(tr.ClipRight.Id))
                Fail($"{ctx}: transition #{tr.Id} references missing ClipRight #{tr.ClipRight.Id}");
        }

        foreach (Marker m in tl.Markers)
        {
            if (m.Start < 0)
                Fail($"{ctx}: marker #{m.Id} negative Start {m.Start}");
        }
    }

    private static void AssertSaveLoadRoundTrip(Timeline tl, string sparkyPath, string ctx)
    {
        SparkyFile file1 = SnapshotNormalized(sparkyPath);
        SparkyIo.Write(sparkyPath, file1);
        SparkyFile file2 = NormalizeFile(SparkyIo.Read(sparkyPath));

        if (CanonicalJson(file1) != CanonicalJson(file2))
            Fail($"{ctx}: SparkyIo Write->Read DTO mismatch");

        var warnings = new List<LoadWarning>();
        LoadedProject loaded = SparkyMapper.Build(file2, sparkyPath, warnings);
        if (warnings.Count > 0)
            Fail($"{ctx}: SparkyMapper.Build produced {warnings.Count} warning(s): {warnings[0].Message}");

        if (loaded.Timelines.Count != 1)
        {
            Fail($"{ctx}: expected 1 timeline after Build, got {loaded.Timelines.Count}");
            return;
        }

        Timeline rebuilt = loaded.Timelines[0];
        var liveClips = tl.Clips.Select(c => (c.Start, c.Duration, c.TrackIndex, c.Speed)).OrderBy(x => x).ToList();
        var builtClips = rebuilt.Clips.Select(c => (c.Start, c.Duration, c.TrackIndex, c.Speed)).OrderBy(x => x).ToList();
        if (!liveClips.SequenceEqual(builtClips))
            Fail($"{ctx}: rebuilt timeline clips differ from live timeline");
        if (rebuilt.Transitions.Count() != tl.Transitions.Count())
            Fail($"{ctx}: rebuilt transitions {rebuilt.Transitions.Count()} != live {tl.Transitions.Count()}");
        if (rebuilt.Markers.Count != tl.Markers.Count)
            Fail($"{ctx}: rebuilt markers {rebuilt.Markers.Count} != live {tl.Markers.Count}");
    }

    private static void ResetProject(ImageAsset asset)
    {
        Timeline tl = new() { Name = "Fuzz" };
        AssetCore.Instance.ReplaceAll([asset]);
        TimelineEditor.Timeline.ReplaceAll([tl], tl);
        TimelineEditor.History.ClearAll();
    }

    private static ImageAsset NewImageAsset(string tempDir, string name)
    {
        string path = Path.Combine(tempDir, name);
        File.WriteAllBytes(path, []);
        return new ImageAsset
        {
            Name = name,
            SourcePath = path,
            Metadata = new ImageMetadata { FilePath = path, FileName = name, Width = 1920, Height = 1080 },
        };
    }

    private static Clip MakeClip(ImageAsset asset, int trackIndex, int start, int duration) => new()
    {
        Type = ClipType.Image,
        Asset = asset,
        TrackIndex = trackIndex,
        Start = start,
        Duration = duration,
        SourceIn = 0,
        Speed = 1.0,
    };

    private static SparkyFile SnapshotNormalized(string sparkyPath)
        => NormalizeFile(SparkyMapper.Snapshot("FuzzProject", "TimelineFuzzSelfTest", sparkyPath));

    private static SparkyFile NormalizeFile(SparkyFile file)
        => file with { SavedAtUtc = "" };

    private static string CanonicalJson(SparkyFile file)
        => JsonConvert.SerializeObject(file, CanonicalJsonSettings);

    private static void Check(string name, bool ok)
    {
        if (!ok)
            _failures++;
        Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {name}");
    }

    private static void Fail(string message)
    {
        _failures++;
        Console.WriteLine($"FAIL {message}");
    }
}
