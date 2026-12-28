namespace SparkyEdit.PlaybackPipeline.SceneComposition;

using SparkyEdit.AssetPanel;
using SparkyEdit.PlaybackPipeline.FrameScheduling;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.TimelinePanel.Features;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using TlClip = global::SparkyEdit.TimelinePanel.Core.Clip;

/// <summary>One parameter component a Link can read or write: which effect, which parameter, which of its components (X = 0 ... W = 3), how the UI names it, and its address code.</summary>
public readonly record struct LinkParam(EffectRef Fx, ParamDef Def, int Component, string Label, int Code);

/// <summary>
/// The LINK effect (<c>Effects/Utility/link.speffect</c>, <c>"kind": "link"</c>): one parameter component of the clip it sits on (the TARGET) is driven, live, by another parameter component of this or any
/// clip of the timeline, or by a smooth wobble (the SOURCE), through a small response: delay, smoothing, curve, invert and an output range.
/// <para>
/// How it plugs in: every picture reads its values through <see cref="SceneBuilder.Param"/>; that calls <see cref="Apply"/> right after the clip's own value (keys included) is read, so the viewer, the export and the scripts
/// that plan frames all see the linked value. The target's own keys stay untouched underneath: remove the Link and they are back. Clips without a Link pay one boolean test (<see cref="ClipEffects.HasLinks"/>).
/// The Effect Controls' number boxes ask for the linked value too (<see cref="LinkedComponents"/>) and make those components read-only.
/// </para>
/// <para>
/// File format: a Link stores only numbers (like the Tracking effect stores a track id), so no project DTO changed. A parameter is addressed by a <see cref="CodeOf"/> code:
/// a 28 bit FNV-1a hash of "effect id[#instance]/parameter key" shifted left by two, plus the component in the low two bits. The names it hashes are file format already, so the codes are stable across runs and machines.
/// A parameter that no longer exists simply makes the link do nothing (the Effect Controls row says so).
/// </para>
/// <para>
/// Threading: called on the thread that plans a frame (the UI thread, see PlaybackEngine). It reads other clips of the same timeline but never writes anything. Cycles are refused when a link is made
/// (<see cref="WouldLoop"/>); <see cref="MaxDepth"/> is the safety net at evaluation time (a loop that got in anyway, e.g. from an edited project file, just stops following).
/// </para>
/// </summary>
public static class LinkResolver
{
    // The parameter keys of the effect (part of the file format: never rename).
    public const string TargetKey = "target";
    public const int MaxTargets = 8;
    public static readonly string[] TargetKeys = ["target", "target2", "target3", "target4", "target5", "target6", "target7", "target8"];
    public static readonly string[] TargetScaleKeys = ["targetscale", "targetscale2", "targetscale3", "targetscale4", "targetscale5", "targetscale6", "targetscale7", "targetscale8"];
    public const string SourceKindKey = "sourcekind";
    public const string SourceClipKey = "sourceclip";
    public const string SourceKey = "source";
    public const string DelayKey = "delay";
    public const string SmoothKey = "smooth";
    public const string CurveKey = "curve";
    public const string InMinKey = "inmin";
    public const string InMaxKey = "inmax";
    public const string OutMinKey = "outmin";
    public const string OutMaxKey = "outmax";
    public const string InvertKey = "invert";
    public const string WobbleSpeedKey = "wobblespeed";

    // Phase 3 (all optional: a project saved before them has none, and the defaults do nothing)
    public const string ThresholdKey = "threshold";
    public const string AttackKey = "attack";
    public const string ReleaseKey = "release";
    public const string StepsKey = "steps";
    public const string MotionKey = "motion";
    public const string SeedKey = "noiseseed";
    public const string MarkerDecayKey = "markerdecay";

    /// <summary>The five points of the response curve (the output at an input of 0, 25, 50, 75 and 100 %). A straight line (0, .25, .5, .75, 1) changes nothing.</summary>
    public static readonly string[] ResponseKeys = ["rc0", "rc1", "rc2", "rc3", "rc4"];

    /// <summary>Values of the "sourcekind" parameter (part of the file format: only add at the end).</summary>
    public const int SourceParameter = 0;
    public const int SourceWobble = 1;
    public const int SourceAudio = 2;
    public const int SourceNoise = 3;
    public const int SourceMarker = 4;

    /// <summary>Audio-reactive modes stored in "source" when sourcekind == SourceAudio.</summary>
    public const int AudioPeak = 1;
    public const int AudioBeatPulse = 2;
    public const int AudioEnergy = 3;
    public const int AudioGate = 4;
    public const int AudioBass = 5;
    public const int AudioMid = 6;
    public const int AudioHigh = 7;

    /// <summary>True for the audio modes that read a frequency band (they need the sound itself, not only its peaks).</summary>
    public static bool IsBand(int audioMode) => audioMode is AudioBass or AudioMid or AudioHigh;

    private static readonly ConcurrentDictionary<string, WaveformPyramid?> s_audioPeaks = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How many links may read each other in a row while a value is worked out.</summary>
    public const int MaxDepth = 8;

    private const int SmoothSamples = 8;
    private const double MinSpanForRange = 1e-9;

    [ThreadStatic]
    private static int _depth;

    // ------------------------------------------------------------------------------------------------------ addresses

    /// <summary>The 28 bit hash of "effect id[#instance]/key": which parameter, whatever its component. Never 0.</summary>
    public static int BaseOf(EffectRef fx, string key)
    {
        unchecked
        {
            uint h = 2166136261u;
            h = Mix(h, fx.DefId);
            if (fx.Instance > 0)
            {
                h = Mix(h, "#");
                h = Mix(h, fx.Instance.ToString(CultureInfo.InvariantCulture));
            }
            h = Mix(h, "/");
            h = Mix(h, key);
            int b = (int)(h & 0x0FFFFFFFu);
            return b == 0 ? 1 : b;
        }
    }

    private static uint Mix(uint h, string text)
    {
        unchecked
        {
            for (int i = 0; i < text.Length; i++)
            {
                h ^= text[i];
                h *= 16777619u;
            }
            return h;
        }
    }

    /// <summary>The address of one component of one parameter: <see cref="BaseOf"/> in the high 28 bits, the component (0..3) in the low two. At most 2^30 - 1, so it is exact as a stored number.</summary>
    public static int CodeOf(EffectRef fx, string key, int component) => (BaseOf(fx, key) << 2) | (component & 3);

    // ------------------------------------------------------------------------------------------------------ what can be linked

    /// <summary>
    /// Every number a Link can read or write on this clip: the built-in effects the clip has (Transform, Opacity ...) and the effects of the Effects panel it carries, one entry per component of every
    /// number / vector parameter (a colour, a switch and a choice are not numbers to follow). The Link effect itself is left out.
    /// </summary>
    public static IEnumerable<LinkParam> ParamsOf(TlClip clip)
    {
        foreach (EffectDef def in EffectRegistry.For(clip.Type))
        {
            if (def.IsApplied || !def.AppliesToClip(clip))
                continue; // an applied effect is only on the clip when it is in its list (below)
            foreach (LinkParam p in ParamsOf(clip, def, def.Ref))
                yield return p;
        }

        if (clip.Effects == null)
            yield break;
        for (int i = 0; i < clip.Effects.Items.Count; i++)
        {
            EffectInstance inst = clip.Effects.Items[i];
            if (string.Equals(inst.Ref.DefId, ClipEffects.LinkDefId, StringComparison.Ordinal))
                continue;
            EffectDef? def = EffectRegistry.Find(inst.Ref.DefId);
            if (def == null || !def.IsApplied)
                continue;
            foreach (LinkParam p in ParamsOf(clip, def, inst.Ref))
                yield return p;
        }
    }

    private static IEnumerable<LinkParam> ParamsOf(TlClip clip, EffectDef def, EffectRef fx)
    {
        foreach (ParamDef p in def.Params)
        {
            if (p.PanelHidden || !p.Animatable || !p.IsInterpolable || p.Kind == ParamKind.Color || !p.AppliesToClip(clip))
                continue;
            int count = ComponentsInfo.CountOf(p.Kind);
            for (int c = 0; c < count; c++)
                yield return new LinkParam(fx, p, c, LabelOf(def, p, c, count), CodeOf(fx, p.Key, c));
        }
    }

    private static string LabelOf(EffectDef def, ParamDef p, int component, int count) =>
        def.Name + " › " + p.Label + (count > 1 ? " " + "XYZW"[component] : string.Empty);

    /// <summary>The parameter component with this address on this clip, or false when the clip does not have it (the effect was removed, the clip changed type ...).</summary>
    public static bool TryFind(TlClip clip, int code, out LinkParam found)
    {
        if (code != 0)
        {
            foreach (LinkParam p in ParamsOf(clip))
            {
                if (p.Code == code)
                {
                    found = p;
                    return true;
                }
            }
        }
        found = default;
        return false;
    }

    /// <summary>The clip a Link reads from: 0 (or its own id) = the clip the Link sits on; otherwise the clip with that id in the same timeline, or null when it is gone.</summary>
    public static TlClip? ResolveSource(TlClip clip, int clipId)
    {
        if (clipId <= 0 || clipId == clip.Id)
            return clip;
        Timeline? timeline = clip.Track?.Timeline;
        return timeline == null ? null : SparkyEdit.Tracking.TrackLinks.FindSource(timeline, clipId);
    }

    /// <summary>The range a source parameter is read over (0 = its low end, 1 = its high end): the Link's own Source min / max when they are set, otherwise the parameter's slider range.</summary>
    public static (double Lo, double Hi) RangeOf(ParamDef def, double inMin = 0.0, double inMax = 0.0)
    {
        if (inMin != 0.0 || inMax != 0.0)
            return (inMin, inMax);
        if (def.SoftMax > def.SoftMin)
            return (def.SoftMin, def.SoftMax);
        if (!double.IsInfinity(def.Min) && !double.IsInfinity(def.Max) && def.Max > def.Min && def.Max - def.Min < 1e5)
            return (def.Min, def.Max);
        return (-100.0, 100.0);
    }

    // ------------------------------------------------------------------------------------------------------ what the scene builder calls

    /// <summary>
    /// <paramref name="value"/> (what the clip says, keys included) with the component a Link drives replaced by the Link's value. Unchanged for a clip without a Link, for a parameter no Link targets,
    /// and for a Link whose source is gone. The first Link (in the clip's effect list) that targets a component wins.
    /// </summary>
    public static ParamValue Apply(TlClip clip, EffectRef fx, string key, int localFrame, ParamValue value, EffectScrubSession? scrub)
    {
        ClipEffects? effects = clip.Effects;
        if (effects == null || !effects.HasLinks || !clip.FxEnabled || _depth >= MaxDepth)
            return value;
        if (string.Equals(fx.DefId, ClipEffects.LinkDefId, StringComparison.Ordinal))
            return value; // a Link's own settings are never driven

        int paramBase = BaseOf(fx, key);
        int handled = 0; // components that a Link has already taken
        ParamDef? def = null;
        for (int i = 0; i < effects.Items.Count; i++)
        {
            EffectInstance inst = effects.Items[i];
            if (!inst.Enabled || !string.Equals(inst.Ref.DefId, ClipEffects.LinkDefId, StringComparison.Ordinal))
                continue;

            bool evaluated = false;
            bool ok = false;
            double shaped = 0.0;
            double outMin = 0.0;
            double outMax = 0.0;

            for (int s = 0; s < TargetKeys.Length; s++)
            {
                int target = TargetAt(effects, inst.Ref, s, localFrame);
                if (target == 0 || (target >> 2) != paramBase)
                    continue;
                int component = target & 3;
                if ((handled & (1 << component)) != 0)
                    continue;

                def ??= EffectRegistry.FindParam(fx.DefId, key);
                if (def == null || def.Kind is ParamKind.Bool or ParamKind.Choice or ParamKind.Color || component >= ComponentsInfo.CountOf(def.Kind))
                    continue;
                if (!evaluated)
                {
                    evaluated = true;
                    ok = Evaluate(clip, inst, localFrame, scrub, out _, out shaped);
                    if (ok)
                    {
                        outMin = SceneBuilder.ParamCore(clip, inst.Ref, OutMinKey, localFrame, scrub).X;
                        outMax = SceneBuilder.ParamCore(clip, inst.Ref, OutMaxKey, localFrame, scrub).X;
                    }
                }
                if (!ok)
                    break;

                double scale = Math.Clamp(SceneBuilder.ParamCore(clip, inst.Ref, TargetScaleKeys[s], localFrame, scrub).X, 1.0, 200.0) / 100.0;
                double result = outMin + ((outMax - outMin) * shaped * scale);
                value = value.WithComponent(component, Math.Clamp(result, def.Min, def.Max));
                handled |= 1 << component;
            }
        }
        return value;
    }

    public static int TargetAt(ClipEffects? effects, EffectRef link, int slot, int localFrame = 0) =>
        (int)Math.Round(ClipEffects.Get(effects, link, TargetKeys[slot], localFrame).X);

    public static double TargetScaleAt(ClipEffects? effects, EffectRef link, int slot, int localFrame = 0) =>
        Math.Clamp(ClipEffects.Get(effects, link, TargetScaleKeys[slot], localFrame).X, 1.0, 200.0);

    public static bool TargetsCode(ClipEffects effects, EffectRef link, int code, int localFrame = 0)
    {
        if (code == 0)
            return false;
        for (int s = 0; s < TargetKeys.Length; s++)
        {
            if (TargetAt(effects, link, s, localFrame) == code)
                return true;
        }
        return false;
    }

    /// <summary>
    /// The Link's response at a frame: <paramref name="rawNorm"/> = the source over its range (0..1, after Delay and Smooth), <paramref name="shaped"/> = after Curve and Invert (0..1, what the output range is applied to).
    /// False when there is nothing to follow (the source clip or parameter is gone, or its range is empty).
    /// </summary>
    public static bool Evaluate(TlClip clip, EffectInstance link, int localFrame, EffectScrubSession? scrub, out double rawNorm, out double shaped)
    {
        rawNorm = 0.0;
        shaped = 0.0;
        Timeline? timeline = clip.Track?.Timeline;
        double fps = timeline != null ? Math.Max(1.0, timeline.FrameRate.ToFps()) : 30.0;

        double P(string key) => SceneBuilder.ParamCore(clip, link.Ref, key, localFrame, scrub).X;
        int kind = (int)Math.Round(P(SourceKindKey));
        double delay = Math.Max(0.0, P(DelayKey));
        double smooth = Math.Max(0.0, P(SmoothKey));
        double attack = Math.Max(0.0, P(AttackKey));
        double release = Math.Max(0.0, P(ReleaseKey));

        // signal: a local frame (may be fractional or before the clip) -> the source over its range, 0..1 (a parameter may leave that range; it is clamped after the response below)
        Func<double, double> signal;
        if (kind == SourceWobble)
        {
            double speed = P(WobbleSpeedKey);
            signal = frame => Wobble(frame / fps * speed);
        }
        else if (kind == SourceNoise)
        {
            double speed = P(WobbleSpeedKey);
            int seed = (int)Math.Round(P(SeedKey));
            signal = frame => Noise(frame / fps * speed, seed);
        }
        else if (kind == SourceMarker)
        {
            if (timeline == null)
                return false;
            double decay = Math.Max(0.02, P(MarkerDecayKey));
            signal = frame => MarkerPulse(timeline, clip.Start + frame, fps, decay);
        }
        else if (kind == SourceAudio)
        {
            int srcClipId = (int)Math.Round(P(SourceClipKey));
            int audioMode = (int)Math.Round(P(SourceKey));
            double inMin = P(InMinKey);
            double inMax = P(InMaxKey);
            signal = frame => EvaluateAudio(clip, srcClipId, audioMode, clip.Start + frame, fps, inMin, inMax);
        }
        else
        {
            TlClip? source = ResolveSource(clip, (int)Math.Round(P(SourceClipKey)));
            if (source == null || !TryFind(source, (int)Math.Round(P(SourceKey)), out LinkParam from))
                return false;
            double inMin = P(InMinKey);
            double inMax = P(InMaxKey);
            (double lo, double hi) = RangeOf(from.Def, inMin, inMax);
            double span = hi - lo;
            if (Math.Abs(span) < MinSpanForRange)
                return false;

            // the same moment on the timeline, in the source clip's own time (a clip that has not started / has ended holds its first / last value)
            double ValueAt(int frame)
            {
                int sourceFrame = Math.Clamp(clip.Start + frame - source.Start, 0, Math.Max(0, source.Duration - 1));
                _depth++;
                try
                {
                    return SceneBuilder.Param(source, from.Fx, from.Def.Key, sourceFrame, scrub)[from.Component];
                }
                finally
                {
                    _depth--;
                }
            }

            if (P(MotionKey) != 0.0)
            {
                // how fast the source moves: units per second over one frame, read over Source min / max (units per second; left out: the parameter's whole range per second)
                (double mLo, double mHi) = inMin != 0.0 || inMax != 0.0 ? (inMin, inMax) : (0.0, Math.Abs(RangeOf(from.Def).Hi - RangeOf(from.Def).Lo));
                double mSpan = mHi - mLo;
                if (Math.Abs(mSpan) < MinSpanForRange)
                    return false;
                signal = frame =>
                {
                    int f = (int)Math.Round(frame);
                    return ((Math.Abs(ValueAt(f) - ValueAt(f - 1)) * fps) - mLo) / mSpan;
                };
            }
            else
            {
                signal = frame => (ValueAt((int)Math.Round(frame)) - lo) / span;
            }
        }

        double raw;
        if (attack > 0.001 || release > 0.001)
            raw = Follow(attack, release, fps, localFrame - (delay * fps), signal); // Smooth is not used with Attack / Release: they are the smoothing
        else
            raw = Smoothed(delay, smooth, fps, localFrame, signal);

        rawNorm = Math.Clamp(raw, 0.0, 1.0);
        Span<double> rc = stackalloc double[ResponseKeys.Length];
        for (int i = 0; i < rc.Length; i++)
            rc[i] = P(ResponseKeys[i]);
        shaped = Shape(rawNorm, P(ThresholdKey), (int)Math.Round(P(StepsKey)), rc, Math.Max(0.05, P(CurveKey)), P(InvertKey) != 0.0);
        return true;
    }

    /// <summary>
    /// The shaping stage, after the source and its smoothing: Threshold (everything below it is 0, the rest is stretched back to 0..1), Quantize (<paramref name="steps"/> levels, 0 / 1 = off),
    /// the five point response curve, Curve (a power) and Invert. Input and output are 0..1. Pure, so previews and exports match.
    /// </summary>
    public static double Shape(double v, double threshold, int steps, ReadOnlySpan<double> response, double curve, bool invert)
    {
        v = Math.Clamp(v, 0.0, 1.0);
        double th = Math.Clamp(threshold, 0.0, 0.99);
        if (th > 0.0)
            v = Math.Clamp((v - th) / (1.0 - th), 0.0, 1.0);
        if (steps >= 2)
            v = Math.Round(v * (steps - 1)) / (steps - 1);
        v = ResponseCurve(response, v);
        v = Math.Pow(v, curve);
        return invert ? 1.0 - v : v;
    }

    /// <summary>The response curve: a smooth line (Catmull-Rom) through five points at 0, 25, 50, 75 and 100 % of the input, kept inside 0..1. Fewer than five values = a straight line.</summary>
    public static double ResponseCurve(ReadOnlySpan<double> p, double x)
    {
        x = Math.Clamp(x, 0.0, 1.0);
        if (p.Length < 5)
            return x;
        double pos = x * 4.0;
        int i = Math.Min(3, (int)Math.Floor(pos));
        double t = pos - i;
        double p0 = i == 0 ? (2.0 * p[0]) - p[1] : p[i - 1];
        double p1 = p[i];
        double p2 = p[i + 1];
        double p3 = i == 3 ? (2.0 * p[4]) - p[3] : p[i + 2];
        double t2 = t * t, t3 = t2 * t;
        double y = 0.5 * ((2.0 * p1) + ((p2 - p0) * t) + (((2.0 * p0) - (5.0 * p1) + (4.0 * p2) - p3) * t2) + (((3.0 * p1) - p0 - (3.0 * p2) + p3) * t3));
        return Math.Clamp(y, 0.0, 1.0);
    }

    private const int MaxFollowSteps = 96;
    private const double MaxFollowSeconds = 2.0;

    /// <summary>
    /// A level that rises with time constant <paramref name="attack"/> and falls with <paramref name="release"/> (seconds; 0 = at once). It is a pure function of the frame: the follower is run over the
    /// last few seconds (five time constants, at most two) from the value the source had then, one step per frame at most. So scrubbing, playing and exporting give the same number, and no state is kept.
    /// </summary>
    public static double Follow(double attack, double release, double fps, double frame, Func<double, double> sample)
    {
        double window = Math.Clamp(5.0 * Math.Max(attack, release), 1.0 / fps, MaxFollowSeconds);
        int steps = Math.Clamp((int)Math.Ceiling(window * fps), 1, MaxFollowSteps);
        double dt = window / steps;
        double y = Math.Clamp(sample(frame - (window * fps)), 0.0, 1.0);
        for (int k = 1; k <= steps; k++)
        {
            double x = Math.Clamp(sample(frame - ((window - (k * dt)) * fps)), 0.0, 1.0);
            double tau = x > y ? attack : release;
            double a = tau <= 1e-4 ? 1.0 : 1.0 - Math.Exp(-dt / tau);
            y += (x - y) * a;
        }
        return y;
    }

    /// <summary>Seeded smooth noise, 0..1, a pure function of time: one lattice cell per unit of <paramref name="t"/>, smoothly blended (quintic).</summary>
    public static double Noise(double t, int seed)
    {
        double f = Math.Floor(t);
        double u = t - f;
        u = u * u * u * ((u * ((u * 6.0) - 15.0)) + 10.0);
        int i = (int)f;
        double a = LatticeValue(i, seed);
        double b = LatticeValue(i + 1, seed);
        return a + ((b - a) * u);
    }

    private static double LatticeValue(int i, int seed)
    {
        unchecked
        {
            uint h = ((uint)i * 374761393u) + ((uint)seed * 668265263u) + 144665u;
            h = (h ^ (h >> 13)) * 1274126177u;
            h ^= h >> 16;
            return h / 4294967295.0;
        }
    }

    /// <summary>1 at a timeline marker, falling in a straight line to 0 over <paramref name="decaySeconds"/> after it (the latest marker at or before <paramref name="timelineFrame"/> counts; 0 before the first).</summary>
    public static double MarkerPulse(Timeline timeline, double timelineFrame, double fps, double decaySeconds)
    {
        int best = int.MinValue;
        List<Marker> markers = timeline.Markers;
        for (int i = 0; i < markers.Count; i++)
        {
            int s = markers[i].Start;
            if (s <= timelineFrame + 1e-6 && s > best)
                best = s;
        }
        if (best == int.MinValue)
            return 0.0;
        return Math.Max(0.0, 1.0 - (((timelineFrame - best) / fps) / decaySeconds));
    }

    /// <summary>The components of a parameter that a working Link drives at this frame (what the Effect Controls shows as linked).</summary>
    public static Components LinkedComponents(TlClip clip, EffectRef fx, string key, int localFrame, EffectScrubSession? scrub)
    {
        ClipEffects? effects = clip.Effects;
        if (effects == null || !effects.HasLinks || !clip.FxEnabled || string.Equals(fx.DefId, ClipEffects.LinkDefId, StringComparison.Ordinal))
            return Components.None;
        int paramBase = BaseOf(fx, key);
        Components linked = Components.None;
        for (int i = 0; i < effects.Items.Count; i++)
        {
            EffectInstance inst = effects.Items[i];
            if (!inst.Enabled || !string.Equals(inst.Ref.DefId, ClipEffects.LinkDefId, StringComparison.Ordinal))
                continue;
            bool evaluated = false;
            bool ok = false;
            for (int s = 0; s < TargetKeys.Length; s++)
            {
                int target = TargetAt(effects, inst.Ref, s, localFrame);
                if (target == 0 || (target >> 2) != paramBase)
                    continue;
                if (!evaluated)
                {
                    evaluated = true;
                    ok = Evaluate(clip, inst, localFrame, scrub, out _, out _);
                }
                if (ok)
                    linked |= ComponentsInfo.FromIndex(target & 3);
            }
        }
        return linked;
    }

    /// <summary>
    /// The lowest and highest value the Link's source really takes while the clip lasts (Source min / max left out): what "Auto range" writes into them.
    /// False for the wobble, for a source that is gone and for one that never changes.
    /// </summary>
    public static bool TryMeasureRange(TlClip clip, EffectInstance link, out double lo, out double hi)
    {
        lo = double.MaxValue;
        hi = double.MinValue;
        double fps = clip.Track?.Timeline is { } timeline ? Math.Max(1.0, timeline.FrameRate.ToFps()) : 30.0;
        int P(string key) => (int)Math.Round(SceneBuilder.ParamCore(clip, link.Ref, key, 0, null).X);
        int kind = P(SourceKindKey);
        int sourceClipId = P(SourceClipKey);
        int sourceCode = P(SourceKey);
        TlClip? source = null;
        LinkParam from = default;
        if (kind == SourceParameter)
        {
            source = ResolveSource(clip, sourceClipId);
            if (source == null || !TryFind(source, sourceCode, out from))
                return false;
        }
        else if (kind != SourceAudio)
        {
            return false;
        }

        bool motion = source != null && SceneBuilder.ParamCore(clip, link.Ref, MotionKey, 0, null).X != 0.0;
        double previous = 0.0;
        for (int frame = 0; frame < clip.Duration; frame++)
        {
            double v;
            if (source == null)
            {
                v = EvaluateAudio(clip, sourceClipId, sourceCode, clip.Start + frame, fps);
            }
            else
            {
                int sourceFrame = Math.Clamp(clip.Start + frame - source.Start, 0, Math.Max(0, source.Duration - 1));
                v = SceneBuilder.Param(source, from.Fx, from.Def.Key, sourceFrame, null)[from.Component];
                if (motion)
                {
                    // units per second, the same as the Link reads it
                    double now = v;
                    v = frame == 0 ? 0.0 : Math.Abs(now - previous) * fps;
                    previous = now;
                }
            }
            lo = Math.Min(lo, v);
            hi = Math.Max(hi, v);
        }
        return hi - lo > 1e-4;
    }

    /// <summary>The Link with this reference on this clip, or null.</summary>
    public static EffectInstance? FindLink(TlClip clip, EffectRef linkRef)
    {
        if (clip.Effects == null)
            return null;
        for (int i = 0; i < clip.Effects.Items.Count; i++)
        {
            EffectInstance inst = clip.Effects.Items[i];
            if (inst.Ref == linkRef)
                return inst;
        }
        return null;
    }

    /// <summary>The average of <paramref name="sample"/> over the last <paramref name="smooth"/> seconds, <paramref name="delay"/> seconds behind the frame (no smoothing: one sample). Eight fixed samples: previews and exports match.</summary>
    private static double Smoothed(double delay, double smooth, double fps, int localFrame, Func<double, double> sample)
    {
        if (smooth <= 0.001)
            return sample(localFrame - (delay * fps));
        double sum = 0.0;
        for (int k = 0; k < SmoothSamples; k++)
            sum += sample(localFrame - ((delay + (smooth * k / (SmoothSamples - 1))) * fps));
        return sum / SmoothSamples;
    }

    /// <summary>The wobble source: two sines that never repeat quickly, 0..1, a pure function of time (so a render always matches the preview).</summary>
    public static double Wobble(double seconds) => 0.5 + (0.25 * Math.Sin(seconds * 2.1)) + (0.25 * Math.Sin((seconds * 3.7) + 1.3));

    /// <summary>Counts reads that found no peaks yet on this thread, so a caller that caches results knows not to keep them.</summary>
    [ThreadStatic]
    internal static int MissingPeaks;

    /// <summary>The cached peaks of an audio file. Only a successful load is remembered: peaks that are still being made are looked for again.</summary>
    private static WaveformPyramid? PeaksOf(string path)
    {
        if (s_audioPeaks.TryGetValue(path, out WaveformPyramid? known))
            return known;
        WaveformPyramid? loaded = File.Exists(path) ? WaveformPyramid.Load(path) : null;
        if (loaded != null)
            s_audioPeaks[path] = loaded;
        else
            MissingPeaks++;
        return loaded;
    }

    /// <summary>Resolves the audio clip for an audio-reactive Link (explicit <paramref name="sourceClipId"/>, or the first enabled audio clip overlapping <paramref name="timelineFrame"/>).</summary>
    public static TlClip? ResolveAudioClip(TlClip owner, int sourceClipId, int timelineFrame)
    {
        if (sourceClipId > 0)
            return ResolveSource(owner, sourceClipId);
        Timeline? tl = owner.Track?.Timeline;
        if (tl == null)
            return null;
        TlClip? fallback = null;
        for (int t = 0; t < tl.Tracks.Count; t++)
        {
            Track track = tl.Tracks[t];
            if (!track.IsEnabled)
                continue;
            for (int c = 0; c < track.Clips.Count; c++)
            {
                TlClip clip = track.Clips[c];
                if (clip.Type != ClipType.Audio || !clip.IsEnabled || clip.Asset is not AudioAsset)
                    continue;
                fallback ??= clip;
                if (timelineFrame >= clip.Start && timelineFrame < clip.Start + clip.Duration)
                    return clip;
            }
        }
        return fallback;
    }

    /// <summary>Evaluates an audio-reactive envelope (0..1) deterministically from the audio clip's cached <see cref="WaveformPyramid"/>.</summary>
    public static double EvaluateAudio(TlClip owner, int sourceClipId, int audioMode, double timelineFrame, double fps, double inMin = 0.0, double inMax = 0.0)
    {
        int frameInt = (int)Math.Round(timelineFrame);
        TlClip? audioClip = ResolveAudioClip(owner, sourceClipId, frameInt);
        if (IsBand(audioMode))
            return EvaluateBand(audioClip, audioMode, frameInt, fps, inMin, inMax);
        if (audioClip?.Asset is not AudioAsset audio || string.IsNullOrEmpty(audio.PeaksPath))
            return 0.0;
        if (frameInt < audioClip.Start || frameInt >= audioClip.Start + audioClip.Duration)
            return 0.0;

        WaveformPyramid? pyramid = PeaksOf(audio.PeaksPath);
        if (pyramid == null)
            return 0.0;

        double srcSec = ClipResolver.SourceSecondsAt(audioClip, frameInt, fps, TimeSpan.FromSeconds(pyramid.DurationSeconds));
        Span<Vector2> shortWin = stackalloc Vector2[1];
        Span<Vector2> longWin = stackalloc Vector2[1];
        pyramid.FillColumns(shortWin, Math.Max(0.0, srcSec - 0.015), 0.030, 0);
        double peak = Math.Clamp(Math.Max(shortWin[0].X, shortWin[0].Y), 0.0, 1.0);

        double val;
        if (audioMode == AudioPeak)
        {
            val = peak;
        }
        else
        {
            pyramid.FillColumns(longWin, Math.Max(0.0, srcSec - 0.18), 0.36, 0);
            double avg = Math.Clamp(Math.Max(longWin[0].X, longWin[0].Y), 0.0, 1.0);
            if (audioMode == AudioEnergy)
            {
                val = Math.Clamp(avg * 1.4, 0.0, 1.0);
            }
            else
            {
                double pulse = Math.Clamp((peak - avg * 0.72) * 3.2, 0.0, 1.0);
                val = audioMode == AudioGate ? (pulse > 0.35 ? 1.0 : 0.0) : pulse;
            }
        }

        if (inMin != 0.0 || inMax != 0.0)
        {
            double span = inMax - inMin;
            if (Math.Abs(span) > MinSpanForRange)
                val = Math.Clamp((val - inMin) / span, 0.0, 1.0);
        }
        return val;
    }

    /// <summary>
    /// Bass / Mid / High: the loudness of one frequency band (0..1, each band measured against its own loud passages in the file, see <see cref="AudioBands"/>) at a frame. 0 when the sound is
    /// not on the timeline there. Reads the sound itself (the cache WAV), which is analysed once per file and kept.
    /// </summary>
    private static double EvaluateBand(TlClip? audioClip, int audioMode, int frameInt, double fps, double inMin, double inMax)
    {
        if (audioClip?.Asset is not AudioAsset audio || frameInt < audioClip.Start || frameInt >= audioClip.Start + audioClip.Duration)
            return 0.0;
        string? wav = PlaybackPipeline.AudioOutput.AudioPlanBuilder.WavPathOf(audio);
        AudioBands.Envelope? env = wav == null ? null : AudioBands.Get(wav);
        if (env == null)
        {
            MissingPeaks++;
            return 0.0;
        }

        double srcSec = ClipResolver.SourceSecondsAt(audioClip, frameInt, fps, TimeSpan.FromSeconds(env.DurationSeconds));
        double val = env.Sample(audioMode - AudioBass, srcSec);
        if (inMin != 0.0 || inMax != 0.0)
        {
            double span = inMax - inMin;
            if (Math.Abs(span) > MinSpanForRange)
                val = Math.Clamp((val - inMin) / span, 0.0, 1.0);
        }
        return val;
    }

    /// <summary>Fills <paramref name="count"/> normalized audio envelope samples around <paramref name="timelineFrame"/> into <paramref name="dst"/> starting at <paramref name="offset"/> (for Audio Spectrum).</summary>
    public static void SampleAudioSpectrum(TlClip owner, int timelineFrame, double fps, float[] dst, int offset, int count)
    {
        TlClip? audioClip = ResolveAudioClip(owner, 0, timelineFrame);
        if (audioClip?.Asset is AudioAsset audio && !string.IsNullOrEmpty(audio.PeaksPath) && timelineFrame >= audioClip.Start && timelineFrame < audioClip.Start + audioClip.Duration)
        {
            WaveformPyramid? pyramid = PeaksOf(audio.PeaksPath);
            if (pyramid != null)
            {
                double srcSec = ClipResolver.SourceSecondsAt(audioClip, timelineFrame, fps, TimeSpan.FromSeconds(pyramid.DurationSeconds));
                Span<Vector2> cols = stackalloc Vector2[count];
                double winSec = 0.24;
                pyramid.FillColumns(cols, Math.Max(0.0, srcSec - winSec * 0.5), winSec, 0);
                for (int i = 0; i < count; i++)
                    dst[offset + i] = (float)Math.Clamp(Math.Max(cols[i].X, cols[i].Y), 0.0, 1.0);
                return;
            }
        }
        double t = timelineFrame / Math.Max(1.0, fps);
        for (int i = 0; i < count; i++)
            dst[offset + i] = (float)(0.2 + 0.15 * Math.Sin(t * 4.5 + i * 0.9));
    }

    // ------------------------------------------------------------------------------------------------------ cycles and caching

    /// <summary>
    /// True when making <paramref name="targetClip"/>'s parameter <paramref name="targetCode"/> follow <paramref name="sourceClip"/>'s <paramref name="sourceCode"/> would close a loop: the source (or something
    /// it follows, however far) is the target itself. The Link effect refuses such a choice when it is made.
    /// </summary>
    public static bool WouldLoop(TlClip targetClip, int targetCode, TlClip sourceClip, int sourceCode)
    {
        TlClip current = sourceClip;
        int code = sourceCode;
        for (int step = 0; step < 32; step++)
        {
            if (ReferenceEquals(current, targetClip) && code == targetCode)
                return true;
            if (!TryFindDriver(current, code, out TlClip? next, out int nextCode))
                return false;
            current = next!;
            code = nextCode;
        }
        return true; // a chain this long is a loop for every practical purpose
    }

    /// <summary>The parameter component a Link on this clip makes <paramref name="code"/> follow (the first Link that targets it), when that source is a parameter.</summary>
    private static bool TryFindDriver(TlClip clip, int code, out TlClip? sourceClip, out int sourceCode)
    {
        sourceClip = null;
        sourceCode = 0;
        ClipEffects? effects = clip.Effects;
        if (effects == null || !effects.HasLinks)
            return false;
        for (int i = 0; i < effects.Items.Count; i++)
        {
            EffectInstance inst = effects.Items[i];
            if (!inst.Enabled || !string.Equals(inst.Ref.DefId, ClipEffects.LinkDefId, StringComparison.Ordinal) || !TargetsCode(effects, inst.Ref, code, 0))
                continue;
            if ((int)Math.Round(ClipEffects.Get(effects, inst.Ref, SourceKindKey, 0).X) != SourceParameter)
                return false;
            TlClip? source = ResolveSource(clip, (int)Math.Round(ClipEffects.Get(effects, inst.Ref, SourceClipKey, 0).X));
            int from = (int)Math.Round(ClipEffects.Get(effects, inst.Ref, SourceKey, 0).X);
            if (source == null || from == 0)
                return false;
            sourceClip = source;
            sourceCode = from;
            return true;
        }
        return false;
    }

    /// <summary>
    /// A number that changes when anything a Link on this clip reads from ANOTHER clip changes (that clip's effects, its place on the timeline, and what it reads in turn). 0 for a clip without a Link.
    /// The frame cache of the playback engine adds it to the clip's own content hash, so editing the source clip redraws the frame of the clip that follows it.
    /// </summary>
    public static int SignatureOf(TlClip clip) => SignatureOf(clip, 0);

    private static int SignatureOf(TlClip clip, int depth)
    {
        ClipEffects? effects = clip.Effects;
        if (effects == null || !effects.HasLinks || depth >= MaxDepth)
            return 0;
        var hash = new HashCode();
        for (int i = 0; i < effects.Items.Count; i++)
        {
            EffectInstance inst = effects.Items[i];
            if (!inst.Enabled || !string.Equals(inst.Ref.DefId, ClipEffects.LinkDefId, StringComparison.Ordinal))
                continue;
            int sk = (int)Math.Round(ClipEffects.Get(effects, inst.Ref, SourceKindKey, 0).X);
            if (sk == SourceMarker)
            {
                // editing, moving or adding a marker changes what the Link reads
                if (clip.Track?.Timeline is { } markerTimeline)
                {
                    hash.Add(markerTimeline.Markers.Count);
                    foreach (Marker m in markerTimeline.Markers)
                        hash.Add(m.Start);
                }
                continue;
            }
            if (sk != SourceParameter && sk != SourceAudio)
                continue;
            int sourceId = (int)Math.Round(ClipEffects.Get(effects, inst.Ref, SourceClipKey, 0).X);
            if (sk == SourceAudio && sourceId <= 0)
            {
                // "Auto" audio picks a different clip from frame to frame: any audio clip of the timeline may be the one that is read
                Timeline? timeline = clip.Track?.Timeline;
                if (timeline == null)
                    continue;
                foreach (Track track in timeline.Tracks)
                {
                    foreach (TlClip audio in track.Clips)
                    {
                        if (audio.Type != ClipType.Audio)
                            continue;
                        hash.Add(track.IsEnabled);
                        AddPlacement(ref hash, audio);
                    }
                }
                continue;
            }
            TlClip? source = ResolveSource(clip, sourceId);
            if (source == null || ReferenceEquals(source, clip))
                continue; // the clip's own parameters are in its own content hash already
            AddPlacement(ref hash, source);
            hash.Add(source.Effects?.ContentHash ?? 0);
            hash.Add(SignatureOf(source, depth + 1));
        }
        return hash.ToHashCode();
    }

    /// <summary>Where a followed clip sits and which part of its media it plays: all of it changes what a Link reads.</summary>
    private static void AddPlacement(ref HashCode hash, TlClip clip)
    {
        hash.Add(clip.Id);
        hash.Add(clip.Start);
        hash.Add(clip.Duration);
        hash.Add(clip.SourceIn);
        hash.Add(clip.Speed);
        hash.Add(clip.IsReversed);
        hash.Add(clip.IsEnabled);
        hash.Add(clip.Effects?.ContentHash ?? 0);
    }
}
