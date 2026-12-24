namespace SparkyEdit.PlaybackPipeline.SceneComposition;

using SparkyEdit.TimelinePanel.Core;
using System;

/// <summary>
/// Whether a clip is part of the 3D scene or a flat 2D layer slapped over it.
///   - 3D: the clip lives in the 3D scene. Its Z values (position, anchor, scale, rotation X / Y, ...) count and the camera sees it. Draw order is
///     decided ONLY by the distance from the camera (far first), never by the track it sits on.
///   - 2D: the clip has nothing to do with the 3D scene. It is drawn flat (orthographic, every Z value is ignored although it stays stored) on top of
///     everything 3D, and the track decides who is drawn over whom (a higher track is on top).
/// Video, image, text, project and sequence clips choose with the Transform effect's "3D" switch (default: 2D). Built-in 3D objects are always 3D.
/// A 2D sequence renders into one flat picture (like a video / project) so transitions and effects treat it as one piece; switched to 3D,
/// its Transform is applied in full to everything inside it in the outer 3D scene (and it cannot take transitions). Vector is a flat 2D layer.
/// An AUDIO clip has the same switch, but it is never part of the picture (<see cref="IsThreeD(Clip, int)"/> stays false for it): switched on, it is a speaker
/// standing in the 3D room at the Transform's Position, facing its Rotation, and its sound is ray traced (see <see cref="IsThreeDSound(Clip, int)"/>).
/// </summary>
public static class RenderMode
{
    public const string ParamKey = "mode3d";

    /// <summary>Whether the clip is 3D at its first frame. Code that knows the frame uses the overload below: the switch can be keyframed (a Hold key flips it mid-clip).</summary>
    public static bool IsThreeD(Clip clip) => IsThreeD(clip, 0);

    /// <summary>Whether the clip is 3D at this clip-local frame.</summary>
    public static bool IsThreeD(Clip clip, int localFrame)
    {
        if (clip.Type == ClipType.ThreeD)
            return true;

        if (clip.Type is not (ClipType.Video or ClipType.Project or ClipType.Image or ClipType.Sequence or ClipType.Text or ClipType.Particles or ClipType.Custom))
            return false;

        return ClipEffects.Get(ClipTemplates.EffectiveEffects(clip, clip.Start + localFrame), EffectRegistry.Transform.Ref, ParamKey, Math.Max(0, localFrame)).AsBool;
    }

    public const string TrackOrderKey = "trackOrder";

    /// <summary>
    /// Whether the clip is drawn by its track instead of its distance from the camera (the Transform "Track Order" switch). Such clips are drawn first, in timeline order (a higher track on top),
    /// and the 3D clips without the switch are drawn over them: a video with it on is the footage behind the 3D objects of a solved scene. A flat 2D clip with it on is drawn under the 3D scene too.
    /// </summary>
    public static bool IsTrackOrdered(Clip clip, int localFrame)
    {
        if (clip.Type is not (ClipType.Video or ClipType.Project or ClipType.Image or ClipType.Text or ClipType.Particles or ClipType.Custom or ClipType.ThreeD))
            return false;

        return ClipEffects.Get(ClipTemplates.EffectiveEffects(clip, clip.Start + localFrame), EffectRegistry.Transform.Ref, TrackOrderKey, Math.Max(0, localFrame)).AsBool;
    }

    /// <summary>Whether this audio clip is a 3D speaker at this clip-local frame (the Transform effect is on and its "3D" switch is on). False for every other clip type.</summary>
    public static bool IsThreeDSound(Clip clip, int localFrame)
    {
        if (clip.Type != ClipType.Audio)
            return false;

        EffectRef transform = EffectRegistry.Transform.Ref;
        ClipEffects? effects = ClipTemplates.EffectiveEffects(clip, clip.Start + localFrame);
        return ClipEffects.IsEnabled(effects, transform) && ClipEffects.Get(effects, transform, ParamKey, Math.Max(0, localFrame)).AsBool;
    }
}
