namespace SparkyEdit.TimelinePanel.Features;

using SkiaSharp;
using System;
using System.Collections.Generic;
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

public sealed class VeldridTimelineRenderer : IDisposable
{
    // EXPERIMENT ONLY (devout/scrub/Notes.md): SPARKYEDIT_DIAG_TIMELINE = norender | nodraw | nopresent, to find which part of one timeline frame costs GPU. Remove when done.
    private static readonly string s_diag = Environment.GetEnvironmentVariable("SPARKYEDIT_DIAG_TIMELINE") ?? "";

    private const uint ThumbWidth = 1024;
    private const uint ThumbHeight = 576;
    // Thumbnail sheets live in a Texture2DArray, one layer per sheet. It starts small and doubles (up to the maximum) only while more distinct sheets are
    // on screen than there are layers; when it is full, the least recently used sheet that is not on screen is replaced (see AcquireThumbSlot).
    // The layer index travels to the shader as a float (Media.y), so there is no bit-field ceiling.
    private const uint ThumbLayersInitial = 32;
    private const uint ThumbLayersMax = 256;          // 256 x 2.4 MB = ~600 MB worst case, reached only with hundreds of distinct sheets on screen
    private const double ThumbUploadBudgetMs = 20.0;  // decode + upload time per frame; the rest waits for the next frame, so a zoomed-out timeline never stalls
    // Waveform texture: one row per visible audio clip, one texel per screen-pixel column (left,right peak).
    private const int WaveformAtlasWidth = 8192;
    private const int WaveformAtlasRows = 256;

    private GraphicsDevice? _gd;
    private SparkyEdit.Features.VeldridSurfaceTarget? _surface;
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
    private float _atlasDpi;

    // Slot caches mapping file paths to GPU array layer / row slots
    private readonly Dictionary<string, int> _thumbSlotMap = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, float> _thumbAspectMap = new(StringComparer.OrdinalIgnoreCase);
    // Layers of the thumbnail array are handed out one by one (_nextThumbSlot); a released one (ReleaseThumbs) is used again before a new one is taken.
    // _slotPath / _slotUsed say which sheet a layer holds and in which render it was last asked for (the LRU stamp).
    private uint _thumbLayers = ThumbLayersInitial;
    private int _nextThumbSlot;
    private readonly Stack<int> _freeThumbSlots = new();
    private string?[] _slotPath = new string?[ThumbLayersInitial];
    private long[] _slotUsed = new long[ThumbLayersInitial];
    private long _frame;
    private long _thumbBudgetStart;
    private int _thumbUploads;
    private bool _thumbDeferred;
    private readonly record struct WaveformRowKey(string Path, double SrcStartSec, double SrcSecPerPixel, int FirstColumn, int ColumnCount, object Pyramid, int GainHash);

    private WaveformStore? _waveStore;
    private readonly Vector2[] _waveScratch = new Vector2[WaveformAtlasWidth];
    private readonly uint[] _waveUpload = new uint[WaveformAtlasWidth];
    private readonly WaveformRowKey?[] _waveRowCache = new WaveformRowKey?[WaveformAtlasRows];
    private int _waveRowCursor;

    /// <summary>Raised when a waveform finished loading (worker thread) or when thumbnails are still waiting for their per-frame upload budget (render thread): the view should redraw.</summary>
    public event Action? WaveformDataLoaded;

    private readonly TextAtlasManager _atlasManager = new();
    private GpuItemInstance[] _sceneBuffer = new GpuItemInstance[65536];
    private TimelineUniforms _uniforms;

    public TextAtlasManager AtlasManager => _atlasManager;

    public void Initialize(IntPtr hwnd, uint width, uint height, float dpi)
    {
        Dispose();

        _surface = SparkyEdit.Features.VeldridSurfaceTarget.Create(hwnd, width, height);
        _gd = _surface.Device;

        var factory = _gd.ResourceFactory;

        _atlasManager.Initialize(_gd, factory, dpi);
        _atlasDpi = dpi;

        // Texture2DArray for video filmstrips and posters (grows on demand, see AcquireThumbSlot)
        _thumbLayers = ThumbLayersInitial;
        _nextThumbSlot = 0;
        _freeThumbSlots.Clear();
        _slotPath = new string?[_thumbLayers];
        _slotUsed = new long[_thumbLayers];
        _catTexArray = factory.CreateTexture(new TextureDescription(
            ThumbWidth, ThumbHeight, 1, 1, _thumbLayers,
            PixelFormat.B8_G8_R8_A8_UNorm, TextureUsage.Sampled, TextureType.Texture2D));
        _catView = factory.CreateTextureView(new TextureViewDescription(_catTexArray));

        // Waveform texture: 8192 columns x 256 rows of (left,right) peak U16 pairs (R16_G16_UNorm avoids Veldrid Vulkan R32G32F half-width upload bug)
        _waveStore = new WaveformStore(ResolvePath);
        _waveStore.Loaded += () => WaveformDataLoaded?.Invoke();
        _peaksTex = factory.CreateTexture(new TextureDescription(
            (uint)WaveformAtlasWidth, (uint)WaveformAtlasRows, 1, 1, 1,
            PixelFormat.R16_G16_UNorm, TextureUsage.Sampled, TextureType.Texture2D));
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
                Outputs = _surface.OutputDescription,
            }
        );

        _cl = factory.CreateCommandList();
    }

    public void Render(TimelineViewState state, TimelineLayout layout, float dpi)
    {
        if (_gd == null || _surface == null || _cl == null || _pipeline == null || _uniformBuffer == null)
            return;
        if (s_diag == "norender")
            return;

        long perfStart = System.Diagnostics.Stopwatch.GetTimestamp();

        if (MathF.Abs(dpi - _atlasDpi) > 0.01f)
        {
            _atlasManager.Initialize(_gd, _gd.ResourceFactory, dpi);
            _atlasDpi = dpi;
            RecreateResourceSet();
        }

        _atlasManager.UpdateDynamicTitles(_gd, state, dpi);

        int requiredCapacity = state.Clips.Count + state.Tracks.Count + state.Transitions.Count + (state.Clips.Count * 2) + state.GapViewState.Count + state.CutViewState.Count + 1 + 512;
        if (_sceneBuffer.Length < requiredCapacity)
        {
            Array.Resize(ref _sceneBuffer, Math.Max(requiredCapacity * 2, 65536));
        }

        _waveRowCursor = 0;
        _frame++;
        _thumbBudgetStart = System.Diagnostics.Stopwatch.GetTimestamp();
        _thumbUploads = 0;
        _thumbDeferred = false;
        int count;
        using (SparkyEdit.Dev.Perf.PerfRecorder.Span("Timeline.BuildScene"))
        {
            count = TimelineSceneBuilder.BuildScene(
                state,
                layout,
                _sceneBuffer,
                resolveThumbSlot: GetOrUploadThumbSlot,
                resolveWaveform: ResolveWaveformRow,
                resolveThumbAspect: GetThumbAspect,
                dpi: dpi,
                waveformBudget: WaveformAtlasRows
            );
        }

        // Some sheets did not fit into this frame's upload budget: draw what is ready now and come back for the rest right away
        if (_thumbDeferred)
            WaveformDataLoaded?.Invoke();

        if (s_diag == "nodraw")
            count = 0;

        // ⚡ Resolution is always read from the live framebuffer,
        //    so shaders automatically target the true native pixel size.
        //    Linux: only the visible top-left part of an oversized window (LinuxRenderChild), see the viewport below.
        uint visW = _surface.VisibleWidth, visH = _surface.VisibleHeight;
        _uniforms.Resolution = new Vector2(visW, visH);
        _uniforms.ScrollOffset = state.ScrollOffset;
        _uniforms.Zoom = state.Zoom;
        _uniforms.TotalPeaks = 0;
        _uniforms.PeaksTexWidth = WaveformAtlasWidth;
        _uniforms.PeaksTexHeight = WaveformAtlasRows;
        _uniforms.DpiScale = dpi;

        if (s_diag == "countdup")
            CountDuplicateFrames(count);

        _gd.UpdateBuffer(_uniformBuffer, 0, ref _uniforms);

        _cl.Begin();
        _cl.SetFramebuffer(_surface.Framebuffer);
        Vector4 clear = TimelinePalette.Clear; // follows the light / dark theme
        _cl.ClearColorTarget(0, new RgbaFloat(clear.X, clear.Y, clear.Z, clear.W));
        _cl.SetViewport(0, new Viewport(0, 0, visW, visH, 0, 1));
        _cl.SetScissorRect(0, 0, 0, visW, visH);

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
        if (s_diag != "nopresent")
            _surface.Present(_cl);
        SparkyEdit.Dev.Perf.PerfRecorder.Frame("Timeline.Veldrid", System.Diagnostics.Stopwatch.GetElapsedTime(perfStart).TotalMilliseconds);
    }

    // EXPERIMENT ONLY (SPARKYEDIT_DIAG_TIMELINE=countdup): how many renders produce exactly the same inputs as the render before (same scene, uniforms, size)?
    // Counts only, changes nothing. Prints one line to stderr every 2 s. Remove when done.
    private ulong _dupLastHash;
    private long _dupTotal, _dupSame, _dupWindowStart;

    private void CountDuplicateFrames(int count)
    {
        ulong h = 14695981039346656037UL;
        ReadOnlySpan<byte> scene = MemoryMarshal.AsBytes(_sceneBuffer.AsSpan(0, count));
        for (int i = 0; i < scene.Length; i++)
            h = (h ^ scene[i]) * 1099511628211UL;
        ReadOnlySpan<byte> uni = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref _uniforms, 1));
        for (int i = 0; i < uni.Length; i++)
            h = (h ^ uni[i]) * 1099511628211UL;
        h = (h ^ (ulong)count) * 1099511628211UL;
        if (_surface != null)
            h = (h ^ _surface.VisibleWidth ^ ((ulong)_surface.VisibleHeight << 20)) * 1099511628211UL;

        _dupTotal++;
        if (h == _dupLastHash)
            _dupSame++;
        _dupLastHash = h;

        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (_dupWindowStart == 0)
            _dupWindowStart = now;
        if (System.Diagnostics.Stopwatch.GetElapsedTime(_dupWindowStart, now).TotalSeconds >= 2.0)
        {
            Console.Error.WriteLine($"[timeline-dup] renders {_dupTotal}, identical to the previous one {_dupSame} ({(_dupTotal > 0 ? 100.0 * _dupSame / _dupTotal : 0):F0} %), instances {count}");
            _dupTotal = 0;
            _dupSame = 0;
            _dupWindowStart = now;
        }
    }

    #region Dynamic Cached Media Management

    private int GetOrUploadThumbSlot(string? path)
    {
        if (string.IsNullOrEmpty(path) || _gd == null || _catTexArray == null)
            return -1;

        if (_thumbSlotMap.TryGetValue(path, out int existingSlot))
        {
            if (existingSlot >= 0)
                _slotUsed[existingSlot] = _frame; // asked for in this render: it must not be evicted while this frame is built
            return existingSlot;
        }

        string resolved = ResolvePath(path);
        if (!File.Exists(resolved))
        {
            _thumbSlotMap[path] = -1;
            return -1;
        }

        // Decoding a sheet costs a few ms. Past the frame's budget the clip is drawn without a picture for now (never with another clip's picture)
        // and looked up again on the next render, which WaveformDataLoaded requests. At least one sheet per frame is always uploaded.
        if (_thumbUploads > 0 && System.Diagnostics.Stopwatch.GetElapsedTime(_thumbBudgetStart).TotalMilliseconds > ThumbUploadBudgetMs)
        {
            _thumbDeferred = true;
            return -1;
        }

        int slot = AcquireThumbSlot();
        if (slot < 0)
            return -1; // every layer is in use by this very frame and the array is at its maximum: no picture, but never a wrong one

        float aspect;
        try
        {
            aspect = UploadImageToLayer(resolved, (uint)slot);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            _freeThumbSlots.Push(slot);
            _thumbSlotMap[path] = -1; // looked up again after the media cache was rebuilt (ForgetMissingMedia)
            return -1;
        }

        _thumbUploads++;
        _slotPath[slot] = path;
        _slotUsed[slot] = _frame;
        _thumbAspectMap[path] = aspect;
        _thumbSlotMap[path] = slot;
        return slot;
    }

    /// <summary>
    /// Finds a layer for a new sheet: a released one, a never used one, or (when all are taken) the least recently used sheet that no clip has asked for
    /// in this frame. If even that one was on screen in the previous frame, more distinct sheets are visible than there are layers, so the array grows
    /// instead of swapping sheets in and out every frame. Returns -1 only when the array is at its maximum and all layers are in use by this frame.
    /// </summary>
    private int AcquireThumbSlot()
    {
        if (_freeThumbSlots.TryPop(out int free))
            return free;
        if (_nextThumbSlot < _thumbLayers)
            return _nextThumbSlot++;

        int victim = -1;
        long oldest = long.MaxValue;
        for (int i = 0; i < _nextThumbSlot; i++)
        {
            long used = _slotUsed[i];
            if (used < _frame && used < oldest)
            {
                oldest = used;
                victim = i;
            }
        }

        if ((victim < 0 || oldest >= _frame - 1) && _thumbLayers < ThumbLayersMax && GrowThumbArray())
            return _nextThumbSlot++;

        if (victim < 0)
            return -1;

        string? evicted = _slotPath[victim];
        if (evicted != null)
        {
            _thumbSlotMap.Remove(evicted); // it is uploaded again the next time a clip asks for it
            _thumbAspectMap.Remove(evicted);
        }
        _slotPath[victim] = null;
        return victim;
    }

    /// <summary>Doubles the layer count (up to the maximum): a new array, the used layers copied over, the resource set rebuilt. Runs before the frame is drawn.</summary>
    private bool GrowThumbArray()
    {
        if (_gd == null || _catTexArray == null || _thumbLayers >= ThumbLayersMax)
            return false;

        uint newLayers = Math.Min(_thumbLayers * 2, ThumbLayersMax);
        Texture? grown = null;
        try
        {
            var factory = _gd.ResourceFactory;
            grown = factory.CreateTexture(new TextureDescription(
                ThumbWidth, ThumbHeight, 1, 1, newLayers,
                PixelFormat.B8_G8_R8_A8_UNorm, TextureUsage.Sampled, TextureType.Texture2D));

            if (_nextThumbSlot > 0)
            {
                using var copy = factory.CreateCommandList();
                copy.Begin();
                copy.CopyTexture(_catTexArray, 0, 0, 0, 0, 0, grown, 0, 0, 0, 0, 0, ThumbWidth, ThumbHeight, 1, (uint)_nextThumbSlot);
                copy.End();
                _gd.SubmitCommands(copy);
                _gd.WaitForIdle(); // the old array is disposed right below
            }

            var grownView = factory.CreateTextureView(new TextureViewDescription(grown));

            Texture oldTex = _catTexArray;
            TextureView? oldView = _catView;
            _catTexArray = grown;
            _catView = grownView;
            grown = null;

            Array.Resize(ref _slotPath, (int)newLayers);
            Array.Resize(ref _slotUsed, (int)newLayers);
            _thumbLayers = newLayers;
            RecreateResourceSet(); // the new resource set points at the new array; only then is the old one released
            oldView?.Dispose();
            oldTex.Dispose();
            return true;
        }
        catch (Exception ex) when (ex is VeldridException or OutOfMemoryException)
        {
            grown?.Dispose(); // keep working with the layers there are
            return false;
        }
    }

    /// <summary>
    /// Forgets every thumbnail / filmstrip / waveform that was looked up while its file was missing, so it is looked up again
    /// (after the media cache was rebuilt). Textures that were uploaded stay.
    /// </summary>
    public void ForgetMissingMedia()
    {
        foreach (var key in _thumbSlotMap.Where(kv => kv.Value == -1).Select(kv => kv.Key).ToList())
            _thumbSlotMap.Remove(key);
        Array.Clear(_waveRowCache);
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
            {
                _slotPath[slot] = null;
                _slotUsed[slot] = 0;
                _freeThumbSlots.Push(slot);
            }
        }
    }

    /// <summary>Source aspect ratio (w/h) of an uploaded thumbnail/filmstrip tile; 0 if unknown.</summary>
    private float GetThumbAspect(string? path) =>
        path != null && _thumbAspectMap.TryGetValue(path, out float a) ? a : 0f;

    /// <summary>
    /// Produces one (left,right) peak pair per visible screen-pixel column for an audio clip and uploads it to a row of the
    /// waveform texture. Returns the row, or -1 if the peaks are not loaded yet (they load on a background thread).
    /// </summary>
    private int ResolveWaveformRow(string path, double srcStartSec, double srcSecPerPixel, int firstColumn, int columnCount, out int channels, Func<int, float>? columnLinearGain = null, int gainHash = 0)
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
        int row = _waveRowCursor++;
        var key = new WaveformRowKey(path, srcStartSec, srcSecPerPixel, firstColumn, count, pyramid, gainHash);
        if (_waveRowCache[row] == key)
            return row;

        pyramid.FillColumns(_waveScratch.AsSpan(0, count), srcStartSec, srcSecPerPixel, firstColumn);
        for (int i = 0; i < count; i++)
        {
            float xl = _waveScratch[i].X;
            float xr = _waveScratch[i].Y;
            if (columnLinearGain != null)
            {
                float g = columnLinearGain(firstColumn + i);
                xl *= g;
                xr *= g;
            }
            uint l = (uint)Math.Clamp((int)MathF.Round(xl * 65535f), 0, 65535);
            uint r = (uint)Math.Clamp((int)MathF.Round(xr * 65535f), 0, 65535);
            _waveUpload[i] = l | (r << 16);
        }

        using (SparkyEdit.Dev.Perf.PerfRecorder.Span("Timeline.WaveUpload"))
            _gd.UpdateTexture(_peaksTex, _waveUpload, 0, (uint)row, 0, (uint)count, 1, 1, 0, 0);
        _waveRowCache[row] = key;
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
            Path.Combine(cacheRoot, "Image", fileName)
        ];

        foreach (var loc in searchLocations)
        {
            if (File.Exists(loc)) return loc;
        }

        return path;
    }

    private float UploadImageToLayer(string path, uint arrayLayer)
    {
        using var srcBmp = SKBitmap.Decode(path) ?? throw new InvalidDataException($"Could not decode thumbnail '{path}'.");
        float aspect = srcBmp.Height > 0 ? (float)srcBmp.Width / srcBmp.Height : 0f;

        int w = (int)ThumbWidth;
        int h = (int)ThumbHeight;

        using var bmp = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bmp))
        using (var srcImg = SKImage.FromBitmap(srcBmp))
        using (var paint = new SKPaint { BlendMode = SKBlendMode.Src })
        {
            canvas.Clear(SKColors.Black);
            canvas.DrawImage(srcImg, new SKRect(0, 0, srcBmp.Width, srcBmp.Height), new SKRect(0, 0, w, h), new SKSamplingOptions(SKCubicResampler.CatmullRom), paint);
        }

        unsafe
        {
            byte* ptr = (byte*)bmp.GetPixels();
            int totalBytes = bmp.RowBytes * h;
            for (int i = 0; i < totalBytes; i += 4)
            {
                ptr[i + 3] = 255;
            }

            _gd!.UpdateTexture(
                _catTexArray!,
                (IntPtr)ptr,
                (uint)totalBytes,
                0, 0, 0,
                (uint)w, (uint)h, 1,
                0, arrayLayer
            );
        }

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
    public void Resize(uint width, uint height) => _surface?.Resize(width, height);

    /// <summary>The visible (top-left) part of the swap chain, 0 x 0 = all of it (Linux oversized window, see LinuxRenderChild). Cheap.</summary>
    public void SetVisibleSize(uint width, uint height) => _surface?.SetVisibleSize(width, height);

    public void SetCaptureBackBuffer(bool enabled) => _surface?.SetCaptureBackBuffer(enabled);

    public bool TryCopyBackBuffer(ref byte[]? bgra, out int width, out int height)
    {
        if (_surface != null)
            return _surface.TryCopyBackBuffer(ref bgra, out width, out height);
        width = height = 0;
        return false;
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
        _freeThumbSlots.Clear();
        _nextThumbSlot = 0;
        _thumbLayers = ThumbLayersInitial;
        _slotPath = new string?[ThumbLayersInitial];
        _slotUsed = new long[ThumbLayersInitial];
        Array.Clear(_waveRowCache);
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
        _surface?.Dispose();

        _cl = null;
        _pipeline = null;
        _resourceSet = null;
        _resourceLayout = null;
        _instanceBuffer = null;
        _vertexBuffer = null;
        _uniformBuffer = null;
        _surface = null;
        _gd = null;
    }
}