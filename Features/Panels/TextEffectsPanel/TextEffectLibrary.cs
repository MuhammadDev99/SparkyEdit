namespace SparkyEdit.TextEffectsPanel;

using SparkyEdit.AssetPanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// The built-in text effects: ONE place that lists them, grouped by category (the tabs of the panel). Preset ids are stable names; nothing here is saved in a project
/// (a project stores the keys and values the preset made, never the preset), so presets can be added, changed or removed freely.
/// The "Letters" presets work letter by letter (typewriter, letters rising one after the other ...): they switch on the Letter Animation of the clip's Text effect and key its Letter Reveal
/// (0 -> 100% to arrive, 100 -> 0% to leave), so the length of the reveal follows the number of letters. A clip has ONE letter animation: an arrival and a departure share its style.
/// Units follow the effects: opacity and scale in percent, position in percent of the canvas (Y points down, so a negative Y is above), rotation in degrees.
/// </summary>
public static class TextEffectLibrary
{
    public const string Styles = "Styles";
    public const string LettersIn = "Letters In";
    public const string LettersOut = "Letters Out";
    public const string LettersBoth = "Letters In & Out";
    public const string AnimateIn = "In";
    public const string AnimateOut = "Out";
    public const string InAndOut = "In & Out";
    public const string Emphasis = "Emphasis";
    public const string ThreeD = "3D";
    public const string WordSync = "Word Sync";

    private const string TransformId = "transform";
    private const string OpacityId = "opacity";
    private const string TextId = "text";

    private static readonly SpeedCurve? EaseOut = SpeedCurvePresets.Find("Ease out");
    private static readonly SpeedCurve? EaseIn = SpeedCurvePresets.Find("Ease in");
    private static readonly SpeedCurve? EaseInOut = SpeedCurvePresets.Find("Ease in-out");

    public static IReadOnlyList<TextEffectPreset> All { get; } = Build();

    /// <summary>The categories that play at the start or the end of a clip (what the Transitions tab offers for text): not the looks (Styles) and not the Emphasis loops.</summary>
    public static IReadOnlyList<string> TransitionCategories { get; } = [LettersIn, AnimateIn];

    /// <summary>The categories that last the whole clip (what the Effects tab offers for text): the looks (Styles), the Word Sync effects and the Emphasis loops. Everything that plays at an edge belongs to the Transitions tab.</summary>
    public static IReadOnlyList<string> EffectCategories { get; } = [Styles, ThreeD, WordSync, Emphasis];

    public static IReadOnlyList<string> Categories { get; } = [Styles, ThreeD, WordSync, LettersIn, LettersOut, LettersBoth, AnimateIn, AnimateOut, InAndOut, Emphasis];

    public static TextEffectPreset? Find(string id) => All.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.Ordinal));

    // ---- value helpers ----
    private static ParamValue Pct(double v) => new(v);
    private static ParamValue Pos(double x, double y) => new(x, y, 0);
    private static ParamValue Scale(double s) => new(Math.Max(0.1, s), Math.Max(0.1, s), Math.Max(0.1, s)); // never an exactly flat layer (a zero scale cannot be inverted for hit testing)
    private static ParamValue Spin(double degrees) => new(0, 0, degrees);
    private static ParamValue Turn(double x, double y, double z = 0) => new(x, y, z);
    private static ParamValue Stretch(double x, double y) => new(Math.Max(0.1, x), Math.Max(0.1, y), 100); // a scale with a different X and Y (never exactly flat)
    private static ParamValue Rgb(uint argb) => TextStyling.FromSrgb(argb);

    private static MotionTrack Opacity(bool merge, params MotionTrack.Edge[] edges) => MotionTrack.Edges(OpacityId, "opacity", merge, edges);
    private static MotionTrack Position(params MotionTrack.Edge[] edges) => MotionTrack.Edges(TransformId, "position", false, edges);
    private static MotionTrack Scaling(params MotionTrack.Edge[] edges) => MotionTrack.Edges(TransformId, "scale", false, edges);
    private static MotionTrack Rotation(params MotionTrack.Edge[] edges) => MotionTrack.Edges(TransformId, "rotation", false, edges);

    private static IReadOnlyList<TextEffectPreset> Build() =>
    [
        // ------------------------------------------------------------ styles: the look of the letters
        Style("plain", "Plain", "Clean white letters, no outline.", new TextLook { Color = 0xFFFFFFFF, OutlineWidth = 0, Shadow = false, Bold = true, Italic = false }),
        Style("subtitle", "Subtitle", "White with a black outline and a soft shadow: readable on any picture.",
            new TextLook { Color = 0xFFFFFFFF, OutlineColor = 0xFF000000, OutlineWidth = 3, Shadow = true, Bold = true, Italic = false, Size = 64 }),
        Style("outlined", "Outlined", "White letters with a thick black outline.",
            new TextLook { Color = 0xFFFFFFFF, OutlineColor = 0xFF000000, OutlineWidth = 6, Shadow = false, Bold = true, Italic = false }),
        Style("sticker", "Sticker", "Black letters in a thick white border, like a cut-out sticker.",
            new TextLook { Color = 0xFF111111, OutlineColor = 0xFFFFFFFF, OutlineWidth = 10, Shadow = true, Bold = true, Italic = false }),
        Style("comic", "Comic", "Yellow, heavy and black-edged.",
            new TextLook { Color = 0xFFFFE23D, OutlineColor = 0xFF000000, OutlineWidth = 8, Shadow = true, Bold = true, Italic = false, Fonts = ["Impact", "Comic Sans MS", "Arial Black"] }),
        Style("neon-pink", "Neon Pink", "A glowing pink tube.",
            new TextLook { Color = 0xFFFFE8F8, OutlineColor = 0xFFFF2DAF, OutlineWidth = 7, Shadow = true, Bold = true, Italic = false }),
        Style("neon-cyan", "Neon Cyan", "A glowing cyan tube.",
            new TextLook { Color = 0xFFE6FFFF, OutlineColor = 0xFF14D8FF, OutlineWidth = 7, Shadow = true, Bold = true, Italic = false }),
        Style("gold", "Gold", "Warm gold letters in a dark bronze edge.",
            new TextLook { Color = 0xFFFFC83D, OutlineColor = 0xFF5A3A00, OutlineWidth = 5, Shadow = true, Bold = true, Italic = false }),
        Style("retro", "Retro", "Slanted orange with a purple edge: 80s poster.",
            new TextLook { Color = 0xFFFF8A3D, OutlineColor = 0xFF5A1F7A, OutlineWidth = 6, Shadow = true, Bold = true, Italic = true, Fonts = ["Impact", "Arial Black"] }),
        Style("ice", "Ice", "Pale blue with a deep blue edge.",
            new TextLook { Color = 0xFFDDF4FF, OutlineColor = 0xFF2B7FFF, OutlineWidth = 5, Shadow = false, Bold = true, Italic = false }),
        Style("horror", "Horror", "Blood red with a black edge.",
            new TextLook { Color = 0xFFB3121B, OutlineColor = 0xFF000000, OutlineWidth = 6, Shadow = true, Bold = true, Italic = false, Fonts = ["Chiller", "Impact"] }),
        Style("typewriter", "Typewriter", "Monospaced, light, with a shadow.",
            new TextLook { Color = 0xFFF2F2F2, OutlineWidth = 0, Shadow = true, Bold = false, Italic = false, Fonts = ["Courier New", "Consolas", "Lucida Console"] }),
        Style("elegant", "Elegant", "Light italic serif in warm cream.",
            new TextLook { Color = 0xFFFFF3DC, OutlineWidth = 0, Shadow = true, Bold = false, Italic = true, Fonts = ["Georgia", "Times New Roman", "Palatino Linotype"] }),
        Style("ink", "Ink", "Plain black letters.",
            new TextLook { Color = 0xFF111111, OutlineWidth = 0, Shadow = false, Bold = true, Italic = false }),

        // ------------------------------------------------------------ 3D: real depth (a solid behind the letters). Drop one on a text: it switches to 3D and is turned so the depth shows. Everything stays editable (3D Depth / 3D Side Color in the Effect Controls)
        Style3D("3d-extrude", "3D Extrude", "White letters with a solid dark blue body behind them.",
            new TextLook { Color = 0xFFFFFFFF, Bold = true, ExtrudeDepth = 28, ExtrudeColor = 0xFF3C4468, Mode3D = true, TiltX = -14, TiltY = 30 }),
        Style3D("3d-deep", "3D Deep", "A very deep block of letters, like a monument.",
            new TextLook { Color = 0xFFFFFFFF, Bold = true, ExtrudeDepth = 90, ExtrudeColor = 0xFF2A2F4A, Mode3D = true, TiltX = -12, TiltY = 38 }),
        Style3D("3d-gold", "3D Gold", "Gold letters on a bronze body.",
            new TextLook { Color = 0xFFFFD54A, Bold = true, ExtrudeDepth = 26, ExtrudeColor = 0xFF8A5A00, Mode3D = true, TiltX = -14, TiltY = 30 }),
        Style3D("3d-chrome", "3D Chrome", "Silver letters on a steel body.",
            new TextLook { Color = 0xFFF2F4F8, Bold = true, ExtrudeDepth = 24, ExtrudeColor = 0xFF5B6475, Mode3D = true, TiltX = -14, TiltY = 30 }),
        Style3D("3d-neon", "3D Neon", "A cyan tube sign with a deep glowing body.",
            new TextLook { Color = 0xFFE6FFFF, OutlineColor = 0xFF14D8FF, OutlineWidth = 4, Bold = true, ExtrudeDepth = 22, ExtrudeColor = 0xFF0A6A8A, Mode3D = true, TiltX = -10, TiltY = 28 }),
        Style3D("3d-candy", "3D Candy", "Pink letters on a raspberry body.",
            new TextLook { Color = 0xFFFF7AB8, Bold = true, ExtrudeDepth = 30, ExtrudeColor = 0xFFB0306A, Mode3D = true, TiltX = -14, TiltY = 30 }),
        Style3D("3d-comic", "3D Comic", "Yellow, black-edged, on a black body.",
            new TextLook { Color = 0xFFFFE23D, OutlineColor = 0xFF000000, OutlineWidth = 6, Bold = true, ExtrudeDepth = 24, ExtrudeColor = 0xFF000000, Mode3D = true, TiltX = -12, TiltY = 30, Fonts = ["Impact", "Arial Black"] }),
        Style3D("3d-retro", "3D Retro", "Slanted orange on a purple body: 80s poster.",
            new TextLook { Color = 0xFFFF8A3D, Bold = true, Italic = true, ExtrudeDepth = 32, ExtrudeColor = 0xFF5A1F7A, Mode3D = true, TiltX = -10, TiltY = 24, Fonts = ["Impact", "Arial Black"] }),
        Style3D("flat", "Flat (Remove 3D)", "Takes the depth away and puts the text back in the flat canvas.",
            new TextLook { ExtrudeDepth = 0, Mode3D = false, TiltX = 0, TiltY = 0 }),
        Motion3D("3d-turntable", "3D Turntable", "Turns around its vertical axis once over the clip.",
            Rotation(MotionTrack.In(0, Turn(0, 0)), MotionTrack.Out(0, Turn(0, 360)))),
        Motion3D("3d-swing", "3D Swing", "Swings left and right like a sign in the wind.",
            MotionTrack.Loop(TransformId, "rotation", 3.0, [Turn(0, -28), Turn(0, 28)], Interpolation.Linear, EaseInOut)),
        Motion3D("3d-nod", "3D Nod", "Tips forward and back.",
            MotionTrack.Loop(TransformId, "rotation", 2.4, [Turn(-18, 0), Turn(18, 0)], Interpolation.Linear, EaseInOut)),
        Motion3D("3d-tumble", "3D Tumble", "Somersaults once over the clip.",
            Rotation(MotionTrack.In(0, Turn(0, 0)), MotionTrack.Out(0, Turn(360, 0)))),
        Motion3D("3d-float", "3D Float", "Hovers up and down while it slowly turns.",
            MotionTrack.Loop(TransformId, "position", 2.4, [Pos(0, 0), Pos(0, -1.6), Pos(0, 0), Pos(0, 1.6)], Interpolation.Linear, EaseInOut),
            MotionTrack.Loop(TransformId, "rotation", 4.0, [Turn(-8, -24), Turn(8, 24)], Interpolation.Linear, EaseInOut)),

        // ------------------------------------------------------------ word sync: the text reacts to each word at the moment it is SPOKEN. The moments come from the transcript (caption clips made in the Transcribe tab carry them);
        // a text without them spreads its words over the clip. Only the Word Sync values are set (plus a look where the name says so): everything stays editable in the Effect Controls (Word Sync / Word Color / Word Strength).
        Spoken("word-highlight", "Highlight", "The word being said turns yellow.", new WordSetup(WordSyncMode.Highlight, 0xFFFFE23D)),
        Spoken("word-karaoke", "Karaoke", "Words fill with colour as they are said and keep it.", new WordSetup(WordSyncMode.Karaoke, 0xFF3DE0FF)),
        Spoken("word-pop", "Word Pop", "The word being said swells and settles, in yellow.", new WordSetup(WordSyncMode.Pop, 0xFFFFE23D)),
        Spoken("word-bounce", "Word Bounce", "The word being said jumps up once, in yellow.", new WordSetup(WordSyncMode.Bounce, 0xFFFFE23D)),
        Spoken("word-focus", "Word Focus", "Only the word being said is bright, the rest is dimmed.", new WordSetup(WordSyncMode.Focus, 0x00FFFFFF)),
        Spoken("word-reveal", "Word Reveal", "Each word pops in the moment it is said.", new WordSetup(WordSyncMode.Reveal, 0x00FFFFFF)),
        Spoken("word-reveal-hot", "Word Reveal Hot", "Each word pops in as it is said, the newest one in pink.", new WordSetup(WordSyncMode.Reveal, 0xFFFF4DA6)),
        Spoken("word-green-pop", "Green Pop", "Heavy white letters, the word being said swells in green: the viral caption look.",
            new WordSetup(WordSyncMode.Pop, 0xFF2BFF4A, 110),
            new TextLook { Color = 0xFFFFFFFF, OutlineColor = 0xFF000000, OutlineWidth = 8, Shadow = true, Bold = true, Italic = false, Fonts = ["Impact", "Arial Black"] }),
        Spoken("word-neon-karaoke", "Neon Karaoke", "A cyan neon sign that lights up word by word.",
            new WordSetup(WordSyncMode.Karaoke, 0xFF14D8FF),
            new TextLook { Color = 0xFFE6FFFF, OutlineColor = 0xFF0A6A8A, OutlineWidth = 6, Shadow = true, Bold = true, Italic = false }),
        Spoken("word-comic-bounce", "Comic Bounce", "Yellow comic letters, the word being said hops in white.",
            new WordSetup(WordSyncMode.Bounce, 0xFFFFFFFF),
            new TextLook { Color = 0xFFFFE23D, OutlineColor = 0xFF000000, OutlineWidth = 8, Shadow = true, Bold = true, Italic = false, Fonts = ["Impact", "Comic Sans MS", "Arial Black"] }),
        Spoken("word-off", "Word Sync Off", "Takes Word Sync away: the text just sits there again.", new WordSetup(WordSyncMode.Off, 0xFFFFE23D)),

        // ------------------------------------------------------------ letters: one by one
        Letters("typewriter-in", "Typewriter", LettersIn, "Types the text out letter by letter.",
            new LetterSetup(LetterMode.Typewriter, LetterOrder.Forward, 0.5), MotionTrack.LetterReveal(false, 0.07, 0.6, 8)),
        Letters("typewriter-reverse", "Reverse Typewriter", LettersIn, "Types from the last letter back to the first.",
            new LetterSetup(LetterMode.Typewriter, LetterOrder.Backward, 0.5), MotionTrack.LetterReveal(false, 0.07, 0.6, 8)),
        Letters("letters-fade-in", "Letters Fade In", LettersIn, "Each letter fades in after the one before it.",
            new LetterSetup(LetterMode.Fade, LetterOrder.Forward, 0.35), MotionTrack.LetterReveal(false, 0.12, 0.8, 3)),
        Letters("letters-rise", "Letters Rise", LettersIn, "Letters float up into place one after the other.",
            new LetterSetup(LetterMode.Rise, LetterOrder.Forward, 0.4), MotionTrack.LetterReveal(false, 0.1, 0.8, 3)),
        Letters("letters-drop", "Letters Drop", LettersIn, "Letters fall in from above one after the other.",
            new LetterSetup(LetterMode.Drop, LetterOrder.Forward, 0.4), MotionTrack.LetterReveal(false, 0.1, 0.8, 3)),
        Letters("letters-pop", "Letters Pop", LettersIn, "Each letter springs up from nothing.",
            new LetterSetup(LetterMode.Pop, LetterOrder.Forward, 0.35), MotionTrack.LetterReveal(false, 0.09, 0.7, 3)),
        Letters("letters-zoom", "Letters Zoom", LettersIn, "Letters start large and settle to size.",
            new LetterSetup(LetterMode.Zoom, LetterOrder.Forward, 0.4), MotionTrack.LetterReveal(false, 0.1, 0.8, 3)),
        Letters("letters-flip", "Letters Flip", LettersIn, "Each letter swings open like a card.",
            new LetterSetup(LetterMode.Flip, LetterOrder.Forward, 0.4), MotionTrack.LetterReveal(false, 0.1, 0.8, 3)),
        Letters("letters-slide", "Letters Slide", LettersIn, "Letters slide in from the left, one by one.",
            new LetterSetup(LetterMode.Slide, LetterOrder.Forward, 0.4), MotionTrack.LetterReveal(false, 0.1, 0.8, 3)),
        Letters("scatter-in", "Scatter In", LettersIn, "Letters fade in at random.",
            new LetterSetup(LetterMode.Fade, LetterOrder.Random, 0.3), MotionTrack.LetterReveal(false, 0.1, 0.8, 3)),
        Letters("burst-center", "Burst From Center", LettersIn, "Letters pop out from the middle of the text.",
            new LetterSetup(LetterMode.Pop, LetterOrder.CenterOut, 0.3), MotionTrack.LetterReveal(false, 0.09, 0.7, 3)),

        Letters("letters-bounce", "Letters Bounce", LettersIn, "Letters fall and bounce on the baseline, one after the other.",
            new LetterSetup(LetterMode.Bounce, LetterOrder.Forward, 0.4), MotionTrack.LetterReveal(false, 0.1, 0.8, 3)),
        Letters("letters-elastic", "Letters Elastic", LettersIn, "Each letter springs up, overshoots and wobbles into size.",
            new LetterSetup(LetterMode.Elastic, LetterOrder.Forward, 0.4), MotionTrack.LetterReveal(false, 0.1, 0.8, 3)),
        Letters("letters-wave", "Letters Wave", LettersIn, "A wave runs through the letters as they settle.",
            new LetterSetup(LetterMode.Wave, LetterOrder.Forward, 0.5), MotionTrack.LetterReveal(false, 0.08, 0.9, 3.5)),
        Letters("letters-grow", "Letters Grow", LettersIn, "Letters grow up from the baseline.",
            new LetterSetup(LetterMode.Grow, LetterOrder.Forward, 0.4), MotionTrack.LetterReveal(false, 0.1, 0.8, 3)),
        Letters("letters-stretch", "Letters Stretch", LettersIn, "Rubber letters: tall and thin first, then they snap and squash into shape.",
            new LetterSetup(LetterMode.Stretch, LetterOrder.Forward, 0.4), MotionTrack.LetterReveal(false, 0.1, 0.8, 3)),
        Letters("letters-scatter", "Letters Scatter", LettersIn, "Every letter flies in from its own direction.",
            new LetterSetup(LetterMode.Scatter, LetterOrder.Random, 0.5), MotionTrack.LetterReveal(false, 0.1, 0.8, 3)),
        Letters("letters-spiral", "Letters Spiral", LettersIn, "Letters orbit in from the middle of the text.",
            new LetterSetup(LetterMode.Spiral, LetterOrder.CenterOut, 0.5), MotionTrack.LetterReveal(false, 0.1, 0.8, 3)),
        Letters("letters-glitch", "Letters Glitch", LettersIn, "Digital: letters flicker and jitter, then lock into place.",
            new LetterSetup(LetterMode.Glitch, LetterOrder.Forward, 0.6), MotionTrack.LetterReveal(false, 0.07, 0.7, 2.5)),
        Letters("letters-flap", "Letters Flap", LettersIn, "Like a split-flap board: each letter swings open from the middle.",
            new LetterSetup(LetterMode.Flap, LetterOrder.Forward, 0.4), MotionTrack.LetterReveal(false, 0.1, 0.8, 3)),

        // word by word: all the letters of a word arrive together
        Letters("words-fade", "Words Fade", LettersIn, "Word by word: each word fades in.",
            new LetterSetup(LetterMode.Fade, LetterOrder.Words, 0.3), MotionTrack.LetterReveal(false, 0.1, 0.8, 3.5)),
        Letters("words-rise", "Words Rise", LettersIn, "Word by word: each word floats up into place.",
            new LetterSetup(LetterMode.Rise, LetterOrder.Words, 0.3), MotionTrack.LetterReveal(false, 0.1, 0.8, 3.5)),
        Letters("words-drop", "Words Drop", LettersIn, "Word by word: each word drops in from above.",
            new LetterSetup(LetterMode.Drop, LetterOrder.Words, 0.3), MotionTrack.LetterReveal(false, 0.1, 0.8, 3.5)),
        Letters("words-pop", "Words Pop", LettersIn, "Word by word: each word pops in with a small overshoot.",
            new LetterSetup(LetterMode.Pop, LetterOrder.Words, 0.25), MotionTrack.LetterReveal(false, 0.1, 0.8, 3.5)),
        Letters("words-slide", "Words Slide", LettersIn, "Word by word: each word slides in from the left.",
            new LetterSetup(LetterMode.Slide, LetterOrder.Words, 0.3), MotionTrack.LetterReveal(false, 0.1, 0.8, 3.5)),
        Letters("words-bounce", "Words Bounce", LettersIn, "Word by word: each word falls and bounces on the baseline.",
            new LetterSetup(LetterMode.Bounce, LetterOrder.Words, 0.3), MotionTrack.LetterReveal(false, 0.12, 0.9, 4)),
        Letters("words-zoom", "Words Zoom", LettersIn, "Word by word: each word starts large and settles to size.",
            new LetterSetup(LetterMode.Zoom, LetterOrder.Words, 0.3), MotionTrack.LetterReveal(false, 0.1, 0.8, 3.5)),
        Letters("words-scatter", "Words Scatter", LettersIn, "Word by word, in random order: every word flies in from its own direction.",
            new LetterSetup(LetterMode.Scatter, LetterOrder.WordsRandom, 0.4), MotionTrack.LetterReveal(false, 0.12, 0.9, 4)),
        Letters("words-type", "Words Typewriter", LettersIn, "One word appears after the other, like subtitles.",
            new LetterSetup(LetterMode.Typewriter, LetterOrder.Words, 0.5), MotionTrack.LetterReveal(false, 0.12, 0.8, 6)),

        Letters("backspace", "Backspace", LettersOut, "Erases the text from the last letter back.",
            new LetterSetup(LetterMode.Typewriter, LetterOrder.Forward, 0.5), MotionTrack.LetterReveal(true, 0.04, 0.4, 4)),
        Letters("letters-fade-out", "Letters Fade Out", LettersOut, "Letters fade away from the first to the last.",
            new LetterSetup(LetterMode.Fade, LetterOrder.Backward, 0.35), MotionTrack.LetterReveal(true, 0.12, 0.8, 3)),
        Letters("letters-sink", "Letters Sink", LettersOut, "Letters sink away one after the other.",
            new LetterSetup(LetterMode.Rise, LetterOrder.Backward, 0.4), MotionTrack.LetterReveal(true, 0.1, 0.8, 3)),
        Letters("letters-pop-out", "Letters Pop Out", LettersOut, "Each letter shrinks to nothing.",
            new LetterSetup(LetterMode.Pop, LetterOrder.Backward, 0.35), MotionTrack.LetterReveal(true, 0.09, 0.7, 3)),
        Letters("letters-zoom-away", "Letters Zoom Away", LettersOut, "Letters swell and vanish one by one.",
            new LetterSetup(LetterMode.Zoom, LetterOrder.Backward, 0.4), MotionTrack.LetterReveal(true, 0.1, 0.8, 3)),
        Letters("letters-slide-away", "Letters Slide Away", LettersOut, "Letters slide off to the left, one by one.",
            new LetterSetup(LetterMode.Slide, LetterOrder.Backward, 0.4), MotionTrack.LetterReveal(true, 0.1, 0.8, 3)),
        Letters("scatter-out", "Scatter Out", LettersOut, "Letters fade out at random.",
            new LetterSetup(LetterMode.Fade, LetterOrder.Random, 0.3), MotionTrack.LetterReveal(true, 0.1, 0.8, 3)),
        Letters("collapse-center", "Collapse To Center", LettersOut, "The outer letters go first, the middle goes last.",
            new LetterSetup(LetterMode.Pop, LetterOrder.CenterOut, 0.3), MotionTrack.LetterReveal(true, 0.09, 0.7, 3)),

        Letters("typewriter-both", "Typewriter & Backspace", LettersBoth, "Types in at the start, erases at the end.",
            new LetterSetup(LetterMode.Typewriter, LetterOrder.Forward, 0.5), MotionTrack.LetterRevealBoth(0.06, 0.5, 5)),
        Letters("letters-fade-both", "Letters Fade In & Out", LettersBoth, "Letters fade in one by one and out again.",
            new LetterSetup(LetterMode.Fade, LetterOrder.Forward, 0.35), MotionTrack.LetterRevealBoth(0.1, 0.7, 2.5)),
        Letters("letters-pop-both", "Letters Pop In & Out", LettersBoth, "Letters spring in and shrink out one by one.",
            new LetterSetup(LetterMode.Pop, LetterOrder.Forward, 0.35), MotionTrack.LetterRevealBoth(0.08, 0.6, 2.5)),
        Letters("letters-rise-both", "Letters Rise In & Out", LettersBoth, "Letters float up into place, and sink away at the end.",
            new LetterSetup(LetterMode.Rise, LetterOrder.Forward, 0.4), MotionTrack.LetterRevealBoth(0.09, 0.7, 2.5)),

        // ------------------------------------------------------------ in: the text arrives
        Animation("fade-in", "Fade In", AnimateIn, "Fades up from nothing.",
            Opacity(true, MotionTrack.In(0, Pct(0)), MotionTrack.In(0.6, Pct(100)))),
        Animation("slide-up", "Slide Up", AnimateIn, "Rises into place while it fades in.",
            Position(MotionTrack.In(0, Pos(0, 12), EaseOut), MotionTrack.In(0.7, Pos(0, 0))),
            Opacity(true, MotionTrack.In(0, Pct(0)), MotionTrack.In(0.4, Pct(100)))),
        Animation("slide-left", "Slide In Left", AnimateIn, "Slides in from the left edge.",
            Position(MotionTrack.In(0, Pos(-40, 0), EaseOut), MotionTrack.In(0.7, Pos(0, 0))),
            Opacity(true, MotionTrack.In(0, Pct(0)), MotionTrack.In(0.3, Pct(100)))),
        Animation("slide-right", "Slide In Right", AnimateIn, "Slides in from the right edge.",
            Position(MotionTrack.In(0, Pos(40, 0), EaseOut), MotionTrack.In(0.7, Pos(0, 0))),
            Opacity(true, MotionTrack.In(0, Pct(0)), MotionTrack.In(0.3, Pct(100)))),
        Animation("drop-in", "Drop In", AnimateIn, "Falls from above and bounces once.",
            Position(MotionTrack.In(0, Pos(0, -30), EaseIn), MotionTrack.In(0.35, Pos(0, 0)), MotionTrack.In(0.5, Pos(0, -4), EaseOut), MotionTrack.In(0.65, Pos(0, 0))),
            Opacity(true, MotionTrack.In(0, Pct(0)), MotionTrack.In(0.15, Pct(100)))),
        Animation("pop-in", "Pop In", AnimateIn, "Springs up from nothing and settles.",
            Scaling(MotionTrack.In(0, Scale(0), EaseOut), MotionTrack.In(0.28, Scale(115), EaseInOut), MotionTrack.In(0.45, Scale(100))),
            Opacity(true, MotionTrack.In(0, Pct(0)), MotionTrack.In(0.12, Pct(100)))),
        Animation("zoom-in", "Zoom In", AnimateIn, "Starts large and settles down to size.",
            Scaling(MotionTrack.In(0, Scale(170), EaseOut), MotionTrack.In(0.6, Scale(100))),
            Opacity(true, MotionTrack.In(0, Pct(0)), MotionTrack.In(0.4, Pct(100)))),
        Animation("spin-in", "Spin In", AnimateIn, "Turns and grows into place.",
            Rotation(MotionTrack.In(0, Spin(-180), EaseOut), MotionTrack.In(0.8, Spin(0))),
            Scaling(MotionTrack.In(0, Scale(0), EaseOut), MotionTrack.In(0.8, Scale(100))),
            Opacity(true, MotionTrack.In(0, Pct(0)), MotionTrack.In(0.3, Pct(100)))),
        Animation("shake", "Shake", AnimateIn, "A quick shake as it arrives, settling into place.",
            MotionTrack.Burst(TransformId, "position", 0.05,
                [Pos(-1.4, 0.4), Pos(1.6, -0.5), Pos(-1.2, 0.6), Pos(1.4, -0.3), Pos(-0.9, 0.3), Pos(0.9, -0.4), Pos(-0.5, 0.2), Pos(0.4, -0.2), Pos(-0.2, 0.1)], Pos(0, 0))),

        Animation("rubber-band", "Rubber Band", AnimateIn, "Stretches and squashes like a rubber band before it settles.",
            Scaling(MotionTrack.In(0, Stretch(100, 0.1), EaseOut), MotionTrack.In(0.15, Stretch(130, 70)), MotionTrack.In(0.3, Stretch(80, 120)), MotionTrack.In(0.45, Stretch(110, 90)), MotionTrack.In(0.6, Stretch(96, 104)), MotionTrack.In(0.75, Stretch(100, 100))),
            Opacity(true, MotionTrack.In(0, Pct(0)), MotionTrack.In(0.08, Pct(100)))),
        Animation("swing-in", "Swing In", AnimateIn, "Swings in like a pendulum and comes to rest.",
            Rotation(MotionTrack.In(0, Spin(-60), EaseOut), MotionTrack.In(0.25, Spin(35), EaseInOut), MotionTrack.In(0.5, Spin(-18), EaseInOut), MotionTrack.In(0.7, Spin(8), EaseInOut), MotionTrack.In(0.85, Spin(-3), EaseInOut), MotionTrack.In(1.0, Spin(0))),
            Opacity(true, MotionTrack.In(0, Pct(0)), MotionTrack.In(0.2, Pct(100)))),
        Animation("roll-in", "Roll In", AnimateIn, "Rolls in from the left edge like a wheel.",
            Position(MotionTrack.In(0, Pos(-45, 0), EaseOut), MotionTrack.In(0.8, Pos(0, 0))),
            Rotation(MotionTrack.In(0, Spin(-540), EaseOut), MotionTrack.In(0.8, Spin(0))),
            Opacity(true, MotionTrack.In(0, Pct(0)), MotionTrack.In(0.2, Pct(100)))),
        Animation("stomp", "Stomp", AnimateIn, "Slams down from huge and shakes the ground.",
            Scaling(MotionTrack.In(0, Scale(300), EaseIn), MotionTrack.In(0.18, Scale(100))),
            Position(MotionTrack.In(0, Pos(0, 0)), MotionTrack.In(0.18, Pos(0, 0)), MotionTrack.In(0.22, Pos(0, 1.4)), MotionTrack.In(0.27, Pos(0, -1.0)), MotionTrack.In(0.32, Pos(0, 0.6)), MotionTrack.In(0.38, Pos(0, 0))),
            Opacity(true, MotionTrack.In(0, Pct(0)), MotionTrack.In(0.08, Pct(100)))),
        Animation("neon-flicker", "Neon Flicker", AnimateIn, "Flickers on like a faulty neon sign.",
            Opacity(true,
                new MotionTrack.Edge(0, false, Pct(0), null, Interpolation.Hold), new MotionTrack.Edge(0.05, false, Pct(100), null, Interpolation.Hold), new MotionTrack.Edge(0.09, false, Pct(10), null, Interpolation.Hold),
                new MotionTrack.Edge(0.16, false, Pct(100), null, Interpolation.Hold), new MotionTrack.Edge(0.2, false, Pct(0), null, Interpolation.Hold), new MotionTrack.Edge(0.3, false, Pct(100), null, Interpolation.Hold),
                new MotionTrack.Edge(0.34, false, Pct(30), null, Interpolation.Hold), new MotionTrack.Edge(0.42, false, Pct(100), null, Interpolation.Hold))),
        Animation("unfold", "Unfold", AnimateIn, "Opens sideways from a thin line.",
            Scaling(MotionTrack.In(0, Stretch(6, 100), EaseOut), MotionTrack.In(0.55, Stretch(100, 100))),
            Opacity(true, MotionTrack.In(0, Pct(0)), MotionTrack.In(0.25, Pct(100)))),

        // ------------------------------------------------------------ out: the text leaves
        Animation("fade-out", "Fade Out", AnimateOut, "Fades to nothing at the end of the clip.",
            Opacity(true, MotionTrack.Out(0.6, Pct(100)), MotionTrack.Out(0, Pct(0)))),
        Animation("slide-down", "Slide Down", AnimateOut, "Sinks away while it fades.",
            Position(MotionTrack.Out(0.7, Pos(0, 0), EaseIn), MotionTrack.Out(0, Pos(0, 12))),
            Opacity(true, MotionTrack.Out(0.4, Pct(100)), MotionTrack.Out(0, Pct(0)))),
        Animation("zoom-out", "Zoom Out", AnimateOut, "Shrinks away to nothing.",
            Scaling(MotionTrack.Out(0.5, Scale(100), EaseIn), MotionTrack.Out(0, Scale(0))),
            Opacity(true, MotionTrack.Out(0.3, Pct(100)), MotionTrack.Out(0, Pct(0)))),
        Animation("slide-out-left", "Slide Out Left", AnimateOut, "Leaves through the left edge.",
            Position(MotionTrack.Out(0.7, Pos(0, 0), EaseIn), MotionTrack.Out(0, Pos(-40, 0))),
            Opacity(true, MotionTrack.Out(0.3, Pct(100)), MotionTrack.Out(0, Pct(0)))),

        // ------------------------------------------------------------ in & out: both ends in one go
        Animation("fade-in-out", "Fade In & Out", InAndOut, "Fades in at the start and out at the end.",
            Opacity(true, MotionTrack.In(0, Pct(0)), MotionTrack.In(0.5, Pct(100)), MotionTrack.Out(0.5, Pct(100)), MotionTrack.Out(0, Pct(0)))),
        Animation("pop-in-out", "Pop In & Out", InAndOut, "Springs in, shrinks out.",
            Scaling(MotionTrack.In(0, Scale(0), EaseOut), MotionTrack.In(0.28, Scale(115), EaseInOut), MotionTrack.In(0.45, Scale(100)), MotionTrack.Out(0.4, Scale(100), EaseIn), MotionTrack.Out(0, Scale(0))),
            Opacity(true, MotionTrack.In(0, Pct(0)), MotionTrack.In(0.12, Pct(100)), MotionTrack.Out(0.25, Pct(100)), MotionTrack.Out(0, Pct(0)))),
        Animation("slide-up-away", "Rise & Float Away", InAndOut, "Rises into place and floats up and away at the end.",
            Position(MotionTrack.In(0, Pos(0, 12), EaseOut), MotionTrack.In(0.7, Pos(0, 0)), MotionTrack.Out(0.7, Pos(0, 0), EaseIn), MotionTrack.Out(0, Pos(0, -12))),
            Opacity(true, MotionTrack.In(0, Pct(0)), MotionTrack.In(0.4, Pct(100)), MotionTrack.Out(0.4, Pct(100)), MotionTrack.Out(0, Pct(0)))),

        // ------------------------------------------------------------ emphasis: the text moves while it is on screen
        Animation("pulse", "Pulse", Emphasis, "A gentle beat: grows and shrinks all the time.",
            MotionTrack.Loop(TransformId, "scale", 1.0, [Scale(100), Scale(108)], Interpolation.Linear, EaseInOut)),
        Animation("float", "Float", Emphasis, "Drifts up and down slowly.",
            MotionTrack.Loop(TransformId, "position", 2.4, [Pos(0, 0), Pos(0, -1.6), Pos(0, 0), Pos(0, 1.6)], Interpolation.Linear, EaseInOut)),
        Animation("wobble", "Wobble", Emphasis, "Rocks from side to side.",
            MotionTrack.Loop(TransformId, "rotation", 1.2, [Spin(0), Spin(4), Spin(0), Spin(-4)], Interpolation.Linear, EaseInOut)),
        Animation("breathe", "Breathe", Emphasis, "Fades down and up again.",
            MotionTrack.Loop(OpacityId, "opacity", 2.0, [Pct(100), Pct(55)], Interpolation.Linear, EaseInOut)),
        Animation("blink", "Blink", Emphasis, "Switches on and off.",
            MotionTrack.Loop(OpacityId, "opacity", 0.7, [Pct(100), Pct(0)], Interpolation.Hold)),
        Animation("rainbow", "Rainbow", Emphasis, "Cycles the letters through every colour.",
            MotionTrack.Loop(TextId, "color", 2.4,
                [Rgb(0xFFFF3B3B), Rgb(0xFFFFD23B), Rgb(0xFF4BE04B), Rgb(0xFF3BE0E0), Rgb(0xFF3B6BFF), Rgb(0xFFE03BFF)], Interpolation.Linear)),
    ];

    private static TextEffectPreset Style(string id, string name, string description, TextLook look) =>
        new() { Id = id, Name = name, Category = Styles, Description = description, Look = look };

    private static TextEffectPreset Style3D(string id, string name, string description, TextLook look) =>
        new() { Id = id, Name = name, Category = ThreeD, Description = description, Look = look };

    /// <summary>A motion in 3D space (turning, swinging ...): it also switches the clip to 3D, since a flat text ignores the X / Y rotation.</summary>
    private static TextEffectPreset Motion3D(string id, string name, string description, params MotionTrack[] motion) =>
        new() { Id = id, Name = name, Category = ThreeD, Description = description, Look = new TextLook { Mode3D = true }, Motion = motion };

    private static TextEffectPreset Spoken(string id, string name, string description, WordSetup words, TextLook? look = null) =>
        new() { Id = id, Name = name, Category = WordSync, Description = description, Words = words, Look = look };

    private static TextEffectPreset Letters(string id, string name, string category, string description, LetterSetup letters, MotionTrack reveal) =>
        new() { Id = id, Name = name, Category = category, Description = description, Letters = letters, Motion = [reveal] };

    private static TextEffectPreset Animation(string id, string name, string category, string description, params MotionTrack[] motion) =>
        new() { Id = id, Name = name, Category = category, Description = description, Motion = motion };
}
