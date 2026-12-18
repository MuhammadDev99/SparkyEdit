namespace SparkyEdit.AssetPanel;

using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;

/// <summary>
/// The starting look of a clip made from a custom world that hands the editor real 3D content (contract output <c>geometry</c>).
/// Such a world is only worth having in the 3D scene (the Scene Viewer's free camera, depth against other 3D layers, lights and shadows), so its clip starts with the
/// Transform effect's "3D" switch ON instead of making the person find it. It is only the starting value: the switch stays an ordinary, keyframable parameter, and
/// switching it off shows the world's flat picture (every capability has a fallback).
/// </summary>
public static class CustomWorldStyling
{
    /// <summary>The effects of a clip newly made from <paramref name="asset"/>: the 3D switch on for a world that provides geometry, otherwise null (nothing seeded, as before).</summary>
    public static ClipEffects? SeedNew(CustomAsset asset)
    {
        if (asset.Manifest is not { ProvidesWorld: true })
            return null;

        return ClipEffects.WithValue(null, EffectRegistry.Transform.Ref, RenderMode.ParamKey, new ParamValue(1.0), Components.All, 0, Interpolation.Hold);
    }
}
