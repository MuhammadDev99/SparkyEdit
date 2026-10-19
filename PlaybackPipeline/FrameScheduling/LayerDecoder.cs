namespace SparkyEdit.PlaybackPipeline.FrameScheduling;

using SparkyEdit.AssetPanel;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.Versioning;
using SparkyEdit.PlaybackPipeline.GpuRendering;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.PlaybackPipeline.VideoAndImageDecoding;

/// <summary>
/// Everything needed to decode one layer, copied out of the editor on the UI thread (so the decoding thread never touches the
/// timeline while the user edits it). <see cref="Owner"/> is the timeline clip's id: the decoder service keeps one read position per
/// (file, owner), so two clips of the same file at different source times never fight over one position.
/// </summary>
public sealed record LayerSource(string? ProxyPath, string OriginalPath, double Seconds, int Owner, string? AssetName, bool IsStill = false, PrimitiveShape? Shape = null, ModelAsset? Model = null)
{
    public static string? ProxyPathOf(Asset asset) => asset switch
    {
        VideoAsset v => v.VideoProxyMetadata?.FilePath,
        ImageAsset i => i.ProxyMetadata?.FilePath,
        _ => null,
    };

    public static string OriginalPathOf(Asset asset)
    {
        string? path = asset switch
        {
            VideoAsset v => v.Metadata?.FilePath,
            ImageAsset i => i.Metadata?.FilePath,
            _ => null,
        };
        return string.IsNullOrEmpty(path) ? asset.SourcePath : path;
    }

    /// <summary>UI thread: copies what is needed to decode the layer.</summary>
    public static LayerSource From(ResolvedLayer layer, bool preferProxy)
        => new(preferProxy ? ProxyPathOf(layer.Asset) : null, OriginalPathOf(layer.Asset), layer.SourceSeconds, layer.Clip.Id, layer.Asset.Name, layer.Asset is ImageAsset, (layer.Asset as PrimitiveAsset)?.Shape, layer.Asset as ModelAsset);
}

/// <summary>What <see cref="LayerDecoder.DecodeScene"/> found, for the viewer's info strip.</summary>
/// <param name="Decoded">How many layers produced a picture.</param>
/// <param name="TopAsset">Name of the topmost layer that decoded (what the info strip describes).</param>
/// <param name="TopUsedProxy">The topmost decoded layer came from a proxy file.</param>
/// <param name="DecodeMs">Time for all layers of the frame.</param>
/// <param name="FirstError">Why the first failed layer failed (null when none did).</param>
public readonly record struct DecodeSummary(int Decoded, string? TopAsset, bool TopUsedProxy, long DecodeMs, string? FirstError);

/// <summary>
/// Turns the layers of a scene into GPU pictures through <see cref="VideoDecoderService"/>. No pixel is copied: each picture is the
/// decoder's own RGB texture, borrowed, so draw it before the decoder produces more pictures of the same clip.
/// Call it on the thread that draws, right before drawing (<see cref="VideoSurface.DecodeAndPresent"/> does exactly that).
/// </summary>
[SupportedOSPlatform("windows")]
public static class LayerDecoder
{
    /// <summary>
    /// Decodes one layer. The proxy file is used as soon as it exists; while it does not (never made, being rebuilt in the background) the
    /// ORIGINAL is shown instead, and a proxy that exists but cannot be decoded falls back to the original too.
    /// </summary>
    public static bool TryDecode(LayerSource source, out GpuVideoFrame frame, out bool usedProxy, out string? error)
    {
        VideoDecoderService service = VideoDecoderService.Instance;
        usedProxy = false;
        error = null;
        frame = default;

        if (source.Shape != null || source.Model != null)
        {
            error = "A 3D object is drawn by LayerDecoder.DecodeScene, not by the video decoder.";
            return false;
        }

        // VideoDecoder.dll decodes VIDEO (FFmpeg + D3D11VA). A native crash cannot be caught in .NET, so a still image must never reach it:
        // stills have their own path (CPU decode in the background, one cached GPU texture)
        if (source.IsStill)
            return TryDecodeStill(source, out frame, out usedProxy, out error);

        string? proxy = !string.IsNullOrEmpty(source.ProxyPath) && File.Exists(source.ProxyPath) ? source.ProxyPath : null;

        if (proxy != null
            && service.TryGetFrame(proxy, source.Seconds, out frame, source.Owner) && frame.RgbTexture != IntPtr.Zero)
        {
            usedProxy = true;
            return true;
        }

        if (service.TryGetFrame(source.OriginalPath, source.Seconds, out frame, source.Owner))
        {
            if (frame.RgbTexture != IntPtr.Zero)
                return true;
            error = "The decoder returned no RGB texture.";
            return false;
        }

        error = service.LastError ?? "Could not decode " + source.OriginalPath;
        return false;
    }

    /// <summary>
    /// A still image: its cached GPU texture, or false while it is still loading (<see cref="ImageTextureService.ImageReady"/> says when to draw again).
    /// The picture is wrapped as a <see cref="GpuVideoFrame"/> (only the size and the RGB texture are filled) so the rest of the pipeline is unchanged.
    /// </summary>
    private static bool TryDecodeStill(LayerSource source, out GpuVideoFrame frame, out bool usedProxy, out string? error)
    {
        ImageTextureService images = ImageTextureService.Instance;
        frame = default;
        usedProxy = false;
        error = null;

        string? proxy = !string.IsNullOrEmpty(source.ProxyPath) && File.Exists(source.ProxyPath) ? source.ProxyPath : null;
        if (proxy != null)
        {
            ImageState proxyState = images.TryGet(proxy, out ImageTexture proxyTexture);
            if (proxyState == ImageState.Ready)
            {
                usedProxy = true;
                frame = ToFrame(proxyTexture);
                return true;
            }
            if (proxyState == ImageState.Loading)
            {
                error = "Loading image...";
                return false;
            }
            // proxy failed: show the original
        }

        ImageState state = images.TryGet(source.OriginalPath, out ImageTexture texture);
        if (state == ImageState.Ready)
        {
            frame = ToFrame(texture);
            return true;
        }

        error = state == ImageState.Loading ? "Loading image..." : images.LastError ?? "Could not load " + source.OriginalPath;
        return false;
    }

    private static GpuVideoFrame ToFrame(ImageTexture t) => new()
    {
        Width = t.Width,
        Height = t.Height,
        DisplayAspect = t.Height > 0 ? (double)t.Width / t.Height : 1.0,
        RgbTexture = t.Texture,
        RgbDxgiFormat = 87,   // DXGI_FORMAT_B8G8R8A8_UNORM, like the decoder's own pictures
        HasAlpha = t.HasAlpha,
    };

    /// <summary>
    /// Decodes every layer of the scene, one after the other, into <paramref name="items"/> (cleared first), bottom layer first.
    /// <paramref name="sources"/>[i] belongs to <paramref name="scene"/>.Layers[i]. A layer that fails is left out and the others are still drawn.
    /// </summary>
    public static DecodeSummary DecodeScene(RenderScene scene, IReadOnlyList<LayerSource> sources, List<RenderItem> items)
    {
        items.Clear();
        ImageTextureService.Instance.BeginFrame();   // the previous frame is drawn: image textures retired meanwhile can be freed now
        PrimitiveTextureCache.Instance.BeginFrame();
        long start = Stopwatch.GetTimestamp();
        string? topAsset = null;
        bool topProxy = false;
        string? firstError = null;

        for (int i = 0; i < scene.Layers.Count && i < sources.Count; i++)
        {
            LayerSource source = sources[i];

            if (source.Shape is PrimitiveShape shape)
            {
                // Built-in 3D object, real geometry: the renderer draws the mesh from the layer's MeshWorld, there is no picture to decode
                if (DiligentRenderer.MeshSupported)
                {
                    items.Add(new RenderItem(scene.Layers[i], default, shape));
                    topAsset = source.AssetName;
                    topProxy = false;
                    continue;
                }

                // The renderer (an older SceneRenderer.dll, or the mesh pipeline failed to build) has no meshes: the picture is rendered on the CPU
                // (rotation baked in) and cached as a texture
                if (PrimitiveTextureCache.Instance.TryGet(shape, scene.Layers[i].BakedRotation, scene.Layers[i].PerspectiveCamera, out IntPtr texture, out int side, out string? primitiveError))
                {
                    items.Add(new RenderItem(scene.Layers[i], new LayerPicture(texture, side, side, HasAlpha: true)));
                    topAsset = source.AssetName;
                    topProxy = false;
                }
                else
                {
                    firstError ??= primitiveError;
                }
                continue;
            }

            if (source.Model is ModelAsset model)
            {
                // Imported glTF model: drawn on the CPU (rotation baked in) and cached as a texture. The path is made again from the zip when it is missing.
                string modelPath = ModelImporter.ResolvePath(model);
                if (modelPath.Length == 0)
                {
                    firstError ??= "The 3D model file is missing: " + model.SourcePath;
                    continue;
                }

                // The renderer can draw it as real, textured geometry: no picture, the renderer uploads the model itself
                if (DiligentRenderer.ModelSupported)
                {
                    ModelData? data = ModelImporter.TryLoad(modelPath, out string? loadError);
                    if (data != null)
                    {
                        items.Add(new RenderItem(scene.Layers[i], default, null, data, model.TextureFilter));
                        topAsset = source.AssetName;
                        topProxy = false;
                    }
                    else
                    {
                        firstError ??= loadError;
                    }
                    continue;
                }

                if (PrimitiveTextureCache.Instance.TryGetModel(modelPath, model.TextureFilter, scene.Layers[i].BakedRotation, scene.Layers[i].PerspectiveCamera, out IntPtr modelTexture, out int modelSide, out string? modelError))
                {
                    items.Add(new RenderItem(scene.Layers[i], new LayerPicture(modelTexture, modelSide, modelSide, HasAlpha: true)));
                    topAsset = source.AssetName;
                    topProxy = false;
                }
                else
                {
                    firstError ??= modelError;
                }
                continue;
            }

            bool ok = TryDecode(source, out GpuVideoFrame frame, out bool proxy, out string? error);

            if (ok)
            {
                items.Add(new RenderItem(scene.Layers[i], new LayerPicture(frame.RgbTexture, frame.Width, frame.Height, frame.HasAlpha)));
                topAsset = source.AssetName; // later layers are higher
                topProxy = proxy;
            }
            else
            {
                firstError ??= error;
            }
        }

        long ms = (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        return new DecodeSummary(items.Count, topAsset, topProxy, ms, firstError);
    }
}
