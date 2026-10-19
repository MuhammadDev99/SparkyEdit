namespace SparkyEdit.PlaybackPipeline.GpuRendering;

using SparkyEdit.AssetPanel;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.PlaybackPipeline.VideoAndImageDecoding;

/// <summary>
/// <see cref="IPreviewRenderer"/> on Diligent Engine, Direct3D 11 only. All the drawing happens in SceneRenderer.dll (a thin C++ layer over
/// Diligent); this class hands it the window, the canvas size and, per layer, the decoder's RGB texture + the model matrix + the opacity
/// from the <see cref="RenderScene"/>.
///
/// Zero copy: the renderer attaches to the D3D11 device of <see cref="VideoDecoderService"/> (SR_CreateShared), so the textures the decoder
/// produces are sampled directly (SR_AddLayerTexture). No pixel ever visits the CPU. Because of that the decoder service has to start first:
/// <see cref="Initialize"/> asks it for its device, which starts it.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed unsafe class DiligentRenderer : IPreviewRenderer
{
    private const string Dll = "SceneRenderer";

    private IntPtr _handle = IntPtr.Zero;
    private static bool s_alphaEntryPoint = true;
    private static bool s_warpEntryPoint = true;
    private static bool s_layerExEntryPoint = true;
    private static bool s_modelFilterEntryPoint = true;
    private static bool s_shadowEntryPoint = true;
    private static bool s_fidelityEntryPoint = true;
    private static bool s_shadowOptionsEntryPoint = true;
    private static bool s_cullEntryPoint = true;
    private static bool s_shadowSmoothingEntryPoint = true;
    private static bool s_shadowDistanceEntryPoint = true;
    private static bool s_shadowResolutionEntryPoint = true;
    private static volatile bool s_meshSupported;
    private static volatile bool s_modelSupported;

    /// <summary>
    /// true when SceneRenderer.dll could build its mesh pipeline: built-in 3D objects are then drawn as real, lit, depth-tested geometry
    /// (<see cref="RenderItem.Mesh"/>). false with an older DLL (rebuild it: python BuildDlls.py --only renderer) or when the pipeline failed to build
    /// (the reason is in the log); <see cref="LayerDecoder"/> then falls back to the CPU-rendered picture.
    /// </summary>
    public static bool MeshSupported => s_meshSupported;

    /// <summary>true when SceneRenderer.dll can also draw imported glTF models as real, textured geometry (<see cref="RenderItem.Model"/>). Needs <see cref="MeshSupported"/>.</summary>
    public static bool ModelSupported => s_meshSupported && s_modelSupported;

    // Same layout as the native SRLight: three float4
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeLight
    {
        public Vector4 VecType;
        public Vector4 ColorIntensity;
        public Vector4 RangePad;
    }

    /// <summary>Where the time of the last frame went, filled by the native renderer (see SRFrameStats in SceneRenderer.h). Milliseconds, CPU side.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct FrameStats
    {
        public double ShadowMs, CanvasMs, OverlayMs, PresentMs, WaitMs, TotalMs;
        public int Draws, ViewActive;

        // GPU side (timestamp queries, read back a few frames late). GpuState: 0 = not supported / switched off, 1 = no result yet, 2 = the numbers are valid.
        public double GpuShadowMs, GpuSceneMs, GpuBlitMs, GpuTotalMs;
        public int GpuState;

        // What the shadow system did in the last frame
        public int ShadowActive, ShadowMode, ShadowLight, ShadowViews, ShadowCasters, ShadowDrawCalls, ShadowMapSize, ShadowFaceSize, ShadowFilterMode;
        public float ShadowFilterW, ShadowDirty;
        public int ShadowLookup, Reserved;
    }

    // ---- shadow performance log (group "Shadows" in the SparkyLogger) ----
    private long _perfT0;
    private int _perfN, _perfFramesWithGpu, _perfRedraws;
    private double _perfGpuShadow, _perfGpuScene, _perfGpuBlit, _perfGpuTotal, _perfGpuTotalMax, _perfCpuShadow, _perfCpuTotal;
    private bool _perfLoggedHeader;

    /// <summary>
    /// Once per second: one line in the logger's "Shadows" group with the GPU time of the shadow pass, the scene pass (every pixel's shadow lookups are in it) and the
    /// blit / HUD, plus what the shadow system did. Called after every frame; a renderer from an older DLL (no GPU fields) logs nothing.
    /// </summary>
    private void LogShadowPerf()
    {
        if (!TryGetFrameStats(out FrameStats s) || s.GpuState == 0)
            return;

        if (!_perfLoggedHeader)
        {
            _perfLoggedHeader = true;
            SparkyLogger.Log("GPU timing on. Lines: avg GPU ms per frame (shadow pass / scene pass / blit+HUD / total, worst total), CPU ms (shadow submit / whole call), shadow state. " +
                             "Measuring switches: SPARKYEDIT_SHADOW_LOOKUP=0 (receivers skip the lookup, the pass still runs), SPARKYEDIT_SHADOW_FAST=0 (legacy filter), SPARKYEDIT_GPU_TIMING=0 (off).",
                             "perf", "Shadows");
        }

        if (_perfN == 0 && _perfT0 == 0)
            _perfT0 = System.Diagnostics.Stopwatch.GetTimestamp();

        _perfN++;
        _perfCpuShadow += s.ShadowMs;
        _perfCpuTotal += s.TotalMs;
        if (s.GpuState == 2)
        {
            _perfFramesWithGpu++;
            _perfGpuShadow += s.GpuShadowMs;
            _perfGpuScene += s.GpuSceneMs;
            _perfGpuBlit += s.GpuBlitMs;
            _perfGpuTotal += s.GpuTotalMs;
            if (s.GpuTotalMs > _perfGpuTotalMax)
                _perfGpuTotalMax = s.GpuTotalMs;
        }

        double elapsed = (System.Diagnostics.Stopwatch.GetTimestamp() - _perfT0) / (double)System.Diagnostics.Stopwatch.Frequency;
        if (elapsed < 1.0)
            return;

        int g = Math.Max(1, _perfFramesWithGpu);
        string mode = s.ShadowMode switch { 0 => "kept", 1 => "partial", _ => "full" };
        string light = s.ShadowLight switch { 1 => "sun", 2 => "point", _ => "none" };
        string view = s.ViewActive != 0 ? "scene view" : "camera view";
        string msg = _perfFramesWithGpu == 0
            ? $"[{view}] {_perfN / elapsed:0} calls/s, no GPU result yet"
            : $"[{view}] {_perfN / elapsed:0} calls/s | GPU ms: shadow {_perfGpuShadow / g:0.00}, scene {_perfGpuScene / g:0.00}, blit/HUD {_perfGpuBlit / g:0.00}, total {_perfGpuTotal / g:0.00} (worst {_perfGpuTotalMax:0.00}) | CPU ms: shadow submit {_perfCpuShadow / _perfN:0.00}, call {_perfCpuTotal / _perfN:0.00}";
        msg += s.ShadowActive != 0
            ? $" | shadow: {light}, {mode}, {s.ShadowViews} view(s), {s.ShadowCasters} casters, {s.ShadowDrawCalls} caster draws, map {s.ShadowMapSize}px (face {s.ShadowFaceSize}px), dirty {s.ShadowDirty * 100:0}%, filter {s.ShadowFilterW:0.0} texels ({(s.ShadowFilterMode == 1 ? "fast" : "legacy")}){(s.ShadowLookup == 0 ? ", LOOKUP OFF" : "")}"
            : " | shadow: none this frame";
        SparkyLogger.Log(msg, "perf", "Shadows");

        _perfT0 = System.Diagnostics.Stopwatch.GetTimestamp();
        _perfN = _perfFramesWithGpu = 0;
        _perfGpuShadow = _perfGpuScene = _perfGpuBlit = _perfGpuTotal = _perfGpuTotalMax = _perfCpuShadow = _perfCpuTotal = 0;
    }

    private static bool s_statsEntryPoint = true;

    /// <summary>The timings of the last SR_EndFrame / SR_Redraw. False when there are none (an older SceneRenderer.dll without SR_GetFrameStats).</summary>
    public bool TryGetFrameStats(out FrameStats stats)
    {
        stats = default;
        if (_handle == IntPtr.Zero || !s_statsEntryPoint)
            return false;
        try
        {
            FrameStats s;
            SR_GetFrameStats(_handle, &s);
            stats = s;
            return true;
        }
        catch (EntryPointNotFoundException)
        {
            s_statsEntryPoint = false;
            return false;
        }
    }

    public string Name => "Diligent D3D11";

    public bool IsInitialized => _handle != IntPtr.Zero;

    public void Initialize(IntPtr hwnd, uint width, uint height)
    {
        Dispose();

        // The decoder owns the device (created with VIDEO_SUPPORT and BGRA_SUPPORT); Diligent attaches to it
        VideoDecoderService decoders = VideoDecoderService.Instance;
        IntPtr device = decoders.D3D11Device;
        if (device == IntPtr.Zero)
            throw new InvalidOperationException($"{Name} could not start: the video decoder is not available ({decoders.LastError ?? "unknown error"})");

        IntPtr handle = SR_CreateShared(hwnd, Math.Max(1u, width), Math.Max(1u, height), device);
        if (handle == IntPtr.Zero)
        {
            string reason = LastError();
            throw new InvalidOperationException($"{Name} could not start: {(string.IsNullOrWhiteSpace(reason) ? "unknown error" : reason)}");
        }

        _handle = handle;
        _models.Clear();
        s_meshSupported = ProbeMeshes(handle);
        s_modelSupported = s_meshSupported && ProbeModels(handle);
    }

    private static bool ProbeModels(IntPtr handle)
    {
        try
        {
            if (SR_ModelSupported(handle) != 0)
                return true;
            SparkyLogger.Log("Imported 3D models are drawn as flat pictures: the model pipeline could not be built.", "Renderer");
        }
        catch (EntryPointNotFoundException)
        {
            SparkyLogger.Log("Imported 3D models are drawn as flat pictures: SceneRenderer.dll is older than this build. Close SparkyEdit and run: python BuildDlls.py --only renderer", "Renderer");
        }
        return false;
    }

    #region Imported models

    private sealed class NativeModel
    {
        public int[] Parts = [];
        public float[] Opacity = [];   // per part: 1 = solid, below 1 = a see-through part (water, glass), drawn after the solid ones with this opacity
        public long LastUse;
    }

    private readonly Dictionary<ModelData, NativeModel> _models = new();
    private long _modelFrame;
    private const int ModelKeepFrames = 90;

    /// <summary>Uploads the parts of the model once (centred, fitted to a sphere of diameter 1 like the built-in sphere) and returns their native ids.</summary>
    private int[]? EnsureModel(ModelData model)
    {
        if (_models.TryGetValue(model, out NativeModel? known))
        {
            known.LastUse = _modelFrame;
            return known.Parts;
        }

        float scale = model.Radius > 1e-9f ? 0.5f / model.Radius : 1f;
        Vector3 center = model.Center;
        List<int> ids = [];
        List<float> opacities = [];

        foreach (ModelPart part in model.Parts)
        {
            int vertexCount = part.Positions.Length;
            int indexCount = part.Indices.Length - part.Indices.Length % 3;
            if (vertexCount == 0 || indexCount < 3)
                continue;

            bool valid = true;
            uint[] indices = new uint[indexCount];
            for (int k = 0; k < indexCount; k++)
            {
                int v = part.Indices[k];
                if ((uint)v >= (uint)vertexCount)
                {
                    valid = false;
                    break;
                }
                indices[k] = (uint)v;
            }
            if (!valid)
                continue;

            Vector3[] normals = part.Normals is { } given && given.Length == vertexCount ? given : SmoothNormals(part.Positions, indices);
            Vector2[]? uvs = part.Uvs is { } uv && uv.Length == vertexCount ? uv : null;

            float[] data = new float[vertexCount * 8];
            for (int k = 0; k < vertexCount; k++)
            {
                Vector3 p = (part.Positions[k] - center) * scale;
                Vector3 n = normals[k];
                int o = k * 8;
                data[o] = p.X;
                data[o + 1] = p.Y;
                data[o + 2] = p.Z;
                data[o + 3] = n.X;
                data[o + 4] = n.Y;
                data[o + 5] = n.Z;
                data[o + 6] = uvs != null ? uvs[k].X : 0f;
                data[o + 7] = uvs != null ? uvs[k].Y : 0f;
            }

            ModelMaterial material = part.Material;
            ModelTexture? texture = material.Texture;
            if (texture != null && texture.Rgba.Length < texture.Width * texture.Height * 4)
                texture = null;

            Vector4 baseColor = material.BaseColor;
            int id;
            fixed (float* pv = data)
            fixed (uint* pi = indices)
            fixed (byte* pt = texture?.Rgba)
                id = SR_ModelPartCreate(_handle, pv, vertexCount, pi, indexCount, texture != null ? pt : null, texture?.Width ?? 0, texture?.Height ?? 0,
                    (float*)&baseColor, material.AlphaTested ? 1 : 0, material.AlphaCutoff);   // see-through parts are not blended natively: they are drawn with a per draw opacity (AddModel), which every SceneRenderer.dll supports
            if (id >= 0)
            {
                ids.Add(id);
                opacities.Add(material.SeeThrough ? Math.Clamp(material.Opacity, 0.02f, 1f) : 1f);
            }
            else
                SparkyLogger.Log("A part of an imported 3D model could not be uploaded to the renderer.", "Renderer");
        }

        _models[model] = new NativeModel { Parts = ids.ToArray(), Opacity = opacities.ToArray(), LastUse = _modelFrame };
        return _models[model].Parts;
    }

    /// <summary>Normals for a part that has none: every vertex gets the area weighted average of its faces.</summary>
    private static Vector3[] SmoothNormals(Vector3[] positions, uint[] indices)
    {
        Vector3[] normals = new Vector3[positions.Length];
        for (int k = 0; k + 2 < indices.Length; k += 3)
        {
            uint a = indices[k], b = indices[k + 1], c = indices[k + 2];
            Vector3 face = Vector3.Cross(positions[b] - positions[a], positions[c] - positions[a]); // length = 2 x area: the weighting
            normals[a] += face;
            normals[b] += face;
            normals[c] += face;
        }
        for (int k = 0; k < normals.Length; k++)
            normals[k] = normals[k].LengthSquared() > 1e-20f ? Vector3.Normalize(normals[k]) : Vector3.UnitZ;
        return normals;
    }

    private void AddModel(ModelData model, RenderLayer layer, float* corners, ModelTextureFilter filter)
    {
        int[]? parts = EnsureModel(model);
        if (parts == null || parts.Length == 0)
            return;
        float[] partOpacity = _models.TryGetValue(model, out NativeModel? native) && native.Opacity.Length == parts.Length ? native.Opacity : [];

        Matrix4x4 world = layer.MeshWorld ?? layer.Model;
        float* pinned = null;
        if (layer.MeshPin is { Length: 8 } pin && s_warpEntryPoint)
        {
            for (int k = 0; k < 8; k++)
            {
                corners[k * 3] = pin[k].X;
                corners[k * 3 + 1] = pin[k].Y;
                corners[k * 3 + 2] = pin[k].Z;
            }
            pinned = corners;
        }

        // Solid parts first, then the see-through ones (water, glass) with their own opacity: they blend over everything solid that is already drawn.
        for (int pass = 0; pass < 2; pass++)
        {
            for (int k = 0; k < parts.Length; k++)
            {
                float own = partOpacity.Length == parts.Length ? partOpacity[k] : 1f;
                if ((own < 0.999f) != (pass == 1))
                    continue;
                DrawModelPart(parts[k], world, layer.Opacity * own, pinned, filter);
            }
        }
    }

    private void DrawModelPart(int part, Matrix4x4 world, float opacity, float* pinned, ModelTextureFilter filter)
    {
        // An older SceneRenderer.dll has no per draw texture filter: the model is then drawn smooth until the DLL is rebuilt (python BuildDlls.py --only renderer).
        if (filter != ModelTextureFilter.Smooth && s_modelFilterEntryPoint)
        {
            try
            {
                SR_AddModelPartEx(_handle, part, (float*)&world, opacity, pinned, (int)filter);
                return;
            }
            catch (EntryPointNotFoundException)
            {
                s_modelFilterEntryPoint = false;
                SparkyLogger.Log("Texture filtering of 3D models needs a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer).", "Renderer");
            }
        }

        SR_AddModelPart(_handle, part, (float*)&world, opacity, pinned);
    }

    /// <summary>Frees the native parts of models that were not drawn for a while (the model was removed, or the project closed).</summary>
    private void SweepModels()
    {
        _modelFrame++;
        if (_models.Count == 0 || _modelFrame % 30 != 0)
            return;

        List<ModelData>? stale = null;
        foreach (KeyValuePair<ModelData, NativeModel> entry in _models)
            if (_modelFrame - entry.Value.LastUse > ModelKeepFrames)
                (stale ??= []).Add(entry.Key);
        if (stale == null)
            return;

        foreach (ModelData model in stale)
        {
            foreach (int part in _models[model].Parts)
                SR_ModelPartRelease(_handle, part);
            _models.Remove(model);
        }
    }

    #endregion

    private static bool ProbeMeshes(IntPtr handle)
    {
        try
        {
            if (SR_MeshSupported(handle) != 0)
                return true;

            string reason = Marshal.PtrToStringAnsi(SR_MeshError(handle)) ?? string.Empty;
            SparkyLogger.Log($"3D objects are drawn as flat pictures: the mesh pipeline could not be built ({(string.IsNullOrWhiteSpace(reason) ? "unknown reason" : reason)}).", "Renderer");
        }
        catch (EntryPointNotFoundException)
        {
            SparkyLogger.Log("3D objects are drawn as flat pictures: SceneRenderer.dll is older than this build. Close SparkyEdit and run: python BuildDlls.py --only renderer", "Renderer");
        }
        return false;
    }

    public void Resize(uint width, uint height)
    {
        if (_handle == IntPtr.Zero || width == 0 || height == 0)
            return;
        SR_Resize(_handle, width, height);
    }

    public void Render(int canvasWidth, int canvasHeight, IReadOnlyList<RenderItem> items, SceneEnvironment? environment = null)
    {
        if (_handle == IntPtr.Zero)
            return;

        SR_BeginFrame(_handle, canvasWidth, canvasHeight);

        if (s_meshSupported)
            ApplyEnvironment(environment ?? SceneEnvironment.Default(ViewportProjection.Orthographic));

        float* corners = stackalloc float[24]; // a corner pin's 8 points, reused by every pinned mesh of the frame

        for (int i = 0; i < items.Count; i++)
        {
            // An imported glTF model: real, textured geometry, placed like the built-in sphere
            if (items[i].Model is ModelData importedModel)
            {
                if (s_meshSupported && s_modelSupported)
                    AddModel(importedModel, items[i].Layer, corners, items[i].ModelFilter);
                continue;
            }

            // A built-in 3D object: real geometry, drawn from its world matrix (no perspective in it: the camera set above is applied by the renderer)
            if (items[i].Mesh is PrimitiveShape shape)
            {
                if (s_meshSupported)
                {
                    Matrix4x4 world = items[i].Layer.MeshWorld ?? items[i].Layer.Model;
                    int meshId = shape == PrimitiveShape.Sphere ? 1 : 0;
                    float meshOpacity = items[i].Layer.Opacity;

                    // Corner pin: the 8 corners of the object's box, bent by the renderer. An older SceneRenderer.dll has no such entry point:
                    // the object is then drawn unpinned until the DLL is rebuilt (python BuildDlls.py --only renderer).
                    if (items[i].Layer.MeshPin is { Length: 8 } pin && s_warpEntryPoint)
                    {
                        for (int k = 0; k < 8; k++)
                        {
                            corners[k * 3] = pin[k].X;
                            corners[k * 3 + 1] = pin[k].Y;
                            corners[k * 3 + 2] = pin[k].Z;
                        }

                        try
                        {
                            SR_AddMeshWarped(_handle, meshId, (float*)&world, meshOpacity, corners);
                            continue;
                        }
                        catch (EntryPointNotFoundException)
                        {
                            s_warpEntryPoint = false;
                            SparkyLogger.Log("Corner pin on 3D objects needs a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer).", "Renderer");
                        }
                    }

                    SR_AddMesh(_handle, meshId, (float*)&world, meshOpacity);
                }
                continue;
            }

            LayerPicture pic = items[i].Picture;
            if (pic.Texture == IntPtr.Zero)
                continue;

            // Matrix4x4 is 16 floats in M11, M12, ... M44 order: exactly what SR_AddLayerTexture reads (row-major, row-vector convention)
            Matrix4x4 model = items[i].Layer.Model;
            float opacity = items[i].Layer.Opacity;

            // A picture of the 3D scene (a video / image clip switched to 3D) is depth tested against the meshes: SR_AddLayerTextureEx (flag 2).
            // An older DLL has no such entry point: it is painted in distance order instead, which cannot make it cut into a mesh (rebuild the DLL).
            if (items[i].Layer.InScene3D && s_layerExEntryPoint)
            {
                try
                {
                    SR_AddLayerTextureEx(_handle, i, pic.Texture, (float*)&model, opacity, (pic.HasAlpha ? 1 : 0) | 2);
                    continue;
                }
                catch (EntryPointNotFoundException)
                {
                    s_layerExEntryPoint = false;
                    SparkyLogger.Log("3D pictures cutting into 3D objects needs a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer).", "Renderer");
                }
            }

            // A picture with its own alpha (built-in 3D objects: straight alpha) needs SceneRenderer.dll built with SR_AddLayerTextureAlpha.
            // An older DLL has no such entry point: draw it opaque instead (a black box around the object) until the DLL is rebuilt.
            if (pic.HasAlpha && s_alphaEntryPoint)
            {
                try
                {
                    SR_AddLayerTextureAlpha(_handle, i, pic.Texture, (float*)&model, opacity);
                    continue;
                }
                catch (EntryPointNotFoundException)
                {
                    s_alphaEntryPoint = false;
                }
            }

            SR_AddLayerTexture(_handle, i, pic.Texture, (float*)&model, opacity);
        }

        SR_EndFrame(_handle);
        LogShadowPerf();
        SweepModels();
    }

    #region Scene view (free camera, see SR_SetViewCamera)

    /// <summary>
    /// Culling distance of the Scene Viewer's camera (world units, 0 = off): meshes, models and shadow casters entirely farther than this from the eye are not drawn
    /// (the host also uses it as the far clip plane). An older SceneRenderer.dll just draws everything.
    /// </summary>
    public void SetCullDistance(float distance)
    {
        if (_handle == IntPtr.Zero || !s_cullEntryPoint)
            return;
        try
        {
            SR_SetCullDistance(_handle, distance);
        }
        catch (EntryPointNotFoundException)
        {
            s_cullEntryPoint = false;
            SparkyLogger.Log("The culling distance needs a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer).", "Renderer");
        }
    }

    private static bool s_viewEntryPoints = true;

    /// <summary>false once SceneRenderer.dll turned out to be older than this build (rebuild it with: python BuildDlls.py --only renderer).</summary>
    public static bool SceneViewSupported => s_viewEntryPoints;

    /// <summary>Switches this renderer to the free camera of the Scene Viewer window: <paramref name="viewProj"/> = world to clip (System.Numerics, depth 0 near .. 1 far). Safe to call every frame.</summary>
    public void SetViewCamera(Matrix4x4 viewProj, Vector3 eye, Vector3 clear)
    {
        if (_handle == IntPtr.Zero || !s_viewEntryPoints)
            return;
        try
        {
            SR_SetViewCamera(_handle, (float*)&viewProj, (float*)&eye, (float*)&clear);
        }
        catch (EntryPointNotFoundException)
        {
            s_viewEntryPoints = false;
            SparkyLogger.Log("The scene viewer needs a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer).", "Renderer");
        }
    }

    /// <summary>The scene view's own triangles, already projected: <paramref name="count"/> vertices of 8 floats (clip x y z w, r g b a). pass 0: depth tested, 1: on top.</summary>
    public void SetViewGeometry(int pass, float[] vertices, int count)
    {
        if (_handle == IntPtr.Zero || !s_viewEntryPoints)
            return;
        try
        {
            fixed (float* p = vertices)
                SR_SetViewGeometry(_handle, pass, count > 0 ? p : null, count);
        }
        catch (EntryPointNotFoundException)
        {
            s_viewEntryPoints = false;
        }
    }

    /// <summary>A picture drawn over everything in window pixels (BGRA, straight alpha). <paramref name="bgra"/> null: only move it. width 0: remove it.</summary>
    public void SetHud(int id, byte[]? bgra, int width, int height, int x, int y)
    {
        if (_handle == IntPtr.Zero || !s_viewEntryPoints)
            return;
        try
        {
            fixed (byte* p = bgra)
                SR_SetHudImage(_handle, id, bgra != null ? p : null, width, height, x, y);
        }
        catch (EntryPointNotFoundException)
        {
            s_viewEntryPoints = false;
        }
    }

    /// <summary>
    /// Draws <paramref name="items"/> through the free camera (every layer a depth tested world quad, meshes as real geometry) plus the geometry set with
    /// <see cref="SetViewGeometry"/>. The layer matrices must be plain WORLD matrices (no perspective folded in).
    /// </summary>
    public void RenderWorld(IReadOnlyList<RenderItem> items, SceneEnvironment? environment = null)
    {
        if (_handle == IntPtr.Zero)
            return;

        SR_BeginFrame(_handle, 1, 1); // the scene view's canvas is the window: the size is taken from the swap chain
        if (s_meshSupported)
            ApplyEnvironment(environment ?? SceneEnvironment.Default(ViewportProjection.Orthographic));

        float* corners = stackalloc float[24];
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i].Model is ModelData importedModel)
            {
                if (s_meshSupported && s_modelSupported)
                    AddModel(importedModel, items[i].Layer, corners, items[i].ModelFilter);
                continue;
            }

            if (items[i].Mesh is PrimitiveShape shape)
            {
                if (!s_meshSupported)
                    continue;
                Matrix4x4 world = items[i].Layer.MeshWorld ?? items[i].Layer.Model;
                int meshId = shape == PrimitiveShape.Sphere ? 1 : 0;
                float meshOpacity = items[i].Layer.Opacity;
                if (items[i].Layer.MeshPin is { Length: 8 } pin && s_warpEntryPoint)
                {
                    for (int k = 0; k < 8; k++)
                    {
                        corners[k * 3] = pin[k].X;
                        corners[k * 3 + 1] = pin[k].Y;
                        corners[k * 3 + 2] = pin[k].Z;
                    }
                    SR_AddMeshWarped(_handle, meshId, (float*)&world, meshOpacity, corners);
                    continue;
                }
                SR_AddMesh(_handle, meshId, (float*)&world, meshOpacity);
                continue;
            }

            LayerPicture pic = items[i].Picture;
            if (pic.Texture == IntPtr.Zero)
                continue;
            Matrix4x4 model = items[i].Layer.Model;
            SR_AddLayerTextureEx(_handle, i, pic.Texture, (float*)&model, items[i].Layer.Opacity, (pic.HasAlpha ? 1 : 0) | 2);
        }

        SR_EndFrame(_handle);
        LogShadowPerf();
        SweepModels();
    }

    #endregion

    private void ApplyEnvironment(SceneEnvironment environment)
    {
        SR_SetCamera(_handle, environment.CameraDistance);

        // The native renderer uses at most 8 lights
        int count = Math.Min(environment.Lights.Count, 8);
        NativeLight[] lights = new NativeLight[Math.Max(count, 1)];
        for (int i = 0; i < count; i++)
        {
            SceneLight l = environment.Lights[i];
            lights[i] = new NativeLight
            {
                VecType = new Vector4(l.Vector, (float)l.Type),
                ColorIntensity = new Vector4(l.Color, l.Intensity),
                RangePad = new Vector4(l.Range, l.CastShadow ? 1f : 0f, 0f, 0f),
            };
        }

        float* ambient = stackalloc float[3] { environment.Ambient.X, environment.Ambient.Y, environment.Ambient.Z };
        fixed (NativeLight* p = lights)
            SR_SetLights(_handle, ambient, p, count);

        // Shadows: an older SceneRenderer.dll has no such entry point, the scene is then simply lit without them until the DLL is rebuilt
        if (s_shadowEntryPoint)
        {
            try
            {
                SR_SetShadows(_handle, SceneSettings.Shadows ? 1 : 0, SceneSettings.ShadowStrength);
            }
            catch (EntryPointNotFoundException)
            {
                s_shadowEntryPoint = false;
                SparkyLogger.Log("Shadows need a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer).", "Renderer");
            }
        }

        // Fidelity (shadow resolution / softness / bias, specular). Same rule: an older DLL keeps its fixed defaults.
        if (s_fidelityEntryPoint)
        {
            try
            {
                SR_SetFidelity(_handle, SceneSettings.ShadowMapResolution, SceneSettings.ShadowSoftness, SceneSettings.ShadowBias, SceneSettings.Specular);
            }
            catch (EntryPointNotFoundException)
            {
                s_fidelityEntryPoint = false;
                SparkyLogger.Log("The shadow fidelity settings need a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer).", "Renderer");
            }
        }

        // Adaptive shadow resolution (the resolution above becomes a ceiling). An older DLL simply always uses the full size.
        if (s_shadowOptionsEntryPoint)
        {
            try
            {
                SR_SetShadowOptions(_handle, SceneSettings.ShadowAutoResolution ? 1 : 0, 2f);
            }
            catch (EntryPointNotFoundException)
            {
                s_shadowOptionsEntryPoint = false;
                SparkyLogger.Log("Adaptive shadow resolution needs a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer).", "Renderer");
            }
        }

        // Shadow edge smoothing. An older DLL simply keeps the plain filter.
        if (s_shadowSmoothingEntryPoint)
        {
            try
            {
                SR_SetShadowSmoothing(_handle, SceneSettings.ShadowSmoothing);
            }
            catch (EntryPointNotFoundException)
            {
                s_shadowSmoothingEntryPoint = false;
                SparkyLogger.Log("Shadow edge smoothing needs a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer).", "Renderer");
            }
        }

        // Sun shadow range and distance -> quality graph. An older DLL has the old single-view sun shadow and ignores both.
        if (s_shadowDistanceEntryPoint)
        {
            try
            {
                float[] curve = SceneSettings.ShadowDistanceCurve;
                fixed (float* quality = curve)
                    SR_SetShadowDistance(_handle, SceneSettings.ShadowMaxDistance, quality, curve.Length);
            }
            catch (EntryPointNotFoundException)
            {
                s_shadowDistanceEntryPoint = false;
                SparkyLogger.Log("The shadow max distance and distance graph need a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer).", "Renderer");
            }
        }

        // Min / max shadow resolution (the graph's absolute limits)
        if (s_shadowResolutionEntryPoint)
        {
            try
            {
                SR_SetShadowResolution(_handle, SceneSettings.RendererShadowMinResolution, SceneSettings.RendererShadowMaxResolution);
            }
            catch (EntryPointNotFoundException)
            {
                s_shadowResolutionEntryPoint = false;
                SparkyLogger.Log("The shadow min / max resolution needs a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer).", "Renderer");
            }
        }

    }

    public void Redraw()
    {
        if (_handle != IntPtr.Zero)
        {
            SR_Redraw(_handle);
            LogShadowPerf();
        }
    }

    public void Clear()
    {
        if (_handle != IntPtr.Zero)
            SR_Clear(_handle);
    }

    public void SetOverlay(IReadOnlyList<OverlayQuad> quads)
    {
        if (_handle == IntPtr.Zero)
            return;

        if (quads.Count == 0)
        {
            SR_SetOverlay(_handle, null, 0);
            return;
        }

        // OverlayQuad is 12 floats, sequential: exactly what the native side reads. The data is copied there, so the array can go straight away.
        OverlayQuad[]? copy = quads as OverlayQuad[];
        if (copy == null)
        {
            copy = new OverlayQuad[quads.Count];
            for (int i = 0; i < copy.Length; i++)
                copy[i] = quads[i];
        }
        fixed (OverlayQuad* p = copy)
            SR_SetOverlay(_handle, (float*)p, copy.Length);
    }

    public void ReleaseExternalTextures()
    {
        if (_handle != IntPtr.Zero)
            SR_ReleaseExternalTextures(_handle);
    }

    public void Dispose()
    {
        if (_handle == IntPtr.Zero)
            return;

        IntPtr handle = _handle;
        _handle = IntPtr.Zero;
        _models.Clear(); // the native renderer owns the parts: they go with it
        SR_ReleaseExternalTextures(handle);
        SR_Destroy(handle);
    }

    private static string LastError()
    {
        try
        {
            return Marshal.PtrToStringAnsi(SR_LastError()) ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    #region SceneRenderer.dll

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SR_CreateShared(IntPtr hwnd, uint width, uint height, IntPtr d3d11Device);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_Destroy(IntPtr renderer);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SR_LastError();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_Resize(IntPtr renderer, uint width, uint height);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_BeginFrame(IntPtr renderer, int canvasWidth, int canvasHeight);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_AddLayerTexture(IntPtr renderer, int slot, IntPtr d3d11Texture2D, float* model, float opacity);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_AddLayerTextureAlpha(IntPtr renderer, int slot, IntPtr d3d11Texture2D, float* model, float opacity);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_AddLayerTextureEx(IntPtr renderer, int slot, IntPtr d3d11Texture2D, float* model, float opacity, int flags);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_MeshSupported(IntPtr renderer);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SR_MeshError(IntPtr renderer);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_ModelSupported(IntPtr renderer);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_ModelPartCreate(IntPtr renderer, float* verts, int vertexCount, uint* indices, int indexCount, byte* rgba, int texW, int texH,
        float* baseColor, int cutout, float cutoff);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_ModelPartRelease(IntPtr renderer, int part);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_AddModelPart(IntPtr renderer, int part, float* world, float opacity, float* corners);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_AddModelPartEx(IntPtr renderer, int part, float* world, float opacity, float* corners, int filter);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetCamera(IntPtr renderer, float perspectiveDistance);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetLights(IntPtr renderer, float* ambientRgb, NativeLight* lights, int count);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetShadows(IntPtr renderer, int enabled, float strength);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetShadowOptions(IntPtr renderer, int adaptiveResolution, float texelsPerPixel);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetShadowSmoothing(IntPtr renderer, float smoothing);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetShadowResolution(IntPtr renderer, float minResolution, float maxResolution);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetShadowDistance(IntPtr renderer, float maxDistance, float* quality, int count);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetCullDistance(IntPtr renderer, float distance);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetFidelity(IntPtr renderer, int shadowResolution, float shadowSoftness, float shadowBias, float specular);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_AddMesh(IntPtr renderer, int mesh, float* world, float opacity);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_AddMeshWarped(IntPtr renderer, int mesh, float* world, float opacity, float* corners);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_ReleaseExternalTextures(IntPtr renderer);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_EndFrame(IntPtr renderer);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_Redraw(IntPtr renderer);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_Clear(IntPtr renderer);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetOverlay(IntPtr renderer, float* quads, int count);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetViewCamera(IntPtr renderer, float* viewProj, float* eye, float* clearRgb);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetViewGeometry(IntPtr renderer, int pass, float* verts, int count);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_GetFrameStats(IntPtr renderer, FrameStats* stats);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetHudImage(IntPtr renderer, int id, byte* bgra, int w, int h, int x, int y);

    #endregion
}
