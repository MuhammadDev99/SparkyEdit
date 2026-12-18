using System;
using System.Collections.Generic;
using System.Linq;
using SparkyEdit.AssetPanel;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using AssetCore = SparkyEdit.AssetPanel.Core;

namespace SparkyEdit.TimelinePanel.Core;

/// <summary>
/// Edits of shared transforms (see <see cref="SharedTransformAsset"/>): making one, putting clips in it or taking them out, and changing its movement.
/// Every call is ONE undo step. Must run on the UI thread, like every model edit.
///
/// FRAMES here are frames of the TIMELINE the clips sit in, NOT clip-local frames (unlike <see cref="EffectOperations"/>): a group's movement is the same for every member at the
/// same moment, so its keys have to be where the playhead is, whenever each member starts.
/// Rules shared with the effect edits: a clip on a locked track, or one that has no Transform (audio, an adjustment layer), is skipped silently.
/// </summary>
public static partial class SharedTransforms
{
    /// <summary>The parameters of the Transform effect a group has. Opacity and the rest stay with each clip, because they are not movement.</summary>
    private static readonly string[] GroupKeys = ["position", "rotation", "scale", "anchor"];

    /// <summary>True when <paramref name="clip"/> can join a group: it is not on a locked track and it has a Transform to move.</summary>
    public static bool CanJoin(Clip clip) =>
        clip.Track != null && !clip.Track.IsLocked && EffectRegistry.Transform.AppliesToClip(clip);

    /// <summary>
    /// Makes a new, empty group (it moves nothing yet) and puts it in the asset panel. A second group is another call. <paramref name="name"/> null = "Shared Transform", "Shared Transform 2" ...
    /// Like adding an adjustment layer, it is not an undo step of its own.
    /// </summary>
    public static SharedTransformAsset Create(string? name = null)
    {
        var asset = new SharedTransformAsset { Name = string.IsNullOrWhiteSpace(name) ? UniqueName("Shared Transform") : name.Trim() };
        AssetCore.Instance.Add(asset);
        return asset;
    }

    /// <summary>
    /// Puts the clips in the group. A clip has at most one, so one that already has another group leaves it (the new one replaces it). Clips that cannot join are skipped.
    /// Nothing jumps when a clip joins a group that has not been edited: its movement is empty, and it only changes the clip once the group moves.
    /// </summary>
    public static void Apply(IReadOnlyList<Clip> clips, SharedTransformAsset asset)
    {
        ArgumentNullException.ThrowIfNull(clips);
        ArgumentNullException.ThrowIfNull(asset);
        if (clips.Count == 0)
            return;

        using var _ = ChangeTracker.Track(label: "Add to " + asset.Name);
        foreach (Clip clip in clips)
        {
            if (CanJoin(clip) && !ReferenceEquals(clip.SharedTransform, asset))
                clip.SharedTransform = asset;
        }
    }

    /// <summary>Takes the clips out of their group. They go back to their own movement. Clips that have no group, or are on a locked track, are skipped.</summary>
    public static void Remove(IReadOnlyList<Clip> clips)
    {
        ArgumentNullException.ThrowIfNull(clips);
        if (!clips.Any(c => c.SharedTransform != null && c.Track is { IsLocked: false }))
            return;

        using var _ = ChangeTracker.Track(label: "Remove Shared Transform");
        foreach (Clip clip in clips)
        {
            if (clip.SharedTransform != null && clip.Track is { IsLocked: false })
                clip.SharedTransform = null;
        }
    }

    /// <summary>The clips that are members of <paramref name="asset"/>, in every timeline that is open.</summary>
    public static IReadOnlyList<Clip> MembersOf(SharedTransformAsset asset)
    {
        ArgumentNullException.ThrowIfNull(asset);
        var result = new List<Clip>();
        foreach (Timeline timeline in TimelineEditor.Timeline.GetAll())
        {
            foreach (Clip clip in timeline.Clips)
            {
                if (ReferenceEquals(clip.SharedTransform, asset))
                    result.Add(clip);
            }
        }
        return result;
    }

    /// <summary>
    /// True when at least one member of the group is part of the 3D scene at <paramref name="frame"/> (a frame of the timeline; the 2D / 3D switch can be keyframed, so each member is asked at its own local frame).
    /// A group of only 2D clips is a flat group: Z of position, pivot and scale and the X / Y rotation do nothing for it. ONE 3D member gives the whole group depth (its 2D members just ignore those values,
    /// exactly as a flat clip ignores the Z values it stores). This is the single rule the Effect Controls, the viewers and the tests use.
    /// </summary>
    public static bool HasDepth(SharedTransformAsset asset, int frame = 0)
    {
        ArgumentNullException.ThrowIfNull(asset);
        foreach (Clip clip in MembersOf(asset))
        {
            if (RenderMode.IsThreeD(clip, Math.Max(0, frame - clip.Start)))
                return true;
        }
        return false;
    }

    /// <summary>
    /// The components of a group parameter that are shown and editable at <paramref name="frame"/>: all three axes when <see cref="HasDepth"/>, otherwise what a flat layer uses
    /// (X / Y of position, pivot and scale, the Z roll of rotation). The values of the hidden components stay stored.
    /// </summary>
    public static Components ShownComponents(SharedTransformAsset asset, string key, int frame)
    {
        RequireKey(key);
        if (HasDepth(asset, frame))
            return Components.X | Components.Y | Components.Z;
        return key == "rotation" ? Components.Z : Components.X | Components.Y;
    }

    /// <summary>
    /// Sets one parameter of the group's movement at <paramref name="frame"/> of the timeline: <c>position</c> (how far the group has moved, percent of the canvas),
    /// <c>rotation</c> (degrees), <c>scale</c> (percent) or <c>anchor</c> (the pivot, percent of the canvas from its centre; it never moves the members by itself).
    /// A parameter that is not animated is simply set (it has no time); an animated one gets a key at <paramref name="frame"/>.
    /// </summary>
    public static void SetParam(SharedTransformAsset asset, string key, ParamValue value, Components mask, int frame)
    {
        ArgumentNullException.ThrowIfNull(asset);
        ParamDef param = RequireKey(key);
        for (int i = 0; i < 4; i++)
        {
            if ((mask & ComponentsInfo.FromIndex(i)) != 0 && !double.IsFinite(value[i]))
                throw EffectErrors.NotFinite(param.Label);
        }

        Edit(asset, "Set " + param.Label, () => ClipEffects.WithValue(asset.Effects, EffectRegistry.Transform.Ref, key, value, mask, Math.Max(0, frame), Interpolation.Linear));
    }

    /// <summary>One parameter change of a group: which parameter, the new value and which of its components are written.</summary>
    public readonly record struct ParamChange(string Key, ParamValue Value, Components Mask);

    /// <summary>
    /// Sets several parameters of the group's movement in ONE undo step (a turn about a point changes Rotation and Position together, moving the pivot changes Anchor and Position).
    /// Same rules as <see cref="SetParam"/> for each one.
    /// </summary>
    public static void SetParams(SharedTransformAsset asset, string label, IReadOnlyList<ParamChange> changes, int frame)
    {
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentNullException.ThrowIfNull(changes);
        ClipEffects? before = asset.Effects;
        ClipEffects? after = ApplyChanges(before, changes, frame);
        if (Equals(before, after))
            return;

        using var _ = ChangeTracker.Track(label: label);
        asset.Effects = after;
        ChangeTracker.RecordSharedTransform(asset, before, after);
        AssetCore.Instance.NotifySharedTransformChanged(asset);
    }

    /// <summary>Like <see cref="PreviewParam"/> for several parameters: shows them while the mouse drags, WITHOUT an undo step. End it with <see cref="EndPreview"/>.</summary>
    public static void PreviewParams(SharedTransformAsset asset, ClipEffects? basis, IReadOnlyList<ParamChange> changes, int frame)
    {
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentNullException.ThrowIfNull(changes);
        asset.Effects = ApplyChanges(basis, changes, frame);
        AssetCore.Instance.NotifySharedTransformChanged(asset);
    }

    private static ClipEffects? ApplyChanges(ClipEffects? from, IReadOnlyList<ParamChange> changes, int frame)
    {
        ClipEffects? result = from;
        foreach (ParamChange change in changes)
        {
            ParamDef param = RequireKey(change.Key);
            for (int i = 0; i < 4; i++)
            {
                if ((change.Mask & ComponentsInfo.FromIndex(i)) != 0 && !double.IsFinite(change.Value[i]))
                    throw EffectErrors.NotFinite(param.Label);
            }
            result = ClipEffects.WithValue(result, EffectRegistry.Transform.Ref, change.Key, change.Value, change.Mask, Math.Max(0, frame), Interpolation.Linear);
        }
        return result;
    }

    /// <summary>Turns the animation of one parameter of the group on or off (the stopwatch). Turning it on starts an empty set of keys (the next <see cref="SetParam"/> adds the first); turning it off keeps the value at <paramref name="frame"/>.</summary>
    public static void SetAnimated(SharedTransformAsset asset, string key, bool animated, int frame)
    {
        ArgumentNullException.ThrowIfNull(asset);
        ParamDef param = RequireKey(key);
        Edit(asset, (animated ? "Animate " : "Stop animating ") + param.Label, () => ClipEffects.WithAnimated(asset.Effects, EffectRegistry.Transform.Ref, key, animated, Math.Max(0, frame)));
    }

    /// <summary>The group's value of one parameter at <paramref name="frame"/> of the timeline (its default when nothing was set).</summary>
    public static ParamValue GetParam(SharedTransformAsset asset, string key, int frame)
    {
        ArgumentNullException.ThrowIfNull(asset);
        RequireKey(key);
        return ClipEffects.Get(asset.Effects, EffectRegistry.Transform.Ref, key, Math.Max(0, frame));
    }

    /// <summary>
    /// Shows a value while a field is being dragged: the group's movement becomes <paramref name="basis"/> with <paramref name="key"/> set to <paramref name="value"/>, WITHOUT an undo step.
    /// The drag must end with <see cref="EndPreview"/> (which puts <paramref name="basis"/> back, so that <see cref="SetParam"/> records the real change from the real "before").
    /// </summary>
    public static void PreviewParam(SharedTransformAsset asset, ClipEffects? basis, string key, ParamValue value, Components mask, int frame)
    {
        ArgumentNullException.ThrowIfNull(asset);
        RequireKey(key);
        asset.Effects = ClipEffects.WithValue(basis, EffectRegistry.Transform.Ref, key, value, mask, Math.Max(0, frame), Interpolation.Linear);
        AssetCore.Instance.NotifySharedTransformChanged(asset);
    }

    /// <summary>Ends a <see cref="PreviewParam"/> drag: the group's movement goes back to <paramref name="basis"/> (the value before the drag).</summary>
    public static void EndPreview(SharedTransformAsset asset, ClipEffects? basis)
    {
        ArgumentNullException.ThrowIfNull(asset);
        asset.Effects = basis;
        AssetCore.Instance.NotifySharedTransformChanged(asset);
    }

    /// <summary>Like <see cref="GetParam"/>, for a movement that is not the group's current one (the value before a drag).</summary>
    public static ParamValue GetParamFrom(ClipEffects? effects, string key, int frame)
    {
        RequireKey(key);
        return ClipEffects.Get(effects, EffectRegistry.Transform.Ref, key, Math.Max(0, frame));
    }

    private static void Edit(SharedTransformAsset asset, string label, Func<ClipEffects?> change)
    {
        ClipEffects? before = asset.Effects;
        ClipEffects? after = change();
        if (Equals(before, after))
            return;

        using var _ = ChangeTracker.Track(label: label);
        asset.Effects = after;
        ChangeTracker.RecordSharedTransform(asset, before, after);
        AssetCore.Instance.NotifySharedTransformChanged(asset);
    }

    private static ParamDef RequireKey(string key)
    {
        if (Array.IndexOf(GroupKeys, key) < 0)
            throw new ArgumentException($"A shared transform has {string.Join(", ", GroupKeys)}, not '{key}'.");
        return EffectRegistry.Transform.FindParam(key) ?? throw EffectErrors.UnknownParam(EffectRegistry.Transform.Id, key);
    }

    private static string UniqueName(string baseName)
    {
        var used = new HashSet<string>(AssetCore.Instance.GetProjectItems().SharedTransforms.Select(a => a.Name), StringComparer.OrdinalIgnoreCase);
        if (!used.Contains(baseName))
            return baseName;
        for (int n = 2; ; n++)
        {
            string candidate = baseName + " " + n;
            if (!used.Contains(candidate))
                return candidate;
        }
    }
}
