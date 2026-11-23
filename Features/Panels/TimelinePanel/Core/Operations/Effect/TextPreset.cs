using SparkyEdit.AssetPanel;
using SparkyEdit.TextEffectsPanel;
using System;
using System.Collections.Generic;

namespace SparkyEdit.TimelinePanel.Core;

// Text Effects panel: putting a preset on text clips. The whole change is built as ONE new ClipEffects per clip out of the ordinary copy-on-write edits
// (values and keys of the Text, Opacity and Transform effects), so a preset leaves nothing behind but normal effect values: they save, undo and edit like any other.
public sealed partial class EffectOperations
{
    /// <summary>True when a clip can take a text preset: a text clip (flat 2D or in the 3D scene: the look and the keys work for both).</summary>
    public static bool CanApplyTextPreset(Clip clip) => clip.Type == ClipType.Text;

    public int ApplyTextPreset(IReadOnlyList<Clip> clips, TextEffectPreset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);

        using var _ = ChangeTracker.Track(label: preset.Name);
        int applied = 0;
        for (int i = 0; i < clips.Count; i++)
        {
            Clip clip = clips[i];
            if (clip.Track == null || clip.Track.IsLocked || !CanApplyTextPreset(clip))
                continue;

            ClipEffects? next = WithPreset(clip, preset);
            if (!Equals(next, clip.Effects))
                clip.Effects = next;
            applied++;
        }
        return applied;
    }

    private static ClipEffects? WithPreset(Clip clip, TextEffectPreset preset)
    {
        ClipEffects? effects = clip.Effects;
        EffectRef text = EffectRegistry.Text.Ref;

        // A text clip made before the Text effect existed carries its look in the asset: seed it first, so the values the preset does not name stay as they were
        if (clip.Asset is TextAsset asset)
            effects = TextStyling.Seed(asset, effects);

        if (preset.Look is { } look)
        {
            // A look that is switched off would not show: switch the Text effect back on
            if (!ClipEffects.IsEnabled(effects, text))
                effects = ClipEffects.WithEnabled(effects, text, true);

            void Set(string key, ParamValue value)
            {
                // A parameter that was animated becomes the plain value of the look (its keys would win over it otherwise)
                effects = ClipEffects.ClearKeys(effects, text, key, 0);
                effects = ClipEffects.WithValue(effects, text, key, value, Components.All, 0, Interpolation.Hold);
            }

            if (look.Color is { } color)
                Set("color", TextStyling.FromSrgb(color));
            if (look.OutlineColor is { } outlineColor)
                Set("outlineColor", TextStyling.FromSrgb(outlineColor));
            if (look.OutlineWidth is { } outlineWidth)
                Set("outlineWidth", new ParamValue(outlineWidth));
            if (look.Shadow is { } shadow)
                Set("shadow", ParamValue.Of(shadow));
            if (look.Bold is { } bold)
                Set("bold", ParamValue.Of(bold));
            if (look.Italic is { } italic)
                Set("italic", ParamValue.Of(italic));
            if (look.Size is { } size)
                Set("size", new ParamValue(size));
            if (look.Fonts != null && FirstInstalled(look.Fonts) is { } font)
                Set("font", new ParamValue(font));

            // 3D Text is an effect of its own: its values go there, not into the Text effect
            EffectRef text3d = EffectRegistry.Text3D.Ref;
            void Set3D(string key, ParamValue value)
            {
                if (!ClipEffects.IsEnabled(effects, text3d))
                    effects = ClipEffects.WithEnabled(effects, text3d, true);
                effects = ClipEffects.ClearKeys(effects, text3d, key, 0);
                effects = ClipEffects.WithValue(effects, text3d, key, value, Components.All, 0, Interpolation.Hold);
            }
            if (look.ExtrudeDepth is { } depth)
                Set3D("depth", new ParamValue(depth));
            if (look.ExtrudeColor is { } extrudeColor)
                Set3D("color", TextStyling.FromSrgb(extrudeColor));

            // 3D: the depth only shows on a text that is part of the 3D scene
            EffectRef transform = EffectRegistry.Transform.Ref;
            if (look.Mode3D is { } mode3d && EffectRegistry.FindParam("transform", "mode3d") is { } modeDef && modeDef.AppliesToClip(clip))
            {
                effects = ClipEffects.ClearKeys(effects, transform, "mode3d", 0);
                effects = ClipEffects.WithValue(effects, transform, "mode3d", ParamValue.Of(mode3d), Components.All, 0, Interpolation.Hold);
            }
            if ((look.TiltX != null || look.TiltY != null) && EffectRegistry.FindParam("transform", "rotation") is { } rotationDef && rotationDef.AppliesToClip(clip))
            {
                ParamValue now = ClipEffects.Get(effects, transform, "rotation", 0);
                effects = ClipEffects.ClearKeys(effects, transform, "rotation", 0);
                effects = ClipEffects.WithValue(effects, transform, "rotation", new ParamValue(look.TiltX ?? now.X, look.TiltY ?? now.Y, now.Z), Components.All, 0, Interpolation.Hold);
            }
        }

        if (preset.Letters is { } letters)
        {
            // How the letters arrive / leave: plain values (Letter Reveal itself is keyed by the preset's motion)
            if (!ClipEffects.IsEnabled(effects, text))
                effects = ClipEffects.WithEnabled(effects, text, true);
            foreach ((string key, double value) in new (string, double)[] { ("letterMode", (int)letters.Mode), ("letterOrder", (int)letters.Order), ("letterOverlap", letters.Overlap * 100.0) })
            {
                effects = ClipEffects.ClearKeys(effects, text, key, 0);
                effects = ClipEffects.WithValue(effects, text, key, new ParamValue(value), Components.All, 0, Interpolation.Hold);
            }
        }

        if (preset.Words is { } words)
        {
            // Word Sync: plain values too; the moments the words are said belong to the text (TextAsset.WordTimes). "Off" puts the clip back to a text that just sits there.
            if (!ClipEffects.IsEnabled(effects, text))
                effects = ClipEffects.WithEnabled(effects, text, true);
            foreach ((string key, ParamValue value) in new (string, ParamValue)[] { ("wordMode", new ParamValue((int)words.Mode)), ("wordColor", TextStyling.FromSrgb(words.Color)), ("wordStrength", new ParamValue(words.Strength)) })
            {
                effects = ClipEffects.ClearKeys(effects, text, key, 0);
                effects = ClipEffects.WithValue(effects, text, key, value, Components.All, 0, Interpolation.Hold);
            }
        }

        if (preset.Motion.Count > 0)
        {
            int letterCount = clip.Asset is TextAsset own ? CountLetters(own.Text) : 0;
            double fps = clip.Track.Timeline.FrameRate.ToFps();
            double seconds = clip.Duration / fps;
            foreach (MotionTrack track in preset.Motion)
            {
                ParamDef? def = EffectRegistry.FindParam(track.EffectId, track.Param);
                if (def == null || !def.AppliesToClip(clip) || EffectRegistry.Find(track.EffectId) is not { } effectDef || !effectDef.AppliesToClip(clip))
                    continue;

                List<Keyframe> keys = ToKeyframes(track.Build(seconds, letterCount), fps, clip.Duration, def);
                if (keys.Count == 0)
                    continue;

                var fx = new EffectRef(track.EffectId);
                // Keys that are switched off (dormant) cannot take new keys: they are dropped. A replacing preset starts from a clean parameter.
                if (!track.Merge || ClipEffects.HasDormantKeys(effects, fx, track.Param))
                    effects = ClipEffects.ClearKeys(effects, fx, track.Param, 0);
                effects = ClipEffects.WithKeysInserted(effects, fx, track.Param, keys);
            }
        }

        return effects;
    }

    /// <summary>How many letters (places in reading order, spaces included, line breaks not) a text has: what a letter reveal measures its length by.</summary>
    private static int CountLetters(string? text)
    {
        int count = 0;
        foreach (char c in text ?? string.Empty)
        {
            if (c != '\n' && c != '\r')
                count++;
        }
        return count;
    }

    /// <summary>The index in the installed fonts of the first family of the list that this machine has, or null when it has none of them.</summary>
    private static int? FirstInstalled(IReadOnlyList<string> families)
    {
        foreach (string family in families)
        {
            int index = TextFonts.IndexOf(family);
            if (index >= 0)
                return index;
        }
        return null;
    }

    /// <summary>Seconds -> clip-local frames (kept inside the clip). Keys that land on one frame keep the later one.</summary>
    internal static List<Keyframe> ToKeyframes(IReadOnlyList<MotionKey> keys, double fps, int duration, ParamDef def)
    {
        var byFrame = new SortedDictionary<int, Keyframe>();
        int last = Math.Max(0, duration - 1);
        foreach (MotionKey key in keys)
        {
            int frame = Math.Clamp((int)Math.Round(key.Seconds * fps), 0, last);
            Interpolation interpolation = def.IsInterpolable ? key.Out : Interpolation.Hold;
            byFrame[frame] = new Keyframe(frame, def.Clamp(key.Value), interpolation, interpolation != Interpolation.Hold ? key.Curve : null);
        }
        return [.. byFrame.Values];
    }
}
