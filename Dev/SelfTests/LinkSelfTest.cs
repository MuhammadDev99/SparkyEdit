namespace SparkyEdit.Dev.SelfTests;

using SparkyEdit.AssetPanel;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.Features;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.IO;
using System.Linq;

/// <summary>
/// <c>SparkyEdit --link-test</c> checks the Link effect (<see cref="LinkResolver"/>) without a window, a GPU or media files: a parameter follows another clip's parameter live,
/// Source min / max, Output min / max, Curve and Invert shape it, the wobble source stays in range, loops are refused, removing the Link gives the clip's own value back,
/// an edit of the source changes the frame signature of the clip that follows it, undo, and the project file round trip.
/// </summary>
public static class LinkSelfTest
{
    public const string Flag = "--link-test";

    private const double Tolerance = 1e-3;

    public static int Run(string[] args)
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "sparky-link-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            Fixture f = Setup();
            TestEffectIsRegistered();
            TestAddressesAreStable(f);
            TestFollowsAnotherClipLive(f);
            TestShaping(f);
            TestWobble(f);
            TestShapeFunctions();
            TestFollowIsDeterministic();
            TestNoiseSource(f);
            TestMarkerSource(f);
            TestMotionSource(f);
            TestShapingParametersReachTheLink(f);
            TestBandAnalysis();
            TestLoopsAreRefused(f);
            TestMultiTarget(f);
            TestSignatureSeesSourceEdits(f);
            TestLinkedReadoutAndRange(f);
            TestRemoveGivesOwnValueBack(f);
            TestUndo(f);
            TestSaveRoundTrip(f, tempRoot);
            Console.WriteLine("LinkSelfTest: all passed");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"LinkSelfTest FAILED: {ex.Message}\n{ex}");
            return 1;
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private sealed record Fixture(Timeline Timeline, Clip Source, Clip Target);

    private static readonly EffectRef LinkRef = new(ClipEffects.LinkDefId);

    private static void Check(string name, bool ok)
    {
        if (!ok)
            throw new InvalidOperationException($"Check failed: {name}");
    }

    private static bool Near(double a, double b, double tolerance = Tolerance) => Math.Abs(a - b) <= tolerance;

    private static Fixture Setup()
    {
        var tl = new Timeline { Name = "Link", FrameRate = FrameRate.Fps30 };
        TimelineEditor.Timeline.ReplaceAll([tl], tl);
        TimelineEditor.History.ClearAll();

        Clip Make(int track, string name)
        {
            var asset = new ImageAsset { Name = name, Metadata = new ImageMetadata { Width = 1920, Height = 1080 } };
            Track t = tl.EnsureTrackExists(track);
            var clip = new Clip { Type = ClipType.Image, Asset = asset, Track = t, Start = 0, Duration = 120 };
            t.Clips.Add(clip);
            return clip;
        }

        Clip source = Make(0, "Source");
        Clip target = Make(1, "Target");
        TimelineEditor.History.ClearAll();
        return new Fixture(tl, source, target);
    }

    private static int PosXCode => LinkResolver.CodeOf(EffectRegistry.Transform.Ref, "position", 0);
    private static int OpacityCode => LinkResolver.CodeOf(EffectRegistry.Opacity.Ref, "opacity", 0);

    private static double Opacity(Clip clip, int frame = 30) => SceneBuilder.Param(clip, EffectRegistry.Opacity.Ref, "opacity", frame, null).X;

    private static void SetLink(Clip clip, string key, double value) =>
        TimelineEditor.Effects.SetParam([clip], LinkRef, key, new ParamValue(value), Components.X, 0);

    private static void SetSourceX(Fixture f, double x) =>
        TimelineEditor.Effects.SetParam([f.Source], EffectRegistry.Transform.Ref, "position", new ParamValue(x, 0), Components.X | Components.Y, 0);

    /// <summary>Opacity of the target follows the source's position X, read over -50..50 and written over 0..100: the plain setup the next tests change.</summary>
    private static void ResetLink(Fixture f)
    {
        SetLink(f.Target, LinkResolver.TargetKey, OpacityCode);
        SetLink(f.Target, LinkResolver.SourceKindKey, LinkResolver.SourceParameter);
        SetLink(f.Target, LinkResolver.SourceClipKey, f.Source.Id);
        SetLink(f.Target, LinkResolver.SourceKey, PosXCode);
        SetLink(f.Target, LinkResolver.DelayKey, 0);
        SetLink(f.Target, LinkResolver.SmoothKey, 0);
        SetLink(f.Target, LinkResolver.CurveKey, 1);
        SetLink(f.Target, LinkResolver.InMinKey, -50);
        SetLink(f.Target, LinkResolver.InMaxKey, 50);
        SetLink(f.Target, LinkResolver.OutMinKey, 0);
        SetLink(f.Target, LinkResolver.OutMaxKey, 100);
        SetLink(f.Target, LinkResolver.InvertKey, 0);
    }

    private static void TestLinkedReadoutAndRange(Fixture f)
    {
        ResetLink(f);
        Check("Opacity is reported as linked", LinkResolver.LinkedComponents(f.Target, EffectRegistry.Opacity.Ref, "opacity", 30, null) == Components.X);
        Check("another parameter is not", LinkResolver.LinkedComponents(f.Target, EffectRegistry.Transform.Ref, "position", 30, null) == Components.None);
        EffectInstance link = LinkResolver.FindLink(f.Target, LinkRef)!;
        SetSourceX(f, 10);
        Check("a source that never changes has no range", !LinkResolver.TryMeasureRange(f.Target, link, out _, out _));
        TimelineEditor.Effects.SetAnimated([f.Source], EffectRegistry.Transform.Ref, "position", true, 0);
        TimelineEditor.Effects.SetParam([f.Source], EffectRegistry.Transform.Ref, "position", new ParamValue(-20, 0), Components.X, 0);
        TimelineEditor.Effects.SetParam([f.Source], EffectRegistry.Transform.Ref, "position", new ParamValue(40, 0), Components.X, 100);
        link = LinkResolver.FindLink(f.Target, LinkRef)!;
        Check("the measured range is the source's own", LinkResolver.TryMeasureRange(f.Target, link, out double lo, out double hi) && Near(lo, -20) && Near(hi, 40));
        TimelineEditor.Effects.SetAnimated([f.Source], EffectRegistry.Transform.Ref, "position", false, 0);
    }

    private static void TestEffectIsRegistered()
    {
        EffectDef? def = EffectRegistry.Find(ClipEffects.LinkDefId);
        Check("the Link effect is registered", def != null);
        Check("it is in the Utility category", SparkyEdit.EffectsPanel.EffectLibrary.Find(ClipEffects.LinkDefId) is { IsLink: true, Category: "Utility" });
        foreach (string key in new[] { LinkResolver.TargetKey, LinkResolver.SourceKindKey, LinkResolver.SourceClipKey, LinkResolver.SourceKey, LinkResolver.DelayKey, LinkResolver.SmoothKey,
                                       LinkResolver.CurveKey, LinkResolver.InMinKey, LinkResolver.InMaxKey, LinkResolver.OutMinKey, LinkResolver.OutMaxKey, LinkResolver.InvertKey, LinkResolver.WobbleSpeedKey })
            Check($"parameter '{key}' exists", EffectRegistry.FindParam(ClipEffects.LinkDefId, key) != null);
    }

    private static void TestAddressesAreStable(Fixture f)
    {
        Check("an address is never 0", PosXCode != 0 && OpacityCode != 0);
        Check("the component is in the low two bits", LinkResolver.CodeOf(EffectRegistry.Transform.Ref, "position", 1) == (PosXCode | 1));
        Check("different parameters have different addresses", PosXCode != OpacityCode);
        Check("an address survives a round trip through a stored number", (int)Math.Round((double)OpacityCode) == OpacityCode);
        Check("the target clip offers Opacity as a target", LinkResolver.TryFind(f.Target, OpacityCode, out _));
        Check("the source clip offers Position X", LinkResolver.TryFind(f.Source, PosXCode, out _));
    }

    private static void TestFollowsAnotherClipLive(Fixture f)
    {
        Check("a clip without a Link keeps its own opacity", Near(Opacity(f.Target), 100.0));
        Check("the source clip has a real id", f.Source.Id != 0 && f.Source.Id != f.Target.Id);

        SetSourceX(f, 25);
        TimelineEditor.Effects.AddEffect([f.Target], LinkRef);
        Check("the clip knows it has a Link", f.Target.Effects is { HasLinks: true });
        ResetLink(f);

        // 25 in -50..50 = 0.75 -> 75 %
        Check("the target follows the source (25 -> 75 %)", Near(Opacity(f.Target), 75.0));
        SetSourceX(f, -50);
        Check("the source moves, the target follows live (-50 -> 0 %)", Near(Opacity(f.Target), 0.0));
        SetSourceX(f, 50);
        Check("the source moves again (50 -> 100 %)", Near(Opacity(f.Target), 100.0));
        SetSourceX(f, 80);
        Check("a source beyond its range is held at the end", Near(Opacity(f.Target), 100.0));
        Check("the source clip itself is untouched", Near(Opacity(f.Source), 100.0));
    }

    private static void TestShaping(Fixture f)
    {
        ResetLink(f);
        SetSourceX(f, 25); // 0.75

        SetLink(f.Target, LinkResolver.CurveKey, 2);
        Check("Curve 2 shapes the response (0.75^2 = 56.25 %)", Near(Opacity(f.Target), 56.25));
        SetLink(f.Target, LinkResolver.CurveKey, 1);

        SetLink(f.Target, LinkResolver.InvertKey, 1);
        Check("Invert flips it (25 %)", Near(Opacity(f.Target), 25.0));
        SetLink(f.Target, LinkResolver.InvertKey, 0);

        SetLink(f.Target, LinkResolver.OutMinKey, 20);
        SetLink(f.Target, LinkResolver.OutMaxKey, 60);
        Check("the output range is applied (20 + 40 * 0.75 = 50 %)", Near(Opacity(f.Target), 50.0));
        SetLink(f.Target, LinkResolver.OutMinKey, 0);
        SetLink(f.Target, LinkResolver.OutMaxKey, 100);

        SetLink(f.Target, LinkResolver.InMinKey, 0);
        SetLink(f.Target, LinkResolver.InMaxKey, 100);
        Check("a different Source range changes the result (25 of 0..100 = 25 %)", Near(Opacity(f.Target), 25.0));
        SetLink(f.Target, LinkResolver.InMinKey, -50);
        SetLink(f.Target, LinkResolver.InMaxKey, 50);

        // Smoothing and delay of a value that does not move change nothing
        SetLink(f.Target, LinkResolver.DelayKey, 0.5);
        SetLink(f.Target, LinkResolver.SmoothKey, 0.5);
        Check("Delay and Smooth leave a still source alone", Near(Opacity(f.Target, 60), 75.0));
        SetLink(f.Target, LinkResolver.DelayKey, 0);
        SetLink(f.Target, LinkResolver.SmoothKey, 0);

        // A target value is always within the target parameter's own limits
        SetLink(f.Target, LinkResolver.OutMinKey, -500);
        SetLink(f.Target, LinkResolver.OutMaxKey, 500);
        double clamped = Opacity(f.Target);
        Check("the result stays within the parameter's limits", clamped >= 0.0 && clamped <= 100.0);
        SetLink(f.Target, LinkResolver.OutMinKey, 0);
        SetLink(f.Target, LinkResolver.OutMaxKey, 100);

        // A Link that is switched off does nothing
        TimelineEditor.Effects.SetEnabled([f.Target], LinkRef, false);
        Check("a switched-off Link gives the clip's own value", Near(Opacity(f.Target), 100.0));
        TimelineEditor.Effects.SetEnabled([f.Target], LinkRef, true);
        Check("switched on again it follows again", Near(Opacity(f.Target), 75.0));

        // A source that is gone does nothing
        SetLink(f.Target, LinkResolver.SourceClipKey, 999999);
        Check("a source clip that is gone gives the clip's own value", Near(Opacity(f.Target), 100.0));
        SetLink(f.Target, LinkResolver.SourceClipKey, f.Source.Id);
        Check("and it is back when the source is", Near(Opacity(f.Target), 75.0));
    }

    private static void TestWobble(Fixture f)
    {
        ResetLink(f);
        SetLink(f.Target, LinkResolver.SourceKindKey, LinkResolver.SourceWobble);
        SetLink(f.Target, LinkResolver.WobbleSpeedKey, 1);

        double min = double.MaxValue, max = double.MinValue;
        for (int frame = 0; frame < 120; frame++)
        {
            double v = Opacity(f.Target, frame);
            Check($"the wobble stays within the output range (frame {frame})", v >= -Tolerance && v <= 100.0 + Tolerance);
            min = Math.Min(min, v);
            max = Math.Max(max, v);
        }
        Check("the wobble moves", max - min > 10.0);
        Check("the wobble is a pure function of time (same frame, same value)", Near(Opacity(f.Target, 40), Opacity(f.Target, 40)));
        SetLink(f.Target, LinkResolver.SourceKindKey, LinkResolver.SourceParameter);
    }

    // ------------------------------------------------------------------------------------------------------ phase 3

    private static void TestShapeFunctions()
    {
        double[] straight = [0.0, 0.25, 0.5, 0.75, 1.0];
        for (double x = 0.0; x <= 1.0; x += 0.05)
            Check($"a straight response changes nothing at {x:0.00}", Near(LinkResolver.ResponseCurve(straight, x), x, 1e-9));
        double[] ease = [0.0, 0.05, 0.3, 0.7, 1.0];
        Check("the response curve passes through its points", Near(LinkResolver.ResponseCurve(ease, 0.25), 0.05) && Near(LinkResolver.ResponseCurve(ease, 0.5), 0.3) && Near(LinkResolver.ResponseCurve(ease, 1.0), 1.0));
        double[] wild = [1.0, 0.0, 1.0, 0.0, 1.0];
        for (double x = 0.0; x <= 1.0; x += 0.01)
        {
            double y = LinkResolver.ResponseCurve(wild, x);
            Check("the response curve stays inside 0..1", y >= 0.0 && y <= 1.0);
        }

        Check("default shaping is the identity", Near(LinkResolver.Shape(0.37, 0, 0, straight, 1, false), 0.37, 1e-9));
        Check("threshold: below it is 0", Near(LinkResolver.Shape(0.3, 0.5, 0, straight, 1, false), 0.0));
        Check("threshold: the rest is stretched", Near(LinkResolver.Shape(0.75, 0.5, 0, straight, 1, false), 0.5) && Near(LinkResolver.Shape(1.0, 0.5, 0, straight, 1, false), 1.0));
        Check("quantize to 2 levels is on / off", Near(LinkResolver.Shape(0.4, 0, 2, straight, 1, false), 0.0) && Near(LinkResolver.Shape(0.6, 0, 2, straight, 1, false), 1.0));
        Check("quantize to 5 levels", Near(LinkResolver.Shape(0.3, 0, 5, straight, 1, false), 0.25) && Near(LinkResolver.Shape(0.9, 0, 5, straight, 1, false), 1.0));
        Check("invert", Near(LinkResolver.Shape(0.25, 0, 0, straight, 1, true), 0.75));
        Check("curve is a power", Near(LinkResolver.Shape(0.5, 0, 0, straight, 2, false), 0.25));
        Check("a custom response is used", Near(LinkResolver.Shape(0.5, 0, 0, ease, 1, false), 0.3));
    }

    private static void TestFollowIsDeterministic()
    {
        const double fps = 30.0;
        // a step up at frame 60 (value 0 -> 1), a step down at frame 120
        double Signal(double frame) => frame >= 60.0 && frame < 120.0 ? 1.0 : 0.0;

        double at60 = LinkResolver.Follow(0.2, 0.5, fps, 60, Signal);
        double at66 = LinkResolver.Follow(0.2, 0.5, fps, 66, Signal);   // 0.2 s after the step
        double at90 = LinkResolver.Follow(0.2, 0.5, fps, 90, Signal);   // 1 s after: settled
        double at126 = LinkResolver.Follow(0.2, 0.5, fps, 126, Signal); // 0.2 s after falling
        double at180 = LinkResolver.Follow(0.2, 0.5, fps, 180, Signal);
        Check("follower starts at 0", at60 < 0.2); // a frame after the step it has risen a little
        Check("attack: after one time constant it is about 63 %", Near(at66, 1.0 - Math.Exp(-1.0), 0.06));
        Check("attack settles at 1", at90 > 0.97);
        Check("release is slower than attack", Near(at126, Math.Exp(-0.2 / 0.5), 0.06) && at126 > 0.6);
        Check("release settles at 0", at180 < 0.03);
        Check("the same frame always gives the same number", LinkResolver.Follow(0.2, 0.5, fps, 66, Signal) == at66);
        Check("no attack and no release length follows at once", Near(LinkResolver.Follow(0.0, 0.0001, fps, 60, Signal), 1.0, 1e-6));
    }

    private static void TestNoiseSource(Fixture f)
    {
        for (double t = -5.0; t < 20.0; t += 0.173)
        {
            double v = LinkResolver.Noise(t, 7);
            Check("noise stays in 0..1", v >= 0.0 && v <= 1.0);
            Check("noise is a pure function", v == LinkResolver.Noise(t, 7));
        }
        bool differs = false;
        for (double t = 0.3; t < 5.0; t += 0.5)
            differs |= !Near(LinkResolver.Noise(t, 1), LinkResolver.Noise(t, 2), 1e-6);
        Check("another seed gives another noise", differs);
        Check("noise is continuous", Math.Abs(LinkResolver.Noise(2.0, 3) - LinkResolver.Noise(2.0001, 3)) < 0.01);

        ResetLink(f);
        SetLink(f.Target, LinkResolver.SourceKindKey, LinkResolver.SourceNoise);
        SetLink(f.Target, LinkResolver.WobbleSpeedKey, 2);
        SetLink(f.Target, LinkResolver.SeedKey, 5);
        double a = Opacity(f.Target, 10), b = Opacity(f.Target, 70);
        Check("the noise link drives the target inside the output range", a >= 0.0 && a <= 100.0 && b >= 0.0 && b <= 100.0);
        Check("the noise changes over time", !Near(a, b, 1e-3));
        Check("the same frame gives the same value", Near(Opacity(f.Target, 10), a, 1e-9));
        SetLink(f.Target, LinkResolver.SeedKey, 6);
        Check("the seed changes the noise", !Near(Opacity(f.Target, 10), a, 1e-3));
        SetLink(f.Target, LinkResolver.SeedKey, 0);
    }

    private static void TestMarkerSource(Fixture f)
    {
        f.Timeline.Markers.Clear();
        ResetLink(f);
        SetLink(f.Target, LinkResolver.SourceKindKey, LinkResolver.SourceMarker);
        SetLink(f.Target, LinkResolver.MarkerDecayKey, 0.5); // 15 frames at 30 fps
        Check("no markers: nothing", Near(Opacity(f.Target, 40), 0.0));

        f.Timeline.Markers.Add(new Marker { Start = 30 });
        f.Timeline.Markers.Add(new Marker { Start = 90 });
        Check("before the first marker: 0", Near(Opacity(f.Target, 20), 0.0));
        Check("on a marker: full", Near(Opacity(f.Target, 30), 100.0, 0.01));
        Check("half way through the decay: half", Near(Opacity(f.Target, 30 + 7), 100.0 * (1.0 - (7.0 / 15.0)), 0.5));
        Check("after the decay: 0", Near(Opacity(f.Target, 60), 0.0));
        Check("the next marker pulses again", Near(Opacity(f.Target, 90), 100.0, 0.01));

        int before = LinkResolver.SignatureOf(f.Target);
        f.Timeline.Markers.Add(new Marker { Start = 100 });
        Check("adding a marker changes the frame signature", LinkResolver.SignatureOf(f.Target) != before);
        before = LinkResolver.SignatureOf(f.Target);
        f.Timeline.Markers[0].Start = 31;
        Check("moving a marker changes the frame signature", LinkResolver.SignatureOf(f.Target) != before);
        f.Timeline.Markers.Clear();
        SetLink(f.Target, LinkResolver.SourceKindKey, LinkResolver.SourceParameter);
    }

    private static void TestMotionSource(Fixture f)
    {
        ResetLink(f);
        TimelineEditor.Effects.SetAnimated([f.Source], EffectRegistry.Transform.Ref, "position", true, 0);
        TimelineEditor.Effects.SetParam([f.Source], EffectRegistry.Transform.Ref, "position", new ParamValue(0, 0), Components.X, 0);
        TimelineEditor.Effects.SetParam([f.Source], EffectRegistry.Transform.Ref, "position", new ParamValue(100, 0), Components.X, 100);
        SetLink(f.Target, LinkResolver.MotionKey, 1);
        SetLink(f.Target, LinkResolver.InMinKey, 0);
        SetLink(f.Target, LinkResolver.InMaxKey, 60); // units per second
        double mid = Opacity(f.Target, 50);
        // linear keys: 100 units over 100 frames = 1 unit per frame = 30 units per second = half of 60
        Check($"motion: 30 units per second over 0..60 is 50 % (got {mid})", Near(mid, 50.0, 1.0));
        Check("motion before the movement starts is the same (a steady slope)", Near(Opacity(f.Target, 10), mid, 1.0));
        SetLink(f.Target, LinkResolver.InvertKey, 1);
        Check("motion can be inverted", Near(Opacity(f.Target, 50), 100.0 - mid, 1.0));
        SetLink(f.Target, LinkResolver.InvertKey, 0);

        EffectInstance link = LinkResolver.FindLink(f.Target, LinkRef)!;
        Check("auto range measures the speed", LinkResolver.TryMeasureRange(f.Target, link, out double lo, out double hi) && hi > 25.0 && hi < 35.0);

        SetLink(f.Target, LinkResolver.MotionKey, 0);
        TimelineEditor.Effects.SetAnimated([f.Source], EffectRegistry.Transform.Ref, "position", false, 0);
    }

    private static void TestShapingParametersReachTheLink(Fixture f)
    {
        f.Timeline.Markers.Clear();
        ResetLink(f);
        SetLink(f.Target, LinkResolver.SourceKindKey, LinkResolver.SourceMarker);
        SetLink(f.Target, LinkResolver.MarkerDecayKey, 1.0);
        f.Timeline.Markers.Add(new Marker { Start = 30 });
        Check("plain pulse at the marker", Near(Opacity(f.Target, 30), 100.0, 0.01));
        SetLink(f.Target, LinkResolver.ThresholdKey, 0.5);
        Check("threshold: half way down the decay is 0", Near(Opacity(f.Target, 45), 0.0, 0.01));
        Check("threshold: still full on the marker", Near(Opacity(f.Target, 30), 100.0, 0.01));
        SetLink(f.Target, LinkResolver.ThresholdKey, 0);
        SetLink(f.Target, LinkResolver.StepsKey, 2);
        Check("quantize: on / off", Near(Opacity(f.Target, 38), 100.0, 0.01) && Near(Opacity(f.Target, 52), 0.0, 0.01));
        SetLink(f.Target, LinkResolver.StepsKey, 0);
        SetLink(f.Target, LinkResolver.ReleaseKey, 0.5);
        double eased = Opacity(f.Target, 30 + 15);
        Check("release makes the level lag behind", eased > 100.0 * 0.5 - 1.0 && eased < 100.0);
        Check("attack and release are stable between calls", Near(Opacity(f.Target, 45), eased, 1e-9));
        SetLink(f.Target, LinkResolver.ReleaseKey, 0);
        SetLink(f.Target, LinkResolver.AttackKey, 0.3);
        Check("attack: the level is still rising at the marker", Opacity(f.Target, 31) < 100.0 * 0.5);
        SetLink(f.Target, LinkResolver.AttackKey, 0);
        string[] rc = LinkResolver.ResponseKeys;
        SetLink(f.Target, rc[2], 1.0); // the middle of the response jumps to 1
        double lifted = Opacity(f.Target, 45); // pulse 0.5 -> response gives 1 at 50 % input
        Check("a response point changes the output", Near(lifted, 100.0, 1.0));
        SetLink(f.Target, rc[2], 0.5);
        f.Timeline.Markers.Clear();
        SetLink(f.Target, LinkResolver.SourceKindKey, LinkResolver.SourceParameter);
    }

    private static void TestBandAnalysis()
    {
        const int rate = 44100;
        var samples = new float[rate * 3];
        for (int i = 0; i < samples.Length; i++)
        {
            double t = i / (double)rate;
            double hz = t < 1.0 ? 80.0 : t < 2.0 ? 1000.0 : 6000.0;
            samples[i] = (float)(0.5 * Math.Sin(2.0 * Math.PI * hz * t));
        }
        AudioBands.Envelope env = AudioBands.AnalyzeSamples(samples, rate);
        Check("the envelope covers the sound", Near(env.DurationSeconds, 3.0, 0.01) && env.Bands.Length == 3);
        Check("80 Hz is bass", env.Sample(0, 0.5) > 0.8 && env.Sample(1, 0.5) < 0.15 && env.Sample(2, 0.5) < 0.05);
        Check("1000 Hz is mid", env.Sample(1, 1.5) > 0.8 && env.Sample(0, 1.5) < 0.15 && env.Sample(2, 1.5) < 0.05);
        Check("6000 Hz is high", env.Sample(2, 2.5) > 0.8 && env.Sample(0, 2.5) < 0.05 && env.Sample(1, 2.5) < 0.15);
        Check("outside the sound is 0", env.Sample(0, 10.0) == 0.0 && env.Sample(0, -1.0) == 0.0);

        var silence = AudioBands.AnalyzeSamples(new float[rate], rate);
        Check("silence stays 0 (the noise floor is not stretched)", silence.Sample(0, 0.5) == 0.0 && silence.Sample(2, 0.5) == 0.0);
        var hiss = new float[rate];
        var rng = new Random(1);
        for (int i = 0; i < hiss.Length; i++)
            hiss[i] = (float)((rng.NextDouble() - 0.5) * 1e-5);
        Check("a very quiet hiss stays near 0", AudioBands.AnalyzeSamples(hiss, rate).Sample(2, 0.5) < 0.1);
    }

    private static void TestLoopsAreRefused(Fixture f)
    {
        ResetLink(f);
        // The Target's opacity follows the Source's Position X. Making the Source's Position X follow the Target's opacity would close a loop.
        Check("a loop through two clips is refused", LinkResolver.WouldLoop(f.Source, PosXCode, f.Target, OpacityCode));
        Check("a parameter following itself is refused", LinkResolver.WouldLoop(f.Target, OpacityCode, f.Target, OpacityCode));
        Check("a link that is not a loop is allowed", !LinkResolver.WouldLoop(f.Target, OpacityCode, f.Source, PosXCode));
        Check("an unrelated parameter is allowed", !LinkResolver.WouldLoop(f.Source, LinkResolver.CodeOf(EffectRegistry.Transform.Ref, "position", 1), f.Target, OpacityCode));

        // A loop that got in anyway (an edited project file) must not hang or crash: it just stops following
        TimelineEditor.Effects.AddEffect([f.Source], LinkRef);
        TimelineEditor.Effects.SetParam([f.Source], LinkRef, LinkResolver.TargetKey, new ParamValue(PosXCode), Components.X, 0);
        TimelineEditor.Effects.SetParam([f.Source], LinkRef, LinkResolver.SourceKindKey, new ParamValue(LinkResolver.SourceParameter), Components.X, 0);
        TimelineEditor.Effects.SetParam([f.Source], LinkRef, LinkResolver.SourceClipKey, new ParamValue(f.Target.Id), Components.X, 0);
        TimelineEditor.Effects.SetParam([f.Source], LinkRef, LinkResolver.SourceKey, new ParamValue(OpacityCode), Components.X, 0);
        double a = Opacity(f.Target);
        Check("a loop in the data ends (finite value)", double.IsFinite(a));
        Check("a loop in the data does not hang the frame signature", LinkResolver.SignatureOf(f.Target) == LinkResolver.SignatureOf(f.Target));
        TimelineEditor.Effects.RemoveEffect([f.Source], LinkRef);
        Check("the loop is gone with its Link", !(f.Source.Effects is { HasLinks: true }));
    }

    private static void TestMultiTarget(Fixture f)
    {
        ResetLink(f);
        int scaleX = LinkResolver.CodeOf(EffectRegistry.Transform.Ref, "scale", 0);
        int scaleY = LinkResolver.CodeOf(EffectRegistry.Transform.Ref, "scale", 1);
        SetLink(f.Target, LinkResolver.TargetKeys[1], scaleX);
        SetLink(f.Target, LinkResolver.TargetKeys[2], scaleY);
        SetLink(f.Target, LinkResolver.OutMinKey, 50);
        SetLink(f.Target, LinkResolver.OutMaxKey, 150);
        SetSourceX(f, 0); // midpoint -> 100

        Check("multi-target drives Opacity", Near(Opacity(f.Target), 100.0));
        ParamValue sc = SceneBuilder.Param(f.Target, EffectRegistry.Transform.Ref, "scale", 30, null);
        Check("multi-target drives Scale X", Near(sc.X, 100.0));
        Check("multi-target drives Scale Y", Near(sc.Y, 100.0));
        Check("LinkedComponents reports both Scale X and Y", LinkResolver.LinkedComponents(f.Target, EffectRegistry.Transform.Ref, "scale", 30, null) == (Components.X | Components.Y));
        Check("LinkedComponents reports Opacity", LinkResolver.LinkedComponents(f.Target, EffectRegistry.Opacity.Ref, "opacity", 30, null) == Components.X);
        Check("WouldLoop detects cycle through target2", LinkResolver.WouldLoop(f.Source, PosXCode, f.Target, scaleX));

        // Per-target intensity scaling (50% = half excursion, 200% = double excursion from outMin)
        SetLink(f.Target, LinkResolver.TargetScaleKeys[1], 50);
        SetLink(f.Target, LinkResolver.TargetScaleKeys[2], 200);
        ParamValue scScaled = SceneBuilder.Param(f.Target, EffectRegistry.Transform.Ref, "scale", 30, null);
        Check("target2 at 50% scales excursion from outMin (50 + 50 * 0.5 = 75)", Near(scScaled.X, 75.0));
        Check("target3 at 200% scales excursion from outMin (50 + 50 * 2.0 = 150)", Near(scScaled.Y, 150.0));
        Check("primary target remains unscaled (100%)", Near(Opacity(f.Target), 100.0));

        SetLink(f.Target, LinkResolver.TargetScaleKeys[0], 50);
        Check("primary target at 50% scales excursion from outMin (50 + 50 * 0.5 = 75)", Near(Opacity(f.Target), 75.0));

        SetLink(f.Target, LinkResolver.TargetScaleKeys[0], 100);
        SetLink(f.Target, LinkResolver.TargetScaleKeys[1], 100);
        SetLink(f.Target, LinkResolver.TargetScaleKeys[2], 100);
        SetLink(f.Target, LinkResolver.TargetKeys[1], 0);
        SetLink(f.Target, LinkResolver.TargetKeys[2], 0);
    }

    private static void TestSignatureSeesSourceEdits(Fixture f)
    {
        ResetLink(f);
        int before = LinkResolver.SignatureOf(f.Target);
        SetSourceX(f, -10);
        int after = LinkResolver.SignatureOf(f.Target);
        Check("an edit of the source clip changes the frame signature of the clip that follows it", before != after);
        Check("a clip without a Link has signature 0", LinkResolver.SignatureOf(f.Source) == 0);
    }

    private static void TestRemoveGivesOwnValueBack(Fixture f)
    {
        ResetLink(f);
        SetSourceX(f, -50);
        Check("the Link is driving the opacity to 0", Near(Opacity(f.Target), 0.0));
        TimelineEditor.Effects.RemoveEffect([f.Target], LinkRef);
        Check("the clip no longer reports a Link", !(f.Target.Effects is { HasLinks: true }));
        Check("removing the Link gives the clip's own value back", Near(Opacity(f.Target), 100.0));
        TimelineEditor.Effects.AddEffect([f.Target], LinkRef);
        ResetLink(f);
    }

    private static void TestUndo(Fixture f)
    {
        TimelineEditor.Effects.RemoveEffect([f.Target], LinkRef);
        TimelineEditor.History.ClearAll();
        TimelineEditor.Effects.AddEffect([f.Target], LinkRef);
        Check("added", f.Target.Effects is { HasLinks: true });
        TimelineEditor.History.Undo();
        Check("undo removes the Link", !(f.Target.Effects is { HasLinks: true }));
        TimelineEditor.History.Redo();
        Check("redo brings it back", f.Target.Effects is { HasLinks: true });
        ResetLink(f);
        SetSourceX(f, 25);
        TimelineEditor.History.ClearAll();
        SetLink(f.Target, LinkResolver.InvertKey, 1);
        Check("Invert on", Near(Opacity(f.Target), 25.0));
        TimelineEditor.History.Undo();
        Check("undo of a Link setting restores the response", Near(Opacity(f.Target), 75.0));
    }

    private static void TestSaveRoundTrip(Fixture f, string tempRoot)
    {
        ResetLink(f);
        SetSourceX(f, 25);
        SetLink(f.Target, LinkResolver.CurveKey, 2);
        double before = Opacity(f.Target);

        string path = Path.Combine(tempRoot, "link.sparky");
        SparkyFile file = SparkyMapper.Snapshot("LinkTest", "SelfTest", path);
        SparkyIo.Write(path, file);
        SparkyFile read = SparkyIo.Read(path);
        var warnings = new System.Collections.Generic.List<LoadWarning>();
        LoadedProject loaded = SparkyMapper.Build(read, path, warnings);
        Check("loading raised no warning about the link", !warnings.Any(w => w.Message.Contains("link", StringComparison.OrdinalIgnoreCase)));

        Timeline lt = loaded.Timelines.First(t => t.Name == "Link");
        Clip loadedTarget = lt.Clips.First(c => c.Asset?.Name == "Target");
        Clip loadedSource = lt.Clips.First(c => c.Asset?.Name == "Source");
        Check("the Link is on the loaded clip", loadedTarget.Effects is { HasLinks: true });
        Check("it still follows the same clip (same id)", loadedSource.Id == f.Source.Id);
        Check("the loaded clip is drawn the same (value)", Near(Opacity(loadedTarget), before));
        TimelineEditor.Effects.SetParam([loadedSource], EffectRegistry.Transform.Ref, "position", new ParamValue(-50, 0), Components.X | Components.Y, 0);
        Check("and it still follows live after loading", Near(Opacity(loadedTarget), 0.0));
    }
}
