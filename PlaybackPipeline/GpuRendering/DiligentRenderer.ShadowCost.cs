namespace SparkyEdit.PlaybackPipeline.GpuRendering;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using SparkyEdit.PlaybackPipeline.SceneComposition;

/// <summary>
/// The "[ShadowCost]" block of the ShadowPerformance log: what shadows REALLY cost, as direct + indirect = net with an unexplained residual, plus a CPU block with the right labels.
///
/// How the numbers are made (all GPU numbers are timestamp queries of the native renderer, see ShadowPerf.h):
///   * Every measured frame is filed under the shadow state it was recorded in: Off (nothing shadow related runs), PrePassOnly (the depth pre pass only: early Z for the colour pass) and Full.
///     The renderer keeps separate sums, a histogram (min / median / p99) and a max for each state, and ignores the first frames after a state change.
///   * The A/B probe (F9 in the Scene Viewer, or SPARKYEDIT_SHADOW_AB=1 for an automatic run every 30 s) switches Off (1 s) -> PrePassOnly (1 s) -> back to the user's settings. The user's own
///     Scene Settings are never changed: the probe only overrides what the renderer does (SR_SetShadowCostForce) and puts it back.
///   * The block compares the latest Full numbers with the latest Off / PrePassOnly numbers and says how old they are.
///     DIRECT   = GPU phases that exist only because of shadows (category ShadowExclusive).
///     INDIRECT = what the other scene phases changed by (the colour draws get cheaper through early Z and dearer through the mask reads), measured against the Off baseline.
///     NET      = (TLAS interval + scene pass) in Full minus the same in Off. residual = NET - DIRECT - INDIRECT: GPU time that no timestamp segment explains (barriers, idle gaps).
///   * Percentages are of the GPU frame (TLAS interval + scene pass + blit as timestamped). The CPU numbers get no percentage of DrawTotal: that is ~90% PresentCall, i.e. waiting.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed unsafe partial class DiligentRenderer
{
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_ShadowPerfCategory(int phase);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_ShadowPerfReadState(IntPtr renderer, int state, ulong* ns, ulong* calls, ulong* maxNs, int capacity);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_ShadowPerfReadHist(IntPtr renderer, int state, int phase, uint* buckets, int capacity);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetShadowCostForce(IntPtr renderer, int state);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_GetShadowCostState(IntPtr renderer);

    private static bool s_scEntryPoint = true; // false with a SceneRenderer.dll from before the shadow cost accounting

    // ======================================================== A/B probe: Off -> PrePassOnly -> the user's settings
    private const int AbMinFrames = 12;        // a state is kept for at least this many frames (the native side drops the first 4, the GPU numbers arrive a few frames late)
    private const double AbDwellSeconds = 1.0; // ... and at least this long
    private int _abPhase = -1;                 // -1 idle, 0 = Off running, 1 = PrePassOnly running
    private long _abPhaseT0;
    private int _abPhaseFrames;
    private long _abNextAuto;
    private static readonly bool s_abAuto = Environment.GetEnvironmentVariable("SPARKYEDIT_SHADOW_AB") == "1";
    private static readonly double s_abPeriodSeconds = double.TryParse(Environment.GetEnvironmentVariable("SPARKYEDIT_SHADOW_AB_PERIOD"), NumberStyles.Float, CultureInfo.InvariantCulture, out double ap) && ap >= 5.0 ? ap : 30.0;

    /// <summary>The A/B probe is running: the caller must keep redrawing so the GPU timing keeps coming (like <see cref="RtBenchActive"/>).</summary>
    public bool ShadowAbActive => _abPhase >= 0;

    /// <summary>Starts one A/B run (Off 1 s, pre pass only 1 s, then back to the user's settings). Does nothing when one is running, the renderer has no ray traced shadows, or the DLL is old.</summary>
    public void StartShadowAb()
    {
        if (_abPhase >= 0 || _handle == IntPtr.Zero || !s_scEntryPoint)
            return;
        try
        {
            if (SR_RayTracedShadowsSupported(_handle) == 0 || !SceneSettings.Shadows || BenchShadowsOff)
            {
                SparkyLogger.Log("Shadow A/B probe not started: ray traced shadows are off or not supported here (turn them on in Scene Settings first).", "info", "ShadowPerformance");
                return;
            }
            _abPhase = 0;
            _abPhaseT0 = System.Diagnostics.Stopwatch.GetTimestamp();
            _abPhaseFrames = 0;
            SR_SetShadowCostForce(_handle, 0);
            SparkyLogger.Log("Shadow A/B probe started: shadows Off for ~1 s, then depth pre pass only for ~1 s, then back to your settings. Keep the camera and the scene still. Your Scene Settings are not changed.", "info", "ShadowPerformance");
        }
        catch (EntryPointNotFoundException)
        {
            s_scEntryPoint = false;
        }
    }

    /// <summary>Called after every frame (LogShadowPerf): advances the A/B probe and starts an automatic one when SPARKYEDIT_SHADOW_AB=1.</summary>
    private void ShadowAbTick()
    {
        if (_handle == IntPtr.Zero || !s_scEntryPoint)
            return;
        try
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (_abPhase < 0)
            {
                if (!s_abAuto)
                    return;
                if (_abNextAuto == 0)
                    _abNextAuto = now + (long)(5.0 * System.Diagnostics.Stopwatch.Frequency); // the first run 5 s after the first frame
                else if (now >= _abNextAuto)
                {
                    _abNextAuto = now + (long)(s_abPeriodSeconds * System.Diagnostics.Stopwatch.Frequency);
                    StartShadowAb();
                }
                return;
            }

            _abPhaseFrames++;
            double sec = (now - _abPhaseT0) / (double)System.Diagnostics.Stopwatch.Frequency;
            if (sec < AbDwellSeconds || _abPhaseFrames < AbMinFrames)
                return;
            _abPhaseT0 = now;
            _abPhaseFrames = 0;
            if (_abPhase == 0)
            {
                _abPhase = 1;
                SR_SetShadowCostForce(_handle, 1);
            }
            else
            {
                _abPhase = -1;
                SR_SetShadowCostForce(_handle, -1); // back to exactly what the settings say
            }
        }
        catch (EntryPointNotFoundException)
        {
            s_scEntryPoint = false;
            _abPhase = -1;
        }
    }

    // ======================================================== the [ShadowCost] block
    private const int ScStates = 3; // 0 Off, 1 PrePassOnly, 2 Full (SparkyPerf::CostStateId)
    private const int ScHistBuckets = 128;
    private const int ScRingWindows = 5; // the percentiles are taken over the last 5 windows of a state ("averaged over several seconds")

    private sealed class ScSnap
    {
        public double[] AvgUs = Array.Empty<double>(); // per phase: average microseconds per measured frame of that state (frames where the phase did not run count as 0)
        public ulong Frames;                            // measured frames the average is made of
        public long Stamp;                              // Stopwatch timestamp of the window
    }

    private readonly ulong[][] _scPrevNs = new ulong[ScStates][], _scPrevCalls = new ulong[ScStates][];
    private readonly ScSnap?[] _scLatest = new ScSnap?[ScStates];
    private readonly uint[][][] _scPrevHist = new uint[ScStates][][];                // [state][tracked phase] cumulative histogram at the last read
    private readonly Queue<uint[]>[][] _scHistRing = new Queue<uint[]>[ScStates][];  // [state][tracked phase] the histogram deltas of the last windows
    private readonly Queue<double>[][] _scMaxRing = new Queue<double>[ScStates][];   // [state][tracked phase] max us of the last windows
    private bool _scReady;
    private int[] _scCat = Array.Empty<int>();
    private int[] _scTracked = Array.Empty<int>(); // the phases that get min / median / p99 / max
    private int _iTlas, _iScene, _iBlit, _iPrepass, _iMaskDepth, _iMaskTrace, _iDenoise, _iDenoiseH, _iDenoiseV, _iUpsample, _iColor, _iFrameCount;
    private int _iDrawTotal, _iPresent, _iRtTotal, _iPrepassRec, _iMaskTotal;

    private static int ScIndex(string name) => Array.IndexOf(s_spNames!, name);

    private void ScInit()
    {
        int n = s_spNames!.Length;
        _scCat = new int[n];
        for (int i = 0; i < n; i++)
            _scCat[i] = SR_ShadowPerfCategory(i);
        _iTlas = ScIndex("GpuTlasBuild"); _iScene = ScIndex("GpuScenePass"); _iBlit = ScIndex("GpuBlit");
        _iPrepass = ScIndex("GpuPrepass"); _iMaskDepth = ScIndex("GpuMaskDepthResolve"); _iMaskTrace = ScIndex("GpuMaskTrace");
        _iDenoise = ScIndex("GpuMaskDenoise"); _iDenoiseH = ScIndex("GpuMaskDenoiseH"); _iDenoiseV = ScIndex("GpuMaskDenoiseV");
        _iUpsample = ScIndex("GpuMaskUpsample"); _iColor = ScIndex("GpuColorDraws"); _iFrameCount = ScIndex("FrameCount");
        _iDrawTotal = ScIndex("DrawTotal"); _iPresent = ScIndex("PresentCall"); _iRtTotal = ScIndex("RtShadowTotal");
        _iPrepassRec = ScIndex("PrepassRecord"); _iMaskTotal = ScIndex("MaskPassTotal");
        _scTracked = new[] { _iScene, _iPrepass, _iMaskDepth, _iMaskTrace, _iDenoise, _iUpsample, _iColor, _iTlas };
        for (int st = 0; st < ScStates; st++)
        {
            _scPrevNs[st] = new ulong[n];
            _scPrevCalls[st] = new ulong[n];
            _scPrevHist[st] = new uint[_scTracked.Length][];
            _scHistRing[st] = new Queue<uint[]>[_scTracked.Length];
            _scMaxRing[st] = new Queue<double>[_scTracked.Length];
            for (int k = 0; k < _scTracked.Length; k++)
            {
                _scPrevHist[st][k] = new uint[ScHistBuckets];
                _scHistRing[st][k] = new Queue<uint[]>();
                _scMaxRing[st][k] = new Queue<double>();
            }
        }
        _scReady = true;
    }

    private static string F0(double v) => Math.Round(v).ToString("0", CultureInfo.InvariantCulture);
    private static string Pct(double us, double frameUs) => frameUs > 0 ? (100.0 * us / frameUs).ToString("0.0", CultureInfo.InvariantCulture) + "%" : "-";
    private static string Age(long stamp, long now) => ((now - stamp) / (double)System.Diagnostics.Stopwatch.Frequency).ToString("0", CultureInfo.InvariantCulture) + " s old";

    /// <summary>min / median / p99 from the summed histograms of the last windows (a bucket is ~19% wide: the numbers are good to about 10%), max from the biggest sample.</summary>
    private string ScDistribution(int state, int tracked)
    {
        var ring = _scHistRing[state][tracked];
        long total = 0;
        var sum = new long[ScHistBuckets];
        foreach (uint[] h in ring)
            for (int b = 0; b < ScHistBuckets; b++) { sum[b] += h[b]; total += h[b]; }
        if (total == 0)
            return "-";
        static double Mid(int b) => b <= 0 ? 0.5 : 1.0 * Math.Pow(2.0, (b - 1) / 4.0 + 0.125); // microseconds, middle of the bucket (geometric)
        int minB = 0;
        while (minB < ScHistBuckets - 1 && sum[minB] == 0) minB++;
        long c = 0; int medB = 0, p99B = 0; bool gotMed = false, gotP99 = false;
        for (int b = 0; b < ScHistBuckets; b++)
        {
            c += sum[b];
            if (!gotMed && c * 2 >= total) { medB = b; gotMed = true; }
            if (!gotP99 && c * 100 >= total * 99) { p99B = b; gotP99 = true; }
        }
        double max = 0;
        foreach (double m in _scMaxRing[state][tracked])
            max = Math.Max(max, m);
        return $"{F0(Mid(minB))} / {F0(Mid(medB))} / {F0(Mid(p99B))} / {F0(max)}";
    }

    private void LogShadowCost(ulong[] dn, ulong[] dc, ulong frames, double elapsedNs)
    {
        if (!s_scEntryPoint || _handle == IntPtr.Zero)
            return;
        try
        {
            if (!_scReady)
            {
                ScInit();
                // the first call only takes the baseline of the per state sums
                ReadStates(firstCall: true, out _);
                return;
            }
            ReadStates(firstCall: false, out bool anyNew);
            long now = System.Diagnostics.Stopwatch.GetTimestamp();

            ScSnap? full = _scLatest[2];
            if (full == null || frames == 0 || _iScene < 0)
                return; // no Full frame measured yet (shadows off in the settings, or no GPU timing)

            ScSnap? off = _scLatest[0], pre = _scLatest[1];
            double[] F = full.AvgUs;
            double gpuFrame = F[_iTlas] + F[_iScene] + F[_iBlit];
            double fps = frames / (elapsedNs / 1e9);
            var sb = new StringBuilder(2600);
            var inv = CultureInfo.InvariantCulture;

            sb.Append("[ShadowCost] ").Append(fps.ToString("0", inv)).Append(" fps | GPU frame ").Append((gpuFrame / 1000.0).ToString("0.0", inv)).Append(" ms (timestamped: TLAS interval + scene pass + blit, Full state, ")
              .Append(full.Frames).Append(" frames) | baseline Off: ").Append(off != null ? Age(off.Stamp, now) + ", " + off.Frames + " frames" : "none")
              .Append(" | pre pass only: ").Append(pre != null ? Age(pre.Stamp, now) + ", " + pre.Frames + " frames" : "none");
            if (ShadowAbActive)
                sb.Append(" | A/B probe running: the other numbers of this second are mixed, the GPU rows are exact");
            sb.Append('\n');
            sb.Append(" us/frame = average per measured frame. min / median / p99 / max in us over the last ").Append(ScRingWindows).Append(" windows of the Full state (min / median / p99 are histogram buckets, good to ~10%).\n");

            const int W = 44;
            void Row(string label, string us, string pct, string dist = "")
            {
                sb.Append(label.PadRight(W)).Append(us.PadLeft(8)).Append(pct.PadLeft(9));
                if (dist.Length > 0) sb.Append("   ").Append(dist);
                sb.Append('\n');
            }

            // ---- DIRECT: GPU phases that only exist because of shadows (children of the scene pass tagged ShadowExclusive), plus the TLAS interval as a delta against Off
            sb.Append(" DIRECT (GPU, shadow exclusive)".PadRight(W)).Append("us/frame".PadLeft(8)).Append("% GPU frm".PadLeft(9)).Append("   min / median / p99 / max\n");
            double direct = 0;
            int ScTrackedIndex(int phase) => Array.IndexOf(_scTracked, phase);
            void DirectRow(string label, int phase, int indent = 3)
            {
                if (phase < 0) return;
                double v = F[phase] - (off != null ? off.AvgUs[phase] : 0);
                int tk = ScTrackedIndex(phase);
                Row(new string(' ', indent) + label, F0(v), Pct(v, gpuFrame), tk >= 0 ? ScDistribution(2, tk) : "");
            }
            var scenePassKids = new List<int>();
            for (int p = 0; p < s_spNames!.Length; p++)
                if (s_spParent![p] == _iScene && s_spKind![p] == 1)
                    scenePassKids.Add(p);
            foreach (int p in scenePassKids)
            {
                if (_scCat[p] != 1) continue;
                double v = F[p] - (off != null ? off.AvgUs[p] : 0);
                direct += v;
                if (p == _iDenoise)
                {
                    int tk = ScTrackedIndex(p);
                    Row("   MaskDenoise (H / V " + F0(F[_iDenoiseH]) + " / " + F0(F[_iDenoiseV]) + ")", F0(v), Pct(v, gpuFrame), tk >= 0 ? ScDistribution(2, tk) : "");
                }
                else
                    DirectRow(s_spNames[p].Substring(3), p);
            }
            double tlasDelta = F[_iTlas] - (off != null ? off.AvgUs[_iTlas] : 0);
            direct += tlasDelta;
            {
                int tk = ScTrackedIndex(_iTlas);
                Row("   TlasBuild (delta vs Off" + (off == null ? ", RAW: includes unrelated frame start work" : "") + ")", F0(tlasDelta), Pct(tlasDelta, gpuFrame), tk >= 0 ? ScDistribution(2, tk) : "");
            }
            Row(" direct total", F0(direct), Pct(direct, gpuFrame));

            if (off == null)
            {
                sb.Append(" INDIRECT / NET: no Off baseline yet. Press F9 in the Scene Viewer (one A/B probe, ~3 s) or start with SPARKYEDIT_SHADOW_AB=1 (one every ").Append(s_abPeriodSeconds.ToString("0", inv)).Append(" s).\n");
            }
            else
            {
                // ---- INDIRECT: what the scene phases that are not shadow work did differently with shadows on
                sb.Append(" INDIRECT (A/B vs Off baseline)\n");
                double indirect = 0;
                double colorDelta = F[_iColor] - off.AvgUs[_iColor];
                indirect += colorDelta;
                {
                    int tk = ScTrackedIndex(_iColor);
                    Row("   ColorDraws delta", F0(colorDelta), Pct(colorDelta, gpuFrame), tk >= 0 ? ScDistribution(2, tk) : "");
                }
                if (pre != null)
                {
                    double earlyZ = pre.AvgUs[_iColor] - off.AvgUs[_iColor];
                    double maskRead = F[_iColor] - pre.AvgUs[_iColor];
                    Row("     of which early Z (pre pass only - Off)", F0(earlyZ), Pct(earlyZ, gpuFrame));
                    Row("     of which mask reads (Full - pre pass only)", F0(maskRead), Pct(maskRead, gpuFrame));
                }
                double otherScene = 0;
                foreach (int p in scenePassKids)
                {
                    if (_scCat[p] == 1 || p == _iColor) continue;
                    otherScene += F[p] - off.AvgUs[p]; // clear + light constants, blended parts, view geometry, MSAA resolve
                }
                indirect += otherScene;
                Row("   other scene phases delta (setup, blended, ...)", F0(otherScene), Pct(otherScene, gpuFrame));
                Row(" indirect total", F0(indirect), Pct(indirect, gpuFrame));

                double net = (F[_iTlas] + F[_iScene]) - (off.AvgUs[_iTlas] + off.AvgUs[_iScene]);
                double residual = net - direct - indirect;
                Row(" NET = (TLAS + scene pass)(Full) - (Off)", F0(net), Pct(net, gpuFrame));
                Row(" unexplained residual", F0(residual), Pct(residual, gpuFrame));
                sb.Append("   residual near 0: the accounting is complete. Large: time in no timestamp segment (barriers, idle gaps, cache effects, extra mask bind work in the colour shaders): put a PIX / Nsight capture on it.\n");
            }

            // ---- CPU: wall clock of the render thread, per frame, all states of this window mixed
            double per = frames;
            double draw = _iDrawTotal >= 0 ? dn[_iDrawTotal] / per / 1000.0 : 0;
            double wait = _iPresent >= 0 ? dn[_iPresent] / per / 1000.0 : 0;
            bool gpuBound = draw > 0 && wait > 0.5 * draw;
            double cpuShadow = 0;
            foreach (int p in new[] { _iRtTotal, _iPrepassRec, _iMaskTotal })
                if (p >= 0) cpuShadow += dn[p] / per / 1000.0;
            sb.Append(gpuBound ? " CPU shadow work (render thread, off the critical path while GPU-bound)\n" : " CPU shadow work (render thread, ON the critical path: the CPU is the limit)\n");
            Row("   RtShadowTotal (casters, lights, TLAS)", F0(_iRtTotal >= 0 ? dn[_iRtTotal] / per / 1000.0 : 0), "");
            Row("   PrepassRecord (recording the pre pass)", F0(_iPrepassRec >= 0 ? dn[_iPrepassRec] / per / 1000.0 : 0), "");
            Row("   MaskPassTotal (recording the mask pass)", F0(_iMaskTotal >= 0 ? dn[_iMaskTotal] / per / 1000.0 : 0), "");
            Row("   CPU shadow total", F0(cpuShadow), "");
            Row("   CPU waiting on GPU (PresentCall)", F0(wait), "");
            Row("   Draw call, whole (DrawTotal)", F0(draw), "");
            sb.Append("   (CPU numbers have no % of DrawTotal: most of it is PresentCall waiting. They are the Full state unless an A/B probe ran in this window.)\n");

            SparkyLogger.Log(sb.ToString().TrimEnd('\n'), $"renderer#{_spId} {(_d3d12 ? "D3D12" : "D3D11")}", "ShadowPerformance");
        }
        catch (EntryPointNotFoundException)
        {
            s_scEntryPoint = false;
            SparkyLogger.Log("The [ShadowCost] block needs a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer).", "Renderer");
        }

        // reads the per state sums, turns the window's difference into the latest snapshot of every state with enough frames, and keeps the histograms of the tracked phases
        void ReadStates(bool firstCall, out bool any)
        {
            any = false;
            int n = s_spNames!.Length;
            var cn = new ulong[n]; var cc = new ulong[n]; var cm = new ulong[n];
            long stamp = System.Diagnostics.Stopwatch.GetTimestamp();
            for (int st = 0; st < ScStates; st++)
            {
                int got;
                fixed (ulong* pn = cn) fixed (ulong* pc = cc) fixed (ulong* pm = cm)
                    got = SR_ShadowPerfReadState(_handle, st, pn, pc, pm, n);
                if (got != n) continue;
                // histograms of the tracked phases (cumulative since the start): the window's difference goes into the ring
                for (int k = 0; k < _scTracked.Length; k++)
                {
                    if (_scTracked[k] < 0) continue;
                    var cur = new uint[ScHistBuckets];
                    fixed (uint* ph = cur)
                        SR_ShadowPerfReadHist(_handle, st, _scTracked[k], ph, ScHistBuckets);
                    var delta = new uint[ScHistBuckets];
                    long cnt = 0;
                    for (int b = 0; b < ScHistBuckets; b++) { delta[b] = cur[b] - _scPrevHist[st][k][b]; cnt += delta[b]; }
                    _scPrevHist[st][k] = cur;
                    if (firstCall || cnt == 0) continue;
                    _scHistRing[st][k].Enqueue(delta);
                    _scMaxRing[st][k].Enqueue(cm[_scTracked[k]] / 1000.0);
                    while (_scHistRing[st][k].Count > ScRingWindows) { _scHistRing[st][k].Dequeue(); _scMaxRing[st][k].Dequeue(); }
                }
                ulong fr = cc[_iScene] - _scPrevCalls[st][_iScene]; // measured (and settled) frames of this state in the window
                if (!firstCall && fr >= 3)
                {
                    var snap = new ScSnap { Frames = fr, Stamp = stamp, AvgUs = new double[n] };
                    for (int i = 0; i < n; i++)
                        snap.AvgUs[i] = (double)(cn[i] - _scPrevNs[st][i]) / fr / 1000.0; // frames in which a phase did not run count as 0
                    _scLatest[st] = snap;
                    any = true;
                }
                Array.Copy(cn, _scPrevNs[st], n);
                Array.Copy(cc, _scPrevCalls[st], n);
            }
        }
    }
}
