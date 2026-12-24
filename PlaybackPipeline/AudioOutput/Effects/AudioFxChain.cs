namespace SparkyEdit.PlaybackPipeline.AudioOutput;

using SparkyEdit.EffectsPanel;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>Where one parameter of an audio effect gets its value: a plain number, or (when keyframing is on and there are keys) a track read at clip-local time.</summary>
internal readonly struct AudioFxParam
{
    public readonly double Static;
    public readonly KeyframeTrack? Track;

    /// <summary>Which component of the track's value is read (a vector parameter such as Position gives one audio parameter per component) and what it is multiplied by (a unit change).</summary>
    public readonly int Component;
    public readonly double Scale;

    /// <param name="value">The plain value, already in the audio parameter's unit (component picked, scale applied).</param>
    public AudioFxParam(double value, KeyframeTrack? track, int component = 0, double scale = 1.0)
    {
        Static = value;
        Track = track;
        Component = component;
        Scale = scale;
    }

    /// <summary>The value at this clip-local frame.</summary>
    public double At(double frame) => Track is { Keys.Count: > 0 } track ? track.Evaluate(frame)[Component] * Scale : Static;
}

/// <summary>
/// One audio effect on one clip, frozen for the mixer. Built on the UI thread from an immutable snapshot of the clip's effects, read-only for the audio thread.
/// The effect lasts the WHOLE clip (a transition, see <see cref="AudioEnvelope"/>, only acts where it sits). A stage knows its own clip's time mapping, because the audio of a nested sequence
/// runs through the effects of the clips inside it AND through those of the sequence clip around it (its Volume), each on its own time.
/// </summary>
internal sealed class AudioFxStage
{
    public const int MaxParams = 16;

    public required string Mode { get; init; }
    public required AudioFxParam[] Params { get; init; }

    /// <summary>The effect's master strength (percent, 100 = all of it): the share of the effect in the sound, the rest is the dry sound. Null = always 100 (Volume has none).</summary>
    public AudioFxParam? Master { get; init; }

    // Root timeline sample n -> time on the timeline the clip sits on: u = C + D * (n / 48000) seconds; the clip-local frame is u * Fps - ClipStart
    public required double C { get; init; }
    public required double D { get; init; }
    public required double Fps { get; init; }
    public required int ClipStart { get; init; }

    /// <summary>
    /// Only for the effects of an ADJUSTMENT layer: the root samples [RangeStart, RangeEnd) the layer covers. The stage does nothing outside them and fades in / out over
    /// <see cref="RangeRamp"/> samples at the edges, so the effect does not click on or off. A clip's own effects last the whole clip and have no range.
    /// </summary>
    public long RangeStart { get; init; } = long.MinValue;
    public long RangeEnd { get; init; } = long.MaxValue;

    /// <summary>Samples over which an adjustment layer's effect fades in and out at the edges of the layer (10 ms).</summary>
    public const int RangeRamp = 480;

    public bool Ranged => RangeStart != long.MinValue || RangeEnd != long.MaxValue;

    /// <summary>True when any sample of [from, to) is inside the range (always true for a stage without one).</summary>
    public bool Touches(long from, long to) => to > RangeStart && from < RangeEnd;

    /// <summary>True when every sample of [from, to) is past the fade-in and before the fade-out, so the stage acts at full share there.</summary>
    public bool FullyInside(long from, long to) => !Ranged || (from >= RangeStart + RangeRamp && to <= RangeEnd - RangeRamp);

    /// <summary>How much of the stage is heard at root sample <paramref name="n"/> because of the range alone: 0 outside it, 1 inside, a short ramp at each edge.</summary>
    public float RangeShareAt(long n)
    {
        if (n < RangeStart || n >= RangeEnd)
            return 0f;
        long fromStart = n - RangeStart;
        long fromEnd = RangeEnd - 1 - n;
        long edge = Math.Min(fromStart, fromEnd);
        return edge >= RangeRamp ? 1f : (edge + 1) / (float)(RangeRamp + 1);
    }

    private float[]? _plain; // all values when nothing is animated (worked out once)

    public bool Animated { get; private set; }

    /// <summary>Writes the parameters at root sample <paramref name="n"/> into <paramref name="dest"/>.</summary>
    public void Fill(float[] dest, long n)
    {
        if (!Animated)
        {
            Array.Copy(_plain!, dest, _plain!.Length);
            return;
        }

        double u = C + (D * (n / (double)AudioEngine.SampleRate));
        double frame = (u * Fps) - ClipStart;
        for (int i = 0; i < Params.Length; i++)
        {
            AudioFxParam src = Params[i];
            dest[i] = (float)src.At(frame);
        }
    }

    /// <summary>The share of the effect (0..1) at root sample <paramref name="n"/>.</summary>
    public float MasterAt(long n)
    {
        if (Master is not { } m)
            return 1f;
        double percent = m.Static;
        if (m.Track is { Keys.Count: > 0 } track)
        {
            double u = C + (D * (n / (double)AudioEngine.SampleRate));
            percent = track.Evaluate((u * Fps) - ClipStart).X;
        }
        return (float)Math.Clamp(percent / 100.0, 0.0, 1.0);
    }

    public void Freeze()
    {
        Animated = false;
        foreach (AudioFxParam p in Params)
            Animated |= p.Track is { Keys.Count: > 0 };

        _plain = new float[MaxParams];
        for (int i = 0; i < Params.Length; i++)
            _plain[i] = (float)Params[i].Static;
    }
}

/// <summary>What the effects of one segment remember while it plays or is exported (filter memory, delay lines, reverb tanks ...) and the buffers they work in.</summary>
internal sealed class AudioFxState
{
    public readonly AudioFxProcessor?[] Procs;
    public readonly float[] L = new float[AudioMixer.Chunk];
    public readonly float[] R = new float[AudioMixer.Chunk];
    public readonly float[] P = new float[AudioFxStage.MaxParams];
    public readonly float[] DryL = new float[AudioMixer.Chunk];
    public readonly float[] DryR = new float[AudioMixer.Chunk];
    public readonly int Tail;

    /// <summary>Per stage: true while it is running inside the range of its adjustment layer (it starts from clean memory when it gets there). Unused for stages without a range.</summary>
    public readonly bool[] Active;

    /// <summary>The output sample this state expects to be asked for next. Anything else is a jump (seek, scrub, a new plan): the memory is cleared and the effects are warmed up first.</summary>
    public long Next = long.MinValue;

    public AudioFxState(AudioFxProcessor?[] procs, int tail)
    {
        Procs = procs;
        Tail = tail;
        Active = new bool[procs.Length];
    }

    public void Reset()
    {
        foreach (AudioFxProcessor? p in Procs)
            p?.Reset();
        Array.Clear(Active);
    }
}

/// <summary>
/// The audio effects of one segment, in running order: the clip's own (sorted by <see cref="AudioFxModes.OrderOf"/>), then those of the adjustment layers above it (nearest track first,
/// each acting only where its layer sits), then those of the sequence clips around it.
/// </summary>
internal sealed class AudioFxChain
{
    private const int ScrubTailCap = 4800;

    public AudioFxStage[] Stages { get; }

    private AudioFxChain(AudioFxStage[] stages) => Stages = stages;

    public static AudioFxChain? Create(List<AudioFxStage>? own, List<AudioFxStage>? outer, List<AudioFxStage>? adjustments = null)
    {
        if ((own == null || own.Count == 0) && (outer == null || outer.Count == 0) && (adjustments == null || adjustments.Count == 0))
            return null;

        var all = new List<AudioFxStage>();
        if (own != null)
            all.AddRange(own.OrderBy(static s => AudioFxModes.OrderOf(s.Mode))); // OrderBy is stable
        if (adjustments != null)
            all.AddRange(adjustments); // already in running order (see StagesOfAdjustment)
        if (outer != null)
            all.AddRange(outer);
        return new AudioFxChain([.. all]);
    }

    /// <summary>True when the other chain runs the same effects in the same order, so a state made for one can serve the other (a parameter was edited, nothing else).</summary>
    public bool SameShapeAs(AudioFxChain other)
    {
        if (other.Stages.Length != Stages.Length)
            return false;
        for (int i = 0; i < Stages.Length; i++)
        {
            if (!string.Equals(Stages[i].Mode, other.Stages[i].Mode, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    /// <summary>The memory for this chain. While scrubbing the heavy effects (echo, reverb) are left out: their memory is large and a grain is too short to hear them.</summary>
    public AudioFxState CreateState(bool scrub)
    {
        var procs = new AudioFxProcessor?[Stages.Length];
        int tail = 0;
        for (int i = 0; i < Stages.Length; i++)
        {
            string mode = Stages[i].Mode;
            if (scrub && AudioFxModes.IsHeavy(mode))
                continue; // not even made: its memory is the expensive part
            AudioFxProcessor? proc = AudioFxFactory.Create(mode);
            procs[i] = proc;
            if (proc != null)
                tail = Math.Max(tail, proc.TailSamples);
        }
        return new AudioFxState(procs, scrub ? Math.Min(tail, ScrubTailCap) : tail);
    }

    /// <summary>
    /// UI thread. The audio effects of <paramref name="clip"/>: the Volume and the effects of the Effects panel that are switched on (the clip's master effect switch turns the panel ones off;
    /// Volume is a fixed effect and stays). Root time t maps to the clip's timeline as u = c + d * t seconds. Null when there is nothing to run.
    /// </summary>
    /// <param name="canvasAspect">Width / height of the canvas of the timeline the clip sits on, when that is the ROOT timeline: only there can an audio clip be a 3D speaker (the Transform's "3D" switch), because only there is the scene it stands in.
    /// 0 = no scene (a clip inside a nested sequence): the clip stays plain 2D sound.</param>
    public static List<AudioFxStage>? StagesOf(Clip clip, double c, double d, double fps, double canvasAspect = 0.0) => StagesOfCore(clip, c, d, fps, long.MinValue, long.MaxValue, canvasAspect);

    /// <summary>
    /// UI thread. The audio effects an ADJUSTMENT layer puts on the sound under it: the effects of the Effects panel (Audio side) that are switched on, sorted into the mixer's running order,
    /// each limited to the root samples [rangeStart, rangeEnd) the layer covers. An adjustment layer has no Volume (it is not a sound). Null when there is nothing to run.
    /// </summary>
    public static List<AudioFxStage>? StagesOfAdjustment(Clip adjustment, double c, double d, double fps, long rangeStart, long rangeEnd)
    {
        if (adjustment.Type != ClipType.Adjustment)
            return null;
        List<AudioFxStage>? stages = StagesOfCore(adjustment, c, d, fps, rangeStart, rangeEnd, 0.0);
        if (stages == null || stages.Count < 2)
            return stages;
        stages.Sort(static (a, b) => AudioFxModes.OrderOf(a.Mode).CompareTo(AudioFxModes.OrderOf(b.Mode))); // List.Sort is not stable: ties are impossible here (one instance of an effect per clip)
        return stages;
    }

    private static List<AudioFxStage>? StagesOfCore(Clip clip, double c, double d, double fps, long rangeStart, long rangeEnd, double canvasAspect)
    {
        ClipEffects? effects = ClipTemplates.EffectiveEffects(clip);
        if (effects == null)
            return null;

        List<AudioFxStage>? result = null;
        foreach (EffectInstance inst in effects.Items)
        {
            if (!inst.Enabled)
                continue;

            string? mode = null;
            EffectDef? def = null;
            if (clip.Type == ClipType.Audio && string.Equals(inst.Ref.DefId, "volume", StringComparison.Ordinal))
            {
                mode = AudioFxModes.Volume;
                def = EffectRegistry.Volume;
            }
            else if (clip.FxEnabled && EffectLibrary.Find(inst.Ref.DefId) is { IsAudio: true } audio && clip.Type is ClipType.Audio or ClipType.Adjustment)
            {
                mode = audio.AudioMode;
                def = audio.Def;
            }
            if (mode == null || def == null || !AudioFxModes.IsKnown(mode))
                continue;
            if (mode == AudioFxModes.Spatial)
                continue; // the speaker acoustics only hold settings: the speaker stage is made below, from the Transform's 3D switch (see SpeakerStageOf)

            // The master strength is not one of the processor's parameters: it is the dry / wet share of the whole stage
            var own = new List<ParamDef>(def.Params.Count);
            ParamDef? masterDef = null;
            foreach (ParamDef candidate in def.Params)
            {
                if (string.Equals(candidate.Key, ShaderEffectDefinition.StrengthKey, StringComparison.Ordinal))
                    masterDef = candidate;
                else
                    own.Add(candidate);
            }

            int count = Math.Min(own.Count, AudioFxStage.MaxParams);
            var parameters = new AudioFxParam[count];
            bool anyKeys = false;
            for (int i = 0; i < count; i++)
                parameters[i] = ParamOf(inst, own[i], ref anyKeys);

            AudioFxParam? master = masterDef != null ? ParamOf(inst, masterDef, ref anyKeys) : null;

            // Volume at its default (0 dB) and not animated does nothing: leave it out
            if (mode == AudioFxModes.Volume && !anyKeys && Math.Abs(parameters[0].Static) < 1e-6)
                continue;

            var stage = new AudioFxStage { Mode = mode, Params = parameters, Master = master, C = c, D = d, Fps = fps, ClipStart = clip.Start, RangeStart = rangeStart, RangeEnd = rangeEnd };
            stage.Freeze();
            result ??= [];
            result.Add(stage);
        }

        // A 3D speaker: the Transform's "3D" switch on an audio clip (never inside an adjustment layer's range)
        if (clip.Type == ClipType.Audio && canvasAspect > 0.0 && rangeStart == long.MinValue && rangeEnd == long.MaxValue
            && SpeakerStageOf(clip, effects, c, d, fps, canvasAspect) is { } speaker)
        {
            result ??= [];
            result.Add(speaker);
        }
        return result;
    }

    // Defaults of the speaker acoustics (spatial.speffect) for a clip that does not carry that effect
    private static readonly (string Key, double Default)[] AcousticsKeys =
    [
        ("directivity", 40), ("gain", 0), ("raytrace", 1), ("absorption", 100), ("quality", 1), ("sync", 1),
    ];

    /// <summary>
    /// UI thread. The "spatial" stage of an audio clip whose Transform has the 3D switch on (or animated): the clip is a speaker standing in the 3D room.
    /// Its layout (what <see cref="SpatialFx"/> and <see cref="SpatialPlanner"/> read): [0] 3D, [1..3] x y z in METRES, [4] yaw, [5] pitch, [6..11] the acoustics
    /// (directional, gain, reflections, absorption, quality, sync), which come from the "Speaker Acoustics" effect when the clip carries it and are its defaults otherwise.
    /// Position is the Transform's (X / Y in percent of the canvas, Y down, Z in units: where a visible object with the same Position would stand), turned into
    /// metres the way the room is (one metre = <see cref="ScenePolicy.ModelUnitWorld"/> world units). Rotation Y is the yaw and X the pitch, with the signs a layer turns by. Rotation Z (roll) turns the speaker about the way it faces, which the sound pattern (a cone round the front) does not depend on, so it only turns the icon.
    /// </summary>
    private static AudioFxStage? SpeakerStageOf(Clip clip, ClipEffects effects, double c, double d, double fps, double canvasAspect)
    {
        EffectInstance? transform = null, acoustics = null;
        EffectDef? acousticsDef = null;
        foreach (EffectInstance inst in effects.Items)
        {
            if (!inst.Enabled)
                continue;
            if (string.Equals(inst.Ref.DefId, EffectRegistry.Transform.Id, StringComparison.Ordinal))
            {
                transform = inst;
            }
            else if (clip.FxEnabled && EffectLibrary.Find(inst.Ref.DefId) is { IsAudio: true } lib && lib.AudioMode == AudioFxModes.Spatial)
            {
                acoustics = inst;
                acousticsDef = lib.Def;
            }
        }
        if (transform == null)
            return null; // no Transform instance: every value is at its default, and 3D defaults to off

        bool anyKeys = false;
        AudioFxParam on = ParamOf(transform, EffectRegistry.Transform.FindParam(RenderMode.ParamKey)!, ref anyKeys);
        if (on.Track is not { Keys.Count: > 0 } && on.Static < 0.5)
            return null; // plain 2D sound

        double perMetre = ScenePolicy.ModelUnitWorld;
        double percent = ScenePolicy.PositionPercentOfCanvas / 100.0;
        double kx = percent * ScenePolicy.CanvasWorldHeight * canvasAspect / perMetre;
        double ky = percent * ScenePolicy.CanvasWorldHeight * (ScenePolicy.PositionYPointsDown ? -1.0 : 1.0) / perMetre;
        double kz = ScenePolicy.PositionZWorldPerUnit / perMetre;

        ParamDef position = EffectRegistry.Transform.FindParam("position")!;
        ParamDef rotation = EffectRegistry.Transform.FindParam("rotation")!;

        var parameters = new AudioFxParam[12];
        parameters[0] = on;
        parameters[1] = ParamOf(transform, position, ref anyKeys, 0, kx);
        parameters[2] = ParamOf(transform, position, ref anyKeys, 1, ky);
        parameters[3] = ParamOf(transform, position, ref anyKeys, 2, kz);
        parameters[4] = ParamOf(transform, rotation, ref anyKeys, 1, 1.0);   // yaw: Rotation Y turns the front toward +X
        parameters[5] = ParamOf(transform, rotation, ref anyKeys, 0, -1.0);  // pitch: a positive Rotation X tips the front DOWN (the sound's pitch is up-positive)

        AudioFxParam? master = null;
        for (int i = 0; i < AcousticsKeys.Length; i++)
        {
            ParamDef? pd = acousticsDef?.FindParam(AcousticsKeys[i].Key);
            parameters[6 + i] = acoustics != null && pd != null ? ParamOf(acoustics, pd, ref anyKeys) : new AudioFxParam(AcousticsKeys[i].Default, null);
        }
        if (acoustics != null && acousticsDef?.FindParam(ShaderEffectDefinition.StrengthKey) is { } masterDef)
            master = ParamOf(acoustics, masterDef, ref anyKeys);

        var stage = new AudioFxStage { Mode = AudioFxModes.Spatial, Params = parameters, Master = master, C = c, D = d, Fps = fps, ClipStart = clip.Start };
        stage.Freeze();
        return stage;
    }

    /// <param name="component">For a vector parameter: which component this audio parameter is.</param>
    /// <param name="scale">Multiplies the value (a unit change); applied to the keys as well.</param>
    private static AudioFxParam ParamOf(EffectInstance inst, ParamDef pd, ref bool anyKeys, int component = 0, double scale = 1.0)
    {
        ParamEntry? entry = null;
        foreach (ParamEntry e in inst.Entries)
        {
            if (string.Equals(e.Key, pd.Key, StringComparison.Ordinal))
            {
                entry = e;
                break;
            }
        }

        double value = (entry != null ? entry.Static[component] : pd.Default[component]) * scale;
        KeyframeTrack? track = entry is { Track: not null, KeysOn: true } ? entry.Track : null;
        anyKeys |= track is { Keys.Count: > 0 };
        return new AudioFxParam(value, track, component, scale);
    }
}
