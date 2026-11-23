namespace SparkyEdit.PlaybackPipeline.GpuRendering;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using SparkyEdit.EffectsPanel;

/// <summary>
/// The "EffectPerformance" group of the SparkyLogger: what the shader effects of the clips cost on the GPU, and HOW each layer's effect chain runs.
///
/// Why it exists: a layer's effect chain is split into PASSES (an effect that samples its input starts a pass, colour effects are fused into the pass in front of them) and the cost of a layer is the sum of its
/// passes. When an effect is slow, this log names it with its milliseconds. This log shows, once per second:
///   * a compact line: GPU ms per frame split into the effect layers, the multi pass textures, the pre passes, the plain colour draws, the clears and the blit; layers, covered pixels, ns per covered pixel;
///   * a detail block (when something changed, and every 10 s): per effect layer its chain, its mode (MULTI / PLAIN) and WHY, its passes with their GPU time, and every parameter value.
/// All GPU numbers are timestamp queries of the native renderer (ShadowPerf.h), read a few frames late. Needs a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed unsafe partial class DiligentRenderer
{
    private const string EffectPerfGroup = "EffectPerformance";

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SR_GetEffectChainDiag(IntPtr renderer);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SR_GetEffectClassReport(IntPtr renderer);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SR_GetEffectCompileReport(IntPtr renderer);

    private static bool s_effectDiagEntryPoint = true;
    private static bool s_effectClassEntryPoint = true; // the classification report of the renderer
    private static bool s_effectCompileEntryPoint = true; // Stage 8: the compile report of the effect pipelines
    private readonly HashSet<int> _efClassLogged = [];
    private bool _efClassifyAllDone;
    private static bool s_effectPerfOldDllNoted;
    private bool _efHeader;
    private string _efLastSignature = "";
    private int _efSecondsSinceDetail;

    private sealed class EfEntry
    {
        public int Id;
        public bool Failed;
        public float[] V = new float[16];
        public ShaderEffectDefinition? Def;
    }

    private sealed class EfLayer
    {
        public int Ordinal, Draw, Slot, W, H;
        public double CoverPx;
        public string Mode = "", Why = "";
        public List<EfEntry> Fx = [];

        // The plan of the chain (a "P" line of the native report): the passes it is split into.
        public bool HasPlan;
        public int PlanPasses, PlanTextures, PlanSkipped, PlanPad;
        public string PlanText = "";

        // What the pass renderer did with the layer (an "M" line of the native report).
        // MpState: "multi" = drawn as passes, "one" = the plan has one pass, "plain" = its effects did not run this frame (MpWhy says why).
        public bool HasMp;
        public string MpState = "", MpWhy = "";
        public int MpPasses, MpRan, MpSkipped;
        // Stage 3: size of the pass textures and of the layer's own picture, the quality of the frame ("final" = export, "preview"), and whether the budget lowered the size.
        public int MpW, MpH, MpSrcW, MpSrcH;
        public int MpFullW, MpFullH;          // Stage 4: the padded picture's own size (picture + room)
        public double MpPadX, MpPadY;         // Stage 4: the layer's room per side, in picture widths / heights (0 = none)
        public bool MpDegraded;
        public string MpQuality = "";
        public int MpBlur, MpBlurIdle;        // Stage 6: Gaussian Blur nodes that blurred / that had radius 0 (the picture went through unchanged)
        public string CacheState = "";      // Stage 9: "hit" | "miss" | "none" from the K line, "" = no K line
        public int CacheSaved;                // Stage 9: texture passes a hit did not run
        public string CacheWhy = "";
        public bool MpCompiling;              // Stage 8: a pipeline of the layer's passes was still compiling in the background in the sampled frame
    }

    private static string Ef(double v, string fmt = "0.00") => v.ToString(fmt, CultureInfo.InvariantCulture);

    /// <summary>Called once per second from LogShadowPerformance with the per phase deltas of the last second (see there). Never throws.</summary>
    private void LogEffectPerformance(ulong[] dn, ulong[] dc, ulong frames, double elapsedNs)
    {
        try
        {
            LogEffectCompiles(); // Stage 8: pipelines that finished compiling this second (also at start up, with no effect layer drawn yet)

            string[] names = s_spNames!;
            int P(string n) => Array.IndexOf(names, n);

            int iLayers = P("InfoFxLayers"), iFx = P("GpuFlatFx"), iScene = P("GpuScenePass");
            if (iLayers < 0 || iFx < 0 || iScene < 0)
            {
                if (!s_effectPerfOldDllNoted)
                {
                    s_effectPerfOldDllNoted = true;
                    SparkyLogger.Log("The effect performance log needs a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer).", "info", EffectPerfGroup);
                }
                return;
            }

            // nothing with effects was drawn this second: stay quiet (the next second with effects speaks again)
            if (dc[iLayers] == 0 || dn[iLayers] == 0)
                return;

            double frameCount = Math.Max(1.0, dc[iLayers]);
            double AvgMs(string n)
            {
                int i = P(n);
                return i >= 0 && dc[i] > 0 ? dn[i] / (double)dc[i] / 1e6 : 0.0;
            }
            double MaxMs(string n)
            {
                int i = P(n);
                return i >= 0 && _spMax != null ? _spMax[i] / 1e6 : 0.0;
            }
            double InfoAvg(string n)
            {
                int i = P(n);
                return i >= 0 && dc[i] > 0 ? dn[i] / (double)dc[i] : 0.0;
            }

            double scene = AvgMs("GpuScenePass");
            double fx = AvgMs("GpuFlatFx");
            double pre = AvgMs("GpuPrePasses");
            double colour = AvgMs("GpuColorDraws");
            double clear = AvgMs("GpuClear") + AvgMs("GpuLightUpload");
            double blit = AvgMs("GpuBlit");
            double tlas = AvgMs("GpuTlasBuild");
            double total = scene + blit + tlas;
            double layers = InfoAvg("InfoFxLayers");
            double coverPx = InfoAvg("InfoFxCoverPixels");
            double canvasPx = InfoAvg("InfoCanvasPixels");
            double secs = elapsedNs / 1e9;

            if (!_efHeader)
            {
                _efHeader = true;
                SparkyLogger.Log(
                    "HOW TO READ (once per second): GPU numbers are milliseconds per frame from GPU timestamp queries (read a few frames late). 'effect layers' = flat layers that run shader effects (Chroma Key, Glow ...), timed on their own (their last pass);\n" +
                    "  'multi pass textures' = every pass of those layers except the last one (drawn into textures); 'pre passes' = text / particles / Gaussian blur nodes; 'plain colour draws' = every other colour draw; 'clears' = canvas + depth clear + light upload.\n" +
                    "  mode MULTI = the chain is split into passes (an effect that samples its input starts a pass, colour effects are fused into the pass in front); every pass but the last draws into a texture, the last one onto the canvas. Cost of a layer = the sum of its passes; no effect is run again for another effect.\n" +
                    "  mode PLAIN = the effects of the layer did not run this frame; 'why' says which rule stopped them (a texture could not be made, the transition did not build, a pipeline was still compiling ...).\n" +
                    "  The detail block lists per effect layer: its chain, mode + why, its passes with GPU time, and every parameter. Layer numbers are the draw order of the effect layers within a frame (#3 = the 4th and every later one).\n" +
                    "  Compare against Windows Task Manager (GPU > 3D): the log is what the renderer itself measured, so a 3D % that the 'total' here does not explain is outside the renderer (compositor, other apps).\n" +
                    "  Needs a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer).", "info", EffectPerfGroup);
            }

            string title = $"renderer#{_spId} {(_d3d12 ? "D3D12" : "D3D11")}";
            var sb = new StringBuilder(512);
            sb.Append("frames=").Append(frames).Append(" (").Append(Ef(frames / Math.Max(0.001, secs), "0.0")).Append("/s) | GPU ms per frame: ")
              .Append("effect layers ").Append(Ef(fx)).Append(" (").Append(scene > 0 ? Ef(100.0 * fx / scene, "0") : "0").Append("% of the scene pass)")
              .Append(", multi pass textures ").Append(Ef(AvgMs("GpuMpPasses")))
              .Append(", pre passes ").Append(Ef(pre))
              .Append(", plain colour draws ").Append(Ef(colour))
              .Append(", clears ").Append(Ef(clear))
              .Append(", scene pass total ").Append(Ef(scene))
              .Append(", blit ").Append(Ef(blit))
              .Append(" => GPU frame ").Append(Ef(total)).Append(" ms (ceiling ").Append(total > 0 ? Ef(1000.0 / total, "0") : "-").Append(" fps)")
              .Append(" | effect layers/frame ").Append(Ef(layers, "0.0"))
              .Append(" | covered ").Append(Ef(coverPx / 1e6)).Append(" Mpx of ").Append(Ef(canvasPx / 1e6)).Append(" Mpx canvas");
            double mpLayers = InfoAvg("InfoMpLayers");
            if (mpLayers > 0 || InfoAvg("InfoMpPoolKB") > 0)
                sb.Append(" | multi pass: ").Append(Ef(mpLayers, "0.0")).Append(" layer(s) as passes, ").Append(Ef(InfoAvg("InfoMpTexPasses"), "0.0")).Append(" texture pass(es), ")
                  .Append(Ef(InfoAvg("InfoMpPixels") / 1e6)).Append(" Mpx written, pass pool ").Append(Ef(InfoAvg("InfoMpPoolKB") / 1024.0, "0.0")).Append(" MB of ").Append(Ef(InfoAvg("InfoMpBudgetKB") / 1024.0, "0"))
                  .Append(" MB budget, ").Append(Ef(InfoAvg("InfoMpScaled"), "0.0")).Append(" layer(s) with passes smaller than their picture, ").Append(Ef(InfoAvg("InfoMpDegraded"), "0.0")).Append(" lowered by the budget, ").Append(Ef(InfoAvg("InfoMpPadded"), "0.0")).Append(" with room around the picture (pad effects)");
            if (InfoAvg("InfoMpCacheHits") > 0 || InfoAvg("InfoMpCacheMisses") > 0 || InfoAvg("InfoMpCacheKB") > 0)
                sb.Append(" | cache: ").Append(Ef(InfoAvg("InfoMpCacheHits"), "0.0")).Append(" hit(s), ").Append(Ef(InfoAvg("InfoMpCacheMisses"), "0.0")).Append(" miss(es), ").Append(Ef(InfoAvg("InfoMpCacheSaved"), "0.0"))
                  .Append(" texture pass(es) saved, ").Append(Ef(InfoAvg("InfoMpCacheKB") / 1024.0, "0.0")).Append(" MB kept");
            if (InfoAvg("InfoGovLevel") > 0.01)
                sb.Append(" | governor: pass resolution lowered to ").Append(InfoAvg("InfoGovLevel") < 1.5 ? "x0.75" : "x0.5").Append(" (preview only, SPARKYEDIT_FX_GOVERNOR=0 turns it off)");
            if (InfoAvg("InfoMpOverBudget") > 0)
                sb.Append("\nWARNING: the effect pass textures do not fit SPARKYEDIT_FX_POOL_MB and could not be reduced (export never reduces them; in preview every layer is already at the smallest size).");
            if (coverPx > 0 && fx > 0)
                sb.Append(" | effect layers cost ").Append(Ef(fx * 1e6 / coverPx, "0.0")).Append(" ns per covered pixel");
            SparkyLogger.Log(sb.ToString(), title, EffectPerfGroup);

            // SPARKYEDIT_FX_DUMP=<folder>: a PNG of the finished frame next to this line (DiligentRenderer.EffectDump.cs)
            MaybeDumpEffectFrame(total, layers);

            LogEffectClasses();

            // ---- per layer detail ----
            string diag = "";
            if (s_effectDiagEntryPoint)
            {
                try
                {
                    diag = Marshal.PtrToStringAnsi(SR_GetEffectChainDiag(_handle)) ?? "";
                }
                catch (EntryPointNotFoundException)
                {
                    s_effectDiagEntryPoint = false;
                    SparkyLogger.Log("The per layer effect report needs a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer); only the GPU split above is available.", "info", EffectPerfGroup);
                }
            }
            if (diag.Length == 0)
                return;

            List<EfLayer> list = ParseEffectDiag(diag);
            if (list.Count == 0)
                return;

            string signature = string.Join("|", list.Select(l => l.Mode + ":" + string.Join(",", l.Fx.Select(f => f.Id)) + ":" + l.Why.GetHashCode() + ":" + l.MpState + l.MpWhy.GetHashCode()));
            if (signature == _efLastSignature && ++_efSecondsSinceDetail < 10)
                return;
            _efLastSignature = signature;
            _efSecondsSinceDetail = 0;

            var d = new StringBuilder(2048);
            d.Append("EFFECT LAYERS (").Append(list.Count).Append(" in the sampled frame; GPU times are the last second's average per frame):\n");
            foreach (EfLayer l in list)
            {
                string phase = "GpuFlatFx" + Math.Min(l.Ordinal, 3);
                double drawMs = AvgMs(phase);
                d.Append("  #").Append(l.Ordinal).Append(l.Ordinal >= 3 ? " (and later layers)" : "").Append(" | draw ").Append(l.Draw).Append(", slot ").Append(l.Slot)
                 .Append(" | source ").Append(l.W > 0 ? l.W + "x" + l.H : "size unknown (zero copy)").Append(" | covers ").Append(Ef(l.CoverPx / 1e6)).Append(" Mpx")
                 .Append(" | GPU ").Append(Ef(drawMs)).Append(" ms avg (the last pass, drawn onto the canvas)")
                 .Append(", worst draw ").Append(Ef(MaxMs(phase))).Append(" ms\n");
                d.Append("      chain: ").Append(string.Join(" -> ", l.Fx.Select(f => (f.Def?.Name ?? ("effect " + f.Id)) + (f.Failed ? " (DID NOT COMPILE, left out)" : "")))).Append('\n');
                d.Append("      mode: ").Append(l.Mode);
                if (l.Mode == "PLAIN")
                    d.Append(" | WHY: ").Append(l.HasMp && l.MpWhy.Length > 0 ? l.MpWhy : (l.Why.Length > 0 ? l.Why : "no usable effect"));
                d.Append('\n');
                if (l.Mode == "MULTI")
                    d.Append("      passes: ").Append(DescribeMulti(l, drawMs, AvgMs, l.Ordinal >= 3)).Append('\n');
                else
                    d.Append("      passes: none ran: the layer is drawn without its effects\n");
                if (l.CacheState == "hit")
                    d.Append("      cache: HIT, the passes before the last one were not run (").Append(l.CacheSaved).Append(" texture pass(es) saved this frame)\n");
                else if (l.CacheState == "miss")
                    d.Append("      cache: miss, the passes ran and their result is kept for the next frame\n");
                else if (l.CacheState == "none")
                    d.Append("      cache: not kept: ").Append(l.CacheWhy.Length > 0 ? l.CacheWhy : "unknown").Append('\n');
                if (l.HasMp && l.MpCompiling)
                    d.Append("      compiling: a pipeline of this layer is still compiling in the background; its pass is skipped (or the layer held back) until it is ready (see the \"pipelines\" lines)\n");
                if (l.HasPlan)
                    d.Append("      plan: ").Append(DescribePlan(l)).Append('\n');
                foreach (EfEntry f in l.Fx)
                    d.Append("      ").Append(f.Def?.Name ?? ("effect " + f.Id)).Append(": ").Append(DescribeParams(f)).Append('\n');
                d.Append("      cost: ").Append(CostModel(l)).Append('\n');
            }
            SparkyLogger.Log(d.ToString().TrimEnd('\n'), title + " layers", EffectPerfGroup);
            PaperLogChain(list); // Logger group "PaperDebug": the same report, for the layers that carry paper
        }
        catch (Exception ex)
        {
            SparkyLogger.Log("effect performance log failed: " + ex.Message, "info", EffectPerfGroup);
        }
    }

    private static List<EfLayer> ParseEffectDiag(string diag)
    {
        var result = new List<EfLayer>();
        Dictionary<int, ShaderEffectDefinition> byIndex = [];
        foreach (ShaderEffectDefinition def in EffectLibrary.All)
            byIndex[def.ShaderIndex] = def;

        foreach (string raw in diag.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (raw.StartsWith("P ", StringComparison.Ordinal))
            {
                ParsePlanLine(raw, result);
                continue;
            }
            if (raw.StartsWith("M ", StringComparison.Ordinal))
            {
                ParseMpLine(raw, result);
                continue;
            }
            if (raw.StartsWith("K ", StringComparison.Ordinal))
            {
                ParseCacheLine(raw, result);
                continue;
            }
            if (!raw.StartsWith("L ", StringComparison.Ordinal))
                continue;
            int whyAt = raw.IndexOf(" why=", StringComparison.Ordinal);
            int fxAt = raw.LastIndexOf(" fx=", StringComparison.Ordinal);
            if (whyAt < 0 || fxAt < whyAt)
                continue;

            var l = new EfLayer { Why = raw[(whyAt + 5)..fxAt] };
            string[] head = raw[..whyAt].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (head.Length > 1 && int.TryParse(head[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int ord))
                l.Ordinal = ord;
            foreach (string t in head.Skip(2))
            {
                int eq = t.IndexOf('=');
                if (eq < 0)
                    continue;
                string k = t[..eq], v = t[(eq + 1)..];
                switch (k)
                {
                    case "draw": int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out l.Draw); break;
                    case "slot": int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out l.Slot); break;
                    case "cover": double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out l.CoverPx); break;
                    case "mode": l.Mode = v; break;
                    case "src":
                        string[] wh = v.Split('x');
                        if (wh.Length == 2)
                        {
                            int.TryParse(wh[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out l.W);
                            int.TryParse(wh[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out l.H);
                        }
                        break;
                }
            }

            foreach (string item in raw[(fxAt + 4)..].Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                int colon = item.IndexOf(':');
                if (colon <= 0)
                    continue;
                string idText = item[..colon];
                var e = new EfEntry { Failed = idText.EndsWith('!') };
                if (!int.TryParse(idText.TrimEnd('!'), NumberStyles.Integer, CultureInfo.InvariantCulture, out e.Id))
                    continue;
                string[] vals = item[(colon + 1)..].Split(',');
                for (int i = 0; i < vals.Length && i < e.V.Length; i++)
                    float.TryParse(vals[i], NumberStyles.Float, CultureInfo.InvariantCulture, out e.V[i]);
                byIndex.TryGetValue(e.Id, out e.Def);
                l.Fx.Add(e);
            }
            result.Add(l);
        }
        return result;
    }

    /// <summary>"P draw=3 passes=2 tex=1 skipped=0 pad=1 plan=2|5": belongs to the "L" line with the same draw (it follows it).</summary>
    private static void ParsePlanLine(string raw, List<EfLayer> layers)
    {
        var p = new EfLayer();
        foreach (string t in raw.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1))
        {
            int eq = t.IndexOf('=');
            if (eq < 0)
                continue;
            string k = t[..eq], v = t[(eq + 1)..];
            switch (k)
            {
                case "draw": int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out p.Draw); break;
                case "passes": int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out p.PlanPasses); break;
                case "tex": int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out p.PlanTextures); break;
                case "skipped": int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out p.PlanSkipped); break;
                case "pad": int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out p.PlanPad); break;
                case "plan": p.PlanText = v; break;
            }
        }
        for (int i = layers.Count - 1; i >= 0; i--)
        {
            if (layers[i].Draw != p.Draw)
                continue;
            EfLayer l = layers[i];
            l.HasPlan = true;
            l.PlanPasses = p.PlanPasses;
            l.PlanTextures = p.PlanTextures;
            l.PlanSkipped = p.PlanSkipped;
            l.PlanPad = p.PlanPad;
            l.PlanText = p.PlanText;
            return;
        }
    }

    /// <summary>"M draw=3 state=multi passes=4 ran=3 skipped=0 size=1920x1080 ... why=": belongs to the "L" line with the same draw (it follows the "P" line).</summary>
    private static void ParseMpLine(string raw, List<EfLayer> layers)
    {
        int legAt = raw.IndexOf(" why=", StringComparison.Ordinal);
        if (legAt < 0)
            return;
        string whyText = raw[(legAt + 5)..];
        int draw = -1, passes = 0, ran = 0, skipped = 0, mpW = 0, mpH = 0, srcW = 0, srcH = 0, fullW = 0, fullH = 0, blur = 0, blurIdle = 0;
        double padX = 0, padY = 0;
        bool degraded = false, compiling = false;
        string state = "", quality = "";
        foreach (string t in raw[..legAt].Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1))
        {
            int eq = t.IndexOf('=');
            if (eq < 0)
                continue;
            string k = t[..eq], v = t[(eq + 1)..];
            switch (k)
            {
                case "draw": int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out draw); break;
                case "state": state = v; break;
                case "passes": int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out passes); break;
                case "ran": int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out ran); break;
                case "skipped": int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out skipped); break;
                case "size": ParseWxH(v, out mpW, out mpH); break;
                case "src": ParseWxH(v, out srcW, out srcH); break;
                case "full": ParseWxH(v, out fullW, out fullH); break;
                case "padx": double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out padX); break;
                case "pady": double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out padY); break;
                case "degraded": degraded = v == "1"; break;
                case "quality": quality = v; break;
                case "blur": int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out blur); break;
                case "blurIdle": int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out blurIdle); break;
                case "compiling": compiling = v == "1"; break;
            }
        }
        for (int i = layers.Count - 1; i >= 0; i--)
        {
            if (layers[i].Draw != draw)
                continue;
            EfLayer l = layers[i];
            l.HasMp = true;
            l.MpBlur = blur;
            l.MpBlurIdle = blurIdle;
            l.MpCompiling = compiling;
            l.MpState = state;
            l.MpPasses = passes;
            l.MpRan = ran;
            l.MpSkipped = skipped;
            l.MpWhy = whyText;
            l.MpW = mpW;
            l.MpH = mpH;
            l.MpSrcW = srcW;
            l.MpSrcH = srcH;
            l.MpFullW = fullW;
            l.MpFullH = fullH;
            l.MpPadX = padX;
            l.MpPadY = padY;
            l.MpDegraded = degraded;
            l.MpQuality = quality;
            return;
        }
    }

    /// <summary>Stage 9: "K draw=3 cache=hit saved=2 why=": what the static result cache did with the layer (the line follows the "M" line of the same draw).</summary>
    private static void ParseCacheLine(string raw, List<EfLayer> layers)
    {
        int whyAt = raw.IndexOf(" why=", StringComparison.Ordinal);
        if (whyAt < 0)
            return;
        int draw = -1, saved = 0;
        string cache = "";
        foreach (string t in raw[..whyAt].Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1))
        {
            int eq = t.IndexOf('=');
            if (eq < 0)
                continue;
            string k = t[..eq], v = t[(eq + 1)..];
            switch (k)
            {
                case "draw": int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out draw); break;
                case "cache": cache = v; break;
                case "saved": int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out saved); break;
            }
        }
        for (int i = layers.Count - 1; i >= 0; i--)
        {
            if (layers[i].Draw != draw)
                continue;
            EfLayer l = layers[i];
            l.CacheState = cache;
            l.CacheSaved = saved;
            l.CacheWhy = raw[(whyAt + 5)..];
            return;
        }
    }

    private static void ParseWxH(string v, out int w, out int h)
    {
        w = h = 0;
        int x = v.IndexOf('x');
        if (x > 0)
        {
            int.TryParse(v[..x], NumberStyles.Integer, CultureInfo.InvariantCulture, out w);
            int.TryParse(v[(x + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out h);
        }
    }

    /// <summary>
    /// The planned passes of a layer, in the same words as <see cref="DescribePasses"/>: "3 | P0 [Chroma Key] -> texture | P1 [Sharpen] -> texture | P2 [Glow + Vignette] -> canvas". The native plan text is
    /// passes separated by '|', effect ids joined by '+', B = Gaussian Blur (a native pass), '-' = an empty pass that only copies the last texture onto the canvas, T = the layer's transition (effects first, the transition last).
    /// </summary>
    private static string DescribePlan(EfLayer l)
    {
        var byId = l.Fx.GroupBy(f => f.Id).ToDictionary(g => g.Key, g => g.First());
        string Name(string idText)
        {
            bool host = idText.StartsWith('B');
            string digits = host ? idText[1..] : idText;
            string name = int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out int id) && byId.TryGetValue(id, out EfEntry? e) ? e.Def?.Name ?? ("effect " + id) : "effect " + digits;
            return host ? name + " (host blur pass)" : name;
        }

        string[] passes = l.PlanText.Split('|', StringSplitOptions.RemoveEmptyEntries);
        var sb = new StringBuilder();
        sb.Append(l.PlanPasses).Append(" pass(es), ").Append(l.PlanTextures).Append(" texture(s)");
        for (int i = 0; i < passes.Length; i++)
        {
            string target = i + 1 < passes.Length ? "texture" : "canvas";
            string what = passes[i] == "-" ? "copy of the last texture" : passes[i] == "T" ? "the transition (reads the last texture)" : string.Join(" + ", passes[i].Split('+').Select(Name));
            sb.Append(" | P").Append(i).Append(" [").Append(what).Append("] -> ").Append(target);
        }
        if (l.PlanSkipped > 0)
            sb.Append(" | ").Append(l.PlanSkipped).Append(" effect(s) left out (do not compile)");
        return sb.ToString();
    }

    /// <summary>
    /// Stage 1 of the multi pass plan: how the renderer classified every effect it knows (does it sample its input = it needs a pass of its own, does it use pad, is it animated). Each effect is printed ONCE,
    /// when it first shows up. SPARKYEDIT_FX_CLASSIFY_ALL=1 registers every effect of the library first (nothing is compiled by that), so the log has all of them and the SUMMARY line: the audit list.
    /// </summary>
    /// <summary>
    /// Stage 8: the pipelines that finished compiling since the last call (native "C" lines, then "S pending=.. held=.."), at most one log entry a second, group EffectPerformance:
    ///   pipelines: 2 finished, 1 still compiling | [Chroma Key] pass into a texture: 212.0 ms async | [Glow] one pass plan onto the canvas: 3.1 ms sync (RENDER THREAD WAITED)
    /// async = compiled on a worker thread (the clip showed without the effect meanwhile), sync = the render thread waited (SPARKYEDIT_FX_ASYNC=0, no device support, a thumbnail renderer),
    /// waited = the export waited for one still compiling. Never throws.
    /// </summary>
    private void LogEffectCompiles()
    {
        if (!s_effectCompileEntryPoint || _handle == IntPtr.Zero)
            return;
        try
        {
            string report = Marshal.PtrToStringAnsi(SR_GetEffectCompileReport(_handle)) ?? "";
            if (report.Length == 0)
                return;

            Dictionary<int, string> byIndex = [];
            foreach (ShaderEffectDefinition def in EffectLibrary.All)
                byIndex[def.ShaderIndex] = def.Name;

            var items = new List<string>();
            var paperItems = new List<string>(); // Logger group "PaperDebug": the pipelines whose chain holds paper
            string? paperName = PaperDebug.Enabled ? EffectLibrary.FindById(PaperDebug.EffectId)?.Name : null;
            var governorLines = new List<string>();
            int pending = 0, failed = 0, hitches = 0;
            ulong held = 0;
            foreach (string raw in report.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                if (raw.StartsWith("G ", StringComparison.Ordinal))
                {
                    string gl = "", gs = "", gm = "", gb = "", gw = "";
                    foreach (string t in raw.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1))
                    {
                        int eq = t.IndexOf('=');
                        if (eq < 0)
                            continue;
                        string k = t[..eq], v = t[(eq + 1)..];
                        if (k == "level") gl = v; else if (k == "scale") gs = v; else if (k == "ms") gm = v; else if (k == "budget") gb = v; else if (k == "why") gw = v;
                    }
                    governorLines.Add($"governor: pass resolution x{gs} (step {gl}): effects took {gm} ms of the {gb} ms budget ({(gw == "headroom" ? "room again, one step back up" : "over budget, one step down")})");
                    continue;
                }
                if (raw.StartsWith("S ", StringComparison.Ordinal))
                {
                    foreach (string t in raw.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1))
                    {
                        int eq = t.IndexOf('=');
                        if (eq < 0)
                            continue;
                        if (t[..eq] == "pending")
                            int.TryParse(t[(eq + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out pending);
                        else if (t[..eq] == "held")
                            ulong.TryParse(t[(eq + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out held);
                    }
                    continue;
                }
                if (!raw.StartsWith("C ", StringComparison.Ordinal))
                    continue;

                string key = "", how = "";
                double ms = 0;
                bool warm = false, ok = true;
                foreach (string t in raw.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1))
                {
                    int eq = t.IndexOf('=');
                    if (eq < 0)
                        continue;
                    string k = t[..eq], v = t[(eq + 1)..];
                    switch (k)
                    {
                        case "key": key = v; break;
                        case "ms": double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out ms); break;
                        case "how": how = v; break;
                        case "warm": warm = v == "1"; break;
                        case "ok": ok = v == "1"; break;
                    }
                }

                // key = "<id,id,...>[|depth][|offscreen][|mp]"
                string[] parts = key.Split('|');
                string who = key;
                if (parts.Length > 0)
                {
                    var names = new List<string>();
                    foreach (string s in parts[0].Split(',', StringSplitOptions.RemoveEmptyEntries))
                    {
                        bool known = int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int id) && byIndex.ContainsKey(id);
                        names.Add(known ? byIndex[id] : "effect " + s);
                    }
                    who = string.Join(" + ", names);
                }
                bool mp = Array.IndexOf(parts, "mp") >= 0, off = Array.IndexOf(parts, "offscreen") >= 0, depth = Array.IndexOf(parts, "depth") >= 0;
                string kind = mp ? (off ? "pass into a texture" : depth ? "last pass, depth tested" : "last pass onto the canvas")
                                 : (depth ? "one pass plan, depth tested" : "one pass plan onto the canvas");
                bool hitch = how == "sync" && ms > 2.0;
                if (!ok)
                    failed++;
                if (hitch)
                    hitches++;
                items.Add($"[{who}] {kind}{(warm ? ", warm up" : "")}: {Ef(ms, "0.0")} ms {how}{(ok ? "" : " FAILED (see the effect error)")}{(hitch ? " (RENDER THREAD WAITED)" : "")}");
                if (paperName != null && Array.IndexOf(who.Split(" + "), paperName) >= 0)
                    paperItems.Add(items[^1]);
            }

            if (governorLines.Count > 0)
                SparkyLogger.Log(string.Join("\n", governorLines), $"renderer#{_spId}", EffectPerfGroup);
            if (items.Count == 0 && held == 0)
                return;
            var sb = new StringBuilder(256);
            sb.Append("pipelines: ").Append(items.Count).Append(" finished");
            if (failed > 0)
                sb.Append(" (").Append(failed).Append(" failed)");
            sb.Append(", ").Append(pending).Append(" still compiling");
            if (held > 0)
                sb.Append(", ").Append(held).Append(" layer draw(s) held back until their pad pass was ready");
            if (hitches > 0)
                sb.Append("\nWARNING: ").Append(hitches).Append(" pipeline(s) compiled on the render thread (a frame hitch). Expected with SPARKYEDIT_FX_ASYNC=0; otherwise check the debug output for \"effect pipelines compile asynchronously\".");
            foreach (string item in items)
                sb.Append("\n  ").Append(item);
            SparkyLogger.Log(sb.ToString(), $"renderer#{_spId}", EffectPerfGroup);
            if (paperItems.Count > 0)
                PaperDebug.Log("PIPELINES with paper that finished compiling (a FAILED pipeline here means paper is left out of the clip):\n  " + string.Join("\n  ", paperItems), PaperTitle("5 pipelines"));
        }
        catch (EntryPointNotFoundException)
        {
            s_effectCompileEntryPoint = false; // an older SceneRenderer.dll: no compile report
        }
        catch (Exception ex)
        {
            SparkyLogger.Log("compile report failed: " + ex.Message, "info", EffectPerfGroup);
        }
    }

    private void LogEffectClasses()
    {
        if (!s_effectClassEntryPoint)
            return;
        try
        {
            if (!_efClassifyAllDone)
            {
                _efClassifyAllDone = true;
                if (Environment.GetEnvironmentVariable("SPARKYEDIT_FX_CLASSIFY_ALL") == "1")
                {
                    bool maskSupported = MaskSupported;
                    foreach (ShaderEffectDefinition def in EffectLibrary.All)
                    {
                        if (def.IsAudio || def.ShaderIndex < 1 || string.IsNullOrEmpty(def.Shader))
                            continue;
                        RegisterEffect(def, maskSupported);
                    }
                }
            }

            string report = Marshal.PtrToStringAnsi(SR_GetEffectClassReport(_handle)) ?? "";
            if (report.Length == 0)
                return;

            Dictionary<int, ShaderEffectDefinition> byIndex = [];
            foreach (ShaderEffectDefinition def in EffectLibrary.All)
                byIndex[def.ShaderIndex] = def;

            var sb = new StringBuilder();
            string summary = "";
            foreach (string line in report.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.StartsWith("SUMMARY", StringComparison.Ordinal))
                {
                    summary = line;
                    continue;
                }
                if (!line.StartsWith("id=", StringComparison.Ordinal))
                    continue;
                int sp = line.IndexOf(' ');
                if (sp < 0 || !int.TryParse(line[3..sp], NumberStyles.Integer, CultureInfo.InvariantCulture, out int id) || !_efClassLogged.Add(id))
                    continue;
                string name = byIndex.TryGetValue(id, out ShaderEffectDefinition? def2) ? def2.Name : "effect " + id;
                sb.Append("  ").Append(name.PadRight(22)).Append(line[sp..].TrimStart()).Append('\n');
                if (PaperDebug.IsPaper(def2))
                    PaperDebug.Log($"NATIVE CLASSIFICATION of paper: {line[sp..].TrimStart()}\n  samples=0 is expected (paper never calls Fetch, so it is fused into the pass in front of it); samples=1 means the native side believes it reads other pixels and gives it a pass of its own. anim=1 = it changes with time.", PaperTitle("5 classify"));
            }
            if (sb.Length == 0)
                return;
            SparkyLogger.Log(
                "EFFECT CLASSIFICATION (printed once per effect). samples=1: the effect reads its input picture at other places (Fetch), so it will be the FIRST effect of a pass of its own; samples=0: it only uses its own pixel and is fused into the pass in front of it.\n" +
                "  pad=1: the layer's quad is drawn bigger for it. anim=1: it changes with time (e.time) or the host rewrites its values every frame. host=1: Gaussian Blur, a native pass. Pad effects always show samples=1 here: the strength wrapper adds a Fetch call.\n" +
                sb.ToString().TrimEnd('\n') + "\n  " + summary,
                $"renderer#{_spId} classes", EffectPerfGroup);
        }
        catch (EntryPointNotFoundException)
        {
            s_effectClassEntryPoint = false;
            SparkyLogger.Log("The effect classification needs a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer).", "info", EffectPerfGroup);
        }
        catch (Exception ex)
        {
            SparkyLogger.Log("effect classification log failed: " + ex.Message, "info", EffectPerfGroup);
        }
    }

    private static string EfName(EfEntry f) => (f.Def?.Name ?? ("effect " + f.Id)) + (f.Failed ? " (failed, left out)" : "");

    /// <summary>
    /// A layer drawn as passes (mode MULTI): "4 | P0 [Chroma Key] -> texture 1920x1080, 0.31 ms | P1 [Sharpen] -> texture, 0.22 ms | P2 [Glow + Vignette] -> canvas, 0.40 ms".
    /// The texture passes come from the GpuMpPass0..5 phases (summed over all layers drawn as passes: exact when only one layer is, and the line says so when several are); the last pass is the canvas draw (GpuFlatFx).
    /// A plan with one pass (state=one) is drawn straight onto the canvas from the layer's own picture.
    /// </summary>
    private string DescribeMulti(EfLayer l, double drawMs, Func<string, double> avgMs, bool shared)
    {
        if (l.MpState == "one" || !l.HasPlan)
            return "1 | P0 [" + string.Join(" -> ", l.Fx.Select(EfName)) + "] -> canvas, " + Ef(drawMs) + " ms (the plan has one pass)";

        var byId = l.Fx.GroupBy(f => f.Id).ToDictionary(g => g.Key, g => g.First());
        string Name(string idText)
        {
            string digits = idText.StartsWith('B') ? idText[1..] : idText;
            return int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out int id) && byId.TryGetValue(id, out EfEntry? e) ? EfName(e) : "effect " + digits;
        }

        string[] passes = l.PlanText.Split('|', StringSplitOptions.RemoveEmptyEntries);
        string size = l.MpW > 0 ? l.MpW + "x" + l.MpH : (l.W > 0 ? l.W + "x" + l.H : "picture size");
        bool   padded  = l.MpPadX > 0 || l.MpPadY > 0;
        int    ownW    = l.MpFullW > 0 ? l.MpFullW : l.MpSrcW; // what "the picture's own size" is for the pass textures: the picture plus its room
        int    ownH    = l.MpFullH > 0 ? l.MpFullH : l.MpSrcH;
        string roomText = padded ? "room " + Ef(l.MpPadX * 100.0, "0.0") + "% x " + Ef(l.MpPadY * 100.0, "0.0") + "% per side (the textures cover picture + room)" : "";
        string sizeWhy = ownW > 0 && (l.MpW < ownW || l.MpH < ownH)
            ? " (" + (padded ? "picture + room " : "picture ") + ownW + "x" + ownH + (l.MpDegraded ? ", LOWERED to fit SPARKYEDIT_FX_POOL_MB" : ", " + (l.MpQuality == "final" ? "final" : "preview") + " size policy") + ")"
            : (l.MpQuality == "final" ? (padded ? " (final render: the padded picture's own size)" : " (final render: the picture's own size)") : "");
        var sb = new StringBuilder();
        sb.Append(passes.Length);
        for (int i = 0; i < passes.Length; i++)
        {
            bool last = i + 1 == passes.Length;
            bool present = passes[i] == "-"; // Stage 6: an empty last pass: the canvas pass draws the blur's result as it is
            bool trans = passes[i] == "T";   // Stage 7: the transition, drawn onto the canvas reading the texture the effects made
            bool host = passes[i].StartsWith('B'); // Stage 6: a Gaussian Blur node (a native pass; its texture is the picture reduced 2^k times)
            string what = present ? "draws the blur's result" : trans ? "Transition (after the effects)" : string.Join(" + ", passes[i].Split('+').Select(Name));
            string target = last ? "canvas, " + Ef(drawMs) + " ms" + (shared ? " (shared with later layers)" : "")
                                 : (host ? "texture (blurred, reduced)" : "texture " + size + " RGBA16F" + (i == 0 ? sizeWhy : "")) + ", " + Ef(avgMs("GpuMpPass" + Math.Min(i, 5))) + " ms" + (i >= 5 ? " (this and every later texture pass)" : "");
            sb.Append(" | P").Append(i).Append(" [").Append(what).Append("] -> ").Append(target);
        }
        if (padded)
            sb.Append(" | ").Append(roomText);
        if (l.MpSkipped > 0)
            sb.Append(" | ").Append(l.MpSkipped).Append(" pass(es) skipped: their pipeline did not build");
        if (l.MpBlur > 0 || l.MpBlurIdle > 0)
            sb.Append(" | Gaussian Blur: ").Append(l.MpBlur).Append(" node(s) blurred").Append(l.MpBlurIdle > 0 ? ", " + l.MpBlurIdle + " with radius 0 (passed through)" : "").Append(" at their place in the chain");
        sb.Append(" | pass times are summed over all layers drawn as passes in the frame");
        return sb.ToString();
    }

    private static string DescribeParams(EfEntry f)
    {
        if (f.Def == null)
            return "(unknown effect) raw floats " + string.Join(", ", f.V.Select(x => Ef(x, "0.###")));
        var parts = new List<string>();
        foreach (ShaderEffectParam p in f.Def.Params)
        {
            if (p.Hidden)
                continue;
            var vals = new List<string>();
            for (int c = 0; c < p.Count && p.Offset + c < f.V.Length; c++)
                vals.Add(Ef(f.V[p.Offset + c], "0.###"));
            parts.Add(p.Name + "=" + string.Join("/", vals) + (p.Unit ?? ""));
        }
        if (f.Def.HasStrength)
            parts.Add("Strength=" + Ef(f.V[ShaderEffectDefinition.StrengthSlot] * 100.0, "0") + "%");
        return string.Join(", ", parts);
    }

    /// <summary>What the layer's cost is made of (shown under the passes in the detail block).</summary>
    private static string CostModel(EfLayer l)
    {
        if (l.Mode == "MULTI")
            return "every effect's cost is paid once per pixel of its own pass; no effect is run again for another effect's samples. Layer cost = the sum of its passes (see passes:).";
        return "the effects did not run, so they cost nothing this frame (see WHY above).";
    }
}
