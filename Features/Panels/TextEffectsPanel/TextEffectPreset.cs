namespace SparkyEdit.TextEffectsPanel;

using SparkyEdit.AssetPanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// The static look a preset gives a text clip: the parameters of the clip's Text effect it sets. A null field is left as the user has it
/// (a preset only changes what it names). Colours are sRGB 0xAARRGGBB. <see cref="Fonts"/> is a list of families in order of preference: the first one
/// installed on this machine is used, and when none is, the font is left alone.
/// </summary>
public sealed record TextLook
{
    public uint? Color { get; init; }
    public uint? OutlineColor { get; init; }
    public double? OutlineWidth { get; init; }
    public bool? Shadow { get; init; }
    public bool? Bold { get; init; }
    public bool? Italic { get; init; }
    public double? Size { get; init; }
    public IReadOnlyList<string>? Fonts { get; init; }

    /// <summary>3D text: how deep the solid behind the letters is (px of the canvas; 0 = flat) and the colour of its walls (sRGB 0xAARRGGBB). See the Text effect's 3D Depth / 3D Side Color.</summary>
    public double? ExtrudeDepth { get; init; }
    public uint? ExtrudeColor { get; init; }

    /// <summary>Switches the clip's Transform > 3D on (true) or off (false): only a text in the 3D scene shows its depth. Null leaves it as it is.</summary>
    public bool? Mode3D { get; init; }

    /// <summary>Turns the clip (degrees about X and Y) so the depth is seen at once. Null leaves the rotation as it is.</summary>
    public double? TiltX { get; init; }
    public double? TiltY { get; init; }
}

/// <summary>Ids of the Text effect and its letter parameters (part of the file format, see <c>EffectRegistry.Text</c>).</summary>
public static class TextEffectIds
{
    public const string Text = "text";
    public const string LetterProgress = "letterProgress";
}

/// <summary>The letter-by-letter part of a preset: how the letters arrive / leave. Written as plain values of the Text effect; the preset's own <see cref="MotionTrack"/> then keys Letter Reveal.</summary>
public sealed record LetterSetup(LetterMode Mode, LetterOrder Order = LetterOrder.Forward, double Overlap = 0.5);

/// <summary>
/// The Word Sync part of a preset: what the text does at the moment each word is SPOKEN. Written as plain values of the Text effect (Word Sync, Word Color, Word Strength);
/// the times of the words come from the clip's text (see <see cref="TextAsset.WordTimes"/>). <see cref="Color"/> is sRGB 0xAARRGGBB, fully transparent = no highlight colour.
/// </summary>
public sealed record WordSetup(WordSyncMode Mode, uint Color = 0xFFFFE23D, double Strength = 100.0);

/// <summary>One key of a motion: <see cref="Seconds"/> counted from the START of the clip (an edge key made by <see cref="MotionTrack.Edges"/> has been resolved already).</summary>
public readonly record struct MotionKey(double Seconds, ParamValue Value, Interpolation Out = Interpolation.Linear, SpeedCurve? Curve = null);

/// <summary>
/// The keys one preset puts on ONE parameter of a clip (an Opacity, Transform or Text parameter). The keys depend on how long the clip is, so a track is a recipe
/// (<see cref="Build"/>), not a list. <see cref="Merge"/>: keys are added to the keys the parameter already has (so Fade In and Fade Out can be put on the same clip);
/// otherwise the parameter's own keys are replaced.
/// </summary>
public sealed class MotionTrack
{
    private readonly Func<double, int, IReadOnlyList<MotionKey>> _build;
    private Func<MotionTrack>? _mirror;

    public string EffectId { get; }
    public string Param { get; }
    public bool Merge { get; }

    private MotionTrack(string effectId, string param, bool merge, Func<double, int, IReadOnlyList<MotionKey>> build)
    {
        EffectId = effectId;
        Param = param;
        Merge = merge;
        _build = build;
    }

    /// <summary>The keys for a clip that lasts <paramref name="clipSeconds"/> and whose text has <paramref name="letterCount"/> letters (only the letter reveals care how many).</summary>
    public IReadOnlyList<MotionKey> Build(double clipSeconds, int letterCount = 0) => _build(Math.Max(0.0, clipSeconds), Math.Max(0, letterCount));

    /// <summary>A key at the start (<see cref="Edge.FromEnd"/> false: <c>T</c> seconds after the first frame) or at the end (true: <c>T</c> seconds before the last frame).</summary>
    public readonly record struct Edge(double T, bool FromEnd, ParamValue Value, SpeedCurve? Curve = null, Interpolation Out = Interpolation.Linear);

    public static Edge In(double seconds, ParamValue value, SpeedCurve? curve = null) => new(seconds, false, value, curve);

    public static Edge Out(double secondsBeforeEnd, ParamValue value, SpeedCurve? curve = null) => new(secondsBeforeEnd, true, value, curve);

    /// <summary>
    /// Keys anchored to the start and / or the end of the clip. When the clip is too short for all of them they are squeezed together (the start and end
    /// parts never overlap), so a half second clip still fades in and out.
    /// </summary>
    public static MotionTrack Edges(string effectId, string param, bool merge, params Edge[] edges)
    {
        var track = new MotionTrack(effectId, param, merge, (clipSeconds, _) =>
        {
            double startSpan = 0, endSpan = 0;
            foreach (Edge e in edges)
            {
                if (e.FromEnd)
                    endSpan = Math.Max(endSpan, e.T);
                else
                    startSpan = Math.Max(startSpan, e.T);
            }
            double need = startSpan + endSpan;
            double budget = clipSeconds * 0.95;
            double scale = need > budget && need > 0 ? budget / need : 1.0;

            var keys = new List<MotionKey>(edges.Length);
            foreach (Edge e in edges)
                keys.Add(new MotionKey(e.FromEnd ? clipSeconds - (e.T * scale) : e.T * scale, e.Value, e.Out, e.Curve));
            return keys;
        });
        track._mirror = () => Edges(effectId, param, merge, [.. edges.Select(e => new Edge(e.T, !e.FromEnd, e.Value, e.Curve, e.Out))]);
        return track;
    }

    /// <summary>The same motion at the other end of the clip (an arrival becomes a departure with the very same look). A motion that has no direction (a loop) is its own mirror.</summary>
    public MotionTrack Mirrored() => _mirror?.Invoke() ?? this;

    /// <summary>
    /// A motion that repeats for the whole clip: <paramref name="pattern"/> is one period (one value per step, the steps are evenly spread over
    /// <paramref name="periodSeconds"/>), then it starts again. At most <see cref="MaxKeys"/> keys, so a long clip stops moving after a while rather than
    /// carrying thousands of keys (the last value holds).
    /// </summary>
    public static MotionTrack Loop(string effectId, string param, double periodSeconds, IReadOnlyList<ParamValue> pattern, Interpolation interpolation = Interpolation.Linear, SpeedCurve? curve = null) =>
        new(effectId, param, false, (clipSeconds, _) =>
        {
            var keys = new List<MotionKey>();
            double step = periodSeconds / pattern.Count;
            for (int i = 0; keys.Count < MaxKeys; i++)
            {
                double t = i * step;
                if (t > clipSeconds)
                    break;
                keys.Add(new MotionKey(t, pattern[i % pattern.Count], interpolation, curve));
            }
            return keys;
        });

    /// <summary>A short burst at the start of the clip that then settles on <paramref name="settle"/> (a shake). Mirrored (see <see cref="Mirrored"/>) it is the same shake at the END of the clip.</summary>
    public static MotionTrack Burst(string effectId, string param, double stepSeconds, IReadOnlyList<ParamValue> values, ParamValue settle) =>
        Burst(effectId, param, stepSeconds, values, settle, atEnd: false);

    /// <summary>
    /// The burst at the start (it shakes, then settles) or, mirrored, at the end of the clip: the same shake played backwards in time, so it builds up from the settled value
    /// and the clip's last frame is the shake's first.
    /// </summary>
    private static MotionTrack Burst(string effectId, string param, double stepSeconds, IReadOnlyList<ParamValue> values, ParamValue settle, bool atEnd)
    {
        var track = new MotionTrack(effectId, param, false, (clipSeconds, _) =>
        {
            var keys = new List<MotionKey>(values.Count + 1);
            if (!atEnd)
            {
                for (int i = 0; i < values.Count; i++)
                    keys.Add(new MotionKey(i * stepSeconds, values[i], Interpolation.Linear));
                keys.Add(new MotionKey(values.Count * stepSeconds, settle, Interpolation.Linear));
            }
            else
            {
                keys.Add(new MotionKey(Math.Max(0.0, clipSeconds - (values.Count * stepSeconds)), settle, Interpolation.Linear));
                for (int i = values.Count - 1; i >= 0; i--)
                    keys.Add(new MotionKey(Math.Max(0.0, clipSeconds - (i * stepSeconds)), values[i], Interpolation.Linear));
            }
            return keys;
        });
        track._mirror = () => Burst(effectId, param, stepSeconds, values, settle, !atEnd);
        return track;
    }

    /// <summary>
    /// The Letter Reveal of a text clip: it takes <paramref name="secondsPerLetter"/> for each letter (kept between <paramref name="minSeconds"/> and <paramref name="maxSeconds"/>, and never more than
    /// <paramref name="share"/> of the clip) to go from 0 to 100% at the START of the clip (<paramref name="atEnd"/> false) or from 100 to 0% at its END. So a long sentence types slower in total
    /// but at the same speed per letter. Added to keys the parameter already has, so an arrival and a departure can sit on one clip.
    /// </summary>
    public static MotionTrack LetterReveal(bool atEnd, double secondsPerLetter, double minSeconds, double maxSeconds, bool merge = true, double share = 0.9)
    {
        var track = new MotionTrack(TextEffectIds.Text, TextEffectIds.LetterProgress, merge, (clipSeconds, letters) =>
        {
            double d = Math.Clamp(Math.Max(1, letters) * secondsPerLetter, minSeconds, maxSeconds);
            d = Math.Min(d, clipSeconds * share);
            return atEnd
                ? [new MotionKey(clipSeconds - d, new ParamValue(100)), new MotionKey(clipSeconds, new ParamValue(0))]
                : [new MotionKey(0, new ParamValue(0)), new MotionKey(d, new ParamValue(100))];
        });
        track._mirror = () => LetterReveal(!atEnd, secondsPerLetter, minSeconds, maxSeconds, merge, share);
        return track;
    }

    /// <summary>An arrival at the start AND a departure at the end in one track (replaces the reveal's keys). Each takes its own letters-based length; when both do not fit the clip they are shrunk alike.</summary>
    public static MotionTrack LetterRevealBoth(double secondsPerLetter, double minSeconds, double maxSeconds) =>
        new(TextEffectIds.Text, TextEffectIds.LetterProgress, false, (clipSeconds, letters) =>
        {
            double d = Math.Clamp(Math.Max(1, letters) * secondsPerLetter, minSeconds, maxSeconds);
            d = Math.Min(d, clipSeconds * 0.45);
            return [new MotionKey(0, new ParamValue(0)), new MotionKey(d, new ParamValue(100)), new MotionKey(clipSeconds - d, new ParamValue(100)), new MotionKey(clipSeconds, new ParamValue(0))];
        });

    public const int MaxKeys = 240;
}

/// <summary>
/// What a card of the Text Effects panel puts on a text clip: a <see cref="Look"/> (letters, outline, shadow ...) and / or a <see cref="Motion"/> (keyframes on
/// Opacity, Transform and the Text colour, spread over the clip). Both are ordinary effect values and keys of the clip: after applying, everything can be tuned
/// in the Effect Controls panel.
/// </summary>
public sealed class TextEffectPreset
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Category { get; init; }
    public string Description { get; init; } = string.Empty;
    public TextLook? Look { get; init; }
    public LetterSetup? Letters { get; init; }
    public WordSetup? Words { get; init; }
    public IReadOnlyList<MotionTrack> Motion { get; init; } = [];

    public bool IsAnimation => Motion.Count > 0;

    /// <summary>
    /// True for a transition of the Transitions tab: an animation written as an ARRIVAL (Fade In, Slide Up, letter reveals ...). It has no direction of its own: dropped on the start of a text clip it plays as is,
    /// on the end of a clip it plays mirrored (<see cref="ForEdge"/>), so there is no "In" and "Out" list.
    /// </summary>
    public bool IsTransition => Category == TextEffectLibrary.AnimateIn || Category == TextEffectLibrary.LettersIn;

    /// <summary>The name without the direction: "Fade In" is just "Fade" when it can go on either end.</summary>
    public string TransitionName
    {
        get
        {
            string name = string.Join(' ', Name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w != "In"));
            return name.Length > 0 ? name : Name;
        }
    }

    /// <summary>This preset for the start (<paramref name="atEnd"/> false: as written) or the end of a clip (mirrored: same look, letters leave in the order they came).</summary>
    public TextEffectPreset ForEdge(bool atEnd)
    {
        if (!atEnd || Motion.Count == 0)
            return this;

        LetterSetup? letters = Letters;
        if (letters is { } setup && setup.Mode != LetterMode.Typewriter)
        {
            LetterOrder order = setup.Order switch
            {
                LetterOrder.Forward => LetterOrder.Backward,
                LetterOrder.Backward => LetterOrder.Forward,
                LetterOrder.Words => LetterOrder.WordsBackward,
                LetterOrder.WordsBackward => LetterOrder.Words,
                _ => setup.Order,
            };
            letters = setup with { Order = order };
        }

        return new TextEffectPreset
        {
            Id = Id + ":end",
            Name = Name,
            Category = Category,
            Description = Description,
            Look = Look,
            Letters = letters,
            Motion = [.. Motion.Select(m => m.Mirrored())],
        };
    }

    /// <summary>True for a preset that follows the spoken words (Word Sync).</summary>
    public bool IsWordSync => Words != null;

    /// <summary>True for a preset that works letter by letter.</summary>
    public bool IsLetters => Letters != null;
}
