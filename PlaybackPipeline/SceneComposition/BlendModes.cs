namespace SparkyEdit.PlaybackPipeline.SceneComposition;

using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;

/// <summary>
/// The blend modes of the Opacity effect's "Blend Mode" parameter. The index is what is stored in project files and what the renderer's SR_SetLastDrawBlend gets (0 = Normal = no extra pass).
/// ONLY ADD AT THE END. The same order is used by Native/SceneRenderer/Shaders/BlendShaders.h (SparkyBlend).
/// </summary>
public static class BlendModes
{
    public const string ParamKey = "blendMode";

    public static readonly IReadOnlyList<string> Names =
    [
        "Normal", "Darken", "Multiply", "Color Burn", "Linear Burn",
        "Lighten", "Screen", "Color Dodge", "Add",
        "Overlay", "Soft Light", "Hard Light", "Linear Light", "Vivid Light", "Pin Light",
        "Difference", "Exclusion", "Subtract", "Divide",
        "Hue", "Saturation", "Color", "Luminosity",
    ];

    /// <summary>The clip's blend mode index at this clip-local frame (0 = Normal). A clip without the Opacity effect, or with it switched off, is Normal.</summary>
    public static int Of(Clip clip, int localFrame)
    {
        EffectRef opacity = EffectRegistry.Opacity.Ref;
        if (!ClipEffects.IsEnabled(clip.Effects, opacity))
            return 0;
        int i = (int)Math.Round(ClipEffects.Get(clip.Effects, opacity, ParamKey, Math.Max(0, localFrame)).X);
        return i < 0 || i >= Names.Count ? 0 : i;
    }
}
