using SparkyEdit.AssetPanel;
using SparkyEdit.TextEffectsPanel;
using SparkyEdit.TransitionControlsPanel;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace SparkyEdit.TimelinePanel.Core;

/// <summary>
/// Text transitions (the Text tab of the Transitions panel) are ordinary <see cref="Transition"/> objects: a Head transition on the start of a text clip, a Tail transition
/// on its end, or a Between transition on the cut of two touching text clips (the left text plays the preset's departure, the right text its arrival, one after the other), whose <see cref="TransitionAsset.TextPresetId"/> names the preset that plays. They live in <c>Track.Transitions</c> like every other transition, so selecting,
/// resizing, deleting, moving with the clip, undo and saving are the transition engine's own, and nothing about them is stored as keys on the clip.
/// <para>
/// Playing one: while a frame is inside the transition, the preset's motion (built for exactly the transition's length) replaces the Opacity, Transform and Text values the
/// clip would have. Outside the transition nothing changes. Offsets (position, rotation) and factors (opacity, scale) are applied to the clip's own value, so a clip that is
/// moved, scaled or dimmed keeps its look and only the arrival / departure is added to it.
/// </para>
/// </summary>
public static class TextTransitions
{
    private readonly record struct Signature(string PresetId, bool AtEnd, int Duration, int Letters, double Fps);

    private sealed class Motion(Signature signature, Dictionary<(string Effect, string Param), Lane> lanes, LetterSetup? letters)
    {
        public Signature Signature { get; } = signature;
        public Dictionary<(string Effect, string Param), Lane> Lanes { get; } = lanes;
        public LetterSetup? Letters { get; } = letters;
    }

    /// <summary>The keys of one parameter over the length of the transition (frames counted from its start) and the value it settles on, which is what the clip has outside the transition.</summary>
    private sealed record Lane(KeyframeTrack Track, ParamValue Rest);

    // The compiled motion of each transition; it is made again when anything it depends on changes (preset, length, edge, frame rate, number of letters)
    // A Between transition has two motions (the departure of its left clip and the arrival of its right clip), so each edge has a table of its own
    private static readonly ConditionalWeakTable<Transition, Motion> s_motionsStart = new();
    private static readonly ConditionalWeakTable<Transition, Motion> s_motionsEnd = new();

    public static bool IsText(Asset? asset) => asset is TransitionAsset { TextPresetId: not null };

    public static bool IsText(Transition transition) => IsText(transition.Asset);

    public static TextEffectPreset? PresetOf(Transition transition) =>
        transition.Asset is TransitionAsset { TextPresetId: { } id } ? TextEffectLibrary.Find(id) : null;

    /// <summary>The text transition (if any) that sits on the start (<paramref name="atEnd"/> false) or the end of <paramref name="clip"/>.</summary>
    public static Transition? Find(Clip clip, bool atEnd)
    {
        if (clip.Track == null)
            return null;

        List<Transition> transitions = clip.Track.Transitions;
        for (int i = 0; i < transitions.Count; i++)
        {
            Transition tr = transitions[i];
            if (!IsText(tr) || !ReferenceEquals(atEnd ? tr.ClipLeft : tr.ClipRight, clip))
                continue;

            // Its own Head / Tail, or a Between transition on the cut with the neighbouring text (that side must take part)
            if (tr.Type == (atEnd ? TransitionType.Tail : TransitionType.Head) || (tr.Type == TransitionType.Between && (atEnd ? tr.LeftDuration : tr.RightDuration) > 0))
                return tr;
        }
        return null;
    }

    /// <summary>
    /// How long a new text transition of this preset is: the time the preset takes by itself (a typewriter needs longer for a long text), never more than half the clip,
    /// so a transition on each end can never run into the other.
    /// </summary>
    public static int DefaultFrames(TextEffectPreset preset, Clip clip)
    {
        double fps = clip.Track?.Timeline.FrameRate.ToFps() ?? 30.0;
        int letters = CountLetters(clip);

        double natural = 0.0;
        foreach (MotionTrack track in preset.ForEdge(false).Motion)
        {
            foreach (MotionKey key in track.Build(1000.0, letters))
            {
                if (key.Seconds < 500.0) // a key counted from the far end is not part of an arrival
                    natural = Math.Max(natural, key.Seconds);
            }
        }

        int frames = (int)Math.Ceiling(natural * fps);
        return Math.Clamp(frames, 1, Math.Max(1, clip.Duration / 2));
    }

    /// <summary>
    /// How far a text has got (0..1) when it is <paramref name="v"/> (0..1) of the way through ITS part of a transition whose one speed curve covers <paramref name="u0"/> .. <paramref name="u1"/>
    /// (0..1 of the WHOLE transition) on this side of the cut: that stretch of the curve, scaled so it starts at 0 and ends at 1. The same cut as <see cref="SpeedCurve.Split"/> makes when a key is
    /// inserted, but taken straight from <see cref="SpeedCurve.Ease"/> so there is no refitting error. Because every part starts at 0 and ends at 1, a departure always ends fully gone and the arrival
    /// that follows it always starts not yet arrived, whatever the curve looks like: nothing jumps at the cut. A Head / Tail transition has a single part (0..1), which is the curve itself.
    /// </summary>
    private static double SideProgress(SpeedCurve curve, double u0, double u1, double v)
    {
        double atStart = curve.Ease(u0);
        double span = curve.Ease(u1) - atStart;
        if (span < 1e-6)
            return v; // the curve stands still over this part (nothing to scale): run it at constant speed rather than divide by nothing

        return Math.Clamp((curve.Ease(u0 + ((u1 - u0) * v)) - atStart) / span, 0.0, 1.0);
    }

    /// <summary>True when a text transition of <paramref name="clip"/> covers this clip-local frame and plays (a Head / Tail plays in 2D and 3D, a Between transition only when both texts are 2D).</summary>
    public static bool IsPlaying(Clip clip, int localFrame) => FindActive(clip, localFrame, out _, out _) != null;

    /// <summary>The text transition of the clip that covers this clip-local frame (and plays), with the edge it sits on; null when there is none, which is nearly always.</summary>
    private static Transition? FindActive(Clip clip, int localFrame, out bool atEnd, out double at)
    {
        atEnd = false;
        at = 0;
        if (clip.Type != ClipType.Text || clip.Track is not { } track || track.Transitions.Count == 0)
            return null;

        int frame = clip.Start + localFrame;
        List<Transition> transitions = track.Transitions;
        for (int i = 0; i < transitions.Count; i++)
        {
            Transition tr = transitions[i];
            if (!IsText(tr))
                continue;

            // Which edge of the clip this transition plays on: a Tail is its end, a Head its start; a Between transition (on the cut with the neighbouring text) is the END of its left
            // clip (the text leaves) and the START of its right clip (the text arrives)
            bool end;
            if (tr.Type == TransitionType.Tail && ReferenceEquals(tr.ClipLeft, clip))
                end = true;
            else if (tr.Type == TransitionType.Head && ReferenceEquals(tr.ClipRight, clip))
                end = false;
            else if (tr.Type == TransitionType.Between && ReferenceEquals(tr.ClipLeft, clip))
                end = true;
            else if (tr.Type == TransitionType.Between && ReferenceEquals(tr.ClipRight, clip))
                end = false;
            else
                continue;

            int sideLength = end ? tr.LeftDuration : tr.RightDuration; // the part of the transition that lies on this clip
            if (sideLength <= 0 || frame < tr.Start || frame >= tr.End)
                continue;

            // A transition BETWEEN two texts needs both of them flat 2D: a text switched to 3D refuses it (it stays in the project and plays again when the 3D switch is turned off).
            // A Head / Tail transition belongs to the clip alone, so it plays on a 3D text just the same.
            if (tr.Type == TransitionType.Between ? !(TransitionOperations.CanVideoTransition(tr.ClipLeft) && TransitionOperations.CanVideoTransition(tr.ClipRight)) : !TransitionOperations.CanTextTransition(clip))
                continue;

            // The speed curve of the Transition Controls panel (or the one being dragged there) reshapes how the transition runs from its first to its last frame, like for a picture transition.
            // It is one curve for the WHOLE transition: on a Between transition the left text uses its first part, the right text the rest. Each text has to be run through ITS OWN part of the
            // curve, scaled to start at 0 and end at 1 (see SideProgress). Feeding the raw whole-transition progress to both is what used to break it: a picture transition shows both clips for
            // the whole length, so one shared progress is fine there, but a text clip only exists on its own side of the cut. With an ease-out the progress is already 88 % at the cut, so
            // the left text had finished (and was invisible) long before the cut and the right text began 76 % arrived: invisible -> visible between two frames.
            int total = tr.TotalDuration;
            int sideStart = end ? 0 : tr.LeftDuration; // where this clip's part begins, counted from the start of the transition

            // NOT rounded to a whole frame: where the curve is steep (an ease-out starts fast) or flat, several frames in a row would land on the same frame and the text would stand still
            double inSide = frame - tr.Start - sideStart; // this clip's own frame inside its part: 0 .. sideLength - 1
            double position = inSide;
            if (sideLength > 1 && total > 0 && SettingsOf(tr)?.Curve is { } curve)
            {
                double v = Math.Clamp(inSide / (sideLength - 1), 0.0, 1.0); // 0 on the first frame of the part, 1 on its last, so both ends are reached exactly
                position = SideProgress(curve, sideStart / (double)total, (sideStart + sideLength) / (double)total, v) * (sideLength - 1);
            }
            at = Math.Clamp(position, 0.0, sideLength - 1);

            atEnd = end;
            return tr;
        }

        return null;
    }

    /// <summary>
    /// What <paramref name="baseValue"/> (the value the clip's own effects give for this parameter at <paramref name="localFrame"/>) becomes while a text transition of the clip is playing.
    /// The value is returned untouched when the clip has no text transition at this frame, which is nearly always: this is called for every parameter of every text clip on every frame.
    /// </summary>
    public static ParamValue Overlay(Clip clip, EffectRef fx, string key, int localFrame, ParamValue baseValue)
    {
        if (fx.Instance != 0 || FindActive(clip, localFrame, out bool atEnd, out double at) is not { } tr || MotionOf(tr, clip, atEnd) is not { } motion)
            return baseValue;

        if (motion.Lanes.TryGetValue((fx.DefId, key), out Lane? lane))
            return Combine(fx.DefId, key, baseValue, lane.Track.Evaluate(at), lane.Rest);

        if (fx.DefId == TextEffectIds.Text && motion.Letters is { } letters)
        {
            switch (key)
            {
                case "letterMode":
                    return new ParamValue((int)letters.Mode);
                case "letterOrder":
                    return new ParamValue((int)letters.Order);
                case "letterOverlap":
                    return new ParamValue(letters.Overlap * 100.0);
            }
        }
        return baseValue;
    }

    /// <summary>A number that changes whenever a text transition of the clip (which one, which edge, how long) does: part of what decides the picture of a frame.</summary>
    public static int SignatureOf(Clip clip)
    {
        if (clip.Type != ClipType.Text || clip.Track is not { } track || track.Transitions.Count == 0)
            return 0;

        var hash = new HashCode();
        bool any = false;
        List<Transition> transitions = track.Transitions;
        for (int i = 0; i < transitions.Count; i++)
        {
            Transition tr = transitions[i];
            if (!IsText(tr) || !(ReferenceEquals(tr.ClipLeft, clip) || ReferenceEquals(tr.ClipRight, clip)))
                continue;

            any = true;
            hash.Add(tr.Id);
            hash.Add(tr.Type);
            hash.Add(tr.LeftDuration);
            hash.Add(tr.RightDuration);
            hash.Add(((TransitionAsset)tr.Asset).TextPresetId, StringComparer.Ordinal);
            hash.Add(SettingsOf(tr));
        }

        if (!any)
            return 0;

        hash.Add(CountLetters(clip));
        return hash.ToHashCode();
    }

    private static TransitionSettings? SettingsOf(Transition tr) => TransitionLivePreview.TryGet(tr.Id, out TransitionSettings? live) ? live : tr.Settings;

    private static Motion? MotionOf(Transition tr, Clip clip, bool atEnd)
    {
        TextEffectPreset? preset = PresetOf(tr);
        if (preset == null || clip.Track == null)
            return null;

        double fps = clip.Track.Timeline.FrameRate.ToFps();
        int duration = atEnd ? tr.LeftDuration : tr.RightDuration; // the part of the transition on this clip (all of it for a Head / Tail)
        if (duration <= 0)
            return null;

        ConditionalWeakTable<Transition, Motion> cache = atEnd ? s_motionsEnd : s_motionsStart;
        var signature = new Signature(preset.Id, atEnd, duration, CountLetters(clip), fps);
        if (cache.TryGetValue(tr, out Motion? known) && known.Signature == signature)
            return known;

        // Built for exactly the length of the transition: the arrival (or, mirrored, the departure) fills it from its first frame to its last
        TextEffectPreset played = preset.ForEdge(atEnd);
        double seconds = duration / fps;
        var lanes = new Dictionary<(string, string), Lane>();
        foreach (MotionTrack track in played.Motion)
        {
            ParamDef? def = EffectRegistry.FindParam(track.EffectId, track.Param);
            if (def == null || !def.AppliesToClip(clip) || EffectRegistry.Find(track.EffectId) is not { } effectDef || !effectDef.AppliesToClip(clip))
                continue;

            List<Keyframe> keys = EffectOperations.ToKeyframes(StretchToFill(track.Build(seconds, signature.Letters), seconds, atEnd), fps, duration, def);
            if (keys.Count == 0)
                continue;

            var keyed = new KeyframeTrack(keys);
            lanes[(track.EffectId, track.Param)] = new Lane(keyed, atEnd ? keyed.Evaluate(-1) : keyed.Evaluate(int.MaxValue));
        }

        var made = new Motion(signature, lanes, played.Letters);
        cache.AddOrUpdate(tr, made);
        return made;
    }

    /// <summary>
    /// A preset's motion has a natural length of its own (a typewriter takes 0.07 s per letter, a fade 0.5 s), which is usually SHORTER than the transition the user drew.
    /// The transition's speed curve is defined over the whole transition (first to last frame), so the motion is stretched to start on the first frame and end on the last one:
    /// otherwise it would be finished long before the end and a straight (linear) curve would not mean "constant speed" at all.
    /// An arrival is stretched from the transition's start, a departure (mirrored) from its end, so the other edge stays where it is.
    /// </summary>
    private static IReadOnlyList<MotionKey> StretchToFill(IReadOnlyList<MotionKey> keys, double seconds, bool atEnd)
    {
        if (keys.Count == 0 || seconds <= 0.0)
            return keys;

        double near = seconds; // the earliest key of a departure
        double far = 0.0;      // the latest key of an arrival
        foreach (MotionKey key in keys)
        {
            near = Math.Min(near, key.Seconds);
            far = Math.Max(far, key.Seconds);
        }

        double factor;
        if (atEnd)
        {
            double span = seconds - near; // how long the departure takes before the last frame
            factor = span > 1e-9 ? seconds / span : 1.0;
        }
        else
        {
            factor = far > 1e-9 ? seconds / far : 1.0;
        }

        if (Math.Abs(factor - 1.0) < 1e-6)
            return keys;

        var stretched = new List<MotionKey>(keys.Count);
        foreach (MotionKey key in keys)
        {
            double t = atEnd ? seconds - ((seconds - key.Seconds) * factor) : key.Seconds * factor;
            stretched.Add(key with { Seconds = Math.Clamp(t, 0.0, seconds) });
        }
        return stretched;
    }

    /// <summary>Opacity and scale are factors of the clip's own value, position and rotation offsets from it, everything else (letter reveal ...) simply takes the value of the motion.</summary>
    private static ParamValue Combine(string effect, string param, ParamValue own, ParamValue value, ParamValue rest)
    {
        switch (effect, param)
        {
            case ("opacity", "opacity"):
            case ("transform", "scale"):
                return new ParamValue(Factor(own.X, value.X, rest.X), Factor(own.Y, value.Y, rest.Y), Factor(own.Z, value.Z, rest.Z), own.W);
            case ("transform", "position"):
            case ("transform", "rotation"):
                return new ParamValue(own.X + (value.X - rest.X), own.Y + (value.Y - rest.Y), own.Z + (value.Z - rest.Z), own.W);
            default:
                return value;
        }
    }

    private static double Factor(double own, double value, double rest) => Math.Abs(rest) < 1e-9 ? value : own * value / rest;

    /// <summary>How many letters (places in reading order, spaces included, line breaks not) the text of a clip has: what a letter reveal measures its length by.</summary>
    private static int CountLetters(Clip clip)
    {
        if (clip.Asset is not TextAsset asset || asset.Text == null)
            return 0;

        int count = 0;
        foreach (char c in asset.Text)
        {
            if (c != '\n' && c != '\r')
                count++;
        }
        return count;
    }
}
