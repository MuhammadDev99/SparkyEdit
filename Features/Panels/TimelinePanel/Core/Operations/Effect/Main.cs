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

        for (int i = 0; i < clips.Count; i++)
        {
            Clip clip = clips[i];
            if (!CanEdit(clip, def))
                continue;
            if (NeedsKeyHere(clip, fx, key, frame))
                continue; // animated and the playhead is outside this clip: no key can be set here

            ClipEffects? next = ClipEffects.WithValue(clip.Effects, fx, key, value, mask, LocalFrame(clip, frame), Interpolation.Linear);
            if (!Equals(next, clip.Effects))
                clip.Effects = next;
        }

        // A clip switched to 3D loses its transitions between two clips (a 3D clip refuses them)
        if (key == SparkyEdit.PlaybackPipeline.SceneComposition.RenderMode.ParamKey)
            TransitionOperations.RemoveBetweenOn3D(clips);
    }

    /// <summary>
    /// True when a clip can take an effect of the Effects panel: a video, image or text clip (or an adjustment layer: its effects apply to everything under it), flat 2D or switched to 3D (effects are pixel shaders on the layer's picture, which a 3D clip maps onto its quad;
    /// built-in 3D objects and models are meshes: the renderer draws the object alone and runs the effects on that, see IsObject3D).
    /// </summary>
    public static bool CanApply(Clip clip) => clip.Type is ClipType.Video or ClipType.Project or ClipType.Image or ClipType.Sequence or ClipType.Text or ClipType.Particles or ClipType.Adjustment or ClipType.Audio || IsObject3D(clip);

    /// <summary>
    /// True when this clip can take THIS effect: an audio effect (equalizer, echo ...) goes on audio clips and on adjustment layers (where it works on the sound of every audio clip on the tracks below,
    /// while the layer lasts), a picture effect (a shader) on video, image and text clips and on adjustment layers.
    /// With no effect given: whether the clip can take any effect of the Effects panel.
    /// </summary>
    public static bool CanApply(Clip clip, SparkyEdit.EffectsPanel.ShaderEffectDefinition? effect) =>
        effect == null ? CanApply(clip) : effect.IsAudio ? clip.Type is ClipType.Audio or ClipType.Adjustment : effect.IsPhysics ? SparkyEdit.PlaybackPipeline.Physics.PhysicsOffset.CanCarry(clip) : (clip.Type is ClipType.Video or ClipType.Project or ClipType.Image or ClipType.Sequence or ClipType.Text or ClipType.Particles or ClipType.Adjustment || (effect.WorksOnObjects && IsObject3D(clip)));

    /// <summary>
    /// True for a built-in cube or sphere and for an imported 3D model: real geometry the renderer draws itself. A picture effect has no picture there, so the renderer draws the object alone
    /// into a transparent canvas sized picture and runs the effect on that (every picture effect: <see cref="SparkyEdit.EffectsPanel.ShaderEffectDefinition.WorksOnObjects"/>).
    /// A camera, a Sun and a Light are not objects.
    /// </summary>
    public static bool IsObject3D(Clip clip) =>
        clip.Type == ClipType.ThreeD && (clip.Asset is SparkyEdit.AssetPanel.ModelAsset || clip.Asset is SparkyEdit.AssetPanel.PrimitiveAsset { Shape: SparkyEdit.AssetPanel.PrimitiveShape.Cube or SparkyEdit.AssetPanel.PrimitiveShape.Sphere });

    public int AddEffect(IReadOnlyList<Clip> clips, EffectRef fx)
    {
        EffectDef def = RequireEffect(fx);
        if (!def.IsApplied)
            throw new ArgumentException($"'{def.Name}' is a built-in effect: it is on every clip already.");

        using var _ = ChangeTracker.Track(label: "Add " + def.Name);
        int added = 0;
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
            else
            {
                exists = ClipEffects.HasEffect(clip.Effects, fx.DefId);
            }
            if (clip.Track == null || clip.Track.IsLocked || !CanApply(clip, SparkyEdit.EffectsPanel.EffectLibrary.Find(fx.DefId)) || exists)
                continue;
            if (SparkyEdit.EffectsPanel.EffectLibrary.IsFull(clip, SparkyEdit.EffectsPanel.EffectLibrary.Find(fx.DefId)))
                continue;

            clip.Effects = ClipEffects.WithEffect(clip.Effects, fx);
            added++;
        }
        return added;
    }

    public void RemoveEffect(IReadOnlyList<Clip> clips, EffectRef fx)
    {
        EffectDef def = RequireEffect(fx);
        if (!def.IsApplied)
            throw new ArgumentException($"'{def.Name}' is a built-in effect: it cannot be removed.");

        using var _ = ChangeTracker.Track(label: "Remove " + def.Name);
        for (int i = 0; i < clips.Count; i++)
        {
            Clip clip = clips[i];
            if (clip.Track == null || clip.Track.IsLocked || !ClipEffects.HasEffect(clip.Effects, fx.DefId))
                continue;
            clip.Effects = ClipEffects.WithoutEffect(clip.Effects, fx);
        }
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
            if (clip.Track == null || clip.Track.IsLocked || !ClipEffects.HasEffect(clip.Effects, fx.DefId))
                continue;
            ClipEffects? next = ClipEffects.WithEffectMoved(clip.Effects, fx, delta);
            if (!ReferenceEquals(next, clip.Effects))
                clip.Effects = next;
        }
    }

    public void SetEnabled(IReadOnlyList<Clip> clips, EffectRef fx, bool enabled)
    {
        if (clips.Count == 0)
            return;

        EffectDef def = RequireEffect(fx);
        using var _ = ChangeTracker.Track(label: (enabled ? "Enable " : "Disable ") + def.Name);
        Apply(clips, def, c => ClipEffects.WithEnabled(c.Effects, fx, enabled));
    }

    public void ResetParam(IReadOnlyList<Clip> clips, EffectRef fx, string key, int frame)
    {
        if (clips.Count == 0)
            return;

        EffectDef def = RequireEffect(fx);
        ParamDef param = def.FindParam(key) ?? throw EffectErrors.UnknownParam(fx.DefId, key);
        using var _ = ChangeTracker.Track(label: "Reset " + param.Label);
        Apply(clips, def, c => NeedsKeyHere(c, fx, key, frame) ? c.Effects : ClipEffects.ResetParam(c.Effects, fx, key, LocalFrame(c, frame)));
        if (key == SparkyEdit.PlaybackPipeline.SceneComposition.RenderMode.ParamKey)
            TransitionOperations.RemoveBetweenOn3D(clips);
    }

    public void SetAnimated(IReadOnlyList<Clip> clips, EffectRef fx, string key, bool animated, int frame)
    {
        if (clips.Count == 0)
            return;

        EffectDef def = RequireEffect(fx);
        ParamDef param = def.FindParam(key) ?? throw EffectErrors.UnknownParam(fx.DefId, key);
        using var _ = ChangeTracker.Track(label: (animated ? "Animate " : "Stop animating ") + param.Label);
        Apply(clips, def, c => ClipEffects.WithAnimated(c.Effects, fx, key, animated, LocalFrame(c, frame)));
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

        using var _ = ChangeTracker.Track(label: "Keyframe " + param.Label);
        foreach (Clip clip in covering)
        {
            int local = frame;
            ClipEffects? next = allKeyed
                ? ClipEffects.WithKeyToggled(clip.Effects, fx, key, local)
                : ClipEffects.WithKeyAdded(clip.Effects, fx, key, local);
            if (!Equals(next, clip.Effects))
                clip.Effects = next;
        }
    }

    public void AddKeyframe(IReadOnlyList<Clip> clips, EffectRef fx, string key, int frame)
    {
        if (clips.Count == 0)
            return;

        EffectDef def = RequireEffect(fx);
        ParamDef param = def.FindParam(key) ?? throw EffectErrors.UnknownParam(fx.DefId, key);
        using var _ = ChangeTracker.Track(label: "Keyframe " + param.Label);
        for (int i = 0; i < clips.Count; i++)
        {
            Clip clip = clips[i];
            if (!CanEdit(clip, def) || !Contains(clip, frame))
                continue;

            ClipEffects? next = ClipEffects.WithKeyAdded(clip.Effects, fx, key, frame);
            if (!Equals(next, clip.Effects))
                clip.Effects = next;
        }
    }

    public void AddKeyframesToAnimated(IReadOnlyList<Clip> clips, int frame)
    {
        if (clips.Count == 0)
            return;

        using var _ = ChangeTracker.Track(label: "Keyframe all animated");
        for (int i = 0; i < clips.Count; i++)
        {
            Clip clip = clips[i];
            if (clip.Track == null || clip.Track.IsLocked || clip.Effects == null || !Contains(clip, frame))
                continue;

            ClipEffects? next = ClipEffects.WithKeysAddedToAnimated(clip.Effects, clip.Type, frame);
            if (!Equals(next, clip.Effects))
                clip.Effects = next;
        }
    }

    public void DeleteKeyframesAt(IReadOnlyList<Clip> clips, int frame)
    {
        if (clips.Count == 0)
            return;

        using var _ = ChangeTracker.Track(label: "Delete keyframes at playhead");
        for (int i = 0; i < clips.Count; i++)
        {
            Clip clip = clips[i];
            if (clip.Track == null || clip.Track.IsLocked || clip.Effects == null || !Contains(clip, frame))
                continue;

            ClipEffects? next = ClipEffects.WithKeysRemovedAt(clip.Effects, clip.Type, frame);
            if (!Equals(next, clip.Effects))
                clip.Effects = next;
        }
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
        foreach (ClipKeys entry in plan)
        {
            ClipEffects? next = entry.Clip.Effects;
            foreach (((EffectRef fx, string key), HashSet<int> frames) in entry.Groups)
                next = edit(entry.Clip, next, fx, key, frames);
            if (!Equals(next, entry.Clip.Effects))
                entry.Clip.Effects = next;
        }
    }

    public void MoveKeys(IReadOnlyList<Clip> clips, IReadOnlyList<KeyRef> keys, int delta)
    {
        if (keys.Count == 0 || delta == 0)
            return;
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
                    high = Math.Min(high, entry.Clip.Duration - 1 - f);
                }
            }
        }
        int limited = Math.Clamp(delta, low, Math.Max(low, high));
        if (limited == 0)
            return;

        Edit(clips, keys, "Move keyframes", (clip, e, fx, key, frames) =>
            ClipEffects.WithKeysMoved(e, fx, key, frames, limited, Math.Max(0, clip.Duration - 1)));
    }

    public void DeleteKeys(IReadOnlyList<Clip> clips, IReadOnlyList<KeyRef> keys) =>
        Edit(clips, keys, "Delete keyframes", (_, e, fx, key, frames) => ClipEffects.WithKeysDeleted(e, fx, key, frames));

    public void SetKeyInterpolation(IReadOnlyList<Clip> clips, IReadOnlyList<KeyRef> keys, Interpolation interpolation) =>
        Edit(clips, keys, interpolation == Interpolation.Hold ? "Hold keyframes" : "Linear keyframes",
            (_, e, fx, key, frames) => ClipEffects.WithKeyInterpolation(e, fx, key, frames, interpolation));

    public void SetKeySpeedCurve(IReadOnlyList<Clip> clips, IReadOnlyList<KeyRef> keys, SpeedCurve? curve) =>
        Edit(clips, keys, curve == null ? "Constant speed" : "Speed curve",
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
                if (local < 0 || local >= clip.Duration)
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

        var plan = new List<(Clip Clip, Dictionary<(EffectRef, string), List<Keyframe>> Groups)>();
        foreach (ClipKeys entry in Resolve(clips, keys))
        {
            var groups = new Dictionary<(EffectRef, string), List<Keyframe>>();
            foreach (((EffectRef fx, string key), HashSet<int> frames) in entry.Groups)
            {
                foreach (Keyframe k in ClipEffects.KeysOf(entry.Clip.Effects, fx, key))
                {
                    int local = k.Frame + delta;
                    if (!frames.Contains(k.Frame) || local < 0 || local >= entry.Clip.Duration)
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
        foreach ((Clip clip, Dictionary<(EffectRef, string), List<Keyframe>> groups) in plan)
        {
            ClipEffects? next = clip.Effects;
            foreach (((EffectRef fx, string param), List<Keyframe> add) in groups)
                next = ClipEffects.WithKeysInserted(next, fx, param, add);
            if (!Equals(next, clip.Effects))
                clip.Effects = next;
        }
    }

    private static int LocalFrame(Clip clip, int frame) => Math.Clamp(frame, 0, Math.Max(0, clip.Duration - 1));

    public void ResetEffect(IReadOnlyList<Clip> clips, EffectRef fx, int frame)
    {
        if (clips.Count == 0)
            return;

        EffectDef def = RequireEffect(fx);
        using var _ = ChangeTracker.Track(label: "Reset " + def.Name);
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
        TransitionOperations.RemoveBetweenOn3D(clips);
    }

    public void ClearKeyframes(IReadOnlyList<Clip> clips, EffectRef? fx, string? key, int frame)
    {
        if (clips.Count == 0)
            return;

        string label = "Delete keyframes";
        if (fx is { } one)
        {
            EffectDef def = RequireEffect(one);
            if (key != null)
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
                next = ClipEffects.ClearKeys(next, target, key, local);
            }
            else
            {
                foreach (EffectInstance inst in clip.Effects.Items)
                    next = ClipEffects.ClearKeys(next, inst.Ref, null, local);
            }

            if (!Equals(next, clip.Effects))
                clip.Effects = next;
        }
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
        EffectRegistry.Find(fx.DefId) ?? throw EffectErrors.UnknownEffect(fx.DefId);
}

public static class EffectErrors
{
    public static ArgumentException UnknownEffect(string id) => new($"There is no effect '{id}'.");

    public static ArgumentException UnknownParam(string effectId, string key) =>
        new($"The effect '{effectId}' has no parameter '{key}'.");

    public static ArgumentException NotFinite(string label) => new($"{label} must be a finite number.");
}
