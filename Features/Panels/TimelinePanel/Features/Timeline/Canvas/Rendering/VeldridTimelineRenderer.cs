namespace SparkyEdit.TimelinePanel.Features;

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Veldrid;
using Veldrid.SPIRV;
using PixelFormat = Veldrid.PixelFormat;

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct QuadVertex(float x, float y)
{
    public Vector2 Position = new(x, y);
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct TimelineUniforms
{
    public Vector2 Resolution;
    public float ScrollOffset;
    public float Zoom;
    public float TotalPeaks;
    public float PeaksTexWidth;
    public float PeaksTexHeight;
    public float DpiScale;
}

[SupportedOSPlatform("windows")]
public sealed class VeldridTimelineRenderer : IDisposable
{
    private const uint ThumbWidth = 1024;
    private const uint ThumbHeight = 576;
    private const uint MaxThumbLayers = 16;
    // Waveform texture: one row per visible audio clip, one texel per screen-pixel column (left,right peak).
    private const int WaveformAtlasWidth = 8192;
    private const int WaveformAtlasRows = 256;

    private GraphicsDevice? _gd;
    private Swapchain? _swapchain;
    private CommandList? _cl;
    private Pipeline? _pipeline;
    private ResourceLayout? _resourceLayout;
    private DeviceBuffer? _vertexBuffer;
    private DeviceBuffer? _instanceBuffer;
    private DeviceBuffer? _uniformBuffer;
    private ResourceSet? _resourceSet;

    private Texture? _catTexArray;
    private Texture? _peaksTex;
    private TextureView? _catView;
    private TextureView? _peaksView;
    private Sampler? _linearSamp;
    private Sampler? _pointSamp;

    // Slot caches mapping file paths to GPU array layer / row slots
    private readonly Dictionary<string, int> _thumbSlotMap = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, float> _thumbAspectMap = new(StringComparer.OrdinalIgnoreCase);
    // Layers of the thumbnail array are handed out one by one (_nextThumbSlot); a released one (ReleaseThumbs) is used again before a new one is taken
    private int _nextThumbSlot;
    private readonly Stack<int> _freeThumbSlots = new();
    private WaveformStore? _waveStore;
    private readonly Vector2[] _waveScratch = new Vector2[WaveformAtlasWidth];
    private int _waveRowCursor;

    /// <summary>Raised (from a worker thread) when a waveform finished loading and the view should redraw.</summary>
    public event Action? WaveformDataLoaded;

    private readonly TextAtlasManager _atlasManager = new();
    private GpuItemInstance[] _sceneBuffer = new GpuItemInstance[65536];
    private TimelineUniforms _uniforms;

    public TextAtlasManager AtlasManager => _atlasManager;

    public void Initialize(IntPtr hwnd, uint width, uint height, float dpi)
    {
        Dispose();

        var options = new GraphicsDeviceOptions
        {
            SyncToVerticalBlank = false,
            PreferStandardClipSpaceYDirection = true,
        };

        var swapchainDesc = new SwapchainDescription(
            SwapchainSource.CreateWin32(hwnd, IntPtr.Zero),
            Math.Max(1, width),
            Math.Max(1, height),
            null,
            false
        );

        _gd = GraphicsDevice.CreateD3D11(options, swapchainDesc);
        _swapchain = _gd.MainSwapchain;

        var factory = _gd.ResourceFactory;

        _atlasManager.Initialize(_gd, factory, dpi);

        // 16-layer Texture2DArray for video filmstrips and posters
        _catTexArray = factory.CreateTexture(new TextureDescription(
            ThumbWidth, ThumbHeight, 1, 1, MaxThumbLayers,
            PixelFormat.B8_G8_R8_A8_UNorm, TextureUsage.Sampled, TextureType.Texture2D));
        _catView = factory.CreateTextureView(new TextureViewDescription(_catTexArray));

        // Waveform texture: 8192 columns x 256 rows of (left,right) peak floats
        _waveStore = new WaveformStore(ResolvePath);
        _waveStore.Loaded += () => WaveformDataLoaded?.Invoke();
        _peaksTex = factory.CreateTexture(new TextureDescription(
            (uint)WaveformAtlasWidth, (uint)WaveformAtlasRows, 1, 1, 1,
            PixelFormat.R32_G32_Float, TextureUsage.Sampled, TextureType.Texture2D));
        _peaksView = factory.CreateTextureView(_peaksTex);

        _linearSamp = factory.CreateSampler(SamplerDescription.Linear);
        _pointSamp = factory.CreateSampler(SamplerDescription.Point);

        QuadVertex[] quad = [new(0, 0), new(1, 0), new(1, 1), new(0, 0), new(1, 1), new(0, 1)];

        _vertexBuffer = factory.CreateBuffer(new BufferDescription(
            (uint)(quad.Length * Marshal.SizeOf<QuadVertex>()), BufferUsage.VertexBuffer));
        _gd.UpdateBuffer(_vertexBuffer, 0, quad);

        _uniformBuffer = factory.CreateBuffer(new BufferDescription(
            (uint)Marshal.SizeOf<TimelineUniforms>(), BufferUsage.UniformBuffer | BufferUsage.Dynamic));

        Shader[] shaders = factory.CreateFromSpirv(
            new ShaderDescription(ShaderStages.Vertex, Encoding.UTF8.GetBytes(LoadEmbeddedShader("TrackLane.vert")), "main"),
            new ShaderDescription(ShaderStages.Fragment, Encoding.UTF8.GetBytes(LoadEmbeddedShader("TrackLane.frag")), "main")
        );

        var vertexLayout = new VertexLayoutDescription(
            new VertexElementDescription("Position", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float2)
        );

        var instanceLayout = new VertexLayoutDescription(
            stride: (uint)Marshal.SizeOf<GpuItemInstance>(),
            instanceStepRate: 1,
            new VertexElementDescription("Bounds", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float4),
            new VertexElementDescription("BodyColor", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float4),
            new VertexElementDescription("HeaderColor", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float4),
            new VertexElementDescription("ItemState", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float4),
            new VertexElementDescription("Display", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float4),
            new VertexElementDescription("Media", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float4)
        );

        _resourceLayout = factory.CreateResourceLayout(
            new ResourceLayoutDescription(
                new ResourceLayoutElementDescription("Uniforms", ResourceKind.UniformBuffer, ShaderStages.Vertex | ShaderStages.Fragment),
                new ResourceLayoutElementDescription("CatTex", ResourceKind.TextureReadOnly, ShaderStages.Fragment),
                new ResourceLayoutElementDescription("PeaksTex", ResourceKind.TextureReadOnly, ShaderStages.Fragment),
                new ResourceLayoutElementDescription("AtlasTex", ResourceKind.TextureReadOnly, ShaderStages.Fragment),
                new ResourceLayoutElementDescription("LinearSamp", ResourceKind.Sampler, ShaderStages.Fragment),
                new ResourceLayoutElementDescription("PointSamp", ResourceKind.Sampler, ShaderStages.Fragment)
            )
        );

        RecreateResourceSet();

        _pipeline = factory.CreateGraphicsPipeline(
            new GraphicsPipelineDescription
            {
                BlendState = BlendStateDescription.SingleAlphaBlend,
                DepthStencilState = DepthStencilStateDescription.Disabled,
                RasterizerState = RasterizerStateDescription.CullNone,
                PrimitiveTopology = PrimitiveTopology.TriangleList,
                ResourceLayouts = [_resourceLayout],
                ShaderSet = new ShaderSetDescription([vertexLayout, instanceLayout], shaders),
                Outputs = _swapchain.Framebuffer.OutputDescription,
            }
        );

        _cl = factory.CreateCommandList();
    }

    public void Render(TimelineViewState state, TimelineLayout layout, float dpi)
    {
        if (_gd == null || _swapchain == null || _cl == null || _pipeline == null || _uniformBuffer == null)
            return;

        _atlasManager.UpdateDynamicTitles(_gd, state, dpi);

        int requiredCapacity = state.Clips.Count + state.Tracks.Count + state.Transitions.Count + (state.Clips.Count * 2) + state.GapViewState.Count + state.CutViewState.Count + 1 + 512;
        if (_sceneBuffer.Length < requiredCapacity)
        {
            Array.Resize(ref _sceneBuffer, Math.Max(requiredCapacity * 2, 65536));
        }

        _waveRowCursor = 0;
        int count = TimelineSceneBuilder.BuildScene(
            state,
            layout,
            _sceneBuffer,
            resolveThumbSlot: GetOrUploadThumbSlot,
            resolveWaveform: ResolveWaveformRow,
            resolveThumbAspect: GetThumbAspect,
            dpi: dpi,
            waveformBudget: WaveformAtlasRows
        );

        // ⚡ Resolution is always read from the live swapchain framebuffer,
        //    so shaders automatically target the true native pixel size.
        _uniforms.Resolution = new Vector2(_swapchain.Framebuffer.Width, _swapchain.Framebuffer.Height);
        _uniforms.ScrollOffset = state.ScrollOffset;
        _uniforms.Zoom = state.Zoom;
        _uniforms.TotalPeaks = 0;
        _uniforms.PeaksTexWidth = WaveformAtlasWidth;
        _uniforms.PeaksTexHeight = WaveformAtlasRows;
        _uniforms.DpiScale = dpi;

        _gd.UpdateBuffer(_uniformBuffer, 0, ref _uniforms);

        _cl.Begin();
        _cl.SetFramebuffer(_swapchain.Framebuffer);
        Vector4 clear = TimelinePalette.Clear; // follows the light / dark theme
        _cl.ClearColorTarget(0, new RgbaFloat(clear.X, clear.Y, clear.Z, clear.W));

        // ⚡ Only issue draw calls when there is visible content,
        //    but ALWAYS submit + present so resize never shows a stale frame.
        if (count > 0 && _resourceSet != null)
        {
            uint requiredBytes = (uint)(count * Marshal.SizeOf<GpuItemInstance>());
            if (_instanceBuffer == null || _instanceBuffer.SizeInBytes < requiredBytes)
            {
                _instanceBuffer?.Dispose();
                _instanceBuffer = _gd.ResourceFactory.CreateBuffer(
                    new BufferDescription(Math.Max(requiredBytes, 4096), BufferUsage.VertexBuffer | BufferUsage.Dynamic));
            }

            _gd.UpdateBuffer(_instanceBuffer, 0, _sceneBuffer.AsSpan(0, count));

            _cl.SetPipeline(_pipeline);
            _cl.SetGraphicsResourceSet(0, _resourceSet);
            _cl.SetVertexBuffer(0, _vertexBuffer);
            _cl.SetVertexBuffer(1, _instanceBuffer);
            _cl.Draw(vertexCount: 6, instanceCount: (uint)count, 0, 0);
        }

        _cl.End();
        _gd.SubmitCommands(_cl);
        _gd.SwapBuffers(_swapchain);
    }

    #region Dynamic Cached Media Management

    private int GetOrUploadThumbSlot(string? path)
    {
        if (string.IsNullOrEmpty(path) || _gd == null || _catTexArray == null)
            return -1;

        if (_thumbSlotMap.TryGetValue(path, out int existingSlot))
            return existingSlot;

        string resolved = ResolvePath(path);
        if (!File.Exists(resolved))
        {
            _thumbSlotMap[path] = -1;
            return -1;
        }

        if (!_freeThumbSlots.TryPop(out int slot))
        {
            if (_nextThumbSlot >= MaxThumbLayers)
                return 0;
            slot = _nextThumbSlot++;
        }

        float aspect = UploadImageToLayer(resolved, (uint)slot);
        _thumbAspectMap[path] = aspect;
        _thumbSlotMap[path] = slot;
        return slot;
    }

    /// <summary>
    /// Forgets every thumbnail / filmstrip / waveform that was looked up while its file was missing, so it is looked up again
    /// (after the media cache was rebuilt). Textures that were uploaded stay.
    /// </summary>
    public void ForgetMissingMedia()
    {
        foreach (var key in _thumbSlotMap.Where(kv => kv.Value == -1).Select(kv => kv.Key).ToList())
            _thumbSlotMap.Remove(key);
        _waveStore?.ForgetFailed();
    }

    /// <summary>
    /// Gives the thumbnail layers of these files back (temporary pictures, like the ghost clips of a drop from Explorer): the layers are few
    /// and otherwise never freed. Whatever is still drawn from them is uploaded again the next time it is looked up.
    /// </summary>
    public void ReleaseThumbs(IEnumerable<string> paths)
    {
        foreach (string path in paths)
        {
            if (!_thumbSlotMap.Remove(path, out int slot))
                continue;

            _thumbAspectMap.Remove(path);
            if (slot >= 0)
                _freeThumbSlots.Push(slot);
        }
    }

    /// <summary>Source aspect ratio (w/h) of an uploaded thumbnail/filmstrip tile; 0 if unknown.</summary>
    private float GetThumbAspect(string? path) =>
        path != null && _thumbAspectMap.TryGetValue(path, out float a) ? a : 0f;

    /// <summary>
    /// Produces one (left,right) peak pair per visible screen-pixel column for an audio clip and uploads it to a row of the
    /// waveform texture. Returns the row, or -1 if the peaks are not loaded yet (they load on a background thread).
    /// </summary>
    private int ResolveWaveformRow(string path, double srcStartSec, double srcSecPerPixel, int firstColumn, int columnCount, out int channels)
    {
        channels = 1;
        if (_gd == null || _peaksTex == null || _waveStore == null || columnCount <= 0)
            return -1;
        if (_waveRowCursor >= WaveformAtlasRows)
            return -1;

        var pyramid = _waveStore.TryGet(path);
        if (pyramid == null)
            return -1;

        channels = pyramid.Channels;
        int count = Math.Min(columnCount, WaveformAtlasWidth);
        pyramid.FillColumns(_waveScratch.AsSpan(0, count), srcStartSec, srcSecPerPixel, firstColumn);

        int row = _waveRowCursor++;
        _gd.UpdateTexture(_peaksTex, _waveScratch, 0, (uint)row, 0, (uint)count, 1, 1, 0, 0);
        return row;
    }

    private static string ResolvePath(string path)
    {
        if (File.Exists(path)) return path;

        string fileName = Path.GetFileName(path);
        string cacheRoot = global::SparkyEdit.Features.SparkyPaths.CacheRoot;
        string[] searchLocations =
        [
            Path.Combine(AppContext.BaseDirectory, path),
            Path.Combine(AppContext.BaseDirectory, "samples", fileName),
            Path.Combine(Directory.GetCurrentDirectory(), path),
            Path.Combine(Directory.GetCurrentDirectory(), "samples", fileName),
            Path.Combine(cacheRoot, "Thumbnails", "Filmstrips", fileName),
            Path.Combine(cacheRoot, "Thumbnails", "Posters", fileName),
            Path.Combine(cacheRoot, "Peaks", fileName),
            Path.Combine(cacheRoot, "Image", fileName),
            @"C:\Users\PC\Desktop\SparkyEdit\samples\" + fileName
        ];

        foreach (var loc in searchLocations)
        {
            if (File.Exists(loc)) return loc;
        }

        return path;
    }

    private float UploadImageToLayer(string path, uint arrayLayer)
    {
        using var srcBmp = new Bitmap(path);
        float aspect = srcBmp.Height > 0 ? (float)srcBmp.Width / srcBmp.Height : 0f;

        int w = (int)ThumbWidth;
        int h = (int)ThumbHeight;

        using var bmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.DrawImage(srcBmp, 0, 0, w, h);
        }

        var bmpData = bmp.LockBits(
            new Rectangle(0, 0, w, h),
            ImageLockMode.ReadWrite,
            System.Drawing.Imaging.PixelFormat.Format32bppArgb
        );

        unsafe
        {
            byte* ptr = (byte*)bmpData.Scan0;
            int totalBytes = bmpData.Stride * h;
            for (int i = 0; i < totalBytes; i += 4)
            {
                ptr[i + 3] = 255;
            }
        }

        _gd!.UpdateTexture(
            _catTexArray!,
            bmpData.Scan0,
            (uint)(bmpData.Stride * h),
            0, 0, 0,
            (uint)w, (uint)h, 1,
            0, arrayLayer
        );

        bmp.UnlockBits(bmpData);
        return aspect;
    }

    private void RecreateResourceSet()
    {
        if (_gd == null || _resourceLayout == null || _uniformBuffer == null ||
            _catView == null || _peaksView == null || _atlasManager.AtlasView == null ||
            _linearSamp == null || _pointSamp == null) return;

        _resourceSet?.Dispose();
        _resourceSet = _gd.ResourceFactory.CreateResourceSet(
            new ResourceSetDescription(
                _resourceLayout,
                _uniformBuffer,
                _catView,
                _peaksView,
                _atlasManager.AtlasView,
                _linearSamp,
                _pointSamp
            )
        );
    }

    #endregion

    /// <summary>
    /// ⚡ Pixel-perfect resize: no-op when unchanged, guarded against zero/invalid sizes.
    /// Prevents redundant buffer recreation (flicker) during repeated Invalidate() calls.
    /// </summary>
    public void Resize(uint width, uint height)
    {
        if (_swapchain == null || width == 0 || height == 0)
            return;

        var fb = _swapchain.Framebuffer;
        if (fb.Width == width && fb.Height == height)
            return;

        _swapchain.Resize(width, height);
    }

    private static string LoadEmbeddedShader(string resourceName)
    {
        var assembly = Assembly.GetExecutingAssembly();
        string? match = assembly.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith("." + resourceName, StringComparison.OrdinalIgnoreCase)
                || n.Equals(resourceName, StringComparison.OrdinalIgnoreCase));

        if (match == null)
            throw new InvalidOperationException($"Embedded shader '{resourceName}' not found.");

        using var stream = assembly.GetManifestResourceStream(match)!;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    public void Dispose()
    {
        _thumbSlotMap.Clear();
        _thumbAspectMap.Clear();
        _waveStore?.Dispose();
        _waveStore = null;

        _cl?.Dispose();
        _pipeline?.Dispose();
        _resourceSet?.Dispose();
        _resourceLayout?.Dispose();
        _instanceBuffer?.Dispose();
        _vertexBuffer?.Dispose();
        _uniformBuffer?.Dispose();
        _catView?.Dispose();
        _peaksView?.Dispose();
        _catTexArray?.Dispose();
        _peaksTex?.Dispose();
        _linearSamp?.Dispose();
        _pointSamp?.Dispose();
        _atlasManager.Dispose();
        _swapchain?.Dispose();
        _gd?.Dispose();

        _cl = null;
        _pipeline = null;
        _resourceSet = null;
        _resourceLayout = null;
        _instanceBuffer = null;
        _vertexBuffer = null;
        _uniformBuffer = null;
        _swapchain = null;
        _gd = null;
    }
}