namespace SparkyEdit.AssetPanel;

using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Runtime.CompilerServices;

/// <summary>
/// How a text clip looks at one frame. The look (font, size, colours ...) is the Text effect of the clip, keyframable like any effect (dropdowns and switches with hold keys only);
/// the text itself belongs to the asset. A text clip is SEEDED with its asset's look when it is placed or loaded (<see cref="Seed"/>), so the effect is the one source of the look
/// and texts made before the effect existed look as they did.
/// </summary>
public static class TextStyling
{
    // The styled copy last handed out for each clip: the same look at the next call gives the SAME object back (the viewers ask many times a second, and a new
    // object means a new picture key to work out). Weak, so a deleted clip takes its copy with it.
    private static readonly ConditionalWeakTable<Clip, TextAsset> s_last = new();

    private static readonly string[] Keys = ["font", "size", "lineSpacing", "bold", "italic", "shadow", "align", "color", "outlineWidth", "outlineColor",
        "shadowColor", "shadowOpacity", "shadowX", "shadowY", "shadowBlur", "shadowSpread",
        "background", "bgColor", "bgOpacity", "bgExpand", "bgRadius", "bgSmooth"];

    /// <summary>The 3D Text effect at this frame: how deep the solid is (0 = none, also when the effect is off) and the colour of its body.</summary>
    private static (double Depth, uint Color) Extrusion(Clip clip, int localFrame)
    {
        EffectRef fx = EffectRegistry.Text3D.Ref;
        ClipEffects? effects = clip.Effects;
        if (!clip.FxEnabled || effects == null || !ClipEffects.HasEffect(effects, fx.DefId) || !ClipEffects.IsEnabled(effects, fx))
            return (0.0, 0xFF3C4468);

        EffectScrubSession? scrub = ScrubOf(clip, fx);
        ParamValue V(string key) => WithScrub(scrub, clip, fx, key, ClipEffects.Get(effects, fx, key, localFrame));
        return (Math.Clamp(V("depth").X, 0, 500), ToSrgb(V("color")));
    }

    /// <summary>
    /// The text to draw for <paramref name="clip"/> at <paramref name="localFrame"/> (frame - clip.Start): the asset itself when the clip has no Text effect (or it is switched off),
    /// otherwise a copy of it with the values of the Text effect at that frame (never part of the project, only what the renderer is handed).
    /// </summary>
    public static TextAsset Resolve(TextAsset asset, Clip clip, int localFrame)
    {
        ClipEffects? effects = clip.Effects;
        EffectRef fx = EffectRegistry.Text.Ref;
        if (!clip.FxEnabled)
            return asset;

        // The 3D Text effect (a separate effect): a text with depth needs the full look even when it has no Text effect of its own
        (double extrudeDepth, uint extrudeColor) = Extrusion(clip, localFrame);
        bool extruded = extrudeDepth > 0;

        if (effects == null || !ClipEffects.HasEffect(effects, fx.DefId))
        {
            // A text with the standard look has no Text effect at all (values equal to the defaults are not stored), yet a text transition (Typewriter, Letters Rise ...) still has to
            // animate its letters: while one plays, the look is the asset's own (what Seed would store) and the transition adds the letter values on top
            if (!TextTransitions.IsPlaying(clip, localFrame) && ScrubOf(clip, fx) == null && !extruded)
                return asset;
            effects = Seed(asset, effects);
        }
        else if (!ClipEffects.IsEnabled(effects, fx))
        {
            if (!extruded)
                return asset;
            effects = Seed(asset, null); // the Text effect is switched off: the look is the asset's own, the depth still shows
        }

        EffectScrubSession? scrub = ScrubOf(clip, fx);
        ParamValue V(string key) => WithScrub(scrub, clip, fx, key, TextTransitions.Overlay(clip, fx, key, localFrame, ClipEffects.Get(effects, fx, key, localFrame))); // a text transition of the clip plays on top (letter reveal ...); a value being dragged in the Effect Controls (or the colour window) shows live

        string family = ClipEffects.IsOverridden(effects, fx, "font") ? TextFonts.NameAt((int)Math.Round(V("font").X), asset.FontFamily) : asset.FontFamily;
        double size = V("size").X, spacing = V("lineSpacing").X, outlineWidth = V("outlineWidth").X;
        bool bold = V("bold").AsBool, italic = V("italic").AsBool, shadow = V("shadow").AsBool;
        // All Caps only changes what is DRAWN (letter for letter, so the length, the looks of the parts and the word times stay valid); the asset keeps the words as they were typed
        string shown = V("allCaps").AsBool ? Capitals(asset.Text) : asset.Text;
        var align = (TextAlign)Math.Clamp((int)Math.Round(V("align").X), 0, 2);
        uint color = ToSrgb(V("color")), outlineColor = ToSrgb(V("outlineColor"));
        uint shadowColor = ToSrgb(V("shadowColor"));
        double shadowOpacity = Math.Clamp(V("shadowOpacity").X / 100.0, 0, 1), shadowX = Math.Clamp(V("shadowX").X, -500, 500), shadowY = Math.Clamp(V("shadowY").X, -500, 500);
        double shadowBlur = Math.Clamp(V("shadowBlur").X, 0, 40), shadowSpread = Math.Clamp(V("shadowSpread").X, 0, 100);
        bool background = V("background").AsBool;
        uint bgColor = ToSrgb(V("bgColor"));
        double bgOpacity = Math.Clamp(V("bgOpacity").X / 100.0, 0, 1), bgExpand = Math.Clamp(V("bgExpand").X, 0, 300), bgRadius = Math.Clamp(V("bgRadius").X, 0, 300), bgSmooth = Math.Clamp(V("bgSmooth").X, 0, 50);
        LetterAnimation letters = LetterAnimation.Create(
            (LetterMode)Math.Clamp((int)Math.Round(V("letterMode").X), 0, (int)LetterMode.Flap),
            V("letterProgress").X / 100.0,
            (LetterOrder)Math.Clamp((int)Math.Round(V("letterOrder").X), 0, (int)LetterOrder.WordsRandom),
            V("letterOverlap").X / 100.0);

        // Word Sync: which word is being said at this frame (the times of the words are the asset's; a text without them spreads its words over the clip)
        var wordMode = (WordSyncMode)Math.Clamp((int)Math.Round(V("wordMode").X), 0, (int)WordSyncMode.Reveal);
        WordSyncState words = default;
        if (wordMode != WordSyncMode.Off)
        {
            double fps = clip.Track?.Timeline.FrameRate.ToFps() ?? 30.0;
            words = TextWords.StateAt(asset, localFrame / fps, clip.Duration / fps, wordMode, ToSrgb(V("wordColor")), V("wordStrength").X);
        }

        if (s_last.TryGetValue(clip, out TextAsset? last) && last.Id == asset.Id && last.Text == shown && last.Caret == asset.Caret && last.SelectionAnchor == asset.SelectionAnchor
            && last.FontFamily == family && last.FontSize == Math.Clamp(size, 4, 1000) && last.LineSpacing == Math.Clamp(spacing, 0.5, 4) && last.Bold == bold && last.Italic == italic
            && last.Shadow == shadow && last.Align == align && last.Color == color && last.OutlineWidth == Math.Clamp(outlineWidth, 0, 100) && last.OutlineColor == outlineColor && last.Letters == letters && last.ExtrudeDepth == extrudeDepth && last.ExtrudeColor == extrudeColor && ReferenceEquals(last.BaseSpans, asset.Spans) && last.WordSync == words && ReferenceEquals(last.WordTimes, asset.WordTimes) && last.HoldStart == asset.HoldStart && last.HoldEnd == asset.HoldEnd
            && last.ShadowColor == shadowColor && last.ShadowOpacity == shadowOpacity && last.ShadowOffsetX == shadowX && last.ShadowOffsetY == shadowY && last.ShadowBlur == shadowBlur && last.ShadowSpread == shadowSpread
            && last.Background == background && last.BackgroundColor == bgColor && last.BackgroundOpacity == bgOpacity && last.BackgroundExpand == bgExpand && last.BackgroundRadius == bgRadius && last.BackgroundSmoothness == bgSmooth)
            return last;

        TextAsset made = new TextAsset
        {
            Id = asset.Id,
            Name = asset.Name,
            Text = shown,
            // A family this machine does not have cannot be seeded (no index): the asset's own name stays
            FontFamily = family,
            FontSize = size,
            LineSpacing = spacing,
            Bold = bold,
            Italic = italic,
            Shadow = shadow,
            ShadowColor = shadowColor,
            ShadowOpacity = shadowOpacity,
            ShadowOffsetX = shadowX,
            ShadowOffsetY = shadowY,
            ShadowBlur = shadowBlur,
            ShadowSpread = shadowSpread,
            Background = background,
            BackgroundColor = bgColor,
            BackgroundOpacity = bgOpacity,
            BackgroundExpand = bgExpand,
            BackgroundRadius = bgRadius,
            BackgroundSmoothness = bgSmooth,
            Align = align,
            Color = color,
            OutlineWidth = outlineWidth,
            OutlineColor = outlineColor,
            Letters = letters,
            WordSync = words,
            WordTimes = asset.WordTimes,
            ExtrudeDepth = extrudeDepth,
            ExtrudeColor = extrudeColor,
            Caret = asset.Caret,
            SelectionAnchor = asset.SelectionAnchor,
        };
        made.SetHold(asset.HoldStart, asset.HoldEnd);
        made.CopySpansFrom(asset); // looks of parts of the text belong to the asset: they go on top of whatever the Text effect says
        made.ShowSpans(TextWords.Tinted(asset.Spans, asset.Text, words)); // Word Sync's highlight colour goes on top of those (the asset's own spans stay as they are)
        s_last.AddOrUpdate(clip, made);
        return made;
    }

    /// <summary>Every letter as a capital, one letter for one letter (a plain <c>ToUpper</c> would turn "ß" into "SS" and shift every index after it).</summary>
    private static string Capitals(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return text ?? string.Empty;
        return string.Create(text.Length, text, static (span, source) =>
        {
            for (int i = 0; i < source.Length; i++)
                span[i] = char.ToUpperInvariant(source[i]);
        });
    }

    /// <summary>
    /// The effects with the asset's current look stored in the Text effect. Unchanged when the clip already has a Text effect. Values equal to the parameter defaults are not stored
    /// (they are the defaults), so a text with the standard look stays free of effects.
    /// </summary>
    public static ClipEffects? Seed(TextAsset asset, ClipEffects? effects)
    {
        EffectRef fx = EffectRegistry.Text.Ref;
        if (ClipEffects.HasEffect(effects, fx.DefId))
            return effects;

        int font = TextFonts.IndexOf(asset.FontFamily);
        foreach (string key in Keys)
        {
            ParamValue? value = key switch
            {
                "font" => font >= 0 ? new ParamValue(font) : null,
                "size" => new ParamValue(asset.FontSize),
                "lineSpacing" => new ParamValue(asset.LineSpacing),
                "bold" => ParamValue.Of(asset.Bold),
                "italic" => ParamValue.Of(asset.Italic),
                "shadow" => ParamValue.Of(asset.Shadow),
                "align" => new ParamValue((int)asset.Align),
                "color" => FromSrgb(asset.Color),
                "outlineWidth" => new ParamValue(asset.OutlineWidth),
                "outlineColor" => FromSrgb(asset.OutlineColor),
                // The drop shadow of the asset too, so a text that is seeded (a transition plays on it) keeps its own shadow instead of the parameter defaults
                "shadowColor" => FromSrgb(asset.ShadowColor),
                "shadowOpacity" => new ParamValue(asset.ShadowOpacity * 100.0),
                "shadowX" => new ParamValue(asset.ShadowOffsetX),
                "shadowY" => new ParamValue(asset.ShadowOffsetY),
                "shadowBlur" => new ParamValue(asset.ShadowBlur),
                "shadowSpread" => new ParamValue(asset.ShadowSpread),
                "background" => ParamValue.Of(asset.Background),
                "bgColor" => FromSrgb(asset.BackgroundColor),
                "bgOpacity" => new ParamValue(asset.BackgroundOpacity * 100.0),
                "bgExpand" => new ParamValue(asset.BackgroundExpand),
                "bgRadius" => new ParamValue(asset.BackgroundRadius),
                _ => new ParamValue(asset.BackgroundSmoothness),
            };
            if (value is { } v)
                effects = ClipEffects.WithValue(effects, fx, key, v, Components.All, 0, Interpolation.Hold);
        }
        return effects;
    }

    /// <summary>The Effect Controls drag in progress when it edits the Text effect of this clip (nothing is written to the clip until it ends), otherwise null.</summary>
    private static EffectScrubSession? ScrubOf(Clip clip, EffectRef fx)
    {
        if (SessionManager.Instance.Current is not EffectScrubSession s || s.Mask == Components.None || s.Effect != fx)
            return null;
        foreach (Clip c in s.Clips)
        {
            if (c.Id == clip.Id)
                return s;
        }
        return null;
    }

    /// <summary>The value with the dragged one substituted when <paramref name="key"/> is the parameter being dragged.</summary>
    private static ParamValue WithScrub(EffectScrubSession? scrub, Clip clip, EffectRef fx, string key, ParamValue value)
    {
        if (scrub == null || scrub.ParamKey != key)
            return value;
        ParamValue preview = scrub.Preview;
        if (scrub.PerClip != null && !scrub.PerClip.TryGetValue(clip.Id, out preview))
            return value;
        value = value.With(preview, scrub.Mask);
        ParamDef? def = EffectRegistry.FindParam(fx.DefId, key);
        return def != null ? def.Clamp(value) : value;
    }

    /// <summary>A colour parameter (linear light, R G B A) as sRGB 0xAARRGGBB.</summary>
    public static uint ToSrgb(ParamValue linear)
    {
        uint a = (uint)Math.Round(Math.Clamp(linear.W, 0.0, 1.0) * 255.0);
        return (a << 24) | (ToSrgbChannel(linear.X) << 16) | (ToSrgbChannel(linear.Y) << 8) | ToSrgbChannel(linear.Z);
    }

    /// <summary>sRGB 0xAARRGGBB as a colour parameter (linear light, R G B A).</summary>
    public static ParamValue FromSrgb(uint argb) =>
        new(ToLinear((argb >> 16) & 0xFF), ToLinear((argb >> 8) & 0xFF), ToLinear(argb & 0xFF), ((argb >> 24) & 0xFF) / 255.0);

    private static uint ToSrgbChannel(double linear)
    {
        double l = Math.Clamp(linear, 0.0, 1.0);
        double s = l <= 0.0031308 ? l * 12.92 : (1.055 * Math.Pow(l, 1.0 / 2.4)) - 0.055;
        return (uint)Math.Round(Math.Clamp(s, 0.0, 1.0) * 255.0);
    }

    private static double ToLinear(uint channel)
    {
        double s = channel / 255.0;
        return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
    }
}
