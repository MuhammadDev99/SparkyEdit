namespace SparkyEdit.Dev.SelfTests;

using SparkyEdit.AssetPanel;
using SparkyEdit.EffectsPanel;
using SparkyEdit.PlaybackPipeline.AudioOutput;
using SparkyEdit.PlaybackPipeline.FrameScheduling;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.IO;
using System.Linq;

/// <summary>
/// <c>SparkyEdit --speed-ramp-test</c> checks the Speed Ramp effect (<see cref="SpeedRamp"/> and <see cref="SpeedRampTimeline"/>)
/// without a window, a GPU or media files: linked audio sync, duration updates, cascade pushing of following clips,
/// unscaled existing keyframes, keyframed speed integration, audio time map sync, disable/remove/undo, and split.
/// </summary>
public static class SpeedRampSelfTest
{
    public const string Flag = "--speed-ramp-test";

    private static readonly EffectRef RampRef = new(SpeedRamp.DefId);

    public static int Run(string[] args)
    {
        try
        {
            TestEffectRegistered();
            Fixture f = Setup();
            TestAddSyncsLinkedAudio(f);
            TestConstantSpeedShrinksAndGrowsAndPushes(f);
            TestExistingKeyframesStayUnscaled(f);
            TestKeyframedRampMonotonicAndAudioSync(f);
            TestDisableRemoveUndo(f);
            TestSplitPreservesContinuity();
            TestWordAccuracy();
            TestHighSpeedNavigation();
            TestInterpolationParamsAndMirroring();
            TestLinkedSpeed();
            TestAdjustmentLayerWarp();
            Console.WriteLine("SpeedRampSelfTest: all passed");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"SpeedRampSelfTest FAILED: {ex.Message}\n{ex}");
            return 1;
        }
    }

    private sealed record Fixture(Timeline Timeline, Clip Video, Clip Audio, Clip Follower);

    private static void Check(string name, bool ok)
    {
        if (!ok)
            throw new InvalidOperationException($"Check failed: {name}");
    }

    private static bool Near(double a, double b, double tol = 0.05) => Math.Abs(a - b) <= tol;

    private static void TestLinkedSpeed()
    {
        Fixture f = Setup();
        var link = new EffectRef(ClipEffects.LinkDefId);
        TimelineEditor.Effects.AddEffect([f.Video], RampRef);
        TimelineEditor.Effects.AddEffect([f.Video], link);

        void Set(string key, double value) =>
            TimelineEditor.Effects.SetParam([f.Video], link, key, new ParamValue(value), Components.X, 0);

        // a wobble with output min == max is a constant linked speed of 200%
        Set(SparkyEdit.PlaybackPipeline.SceneComposition.LinkResolver.SourceKindKey, SparkyEdit.PlaybackPipeline.SceneComposition.LinkResolver.SourceWobble);
        Set(SparkyEdit.PlaybackPipeline.SceneComposition.LinkResolver.OutMinKey, 200);
        Set(SparkyEdit.PlaybackPipeline.SceneComposition.LinkResolver.OutMaxKey, 200);
        Set(SparkyEdit.PlaybackPipeline.SceneComposition.LinkResolver.TargetKey, SparkyEdit.PlaybackPipeline.SceneComposition.LinkResolver.CodeOf(RampRef, SpeedRamp.SpeedKey, 0));

        Check("linked: keep length", f.Video.Duration == 100 && f.Audio.Duration == 100);
        Check("linked: video plays at 200%", Near(ClipResolver.SourceFrameAt(f.Video, 10), 40));
        Check("linked: partner audio follows", Near(ClipResolver.SourceFrameAt(f.Audio, 10), 40));
        Check("linked: inverse map", Near(SpeedRamp.BaseToTimelineFrame(f.Video, 20), 10));
        Check("linked: frame table", Near(SpeedRamp.BuildFrameTable(f.Video, f.Video.Effects!.Items[0], 100)[100], 200));

        TimelineEditor.Effects.SetParam([f.Video], RampRef, SpeedLink.FitKey, new ParamValue(1), Components.X, 0);
        Check("linked: fit length halves the clip and its audio", f.Video.Duration == 50 && f.Audio.Duration == 50);

        TimelineEditor.Effects.SetEnabled([f.Video], link, false);
        Check("linked: switching the Link off restores the length", f.Video.Duration == 100 && f.Audio.Duration == 100);
        Check("linked: switching the Link off restores the speed", Near(ClipResolver.SourceFrameAt(f.Video, 10), 30));

        TimelineEditor.Effects.SetEnabled([f.Video], link, true);
        TimelineEditor.Effects.RemoveEffect([f.Video], link);
        Check("linked: removing the Link restores the length", f.Video.Duration == 100 && f.Audio.Duration == 100);
    }

    private static void TestEffectRegistered()
    {
        ShaderEffectDefinition? def = EffectLibrary.Find(SpeedRamp.DefId);
        Check("speedramp registered", def is { IsSpeedRamp: true, IsLogic: true, HasStrength: false });
    }

    /// <summary>
    /// Speed Ramp on an ADJUSTMENT LAYER is a non-destructive time warp of the layers below: no clip length, start or source range changes,
    /// only the moment of its media a layer reads (ClipResolver.MediaTime). Removing the effect puts everything back.
    /// </summary>
    private static void TestAdjustmentLayerWarp()
    {
        var tl = new Timeline { Name = "SpeedRampWarp", FrameRate = FrameRate.Fps30 };
        TimelineEditor.Timeline.ReplaceAll([tl], tl);
        TimelineEditor.History.ClearAll();

        var videoAsset = new VideoAsset
        {
            Name = "WarpClip",
            Metadata = new VideoMetadata { Width = 1920, Height = 1080, Duration = TimeSpan.FromSeconds(10) }
        };
        Track vTrack = tl.EnsureTrackExists(0);
        Track aTrack = tl.EnsureTrackExists(1);
        var video = new Clip { Type = ClipType.Video, Asset = videoAsset, Track = vTrack, Start = 0, Duration = 100, SourceIn = 0 };
        var adj = new Clip { Type = ClipType.Adjustment, Asset = new AdjustmentAsset { Name = "WarpAdj" }, Track = aTrack, Start = 20, Duration = 60 };
        vTrack.Clips.Add(video);
        aTrack.Clips.Add(adj);
        TimelineEditor.History.ClearAll();

        double fps = 30.0;
        double SecondsAt(int frame) => ClipResolver.Resolve(tl, frame).Layers.First(l => ReferenceEquals(l.Clip, video)).SourceSeconds;
        void CheckLengthsUntouched(string when)
        {
            Check($"warp ({when}): video start/length/source range untouched", video.Start == 0 && video.Duration == 100 && video.SourceIn == 0 && video.SourceDuration == 100);
            Check($"warp ({when}): adjustment layer keeps its place and length", adj.Start == 20 && adj.Duration == 60 && adj.SourceDuration == 60);
        }

        Check("warp: Speed Ramp can go on an adjustment layer", TimelineEditor.Effects.AddEffect([adj], RampRef) == 1);
        Check("warp: the layer hosts a warp, not a stretch", SpeedRamp.TryGetWarp(adj, out _) && !SpeedRamp.TryGetActive(adj, out _));
        CheckLengthsUntouched("added");
        Check("warp: 100% changes nothing", Near(SecondsAt(40), 40 / fps, 1e-6));

        TimelineEditor.Effects.SetParam([adj], RampRef, SpeedRamp.SpeedKey, new ParamValue(200.0), Components.X, 0);
        CheckLengthsUntouched("200%");
        Check("warp: before the layer nothing changes", Near(SecondsAt(10), 10 / fps, 1e-6));
        Check("warp: first frame of the layer is the real frame", Near(SecondsAt(20), 20 / fps, 1e-6));
        Check("warp: 200% reads twice as fast inside the layer (frame 40 -> media frame 60)", Near(SecondsAt(40), 60 / fps, 1e-6));
        ResolvedLayer warped = ClipResolver.Resolve(tl, 40).Layers.First(l => ReferenceEquals(l.Clip, video));
        Check("warp: the layer knows it is re-timed and at what rate (temporal effects scale by it)", warped.TimeWarped && Near(warped.TimeRate, 2.0, 1e-6));
        ResolvedLayer plain = ClipResolver.Resolve(tl, 10).Layers.First(l => ReferenceEquals(l.Clip, video));
        Check("warp: outside the layer the clip is not re-timed", !plain.TimeWarped && Near(plain.TimeRate, 1.0, 1e-9));
        Check("warp: a clip that runs past its own end reads the media beyond it (frame 79 -> media frame 138)", Near(SecondsAt(79), 138 / fps, 1e-6));
        Check("warp: after the layer ends real time carries on", Near(SecondsAt(80), 80 / fps, 1e-6));

        TimelineEditor.Effects.SetParam([adj], RampRef, SpeedRamp.SpeedKey, new ParamValue(50.0), Components.X, 0);
        CheckLengthsUntouched("50%");
        Check("warp: 50% reads half as fast (frame 50 -> media frame 35)", Near(SecondsAt(50), 35 / fps, 1e-6));

        SpeedRamp.TryGetWarp(adj, out EffectInstance inst);
        Check("warp: identity before the layer", Near(SpeedRamp.WarpLocalFrame(adj, inst, -5.0), -5.0, 1e-9));
        Check("warp: between two frames is linear", Near(SpeedRamp.WarpLocalFrame(adj, inst, 30.5), 15.25, 1e-9));
        Check("warp: the end of the layer", Near(SpeedRamp.WarpLocalFrame(adj, inst, 60.0), 30.0, 1e-9));
        Check("warp: past the end real time carries on from the warp's end", Near(SpeedRamp.WarpLocalFrame(adj, inst, 70.0), 40.0, 1e-9));

        // Rejoin real time: the speeds are scaled so the layer's last frame lands where real time is (no jump when the layer ends)
        TimelineEditor.Effects.SetParam([adj], RampRef, SpeedRamp.SpeedKey, new ParamValue(200.0), Components.X, 0);
        TimelineEditor.Effects.SetParam([adj], RampRef, SpeedRamp.RejoinKey, new ParamValue(1.0), Components.X, 0);
        SpeedRamp.TryGetWarp(adj, out EffectInstance rejoined);
        CheckLengthsUntouched("rejoin");
        Check("rejoin: a constant 200% becomes real time (the end of the layer is where real time is)", Near(SpeedRamp.WarpLocalFrame(adj, rejoined, 60.0), 60.0, 1e-9));
        Check("rejoin: the picture inside the layer is untouched at constant speed", Near(SecondsAt(50), 50 / fps, 1e-6));
        TimelineEditor.Effects.SetParam([adj], RampRef, SpeedRamp.RejoinKey, new ParamValue(0.0), Components.X, 0);
        Check("rejoin: off again gives back the plain 200%", Near(SecondsAt(40), 60 / fps, 1e-6));

        // A Link on the layer drives the Speed (the layer's own Opacity is the source here: 100 -> speed 200%, 0 -> speed 100%)
        var linkRef = new EffectRef(ClipEffects.LinkDefId);
        TimelineEditor.Effects.SetParam([adj], RampRef, SpeedRamp.SpeedKey, new ParamValue(100.0), Components.X, 0);
        TimelineEditor.Effects.AddEffect([adj], linkRef);
        void SetLink(string key, double value) => TimelineEditor.Effects.SetParam([adj], linkRef, key, new ParamValue(value), Components.X, 0);
        SetLink(SparkyEdit.PlaybackPipeline.SceneComposition.LinkResolver.TargetKey, SparkyEdit.PlaybackPipeline.SceneComposition.LinkResolver.CodeOf(RampRef, SpeedRamp.SpeedKey, 0));
        SetLink(SparkyEdit.PlaybackPipeline.SceneComposition.LinkResolver.SourceKindKey, SparkyEdit.PlaybackPipeline.SceneComposition.LinkResolver.SourceParameter);
        SetLink(SparkyEdit.PlaybackPipeline.SceneComposition.LinkResolver.SourceClipKey, adj.Id);
        SetLink(SparkyEdit.PlaybackPipeline.SceneComposition.LinkResolver.SourceKey, SparkyEdit.PlaybackPipeline.SceneComposition.LinkResolver.CodeOf(EffectRegistry.Opacity.Ref, "opacity", 0));
        SetLink(SparkyEdit.PlaybackPipeline.SceneComposition.LinkResolver.InMinKey, 0);
        SetLink(SparkyEdit.PlaybackPipeline.SceneComposition.LinkResolver.InMaxKey, 100);
        SetLink(SparkyEdit.PlaybackPipeline.SceneComposition.LinkResolver.OutMinKey, 100);
        SetLink(SparkyEdit.PlaybackPipeline.SceneComposition.LinkResolver.OutMaxKey, 200);
        Check("link: a Link driving the layer's Speed re-times the picture (opacity 100 -> 200%: frame 40 -> media frame 60)", Near(SecondsAt(40), 60 / fps, 1e-6));
        TimelineEditor.Effects.SetParam([adj], EffectRegistry.Opacity.Ref, "opacity", new ParamValue(0.0), Components.X, 0);
        Check("link: the table follows the source (opacity 0 -> 100%: frame 40 -> media frame 40)", Near(SecondsAt(40), 40 / fps, 1e-6));
        TimelineEditor.Effects.SetParam([adj], EffectRegistry.Opacity.Ref, "opacity", new ParamValue(100.0), Components.X, 0);
        TimelineEditor.Effects.RemoveEffect([adj], linkRef);
        CheckLengthsUntouched("link");

        // Affect audio: off by default (the sound below keeps its time), on = the sound follows the same warp
        TimelineEditor.Effects.SetParam([adj], RampRef, SpeedRamp.SpeedKey, new ParamValue(200.0), Components.X, 0);
        Check("audio: a layer that does not affect audio re-times no sound", SpeedRamp.AudioWarpsAbove(tl, 0, 0, 100) == null);
        TimelineEditor.Effects.SetParam([adj], RampRef, SpeedRamp.AffectAudioKey, new ParamValue(1.0), Components.X, 0);
        System.Collections.Generic.List<Clip>? audioWarps = SpeedRamp.AudioWarpsAbove(tl, 0, 0, 100);
        Check("audio: with Affect audio on, the layer above the track re-times its sound", audioWarps is { Count: 1 } && ReferenceEquals(audioWarps[0], adj));
        Check("audio: a track above the layer is not re-timed", SpeedRamp.AudioWarpsAbove(tl, 1, 0, 100) == null);
        Check("audio: a clip that does not overlap the layer is not re-timed", SpeedRamp.AudioWarpsAbove(tl, 0, 90, 100) == null);
        Check("audio: the sound reads the same media frame as the picture (frame 40 -> 60)", audioWarps != null && Near(SpeedRamp.WarpAudioFrame(audioWarps, 40.0), 60.0, 1e-9) && Near(SecondsAt(40), 60 / fps, 1e-6));
        Check("audio: before the layer the sound is on real time", audioWarps != null && Near(SpeedRamp.WarpAudioFrame(audioWarps, 10.0), 10.0, 1e-9));
        CheckLengthsUntouched("affect audio");
        TimelineEditor.Effects.SetParam([adj], RampRef, SpeedRamp.AffectAudioKey, new ParamValue(0.0), Components.X, 0);

        TimelineEditor.Effects.RemoveEffect([adj], RampRef);
        CheckLengthsUntouched("removed");
        Check("warp: removing the effect puts the picture back", Near(SecondsAt(50), 50 / fps, 1e-6) && Near(SecondsAt(79), 79 / fps, 1e-6));
    }

    private static Fixture Setup()
    {
        var tl = new Timeline { Name = "SpeedRamp", FrameRate = FrameRate.Fps30 };
        TimelineEditor.Timeline.ReplaceAll([tl], tl);
        TimelineEditor.History.ClearAll();

        var videoAsset = new VideoAsset
        {
            Name = "ClipA",
            Metadata = new VideoMetadata { Width = 1920, Height = 1080, Duration = TimeSpan.FromSeconds(10) }
        };
        var audioAsset = new AudioAsset
        {
            Name = "ClipA_Audio",
            Metadata = new AudioMetadata { Duration = TimeSpan.FromSeconds(10) }
        };

        Track vTrack = tl.EnsureTrackExists(0);
        Track aTrack = tl.EnsureTrackExists(1);

        int linkId = Clip.GenerateNextId();
        var video = new Clip
        {
            Type = ClipType.Video,
            Asset = videoAsset,
            Track = vTrack,
            Start = 0,
            Duration = 100,
            SourceIn = 20,
            LinkId = linkId,
        };
        var audio = new Clip
        {
            Type = ClipType.Audio,
            Asset = audioAsset,
            Track = aTrack,
            Start = 0,
            Duration = 100,
            SourceIn = 20,
            LinkId = linkId,
        };
        var follower = new Clip
        {
            Type = ClipType.Video,
            Asset = videoAsset,
            Track = vTrack,
            Start = 100,
            Duration = 50,
            SourceIn = 0,
        };

        vTrack.Clips.Add(video);
        vTrack.Clips.Add(follower);
        aTrack.Clips.Add(audio);
        TimelineEditor.History.ClearAll();
        return new Fixture(tl, video, audio, follower);
    }

    private static void TestAddSyncsLinkedAudio(Fixture f)
    {
        int added = TimelineEditor.Effects.AddEffect([f.Video], RampRef);
        Check("added to video", added == 1);
        Check("mirrored to linked audio", ClipEffects.HasEffect(f.Audio.Effects, SpeedRamp.DefId));
        Check("duration unchanged at 100%", f.Video.Duration == 100 && f.Audio.Duration == 100);
        Check("sourcespan == 100", f.Video.SourceDuration == 100 && f.Audio.SourceDuration == 100);
    }

    private static void TestConstantSpeedShrinksAndGrowsAndPushes(Fixture f)
    {
        TimelineEditor.Effects.SetParam([f.Video], RampRef, SpeedRamp.SpeedKey, new ParamValue(200.0), Components.X, 0);
        Check("200% shrinks video to 50", f.Video.Duration == 50);
        Check("200% shrinks audio to 50", f.Audio.Duration == 50);
        Check("lane duration stays 100 when Sync is off", KeyAggregation.LongestDuration([f.Video]) == 100);
        Check("lane duration follows 50 when Sync is on", KeyAggregation.LongestDuration([f.Video], followRampLength: true) == 50);
        Check("frame 70 remains covered when sped up", KeyAggregation.Covers(f.Video, 70));
        Check("SourceDuration stays 100", f.Video.SourceDuration == 100);
        Check("SourceFrameAt(25) == SourceIn + 50", Near(ClipResolver.SourceFrameAt(f.Video, 25), 20.0 + 50.0));
        Check("follower did not pull back", f.Follower.Start == 100);

        TimelineEditor.Effects.SetParam([f.Video], RampRef, SpeedRamp.SpeedKey, new ParamValue(50.0), Components.X, 0);
        Check("50% grows video to 200", f.Video.Duration == 200);
        Check("50% grows audio to 200", f.Audio.Duration == 200);
        Check("lane duration stays 100 at 50% when Sync is off", KeyAggregation.LongestDuration([f.Video]) == 100);
        Check("lane duration follows 200 at 50% when Sync is on", KeyAggregation.LongestDuration([f.Video], followRampLength: true) == 200);
        Check("follower pushed to 200", f.Follower.Start == 200);
    }

    private static void TestExistingKeyframesStayUnscaled(Fixture f)
    {
        EffectRef opacityRef = EffectRegistry.Opacity.Ref;
        TimelineEditor.Effects.SetAnimated([f.Video], opacityRef, "opacity", true, 30);
        TimelineEditor.Effects.SetParam([f.Video], opacityRef, "opacity", new ParamValue(25.0), Components.X, 30);

        TimelineEditor.Effects.SetParam([f.Video], RampRef, SpeedRamp.SpeedKey, new ParamValue(200.0), Components.X, 0);
        Check("opacity key still at frame 30", ClipEffects.HasKeyAt(f.Video.Effects, opacityRef, "opacity", 30));
        Check("opacity value at 30 preserved", Near(ClipEffects.Get(f.Video.Effects, opacityRef, "opacity", 30).X, 25.0));
    }

    private static void TestKeyframedRampMonotonicAndAudioSync(Fixture f)
    {
        TimelineEditor.Effects.SetAnimated([f.Video], RampRef, SpeedRamp.SpeedKey, true, 0);
        TimelineEditor.Effects.SetParam([f.Video], RampRef, SpeedRamp.SpeedKey, new ParamValue(50.0), Components.X, 0);
        TimelineEditor.Effects.SetParam([f.Video], RampRef, SpeedRamp.SpeedKey, new ParamValue(200.0), Components.X, 60);

        Check("keyframed duration > 50 and < 200", f.Video.Duration > 50 && f.Video.Duration < 200);
        Check("audio duration matches video", f.Audio.Duration == f.Video.Duration);

        double prev = -1.0;
        for (int t = 0; t < f.Video.Duration; t++)
        {
            double sf = ClipResolver.SourceFrameAt(f.Video, t);
            Check($"monotonic at {t}", sf > prev);
            prev = sf;
        }

        // Verify end of clip reaches SourceOut (within 1 frame rounding)
        double endSf = ClipResolver.SourceFrameAt(f.Video, f.Video.Duration - 1);
        Check("reaches near SourceOut", endSf >= f.Video.SourceOut - 3.0 && endSf <= f.Video.SourceOut + 1.0);

        // Verify AudioTimeMap matches video source offset at start, mid, and end
        Check("audio ramp active", SpeedRamp.TryGetActive(f.Audio, out EffectInstance audioInst));
        double[] table = SpeedRamp.BuildFrameTable(f.Audio, audioInst, f.Audio.Duration);
        double[] sampleAtFrame = new double[table.Length];
        for (int k = 0; k < table.Length; k++)
            sampleAtFrame[k] = ((f.Audio.SourceIn + table[k]) / 30.0) * 48000.0;
        var map = new AudioTimeMap(0.0, 48000.0 / 30.0, sampleAtFrame, 1.0, 1.0);

        int midFrame = f.Video.Duration / 2;
        long midSample = (long)(midFrame * (48000.0 / 30.0));
        map.SampleAt(midSample, out double audioPos, out _);
        double audioSrcFrame = (audioPos / 48000.0) * 30.0;
        double videoSrcFrame = ClipResolver.SourceFrameAt(f.Video, midFrame);
        Check("audio and video source frame match at midpoint", Near(audioSrcFrame, videoSrcFrame, 0.01));
    }

    private static void TestDisableRemoveUndo(Fixture f)
    {
        // Disable Speed Ramp -> restores 100-frame duration
        TimelineEditor.Effects.SetEnabled([f.Video], RampRef, false);
        Check("disabled restores video duration 100", f.Video.Duration == 100);
        Check("disabled restores audio duration 100", f.Audio.Duration == 100);

        // Undo re-enables Speed Ramp
        TimelineEditor.History.Undo();
        Check("undo restores ramped duration", f.Video.Duration != 100);

        // Remove Speed Ramp -> restores 100-frame duration on both
        TimelineEditor.Effects.RemoveEffect([f.Video], RampRef);
        Check("removed restores video duration 100", f.Video.Duration == 100);
        Check("removed restores audio duration 100", f.Audio.Duration == 100);

        // Undo brings Speed Ramp back
        TimelineEditor.History.Undo();
        Check("undo restores Speed Ramp effect", ClipEffects.HasEffect(f.Video.Effects, SpeedRamp.DefId));
        Check("undo restores ramped duration again", f.Video.Duration == f.Audio.Duration && f.Video.Duration != 100);
    }

    private static void TestSplitPreservesContinuity()
    {
        Fixture f = Setup();
        TimelineEditor.Effects.AddEffect([f.Video], RampRef);
        TimelineEditor.Effects.SetAnimated([f.Video], RampRef, SpeedRamp.SpeedKey, true, 0);
        TimelineEditor.Effects.SetParam([f.Video], RampRef, SpeedRamp.SpeedKey, new ParamValue(50.0), Components.X, 0);
        TimelineEditor.Effects.SetParam([f.Video], RampRef, SpeedRamp.SpeedKey, new ParamValue(200.0), Components.X, 60);

        int cutFrame = f.Video.Duration / 2;
        double expectedRightSourceIn = ClipResolver.SourceFrameAt(f.Video, cutFrame);

        TimelineEditor.Clips.Split([new SplitClip(f.Video, cutFrame)]);
        Track vTrack = f.Timeline.Tracks[0];
        Clip left = vTrack.Clips[0];
        Clip right = vTrack.Clips[1];

        Check("split created right piece", ReferenceEquals(left, f.Video) && right.Start == cutFrame);
        Check("right SourceIn matches continuous ramp", Near(right.SourceIn, expectedRightSourceIn, 1.0));
        Check("left + right SourceDuration == 100", Math.Abs((left.SourceDuration + right.SourceDuration) - 100) <= 1);
    }

    private static void TestWordAccuracy()
    {
        Fixture f = Setup();
        TimelineEditor.Effects.AddEffect([f.Video], RampRef);
        TimelineEditor.Effects.SetAnimated([f.Video], RampRef, SpeedRamp.SpeedKey, true, 0);
        // Word "hello" occupies base frames s in [20, 30) (10 source frames). Hold at 25% over [20, 30).
        TimelineEditor.Effects.SetParam([f.Video], RampRef, SpeedRamp.SpeedKey, new ParamValue(100.0), Components.X, 0);
        TimelineEditor.Effects.SetParam([f.Video], RampRef, SpeedRamp.SpeedKey, new ParamValue(25.0), Components.X, 20);
        TimelineEditor.Effects.SetParam([f.Video], RampRef, SpeedRamp.SpeedKey, new ParamValue(100.0), Components.X, 30);
        TimelineEditor.Effects.SetKeyInterpolation([f.Video],
            [new KeyRef(RampRef, SpeedRamp.SpeedKey, 0), new KeyRef(RampRef, SpeedRamp.SpeedKey, 20), new KeyRef(RampRef, SpeedRamp.SpeedKey, 30)],
            Interpolation.Hold);

        // 20 frames @ 100% (20) + 10 frames @ 25% (40) + 70 frames @ 100% (70) = 130
        Check("word ramp duration == 130", f.Video.Duration == 130);
        Check("word start at timeline 20 -> SourceIn + 20", Near(ClipResolver.SourceFrameAt(f.Video, 20), 20.0 + 20.0, 0.01));
        Check("word midpoint at timeline 40 -> SourceIn + 25", Near(ClipResolver.SourceFrameAt(f.Video, 40), 20.0 + 25.0, 0.01));
        Check("TimelineToBaseFrame(40) == 25", Near(SpeedRamp.TimelineToBaseFrame(f.Video, 40), 25.0, 0.01));
        Check("BaseToTimelineFrame(25) == 40", Near(SpeedRamp.BaseToTimelineFrame(f.Video, 25), 40.0, 0.01));
        Check("word end at timeline 60 -> SourceIn + 30", Near(ClipResolver.SourceFrameAt(f.Video, 60), 20.0 + 30.0, 0.01));
        Check("post-word timeline 70 -> SourceIn + 40", Near(ClipResolver.SourceFrameAt(f.Video, 70), 20.0 + 40.0, 0.01));

        // Add an earlier 200% speed-up at base frames [0, 10) -> 5 timeline frames instead of 10.
        TimelineEditor.Effects.SetParam([f.Video], RampRef, SpeedRamp.SpeedKey, new ParamValue(200.0), Components.X, 0);
        TimelineEditor.Effects.SetParam([f.Video], RampRef, SpeedRamp.SpeedKey, new ParamValue(100.0), Components.X, 10);
        TimelineEditor.Effects.SetKeyInterpolation([f.Video],
            [new KeyRef(RampRef, SpeedRamp.SpeedKey, 0), new KeyRef(RampRef, SpeedRamp.SpeedKey, 10)],
            Interpolation.Hold);

        // 10 @ 200% (5) + 10 @ 100% (10) + 10 @ 25% (40) + 70 @ 100% (70) = 125
        Check("earlier speed-up duration == 125", f.Video.Duration == 125);
        Check("hello still starts at SourceIn + 20 (timeline 15)", Near(ClipResolver.SourceFrameAt(f.Video, 15), 20.0 + 20.0, 0.01));
        Check("hello midpoint still at SourceIn + 25 (timeline 35)", Near(ClipResolver.SourceFrameAt(f.Video, 35), 20.0 + 25.0, 0.01));
        Check("hello still ends at SourceIn + 30 (timeline 55)", Near(ClipResolver.SourceFrameAt(f.Video, 55), 20.0 + 30.0, 0.01));
    }

    private static void TestHighSpeedNavigation()
    {
        Fixture f = Setup();
        TimelineEditor.Effects.AddEffect([f.Video], RampRef);
        TimelineEditor.Effects.SetAnimated([f.Video], RampRef, SpeedRamp.SpeedKey, true, 10);
        TimelineEditor.Effects.SetParam([f.Video], RampRef, SpeedRamp.SpeedKey, new ParamValue(200.0), Components.X, 10);
        TimelineEditor.Effects.SetParam([f.Video], RampRef, SpeedRamp.SpeedKey, new ParamValue(200.0), Components.X, 50);

        int tf50 = (int)Math.Round(SpeedRamp.BaseToTimelineFrame(f.Video, 50));
        int tf10 = (int)Math.Round(SpeedRamp.BaseToTimelineFrame(f.Video, 10));

        Timeline? prevTimeline = SparkyEdit.TimelinePanel.TimelineContext.Instance.ActiveTimeline;
        SparkyEdit.TimelinePanel.TimelineContext.Instance.ActiveTimeline = f.Timeline;
        try
        {
            // Start 1 frame past key 50 (where TimelineToBaseFrame(tf50 + 1) == 52, and at tf50 TimelineToBaseFrame(tf50) == 50)
            f.Timeline.PlayheadPosition = tf50 + 1;
            SparkyEdit.TimelinePanel.Features.EffectCommands.Instance.GoToAnyKeyframe([f.Video], forward: false);
            Check($"nav back from tf50+1 ({tf50 + 1}) lands at tf50 ({tf50}), got {f.Timeline.PlayheadPosition}", f.Timeline.PlayheadPosition == tf50);

            SparkyEdit.TimelinePanel.Features.EffectCommands.Instance.GoToAnyKeyframe([f.Video], forward: false);
            Check("nav back from tf50 lands at tf10", f.Timeline.PlayheadPosition == tf10);

            SparkyEdit.TimelinePanel.Features.EffectCommands.Instance.GoToAnyKeyframe([f.Video], forward: true);
            Check("nav forward from tf10 lands at tf50", f.Timeline.PlayheadPosition == tf50);

            // Odd base frame at 200% speed: BaseToTimelineFrame(51) = 25.5 -> 26, TimelineToBaseFrame(26) = 52 != 51
            TimelineEditor.Effects.SetParam([f.Video], RampRef, SpeedRamp.SpeedKey, new ParamValue(200.0), Components.X, 51);
            int tf51 = (int)Math.Round(SpeedRamp.BaseToTimelineFrame(f.Video, 51));
            int resolved51 = SpeedRamp.ResolvedBaseFrameAt(f.Video, tf51);
            Check($"ResolvedBaseFrameAt(tf51={tf51}) == 51, got {resolved51}", resolved51 == 51);
            Check("KeyHere is true at odd base frame 51", KeyAggregation.KeyHere([f.Video], RampRef, SpeedRamp.SpeedKey, resolved51));
        }
        finally
        {
            SparkyEdit.TimelinePanel.TimelineContext.Instance.ActiveTimeline = prevTimeline;
        }
    }

    private static readonly EffectRef SmoothFramesRef = new(ClipEffects.SmoothFramesDefId);

    private static void TestInterpolationParamsAndMirroring()
    {
        var rampDef = EffectLibrary.Find(SpeedRamp.DefId)!;
        Check("speedramp no longer has useinterp", !rampDef.Params.Any(p => p.Key == "useinterp"));

        var smoothDef = EffectLibrary.Find(ClipEffects.SmoothFramesDefId);
        Check("smoothframes registered", smoothDef != null);
        Check("smoothframes has useinterp param", smoothDef!.Params.Any(p => p.Key == ClipEffects.SmoothFramesUseInterpKey));

        Fixture f = Setup();
        TimelineEditor.Effects.AddEffect([f.Video], SmoothFramesRef);
        Check("HasActiveSmoothFrames true after add", ClipEffects.HasActiveSmoothFrames(f.Video));

        TimelineEditor.Effects.SetParam([f.Video], SmoothFramesRef, ClipEffects.SmoothFramesUseInterpKey, new ParamValue(0.0), Components.X, 0);
        Check("HasActiveSmoothFrames false when useinterp == 0", !ClipEffects.HasActiveSmoothFrames(f.Video));

        TimelineEditor.Effects.SetParam([f.Video], SmoothFramesRef, ClipEffects.SmoothFramesUseInterpKey, new ParamValue(1.0), Components.X, 0);
        Check("HasActiveSmoothFrames true when useinterp == 1", ClipEffects.HasActiveSmoothFrames(f.Video));

        TimelineEditor.Effects.SetEnabled([f.Video], SmoothFramesRef, false);
        Check("HasActiveSmoothFrames false when disabled", !ClipEffects.HasActiveSmoothFrames(f.Video));

        TimelineEditor.Effects.SetEnabled([f.Video], SmoothFramesRef, true);
        Check("HasActiveSmoothFrames true when re-enabled", ClipEffects.HasActiveSmoothFrames(f.Video));

        var seqClip = new Clip { Type = ClipType.Sequence };
        Check("CanApply smoothframes on Sequence", EffectOperations.CanApply(seqClip, smoothDef));
        Check("CanApply smoothframes refused on Audio", !EffectOperations.CanApply(f.Audio, smoothDef));

        // SlowMoCache lookup: maps [StartSec, EndSec] to localSeconds = sourceSeconds - StartSec
        string tempSpan = System.IO.Path.GetTempFileName();
        string tempSrc = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"slowmo_src_{Guid.NewGuid():N}.mp4");
        try
        {
            SparkyEdit.SlowMoPanel.SlowMoCache.SetTestEntries(tempSrc, (2.0, 5.0, 4, tempSpan));
            Check("SlowMoCache misses before span", !SparkyEdit.SlowMoPanel.SlowMoCache.TryGetInterpolatedMedia(tempSrc, 1.5, out _, out _));
            Check("SlowMoCache hits inside span", SparkyEdit.SlowMoPanel.SlowMoCache.TryGetInterpolatedMedia(tempSrc, 3.25, out string mediaPath, out double localSec)
                && string.Equals(mediaPath, tempSpan, StringComparison.OrdinalIgnoreCase)
                && Near(localSec, 1.25, 1e-6));
            Check("SlowMoCache misses after span", !SparkyEdit.SlowMoPanel.SlowMoCache.TryGetInterpolatedMedia(tempSrc, 5.5, out _, out _));
        }
        finally
        {
            SparkyEdit.SlowMoPanel.SlowMoCache.SetTestEntries(tempSrc);
            try { System.IO.File.Delete(tempSpan); } catch { }
        }
    }
}
