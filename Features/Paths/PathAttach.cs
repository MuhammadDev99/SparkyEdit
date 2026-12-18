namespace SparkyEdit.Paths;

using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;

/// <summary>
/// Attaching a path to clips: it writes Position keyframes (and Rotation keyframes when the object should face where it goes) onto the Transform effect
/// and nothing else; the clip does not remember the path. One call = ONE undo step. Locked tracks and clips without a Transform are skipped silently
/// (the rule of every effect edit, see EffectOperations).
/// </summary>
public static class PathAttach
{
    public const string PositionKey = "position";
    public const string RotationKey = "rotation";

    /// <summary>
    /// Bakes <paramref name="path"/> into every clip of <paramref name="clips"/> that can take it and returns how many did. A flat clip (2D layer, not switched to 3D)
    /// takes X and Y of the path and keeps its own Z; a 3D clip, a camera or a 3D speaker takes all three.
    /// Existing Position keys (and Rotation keys with <see cref="PathAttachOptions.OrientToPath"/>) are replaced: the path IS the movement.
    /// </summary>
    public static int Attach(IReadOnlyList<Clip> clips, MotionPath path, PathAttachOptions options)
    {
        if (clips.Count == 0)
            return 0;
        if (!path.IsValid)
            throw new ArgumentException("A path needs at least two knots.", nameof(path));

        EffectDef def = EffectRegistry.Transform;
        EffectRef transform = def.Ref;

        // Build everything first: a clip that cannot be baked must not leave a half-applied batch behind
        var plan = new List<(Clip Clip, ClipEffects? Next)>();
        foreach (Clip clip in clips)
        {
            if (clip.Track == null || clip.Track.IsLocked || !def.AppliesToClip(clip) || clip.Duration < 1)
                continue;

            int first = Math.Clamp(options.StartFrame, 0, clip.Duration - 1);
            Timeline timeline = clip.Track.Timeline;
            double canvasW = ScenePolicy.CanvasWorldHeight * timeline.Width / Math.Max(1, timeline.Height);
            bool flat = clip.Type == ClipType.Audio ? !RenderMode.IsThreeDSound(clip, first) : !RenderMode.IsThreeD(clip, first);

            ParamValue basePosition = ClipEffects.Get(clip.Effects, transform, PositionKey, first);
            ParamValue baseRotation = ClipEffects.Get(clip.Effects, transform, RotationKey, first);
            BakedPath baked = options.KeyPerKnot
                ? PathBaker.BakeKnots(path, options, clip.Duration, canvasW, ScenePolicy.CanvasWorldHeight, flat, basePosition, baseRotation)
                : PathBaker.Bake(path, options, clip.Duration, canvasW, ScenePolicy.CanvasWorldHeight, timeline.Height, flat, basePosition, baseRotation);

            ClipEffects? fx = clip.Effects;
            fx = ClipEffects.ClearKeys(fx, transform, PositionKey, first);
            fx = ClipEffects.WithKeysInserted(fx, transform, PositionKey, baked.Position);
            if (baked.Rotation != null)
            {
                fx = ClipEffects.ClearKeys(fx, transform, RotationKey, first);
                fx = ClipEffects.WithKeysInserted(fx, transform, RotationKey, baked.Rotation);
            }
            plan.Add((clip, fx));
        }
        if (plan.Count == 0)
            return 0;

        using var _ = ChangeTracker.Track(label: "Attach path");
        foreach ((Clip clip, ClipEffects? next) in plan)
        {
            if (!Equals(next, clip.Effects))
                clip.Effects = next;
        }
        return plan.Count;
    }
}
