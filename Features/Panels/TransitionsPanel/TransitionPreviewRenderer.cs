namespace SparkyEdit.TransitionsPanel;

using SparkyEdit.AssetPanel;
using SparkyEdit.Mcp.Creator;
using SparkyEdit.PlaybackPipeline.GpuRendering;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.PlaybackPipeline.VideoAndImageDecoding;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

/// <summary>
/// Plays a transition for the panel's cards with the REAL transition: its HLSL, run by the same renderer, through the same scene builder as the timeline.
/// <para>
/// How: a private two clip timeline (clip A, then clip B, touching, with the transition between them, never part of the project) is run through
/// <see cref="SceneBuilder"/> at the frame that matches the wanted progress, so the layers carry exactly the phase and shader a real clip would. Clip A and clip B are two
/// little pictures made here (a blue "A", an orange "B"). A second <see cref="DiligentRenderer"/> (its swap chain sits on a hidden window that is never shown) draws
/// them and <see cref="DiligentRenderer.TryReadCanvas"/> hands the picture back. Everything runs on the thread that calls it (the UI thread); the GPU is shared with the
/// viewer through <see cref="RenderThread"/>.
/// </para>
/// <para>
/// When the renderer cannot start (an old SceneRenderer.dll, no GPU) <see cref="Failed"/> becomes true and the cards say the preview is unavailable (there is no fake preview).
/// Dispose it BEFORE <see cref="VideoDecoderService"/> (Program.cs does).
/// </para>
/// </summary>
public sealed class TransitionPreviewRenderer : IDisposable
{
    /// <summary>Size of the picture a preview renders (16:9).</summary>
    public const int Width = 256;
    public const int Height = 144;

    // Two clips of 300 frames; a Between transition of 100 frames on each side of their cut: 200 steps of progress, so a slow transition still plays smoothly.
    private const int ClipFrames = 300;
    private const int SideFrames = 100;

    private static readonly Lazy<TransitionPreviewRenderer> LazyInstance = new(() => new TransitionPreviewRenderer(), true);

    public static TransitionPreviewRenderer Instance => LazyInstance.Value;

    public static void DisposeIfCreated()
    {
        if (LazyInstance.IsValueCreated)
            LazyInstance.Value.Dispose();
    }

    private DiligentRenderer? _renderer;
    private IntPtr _hwnd;
    private IntPtr _textureA;
    private IntPtr _textureB;
    private Timeline? _timeline;
    private Clip? _clipA;
    private Clip? _clipB;
    private bool _ready;
    private bool _disposed;
    private readonly Dictionary<string, Transition> _transitions = new(StringComparer.Ordinal);

    private TransitionPreviewRenderer() { }

    /// <summary>
    /// Starts the renderer (hidden window, GPU, the two pictures) ahead of the first card, so the cards have their first picture as soon as the panel is seen.
    /// UI thread only. Safe to call again.
    /// </summary>
    public void Warm() => Ensure();

    /// <summary>True once the renderer could not be started or drawn: stop asking, the cards say the preview is unavailable.</summary>
    public bool Failed { get; private set; }

    public string? Error { get; private set; }

    /// <summary>
    /// Renders <paramref name="definition"/> at <paramref name="progress"/> (0 = clip A alone, 1 = clip B alone) into <paramref name="bgra"/>
    /// (BGRA8, <see cref="Width"/> x <see cref="Height"/>, top row first; the array is replaced when it is null or too small). False when it could not be drawn.
    /// </summary>
    public bool TryRender(TransitionDefinition definition, double progress, ref byte[]? bgra)
    {
        if (_disposed || Failed || !Ensure())
            return false;

        try
        {
            Transition transition = TransitionFor(definition);
            int total = transition.TotalDuration;
            double p = double.IsFinite(progress) ? Math.Clamp(progress, 0.0, 1.0) : 0.0;

            // p = 1 is the frame after the transition: clip B on its own, exactly what the timeline shows once it is over
            int frame = p >= 1.0 ? transition.End : transition.Start + (int)Math.Round(p * (total - 1));

            Track track = _clipA!.Track;
            track.Transitions.Clear();
            track.Transitions.Add(transition);

            RenderScene scene = SceneBuilder.Build(_timeline!, frame, Width, Height);

            List<RenderItem> items = new(scene.Layers.Count);
            foreach (RenderLayer layer in scene.Layers)
            {
                IntPtr texture = ReferenceEquals(layer.Source.Clip, _clipA) ? _textureA : _textureB;
                items.Add(new RenderItem(layer, new LayerPicture(texture, Width, Height)));
            }

            // (one renderer thread owns the GPU: Render / TryReadCanvas / Dispose marshal themselves onto it)
            {
                _renderer!.Render(Width, Height, items);
                if (!_renderer.TryReadCanvas(ref bgra, out int w, out int h) || w != Width || h != Height)
                    throw new InvalidOperationException("the picture could not be read back: " + _renderer.ReadbackError);
            }
            return true;
        }
        catch (Exception ex)
        {
            Fail("A transition preview could not be drawn: " + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Renders for the MCP preview tools (VFX Unlock, Stage 02): like <see cref="TryRender"/> but between other pictures, with other parameter values and at <paramref name="scale"/> times the card size.
    /// A private two clip timeline is made for the call (the cards' timeline is not touched). <paramref name="pictureA"/> / <paramref name="pictureB"/> null = the built-in blue "A" / orange "B".
    /// <paramref name="values"/> are the (up to 4) shader parameters in order, null = the definition's defaults. UI thread, like <see cref="TryRender"/>. False with <paramref name="error"/> when it could not be drawn.
    /// </summary>
    internal bool TryRenderCustom(TransitionDefinition definition, double progress, PreviewPicture? pictureA, PreviewPicture? pictureB, float[]? values, int scale, ref byte[]? bgra, out string? error)
    {
        error = null;
        if (_disposed || Failed || !Ensure())
        {
            error = Error ?? "the transition preview renderer is not available";
            return false;
        }

        IntPtr textureA = IntPtr.Zero, textureB = IntPtr.Zero;
        try
        {
            int w = Width * Math.Clamp(scale, 1, 2), h = Height * Math.Clamp(scale, 1, 2);
            textureA = pictureA != null ? MakeTexture(PreviewPictures.FitBgra(pictureA.Bgra, pictureA.Width, pictureA.Height, w, h), w, h) : MakeTexture('A', (0x3b, 0x82, 0xf6), w, h);
            textureB = pictureB != null ? MakeTexture(PreviewPictures.FitBgra(pictureB.Bgra, pictureB.Width, pictureB.Height, w, h), w, h) : MakeTexture('B', (0xf9, 0x73, 0x16), w, h);

            // One private rig per size, kept: clips and transitions take ids from global counters, so a rig made per call would burn them
            Rig rig = RigFor(w, h);
            Timeline timeline = rig.Timeline;
            Clip clipA = rig.ClipA, clipB = rig.ClipB;
            Track track = clipA.Track;
            if (!rig.Transitions.TryGetValue(definition.Id, out Transition? transition))
            {
                transition = new Transition
                {
                    Asset = new TransitionAsset { Name = definition.Name, DefinitionId = definition.Id },
                    Type = TransitionType.Between,
                    ClipLeft = clipA,
                    ClipRight = clipB,
                    LeftDuration = SideFrames,
                    RightDuration = SideFrames,
                };
                rig.Transitions[definition.Id] = transition;
            }
            transition.Settings = values != null ? TransitionSettings.From(values) : null;
            track.Transitions.Clear();
            track.Transitions.Add(transition);

            double p = double.IsFinite(progress) ? Math.Clamp(progress, 0.0, 1.0) : 0.0;
            int frame = p >= 1.0 ? transition.End : transition.Start + (int)Math.Round(p * (transition.TotalDuration - 1));
            RenderScene scene = SceneBuilder.Build(timeline, frame, w, h);

            List<RenderItem> items = new(scene.Layers.Count);
            foreach (RenderLayer layer in scene.Layers)
                items.Add(new RenderItem(layer, new LayerPicture(ReferenceEquals(layer.Source.Clip, clipA) ? textureA : textureB, w, h)));

            _renderer!.Render(w, h, items);
            if (!_renderer.TryReadCanvas(ref bgra, out int rw, out int rh) || rw != w || rh != h)
                throw new InvalidOperationException("the picture could not be read back: " + _renderer.ReadbackError);
            return true;
        }
        catch (Exception ex)
        {
            // (not Fail(): one bad custom preview must not switch the Transitions panel's cards off)
            error = "The preview could not be drawn: " + ex.Message;
            SparkyLogger.Log(error, "Transitions");
            return false;
        }
        finally
        {
            if (textureA != IntPtr.Zero)
                VideoDecoderService.ReleaseTexture(textureA);
            if (textureB != IntPtr.Zero)
                VideoDecoderService.ReleaseTexture(textureB);
        }
    }

    // ------------------------------------------------------------------ setup

    private bool Ensure()
    {
        if (_ready)
            return true;

        try
        {
            _hwnd = OperatingSystem.IsWindows()
                ? CreateWindowExW(WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE, "Static", "SparkyEdit transition preview", WS_POPUP, 0, 0, 16, 16, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero)
                : SparkyEdit.Features.LinuxX11.CreateHiddenWindow(16, 16);
            if (_hwnd == IntPtr.Zero)
                throw new InvalidOperationException("the hidden preview window could not be created");

            var renderer = new DiligentRenderer();
            if (!OperatingSystem.IsWindows())
                renderer.Initialize(SparkyEdit.Features.LinuxX11.Display, _hwnd, 16, 16);
            else
                renderer.Initialize(_hwnd, 16, 16);
            _renderer = renderer;

            _textureA = MakeTexture(letter: 'A', background: (0x3b, 0x82, 0xf6));
            _textureB = MakeTexture(letter: 'B', background: (0xf9, 0x73, 0x16));

            _timeline = new Timeline { Width = Width, Height = Height };
            Track track = _timeline.EnsureTrackExists(0);
            _clipA = AddClip(track, 0);
            _clipB = AddClip(track, ClipFrames);

            _ready = true;
            return true;
        }
        catch (Exception ex)
        {
            Fail("Transition previews could not start: " + ex.Message);
            return false;
        }
    }

    private sealed class Rig
    {
        public required Timeline Timeline { get; init; }
        public required Clip ClipA { get; init; }
        public required Clip ClipB { get; init; }
        public Dictionary<string, Transition> Transitions { get; } = new(StringComparer.Ordinal);
    }

    private readonly Dictionary<int, Rig> _rigs = new();

    private Rig RigFor(int w, int h)
    {
        if (_rigs.TryGetValue(w, out Rig? rig))
            return rig;
        var timeline = new Timeline { Width = w, Height = h };
        Track track = timeline.EnsureTrackExists(0);
        rig = new Rig { Timeline = timeline, ClipA = AddClip(track, 0, w, h), ClipB = AddClip(track, ClipFrames, w, h) };
        _rigs[w] = rig;
        return rig;
    }

    private static Clip AddClip(Track track, int start) => AddClip(track, start, Width, Height);

    private static Clip AddClip(Track track, int start, int width, int height)
    {
        var image = new ImageAsset
        {
            Name = "preview.png",
            SourcePath = "preview.png",
            Metadata = new ImageMetadata { FilePath = "preview.png", FileName = "preview.png", Width = width, Height = height },
        };
        Clip clip = new() { Type = ClipType.Image, Track = track, Asset = image, Start = start, Duration = ClipFrames, SourceIn = 0, Speed = 1.0 };
        track.Clips.Add(clip);
        return clip;
    }

    /// <summary>The transition between clip A and clip B for this definition (made once: a transition takes an id from the project's counter).</summary>
    private Transition TransitionFor(TransitionDefinition definition)
    {
        if (_transitions.TryGetValue(definition.Id, out Transition? existing))
            return existing;

        var made = new Transition
        {
            Asset = new TransitionAsset { Name = definition.Name, DefinitionId = definition.Id },
            Type = TransitionType.Between,
            ClipLeft = _clipA,
            ClipRight = _clipB,
            LeftDuration = SideFrames,
            RightDuration = SideFrames,
        };
        _transitions[definition.Id] = made;
        return made;
    }

    private void Fail(string message)
    {
        Failed = true;
        Error = message;
        SparkyLogger.Log(message, "Transitions");
        Cleanup();
    }

    // ------------------------------------------------------------------ the two pictures

    /// <summary>A flat colour with a big white letter, as a BGRA texture of the renderer.</summary>
    private static IntPtr MakeTexture(char letter, (byte R, byte G, byte B) background) => MakeTexture(letter, background, Width, Height);

    private static unsafe IntPtr MakeTexture(char letter, (byte R, byte G, byte B) background, int width, int height)
    {
        byte[] pixels = new byte[width * height * 4];
        Segment[] strokes = letter == 'A' ? LetterA : LetterB;
        const double halfThickness = 0.055; // in letter units (the letter is 1 high)
        double scale = height * 0.62;       // pixels per letter unit
        double cx = width / 2.0;
        double cy = height / 2.0;

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                double lx = (x + 0.5 - cx) / scale;
                double ly = (y + 0.5 - cy) / scale;

                double nearest = double.MaxValue;
                foreach (Segment s in strokes)
                    nearest = Math.Min(nearest, DistanceToSegment(lx, ly, s));

                // One pixel of soft edge
                double coverage = Math.Clamp((halfThickness - nearest) * scale + 0.5, 0.0, 1.0);
                int i = (y * width + x) * 4;
                pixels[i + 0] = (byte)Math.Round(background.B + (255 - background.B) * coverage);
                pixels[i + 1] = (byte)Math.Round(background.G + (255 - background.G) * coverage);
                pixels[i + 2] = (byte)Math.Round(background.R + (255 - background.R) * coverage);
                pixels[i + 3] = 255;
            }
        }

        return MakeTexture(pixels, width, height);
    }

    /// <summary>A BGRA picture as a texture of the renderer.</summary>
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


    private readonly record struct Segment(double X1, double Y1, double X2, double Y2);

    private static Segment[] Poly(params (double X, double Y)[] points)
    {
        Segment[] result = new Segment[points.Length - 1];
        for (int i = 0; i < result.Length; i++)
            result[i] = new Segment(points[i].X, points[i].Y, points[i + 1].X, points[i + 1].Y);
        return result;
    }

    // Letters as strokes in a box of -0.5..0.5 (y down)
    private static readonly Segment[] LetterA =
    [
        .. Poly((-0.30, 0.5), (0.0, -0.5), (0.30, 0.5)),
        .. Poly((-0.17, 0.12), (0.17, 0.12)),
    ];

    private static readonly Segment[] LetterB =
    [
        .. Poly((-0.28, -0.5), (-0.28, 0.5)),
        .. Poly((-0.28, -0.5), (0.08, -0.5), (0.26, -0.38), (0.26, -0.12), (0.08, 0.0), (-0.28, 0.0)),
        .. Poly((-0.28, 0.0), (0.12, 0.0), (0.32, 0.12), (0.32, 0.38), (0.12, 0.5), (-0.28, 0.5)),
    ];

    private static double DistanceToSegment(double px, double py, Segment s)
    {
        double dx = s.X2 - s.X1;
        double dy = s.Y2 - s.Y1;
        double lengthSquared = dx * dx + dy * dy;
        double t = lengthSquared <= 0.0 ? 0.0 : Math.Clamp(((px - s.X1) * dx + (py - s.Y1) * dy) / lengthSquared, 0.0, 1.0);
        double ex = s.X1 + t * dx - px;
        double ey = s.Y1 + t * dy - py;
        return Math.Sqrt(ex * ex + ey * ey);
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

        if (_textureA != IntPtr.Zero)
            VideoDecoderService.ReleaseTexture(_textureA);
        if (_textureB != IntPtr.Zero)
            VideoDecoderService.ReleaseTexture(_textureB);
        _textureA = _textureB = IntPtr.Zero;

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
