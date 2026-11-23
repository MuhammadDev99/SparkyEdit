using SparkyEdit.EffectsPanel;
using SparkyEdit.TextEffectsPanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Linq;
using System.Collections.Generic;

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

    public int PlayheadFrame => TimelineContext.Instance.ActiveTimeline?.PlayheadPosition ?? 0;

    public int LocalPlayhead(IReadOnlyList<Clip> targets) => KeyAggregation.LocalTime(targets, PlayheadFrame);

    public void SetLocalPlayhead(IReadOnlyList<Clip> targets, int local) =>
        PlaybackManager.Instance.SetPlayheadFrame(Math.Max(0, KeyAggregation.TimelineOf(targets, PlayheadFrame, local)));

    public void SetParam(IReadOnlyList<Clip> targets, EffectRef fx, string key, ParamValue value, Components mask)
    {
        string label = EffectRegistry.FindParam(fx.DefId, key)?.Label ?? key;
        Run($"Could not change {label}", "Set " + label, () => TimelineEditor.Effects.SetParam(targets, fx, key, value, mask, LocalPlayhead(targets)));
    }

    public void SetParams(IReadOnlyList<Clip> targets, EffectRef fx, IReadOnlyList<(string Key, ParamValue Value, Components Mask)> values, string label)
    {
        Run($"Could not change {label}", label, () =>
        {
            int local = LocalPlayhead(targets);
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
            return effect is { IsAudio: true } ? "Audio effects work on audio clips and adjustment layers." : effect is { IsPhysics: true } ? "Physics works on video, image, text and sequence clips, 3D cubes and spheres and imported 3D models." : effect is { WorksOnObjects: true } ? "This effect works on video, image, text and sequence clips, 3D cubes and spheres, imported 3D models and adjustment layers." : "Effects work on video, image, text and sequence clips, 3D objects and adjustment layers.";
        if (effect != null && clips.Where(c => EffectOperations.CanApply(c, effect)).All(c => ClipEffects.HasEffect(c.Effects, effect.DefId)))
            return "The selected clips have this effect already.";
        if (clips.Where(c => EffectOperations.CanApply(c, effect)).All(c => EffectLibrary.IsFull(c, effect) && (effect == null || !ClipEffects.HasEffect(c.Effects, effect.DefId))))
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

        TimelineEditor.Effects.AddEffect(clips, new EffectRef(effect.DefId));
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

    public void ResetParam(IReadOnlyList<Clip> targets, EffectRef fx, string key)
    {
        string label = EffectRegistry.FindParam(fx.DefId, key)?.Label ?? key;
        Run($"Could not reset {label}", "Reset " + label, () => TimelineEditor.Effects.ResetParam(targets, fx, key, LocalPlayhead(targets)));
    }

    public void ResetEffect(IReadOnlyList<Clip> targets, EffectRef fx)
    {
        string name = EffectRegistry.Find(fx.DefId)?.Name ?? fx.DefId;
        Run($"Could not reset {name}", "Reset " + name, () => TimelineEditor.Effects.ResetEffect(targets, fx, LocalPlayhead(targets)));
    }

    public void ClearKeyframes(IReadOnlyList<Clip> targets, EffectRef? fx, string? key)
    {
        string what = key != null && fx is { } f1 ? EffectRegistry.FindParam(f1.DefId, key)?.Label ?? key
            : fx is { } f2 ? EffectRegistry.Find(f2.DefId)?.Name ?? f2.DefId
            : "all effects";
        Run($"Could not delete keyframes of {what}", "Delete keyframes of " + what,
            () => TimelineEditor.Effects.ClearKeyframes(targets, fx, key, LocalPlayhead(targets)));
    }

    public void SetAnimated(IReadOnlyList<Clip> targets, EffectRef fx, string key, bool animated)
    {
        string label = EffectRegistry.FindParam(fx.DefId, key)?.Label ?? key;
        Run($"Could not animate {label}", (animated ? "Animate " : "Stop animating ") + label,
            () => TimelineEditor.Effects.SetAnimated(targets, fx, key, animated, LocalPlayhead(targets)));
    }

    public void ToggleKeyframe(IReadOnlyList<Clip> targets, EffectRef fx, string key)
    {
        string label = EffectRegistry.FindParam(fx.DefId, key)?.Label ?? key;
        Run($"Could not change keyframe of {label}", "Keyframe " + label,
            () => TimelineEditor.Effects.ToggleKeyframe(targets, fx, key, LocalPlayhead(targets)));
    }

    public void AddKeyframe(IReadOnlyList<Clip> targets, EffectRef fx, string key)
    {
        string label = EffectRegistry.FindParam(fx.DefId, key)?.Label ?? key;
        Run($"Could not add keyframe to {label}", "Keyframe " + label,
            () => TimelineEditor.Effects.AddKeyframe(targets, fx, key, LocalPlayhead(targets)));
    }

    public void DeleteKeyframesAtPlayhead(IReadOnlyList<Clip> targets) =>
        Run("Could not delete keyframes", "Delete keyframes at playhead",
            () => TimelineEditor.Effects.DeleteKeyframesAt(targets, LocalPlayhead(targets)));

    public void AddKeyframesToAnimated(IReadOnlyList<Clip> targets) =>
        Run("Could not add keyframes", "Keyframe all animated",
            () => TimelineEditor.Effects.AddKeyframesToAnimated(targets, LocalPlayhead(targets)));

    public void GoToKeyframe(IReadOnlyList<Clip> targets, EffectRef fx, string key, bool forward)
    {
        if (KeyAggregation.NearestKey(targets, fx, key, LocalPlayhead(targets), forward) is { } t)
            SetLocalPlayhead(targets, t);
    }

    public void SetPlayhead(int frame) => PlaybackManager.Instance.SetPlayheadFrame(Math.Max(0, frame));

    public void ToggleKeyframeAt(IReadOnlyList<Clip> targets, EffectRef fx, string key, int localFrame)
    {
        string label = EffectRegistry.FindParam(fx.DefId, key)?.Label ?? key;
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
                        int local = LocalPlayhead([clip]);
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
