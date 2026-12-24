namespace SparkyEdit.PlaybackPipeline.FrameScheduling;

using SparkyEdit.AssetPanel;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Runtime.Versioning;
using SparkyEdit.PlaybackPipeline.GpuRendering;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.PlaybackPipeline.VideoAndImageDecoding;
using SparkyEdit.TimelinePanel.Core;

public sealed record CustomClipRequest(CustomManifest Manifest, int Frame, double Time, double Fps, int Width, int Height, Newtonsoft.Json.Linq.JObject Params, CustomCameraPose? Camera = null);

/// <summary>
/// Everything needed to decode one layer, copied out of the editor on the UI thread (so the decoding thread never touches the
/// timeline while the user edits it). <see cref="Owner"/> is the timeline clip's id (for clip-scoped caches such as stills, custom clips,
/// and logs). <see cref="DecoderOwner"/> is the track/lane id used for <see cref="VideoDecoderService"/> so sequential jump cuts of the
/// same file on the same track reuse the open decoder on both Windows and Linux instead of re-opening it at every cut.
/// </summary>
public sealed record LayerSource(string? ProxyPath, string OriginalPath, double Seconds, int Owner, string? AssetName, bool IsStill = false, PrimitiveShape? Shape = null, ModelAsset? Model = null, string? ParticleJson = null, ProjectPlan? Project = null,
                          double TimeStep = 0.0, double SourceLo = 0.0, double SourceHi = 0.0, bool PreviewOnly = false, CustomClipRequest? Custom = null, int DecoderOwner = 0)
{
    // PreviewOnly: the layer was planned for the viewer (preferProxy). Effects that decode EXTRA pictures of the clip (time window, Picture emitter) then use the proxy only, never the original (see LayerDecoder.TryDecodeEffectPicture).
    // TimeStep / SourceLo / SourceHi (Stage 08): source seconds per timeline frame (signed: a reversed clip walks backwards) and the range of source seconds the clip covers, for FetchAt. 0 = unknown: no time window.
    public static string? ProxyPathOf(Asset asset) => asset switch
    {
        VideoAsset v => v.VideoProxyMetadata?.FilePath,
        ImageAsset i => i.ProxyMetadata?.FilePath,
        _ => null,
    };

    public static string OriginalPathOf(Asset asset, SparkyEdit.TimelinePanel.Core.Clip? clip = null, bool inShaderTransition = false)
    {
        string? path = asset switch
        {
            // A GIF cannot be decoded by VideoDecoder: its conformed mp4 IS its original (playback, export, captures). Until that exists the GIF itself is tried and fails with a message.
            VideoAsset v when GifMedia.IsGif(v) && v.VideoProxyMetadata?.FilePath is { Length: > 0 } conformed && File.Exists(conformed) => conformed,
            VideoAsset v => v.Metadata?.FilePath,
            ImageAsset i => i.Metadata?.FilePath,
            TextAsset => null,
            _ => null,
        };
        return string.IsNullOrEmpty(path) ? asset.SourcePath : path;
    }

    /// <summary>UI thread: copies what is needed to decode the layer.</summary>
    public static LayerSource From(ResolvedLayer layer, bool preferProxy, bool? previewOnly = null) => From(layer, preferProxy, 0, previewOnly: previewOnly);

    /// <summary>
    /// Computes the decoder lane id for <paramref name="layer"/>: keyed by track (plus nesting path and between-transition slot)
    /// rather than clip id, so sequential cuts of the same file on the same track reuse one open decoder across both Windows and Linux.
    /// </summary>
    public static int ComputeDecoderOwner(ResolvedLayer layer, int outerDecoderOwner = 0)
    {
        HashCode hash = new();
        hash.Add(outerDecoderOwner);
        if (layer.Parents != null)
        {
            foreach (ParentClip parent in layer.Parents)
            {
                hash.Add(parent.Clip.Track?.Id ?? parent.Clip.TrackIndex);
                hash.Add(parent.Phase is { HasPartner: true, Incoming: true } ? 1 : 0);
            }
        }
        hash.Add(layer.Clip.Track?.Id ?? layer.Clip.TrackIndex);
        hash.Add(layer.Phase is { HasPartner: true, Incoming: true } ? 1 : 0);
        return hash.ToHashCode();
    }

    /// <summary>UI thread. <paramref name="depth"/>: how many projects the layer is already inside (a project clip's inner scene is planned here too, see <see cref="ProjectPlan"/>).</summary>
    public static LayerSource From(ResolvedLayer layer, bool preferProxy, int depth, bool forceSmoothFrames = false, double subFrameSec = 0.0, int outerDecoderOwner = 0, bool? previewOnly = null)
    {
        bool isPreview = previewOnly ?? preferProxy;
        bool smoothFrames = forceSmoothFrames || layer.SmoothFramesFromAdjustment || ClipEffects.HasActiveSmoothFrames(layer.Clip);
        int decoderOwner = ComputeDecoderOwner(layer, outerDecoderOwner);

        // A project clip: the picture is the project's own timeline drawn off screen at its own moment (exact = export / capture, preferProxy = decode proxies when enabled)
        ProjectPlan? project = layer.Asset is SequenceAsset sequenceAsset ? ProjectPlan.Build(sequenceAsset, layer.SourceSeconds, exact: !isPreview, depth, smoothFrames, decoderOwner, preferProxy: preferProxy, previewOnly: isPreview) : null;
        string? proxyPath = preferProxy ? ProxyPathOf(layer.Asset) : null;
        string originalPath = OriginalPathOf(layer.Asset, layer.Clip, layer.Phase?.Shader != null);

        double sourceSeconds = layer.SourceSeconds;
        bool depthOverridden = false;

        // The viewer's depth view (preview only, never export / capture): a frame whose depth was generated shows the depth picture instead of the footage
        if (isPreview && SparkyEdit.DepthPanel.DepthView.TryGetMedia(SparkyEdit.DepthPanel.DepthRanges.SourcePathOf(layer.Asset), sourceSeconds, out string depthMedia))
        {
            proxyPath = null;
            originalPath = depthMedia;
            depthOverridden = true;
        }

        // AI Slow-Mo (RIFE): when the Smooth Frames effect is active on the clip (or an enclosing sequence), sample cached high-FPS media in both preview and export.
        if (!depthOverridden && layer.Asset is VideoAsset && smoothFrames)
        {
            double interpQuerySeconds = sourceSeconds;
            if (subFrameSec > 0.0)
            {
                double speed = layer.Clip.Speed > 0.0 ? layer.Clip.Speed : 1.0;
                interpQuerySeconds = Math.Max(0.0, sourceSeconds + (layer.Clip.IsReversed ? -1.0 : 1.0) * subFrameSec * speed);
            }
            if (SparkyEdit.SlowMoPanel.SlowMoCache.TryGetInterpolatedMedia(
                SparkyEdit.DepthPanel.DepthRanges.SourcePathOf(layer.Asset),
                interpQuerySeconds,
                out string interpMedia,
                out double interpSeconds))
            {
                proxyPath = null;
                originalPath = interpMedia;
                sourceSeconds = interpSeconds;
            }
        }

        double step = 0.0, lo = 0.0, hi = 0.0;
        if (layer.Fps > 0.0 && layer.Asset is VideoAsset)
        {
            (step, lo, hi) = ClipResolver.TemporalStep(layer.Clip, layer.Fps);
            if (layer.TimeWarped)
            {
                // A Speed Ramp adjustment layer above re-times the media: one timeline frame is TimeRate frames of media, and the clip may read past its own edges (the whole file is reachable)
                step *= layer.TimeRate;
                lo = 0.0;
                double fileSeconds = (layer.Asset as VideoAsset)?.Metadata?.Duration.TotalSeconds ?? 0.0;
                if (fileSeconds > 0.0)
                    hi = fileSeconds;
            }
        }
        return new(proxyPath, originalPath, sourceSeconds, layer.Clip.Id, layer.Asset.Name, layer.Asset is ImageAsset, (layer.Asset as PrimitiveAsset)?.Shape, layer.Asset as ModelAsset, (layer.Asset as ImageAsset)?.ParticleJson, project, step, lo, hi, isPreview, layer.Custom, decoderOwner);
    }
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
    // The viewer only (never the export): a still whose new picture is still loading keeps showing the one it had, so a text that is being typed does not blink
    // out at every key. Set by DecodeScene for the thread that draws.
    [ThreadStatic]
    private static bool s_keepStills;

    // The renderer the frame is drawn with: a project clip is drawn off screen with it BEFORE the outer frame (see RenderProjectPicture). Set by DecodeScene for the thread that draws.
    [ThreadStatic]
    private static IPreviewRenderer? s_renderer;

    // Clip id -> the file of the still it showed last (only pictures that were ready)
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, string> s_lastStill = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> s_lastLoadingLog = new();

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

        // A particle emitter has no file to decode: its picture is drawn from its settings at this moment of the clip (see ParticleRenderer)
        if (source.ParticleJson != null)
            return TryDecodeParticles(source, out frame, out error);

        if (source.Custom != null)
            return TryDecodeCustom(source, out frame, out error);

        // VideoDecoder.dll decodes VIDEO (FFmpeg + D3D11VA). A native crash cannot be caught in .NET, so a still image must never reach it:
        // stills have their own path (CPU decode in the background, one cached GPU texture)
        if (source.IsStill)
            return TryDecodeStill(source, out frame, out usedProxy, out error);

        string? proxy = !string.IsNullOrEmpty(source.ProxyPath) && File.Exists(source.ProxyPath) ? source.ProxyPath : null;

        if (proxy != null
            && service.TryGetFrame(proxy, source.Seconds, out frame, source.DecoderOwner) && frame.RgbTexture != IntPtr.Zero)
        {
            usedProxy = true;
            return true;
        }

        // A GIF whose mp4 is not made yet: the native decoder crashes the process on it (hardware formats only), so it is never opened
        if (GifMedia.IsGifPath(source.OriginalPath))
        {
            error = "Converting GIF...";
            return false;
        }

        if (service.TryGetFrame(source.OriginalPath, source.Seconds, out frame, source.DecoderOwner))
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
    /// Linux zero copy: the picture of a plain video layer as a VRAM picture (NVDEC -> CUDA -> Vulkan), or null = use <see cref="TryDecode"/>.
    /// Used for both viewer and export when nothing needs the host pixels: no effect that reads a time window or depth, no depth mesh.
    /// A proxy that has no device picture falls back to the host path as a whole (proxy first, then original).
    /// </summary>
    private static LayerPicture? TryDecodeDevice(LayerSource source, RenderLayer layer, out bool usedProxy)
    {
        usedProxy = false;
        if (!OperatingSystem.IsLinux() || source.IsStill || source.Shape != null || source.Model != null || source.ParticleJson != null
            || source.Custom != null || source.Project != null || layer.DepthMesh != null || GifMedia.IsGifPath(source.OriginalPath)
            || s_renderer is not DiligentRenderer renderer || !renderer.CanImportDeviceFrames())
            return null;
        if (layer.ShaderEffects is { Count: > 0 } effects)
            foreach (LayerEffect fx in effects)
                if (fx.Def.NeedsTime || fx.Def.NeedsDepth)
                    return null;

        VideoDecoderService service = VideoDecoderService.Instance;
        string? proxy = !string.IsNullOrEmpty(source.ProxyPath) && File.Exists(source.ProxyPath) ? source.ProxyPath : null;
        GpuVideoDecoder.DevFrame f;
        if (proxy != null)
        {
            if (!service.TryGetDevFrame(proxy, source.Seconds, out f, source.DecoderOwner))
                return null;
            usedProxy = true;
        }
        else if (!service.TryGetDevFrame(source.OriginalPath, source.Seconds, out f, source.DecoderOwner))
        {
            return null;
        }
        if (f.Layout != 1 || f.Fd < 0 || f.Width <= 0 || f.Height <= 0)
        {
            usedProxy = false;
            return null;
        }
        return new LayerPicture(IntPtr.Zero, f.Width, f.Height, false, default, f.PicId + 1, 0, 1, new DevNv12(f.Fd, f.Id, f.Alloc, f.Pitch, f.UvOffset));
    }

    /// <summary>
    /// The extra pictures an effect reads (a time window, a Picture emitter's source): in the viewer (PreviewOnly) the PROXY only. No proxy, or one that cannot be decoded = false, no fallback to the original
    /// (twelve extra streams of the original would swamp the hardware decoder). Export and capture are not PreviewOnly and decode the original as before.
    /// </summary>
    private static bool TryDecodeEffectPicture(LayerSource source, out GpuVideoFrame frame)
    {
        frame = default;
        if (!source.PreviewOnly || source.IsStill)
            return TryDecode(source, out frame, out _, out _) && frame.RgbTexture != IntPtr.Zero;
        string? proxy = !string.IsNullOrEmpty(source.ProxyPath) && File.Exists(source.ProxyPath) ? source.ProxyPath : null;
        return proxy != null && VideoDecoderService.Instance.TryGetFrame(proxy, source.Seconds, out frame, source.DecoderOwner) && frame.RgbTexture != IntPtr.Zero;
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
            s_lastStill[source.Owner] = source.OriginalPath;
            frame = ToFrame(texture);
            return true;
        }

        if (state == ImageState.Loading && s_keepStills
            && s_lastStill.TryGetValue(source.Owner, out string? previous) && !string.Equals(previous, source.OriginalPath, StringComparison.OrdinalIgnoreCase)
            && images.TryGet(previous, out ImageTexture old) == ImageState.Ready)
        {
            frame = ToFrame(old); // the new picture is on its way: the old one meanwhile (the viewer draws again when it is ready)
            return true;
        }

        error = state == ImageState.Loading ? "Loading image..." : images.LastError ?? "Could not load " + source.OriginalPath;
        return false;
    }

    /// <summary>A live custom clip at <see cref="LayerSource.Custom"/>, rendered by <see cref="CustomClipHost"/> into a GPU texture.</summary>
    private static bool TryDecodeCustom(LayerSource source, out GpuVideoFrame frame, out string? error)
    {
        frame = default;
        CustomClipRequest req = source.Custom!;
        if (!CustomTextureCache.Instance.TryGet(source.Owner, req.Manifest, req.Frame, req.Time, req.Fps, req.Width, req.Height, req.Params, req.Camera, out IntPtr texture, out int w, out int h, out bool hasAlpha, out error))
            return false;

        frame = new GpuVideoFrame
        {
            Width = w,
            Height = h,
            DisplayAspect = h > 0 ? (double)w / h : 1.0,
            RgbTexture = texture,
            RgbDxgiFormat = 87,
            HasAlpha = hasAlpha,
        };
        return true;
    }

    /// <summary>A particle emitter at <see cref="LayerSource.Seconds"/> into its clip, as a texture with straight alpha.</summary>
    private static bool TryDecodeParticles(LayerSource source, out GpuVideoFrame frame, out string? error)
    {
        frame = default;
        if (!ParticleTextureCache.Instance.TryGet(source.ParticleJson!, source.Seconds, out IntPtr texture, out int width, out int height, out error))
            return false;

        frame = new GpuVideoFrame
        {
            Width = width,
            Height = height,
            DisplayAspect = height > 0 ? (double)width / height : 1.0,
            RgbTexture = texture,
            RgbDxgiFormat = 87,   // DXGI_FORMAT_B8G8R8A8_UNORM
            HasAlpha = true,
        };
        return true;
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
    public static DecodeSummary DecodeScene(RenderScene scene, IReadOnlyList<LayerSource> sources, List<RenderItem> items, bool keepLoadingStills = false, IPreviewRenderer? renderer = null)
    {
        s_keepStills = keepLoadingStills;
        s_renderer = renderer;
        try
        {
            return DecodeSceneCore(scene, sources, items, nested: false);
        }
        finally
        {
            s_keepStills = false;
            s_renderer = null;
        }
    }

    /// <summary>
    /// Render thread. Draws the inner scene of a project clip into the renderer's canvas (off screen) and copies it directly to a GPU texture
    /// (zero CPU readback, zero alpha loop, zero re-upload). Returns false when the backend does not support GPU canvas-to-texture copy
    /// or when the project is empty (let the fast CPU black-fill path handle empty projects).
    /// </summary>
    internal static bool TryRenderProjectTextureGpu(DiligentRenderer renderer, ProjectPlan plan, out IntPtr texture, out int width, out int height, out string? error)
    {
        texture = IntPtr.Zero;
        width = plan.Width;
        height = plan.Height;
        error = null;

        bool wasOffscreen = renderer.IsOffscreen;
        renderer.SetOffscreen(true);
        try
        {
            var items = new List<RenderItem>();
            DecodeSceneCore(plan.Scene, plan.Sources, items, nested: true);

            if (items.Count == 0 && plan.Scene.Environment.Sky == null)
                return false;

            renderer.Render(plan.Width, plan.Height, items, plan.Scene.Environment);
            if (!renderer.TryCopyCanvasToTexture(out texture, out width, out height))
            {
                error = renderer.ReadbackError;
                return false;
            }
            return true;
        }
        finally
        {
            renderer.SetOffscreen(wasOffscreen);
        }
    }

    /// <summary>
    /// Render thread. Draws the inner scene of a project clip into the renderer's canvas (off screen: nothing is shown in the window) and reads it back as BGRA, so it can become the
    /// picture of the project's layer. The outer frame is drawn afterwards and replaces the canvas, so nothing has to be put back. Opaque black where the project draws nothing (like a video).
    /// </summary>
    internal static bool RenderProjectPicture(DiligentRenderer renderer, ProjectPlan plan, ref byte[]? bgra, out int width, out int height, out string? error)
    {
        width = plan.Width;
        height = plan.Height;
        error = null;

        bool wasOffscreen = renderer.IsOffscreen;
        renderer.SetOffscreen(true);
        try
        {
            var items = new List<RenderItem>();
            DecodeSceneCore(plan.Scene, plan.Sources, items, nested: true);

            if (items.Count == 0 && plan.Scene.Environment.Sky == null)
            {
                // Nothing to draw (no layers, no sky): a black picture, no GPU pass
                long size = (long)plan.Width * plan.Height * 4;
                if (size > int.MaxValue)
                {
                    error = "The project's picture is too big.";
                    return false;
                }
                if (bgra == null || bgra.Length < size)
                    bgra = new byte[size];
                Array.Clear(bgra, 0, (int)size);
                for (int a = 3; a < size; a += 4)
                    bgra[a] = 255;
                return true;
            }

            renderer.Render(plan.Width, plan.Height, items, plan.Scene.Environment);
            if (!renderer.TryReadCanvas(ref bgra, out width, out height))
            {
                error = renderer.ReadbackError;
                return false;
            }

            // Opaque like a video: whatever the project left see-through is black
            for (int a = 3; a < (long)width * height * 4; a += 4)
                bgra![a] = 255;
            return true;
        }
        finally
        {
            renderer.SetOffscreen(wasOffscreen);
        }
    }

    // Stage 05: the effects of a layer that read depth (sparky:depth) get the Depth panel's depth picture of the layer's source, decoded in lockstep with the colour (the same source seconds).
    // Only CACHED depth is used (the Depth Anything model is never loaded while playing). Null = no depth: the effects see HasDepth() = 0, and the clip is noted for the Effect Controls hint.
    private static LayerPicture? TryDecodeDepth(LayerSource source, RenderLayer layer, bool force = false)
    {
        // force (Stage 09): a Picture emitter with Picture Depth above 0 asks for the source's depth although no effect of the source reads it
        bool wants = force;
        if (!force)
        {
            if (layer.ShaderEffects is not { Count: > 0 } effects)
                return null;
            foreach (LayerEffect fx in effects)
                wants |= fx.Def.NeedsDepth;
        }
        if (!wants)
            return null;

        string? sourcePath = SparkyEdit.DepthPanel.DepthRanges.SourcePathOf(layer.Source.Asset);
        if (!SparkyEdit.DepthPanel.DepthView.TryGetDepthMedia(sourcePath, source.Seconds, out string depthMedia, out bool isImage))
        {
            AuxHints.Note(layer.Source.Clip.Id, missingDepth: true);
            return null;
        }

        if (isImage)
        {
            if (ImageTextureService.Instance.TryGet(depthMedia, out ImageTexture tex) == ImageState.Ready)
            {
                AuxHints.Note(layer.Source.Clip.Id, missingDepth: false);
                return new LayerPicture(tex.Texture, tex.Width, tex.Height, false);
            }
            return null; // still loading: this frame has no depth (the viewer draws again when the image is ready)
        }

        // A second stream of the same decoder service: its own owner id, so the depth never fights the colour for a read position
        int owner = HashCode.Combine(source.DecoderOwner, 0x44455054);
        if (VideoDecoderService.Instance.TryGetFrame(depthMedia, source.Seconds, out GpuVideoFrame depth, owner) && depth.RgbTexture != IntPtr.Zero)
        {
            AuxHints.Note(layer.Source.Clip.Id, missingDepth: false);
            return new LayerPicture(depth.RgbTexture, depth.Width, depth.Height, false, depth.RgbSharedHandle, depth.RgbId, depth.FenceValue, PictureLayoutOf(depth));
        }
        return null;
    }

    private static LayerPicture? TryDecodeMatte(LayerSource source, RenderLayer layer)
    {
        if (layer.ShaderEffects is not { Count: > 0 } effects)
            return null;
        bool wants = false;
        foreach (LayerEffect fx in effects)
        {
            if (fx.Def.DefId == SparkyEdit.RotoPanel.RotoMask.DefId)
            {
                wants = true;
                break;
            }
        }
        if (!wants)
            return null;

        string? sourcePath = SparkyEdit.DepthPanel.DepthRanges.SourcePathOf(layer.Source.Asset);
        if (!SparkyEdit.RotoPanel.RotoMatteStore.TryGetMatteMedia(sourcePath, source.Seconds, out string matteMedia, out double matteSeconds))
            return null;

        int owner = HashCode.Combine(source.DecoderOwner, 0x4D415454);
        if (VideoDecoderService.Instance.TryGetFrame(matteMedia, matteSeconds, out GpuVideoFrame matte, owner) && matte.RgbTexture != IntPtr.Zero)
            return new LayerPicture(matte.RgbTexture, matte.Width, matte.Height, false, matte.RgbSharedHandle, matte.RgbId, matte.FenceValue, PictureLayoutOf(matte));
        return null;
    }

    /// <summary>On Linux, VideoDecoder_Linux passes SRLayout (0 = BGRA, 1 = NV12, 2 = I420) in YuvFormat; Windows always outputs RGB.</summary>
    private static int PictureLayoutOf(in GpuVideoFrame frame) =>
        OperatingSystem.IsLinux() && frame.YuvFormat is >= 0 and <= 2 ? frame.YuvFormat : 0;

    /// <summary>
    /// Stage 08: trims a time window to the VRAM cap of one layer (<paramref name="capBytes"/>; SPARKYEDIT_FX_TEMPORAL_CAP_MB, default 128 MB): the window keeps its frame 0 and as many neighbours as fit
    /// (the nearer ones, past frames first). 4 bytes a pixel (the decoder's 8 bit picture). Returns false when not even two frames fit. Pure (the self test checks it).
    /// </summary>
    public static bool TrimTemporalWindow(ref int min, ref int max, int width, int height, long capBytes)
    {
        long frameBytes = Math.Max(1L, (long)width * height * 4L);
        int fit = (int)Math.Min(13L, capBytes / frameBytes);
        if (fit < 2)
            return false;
        int count = max - min + 1;
        if (count <= fit)
            return true;
        int keepAfter = Math.Min(max, (fit - 1) / 3);          // a third of the room (at most) for the future, the rest for the past
        int keepBefore = Math.Min(-min, fit - 1 - keepAfter);
        keepAfter = Math.Min(max, fit - 1 - keepBefore);
        min = -keepBefore;
        max = keepAfter;
        return max - min + 1 >= 2;
    }

    /// <summary>The cap of one layer's time window in bytes (SPARKYEDIT_FX_TEMPORAL_CAP_MB, default 128).</summary>
    public static long TemporalCapBytes()
    {
        string? v = Environment.GetEnvironmentVariable("SPARKYEDIT_FX_TEMPORAL_CAP_MB");
        return (long.TryParse(v, out long mb) && mb > 0 ? mb : 128L) << 20;
    }

    private static bool TemporalEnabled()
    {
        string? v = Environment.GetEnvironmentVariable("SPARKYEDIT_FX_TEMPORAL");
        return !(v is "off" or "0" or "false");
    }

    private static bool s_temporalCapacityRaised;

    // Stage 08: the effects of a layer that read other frames (sparky:time(a, b)) get the clip's SOURCE pictures at the frames of their window (the union over the chain), each decoded at the source time of this
    // frame plus offset * the clip's step per frame (speed and reverse applied, clamped to the clip's source range), every offset through a decoder stream of its own (owner id per offset): playing forward each
    // stream just walks on by one picture a frame, and scrubbing, playback and export ask for the same source times, so they read the same pictures (no history). The current frame (offset 0, and every offset
    // that clamps to it) is the picture already decoded. All or nothing: null when a frame cannot be decoded (the effects then see HasTemporal() = 0). A still, a project clip and a clip with an unknown step have no
    // window. The window is trimmed to the VRAM cap first. NOT done: the plan's NV12 ring (the decoder hands over RGB pictures) and decode-ahead for positive offsets beyond what the streams do (see the stage 08 report).
    private static TemporalFrames? TryDecodeTemporal(LayerSource source, RenderLayer layer, in GpuVideoFrame current)
    {
        if (layer.ShaderEffects is not { Count: > 0 } effects || source.IsStill || source.Project != null || source.TimeStep == 0.0 || !TemporalEnabled())
            return null;
        bool wants = false;
        int min = 0, max = 0;
        foreach (LayerEffect fx in effects)
        {
            if (!fx.Def.NeedsTime)
                continue;
            wants = true;
            (int a, int b) = fx.Def.TimeWindow;
            min = Math.Min(min, a);
            max = Math.Max(max, b);
        }
        if (!wants || current.RgbTexture == IntPtr.Zero)
            return null;
        while (max - min > SparkyEdit.EffectsPanel.ShaderEffectDefinition.MaxTimeSpan)
        {
            if (-min >= max)
                min++;
            else
                max--;
        }
        if (!TrimTemporalWindow(ref min, ref max, current.Width, current.Height, TemporalCapBytes()))
            return null;
        int count = max - min + 1;
        if (count < 2 || count > 13)
            return null;

        if (!s_temporalCapacityRaised)
        {
            s_temporalCapacityRaised = true;
            VideoDecoderService.Instance.Capacity = Math.Max(VideoDecoderService.Instance.Capacity, 96); // one open stream per offset and temporal layer
        }

        // Persistent ring (viewer only): the renderer keeps the pictures it was given, so playing forward only the NEW picture of the window is decoded (one a frame, not one per offset).
        // A picture is named by the file it comes from and its source time (to 50 microseconds): the same picture whichever frame asks for it.
        DiligentRenderer? ringRenderer = source.PreviewOnly && !source.IsStill ? s_renderer as DiligentRenderer : null;
        string keyPath = !string.IsNullOrEmpty(source.ProxyPath) && File.Exists(source.ProxyPath) ? source.ProxyPath : source.OriginalPath;
        long[]? keys = ringRenderer != null ? new long[count] : null;

        var pictures = new LayerPicture[count];
        for (int k = 0; k < count; k++)
        {
            int offset = min + k;
            double seconds = ClipResolver.TemporalSeconds(source.Seconds, offset, source.TimeStep, source.SourceLo, source.SourceHi);
            if (keys != null)
                keys[k] = TemporalPictureKey(keyPath, seconds);
            if (offset == 0 || Math.Abs(seconds - source.Seconds) < 1e-9)
            {
                pictures[k] = new LayerPicture(current.RgbTexture, current.Width, current.Height, current.HasAlpha, current.RgbSharedHandle, current.RgbId, current.FenceValue, PictureLayoutOf(current));
                continue;
            }
            if (keys != null && ringRenderer!.TemporalRingHas(layer.Source.Clip.Id, keys[k]))
            {
                pictures[k] = default; // the renderer has it from an earlier frame: no decode
                continue;
            }
            // the same file and the same proxy rules as the colour, another read position and a stream of its own
            LayerSource other = source with { Seconds = seconds, DecoderOwner = HashCode.Combine(source.DecoderOwner, 0x54454D50, offset) };
            if (!TryDecodeEffectPicture(other, out GpuVideoFrame f))
                return null;
            pictures[k] = new LayerPicture(f.RgbTexture, f.Width, f.Height, f.HasAlpha, f.RgbSharedHandle, f.RgbId, f.FenceValue, PictureLayoutOf(f));
        }
        return new TemporalFrames(layer.Source.Clip.Id, min, pictures, keys);
    }

    /// <summary>The name of a picture in the renderer's frame ring: the file and the source time (50 microsecond steps; frames are at least 4 ms apart).</summary>
    private static long TemporalPictureKey(string path, double seconds)
    {
        long ticks = (long)Math.Round(Math.Max(0.0, seconds) * 20000.0) & 0xFFFFFFFFL;
        return ((long)(uint)StringComparer.OrdinalIgnoreCase.GetHashCode(path) << 32) | ticks;
    }

    /// <summary>"clip:&lt;id&gt;" -> id (false for anything else; "asset:" sources are not supported yet, see docs/vfx-unlock/reports/stage-09.md).</summary>
    internal static bool TryParsePictureSource(string? text, out int clipId)
    {
        clipId = 0;
        return text != null && text.StartsWith("clip:", StringComparison.OrdinalIgnoreCase) && int.TryParse(text.AsSpan(5), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out clipId);
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, long> s_pictureLog = new();

    /// <summary>
    /// Stage 09: the item of a Picture emitter. The source clip is looked for among the layers of this frame (it must be visible at this frame: a clip that is not on the timeline now has no picture); its picture and (when
    /// Picture Depth is above 0) depth picture are decoded with the source's own read position and handed over with the emitter's numbers (<see cref="ParticleEmitterGpu.BuildPicture"/>). Null = nothing is drawn (and the reason is logged once a second).
    /// </summary>
    private static RenderItem? TryBuildPictureEmitter(RenderScene scene, IReadOnlyList<LayerSource> sources, int particleIndex, ParticleSettings settings, LayerSource particleSource)
    {
        RenderLayer particleLayer = scene.Layers[particleIndex];
        string? why = null;
        if (!TryParsePictureSource(settings.PictureSource, out int clipId))
            why = "no source clip (Picture Source must be \"clip:<id>\")";
        else if (particleLayer.ParticleWorld is not Matrix4x4 particleWorld)
            why = "the particle clip is 2D: switch its 3D switch on (the Transform effect's 3D)";
        else
        {
            int sourceIndex = -1;
            for (int j = 0; j < scene.Layers.Count; j++)
                if (j != particleIndex && scene.Layers[j].Source.Clip.Id == clipId)
                {
                    sourceIndex = j;
                    break;
                }
            if (sourceIndex < 0)
                why = $"the source clip #{clipId} is not visible at this frame";
            else if (sources[sourceIndex].Shape != null || sources[sourceIndex].Model != null || sources[sourceIndex].ParticleJson != null || sources[sourceIndex].Project != null)
                why = $"the source clip #{clipId} has no picture a particle can be born from (3D object, model, particles or project clip)";
            else if (!TryDecodeEffectPicture(sources[sourceIndex], out GpuVideoFrame frame))
                why = $"the source clip #{clipId} could not be decoded (in the viewer a Picture emitter reads the proxy only: no proxy, no picture)";
            else
            {
                RenderLayer sourceLayer = scene.Layers[sourceIndex];
                LayerPicture? depth = settings.PictureDepth > 0 ? TryDecodeDepth(sources[sourceIndex], sourceLayer, force: true) : null;
                ParticleEmitter? emitter = ParticleEmitterGpu.BuildPicture(settings, particleSource.Seconds, sourceLayer.Model, particleWorld, depth.HasValue);
                if (emitter == null)
                    return null;   // nothing alive yet / any more
                LayerPicture picture = new(frame.RgbTexture, frame.Width, frame.Height, frame.HasAlpha, frame.RgbSharedHandle, frame.RgbId, frame.FenceValue, PictureLayoutOf(frame));
                return new RenderItem(particleLayer, default, Emitter: emitter, EmitterPicture: picture, EmitterDepth: depth);
            }
        }

        long now = Environment.TickCount64;
        if (!s_pictureLog.TryGetValue(particleSource.Owner, out long last) || now - last > 1000)
        {
            s_pictureLog[particleSource.Owner] = now;
            HitchLog.Write("Picture particles", $"'{particleSource.AssetName}' draws nothing: {why}");
        }
        return null;
    }

    /// <summary>
    /// Returns the highest layer index that is guaranteed to be opaque and cover the entire canvas (so layers below it are completely occluded and need not be decoded or drawn).
    /// Returns 0 when no layer safely occludes the layers beneath it, or when any layer above uses a matte or picture-emitter reference.
    /// </summary>
    internal static int ComputeOpaqueFloor(RenderScene scene, IReadOnlyList<LayerSource> sources)
    {
        int count = Math.Min(scene.Layers.Count, sources.Count);
        if (count <= 1 || scene.CanvasWidth <= 0 || scene.CanvasHeight <= 0)
            return 0;

        float halfH = (float)(ScenePolicy.CanvasWorldHeight * 0.5);
        float halfW = (float)(ScenePolicy.CanvasWorldHeight * scene.CanvasWidth / scene.CanvasHeight * 0.5);
        const float eps = 1e-3f;

        for (int i = count - 1; i >= 0; i--)
        {
            RenderLayer layer = scene.Layers[i];
            LayerSource source = sources[i];

            // If any layer at or above uses a matte or a picture emitter source, do not cull below it.
            if (layer.MatteRole >= 0)
                return 0;
            if (source.ParticleJson != null && source.ParticleJson.Contains("Picture", StringComparison.OrdinalIgnoreCase))
            {
                ParticleSettings ps = ParticleSettings.FromJson(source.ParticleJson);
                if (ps.Shape == ParticleEmitterShape.Picture)
                    return 0;
            }

            if (layer.Source.Asset is not (VideoAsset or SequenceAsset))
                continue;
            if (GifMedia.IsGifPath(source.OriginalPath))
                continue;
            if (layer.Source.Phase != null)
                continue;
            if (layer.InScene3D || layer.PerspectiveCamera || layer.MeshWorld != null || layer.ParticleWorld != null
                || layer.TextWorld != null || layer.CustomWorld != null || layer.DepthMesh != null)
                continue;
            if (layer.Opacity < 0.999f || layer.BlendMode != 0 || layer.MatteRole >= 0)
                continue;
            if ((layer.ShaderEffects != null && layer.ShaderEffects.Count > 0) || layer.ObjectCrop != null)
                continue;

            Matrix4x4 m = layer.DrawModel;
            // Must be axis-aligned with no skew, perspective, or non-unit W.
            if (MathF.Abs(m.M12) >= 1e-4f || MathF.Abs(m.M21) >= 1e-4f
                || MathF.Abs(m.M14) >= 1e-5f || MathF.Abs(m.M24) >= 1e-5f
                || MathF.Abs(m.M44 - 1f) >= 1e-4f)
                continue;

            // Unit quad in LayerShaders.h is [-0.5, +0.5] x [-0.5, +0.5].
            Vector3 c0 = Vector3.Transform(new Vector3(-0.5f, -0.5f, 0f), m);
            Vector3 c1 = Vector3.Transform(new Vector3(0.5f, 0.5f, 0f), m);
            float minX = MathF.Min(c0.X, c1.X);
            float maxX = MathF.Max(c0.X, c1.X);
            float minY = MathF.Min(c0.Y, c1.Y);
            float maxY = MathF.Max(c0.Y, c1.Y);

            if (minX <= -halfW + eps && maxX >= halfW - eps && minY <= -halfH + eps && maxY >= halfH - eps)
                return i;
        }

        return 0;
    }

    private static DecodeSummary DecodeSceneCore(RenderScene scene, IReadOnlyList<LayerSource> sources, List<RenderItem> items, bool nested)
    {
        items.Clear();
        if (!nested)
        {
            // (a project's inner frame runs inside the outer one: freeing textures here could free one that the outer frame already holds)
            ImageTextureService.Instance.BeginFrame();   // the previous frame is drawn: image textures retired meanwhile can be freed now
            PrimitiveTextureCache.Instance.BeginFrame();
            ParticleTextureCache.Instance.BeginFrame();
            CustomTextureCache.Instance.BeginFrame();
            ProjectTextureCache.Instance.BeginFrame();
        }
        long start = Stopwatch.GetTimestamp();
        string? topAsset = null;
        bool topProxy = false;
        string? firstError = null;

        int startIndex = ComputeOpaqueFloor(scene, sources);
        for (int i = startIndex; i < scene.Layers.Count && i < sources.Count; i++)
        {
            LayerSource source = sources[i];

            long layerStart = Stopwatch.GetTimestamp();
            int itemsBefore = items.Count;
            try
            {
            if (scene.Layers[i].Source.Asset is AdjustmentAsset)
            {
                // Adjustment layer: no picture to decode, the renderer applies its effects to what is under it
                items.Add(new RenderItem(scene.Layers[i], default));
                continue;
            }

            if (scene.Layers[i].Source.Asset is TextAsset)
            {
                // GPU text layer: drawn directly by SceneRenderer.dll from its glyph atlas + batched quads (no image file or texture decode)
                items.Add(new RenderItem(scene.Layers[i], default));
                topAsset = source.AssetName;
                topProxy = false;
                continue;
            }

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

                // No CPU fallback: the renderer must be able to draw meshes (Initialize throws otherwise)
                firstError ??= "The 3D renderer is not available (SceneRenderer.dll missing, outdated or not started). Run: python BuildDlls.py --only renderer";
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

                // No CPU fallback: the renderer must be able to draw imported models (Initialize throws otherwise)
                firstError ??= "The 3D renderer is not available (SceneRenderer.dll missing, outdated or not started). Run: python BuildDlls.py --only renderer";
                continue;
            }

            // A custom world in the 3D scene (contract output "geometry"): the worker's real 3D content, drawn by the renderer from the layer's CustomWorld. There is no picture to decode.
            // Without mesh support (an older SceneRenderer.dll) it stays its flat picture below: every capability has a fallback.
            if (source.Custom is { } worldRequest && scene.Layers[i].CustomWorld.HasValue && DiligentRenderer.MeshSupported && DiligentRenderer.ModelSupported)
            {
                CustomFrameResult worldFrame = CustomClipHost.Instance.RenderFrame(source.Owner, worldRequest.Manifest, worldRequest.Frame, worldRequest.Time, worldRequest.Fps, worldRequest.Width, worldRequest.Height, worldRequest.Params, geometryOnly: true);
                if (worldFrame.Error != null)
                    firstError ??= worldFrame.Error;
                else if (worldFrame.World is { IsEmpty: false } world)
                    items.Add(new RenderItem(scene.Layers[i], default, World: world));
                topAsset = source.AssetName;
                topProxy = false;
                continue;
            }

            // A particle emitter in the 3D scene: simulated in 3D and drawn by the GPU as real, depth tested puffs (no picture). Without GPU particles (an older SceneRenderer.dll) it
            // stays the flat CPU picture below.
            if (source.ParticleJson != null && scene.Layers[i].ParticleWorld.HasValue && DiligentRenderer.ParticlesSupported)
            {
                ParticleSettings particleSettings = ParticleSettings.FromJson(source.ParticleJson);

                // Stage 09: a Picture emitter is born from ANOTHER clip's picture, which is decoded here (the same read position the clip's own layer uses, so the particles see the picture the viewer sees)
                if (particleSettings.Shape == ParticleEmitterShape.Picture)
                {
                    if (DiligentRenderer.EmittersSupported)
                    {
                        RenderItem? pictureItem = TryBuildPictureEmitter(scene, sources, i, particleSettings, source);
                        if (pictureItem != null)
                            items.Add(pictureItem.Value);
                    }
                    else
                        firstError ??= "Picture particles need the GPU driven emitter (an up to date SceneRenderer.dll: python BuildDlls.py --only renderer).";
                    topAsset = source.AssetName;
                    topProxy = false;
                    continue;
                }

                if (DiligentRenderer.EmittersSupported && !particleSettings.NeedsHostSimulation)
                {
                    // The GPU works out every particle itself: only the emitter's numbers are sent (null = nothing alive yet / any more)
                    ParticleEmitter? emitter = ParticleEmitterGpu.Build(particleSettings, source.Seconds);
                    if (emitter != null)
                        items.Add(new RenderItem(scene.Layers[i], default, Emitter: emitter));
                    topAsset = source.AssetName;
                    topProxy = false;
                    continue;
                }

                // Bursts, streaks, a middle colour, size curves, a ring (or an older DLL without GPU emitters): the host simulates the particles, the GPU still draws every one as a real 3D puff
                ParticleCloud cloud = ParticleSimulation3D.Build(particleSettings, source.Seconds);
                items.Add(new RenderItem(scene.Layers[i], default, Cloud: cloud));
                topAsset = source.AssetName;
                topProxy = false;
                continue;
            }

            // A project clip: the picture of its isolated timeline, drawn off screen at its own resolution (cached while nothing inside changes)
            if (source.Project is { } projectPlan)
            {
                string? projectError = null;
                IntPtr projectTexture = IntPtr.Zero;
                int projectW = 0, projectH = 0;
                if (s_renderer is DiligentRenderer projectRenderer
                    && ProjectTextureCache.Instance.TryGet(projectRenderer, projectPlan, out projectTexture, out projectW, out projectH, out projectError))
                {
                    items.Add(new RenderItem(scene.Layers[i], new LayerPicture(projectTexture, projectW, projectH, HasAlpha: false)));
                    topAsset = source.AssetName;
                    topProxy = false;
                }
                else
                {
                    firstError ??= projectError ?? "The project could not be drawn (no renderer).";
                }
                continue;
            }

            // Linux zero copy: a plain video layer stays in VRAM and the renderer copies it GPU to GPU (viewer and export)
            if (TryDecodeDevice(source, scene.Layers[i], out bool devProxy) is { } devPicture)
            {
                items.Add(new RenderItem(scene.Layers[i], devPicture));
                topAsset = source.AssetName;
                topProxy = devProxy;
                continue;
            }

            bool ok = TryDecode(source, out GpuVideoFrame frame, out bool proxy, out string? error);

            if (ok)
            {
                RenderLayer drawn = scene.Layers[i];
                items.Add(new RenderItem(drawn, new LayerPicture(frame.RgbTexture, frame.Width, frame.Height, frame.HasAlpha, frame.RgbSharedHandle, frame.RgbId, frame.FenceValue, PictureLayoutOf(frame)), Depth: TryDecodeDepth(source, drawn), Temporal: TryDecodeTemporal(source, drawn, frame), DepthGrid: drawn.DepthMesh != null ? DepthMeshSource.TryBuild(source, drawn) : null, Matte: TryDecodeMatte(source, drawn))); // Stage 10
                topAsset = source.AssetName; // later layers are higher
                topProxy = proxy;
            }
            else
            {
                firstError ??= error;
                if (error != null && error.StartsWith("Loading image", StringComparison.Ordinal))
                {
                    long nowTicks = Environment.TickCount64;
                    string key = source.AssetName ?? source.OriginalPath;
                    if (!s_lastLoadingLog.TryGetValue(key, out long lastTicks) || nowTicks - lastTicks > 500)
                    {
                        s_lastLoadingLog[key] = nowTicks;
                        HitchLog.Write("Image not ready", $"'{source.AssetName}' was needed by a frame but is still loading (the frame is drawn without it / with the old picture)");
                    }
                }
            }
            }
            finally
            {
                double layerMs = HitchLog.Ms(layerStart);
                if (layerMs > 6.0)
                    HitchLog.Write("Slow layer", $"layer {i} '{source.AssetName}' ({scene.Layers[i].Source.Asset?.GetType().Name}) took {layerMs:F1} ms to decode/prepare, drawn: {items.Count > itemsBefore}");
            }
        }

        long ms = (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        return new DecodeSummary(items.Count, topAsset, topProxy, ms, firstError);
    }
}

/// <summary>
/// Stage 05: which clips use an effect that reads depth but have no depth generated (the Effect Controls panel shows the hint "Generate depth in the Depth panel for this effect to work"). Written by the
/// decoding thread, read by the UI: a plain concurrent set, no events (the panel looks when it builds a card).
/// </summary>
public static class AuxHints
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, byte> s_missing = new();

    internal static void Note(int clipId, bool missingDepth)
    {
        if (missingDepth)
            s_missing[clipId] = 1;
        else
            s_missing.TryRemove(clipId, out _);
    }

    /// <summary>True when the last decode of this clip wanted depth and found none.</summary>
    public static bool MissingDepth(int clipId) => s_missing.ContainsKey(clipId);
}
