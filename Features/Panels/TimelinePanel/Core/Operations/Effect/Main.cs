using SparkyEdit.EffectsPanel;
using System;
using System.Collections.Generic;

namespace SparkyEdit.TimelinePanel.Core;

/// <summary>
/// Effect edits. Every call is ONE undo step. Locked tracks and clips whose type lacks the effect are skipped silently.
/// MULTI-CLIP: see KeyAggregation for the rules. ALL frames here are CLIP-LOCAL times shared by every clip (second 2 means second 2 of
/// each clip). In short, an edit that needs a key at a time (adding, resetting an animated value,
/// typing a value into an animated parameter) skips the clips too short to reach it; a plain (not animated) value is
/// written to every clip, because it has no time.
/// </summary>
public sealed partial class EffectOperations : IEffectOperations
{
    public void SetParam(IReadOnlyList<Clip> clips, EffectRef fx, string key, ParamValue value, Components mask, int frame)
    {
        if (clips.Count == 0)
            return;

        EffectDef def = RequireEffect(fx);
        ParamDef param = def.FindParam(key) ?? throw EffectErrors.UnknownParam(fx.DefId, key);

        for (int i = 0; i < 4; i++)
        {
            if ((mask & ComponentsInfo.FromIndex(i)) != 0 && !double.IsFinite(value[i]))
                throw EffectErrors.NotFinite(param.Label);
        }

        using var _ = ChangeTracker.Track(label: "Set " + param.Label);
        var rampSpans = SpeedRampTimeline.CaptureSpans(clips);

        for (int i = 0; i < clips.Count; i++)
        {
            Clip clip = clips[i];
            if (!CanEdit(clip, def))
                continue;
            EffectControl? curveCtrl = EffectData.FindCurveControlByAnyKey(fx.DefId, key);
            string animKey = curveCtrl != null ? EffectData.ControlKey(curveCtrl) : key;
            if (NeedsKeyHere(clip, fx, animKey, frame))
                continue; // animated and the playhead is outside this clip: no key can be set here

            int local = LocalFrame(clip, frame);
            ClipEffects? next = curveCtrl != null ? EnsureCurveKeyAt(clip.Effects, fx, curveCtrl, local) : clip.Effects;
            next = ClipEffects.WithValue(next, fx, key, value, mask, local, Interpolation.Linear);
            if (!Equals(next, clip.Effects))
                clip.Effects = next;
        }

        if (fx.DefId == SpeedRamp.DefId || rampSpans != null)
            SpeedRampTimeline.MirrorAndSync(clips, rampSpans);

        if (fx.DefId == ReverseEffect.DefId)
            ReverseEffect.Sync(clips, fx, mirror: true);

        // A clip switched to 3D loses its transitions between two clips (a 3D clip refuses them)
        if (key == SparkyEdit.PlaybackPipeline.SceneComposition.RenderMode.ParamKey)
            TransitionOperations.RemoveBetweenOn3D(clips);
    }

    /// <summary>
    /// True when a clip can take an effect of the Effects panel: a video, image or text clip (or an adjustment layer: its effects apply to everything under it), flat 2D or switched to 3D (effects are pixel shaders on the layer's picture, which a 3D clip maps onto its quad;
    /// built-in 3D objects and models are meshes: the renderer draws the object alone and runs the effects on that, see IsObject3D).
    /// </summary>
    public static bool CanApply(Clip clip) => clip.Type is ClipType.Video or ClipType.Project or ClipType.Image or ClipType.Sequence or ClipType.Text or ClipType.Particles or ClipType.Custom or ClipType.Adjustment or ClipType.Template or ClipType.Audio || IsObject3D(clip);

    /// <summary>
    /// True when this clip can take THIS effect: an audio effect (equalizer, echo ...) goes on audio clips and on adjustment layers (where it works on the sound of every audio clip on the tracks below,
    /// while the layer lasts), a picture effect (a shader) on video, image and text clips and on adjustment layers.
    /// With no effect given: whether the clip can take any effect of the Effects panel.
    /// </summary>
    public static bool CanApply(Clip clip, SparkyEdit.EffectsPanel.ShaderEffectDefinition? effect) =>
        effect == null ? CanApply(clip) : effect.IsAudio ? clip.Type is ClipType.Audio or ClipType.Adjustment or ClipType.Template : effect.IsSpeedRamp ? clip.Type is ClipType.Video or ClipType.Audio or ClipType.Sequence or ClipType.Project or ClipType.Adjustment : effect.IsReverse ? clip.Type is ClipType.Video or ClipType.Audio or ClipType.Sequence or ClipType.Project : (effect.IsSmoothFrames || effect.IsPosterizeTime) ? clip.Type is ClipType.Video or ClipType.Sequence or ClipType.Project or ClipType.Adjustment : effect.IsPreset ? (clip.Type is ClipType.Video or ClipType.Project or ClipType.Image or ClipType.Sequence or ClipType.Text or ClipType.Particles or ClipType.Custom or ClipType.Adjustment or ClipType.Template || IsObject3D(clip)) : effect.IsLink ? (clip.Type is ClipType.Video or ClipType.Project or ClipType.Image or ClipType.Sequence or ClipType.Text or ClipType.Particles or ClipType.Adjustment or ClipType.Template || IsObject3D(clip)) : effect.IsPhysics ? SparkyEdit.PlaybackPipeline.Physics.PhysicsOffset.CanCarry(clip) : (clip.Type is ClipType.Video or ClipType.Project or ClipType.Image or ClipType.Sequence or ClipType.Text or ClipType.Particles or ClipType.Custom or ClipType.Adjustment or ClipType.Template || (effect.WorksOnObjects && IsObject3D(clip)));

    /// <summary>
    /// True for a built-in cube or sphere and for an imported 3D model: real geometry the renderer draws itself. A picture effect has no picture there, so the renderer draws the object alone
    /// into a transparent canvas sized picture and runs the effect on that (every picture effect: <see cref="SparkyEdit.EffectsPanel.ShaderEffectDefinition.WorksOnObjects"/>).
    /// A camera, a Sun and a Light are not objects.
    /// </summary>
    public static bool IsObject3D(Clip clip) =>
        clip.Type == ClipType.ThreeD && (clip.Asset is SparkyEdit.AssetPanel.ModelAsset || clip.Asset is SparkyEdit.AssetPanel.PrimitiveAsset { Shape: SparkyEdit.AssetPanel.PrimitiveShape.Cube or SparkyEdit.AssetPanel.PrimitiveShape.Sphere });

    public int AddEffect(IReadOnlyList<Clip> clips, EffectRef fx)
    {
        if (SparkyEdit.EffectsPanel.EffectLibrary.Find(fx.DefId) is { IsPreset: true } preset)
            return SparkyEdit.EffectsPanel.EffectPresetLibrary.ApplyToClips(clips, preset);

        EffectDef def = RequireEffect(fx);
        if (!def.IsApplied)
            throw new ArgumentException($"'{def.Name}' is a built-in effect: it is on every clip already.");

        using var _ = ChangeTracker.Track(label: "Add " + def.Name);
        int added = 0;
        List<(Clip Clip, int SourceSpan)>? addedRamps = fx.DefId == SpeedRamp.DefId ? [] : null;
        for (int i = 0; i < clips.Count; i++)
        {
            Clip clip = clips[i];
            bool exists = false;
            if (fx.DefId == SparkyEdit.RotoPanel.RotoMask.DefId)
            {
                if (clip.Effects != null)
                {
                    foreach (EffectInstance item in clip.Effects.Items)
                    {
                        if (item.Ref == fx) { exists = true; break; }
                    }
                }
            }
            else if (SparkyEdit.EffectsPanel.EffectLibrary.Find(fx.DefId) is { SingleInstance: false })
            {
                exists = clip.Effects?.Has(fx) == true; // a second copy of the same effect is a new instance number; only the very same instance counts as there already
            }
            else
            {
                exists = ClipEffects.HasEffect(clip.Effects, fx.DefId);
            }
            if (clip.Track == null || clip.Track.IsLocked || !CanApply(clip, SparkyEdit.EffectsPanel.EffectLibrary.Find(fx.DefId)) || exists)
                continue;
            if (SparkyEdit.EffectsPanel.EffectLibrary.IsFull(clip, SparkyEdit.EffectsPanel.EffectLibrary.Find(fx.DefId)))
                continue;

            int initialSpan = addedRamps != null ? Math.Max(1, clip.SourceDuration) : 0;
            clip.Effects = ClipEffects.WithEffect(clip.Effects, fx);
            if (!SpeedRamp.IsWarpHost(clip))
                addedRamps?.Add((clip, initialSpan)); // an adjustment layer keeps its length: its Speed Ramp warps the layers below it instead
            added++;
        }
        if (addedRamps is { Count: > 0 })
            SpeedRampTimeline.OnAdded(addedRamps, fx);
        if (fx.DefId == ReverseEffect.DefId)
            ReverseEffect.Sync(clips, fx, mirror: true);
        return added;
    }

    public void RemoveEffect(IReadOnlyList<Clip> clips, EffectRef fx)
    {
        EffectDef def = RequireEffect(fx);
        if (!def.IsApplied)
            throw new ArgumentException($"'{def.Name}' is a built-in effect: it cannot be removed.");

        using var _ = ChangeTracker.Track(label: "Remove " + def.Name);
        var rampSpans = SpeedRampTimeline.Affects(fx) ? SpeedRampTimeline.CaptureSpans(clips) : null;
        for (int i = 0; i < clips.Count; i++)
        {
            Clip clip = clips[i];
            if (clip.Track == null || clip.Track.IsLocked || clip.Effects?.Has(fx) != true)
                continue;
            clip.Effects = ClipEffects.WithoutEffect(clip.Effects, fx);
        }
        if (fx.DefId == SpeedRamp.DefId)
            SpeedRampTimeline.OnRemoved(clips, rampSpans, fx);
        else if (rampSpans != null)
            SpeedRampTimeline.MirrorAndSync(clips, rampSpans); // a Link on a ramped clip was removed
        if (fx.DefId == ReverseEffect.DefId)
            ReverseEffect.Sync(clips, fx, mirror: true);
    }

    public void MoveEffect(IReadOnlyList<Clip> clips, EffectRef fx, int delta)
    {
        EffectDef def = RequireEffect(fx);
        if (!def.IsApplied)
            throw new ArgumentException($"'{def.Name}' is a built-in effect: its place is fixed.");

        using var _ = ChangeTracker.Track(label: "Move " + def.Name);
        for (int i = 0; i < clips.Count; i++)
        {
            Clip clip = clips[i];
            if (clip.Track == null || clip.Track.IsLocked || clip.Effects?.Has(fx) != true)
                continue;
            ClipEffects? next = ClipEffects.WithEffectMoved(clip.Effects, fx, delta);
            if (!ReferenceEquals(next, clip.Effects))
                clip.Effects = next;
        }
    }

    public void PasteEffects(IReadOnlyList<Clip> clips, IReadOnlyList<EffectInstance> effects)
    {
        if (clips.Count == 0 || effects.Count == 0)
            return;

        string label = effects.Count == 1
            ? "Paste " + (EffectRegistry.Find(effects[0].Ref.DefId)?.Name ?? effects[0].Ref.DefId)
            : $"Paste {effects.Count} effects";

        using var _ = ChangeTracker.Track(label: label);
        var rampSpans = SpeedRampTimeline.CaptureSpans(clips);
        List<(Clip Clip, int SourceSpan)>? addedRamps = null;
        bool touchedRamp = false;
        EffectRef? touchedReverse = null;
        bool touchedTransform = false;

        for (int i = 0; i < clips.Count; i++)
        {
            Clip clip = clips[i];
            if (clip.Track == null || clip.Track.IsLocked)
                continue;

            for (int j = 0; j < effects.Count; j++)
            {
                EffectInstance inst = effects[j];
                EffectDef? def = EffectRegistry.Find(inst.Ref.DefId);
                if (def == null)
                    continue;
                if (!def.IsApplied && !def.AppliesToClip(clip))
                    continue;
                if (def.IsApplied && !def.AppliesToType(clip.Type))
                    continue;

                EffectRef targetRef;
                if (def.IsApplied)
                {
                    ShaderEffectDefinition? lib = EffectLibrary.Find(inst.Ref.DefId);
                    if (!CanApply(clip, lib))
                        continue;

                    bool multiInstance = lib is { SingleInstance: false } || inst.Ref.DefId == SparkyEdit.RotoPanel.RotoMask.DefId;
                    if (multiInstance)
                    {
                        if (EffectLibrary.IsFull(clip, lib))
                            continue;
                        targetRef = new EffectRef(inst.Ref.DefId, EffectLibrary.NextFreeInstance(clip, inst.Ref.DefId));
                    }
                    else
                    {
                        EffectRef? existingRef = null;
                        if (clip.Effects != null)
                        {
                            foreach (EffectInstance existing in clip.Effects.Items)
                            {
                                if (string.Equals(existing.Ref.DefId, inst.Ref.DefId, StringComparison.Ordinal))
                                {
                                    existingRef = existing.Ref;
                                    break;
                                }
                            }
                        }

                        if (existingRef is { } found)
                        {
                            targetRef = found;
                        }
                        else
                        {
                            if (EffectLibrary.IsFull(clip, lib))
                                continue;
                            targetRef = new EffectRef(inst.Ref.DefId, 0);
                        }
                    }
                }
                else
                {
                    targetRef = inst.Ref;
                }

                var filteredEntries = new List<ParamEntry>(inst.Entries.Count);
                foreach (ParamEntry entry in inst.Entries)
                {
                    if (EffectRegistry.FindParam(inst.Ref.DefId, entry.Key)?.AppliesToClip(clip) == false)
                        continue;
                    filteredEntries.Add(entry);
                }

                bool isNewRamp = targetRef.DefId == SpeedRamp.DefId && !ClipEffects.HasEffect(clip.Effects, SpeedRamp.DefId);
                int initialSpan = isNewRamp ? Math.Max(1, clip.SourceDuration) : 0;

                ClipEffects? next = ClipEffects.WithInstance(clip.Effects, new EffectInstance(targetRef, inst.Enabled, filteredEntries));
                if (!Equals(next, clip.Effects))
                    clip.Effects = next;

                if (isNewRamp && !SpeedRamp.IsWarpHost(clip))
                {
                    addedRamps ??= [];
                    addedRamps.Add((clip, initialSpan));
                }

                if (targetRef.DefId == SpeedRamp.DefId)
                    touchedRamp = true;
                if (targetRef.DefId == ReverseEffect.DefId)
                    touchedReverse = targetRef;
                if (targetRef.DefId == EffectRegistry.Transform.Id)
                    touchedTransform = true;
            }
        }

        if (addedRamps is { Count: > 0 })
            SpeedRampTimeline.OnAdded(addedRamps, new EffectRef(SpeedRamp.DefId));
        if (touchedRamp || rampSpans != null)
            SpeedRampTimeline.MirrorAndSync(clips, rampSpans);
        if (touchedReverse is { } revFx)
            ReverseEffect.Sync(clips, revFx, mirror: true);
        if (touchedTransform)
            TransitionOperations.RemoveBetweenOn3D(clips);
    }

    public void RemoveOrResetEffects(IReadOnlyList<Clip> clips, IReadOnlyList<EffectRef> effects, string label)
    {
        if (clips.Count == 0 || effects.Count == 0)
            return;

        using var _ = ChangeTracker.Track(label: label);
        var rampSpans = SpeedRampTimeline.CaptureSpans(clips);
        EffectRef? removedRamp = null;
        EffectRef? removedReverse = null;
        bool touchedTransform = false;

        for (int j = 0; j < effects.Count; j++)
        {
            EffectRef fx = effects[j];
            if (EffectRegistry.Find(fx.DefId) == null)
                continue;

            for (int i = 0; i < clips.Count; i++)
            {
                Clip clip = clips[i];
                if (clip.Track == null || clip.Track.IsLocked || clip.Effects?.Has(fx) != true)
                    continue;
                clip.Effects = ClipEffects.WithoutEffect(clip.Effects, fx);
            }

            if (fx.DefId == SpeedRamp.DefId)
                removedRamp = fx;
            if (fx.DefId == ReverseEffect.DefId)
                removedReverse = fx;
            if (fx.DefId == EffectRegistry.Transform.Id)
                touchedTransform = true;
        }

        if (removedRamp is { } rampFx)
            SpeedRampTimeline.OnRemoved(clips, rampSpans, rampFx);
        else if (rampSpans != null)
            SpeedRampTimeline.MirrorAndSync(clips, rampSpans);
        if (removedReverse is { } revFx)
            ReverseEffect.Sync(clips, revFx, mirror: true);
        if (touchedTransform)
            TransitionOperations.RemoveBetweenOn3D(clips);
    }

    public void SetTemplate(IReadOnlyList<Clip> clips, int? templateClipId)
    {
        if (clips.Count == 0)
            return;

        using var _ = ChangeTracker.Track(label: templateClipId == null ? "Clear Template" : "Set Template");
        for (int i = 0; i < clips.Count; i++)
        {
            Clip clip = clips[i];
            if (clip.Track == null || clip.Track.IsLocked || !ClipTemplates.CanUseTemplate(clip) || clip.Id == templateClipId)
                continue;
            if (clip.TemplateClipId != templateClipId)
                clip.TemplateClipId = templateClipId;
        }
    }

    public void SetEnabled(IReadOnlyList<Clip> clips, EffectRef fx, bool enabled)
    {
        if (clips.Count == 0)
            return;

        EffectDef def = RequireEffect(fx);
        using var _ = ChangeTracker.Track(label: (enabled ? "Enable " : "Disable ") + def.Name);
        var rampSpans = SpeedRampTimeline.Affects(fx) ? SpeedRampTimeline.CaptureSpans(clips) : null;
        Apply(clips, def, c => ClipEffects.WithEnabled(c.Effects, fx, enabled));
        if (fx.DefId == SpeedRamp.DefId || rampSpans != null)
            SpeedRampTimeline.MirrorAndSync(clips, rampSpans);
        if (fx.DefId == ReverseEffect.DefId)
            ReverseEffect.Sync(clips, fx, mirror: true);
    }

    public void ResetParam(IReadOnlyList<Clip> clips, EffectRef fx, string key, int frame)
    {
        if (clips.Count == 0)
            return;

        EffectDef def = RequireEffect(fx);
        ParamDef param = def.FindParam(key) ?? throw EffectErrors.UnknownParam(fx.DefId, key);
        if (EffectData.FindCurveControlByAnchor(fx.DefId, key) is { } curveCtrl)
        {
            using var _ = ChangeTracker.Track(label: "Reset " + curveCtrl.Label);
            Apply(clips, def, c =>
            {
                if (NeedsKeyHere(c, fx, key, frame))
                    return c.Effects;
                int local = LocalFrame(c, frame);
                ClipEffects? next = EnsureCurveKeyAt(c.Effects, fx, curveCtrl, local);
                foreach (string subKey in EffectData.AllKeys(curveCtrl))
                    next = ClipEffects.ResetParam(next, fx, subKey, local);
                return next;
            });
            return;
        }

        using var _2 = ChangeTracker.Track(label: "Reset " + param.Label);
        var rampSpans = SpeedRampTimeline.Affects(fx) ? SpeedRampTimeline.CaptureSpans(clips) : null;
        Apply(clips, def, c => NeedsKeyHere(c, fx, key, frame) ? c.Effects : ClipEffects.ResetParam(c.Effects, fx, key, LocalFrame(c, frame)));
        if (fx.DefId == SpeedRamp.DefId || rampSpans != null)
            SpeedRampTimeline.MirrorAndSync(clips, rampSpans);
        if (fx.DefId == ReverseEffect.DefId)
            ReverseEffect.Sync(clips, fx, mirror: true);
        if (key == SparkyEdit.PlaybackPipeline.SceneComposition.RenderMode.ParamKey)
            TransitionOperations.RemoveBetweenOn3D(clips);
    }

    public void SetAnimated(IReadOnlyList<Clip> clips, EffectRef fx, string key, bool animated, int frame)
    {
        if (clips.Count == 0)
            return;

        EffectDef def = RequireEffect(fx);
        ParamDef param = def.FindParam(key) ?? throw EffectErrors.UnknownParam(fx.DefId, key);
        if (EffectData.FindCurveControlByAnchor(fx.DefId, key) is { } curveCtrl)
        {
            using var _ = ChangeTracker.Track(label: (animated ? "Animate " : "Stop animating ") + curveCtrl.Label);
            Apply(clips, def, c =>
            {
                int local = LocalFrame(c, frame);
                ClipEffects? next = c.Effects;
                if (animated)
                {
                    foreach (string subKey in EffectData.AllKeys(curveCtrl))
                        next = ClipEffects.WithAnimated(next, fx, subKey, true, local);
                }
                else
                {
                    List<(string Key, ParamValue Value)> vals = EffectData.SnapshotCurve(c.Effects, fx, curveCtrl, local);
                    foreach (string subKey in EffectData.AllKeys(curveCtrl))
                        next = ClipEffects.WithAnimated(next, fx, subKey, false, local);
                    foreach ((string k, ParamValue v) in vals)
                        next = ClipEffects.WithValue(next, fx, k, v, Components.All, local, Interpolation.Linear);
                }
                return next;
            });
            return;
        }

        using var _2 = ChangeTracker.Track(label: (animated ? "Animate " : "Stop animating ") + param.Label);
        var rampSpans = SpeedRampTimeline.Affects(fx) ? SpeedRampTimeline.CaptureSpans(clips) : null;
        Apply(clips, def, c => ClipEffects.WithAnimated(c.Effects, fx, key, animated, LocalFrame(c, frame)));
        if (fx.DefId == SpeedRamp.DefId || rampSpans != null)
            SpeedRampTimeline.MirrorAndSync(clips, rampSpans);
    }

    public void ToggleKeyframe(IReadOnlyList<Clip> clips, EffectRef fx, string key, int frame)
    {
        if (clips.Count == 0)
            return;

        EffectDef def = RequireEffect(fx);
        ParamDef param = def.FindParam(key) ?? throw EffectErrors.UnknownParam(fx.DefId, key);

        // Only the clips the frame falls inside take part. All of them keyed -> remove everywhere; otherwise fill the gaps.
        var covering = new List<Clip>(clips.Count);
        bool allKeyed = true;
        foreach (Clip clip in clips)
        {
            if (!CanEdit(clip, def) || !Contains(clip, frame))
                continue;
            covering.Add(clip);
            allKeyed &= ClipEffects.IsAnimated(clip.Effects, fx, key) && ClipEffects.HasKeyAt(clip.Effects, fx, key, frame);
        }
        if (covering.Count == 0)
            return;

        if (EffectData.FindCurveControlByAnchor(fx.DefId, key) is { } curveCtrl)
        {
            using var _ = ChangeTracker.Track(label: "Keyframe " + curveCtrl.Label);
            foreach (Clip clip in covering)
            {
                ClipEffects? next = allKeyed
                    ? RemoveCurveKeyAt(clip.Effects, fx, curveCtrl, frame)
                    : AddCurveKeyAt(clip.Effects, fx, curveCtrl, frame);
                if (!Equals(next, clip.Effects))
                    clip.Effects = next;
            }
            return;
        }

        using var _2 = ChangeTracker.Track(label: "Keyframe " + param.Label);
        var rampSpans = SpeedRampTimeline.Affects(fx) ? SpeedRampTimeline.CaptureSpans(covering) : null;
        foreach (Clip clip in covering)
        {
            int local = frame;
            ClipEffects? next = allKeyed
                ? ClipEffects.WithKeyToggled(clip.Effects, fx, key, local)
                : ClipEffects.WithKeyAdded(clip.Effects, fx, key, local);
            if (!Equals(next, clip.Effects))
                clip.Effects = next;
        }
        if (fx.DefId == SpeedRamp.DefId || rampSpans != null)
            SpeedRampTimeline.MirrorAndSync(covering, rampSpans);
    }

    public void AddKeyframe(IReadOnlyList<Clip> clips, EffectRef fx, string key, int frame)
    {
        if (clips.Count == 0)
            return;

        EffectDef def = RequireEffect(fx);
        ParamDef param = def.FindParam(key) ?? throw EffectErrors.UnknownParam(fx.DefId, key);
        if (EffectData.FindCurveControlByAnchor(fx.DefId, key) is { } curveCtrl)
        {
            using var _ = ChangeTracker.Track(label: "Keyframe " + curveCtrl.Label);
            for (int i = 0; i < clips.Count; i++)
            {
                Clip clip = clips[i];
                if (!CanEdit(clip, def) || !Contains(clip, frame))
                    continue;
                ClipEffects? next = AddCurveKeyAt(clip.Effects, fx, curveCtrl, frame);
                if (!Equals(next, clip.Effects))
                    clip.Effects = next;
            }
            return;
        }

        using var _2 = ChangeTracker.Track(label: "Keyframe " + param.Label);
        var rampSpans = SpeedRampTimeline.Affects(fx) ? SpeedRampTimeline.CaptureSpans(clips) : null;
        for (int i = 0; i < clips.Count; i++)
        {
            Clip clip = clips[i];
            if (!CanEdit(clip, def) || !Contains(clip, frame))
                continue;

            ClipEffects? next = ClipEffects.WithKeyAdded(clip.Effects, fx, key, frame);
            if (!Equals(next, clip.Effects))
                clip.Effects = next;
        }
        if (fx.DefId == SpeedRamp.DefId || rampSpans != null)
            SpeedRampTimeline.MirrorAndSync(clips, rampSpans);
    }

    public void AddKeyframesToAnimated(IReadOnlyList<Clip> clips, int frame)
    {
        if (clips.Count == 0)
            return;

        using var _ = ChangeTracker.Track(label: "Keyframe all animated");
        var rampSpans = SpeedRampTimeline.CaptureSpans(clips);
        for (int i = 0; i < clips.Count; i++)
        {
            Clip clip = clips[i];
            if (clip.Track == null || clip.Track.IsLocked || clip.Effects == null || !Contains(clip, frame))
                continue;

            ClipEffects? next = clip.Effects;
            foreach (EffectInstance inst in clip.Effects.Items)
            {
                if (EffectLibrary.Find(inst.Ref.DefId) is not { Controls.Count: > 0 } lib)
                    continue;
                foreach (EffectControl ctrl in lib.Controls)
                {
                    if (ctrl.IsCurve && ClipEffects.IsAnimated(next, inst.Ref, EffectData.ControlKey(ctrl)))
                        next = EnsureCurveKeyAt(next, inst.Ref, ctrl, frame);
                }
            }
            next = ClipEffects.WithKeysAddedToAnimated(next, clip.Type, frame);
            if (!Equals(next, clip.Effects))
                clip.Effects = next;
        }
        if (rampSpans != null)
            SpeedRampTimeline.MirrorAndSync(clips, rampSpans);
    }

    public void DeleteKeyframesAt(IReadOnlyList<Clip> clips, int frame)
    {
        if (clips.Count == 0)
            return;

        using var _ = ChangeTracker.Track(label: "Delete keyframes at playhead");
        var rampSpans = SpeedRampTimeline.CaptureSpans(clips);
        for (int i = 0; i < clips.Count; i++)
        {
            Clip clip = clips[i];
            if (clip.Track == null || clip.Track.IsLocked || clip.Effects == null || !Contains(clip, frame))
                continue;

            ClipEffects? next = ClipEffects.WithKeysRemovedAt(clip.Effects, clip.Type, frame);
            if (!Equals(next, clip.Effects))
                clip.Effects = next;
        }
        if (rampSpans != null)
            SpeedRampTimeline.MirrorAndSync(clips, rampSpans);
    }

    /// <summary>The local time lies on one of the clip's own frames (unlike LocalFrame, which clamps).</summary>
    private static bool Contains(Clip clip, int frame) => KeyAggregation.Covers(clip, frame);

    /// <summary>The edit would write a KEY at this time (the parameter is animated), but the clip is too short to reach it: nothing to write.</summary>
    private static bool NeedsKeyHere(Clip clip, EffectRef fx, string key, int frame) =>
        !Contains(clip, frame) && ClipEffects.IsAnimated(clip.Effects, fx, key);

    // ---- direct key editing: KeyRef / KeyCopy frames are CLIP-LOCAL times (shared by all clips) ----

    private sealed class ClipKeys
    {
        public required Clip Clip { get; init; }
        public Dictionary<(EffectRef, string), HashSet<int>> Groups { get; } = [];
    }

    /// <summary>For each clip: the (effect, parameter) groups of the CLIP-LOCAL frames of the keys it really has. Clips without any of the keys are left out.</summary>
    private static List<ClipKeys> Resolve(IReadOnlyList<Clip> clips, IReadOnlyList<KeyRef> keys)
    {
        foreach (KeyRef k in keys)
        {
            EffectDef def = RequireEffect(k.Fx);
            if (def.FindParam(k.Key) == null)
                throw EffectErrors.UnknownParam(k.Fx.DefId, k.Key);
        }

        var plan = new List<ClipKeys>(clips.Count);
        foreach (Clip clip in clips)
        {
            ClipKeys? entry = null;
            foreach (KeyRef k in keys)
            {
                if (!CanEdit(clip, RequireEffect(k.Fx)) || !Contains(clip, k.Frame))
                    continue;
                int local = k.Frame;
                if (!ClipEffects.HasKeyAt(clip.Effects, k.Fx, k.Key, local))
                    continue;

                entry ??= new ClipKeys { Clip = clip };
                if (!entry.Groups.TryGetValue((k.Fx, k.Key), out HashSet<int>? set))
                    entry.Groups[(k.Fx, k.Key)] = set = [];
                set.Add(local);
            }
            if (entry != null)
                plan.Add(entry);
        }
        return plan;
    }

    private static void Edit(
        IReadOnlyList<Clip> clips, IReadOnlyList<KeyRef> keys, string label,
        Func<Clip, ClipEffects?, EffectRef, string, HashSet<int>, ClipEffects?> edit)
    {
        if (keys.Count == 0)
            return;
        List<ClipKeys> plan = Resolve(clips, keys);
        if (plan.Count == 0)
            return;

        using var _ = ChangeTracker.Track(label: label);
        var rampSpans = SpeedRampTimeline.CaptureSpans(clips);
        foreach (ClipKeys entry in plan)
        {
            ClipEffects? next = entry.Clip.Effects;
            foreach (((EffectRef fx, string key), HashSet<int> frames) in entry.Groups)
                next = edit(entry.Clip, next, fx, key, frames);
            if (!Equals(next, entry.Clip.Effects))
                entry.Clip.Effects = next;
        }
        if (rampSpans != null)
            SpeedRampTimeline.MirrorAndSync(clips, rampSpans);
    }

    public void MoveKeys(IReadOnlyList<Clip> clips, IReadOnlyList<KeyRef> keys, int delta)
    {
        if (keys.Count == 0 || delta == 0)
            return;
        keys = ExpandCurveKeys(keys);
        List<ClipKeys> plan = Resolve(clips, keys);
        if (plan.Count == 0)
            return;

        // The move is limited to what EVERY clip can follow: no key is clamped onto its neighbour on a short clip, so keys that were
        // on the same frame on all clips stay on the same frame on all clips.
        int low = int.MinValue;
        int high = int.MaxValue;
        foreach (ClipKeys entry in plan)
        {
            foreach (HashSet<int> frames in entry.Groups.Values)
            {
                foreach (int f in frames)
                {
                    low = Math.Max(low, -f);
                    high = Math.Min(high, SpeedRamp.KeyDurationOf(entry.Clip) - 1 - f);
                }
            }
        }
        int limited = Math.Clamp(delta, low, Math.Max(low, high));
        if (limited == 0)
            return;

        Edit(clips, keys, "Move keyframes", (clip, e, fx, key, frames) =>
            ClipEffects.WithKeysMoved(e, fx, key, frames, limited, Math.Max(0, SpeedRamp.KeyDurationOf(clip) - 1)));
    }

    public void DeleteKeys(IReadOnlyList<Clip> clips, IReadOnlyList<KeyRef> keys) =>
        Edit(clips, ExpandCurveKeys(keys), "Delete keyframes", (_, e, fx, key, frames) => ClipEffects.WithKeysDeleted(e, fx, key, frames));

    public void SetKeyInterpolation(IReadOnlyList<Clip> clips, IReadOnlyList<KeyRef> keys, Interpolation interpolation) =>
        Edit(clips, ExpandCurveKeys(keys), interpolation == Interpolation.Hold ? "Hold keyframes" : "Linear keyframes",
            (_, e, fx, key, frames) => ClipEffects.WithKeyInterpolation(e, fx, key, frames, interpolation));

    public void SetKeySpeedCurve(IReadOnlyList<Clip> clips, IReadOnlyList<KeyRef> keys, SpeedCurve? curve) =>
        Edit(clips, ExpandCurveKeys(keys), curve == null ? "Constant speed" : "Speed curve",
            (_, e, fx, key, frames) => ClipEffects.WithKeySpeedCurve(e, fx, key, frames, curve));

    public void SetKeyValue(IReadOnlyList<Clip> clips, KeyRef key, ParamValue value, Components mask)
    {
        if (mask == Components.None)
            return;

        EffectDef def = RequireEffect(key.Fx);
        ParamDef param = def.FindParam(key.Key) ?? throw EffectErrors.UnknownParam(key.Fx.DefId, key.Key);
        for (int i = 0; i < 4; i++)
        {
            if ((mask & ComponentsInfo.FromIndex(i)) != 0 && !double.IsFinite(value[i]))
                throw EffectErrors.NotFinite(param.Label);
        }

        Edit(clips, [key], "Set " + param.Label, (_, e, fx, k, frames) =>
        {
            ClipEffects? next = e;
            foreach (int frame in frames)
                next = ClipEffects.WithKeyValue(next, fx, k, frame, value, mask);
            return next;
        });
    }

    public void InsertKeys(IReadOnlyList<Clip> clips, IReadOnlyList<KeyCopy> keys, int shift)
    {
        if (keys.Count == 0)
            return;

        foreach (KeyCopy c in keys)
        {
            if (RequireEffect(c.Fx).FindParam(c.Param) == null)
                throw EffectErrors.UnknownParam(c.Fx.DefId, c.Param);
        }

        var plan = new List<(Clip Clip, Dictionary<(EffectRef, string), List<Keyframe>> Groups)>();
        foreach (Clip clip in clips)
        {
            var groups = new Dictionary<(EffectRef, string), List<Keyframe>>();
            foreach (KeyCopy c in keys)
            {
                if (!CanEdit(clip, RequireEffect(c.Fx)))
                    continue;

                int local = c.Key.Frame + shift;
                if (local < 0 || local >= SpeedRamp.KeyDurationOf(clip))
                    continue;

                if (!groups.TryGetValue((c.Fx, c.Param), out List<Keyframe>? list))
                    groups[(c.Fx, c.Param)] = list = [];
                list.Add(c.Key with { Frame = local });
            }
            if (groups.Count > 0)
                plan.Add((clip, groups));
        }
        if (plan.Count == 0)
            return;

        using var _ = ChangeTracker.Track(label: "Paste keyframes");
        ApplyInserts(plan);
    }

    public void DuplicateKeys(IReadOnlyList<Clip> clips, IReadOnlyList<KeyRef> keys, int delta)
    {
        if (keys.Count == 0 || delta == 0)
            return;
        keys = ExpandCurveKeys(keys);

        var plan = new List<(Clip Clip, Dictionary<(EffectRef, string), List<Keyframe>> Groups)>();
        foreach (ClipKeys entry in Resolve(clips, keys))
        {
            var groups = new Dictionary<(EffectRef, string), List<Keyframe>>();
            foreach (((EffectRef fx, string key), HashSet<int> frames) in entry.Groups)
            {
                foreach (Keyframe k in ClipEffects.KeysOf(entry.Clip.Effects, fx, key))
                {
                    int local = k.Frame + delta;
                    if (!frames.Contains(k.Frame) || local < 0 || local >= SpeedRamp.KeyDurationOf(entry.Clip))
                        continue;

                    if (!groups.TryGetValue((fx, key), out List<Keyframe>? list))
                        groups[(fx, key)] = list = [];
                    list.Add(k with { Frame = local });
                }
            }
            if (groups.Count > 0)
                plan.Add((entry.Clip, groups));
        }
        if (plan.Count == 0)
            return;

        using var _ = ChangeTracker.Track(label: "Duplicate keyframes");
        ApplyInserts(plan);
    }

    private static void ApplyInserts(List<(Clip Clip, Dictionary<(EffectRef, string), List<Keyframe>> Groups)> plan)
    {
        List<Clip>? rampClips = null;
        foreach ((Clip clip, Dictionary<(EffectRef, string), List<Keyframe>> groups) in plan)
        {
            ClipEffects? next = clip.Effects;
            foreach (((EffectRef fx, string param), List<Keyframe> add) in groups)
                next = ClipEffects.WithKeysInserted(next, fx, param, add);
            if (!Equals(next, clip.Effects))
                clip.Effects = next;
            if (SpeedRamp.TryGetInstance(clip.Effects, out _))
            {
                rampClips ??= [];
                rampClips.Add(clip);
            }
        }
        if (rampClips != null)
            SpeedRampTimeline.MirrorAndSync(rampClips);
    }

    private static int LocalFrame(Clip clip, int frame) => Math.Clamp(frame, 0, Math.Max(0, SpeedRamp.KeyDurationOf(clip) - 1));

    public void ResetEffect(IReadOnlyList<Clip> clips, EffectRef fx, int frame)
    {
        if (clips.Count == 0)
            return;

        EffectDef def = RequireEffect(fx);
        using var _ = ChangeTracker.Track(label: "Reset " + def.Name);
        var rampSpans = SpeedRampTimeline.Affects(fx) ? SpeedRampTimeline.CaptureSpans(clips) : null;
        Apply(clips, def, c =>
        {
            ClipEffects? next = c.Effects;
            foreach (ParamDef p in def.Params)
            {
                if (!NeedsKeyHere(c, fx, p.Key, frame)) // an animated parameter of a clip the frame is outside of keeps its keys
                    next = ClipEffects.ResetParam(next, fx, p.Key, LocalFrame(c, frame));
            }
            return next;
        });
        if (fx.DefId == SpeedRamp.DefId || rampSpans != null)
            SpeedRampTimeline.MirrorAndSync(clips, rampSpans);
        TransitionOperations.RemoveBetweenOn3D(clips);
    }

    public void ClearKeyframes(IReadOnlyList<Clip> clips, EffectRef? fx, string? key, int frame)
    {
        if (clips.Count == 0)
            return;

        EffectControl? singleCurve = fx is { } o && key != null ? EffectData.FindCurveControlByAnchor(o.DefId, key) : null;
        string label = "Delete keyframes";
        if (fx is { } one)
        {
            EffectDef def = RequireEffect(one);
            if (singleCurve != null)
            {
                label = "Delete keyframes of " + singleCurve.Label;
            }
            else if (key != null)
            {
                ParamDef param = def.FindParam(key) ?? throw EffectErrors.UnknownParam(one.DefId, key);
                label = "Delete keyframes of " + param.Label;
            }
            else
            {
                label = "Delete keyframes of " + def.Name;
            }
        }

        using var _ = ChangeTracker.Track(label: label);
        var rampSpans = SpeedRampTimeline.CaptureSpans(clips);
        for (int i = 0; i < clips.Count; i++)
        {
            Clip clip = clips[i];
            if (clip.Track == null || clip.Track.IsLocked || clip.Effects == null)
                continue;

            int local = LocalFrame(clip, frame);
            ClipEffects? next = clip.Effects;
            if (fx is { } target)
            {
                if (!EffectRegistry.Find(target.DefId)!.AppliesToClip(clip))
                    continue;
                if (singleCurve != null)
                {
                    next = ClearCurveKeys(next, target, singleCurve, local);
                }
                else if (key == null)
                {
                    next = ClearEffectCurveKeys(next, target, local);
                    next = ClipEffects.ClearKeys(next, target, null, local);
                }
                else
                {
                    next = ClipEffects.ClearKeys(next, target, key, local);
                }
            }
            else
            {
                foreach (EffectInstance inst in clip.Effects.Items)
                {
                    next = ClearEffectCurveKeys(next, inst.Ref, local);
                    next = ClipEffects.ClearKeys(next, inst.Ref, null, local);
                }
            }

            if (!Equals(next, clip.Effects))
                clip.Effects = next;
        }
        if (rampSpans != null)
            SpeedRampTimeline.MirrorAndSync(clips, rampSpans);
    }

    private static IReadOnlyList<KeyRef> ExpandCurveKeys(IReadOnlyList<KeyRef> keys)
    {
        List<KeyRef>? expanded = null;
        for (int i = 0; i < keys.Count; i++)
        {
            KeyRef k = keys[i];
            if (EffectData.FindCurveControlByAnchor(k.Fx.DefId, k.Key) is { } ctrl)
            {
                if (expanded == null)
                {
                    expanded = new List<KeyRef>(keys.Count + 32);
                    for (int j = 0; j < i; j++)
                        expanded.Add(keys[j]);
                }
                foreach (string subKey in EffectData.AllKeys(ctrl))
                    expanded.Add(new KeyRef(k.Fx, subKey, k.Frame));
            }
            else if (expanded != null)
            {
                expanded.Add(k);
            }
        }
        return expanded ?? keys;
    }

    private static ClipEffects? EnsureCurveKeyAt(ClipEffects? effects, EffectRef fx, EffectControl control, int local)
    {
        string anchor = EffectData.ControlKey(control);
        if (!ClipEffects.IsAnimated(effects, fx, anchor) || ClipEffects.HasKeyAt(effects, fx, anchor, local))
            return effects;

        List<(string Key, ParamValue Value)> vals = EffectData.SnapshotCurve(effects, fx, control, local);
        ClipEffects? next = effects;
        foreach ((string k, ParamValue v) in vals)
            next = ClipEffects.WithValue(next, fx, k, v, Components.All, local, Interpolation.Linear);
        return next;
    }

    private static ClipEffects? AddCurveKeyAt(ClipEffects? effects, EffectRef fx, EffectControl control, int local)
    {
        List<(string Key, ParamValue Value)> vals = EffectData.SnapshotCurve(effects, fx, control, local);
        ClipEffects? next = effects;
        foreach (string subKey in EffectData.AllKeys(control))
            next = ClipEffects.WithAnimated(next, fx, subKey, true, local);
        if (ClipEffects.HasKeyAt(next, fx, EffectData.ControlKey(control), local))
            return next;

        foreach ((string k, ParamValue v) in vals)
            next = ClipEffects.WithKeysInserted(next, fx, k, [new Keyframe(local, v, Interpolation.Linear)]);
        return next;
    }

    private static ClipEffects? RemoveCurveKeyAt(ClipEffects? effects, EffectRef fx, EffectControl control, int local)
    {
        List<(string Key, ParamValue Value)> vals = EffectData.SnapshotCurve(effects, fx, control, local);
        ClipEffects? next = effects;
        foreach (string subKey in EffectData.AllKeys(control))
            next = ClipEffects.WithKeyToggled(next, fx, subKey, local);
        if (!ClipEffects.IsAnimated(next, fx, EffectData.ControlKey(control)))
        {
            foreach ((string k, ParamValue v) in vals)
                next = ClipEffects.WithValue(next, fx, k, v, Components.All, local, Interpolation.Linear);
        }
        return next;
    }

    private static ClipEffects? ClearCurveKeys(ClipEffects? effects, EffectRef fx, EffectControl control, int local)
    {
        bool wasAnimated = ClipEffects.IsAnimated(effects, fx, EffectData.ControlKey(control));
        List<(string Key, ParamValue Value)>? vals = wasAnimated ? EffectData.SnapshotCurve(effects, fx, control, local) : null;
        ClipEffects? next = effects;
        foreach (string subKey in EffectData.AllKeys(control))
            next = ClipEffects.ClearKeys(next, fx, subKey, local);
        if (vals != null)
        {
            foreach ((string k, ParamValue v) in vals)
                next = ClipEffects.WithValue(next, fx, k, v, Components.All, local, Interpolation.Linear);
        }
        return next;
    }

    private static ClipEffects? ClearEffectCurveKeys(ClipEffects? effects, EffectRef fx, int local)
    {
        if (EffectLibrary.Find(fx.DefId) is not { Controls.Count: > 0 } lib)
            return effects;
        ClipEffects? next = effects;
        foreach (EffectControl ctrl in lib.Controls)
        {
            if (ctrl.IsCurve)
                next = ClearCurveKeys(next, fx, ctrl, local);
        }
        return next;
    }

    private static void Apply(IReadOnlyList<Clip> clips, EffectDef def, Func<Clip, ClipEffects?> next)
    {
        for (int i = 0; i < clips.Count; i++)
        {
            Clip clip = clips[i];
            if (!CanEdit(clip, def))
                continue;
            ClipEffects? result = next(clip);
            if (!Equals(result, clip.Effects))
                clip.Effects = result;
        }
    }

    private static bool CanEdit(Clip clip, EffectDef def) =>
        clip.Track != null && !clip.Track.IsLocked && def.AppliesToClip(clip);

    private static EffectDef RequireEffect(EffectRef fx) =>
        EffectRegistry.Find(fx.DefId) is { } found
            ? (fx.Instance == 0 ? found : found with { Instance = fx.Instance })
            : throw EffectErrors.UnknownEffect(fx.DefId);
}

public static class EffectErrors
{
    public static ArgumentException UnknownEffect(string id) => new($"There is no effect '{id}'.");

    public static ArgumentException UnknownParam(string effectId, string key) =>
        new($"The effect '{effectId}' has no parameter '{key}'.");

    public static ArgumentException NotFinite(string label) => new($"{label} must be a finite number.");
}
