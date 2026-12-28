using SparkyEdit.AssetPanel;
using SparkyEdit.EffectsPanel;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.TextEffectsPanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Linq;
using System.Collections.Generic;
using System.Numerics;

namespace SparkyEdit.TimelinePanel.Features;

public sealed class EffectCommands : IEffectCommands, ISingleton<EffectCommands>
{
    public static EffectCommands Instance { get; } = new();

    private EffectCommands() { }

    public IReadOnlyList<Clip> GetTargets()
    {
        if (TimelineContext.Instance.ActiveTimeline is not { } active)
            return [];

        // A marquee is being dragged: the clips under the band count as selected right away, not only once it is released
        if (SessionManager.Instance.Current is MarqueeDragSession { PreviewSelection: { } preview } marquee && ReferenceEquals(marquee.Timeline, active))
            return preview;

        return TimelineEditor.Clips.GetSelected();
    }

    public int PlayheadFrame =>
        TimelineContext.Instance.ActiveState is { IsScrubbing: true } state
            ? state.PlayheadFramePreview
            : TimelineContext.Instance.ActiveTimeline?.PlayheadPosition ?? 0;

    public int LocalPlayhead(IReadOnlyList<Clip> targets) => KeyAggregation.LocalTime(targets, PlayheadFrame);

    private int LocalPlayheadFor(IReadOnlyList<Clip> targets, EffectRef fx)
    {
        if (string.Equals(fx.DefId, SpeedRamp.DefId, StringComparison.Ordinal)
            && KeyAggregation.Reference(targets, PlayheadFrame) is { } r
            && SpeedRamp.TryGetActive(r, out _))
        {
            return SpeedRamp.ResolvedBaseFrameAt(r, PlayheadFrame - r.Start);
        }
        return LocalPlayhead(targets);
    }

    public void SetLocalPlayhead(IReadOnlyList<Clip> targets, int local)
    {
        int timelineFrame;
        if (!SparkyEdit.EffectControlsPanel.EffectControlsContext.Instance.FollowRampLength
            && KeyAggregation.Reference(targets, PlayheadFrame) is { } r
            && SpeedRamp.TryGetActive(r, out _))
        {
            timelineFrame = r.Start + (int)Math.Round(SpeedRamp.BaseToTimelineFrame(r, local));
        }
        else
        {
            timelineFrame = KeyAggregation.TimelineOf(targets, PlayheadFrame, local);
        }
        PlaybackManager.Instance.SetPlayheadFrame(Math.Max(0, timelineFrame));
    }

    public void SetParam(IReadOnlyList<Clip> targets, EffectRef fx, string key, ParamValue value, Components mask)
    {
        string label = EffectRegistry.FindParam(fx.DefId, key)?.Label ?? key;
        Run($"Could not change {label}", "Set " + label, () => TimelineEditor.Effects.SetParam(targets, fx, key, value, mask, LocalPlayheadFor(targets, fx)));
    }

    public void SetParams(IReadOnlyList<Clip> targets, EffectRef fx, IReadOnlyList<(string Key, ParamValue Value, Components Mask)> values, string label)
    {
        Run($"Could not change {label}", label, () =>
        {
            int local = LocalPlayheadFor(targets, fx);
            foreach ((string key, ParamValue value, Components mask) in values)
                TimelineEditor.Effects.SetParam(targets, fx, key, value, mask, local);
        });
    }

    public void SetEnabled(IReadOnlyList<Clip> targets, EffectRef fx, bool enabled)
    {
        string name = EffectRegistry.Find(fx.DefId)?.Name ?? fx.DefId;
        Run($"Could not switch {name}", (enabled ? "Enable " : "Disable ") + name, () => TimelineEditor.Effects.SetEnabled(targets, fx, enabled));
    }

    public void RemoveEffect(IReadOnlyList<Clip> targets, EffectRef fx)
    {
        string name = EffectRegistry.Find(fx.DefId)?.Name ?? fx.DefId;
        Run($"Could not remove {name}", "Remove " + name, () => TimelineEditor.Effects.RemoveEffect(targets, fx));
    }

    public void MoveEffect(IReadOnlyList<Clip> targets, EffectRef fx, int delta)
    {
        string name = EffectRegistry.Find(fx.DefId)?.Name ?? fx.DefId;
        Run($"Could not move {name}", "Move " + name, () => TimelineEditor.Effects.MoveEffect(targets, fx, delta));
    }

    public IReadOnlyList<EffectInstance> CopyEffects(IReadOnlyList<Clip> targets, IReadOnlyList<EffectRef> effects)
    {
        var result = new List<EffectInstance>(effects.Count);
        for (int i = 0; i < effects.Count; i++)
        {
            EffectRef fx = effects[i];
            EffectDef? def = EffectRegistry.Find(fx.DefId);
            if (def == null)
                continue;

            Clip? sourceClip = null;
            for (int c = 0; c < targets.Count; c++)
            {
                Clip clip = targets[c];
                if (def.IsApplied ? clip.Effects?.Has(fx) == true : def.AppliesToClip(clip))
                {
                    sourceClip = clip;
                    break;
                }
            }
            if (sourceClip == null)
                continue;

            ClipEffects? source = sourceClip.Effects;
            if (fx.DefId == EffectRegistry.Text.Id && sourceClip.Asset is SparkyEdit.AssetPanel.TextAsset textAsset)
                source = TextStyling.Seed(textAsset, source);

            result.Add(ClipEffects.FindInstance(source, fx) ?? new EffectInstance(fx, true, []));
        }
        return result;
    }

    public void PasteEffects(IReadOnlyList<Clip> targets, IReadOnlyList<EffectInstance> effects) =>
        Run("Could not paste effects", "Paste effects", () => TimelineEditor.Effects.PasteEffects(targets, effects));

    public void CutEffects(IReadOnlyList<Clip> targets, IReadOnlyList<EffectRef> effects) =>
        Run("Could not cut effects", "Cut effects", () => TimelineEditor.Effects.RemoveOrResetEffects(
            targets,
            effects,
            effects.Count == 1 ? "Cut " + (EffectRegistry.Find(effects[0].DefId)?.Name ?? effects[0].DefId) : $"Cut {effects.Count} effects"));

    public void DeleteEffects(IReadOnlyList<Clip> targets, IReadOnlyList<EffectRef> effects) =>
        Run("Could not delete effects", "Delete effects", () => TimelineEditor.Effects.RemoveOrResetEffects(
            targets,
            effects,
            effects.Count == 1 ? "Delete " + (EffectRegistry.Find(effects[0].DefId)?.Name ?? effects[0].DefId) : $"Delete {effects.Count} effects"));

    public void SetTemplate(IReadOnlyList<Clip> targets, int? templateClipId) =>
        Run("Could not set template", templateClipId == null ? "Clear Template" : "Set Template", () => TimelineEditor.Effects.SetTemplate(targets, templateClipId));

    public void SelectTemplateClip(int clipId)
    {
        if (TimelineContext.Instance.ActiveTimeline is not { } tl)
            return;
        foreach (Clip c in tl.Clips)
        {
            if (c.Id == clipId && c.Type == ClipType.Template)
            {
                TimelineEditor.Clips.Deselect();
                TimelineEditor.Clips.Select([new SelectClip(c, ClipSelectType.Full)]);
                return;
            }
        }
    }

    // ------------------------------------------------------------------ the Effects panel: putting an effect on clips

    /// <summary>
    /// Puts an effect of the Effects panel on the selected clips, as one undo step. Effects run on video, image and text clips (2D or 3D) (see <see cref="EffectOperations.CanApply"/>): others in the selection
    /// are left out, and when no clip of the selection can take it nothing happens and the reason goes to the log (the playhead buzzes).
    /// </summary>
    public void Apply(ShaderEffectDefinition effect)
    {
        Run("Could not apply effect", "Add " + effect.Name, () => ApplyToClips(effect, TimelineEditor.Clips.GetSelected()));
    }

    /// <summary>
    /// An effect card was dropped on <paramref name="clip"/>. When the clip is part of a multiple selection the whole selection gets the effect, so "select the clips, drag onto one of them" works too.
    /// </summary>
    public void ApplyToClip(ShaderEffectDefinition effect, Clip clip)
    {
        Run("Could not apply effect", "Add " + effect.Name, () =>
        {
            IReadOnlyList<Clip> selected = TimelineEditor.Clips.GetSelected();
            ApplyToClips(effect, clip.SelectType != ClipSelectType.None && selected.Count > 1 ? selected : new List<Clip> { clip });
        });
    }

    /// <summary>What the Effects panel says about the current selection (empty when it can take the effect), so Apply can stay off with a reason.</summary>
    public static string WhyNotApplicable(IReadOnlyList<Clip> clips, ShaderEffectDefinition? effect)
    {
        if (clips.Count == 0)
            return "Select a clip to apply an effect to.";
        if (!clips.Any(c => EffectOperations.CanApply(c, effect)))
            return effect is { IsAudio: true } ? "Audio effects work on audio clips and adjustment layers." : effect is { IsReverse: true } ? "Reverse Playback works on video, audio and sequence clips." : effect is { IsSpeedRamp: true } ? "Speed Ramp works on video, audio and sequence clips and on adjustment layers." : effect is { IsSmoothFrames: true } ? "Smooth Frames works on video, sequence and adjustment layer clips." : effect is { IsPosterizeTime: true } ? "Posterize Time works on video, sequence and adjustment layer clips." : effect is { IsLink: true } ? "Link works on video, image, text, particle and sequence clips, adjustment layers, 3D cubes and spheres and imported 3D models." : effect is { IsPhysics: true } ? "Physics works on video, image, text and sequence clips, 3D cubes and spheres and imported 3D models." : effect is { WorksOnObjects: true } ? "This effect works on video, image, text and sequence clips, 3D cubes and spheres, imported 3D models and adjustment layers." : "Effects work on video, image, text and sequence clips, 3D objects and adjustment layers.";
        bool again = effect is { SingleInstance: false }; // a copy of an effect the clip carries already is allowed unless the effect's file says "singleInstance"
        if (effect != null && !again && clips.Where(c => EffectOperations.CanApply(c, effect)).All(c => ClipEffects.HasEffect(c.Effects, effect.DefId)))
            return "The selected clips have this effect already (it can be on a clip only once).";
        if (clips.Where(c => EffectOperations.CanApply(c, effect)).All(c => EffectLibrary.IsFull(c, effect) && (effect == null || again || !ClipEffects.HasEffect(c.Effects, effect.DefId))))
            return effect is { IsAudio: true }
                ? $"A clip can carry at most {ShaderEffectDefinition.MaxAudioChain} audio effects."
                : $"A clip can carry at most {ShaderEffectDefinition.MaxChain} picture effects.";
        return string.Empty;
    }

    private static void ApplyToClips(ShaderEffectDefinition effect, IReadOnlyList<Clip> clips)
    {
        string why = WhyNotApplicable(clips, effect);
        if (why.Length > 0)
            throw new InvalidOperationException(why);

        // The same copy number on every clip, so the section of the Effect Controls panel lines up when several clips are selected
        int instance = 0;
        if (!effect.SingleInstance)
        {
            foreach (Clip clip in clips)
            {
                if (EffectOperations.CanApply(clip, effect) && !EffectLibrary.IsFull(clip, effect))
                    instance = Math.Max(instance, EffectLibrary.NextFreeInstance(clip, effect.DefId));
            }
        }
        TimelineEditor.Effects.AddEffect(clips, new EffectRef(effect.DefId, instance));
    }

    // ------------------------------------------------------------------ the Text Effects panel: putting a preset on text clips

    /// <summary>Puts a preset of the Text Effects panel (a look and / or a motion) on the selected text clips, as one undo step. Other clips of the selection are left alone.</summary>
    public void ApplyTextPreset(TextEffectPreset preset)
    {
        Run("Could not apply text effect", preset.Name, () =>
        {
            IReadOnlyList<Clip> clips = TimelineEditor.Clips.GetSelected();
            string why = WhyNotApplicableText(clips);
            if (why.Length > 0)
                throw new InvalidOperationException(why);

            TimelineEditor.Effects.ApplyTextPreset(clips, preset);
        });
    }

    /// <summary>
    /// A text effect card was dropped on <paramref name="clip"/>. When the clip is part of a multiple selection the whole selection gets the preset (like Apply), otherwise only that clip.
    /// </summary>
    public void ApplyTextPresetToClip(TextEffectPreset preset, Clip clip)
    {
        Run("Could not apply text effect", preset.Name, () =>
        {
            IReadOnlyList<Clip> selected = TimelineEditor.Clips.GetSelected();
            IReadOnlyList<Clip> targets = clip.SelectType != ClipSelectType.None && selected.Count > 1 ? selected : new List<Clip> { clip };
            string why = WhyNotApplicableText(targets);
            if (why.Length > 0)
                throw new InvalidOperationException(why);

            TimelineEditor.Effects.ApplyTextPreset(targets, preset);
        });
    }

    /// <summary>What the Text Effects panel says about the current selection (empty when a preset can be applied), so Apply can stay off with a reason.</summary>
    public static string WhyNotApplicableText(IReadOnlyList<Clip> clips)
    {
        if (clips.Count == 0)
            return "Select a text clip to apply a text effect to.";
        if (!clips.Any(c => EffectOperations.CanApplyTextPreset(c) && c.Track is { IsLocked: false }))
            return clips.Any(EffectOperations.CanApplyTextPreset) ? "The track of the selected text is locked." : "Text effects work on text clips.";
        return string.Empty;
    }

    private static string ParamLabel(EffectRef fx, string key) =>
        EffectData.FindCurveControlByAnchor(fx.DefId, key)?.Label
        ?? EffectRegistry.FindParam(fx.DefId, key)?.Label
        ?? key;

    public void ResetParam(IReadOnlyList<Clip> targets, EffectRef fx, string key)
    {
        string label = ParamLabel(fx, key);
        Run($"Could not reset {label}", "Reset " + label, () => TimelineEditor.Effects.ResetParam(targets, fx, key, LocalPlayheadFor(targets, fx)));
    }

    public void ResetEffect(IReadOnlyList<Clip> targets, EffectRef fx)
    {
        string name = EffectRegistry.Find(fx.DefId)?.Name ?? fx.DefId;
        Run($"Could not reset {name}", "Reset " + name, () => TimelineEditor.Effects.ResetEffect(targets, fx, LocalPlayheadFor(targets, fx)));
    }

    public void ClearKeyframes(IReadOnlyList<Clip> targets, EffectRef? fx, string? key)
    {
        string what = key != null && fx is { } f1 ? ParamLabel(f1, key)
            : fx is { } f2 ? EffectRegistry.Find(f2.DefId)?.Name ?? f2.DefId
            : "all effects";
        Run($"Could not delete keyframes of {what}", "Delete keyframes of " + what,
            () => TimelineEditor.Effects.ClearKeyframes(targets, fx, key, fx is { } f3 ? LocalPlayheadFor(targets, f3) : LocalPlayhead(targets)));
    }

    public void SetAnimated(IReadOnlyList<Clip> targets, EffectRef fx, string key, bool animated)
    {
        string label = ParamLabel(fx, key);
        Run($"Could not animate {label}", (animated ? "Animate " : "Stop animating ") + label,
            () => TimelineEditor.Effects.SetAnimated(targets, fx, key, animated, LocalPlayheadFor(targets, fx)));
    }

    public void ToggleKeyframe(IReadOnlyList<Clip> targets, EffectRef fx, string key)
    {
        string label = ParamLabel(fx, key);
        Run($"Could not change keyframe of {label}", "Keyframe " + label,
            () => TimelineEditor.Effects.ToggleKeyframe(targets, fx, key, LocalPlayheadFor(targets, fx)));
    }

    public void AddKeyframe(IReadOnlyList<Clip> targets, EffectRef fx, string key)
    {
        string label = ParamLabel(fx, key);
        Run($"Could not add keyframe to {label}", "Keyframe " + label,
            () => TimelineEditor.Effects.AddKeyframe(targets, fx, key, LocalPlayheadFor(targets, fx)));
    }

    public void DeleteKeyframesAtPlayhead(IReadOnlyList<Clip> targets) =>
        Run("Could not delete keyframes", "Delete keyframes at playhead",
            () => TimelineEditor.Effects.DeleteKeyframesAt(targets, LocalPlayhead(targets)));

    public void AddKeyframesToAnimated(IReadOnlyList<Clip> targets) =>
        Run("Could not add keyframes", "Keyframe all animated",
            () => TimelineEditor.Effects.AddKeyframesToAnimated(targets, LocalPlayhead(targets)));

    private static int? NearestSpeedRampTimelineFrame(IReadOnlyList<Clip> targets, Clip reference, EffectRef fx, string key, int timelineLocal, bool forward)
    {
        List<Clip> voters = KeyAggregation.Voters(targets, fx, out _);
        IReadOnlyList<Keyframe> keys = KeyAggregation.Aggregate(voters, fx, key);
        int? best = null;
        for (int i = 0; i < keys.Count; i++)
        {
            int tf = (int)Math.Round(SpeedRamp.BaseToTimelineFrame(reference, keys[i].Frame));
            if (forward ? tf > timelineLocal : tf < timelineLocal)
            {
                if (best == null || (forward ? tf < best : tf > best))
                    best = tf;
            }
        }
        return best;
    }

    public void GoToKeyframe(IReadOnlyList<Clip> targets, EffectRef fx, string key, bool forward)
    {
        if (string.Equals(fx.DefId, SpeedRamp.DefId, StringComparison.Ordinal)
            && KeyAggregation.Reference(targets, PlayheadFrame) is { } r
            && SpeedRamp.TryGetActive(r, out _))
        {
            if (NearestSpeedRampTimelineFrame(targets, r, fx, key, PlayheadFrame - r.Start, forward) is { } tf)
                PlaybackManager.Instance.SetPlayheadFrame(Math.Max(0, r.Start + tf));
            return;
        }

        if (KeyAggregation.NearestKey(targets, fx, key, LocalPlayheadFor(targets, fx), forward) is { } t)
            SetLocalPlayhead(targets, t);
    }

    public void GoToAnyKeyframe(IReadOnlyList<Clip> targets, bool forward)
    {
        if (targets.Count == 0 || KeyAggregation.Reference(targets, PlayheadFrame) is not { } reference)
            return;

        int timelineLocal = PlayheadFrame - reference.Start;
        bool hasRamp = SpeedRamp.TryGetActive(reference, out _);
        int? best = null;

        void Consider(EffectRef fx, string key, bool isRamp)
        {
            int? timelineFrame = isRamp && hasRamp
                ? NearestSpeedRampTimelineFrame(targets, reference, fx, key, timelineLocal, forward)
                : KeyAggregation.NearestKey(targets, fx, key, timelineLocal, forward);
            if (timelineFrame is not { } tf)
                return;
            if (best == null || (forward ? tf < best : tf > best))
                best = tf;
        }

        foreach (EffectDef def in EffectRegistry.All.Concat(EffectLibrary.AppliedTo(targets)))
        {
            bool isRamp = string.Equals(def.Ref.DefId, SpeedRamp.DefId, StringComparison.Ordinal);
            if (def.Library is { Controls.Count: > 0 } lib)
            {
                foreach (EffectControl control in lib.Controls)
                {
                    string ctrlKey = control.IsCurve ? EffectData.ControlKey(control) : control.Param;
                    if (!string.IsNullOrEmpty(ctrlKey))
                        Consider(def.Ref, ctrlKey, isRamp);
                }
            }
            foreach (ParamDef param in def.Params)
            {
                if (!param.PanelHidden)
                    Consider(def.Ref, param.Key, isRamp);
            }
        }

        if (best is { } target)
            PlaybackManager.Instance.SetPlayheadFrame(Math.Max(0, reference.Start + target));
    }

    public void SetPlayhead(int frame) => PlaybackManager.Instance.SetPlayheadFrame(Math.Max(0, frame));

    public void ToggleKeyframeAt(IReadOnlyList<Clip> targets, EffectRef fx, string key, int localFrame)
    {
        string label = ParamLabel(fx, key);
        Run($"Could not add keyframe to {label}", "Keyframe " + label,
            () => TimelineEditor.Effects.ToggleKeyframe(targets, fx, key, localFrame));
    }

    public void MoveKeys(IReadOnlyList<Clip> targets, IReadOnlyList<KeyRef> keys, int delta) =>
        Run("Could not move keyframes", "Move keyframes", () => TimelineEditor.Effects.MoveKeys(targets, keys, delta));

    public void DeleteKeys(IReadOnlyList<Clip> targets, IReadOnlyList<KeyRef> keys) =>
        Run("Could not delete keyframes", "Delete keyframes", () => TimelineEditor.Effects.DeleteKeys(targets, keys));

    public void SetKeyInterpolation(IReadOnlyList<Clip> targets, IReadOnlyList<KeyRef> keys, Interpolation interpolation) =>
        Run("Could not change keyframes", "Change keyframes", () => TimelineEditor.Effects.SetKeyInterpolation(targets, keys, interpolation));

    public void EditKey(IReadOnlyList<Clip> targets, KeyRef key, ParamValue value, Components mask, int delta)
    {
        if (mask == Components.None && delta == 0)
            return;
        Run("Could not edit the keyframe", "Edit keyframe", () =>
        {
            // Value first (at the key's current frame), then the move: both inside this one undo step
            if (mask != Components.None)
                TimelineEditor.Effects.SetKeyValue(targets, key, value, mask);
            if (delta != 0)
                TimelineEditor.Effects.MoveKeys(targets, [key], delta);
        });
    }

    public void SetKeySpeedCurve(IReadOnlyList<Clip> targets, IReadOnlyList<KeyRef> keys, SpeedCurve? curve) =>
        Run("Could not change the speed curve", "Speed curve", () => TimelineEditor.Effects.SetKeySpeedCurve(targets, keys, curve));

    public IReadOnlyList<KeyCopy> CopyKeys(IReadOnlyList<Clip> targets, IReadOnlyList<KeyRef> keys) => KeyAggregation.CopyKeys(targets, keys);

    public void DuplicateKeys(IReadOnlyList<Clip> targets, IReadOnlyList<KeyRef> keys, int delta)
    {
        if (delta == 0)
            return;
        Run("Could not duplicate keyframes", "Duplicate keyframes", () => TimelineEditor.Effects.DuplicateKeys(targets, keys, delta));
    }

    public void PasteKeys(IReadOnlyList<Clip> targets, IReadOnlyList<KeyCopy> keys, int shift) =>
        Run("Could not paste keyframes", "Paste keyframes", () => TimelineEditor.Effects.InsertKeys(targets, keys, shift));

    public void SetFxEnabled(IReadOnlyList<Clip> targets, bool enabled) =>
        Run("Could not toggle effects", "Toggle Effects", () => TimelineEditor.Clips.SetFxEnabled(targets, enabled));

    public void BeginScrub(IReadOnlyList<Clip> targets, EffectRef fx, string key)
    {
        if (EffectRegistry.FindParam(fx.DefId, key) == null || targets.Count == 0)
            return;

        // Targets are captured NOW: a selection change mid-drag does not retarget the drag
        SessionManager.Instance.Start(new EffectScrubSession([.. targets], fx, key, default, Components.None));
    }

    public void UpdateScrub(ParamValue preview, Components mask)
    {
        if (SessionManager.Instance.Current is EffectScrubSession session)
            SessionManager.Instance.Update(session with { Preview = preview, Mask = mask });
    }

    public void UpdateScrubPerClip(IReadOnlyDictionary<int, ParamValue> values, ParamValue shown, Components mask, ScrubCompanion? companion = null, IReadOnlyList<ScrubCompanion>? extras = null)
    {
        if (SessionManager.Instance.Current is EffectScrubSession session)
            SessionManager.Instance.Update(session with { Preview = shown, Mask = mask, PerClip = values, Companion = companion, Extras = extras });
    }

    public void UpdateScrubSpread(int component, double shared, double step, double? sizeGap = null)
    {
        if (SessionManager.Instance.Current is not EffectScrubSession session
            || EffectRegistry.FindParam(session.Effect.DefId, session.ParamKey) is not { } param)
            return;

        // The model is untouched while the drag runs, so every clip is measured from where it was at the press
        Dictionary<int, ParamValue> values = ParamSpread.Values(
            session.Clips, session.Effect, param, component, shared, step, clip => LocalPlayhead([clip]),
            sizeGap, clip => ScreenExtent(clip, component, LocalPlayhead([clip])));
        if (values.Count == 0)
            return;

        // The panel shows the first clip above the bottom one: the one that moves by exactly one step
        Dictionary<int, int> ranks = ParamSpread.TrackRanks(session.Clips, session.Effect);
        ParamValue shown = values.OrderBy(v => ranks[v.Key] == 1 ? 0 : 1).ThenBy(v => v.Key).First().Value;
        UpdateScrubPerClip(values, shown, ComponentsInfo.FromIndex(component));
    }

    /// <summary>
    /// How big the clip's picture is on screen along one Position axis (0 = X, 1 = Y), in Position units (100 = one canvas width / height):
    /// the extent of its box after Scale and Rotation, as the viewer draws it. Anything that is not a flat picture axis (Z) has no size here.
    /// </summary>
    private static double ScreenExtent(Clip clip, int component, int localFrame)
    {
        if (component > 1 || clip.Asset == null || clip.Track?.Timeline is not { } timeline)
            return 0.0;

        int cw = Math.Max(1, timeline.Width), ch = Math.Max(1, timeline.Height);
        double cWorldH = ScenePolicy.CanvasWorldHeight, cWorldW = cWorldH * cw / ch;
        (int sw, int sh) = SceneBuilder.SourceSize(clip.Asset);
        if (sw <= 0 || sh <= 0)
            (sw, sh) = (cw, ch);

        (double lw, double lh) = SceneBuilder.LayerWorldSizeOf(clip.Asset, sw, sh, cw, ch, cWorldW, cWorldH);
        int frame = Math.Clamp(localFrame, 0, Math.Max(0, clip.Duration - 1));
        Matrix4x4 m = SceneBuilder.ClipMatrix(clip, frame, lw, lh, cWorldW, cWorldH, null, applyPin: false, bakeRotation: false, flat: !RenderMode.IsThreeD(clip, frame));

        float min = float.MaxValue, max = float.MinValue;
        foreach ((float x, float y) in new[] { (-0.5f, -0.5f), (0.5f, -0.5f), (0.5f, 0.5f), (-0.5f, 0.5f) })
        {
            Vector3 p = Vector3.Transform(new Vector3(x, y, 0f), m);
            float v = component == 0 ? p.X : p.Y;
            min = Math.Min(min, v);
            max = Math.Max(max, v);
        }

        double perUnit = ScenePolicy.PositionPercentOfCanvas / 100.0 * (component == 0 ? cWorldW : cWorldH);
        return perUnit > 0.0 ? (max - min) / perUnit : 0.0;
    }

    public void EndScrub(bool commit)
    {
        if (SessionManager.Instance.Current is not EffectScrubSession session)
            return;

        if (!commit || session.Mask == Components.None)
        {
            SessionManager.Instance.Cancel();
            return;
        }

        // Write first, THEN end the session, so a viewer reading the session never flashes the old value in between
        try
        {
            if (session.PerClip == null && session.Companion == null && session.Extras == null)
            {
                SetParam(session.Clips, session.Effect, session.ParamKey, session.Preview, session.Mask);
            }
            else
            {
                // Every clip gets its own value (and, in the viewer's Group mode, its own companion value too), all inside ONE undo step
                string label = EffectRegistry.FindParam(session.Effect.DefId, session.ParamKey)?.Label ?? session.ParamKey;
                Run($"Could not change {label}", "Set " + label, () =>
                {
                    foreach (Clip clip in session.Clips)
                    {
                        int local = LocalPlayheadFor([clip], session.Effect);
                        if (session.PerClip == null)
                            TimelineEditor.Effects.SetParam([clip], session.Effect, session.ParamKey, session.Preview, session.Mask, local);
                        else if (session.PerClip.TryGetValue(clip.Id, out ParamValue value))
                            TimelineEditor.Effects.SetParam([clip], session.Effect, session.ParamKey, value, session.Mask, local);

                        if (session.Companion is { } companion && companion.Values.TryGetValue(clip.Id, out ParamValue companionValue))
                            TimelineEditor.Effects.SetParam([clip], session.Effect, companion.Key, companionValue, companion.Mask, local);

                        if (session.Extras != null)
                        {
                            foreach (ScrubCompanion extra in session.Extras)
                            {
                                if (extra.Values.TryGetValue(clip.Id, out ParamValue extraValue))
                                    TimelineEditor.Effects.SetParam([clip], session.Effect, extra.Key, extraValue, extra.Mask, local);
                            }
                        }
                    }
                });
            }
        }
        finally
        {
            SessionManager.Instance.End();
        }
    }

    private static void Run(string errorTitle, string historyLabel, Action action)
    {
        try
        {
            using var _ = ChangeTracker.Track(label: historyLabel);
            action();
        }
        catch (Exception ex)
        {
            CommandFailure.Report(errorTitle, ex);
        }
    }
}
