namespace SparkyEdit.Dev.SelfTests;

using SparkyEdit.AssetPanel;
using SparkyEdit.EffectsPanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Linq;

/// <summary>
/// <c>SparkyEdit --reverse-test</c> checks the Reverse Playback effect and the "the same effect can be added again" rule without a window, a GPU or media files:
/// the effect is registered with its Reversed checkbox, it flips <see cref="Clip.IsReversed"/> (and the linked audio's), the checkbox / power button / remove play the clip forward again,
/// two copies cancel out, undo restores the flag, a shader effect can sit on a clip twice (own instance numbers, own panel sections), and an effect with <c>"singleInstance": true</c> refuses a second copy.
/// </summary>
public static class ReverseSelfTest
{
    public const string Flag = "--reverse-test";

    private static readonly EffectRef Rev0 = new(ClipEffects.ReverseDefId);
    private static readonly EffectRef Rev1 = new(ClipEffects.ReverseDefId, 1);

    public static int Run(string[] args)
    {
        try
        {
            TestRegistered();
            (Clip video, Clip audio) = Setup();
            TestFlagFollowsEffect(video, audio);
            TestTwoCopiesCancel(video, audio);
            TestUndo(video, audio);
            TestShaderEffectTwice(video);
            TestSingleInstanceRefused(video);
            Console.WriteLine("ReverseSelfTest: all passed");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"ReverseSelfTest FAILED: {ex.Message}\n{ex}");
            return 1;
        }
    }

    private static void Check(string name, bool ok)
    {
        if (!ok)
            throw new InvalidOperationException($"Check failed: {name}");
    }

    private static void TestRegistered()
    {
        ShaderEffectDefinition? def = EffectLibrary.Find(ClipEffects.ReverseDefId);
        Check("reverse registered", def is { IsReverse: true, IsLogic: true });
        Check("reverse can be added twice", def is { SingleInstance: false });
        Check("reverse has the Reversed checkbox", def!.Params.Any(p => p.Key == ReverseEffect.ReversedKey));
        Check("speed ramp is explicitly single", EffectLibrary.Find(SpeedRamp.DefId) is { SingleInstance: true });
    }

    private static (Clip, Clip) Setup()
    {
        var tl = new Timeline { Name = "Reverse", FrameRate = FrameRate.Fps30 };
        TimelineEditor.Timeline.ReplaceAll([tl], tl);
        TimelineEditor.History.ClearAll();
        var videoAsset = new VideoAsset { Name = "V", Metadata = new VideoMetadata { Width = 1920, Height = 1080, Duration = TimeSpan.FromSeconds(10) } };
        var audioAsset = new AudioAsset { Name = "A", Metadata = new AudioMetadata { Duration = TimeSpan.FromSeconds(10) } };
        Track vTrack = tl.EnsureTrackExists(0);
        Track aTrack = tl.EnsureTrackExists(1);
        int linkId = Clip.GenerateNextId();
        var video = new Clip { Type = ClipType.Video, Asset = videoAsset, Track = vTrack, Start = 0, Duration = 100, SourceIn = 0, LinkId = linkId };
        var audio = new Clip { Type = ClipType.Audio, Asset = audioAsset, Track = aTrack, Start = 0, Duration = 100, SourceIn = 0, LinkId = linkId };
        vTrack.Clips.Add(video);
        aTrack.Clips.Add(audio);
        TimelineEditor.History.ClearAll();
        return (video, audio);
    }

    private static void TestFlagFollowsEffect(Clip video, Clip audio)
    {
        Check("starts forward", !video.IsReversed && !audio.IsReversed);
        Check("add reports one clip", TimelineEditor.Effects.AddEffect([video], Rev0) == 1);
        Check("adding reverses the video", video.IsReversed);
        Check("adding reverses the linked audio", audio.IsReversed);
        Check("the audio got the effect too", audio.Effects?.Has(Rev0) == true);
        Check("adding the very same copy again does nothing", TimelineEditor.Effects.AddEffect([video], Rev0) == 0);

        TimelineEditor.Effects.SetParam([video], Rev0, ReverseEffect.ReversedKey, new ParamValue(0.0), Components.X, 0);
        Check("unticking plays forward", !video.IsReversed && !audio.IsReversed);
        TimelineEditor.Effects.SetParam([video], Rev0, ReverseEffect.ReversedKey, new ParamValue(1.0), Components.X, 0);
        Check("ticking reverses again", video.IsReversed && audio.IsReversed);

        TimelineEditor.Effects.SetEnabled([video], Rev0, false);
        Check("power off plays forward", !video.IsReversed && !audio.IsReversed);
        TimelineEditor.Effects.SetEnabled([video], Rev0, true);
        Check("power on reverses", video.IsReversed && audio.IsReversed);

        TimelineEditor.Effects.RemoveEffect([video], Rev0);
        Check("remove plays forward", !video.IsReversed && !audio.IsReversed);
        Check("remove takes the audio's copy too", audio.Effects?.Has(Rev0) != true);
    }

    private static void TestTwoCopiesCancel(Clip video, Clip audio)
    {
        TimelineEditor.Effects.AddEffect([video], Rev0);
        Check("second copy is accepted", TimelineEditor.Effects.AddEffect([video], Rev1) == 1);
        Check("both copies are on the clip", video.Effects!.Has(Rev0) && video.Effects.Has(Rev1));
        Check("two reversals play forward", !video.IsReversed && !audio.IsReversed);
        TimelineEditor.Effects.SetEnabled([video], Rev1, false);
        Check("one of two on = reversed", video.IsReversed && audio.IsReversed);
        TimelineEditor.Effects.RemoveEffect([video], Rev0);
        Check("removing copy 0 leaves copy 1 (off) = forward", !video.IsReversed && video.Effects!.Has(Rev1) && !video.Effects.Has(Rev0));
        TimelineEditor.Effects.RemoveEffect([video], Rev1);
        Check("all gone, forward", !video.IsReversed && video.Effects?.Has(Rev1) != true);
    }

    private static void TestUndo(Clip video, Clip audio)
    {
        TimelineEditor.History.ClearAll();
        TimelineEditor.Effects.AddEffect([video], Rev0);
        Check("reversed before undo", video.IsReversed && audio.IsReversed);
        TimelineEditor.History.Undo();
        Check("undo plays forward and removes the effect", !video.IsReversed && !audio.IsReversed && video.Effects?.Has(Rev0) != true);
        TimelineEditor.History.Redo();
        Check("redo reverses again", video.IsReversed && audio.IsReversed);
        TimelineEditor.Effects.RemoveEffect([video], Rev0);
    }

    private static void TestShaderEffectTwice(Clip video)
    {
        ShaderEffectDefinition? shader = EffectLibrary.All.FirstOrDefault(e => !e.IsLogic && !e.IsAudio && !e.IsInternal && !e.SingleInstance && e.CanOnVideo());
        Check("a plain shader effect exists", shader != null);
        EffectRef a = new(shader!.DefId);
        EffectRef b = new(shader.DefId, EffectLibrary.NextFreeInstance(video, shader.DefId) + 1);
        Check("first copy added", TimelineEditor.Effects.AddEffect([video], a) == 1);
        int next = EffectLibrary.NextFreeInstance(video, shader.DefId);
        Check("next free instance is 1", next == 1);
        Check("second copy added", TimelineEditor.Effects.AddEffect([video], new EffectRef(shader.DefId, next)) == 1);
        Check("both copies on the clip", video.Effects!.Has(a) && video.Effects.Has(new EffectRef(shader.DefId, 1)));
        var sections = EffectLibrary.AppliedTo([video]).Where(d => d.Id == shader.DefId).ToList();
        Check("two sections", sections.Count == 2 && sections[0].Instance == 0 && sections[1].Instance == 1);
        Check("second section is named 2", sections[1].Name.EndsWith(" 2", StringComparison.Ordinal));
        Check("the renderer chain has both", EffectLibrary.ChainOf(video)!.Count(c => c.Def.DefId == shader.DefId) == 2);
        TimelineEditor.Effects.RemoveEffect([video], new EffectRef(shader.DefId, 1));
        Check("removing copy 1 keeps copy 0", video.Effects!.Has(a) && !video.Effects.Has(new EffectRef(shader.DefId, 1)));
        TimelineEditor.Effects.RemoveEffect([video], a);
    }

    private static void TestSingleInstanceRefused(Clip video)
    {
        Check("speed ramp added", TimelineEditor.Effects.AddEffect([video], new EffectRef(SpeedRamp.DefId)) == 1);
        Check("a second speed ramp is refused", TimelineEditor.Effects.AddEffect([video], new EffectRef(SpeedRamp.DefId, 1)) == 0);
        TimelineEditor.Effects.RemoveEffect([video], new EffectRef(SpeedRamp.DefId));
    }

    private static bool CanOnVideo(this ShaderEffectDefinition e) => EffectOperations.CanApply(new Clip { Type = ClipType.Video }, e);
}
