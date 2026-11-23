namespace SparkyEdit.TransitionControlsPanel;

using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.TransitionsPanel;
using System;

/// <summary>
/// The pure rules for the settings of ONE transition, shared by the commands, the live preview of a field being dragged and the project loader:
/// what a transition without settings means (the look's defaults at constant speed), clamping to the look's ranges, and "settings that equal the
/// defaults are stored as null" (so an untouched transition never carries data, and undo compares by value).
/// No Avalonia, no engine calls.
/// </summary>
public static class TransitionSettingsMath
{
    /// <summary>The definition behind a transition's asset (null: unknown look, or not a transition asset).</summary>
    public static TransitionDefinition? DefinitionOf(Transition tr) => tr.Asset is SparkyEdit.AssetPanel.TransitionAsset asset ? TransitionLibrary.Resolve(asset) : null;

    /// <summary>The full set of values a transition plays with: its settings, or the look's defaults when it has none.</summary>
    public static TransitionSettings Effective(TransitionDefinition? def, TransitionSettings? settings)
    {
        if (settings != null)
            return settings;
        float[]? d = def?.DefaultParams;
        var values = new TransitionSettings(d is { Length: > 0 } ? d[0] : 0f, d is { Length: > 1 } ? d[1] : 0f, d is { Length: > 2 } ? d[2] : 0f, d is { Length: > 3 } ? d[3] : 0f);
        for (int i = TransitionSettings.MaxParams; d != null && i < TransitionSettings.MaxPairParams && i < d.Length; i++)
            values = values.WithParam(i, d[i]); // a pair transition has up to 15 values
        return values;
    }

    /// <summary>The value brought into the parameter's range and onto its step (NaN / infinity: the default).</summary>
    public static float Clamp(TransitionParam p, double value) => p.Constrain(value);

    /// <summary>null when <paramref name="settings"/> are the defaults of the look at constant speed (nothing to store), otherwise the settings themselves.</summary>
    public static TransitionSettings? Normalize(TransitionDefinition? def, TransitionSettings? settings)
    {
        if (settings == null)
            return null;
        if (settings.Curve != null && settings.Curve.IsLinear)
            settings = settings with { Curve = null };
        if (settings.Curve != null || settings.Sound != null || settings.SoundVolume != TransitionSettings.DefaultSoundVolume || settings.SoundStretch)
            return settings; // a speed curve, a chosen sound or a sound level is data too
        TransitionSettings defaults = Effective(def, null);
        for (int i = 0; i < TransitionSettings.MaxPairParams; i++)
        {
            if (settings[i] != defaults[i])
                return settings;
        }
        return null;
    }

    /// <summary>The settings after parameter <paramref name="index"/> is set to <paramref name="value"/> (clamped), normalised.</summary>
    public static TransitionSettings? WithParam(TransitionDefinition? def, TransitionSettings? current, int index, double value)
    {
        if (def == null || index < 0 || index >= def.Params.Count)
            return current;
        TransitionSettings next = Effective(def, current).WithParam(index, Clamp(def.Params[index], value));
        return Normalize(def, next);
    }

    /// <summary>The settings with parameter <paramref name="index"/> back at the look's default.</summary>
    public static TransitionSettings? ResetParam(TransitionDefinition? def, TransitionSettings? current, int index)
    {
        if (def == null || index < 0 || index >= def.Params.Count)
            return current;
        return WithParam(def, current, index, def.Params[index].Default);
    }

    /// <summary>The settings with the sound effect replaced (null = None, which is what an untouched transition has), normalised.</summary>
    public static TransitionSettings? WithSound(TransitionDefinition? def, TransitionSettings? current, string? sound) =>
        Normalize(def, Effective(def, current) with { Sound = sound == TransitionSfx.None ? null : sound });

    /// <summary>The sound level in percent brought into 0..<see cref="TransitionSfx.MaxVolume"/> (NaN / infinity: the default).</summary>
    public static float ClampVolume(double percent) =>
        double.IsFinite(percent) ? (float)Math.Clamp(Math.Round(percent), 0.0, TransitionSfx.MaxVolume) : TransitionSettings.DefaultSoundVolume;

    /// <summary>The settings with "stretch the audio asset to the transition's length" switched on or off (off = the default, which stores nothing), normalised.</summary>
    public static TransitionSettings? WithSoundStretch(TransitionDefinition? def, TransitionSettings? current, bool stretch) =>
        Normalize(def, Effective(def, current) with { SoundStretch = stretch });

    /// <summary>The settings with the sound effect's level replaced (100 = the default, which stores nothing), normalised.</summary>
    public static TransitionSettings? WithSoundVolume(TransitionDefinition? def, TransitionSettings? current, double percent) =>
        Normalize(def, Effective(def, current) with { SoundVolume = ClampVolume(percent) });

    /// <summary>The settings with the speed curve replaced (null or linear = constant speed), normalised.</summary>
    public static TransitionSettings? WithCurve(TransitionDefinition? def, TransitionSettings? current, SpeedCurve? curve)
    {
        if (curve != null && curve.IsLinear)
            curve = null;
        return Normalize(def, Effective(def, current) with { Curve = curve });
    }
}
