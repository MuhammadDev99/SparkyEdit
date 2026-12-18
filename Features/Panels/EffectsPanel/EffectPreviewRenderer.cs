namespace SparkyEdit.EffectsPanel;

using Avalonia.Threading;
using SparkyEdit.AssetPanel;
using SparkyEdit.Mcp.Creator;
using SparkyEdit.PlaybackPipeline.GpuRendering;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.PlaybackPipeline.VideoAndImageDecoding;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;

/// <summary>
/// Plays an effect for the panel's cards with the REAL effect: its HLSL, run by the same renderer, through the same scene builder as the timeline.
/// <para>
/// How: a private one clip timeline (a still picture that lasts <see cref="Seconds"/> seconds, never part of the project) whose clip carries the effect with its default values is run through
/// <see cref="SceneBuilder"/> at the frame that matches the wanted moment, so the layer carries exactly the shader chain and the <c>e.time</c> a real clip would have. The picture is a
/// small landscape that ships inside the program (<c>Assets/preview.bgra.z</c>, 256 x 144 BGRA, deflated): sky gradients, fine detail and saturated colours, so colour effects, blurs and distortions all show.
/// A second <see cref="DiligentRenderer"/> (its swap chain sits on a hidden window that is never shown) draws it and <see cref="DiligentRenderer.TryReadCanvas"/> hands the picture back.
/// Everything runs on <see cref="RenderThread"/> (the one thread that owns the GPU, shared with the viewers).
/// The cards ask through <see cref="RenderAsync"/>: the job goes to the low priority queue of that thread and the picture comes back on the UI thread, so the UI thread never waits for the GPU
/// (a picture of an effect the renderer has not seen yet has to compile its shader first, which takes a while, and the GPU thread is busy with the viewer frames).
/// </para>
/// <para>
/// When the renderer cannot start (an old SceneRenderer.dll, no GPU) <see cref="Failed"/> becomes true and the cards say the preview is unavailable (there is no fake preview).
/// Dispose it BEFORE <see cref="VideoDecoderService"/> (Program.cs does).
/// </para>
/// </summary>
public sealed class EffectPreviewRenderer : IDisposable
{
    /// <summary>Size of the picture a preview renders (16:9).</summary>
    public const int Width = 256;
    public const int Height = 144;

    /// <summary>How long the preview window is: the pointer across a card goes from second 0 to second <see cref="Seconds"/>, so effects that move (wave, grain ...) show it.</summary>
    public const double Seconds = 5.0;

    private const string PictureResource = "SparkyEdit.EffectPreview.bgra.z";

    private static readonly Lazy<EffectPreviewRenderer> LazyInstance = new(() => new EffectPreviewRenderer(), true);

    public static EffectPreviewRenderer Instance => LazyInstance.Value;

    public static void DisposeIfCreated()
    {
        if (LazyInstance.IsValueCreated)
            LazyInstance.Value.Dispose();
    }

    private DiligentRenderer? _renderer;
    private IntPtr _hwnd;
    private IntPtr _texture;
    private Timeline? _timeline;
    private Clip? _clip;
    private int _frames;
    private bool _ready;
    private bool _disposed;
    private readonly Dictionary<int, (Timeline Timeline, Clip Clip, int Frames)> _customRigs = new();
    private readonly Dictionary<string, ClipEffects?> _effects = new(StringComparer.Ordinal);
    private readonly Dictionary<int, (Timeline Timeline, Clip Effect, Clip Plate, int Frames)> _backdropRigs = new(); // Stage 07: one rig per size for the effects that read the backdrop

    private EffectPreviewRenderer() { }

    /// <summary>Starts the renderer (hidden window, GPU, the picture) ahead of the first card, so the cards have their first picture as soon as the panel is seen. Returns at once (the work runs on the render thread). Safe to call again.</summary>
    public void Warm() => RenderThread.Post(() => Ensure(), urgent: false);

    /// <summary>True once the renderer could not be started or drawn: stop asking, the cards say the preview is unavailable.</summary>
    public bool Failed => _failed;

    private volatile bool _failed;

    public string? Error { get; private set; }

    /// <summary>
    /// Renders <paramref name="definition"/> at <paramref name="progress"/> (0 = the first frame of the window, 1 = its last, <see cref="Seconds"/> seconds later) into <paramref name="bgra"/>
    /// (BGRA8, <see cref="Width"/> x <see cref="Height"/>, top row first; the array is replaced when it is null or too small). False when it could not be drawn.
    /// </summary>
    public bool TryRender(ShaderEffectDefinition definition, double progress, ref byte[]? bgra)
    {
        if (_disposed || Failed)
            return false;

        // Synchronous: for callers that need the picture now (the MCP tools). The Effects panel does not use this, it uses RenderAsync.
        byte[]? picture = bgra;
        bool ok = false;
        RenderThread.Invoke(() => { ok = TryRenderCore(definition, progress, ref picture); }); // (a BLOCK lambda: see RenderThread.Invoke<T>)
        bgra = picture;
        return ok;
    }

    /// <summary>
    /// Renders on the render thread and gives the picture back on the UI thread (<paramref name="done"/> gets null when it could not be drawn or was no longer wanted).
    /// The UI thread never waits: the job goes to the low priority queue, so the viewer's frames are not held up by a card either, and a job whose card has since scrolled out of view
    /// (<paramref name="stillWanted"/> false) is dropped before it costs anything. <paramref name="reuse"/> belongs to the render thread until <paramref name="done"/> runs.
    /// </summary>
    public void RenderAsync(ShaderEffectDefinition definition, double progress, byte[]? reuse, Func<bool>? stillWanted, Action<byte[]?> done)
    {
        if (_disposed || Failed)
        {
            Dispatcher.UIThread.Post(() => done(null), DispatcherPriority.Render);
            return;
        }

        RenderThread.Post(() =>
        {
            byte[]? picture = reuse;
            bool ok = false;
            if (stillWanted == null || stillWanted())
                ok = TryRenderCore(definition, progress, ref picture);
            Dispatcher.UIThread.Post(() => done(ok ? picture : null), DispatcherPriority.Render);
        }, urgent: false);
    }

    /// <summary>
    /// Renders for the MCP preview tools (VFX Unlock, Stage 02): like <see cref="TryRender"/> but on another picture, with other parameter values and at <paramref name="scale"/> times the card size
    /// (1 = 256 x 144, 2 = 512 x 288). Nothing here touches the shared card timeline: a private one clip timeline is made for the call, so the panel's cards are not disturbed.
    /// <paramref name="picture"/> null = the built-in sample. <paramref name="values"/>: parameter key -> 1 to 4 numbers (the caller has checked the keys). False with <paramref name="error"/> when it could not be drawn.
    /// Synchronous (the MCP tools wait for it); the work runs on the render thread.
    /// </summary>
    internal bool TryRenderCustom(ShaderEffectDefinition definition, double progress, PreviewPicture? picture, IReadOnlyDictionary<string, double[]> values, int scale, ref byte[]? bgra, out string? error)
    {
        error = null;
        if (_disposed || Failed)
        {
            error = Error ?? "the effect preview renderer is not available";
            return false;
        }

        return TryRenderChain([(definition, values)], progress, picture, scale, ref bgra, out error);
    }

    /// <summary>
    /// Like <see cref="TryRenderCustom"/> for a CHAIN: several different effects on the one clip, in the order given (the first entry also decides the preview kind: backdrop, time window). Used by the self tests
    /// (<c>--fx-ext-test</c>) to check that every effect of a chain reads its own parameters. The effects must be different definitions (one clip carries an effect once here).
    /// </summary>
    internal bool TryRenderChain(IReadOnlyList<(ShaderEffectDefinition Def, IReadOnlyDictionary<string, double[]> Values)> chain, double progress, PreviewPicture? picture, int scale, ref byte[]? bgra, out string? error)
    {
        error = null;
        if (_disposed || Failed)
        {
            error = Error ?? "the effect preview renderer is not available";
            return false;
        }

        byte[]? result = bgra;
        string? problem = null;
        bool ok = false;
        RenderThread.Invoke(() => { ok = TryRenderCustomCore(chain, progress, picture, scale, ref result, out problem); });
        bgra = result;
        error = problem;
        return ok;
    }

    /// <summary>Render thread only.</summary>
    private bool TryRenderCustomCore(IReadOnlyList<(ShaderEffectDefinition Def, IReadOnlyDictionary<string, double[]> Values)> chain, double progress, PreviewPicture? picture, int scale, ref byte[]? bgra, out string? error)
    {
        error = null;
        ShaderEffectDefinition definition = chain[0].Def;
        if (!Ensure())
        {
            error = Error ?? "the effect preview renderer could not start";
            return false;
        }

        IntPtr texture = IntPtr.Zero;
        try
        {
            int w = Width * Math.Clamp(scale, 1, 2), h = Height * Math.Clamp(scale, 1, 2);
            byte[] pixels = picture != null
                ? PreviewPictures.FitBgra(picture.Bgra, picture.Width, picture.Height, w, h)
                : PreviewPictures.FitBgra(LoadPicture(), Width, Height, w, h);
            texture = MakeTexture(pixels, w, h);

            // One private rig per size, kept: a clip takes its id from a global counter, so one made per call would burn them
            if (!_customRigs.TryGetValue(w, out (Timeline Timeline, Clip Clip, int Frames) rig))
            {
                var made = new Timeline { Width = w, Height = h };
                int count = Math.Max(2, (int)Math.Round(Seconds * made.FrameRate.ToFps()));
                Track track = made.EnsureTrackExists(0);
                var image = new ImageAsset
                {
                    Name = "preview.png",
                    SourcePath = "preview.png",
                    Metadata = new ImageMetadata { FilePath = "preview.png", FileName = "preview.png", Width = w, Height = h },
                };
                var made1 = new Clip { Type = ClipType.Image, Track = track, Asset = image, Start = 0, Duration = count, SourceIn = 0, Speed = 1.0 };
                track.Clips.Add(made1);
                rig = (made, made1, count);
                _customRigs[w] = rig;
            }
            Timeline timeline = rig.Timeline;
            Clip clip = rig.Clip;
            int frames = rig.Frames;

            ClipEffects? effects = null;
            foreach ((ShaderEffectDefinition def, IReadOnlyDictionary<string, double[]> values) in chain)
            {
                var fx = new EffectRef(def.DefId);
                effects = ClipEffects.WithEffect(effects, fx);
                foreach ((string key, double[] v) in values)
                {
                    var value = new ParamValue(v[0], v.Length > 1 ? v[1] : 0.0, v.Length > 2 ? v[2] : 0.0, v.Length > 3 ? v[3] : 0.0);
                    effects = ClipEffects.WithValue(effects, fx, key, value, Components.All, 0, Interpolation.Hold);
                }
            }
            clip.Effects = definition.IsLogic ? null : effects;

            if (definition.NeedsBackdrop)
            {
                // Stage 07: an effect that reads the backdrop needs something UNDER its layer: the picture is the plate, the effect sits on a panel above it
                if (!TryRenderBackdrop(effects, progress, pixels, w, h, ref bgra, out error))
                    return false;
                return true;
            }

            double p = double.IsFinite(progress) ? Math.Clamp(progress, 0.0, 1.0) : 0.0;
            int frame = (int)Math.Round(p * (frames - 1));
            RenderScene scene = SceneBuilder.Build(timeline, frame, w, h);

            List<IntPtr> motionTextures = new(); // Stage 08: a moving picture for an effect that reads other frames
            try
            {
                List<RenderItem> items = new(scene.Layers.Count);
                foreach (RenderLayer layer in scene.Layers)
                {
                    TemporalFrames? temporal = definition.NeedsTime ? MakeMotionWindow(definition, layer.Source.Clip.Id, pixels, w, h, frame, frames, motionTextures) : null;
                    LayerPicture pic = temporal != null ? temporal.Pictures[Math.Clamp(-temporal.MinOffset, 0, temporal.Pictures.Length - 1)] : new LayerPicture(texture, w, h);
                    items.Add(new RenderItem(layer, pic, Temporal: temporal));
                }

                _renderer!.Render(w, h, items);
                if (!_renderer.TryReadCanvas(ref bgra, out int rw, out int rh) || rw != w || rh != h)
                    throw new InvalidOperationException("the picture could not be read back: " + _renderer.ReadbackError);
            }
            finally
            {
                foreach (IntPtr t in motionTextures)
                    VideoDecoderService.ReleaseTexture(t);
            }
            return true;
        }
        catch (Exception ex)
        {
            // (not Fail(): one bad custom preview must not switch the Effects panel's cards off)
            error = "The preview could not be drawn: " + ex.Message;
            SparkyLogger.Log(error, "Effects");
            return false;
        }
        finally
        {
            if (texture != IntPtr.Zero)
                VideoDecoderService.ReleaseTexture(texture);
        }
    }

    /// <summary>The render itself. Render thread only.</summary>
    private bool TryRenderCore(ShaderEffectDefinition definition, double progress, ref byte[]? bgra)
    {
        if (_disposed || Failed || !Ensure())
            return false;

        try
        {
            double p = double.IsFinite(progress) ? Math.Clamp(progress, 0.0, 1.0) : 0.0;
            int frame = (int)Math.Round(p * (_frames - 1));

            if (!_effects.TryGetValue(definition.DefId, out ClipEffects? effects))
            {
                effects = ClipEffects.WithEffect(null, new EffectRef(definition.DefId));
                _effects[definition.DefId] = effects;
            }
            _clip!.Effects = definition.IsLogic ? null : effects; // (the physics effect would make the card's picture fall: its card shows the plain picture)

            if (definition.NeedsBackdrop)
            {
                // Stage 07: the card of an effect that reads the backdrop shows it on a panel over the sample picture (a failure here switches nothing off: the card just has no picture)
                return TryRenderBackdrop(effects, progress, LoadPicture(), Width, Height, ref bgra, out _);
            }

            RenderScene scene = SceneBuilder.Build(_timeline!, frame, Width, Height);

            // Stage 08: an effect that reads other frames is shown on a MOVING picture (the card's still has no other frames): one texture per frame of its window
            List<IntPtr> motionTextures = new();
            try
            {
                List<RenderItem> items = new(scene.Layers.Count);
                foreach (RenderLayer layer in scene.Layers)
                {
                    TemporalFrames? temporal = definition.NeedsTime ? MakeMotionWindow(definition, layer.Source.Clip.Id, LoadPicture(), Width, Height, frame, _frames, motionTextures) : null;
                    LayerPicture pic = temporal != null ? temporal.Pictures[Math.Clamp(-temporal.MinOffset, 0, temporal.Pictures.Length - 1)] : new LayerPicture(_texture, Width, Height);
                    items.Add(new RenderItem(layer, pic, Temporal: temporal));
                }

                // (one renderer thread owns the GPU: Render / TryReadCanvas / Dispose marshal themselves onto it)
                {
                    _renderer!.Render(Width, Height, items);
                    if (!_renderer.TryReadCanvas(ref bgra, out int w, out int h) || w != Width || h != Height)
                        throw new InvalidOperationException("the picture could not be read back: " + _renderer.ReadbackError);
                }
            }
            finally
            {
                foreach (IntPtr t in motionTextures)
                    VideoDecoderService.ReleaseTexture(t);
            }
            return true;
        }
        catch (Exception ex)
        {
            Fail("An effect preview could not be drawn: " + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Stage 08: the pictures of an effect's time window for a preview: <see cref="PreviewPictures.MotionFrame"/> at <paramref name="frame"/> + offset for every offset of the window (clamped to the rig's frames), as
    /// textures (appended to <paramref name="made"/>, the caller releases them). Render thread only.
    /// </summary>
    private static TemporalFrames MakeMotionWindow(ShaderEffectDefinition definition, int clipId, byte[] basePixels, int w, int h, int frame, int frames, List<IntPtr> made)
    {
        (int min, int max) = definition.TimeWindow;
        var pictures = new LayerPicture[max - min + 1];
        for (int k = 0; k < pictures.Length; k++)
        {
            int f = Math.Clamp(frame + min + k, 0, Math.Max(0, frames - 1));
            IntPtr tex = MakeTexture(PreviewPictures.MotionFrame(basePixels, w, h, f, frames), w, h);
            made.Add(tex);
            pictures[k] = new LayerPicture(tex, w, h);
        }
        return new TemporalFrames(clipId, min, pictures);
    }

    /// <summary>
    /// Stage 07: previews an effect that carries <c>sparky:backdrop</c>. The rig is two clips: the PLATE (the preview picture, full frame, no effect) and the EFFECT clip (a rounded panel with soft alpha) above it,
    /// so the effect sees the picture under the panel. The items are handed to the renderer plate first, panel last, whatever order the scene builder lists them in. Render thread only.
    /// </summary>
    private bool TryRenderBackdrop(ClipEffects? effects, double progress, byte[] platePixels, int w, int h, ref byte[]? bgra, out string? error)
    {
        error = null;
        IntPtr plate = IntPtr.Zero, panel = IntPtr.Zero;
        try
        {
            plate = MakeTexture(platePixels, w, h);
            panel = MakeTexture(PreviewPictures.BackdropPanel(w, h).Bgra, w, h);

            if (!_backdropRigs.TryGetValue(w, out (Timeline Timeline, Clip Effect, Clip Plate, int Frames) rig))
            {
                var made = new Timeline { Width = w, Height = h };
                int count = Math.Max(2, (int)Math.Round(Seconds * made.FrameRate.ToFps()));
                Track plateTrack = made.EnsureTrackExists(0);
                Track effectTrack = made.EnsureTrackExists(1);
                Clip MakeClip(Track track, string name)
                {
                    var image = new ImageAsset
                    {
                        Name = name,
                        SourcePath = name,
                        Metadata = new ImageMetadata { FilePath = name, FileName = name, Width = w, Height = h },
                    };
                    var c = new Clip { Type = ClipType.Image, Track = track, Asset = image, Start = 0, Duration = count, SourceIn = 0, Speed = 1.0 };
                    track.Clips.Add(c);
                    return c;
                }
                rig = (made, MakeClip(effectTrack, "panel.png"), MakeClip(plateTrack, "plate.png"), count);
                _backdropRigs[w] = rig;
            }
            rig.Effect.Effects = effects;
            rig.Plate.Effects = null;

            double p = double.IsFinite(progress) ? Math.Clamp(progress, 0.0, 1.0) : 0.0;
            int frame = (int)Math.Round(p * (rig.Frames - 1));
            RenderScene scene = SceneBuilder.Build(rig.Timeline, frame, w, h);

            var items = new List<RenderItem>(scene.Layers.Count);
            foreach (RenderLayer layer in scene.Layers)
            {
                if (ReferenceEquals(layer.Source.Clip, rig.Plate))
                    items.Add(new RenderItem(layer, new LayerPicture(plate, w, h)));
            }
            foreach (RenderLayer layer in scene.Layers)
            {
                if (ReferenceEquals(layer.Source.Clip, rig.Effect))
                    items.Add(new RenderItem(layer, new LayerPicture(panel, w, h, HasAlpha: true)));
            }

            _renderer!.Render(w, h, items);
            if (!_renderer.TryReadCanvas(ref bgra, out int rw, out int rh) || rw != w || rh != h)
                throw new InvalidOperationException("the picture could not be read back: " + _renderer.ReadbackError);
            return true;
        }
        catch (Exception ex)
        {
            error = "The backdrop preview could not be drawn: " + ex.Message;
            SparkyLogger.Log(error, "Effects");
            return false;
        }
        finally
        {
            if (plate != IntPtr.Zero)
                VideoDecoderService.ReleaseTexture(plate);
            if (panel != IntPtr.Zero)
                VideoDecoderService.ReleaseTexture(panel);
        }
    }

    // ------------------------------------------------------------------ setup

    private bool Ensure()
    {
        if (_ready)
            return true;

        try
        {
            byte[] pixels = LoadPicture();

            _hwnd = OperatingSystem.IsWindows()
                ? CreateWindowExW(WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE, "Static", "SparkyEdit effect preview", WS_POPUP, 0, 0, 16, 16, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero)
                : SparkyEdit.Features.LinuxX11.CreateHiddenWindow(16, 16);
            if (_hwnd == IntPtr.Zero)
                throw new InvalidOperationException("the hidden preview window could not be created");

            var renderer = new DiligentRenderer();
            if (!OperatingSystem.IsWindows())
                renderer.Initialize(SparkyEdit.Features.LinuxX11.Display, _hwnd, 16, 16);
            else
                renderer.Initialize(_hwnd, 16, 16);
            _renderer = renderer;

            _texture = MakeTexture(pixels);

            _timeline = new Timeline { Width = Width, Height = Height };
            _frames = Math.Max(2, (int)Math.Round(Seconds * _timeline.FrameRate.ToFps()));
            Track track = _timeline.EnsureTrackExists(0);

            var image = new ImageAsset
            {
                Name = "preview.png",
                SourcePath = "preview.png",
                Metadata = new ImageMetadata { FilePath = "preview.png", FileName = "preview.png", Width = Width, Height = Height },
            };
            _clip = new Clip { Type = ClipType.Image, Track = track, Asset = image, Start = 0, Duration = _frames, SourceIn = 0, Speed = 1.0 };
            track.Clips.Add(_clip);

            _ready = true;
            return true;
        }
        catch (Exception ex)
        {
            Fail("Effect previews could not start: " + ex.Message);
            return false;
        }
    }

    /// <summary>The picture inside the program: deflated BGRA, <see cref="Width"/> x <see cref="Height"/> x 4 bytes once open.</summary>
    private static byte[] LoadPicture()
    {
        using Stream? resource = typeof(EffectPreviewRenderer).Assembly.GetManifestResourceStream(PictureResource)
            ?? throw new InvalidDataException("the preview picture is missing from the program (" + PictureResource + ")");
        using var inflate = new ZLibStream(resource, CompressionMode.Decompress);

        byte[] pixels = new byte[Width * Height * 4];
        inflate.ReadExactly(pixels);
        return pixels;
    }

    private static IntPtr MakeTexture(byte[] pixels) => MakeTexture(pixels, Width, Height);

    private static unsafe IntPtr MakeTexture(byte[] pixels, int width, int height)
    {
        IntPtr texture;
        fixed (byte* p = pixels)
        {
            IntPtr[] levels = [(IntPtr)p];
            int[] pitches = [width * 4];
            if (!VideoDecoderService.Instance.TryCreateTexture(width, height, levels, pitches, out texture))
                throw new InvalidOperationException(VideoDecoderService.Instance.LastError ?? "the preview picture could not be created");
        }
        return texture;
    }

    private void Fail(string message)
    {
        _failed = true;
        Error = message;
        SparkyLogger.Log(message, "Effects");
        Cleanup();
    }

    // ------------------------------------------------------------------ cleanup

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Cleanup();
    }

    private void Cleanup()
    {
        // The hidden window is made on the render thread (Ensure runs there), so it is destroyed there too
        if (!RenderThread.IsRenderThread)
        {
            try
            {
                RenderThread.Invoke(CleanupOnRenderThread);
            }
            catch
            {
                // shutting down
            }
            return;
        }
        CleanupOnRenderThread();
    }

    private void CleanupOnRenderThread()
    {
        _ready = false;
        try
        {
            // (one renderer thread owns the GPU: Render / TryReadCanvas / Dispose marshal themselves onto it)
            {
                _renderer?.Dispose();
                _renderer = null;
            }
        }
        catch
        {
            // already failing or shutting down
        }

        if (_texture != IntPtr.Zero)
            VideoDecoderService.ReleaseTexture(_texture);
        _texture = IntPtr.Zero;

        if (_hwnd != IntPtr.Zero)
        {
            if (OperatingSystem.IsWindows())
                DestroyWindow(_hwnd);
            else
                SparkyEdit.Features.LinuxX11.DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }
    }

    private const uint WS_POPUP = 0x80000000;
    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WS_EX_NOACTIVATE = 0x08000000;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(uint exStyle, string className, string windowName, uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(IntPtr hwnd);
}
