using System;
using System.Collections.Generic;
using SparkyEdit.AssetPanel;
using AssetCore = SparkyEdit.AssetPanel.Core;

namespace SparkyEdit.TimelinePanel.Core;

/// <summary>
/// The rest of the group's controls, the ones a clip's effect rows have too: reset a parameter or all of them, delete keys, add or remove a key at the playhead, find the neighbouring keys,
/// move, delete and re-shape keys. Same rules as <see cref="SetParam"/>: frames are frames of the TIMELINE, every call is ONE undo step.
/// </summary>
public static partial class SharedTransforms
{
    /// <summary>Puts one parameter back to its default (its keys go with it, as the reset button of an effect row does).</summary>
    public static void ResetParam(SharedTransformAsset asset, string key, int frame)
    {
        ArgumentNullException.ThrowIfNull(asset);
        ParamDef param = RequireKey(key);
        Edit(asset, "Reset " + param.Label, () => ClipEffects.ResetParam(asset.Effects, EffectRegistry.Transform.Ref, key, Math.Max(0, frame)));
    }

    /// <summary>Puts the whole group back to "does nothing": position, rotation, scale and pivot at their defaults, keys deleted.</summary>
    public static void ResetAll(SharedTransformAsset asset, int frame)
    {
        ArgumentNullException.ThrowIfNull(asset);
        Edit(asset, "Reset " + asset.Name, () => ClipEffects.ResetEffect(asset.Effects, EffectRegistry.Transform.Ref, Math.Max(0, frame)));
    }

    /// <summary>Deletes the keys of one parameter, or of all four when <paramref name="key"/> is null. The value at <paramref name="frame"/> stays.</summary>
    public static void ClearKeys(SharedTransformAsset asset, string? key, int frame)
    {
        ArgumentNullException.ThrowIfNull(asset);
        if (key != null)
            RequireKey(key);
        Edit(asset, "Delete keyframes", () => ClipEffects.ClearKeys(asset.Effects, EffectRegistry.Transform.Ref, key, Math.Max(0, frame)));
    }

    /// <summary>The diamond: adds a key of <paramref name="key"/> at <paramref name="frame"/>, or removes the one that is there.</summary>
    public static void ToggleKey(SharedTransformAsset asset, string key, int frame)
    {
        ArgumentNullException.ThrowIfNull(asset);
        ParamDef param = RequireKey(key);
        Edit(asset, "Keyframe " + param.Label, () => ClipEffects.WithKeyToggled(asset.Effects, EffectRegistry.Transform.Ref, key, Math.Max(0, frame)));
    }

    /// <summary>The keys of one parameter, in frames of the timeline (empty when it is not animated).</summary>
    public static IReadOnlyList<Keyframe> KeysOf(SharedTransformAsset asset, string key)
    {
        ArgumentNullException.ThrowIfNull(asset);
        RequireKey(key);
        return ClipEffects.KeysOf(asset.Effects, EffectRegistry.Transform.Ref, key);
    }

    /// <summary>The frame of the nearest key before or after <paramref name="frame"/>, or null when there is none (the previous / next key buttons).</summary>
    public static int? NeighbourKey(SharedTransformAsset asset, string key, int frame, bool forward)
    {
        ArgumentNullException.ThrowIfNull(asset);
        RequireKey(key);
        ClipEffects.NeighbourKeys(asset.Effects, EffectRegistry.Transform.Ref, key, frame, out int? previous, out int? next);
        return forward ? next : previous;
    }

    /// <summary>Moves keys of one parameter by <paramref name="delta"/> frames (the frames named are where they are now).</summary>
    public static void MoveKeys(SharedTransformAsset asset, string key, HashSet<int> frames, int delta)
    {
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentNullException.ThrowIfNull(frames);
        RequireKey(key);
        if (delta == 0 || frames.Count == 0)
            return;
        Edit(asset, "Move keyframes", () => ClipEffects.WithKeysMoved(asset.Effects, EffectRegistry.Transform.Ref, key, frames, delta, int.MaxValue));
    }

    /// <summary>Deletes keys of one parameter.</summary>
    public static void DeleteKeys(SharedTransformAsset asset, string key, HashSet<int> frames)
    {
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentNullException.ThrowIfNull(frames);
        RequireKey(key);
        if (frames.Count == 0)
            return;
        Edit(asset, "Delete keyframes", () => ClipEffects.WithKeysDeleted(asset.Effects, EffectRegistry.Transform.Ref, key, frames));
    }

    /// <summary>Changes the value of the key at <paramref name="frame"/>.</summary>
    public static void SetKeyValue(SharedTransformAsset asset, string key, int frame, ParamValue value, Components mask)
    {
        ArgumentNullException.ThrowIfNull(asset);
        RequireKey(key);
        Edit(asset, "Edit keyframe", () => ClipEffects.WithKeyValue(asset.Effects, EffectRegistry.Transform.Ref, key, frame, value, mask));
    }

    /// <summary>Changes how the segments that start at these keys are interpolated.</summary>
    public static void SetKeyInterpolation(SharedTransformAsset asset, string key, HashSet<int> frames, Interpolation interpolation)
    {
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentNullException.ThrowIfNull(frames);
        RequireKey(key);
        Edit(asset, "Change keyframes", () => ClipEffects.WithKeyInterpolation(asset.Effects, EffectRegistry.Transform.Ref, key, frames, interpolation));
    }

    /// <summary>Sets or clears the speed curve of the segments that start at these keys.</summary>
    public static void SetKeySpeedCurve(SharedTransformAsset asset, string key, HashSet<int> frames, SpeedCurve? curve)
    {
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentNullException.ThrowIfNull(frames);
        RequireKey(key);
        Edit(asset, "Speed curve", () => ClipEffects.WithKeySpeedCurve(asset.Effects, EffectRegistry.Transform.Ref, key, frames, curve));
    }

    /// <summary>The group's on / off switch (the power button). Off = the members are drawn with their own movement only; the group keeps its values and keys.</summary>
    public static void SetEnabled(SharedTransformAsset asset, bool enabled)
    {
        ArgumentNullException.ThrowIfNull(asset);
        if (IsEnabled(asset) == enabled)
            return;
        Edit(asset, (enabled ? "Turn on " : "Turn off ") + asset.Name, () => ClipEffects.WithEnabled(asset.Effects, EffectRegistry.Transform.Ref, enabled));
    }

    /// <summary>True unless the group was switched off.</summary>
    public static bool IsEnabled(SharedTransformAsset asset)
    {
        ArgumentNullException.ThrowIfNull(asset);
        return ClipEffects.IsEnabled(asset.Effects, EffectRegistry.Transform.Ref);
    }

    /// <summary>Median point: the members turn and scale about the group's one pivot. Individual origins: each about its own centre. One undo step.</summary>
    public static void SetPivotMode(SharedTransformAsset asset, SharedPivotMode mode)
    {
        ArgumentNullException.ThrowIfNull(asset);
        if (asset.PivotMode == mode)
            return;

        SharedPivotMode before = asset.PivotMode;
        using var _ = ChangeTracker.Track(label: "Pivot: " + (mode == SharedPivotMode.Individual ? "Individual Origins" : "Median Point"));
        asset.PivotMode = mode;
        ChangeTracker.RecordSharedTransform(asset, asset.Effects, asset.Effects, before, mode);
        AssetCore.Instance.NotifySharedTransformChanged(asset);
    }
}
