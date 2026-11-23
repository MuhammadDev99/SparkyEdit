namespace SparkyEdit.Dev.SelfTests;

using SparkyEdit.AssetPanel;
using SparkyEdit.PlaybackPipeline.AudioOutput;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.TransitionControlsPanel;
using SparkyEdit.TransitionsPanel;
using System;
using System.IO;
using AssetCore = SparkyEdit.AssetPanel.Core;

/// <summary>
/// <c>SparkyEdit.exe --sfx-test</c> checks the transition sound effects without media files or a GPU: the catalog and dropdown mapping, how a chosen sound is stored
/// (and that "None", the default, stores nothing), that every sound is finite, audible, normalised, fades at both ends and is a pure function of its seed, and that a rendered sound is
/// a WAV the mixer's reader opens. Exit code 0 = all passed.
/// </summary>
public static class TransitionSfxSelfTest
{
    public const string Flag = "--sfx-test";

    private static int _failures;

    public static int Run(string[] args)
    {
        _ = args;

        // 1. Catalog and dropdown
        Check("catalog: 9 sounds", TransitionSfx.All.Count == 9);
        Check("catalog: dropdown = None + Auto + sounds + Choose from assets", TransitionSfx.Choices.Count == TransitionSfx.All.Count + 3);
        Check("catalog: last choice is Choose from assets", TransitionSfx.Choices[TransitionSfx.ChooseFromAssetsChoice] == TransitionSfx.ChooseFromAssetsName);
        Check("dropdown: 0 is None, the default (null)", TransitionSfx.SoundOfChoice(0) == null && TransitionSfx.ChoiceOf(null) == 0 && TransitionSfx.ChoiceOf(TransitionSfx.None) == 0);
        Check("dropdown: 1 is Auto", TransitionSfx.SoundOfChoice(1) == TransitionSfx.Auto && TransitionSfx.ChoiceOf(TransitionSfx.Auto) == 1);
        bool roundTrip = true;
        for (int i = 0; i < TransitionSfx.ChooseFromAssetsChoice; i++)
            roundTrip &= TransitionSfx.ChoiceOf(TransitionSfx.SoundOfChoice(i)) == i;
        Check("dropdown: built-in entries round-trip", roundTrip);
        Check("dropdown: Choose from assets does not store a sound on its own", TransitionSfx.SoundOfChoice(TransitionSfx.ChooseFromAssetsChoice) == null);
        Check("dropdown: an unknown stored id shows as Auto", TransitionSfx.ChoiceOf("from-a-newer-version") == 1);
        Check("dropdown: an out-of-range entry is None", TransitionSfx.SoundOfChoice(999) == null && TransitionSfx.SoundOfChoice(-3) == null);

        // 1b. Asset-backed sounds (< 30 s)
        Check("asset: formats asset:<id>", TransitionSfx.AssetSound(42) == "asset:42");
        bool parsed42 = TransitionSfx.TryParseAssetId("asset:42", out int id42) && id42 == 42;
        bool badAsset = TransitionSfx.TryParseAssetId("asset:0", out _)
            || TransitionSfx.TryParseAssetId("asset:-3", out _)
            || TransitionSfx.TryParseAssetId("asset:abc", out _)
            || TransitionSfx.TryParseAssetId("asset: 5", out _)
            || TransitionSfx.TryParseAssetId("whoosh", out _)
            || TransitionSfx.TryParseAssetId(null, out _);
        Check("asset: TryParseAssetId accepts positive integers only", parsed42 && !badAsset);
        Check("asset: ChoiceOf maps asset:<id> to Choose from assets", TransitionSfx.ChoiceOf("asset:42") == TransitionSfx.ChooseFromAssetsChoice);
        Check("asset: Effective returns null (no generated fallback)", TransitionSfx.Effective("asset:42", "crossdissolve", "Basic") == null);
        bool durChecks = !TransitionSfx.IsEligibleAssetDuration(TimeSpan.Zero)
            && !TransitionSfx.IsEligibleAssetDuration(TimeSpan.FromSeconds(-1.0))
            && TransitionSfx.IsEligibleAssetDuration(TimeSpan.FromSeconds(0.01))
            && TransitionSfx.IsEligibleAssetDuration(TimeSpan.FromSeconds(29.99))
            && !TransitionSfx.IsEligibleAssetDuration(TimeSpan.FromSeconds(30.0))
            && !TransitionSfx.IsEligibleAssetDuration(TimeSpan.FromSeconds(45.0));
        Check("asset: duration filter allows strictly 0 < dur < 30s", durChecks);

        // 2. Which sound plays
        Check("effective: nothing chosen (the default) is silent", TransitionSfx.Effective(null, "whippan", "Motion") == null);
        Check("effective: None is silent", TransitionSfx.Effective(TransitionSfx.None, "iris", "Wipe") == null);
        Check("effective: a chosen sound wins over the look", TransitionSfx.Effective("zap", "iris", "Wipe") == "zap");
        Check("effective: Auto follows the look", TransitionSfx.Effective(TransitionSfx.Auto, "whippan", "Motion") == "swish");
        Check("effective: an unknown id plays as Auto", TransitionSfx.Effective("nope", "diptoblack", "Dissolve") == "tapestop");
        Check("auto: a text preset gets a sound", TransitionSfx.IsKnown(TransitionSfx.AutoFor(TransitionLibrary.TextIdPrefix + "anything", null)));
        string[] looks = ["crossdissolve", "slide", "zoom", "diptoblack", "diptowhite", "pixeldissolve", "glitch", "pixelate", "spin", "whippan", "barndoors", "iris", "radialwipe", "wipe"];
        bool autoKnown = true;
        foreach (string look in looks)
            autoKnown &= TransitionSfx.IsKnown(TransitionSfx.AutoFor(look, null));
        foreach (string category in new[] { "Basic", "Wipe", "Dissolve", "Distort", "Motion", "Whatever", "" })
            autoKnown &= TransitionSfx.IsKnown(TransitionSfx.AutoFor("a-look-nobody-has-heard-of", category));
        Check("auto: every look and category maps to a sound", autoKnown);

        // 3. Settings: None (the default) stores nothing, a choice is data, other edits keep it
        Check("settings: None on untouched = null (no data)", TransitionSettingsMath.WithSound(null, null, null) == null);
        TransitionSettings? whoosh = TransitionSettingsMath.WithSound(null, null, "whoosh");
        Check("settings: a chosen sound is stored", whoosh is { Sound: "whoosh" });
        Check("settings: back to None clears it", TransitionSettingsMath.WithSound(null, whoosh, null) == null);
        Check("settings: Auto is data (not the default)", TransitionSettingsMath.WithSound(null, null, TransitionSfx.Auto) is { Sound: "auto" });
        Check("settings: the old \"none\" spelling is the default again", TransitionSettingsMath.WithSound(null, null, TransitionSfx.None) == null);
        Check("volume: 100 % is the default and stores nothing", TransitionSettingsMath.WithSoundVolume(null, null, 100.0) == null);
        TransitionSettings? quiet = TransitionSettingsMath.WithSoundVolume(null, null, 40.0);
        Check("volume: another level is stored", quiet is { SoundVolume: 40f });
        Check("volume: back to 100 clears it", TransitionSettingsMath.WithSoundVolume(null, quiet, 100.0) == null);
        Check("volume: clamped to 0..max, NaN is the default", TransitionSettingsMath.ClampVolume(-5) == 0f && TransitionSettingsMath.ClampVolume(9999) == (float)TransitionSfx.MaxVolume && TransitionSettingsMath.ClampVolume(double.NaN) == 100f);
        Check("volume: choosing a sound keeps the level", TransitionSettingsMath.WithSound(null, quiet, "zap") is { Sound: "zap", SoundVolume: 40f });
        Check("volume: choosing None keeps a changed level (data)", TransitionSettingsMath.WithSound(null, TransitionSettingsMath.WithSound(null, quiet, "zap"), null) is { Sound: null, SoundVolume: 40f });
        Check("settings: equal by value", new TransitionSettings(0, 0, 0, 0, null, "pop") == new TransitionSettings(0, 0, 0, 0, null, "pop") && new TransitionSettings(0, 0, 0, 0, null, "pop") != new TransitionSettings(0, 0, 0, 0, null, "zap"));
        Check("settings: a speed-curve edit keeps the sound", TransitionSettingsMath.WithCurve(null, whoosh, null) is { Sound: "whoosh" });
        Check("settings: asset sound is stored", TransitionSettingsMath.WithSound(null, null, TransitionSfx.AssetSound(42)) is { Sound: "asset:42" });

        // 4. Every sound
        foreach (string id in TransitionSfx.All)
        {
            int frames = TransitionSfxSynth.LengthFrames(id, 0.5);
            double accent = TransitionSfxSynth.AccentFraction(id, 0.5);
            Check($"{id}: length is sane ({frames / (double)TransitionSfxSynth.Rate:0.00} s)", frames >= 512 && frames <= TransitionSfxSynth.Rate * 3);
            Check($"{id}: accent in 0..1 ({accent:0.00})", accent >= 0.0 && accent <= 1.0);

            float[] a = TransitionSfxSynth.Render(id, frames, accent, 1234u);
            float[] b = TransitionSfxSynth.Render(id, frames, accent, 1234u);
            float[] c = TransitionSfxSynth.Render(id, frames, accent, 99u);

            bool finite = true;
            double peak = 0.0;
            double energy = 0.0;
            bool same = a.Length == b.Length;
            bool differs = false;
            for (int i = 0; i < a.Length; i++)
            {
                if (!float.IsFinite(a[i]))
                    finite = false;
                peak = Math.Max(peak, Math.Abs(a[i]));
                energy += a[i] * (double)a[i];
                same &= a[i] == b[i];
                differs |= a[i] != c[i];
            }
            double rms = Math.Sqrt(energy / a.Length);

            Check($"{id}: stereo, {frames} frames plus the reverb tail", a.Length == (frames + TransitionSfxSynth.TailFrames(id)) * 2 && TransitionSfxSynth.TailFrames(id) > 0);
            Check($"{id}: finite", finite);
            Check($"{id}: peak under full scale ({peak:0.00})", peak > 0.2 && peak < 1.0);
            Check($"{id}: audible (rms {rms:0.000})", rms > 0.01);
            Check($"{id}: fades in and out (no click)", Math.Abs(a[0]) < 0.01 && Math.Abs(a[1]) < 0.01 && Math.Abs(a[^1]) < 0.01 && Math.Abs(a[^2]) < 0.01);
            Check($"{id}: same seed = same samples", same);
            Check($"{id}: another seed sounds different", differs);
        }
        Check("length: NaN does not break it", TransitionSfxSynth.LengthFrames("riser", double.NaN) >= 512);

        // The sound is exactly as long as its transition, for every sound (a hit is laid on the cut inside it)
        foreach (string id in TransitionSfx.All)
        {
            int span = (int)Math.Round(1.25 * TransitionSfxSynth.Rate);
            Check($"{id}: length = the transition's length", TransitionSfxSynth.LengthFrames(id, 1.25) == span);
            float[] s = TransitionSfxSynth.Render(id, span, 0.5, 5u);
            int tailFrames = TransitionSfxSynth.TailFrames(id);
            int total = span + tailFrames;
            Check($"{id}: rendered buffer = the transition's length + the tail", s.Length == total * 2);

            // It ends gently: the last 2 % is far quieter than the sound's peak, and the level never jumps between neighbouring samples there
            float peakAll = 0f;
            for (int i = 0; i < s.Length; i++)
                peakAll = Math.Max(peakAll, Math.Abs(s[i]));
            float tailPeak = 0f;
            float tailStep = 0f;
            for (int i = (int)(total * 0.98); i < total - 1; i++)
            {
                tailPeak = Math.Max(tailPeak, Math.Max(Math.Abs(s[i * 2]), Math.Abs(s[(i * 2) + 1])));
                tailStep = Math.Max(tailStep, Math.Abs(s[(i * 2) + 2] - s[i * 2]));
            }
            float afterEnd = 0f;
            for (int i = span; i < span + (TransitionSfxSynth.Rate / 20); i++)
                afterEnd = Math.Max(afterEnd, Math.Max(Math.Abs(s[i * 2]), Math.Abs(s[(i * 2) + 1])));
            Check($"{id}: the reverb rings on after the transition ({afterEnd:0.00000})", afterEnd > 1e-5f);
            Check($"{id}: ends gently (last 2 % is {tailPeak / Math.Max(peakAll, 1e-6f):0.000} of the peak, step {tailStep:0.0000})", tailPeak < 0.08f * peakAll && tailStep < 0.02f);
        }
        // Nothing dies out early: every sound, hits included, still sounds in the last fifth of a long transition
        foreach (string id in TransitionSfx.All)
        {
            int span = 3 * TransitionSfxSynth.Rate;
            float[] s = TransitionSfxSynth.Render(id, span, 0.5, 5u);
            float late = 0f;
            for (int i = (int)(span * 0.80); i < (int)(span * 0.97); i++)
                late = Math.Max(late, Math.Max(Math.Abs(s[i * 2]), Math.Abs(s[(i * 2) + 1])));
            Check($"{id}: still sounds late in the transition ({late:0.0000})", late > 0.0005f);
        }

        // 5. The file the plan plays
        int popFrames = TransitionSfxSynth.LengthFrames("pop", 0.3);
        double popAccent = TransitionSfxSynth.AccentFraction("pop", 0.5);
        string? path = TransitionSfxCache.PathFor("pop", popFrames, popAccent, 777u);
        Check("cache: a file was written", path != null && File.Exists(path));
        if (path != null)
        {
            Check("cache: asking again returns the same file", TransitionSfxCache.PathFor("pop", popFrames, popAccent, 777u) == path);
            using WavSource? source = WavSource.Open(path);
            Check("cache: the mixer's WAV reader opens it", source != null);
            if (source != null)
            {
                Check("cache: 48 kHz stereo", source.SampleRate == TransitionSfxSynth.Rate && source.Channels == 2);
                Check("cache: frame count matches (sound + tail)", source.FrameCount == popFrames + TransitionSfxSynth.TailFrames("pop"));
                float peakRead = 0f;
                for (int i = 0; i < 4000; i++)
                {
                    source.Read(i, out float l, out float r);
                    peakRead = Math.Max(peakRead, Math.Max(Math.Abs(l), Math.Abs(r)));
                }
                Check($"cache: the samples read back are not silent ({peakRead:0.00})", peakRead > 0.1f);
            }

            // 6. Asset-backed transition model & AudioPlan playback
            var tempAudio = new AudioAsset
            {
                Name = "test-pop.wav",
                SourcePath = path,
                Metadata = new AudioMetadata { FilePath = path, Duration = TimeSpan.FromSeconds(1.0) },
            };
            AssetCore.Instance.Add(tempAudio);
            try
            {
                var tl = new Timeline { FrameRate = FrameRate.Fps30 };
                var track = new Track { Index = 0, Timeline = tl };
                tl.Tracks.Add(track);
                var clip = new Clip { Type = ClipType.Image, Track = track, Start = 30, Duration = 90, IsEnabled = true };
                track.Clips.Add(clip);
                var trAsset = new TransitionAsset { Kind = TransitionKind.CrossDissolve };
                var tr1 = new Transition
                {
                    Asset = trAsset,
                    Type = TransitionType.Head,
                    ClipRight = clip,
                    RightDuration = 15,
                    Settings = new TransitionSettings(0, 0, 0, 0, null, TransitionSfx.AssetSound(tempAudio.Id), 75f),
                };
                track.Transitions.Add(tr1);

                TransitionPanelModel singleModel = TransitionModelBuilder.Build([tr1], 30, hasProject: true);
                Check("model: asset sound selects Choose from assets + SoundAssetId",
                    singleModel.Sound != null
                    && !singleModel.Sound.Mixed
                    && (int)Math.Round(singleModel.Sound.Value) == TransitionSfx.ChooseFromAssetsChoice
                    && singleModel.SoundAssetId == tempAudio.Id
                    && !singleModel.SoundAssetMixed);

                var tr2 = new Transition
                {
                    Asset = trAsset,
                    Type = TransitionType.Tail,
                    ClipLeft = clip,
                    LeftDuration = 15,
                    Settings = new TransitionSettings(0, 0, 0, 0, null, TransitionSfx.AssetSound(tempAudio.Id + 99), 75f),
                };
                TransitionPanelModel mixedModel = TransitionModelBuilder.Build([tr1, tr2], 30, hasProject: true);
                Check("model: differing asset sounds mark SoundAssetMixed",
                    mixedModel.Sound != null
                    && !mixedModel.Sound.Mixed
                    && mixedModel.SoundAssetId == null
                    && mixedModel.SoundAssetMixed);

                AudioPlan plan = AudioPlanBuilder.Build(tl);
                Check("plan: 1 audio segment scheduled for asset-backed transition", plan.Segments.Length == 1);
                if (plan.Segments.Length == 1)
                {
                    AudioSegment seg = plan.Segments[0];
                    long expectedStart = AudioEngine.SampleRate; // frame 30 @ 30 fps = 1.0 s
                    Check($"plan: segment starts on transition ({seg.N0} == {expectedStart}), non-empty, gain 0.75",
                        seg.N0 == expectedStart && seg.N1 > seg.N0 && Math.Abs(seg.Gain - 0.75f) < 1e-5f);
                    float segPeak = 0f;
                    int checkFrames = (int)Math.Min(4000, seg.Source.FrameCount);
                    for (int i = 0; i < checkFrames; i++)
                    {
                        seg.Source.Read(i, out float l, out float r);
                        segPeak = Math.Max(segPeak, Math.Max(Math.Abs(l), Math.Abs(r)));
                    }
                    Check($"plan: asset segment samples are audible ({segPeak:0.00})", segPeak > 0.1f);
                }
            }
            finally
            {
                WavCache.Clear();
                AssetCore.Instance.Delete([tempAudio]);
            }
        }

        Console.WriteLine(_failures == 0 ? "sfx-test: all passed" : $"sfx-test: {_failures} FAILED");
        return _failures == 0 ? 0 : 1;
    }

    private static void Check(string name, bool ok)
    {
        if (!ok)
            _failures++;
        Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {name}");
    }
}
