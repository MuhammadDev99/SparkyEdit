namespace SparkyEdit.SceneViewerPanel;

using SparkyEdit.PlaybackPipeline.GpuRendering;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.ViewerPanel;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime;
using System.Runtime.InteropServices;

/// <summary>
/// The Scene Viewer benchmark (F8; F8 again cancels). Everything goes to the SparkyLogger, group "Benchmark".
/// The benchmark NEVER moves the camera: you do. It runs a list of scenarios one after the other:
///   1. "nav": 10 s in which nothing is forced, you orbit / pan / fly as you normally do. What the viewer really costs while you use it.
///   2. Forced scenarios (about 5 s each, the first second is dropped): the viewer draws a frame on every display frame with the camera exactly where you left it,
///      once as it is, once with the whole scene resubmitted, then with shadows off, with razor sharp shadow edges (softness 0), and (when the ray traced sun is on) every
///      variant of the ray traced sun. Hold the camera still for these, so the numbers compare; a scenario in which the camera moved says so.
/// For every scenario: frame period (avg / p50 / p95 / p99 / max), GPU ms per pass (timestamp queries), UI thread ms split into its parts, the native CPU split,
/// allocation and GC, the worst frames with the part that made them slow, and a verdict (GPU bound / UI thread bound / paced by the display). At the end a summary
/// compares the scenarios: what the shadows cost, what each ray traced quality step costs, and a ranked list of suspects.
/// Nothing in Scene Settings is changed: the switches live in the renderer (see DiligentRenderer.BenchRelease) and are undone at the end.
/// </summary>
public sealed partial class SceneViewerPanelControl
{
    private const string BenchGroup = "Benchmark";
    private const double BenchNavSeconds = 10.0, BenchWarmupSeconds = 1.0, BenchScenarioSeconds = 4.0, BenchIdleGap = 0.25;

    private struct BenchSample
    {
        public double Period, Own, Build, Geo, Items, Lock, Render;            // seconds
        public bool GpuValid, NativeValid, Full, CamMoved;
        public double GpuShadow, GpuScene, GpuBlit, GpuTotal;                  // ms
        public double NShadow, NCanvas, NOverlay, NPresent, NWait, NCall;       // ms (native, CPU side)
        public long Alloc;
        public double GcPause;                                                  // seconds
        public int G0, G1, G2;
        public int ShadowActive, ShadowLight, ShadowCasters, Draws;
    }

    private sealed class BenchScenario
    {
        public required string Id { get; init; }
        public required string Name { get; init; }
        public required string What { get; init; }
        public bool UserDriven, Full;
        public Action<DiligentRenderer>? Setup;
        public bool Started;
        public double T0;
        public int Ticks, Drawn;
        public List<BenchSample> Samples = [];
        public double Duration => UserDriven ? BenchNavSeconds : BenchWarmupSeconds + BenchScenarioSeconds;
    }

    private sealed class BenchResult
    {
        public required BenchScenario Sc;
        public int N, Moved, Skipped, Idle;
        public double Fps, PAvg, P50, P95, P99, PMax;
        public bool GpuOk;
        public double GShadow, GScene, GBlit, GTotal, GMax;
        public double Own, Build, Geo, Items, Lock, Render;
        public double NShadow, NCanvas, NOverlay, NPresent, NWait, NCall;
        public double AllocKB, PauseMs;
        public int G0, G1, G2;
        public int ShadowActive, ShadowLight, ShadowCasters, Draws;
        public string Verdict = "", Short = "";
        public double Headroom;   // ms of the frame period nobody uses
    }

    private bool _benchOn, _benchForceDraw;
    private List<BenchScenario> _benchList = [];
    private readonly List<BenchResult> _benchResults = [];
    private int _benchIndex, _benchPrevSig, _benchG0, _benchG1, _benchG2;
    private double _benchPrevDraw, _benchPrevPause, _benchStartedAt;

    private static void BL(string message, string title = "bench") => SparkyLogger.Log(message, title, BenchGroup);
    private static string N(double v, string f = "0.00") => v.ToString(f, CultureInfo.InvariantCulture);

    // ---------------------------------------------------------------- start / stop ----------------------------------------------------------------

    private void ToggleBenchmark()
    {
        if (_benchOn)
            BenchCancel("stopped with F8");
        else
            BenchStart();
    }

    private void BenchStart()
    {
        if (_surface.State != SurfaceState.Ready)
        {
            BL("The Scene Viewer has no renderer yet: open the viewer and let it draw once, then press F8.", "bench");
            return;
        }

        bool rtSupported = false, sunTraced = false, gpuTiming = false;
        _surface.WithRenderer(r =>
        {
            r.BenchRelease();
            rtSupported = r.RayTracedSunSupported;
            if (r.TryGetFrameStats(out DiligentRenderer.FrameStats s))
            {
                sunTraced = s.ShadowActive != 0 && s.ShadowLight == 1;
                gpuTiming = s.GpuState != 0;
            }
        });

        if (SparkyEdit.Features.LoggerWindow.Instance.IsOpen)
            BL("The log window is open: it refreshes 10 times a second and adds a little load. Close it (Ctrl+Shift+L) for the cleanest numbers; it opens by itself when the benchmark is done.", "bench");

        BenchLogHeader();

        List<BenchScenario> list =
        [
            new() { Id = "nav", Name = "your navigation", What = "nothing is forced: this is what the viewer costs while YOU move the camera", UserDriven = true },
            new() { Id = "redraw", Name = "baseline, same scene redrawn every frame", What = "the renderer's queue is drawn again each display frame (camera as you left it)" },
            new() { Id = "full", Name = "baseline, whole scene resubmitted every frame", What = "what a change in the scene costs: clips resolved, scene built, every layer / mesh / model sent again, the ray tracing structures updated again", Full = true },
        ];
        if (SceneSettings.Shadows)
        {
            list.Add(new() { Id = "noshadow", Name = "shadows OFF (benchmark switch, your settings untouched)", What = "everything else equal: the difference to the baseline is the cost of all shadows", Setup = r => r.BenchShadowsOff = true });
            list.Add(new() { Id = "hardfilter", Name = "razor sharp shadow edge (softness 0)", What = "shows what the soft edge (the cone of rays) costs", Setup = r => { r.BenchSoftness = 0f; } });
        }
        else
        {
            BL("Cast shadows is OFF in Scene Settings: the shadow scenarios are skipped (turn it on and press F8 again to measure shadows).", "bench");
        }
        if (rtSupported && sunTraced && SceneSettings.Shadows)
        {
            foreach (int mode in new[] { 6, 14, 12, 13, 11, 10, 15, 0, 7 })
            {
                int m = mode;
                list.Add(new() { Id = "rt" + m, Name = $"ray traced sun, variant {m}: {DiligentRenderer.RtVariantName(m)}", What = "measuring variant of the ray traced sun (the quality slider picks 12 / 11 / 10 / 15)", Setup = r => r.BenchSetRtMode(m) });
            }
        }
        else if (SceneSettings.Shadows)
        {
            BL(rtSupported ? "The sun does not cast a traced shadow in this frame (no Sun clip with Cast Shadows, or a Light casts it): the ray traced variants are skipped."
                           : "Ray traced sun shadows are not available here (needs Direct3D 12 and ray tracing): the ray traced variants are skipped.", "bench");
        }
        if (!gpuTiming)
            BL("GPU timing is not available (older SceneRenderer.dll, or SPARKYEDIT_GPU_TIMING=0): the GPU columns will be empty and the verdicts can only use CPU numbers.", "bench");

        double total = list.Sum(s => s.Duration);
        BL($"BENCHMARK STARTED: {list.Count} scenarios, about {N(total, "0")} s. The benchmark does NOT touch the camera. Scenario 1 (10 s): use the viewer as you normally do (orbit, pan, fly, drag things). " +
           "After that keep the camera STILL until the end so the scenarios are comparable. F8 again cancels. Results are logged after every scenario and the summary at the end; the log window opens by itself when the benchmark is done (Ctrl+Shift+L opens / closes it any time, also in Release builds).", "bench");

        _benchList = list;
        _benchResults.Clear();
        _benchIndex = 0;
        _benchStartedAt = _clock.Elapsed.TotalSeconds;
        _benchOn = true;
        _needFull = true;
    }

    private void BenchCancel(string reason)
    {
        if (!_benchOn)
            return;
        BL($"Benchmark cancelled ({reason}); summary of the {_benchResults.Count} finished scenario(s) follows.", "bench");
        BenchFinish(true);
    }

    private void BenchFinish(bool cancelled)
    {
        if (!_benchOn)
            return;
        _benchOn = false;
        _benchForceDraw = false;
        try
        {
            _surface.WithRenderer(r => r.BenchRelease());
        }
        catch (Exception)
        {
            // the renderer is gone (window closed): nothing to restore
        }
        _needFull = true;
        try
        {
            BenchSummary(cancelled);
        }
        catch (Exception ex)
        {
            BL("Benchmark summary failed: " + ex.Message, "bench");
        }
        _benchList = [];
        SparkyLogger.ShowWindow(); // after the measuring: the window was closed during it (no load), now the results can be read
    }

    // ---------------------------------------------------------------- per frame ----------------------------------------------------------------

    /// <summary>Once per display frame while the benchmark runs, before the viewer's own frame: switches scenarios and says whether this frame must be drawn.</summary>
    private void BenchTick()
    {
        if (_benchIndex >= _benchList.Count)
        {
            BenchFinish(false);
            return;
        }

        double now = _clock.Elapsed.TotalSeconds;
        BenchScenario sc = _benchList[_benchIndex];
        if (!sc.Started)
        {
            BenchEnter(sc, now, _benchIndex);
        }
        else if (now - sc.T0 >= sc.Duration)
        {
            BenchLeave(sc, _benchIndex);
            _benchIndex++;
            if (_benchIndex >= _benchList.Count)
            {
                BenchFinish(false);
                return;
            }
            sc = _benchList[_benchIndex];
            BenchEnter(sc, now, _benchIndex);
        }

        sc.Ticks++;
        _benchForceDraw = !sc.UserDriven;
        if (sc.Full && !sc.UserDriven)
            _needFull = true;
    }

    private void BenchEnter(BenchScenario sc, double now, int index)
    {
        sc.Started = true;
        sc.T0 = now;
        sc.Samples.Clear();
        sc.Ticks = sc.Drawn = 0;
        _surface.WithRenderer(r =>
        {
            r.BenchRelease();
            sc.Setup?.Invoke(r);
        });
        _needFull = true; // one full frame so the renderer picks up the switches
        _benchPrevDraw = 0;
        _benchPrevSig = _cam.Signature.GetHashCode();
        _benchG0 = GC.CollectionCount(0);
        _benchG1 = GC.CollectionCount(1);
        _benchG2 = GC.CollectionCount(2);
        _benchPrevPause = GC.GetTotalPauseDuration().TotalSeconds;
        BL($"[{index + 1}/{_benchList.Count}] START {sc.Name} ({N(sc.Duration, "0")} s{(sc.UserDriven ? ", move the camera now" : ", keep the camera still")}): {sc.What}", "scenario");
    }

    private void BenchLeave(BenchScenario sc, int index)
    {
        BenchResult r = BenchSummarize(sc);
        _benchResults.Add(r);
        BenchLogScenario(r, index);
    }

    /// <summary>Called by Frame after every frame (the viewer's draw has just finished): stores the numbers of a frame that was drawn.</summary>
    private void BenchRecord(double frameStart, long allocStart)
    {
        if (!_navDrew || _benchIndex >= _benchList.Count)
            return;
        BenchScenario sc = _benchList[_benchIndex];
        if (!sc.Started)
            return;

        double now = _clock.Elapsed.TotalSeconds;
        sc.Drawn++;
        double period = _benchPrevDraw > 0 ? _drawAt - _benchPrevDraw : 0;
        _benchPrevDraw = _drawAt;
        if (!sc.UserDriven && now - sc.T0 < BenchWarmupSeconds)
            return; // the first second of a forced scenario is the switch over (GPU timing arrives a few frames late)

        int sig = _cam.Signature.GetHashCode();
        int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
        double pause = GC.GetTotalPauseDuration().TotalSeconds;
        BenchSample s = new()
        {
            Period = period,
            Own = now - frameStart,
            Build = _navBuild,
            Geo = _navGeo,
            Items = _navItems,
            Lock = _statLock,
            Render = _statRender,
            Full = _navFull,
            CamMoved = sig != _benchPrevSig,
            Alloc = GC.GetAllocatedBytesForCurrentThread() - allocStart,
            GcPause = pause - _benchPrevPause,
            G0 = g0 - _benchG0,
            G1 = g1 - _benchG1,
            G2 = g2 - _benchG2,
        };
        _benchPrevSig = sig;
        _benchG0 = g0;
        _benchG1 = g1;
        _benchG2 = g2;
        _benchPrevPause = pause;

        if (_navHasNative)
        {
            DiligentRenderer.FrameStats n = _navNative;
            s.NativeValid = true;
            s.NShadow = n.ShadowMs;
            s.NCanvas = n.CanvasMs;
            s.NOverlay = n.OverlayMs;
            s.NPresent = n.PresentMs;
            s.NWait = n.WaitMs;
            s.NCall = n.TotalMs;
            s.Draws = n.Draws;
            if (n.GpuState == 2)
            {
                s.GpuValid = true;
                s.GpuShadow = n.GpuShadowMs;
                s.GpuScene = n.GpuSceneMs;
                s.GpuBlit = n.GpuBlitMs;
                s.GpuTotal = n.GpuTotalMs;
            }
            s.ShadowActive = n.ShadowActive;
            s.ShadowLight = n.ShadowLight;
            s.ShadowCasters = n.ShadowCasters;
        }
        sc.Samples.Add(s);
    }

    // ---------------------------------------------------------------- header ----------------------------------------------------------------

    private void BenchLogHeader()
    {
        BL("================ BENCHMARK: SYSTEM, SCENE, SETTINGS ================", "bench");

        string build = "release build";
#if DEBUG
        build = "DEBUG BUILD (numbers are NOT representative: run a Release build)";
#endif
        if (System.Diagnostics.Debugger.IsAttached)
            build += ", DEBUGGER ATTACHED (slows the UI thread; run without it)";
        BL($"{RuntimeInformation.OSDescription} | {RuntimeInformation.FrameworkDescription} {RuntimeInformation.ProcessArchitecture} | {Environment.ProcessorCount} logical CPUs | {build}", "system");
        BL($"GC: {(GCSettings.IsServerGC ? "server" : "workstation")}, latency mode {GCSettings.LatencyMode} | memory: working set {N(Environment.WorkingSet / 1048576.0, "0")} MB, managed heap {N(GC.GetTotalMemory(false) / 1048576.0, "0")} MB | " +
           $"collections so far gen0 {GC.CollectionCount(0)}, gen1 {GC.CollectionCount(1)}, gen2 {GC.CollectionCount(2)}, total GC pause {N(GC.GetTotalPauseDuration().TotalMilliseconds, "0")} ms", "system");

        List<string> env = [];
        foreach (DictionaryEntry e in Environment.GetEnvironmentVariables())
        {
            if (e.Key is string k && k.StartsWith("SPARKYEDIT_", StringComparison.Ordinal))
                env.Add($"{k}={e.Value}");
        }
        if (env.Count > 0)
            BL("Environment switches set: " + string.Join(", ", env) + (env.Any(x => x.StartsWith("SPARKYEDIT_RT_MODE", StringComparison.Ordinal)) ? " (SPARKYEDIT_RT_MODE wins over the quality slider outside the benchmark)" : ""), "system");

        (int pw, int ph) = _surface.PixelSize;
        string native = "";
        string backend = "?";
        string gpuState = "?";
        _surface.WithRenderer(r =>
        {
            backend = r.Name;
            native = r.BenchNativeText();
            if (r.TryGetFrameStats(out DiligentRenderer.FrameStats s))
                gpuState = s.GpuState switch { 0 => "not available / off", 1 => "on, no result yet", _ => "on" };
        });
        BL($"Renderer: {backend} | window {pw} x {ph} px ({N(pw * (double)ph / 1e6, "0.00")} MP, UI scale {N(_surface.PixelScale)}) | GPU timing: {gpuState}", "renderer");
        if (native.Length > 0)
            BL("Ray traced sun: " + native, "renderer");

        // the scene
        int pictures = 0, meshes = 0, models = 0, alpha = 0, unlit = 0;
        long triangles = 0, vertices = 0;
        double texMp = 0;
        HashSet<ModelData> uniqueModels = [];
        Dictionary<string, int> shapes = [];
        foreach (RenderItem item in _renderItems)
        {
            if (item.Model is { } model)
            {
                models++;
                triangles += model.TriangleCount;
                vertices += model.VertexCount;
                uniqueModels.Add(model);
            }
            else if (item.Mesh != null)
            {
                meshes++;
                string name = item.Mesh.ToString() ?? "mesh";
                shapes[name] = shapes.GetValueOrDefault(name) + 1;
            }
            else
            {
                pictures++;
            }
            if (item.Picture.HasAlpha)
                alpha++;
            if (item.Picture.Width > 0 && item.Picture.Height > 0)
                texMp += item.Picture.Width * (double)item.Picture.Height / 1e6;
            if (item.Layer.Unlit)
                unlit++;
        }
        BL($"Scene: {_renderItems.Count} items = {pictures} pictures, {meshes} built-in 3D objects{(shapes.Count > 0 ? " (" + string.Join(", ", shapes.Select(kv => $"{kv.Value} {kv.Key}")) + ")" : "")}, {models} models ({uniqueModels.Count} different, {triangles:N0} triangles, {vertices:N0} vertices) | " +
           $"{alpha} with alpha, {unlit} unlit | picture textures {N(texMp, "0.0")} MP in total | overlay geometry: grid/gizmo set 0 {_geo0.Count}, set 1 {_geo1.Count} | selected clips {_sel.Count}, timeline canvas {_canvasPxW} x {_canvasPxH}", "scene");
        if (_world != null)
        {
            IReadOnlyList<SceneLight> lights = _world.Environment.Lights;
            string ls = lights.Count == 0 ? "none" : string.Join("; ", lights.Select(l => $"{l.Type} intensity {N(l.Intensity)} range {N(l.Range, "0.#")} cast shadow {(l.CastShadow ? "yes" : "no")}"));
            BL($"Lights ({lights.Count}): {ls}", "scene");
        }
        BL($"Camera: target ({N(_cam.Target.X)}, {N(_cam.Target.Y)}, {N(_cam.Target.Z)}), distance {N(_cam.Distance)}, yaw {N(_cam.Yaw)}, pitch {N(_cam.Pitch)}, FOV {N(SceneSettings.FieldOfView, "0")}, cull distance {N(SceneSettings.CullDistance, "0")} (0 = off)", "scene");

        BL($"Scene Settings: shadows {(SceneSettings.Shadows ? "on" : "OFF")}, RTX shadow quality {SceneSettings.RtShadowQualityNames[SceneSettings.RtShadowQuality]}, softness {N(SceneSettings.ShadowSoftness)}, contact hardening {(SceneSettings.ContactHardeningShadows ? "on" : "off")}, " +
           $"darkness {N(SceneSettings.ShadowStrength)}, bias {N(SceneSettings.ShadowBias)} | ambient {N(SceneSettings.Ambient)}, specular {N(SceneSettings.Specular)} | " +
           $"grid {(SceneSettings.ShowGrid ? "on" : "off")}, canvas frame {(SceneSettings.ShowCanvasFrame ? "on" : "off")}, light icons {(SceneSettings.ShowLightIcons ? "on" : "off")}, gizmo size {N(SceneSettings.GizmoSize)}", "settings");
    }

    // ---------------------------------------------------------------- numbers per scenario ----------------------------------------------------------------

    private static double Pct(double[] sorted, double p) => sorted.Length == 0 ? 0 : sorted[Math.Min(sorted.Length - 1, (int)(p * sorted.Length))];

    private static double Avg(IEnumerable<double> v)
    {
        double sum = 0;
        int n = 0;
        foreach (double d in v)
        {
            sum += d;
            n++;
        }
        return n == 0 ? 0 : sum / n;
    }

    private BenchResult BenchSummarize(BenchScenario sc)
    {
        List<BenchSample> smp = sc.Samples;
        BenchResult r = new() { Sc = sc, N = smp.Count };
        r.Skipped = Math.Max(0, sc.Ticks - sc.Drawn);
        r.Moved = smp.Count(s => s.CamMoved);
        r.Idle = smp.Count(s => s.Period > BenchIdleGap);

        double[] periods = smp.Where(s => s.Period > 0 && s.Period <= BenchIdleGap).Select(s => s.Period * 1000.0).OrderBy(x => x).ToArray();
        if (periods.Length > 0)
        {
            r.PAvg = periods.Average();
            r.P50 = Pct(periods, 0.5);
            r.P95 = Pct(periods, 0.95);
            r.P99 = Pct(periods, 0.99);
            r.PMax = periods[^1];
            r.Fps = 1000.0 / Math.Max(r.PAvg, 0.001);
        }

        List<BenchSample> gpu = smp.Where(s => s.GpuValid).ToList();
        r.GpuOk = gpu.Count > 0;
        if (r.GpuOk)
        {
            r.GShadow = gpu.Average(s => s.GpuShadow);
            r.GScene = gpu.Average(s => s.GpuScene);
            r.GBlit = gpu.Average(s => s.GpuBlit);
            r.GTotal = gpu.Average(s => s.GpuTotal);
            r.GMax = gpu.Max(s => s.GpuTotal);
        }

        r.Own = Avg(smp.Select(s => s.Own * 1000.0));
        r.Build = Avg(smp.Select(s => s.Build * 1000.0));
        r.Geo = Avg(smp.Select(s => s.Geo * 1000.0));
        r.Items = Avg(smp.Select(s => s.Items * 1000.0));
        r.Lock = Avg(smp.Select(s => s.Lock * 1000.0));
        r.Render = Avg(smp.Select(s => s.Render * 1000.0));
        r.NShadow = Avg(smp.Select(s => s.NShadow));
        r.NCanvas = Avg(smp.Select(s => s.NCanvas));
        r.NOverlay = Avg(smp.Select(s => s.NOverlay));
        r.NPresent = Avg(smp.Select(s => s.NPresent));
        r.NWait = Avg(smp.Select(s => s.NWait));
        r.NCall = Avg(smp.Select(s => s.NCall));
        r.AllocKB = Avg(smp.Select(s => s.Alloc / 1024.0));
        r.PauseMs = smp.Sum(s => s.GcPause * 1000.0);
        r.G0 = smp.Sum(s => s.G0);
        r.G1 = smp.Sum(s => s.G1);
        r.G2 = smp.Sum(s => s.G2);

        if (smp.Count > 0)
        {
            BenchSample last = smp[^1];
            r.ShadowActive = last.ShadowActive;
            r.ShadowLight = last.ShadowLight;
            r.ShadowCasters = last.ShadowCasters;
            r.Draws = last.Draws;
        }

        // Verdict: who limits the frame?
        double period = r.PAvg;
        double busiest = Math.Max(r.Own, r.GpuOk ? r.GTotal : 0);
        r.Headroom = Math.Max(0, period - busiest);
        (string topPart, double topMs) = TopManaged(r);
        if (r.N < 5 || period <= 0)
        {
            r.Verdict = "too few frames drawn to judge (the scene did not change / the viewer was idle)";
            r.Short = "no data";
        }
        else if (r.GpuOk && r.GTotal >= 0.85 * period)
        {
            (string pass, double ms) = r.GScene >= r.GShadow && r.GScene >= r.GBlit ? ("scene pass (all pixels incl. every shadow ray)", r.GScene)
                : r.GShadow >= r.GBlit ? ("ray tracing setup (TLAS)", r.GShadow) : ("blit / HUD", r.GBlit);
            r.Verdict = $"GPU BOUND: the GPU is busy {N(100 * r.GTotal / period, "0")}% of the {N(period)} ms frame; biggest part: {pass} {N(ms)} ms";
            r.Short = "GPU bound";
        }
        else if (r.Own >= 0.85 * period)
        {
            r.Verdict = $"UI THREAD BOUND: the viewer's frame code takes {N(r.Own)} of {N(period)} ms; biggest part: {topPart} {N(topMs)} ms";
            r.Short = "UI thread bound";
        }
        else if (period >= 1.25 * Math.Max(busiest, 0.01))
        {
            r.Verdict = $"PACED BY THE DISPLAY / FRAME TIMER: the frame period is {N(period)} ms (about {N(1000 / period, "0")} Hz), the GPU needs {(r.GpuOk ? N(r.GTotal) : "?")} ms and the UI thread {N(r.Own)} ms: " +
                        $"not a bottleneck, {N(r.Headroom)} ms ({N(100 * r.Headroom / period, "0")}%) of every frame is spare";
            r.Short = "display paced (spare " + N(r.Headroom, "0.0") + " ms)";
        }
        else
        {
            r.Verdict = $"MIXED: frame {N(period)} ms, UI thread {N(r.Own)} ms{(r.GpuOk ? ", GPU " + N(r.GTotal) + " ms" : "")}: no single limit; biggest UI thread part: {topPart} {N(topMs)} ms";
            r.Short = "mixed";
        }
        return r;
    }

    private static (string Name, double Ms) TopManaged(BenchResult r)
    {
        (string, double)[] parts =
        [
            ("scene build (resolving clips, building and hashing the scene)", r.Build),
            ("overlay geometry (grid, gizmos, outlines)", r.Geo),
            ("render items", r.Items),
            ("waiting for the render lock (the camera viewer / decoder holds it)", r.Lock),
            ("draw + present", r.Render),
        ];
        (string, double) best = parts[0];
        foreach ((string, double) p in parts)
        {
            if (p.Item2 > best.Item2)
                best = p;
        }
        return best;
    }

    private void BenchLogScenario(BenchResult r, int index)
    {
        string head = $"[{index + 1}/{_benchList.Count}] {r.Sc.Name}";
        BL($"{head}: {r.N} frames drawn{(r.Sc.UserDriven ? $", {r.Skipped} display frames with nothing to draw, {r.Idle} idle gaps over {N(BenchIdleGap * 1000, "0")} ms" : "")} | " +
           $"{N(r.Fps, "0.0")} fps | frame period ms avg {N(r.PAvg)}, p50 {N(r.P50)}, p95 {N(r.P95)}, p99 {N(r.P99)}, max {N(r.PMax)} | camera moved in {r.Moved} of {r.N} frames" +
           (!r.Sc.UserDriven && r.Moved > 0 ? " (!! it moved during a forced scenario: the numbers include navigation)" : ""), "scenario");

        BL($"{head}: GPU " + (r.GpuOk
            ? $"ms avg: ray tracing setup {N(r.GShadow)}, scene pass {N(r.GScene)}, blit/HUD {N(r.GBlit)}, total {N(r.GTotal)} (worst {N(r.GMax)}) = {N(100 * r.GTotal / Math.Max(r.PAvg, 0.001), "0")}% of the frame period"
            : "timing not available for this scenario"), "gpu");

        BL($"{head}: UI THREAD ms avg: frame code {N(r.Own)} = scene build {N(r.Build)} + overlay geometry {N(r.Geo)} + render items {N(r.Items)} + render lock wait {N(r.Lock)} + draw/present {N(r.Render)} + other {N(Math.Max(0, r.Own - r.Build - r.Geo - r.Items - r.Lock - r.Render))} | " +
           $"native CPU ms: ray tracing setup {N(r.NShadow)}, canvas {N(r.NCanvas)}, overlay/HUD {N(r.NOverlay)}, present {N(r.NPresent)}, wait {N(r.NWait)}, whole call {N(r.NCall)}, {r.Draws} draw calls", "cpu");

        string light = r.ShadowLight switch { 1 => "sun", 2 => "bulbs only", _ => "none" };
        BL($"{head}: shadows " + (r.ShadowActive != 0
            ? $"ray traced, {light}, {r.ShadowCasters} casters"
            : "none in this scenario") + $" | memory: {N(r.AllocKB, "0.0")} KB allocated per frame, GC during the scenario gen0 {r.G0} / gen1 {r.G1} / gen2 {r.G2}, pause {N(r.PauseMs, "0.0")} ms", "shadows+gc");

        // the worst frames and what made them slow
        double limit = Math.Max(2.0 * r.P50, 20.0);
        List<BenchSample> bad = r.Sc.Samples.Where(s => s.Period * 1000.0 > limit && s.Period <= BenchIdleGap).OrderByDescending(s => s.Period).Take(3).ToList();
        if (bad.Count > 0)
        {
            int count = r.Sc.Samples.Count(s => s.Period * 1000.0 > limit && s.Period <= BenchIdleGap);
            BL($"{head}: {count} hitch frame(s) over {N(limit, "0")} ms (2x the typical frame). Worst: " + string.Join(" || ", bad.Select(BenchWhy)), "hitch");
        }

        BL($"{head}: VERDICT: {r.Verdict}", "verdict");
    }

    /// <summary>What dominated one slow frame.</summary>
    private static string BenchWhy(BenchSample s)
    {
        double period = s.Period * 1000.0;
        (string, double)[] parts =
        [
            ("GC pause", s.GcPause * 1000.0),
            ("scene build", s.Build * 1000.0),
            ("overlay geometry", s.Geo * 1000.0),
            ("render items", s.Items * 1000.0),
            ("waiting for the render lock (camera viewer / decoder)", s.Lock * 1000.0),
            ("draw + present", s.Render * 1000.0),
            ("between frames (UI thread busy elsewhere, or the display)", Math.Max(0, period - s.Own * 1000.0)),
        ];
        (string, double) top = parts[0];
        foreach ((string, double) p in parts)
        {
            if (p.Item2 > top.Item2)
                top = p;
        }
        string extra = s.GpuValid && s.GpuTotal > 0.7 * period ? $", GPU {N(s.GpuTotal)} ms" : "";
        string gc = s.G2 > 0 ? ", a gen2 GC ran" : s.G1 > 0 ? ", a gen1 GC ran" : "";
        return $"{N(period, "0.0")} ms, mostly {top.Item1} ({N(top.Item2, "0.0")} ms){extra}{gc}, {N(s.Alloc / 1024.0, "0")} KB allocated";
    }

    // ---------------------------------------------------------------- summary ----------------------------------------------------------------

    private BenchResult? Res(string id) => _benchResults.FirstOrDefault(r => r.Sc.Id == id && r.N >= 5);

    private void BenchSummary(bool cancelled)
    {
        double took = _clock.Elapsed.TotalSeconds - _benchStartedAt;
        BL($"================ BENCHMARK SUMMARY ({_benchResults.Count} scenarios, {N(took, "0")} s{(cancelled ? ", cancelled" : "")}) ================", "summary");
        if (_benchResults.Count == 0)
            return;

        foreach (BenchResult r in _benchResults)
        {
            BL($"{r.Sc.Name,-70} | {N(r.Fps, "0.0"),6} fps | p95 {N(r.P95),6} ms | GPU {(r.GpuOk ? N(r.GTotal) : "  - "),6} ms (RT setup {(r.GpuOk ? N(r.GShadow) : "-")}, scene {(r.GpuOk ? N(r.GScene) : "-")}) | UI {N(r.Own),6} ms | {r.Short}", "table");
        }

        BenchResult? redraw = Res("redraw"), full = Res("full"), nav = Res("nav"), noShadow = Res("noshadow"), hard = Res("hardfilter");
        List<(string Name, double Ms)> suspects = [];

        // what the shadows cost
        if (redraw != null && noShadow != null && redraw.GpuOk && noShadow.GpuOk)
        {
            double d = redraw.GTotal - noShadow.GTotal;
            BL($"SHADOW COST (redraw, shadows on -> off): GPU total {N(redraw.GTotal)} -> {N(noShadow.GTotal)} ms, so all shadows cost {N(d)} ms ({N(100 * d / Math.Max(redraw.GTotal, 0.001), "0")}% of the GPU frame); " +
               $"scene pass {N(redraw.GScene)} -> {N(noShadow.GScene)}, ray tracing setup {N(redraw.GShadow)} -> {N(noShadow.GShadow)}; UI thread {N(redraw.Own)} -> {N(noShadow.Own)} ms; fps {N(redraw.Fps, "0.0")} -> {N(noShadow.Fps, "0.0")}", "summary");
            suspects.Add(("shadows (all of them, GPU)", d));
        }
        else if (redraw != null && redraw.GpuOk)
        {
            BL($"SHADOW COST: ray tracing setup {N(redraw.GShadow)} ms GPU in the baseline (the scene pass {N(redraw.GScene)} ms also holds the shadow rays; run with shadows on to compare).", "summary");
        }
        if (redraw != null && hard != null && redraw.GpuOk && hard.GpuOk)
        {
            double d = redraw.GTotal - hard.GTotal;
            BL($"SHADOW EDGE COST (softness {N(SceneSettings.ShadowSoftness)} -> 0): GPU total {N(redraw.GTotal)} -> {N(hard.GTotal)} ms ({N(d)} ms saved). " +
               (d < 0.15 * Math.Max(redraw.GTotal, 0.001) ? "Small: the softness setting is not your bottleneck." : "Noticeable: lowering Softness buys that much."), "summary");
        }
        if (redraw != null && full != null)
        {
            double sceneCost = full.Build + full.Geo + full.Items;
            BL($"SCENE CHANGE COST: resubmitting everything every frame takes the UI thread {N(full.Own)} ms (scene build {N(full.Build)}, geometry {N(full.Geo)}, items {N(full.Items)}, draw/present {N(full.Render)}) vs {N(redraw.Own)} ms for a plain redraw" +
               (full.GpuOk && redraw.GpuOk ? $"; GPU {N(full.GTotal)} vs {N(redraw.GTotal)} ms (ray tracing setup {N(full.GShadow)} vs {N(redraw.GShadow)}: the TLAS is rebuilt when the scene changes)" : "") + $"; allocation {N(full.AllocKB, "0.0")} vs {N(redraw.AllocKB, "0.0")} KB per frame.", "summary");
            suspects.Add(("scene build + geometry + render items on every scene change (UI thread)", sceneCost));
            if (full.GpuOk && redraw.GpuOk)
                suspects.Add(("TLAS rebuild when the scene changes (GPU)", Math.Max(0, full.GShadow - redraw.GShadow)));
        }

        // ray traced sun
        BenchResult? v6 = Res("rt6"), v14 = Res("rt14"), v12 = Res("rt12"), v13 = Res("rt13"), v11 = Res("rt11"), v10 = Res("rt10"), v15 = Res("rt15"), v0 = Res("rt0"), v7 = Res("rt7");
        if (v11 != null && v11.GpuOk)
        {
            string P(BenchResult? r, string label) => r != null && r.GpuOk ? $"{label} {N(r.GScene)}" : $"{label} -";
            BL("RAY TRACED SUN, GPU scene pass ms: " + string.Join(", ", new[]
            {
                P(v6, "sun not traced"), P(v14, "mask pass only (no rays)"), P(v12, "1 ray (Low)"), P(v11, "up to 8 rays (Medium)"), P(v10, "up to 12 rays (High)"),
                P(v15, "full res up to 8 rays (Ultra)"), P(v13, "full res 1 ray"), P(v0, "per pixel rays, as shipped (old)"), P(v7, "adaptive + depth pre pass"),
            }), "summary");
            if (v6 != null && v6.GpuOk)
            {
                if (v14 != null && v14.GpuOk)
                    BL($"  mask pass overhead (no rays) {N(v14.GScene - v6.GScene)} ms | each quality step over 'sun not traced': Low {(v12 != null && v12.GpuOk ? N(v12.GScene - v6.GScene) : "-")}, Medium {N(v11.GScene - v6.GScene)}, High {(v10 != null && v10.GpuOk ? N(v10.GScene - v6.GScene) : "-")}, Ultra {(v15 != null && v15.GpuOk ? N(v15.GScene - v6.GScene) : "-")} ms", "summary");
                suspects.Add(("ray traced sun at your quality setting (GPU)", Math.Max(0, (SceneSettings.RtShadowQuality switch { 0 => v12, 1 => v11, 2 => v10, _ => v15 })?.GScene - v6.GScene ?? 0)));
            }
            if (redraw != null)
            {
                double period = redraw.PAvg;
                string fit(BenchResult? r, string name) => r != null && r.GpuOk && period > 0 ? $"{name} {(r.GTotal <= 0.9 * period ? "fits" : "does NOT fit")} ({N(r.GTotal)} of {N(period)} ms)" : "";
                BL("  against your frame period: " + string.Join(", ", new[] { fit(v12, "Low"), fit(v11, "Medium"), fit(v10, "High"), fit(v15, "Ultra") }.Where(x => x.Length > 0)) +
                   ". With vsync the frame period is the display's refresh interval, so 'fits' means the GPU keeps up with it.", "summary");
            }
            if (v12 != null && v12.GpuOk && v11.GScene > 1.5 * v12.GScene && v11.GScene - v12.GScene > 0.3)
                BL($"  rays are the cost: going from 1 ray to up to 8 rays adds {N(v11.GScene - v12.GScene)} ms. If the penumbra quality is acceptable, Low / Medium is the cheap choice.", "summary");
            if (v15 != null && v15.GpuOk && v15.GScene > 1.3 * v11.GScene && v15.GScene - v11.GScene > 0.3)
                BL($"  full resolution is the cost: Ultra is {N(v15.GScene - v11.GScene)} ms more than Medium (same ray count, 4x the pixels in the mask pass).", "summary");
        }

        // navigation as the user did it
        if (nav != null && nav.N >= 5)
        {
            BL($"YOUR NAVIGATION: {N(nav.Fps, "0.0")} fps while moving (p95 {N(nav.P95)} ms, p99 {N(nav.P99)} ms, max {N(nav.PMax)} ms), camera moved in {nav.Moved} of {nav.N} frames, UI thread {N(nav.Own)} ms/frame" +
               (nav.GpuOk ? $", GPU {N(nav.GTotal)} ms" : "") + $". {nav.Verdict}", "summary");
            if (nav.Moved < nav.N / 4)
                BL("  (you hardly moved the camera in the first 10 s: this scenario mostly measured the idle path; run F8 again and orbit / fly the whole time for a real navigation number.)", "summary");
            suspects.Add(("UI thread while navigating", nav.Own));
        }
        else if (nav != null)
        {
            BL("YOUR NAVIGATION: fewer than 5 frames were drawn in the first 10 s: the camera was not moved (run F8 again and orbit / fly during the first 10 s).", "summary");
        }

        // memory / GC
        BenchResult? worstAlloc = _benchResults.Where(r => r.N >= 5).OrderByDescending(r => r.AllocKB).FirstOrDefault();
        int gen2 = _benchResults.Sum(r => r.G2);
        double pause = _benchResults.Sum(r => r.PauseMs);
        if (worstAlloc != null)
        {
            BL($"MEMORY: the highest allocation is {N(worstAlloc.AllocKB, "0.0")} KB per frame ('{worstAlloc.Sc.Name}'); GC over the whole run: {_benchResults.Sum(r => r.G0)} gen0, {_benchResults.Sum(r => r.G1)} gen1, {gen2} gen2, {N(pause, "0.0")} ms paused. " +
               (gen2 > 0 ? "Gen2 collections during drawing are a stutter source: find what allocates (compare the scenarios' KB per frame). " : "") +
               (redraw != null && redraw.AllocKB > 20 ? $"A plain redraw still allocates {N(redraw.AllocKB, "0.0")} KB per frame: something in the per-frame path creates garbage." : "A plain redraw allocates little: good."), "summary");
        }
        if (redraw != null && redraw.Lock > 0.5)
            suspects.Add(("waiting for the render lock (the camera viewer / decoder works on the same device)", redraw.Lock));
        if (redraw != null && redraw.Own > 0 && redraw.NPresent + redraw.NWait > 0.5 * redraw.Own)
            BL($"PRESENT: {N(redraw.NPresent + redraw.NWait)} ms of the {N(redraw.Own)} ms UI thread frame is spent in Present / waiting: the display (vsync) paces the viewer. That wait is idle time, not work.", "summary");

        // ranked suspects
        double refPeriod = redraw?.PAvg > 0 ? redraw.PAvg : nav?.PAvg ?? 0;
        List<(string Name, double Ms)> ranked = suspects.Where(s => s.Ms > 0.05).OrderByDescending(s => s.Ms).Take(6).ToList();
        if (ranked.Count > 0)
        {
            BL("BOTTLENECK SUSPECTS, biggest first (ms per frame, with the percentage of the frame period when known): " +
               string.Join(" > ", ranked.Select(s => $"{s.Name} {N(s.Ms)} ms" + (refPeriod > 0 ? $" ({N(100 * s.Ms / refPeriod, "0")}%)" : ""))), "summary");
        }
        BL("Verdicts per scenario are above (lines titled 'verdict'). Copy this group's lines to share the whole benchmark. Benchmark switches are undone; your settings were never changed.", "summary");
    }
}
