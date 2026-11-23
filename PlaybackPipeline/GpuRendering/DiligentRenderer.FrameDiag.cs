namespace SparkyEdit.PlaybackPipeline.GpuRendering;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using SparkyEdit.PlaybackPipeline.SceneComposition;

/// <summary>
/// Temporary diagnostics (Logger group "FrameDiag"): one entry whenever what a renderer is asked to draw CHANGES (not every frame).
/// For each layer: its clip, whether it has a picture at all (a layer with no picture is skipped = nothing drawn), opacity, size, and every shader effect on it with its parameter values,
/// whether the renderer marked it failed (with the compiler's text), and whether its image sets reached the GPU. Everything is read-only and wrapped in try/catch: it can never break a frame.
/// To also see the finished frame as a PNG: set SPARKYEDIT_FX_DUMP=C:\some\folder before starting the app.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed unsafe partial class DiligentRenderer
{
    private string _frameDiagSignature = "";
    private int _frameDiagCount;

    private void LogFrameDiag(IReadOnlyList<RenderItem> items, string path)
    {
        try
        {
            if (items == null)
                return;

            var sb = new StringBuilder(512);
            sb.Append(path).Append(" | renderer 0x").Append(((long)_handle).ToString("X")).Append(" | ").Append(items.Count).Append(" item(s)");
            int drawable = 0;
            for (int i = 0; i < items.Count; i++)
            {
                RenderLayer layer = items[i].Layer;
                LayerPicture pic = items[i].Picture;
                string name = layer.Source.Asset?.Name ?? "?";
                bool hasPicture = pic.Texture != IntPtr.Zero;
                if (hasPicture)
                    drawable++;
                sb.Append("\n  [").Append(i).Append("] '").Append(name).Append("' ").Append(layer.Source.Asset?.GetType().Name ?? "?")
                  .Append(" | picture ").Append(hasPicture ? $"{pic.Width}x{pic.Height}{(pic.SharedId != 0 ? " shared" : "")}{(pic.HasAlpha ? " alpha" : "")}" : "MISSING (layer skipped, nothing drawn for it)")
                  .Append(" | opacity ").Append(layer.Opacity.ToString("0.###", CultureInfo.InvariantCulture))
                  .Append(" | source ").Append(layer.SourceWidth).Append('x').Append(layer.SourceHeight)
                  .Append(layer.InScene3D ? " | 3D" : "").Append(layer.BlendMode != 0 ? $" | blend {layer.BlendMode}" : "");

                if (layer.ShaderEffects is { Count: > 0 } effects)
                {
                    foreach (LayerEffect fx in effects)
                    {
                        sb.Append("\n      effect '").Append(fx.Def.Name).Append("' (index ").Append(fx.Def.ShaderIndex).Append(")");
                        sb.Append(" values=[");
                        for (int k = 0; k < Math.Min(fx.Values.Length, 16); k++)
                            sb.Append(k > 0 ? "," : "").Append(fx.Values[k].ToString("0.###", CultureInfo.InvariantCulture));
                        sb.Append(']');
                        if (fx.Def.ImageSets.Count > 0)
                        {
                            sb.Append(" image sets:");
                            foreach (EffectsPanel.EffectImageSet set in fx.Def.ImageSets)
                                sb.Append(' ').Append(set.Name).Append("@slot").Append(set.Slot).Append(_uploadedImageSets.Contains(set.Slot) ? "=on GPU" : "=NOT on GPU");
                        }

                        byte* buffer = stackalloc byte[1024];
                        int length = s_effectEntryPoint ? SR_GetEffectError(_handle, fx.Def.ShaderIndex, buffer, 1024) : 0;
                        if (length > 0)
                            sb.Append("\n        FAILED in the renderer: ").Append(System.Runtime.InteropServices.Marshal.PtrToStringUTF8((IntPtr)buffer));
                    }
                }
            }

            if (items.Count > 0 && drawable == 0)
                sb.Append("\n  !! none of the layers has a picture: the canvas stays empty (black)");

            string text = sb.ToString();
            // the signature leaves out the parts that change every frame (the clip's time): sizes, opacity, effects and their values do count
            if (text == _frameDiagSignature)
                return;
            _frameDiagSignature = text;
            if (++_frameDiagCount > 400)
                return; // a safety cap for a long session
            SparkyLogger.Log(text, "what the renderer was asked to draw", "FrameDiag");
        }
        catch (Exception ex)
        {
            SparkyLogger.Log("frame diagnostics failed: " + ex.Message, "FrameDiag", "FrameDiag");
        }
    }
}
