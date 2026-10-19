namespace SparkyEdit.EffectControlsPanel;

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

/// <summary>Shader-side layout of a rect / line / marker, all in physical pixels. The three scene primitives are packed into this.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct GpuPrim
{
    public Vector4 Geometry;
    public Vector4 Fill;
    public Vector4 Stroke;
    public Vector4 Style;
    public Vector4 Extra; // x: kind
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal struct KeyframeUniforms
{
    public Vector2 Resolution;
    public Vector2 Pad;
}

/// <summary>
/// Draws a <see cref="KeyframeScene"/>. It has no idea what a keyframe is: it converts the scene's primitives to device pixels,
/// uploads them and draws them layer by layer (rects, triangles, lines, markers, text). Nothing is measured, hit-tested or decided here.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class VeldridKeyframeRenderer : IKeyframeRenderer
{
    private const int KindRect = 0;
    private const int KindLineButt = 1;
    private const int KindLineRound = 2;
    private const int KindDiamond = 3;
    private const int KindSquare = 4;
    private const int KindCircle = 5;

    private GraphicsDevice? _gd;
    private Swapchain? _swapchain;
    private CommandList? _cl;
    private ResourceLayout? _layout;
    private ResourceSet? _resources;
    private DeviceBuffer? _uniformBuffer;
    private DeviceBuffer? _quadBuffer;
    private DeviceBuffer? _primBuffer;
    private DeviceBuffer? _meshBuffer;
    private DeviceBuffer? _glyphBuffer;
    private Sampler? _pointSampler;
    private Pipeline? _primPipeline;
    private Pipeline? _meshPipeline;
    private Pipeline? _textPipeline;
    private readonly KeyframeTextAtlas _atlas = new();
    private float _atlasDpi;

    // Scratch arrays, reused every frame
    private GpuPrim[] _prims = new GpuPrim[1024];
    private MeshVertex[] _meshVerts = new MeshVertex[2048];
    private readonly List<GpuGlyph> _glyphs = new(512);
    private KeyframeUniforms _uniforms;

    // One draw range per (layer, kind), filled while packing
    private readonly record struct Range(int Start, int Count);

    private readonly record struct LayerRanges(Range Rects, Range Mesh, Range Lines, Range Markers, Range Glyphs);

    private readonly LayerRanges[] _ranges = new LayerRanges[4];
    private readonly SceneLayer[] _layers = new SceneLayer[4];

    public void Initialize(IntPtr hwnd, uint width, uint height, float dpi)
    {
        Dispose();

        var options = new GraphicsDeviceOptions
        {
            SyncToVerticalBlank = false,
            PreferStandardClipSpaceYDirection = true,
        };
        var swapchainDesc = new SwapchainDescription(SwapchainSource.CreateWin32(hwnd, IntPtr.Zero), Math.Max(1, width), Math.Max(1, height), null, false);

        _gd = GraphicsDevice.CreateD3D11(options, swapchainDesc);
        _swapchain = _gd.MainSwapchain;
        ResourceFactory factory = _gd.ResourceFactory;

        _atlas.Initialize(_gd);
        _atlasDpi = dpi;
        _pointSampler = factory.CreateSampler(SamplerDescription.Point);

        QuadVertex[] quad = [new(0, 0), new(1, 0), new(1, 1), new(0, 0), new(1, 1), new(0, 1)];
        _quadBuffer = factory.CreateBuffer(new BufferDescription((uint)(quad.Length * Marshal.SizeOf<QuadVertex>()), BufferUsage.VertexBuffer));
        _gd.UpdateBuffer(_quadBuffer, 0, quad);

        _uniformBuffer = factory.CreateBuffer(new BufferDescription((uint)Marshal.SizeOf<KeyframeUniforms>(), BufferUsage.UniformBuffer | BufferUsage.Dynamic));

        _layout = factory.CreateResourceLayout(new ResourceLayoutDescription(
            new ResourceLayoutElementDescription("Uniforms", ResourceKind.UniformBuffer, ShaderStages.Vertex | ShaderStages.Fragment),
            new ResourceLayoutElementDescription("AtlasTex", ResourceKind.TextureReadOnly, ShaderStages.Fragment),
            new ResourceLayoutElementDescription("AtlasSamp", ResourceKind.Sampler, ShaderStages.Fragment)));
        _resources = factory.CreateResourceSet(new ResourceSetDescription(_layout, _uniformBuffer, _atlas.View!, _pointSampler));

        var quadLayout = new VertexLayoutDescription(new VertexElementDescription("Local", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float2));

        _primPipeline = CreatePipeline(
            factory,
            "KeyframePrim",
            [
                quadLayout,
                new VertexLayoutDescription(
                    (uint)Marshal.SizeOf<GpuPrim>(),
                    1,
                    new VertexElementDescription("Geometry", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float4),
                    new VertexElementDescription("Fill", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float4),
                    new VertexElementDescription("Stroke", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float4),
                    new VertexElementDescription("Style", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float4),
                    new VertexElementDescription("Extra", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float4)),
            ]);

        _meshPipeline = CreatePipeline(
            factory,
            "KeyframeMesh",
            [
                new VertexLayoutDescription(
                    new VertexElementDescription("Pos", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float2),
                    new VertexElementDescription("Color", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float4)),
            ]);

        _textPipeline = CreatePipeline(
            factory,
            "KeyframeText",
            [
                quadLayout,
                new VertexLayoutDescription(
                    (uint)Marshal.SizeOf<GpuGlyph>(),
                    1,
                    new VertexElementDescription("Rect", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float4),
                    new VertexElementDescription("Uv", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float4),
                    new VertexElementDescription("Color", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float4)),
            ]);

        _cl = factory.CreateCommandList();
    }

    private Pipeline CreatePipeline(ResourceFactory factory, string shaderName, VertexLayoutDescription[] vertexLayouts)
    {
        Shader[] shaders = factory.CreateFromSpirv(
            new ShaderDescription(ShaderStages.Vertex, Encoding.UTF8.GetBytes(LoadEmbeddedShader(shaderName + ".vert")), "main"),
            new ShaderDescription(ShaderStages.Fragment, Encoding.UTF8.GetBytes(LoadEmbeddedShader(shaderName + ".frag")), "main"));

        return factory.CreateGraphicsPipeline(new GraphicsPipelineDescription
        {
            BlendState = BlendStateDescription.SingleAlphaBlend,
            DepthStencilState = DepthStencilStateDescription.Disabled,
            RasterizerState = RasterizerStateDescription.CullNone,
            PrimitiveTopology = PrimitiveTopology.TriangleList,
            ResourceLayouts = [_layout!],
            ShaderSet = new ShaderSetDescription(vertexLayouts, shaders),
            Outputs = _swapchain!.Framebuffer.OutputDescription,
        });
    }

    public void Resize(uint width, uint height)
    {
        if (_swapchain == null || width == 0 || height == 0)
            return;
        Framebuffer fb = _swapchain.Framebuffer;
        if (fb.Width == width && fb.Height == height)
            return;
        _swapchain.Resize(width, height);
    }

    public void Render(KeyframeScene scene, float dpi)
    {
        if (_gd == null || _swapchain == null || _cl == null || _primPipeline == null || _meshPipeline == null || _textPipeline == null || _resources == null || _uniformBuffer == null)
            return;

        if (Math.Abs(dpi - _atlasDpi) > 0.001f)
        {
            _atlas.Reset();
            _atlasDpi = dpi;
        }
        _atlas.BeginFrame();

        // 1. pack the scene into device-pixel GPU data (one array per kind of data, all four layers back to back)
        int primCount = 0;
        int meshCount = 0;
        _glyphs.Clear();
        _layers[0] = scene.Back;
        _layers[1] = scene.Content;
        _layers[2] = scene.Ruler;
        _layers[3] = scene.Overlay;
        for (int i = 0; i < _layers.Length; i++)
            _ranges[i] = Pack(_layers[i], dpi, ref primCount, ref meshCount);

        // 2. uploads
        _uniforms.Resolution = new Vector2(_swapchain.Framebuffer.Width, _swapchain.Framebuffer.Height);
        _gd.UpdateBuffer(_uniformBuffer, 0, ref _uniforms);
        EnsureBuffer(ref _primBuffer, (uint)(primCount * Marshal.SizeOf<GpuPrim>()));
        EnsureBuffer(ref _meshBuffer, (uint)(meshCount * Marshal.SizeOf<MeshVertex>()));
        EnsureBuffer(ref _glyphBuffer, (uint)(_glyphs.Count * Marshal.SizeOf<GpuGlyph>()));
        if (primCount > 0)
            _gd.UpdateBuffer(_primBuffer!, 0, _prims.AsSpan(0, primCount));
        if (meshCount > 0)
            _gd.UpdateBuffer(_meshBuffer!, 0, _meshVerts.AsSpan(0, meshCount));
        if (_glyphs.Count > 0)
            _gd.UpdateBuffer(_glyphBuffer!, 0, CollectionsMarshal.AsSpan(_glyphs));

        // 3. draw (always submit + present, so a resize never shows a stale frame)
        _cl.Begin();
        _cl.SetFramebuffer(_swapchain.Framebuffer);
        Vector4 bg = scene.Background;
        _cl.ClearColorTarget(0, new RgbaFloat(bg.X, bg.Y, bg.Z, bg.W));

        foreach (LayerRanges r in _ranges)
        {
            DrawPrims(r.Rects);
            DrawMesh(r.Mesh);
            DrawPrims(r.Lines);
            DrawPrims(r.Markers);
            DrawGlyphs(r.Glyphs);
        }

        _cl.End();
        _gd.SubmitCommands(_cl);
        _gd.SwapBuffers(_swapchain);
    }

    private void DrawPrims(Range range)
    {
        if (range.Count == 0 || _primBuffer == null)
            return;
        _cl!.SetPipeline(_primPipeline);
        _cl.SetGraphicsResourceSet(0, _resources);
        _cl.SetVertexBuffer(0, _quadBuffer);
        _cl.SetVertexBuffer(1, _primBuffer);
        _cl.Draw(6, (uint)range.Count, 0, (uint)range.Start);
    }

    private void DrawMesh(Range range)
    {
        if (range.Count == 0 || _meshBuffer == null)
            return;
        _cl!.SetPipeline(_meshPipeline);
        _cl.SetGraphicsResourceSet(0, _resources);
        _cl.SetVertexBuffer(0, _meshBuffer);
        _cl.Draw((uint)range.Count, 1, (uint)range.Start, 0);
    }

    private void DrawGlyphs(Range range)
    {
        if (range.Count == 0 || _glyphBuffer == null)
            return;
        _cl!.SetPipeline(_textPipeline);
        _cl.SetGraphicsResourceSet(0, _resources);
        _cl.SetVertexBuffer(0, _quadBuffer);
        _cl.SetVertexBuffer(1, _glyphBuffer);
        _cl.Draw(6, (uint)range.Count, 0, (uint)range.Start);
    }

    // ---- scene -> device pixels ----

    private LayerRanges Pack(SceneLayer layer, float dpi, ref int primCount, ref int meshCount)
    {
        int need = primCount + layer.Rects.Count + layer.Lines.Count + layer.Markers.Count;
        if (_prims.Length < need)
            Array.Resize(ref _prims, Math.Max(need, _prims.Length * 2));
        int needMesh = meshCount + layer.MeshVertices.Count;
        if (_meshVerts.Length < needMesh)
            Array.Resize(ref _meshVerts, Math.Max(needMesh, _meshVerts.Length * 2));

        int rectStart = primCount;
        foreach (RectPrim r in layer.Rects.Span)
            _prims[primCount++] = PackRect(r, dpi);
        var rects = new Range(rectStart, primCount - rectStart);

        int meshStart = meshCount;
        foreach (MeshVertex v in layer.MeshVertices.Span)
            _meshVerts[meshCount++] = new MeshVertex(v.Position.X * dpi, v.Position.Y * dpi, v.Color);
        var mesh = new Range(meshStart, meshCount - meshStart);

        int lineStart = primCount;
        foreach (LinePrim l in layer.Lines.Span)
            _prims[primCount++] = PackLine(l, dpi);
        var lines = new Range(lineStart, primCount - lineStart);

        int markerStart = primCount;
        foreach (MarkerPrim m in layer.Markers.Span)
            _prims[primCount++] = PackMarker(m, dpi);
        var markers = new Range(markerStart, primCount - markerStart);

        int glyphStart = _glyphs.Count;
        foreach (TextPrim t in layer.Texts.Span)
            _atlas.Layout(t.Text, t.X * dpi, t.Y * dpi, t.Size * dpi, t.Color, t.Align, _glyphs);
        var glyphs = new Range(glyphStart, _glyphs.Count - glyphStart);

        return new LayerRanges(rects, mesh, lines, markers, glyphs);
    }

    private static GpuPrim PackRect(in RectPrim r, float dpi)
    {
        float x0 = r.Bounds.X * dpi;
        float y0 = r.Bounds.Y * dpi;
        float x1 = (r.Bounds.X + r.Bounds.Z) * dpi;
        float y1 = (r.Bounds.Y + r.Bounds.W) * dpi;

        // A plain rectangle (no rounded corners) snaps to the device pixel grid: it never has soft edges
        if (r.Style.Y <= 0)
        {
            x0 = MathF.Round(x0);
            y0 = MathF.Round(y0);
            x1 = MathF.Round(x1);
            y1 = MathF.Round(y1);
        }
        float border = r.Style.X > 0 ? MathF.Max(1f, r.Style.X * dpi) : 0f;
        return new GpuPrim
        {
            Geometry = new Vector4(x0, y0, MathF.Max(0, x1 - x0), MathF.Max(0, y1 - y0)),
            Fill = r.Fill,
            Stroke = r.Border,
            Style = new Vector4(border, r.Style.Y * dpi, 0, 0),
            Extra = new Vector4(KindRect, 0, 0, 0),
        };
    }

    private static GpuPrim PackLine(in LinePrim l, float dpi)
    {
        float x0 = l.Points.X * dpi;
        float y0 = l.Points.Y * dpi;
        float x1 = l.Points.Z * dpi;
        float y1 = l.Points.W * dpi;
        float width = MathF.Max(1f, l.Style.X * dpi);
        bool round = l.Cap > 0.5f;

        // A horizontal or vertical butt line sits on whole pixels, so it stays crisp at any scale
        if (!round)
        {
            width = MathF.Max(1f, MathF.Round(width));
            if (MathF.Abs(x0 - x1) < 0.001f)
                x0 = x1 = MathF.Floor((x0 - (width * 0.5f)) + 0.5f) + (width * 0.5f);
            else if (MathF.Abs(y0 - y1) < 0.001f)
                y0 = y1 = MathF.Floor((y0 - (width * 0.5f)) + 0.5f) + (width * 0.5f);
        }

        return new GpuPrim
        {
            Geometry = new Vector4(x0, y0, x1, y1),
            Fill = l.Color,
            Stroke = default,
            Style = new Vector4(width, l.Style.Y * dpi, l.Style.Z * dpi, l.Style.W * dpi),
            Extra = new Vector4(round ? KindLineRound : KindLineButt, 0, 0, 0),
        };
    }

    private static GpuPrim PackMarker(in MarkerPrim m, float dpi)
    {
        int kind = (MarkerShape)(int)m.Shape.W switch
        {
            MarkerShape.Diamond => KindDiamond,
            MarkerShape.Square => KindSquare,
            _ => KindCircle,
        };
        float stroke = m.Style.X > 0 ? MathF.Max(1f, m.Style.X * dpi) : 0f;
        return new GpuPrim
        {
            Geometry = new Vector4(m.Shape.X * dpi, m.Shape.Y * dpi, m.Shape.Z * dpi, 0),
            Fill = m.Fill,
            Stroke = m.Stroke,
            Style = new Vector4(stroke, m.Style.Y * dpi, 0, 0),
            Extra = new Vector4(kind, 0, 0, 0),
        };
    }

    // ---- plumbing ----

    private void EnsureBuffer(ref DeviceBuffer? buffer, uint bytes)
    {
        if (bytes == 0)
            return;
        if (buffer != null && buffer.SizeInBytes >= bytes)
            return;
        buffer?.Dispose();
        buffer = _gd!.ResourceFactory.CreateBuffer(new BufferDescription(Math.Max(bytes * 2, 4096), BufferUsage.VertexBuffer | BufferUsage.Dynamic));
    }

    private static string LoadEmbeddedShader(string resourceName)
    {
        Assembly assembly = Assembly.GetExecutingAssembly();
        string? match = assembly.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith("." + resourceName, StringComparison.OrdinalIgnoreCase)
            || n.Equals(resourceName, StringComparison.OrdinalIgnoreCase));
        if (match == null)
            throw new InvalidOperationException($"Embedded shader '{resourceName}' not found.");

        using Stream stream = assembly.GetManifestResourceStream(match)!;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    public void Dispose()
    {
        _cl?.Dispose();
        _primPipeline?.Dispose();
        _meshPipeline?.Dispose();
        _textPipeline?.Dispose();
        _resources?.Dispose();
        _layout?.Dispose();
        _primBuffer?.Dispose();
        _meshBuffer?.Dispose();
        _glyphBuffer?.Dispose();
        _quadBuffer?.Dispose();
        _uniformBuffer?.Dispose();
        _pointSampler?.Dispose();
        _atlas.Dispose();
        _swapchain?.Dispose();
        _gd?.Dispose();

        _cl = null;
        _primPipeline = _meshPipeline = _textPipeline = null;
        _resources = null;
        _layout = null;
        _primBuffer = _meshBuffer = _glyphBuffer = _quadBuffer = _uniformBuffer = null;
        _pointSampler = null;
        _swapchain = null;
        _gd = null;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct QuadVertex(float x, float y)
    {
        public Vector2 Position = new(x, y);
    }
}
