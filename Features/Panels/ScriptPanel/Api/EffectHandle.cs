namespace SparkyEdit.ScriptPanel.Api;

using SparkyEdit.AssetPanel;
using SparkyEdit.EffectsPanel;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using TlClip = global::SparkyEdit.TimelinePanel.Core.Clip;

/// <summary>
/// One effect on one clip ("transform", "opacity", "volume", "text", or a shader effect such as "blur").
/// <c>Set</c> writes a plain value (and removes any keyframes of that parameter); <c>Key</c> writes a keyframe at a time measured from the START OF THE CLIP.
/// Parameters are found by key or by label ("fieldOfView" = "Field of View"). Give as many values as you want to change, in order (x, y, z, w);
/// the rest stay as they are: <c>Set("position", 100, 50)</c> changes x and y only.
/// Colours are written as "#RRGGBB" or "#RRGGBBAA" strings. Choice parameters take the choice's name ("Center") or its index.
/// </summary>
public sealed partial class EffectHandle
{
    private readonly ClipHandle _clip;
    private readonly EffectDef _def;

    internal EffectHandle(ClipHandle clip, EffectDef def)
    {
        _clip = clip;
        _def = def;
    }

    public string Id => _def.Id;
    public string Name => _def.Name;

    /// <summary>The parameter keys of this effect.</summary>
    public IReadOnlyList<string> Parameters => _def.Params.Select(p => p.Key).ToList();

    private EffectRef Ref => new(_def.Id);
    private TlClip Clip => _clip.Clip;

    // ---------------------------------------------------------------- writing

    /// <summary>Sets a plain value. Numbers: <c>Set("opacity", 50)</c>. Vectors: <c>Set("position", x, y, z)</c>. The parameter stops being animated.</summary>
    public EffectHandle Set(string param, params double[] values)
    {
        Ui.Run(() => WriteStatic(param, values));
        return this;
    }

    /// <summary>Sets an on/off parameter, e.g. <c>Set("shadow", true)</c>.</summary>
    public EffectHandle Set(string param, bool value) => Set(param, value ? 1.0 : 0.0);

    /// <summary>Sets a colour ("#ff8800") or a choice ("Center", "Typewriter") by name.</summary>
    public EffectHandle Set(string param, string value)
    {
        Ui.Run(() =>
        {
            ParamDef p = FindParam(param);
            WriteStatic(param, StringToValues(p, value));
        });
        return this;
    }

    /// <summary>Adds a keyframe at <paramref name="time"/> seconds from the START OF THE CLIP. Without an ease the value moves in a straight line between keys (robotic): put an ease on it with <c>Ease</c> / <c>EaseAll</c>, or write the keys with <c>Animate</c>.</summary>
    public EffectHandle Key(string param, double time, params double[] values)
    {
        Ui.Run(() => WriteKey(param, time, values));
        return this;
    }

    /// <summary>Adds an on/off keyframe (it jumps at the key).</summary>
    public EffectHandle Key(string param, double time, bool value) => Key(param, time, value ? 1.0 : 0.0);

    /// <summary>Adds a colour ("#ff8800") or choice keyframe by name.</summary>
    public EffectHandle Key(string param, double time, string value)
    {
        Ui.Run(() =>
        {
            ParamDef p = FindParam(param);
            WriteKey(param, time, StringToValues(p, value));
        });
        return this;
    }

    /// <summary>Reads the value at <paramref name="time"/> seconds from the start of the clip (0 = start). One number per component.</summary>
    public double[] Get(string param, double time = 0)
    {
        return Ui.Run(() =>
        {
            _clip.Alive();
            ParamDef p = FindParam(param);
            int frame = LocalFrame(time);
            ParamValue v = ClipEffects.Get(Clip.Effects, Ref, p.Key, frame);
            int n = ComponentsInfo.CountOf(p.Kind);
            var result = new double[n];
            for (int i = 0; i < n; i++)
                result[i] = v[i];
            return result;
        });
    }

    /// <summary>Puts the parameter back to its default (no keyframes).</summary>
    public EffectHandle Reset(string param)
    {
        Ui.Run(() =>
        {
            _clip.Alive();
            ParamDef p = FindParam(param);
            Ensure();
            TimelineEditor.Effects.ClearKeyframes([Clip], Ref, p.Key, 0);
            TimelineEditor.Effects.ResetParam([Clip], Ref, p.Key, 0);
            _clip.Refresh();
        });
        return this;
    }

    /// <summary>Removes the keyframes of one parameter (or of the whole effect when <paramref name="param"/> is null). The value at the start of the clip stays.</summary>
    public EffectHandle ClearKeys(string? param = null)
    {
        Ui.Run(() =>
        {
            _clip.Alive();
            string? key = param == null ? null : FindParam(param).Key;
            TimelineEditor.Effects.ClearKeyframes([Clip], Ref, key, 0);
            _clip.Refresh();
        });
        return this;
    }

    /// <summary>Switches the effect on or off without losing its values.</summary>
    public EffectHandle Enable(bool enabled)
    {
        Ui.Run(() =>
        {
            _clip.Alive();
            Ensure();
            TimelineEditor.Effects.SetEnabled([Clip], Ref, enabled);
            _clip.Refresh();
        });
        return this;
    }

    /// <summary>Takes a shader effect off the clip. Built-in effects (transform, opacity, volume, text ...) cannot be removed; use <c>Reset</c>.</summary>
    public void Remove()
    {
        Ui.Run(() =>
        {
            _clip.Alive();
            if (!_def.IsApplied)
                throw new InvalidOperationException($"'{_def.Name}' is a built-in effect and cannot be removed. Use Reset(param) to put values back to default.");
            TimelineEditor.Effects.RemoveEffect([Clip], Ref);
            _clip.Refresh();
        });
    }

    // ---------------------------------------------------------------- internals

    /// <summary>Makes sure the clip can carry the effect (a shader effect is put on the clip when it is not there yet). UI thread only.</summary>
    internal void Ensure()
    {
        Ui.Run(() =>
        {
            TlClip clip = Clip;
            if (_def.IsApplied)
            {
                if (ClipEffects.HasEffect(clip.Effects, _def.Id))
                    return;
                if (!EffectOperations.CanApply(clip, EffectLibrary.Find(_def.Id)))
                    throw new InvalidOperationException($"The '{_def.Name}' effect cannot go on a {clip.Type} clip: " + (EffectLibrary.Find(_def.Id) is { IsAudio: true } ? "audio effects work on Audio clips and Adjustment layers." : EffectLibrary.Find(_def.Id) is { IsReverse: true } ? "Reverse Playback works on Video, Audio and Sequence clips." : EffectLibrary.Find(_def.Id) is { IsSpeedRamp: true } ? "Speed Ramp works on Video, Audio and Sequence clips." : EffectLibrary.Find(_def.Id) is { IsSmoothFrames: true } ? "Smooth Frames works on Video, Sequence and Adjustment clips." : EffectLibrary.Find(_def.Id) is { IsPosterizeTime: true } ? "Posterize Time works on Video, Sequence and Adjustment clips." : EffectLibrary.Find(_def.Id) is { IsLink: true } ? "Link works on Video, Image, Text, Particles, Sequence and Adjustment clips, 3D cubes, spheres and models." : EffectLibrary.Find(_def.Id) is { IsPhysics: true } ? "Physics works on Video, Image and Text clips, 3D cubes, spheres and models." : "shader effects work on Video, Image, Text and Adjustment clips."));
                int added = TimelineEditor.Effects.AddEffect([clip], Ref);
                if (added == 0)
                    throw new InvalidOperationException($"The '{_def.Name}' effect could not be added to clip #{clip.Id} (track locked, or the clip already has the maximum of {(EffectLibrary.Find(_def.Id) is { IsAudio: true } ? ShaderEffectDefinition.MaxAudioChain + " audio" : ShaderEffectDefinition.MaxChain + " shader")} effects).");
                _clip.Refresh();
            }
            else
            {
                if (_def.Id == EffectRegistry.Pose.Id)
                    EnsureSkeleton(clip);
                if (!_def.AppliesToClip(clip))
                    throw new InvalidOperationException($"The '{_def.Name}' effect does not apply to this {clip.Type} clip (it applies to: {string.Join(", ", _def.AppliesTo)}).");
            }
        });
    }

    internal static EffectDef Resolve(string name, TlClip clip)
    {
        string n = ApiUtil.Norm(name);
        if (n == "custom") // the merged definition carries the parameters of every loaded .spcustom manifest; the static one in All has none
            return EffectRegistry.Find("custom")!;
        foreach (EffectDef d in EffectRegistry.All)
        {
            if (ApiUtil.Norm(d.Id) == n || ApiUtil.Norm(d.Name) == n)
                return d;
        }
        foreach (ShaderEffectDefinition s in EffectLibrary.Every.Where(d => !d.IsInternal)) // built-in and custom: a script can use both by name
        {
            if (ApiUtil.Norm(s.Id) == n || ApiUtil.Norm(s.DefId) == n || ApiUtil.Norm(s.Name) == n)
                return s.Def;
        }

        var known = EffectRegistry.All.Select(d => d.Id).Concat(EffectLibrary.All.Concat(EffectLibrary.AudioAll).Concat(EffectLibrary.Custom).Select(s => s.Id));
        throw new ArgumentException($"There is no effect '{name}'. Effects: {ApiUtil.List(known, 60)}. Sparky.Catalog() lists them with their parameters.");
    }

    private ParamDef FindParam(string key)
    {
        ParamDef? exact = _def.FindParam(key);
        if (exact == null)
        {
            string n = ApiUtil.Norm(key);
            foreach (ParamDef p in _def.Params)
            {
                if (ApiUtil.Norm(p.Key) == n || ApiUtil.Norm(p.Label) == n)
                {
                    exact = p;
                    break;
                }
            }
        }

        if (exact == null && _def.Id == EffectRegistry.Pose.Id)
        {
            ModelSkeleton? sk = EnsureSkeleton(Clip);
            if (sk != null)
            {
                int posable = sk.PosableCount;
                for (int i = 0; i < posable; i++)
                {
                    if (string.Equals(sk.Names[i], key, StringComparison.OrdinalIgnoreCase))
                        return _def.Params[i];
                }
                string n = ApiUtil.Norm(key);
                for (int i = 0; i < posable; i++)
                {
                    if (ApiUtil.Norm(sk.Names[i]) == n)
                        return _def.Params[i];
                }
                throw new ArgumentException($"The '{_def.Name}' effect has no bone or parameter '{key}'. Bones: {ApiUtil.List(sk.Names.Take(posable))}.");
            }
        }

        if (exact == null)
            throw new ArgumentException($"The '{_def.Name}' effect has no parameter '{key}'. Parameters: {ApiUtil.List(_def.Params.Select(p => p.Key))}.");
        return exact;
    }

    /// <summary>The skeleton of a rigged 3D model clip, loading and caching the model if it has not been parsed yet.</summary>
    internal static ModelSkeleton? EnsureSkeleton(TlClip clip)
    {
        ModelSkeleton? sk = EffectRegistry.SkeletonOf(clip);
        if (sk != null)
            return sk;
        if (clip.Asset is ModelAsset model && clip.Type == ClipType.ThreeD)
        {
            ModelImporter.TryLoad(model, out _);
            sk = EffectRegistry.SkeletonOf(clip);
        }
        return sk;
    }

    private void WriteStatic(string param, double[] values)
    {
        _clip.Alive();
        ParamDef p = FindParam(param);
        Ensure();
        RequireApplies(p);

        ParamValue value = ToValue(p, values, out Components mask);
        // A plain value replaces animation: the keys go, the value stays
        if (ClipEffects.IsAnimated(Clip.Effects, Ref, p.Key))
            TimelineEditor.Effects.ClearKeyframes([Clip], Ref, p.Key, 0);
        TimelineEditor.Effects.SetParam([Clip], Ref, p.Key, value, mask, 0);
        _clip.Refresh();
    }

    private void WriteKey(string param, double time, double[] values)
    {
        _clip.Alive();
        ParamDef p = FindParam(param);
        Ensure();
        RequireApplies(p);
        if (!p.Animatable)
            throw new InvalidOperationException($"'{p.Key}' of the '{_def.Name}' effect cannot be animated: use Set instead of Key.");

        int frame = LocalFrame(time);
        ParamValue value = ToValue(p, values, out Components mask);
        if (!ClipEffects.IsAnimated(Clip.Effects, Ref, p.Key))
            TimelineEditor.Effects.SetAnimated([Clip], Ref, p.Key, true, frame);
        TimelineEditor.Effects.SetParam([Clip], Ref, p.Key, value, mask, frame);
        _clip.Refresh();
    }

    private void RequireApplies(ParamDef p)
    {
        if (!p.AppliesToClip(Clip))
            throw new InvalidOperationException($"The parameter '{p.Key}' of '{_def.Name}' does not apply to this {Clip.Type} clip.");
    }

    private int LocalFrame(double time)
    {
        int frame = ApiUtil.ToFrames(time);
        int last = Math.Max(0, Clip.Duration - 1);
        if (frame == Clip.Duration)
            frame = last; // a key "at the end" is the clip's last frame
        if (frame < 0 || frame > last)
            throw new ArgumentOutOfRangeException(nameof(time), $"The time {time:0.###}s is outside clip #{Clip.Id}. Keyframe times are seconds from the START of the clip (0 to {_clip.Duration:0.###}).");
        return frame;
    }

    private static ParamValue ToValue(ParamDef p, double[] values, out Components mask)
    {
        int n = ComponentsInfo.CountOf(p.Kind);
        if (values == null || values.Length == 0 || values.Length > n)
            throw new ArgumentException($"'{p.Key}' ({p.Kind}) takes 1 to {n} value(s), but got {values?.Length ?? 0}.");
        foreach (double v in values)
        {
            if (!double.IsFinite(v))
                throw new ArgumentException($"'{p.Key}': values must be finite numbers.");
        }

        mask = (Components)((1 << values.Length) - 1);
        double At(int i) => i < values.Length ? values[i] : 0.0;
        return new ParamValue(At(0), At(1), At(2), At(3));
    }

    private static double[] StringToValues(ParamDef p, string value)
    {
        if (p.Kind == ParamKind.Color)
            return ApiUtil.HexToLinear(value);

        if (p.Kind == ParamKind.Choice)
        {
            if (p.Choices != null)
            {
                string n = ApiUtil.Norm(value);
                for (int i = 0; i < p.Choices.Count; i++)
                {
                    if (ApiUtil.Norm(p.Choices[i]) == n)
                        return [i];
                }
            }
            if (double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double index))
                return [index];
            throw new ArgumentException($"'{value}' is not a choice of '{p.Key}'. Choices: {ApiUtil.List(p.Choices ?? [])}.");
        }

        if (p.Kind == ParamKind.Bool)
        {
            string n = ApiUtil.Norm(value);
            if (n is "true" or "on" or "yes" or "1")
                return [1];
            if (n is "false" or "off" or "no" or "0")
                return [0];
        }

        throw new ArgumentException($"'{p.Key}' is a {p.Kind} parameter: give numbers, not the text '{value}'.");
    }
}
