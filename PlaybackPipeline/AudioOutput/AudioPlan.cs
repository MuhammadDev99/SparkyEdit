namespace SparkyEdit.PlaybackPipeline.AudioOutput;

using SparkyEdit.AssetPanel;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.TransitionsPanel;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AssetCore = SparkyEdit.AssetPanel.Core;

/// <summary>Non-linear source-sample lookup table for a clip with an active Speed Ramp.</summary>
internal sealed class AudioTimeMap
{
    public readonly double ClipStartSample;
    public readonly double OutputSamplesPerClipFrame;
    public readonly double[] SourceSampleAtFrame;
    public readonly double HeadStep;
    public readonly double TailStep;

    public AudioTimeMap(
        double clipStartSample,
        double outputSamplesPerClipFrame,
        double[] sourceSampleAtFrame,
        double headStep,
        double tailStep)
    {
        ClipStartSample = clipStartSample;
        OutputSamplesPerClipFrame = outputSamplesPerClipFrame;
        SourceSampleAtFrame = sourceSampleAtFrame;
        HeadStep = headStep;
        TailStep = tailStep;
    }

    public void SampleAt(long n, out double pos, out double step)
    {
        double f = (n - ClipStartSample) / OutputSamplesPerClipFrame;
        if (f < 0.0)
        {
            pos = SourceSampleAtFrame[0] + (f * OutputSamplesPerClipFrame) * HeadStep;
            step = HeadStep;
        }
        else if (f >= SourceSampleAtFrame.Length - 1)
        {
            double extra = (f - (SourceSampleAtFrame.Length - 1)) * OutputSamplesPerClipFrame;
            pos = SourceSampleAtFrame[^1] + extra * TailStep;
            step = TailStep;
        }
        else
        {
            int k = (int)f;
            double frac = f - k;
            double s0 = SourceSampleAtFrame[k];
            double s1 = SourceSampleAtFrame[k + 1];
            pos = s0 + ((s1 - s0) * frac);
            step = (s1 - s0) / OutputSamplesPerClipFrame;
        }
    }
}

/// <summary>One stretch of source audio on the (root) timeline, in output samples at 48 kHz. Immutable once built.</summary>
internal sealed class AudioSegment
{
    public long N0;                 // first output sample (timeline)
    public long N1;                 // end (exclusive)
    public required WavSource Source;
    public double Pos0;             // source sample position at N0
    public double Step;             // source samples per output sample (negative = reversed, 1 = normal speed)
    public AudioTimeMap? TimeMap;   // non-null when Speed Ramp is active on the clip
    public bool FadeIn = true;      // short fade at a cut; off where the previous segment continues seamlessly
    public bool FadeOut = true;

    /// <summary>A fixed level on top of everything else (1 = unchanged). Used by the transition sound effects (their Volume slider); clips leave it at 1.</summary>
    public float Gain = 1f;

    /// <summary>Track stereo pan (-1 left .. 0 center .. +1 right).</summary>
    public float Pan = 0f;

    /// <summary>Index of the root-timeline track this segment belongs to, for the mixer's per-track meters; -1 = none (transition sounds, nested sequences).</summary>
    public int TrackIndex = -1;

    /// <summary>The audio transitions that shape this segment's level (a fade in / out, a crossfade half); null = none. Built on the UI thread, read-only for the audio thread.</summary>
    public AudioEnvelope[]? Envelopes;

    /// <summary>
    /// The audio EFFECTS on the clip (Volume, equalizer, echo ...) and on the sequence clips around it; null = none. They act on every sample of the segment, the whole clip long
    /// (a transition, see <see cref="Envelopes"/>, only acts where it sits). Built on the UI thread, read-only for the audio thread.
    /// </summary>
    public AudioFxChain? Fx;

    /// <summary>The 3D speaker of this clip (what the GPU renders); null = the clip has no 3D speaker effect. Built on the UI thread, read-only afterwards.</summary>
    public SpatialDesc? Spatial;

    /// <summary>
    /// True for the segments of a plan that is EXPORTED (set by <see cref="SpatialAudioService.RenderBlocking"/>): their 3D speaker plays the finished offline render of the whole clip.
    /// False (playback): the 3D speaker is rendered live, hop by hop, by <see cref="SpatialLive"/>.
    /// </summary>
    public bool SpatialOffline;

    /// <summary>What the effects remember while this segment plays / is exported. Audio thread only (made by <see cref="AudioPlan.PrepareStates"/>, taken over from the plan this one replaces by <see cref="AudioPlan.AdoptStatesFrom"/>).</summary>
    public AudioFxState? PlayState;

    /// <summary>The same for scrub grains (kept apart: the heavy effects are not run there).</summary>
    public AudioFxState? ScrubState;

    /// <summary>The level the transitions give output sample <paramref name="n"/> (1 when none applies).</summary>
    public float EnvelopeGain(long n)
    {
        AudioEnvelope[]? envelopes = Envelopes;
        if (envelopes == null)
            return 1f;
        float g = 1f;
        for (int i = 0; i < envelopes.Length; i++)
            g *= envelopes[i].GainAt(n);
        return g;
    }
}

/// <summary>
/// One audio transition as the mixer sees it, for one of the two clips it joins: over the output samples [N0, N1) the clip's level follows the transition's gain curve.
/// The progress is worked out from the timeline time (u = C + D * t seconds of the timeline the clip sits on, in frames: u * Fps), so nested sequences and speed changes of a
/// sequence clip carry through. <see cref="Lut"/> is the transition's speed curve, sampled (null = constant speed).
/// </summary>
internal sealed class AudioEnvelope
{
    public long N0;
    public long N1;
    public double C;
    public double D;
    public double Fps;
    public double StartFrame;
    public double Total;
    public bool Leaving;
    public string Mode = AudioTransitionMath.Crossfade;
    public float Curve;
    public float Hold;
    public float[]? Lut;

    public float GainAt(long n)
    {
        if (n < N0 || n >= N1 || Total <= 0.0)
            return 1f;

        double u = C + (D * (n / (double)AudioEngine.SampleRate));
        double p = Math.Clamp(((u * Fps) - StartFrame) / Total, 0.0, 1.0);
        if (Lut != null)
        {
            double x = p * (Lut.Length - 1);
            int i = (int)x;
            int j = Math.Min(i + 1, Lut.Length - 1);
            p = Lut[i] + ((Lut[j] - Lut[i]) * (x - i));
        }

        AudioTransitionMath.Gains(Mode, Curve, Hold, p, out float leaving, out float arriving);
        return Leaving ? leaving : arriving;
    }
}

/// <summary>
/// Everything the audio thread needs, flattened out of the timeline on the UI thread: the audio thread never touches the
/// editor's lists. Nested sequences are flattened too (their time mapping is composed into each segment).
/// </summary>
internal sealed class AudioPlan
{
    public static readonly AudioPlan Empty = new([]);

    public AudioSegment[] Segments { get; }

    public AudioPlan(AudioSegment[] segments) => Segments = segments;

    /// <summary>Makes the memory of every segment that has effects (UI thread, before the plan goes to the audio thread, so the audio thread rarely has to allocate).</summary>
    public void PrepareStates()
    {
        foreach (AudioSegment s in Segments)
        {
            if (s.Fx != null && s.PlayState == null)
                s.PlayState = s.Fx.CreateState(scrub: false);
        }
    }

    /// <summary>
    /// A plan replaces <paramref name="previous"/> while playing (an edit: a parameter was dragged, a clip trimmed). A segment that is the same stretch of the same sound with the same effects keeps what the
    /// effects remember, so a reverb tail or a delay line carries on instead of being cut and rebuilt. Call it under the engine's lock (the audio thread renders under it too).
    /// </summary>
    public void AdoptStatesFrom(AudioPlan? previous)
    {
        if (previous == null || ReferenceEquals(previous, this))
            return;

        List<AudioFxState>? taken = null;
        foreach (AudioSegment s in Segments)
        {
            if (s.Fx == null)
                continue;

            foreach (AudioSegment o in previous.Segments)
            {
                AudioFxState? state = o.PlayState;
                if (state == null || o.Fx == null || !ReferenceEquals(o.Source, s.Source) || (o.TimeMap == null) != (s.TimeMap == null) || Math.Abs(o.Step - s.Step) > 1e-9 || !o.Fx.SameShapeAs(s.Fx))
                    continue;
                if (Math.Abs(o.Pos0 + (o.Step * (s.N0 - o.N0)) - s.Pos0) > 0.5)
                    continue; // another stretch of the file, or moved on the timeline
                if (taken != null && taken.Contains(state))
                    continue;

                (taken ??= []).Add(state);
                s.PlayState = state; // the state is not tied to a plan: its Next says where it stands
                break;
            }
        }
    }
}

/// <summary>Keeps the memory-mapped WAVs open while playing. Cleared on stop so the cache generator can rewrite the files. UI thread only.</summary>
internal static class WavCache
{
    private static readonly Dictionary<string, WavSource?> Open = new(StringComparer.OrdinalIgnoreCase);

    public static WavSource? Get(string path)
    {
        if (Open.TryGetValue(path, out WavSource? source))
            return source;
        source = WavSource.Open(path);
        Open[path] = source;
        return source;
    }

    /// <summary>Only call when the audio thread no longer holds any plan that uses these sources (AudioEngine.Stop does that).</summary>
    public static void Clear()
    {
        if (Open.Count > 0)
            SpatialDebug.Log($"WavCache.Clear: {Open.Count} WAV source(s) closed (stop / idle release). The next plan build opens NEW WavSource objects for the same files; a cache key made of object identity would change now.");
        foreach (WavSource? source in Open.Values)
            source?.Dispose();
        Open.Clear();
    }
}

/// <summary>Turns a timeline into an <see cref="AudioPlan"/>. Must run on the UI thread (it reads the editor's lists).</summary>
internal static class AudioPlanBuilder
{
    private const int MaxNesting = 8;

    /// <param name="only">When set, only this (top level) clip's audio goes into the plan: used to export one clip on its own.</param>
    /// <param name="transitionSounds">False leaves out the generated sound effects of the picture transitions (analysis of the music, e.g. beat detection). One clip on its own (<paramref name="only"/>) never has them.</param>
    public static AudioPlan Build(Timeline root, Clip? only = null, bool transitionSounds = true)
    {
        List<AudioSegment> list = [];
        Gather(root, 0.0, 1.0, 0.0, double.PositiveInfinity, 0, list, only, null, transitionSounds);
        list.Sort((a, b) => a.N0.CompareTo(b.N0));
        MarkSeamlessJoins(list);

        // The GPU renders the 3D speakers in the background (what is not ready is silent meanwhile)
        List<SpatialDesc>? speakers = null;
        foreach (AudioSegment s in list)
        {
            if (s.Spatial != null)
                (speakers ??= []).Add(s.Spatial);
        }
        // No fallback: a clip whose 3D switch is on but that got no speaker description (inside a nested sequence, ...) would be silent. Say so.
        foreach (AudioSegment s in list)
        {
            if (s.Spatial != null || s.Fx == null)
                continue;
            foreach (AudioFxStage stage in s.Fx.Stages)
            {
                if (stage.Mode == AudioFxModes.Spatial && stage.Params.Length > 0 && (stage.Params[0].Track is { Keys.Count: > 0 } || stage.Params[0].Static >= 0.5))
                {
                    SparkyLogger.Log("3D speaker: a clip has 3D on but no speaker could be built for it (only clips directly on the root timeline can be 3D). It is silent.", "Audio");
                    break;
                }
            }
        }
        SpatialAudioService.Submit(speakers ?? []);

        return new AudioPlan([.. list]); // the effects' memory is made when the plan is handed to the engine (SetPlan) or on first use (export)
    }

    /// <summary>
    /// Gathers the audio clips of <paramref name="tl"/>. Root time t maps to this timeline's time u = c + d * t, for t in [tA, tB).
    /// </summary>
    private static void Gather(Timeline tl, double c, double d, double tA, double tB, int depth, List<AudioSegment> output, Clip? only = null, List<AudioFxStage>? outerFx = null, bool sounds = true)
    {
        double fps = Fps(tl);

        // The adjustment layers of this timeline that put audio effects on the sound under them (the sound of lower tracks, while the layer lasts).
        // Exporting one clip on its own leaves them out: that is the clip's sound, not the mix.
        List<AdjustmentFx>? adjustments = only == null ? CollectAdjustments(tl, c, d, fps, tA, tB) : null;
        bool anySolo = tl.Tracks.Any(t => t.IsEnabled && t.IsSolo);

        int trackIndex = -1;
        foreach (Track track in tl.Tracks)
        {
            trackIndex++;
            if (!track.IsEnabled || track.IsMuted || (anySolo && !track.IsSolo))
                continue;

            float trackGain = MathF.Abs(track.AudioGainDb) > 0.001f ? MathF.Pow(10f, Math.Clamp(track.AudioGainDb, -60f, 12f) / 20f) : 1f;
            float trackPan = Math.Clamp(track.AudioPan, -1f, 1f);

            foreach (Clip clip in track.Clips)
            {
                if (!clip.IsEnabled || clip.Duration <= 0)
                    continue;
                if (only != null && depth == 0 && !ReferenceEquals(clip, only))
                    continue;

                double speed = clip.Speed > 0.0 ? clip.Speed : 1.0;

                if (clip.Type == ClipType.Audio && clip.Asset is AudioAsset audio)
                {
                    // A crossfade plays both clips across the cut: the clip before it carries on past its end, the one after it starts before its start
                    // (from the media beyond the clip's edges, like the picture does). The envelopes shape their levels.
                    List<AudioEnvelope>? envelopes = CollectTransitions(track, clip, fps, c, d, tA, tB, out double extendStart, out double extendEnd);

                    if (!Restrict(c, d, (clip.Start - extendStart) / fps, (clip.End + extendEnd) / fps, tA, tB, out double a, out double b))
                        continue;
                    string? wav = WavPathOf(audio);
                    if (wav == null)
                        continue;
                    WavSource? source = WavCache.Get(wav);
                    if (source == null)
                        continue;

                    ClipMap(clip, speed, fps, fps, out double cc, out double cd);

                    // source seconds = cc + cd * u, u = c + d * t  ->  k0 + k1 * t
                    double k0 = cc + cd * c;
                    double k1 = cd * d;

                    long n0 = Math.Max(0, (long)Math.Ceiling(a * AudioEngine.SampleRate));
                    long n1 = (long)Math.Ceiling(b * AudioEngine.SampleRate);
                    if (n1 <= n0)
                        continue;

                    double pos0 = (k0 + k1 * (n0 / (double)AudioEngine.SampleRate)) * source.SampleRate;
                    if (k1 < 0.0)
                        pos0 -= 1.0; // reversed: start on the last sample inside the range, not the first one outside

                    AudioTimeMap? timeMap = null;
                    if (SpeedRamp.TryGetActive(clip, out EffectInstance rampInst))
                    {
                        double[] frameOffsets = SpeedRamp.BuildFrameTable(clip, rampInst, clip.Duration);
                        double[] sampleAtFrame = new double[frameOffsets.Length];
                        double sign = clip.IsReversed ? -1.0 : 1.0;
                        int totalSpan = clip.SourceDuration;
                        for (int k = 0; k < frameOffsets.Length; k++)
                        {
                            double srcFrame = clip.IsReversed
                                ? clip.SourceIn + totalSpan - frameOffsets[k]
                                : clip.SourceIn + frameOffsets[k];
                            sampleAtFrame[k] = (srcFrame / fps) * source.SampleRate - (clip.IsReversed ? 1.0 : 0.0);
                        }
                        double tStart = ((clip.Start / fps) - c) / d;
                        double clipStartSample = tStart * AudioEngine.SampleRate;
                        double samplesPerClipFrame = AudioEngine.SampleRate / (fps * d);
                        double headStep = SpeedRamp.RateAt(clip, rampInst, 0.0) * sign * d * source.SampleRate / AudioEngine.SampleRate;
                        double tailStep = SpeedRamp.RateAt(clip, rampInst, clip.Duration) * sign * d * source.SampleRate / AudioEngine.SampleRate;
                        timeMap = new AudioTimeMap(clipStartSample, samplesPerClipFrame, sampleAtFrame, headStep, tailStep);
                    }

                    // Speed Ramp on an adjustment layer above the clip with "Affect audio" on: the sound is re-timed like the picture (resampled, so the pitch follows the speed).
                    // Nothing on the clip changes; only root-timeline clips without a Speed Ramp of their own take part.
                    if (timeMap == null && depth == 0 && Math.Abs(c) < 1e-9 && Math.Abs(d - 1.0) < 1e-9
                        && SpeedRamp.AudioWarpsAbove(tl, trackIndex, clip.Start, clip.End) is { } warps)
                    {
                        double[] sampleAtFrame = new double[clip.Duration + 1];
                        for (int k = 0; k < sampleAtFrame.Length; k++)
                        {
                            double warped = SpeedRamp.WarpAudioFrame(warps, clip.Start + k);
                            sampleAtFrame[k] = (cc + (cd * (warped / fps))) * source.SampleRate - (cd < 0.0 ? 1.0 : 0.0);
                        }
                        double samplesPerFrame = AudioEngine.SampleRate / fps;
                        double headStep = (sampleAtFrame[1] - sampleAtFrame[0]) / samplesPerFrame;
                        double tailStep = (sampleAtFrame[^1] - sampleAtFrame[^2]) / samplesPerFrame;
                        timeMap = new AudioTimeMap(clip.Start / fps * AudioEngine.SampleRate, samplesPerFrame, sampleAtFrame, headStep, tailStep);
                    }

                    var segment = new AudioSegment
                    {
                        N0 = n0,
                        N1 = n1,
                        Source = source,
                        Pos0 = pos0,
                        Step = k1 * source.SampleRate / AudioEngine.SampleRate,
                        TimeMap = timeMap,
                        Gain = trackGain,
                        Pan = trackPan,
                        TrackIndex = depth == 0 ? trackIndex : -1,
                        Envelopes = envelopes?.ToArray(),
                        Fx = AudioFxChain.Create(AudioFxChain.StagesOf(clip, c, d, fps, depth == 0 ? SpatialPlanner.CanvasAspect(tl) : 0.0), outerFx, AdjustmentsOver(adjustments, trackIndex, n0, n1)),
                    };
                    // A 3D speaker (the Transform's "3D" switch) needs the scene (camera, room) of the timeline the clip sits on: only clips directly on the root timeline are 3D, inside a nested sequence the sound stays 2D
                    if (depth == 0 && segment.Fx != null)
                        segment.Spatial = SpatialPlanner.TryBuild(tl, segment);
                    output.Add(segment);
                }
                // Only an AUDIO clip of a sequence plays its sound: a sequence clip is picture only, whether it is linked to its audio clip or not
                else if (clip.Type == ClipType.Audio && clip.Asset is SequenceAsset sequence && clip.Asset is not ProjectAsset   // (a project is a sequence too, but plays below)
                         && depth < MaxNesting && !ReferenceEquals(sequence.Timeline, tl))
                {
                    if (!Restrict(c, d, clip.Start / fps, clip.End / fps, tA, tB, out double a, out double b))
                        continue;

                    // A sequence clip's source is a range of frames of the nested timeline (same rule as ClipResolver)
                    ClipMap(clip, speed, fps, Fps(sequence.Timeline), out double cc, out double cd);
                    // The effects of the sequence clip itself (its Volume) act on everything inside it, each on the sequence clip's own time
                    List<AudioFxStage>? own = AudioFxChain.StagesOf(clip, c, d, fps);
                    // The adjustment layers above the sequence clip act on everything inside it, after the clip's own effects
                    List<AudioFxStage>? above = AdjustmentsOver(adjustments, trackIndex, (long)Math.Ceiling(a * AudioEngine.SampleRate), (long)Math.Ceiling(b * AudioEngine.SampleRate));
                    List<AudioFxStage>? around = outerFx;
                    if (own != null || above != null)
                    {
                        around = outerFx == null ? [] : [.. outerFx];
                        if (own != null)
                            around.AddRange(own);
                        if (above != null)
                            around.AddRange(above);
                    }
                    Gather(sequence.Timeline, cc + cd * c, cd * d, a, b, depth + 1, output, null, around, sounds);
                }
                // Like a video's sound: the AUDIO clip of a project plays the sound of the project's isolated timeline (the Project clip itself is picture only). The clip's source is
                // measured like a video's (SourceIn and Speed in THIS timeline's frames, see ClipResolver), so the sound stays with the picture; what plays is the project's own mix,
                // clip by clip, at ITS own clock. A project that would play itself (directly or through what is inside it) is silent.
                else if (clip.Type == ClipType.Audio && clip.Asset is ProjectAsset project
                         && depth < MaxNesting && !ReferenceEquals(project.Timeline, tl) && !project.Contains(tl))
                {
                    if (!Restrict(c, d, clip.Start / fps, clip.End / fps, tA, tB, out double a, out double b))
                        continue;

                    ClipMap(clip, speed, fps, fps, out double cc, out double cd);
                    // The Volume of the project's audio clip acts on everything inside it, and so do the adjustment layers above it (same as for a sequence)
                    List<AudioFxStage>? own = AudioFxChain.StagesOf(clip, c, d, fps);
                    List<AudioFxStage>? above = AdjustmentsOver(adjustments, trackIndex, (long)Math.Ceiling(a * AudioEngine.SampleRate), (long)Math.Ceiling(b * AudioEngine.SampleRate));
                    List<AudioFxStage>? around = outerFx;
                    if (own != null || above != null)
                    {
                        around = outerFx == null ? [] : [.. outerFx];
                        if (own != null)
                            around.AddRange(own);
                        if (above != null)
                            around.AddRange(above);
                    }
                    Gather(project.Timeline, cc + cd * c, cd * d, a, b, depth + 1, output, null, around, sounds);
                }
            }
        }

        // The sound effects of this timeline's picture transitions (not when one clip is exported on its own: that is the clip's sound, not the mix)
        if (sounds && only == null)
            GatherTransitionSounds(tl, fps, c, d, tA, tB, output);
    }

    /// <summary>
    /// The sound effects of the PICTURE transitions of <paramref name="tl"/> (see <see cref="TransitionSfx"/>). Each one is a short generated WAV (<see cref="TransitionSfxCache"/>) that goes into the
    /// plan as a plain segment, so the mixer, the scrub grains and the export treat it like any clip; the sound is laid out so its main accent falls on the cut.
    /// An audio transition (a crossfade) is a fade itself and gets none. Root time t maps to this timeline's time u = c + d * t, for t in [tA, tB).
    /// </summary>
    private static void GatherTransitionSounds(Timeline tl, double fps, double c, double d, double tA, double tB, List<AudioSegment> output)
    {
        if (Math.Abs(d) < 1e-12)
            return;

        foreach (Track track in tl.Tracks)
        {
            if (!track.IsEnabled)
                continue;

            foreach (Transition tr in track.Transitions)
            {
                if (tr.Asset is not TransitionAsset asset || tr.TotalDuration <= 0 || TransitionLibrary.AudioFor(asset) != null)
                    continue;
                if (tr.ClipLeft is not { IsEnabled: true } && tr.ClipRight is not { IsEnabled: true })
                    continue;

                long s0 = (long)Math.Round((((tr.Start / fps) - c) / d) * AudioEngine.SampleRate);
                long s1 = (long)Math.Round((((tr.End / fps) - c) / d) * AudioEngine.SampleRate);
                if (s0 > s1)
                    (s0, s1) = (s1, s0);
                float gain = (float)Math.Clamp(tr.Settings?.SoundVolume ?? TransitionSettings.DefaultSoundVolume, 0.0, TransitionSfx.MaxVolume) / 100f;

                if (TransitionSfx.TryParseAssetId(tr.Settings?.Sound, out int soundAssetId))
                {
                    if (AssetCore.Instance.FindById(soundAssetId) is not AudioAsset audioAsset)
                        continue;
                    string? assetWav = WavPathOf(audioAsset);
                    WavSource? assetSource = assetWav == null ? null : WavCache.Get(assetWav);
                    if (assetSource == null || assetSource.FrameCount <= 0)
                        continue;

                    double step = (double)assetSource.SampleRate / AudioEngine.SampleRate;
                    long maxOut = (long)Math.Round(TransitionSfx.MaxAssetDurationSeconds * AudioEngine.SampleRate);
                    long assetOut = Math.Min((long)Math.Ceiling(assetSource.FrameCount / step), maxOut);
                    if (assetOut <= 0)
                        continue;

                    // "Stretch with transition length": the whole file is played over exactly the transition (like a clip's speed change: a longer transition
                    // slows the sound down and lowers its pitch, a shorter one speeds it up), so it starts and ends with the transition
                    if (tr.Settings?.SoundStretch == true && s1 - s0 > 0)
                    {
                        assetOut = s1 - s0;
                        step = Math.Min(assetSource.FrameCount, (long)Math.Ceiling(TransitionSfx.MaxAssetDurationSeconds * assetSource.SampleRate)) / (double)assetOut;
                    }

                    long a0 = Math.Max(s0, 0L);
                    long b0 = s0 + assetOut;
                    if (tA > 0.0)
                        a0 = Math.Max(a0, (long)Math.Ceiling(tA * AudioEngine.SampleRate));
                    if (!double.IsPositiveInfinity(tB))
                        b0 = Math.Min(b0, (long)Math.Ceiling(tB * AudioEngine.SampleRate));
                    if (b0 <= a0)
                        continue;

                    output.Add(new AudioSegment
                    {
                        N0 = a0,
                        N1 = b0,
                        Source = assetSource,
                        Pos0 = (a0 - s0) * step,
                        Step = step,
                        Gain = gain,
                    });
                    continue;
                }

                string? sfx = TransitionSfx.Effective(tr.Settings?.Sound, TransitionLibrary.IdOf(asset), TransitionLibrary.Resolve(asset)?.Category);
                if (sfx == null)
                    continue;

                // The cut: where the next picture takes over. A fade IN (Head) has it at its start, a fade OUT (Tail) at its end.
                int cutFrames = tr.Type switch
                {
                    TransitionType.Between => tr.LeftDuration,
                    TransitionType.Head => 0,
                    _ => tr.TotalDuration,
                };
                double cutFraction = cutFrames / (double)tr.TotalDuration;
                if (d < 0.0)
                    cutFraction = 1.0 - cutFraction;

                // The sound itself is exactly as long as the transition and starts and ends with it (in root samples, whichever way the timeline runs);
                // its reverb then rings on for a tail after the transition's end
                int tail = TransitionSfxSynth.TailFrames(sfx);
                int frames = TransitionSfxSynth.LengthFrames(sfx, (s1 - s0) / (double)AudioEngine.SampleRate);
                double accent = TransitionSfxSynth.AccentFraction(sfx, cutFraction);
                long n0 = s0;

                // Only what lies on the timeline (>= 0) and, inside a sequence, within what its clip plays
                long a = Math.Max(n0, 0L);
                long b = n0 + frames + tail; // the sound plus its tail
                if (tA > 0.0)
                    a = Math.Max(a, (long)Math.Ceiling(tA * AudioEngine.SampleRate));
                if (!double.IsPositiveInfinity(tB))
                    b = Math.Min(b, (long)Math.Ceiling(tB * AudioEngine.SampleRate));
                if (b <= a)
                    continue;

                // The same transition always sounds the same: its id seeds the sound
                uint seed = unchecked((uint)tr.Id * 2654435761u);
                string? path = TransitionSfxCache.PathFor(sfx, frames, accent, seed); // the file is frames + tail long
                WavSource? source = path == null ? null : WavCache.Get(path);
                if (source == null)
                    continue;

                output.Add(new AudioSegment
                {
                    N0 = a,
                    N1 = b,
                    Source = source,
                    Pos0 = a - n0,
                    Step = (double)source.SampleRate / AudioEngine.SampleRate,
                    Gain = gain,
                });
            }
        }
    }

    /// <summary>The audio effects of one adjustment layer, and the track it sits on (it acts on the tracks below that one).</summary>
    private sealed class AdjustmentFx
    {
        public required int TrackIndex;
        public required long N0;
        public required long N1;
        public required List<AudioFxStage> Stages;
    }

    /// <summary>
    /// The enabled adjustment layers of <paramref name="tl"/> that carry audio effects, bottom track first. Each one acts over the root samples where it sits (root time t maps to this
    /// timeline's time u = c + d * t, for t in [tA, tB): inside a nested sequence a layer only reaches the sound of its own sequence, and only as far as the sequence clip plays).
    /// </summary>
    private static List<AdjustmentFx>? CollectAdjustments(Timeline tl, double c, double d, double fps, double tA, double tB)
    {
        List<AdjustmentFx>? result = null;
        for (int t = 0; t < tl.Tracks.Count; t++)
        {
            Track track = tl.Tracks[t];
            if (!track.IsEnabled)
                continue;

            foreach (Clip clip in track.Clips)
            {
                if (clip.Type != ClipType.Adjustment || !clip.IsEnabled || clip.Duration <= 0 || !clip.FxEnabled || clip.Effects == null)
                    continue;
                if (!Restrict(c, d, clip.Start / fps, clip.End / fps, tA, tB, out double a, out double b))
                    continue;

                long n0 = Math.Max(0, (long)Math.Ceiling(a * AudioEngine.SampleRate));
                long n1 = (long)Math.Ceiling(b * AudioEngine.SampleRate);
                if (n1 <= n0)
                    continue;

                List<AudioFxStage>? stages = AudioFxChain.StagesOfAdjustment(clip, c, d, fps, n0, n1);
                if (stages == null || stages.Count == 0)
                    continue;

                result ??= [];
                result.Add(new AdjustmentFx { TrackIndex = t, N0 = n0, N1 = n1, Stages = stages });
            }
        }
        return result;
    }

    /// <summary>The stages of the adjustment layers that lie ABOVE a clip on track <paramref name="trackIndex"/> and overlap its samples [n0, n1): nearest track first (null = none).</summary>
    private static List<AudioFxStage>? AdjustmentsOver(List<AdjustmentFx>? adjustments, int trackIndex, long n0, long n1)
    {
        if (adjustments == null)
            return null;

        List<AudioFxStage>? result = null;
        foreach (AdjustmentFx adj in adjustments) // bottom track first, so the nearest layer above the clip runs first
        {
            if (adj.TrackIndex <= trackIndex || adj.N1 <= n0 || adj.N0 >= n1)
                continue;
            result ??= [];
            result.AddRange(adj.Stages);
        }
        return result;
    }

    /// <summary>
    /// True when a sequence clip has its audio as a clip of its own: an audio clip of the same sequence that shares its link. The audio then plays from that clip (with its own volume, cuts and
    /// effects) and the sequence clip stays silent, so the sound is never doubled.
    /// </summary>
    internal static bool HasAudioTwin(Timeline tl, Clip videoClip, SequenceAsset sequence)
    {
        if (videoClip.LinkId is not int link)
            return false;
        foreach (Track track in tl.Tracks)
        {
            foreach (Clip other in track.Clips)
            {
                if (other.Type == ClipType.Audio && other.LinkId == link && ReferenceEquals(other.Asset, sequence))
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// The audio transitions of the track that touch <paramref name="clip"/>: their envelopes on the clip, and how many frames the clip has to play beyond its start / end
    /// so the other half of a crossfade has something to fade against (only when the clip on the other side is an enabled audio clip).
    /// </summary>
    private static List<AudioEnvelope>? CollectTransitions(Track track, Clip clip, double fps, double c, double d, double tA, double tB, out double extendStart, out double extendEnd)
    {
        extendStart = 0.0;
        extendEnd = 0.0;
        if (track.Transitions.Count == 0)
            return null;

        List<AudioEnvelope>? result = null;
        foreach (Transition tr in track.Transitions)
        {
            if (tr.Asset is not TransitionAsset asset || TransitionLibrary.AudioFor(asset) is not { } definition || tr.TotalDuration <= 0)
                continue;

            bool leaving = ReferenceEquals(tr.ClipLeft, clip);
            bool arriving = ReferenceEquals(tr.ClipRight, clip);
            if (!leaving && !arriving)
                continue;

            Clip? other = leaving ? tr.ClipRight : tr.ClipLeft;
            if (tr.Type == TransitionType.Between && other is { IsEnabled: true, Type: ClipType.Audio })
            {
                if (leaving)
                    extendEnd = Math.Max(extendEnd, tr.RightDuration);
                else
                    extendStart = Math.Max(extendStart, tr.LeftDuration);
            }

            if (!Restrict(c, d, tr.Start / fps, tr.End / fps, tA, tB, out double a, out double b))
                continue;

            TransitionSettings? settings = tr.Settings;
            float[] defaults = definition.DefaultParams;
            float[]? lut = null;
            if (settings?.Curve is { } speed)
            {
                lut = new float[129];
                for (int i = 0; i < lut.Length; i++)
                    lut[i] = (float)speed.Ease(i / (double)(lut.Length - 1));
            }

            result ??= [];
            result.Add(new AudioEnvelope
            {
                N0 = Math.Max(0, (long)Math.Ceiling(a * AudioEngine.SampleRate)),
                N1 = (long)Math.Ceiling(b * AudioEngine.SampleRate),
                C = c,
                D = d,
                Fps = fps,
                StartFrame = tr.Start,
                Total = tr.TotalDuration,
                Leaving = leaving,
                Mode = tr.Type == TransitionType.Between ? definition.AudioMode : AudioTransitionMath.Crossfade, // a fade in / out is a plain fade
                Curve = settings?.P0 ?? defaults[0],
                Hold = settings?.P1 ?? defaults[1],
                Lut = lut,
            });
        }
        return result;
    }

    /// <summary>
    /// Time inside the clip's source as a function of the time in the clip's own timeline: src = cc + cd * u (seconds).
    /// Speed and SourceIn are stored in frames (see ClipResolver.SourceFrameAt), hence the fps conversions.
    /// </summary>
    internal static void ClipMap(Clip clip, double speed, double outerFps, double innerFps, out double cc, out double cd)
    {
        if (!clip.IsReversed)
        {
            cc = (clip.SourceIn - clip.Start * speed) / innerFps;
            cd = speed * outerFps / innerFps;
        }
        else
        {
            cc = (clip.SourceIn + (clip.Start + clip.Duration) * speed) / innerFps;
            cd = -speed * outerFps / innerFps;
        }
    }

    /// <summary>The root times t in [tA, tB) where u = c + d * t falls in [s0, s1).</summary>
    internal static bool Restrict(double c, double d, double s0, double s1, double tA, double tB, out double a, out double b)
    {
        a = b = 0.0;
        if (Math.Abs(d) < 1e-12)
            return false;
        double x0 = (s0 - c) / d;
        double x1 = (s1 - c) / d;
        if (x0 > x1)
            (x0, x1) = (x1, x0);
        a = Math.Max(tA, x0);
        b = Math.Min(tB, x1);
        return b > a;
    }

    /// <summary>Two segments of the same file that continue each other (e.g. after a razor cut) must not get a fade dip at the join.</summary>
    private static void MarkSeamlessJoins(List<AudioSegment> sorted)
    {
        Dictionary<WavSource, AudioSegment> lastOfSource = [];
        foreach (AudioSegment s in sorted)
        {
            if (lastOfSource.TryGetValue(s.Source, out AudioSegment? prev)
                && prev.N1 == s.N0
                && Math.Abs(prev.Step - s.Step) < 1e-9
                && Math.Abs(prev.Pos0 + prev.Step * (prev.N1 - prev.N0) - s.Pos0) < 0.5)
            {
                prev.FadeOut = false;
                s.FadeIn = false;
            }
            lastOfSource[s.Source] = s;
        }
    }

    internal static double Fps(Timeline tl)
    {
        double fps = tl.FrameRate.ToFps();
        return fps > 0.0 && !double.IsNaN(fps) && !double.IsInfinity(fps) ? fps : 30.0;
    }

    /// <summary>
    /// The conformed WAV of an audio asset. The cache generator writes Audio/{hash}_{n}.wav next to Peaks/{hash}_{n}.peak, and
    /// the asset loaders do not all keep the WAV path, so it is also derived from the peak file path.
    /// </summary>
    public static string? WavPathOf(AudioAsset asset)
    {
        string? proxy = asset.ProxyMetadata?.FilePath;
        if (!string.IsNullOrEmpty(proxy) && File.Exists(proxy))
            return proxy;

        string? peaks = asset.PeaksPath;
        if (!string.IsNullOrEmpty(peaks))
        {
            string? peakDir = Path.GetDirectoryName(peaks);
            string? cacheRoot = peakDir == null ? null : Path.GetDirectoryName(peakDir);
            if (cacheRoot != null)
            {
                string derived = Path.Combine(cacheRoot, "Audio", Path.GetFileNameWithoutExtension(peaks) + ".wav");
                if (File.Exists(derived))
                    return derived;
            }
        }

        string? own = asset.Metadata?.FilePath;
        if (!string.IsNullOrEmpty(own) && own.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) && File.Exists(own))
            return own;

        return null;
    }
}
