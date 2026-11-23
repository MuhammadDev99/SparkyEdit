namespace SparkyEdit.SceneViewerPanel;

using SparkyEdit.PlaybackPipeline.GpuRendering;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using System;
using System.Runtime;

/// <summary>
/// Stutter log for NAVIGATING the scene (mouse orbit / pan / zoom / wheel, gizmo drags, anything that is not the WASD flight, which has its own log in
/// <see cref="FlyDebugStart"/>). Everything goes to the Logger window, group "SceneViewer", title "nav". Open the window AFTER moving around (the entries are kept).
///
/// While you navigate:
///   - "navigation started": the scene (items, model parts, triangles), the settings that cost frame time (shadows, resolution, cull distance, MSAA, present interval)
///   - "HITCH": for every frame that took clearly longer than usual (or a frame that came late while mouse events were waiting), WHY: where the time of
///     that frame went (scene build / hashing, geometry, render lock, ray tracing setup, scene submit, hud, Present, GPU wait), GC, or the UI thread busy elsewhere
///   - once a second a summary: fps, mouse events, how many frames were drawn / skipped, the average time per stage, and a "DIAG" line that names the
///     biggest cost and what it means
/// The "native" numbers need the rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer). They are CPU times: the GPU runs behind, so a GPU that
/// cannot keep up shows as a long Present. Start the app with SPARKYEDIT_GPU_WAIT=1 to make the "GPU wait" number the real GPU time of the frame.
/// </summary>
public sealed partial class SceneViewerPanelControl
{
    private const string NavTitle = "nav";

    // set during one Frame() call (see Frame / FrameImpl)
    private double _navT0, _navBuild, _navGeo, _navItems;
    private bool _navDrew, _navFull, _navHasNative;
    private DiligentRenderer.FrameStats _navNative;
    private int _navParts;
    private long _navTris;
    private int _navInputs;   // mouse moves + wheel notches handled so far (counted by OnMove / OnWheel)

    // the session (from the first frame of a movement until half a second without a drawn frame)
    private bool _navActive;
    private double _navLastDrawEnd, _navPrevStart, _navPrevDur, _navTypicalDur;
    private int _navInputsAtPrevDraw, _navHitchLinesThisSecond;
    private double _navPrevPause;
    private int _navPrevGc0, _navPrevGc1, _navPrevGc2;

    // the 1 s window
    private double _wStart, _wMinDur, _wMaxDur, _wMaxGap;
    private double _wSumDur, _wSumGap, _wSumBuild, _wSumGeo, _wSumItems, _wSumLock, _wSumRender, _wSumShadow, _wSumSubmit, _wSumHud, _wSumPresent, _wSumWait, _wSumPause;
    private double _wSkipCost, _wMaxSkipCost;
    private int _wDraws, _wFull, _wSkipped, _wHitches, _wHitchesUnlisted, _wInputsStart, _wNative;
    private long _wAlloc;
    private int _wGc0, _wGc1, _wGc2;

    // the previous frame's numbers (the fly log describes the gap BEFORE a frame, so the cause is in the frame before it)
    private double _navPrevBuild, _navPrevGeo, _navPrevItems;
    private DiligentRenderer.FrameStats _navPrevNative;
    private bool _navPrevHasNative;

    // ---- handler timing ----
    private double NavHandlerBegin()
    {
        StallWatch.Touch();
        return _clock.Elapsed.TotalSeconds;
    }

    /// <summary>Logs a mouse / wheel handler that kept the UI thread busy for more than 5 ms (it includes the frame it drew).</summary>
    private void NavSlow(string what, double start)
    {
        double ms = (_clock.Elapsed.TotalSeconds - start) * 1000;
        if (ms > 5)
            SparkyLogger.Log($"SLOW HANDLER: {what} took {ms:0.0} ms on the UI thread (mode {_mode}, selection {_sel.Count} clips)", NavTitle, DbgGroup);
    }

    // ---- where the time of BuildGeometry goes (logged when it takes more than 4 ms) ----
    private readonly System.Collections.Generic.List<(string Name, double Ms)> _geoMarks = [];
    private double _geoMarkT;

    private void GeoMarkReset()
    {
        _geoMarks.Clear();
        _geoMarkT = _clock.Elapsed.TotalSeconds;
    }

    private void GeoMark(string name)
    {
        double t = _clock.Elapsed.TotalSeconds;
        _geoMarks.Add((name, (t - _geoMarkT) * 1000));
        _geoMarkT = t;
    }

    private void GeoMarkEnd()
    {
        GeoMark("marquee");
        double total = 0;
        foreach (var m in _geoMarks)
            total += m.Ms;
        if (total > 4)
            SparkyLogger.Log($"BuildGeometry took {total:0.0} ms: " + string.Join(", ", _geoMarks.ConvertAll(m => $"{m.Name} {m.Ms:0.0}")) + $" (mode {_mode}, {_sel.Count} selected)", NavTitle, DbgGroup);
    }

    private void NavFrameBegin(double start)
    {
        _navT0 = start;
        _navBuild = _navGeo = _navItems = 0;
        _navDrew = _navFull = _navHasNative = false;
        _navNative = default;
    }

    private void NavFrameEnd(double start, long allocStart, bool cameraOnly)
    {
        double end = _clock.Elapsed.TotalSeconds;
        if (_navDrew)
            StallWatch.Touch(); // the stall watcher (canary + UI probe) runs while the viewer draws
        if (_flyLoop)
        {
            _navActive = false; // the WASD flight has its own log (title "fly")
            return;
        }

        double dur = end - start;
        if (!_navDrew)
        {
            if (_navActive)
            {
                _wSkipped++;
                _wSkipCost += dur;
                _wMaxSkipCost = Math.Max(_wMaxSkipCost, dur);
                if (end - _navLastDrawEnd > 0.5)
                    NavEnd(end);
            }
            return;
        }

        double lockT = _statLock, renderT = _statRender;
        double pause = GC.GetTotalPauseDuration().TotalSeconds;
        int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);

        if (!_navActive || start - _navLastDrawEnd > 0.5)
        {
            if (_navActive)
                NavEnd(end);
            NavStart(start, pause, g0, g1, g2);
        }
        else
        {
            double gap = start - _navPrevStart;
            double between = Math.Max(0, gap - _navPrevDur);       // the UI thread did something else between the two frames
            int inputsWaiting = _navInputs - _navInputsAtPrevDraw;  // mouse events handled since the previous drawn frame
            double pauseDelta = pause - _navPrevPause;

            _wDraws++;
            if (_navFull)
                _wFull++;
            _wSumDur += dur;
            _wSumGap += gap;
            _wMaxGap = Math.Max(_wMaxGap, gap);
            _wMinDur = Math.Min(_wMinDur, dur);
            _wMaxDur = Math.Max(_wMaxDur, dur);
            _wSumBuild += _navBuild;
            _wSumGeo += _navGeo;
            _wSumItems += _navItems;
            _wSumLock += lockT;
            _wSumRender += renderT;
            _wSumPause += pauseDelta;
            _wAlloc += GC.GetAllocatedBytesForCurrentThread() - allocStart;
            if (_navHasNative)
            {
                _wNative++;
                _wSumShadow += _navNative.ShadowMs;
                _wSumSubmit += Math.Max(0, _navNative.CanvasMs - _navNative.ShadowMs);
                _wSumHud += _navNative.OverlayMs;
                _wSumPresent += _navNative.PresentMs;
                _wSumWait += _navNative.WaitMs;
            }

            // a hitch: this frame took clearly longer than the typical one, or it came late while mouse events were waiting for it
            bool slow = _navTypicalDur > 0 && dur > _navTypicalDur * 1.5 && dur > 0.006;
            bool late = between > 0.012 && inputsWaiting >= 2;
            _navTypicalDur = _navTypicalDur == 0 ? dur : _navTypicalDur + (dur - _navTypicalDur) * 0.05;
            if (slow || late)
            {
                _wHitches++;
                if (_navHitchLinesThisSecond < 12)
                {
                    _navHitchLinesThisSecond++;
                    SparkyLogger.Log(NavHitchLine(dur, gap, between, inputsWaiting, pauseDelta, g0 - _navPrevGc0, g1 - _navPrevGc1, g2 - _navPrevGc2, lockT, renderT, cameraOnly, slow, late), NavTitle, DbgGroup);
                }
                else
                    _wHitchesUnlisted++;
            }
        }

        _navPrevStart = start;
        _navPrevDur = dur;
        _navLastDrawEnd = end;
        _navInputsAtPrevDraw = _navInputs;
        _navPrevPause = pause;
        _navPrevGc0 = g0; _navPrevGc1 = g1; _navPrevGc2 = g2;

        if (end - _wStart >= 1.0 && _wDraws > 0)
            NavSummary(end);
    }

    private void NavStart(double now, double pause, int g0, int g1, int g2)
    {
        _navActive = true;
        _navTypicalDur = 0;
        _navHitchLinesThisSecond = 0;
        _navPrevPause = pause;
        _navPrevGc0 = g0; _navPrevGc1 = g1; _navPrevGc2 = g2;
        NavResetWindow(now);

        string env(string name, string fallback) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : fallback;
        SparkyLogger.Log(
            $"navigation started ({_mode}) | surface {_surface.PixelSize.Width}x{_surface.PixelSize.Height} px | scene: {_renderItems.Count} items, {_navParts:N0} model parts, {_navTris:N0} triangles | " +
            $"ray traced shadows {(SceneSettings.Shadows ? "ON" : "off")} (quality {(SceneSettings.TrueRayTracedShadows ? "True (no hacks)" : SceneSettings.RtShadowQualityNames[SceneSettings.RtShadowQuality])}), cull distance {SceneSettings.CullDistance}, FOV {SceneSettings.FieldOfView} | " +
            $"present interval 0 (no vsync, set by the viewer every draw), MSAA {env("SPARKYEDIT_MSAA", "4 (default)")}, GPU wait {(env("SPARKYEDIT_GPU_WAIT", "0") == "0" ? "off" : "ON")} | " +
            $"GC: {(GCSettings.IsServerGC ? "server" : "workstation")}, latency mode {GCSettings.LatencyMode}",
            NavTitle, DbgGroup);
    }

    private void NavEnd(double now)
    {
        if (_wDraws > 0)
            NavSummary(now);
        SparkyLogger.Log("navigation stopped", NavTitle, DbgGroup);
        _navActive = false;
    }

    private void NavResetWindow(double now)
    {
        _wStart = now;
        _wMinDur = double.MaxValue;
        _wMaxDur = _wMaxGap = 0;
        _wSumDur = _wSumGap = _wSumBuild = _wSumGeo = _wSumItems = _wSumLock = _wSumRender = _wSumShadow = _wSumSubmit = _wSumHud = _wSumPresent = _wSumWait = _wSumPause = 0;
        _wSkipCost = _wMaxSkipCost = 0;
        _wDraws = _wFull = _wSkipped = _wHitches = _wHitchesUnlisted = _wNative = 0;
        _wAlloc = 0;
        _wInputsStart = _navInputs;
        _navHitchLinesThisSecond = 0;
        _wGc0 = GC.CollectionCount(0); _wGc1 = GC.CollectionCount(1); _wGc2 = GC.CollectionCount(2);
    }

    private string NavNativeText() => NavNativeText(_navNative, _navHasNative);

    private static string NavNativeText(DiligentRenderer.FrameStats n, bool has)
    {
        if (!has)
            return "n/a (rebuild SceneRenderer.dll: python BuildDlls.py --only renderer)";
        return $"ray tracing setup {n.ShadowMs:0.00} ms, scene submit {Math.Max(0, n.CanvasMs - n.ShadowMs):0.00} ms, hud/geometry {n.OverlayMs:0.00} ms, Present {n.PresentMs:0.00} ms, " +
               $"GPU wait {n.WaitMs:0.00} ms{(n.WaitMs == 0 ? " (off: SPARKYEDIT_GPU_WAIT=1 measures it)" : "")}, {n.Draws:N0} draws" +
               (n.GpuState == 2 ? $", GPU: ray tracing setup {n.GpuShadowMs:0.00} ms, scene {n.GpuSceneMs:0.00} ms, blit/HUD {n.GpuBlitMs:0.00} ms (total {n.GpuTotalMs:0.00} ms)" : "");
    }

    private string NavHitchLine(double dur, double gap, double between, int inputsWaiting, double pauseDelta, int gc0, int gc1, int gc2, double lockT, double renderT, bool cameraOnly, bool slow, bool late)
    {
        double typical = _navTypicalDur;
        // the biggest single cost of this frame names the cause
        (string Name, double Ms)[] parts =
        [
            ("scene build + hashing (clips resolved, scene rebuilt, change detection)", _navBuild * 1000),
            ("view geometry (grid, gizmos, outlines)", _navGeo * 1000),
            ("render items", _navItems * 1000),
            ("render lock held by another thread (camera viewer decode / present)", lockT * 1000),
            ("ray tracing setup", _navHasNative ? _navNative.ShadowMs : 0),
            ("scene submit (CPU side of the draw calls)", _navHasNative ? Math.Max(0, _navNative.CanvasMs - _navNative.ShadowMs) : 0),
            ("hud / geometry draw", _navHasNative ? _navNative.OverlayMs : 0),
            ("Present (waiting for vsync / for the GPU to catch up)", _navHasNative ? _navNative.PresentMs : 0),
            ("GPU wait", _navHasNative ? _navNative.WaitMs : 0),
            ("GC pause", pauseDelta * 1000),
        ];
        (string Name, double Ms) top = parts[0];
        foreach (var p in parts)
        {
            if (p.Ms > top.Ms)
                top = p;
        }
        string cause;
        if (late && !slow && between > 0.012)
            cause = $"UI thread busy elsewhere for {between * 1000:0.0} ms between two frames, {inputsWaiting} mouse events handled in a burst afterwards";
        else if (!_navHasNative && renderT * 1000 >= top.Ms)
            cause = $"draw + present took {renderT * 1000:0.0} ms (no native split: SceneRenderer.dll not rebuilt)";
        else
            cause = $"{top.Name} {top.Ms:0.0} ms";

        return
            $"HITCH ({_mode}{(cameraOnly ? ", camera only" : ", full scene rebuild")}{(_navFull ? ", scene re-uploaded" : "")}): frame {dur * 1000:0.0} ms (typical {typical * 1000:0.0}), gap since previous frame {gap * 1000:0.0} ms | CAUSE: {cause} | " +
            $"own: build {_navBuild * 1000:0.00}, geometry {_navGeo * 1000:0.00}, items {_navItems * 1000:0.00}, lock wait {lockT * 1000:0.00}, draw+present {renderT * 1000:0.00} | " +
            $"native: {NavNativeText()} | between frames {between * 1000:0.0} ms, {inputsWaiting} mouse events since the previous frame | GC +{gc0}/{gc1}/{gc2} (gen0/1/2), pause {pauseDelta * 1000:0.00} ms";
    }

    private void NavSummary(double now)
    {
        double n = _wDraws, secs = Math.Max(1e-3, now - _wStart);
        double avgDur = _wSumDur / n * 1000, avgGap = _wSumGap / n * 1000;
        double nat = Math.Max(1, _wNative);
        double build = _wSumBuild / n * 1000, geo = _wSumGeo / n * 1000, items = _wSumItems / n * 1000, lockMs = _wSumLock / n * 1000;
        double shadow = _wSumShadow / nat, submit = _wSumSubmit / nat, hud = _wSumHud / nat, present = _wSumPresent / nat, wait = _wSumWait / nat;
        double inputs = _navInputs - _wInputsStart;

        SparkyLogger.Log(
            $"{n / secs:0} fps ({_mode}) | frame avg {avgDur:0.0} ms (min {(_wMinDur == double.MaxValue ? 0 : _wMinDur * 1000):0.0}, max {_wMaxDur * 1000:0.0}), gap avg {avgGap:0.0} ms, max {_wMaxGap * 1000:0.0} ms | " +
            $"hitches {_wHitches}{(_wHitchesUnlisted > 0 ? $" ({_wHitchesUnlisted} not listed)" : "")} | mouse events {inputs / secs:0}/s, frames drawn {_wDraws} ({_wFull} full), skipped (nothing changed) {_wSkipped} costing avg {(_wSkipped > 0 ? _wSkipCost / _wSkipped * 1000 : 0):0.00} ms, max {_wMaxSkipCost * 1000:0.0} ms | " +
            $"avg per frame: build {build:0.00} ms, geometry {geo:0.00}, items {items:0.00}, lock wait {lockMs:0.00}" +
            (_wNative > 0 ? $", ray tracing setup {shadow:0.00}, scene submit {submit:0.00}, hud {hud:0.00}, Present {present:0.00}, GPU wait {wait:0.00}" : ", native split n/a") +
            $" | garbage {_wAlloc / n / 1024:0.0} KB/frame, GCs {GC.CollectionCount(0) - _wGc0}/{GC.CollectionCount(1) - _wGc1}/{GC.CollectionCount(2) - _wGc2} (gen0/1/2), pause {_wSumPause * 1000:0.0} ms",
            NavTitle, DbgGroup);

        SparkyLogger.Log("DIAG: " + NavDiagnosis(n, secs, avgDur, avgGap, build, geo, items, lockMs, shadow, submit, hud, present, wait, inputs), NavTitle, DbgGroup);
        NavResetWindow(now);
    }

    /// <summary>Names the biggest cost of the last second in words.</summary>
    private string NavDiagnosis(double n, double secs, double avgDur, double avgGap, double build, double geo, double items, double lockMs, double shadow, double submit, double hud, double present, double wait, double inputs)
    {
        double fps = n / secs;
        if (_wSumPause > 0.03)
            return $"the garbage collector paused the app for {_wSumPause * 1000:0} ms in this second ({_wAlloc / n / 1024:0} KB allocated per frame): allocations on the UI thread cause the hitches.";
        if (_wSkipped > 0 && _wSkipCost > 0.1 * secs)
            return $"frames that drew nothing still cost {_wSkipCost * 1000:0} ms in this second (scene hashing / change detection on every display frame).";

        (string Name, double Ms)[] stages =
        [
            ("scene build + hashing", build), ("view geometry", geo), ("render items", items), ("render lock wait", lockMs),
            ("ray tracing setup", shadow), ("scene submit", submit), ("hud / geometry draw", hud), ("Present", present), ("GPU wait", wait),
        ];
        (string Name, double Ms) top = stages[0];
        foreach (var s in stages)
        {
            if (s.Ms > top.Ms)
                top = s;
        }

        string common = $"biggest cost: {top.Name} {top.Ms:0.0} ms of a {avgDur:0.0} ms frame";
        switch (top.Name)
        {
            case "Present":
                if (inputs / secs > fps * 0.8 && _mode is not (Mode.None or Mode.Gizmo))
                    return $"{common}. Every mouse event draws a frame and every frame waits in Present on the UI thread ({fps:0} fps, {inputs / secs:0} events/s): the display refresh (or a GPU that is behind) paces the mouse, so the camera lags and stutters. " +
                           "The scene is drawn once per mouse event instead of once per display refresh; throttle the drags like the Look mode does (MinMouseFrame) or draw from the display loop.";
                return $"{common}. Present is waiting: either vsync (frame time ~ one refresh interval, min {_wMinDur * 1000:0.0} ms) or the GPU cannot finish the frame (scene: {_navTris:N0} triangles).";
            case "GPU wait":
                return $"{common}. The GPU itself needs this long for one frame (scene: {_navTris:N0} triangles in {_navParts:N0} parts, shadows {(SceneSettings.Shadows ? "ON" : "off")}). Overdraw of cut-out / transparent triangles (leaves, grass, water) is the usual reason: try the cull distance, a smaller surface or shadows off to see which one moves it.";
            case "ray tracing setup":
                return $"{common}. The ray tracing structures (TLAS) are updated while casters move or the cull distance changes the set of casters. Turn shadows off to compare.";
            case "scene submit":
                return $"{common}. The CPU cost of submitting {_navNative.Draws:N0} draw calls ({_navParts:N0} model parts) every frame; fewer / merged parts or culling on the CPU would help.";
            case "scene build + hashing":
                return $"{common}. Resolving the clips and hashing the scene is happening on every frame of the movement (full rebuild {_wFull} of {_wDraws} frames).";
            case "render lock wait":
                return $"{common}. The camera viewer (decode / present thread) holds the shared render lock; playback or scrubbing under the scene viewer competes with it.";
            default:
                return common + ".";
        }
    }
}
