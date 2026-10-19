namespace SparkyEdit.PlaybackPipeline.SceneComposition;

using SparkyEdit.TimelinePanel.Core;

/// <summary>
/// Whether a clip is part of the 3D scene or a flat 2D layer slapped over it.
///   - 3D: the clip lives in the 3D scene. Its Z values (position, anchor, scale, rotation X / Y, ...) count and the camera sees it. Draw order is
///     decided ONLY by the distance from the camera (far first), never by the track it sits on.
///   - 2D: the clip has nothing to do with the 3D scene. It is drawn flat (orthographic, every Z value is ignored although it stays stored) on top of
///     everything 3D, and the track decides who is drawn over whom (a higher track is on top).
/// Video and image clips choose with the Transform effect's "3D" switch (default: 2D). Built-in 3D objects are always 3D. Everything else (sequence, text,
/// vector) is a flat 2D layer.
/// </summary>
public static class RenderMode
{
    public const string ParamKey = "mode3d";

    public static bool IsThreeD(Clip clip)
    {
        if (clip.Type == ClipType.ThreeD)
            return true;

        if (clip.Type is not (ClipType.Video or ClipType.Image))
            return false;

        // Not animatable: the frame does not matter
        return ClipEffects.Get(clip.Effects, EffectRegistry.Transform.Ref, ParamKey, 0).AsBool;
    }
}
