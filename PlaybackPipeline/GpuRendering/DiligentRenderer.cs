namespace SparkyEdit.PlaybackPipeline.GpuRendering;

using SparkyEdit.AssetPanel;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.PlaybackPipeline.VideoAndImageDecoding;
using SparkyEdit.EffectsPanel;
using SparkyEdit.TransitionsPanel;
using SparkyEdit.PlaybackPipeline.FrameScheduling;
using System.Linq;

/// <summary>
/// <see cref="IPreviewRenderer"/> on Diligent Engine: Direct3D 12 (default) or Direct3D 11 (fallback), see <see cref="RenderBackend"/>. All the
/// drawing happens in SceneRenderer.dll (a thin C++ layer over Diligent); this class hands it the window, the canvas size and, per layer, the
/// decoder's RGB texture + the model matrix + the opacity from the <see cref="RenderScene"/>.
///
/// Zero copy, Direct3D 12: the decoder stays on D3D11VA and shares its RGB pictures through NT handles. The renderer imports each picture once
/// (SR_AddLayerSharedEx), its queue waits for the decoder's fence before sampling, and after every frame (<see cref="RenderBackend.NotifyFrameSubmitted"/>)
/// the decoder is told which value of the renderer's fence means "done reading", so it never overwrites a picture still in use.
/// Zero copy, Direct3D 11: the renderer attaches to the D3D11 device of <see cref="VideoDecoderService"/> (SR_CreateShared) and samples the
/// decoder's textures directly (SR_AddLayerTexture). No pixel ever visits the CPU either way. The decoder service has to start first:
/// <see cref="Initialize"/> asks <see cref="RenderBackend"/> / the service, which starts it.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed unsafe partial class DiligentRenderer : IPreviewRenderer
{
    private const string Dll = "SceneRenderer";

    /// <summary>
    /// Every renderer of the process (the viewer's, and the one that draws the transition previews) shares one GPU device and its immediate context, which is not
    /// thread safe: Resize, Render and Redraw take this lock, and whoever draws and then reads the picture back holds it across both.
    /// </summary>
    // (The GpuGate lock is gone: every call into the native renderer runs on RenderThread, the one thread that owns the GPU context.)

    private IntPtr _handle = IntPtr.Zero;
    private bool _d3d12;   // this renderer's backend (RenderBackend decided it once for the process)
    private bool _vulkan;  // Linux Vulkan backend
    private readonly (ulong Id, int W, int H, int Layout)[] _vulkanSlotCache = new (ulong, int, int, int)[65];
    private static bool s_alphaEntryPoint = true;
    private static bool s_warpEntryPoint = true;
    private static bool s_adjustmentEntryPoint = true;  // SR_AddAdjustment (adjustment layers); false with an older SceneRenderer.dll
    private static bool s_isolateEntryPoint = true;    // SR_BeginIsolate / SR_EndIsolate (effects on 3D objects and particles); false with an older SceneRenderer.dll: the object is then drawn without the effect
    private static bool s_effectEntryPoint = true;     // SR_SetLastDrawEffects (shader effects of the Effects panel); false with an older SceneRenderer.dll
    private static bool? s_extrasSupported;            // SR_SetLastDrawEffectExtras + the same float limit on both sides: null = not asked yet
    private static bool? s_maskSupported;               // SR_SetLastDrawEffectMasks (the masks of those effects): null = not asked yet, false with an older SceneRenderer.dll
    private static bool s_transitionEntryPoint = true; // SR_SetLastDrawTransition (shader transitions); false with an older SceneRenderer.dll
    private static bool? s_transExtrasSupported;      // SR_SetLastDrawTransitionExtras + SR_TransitionFloatLimit == 128: null = not asked yet
    private static bool s_temporalRingEntryPoint = true;   // SR_SetLastDrawTemporalRing / SR_TemporalRingHas (the persistent frame ring); false with an older SceneRenderer.dll: every picture of a time window is decoded every frame
    private static bool s_temporalEntryPoint = true;   // SR_SetLastDrawTemporal (the time window of an effect, Stage 08); false with an older SceneRenderer.dll: FetchAt returns the effect's input
    private static bool s_uploadAuxPixelsEntryPoint = true; // SR_UploadAuxPixels (Linux/Vulkan CPU-decoded video frames for temporal/aux/picture-emitter)
    private static bool s_auxEntryPoint = true;        // SR_SetLastDrawAux (depth / matte for effects, Stage 05); false with an older SceneRenderer.dll: HasDepth() stays 0
    private static bool s_pairEntryPoint = true;       // SR_SetLastDrawPairTransition (pair transitions, Stage 03); false with an older SceneRenderer.dll: a pair transition then plays without its effect, see MarkPairTransition
    private static bool s_stampEntryPoint = true;    // SR_SetLastDrawDepth (the depth of an isolated object after its effects, for the depth of field); false with an older SceneRenderer.dll
    private static bool s_blendEntryPoint = true;    // SR_SetLastDrawBlend (Opacity > Blend Mode); false with an older SceneRenderer.dll: the layer is drawn Normal
    private static bool s_drawFlagsEntryPoint = true; // SR_SetLastDrawFlags (Vulkan video layer flags: alpha, 3D depth, soft depth)
    private static bool s_trackMatteEntryPoint = true; // SR_SetLastDrawTrackMatte (Opacity > Track Matte)
    private static bool s_cropEntryPoint = true;    // SR_SetLastDrawCrop (Crop on a 3D object cuts its geometry); false with an older SceneRenderer.dll
    private static bool s_unlitEntryPoint = true; // SR_SetLastDrawUnlit (Material > Unlit); false with an older SceneRenderer.dll
    private static bool s_pbrEntryPoint = true;   // SR_SetLastDrawPbr / SR_CreatePbrTexture
    private static bool s_layerExEntryPoint = true;
    private static bool s_modelFilterEntryPoint = true;
    private static bool s_shadowEntryPoint = true;
    private static bool s_fidelityEntryPoint = true;
    private static bool s_skyEntryPoint = true; // SR_SetSky (the Sky clip: backdrop, fog, rain, snow); false with an older SceneRenderer.dll
    private static bool s_dofEntryPoint = true; // SR_SetDepthOfField (the camera's depth of field); false with an older SceneRenderer.dll
    private static bool s_bulbShadowEntryPoint = true; // SR_SetBulbShadows (ray traced bulb shadows settings); false with an older SceneRenderer.dll
    private int _bulbShadowApplied = -1;
    private static bool s_shadowTypesEntryPoint = true; // SR_SetShadowTypes; false with an older SceneRenderer.dll
    private int _shadowTypesApplied = -1;
    private int _contactHardeningApplied = -1;
    private static bool s_contactHardeningEntryPoint = true; // SR_SetContactHardeningShadows; false with an older SceneRenderer.dll
    private static bool s_presentIntervalEntryPoint = true; // SR_SetViewPresentInterval (uncapped Scene Viewer); false with an older SceneRenderer.dll: the viewer then keeps its vsync
    private static bool s_surroundEntryPoint = true;
    private static bool s_cullEntryPoint = true;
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

    private static volatile bool s_particleSupported;
    private static volatile bool s_emitterSupported;
    private static volatile bool s_depthGridSupported;       // SR_DepthGridSupported (Stage 10); false with an older SceneRenderer.dll or SPARKYEDIT_FX_DEPTHMESH=off: a depth mesh is drawn as the flat quad
    private static volatile bool s_pictureEmitterSupported;   // SR_EmitterPicturesSupported (Stage 09); false with an older SceneRenderer.dll or SPARKYEDIT_FX_PICTURE_PARTICLES=off: a Picture emitter is then a box of particles over the picture

    /// <summary>
    /// true when SceneRenderer.dll can also work out the particles of a 3D cloud itself (SR_AddEmitter: the vertex shader computes every particle from its instance number, so the host sends only the
    /// emitter's numbers and simulates, sorts and uploads nothing per particle, see <see cref="RenderItem.Emitter"/>). false with an older DLL: the host then simulates the cloud (<see cref="RenderItem.Cloud"/>).
    /// </summary>
    public static bool EmittersSupported => s_meshSupported && s_particleSupported && s_emitterSupported;

    /// <summary>
    /// true when SceneRenderer.dll can draw particle clouds on the GPU (SR_AddParticles: instanced, camera facing, depth tested puffs made by a pixel shader). A particle clip switched to 3D is then a
    /// real 3D cloud (<see cref="RenderItem.Cloud"/>); false with an older DLL or when the pipeline failed to build, and the clip stays a flat CPU picture in the 3D scene.
    /// </summary>
    public static bool ParticlesSupported => s_meshSupported && s_particleSupported;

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

        // What the ray traced shadows did in the last frame (the struct is 104 bytes, like SRFrameStats in SceneRenderer.h)
        public int ShadowActive, ShadowLight, ShadowCasters;
    }

    // ---- shadow performance log (group "Shadows" in the SparkyLogger) ----
    private long _perfT0;
    private int _perfN, _perfFramesWithGpu, _perfRedraws;
    private double _perfGpuShadow, _perfGpuScene, _perfGpuBlit, _perfGpuTotal, _perfGpuTotalMax, _perfCpuShadow, _perfCpuTotal;
    private bool _perfLoggedHeader;

    /// <summary>
    /// Once per second: one line in the logger's "Shadows" group with the GPU time of the ray tracing setup (TLAS build), the scene pass (the shadow mask pass and every pixel's rays are in it) and the
    /// blit / HUD, plus what the ray traced shadows did. Called after every frame; a renderer from an older DLL (no GPU fields) logs nothing.
    /// </summary>
    private void LogShadowPerf()
    {
        ShadowAbTick(); // the A/B probe of the [ShadowCost] block (DiligentRenderer.ShadowCost.cs): switches the shadow state when its time is up
        long hitchPerfT0 = System.Diagnostics.Stopwatch.GetTimestamp();
        _hitchLogCostMs = _hitchLogEffectMs = 0;
        LogShadowPerformance(); // group "ShadowPerformance": microseconds per phase (a tree), once per second (independent of GPU timing being available)
        _hitchLogPerfMs = HitchLog.Ms(hitchPerfT0);
        if (!s_perfLogOn || !TryGetFrameStats(out FrameStats s) || s.GpuState == 0)
            return;

        if (!_perfLoggedHeader)
        {
            _perfLoggedHeader = true;
            SparkyLogger.Log("GPU timing on. Lines: avg GPU ms per frame (ray tracing setup / scene pass / blit+HUD / total, worst total), CPU ms (ray tracing setup / whole call), shadow state. " +
                             "Ray traced sun: SPARKYEDIT_RT_BENCH=1 runs an automatic benchmark of its variants, SPARKYEDIT_RT_MODE=0..9 starts in one (7 = adaptive rays + depth pre pass). Measuring switch: SPARKYEDIT_GPU_TIMING=0 (off).",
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
        string light = s.ShadowLight switch { 1 => "sun", 2 => "bulbs", _ => "none" };
        string view = s.ViewActive != 0 ? "scene view" : "camera view";
        string msg = _perfFramesWithGpu == 0
            ? $"[{view}] {_perfN / elapsed:0} calls/s, no GPU result yet"
            : $"[{view}] {_perfN / elapsed:0} calls/s | GPU ms: ray tracing setup {_perfGpuShadow / g:0.00}, scene {_perfGpuScene / g:0.00}, blit/HUD {_perfGpuBlit / g:0.00}, total {_perfGpuTotal / g:0.00} (worst {_perfGpuTotalMax:0.00}) | CPU ms: ray tracing setup {_perfCpuShadow / _perfN:0.00}, call {_perfCpuTotal / _perfN:0.00}";
        msg += s.ShadowActive != 0
            ? $" | ray traced shadow: {light}, {s.ShadowCasters} casters"
            : " | shadow: none this frame";
        string rtLine = RtBenchLine();
        if (rtLine.Length > 0)
            msg += " | " + rtLine;
        SparkyLogger.Log(msg, "perf", "Shadows");
        if (_perfFramesWithGpu > 0)
            RtBenchTick(_perfGpuScene / g, _perfGpuTotal / g);

        _perfT0 = System.Diagnostics.Stopwatch.GetTimestamp();
        _perfN = _perfFramesWithGpu = 0;
        _perfGpuShadow = _perfGpuScene = _perfGpuBlit = _perfGpuTotal = _perfGpuTotalMax = _perfCpuShadow = _perfCpuTotal = 0;
    }

    // ---- ray traced sun: measuring variants + automatic benchmark (group "Shadows") ----
    // SPARKYEDIT_RT_BENCH=1: once the scene is up, every variant of the ray traced sun is run for a few seconds and the GPU time of the scene pass is logged for each, then a summary
    // says what each part (rays, cut out geometry, alpha reads) costs. SPARKYEDIT_RT_MODE=n starts the renderer in variant n (0 as shipped ... 6 sun not traced).
    private static readonly string[] s_rtVariantNames =
    {
        "as shipped (12 rays, bilinear alpha)", "adaptive rays", "adaptive rays + one texel alpha", "one ray (hard shadow)",
        "cut out candidates all rejected (no alpha reads)", "cut outs not in the TLAS", "sun not traced (everything else unchanged)",
        "adaptive rays + depth pre pass", "depth pre pass only (12 rays)", "one ray + depth pre pass",
        "shadow mask, 1/2 resolution, up to 8 rays (High)", "shadow mask, 1/3 resolution, up to 4 rays (Medium)", "shadow mask, 1/4 resolution, one ray (Low)",
        "shadow mask, full resolution, one ray", "shadow mask, half resolution, no rays (pass cost only)", "shadow mask, full resolution, up to 12 rays (Ultra)",
        "shadow mask, full resolution, 16 rays, no hacks (True RT)",
    };
    private static readonly int[] s_rtBenchOrder = { 6, 0, 7, 14, 12, 11, 10, 13, 15 }; // sun not traced, as shipped (per pixel rays), adaptive + depth pre pass, then the shadow mask variants (no rays, one ray, 8 rays, 12 rays, full resolution)
    private const int RtBenchDwellSeconds = 5; // per variant: the first second is dropped (the GPU timing arrives a few frames late), the rest is averaged
    private bool _rtBenchDone, _rtBenchRunning, _rtBenchUnavailable, _rtBenchForced;

    /// <summary>The benchmark is armed (F8 in the Scene Viewer, or SPARKYEDIT_RT_BENCH=1) and has not finished: the caller must keep redrawing so the GPU timing keeps coming.</summary>
    public bool RtBenchActive => !_rtBenchDone && !_rtBenchUnavailable && (_rtBenchForced || Environment.GetEnvironmentVariable("SPARKYEDIT_RT_BENCH") == "1");

    /// <summary>Starts the ray traced sun benchmark (see RtBenchTick). Does nothing when it is running.</summary>
    public void StartRtBench()
    {
        if (_rtBenchRunning)
            return;
        _rtBenchDone = false;
        _rtBenchForced = true;
        Array.Clear(_rtBenchScene);
        Array.Clear(_rtBenchTotal);
        Array.Clear(_rtBenchSamples);
        SparkyLogger.Log("Ray traced sun benchmark requested.", "perf", "Shadows");
    }
    private int _rtBenchIndex, _rtBenchSecond;
    private readonly double[] _rtBenchScene = new double[16], _rtBenchTotal = new double[16];
    private readonly int[] _rtBenchSamples = new int[16];

    private string RtBenchLine()
    {
        if (_rtBenchUnavailable || _handle == IntPtr.Zero)
            return "";
        try
        {
            string t = Marshal.PtrToStringAnsi(SR_RayTracedShadowsBench(_handle)) ?? "";
            return _rtBenchRunning ? $"BENCH {_rtBenchIndex + 1}/{s_rtBenchOrder.Length} | {t}" : t;
        }
        catch (EntryPointNotFoundException)
        {
            _rtBenchUnavailable = true;
            return "";
        }
    }

    private void RtBenchTick(double sceneMs, double totalMs)
    {
        if (!RtBenchActive || _handle == IntPtr.Zero)
            return;
        try
        {
            if (!_rtBenchRunning)
            {
                if (SR_RayTracedShadowsSupported(_handle) == 0)
                    return;
                _rtBenchRunning = true;
                _rtBenchIndex = 0;
                _rtBenchSecond = 0;
                SR_SetRayTracedShadowsMode(_handle, s_rtBenchOrder[0]);
                SparkyLogger.Log($"Ray traced sun benchmark started: {s_rtBenchOrder.Length} variants x {RtBenchDwellSeconds} s. Keep the camera and the scene still until it says done.", "perf", "Shadows");
                return;
            }
            if (++_rtBenchSecond > 1) // second 1 of every variant is the switch over: not counted
            {
                _rtBenchScene[_rtBenchIndex] += sceneMs;
                _rtBenchTotal[_rtBenchIndex] += totalMs;
                _rtBenchSamples[_rtBenchIndex]++;
            }
            if (_rtBenchSecond < RtBenchDwellSeconds)
                return;
            _rtBenchSecond = 0;
            if (++_rtBenchIndex < s_rtBenchOrder.Length)
            {
                SR_SetRayTracedShadowsMode(_handle, s_rtBenchOrder[_rtBenchIndex]);
                return;
            }

            _rtBenchRunning = false;
            _rtBenchDone = true;
            _rtBenchForced = false;
            if (!int.TryParse(Environment.GetEnvironmentVariable("SPARKYEDIT_RT_MODE"), out int startMode))
                startMode = RtModeForQuality(); // back to what the Scene Settings slider says
            SR_SetRayTracedShadowsMode(_handle, startMode);
            _rtAppliedMode = startMode;

            double[] scene = new double[16], total = new double[16];
            for (int k = 0; k < s_rtBenchOrder.Length; k++)
            {
                int v = s_rtBenchOrder[k];
                int n = Math.Max(1, _rtBenchSamples[k]);
                scene[v] = _rtBenchScene[k] / n;
                total[v] = _rtBenchTotal[k] / n;
                SparkyLogger.Log($"variant {v} {s_rtVariantNames[v]}: scene pass {scene[v]:0.00} ms, GPU total {total[v]:0.00} ms (about {1000.0 / Math.Max(total[v], 0.001):0} fps if the GPU were the only limit)", "bench", "Shadows");
            }
            SparkyLogger.Log(
                $"BENCH SUMMARY: without the sun's rays the scene pass is {scene[6]:0.00} ms; per pixel rays (as shipped) {scene[0]:0.00} ms, with the depth pre pass and adaptive rays {scene[7]:0.00} ms. " +
                $"Shadow mask pass: no rays {scene[14]:0.00} ms (what the pass itself costs), one ray {scene[12]:0.00} ms, up to 8 rays {scene[11]:0.00} ms, up to 12 rays {scene[10]:0.00} ms; " +
                $"full resolution: one ray {scene[13]:0.00} ms, up to 8 rays {scene[15]:0.00} ms. (A mask variant that is clearly below the per pixel ones means the ray count was the multiplier.)",
                "bench", "Shadows");
        }
        catch (EntryPointNotFoundException)
        {
            _rtBenchUnavailable = true;
        }
    }

    // ---- ray traced sun quality (Scene Settings slider) ----
    // The slider picks one of the renderer's shadow mask variants (see SRRenderer::RtMode): 0 Low = 12 (1/4 resolution, one ray), 1 Medium = 11 (1/3 resolution, up to 4 rays, the
    // default), 2 High = 10 (1/2 resolution, up to 8 rays), 3 Ultra = 15 (full resolution, up to 12 rays), or 16 when TrueRayTracedShadows is enabled. SPARKYEDIT_RT_MODE, when set, wins over the slider (measuring).
    private static readonly int[] s_rtQualityModes = { 12, 11, 10, 15 };
    private int _rtAppliedMode = -1;
    private static bool s_rtModeEntryPoint = true;

    // ---- Scene Viewer benchmark (F8): renderer side switches. They change nothing in the user's settings; BenchRelease puts everything back. ----
    /// <summary>Benchmark: draw without shadows although they are on in Scene Settings (applied with the next full frame).</summary>
    public bool BenchShadowsOff;
    /// <summary>Benchmark: shadow softness used instead of the settings' (null = the settings'). Applied with the next full frame.</summary>
    public float? BenchSoftness;
    /// <summary>Benchmark: the ray traced sun variant was chosen by the benchmark, the quality slider must not change it.</summary>
    public bool BenchHoldRtMode;

    /// <summary>Benchmark: puts the ray traced sun into measuring variant <paramref name="mode"/> (see SRRenderer::RtMode). False when the DLL has no such entry point.</summary>
    public bool BenchSetRtMode(int mode)
    {
        if (_handle == IntPtr.Zero)
            return false;
        try
        {
            SR_SetRayTracedShadowsMode(_handle, mode);
            BenchHoldRtMode = true;
            _rtAppliedMode = mode;
            return true;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    /// <summary>Benchmark: undoes every benchmark switch; the Scene Settings (and the quality slider) apply again from the next full frame.</summary>
    public void BenchRelease()
    {
        BenchShadowsOff = false;
        BenchSoftness = null;
        BenchHoldRtMode = false;
        _rtAppliedMode = -1;
    }

    public static string RtVariantName(int mode) => mode >= 0 && mode < s_rtVariantNames.Length ? s_rtVariantNames[mode] : "?";

    /// <summary>The ray traced sun can be used on this GPU / device.</summary>
    public bool RayTracedSunSupported
    {
        get
        {
            if (_handle == IntPtr.Zero)
                return false;
            try { return SR_RayTracedShadowsSupported(_handle) != 0; }
            catch (EntryPointNotFoundException) { return false; }
        }
    }

    /// <summary>Benchmark: native text about the ray traced sun (why it is on / off, this frame's decision, TLAS content, canvas, MSAA). Empty with an older DLL.</summary>
    public string BenchNativeText()
    {
        if (_handle == IntPtr.Zero)
            return "";
        try
        {
            string status = Marshal.PtrToStringAnsi(SR_RayTracedShadowsStatus(_handle)) ?? "";
            string decision = Marshal.PtrToStringAnsi(SR_RayTracedShadowsFrameInfo(_handle)) ?? "";
            string bench = Marshal.PtrToStringAnsi(SR_RayTracedShadowsBench(_handle)) ?? "";
            return $"status: {status} | this frame: {decision} | {bench}";
        }
        catch (EntryPointNotFoundException)
        {
            return "";
        }
    }

    private static int RtModeForQuality() => SceneSettings.TrueRayTracedShadows ? 16 : s_rtQualityModes[Math.Clamp(SceneSettings.RtShadowQuality, 0, s_rtQualityModes.Length - 1)];

    private void ApplyShadowTypes()
    {
        if (!s_shadowTypesEntryPoint || _handle == IntPtr.Zero)
            return;
        int sunType = (int)SceneSettings.SunShadowType;
        int lightType = (int)SceneSettings.LightShadowType;
        int key = (sunType << 2) | lightType;
        if (key == _shadowTypesApplied)
            return;
        try
        {
            SR_SetShadowTypes(_handle, sunType, lightType);
            _shadowTypesApplied = key;
        }
        catch (EntryPointNotFoundException)
        {
            s_shadowTypesEntryPoint = false;
            SparkyLogger.Log("Shadow type settings need a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer).", "Renderer");
        }
    }

    /// <summary>Hands the Scene Settings' bulb shadow options to the renderer (only when they changed). The resolution is not part of it: the RTX shadow quality slider decides that for bulbs and Sun alike.</summary>
    private void ApplyBulbShadows()
    {
        if (!s_bulbShadowEntryPoint || _handle == IntPtr.Zero)
            return;
        int enabled = SceneSettings.BulbShadows ? 1 : 0, count = SceneSettings.BulbShadowCount;
        int key = enabled | (count << 1);
        if (key == _bulbShadowApplied)
            return;
        try
        {
            SR_SetBulbShadows(_handle, enabled, count, -1, 1, 1); // -1: the mask resolution follows the RTX shadow quality slider; leaves and grass always cast; 1 ray per pixel and bulb
            _bulbShadowApplied = key;
        }
        catch (EntryPointNotFoundException)
        {
            s_bulbShadowEntryPoint = false;
            SparkyLogger.Log("Bulb shadow settings need a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer).", "Renderer");
        }
    }

    /// <summary>Hands the Contact-hardening shadows toggle to the renderer (only when it changed).</summary>
    private void ApplyContactHardening()
    {
        if (!s_contactHardeningEntryPoint || _handle == IntPtr.Zero)
            return;
        int enabled = SceneSettings.ContactHardeningShadows ? 1 : 0;
        if (enabled == _contactHardeningApplied)
            return;
        try
        {
            SR_SetContactHardeningShadows(_handle, enabled);
            _contactHardeningApplied = enabled;
        }
        catch (EntryPointNotFoundException)
        {
            s_contactHardeningEntryPoint = false;
            SparkyLogger.Log("Contact-hardening shadows need a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer).", "Renderer");
        }
    }

    private void ApplyRtShadowQuality()
    {
        if (!s_rtModeEntryPoint || _rtBenchRunning || BenchHoldRtMode || Environment.GetEnvironmentVariable("SPARKYEDIT_RT_MODE") != null)
            return;
        int mode = RtModeForQuality();
        if (mode == _rtAppliedMode)
            return;
        try
        {
            SR_SetRayTracedShadowsMode(_handle, mode);
            _rtAppliedMode = mode;
        }
        catch (EntryPointNotFoundException)
        {
            s_rtModeEntryPoint = false;
        }
    }

    // ---- group "ShadowPerformance": every phase of the frame / shadow work as a TREE, in MICROSECONDS, once per second ----
    private static bool s_shadowPerfEntryPoint = true; // false with an older SceneRenderer.dll
    private static string[]? s_spNames, s_spDescs;
    private static int[]? s_spParent, s_spKind, s_spInSum;
    private static int[]? s_spOrder, s_spDepth;       // print order (depth first, enum order) and indentation level
    private static int[][]? s_spChildren;
    private static double s_spTimerCostNs;
    private ulong[]? _spNs, _spCalls, _spPrevNs, _spPrevCalls, _spMax;
    private long _spT0;
    private bool _spHeader;
    private static readonly bool s_perfLogOn = Environment.GetEnvironmentVariable("SPARKYEDIT_PERF_LOG") == "1"; // the once per second performance reports (shadow tree, shadow cost, effect performance)
    private static int s_spRendererCounter;
    private int _spId;

    private static string Us(double ns) => (ns / 1000.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);

    private static void BuildShadowPerfTree()
    {
        int c = SR_ShadowPerfCount();
        var names = new string[c]; var descs = new string[c];
        var parent = new int[c]; var kind = new int[c]; var inSum = new int[c];
        for (int i = 0; i < c; i++)
        {
            names[i] = Marshal.PtrToStringAnsi(SR_ShadowPerfName(i)) ?? ("phase" + i);
            descs[i] = Marshal.PtrToStringAnsi(SR_ShadowPerfDesc(i)) ?? "";
            parent[i] = SR_ShadowPerfParent(i);
            kind[i] = SR_ShadowPerfKind(i);
            inSum[i] = SR_ShadowPerfInCpuSum(i);
        }
        var kids = new List<int>[c];
        for (int i = 0; i < c; i++) kids[i] = new List<int>();
        var roots = new List<int>();
        for (int i = 0; i < c; i++)
        {
            if (parent[i] >= 0 && parent[i] < c) kids[parent[i]].Add(i); else roots.Add(i);
        }
        var order = new List<int>(c);
        var depth = new int[c];
        void Walk(int i, int d)
        {
            order.Add(i); depth[i] = d;
            foreach (int k in kids[i]) Walk(k, d + 1);
        }
        foreach (int r in roots) Walk(r, 0);
        s_spNames = names; s_spDescs = descs; s_spParent = parent; s_spKind = kind; s_spInSum = inSum;
        s_spOrder = order.ToArray(); s_spDepth = depth;
        s_spChildren = new int[c][];
        for (int i = 0; i < c; i++) s_spChildren[i] = kids[i].ToArray();
        s_spTimerCostNs = SR_ShadowPerfTimerCostNs();
    }

    /// <summary>
    /// Once per second, one entry in the SparkyLogger group "ShadowPerformance": a TREE of every phase of the frame (see ShadowPerf.h in the native renderer), all times in MICROSECONDS.
    /// Each line: <c>Name = total us in the last second | calls | avg us per call | max us (the worst single call) | share of the parent</c>. A parent contains its children;
    /// "(unaccounted)" is what a parent spent outside its listed children, so every vague number can be followed down until it is explained.
    /// </summary>
    private void LogShadowPerformance()
    {
        if (_handle == IntPtr.Zero || !s_shadowPerfEntryPoint)
            return;

        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (_spT0 != 0 && (now - _spT0) < System.Diagnostics.Stopwatch.Frequency)
            return;

        // The report below (a tree of every phase, the shadow cost block, the effect performance block with its per layer detail) builds tens of KB of strings every second on the
        // RENDER thread and keeps them in the logger. That is garbage and a GC pause in the middle of a drag, so it is OFF unless asked for (SPARKYEDIT_PERF_LOG=1).
        // The pipeline compile report is still drained once a second: it is tiny and the native side collects its lines until somebody reads them.
        if (!s_perfLogOn)
        {
            _spT0 = now;
            LogEffectCompiles();
            return;
        }

        try
        {
            if (s_spNames == null)
                BuildShadowPerfTree();

            int n = s_spNames!.Length;
            if (_spNs == null)
            {
                _spNs = new ulong[n]; _spCalls = new ulong[n]; _spPrevNs = new ulong[n]; _spPrevCalls = new ulong[n]; _spMax = new ulong[n];
                _spId = ++s_spRendererCounter;
            }

            int got;
            fixed (ulong* pn = _spNs)
            fixed (ulong* pc = _spCalls)
                got = SR_ShadowPerfRead(_handle, pn, pc, n);
            if (got != n)
                return;
            fixed (ulong* pm = _spMax)
                SR_ShadowPerfReadMax(_handle, pm, n); // the worst single sample since the last read (resets it)

            if (_spT0 == 0)
            {
                // first call: only the baseline, the first line comes one second later
                Array.Copy(_spNs, _spPrevNs!, n);
                Array.Copy(_spCalls!, _spPrevCalls!, n);
                _spT0 = now;
                return;
            }

            double elapsedNs = (now - _spT0) * 1e9 / System.Diagnostics.Stopwatch.Frequency;
            _spT0 = now;

            var dn = new ulong[n]; var dc = new ulong[n];
            for (int i = 0; i < n; i++) { dn[i] = _spNs[i] - _spPrevNs![i]; dc[i] = _spCalls![i] - _spPrevCalls![i]; }
            Array.Copy(_spNs, _spPrevNs!, n);
            Array.Copy(_spCalls!, _spPrevCalls!, n);

            int frameIdx = Array.IndexOf(s_spNames, "FrameCount");
            ulong frames = frameIdx >= 0 ? dc[frameIdx] : 0;

            if (!_spHeader)
            {
                _spHeader = true;
                SparkyLogger.Log(
                    "HOW TO READ (every second, all times in MICROSECONDS, us): the phases form a tree, a parent CONTAINS its indented children, never add a parent to its children.\n" +
                    "  Name = total us spent in the last second | calls | avg us per call | max us (worst single call) | share of the parent.\n" +
                    "  (unaccounted) = parent minus its listed children = time that is still not measured inside it.\n" +
                    "  CPU phases: wall clock of the render thread. A phase called once per frame has avg = us per frame; a per draw / per band phase also shows 'per frame'.\n" +
                    "  Gpu* phases: GPU timestamp queries (read a few frames late), one sample per measured frame, children add up to the parent exactly (GpuScenePass, GpuBlit; GpuMaskTrace = its bands).\n" +
                    "  Info* lines are counters, not times: sum/calls, avg = the average per pass or per frame. FrameCount-based 'per frame' uses the frames whose scene pass ran.\n" +
                    "  PresentCall / BlitTotal block when the GPU or the display is behind: that time is waiting, not work. GpuTimestampRecord overlaps the phases that write timestamps.\n" +
                    $"  One timer costs about {s_spTimerCostNs:0} ns on this machine (noise floor: a phase with 200 calls carries about {s_spTimerCostNs * 200 / 1000.0:0.0} us of it).\n" +
                    "  Switches: SPARKYEDIT_SHADOW_PERF_DETAIL=0 turns the per draw / per band CPU timers off, SPARKYEDIT_SHADOW_PERF_DRAWS=1 adds the slowest-draws list (GPU time of single draws).\n" +
                    "  [ShadowCost] block: DIRECT (shadow-only GPU phases) + INDIRECT (what the other phases changed by) = NET, measured against an Off baseline from the A/B probe (F9 in the Scene Viewer, or SPARKYEDIT_SHADOW_AB=1 = automatic, SPARKYEDIT_SHADOW_AB_PERIOD=seconds). Percentages are of the GPU frame, never of DrawTotal.\n" +
                    "  The diagnostics strings (RtDiag / RtBench) are rebuilt about every 30 frames; SPARKYEDIT_SHADOW_DIAG=1 builds them every frame (adds ~15-20 us CPU per frame).\n" +
                    "  Needs a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer).", "info", "ShadowPerformance");
            }

            var sb = new System.Text.StringBuilder(16384);
            sb.Append("frames=").Append(frames).Append(" | window=").Append(Us(elapsedNs)).Append("us | per frame budget at this rate: ")
              .Append(frames > 0 ? Us(elapsedNs / frames) : "-").Append("us\n");
            var silent = new List<string>();
            var infos = new List<int>();
            ulong cpuSum = 0;
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            void Print(int i)
            {
                string pad = new string(' ', s_spDepth![i] * 2);
                sb.Append(pad).Append(s_spNames![i]).Append(" = ").Append(Us(dn[i])).Append("us | ").Append(dc[i]).Append(" calls | avg ")
                  .Append(Us((double)dn[i] / dc[i])).Append("us | max ").Append(Us(_spMax![i])).Append("us");
                if (frames > 0 && dc[i] != frames && s_spKind![i] == 0)
                    sb.Append(" | per frame ").Append(Us((double)dn[i] / frames)).Append("us");
                int p = s_spParent![i];
                if (s_spNames[i] == "PresentCall")
                    sb.Append(" | CPU waiting on the GPU / display, not work (no %)"); // ~90% of DrawTotal when GPU-bound: a share of it says nothing about the cost of anything
                else if (p >= 0 && dn[p] > 0)
                    sb.Append(" | ").Append((100.0 * dn[i] / dn[p]).ToString("0.0", inv)).Append("% of ").Append(s_spNames[p]);
                sb.Append('\n');
                int[] kids = s_spChildren![i];
                if (kids.Length == 0)
                    return;
                ulong sum = 0;
                foreach (int k in kids)
                {
                    if (dc[k] == 0) { silent.Add(s_spNames[k]); continue; }
                    sum += dn[k];
                    Print(k);
                }
                if (s_spKind![i] <= 1 && sum > 0)
                {
                    double un = (double)dn[i] - sum;
                    sb.Append(pad).Append("  (unaccounted) = ").Append(Us(un)).Append("us | ").Append(dn[i] > 0 ? (100.0 * un / dn[i]).ToString("0.0", inv) : "0.0").Append("% of ").Append(s_spNames[i]).Append('\n');
                }
            }
            foreach (int i in s_spOrder!)
            {
                if (s_spInSum![i] != 0) cpuSum += dn[i];
                if (s_spKind![i] == 2) { infos.Add(i); continue; }
                if (s_spKind[i] == 3 || s_spParent![i] >= 0) continue; // FrameCount; children are printed under their parent
                if (dc[i] == 0) { silent.Add(s_spNames![i]); continue; }
                Print(i);
            }

            sb.Append("\ncpu shadow sum (the 18 original CPU leaves, comparable to the old log) = ").Append(Us(cpuSum)).Append("us\n");

            sb.Append("\n--- counters (sum/calls, avg = per pass / per frame) ---\n");
            foreach (int i in infos)
            {
                if (dc[i] == 0) continue;
                sb.Append(s_spNames[i]).Append('=').Append(dn[i]).Append('/').Append(dc[i]).Append(" (avg ")
                  .Append(((double)dn[i] / dc[i]).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)).Append(")\n");
            }
            if (silent.Count > 0)
                sb.Append("\nnot run this second (0 calls): ").Append(string.Join(", ", silent)).Append('\n');

            SparkyLogger.Log(sb.ToString().TrimEnd('\n'), $"renderer#{_spId} {(_d3d12 ? "D3D12" : "D3D11")}", "ShadowPerformance");

            // direct / indirect / net / residual of the shadows, with the right denominators (DiligentRenderer.ShadowCost.cs)
            long hitchPartT0 = System.Diagnostics.Stopwatch.GetTimestamp();
            LogShadowCost(dn, dc, frames, elapsedNs);
            _hitchLogCostMs = HitchLog.Ms(hitchPartT0);

            // what the shader effects cost and how each effect layer's chain runs: group "EffectPerformance" (DiligentRenderer.EffectPerf.cs)
            hitchPartT0 = System.Diagnostics.Stopwatch.GetTimestamp();
            LogEffectPerformance(dn, dc, frames, elapsedNs);
            _hitchLogEffectMs = HitchLog.Ms(hitchPartT0);

            // the slowest single draws by GPU time (SPARKYEDIT_SHADOW_PERF_DRAWS=1): a rotating sample of ~8 draws per pass per frame
            const int cap = 16;
            var mesh = new int[cap]; var pass = new int[cap]; var cls = new int[cap]; var tris = new uint[cap];
            var dns = new ulong[cap]; var dcalls = new ulong[cap]; var dmax = new ulong[cap];
            int top;
            fixed (int* pm = mesh) fixed (int* pp = pass) fixed (int* pcl = cls) fixed (uint* pt = tris)
            fixed (ulong* pnn = dns) fixed (ulong* pcc = dcalls) fixed (ulong* pmx = dmax)
                top = SR_ShadowPerfTopDraws(_handle, cap, pm, pp, pcl, pt, pnn, pcc, pmx);
            if (top > 0)
            {
                var ds = new System.Text.StringBuilder(2048);
                ds.Append("Slowest draws on the GPU (sampled, avg us per sample; a model part id is mesh-2; the sample also holds that draw's state changes):\n");
                for (int i = 0; i < top; i++)
                {
                    string what = cls[i] == 0 ? (mesh[i] == 0 ? "cube" : mesh[i] == 1 ? "sphere" : "built-in " + mesh[i])
                                : (cls[i] == 2 ? "cut out model part " : "model part ") + (mesh[i] - 2);
                    ds.Append("  #").Append(i + 1).Append(' ').Append(what).Append(" | ").Append(pass[i] == 0 ? "depth pre pass" : "colour pass").Append(" | ").Append(tris[i])
                      .Append(" tris | avg ").Append(Us((double)dns[i] / Math.Max(1UL, dcalls[i]))).Append("us | max ").Append(Us(dmax[i])).Append("us | ").Append(dcalls[i]).Append(" samples\n");
                }
                SparkyLogger.Log(ds.ToString().TrimEnd('\n'), $"renderer#{_spId} {(_d3d12 ? "D3D12" : "D3D11")} draws", "ShadowPerformance");
            }
        }
        catch (EntryPointNotFoundException)
        {
            s_shadowPerfEntryPoint = false;
            SparkyLogger.Log("ShadowPerformance log needs a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer).", "Renderer");
        }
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

    public string Name => _vulkan ? "Diligent Vulkan" : _d3d12 ? "Diligent D3D12" : "Diligent D3D11";

    public bool IsInitialized => _handle != IntPtr.Zero;

    public void Initialize(IntPtr hwnd, uint width, uint height) => Initialize(IntPtr.Zero, hwnd, width, height);

    public void Initialize(IntPtr display, IntPtr windowHandle, uint width, uint height)
    {
        Dispose();

        // Decides Vulkan / Direct3D 12 / Direct3D 11 for the whole process the first time
        _vulkan = RenderBackend.IsVulkan;
        _d3d12 = RenderBackend.IsD3D12;

        // Creating a renderer (swap chain, pipelines, the placeholder TLAS) uses the process-wide immediate context: never while another thread draws a frame
        RenderThread.Invoke(() => InitializeLocked(display, windowHandle, width, height));
    }

    private void InitializeLocked(IntPtr display, IntPtr hwnd, uint width, uint height)
    {

        IntPtr handle;
        if (_vulkan)
        {
            handle = SR_CreateVulkanShared(display, hwnd, Math.Max(1u, width), Math.Max(1u, height));
        }
        else if (_d3d12)
        {
            // One process-wide D3D12 device on the decoder's GPU (SR_InitD3D12, done by RenderBackend); this window only adds a swap chain
            handle = SR_CreateD3D12Shared(hwnd, Math.Max(1u, width), Math.Max(1u, height));
        }
        else
        {
            // The decoder owns the device (created with VIDEO_SUPPORT and BGRA_SUPPORT); Diligent attaches to it
            VideoDecoderService decoders = VideoDecoderService.Instance;
            IntPtr device = decoders.D3D11Device;
            if (device == IntPtr.Zero)
                throw new InvalidOperationException($"{Name} could not start: the video decoder is not available ({decoders.LastError ?? "unknown error"})");

            handle = SR_CreateShared(hwnd, Math.Max(1u, width), Math.Max(1u, height), device);
        }
        if (handle == IntPtr.Zero)
        {
            string reason = LastError();
            throw new InvalidOperationException($"{Name} could not start: {(string.IsNullOrWhiteSpace(reason) ? "unknown error" : reason)}");
        }

        _handle = handle;
        _models.Clear();
        _posed.Clear();
        _customWorlds.Clear();
        _textAtlasGen = 0;
        _textAtlasUploaded = 0;
        s_meshSupported = ProbeMeshes(handle);
        s_modelSupported = s_meshSupported && ProbeModels(handle);
        s_particleSupported = s_meshSupported && ProbeParticles(handle);
        s_emitterSupported = s_particleSupported && ProbeEmitters(handle);
        s_pictureEmitterSupported = s_emitterSupported && ProbePictureEmitters(handle);
        s_depthGridSupported = ProbeDepthGrid(handle);
        try
        {
            SparkyLogger.Log(SR_RayTracedShadowsSupported(handle) != 0 ? "Ray traced sun and light (bulb) shadows: ON." : "Ray traced sun and light (bulb) shadows: OFF, nothing casts a shadow (there is no shadow map fallback): " + (Marshal.PtrToStringAnsi(SR_RayTracedShadowsStatus(handle)) ?? "unknown reason"), "Renderer");
        }
        catch (EntryPointNotFoundException)
        {
        }
    }

    private string? _lastRtDecision;
    private byte[]? _lastRtDecisionRaw;
    private bool _rtDecisionUnavailable;

    /// <summary>Debug: logs what the ray traced sun shadow decided (and why) whenever that text changes. Silent with an older SceneRenderer.dll.</summary>
    private void LogRtShadowDecision()
    {
        if (_rtDecisionUnavailable || _handle == IntPtr.Zero)
            return;
        try
        {
            // Called after EVERY frame: compare the native text in place and only make a string when it changed (it used to allocate one per frame)
            IntPtr info = SR_RayTracedShadowsFrameInfo(_handle);
            ReadOnlySpan<byte> raw = info == IntPtr.Zero ? default : System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)info);
            if (_lastRtDecisionRaw != null && raw.SequenceEqual(_lastRtDecisionRaw))
                return;
            _lastRtDecisionRaw = raw.ToArray();
            string text = System.Text.Encoding.Latin1.GetString(raw);
            if (text == _lastRtDecision)
                return;
            _lastRtDecision = text;
            SparkyLogger.Log("Sun shadow: " + text, "Renderer");
        }
        catch (EntryPointNotFoundException)
        {
            _rtDecisionUnavailable = true;
        }
    }

    /// <summary>true when SceneRenderer.dll can draw a picture of the 3D scene as a depth displaced grid (Stage 10, <see cref="RenderItem.DepthGrid"/>).</summary>
    public static bool DepthGridSupported => s_depthGridSupported;

    private static bool ProbeDepthGrid(IntPtr handle)
    {
        try
        {
            if (SR_DepthGridSupported(handle) != 0)
                return true;
            SparkyLogger.Log("Depth meshes are not available (SPARKYEDIT_FX_DEPTHMESH=off or the grid pipeline could not be built): clips with Depth Mesh on are drawn as flat pictures.", "Renderer");
        }
        catch (EntryPointNotFoundException)
        {
            SparkyLogger.Log("Depth meshes need a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer): clips with Depth Mesh on are drawn as flat pictures until then.", "Renderer");
        }
        return false;
    }

    /// <summary>Stage 10: the picture just queued is a depth mesh: hand the renderer its grid (SR_SetLastDrawDepthGrid copies it). Flat quad when there is no grid, the DLL is older or the call refuses.</summary>
    private void MarkDepthGrid(RenderItem item)
    {
        if (item.DepthGrid is not { } g || !s_depthGridSupported || !item.Layer.InScene3D || item.Layer.PadModel != null) // (a padded quad is bigger than the picture: the grid would not fit it)
            return;
        try
        {
            fixed (float* z = g.Z)
            fixed (uint* idx = g.Indices)
                SR_SetLastDrawDepthGrid(_handle, g.Cols, g.Rows, z, g.Z.Length, g.Indices.Length > 0 ? idx : null, g.Indices.Length);
        }
        catch (EntryPointNotFoundException)
        {
            s_depthGridSupported = false;
            SparkyLogger.Log("Depth meshes need a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer).", "Renderer");
        }
    }

    private static bool ProbePictureEmitters(IntPtr handle)
    {
        try
        {
            if (SR_EmitterPicturesSupported(handle) != 0)
                return true;
            SparkyLogger.Log("Picture emitters are not available (SPARKYEDIT_FX_PICTURE_PARTICLES=off or the pipeline could not be built): particles born from a picture are drawn as a box over the picture.", "Renderer");
        }
        catch (EntryPointNotFoundException)
        {
            SparkyLogger.Log("Picture emitters need a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer): particles born from a picture are drawn as a box until then.", "Renderer");
        }
        return false;
    }

    private static bool ProbeEmitters(IntPtr handle)
    {
        try
        {
            if (SR_EmittersSupported(handle) != 0)
                return true;
            SparkyLogger.Log("GPU driven emitters are not available (the emitter pipeline could not be built, see the debug output): 3D particle clouds are simulated on the CPU.", "Renderer");
        }
        catch (EntryPointNotFoundException)
        {
            SparkyLogger.Log("GPU driven emitters need a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer): 3D particle clouds are simulated on the CPU until then.", "Renderer");
        }
        return false;
    }

    private static bool ProbeParticles(IntPtr handle)
    {
        try
        {
            if (SR_ParticleStride() != sizeof(NativeParticle))
            {
                SparkyLogger.Log("SceneRenderer.dll draws particles of another size than this build sends: 3D particle clips stay flat pictures until it is rebuilt (python BuildDlls.py --only renderer).", "Renderer");
                return false;
            }
            if (SR_ParticlesSupported(handle) != 0)
                return true;
            SparkyLogger.Log("GPU particles are not available (the particle pipeline could not be built, see the debug output): 3D particle clips stay flat pictures.", "Renderer");
        }
        catch (EntryPointNotFoundException)
        {
            SparkyLogger.Log("GPU particles need a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer): 3D particle clips stay flat pictures until then.", "Renderer");
        }
        return false;
    }

    private static bool ProbeModels(IntPtr handle)
    {
        try
        {
            if (SR_ModelSupported(handle) != 0)
                return true;
        }
        catch (EntryPointNotFoundException)
        {
            throw new InvalidOperationException("SceneRenderer.dll is older than this build (no imported 3D model support). Close SparkyEdit and run: python BuildDlls.py --only renderer");
        }
        throw new InvalidOperationException("SceneRenderer.dll could not build the imported 3D model pipeline: " + LastError());
    }

    #region GPU particle clouds

    // Same layout as the native SRParticle (16 floats = 64 bytes; the DLL reports its own size, see ProbeParticles)
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeParticle
    {
        public Vector4 PosRadius;     // xyz: world centre, w: radius
        public Vector4 RotAlphaTex;   // x: turn, y: alpha, zw: noise offset
        public Vector4 Color;         // rgb, w unused
        public Vector4 Motion;        // xyz: world velocity (its direction), w: streak length as a multiple of the radius (1 = round puff)
    }

    private NativeParticle[] _cloudScratch = new NativeParticle[1024];

    /// <summary>Queues a 3D cloud: its particles (emitter space) are moved into the world with <paramref name="world"/> (<see cref="RenderLayer.ParticleWorld"/>) and handed to the GPU, which draws them.</summary>
    private void AddCloud(ParticleCloud cloud, Matrix4x4 world, float opacity)
    {
        if (!s_particleSupported || cloud.Count <= 0)
            return;

        int count = Math.Min(cloud.Count, 100000);
        if (_cloudScratch.Length < count)
            _cloudScratch = new NativeParticle[Math.Max(count, _cloudScratch.Length * 2)];

        // A puff is round: its world radius follows the mean scale of the matrix
        float scale = (new Vector3(world.M11, world.M12, world.M13).Length() + new Vector3(world.M21, world.M22, world.M23).Length() + new Vector3(world.M31, world.M32, world.M33).Length()) / 3f;
        for (int i = 0; i < count; i++)
        {
            CloudParticle p = cloud.Particles[i];
            Vector3 w = Vector3.Transform(p.Position, world);
            _cloudScratch[i] = new NativeParticle
            {
                PosRadius = new Vector4(w, p.Radius * scale),
                RotAlphaTex = new Vector4(p.Turn, p.Alpha, p.TexU, p.TexV),
                Color = new Vector4(p.Color, 0f),
                Motion = new Vector4(Vector3.TransformNormal(p.Velocity, world), p.StreakLength),
            };
        }

        fixed (NativeParticle* ptr = _cloudScratch)
            SR_AddParticles(_handle, ptr, count, cloud.SoftnessExponent, cloud.Wispiness, cloud.Additive ? 1 : 0, opacity);
    }

    // Same layout as the native SREmitter: a matrix, four uints and ten float4 = 240 bytes
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeEmitter
    {
        public Matrix4x4 World;
        public uint First, Count, Seed, Shape;
        public Vector4 Time, Emit, Emit2, Air, Axis, Side, Motion, Look, Col0, Col1;
    }

    // Stage 09: same layout as the native SREmitterPicture: six four-value groups = 96 bytes (Size is filled by the renderer)
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeEmitterPicture
    {
        public Vector4 Origin, AxisU, AxisV, Size, Front, Front2;
    }

    /// <summary>Queues a GPU driven 3D emitter: one 240 byte block, nothing per particle (the vertex shader makes every particle, see <see cref="ParticleEmitterGpu"/>). Placed with <paramref name="world"/> (<see cref="RenderLayer.ParticleWorld"/>).</summary>
    private void AddEmitter(ParticleEmitter emitter, Matrix4x4 world, float opacity, RenderItem? item = null)
    {
        if (!s_emitterSupported || emitter.Count == 0)
            return;

        // A puff is round: its world radius follows the mean scale of the matrix
        float scale = (new Vector3(world.M11, world.M12, world.M13).Length() + new Vector3(world.M21, world.M22, world.M23).Length() + new Vector3(world.M31, world.M32, world.M33).Length()) / 3f;
        NativeEmitter native = new()
        {
            World = world,
            First = emitter.First,
            Count = Math.Min(emitter.Count, 500000u),   // (a Picture emitter may be dense, Stage 09; every other emitter stays far below)
            Seed = emitter.Seed,
            Shape = emitter.Shape,
            Time = emitter.Time,
            Emit = emitter.Emit,
            Emit2 = emitter.Emit2,
            Air = emitter.Air,
            Axis = emitter.Axis,
            Side = emitter.Side,
            Motion = emitter.Motion,
            Look = emitter.Look,
            Col0 = emitter.Col0,
            Col1 = new Vector4(emitter.Col1.X, emitter.Col1.Y, emitter.Col1.Z, scale),
        };
        int queued = SR_AddEmitter(_handle, &native, emitter.SoftnessExponent, emitter.Wispiness, emitter.Additive ? 1 : 0, opacity);

        // Stage 09: a Picture emitter (shape 8) gets the source clip's picture; without it (an older DLL, the pictures could not be bound) the renderer draws the same emitter as a box over the picture's rectangle
        if (queued != 0 && emitter.Picture is { } pic && item is { } pictureItem && pictureItem.EmitterPicture is { } color && s_pictureEmitterSupported)
        {
            IntPtr colorTex = ResolveAuxTexture(color);
            if (colorTex != IntPtr.Zero)
            {
                NativeEmitterPicture np = new() { Origin = pic.Origin, AxisU = pic.AxisU, AxisV = pic.AxisV, Size = default, Front = pic.Front, Front2 = pic.Front2 };
                LayerPicture depth = pictureItem.EmitterDepth ?? default;
                IntPtr depthTex = ResolveAuxTexture(depth);
                bool shared = _d3d12 && color.SharedId != 0;
                bool depthShared = _d3d12 && depth.SharedId != 0 && depthTex != IntPtr.Zero;
                try
                {
                    SR_SetLastEmitterPicture(_handle, &np,
                        colorTex, shared ? color.SharedHandle : IntPtr.Zero, shared ? color.SharedId : 0UL, shared ? color.FenceValue : 0UL,
                        depthTex, depthShared ? depth.SharedHandle : IntPtr.Zero, depthShared ? depth.SharedId : 0UL, depthShared ? depth.FenceValue : 0UL,
                        IntPtr.Zero, IntPtr.Zero, 0UL, 0UL);
                }
                catch (EntryPointNotFoundException)
                {
                    s_pictureEmitterSupported = false;
                }
            }
        }
    }

    #endregion

    #region Imported models

    private sealed class NativeModel
    {
        public int[] Parts = [];
        public bool[] Unlit = [];      // per part: ignores the lights (glTF KHR_materials_unlit)
        public float[] Opacity = [];   // per part: 1 = solid, below 1 = a see-through part (water, glass), drawn after the solid ones with this opacity
        public long LastUse;
    }

    private readonly Dictionary<ModelData, NativeModel> _models = new();
    private long _modelFrame;
    // Was 90 frames (1.5 s): a model that left the picture for a moment was freed and uploaded again later, and every free was followed by a Present that stalled 17-100 ms (see the Hitch log).
    // 3D scenes here are small (tens of thousands of triangles), so models stay resident for ~30 s at 60 fps and are freed one at a time.
    private const int ModelKeepFrames = 1800;

    /// <summary><see cref="CreateNativePart"/> result: the part has no usable triangles (nothing was uploaded, nothing to report).</summary>
    private const int NothingToUpload = -2;

    /// <summary>
    /// Uploads one part of a model: the vertices ((position - <paramref name="center"/>) * <paramref name="scale"/>, normal, uv), the triangles and the base colour texture.
    /// Returns the native part id, -1 when the renderer refused it, or <see cref="NothingToUpload"/>. <paramref name="data"/> / <paramref name="indices"/> hand back what was uploaded
    /// (the posed copies of a rigged model keep them to upload the vertices again, see <see cref="ApplyPose"/>).
    /// </summary>
    private int CreateNativePart(ModelPart part, Vector3 center, float scale, out float[]? data, out uint[]? indices)
    {
        data = null;
        indices = null;
        int vertexCount = part.Positions.Length;
        int indexCount = part.Indices.Length - part.Indices.Length % 3;
        if (vertexCount == 0 || indexCount < 3)
            return NothingToUpload;

        uint[] tris = new uint[indexCount];
        for (int k = 0; k < indexCount; k++)
        {
            int v = part.Indices[k];
            if ((uint)v >= (uint)vertexCount)
                return NothingToUpload;
            tris[k] = (uint)v;
        }

        Vector3[] normals = part.Normals is { } given && given.Length == vertexCount ? given : SmoothNormals(part.Positions, tris);
        Vector2[]? uvs = part.Uvs is { } uv && uv.Length == vertexCount ? uv : null;

        float[] verts = new float[vertexCount * 8];
        for (int k = 0; k < vertexCount; k++)
        {
            Vector3 p = (part.Positions[k] - center) * scale;
            Vector3 n = normals[k];
            int o = k * 8;
            verts[o] = p.X;
            verts[o + 1] = p.Y;
            verts[o + 2] = p.Z;
            verts[o + 3] = n.X;
            verts[o + 4] = n.Y;
            verts[o + 5] = n.Z;
            verts[o + 6] = uvs != null ? uvs[k].X : 0f;
            verts[o + 7] = uvs != null ? uvs[k].Y : 0f;
        }

        ModelMaterial material = part.Material;
        ModelTexture? texture = material.Texture;
        if (texture != null && texture.Rgba.Length < texture.Width * texture.Height * 4)
            texture = null;

        Vector4 baseColor = material.BaseColor;
        int id;
        fixed (float* pv = verts)
        fixed (uint* pi = tris)
        fixed (byte* pt = texture?.Rgba)
            id = SR_ModelPartCreate(_handle, pv, vertexCount, pi, indexCount, texture != null ? pt : null, texture?.Width ?? 0, texture?.Height ?? 0,
                (float*)&baseColor, material.AlphaTested ? 1 : 0, material.AlphaCutoff);   // see-through parts are not blended natively: they are drawn with a per draw opacity (AddModel), which every SceneRenderer.dll supports
        if (id >= 0)
        {
            data = verts;
            indices = tris;
        }
        return id >= 0 ? id : -1;
    }

    /// <summary>Uploads the parts of the model once (centred, fitted to a sphere of diameter 1 like the built-in sphere) and returns their native ids.</summary>
    private int[]? EnsureModel(ModelData model, bool raw = false, double budgetMs = double.PositiveInfinity)
    {
        raw |= model.Raw;
        if (_models.TryGetValue(model, out NativeModel? known))
        {
            known.LastUse = _modelFrame;
            return known.Parts;
        }

        // budgetMs (WarmModelStep): stop after the part that used the budget up and return null; the next call continues with the next part (state in _pendingUploads). Always at least one part per call.
        if (!_pendingUploads.TryGetValue(model, out PendingUpload? pending))
            _pendingUploads[model] = pending = new PendingUpload();
        long sliceStart = System.Diagnostics.Stopwatch.GetTimestamp();
        // raw: the vertices are already where the draw's world matrix expects them (the solid of a 3D text), not centred and fitted to a sphere of diameter 1
        float scale = raw ? 1f : model.Radius > 1e-9f ? 0.5f / model.Radius : 1f;
        Vector3 center = raw ? Vector3.Zero : model.Center;
        List<int> ids = pending.Ids;
        List<float> opacities = pending.Opacities;
        List<bool> unlits = pending.Unlits;

        for (int partIndex = pending.NextPart; partIndex < model.Parts.Count; partIndex++)
        {
            if (partIndex > pending.NextPart && HitchLog.Ms(sliceStart) >= budgetMs)
            {
                pending.NextPart = partIndex;
                pending.SpentMs += HitchLog.Ms(sliceStart);
                return null;
            }
            ModelPart part = model.Parts[partIndex];
            int id = CreateNativePart(part, center, scale, out _, out _);
            if (id == NothingToUpload)
                continue;
            ModelMaterial material = part.Material;
            if (id >= 0)
            {
                ids.Add(id);
                opacities.Add(material.SeeThrough ? Math.Clamp(material.Opacity, 0.02f, 1f) : 1f);
                unlits.Add(material.Unlit);
            }
            else
                SparkyLogger.Log("A part of an imported 3D model could not be uploaded to the renderer.", "Renderer");
        }

        _models[model] = new NativeModel { Parts = ids.ToArray(), Opacity = opacities.ToArray(), Unlit = unlits.ToArray(), LastUse = _modelFrame };
        _pendingUploads.Remove(model);
        double uploadMs = pending.SpentMs + HitchLog.Ms(sliceStart);
        if (!raw || uploadMs > 5.0)
            HitchLog.Write("Model upload", $"{ids.Count}/{model.Parts.Count} parts, {model.TriangleCount:N0} triangles, textures [{string.Join(", ", model.Parts.Select(p => p.Material.Texture).Where(t => t != null).Distinct().Select(t => t!.Width + "x" + t.Height))}] uploaded in {uploadMs:F1} ms "
                + (_warmingModel ? "(warm-up, between frames)" : "(FIRST DRAW: this stalled a frame)") + $", {_models.Count} models resident");
        return _models[model].Parts;
    }

    /// <summary>
    /// RENDER THREAD: uploads the model now (vertex buffers, texture, mip chain, ray tracing geometry) instead of on the first frame that draws it, and keeps it
    /// alive for another <see cref="ModelKeepFrames"/> frames. Called ahead of a clip so a scene change does not hitch. Cheap when the model is already resident.
    /// </summary>
    public void WarmModel(ModelData model)
    {
        if (!ModelSupported)
            return;
        _warmingModel = true;
        try { EnsureModel(model); }
        finally { _warmingModel = false; }
    }

    private bool _warmingModel;

    private sealed class PendingUpload
    {
        public readonly List<int> Ids = [];
        public readonly List<float> Opacities = [];
        public readonly List<bool> Unlits = [];
        public int NextPart;
        public double SpentMs;
    }

    private readonly Dictionary<ModelData, PendingUpload> _pendingUploads = new();

    /// <summary>
    /// RENDER THREAD: uploads parts of the model for about <paramref name="budgetMs"/> milliseconds (at least one part; one big texture can exceed it).
    /// True when the model is fully resident, false when another call is needed to finish it.
    /// </summary>
    public bool WarmModelStep(ModelData model, double budgetMs)
    {
        if (!ModelSupported)
            return true;
        _warmingModel = true;
        try { return EnsureModel(model, false, budgetMs) != null; }
        finally { _warmingModel = false; }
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

    // ------------------------------------------------------------------ posed (skinned) models

    /// <summary>
    /// A rigged model drawn out of its rest pose by ONE clip. A native vertex buffer holds one pose, so every posed clip has parts of its own (the shared <see cref="NativeModel"/> keeps the rest pose
    /// for the clips that are not posed). The vertices are skinned on the CPU (<see cref="ModelSkinner"/>) and uploaded with SR_ModelPartUpdate whenever the pose changes.
    /// </summary>
    private sealed class PosedModel
    {
        public ModelData Model = null!;
        public int[] Parts = [];
        public int[] Source = [];          // per native part: its index in Model.Parts
        public float[]?[] Data = [];       // per native part: the uploaded vertex floats (8 per vertex), kept for the parts that have a skin
        public uint[]?[] Indices = [];     // per native part: the triangle list, handed to the first update (the ray traced shadows need it)
        public Vector3[]?[] Pos = [];      // per native part: scratch for the skinned positions
        public Vector3[]?[] Nrm = [];      // per native part: scratch for the skinned normals
        public bool[] Updated = [];
        public float[] Opacity = [];
        public bool[] Unlit = [];
        public SkinWorkspace Work = null!;
        public ModelPose? Applied;
        public bool HasApplied;
        public long LastUse;
    }

    private readonly Dictionary<string, PosedModel> _posed = new(StringComparer.Ordinal);
    private bool _reportedPoseFailure;

    // Every posed clip keeps a full copy of the model on the GPU (vertices and texture): a scene that poses many clips of a big model uses that much more memory
    private const int MaxPosedInstances = 16;

    /// <summary>Identifies the clip a layer belongs to (a clip inside a sequence is its own instance per sequence clip).</summary>
    private static string PoseInstanceKey(RenderLayer layer)
    {
        ResolvedLayer s = layer.Source;
        if (s.Parents is not { Count: > 0 } parents)
            return s.Clip.Id.ToString();
        System.Text.StringBuilder sb = new();
        sb.Append(s.Clip.Id);
        foreach (ParentClip parent in parents)
            sb.Append('/').Append(parent.Clip.Id);
        return sb.ToString();
    }

    /// <summary>The posed copy of <paramref name="model"/> that belongs to the clip of <paramref name="layer"/>, uploaded on first use. Null when the model has no skinned part or nothing could be uploaded.</summary>
    private PosedModel? EnsurePosed(ModelData model, RenderLayer layer)
    {
        if (model.Skeleton is not { Count: > 0 } skeleton)
            return null;

        string key = PoseInstanceKey(layer);
        if (_posed.TryGetValue(key, out PosedModel? known))
        {
            if (ReferenceEquals(known.Model, model))
            {
                known.LastUse = _modelFrame;
                return known;
            }
            ReleasePosed(key, known); // the clip got another model
        }

        bool anySkin = false;
        for (int i = 0; i < model.Parts.Count && !anySkin; i++)
            anySkin = model.Parts[i].Skin != null;
        if (!anySkin)
            return null;

        while (_posed.Count >= MaxPosedInstances)
        {
            string? oldest = null;
            long oldestUse = long.MaxValue;
            foreach (KeyValuePair<string, PosedModel> entry in _posed)
            {
                if (entry.Value.LastUse < oldestUse)
                {
                    oldestUse = entry.Value.LastUse;
                    oldest = entry.Key;
                }
            }
            if (oldest == null)
                break;
            ReleasePosed(oldest, _posed[oldest]);
        }

        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        float scale = model.UnitScale;
        Vector3 center = model.Center;
        List<int> ids = [], sources = [];
        List<float[]?> data = [];
        List<uint[]?> indices = [];
        List<Vector3[]?> pos = [], nrm = [];
        List<float> opacities = [];
        List<bool> unlits = [];

        for (int partIndex = 0; partIndex < model.Parts.Count; partIndex++)
        {
            ModelPart part = model.Parts[partIndex];
            int id = CreateNativePart(part, center, scale, out float[]? uploaded, out uint[]? tris);
            if (id == NothingToUpload)
                continue;
            if (id < 0)
            {
                SparkyLogger.Log("A part of a posed 3D model could not be uploaded to the renderer.", "Renderer");
                continue;
            }

            bool skinned = part.Skin != null;
            ids.Add(id);
            sources.Add(partIndex);
            data.Add(skinned ? uploaded : null);
            indices.Add(skinned ? tris : null);
            pos.Add(skinned ? new Vector3[part.Positions.Length] : null);
            nrm.Add(skinned ? new Vector3[part.Positions.Length] : null);
            opacities.Add(part.Material.SeeThrough ? Math.Clamp(part.Material.Opacity, 0.02f, 1f) : 1f);
            unlits.Add(part.Material.Unlit);
        }

        if (ids.Count == 0)
            return null;

        PosedModel posed = new()
        {
            Model = model,
            Parts = [.. ids],
            Source = [.. sources],
            Data = [.. data],
            Indices = [.. indices],
            Pos = [.. pos],
            Nrm = [.. nrm],
            Updated = new bool[ids.Count],
            Opacity = [.. opacities],
            Unlit = [.. unlits],
            Work = new SkinWorkspace(skeleton),
            LastUse = _modelFrame,
        };
        _posed[key] = posed;
        HitchLog.Write("Posed model upload", $"{ids.Count} parts, {model.TriangleCount:N0} triangles uploaded in {HitchLog.Ms(start):F1} ms for its own pose, {_posed.Count} posed models resident");
        return posed;
    }

    private void ReleasePosed(string key, PosedModel posed)
    {
        foreach (int part in posed.Parts)
            SR_ModelPartRelease(_handle, part);
        _posed.Remove(key);
    }

    /// <summary>Skins every skinned part of the posed copy with <paramref name="pose"/> and uploads the new vertices. Does nothing when the copy already has this pose.</summary>
    private void ApplyPose(PosedModel posed, ModelPose pose)
    {
        if (posed.HasApplied && pose.Equals(posed.Applied))
            return;

        ModelSkeleton skeleton = posed.Model.Skeleton!;
        posed.Work.Update(skeleton, pose);

        for (int k = 0; k < posed.Parts.Length; k++)
        {
            float[]? data = posed.Data[k];
            Vector3[]? positions = posed.Pos[k];
            Vector3[]? normals = posed.Nrm[k];
            ModelPart part = posed.Model.Parts[posed.Source[k]];
            if (part.Skin is not { } skin || data == null || positions == null || normals == null || skin.Skin >= skeleton.Skins.Length)
                continue;

            ModelSkinner.Skin(skin, posed.Work.JointsOf(skin.Skin), positions, normals);

            float scale = posed.Model.UnitScale;
            Vector3 center = posed.Model.Center;
            int vertexCount = Math.Min(positions.Length, data.Length / 8);
            uint[]? tris = posed.Indices[k];
            if (skin.Normals == null && tris != null)
                normals = SmoothNormals(positions, tris); // the file had no normals: they follow the pose too

            for (int v = 0; v < vertexCount; v++)
            {
                Vector3 p = (positions[v] - center) * scale;
                Vector3 n = normals[v];
                int o = v * 8;
                data[o] = p.X;
                data[o + 1] = p.Y;
                data[o + 2] = p.Z;
                data[o + 3] = n.X;
                data[o + 4] = n.Y;
                data[o + 5] = n.Z;
            }

            bool first = !posed.Updated[k];
            int ok;
            try
            {
                fixed (float* pv = data)
                fixed (uint* pi = first ? tris : null)
                    ok = SR_ModelPartUpdate(_handle, posed.Parts[k], pv, vertexCount, first && tris != null ? pi : null, first && tris != null ? tris.Length : 0);
            }
            catch (EntryPointNotFoundException)
            {
                if (!_reportedPoseFailure)
                {
                    _reportedPoseFailure = true;
                    SparkyLogger.Log("Posing 3D models needs a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer): the model is drawn in its rest pose until then.", "Renderer");
                }
                return;
            }

            if (ok != 0)
            {
                posed.Updated[k] = true;
                posed.Indices[k] = null; // only the first update needs the triangles
            }
            else if (!_reportedPoseFailure)
            {
                _reportedPoseFailure = true;
                SparkyLogger.Log("The renderer refused the vertices of a posed 3D model part.", "Renderer");
            }
        }

        posed.Applied = pose;
        posed.HasApplied = true;
    }

    private void AddModel(ModelData model, RenderLayer layer, float* corners, ModelTextureFilter filter)
    {
        // A rigged model that is out of its rest pose is drawn from the clip's own posed copy
        PosedModel? posed = null;
        if (layer.Pose is { } pose && model.Skeleton != null)
        {
            posed = EnsurePosed(model, layer);
            if (posed != null)
                ApplyPose(posed, pose);
        }

        int[]? parts = posed?.Parts ?? EnsureModel(model);
        if (parts == null || parts.Length == 0)
            return;
        NativeModel? native = null;
        if (posed == null)
            _models.TryGetValue(model, out native);
        float[] partOpacity = posed != null ? posed.Opacity : native != null && native.Opacity.Length == parts.Length ? native.Opacity : [];
        bool[] partUnlit = posed != null ? posed.Unlit : native != null && native.Unlit.Length == parts.Length ? native.Unlit : [];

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
                MarkUnlit(layer.Unlit || (partUnlit.Length == parts.Length && partUnlit[k]));
                MarkPbr(layer);
                MarkCrop(layer);
            }
        }
    }

    // ------------------------------------------------------------------ custom worlds (contract output "geometry")

    /// <summary>One mesh part of a custom world as the GPU holds it. Updated in place every frame while its shape (vertex count, triangles, colour) stays the same.</summary>
    private sealed class CustomNativePart
    {
        public int Native;
        public int VertexCount;
        public uint[] Indices = [];
        public Vector4 Color;
        public bool Updated;   // false until the first SR_ModelPartUpdate, which is the one that takes the triangles too (see ApplyPose)
        public long Seen;
    }

    /// <summary>The GPU copy of one custom world clip (a clip inside a sequence is its own instance per sequence clip, see <see cref="PoseInstanceKey"/>).</summary>
    private sealed class CustomWorldInstance
    {
        public readonly Dictionary<uint, CustomNativePart> Parts = new();
        public long LastUse;
    }

    private readonly Dictionary<string, CustomWorldInstance> _customWorlds = new(StringComparer.Ordinal);
    private bool _reportedCustomWorldFailure;

    // Each instance keeps its meshes on the GPU: a scene with many custom worlds uses that much more memory
    private const int MaxCustomWorlds = 16;

    private void ReleaseCustomWorld(string key, CustomWorldInstance instance)
    {
        foreach (CustomNativePart part in instance.Parts.Values)
            SR_ModelPartRelease(_handle, part.Native);
        instance.Parts.Clear();
        _customWorlds.Remove(key);
    }

    private void ReportCustomWorldFailure(string what)
    {
        if (_reportedCustomWorldFailure)
            return;
        _reportedCustomWorldFailure = true;
        SparkyLogger.Log($"A custom world could not be drawn: {what}", "Renderer");
    }

    /// <summary>
    /// Draws the real 3D content a custom world sent for this frame, placed with <see cref="RenderLayer.CustomWorld"/>. Each mesh part keeps one native part per clip: when only its vertices changed they are
    /// re-uploaded in place (SR_ModelPartUpdate, no allocation); when its shape changed it is made again. Parts the world stopped sending are freed. Lit, depth tested and shadowed like any model.
    /// </summary>
    private void AddCustomWorld(CustomWorldFrame world, RenderLayer layer)
    {
        if (layer.CustomWorld is not Matrix4x4 worldMatrix || world.Meshes.Count == 0)
            return;

        string key = PoseInstanceKey(layer);
        if (!_customWorlds.TryGetValue(key, out CustomWorldInstance? instance))
        {
            while (_customWorlds.Count >= MaxCustomWorlds)
            {
                string? oldest = null;
                long oldestUse = long.MaxValue;
                foreach (KeyValuePair<string, CustomWorldInstance> entry in _customWorlds)
                {
                    if (entry.Value.LastUse < oldestUse)
                    {
                        oldestUse = entry.Value.LastUse;
                        oldest = entry.Key;
                    }
                }
                if (oldest == null)
                    break;
                ReleaseCustomWorld(oldest, _customWorlds[oldest]);
            }
            _customWorlds[key] = instance = new CustomWorldInstance();
        }
        instance.LastUse = _modelFrame;

        foreach (CustomMeshPart mesh in world.Meshes)
        {
            instance.Parts.TryGetValue(mesh.Id, out CustomNativePart? native);
            bool sameShape = native != null && native.VertexCount == mesh.VertexCount && native.Color == mesh.BaseColor && native.Indices.AsSpan().SequenceEqual(mesh.Indices);

            if (!sameShape)
            {
                if (native != null)
                {
                    SR_ModelPartRelease(_handle, native.Native);
                    instance.Parts.Remove(mesh.Id);
                }

                Vector4 color = mesh.BaseColor;
                int id;
                fixed (float* pv = mesh.Vertices)
                fixed (uint* pi = mesh.Indices)
                    id = SR_ModelPartCreate(_handle, pv, mesh.VertexCount, pi, mesh.Indices.Length, null, 0, 0, (float*)&color, 0, 0.5f);
                if (id < 0)
                {
                    ReportCustomWorldFailure($"the renderer refused mesh part {mesh.Id} ({mesh.VertexCount:N0} vertices).");
                    continue;
                }
                native = new CustomNativePart { Native = id, VertexCount = mesh.VertexCount, Indices = mesh.Indices, Color = color };
                instance.Parts[mesh.Id] = native;
            }
            else
            {
                uint[]? firstTriangles = native!.Updated ? null : mesh.Indices;
                int ok;
                try
                {
                    fixed (float* pv = mesh.Vertices)
                    fixed (uint* pi = firstTriangles)
                        ok = SR_ModelPartUpdate(_handle, native.Native, pv, mesh.VertexCount, firstTriangles != null ? pi : null, firstTriangles?.Length ?? 0);
                }
                catch (EntryPointNotFoundException)
                {
                    ReportCustomWorldFailure("moving custom geometry needs a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer).");
                    return;
                }
                if (ok != 0)
                    native.Updated = true;
                else
                    ReportCustomWorldFailure($"the renderer refused the vertices of mesh part {mesh.Id}.");
            }
            native!.Seen = _modelFrame;
        }

        // Parts the world stopped sending (a shard that is gone) free their GPU copy
        List<uint>? gone = null;
        foreach (KeyValuePair<uint, CustomNativePart> entry in instance.Parts)
            if (entry.Value.Seen != _modelFrame)
                (gone ??= []).Add(entry.Key);
        if (gone != null)
        {
            foreach (uint id in gone)
            {
                SR_ModelPartRelease(_handle, instance.Parts[id].Native);
                instance.Parts.Remove(id);
            }
        }

        // Solid parts first, then the see-through ones (water, glass): they blend over everything solid that is already drawn
        for (int pass = 0; pass < 2; pass++)
        {
            foreach (CustomMeshPart mesh in world.Meshes)
            {
                if (!instance.Parts.TryGetValue(mesh.Id, out CustomNativePart? native))
                    continue;
                float own = mesh.SeeThrough ? Math.Clamp(mesh.Opacity, 0.02f, 1f) : 1f;
                if ((own < 0.999f) != (pass == 1))
                    continue;
                DrawModelPart(native.Native, worldMatrix, layer.Opacity * own, null, ModelTextureFilter.Smooth);
                MarkUnlit(layer.Unlit || mesh.Unlit);
                MarkCrop(layer);
            }
        }
    }

    /// <summary>Material > Unlit: marks the draw just queued as having no light interaction. An older SceneRenderer.dll lacks the entry point: the object is then lit as before.</summary>
    // ------------------------------------------------------------------ shader transitions

    private readonly HashSet<int> _registeredTransitions = [];

    /// <summary>
    /// The transitions (by <c>TransitionPhase.TransitionId</c>) of this frame whose arriving clip hides the leaving one completely: a picture without its own alpha, full opacity,
    /// that covers the whole canvas. Only then may the leaving clip stay solid underneath; otherwise (a smaller, moved or see-through picture, like a PNG cut-out) it has to
    /// go away by itself, or it would hang around uncovered until the cut and then vanish. Filled at the start of every frame by <see cref="FindCoveringTransitions"/>.
    /// </summary>
    private readonly HashSet<int> _coveringTransitions = [];

    private void FindCoveringTransitions(int canvasWidth, int canvasHeight, IReadOnlyList<RenderItem> items)
    {
        _coveringTransitions.Clear();
        for (int i = 0; i < items.Count; i++)
        {
            RenderLayer layer = items[i].Layer;
            if (layer.InScene3D || layer.Source.Phase is not { Incoming: true, HasPartner: true } phase || phase.Shader?.Shader == null)
                continue;
            if (items[i].Picture.IsEmpty || items[i].Picture.HasAlpha || layer.Opacity < 0.999f)
                continue;
            if (CoversCanvas(layer.Model, canvasWidth, canvasHeight))
                _coveringTransitions.Add(phase.TransitionId);
        }
    }

    /// <summary>True when the layer's picture (the unit quad moved by <paramref name="model"/>, row vectors) covers the four corners of the canvas.</summary>
    private static bool CoversCanvas(Matrix4x4 model, int canvasWidth, int canvasHeight)
    {
        if (canvasWidth <= 0 || canvasHeight <= 0 || !Matrix4x4.Invert(model, out Matrix4x4 inverse))
            return false;

        float halfH = (float)(ScenePolicy.CanvasWorldHeight / 2.0);
        float halfW = halfH * canvasWidth / canvasHeight;
        const float tolerance = 0.5005f; // a hair of slack: a picture that fills the frame exactly must count as covering it
        for (int k = 0; k < 4; k++)
        {
            Vector4 p = Vector4.Transform(new Vector4((k & 1) == 0 ? -halfW : halfW, (k & 2) == 0 ? -halfH : halfH, 0f, 1f), inverse);
            if (Math.Abs(p.W) < 1e-6f)
                return false;
            float x = p.X / p.W, y = p.Y / p.W;
            if (Math.Abs(x) > tolerance || Math.Abs(y) > tolerance)
                return false;
        }
        return true;
    }
    private readonly HashSet<int> _reportedTransitions = [];
    private readonly List<int> _transitionsThisFrame = [];

    /// <summary>
    /// Right after a flat layer was queued: when the layer is inside a shader transition (a .sptrans file, see <c>TransitionLibrary</c>) the renderer draws it with the
    /// transition's pixel shader. The HLSL is handed over the first time the renderer sees the transition; it is compiled on the first draw, not here.
    /// An older SceneRenderer.dll has no such entry point: the layer then plays without the transition until the DLL is rebuilt (python BuildDlls.py --only renderer).
    /// </summary>
    private void MarkTransition(RenderLayer layer)
    {
        if (layer.InScene3D || layer.Source.Phase == null)
            return;

        TransitionPhase phase = layer.Source.Phase.Value;
        TransitionDefinition? def = phase.Shader;
        if (def == null)
            return;

        // Stage 11: a 3D scene transition captures its clip(s) into GPU role targets (PairRT[0/1]) and renders a 3D mini-scene block right after.
        if (def.Mode == TransitionMode.Scene && def.IsScene)
        {
            MarkSceneTransitionRole(layer, phase, def);
            return;
        }

        if (def.Shader == null)
            return;

        // Stage 03: a pair transition (both clips in one shader) is marked with its own export; the layer transition below stays exactly as it was.
        if (def.Mode == TransitionMode.Pair)
        {
            MarkPairTransition(layer, phase, def);
            return;
        }

        if (!s_transitionEntryPoint)
            return;

        try
        {
            RegisterTransition(def);

            float aspect = layer.SourceHeight > 0 ? (float)layer.SourceWidth / layer.SourceHeight : 1f;
            // The look's defaults, with what the user set on this transition (Transition Controls panel) on top. SceneRenderer copies the four floats during the call.
            float* p = stackalloc float[TransitionDefinition.MaxParams];
            for (int i = 0; i < TransitionDefinition.MaxParams; i++)
                p[i] = phase.Settings is { } settings ? settings[i] : def.DefaultParams[i];
            // partner: 0 = alone, 1 = a partner that covers this clip completely, 2 = a partner that does not (the leaving clip then goes away by itself)
            int partner = !phase.HasPartner ? 0 : _coveringTransitions.Contains(phase.TransitionId) ? 1 : 2;
            SR_SetLastDrawTransition(_handle, def.ShaderIndex, (float)phase.Progress, phase.Incoming ? 1 : 0, partner, TransitionLibrary.SeedOf(phase.TransitionId), aspect, p);
            if (def.Params.Count > TransitionDefinition.MaxParams)
                SetTransitionExtras(def, phase);
            _transitionsThisFrame.Add(def.ShaderIndex);
        }
        catch (EntryPointNotFoundException)
        {
            s_transitionEntryPoint = false;
            SparkyLogger.Log("Shader transitions need a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer).", "Renderer");
        }
    }

    /// <summary>
    /// Registers a transition's HLSL the first time it is needed, after uploading the image sets it asks for (Stage 04: the <c>"textures"</c> of its .sptrans, loaded exactly like the sets of an effect). g_FxTex0..7 are part
    /// of the layer layout that every transition pipeline (layer and pair) shares, and the renderer binds the current sets into every binding of it (CreateLayerSrb), so the upload is all a transition needs.
    /// </summary>
    private void RegisterTransition(TransitionDefinition def)
    {
        if (!_registeredTransitions.Add(def.ShaderIndex))
            return;
        foreach (EffectImageSet set in def.ImageSets)
            UploadImageSet(def.Id, set, paperDebug: false);
        SR_RegisterTransitionShader(_handle, def.ShaderIndex, def.Shader!);
    }

    private float _canvasAspect = 1f; // canvas width / height of the frame being queued (a pair shader's t.aspect)

    /// <summary>True when the layer is one clip of a PAIR transition the renderer will draw as a role (a flat layer, the entry point exists).</summary>
    private static bool IsPairLayer(RenderLayer layer) =>
        s_pairEntryPoint && !layer.InScene3D && layer.Source.Phase is { Shader: { Mode: TransitionMode.Pair, Shader: not null } };

    /// <summary>
    /// Stage 03: the draw queued last is one clip of a pair transition. The renderer draws it alone into its own canvas sized texture and, once both clips of the pair (same pair id = the timeline transition's id) are
    /// in, runs the transition's shader over the canvas with both. Head / Tail transitions (only one clip) are marked the same way; the missing side is transparent. An older SceneRenderer.dll has no such entry point:
    /// the clips then play without a transition until the DLL is rebuilt (python BuildDlls.py --only renderer).
    /// </summary>
    private void MarkPairTransition(RenderLayer layer, TransitionPhase phase, TransitionDefinition def)
    {
        if (!s_pairEntryPoint)
            return;

        try
        {
            RegisterTransition(def);

            // The first 16 parameters: the look's defaults with what the user set on this transition on top
            float* p = stackalloc float[16];
            for (int i = 0; i < 16; i++)
                p[i] = 0f;
            int baseCount = Math.Min(16, Math.Max(def.Params.Count, def.DefaultParams.Length));
            for (int i = 0; i < baseCount; i++)
                p[i] = phase.Settings is { } settings ? settings[i] : (i < def.DefaultParams.Length ? def.DefaultParams[i] : 0f);

            // Between: both clips exist. A Head transition (only the arriving clip) or a Tail transition (only the leaving clip) has one side missing.
            int hasFrom = phase.HasPartner || !phase.Incoming ? 1 : 0;
            int hasTo = phase.HasPartner || phase.Incoming ? 1 : 0;
            SR_SetLastDrawPairTransition(_handle, def.ShaderIndex, phase.Incoming ? 1 : 0, phase.TransitionId, (float)phase.Progress, TransitionLibrary.SeedOf(phase.TransitionId),
                (float)phase.Seconds, (float)phase.DurationSeconds, _canvasAspect, hasFrom, hasTo, p);
            if (def.Params.Count > 16)
                SetTransitionExtras(def, phase);
            _transitionsThisFrame.Add(def.ShaderIndex);
        }
        catch (EntryPointNotFoundException)
        {
            s_pairEntryPoint = false;
            SparkyLogger.Log("Pair transitions need a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer).", "Renderer");
        }
    }

    /// <summary>True when the SceneRenderer.dll next to the program takes extended transition parameters AND agrees on how many floats a transition has (<see cref="TransitionDefinition.TotalFloats"/>). Asked once.</summary>
    private static bool TransExtrasSupported
    {
        get
        {
            if (s_transExtrasSupported is { } known)
                return known;
            try
            {
                int native = SR_TransitionFloatLimit();
                s_transExtrasSupported = native == TransitionDefinition.TotalFloats;
                if (!s_transExtrasSupported.Value)
                    SparkyLogger.Log($"SceneRenderer.dll gives a transition {native} floats but the editor packs {TransitionDefinition.TotalFloats}: extended transition parameters are off (rebuild with python BuildDlls.py --only renderer).", "Renderer");
            }
            catch (EntryPointNotFoundException)
            {
                s_transExtrasSupported = false;
                SparkyLogger.Log("Transitions with more than 4 (layer) or 16 (pair) parameters need a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer).", "Renderer");
            }
            return s_transExtrasSupported.Value;
        }
    }

    private void SetTransitionExtras(TransitionDefinition def, TransitionPhase phase)
    {
        if (!TransExtrasSupported)
            return;
        int count = Math.Min(def.Params.Count, TransitionDefinition.TotalFloats);
        float* all = stackalloc float[TransitionDefinition.TotalFloats];
        for (int i = 0; i < count; i++)
            all[i] = phase.Settings is { } s ? s[i] : (i < def.DefaultParams.Length ? def.DefaultParams[i] : 0f);
        SR_SetLastDrawTransitionExtras(_handle, count, all);
    }

    /// <summary>
    /// The order the items are queued in. Identity unless the frame holds a pair transition: the clips of one pair (two or more flat layers, e.g. when one side is a multi-layer sequence)
    /// are then queued back to back (the leaving ones first, then the arriving ones, preserving relative order), at the place of the last layer of the pair,
    /// because the renderer draws them as a unit. Every other item keeps its place relative to the others.
    /// </summary>
    internal static int[] PairDrawOrder(IReadOnlyList<RenderItem> items)
    {
        static bool IsPairItem(RenderItem it) => it.Mesh == null && it.Model == null && it.Cloud == null && it.Emitter == null && it.World == null && (IsPairLayer(it.Layer) || IsSceneTransitionLayer(it.Layer));

        int[] order = new int[items.Count];
        for (int i = 0; i < order.Length; i++)
            order[i] = i;

        Dictionary<int, int>? count = null;
        for (int i = 0; i < items.Count; i++)
        {
            if (IsPairItem(items[i]))
            {
                count ??= [];
                int id = items[i].Layer.Source.Phase!.Value.TransitionId;
                count[id] = count.GetValueOrDefault(id) + 1;
            }
        }
        if (count == null || !count.Values.Any(c => c >= 2))
            return order;

        var result = new List<int>(items.Count);
        var waiting = new Dictionary<int, List<int>>(); // pair id -> collected item indices
        for (int i = 0; i < items.Count; i++)
        {
            bool pair = IsPairItem(items[i]);
            int id = pair ? items[i].Layer.Source.Phase!.Value.TransitionId : 0;
            if (!pair || count.GetValueOrDefault(id) < 2)
            {
                result.Add(i);
                continue;
            }

            if (!waiting.TryGetValue(id, out List<int>? group))
            {
                group = new List<int>(count[id]);
                waiting[id] = group;
            }
            group.Add(i);
            if (group.Count < count[id])
                continue;

            waiting.Remove(id);
            foreach (int idx in group)
            {
                if (!items[idx].Layer.Source.Phase!.Value.Incoming)
                    result.Add(idx);
            }
            foreach (int idx in group)
            {
                if (items[idx].Layer.Source.Phase!.Value.Incoming)
                    result.Add(idx);
            }
        }
        return [.. result];
    }

    /// <summary>The first draw with a transition compiles it: when that failed, say why once (its layers fall back to a cross dissolve).</summary>
    private void ReportTransitionErrors()
    {
        if (_transitionsThisFrame.Count == 0)
            return;

        try
        {
            byte* buffer = stackalloc byte[2048];
            foreach (int index in _transitionsThisFrame)
            {
                if (_reportedTransitions.Contains(index))
                    continue;

                int length = SR_GetTransitionError(_handle, index, buffer, 2048);
                if (length <= 0)
                    continue;

                _reportedTransitions.Add(index);
                TransitionDefinition? failed = TransitionLibrary.Every.FirstOrDefault(d => d.ShaderIndex == index);
                string name = failed?.Name ?? $"#{index}";
                string message = Marshal.PtrToStringUTF8((IntPtr)buffer) ?? string.Empty;
                SparkyLogger.Log($"The shader of the transition '{name}' did not compile, it plays as a cross dissolve:\n{message}", "Renderer");
                if (failed != null)
                    SparkyEdit.Mcp.ShaderDiagnostics.Record("transition", failed.Id, message);
            }
        }
        catch (EntryPointNotFoundException)
        {
            s_transitionEntryPoint = false;
        }
        finally
        {
            _transitionsThisFrame.Clear();
        }
    }

    // ------------------------------------------------------------------ shader effects (Effects panel)

    private readonly HashSet<int> _registeredEffects = [];
    private readonly HashSet<int> _uploadedImageSets = []; // the effect image set slots (EffectImageSets) this renderer already holds on the GPU
    private readonly Dictionary<int, (int Generation, long Bytes)> _imageSetInfo = []; // per uploaded slot: which content (EffectImageSets.Generation) and its GPU size
    private static bool s_imageSetEntryPoint = true;       // SR_SetEffectTextureSet; false with an older SceneRenderer.dll
    private static bool s_imageSetExEntryPoint = true;     // SR_SetEffectTextureSetEx (16 bit float sets, LUTs); false with an older SceneRenderer.dll

    /// <summary>The cap for all image sets on the GPU, in bytes: <c>SPARKYEDIT_FX_TEX_MB</c> (default 256). Sets no effect or transition holds any more are dropped first; a set that still does not fit is refused loudly.</summary>
    private static readonly long s_imageSetBudget = ReadImageSetBudget();

    private static long ReadImageSetBudget()
    {
        string? text = Environment.GetEnvironmentVariable("SPARKYEDIT_FX_TEX_MB");
        return long.TryParse(text, out long mb) && mb > 0 ? mb * 1024 * 1024 : 256L * 1024 * 1024;
    }

    /// <summary>
    /// Registers an effect's HLSL with the renderer the first time it is needed, after loading the image sets it asks for (the "textures" of its .speffect: PNG / .cube files, decoded
    /// and uploaded ONCE as a GPU texture array, see Native/SceneRenderer/Frame/EffectTextures.cpp). A set that cannot be loaded is logged loudly and the effect sees an empty 1x1 set (no fallback look).
    /// </summary>
    private void RegisterEffect(ShaderEffectDefinition def, bool maskSupported)
    {
        if (!_registeredEffects.Add(def.ShaderIndex))
            return;
        bool paper = PaperDebug.Enabled && PaperDebug.IsPaper(def);
        foreach (EffectImageSet set in def.ImageSets)
            UploadImageSet(def.Id, set, paper, def);
        string gpuSource = maskSupported ? def.GpuShader : def.GpuShaderPlain;
        int registered = SR_RegisterEffectShader(_handle, def.ShaderIndex, gpuSource);
        if (registered == 1 && def.IsMultiPass)
            RegisterEffectPasses(def);
        if (paper)
            PaperLogRegistered(def, maskSupported, gpuSource, registered); // Logger group "PaperDebug", stage 4
    }

    private static bool s_multiPassEntryPoint = true; // SR_RegisterEffectPasses (Stage 06); false with an older SceneRenderer.dll: a multi pass effect then fails visibly

    /// <summary>Stage 06: hands the pass table of a multi pass effect to the renderer (right after its source). The renderer checks it again; a refusal shows up as the effect's error (SR_GetEffectError names the pass).</summary>
    private void RegisterEffectPasses(ShaderEffectDefinition def)
    {
        if (!s_multiPassEntryPoint)
        {
            SparkyLogger.Log($"Effect '{def.Id}' has \"passes\" but the SceneRenderer.dll has no SR_RegisterEffectPasses: rebuild it (python BuildDlls.py --only renderer). The effect does not run.", "Effects");
            return;
        }
        var table = new NativePassDesc[def.Passes.Count];
        var owned = new List<IntPtr>();
        try
        {
            for (int i = 0; i < table.Length; i++)
            {
                EffectPass p = def.Passes[i];
                IntPtr name = Marshal.StringToCoTaskMemUTF8(p.Name), entry = Marshal.StringToCoTaskMemUTF8(p.Entry);
                owned.Add(name);
                owned.Add(entry);
                table[i] = new NativePassDesc
                {
                    Name = name,
                    Entry = entry,
                    Scale = p.Scale,
                    Input = p.Input,
                    ExtraCount = p.Extra.Count,
                    Extra0 = p.Extra.Count > 0 ? p.Extra[0] : -1,
                    Extra1 = p.Extra.Count > 1 ? p.Extra[1] : -1,
                    Extra2 = p.Extra.Count > 2 ? p.Extra[2] : -1,
                    Format = p.Packed ? 1 : 0,
                };
            }
            int ok = SR_RegisterEffectPasses(_handle, def.ShaderIndex, table, table.Length);
            if (ok != 1)
                SparkyLogger.Log($"Effect '{def.Id}': the renderer refused the pass table (see the effect's error).", "Effects");
        }
        catch (EntryPointNotFoundException)
        {
            s_multiPassEntryPoint = false;
            SparkyLogger.Log($"Effect '{def.Id}' has \"passes\" but the SceneRenderer.dll has no SR_RegisterEffectPasses: rebuild it (python BuildDlls.py --only renderer). The effect does not run.", "Effects");
        }
        finally
        {
            foreach (IntPtr ptr in owned)
                Marshal.FreeCoTaskMem(ptr);
        }
    }

    /// <summary>Layout shared with SRPassDesc (Native/SceneRenderer/SceneRenderer.h): keep both in step.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct NativePassDesc
    {
        public IntPtr Name;
        public IntPtr Entry;
        public float Scale;
        public int Input;
        public int ExtraCount;
        public int Extra0, Extra1, Extra2;
        public int Format;
    }

    /// <summary>Drops the GPU copy of slots no effect or transition holds any more until <paramref name="needed"/> more bytes fit under the cap. Returns true when they fit.</summary>
    private bool MakeRoomForImageSet(int slot, long needed)
    {
        long used = _imageSetInfo.Where(p => p.Key != slot).Sum(p => p.Value.Bytes);
        if (used + needed <= s_imageSetBudget)
            return true;
        foreach (int free in _imageSetInfo.Keys.Where(k => k != slot && EffectImageSets.IsFree(k)).OrderBy(k => k).ToList())
        {
            try
            {
                SR_SetEffectTextureSet(_handle, free, 0, 0, 0, 0, null, 0); // clears the slot
            }
            catch (EntryPointNotFoundException)
            {
                return false;
            }
            used -= _imageSetInfo[free].Bytes;
            _imageSetInfo.Remove(free);
            _uploadedImageSets.Remove(free);
            SparkyLogger.Log($"Image set slot {free} is not used by any effect or transition any more: dropped from the GPU.", "EffectTextures");
            if (used + needed <= s_imageSetBudget)
                return true;
        }
        return used + needed <= s_imageSetBudget;
    }

    private void UploadImageSet(string ownerId, EffectImageSet set, bool paperDebug, ShaderEffectDefinition? def = null)
    {
        int generation = EffectImageSets.Generation(set.Slot);
        if (_uploadedImageSets.Contains(set.Slot) && _imageSetInfo.TryGetValue(set.Slot, out var held) && held.Generation != generation)
        {
            _uploadedImageSets.Remove(set.Slot); // the slot holds other content now (it went to another set, or its files changed): load it again
            _imageSetInfo.Remove(set.Slot);
        }
        if (EffectImageSets.IsHeldBackBySwitch(set, ownerIsTransition: def == null))
        {
            SparkyLogger.Log($"'{ownerId}': the image set '{set.Name}' is not loaded because SPARKYEDIT_FX_TEX=off (the shader sees an empty set).", "EffectTextures");
            return;
        }
        if (!s_imageSetEntryPoint || _uploadedImageSets.Contains(set.Slot))
        {
            if (paperDebug && def != null)
                PaperLogUpload(def, set, !s_imageSetEntryPoint ? "!! NOT uploaded: the SceneRenderer.dll has no SR_SetEffectTextureSet (or it failed once before)" : "already on the GPU (slot " + set.Slot + "), nothing to do");
            return;
        }
        long uploadStart = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            EffectImagePixels img = EffectImageSets.Load(set);
            long bytes = img.GpuBytes;
            if (!MakeRoomForImageSet(set.Slot, bytes))
                throw new InvalidOperationException($"the image set needs about {bytes / 1048576.0:0.0} MB of GPU memory and the cap for all effect images is {s_imageSetBudget / 1048576} MB (SPARKYEDIT_FX_TEX_MB); lower its maxSize or free other sets");

            int ok;
            fixed (byte* p = img.Pixels)
            {
                if (!s_imageSetExEntryPoint)
                {
                    ok = UploadWithoutEx(img, set, p);
                }
                else
                {
                    try
                    {
                        ok = SR_SetEffectTextureSetEx(_handle, set.Slot, img.Width, img.Height, img.Layers, img.Channels, img.Format, p, set.Srgb ? 1 : 0, img.NoMips ? 1 : 0);
                    }
                    catch (EntryPointNotFoundException)
                    {
                        s_imageSetExEntryPoint = false;
                        ok = UploadWithoutEx(img, set, p);
                    }
                }
            }
            double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - uploadStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            if (paperDebug && def != null)
                PaperLogUpload(def, set, $"SR_SetEffectTextureSet returned {ok} ({(ok != 0 ? "accepted" : "!! REFUSED: " + LastError())}) after {ms:0.0} ms, {img.Layers} layers of {img.Width}x{img.Height}");
            if (ok == 0)
                throw new InvalidOperationException(LastError());
            _uploadedImageSets.Add(set.Slot); // only when it is really on the GPU
            _imageSetInfo[set.Slot] = (generation, bytes);
            long total = _imageSetInfo.Values.Sum(v => v.Bytes);
            string from = set.FullPath.Length > 0 ? set.FullPath : "Resources\\EffectTextures\\" + set.Folder;
            SparkyLogger.Log($"'{ownerId}': image set '{set.Name}' ({set.Kind.ToString().ToLowerInvariant()}) in slot {set.Slot}: {img.Layers} images of {img.Width}x{img.Height}, {img.Channels} channel{(img.Channels == 1 ? "" : "s")}, {(img.Format == 1 ? "16 bit float" : "8 bit")}, about {bytes / 1048576.0:0.0} MB on the GPU, {ms:0} ms, from {from} (all effect images: {total / 1048576.0:0.0} of {s_imageSetBudget / 1048576} MB).", "EffectTextures");
            foreach (string warning in img.Warnings)
                SparkyLogger.Log($"'{ownerId}': image set '{set.Name}': {warning}", "EffectTextures");
        }
        catch (EntryPointNotFoundException)
        {
            s_imageSetEntryPoint = false;
            if (paperDebug && def != null)
                PaperLogUpload(def, set, "!! EntryPointNotFoundException: the SceneRenderer.dll next to the exe is OLD (rebuild: python BuildDlls.py --only renderer). Paper then sees no images.");
            SparkyLogger.Log($"'{ownerId}' needs images, which need a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer).", "Renderer");
        }
        catch (Exception ex)
        {
            if (paperDebug && def != null)
                PaperLogUpload(def, set, $"!! NOT on the GPU: {ex.GetType().Name}: {ex.Message}");
            SparkyLogger.Log($"'{ownerId}': the image set '{set.Name}' could not be loaded: {ex.Message}", "EffectTextures");
        }
    }

    /// <summary>An older SceneRenderer.dll without SR_SetEffectTextureSetEx still holds 8 bit sets with a mip chain; 16 bit and LUT sets need the rebuilt DLL and are refused with a clear message.</summary>
    private int UploadWithoutEx(EffectImagePixels img, EffectImageSet set, byte* pixels)
    {
        if (img.Format != 0 || img.NoMips)
            throw new InvalidOperationException("this kind of image set (hdr or lut) needs a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer)");
        return SR_SetEffectTextureSet(_handle, set.Slot, img.Width, img.Height, img.Layers, img.Channels, pixels, set.Srgb ? 1 : 0);
    }
    private readonly HashSet<int> _reportedEffects = [];
    private readonly List<int> _effectsThisFrame = [];

    /// <summary>What a flat layer carries on top of its picture: its shader transition and its shader effects. Both are marks on the draw queued last.</summary>
    private void MarkFlat(RenderLayer layer)
    {
        MarkTransition(layer);
        MarkEffects(layer);
        MarkBlend(layer);
    }

    /// <summary>
    /// The layer queued last (or the end marker of an isolated 3D object) is mixed with what is under it by the clip's Blend Mode (Opacity effect) instead of plain "over". Normal = nothing is sent.
    /// An older SceneRenderer.dll has no such entry point: the layer is drawn Normal until the DLL is rebuilt (python BuildDlls.py --only renderer).
    /// </summary>
    private void MarkBlend(RenderLayer layer)
    {
        if (layer.BlendMode > 0 && s_blendEntryPoint)
        {
            try
            {
                SR_SetLastDrawBlend(_handle, layer.BlendMode);
            }
            catch (EntryPointNotFoundException)
            {
                s_blendEntryPoint = false;
                SparkyLogger.Log("Blend modes need a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer).", "Renderer");
            }
        }
        if ((layer.MatteRole >= 0 || layer.MatteMode > 0) && s_trackMatteEntryPoint)
        {
            try
            {
                SR_SetLastDrawTrackMatte(_handle, layer.MatteRole, layer.MatteMode);
            }
            catch (EntryPointNotFoundException)
            {
                s_trackMatteEntryPoint = false;
            }
        }
    }

    /// <summary>True when the SceneRenderer.dll next to the program takes extended effect parameters AND agrees on how many floats an effect has (<see cref="ShaderEffectDefinition.TotalFloats"/>). Asked once.</summary>
    private static bool ExtrasSupported
    {
        get
        {
            if (s_extrasSupported is { } known)
                return known;
            try
            {
                int native = SR_EffectFloatLimit();
                s_extrasSupported = native == ShaderEffectDefinition.TotalFloats;
                if (!s_extrasSupported.Value)
                    SparkyLogger.Log($"SceneRenderer.dll gives an effect {native} floats but the editor packs {ShaderEffectDefinition.TotalFloats}: extended effect parameters are off (rebuild with python BuildDlls.py --only renderer).", "Renderer");
            }
            catch (EntryPointNotFoundException)
            {
                s_extrasSupported = false;
                SparkyLogger.Log("Effects with more than 15 parameters need a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer).", "Renderer");
            }
            return s_extrasSupported.Value;
        }
    }

    /// <summary>
    /// True when the SceneRenderer.dll next to the program knows effect masks (it exports SR_SetLastDrawEffectMasks, so it also declares what the mask code of the effect shaders reads). Asked once.
    /// An older DLL gets the effects WITHOUT their mask code (<see cref="ShaderEffectDefinition.GpuShaderPlain"/>): they keep working and the masks do nothing until it is rebuilt.
    /// </summary>
    private static bool MaskSupported
    {
        get
        {
            if (s_maskSupported is { } known)
                return known;
            try
            {
                SR_SetLastDrawEffectMasks(IntPtr.Zero, 0, null, 0, null); // a null renderer: returns at once, only the export matters
                s_maskSupported = true;
            }
            catch (EntryPointNotFoundException)
            {
                s_maskSupported = false;
                SparkyLogger.Log("Effect masks need a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer).", "Renderer");
            }
            return s_maskSupported.Value;
        }
    }

    /// <summary>
    /// Right after a picture layer was queued (a flat 2D layer, or a picture of the 3D scene, for which the renderer uses the depth tested variant of the chain): when its clip carries shader effects
    /// (the Effects panel, see <c>EffectLibrary</c>) the renderer draws it with the pixel shader of its chain of effects (together with its transition, when it is in one; transitions are flat only). The HLSL of an effect is handed over the first time the renderer sees it; the chain is compiled on the first draw, not here.
    /// An older SceneRenderer.dll has no such entry point: the layer is then drawn without its effects until the DLL is rebuilt (python BuildDlls.py --only renderer).
    /// </summary>
    // The item whose draw was just queued (set at the top of each pass of the item loops): MarkEffects reads its depth picture (Stage 05).
    private LayerPicture? _auxDepth;
    private LayerPicture? _auxMatte;
    private TemporalFrames? _auxTime; // Stage 08: the time window of the item being drawn (set next to _auxDepth)

    private void MarkEffects(RenderLayer layer, float aspectOverride = 0f)
    {
        if (!s_effectEntryPoint || layer.ShaderEffects is not { Count: > 0 } effects)
            return;

        try
        {
            bool maskSupported = MaskSupported;
            int count = Math.Min(effects.Count, ShaderEffectDefinition.MaxChain);
            int* ids = stackalloc int[ShaderEffectDefinition.MaxChain];
            float* values = stackalloc float[ShaderEffectDefinition.MaxChain * ShaderEffectDefinition.MaxFloats];
            bool anyExtended = false;
            for (int i = 0; i < count; i++)
            {
                ShaderEffectDefinition def = effects[i].Def;
                RegisterEffect(def, maskSupported);

                ids[i] = def.ShaderIndex;
                for (int k = 0; k < ShaderEffectDefinition.MaxFloats; k++)
                    values[(i * ShaderEffectDefinition.MaxFloats) + k] = effects[i].Values[k];
                _effectsThisFrame.Add(def.ShaderIndex);
                if (effects[i].Values.Length > ShaderEffectDefinition.MaxFloats)
                    anyExtended = true;
            }

            float aspect = aspectOverride > 0f ? aspectOverride : layer.SourceHeight > 0 ? (float)layer.SourceWidth / layer.SourceHeight : 1f;
            SR_SetLastDrawEffects(_handle, count, ids, values, (float)layer.ShaderSeconds, aspect);
            if (anyExtended)
                SetEffectExtras(effects, count);
            MarkAux(effects, count);
            MarkTemporal(layer, effects, count);
            if (maskSupported)
                SetEffectMasks(effects, count);
        }
        catch (EntryPointNotFoundException)
        {
            s_effectEntryPoint = false;
            SparkyEdit.PlaybackPipeline.SceneComposition.TextRasterizer.GpuColour = false; // the text paint effect cannot run: texts go back to their coloured picture
            SparkyLogger.Log("Shader effects need a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer).", "Renderer");
        }
    }

    /// <summary>
    /// Stage 05: the effects just marked carry sparky:depth / sparky:matte: hand the draw its depth picture (decoded by <see cref="LayerDecoder"/> at the colour's source time) and say where the matte comes from.
    /// The matte is the ALPHA of the effect's input picture when the picture has its own alpha or the clip is cut out by a Rotoscope effect; no matte picture exists yet (SAM caches are Stage 05 follow up work).
    /// </summary>
    private IntPtr ResolveAuxTexture(LayerPicture pic)
    {
        if (pic.Texture == IntPtr.Zero)
            return IntPtr.Zero;
        if (!_vulkan || pic.SharedId == 0)
            return pic.Texture;
        if (!s_uploadAuxPixelsEntryPoint || pic.Width <= 0 || pic.Height <= 0)
            return IntPtr.Zero;
        try
        {
            return SR_UploadAuxPixels(_handle, pic.Texture, pic.Width, pic.Height, pic.Layout, pic.SharedId);
        }
        catch (EntryPointNotFoundException)
        {
            s_uploadAuxPixelsEntryPoint = false;
            return IntPtr.Zero;
        }
    }

    private void MarkAux(IReadOnlyList<LayerEffect> effects, int count)
    {
        if (!s_auxEntryPoint)
            return;
        bool depth = false, matte = false, roto = false;
        for (int i = 0; i < count; i++)
        {
            depth |= effects[i].Def.NeedsDepth;
            matte |= effects[i].Def.NeedsMatte;
            roto |= effects[i].Def.DefId == SparkyEdit.RotoPanel.RotoMask.DefId;
        }
        if (!depth && !matte)
            return;

        int flags = 0;
        LayerPicture d = default;
        IntPtr depthTex = IntPtr.Zero;
        if (depth && _auxDepth is { } dp && dp.Texture != IntPtr.Zero)
        {
            depthTex = ResolveAuxTexture(dp);
            if (depthTex != IntPtr.Zero)
            {
                d = dp;
                flags |= 1;
            }
        }
        LayerPicture m = default;
        IntPtr matteTex = IntPtr.Zero;
        if (matte && _auxMatte is { } mp && mp.Texture != IntPtr.Zero)
        {
            matteTex = ResolveAuxTexture(mp);
            if (matteTex != IntPtr.Zero)
            {
                m = mp;
                flags |= 4;
            }
        }
        else if (matte && (roto || _auxHasAlpha))
        {
            flags |= 2;
        }
        if (flags == 0)
            return;
        try
        {
            bool shared = _d3d12 && d.SharedId != 0;
            bool matteShared = _d3d12 && m.SharedId != 0;
            SR_SetLastDrawAux(_handle, flags,
                depthTex, shared ? d.SharedHandle : IntPtr.Zero, shared ? d.SharedId : 0UL, shared ? d.FenceValue : 0UL,
                matteTex, matteShared ? m.SharedHandle : IntPtr.Zero, matteShared ? m.SharedId : 0UL, matteShared ? m.FenceValue : 0UL);
        }
        catch (EntryPointNotFoundException)
        {
            s_auxEntryPoint = false;
            SparkyLogger.Log("Depth and matte for effects need a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer).", "Renderer");
        }
    }

    /// <summary>
    /// Stage 08: the effects just marked carry sparky:time(a, b): hand the draw the clip's source pictures of its window (decoded by <see cref="LayerDecoder"/>). Without a window (a still, a 3D object, an adjustment layer,
    /// SPARKYEDIT_FX_TEMPORAL=off, a frame that could not be decoded) or with an older SceneRenderer.dll nothing is handed over: HasTemporal() = 0 and FetchAt returns the effect's input.
    /// </summary>
    /// <summary>
    /// Persistent frame ring: true when the renderer already holds the picture (clip, key) of a time window from an earlier frame, so the decoder need not produce it again (and the renderer keeps it for the next frame).
    /// Called on the decode thread.
    /// </summary>
    public bool TemporalRingHas(int clipId, long key)
    {
        IntPtr handle = _handle;
        if (!s_temporalRingEntryPoint || handle == IntPtr.Zero)
            return false;
        try
        {
            return SR_TemporalRingHas(handle, clipId, key) != 0;
        }
        catch (EntryPointNotFoundException)
        {
            s_temporalRingEntryPoint = false;
            return false;
        }
    }

    private void MarkTemporal(RenderLayer layer, IReadOnlyList<LayerEffect> effects, int count)
    {
        // (_auxTime is the window of the last picture item: a text, an adjustment layer or an object drawn since has none of its own, so it must belong to THIS layer's clip)
        if (!s_temporalEntryPoint || _auxTime is not { } plan || plan.RingKey != layer.Source.Clip.Id)
            return;
        bool wants = false;
        for (int i = 0; i < count; i++)
            wants |= effects[i].Def.NeedsTime;
        if (!wants || plan.Pictures.Length < 2 || plan.Pictures.Length > 13)
            return;
        try
        {
            int n = plan.Pictures.Length;
            IntPtr* tex = stackalloc IntPtr[13];
            IntPtr* shared = stackalloc IntPtr[13];
            ulong* ids = stackalloc ulong[13];
            ulong* fences = stackalloc ulong[13];
            for (int k = 0; k < n; k++)
            {
                LayerPicture p = plan.Pictures[k];
                if (p.Texture == IntPtr.Zero)
                {
                    tex[k] = IntPtr.Zero;
                    shared[k] = IntPtr.Zero;
                    ids[k] = 0UL;
                    fences[k] = 0UL;
                    continue;
                }
                IntPtr t = ResolveAuxTexture(p);
                if (t == IntPtr.Zero)
                    return;
                bool viaShared = _d3d12 && p.SharedId != 0;
                tex[k] = t;
                shared[k] = viaShared ? p.SharedHandle : IntPtr.Zero;
                ids[k] = viaShared ? p.SharedId : 0UL;
                fences[k] = viaShared ? p.FenceValue : 0UL;
            }
            if (plan.Keys is { } keyArray && keyArray.Length == n && s_temporalRingEntryPoint)
            {
                long* keys = stackalloc long[13];
                for (int k = 0; k < n; k++)
                    keys[k] = keyArray[k];
                try
                {
                    SR_SetLastDrawTemporalRing(_handle, plan.RingKey, n, plan.MinOffset, keys, tex, shared, ids, fences);
                    return;
                }
                catch (EntryPointNotFoundException)
                {
                    s_temporalRingEntryPoint = false; // an older DLL: the host decodes every picture from the next frame on (TemporalRingHas says false)
                    return;
                }
            }
            SR_SetLastDrawTemporal(_handle, n, plan.MinOffset, tex, shared, ids, fences);
        }
        catch (EntryPointNotFoundException)
        {
            s_temporalEntryPoint = false;
            SparkyLogger.Log("Time windows for effects need a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer).", "Renderer");
        }
    }

    private bool _auxHasAlpha; // the picture of the item being drawn has its own alpha (a PNG cut-out, keyed footage)

    /// <summary>
    /// A cube, sphere or imported model that carries shader effects (Motion Blur): the renderer draws it alone into a transparent canvas sized picture and runs the effects on that (SR_BeginIsolate ... SR_EndIsolate).
    /// Call before the object's draws; true = <see cref="EndIsolate"/> must follow them. False (nothing queued) when the object has no effects or the SceneRenderer.dll is older: it is then drawn plain.
    /// </summary>
    private bool BeginIsolate(RenderLayer layer)
    {
        bool hasEffects = s_effectEntryPoint && layer.ShaderEffects is { Count: > 0 };
        bool hasBlend = s_blendEntryPoint && layer.BlendMode > 0; // a blended object is drawn alone too, then mixed with the canvas by its mode
        if (!s_isolateEntryPoint || (!hasEffects && !hasBlend))
            return false;
        try
        {
            return SR_BeginIsolate(_handle) != 0;
        }
        catch (EntryPointNotFoundException)
        {
            s_isolateEntryPoint = false;
            SparkyLogger.Log("Effects and blend modes on 3D objects and particles need a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer).", "Renderer");
            return false;
        }
    }

    /// <summary>
    /// Depth of field and an isolated object with effects: the effects move the object's picture (Handheld, Shake ...), so the renderer does not leave the object's ORIGINAL silhouette in the canvas depth and instead
    /// stamps one depth where the finished picture ends up. This is the canvas depth buffer value of the FRONT of the object's box (the nearest it can be, so the floor under its feet never hides its feet):
    /// depth = 0.9 - 0.1 z / (d - z) for a perspective camera at distance d (the inverse of the depth of field's distance = d - z, see Native Shaders/DofShaders.h).
    /// </summary>
    private void MarkStampDepth(RenderLayer layer)
    {
        if (!s_stampEntryPoint || !layer.PerspectiveCamera || !(layer.PerspectiveDistance > 0.0) || (layer.MeshWorld ?? layer.ParticleWorld) is not Matrix4x4 world)
            return;
        float z = world.M43 + 0.5f * (MathF.Abs(world.M13) + MathF.Abs(world.M23) + MathF.Abs(world.M33)); // centre z + half the box's reach along z (row vectors: z = x M13 + y M23 + z M33 + M43)
        float d = (float)layer.PerspectiveDistance;
        if (!(d - z > 1e-3f) || !float.IsFinite(z))
            return;
        float depth = 0.9f - 0.1f * z / (d - z);
        try
        {
            SR_SetLastDrawDepth(_handle, depth);
        }
        catch (EntryPointNotFoundException)
        {
            s_stampEntryPoint = false;
            SparkyLogger.Log("Depth of field with effects on 3D objects needs a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer).", "Renderer");
        }
    }

    /// <summary>Closes <see cref="BeginIsolate"/>: the effect chain of the object goes on the end marker. The effects see the canvas as their picture, so their aspect is the canvas'.</summary>
    private void EndIsolate(RenderLayer layer, int canvasWidth, int canvasHeight)
    {
        try
        {
            SR_EndIsolate(_handle);
        }
        catch (EntryPointNotFoundException)
        {
            s_isolateEntryPoint = false;
            return;
        }
        MarkEffects(layer, layer.ObjectAspect > 0f ? layer.ObjectAspect : canvasWidth > 0 && canvasHeight > 0 ? (float)canvasWidth / canvasHeight : 1f);
        MarkBlend(layer);
        MarkStampDepth(layer);
    }

    /// <summary>
    /// Hands the renderer the masks of the effects just marked (SR_SetLastDrawEffects): one 16 float header per effect and ONE pool with the vertices of all the Custom masks (each header's
    /// first-vertex slot is filled in here). A mask that does not fit the pool is left off. Nothing is sent when no effect of the chain has a mask.
    /// </summary>
    private void SetEffectMasks(IReadOnlyList<LayerEffect> effects, int count)
    {
        bool any = false;
        for (int i = 0; i < count && !any; i++)
            any = effects[i].Mask != null || effects[i].Data != null;
        if (!any)
            return;

        int headerFloats = EffectMask.HeaderFloats;
        float[] headers = new float[count * headerFloats]; // zeros = no mask
        float[] pool = new float[EffectMask.PoolPoints * 2];
        int used = 0;
        for (int i = 0; i < count; i++)
        {
            // The effect's custom control data goes into the same pool (header slots EffectData.StartSlot / CountSlot); an effect without a mask still gets a header for it
            float[]? data = effects[i].Data;
            if (data != null && data.Length >= 2 && used + (data.Length / 2) <= EffectMask.PoolPoints)
            {
                int dataPoints = data.Length / 2;
                Array.Copy(data, 0, pool, used * 2, dataPoints * 2);
                headers[(i * headerFloats) + EffectData.StartSlot] = used;
                headers[(i * headerFloats) + EffectData.CountSlot] = dataPoints;
                used += dataPoints;
            }

            float[]? mask = effects[i].Mask;
            if (mask == null)
                continue;

            float[]? points = effects[i].MaskPoints;
            if (points != null)
            {
                int vertices = points.Length / 2;
                if (vertices < 3 || used + vertices > EffectMask.PoolPoints)
                    continue; // does not fit: this effect shows over the whole picture
                Array.Copy(points, 0, pool, used * 2, vertices * 2);
                CopyMaskHeader(mask, headers, i * headerFloats);
                headers[(i * headerFloats) + EffectMask.PolyStartSlot] = used;
                used += vertices;
            }
            else
            {
                CopyMaskHeader(mask, headers, i * headerFloats);
            }
        }

        fixed (float* h = headers)
        fixed (float* p = pool)
            SR_SetLastDrawEffectMasks(_handle, count, h, used, p);
    }

    /// <summary>
    /// Hands the renderer the EXTENDED parameters (floats 16..127) of the effects just marked (SR_SetLastDrawEffects): <c>count</c> x <see cref="ShaderEffectDefinition.ExtFloats"/> floats, zeros for an effect that has none.
    /// Only called when at least one effect of the chain has extended parameters, so every other layer sends, stores and uploads nothing extra. Must come right after SR_SetLastDrawEffects (it replaces the chain).
    /// </summary>
    private void SetEffectExtras(IReadOnlyList<LayerEffect> effects, int count)
    {
        if (!ExtrasSupported)
            return; // an older / different SceneRenderer.dll: the extended floats stay zero, the effect still draws
        const int ext = ShaderEffectDefinition.ExtFloats;
        float[] extras = new float[count * ext];
        for (int i = 0; i < count; i++)
        {
            float[] v = effects[i].Values;
            int n = Math.Min(v.Length, ShaderEffectDefinition.TotalFloats) - ShaderEffectDefinition.MaxFloats;
            if (n > 0)
                Array.Copy(v, ShaderEffectDefinition.MaxFloats, extras, i * ext, n);
        }
        fixed (float* e = extras)
            SR_SetLastDrawEffectExtras(_handle, count, e);
    }

    /// <summary>Copies a mask header without touching the two slots that carry the effect's data (see <see cref="EffectData"/>).</summary>
    private static void CopyMaskHeader(float[] mask, float[] headers, int at)
    {
        float start = headers[at + EffectData.StartSlot], count = headers[at + EffectData.CountSlot];
        Array.Copy(mask, 0, headers, at, EffectMask.HeaderFloats);
        headers[at + EffectData.StartSlot] = start;
        headers[at + EffectData.CountSlot] = count;
    }

    /// <summary>The first draw with a chain compiles it: an effect that failed is left out of its clips from then on, so say why, once.</summary>
    private void ReportEffectErrors()
    {
        if (_effectsThisFrame.Count == 0)
            return;

        try
        {
            byte* buffer = stackalloc byte[2048];
            int paperIndex = PaperDebug.Enabled ? (EffectLibrary.FindById(PaperDebug.EffectId)?.ShaderIndex ?? -1) : -1;
            foreach (int index in _effectsThisFrame)
            {
                if (index == paperIndex && !_paperErrorLogged) // Logger group "PaperDebug", stage 5
                {
                    int paperLength = SR_GetEffectError(_handle, index, buffer, 2048);
                    PaperLogCompileState(index, paperLength > 0 ? Marshal.PtrToStringUTF8((IntPtr)buffer) ?? "" : null);
                }
                if (_reportedEffects.Contains(index))
                    continue;

                int length = SR_GetEffectError(_handle, index, buffer, 2048);
                if (length <= 0)
                    continue;

                _reportedEffects.Add(index);
                ShaderEffectDefinition? failed = EffectLibrary.Every.FirstOrDefault(d => d.ShaderIndex == index);
                string name = failed?.Name ?? $"#{index}";
                string message = Marshal.PtrToStringUTF8((IntPtr)buffer) ?? string.Empty;
                SparkyLogger.Log($"The shader of the effect '{name}' did not compile, clips with it are drawn without it:\n{message}", "Renderer");
                if (failed != null)
                    SparkyEdit.Mcp.ShaderDiagnostics.Record("effect", failed.Id, message);
            }
        }
        catch (EntryPointNotFoundException)
        {
            s_effectEntryPoint = false;
        }
        finally
        {
            _effectsThisFrame.Clear();
        }
    }

    private void MarkUnlit(RenderLayer layer)
    {
        MarkUnlit(layer.Unlit);
        MarkCrop(layer);
    }

    /// <summary>Crop on a 3D object: the renderer clips the draw queued last at the cut planes of the object's box (see <see cref="RenderLayer.ObjectCrop"/>). Called for every part of the object.</summary>
    private void MarkCrop(RenderLayer layer)
    {
        if (layer.ObjectCrop is not { Length: 4 } crop || !s_cropEntryPoint)
            return;
        try
        {
            SR_SetLastDrawCrop(_handle, crop[0], crop[1], crop[2], crop[3]);
        }
        catch (EntryPointNotFoundException)
        {
            s_cropEntryPoint = false;
            SparkyLogger.Log("Crop on 3D objects needs a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer).", "Renderer");
        }
    }

    private readonly Dictionary<(string Path, bool Srgb), (DateTime Mtime, int Handle)> _pbrTextures = [];

    private int EnsurePbrTexture(string? path, bool srgb)
    {
        if (string.IsNullOrWhiteSpace(path) || !s_pbrEntryPoint || !System.IO.File.Exists(path))
            return 0;
        DateTime mtime;
        try { mtime = System.IO.File.GetLastWriteTimeUtc(path); }
        catch { return 0; }
        var key = (path, srgb);
        if (_pbrTextures.TryGetValue(key, out var cached))
        {
            if (cached.Mtime == mtime)
                return cached.Handle;
            if (cached.Handle > 0)
            {
                try { SR_DestroyPbrTexture(_handle, cached.Handle); } catch { }
            }
            _pbrTextures.Remove(key);
        }
        try
        {
            using var bmp = SkiaSharp.SKBitmap.Decode(path);
            if (bmp == null)
                return 0;
            using var rgba = bmp.ColorType == SkiaSharp.SKColorType.Rgba8888 ? null : bmp.Copy(SkiaSharp.SKColorType.Rgba8888);
            SkiaSharp.SKBitmap src = rgba ?? bmp;
            if (src.Width <= 0 || src.Height <= 0)
                return 0;
            IntPtr pixels = src.GetPixels();
            if (pixels == IntPtr.Zero)
                return 0;
            int handle = SR_CreatePbrTexture(_handle, src.Width, src.Height, pixels, srgb ? 1 : 0);
            _pbrTextures[key] = (mtime, handle);
            return handle;
        }
        catch (EntryPointNotFoundException)
        {
            s_pbrEntryPoint = false;
            return 0;
        }
        catch
        {
            return 0;
        }
    }

    private void MarkPbr(RenderLayer layer)
    {
        if (layer.Unlit || layer.PbrMaterial is not { } pbr || !s_pbrEntryPoint)
            return;
        try
        {
            int albedoTex = EnsurePbrTexture(pbr.AlbedoMapPath, true);
            int metallicTex = EnsurePbrTexture(pbr.MetallicMapPath, false);
            int roughnessTex = EnsurePbrTexture(pbr.RoughnessMapPath, false);
            int normalTex = EnsurePbrTexture(pbr.NormalMapPath, false);
            int aoTex = EnsurePbrTexture(pbr.AoMapPath, false);
            int emissiveTex = EnsurePbrTexture(pbr.EmissiveMapPath, true);
            int opacityTex = EnsurePbrTexture(pbr.OpacityMapPath, false);
            SR_SetLastDrawPbr(_handle, pbr.BaseR, pbr.BaseG, pbr.BaseB, pbr.Metallic, pbr.Roughness,
                pbr.NormalStrength, pbr.AoStrength, pbr.EmissiveR, pbr.EmissiveG, pbr.EmissiveB, pbr.UvTiling,
                albedoTex, metallicTex, roughnessTex, normalTex, aoTex, emissiveTex, pbr.Opacity, opacityTex);
        }
        catch (EntryPointNotFoundException)
        {
            s_pbrEntryPoint = false;
            SparkyLogger.Log("PBR materials need a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer).", "Renderer");
        }
    }

    private void MarkUnlit(bool unlit)
    {
        if (!unlit || !s_unlitEntryPoint)
            return;
        try
        {
            SR_SetLastDrawUnlit(_handle, 1);
        }
        catch (EntryPointNotFoundException)
        {
            s_unlitEntryPoint = false;
            SparkyLogger.Log("The Unlit material option needs a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer).", "Renderer");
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
        if (_customWorlds.Count > 0 && _modelFrame % 30 == 0)
        {
            string? staleWorld = null;
            foreach (KeyValuePair<string, CustomWorldInstance> entry in _customWorlds)
            {
                if (_modelFrame - entry.Value.LastUse > ModelKeepFrames && (staleWorld == null || entry.Value.LastUse < _customWorlds[staleWorld].LastUse))
                    staleWorld = entry.Key;
            }
            if (staleWorld != null)
                ReleaseCustomWorld(staleWorld, _customWorlds[staleWorld]); // one per sweep, like the models
        }
        if (_posed.Count > 0 && _modelFrame % 30 == 0)
        {
            string? stalePosed = null;
            foreach (KeyValuePair<string, PosedModel> entry in _posed)
            {
                if (_modelFrame - entry.Value.LastUse > ModelKeepFrames && (stalePosed == null || entry.Value.LastUse < _posed[stalePosed].LastUse))
                    stalePosed = entry.Key;
            }
            if (stalePosed != null)
                ReleasePosed(stalePosed, _posed[stalePosed]); // one per sweep, like the shared models
        }
        if (_models.Count == 0 || _modelFrame % 30 != 0)
            return;

        List<ModelData>? stale = null;
        foreach (KeyValuePair<ModelData, NativeModel> entry in _models)
            if (_modelFrame - entry.Value.LastUse > ModelKeepFrames)
                (stale ??= []).Add(entry.Key);
        if (stale == null)
            return;

        // One model per sweep (every 30 frames), the stalest first: freeing many at once is what stalled the next Present
        ModelData oldest = stale[0];
        foreach (ModelData candidate in stale)
            if (_models[candidate].LastUse < _models[oldest].LastUse)
                oldest = candidate;
        stale = [oldest];

        foreach (ModelData model in stale)
        {
            HitchLog.Write("Model evicted", $"{model.TriangleCount:N0} triangles not drawn for {ModelKeepFrames}+ frames, freed (it must be uploaded again if it is drawn later)");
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
            throw new InvalidOperationException($"SceneRenderer.dll could not build the mesh pipeline ({(string.IsNullOrWhiteSpace(reason) ? "unknown reason" : reason)}).");
        }
        catch (EntryPointNotFoundException)
        {
            throw new InvalidOperationException("SceneRenderer.dll is older than this build (no mesh support). Close SparkyEdit and run: python BuildDlls.py --only renderer");
        }
    }

    public void Resize(uint width, uint height)
    {
        if (_handle == IntPtr.Zero || width == 0 || height == 0)
            return;
        long probe = SparkyEdit.Dev.DevProbe.Begin();
        RenderThread.Invoke(() => SR_Resize(_handle, width, height));
        SparkyEdit.Dev.DevProbe.End("viewer.SR_Resize (render thread, waited)", probe);
    }

    /// <summary>
    /// The visible (top-left) part of the swap chain in device pixels; 0 x 0 = all of it. Linux: the viewer presents into an oversized window that its parent clips
    /// (LinuxRenderChild), so a panel resize only changes this and the swap chain is left alone. Render thread (or waits for it); cheap, nothing is recreated.
    /// </summary>
    public void SetOutputSize(uint width, uint height)
    {
        if (_handle == IntPtr.Zero)
            return;
        RenderThread.Invoke(() => SR_SetOutputSize(_handle, width, height));
    }

    public void Render(int canvasWidth, int canvasHeight, IReadOnlyList<RenderItem> items, SceneEnvironment? environment = null)
    {
        long probe = SparkyEdit.Dev.DevProbe.Begin();
        RenderThread.Invoke(() => RenderLocked(canvasWidth, canvasHeight, items, environment));
        SparkyEdit.Dev.DevProbe.End("viewer.render (call incl. wait)", probe);
    }

    private void RenderLocked(int canvasWidth, int canvasHeight, IReadOnlyList<RenderItem> items, SceneEnvironment? environment)
    {
        if (_handle == IntPtr.Zero)
            return;

        // HITCH DIAGNOSTICS: where the time of ONE frame goes on the render thread. When the whole call took more than 20 ms the log line "Slow RenderLocked" (group Hitch) names the section.
        long hitchT0 = System.Diagnostics.Stopwatch.GetTimestamp(), hitchLap = hitchT0;
        double hBegin = 0, hItems = 0, hEnd = 0, hPostEnd = 0, hSubmit = 0, hPerfLog = 0, hRtLog = 0, hSweep = 0;
        double HLap(ref long lap)
        {
            long n = System.Diagnostics.Stopwatch.GetTimestamp();
            double ms = (n - lap) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            lap = n;
            return ms;
        }

        SR_BeginFrame(_handle, canvasWidth, canvasHeight);
        _canvasAspect = canvasHeight > 0 ? (float)canvasWidth / canvasHeight : 1f;
        FindCoveringTransitions(canvasWidth, canvasHeight, items);

        if (s_meshSupported)
            ApplyEnvironment(WithWorldLights(environment ?? SceneEnvironment.Default(ViewportProjection.Orthographic), items));
        hBegin = HLap(ref hitchLap);

        float* corners = stackalloc float[24]; // a corner pin's 8 points, reused by every pinned mesh of the frame

        int[] drawOrder = PairDrawOrder(items); // identity unless a pair or scene transition needs its two clips queued back to back (Stages 03 & 11)
        _pendingSceneActive = false;
        _pendingSceneDef = null;
        _pendingSceneRoleMask = 0;
        for (int drawN = 0; drawN < drawOrder.Length; drawN++)
        {
            int i = drawOrder[drawN];
            if (_pendingSceneActive && !(IsSceneTransitionLayer(items[i].Layer) && items[i].Layer.Source.Phase!.Value.TransitionId == _pendingSceneTransId))
                FlushPendingSceneTransition(environment);
            // An imported glTF model: real, textured geometry, placed like the built-in sphere
            if (items[i].Model is ModelData importedModel)
            {
                if (s_meshSupported && s_modelSupported)
                {
                    bool isolated = BeginIsolate(items[i].Layer);   // Motion Blur on the model: the renderer draws it alone and runs the effect on that
                    AddModel(importedModel, items[i].Layer, corners, items[i].ModelFilter);
                    if (isolated)
                        EndIsolate(items[i].Layer, canvasWidth, canvasHeight);
                }
                continue;
            }

            // A custom world: real geometry its worker sends every frame (contract output "geometry"), no picture
            if (items[i].World is CustomWorldFrame customWorld)
            {
                if (s_meshSupported && s_modelSupported)
                {
                    bool isolated = BeginIsolate(items[i].Layer);   // effects / blend mode on the world: drawn alone, then run through the chain (like a 3D object)
                    AddCustomWorld(customWorld, items[i].Layer);
                    if (isolated)
                        EndIsolate(items[i].Layer, canvasWidth, canvasHeight);
                }
                continue;
            }

            // A GPU driven 3D emitter: one block of numbers, the GPU makes every particle
            if (items[i].Emitter is ParticleEmitter emitter)
            {
                if (items[i].Layer.ParticleWorld is Matrix4x4 emitterWorld)
                {
                    bool isolated = BeginIsolate(items[i].Layer);   // effects / blend mode on the particles: drawn alone, then run through the chain (like a 3D object)
                    AddEmitter(emitter, emitterWorld, items[i].Layer.Opacity, items[i]);
                    if (isolated)
                        EndIsolate(items[i].Layer, canvasWidth, canvasHeight);
                }
                continue;
            }

            // A 3D particle cloud: simulated by the host, drawn by the GPU
            if (items[i].Cloud is ParticleCloud cloud)
            {
                if (items[i].Layer.ParticleWorld is Matrix4x4 cloudWorld)
                {
                    bool isolated = BeginIsolate(items[i].Layer);
                    AddCloud(cloud, cloudWorld, items[i].Layer.Opacity);
                    if (isolated)
                        EndIsolate(items[i].Layer, canvasWidth, canvasHeight);
                }
                continue;
            }

            // A built-in 3D object: real geometry, drawn from its world matrix (no perspective in it: the camera set above is applied by the renderer)
            if (items[i].Mesh is PrimitiveShape shape)
            {
                if (s_meshSupported)
                {
                    bool isolated = BeginIsolate(items[i].Layer);   // Motion Blur on the object: closed by EndIsolate below, after its draw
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
                            MarkUnlit(items[i].Layer);
                            MarkPbr(items[i].Layer);
                            if (isolated)
                                EndIsolate(items[i].Layer, canvasWidth, canvasHeight);
                            continue;
                        }
                        catch (EntryPointNotFoundException)
                        {
                            s_warpEntryPoint = false;
                            SparkyLogger.Log("Corner pin on 3D objects needs a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer).", "Renderer");
                        }
                    }

                    SR_AddMesh(_handle, meshId, (float*)&world, meshOpacity);
                    MarkUnlit(items[i].Layer);
                    MarkPbr(items[i].Layer);
                    if (isolated)
                        EndIsolate(items[i].Layer, canvasWidth, canvasHeight);
                }
                continue;
            }

            // Adjustment layer: no picture. The renderer copies what it has drawn so far (the 3D scene, then the 2D layers below this one: the scene lists them in track order)
            // and draws it back through the layer's effect chain, mixed in by the layer's opacity.
            if (items[i].Layer.Source.Asset is SparkyEdit.AssetPanel.AdjustmentAsset)
            {
                if (s_adjustmentEntryPoint && items[i].Layer.ShaderEffects is { Count: > 0 })
                {
                    try
                    {
                        SR_AddAdjustment(_handle, items[i].Layer.Opacity);
                        MarkEffects(items[i].Layer);
                    }
                    catch (EntryPointNotFoundException)
                    {
                        s_adjustmentEntryPoint = false;
                        SparkyLogger.Log("Adjustment layers need a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer).", "Renderer");
                    }
                }
                continue;
            }

            // GPU text layer: drawn directly from the renderer's GPU glyph atlas and batched quads
            if (items[i].Layer.Source.Asset is SparkyEdit.AssetPanel.TextAsset textAsset)
            {
                // 3D text (3D Depth): the solid goes in BEFORE the front face. The face writes depth for its whole anti aliased fringe, so a wall submitted after it would be rejected
                // behind every fringe pixel (stair stepped gap, background showing through). Wall first: the fringe then blends over the wall's colour and depth.
                DrawTextSolid(items[i].Layer, textAsset);
                DrawTextLayer(i, items[i].Layer, textAsset, forceDepth: false);
                MarkFlat(items[i].Layer);
                continue;
            }

            LayerPicture pic = items[i].Picture;
            _auxDepth = items[i].Depth;
            _auxMatte = items[i].Matte;
            _auxTime = items[i].Temporal;
            _auxHasAlpha = pic.HasAlpha;
            if (pic.IsEmpty)
                continue;

            // Matrix4x4 is 16 floats in M11, M12, ... M44 order: exactly what SR_AddLayerTexture reads (row-major, row-vector convention)
            Matrix4x4 model = items[i].Layer.DrawModel;
            float opacity = items[i].Layer.Opacity;

            // Linux Vulkan: decoded video frame holds CPU pixels (NV12, I420, or BGRA) in pic.Texture (SharedId != 0)
            if (_vulkan && pic.SharedId != 0)
            {
                int flags = (pic.HasAlpha ? 1 : 0) | (items[i].Layer.InScene3D ? 2 | SoftEdgeFlag(items[i].Layer) : 0);
                if (AddVulkanLayer(i, pic, (float*)&model, opacity, flags))
                {
                    MarkFlat(items[i].Layer);
                    MarkDepthGrid(items[i]);
                }
                continue;
            }

            // Direct3D 12: a decoder picture comes in through its shared handle (flags: 1 = own alpha, 2 = picture of the 3D scene, as SR_AddLayerTextureEx)
            if (_d3d12 && pic.SharedId != 0)
            {
                SR_AddLayerSharedEx(_handle, i, pic.SharedHandle, pic.SharedId, pic.FenceValue, (float*)&model, opacity,
                    (pic.HasAlpha ? 1 : 0) | (items[i].Layer.InScene3D ? 2 | SoftEdgeFlag(items[i].Layer) : 0));
                MarkFlat(items[i].Layer);
                MarkDepthGrid(items[i]); // Stage 10: a depth mesh (only for a picture of the 3D scene)
                continue;
            }

            // A picture of the 3D scene (a video / image clip switched to 3D) is depth tested against the meshes: SR_AddLayerTextureEx (flag 2).
            // An older DLL has no such entry point: it is painted in distance order instead, which cannot make it cut into a mesh (rebuild the DLL).
            if (items[i].Layer.InScene3D && s_layerExEntryPoint)
            {
                try
                {
                    SR_AddLayerTextureEx(_handle, i, pic.Texture, (float*)&model, opacity, (pic.HasAlpha ? 1 : 0) | 2 | SoftEdgeFlag(items[i].Layer));
                    MarkEffects(items[i].Layer); // the Effects panel's shaders (a generator, a colour effect ...) work on a picture of the 3D scene too
                    MarkBlend(items[i].Layer);
                    MarkDepthGrid(items[i]); // Stage 10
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
                    MarkFlat(items[i].Layer);
                    continue;
                }
                catch (EntryPointNotFoundException)
                {
                    s_alphaEntryPoint = false;
                }
            }

            SR_AddLayerTexture(_handle, i, pic.Texture, (float*)&model, opacity);
            MarkFlat(items[i].Layer);
        }

        FlushPendingSceneTransition(environment);
        hItems = HLap(ref hitchLap);
        SR_EndFrame(_handle);
        hEnd = HLap(ref hitchLap);
        LogFrameDiag(items, "2D frame");
        LogPaperFrame(items, "2D frame");
        ReportTransitionErrors();
        ReportEffectErrors();
        PollPipelines();
        hPostEnd = HLap(ref hitchLap);
        RenderBackend.NotifyFrameSubmitted();   // D3D12: the decoder may reuse a picture once the GPU got past this frame
        hSubmit = HLap(ref hitchLap);
        LogShadowPerf();
        hPerfLog = HLap(ref hitchLap);
        LogRtShadowDecision();
        hRtLog = HLap(ref hitchLap);
        SweepModels();
        hSweep = HLap(ref hitchLap);

        double hTotal = (hitchLap - hitchT0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        if (hTotal > 20.0 && HitchLog.Enabled)
        {
            string nat = TryGetFrameStats(out FrameStats hs)
                ? $"; native CPU: shadow setup {hs.ShadowMs:F1}, canvas pass {hs.CanvasMs:F1}, overlay {hs.OverlayMs:F1}, Present {hs.PresentMs:F1}, GPU wait {hs.WaitMs:F1}, SR_EndFrame total {hs.TotalMs:F1}, {hs.Draws} draws"
                  + (hs.GpuState == 2 ? $"; GPU (a few frames ago): TLAS {hs.GpuShadowMs:F2}, scene {hs.GpuSceneMs:F2}, blit {hs.GpuBlitMs:F2}, total {hs.GpuTotalMs:F2} ms" : "; GPU timing not available")
                : "";
            HitchLog.Write("Slow RenderLocked",
                $"total {hTotal:F1} ms = begin/environment {hBegin:F1} + add items {hItems:F1} + SR_EndFrame {hEnd:F1} + error reports/pipelines {hPostEnd:F1} + NotifyFrameSubmitted {hSubmit:F1} "
                + $"+ LogShadowPerf {hPerfLog:F1} (of it: shadow perf tree {_hitchLogPerfMs:F1}, shadow cost {_hitchLogCostMs:F1}, effect perf {_hitchLogEffectMs:F1}) + LogRtShadowDecision {hRtLog:F1} + SweepModels {hSweep:F1}; {items.Count} items{nat}");
        }
    }

    // HITCH DIAGNOSTICS: how long the once-per-second report builders took in the frame that ran them (read by the "Slow RenderLocked" line above)
    private double _hitchLogPerfMs, _hitchLogCostMs, _hitchLogEffectMs;

    #region Scene view (free camera, see SR_SetViewCamera)

    /// <summary>
    /// Culling distance of the Scene Viewer's camera (world units, 0 = off): meshes, models and shadow casters entirely farther than this from the eye are not drawn
    /// (the host also uses it as the far clip plane). An older SceneRenderer.dll just draws everything.
    /// </summary>
    public void SetSurroundColor(float r, float g, float b)
    {
        if (_handle == IntPtr.Zero || !s_surroundEntryPoint)
            return;
        try
        {
            SR_SetSurroundColor(_handle, r, g, b);
        }
        catch (EntryPointNotFoundException)
        {
            s_surroundEntryPoint = false;
        }
    }

    public void SetViewPresentInterval(int interval)
    {
        if (_handle == IntPtr.Zero || !s_presentIntervalEntryPoint)
            return;
        try
        {
            SR_SetViewPresentInterval(_handle, interval);
        }
        catch (EntryPointNotFoundException)
        {
            s_presentIntervalEntryPoint = false;
            SparkyLogger.Log("The uncapped frame rate needs a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer). Or set SPARKYEDIT_VIEW_PRESENT_INTERVAL=0 before starting.", "Renderer");
        }
    }

    private static bool s_drawWhilePresentingEntryPoint = true; // SR_SetViewDrawWhilePresenting; false with an older SceneRenderer.dll

    /// <summary>Scene Viewer, uncapped: keep drawing while the last Present is still running (render the scene, skip the blit + Present) so the draw rate is not tied to the refresh rate.</summary>
    public void SetViewDrawWhilePresenting(bool on)
    {
        if (_handle == IntPtr.Zero || !s_drawWhilePresentingEntryPoint)
            return;
        try
        {
            SR_SetViewDrawWhilePresenting(_handle, on ? 1 : 0);
        }
        catch (EntryPointNotFoundException)
        {
            s_drawWhilePresentingEntryPoint = false;
        }
    }

    private static bool s_presentBusyEntryPoint = true; // SR_PresentBusy: an older SceneRenderer.dll presents synchronously, there is nothing to wait for

    /// <summary>True while the Scene Viewer's last Present is still running on the presenter thread (the next draw would be skipped).</summary>
    public bool PresentBusy()
    {
        if (_handle == IntPtr.Zero || !s_presentBusyEntryPoint)
            return false;
        try
        {
            return SR_PresentBusy(_handle) != 0;
        }
        catch (EntryPointNotFoundException)
        {
            s_presentBusyEntryPoint = false;
            return false;
        }
    }

    /// <summary>True while <see cref="SetOffscreen"/> is on (render thread): a nested draw (a project clip's inner frame) puts it back to what it was.</summary>
    public bool IsOffscreen { get; private set; }

    private static bool s_offscreenEntryPoint = true; // SR_SetOffscreen: an older SceneRenderer.dll has none (a background read then shows its frame in the window for a moment, as before)

    /// <summary>
    /// While on, the frames drawn only fill the canvas (and can be read back with <see cref="TryReadCanvas"/>): nothing is blitted to the window or presented, so the viewer keeps showing the picture
    /// it showed. Track reads other moments of the video this way. Call it under the render lock and switch it off again. False with an older SceneRenderer.dll (python BuildDlls.py --only renderer).
    /// </summary>
    public bool SetOffscreen(bool on)
    {
        if (_handle == IntPtr.Zero || !s_offscreenEntryPoint)
            return false;
        try
        {
            SR_SetOffscreen(_handle, on ? 1 : 0);
            IsOffscreen = on;
            return true;
        }
        catch (EntryPointNotFoundException)
        {
            s_offscreenEntryPoint = false;
            return false;
        }
    }

    /// <summary>
    /// Pipelined offscreen mode (SR_SetOffscreen(2)): skips window blit/Present AND skips Ctx->WaitForIdle(), letting async readback fences throttle the GPU queue.
    /// </summary>
    public bool SetOffscreenPipelined(bool on)
    {
        if (_handle == IntPtr.Zero || !s_offscreenEntryPoint)
            return false;
        try
        {
            SR_SetOffscreen(_handle, on ? 2 : 0);
            IsOffscreen = on;
            return true;
        }
        catch (EntryPointNotFoundException)
        {
            s_offscreenEntryPoint = false;
            return false;
        }
    }

    private static bool s_finalQualityEntryPoint = true; // SR_SetFinalQuality: an older SceneRenderer.dll has none (the multi pass effect chain then sizes its passes for the preview while exporting)

    /// <summary>
    /// Export: while on, the effect passes run at the source's own size and never lowers them; off = preview (pass size follows the layer's size on the canvas).
    /// Call it under the render lock around the exported frame and switch it off again. False with an older SceneRenderer.dll (python BuildDlls.py --only renderer).
    /// </summary>
    public bool SetFinalQuality(bool on)
    {
        if (_handle == IntPtr.Zero || !s_finalQualityEntryPoint)
            return false;
        try
        {
            SR_SetFinalQuality(_handle, on ? 1 : 0);
            return true;
        }
        catch (EntryPointNotFoundException)
        {
            s_finalQualityEntryPoint = false;
            return false;
        }
    }

    private static bool s_asyncPipelinesEntryPoint = true; // SR_SetAsyncPipelines / SR_PollPipelines (Stage 8): an older SceneRenderer.dll compiles every effect pipeline on the render thread

    /// <summary>
    /// Raised on the render thread, right after a frame, when effect pipelines that were compiling in the background have finished (ready or failed). A frame drawn WITHOUT an effect while its
    /// pipeline compiled has to be drawn again: a paused viewer would keep the old picture otherwise. The camera viewer forgets its picture signature on it, the next tick draws again.
    /// </summary>
    public static event Action? PipelinesReady;

    /// <summary>
    /// The pipelines of a new effect combination compile on worker threads; a clip is drawn without those effects until they are ready (never with a slower shader, never by stopping the frame).
    /// Only the viewer's renderer asks for it: the export always compiles on the spot and waits. False with an older SceneRenderer.dll.
    /// </summary>
    public bool SetAsyncPipelines(bool on)
    {
        if (_handle == IntPtr.Zero || !s_asyncPipelinesEntryPoint)
            return false;
        try
        {
            SR_SetAsyncPipelines(_handle, on ? 1 : 0);
            return true;
        }
        catch (EntryPointNotFoundException)
        {
            s_asyncPipelinesEntryPoint = false;
            return false;
        }
    }

    private static bool s_pendingEntryPoint = true; // SR_PendingPipelines: an older SceneRenderer.dll has none (then a paused viewer is only redrawn by the next frame, as before)
    private System.Threading.Timer? _idlePoll;
    private int _idlePollRunning; // 0 / 1: a poll is queued on the render thread

    /// <summary>
    /// After each frame (and, while pipelines are still compiling, every 100 ms with NO frame): did effect pipelines finish compiling? Then <see cref="PipelinesReady"/> fires.
    /// The idle polling matters for a PAUSED viewer: it renders no frames, and the native "did it finish" check used to run only inside a frame, so the picture that was drawn without the new
    /// effects stayed on screen until something else (toggling an effect, scrubbing) forced a redraw. Runs on the render thread. Never throws.
    /// </summary>
    private void PollPipelines()
    {
        if (_handle == IntPtr.Zero || !s_asyncPipelinesEntryPoint)
            return;
        try
        {
            if (SR_PollPipelines(_handle) > 0)
                PipelinesReady?.Invoke();
            UpdateIdlePoll();
        }
        catch (EntryPointNotFoundException)
        {
            s_asyncPipelinesEntryPoint = false;
        }
        catch (Exception ex)
        {
            SparkyLogger.Log("pipeline poll failed: " + ex.Message, "info", "EffectPerformance");
        }
    }

    /// <summary>Starts the 100 ms idle poll while a pipeline is compiling, stops it when none is left.</summary>
    private void UpdateIdlePoll()
    {
        int pending = 0;
        if (s_pendingEntryPoint)
        {
            try { pending = SR_PendingPipelines(_handle); }
            catch (EntryPointNotFoundException) { s_pendingEntryPoint = false; }
        }
        if (pending > 0)
        {
            _idlePoll ??= new System.Threading.Timer(_ =>
            {
                if (System.Threading.Interlocked.Exchange(ref _idlePollRunning, 1) == 1)
                    return; // the previous poll has not run yet
                RenderThread.Post(() =>
                {
                    System.Threading.Interlocked.Exchange(ref _idlePollRunning, 0);
                    PollPipelines();
                }, urgent: false);
            }, null, 100, 100);
        }
        else if (_idlePoll != null)
        {
            _idlePoll.Dispose();
            _idlePoll = null;
        }
    }

    private static bool s_asyncPresentEntryPoint = true; // SR_SetAsyncPresent / SR_WaitPresentIdle: an older SceneRenderer.dll presents synchronously (nothing changes)

    /// <summary>
    /// Camera viewer: the frames drawn from now on are presented on the renderer's presenter thread instead of inside the render lock. Call it under the render lock, around the preview
    /// worker's own frame, and switch it off again after it. False with an older SceneRenderer.dll (python BuildDlls.py --only renderer): the frame is presented synchronously as before.
    /// </summary>
    public bool SetAsyncPresent(bool on)
    {
        if (_handle == IntPtr.Zero || !s_asyncPresentEntryPoint)
            return false;
        try
        {
            SR_SetAsyncPresent(_handle, on ? 1 : 0);
            return true;
        }
        catch (EntryPointNotFoundException)
        {
            s_asyncPresentEntryPoint = false;
            return false;
        }
    }

    /// <summary>
    /// Waits (at most <paramref name="maxMs"/>) until the last asynchronous Present has finished. Takes NO render lock: the caller must keep the renderer alive meanwhile
    /// (VideoSurface.WaitPresentIdle does). True = idle (or nothing to wait for).
    /// </summary>
    public bool WaitPresentIdle(int maxMs)
    {
        if (_handle == IntPtr.Zero || !s_asyncPresentEntryPoint)
            return true;
        try
        {
            return SR_WaitPresentIdle(_handle, maxMs) != 0;
        }
        catch (EntryPointNotFoundException)
        {
            s_asyncPresentEntryPoint = false;
            return true;
        }
    }

    /// <summary>Presenter thread diagnostics since the last call (see SR_AsyncPresentDiag): wake-up delay, overlap with the other renderer's Present, duration buckets. Zeros with an older DLL.</summary>
    public void TakeAsyncPresentDiag(double[] v24)
    {
        Array.Clear(v24);
        if (_handle == IntPtr.Zero || !s_asyncPresentEntryPoint)
            return;
        try
        {
            SR_AsyncPresentDiag(_handle, v24);
        }
        catch (EntryPointNotFoundException)
        {
        }
    }

    /// <summary>The Scene Viewer's presenter thread: Presents finished since the last call, their total and worst duration in ms (lock probe). Zeros with an older DLL.</summary>
    public void TakeAsyncPresentStats(out double sumMs, out double maxMs, out int count)
    {
        sumMs = maxMs = 0;
        count = 0;
        if (_handle == IntPtr.Zero || !s_presentBusyEntryPoint)
            return;
        try
        {
            SR_AsyncPresentStats(_handle, out sumMs, out maxMs, out count);
        }
        catch (EntryPointNotFoundException)
        {
        }
    }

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
            ApplyEnvironment(WithWorldLights(environment ?? SceneEnvironment.Default(ViewportProjection.Orthographic), items));

        float* corners = stackalloc float[24];
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i].Model is ModelData importedModel)
            {
                if (s_meshSupported && s_modelSupported)
                    AddModel(importedModel, items[i].Layer, corners, items[i].ModelFilter);
                continue;
            }

            if (items[i].World is CustomWorldFrame customWorld)
            {
                if (s_meshSupported && s_modelSupported)
                    AddCustomWorld(customWorld, items[i].Layer);
                continue;
            }

            if (items[i].Emitter is ParticleEmitter emitter)
            {
                if (items[i].Layer.ParticleWorld is Matrix4x4 emitterWorld)
                    AddEmitter(emitter, emitterWorld, items[i].Layer.Opacity, items[i]);
                continue;
            }

            if (items[i].Cloud is ParticleCloud cloud)
            {
                if (items[i].Layer.ParticleWorld is Matrix4x4 cloudWorld)
                    AddCloud(cloud, cloudWorld, items[i].Layer.Opacity);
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
                    MarkUnlit(items[i].Layer);
                    MarkPbr(items[i].Layer);
                    continue;
                }
                SR_AddMesh(_handle, meshId, (float*)&world, meshOpacity);
                MarkUnlit(items[i].Layer);
                MarkPbr(items[i].Layer);
                continue;
            }

            if (items[i].Layer.Source.Asset is SparkyEdit.AssetPanel.TextAsset textAsset)
            {
                DrawTextSolid(items[i].Layer, textAsset); // solid first, see the 2D path above
                DrawTextLayer(i, items[i].Layer, textAsset, forceDepth: true);
                MarkEffects(items[i].Layer); // a text is a quad of the scene too: its effects show in the scene view
                continue;
            }

            LayerPicture pic = items[i].Picture;
            _auxDepth = items[i].Depth;
            _auxMatte = items[i].Matte;
            _auxTime = items[i].Temporal;
            _auxHasAlpha = pic.HasAlpha;
            if (pic.IsEmpty)
                continue;
            Matrix4x4 model = items[i].Layer.DrawModel;
            if (_vulkan && pic.SharedId != 0)
            {
                int flags = (pic.HasAlpha ? 1 : 0) | 2 | SoftEdgeFlag(items[i].Layer);
                if (AddVulkanLayer(i, pic, (float*)&model, items[i].Layer.Opacity, flags))
                {
                    MarkEffects(items[i].Layer);
                    MarkDepthGrid(items[i]);
                }
                continue;
            }
            if (_d3d12 && pic.SharedId != 0)
            {
                SR_AddLayerSharedEx(_handle, i, pic.SharedHandle, pic.SharedId, pic.FenceValue, (float*)&model, items[i].Layer.Opacity, (pic.HasAlpha ? 1 : 0) | 2 | SoftEdgeFlag(items[i].Layer));
                MarkEffects(items[i].Layer);
                MarkDepthGrid(items[i]); // Stage 10: the scene view shows the depth mesh too
                continue;
            }
            SR_AddLayerTextureEx(_handle, i, pic.Texture, (float*)&model, items[i].Layer.Opacity, (pic.HasAlpha ? 1 : 0) | 2 | SoftEdgeFlag(items[i].Layer));
            MarkEffects(items[i].Layer); // the scene view draws every picture depth tested: the effects (a patterned quad) show there as well
            MarkDepthGrid(items[i]); // Stage 10
        }

        SR_EndFrame(_handle);
        LogFrameDiag(items, "scene view");
        LogPaperFrame(items, "scene view");
        ReportEffectErrors();
        PollPipelines();
        RenderBackend.NotifyFrameSubmitted();   // D3D12: the decoder may reuse a picture once the GPU got past this frame
        LogShadowPerf();
        LogRtShadowDecision();
        SweepModels();
    }

    #endregion

    /// <summary>The camera clip's depth of field (blur of what is nearer / farther than the focus plane). An older SceneRenderer.dll has no such entry point: the picture is then simply sharp.</summary>
    private void ApplyDepthOfField(SceneEnvironment environment)
    {
        if (!s_dofEntryPoint)
            return;
        SceneDepthOfField dof = environment.DepthOfField;
        try
        {
            SR_SetDepthOfField(_handle, dof.IsActive ? 1 : 0, (float)dof.FocusDistance, (float)dof.Amount);
        }
        catch (EntryPointNotFoundException)
        {
            s_dofEntryPoint = false;
            if (dof.IsActive)
                SparkyLogger.Log("Depth of field needs a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer).", "Renderer");
        }
    }

    /// <summary>
    /// The Sky clip: the procedural sky behind everything and the fog / rain / snow over the 3D scene (see <see cref="SceneSky.Pack"/> for the numbers). No sky = the plain clear colour of before. An older
    /// SceneRenderer.dll has no such entry point: the background is then simply the flat colour.
    /// </summary>
    private void ApplySky(SceneEnvironment environment)
    {
        if (!s_skyEntryPoint)
            return;
        SceneSky? sky = environment.Sky;
        try
        {
            if (sky == null)
            {
                SR_SetSky(_handle, 0, null, 0);
                return;
            }
            float* packed = stackalloc float[SceneSky.PackedFloats];
            sky.Pack(new Span<float>(packed, SceneSky.PackedFloats));
            SR_SetSky(_handle, 1, packed, SceneSky.PackedFloats);
        }
        catch (EntryPointNotFoundException)
        {
            s_skyEntryPoint = false;
            if (sky != null)
                SparkyLogger.Log("The Sky clip needs a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer).", "Renderer");
        }
    }

    /// <summary>
    /// The scene's own lights plus the lights custom worlds carry (a flash of a pop, a fire glow). A world's lights are in its own space, so each is moved by the clip's world matrix:
    /// a bulb's position and range follow the clip's Position / Scale, a sun's direction follows its Rotation. The native renderer takes 8 lights; the scene's come first and the worlds fill what is left.
    /// </summary>
    private static SceneEnvironment WithWorldLights(SceneEnvironment environment, IReadOnlyList<RenderItem> items)
    {
        List<SceneLight>? merged = null;
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i].World is not { Lights.Count: > 0 } world || items[i].Layer.CustomWorld is not Matrix4x4 m)
                continue;

            float scale = Vector3.TransformNormal(Vector3.UnitX, m).Length();
            foreach (SceneLight light in world.Lights)
            {
                if ((merged?.Count ?? environment.Lights.Count) >= 8)
                    return merged == null ? environment : environment with { Lights = merged };
                merged ??= [.. environment.Lights];

                if (light.Type == SceneLightType.Point)
                    merged.Add(light with { Vector = Vector3.Transform(light.Vector, m), Range = light.Range * scale });
                else
                {
                    Vector3 dir = Vector3.TransformNormal(light.Vector, m);
                    merged.Add(light with { Vector = dir.LengthSquared() > 1e-12f ? Vector3.Normalize(dir) : light.Vector });
                }
            }
        }
        return merged == null ? environment : environment with { Lights = merged };
    }

    private void ApplyEnvironment(SceneEnvironment environment)
    {
        SR_SetCamera(_handle, environment.CameraDistance);
        ApplySky(environment);
        ApplyDepthOfField(environment);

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

        ApplyRtShadowQuality();
        ApplyShadowTypes();
        ApplyBulbShadows();
        ApplyContactHardening();

        // Shadows: an older SceneRenderer.dll has no such entry point, the scene is then simply lit without them until the DLL is rebuilt
        if (s_shadowEntryPoint)
        {
            try
            {
                SR_SetShadows(_handle, SceneSettings.Shadows && !BenchShadowsOff ? 1 : 0, SceneSettings.ShadowStrength);
            }
            catch (EntryPointNotFoundException)
            {
                s_shadowEntryPoint = false;
                SparkyLogger.Log("Shadows need a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer).", "Renderer");
            }
        }

        // Fidelity (shadow softness / bias, specular). Same rule: an older DLL keeps its fixed defaults.
        if (s_fidelityEntryPoint)
        {
            try
            {
                SR_SetFidelity(_handle, BenchSoftness ?? SceneSettings.ShadowSoftness, SceneSettings.ShadowBias, SceneSettings.Specular);
            }
            catch (EntryPointNotFoundException)
            {
                s_fidelityEntryPoint = false;
                SparkyLogger.Log("The shadow fidelity settings need a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer).", "Renderer");
            }
        }

    }

    public void Redraw()
    {
        if (_handle != IntPtr.Zero)
        {
            RenderThread.Invoke(() => SR_Redraw(_handle));
            LogShadowPerf();
            LogRtShadowDecision();
        }
    }

    public void Clear()
    {
        Array.Clear(_vulkanSlotCache);
        if (_handle != IntPtr.Zero)
        {
            RenderThread.Invoke(() =>
            {
                // The native renderer keeps the last Sky until it is told otherwise, and SR_Clear still paints the sky backdrop and the weather while one is set: a deleted Sky clip
                // would leave its snow / rain / clouds on screen. Switch it off first, so a cleared canvas is really black.
                if (s_skyEntryPoint)
                {
                    try
                    {
                        SR_SetSky(_handle, 0, null, 0);
                    }
                    catch (EntryPointNotFoundException)
                    {
                        s_skyEntryPoint = false;
                    }
                }
                SR_Clear(_handle);
            });
        }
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

    public void SetViewTransform(double zoom, double panX, double panY)
    {
        if (_handle != IntPtr.Zero)
            SR_SetViewTransform(_handle, (float)zoom, (float)panX, (float)panY);
    }

    public void ReleaseExternalTextures()
    {
        Array.Clear(_vulkanSlotCache);
        if (_handle != IntPtr.Zero)
            SR_ReleaseExternalTextures(_handle);
    }

    public void Dispose()
    {
        if (_handle == IntPtr.Zero)
            return;

        IntPtr handle = _handle;
        _handle = IntPtr.Zero;
        Array.Clear(_vulkanSlotCache);
        _idlePoll?.Dispose();
        _idlePoll = null;
        _models.Clear(); // the native renderer owns the parts: they go with it
        _posed.Clear();
        _customWorlds.Clear();
        _sceneTransCache.Clear();
        _pbrTextures.Clear();
        _sceneAnimScratch = null;
        RenderThread.Invoke(() => // Flush / WaitForIdle and releasing GPU objects run on the thread that owns the context, between frames
        {
            SR_ReleaseExternalTextures(handle);
            SR_Destroy(handle);
        });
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
    private static extern IntPtr SR_CreateD3D12Shared(IntPtr hwnd, uint width, uint height);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SR_CreateVulkanShared(IntPtr display, IntPtr windowHandle, uint width, uint height);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_AddLayer(IntPtr renderer, int slot, IntPtr pixels, int width, int height, int layout, float* model, float opacity);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_AddLayerReuse(IntPtr renderer, int slot, int width, int height, int layout, float* model, float opacity);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_DevFramesSupported(IntPtr renderer, [In] byte[] uuid16);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_AddLayerDevNv12(IntPtr renderer, int slot, int fd, ulong devId, ulong allocSize, int width, int height, uint pitch, uint uvOffset, float* model, float opacity);

    private int _devFramesState; // 0 = not asked yet, 1 = yes, -1 = no (the answer sticks)

    /// <summary>
    /// Linux zero copy (decoder VRAM picture -> this renderer, no CPU copy): true when this is a Vulkan renderer on the same GPU as the decoder and the device could be made with the external
    /// memory extension. Asked once the decoder runs; SPARKYEDIT_ZERO_COPY=0 turns it off. Any other case keeps the host pixel path.
    /// </summary>
    public bool CanImportDeviceFrames()
    {
        if (_devFramesState != 0)
            return _devFramesState > 0;
        if (!_vulkan || !OperatingSystem.IsLinux() || _handle == IntPtr.Zero)
            return false;
        if (!VideoDecoderService.Instance.TryGetDeviceUuid(out byte[]? uuid))
            return false; // the decoder has not started yet: ask again with the next frame
        bool ok = false;
        if (uuid != null)
        {
            try { ok = SR_DevFramesSupported(_handle, uuid) != 0; }
            catch (EntryPointNotFoundException) { }
        }
        _devFramesState = ok ? 1 : -1;
        SparkyLogger.Log(ok ? "Zero-copy video: decoder pictures stay in VRAM (CUDA -> Vulkan)." : "Zero-copy video is not available on this renderer (host copies are used).", "Renderer");
        return ok;
    }

    /// <summary>Uploads a decoded video frame to Vulkan, or reuses the slot's existing GPU texture on a redraw of the same frame. A VRAM picture (<see cref="LayerPicture.Dev"/>) is copied GPU to GPU.</summary>
    private bool AddVulkanLayer(int slot, LayerPicture pic, float* model, float opacity, int flags)
    {
        var key = (pic.SharedId, pic.Width, pic.Height, pic.Layout);
        if (slot >= 0 && slot < _vulkanSlotCache.Length
            && _vulkanSlotCache[slot] == key
            && SR_AddLayerReuse(_handle, slot, pic.Width, pic.Height, pic.Layout, model, opacity) != 0)
        {
            ApplyDrawFlags(flags);
            return true;
        }
        if (pic.Dev is { } dev)
        {
            if (SR_AddLayerDevNv12(_handle, slot, dev.Fd, dev.Id, dev.Alloc, pic.Width, pic.Height, dev.Pitch, dev.UvOffset, model, opacity) == 0)
            {
                // The import failed: the layer is missing for this one frame, then the decoder's host pictures take over (the same picture is not shown twice)
                _devFramesState = -1;
                if (slot >= 0 && slot < _vulkanSlotCache.Length)
                    _vulkanSlotCache[slot] = default;
                SparkyLogger.Log("Zero-copy video import failed: switching to host copies.", "Renderer");
                return false;
            }
        }
        else
        {
            if (SR_AddLayer(_handle, slot, pic.Texture, pic.Width, pic.Height, pic.Layout, model, opacity) == 0)
                return false;
        }
        if (slot >= 0 && slot < _vulkanSlotCache.Length)
            _vulkanSlotCache[slot] = key;
        ApplyDrawFlags(flags);
        return true;
    }

    private void ApplyDrawFlags(int flags)
    {
        if (flags == 0 || !s_drawFlagsEntryPoint)
            return;
        try
        {
            SR_SetLastDrawFlags(_handle, flags);
        }
        catch (EntryPointNotFoundException)
        {
            s_drawFlagsEntryPoint = false;
            SparkyLogger.Log("3D Vulkan video depth needs a rebuilt SceneRenderer (python BuildDlls.py --only renderer).", "Renderer");
        }
    }

    /// <summary>
    /// Flag 4 of SR_AddLayerTextureEx / SR_AddLayerSharedEx (used together with 2): the picture has soft, see through edges, so it is depth TESTED but never depth WRITTEN. A particle emitter's picture is mostly
    /// faint pixels; written into the depth buffer they would hide every layer drawn behind them afterwards and leave the dark background showing: a black halo around the particles.
    /// An older SceneRenderer.dll ignores the bit (the halo stays until it is rebuilt: python BuildDlls.py --only renderer).
    /// </summary>
    private static int SoftEdgeFlag(RenderLayer layer) => layer.Source.Asset is SparkyEdit.AssetPanel.ImageAsset { ParticleJson: not null } ? 4 : 0;

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_AddLayerSharedEx(IntPtr renderer, int slot, IntPtr sharedHandle, ulong sharedId, ulong fenceValue, float* model, float opacity, int flags);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_Destroy(IntPtr renderer);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SR_LastError();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_Resize(IntPtr renderer, uint width, uint height);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetOutputSize(IntPtr renderer, uint width, uint height);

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
    private static extern int SR_ModelPartUpdate(IntPtr renderer, int part, float* verts, int vertexCount, uint* indices, int indexCount);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_AddModelPart(IntPtr renderer, int part, float* world, float opacity, float* corners);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_AddModelPartEx(IntPtr renderer, int part, float* world, float opacity, float* corners, int filter);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetCamera(IntPtr renderer, float perspectiveDistance);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetSky(IntPtr renderer, int enabled, float* packed, int floatCount);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetDepthOfField(IntPtr renderer, int enabled, float focusDistance, float amount);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetLights(IntPtr renderer, float* ambientRgb, NativeLight* lights, int count);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetShadows(IntPtr renderer, int enabled, float strength);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_RayTracedShadowsSupported(IntPtr renderer);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SR_RayTracedShadowsStatus(IntPtr renderer);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SR_RayTracedShadowsFrameInfo(IntPtr renderer);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetCullDistance(IntPtr renderer, float distance);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetSurroundColor(IntPtr renderer, float r, float g, float b);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetViewPresentInterval(IntPtr renderer, int interval);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetViewDrawWhilePresenting(IntPtr renderer, int on);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_PresentBusy(IntPtr renderer);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_AsyncPresentDiag(IntPtr renderer, [In, Out] double[] v24);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetAsyncPresent(IntPtr renderer, int on);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetOffscreen(IntPtr renderer, int on);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetFinalQuality(IntPtr renderer, int on);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetAsyncPipelines(IntPtr renderer, int on);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_PollPipelines(IntPtr renderer);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_PendingPipelines(IntPtr renderer);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_WaitPresentIdle(IntPtr renderer, int ms);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_AsyncPresentStats(IntPtr renderer, out double sumMs, out double maxMs, out int count);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_ShadowPerfCount();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SR_ShadowPerfName(int phase);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_ShadowPerfCpuShadowCount();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_ShadowPerfRead(IntPtr renderer, ulong* ns, ulong* calls, int capacity);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_ShadowPerfParent(int phase);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_ShadowPerfKind(int phase);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_ShadowPerfInCpuSum(int phase);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SR_ShadowPerfDesc(int phase);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_ShadowPerfReadMax(IntPtr renderer, ulong* maxNs, int capacity);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern double SR_ShadowPerfTimerCostNs();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_ShadowPerfTopDraws(IntPtr renderer, int capacity, int* mesh, int* pass, int* cls, uint* tris, ulong* ns, ulong* calls, ulong* maxNs);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetFidelity(IntPtr renderer, float shadowSoftness, float shadowBias, float specular);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetLastDrawUnlit(IntPtr renderer, int unlit);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_CreatePbrTexture(IntPtr renderer, int width, int height, IntPtr rgbaBytes, int srgb);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_DestroyPbrTexture(IntPtr renderer, int texHandle);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetLastDrawPbr(IntPtr renderer, float baseR, float baseG, float baseB, float metallic, float roughness, float normalStrength, float aoStrength, float emissiveR, float emissiveG, float emissiveB, float uvTiling, int albedoTex, int metallicTex, int roughnessTex, int normalTex, int aoTex, int emissiveTex, float opacity, int opacityTex);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetLastDrawCrop(IntPtr renderer, float left, float top, float right, float bottom);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetLastDrawBlend(IntPtr renderer, int mode);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetLastDrawFlags(IntPtr renderer, int flags);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetLastDrawTrackMatte(IntPtr renderer, int matteRole, int matteMode);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetLastDrawDepth(IntPtr renderer, float depth);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_RegisterTransitionShader(IntPtr renderer, int effect, [MarshalAs(UnmanagedType.LPUTF8Str)] string source);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetLastDrawTransition(IntPtr renderer, int effect, float progress, int incoming, int partner, float seed, float aspect, float* parameters);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetLastDrawPairTransition(IntPtr renderer, int effect, int role, int pairId, float progress, float seed, float time, float duration, float aspect, int hasFrom, int hasTo, float* params16);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_TransitionFloatLimit();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetLastDrawTransitionExtras(IntPtr renderer, int count, float* values);

    // Stage 05: the depth (and matte) picture of the layer queued last, for the effects that carry sparky:depth / sparky:matte. flags: 1 = depth given, 2 = matte is the input picture's alpha, 4 = matte picture given.
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_SetLastDrawAux(IntPtr renderer, int flags, IntPtr depthTex, IntPtr depthShared, ulong depthSharedId, ulong depthFence, IntPtr matteTex, IntPtr matteShared, ulong matteSharedId, ulong matteFence);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SR_UploadAuxPixels(IntPtr renderer, IntPtr pixels, int width, int height, int layout, ulong frameId);

    // Stage 08: the clip's source pictures of the effects' time window: count (2..13), the first is the frame minOffset relative to the current one. Optional: an older DLL lacks it (s_temporalEntryPoint).
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_SetLastDrawTemporal(IntPtr renderer, int count, int minOffset, IntPtr* tex, IntPtr* shared, ulong* sharedIds, ulong* fences);

    // The persistent ring: keys[k] names slot k; tex[k] = 0 means the renderer holds that picture already. Optional (s_temporalRingEntryPoint).
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_SetLastDrawTemporalRing(IntPtr renderer, int clipId, int count, int minOffset, long* keys, IntPtr* tex, IntPtr* shared, ulong* sharedIds, ulong* fences);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_TemporalRingHas(IntPtr renderer, int clipId, long key);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_GetTransitionError(IntPtr renderer, int effect, byte* buffer, int size);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_RegisterEffectShader(IntPtr renderer, int effect, [MarshalAs(UnmanagedType.LPUTF8Str)] string source);

    // Stage 06: the pass table of a multi pass effect. Optional: an older DLL lacks it (s_multiPassEntryPoint).
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_RegisterEffectPasses(IntPtr renderer, int effect, [In] NativePassDesc[] passes, int count);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_SetEffectTextureSet(IntPtr renderer, int set, int width, int height, int layers, int channels, byte* pixels, int srgb);

    // Stage 04: the same with a format (0 = 8 bit, 1 = 16 bit float) and flags (bit 0 = no mip chain). Optional: an older DLL lacks it (s_imageSetExEntryPoint).
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_SetEffectTextureSetEx(IntPtr renderer, int set, int width, int height, int layers, int channels, int format, byte* pixels, int srgb, int flags);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_AddAdjustment(IntPtr renderer, float opacity);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_BeginIsolate(IntPtr renderer);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_EndIsolate(IntPtr renderer);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetLastDrawEffects(IntPtr renderer, int count, int* effects, float* parameters, float time, float aspect);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetLastDrawEffectExtras(IntPtr renderer, int count, float* extras);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_EffectFloatLimit();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetLastDrawEffectMasks(IntPtr renderer, int count, float* masks, int pointCount, float* points);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_GetEffectError(IntPtr renderer, int effect, byte* buffer, int size);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_ParticlesSupported(IntPtr renderer);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_ParticleStride();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_EmittersSupported(IntPtr renderer);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_AddEmitter(IntPtr renderer, NativeEmitter* emitter, float softnessExponent, float wispiness, int additive, float opacity);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_EmitterPicturesSupported(IntPtr renderer);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_DepthGridSupported(IntPtr renderer);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_SetLastDrawDepthGrid(IntPtr renderer, int cols, int rows, float* z, int zCount, uint* idx, int idxCount);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_SetLastEmitterPicture(IntPtr renderer, NativeEmitterPicture* pic, IntPtr colorTex, IntPtr colorShared, ulong colorSharedId, ulong colorFence,
                                                       IntPtr depthTex, IntPtr depthShared, ulong depthSharedId, ulong depthFence, IntPtr matteTex, IntPtr matteShared, ulong matteSharedId, ulong matteFence);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_AddParticles(IntPtr renderer, NativeParticle* particles, int count, float softnessExponent, float wispiness, int additive, float opacity);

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
    private static extern void SR_SetViewTransform(IntPtr renderer, float zoom, float panX, float panY);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetViewCamera(IntPtr renderer, float* viewProj, float* eye, float* clearRgb);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetViewGeometry(IntPtr renderer, int pass, float* verts, int count);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_GetFrameStats(IntPtr renderer, FrameStats* stats);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetRayTracedShadowsMode(IntPtr renderer, int mode);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetContactHardeningShadows(IntPtr renderer, int enabled);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetBulbShadows(IntPtr renderer, int enabled, int maxBulbs, int highQuality, int foliage, int raysPerPixel);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetShadowTypes(IntPtr renderer, int sunType, int lightType);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SR_RayTracedShadowsBench(IntPtr renderer);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetHudImage(IntPtr renderer, int id, byte* bgra, int w, int h, int x, int y);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_TextAtlasSize(IntPtr renderer);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_TextAtlasUpload(IntPtr renderer, int x, int y, int width, int height, byte* bgra, int stride);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_AddLayerText(IntPtr renderer, int slot, int width, int height,
        SparkyEdit.PlaybackPipeline.SceneComposition.TextRasterizer.GpuTextQuad* quads, int count, float* model, float opacity, int flags);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_TextShadowSupported(IntPtr renderer);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_SetLastTextShadow(IntPtr renderer,
        SparkyEdit.PlaybackPipeline.SceneComposition.TextRasterizer.GpuTextQuad* maskQuads, int count, float blur, float spread, float scale);

    private int _textAtlasGen;
    private int _textAtlasUploaded;
    private bool _textShadowProbed;
    private static bool s_textEntryPoint = true;

    /// <summary>Asks the DLL once whether it draws text drop shadows on the GPU. An older SceneRenderer.dll lacks the entry point: shadows then stay baked glyph by glyph on the CPU.</summary>
    private void ProbeTextShadow()
    {
        _textShadowProbed = true;
        bool supported;
        try
        {
            supported = SR_TextShadowSupported(_handle) != 0;
        }
        catch (EntryPointNotFoundException)
        {
            supported = false;
            SparkyLogger.Log("GPU text shadows need a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer); shadows are baked on the CPU until then.", "Renderer");
        }
        SparkyEdit.PlaybackPipeline.SceneComposition.TextRasterizer.GpuShadows = supported;
    }

    private static int UploadTextAtlasCallback(IntPtr renderer, int x, int y, int w, int h, byte* bgra, int stride)
        => SR_TextAtlasUpload(renderer, x, y, w, h, bgra, stride);

    /// <summary>
    /// 3D text (the Text effect's 3D Depth): the solid behind the letters is real geometry, drawn like an imported model with the layer's own world matrix, so it is lit, depth tested and casts a shadow.
    /// Nothing is drawn for a flat (2D) text, for a depth of 0 or on a renderer without meshes.
    /// </summary>
    private void DrawTextSolid(RenderLayer layer, SparkyEdit.AssetPanel.TextAsset textAsset)
    {
        if (!ModelSupported || layer.TextWorld is not { } world || !(textAsset.ExtrudeDepth > 0.0))
            return;

        // The solid is built and uploaded ONCE (it does not depend on the letter animation); per frame there is only a matrix and an opacity for every letter. No geometry is made or uploaded here.
        SparkyEdit.PlaybackPipeline.SceneComposition.TextSolid? solid = SparkyEdit.PlaybackPipeline.SceneComposition.TextRasterizer.GetSolid(textAsset);
        if (solid == null)
            return;

        LetterMotion.State[]? states = null;
        bool settled = true;
        if (textAsset.Letters.IsOn || textAsset.WordSync.IsOn)
        {
            states = LetterMotion.ComputeFor(textAsset, solid.PlaceCount, solid.MaxPx, solid.MaxAscent, solid.Words);
            foreach (LetterMotion.State s in states)
            {
                if (s.Alpha < 0.999f || MathF.Abs(s.Dx) > 1e-3f || MathF.Abs(s.Dy) > 1e-3f || MathF.Abs(s.Sx - 1f) > 1e-4f || MathF.Abs(s.Sy - 1f) > 1e-4f)
                {
                    settled = false;
                    break;
                }
            }
        }

        bool layerFading = layer.Opacity < 0.999f;
        int[]? caps = null;

        // Letters standing still: the fused solid (no walls inside the neighbouring letters, nothing to fight), as soon as the background job has made it
        if (settled && solid.Fused is { } fused)
        {
            int[]? fusedParts = EnsureModel(fused, raw: true);
            if (fusedParts != null)
            {
                if (!layerFading)
                {
                    for (int k = 0; k < fusedParts.Length; k++)
                    {
                        DrawModelPart(fusedParts[k], world, layer.Opacity, null, ModelTextureFilter.Smooth);
                        MarkPbr(layer);
                    }
                    return;
                }

                // The whole text fades (clip Opacity): see-through, the solid would show its own back face and walls through the front. Depth first (the letters' front caps close the
                // solid, nothing visible), then the colour: only the NEAREST surface of every pixel blends, so the text fades as one piece. The caps never get colour: the text layer
                // is the front face, a coloured cap under it would make the face more opaque than the sides.
                caps = EnsureModel(solid.Caps, raw: true);
                if (caps != null)
                    foreach (int cap in caps)
                        DrawModelPart(cap, world, 0f, null, ModelTextureFilter.Smooth);
                for (int k = 0; k < fusedParts.Length; k++)
                    DrawModelPart(fusedParts[k], world, 0f, null, ModelTextureFilter.Smooth);
                for (int k = 0; k < fusedParts.Length; k++)
                {
                    DrawModelPart(fusedParts[k], world, layer.Opacity, null, ModelTextureFilter.Smooth);
                    MarkPbr(layer);
                }
                return;
            }
        }

        int[]? parts = EnsureModel(solid.Glyphs, raw: true);
        if (parts == null)
            return;
        caps ??= EnsureModel(solid.Caps, raw: true);

        // A fading letter (or the whole text fading with the clip's Opacity) is see-through, and a see-through solid shows everything inside it (walls of the neighbouring letter, its own back
        // face ...). So its parts go out in two rounds, after all the solid letters: first every one of them with opacity 0 (writes depth only, nothing visible), then with the real opacity: the
        // depth test (less or equal) then lets only the NEAREST surface of every pixel blend. Its front cap closes the solid (nothing hollow behind the faded text); it only writes depth, the text
        // layer is the visible front face.
        List<(int Part, int Cap, Matrix4x4 World, float Opacity)>? fading = null;
        int n = Math.Min(parts.Length, solid.Places.Length);
        for (int k = 0; k < n; k++)
        {
            float alpha = 1f;
            Matrix4x4 local = world;
            if (states != null && states.Length > 0)
            {
                LetterMotion.State s = states[Math.Clamp(solid.Places[k], 0, states.Length - 1)];
                alpha = s.Alpha;
                if (alpha <= 0.002f)
                    continue;
                if (s.Dx != 0f || s.Dy != 0f || s.Sx != 1f || s.Sy != 1f)
                {
                    // the letter's own motion (see LetterMotion.State): scaled around its centre, then moved (Y up here, so a downward move is negative)
                    Vector2 c = solid.Centers[k];
                    local = Matrix4x4.CreateTranslation(-c.X, -c.Y, 0f) * Matrix4x4.CreateScale(s.Sx, s.Sy, 1f) * Matrix4x4.CreateTranslation(c.X + (s.Dx * solid.Kx), c.Y - (s.Dy * solid.Ky), 0f) * world;
                }
            }

            float opacity = layer.Opacity * Math.Clamp(alpha, 0f, 1f);
            if (opacity >= 0.999f)
            {
                DrawModelPart(parts[k], local, layer.Opacity, null, ModelTextureFilter.Smooth);
                MarkPbr(layer);
                continue;
            }
            (fading ??= []).Add((parts[k], caps != null && k < caps.Length ? caps[k] : -1, local, opacity));
        }

        if (fading == null)
            return;
        foreach ((int part, int cap, Matrix4x4 w, _) in fading)
        {
            if (cap >= 0)
                DrawModelPart(cap, w, 0f, null, ModelTextureFilter.Smooth);
            DrawModelPart(part, w, 0f, null, ModelTextureFilter.Smooth);
        }
        foreach ((int part, _, Matrix4x4 w, float opacity) in fading)
        {
            DrawModelPart(part, w, opacity, null, ModelTextureFilter.Smooth);
            MarkPbr(layer);
        }
    }

    private void DrawTextLayer(int slot, RenderLayer layer, SparkyEdit.AssetPanel.TextAsset textAsset, bool forceDepth)
    {
        if (_handle == IntPtr.Zero || !s_textEntryPoint)
            return;

        try
        {
            if (!_textShadowProbed)
                ProbeTextShadow();

            // The preview thread may get the previous look back while a new one is built in the background (see TextRasterizer.GetGpuLayout); playback and export always get the exact one
            var layout = SparkyEdit.PlaybackPipeline.SceneComposition.TextRasterizer.GetGpuLayout(textAsset, layer.Source.Clip.Id);
            SparkyEdit.PlaybackPipeline.SceneComposition.TextRasterizer.SyncAtlas(_handle, &UploadTextAtlasCallback, ref _textAtlasGen, ref _textAtlasUploaded);

            // A text with effects is drawn through its own target (TextRT), then as a quad with the effects' pixel shader: that quad may be bigger than the text (PadModel: room for a halo / smear), the target is not
            Matrix4x4 model = s_effectEntryPoint && layer.ShaderEffects is { Count: > 0 } ? layer.DrawModel : layer.Model;
            int flags = ((forceDepth || layer.InScene3D) ? 1 : 0) | (layout.HasOverlap ? 2 : 0);
            fixed (SparkyEdit.PlaybackPipeline.SceneComposition.TextRasterizer.GpuTextQuad* qPtr = layout.Quads)
                SR_AddLayerText(_handle, slot, layout.Width, layout.Height, qPtr, layout.Quads.Length, (float*)&model, layer.Opacity, flags);

            // GPU drop shadow: the glyph mask goes with the layer, the renderer grows / blurs it and the layer's Channel 4 quad draws it
            if (layout.GpuShadow && layout.ShadowMask is { Length: > 0 } mask)
            {
                fixed (SparkyEdit.PlaybackPipeline.SceneComposition.TextRasterizer.GpuTextQuad* mPtr = mask)
                    SR_SetLastTextShadow(_handle, mPtr, mask.Length, layout.ShadowBlur, layout.ShadowSpread, layout.ShadowScale);
            }
        }
        catch (EntryPointNotFoundException)
        {
            s_textEntryPoint = false;
            SparkyLogger.Log("GPU text rendering needs a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer).", "Renderer");
        }
    }

    #endregion
}
