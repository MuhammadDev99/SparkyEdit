namespace SparkyEdit.PlaybackPipeline.GpuRendering;

using SparkyEdit.EffectsPanel;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

/// <summary>
/// The renderer's half of the Logger group "PaperDebug" (see <see cref="PaperDebug"/> for the whole trail). Everything here is read-only and wrapped in try/catch: it can never break a frame.
///   * stage 3  <see cref="PaperLogUpload"/>       the image set upload
///   * stage 4  <see cref="PaperLogRegistered"/>   the HLSL was handed to the native renderer
///   * stage 5  <see cref="PaperLogCompileState"/> the compile result (the chain is compiled on the first draw, not at registration)
///   * stage 6  <see cref="LogPaperFrame"/>        one entry whenever what is drawn for a paper layer CHANGES (picture, opacity, values, chain, GPU state of the images)
///   * stage 7  the canvas probe inside <see cref="LogPaperFrame"/>: the finished canvas is read back and measured, so "black" is a measurement, not an impression.
/// The probe waits for the GPU, so it is rationed: the first 3 frames after paper appears, then at most one every 2 s (one every 0.25 s while a value changes), 120 per renderer.
/// SPARKY_PAPERDEBUG_PROBE=0 turns it off.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed unsafe partial class DiligentRenderer
{
    private string _paperSignature = "";
    private int _paperLogCount;
    private bool _paperPresent;
    private int _paperFrames;
    private long _paperProbeTicks;
    private int _paperProbeCount;
    private bool _paperProbeFailNoted;
    private byte[]? _paperProbeBuf;
    private bool _paperCompileChecked;
    private bool _paperErrorLogged;
    private float[]? _paperLastSent; // the floats of the first paper layer of the last frame, to compare with what the native side reports

    // own renderer number: _spId stays 0 while the performance log is off, so every renderer used to be "renderer#0"
    private static int s_paperRendererCounter;
    private int _paperId;
    private long _paperDiagTicks, _paperFirstTicks;
    private string _paperDiagSig = "";
    private bool _paperDumpLate;
    private int _paperProbeOk, _paperProbeFails;

    private string PaperTitle(string stage)
    {
        if (_paperId == 0)
            _paperId = System.Threading.Interlocked.Increment(ref s_paperRendererCounter);
        return $"renderer{_paperId} (0x{(long)_handle:X}) {stage}";
    }

    /// <summary>The index of paper in the layer's effect chain, or -1.</summary>
    private static int FindPaper(RenderLayer layer)
    {
        IReadOnlyList<LayerEffect>? fx = layer.ShaderEffects;
        if (fx == null)
            return -1;
        for (int k = 0; k < fx.Count; k++)
            if (PaperDebug.IsPaper(fx[k].Def))
                return k;
        return -1;
    }

    // ------------------------------------------------------------------ stage 3: the image set upload

    private void PaperLogUpload(ShaderEffectDefinition def, EffectImageSet set, string what)
        => PaperDebug.Log($"effect '{def.Id}', image set '{set.Name}' (slot {set.Slot}): {what}", PaperTitle("3 upload"));

    // ------------------------------------------------------------------ stage 4: registering the HLSL

    private void PaperLogRegistered(ShaderEffectDefinition def, bool maskSupported, string gpuSource, int result)
    {
        try
        {
            var sb = new StringBuilder(512);
            sb.Append("SR_RegisterEffectShader(effect index ").Append(def.ShaderIndex).Append(") returned ").Append(result).Append(result == 1 ? " (accepted)" : " (!! REFUSED: the renderer or the source was missing)")
              .Append(" | variant ").Append(maskSupported ? "with mask code" : "PLAIN, no mask code (the SceneRenderer.dll is older than the masks)")
              .Append(" | source ").Append(PaperDebug.Fingerprint(gpuSource));
            sb.Append("\n  image sets this effect needs: ");
            if (def.ImageSets.Count == 0)
                sb.Append("none (!! paper needs SPARKY_TEX_PAPER)");
            foreach (EffectImageSet set in def.ImageSets)
                sb.Append(set.Name).Append("@slot").Append(set.Slot).Append(_uploadedImageSets.Contains(set.Slot) ? "=on GPU" : "=!! NOT on GPU").Append(' ');
            sb.Append("\n  the shader is only COMPILED on the first draw that uses it: watch for stage 5 below");
            PaperDebug.Log(sb.ToString(), PaperTitle("4 register"));
        }
        catch (Exception ex)
        {
            PaperDebug.Log("the register log failed: " + ex.Message, PaperTitle("4 register"));
        }
    }

    // ------------------------------------------------------------------ stage 5: the compile result

    /// <summary>Called by ReportEffectErrors after a frame that drew paper (until an error was logged). errorText null = no error reported (yet).</summary>
    private void PaperLogCompileState(int shaderIndex, string? errorText)
    {
        if (!PaperDebug.Enabled)
            return;
        if (errorText != null)
        {
            if (_paperErrorLogged)
                return;
            _paperErrorLogged = true;
            _paperCompileChecked = true;
            PaperDebug.Log($"!! the shader of paper (index {shaderIndex}) DID NOT COMPILE, so clips with it are drawn without it. The compiler said:\n{errorText}", PaperTitle("5 compile"));
        }
        else if (!_paperCompileChecked)
        {
            _paperCompileChecked = true;
            PaperDebug.Log($"first draw with paper (index {shaderIndex}): the renderer reports NO compile error (yet: pipelines may still compile in the background, an error would be logged here later; see also the '5 pipelines' lines).", PaperTitle("5 compile"));
        }
    }

    // ------------------------------------------------------------------ stage 5 (cont.): what the NATIVE side says about paper

    /// <summary>Called by the once-a-second effect report whenever its per layer detail is printed. For every layer whose chain holds paper: mode, why, plan, and the floats the native side holds.</summary>
    private void PaperLogChain(List<EfLayer> layers)
    {
        if (!PaperDebug.Enabled)
            return;
        try
        {
            foreach (EfLayer l in layers)
            {
                EfEntry? paper = null;
                foreach (EfEntry f in l.Fx)
                {
                    if (PaperDebug.IsPaper(f.Def))
                    {
                        paper = f;
                        break;
                    }
                }
                if (paper == null)
                    continue;

                var sb = new StringBuilder(512);
                sb.Append("NATIVE VIEW of effect layer #").Append(l.Ordinal).Append(": draw ").Append(l.Draw).Append(", slot ").Append(l.Slot)
                  .Append(" | picture ").Append(l.W > 0 ? l.W + "x" + l.H : "size unknown (zero copy)")
                  .Append(" | mode ").Append(l.Mode);
                if (l.Mode == "PLAIN")
                    sb.Append("\n  !! the effects did NOT run on this layer (it is drawn plain). WHY: ").Append(l.HasMp && l.MpWhy.Length > 0 ? l.MpWhy : (l.Why.Length > 0 ? l.Why : "no usable effect"));
                if (paper.Failed)
                    sb.Append("\n  !! the native side marks paper as FAILED (did not compile): it is left out of the chain");
                if (l.HasMp && l.MpCompiling)
                    sb.Append("\n  a pipeline of this layer is still compiling in the background: its pass is skipped / the layer held back until it is ready (frames until then do NOT show paper)");
                if (l.HasPlan)
                    sb.Append("\n  plan: ").Append(DescribePlan(l));
                sb.Append("\n  floats the NATIVE side holds for paper: ").Append(DescribeParams(paper)).Append("\n  raw: ").Append(PaperDebug.RawFloats(paper.V));

                if (_paperLastSent != null && _paperLastSent.Length == paper.V.Length)
                {
                    for (int i = 0; i < paper.V.Length; i++)
                    {
                        if (Math.Abs(paper.V[i] - _paperLastSent[i]) > 1e-4f)
                        {
                            sb.Append("\n  !! float ").Append(i).Append(" differs: managed side sent ").Append(PaperDebug.F(_paperLastSent[i])).Append(", native side holds ").Append(PaperDebug.F(paper.V[i]))
                              .Append(" (can lag one frame while a value is being dragged; a lasting difference means the values are lost or mapped wrongly on the way)");
                            break;
                        }
                    }
                }
                PaperDebug.Log(sb.ToString(), PaperTitle("5 native chain"));
            }
        }
        catch (Exception ex)
        {
            PaperDebug.Log("the native chain log failed: " + ex.Message, PaperTitle("5 native chain"));
        }
    }

    // ------------------------------------------------------------------ stage 6 + 7: every frame that draws paper

    private void LogPaperFrame(IReadOnlyList<RenderItem> items, string path)
    {
        if (!PaperDebug.Enabled || items == null)
            return;
        try
        {
            int paperLayers = 0;
            for (int i = 0; i < items.Count; i++)
                if (FindPaper(items[i].Layer) >= 0)
                    paperLayers++;

            if (paperLayers == 0)
            {
                if (_paperPresent)
                {
                    _paperPresent = false;
                    _paperSignature = "";
                    _paperFrames = 0;
                    PaperDebug.Log($"paper is no longer drawn ({path}, {items.Count} item(s) in the frame)", PaperTitle("6 frame"));
                }
                return;
            }

            bool appeared = !_paperPresent;
            _paperPresent = true;
            _paperFrames++;

            byte* error = stackalloc byte[1024];
            var sb = new StringBuilder(768);
            string timeText = "";
            sb.Append(path).Append(" | ").Append(paperLayers).Append(" paper layer(s) among ").Append(items.Count).Append(" item(s)");
            for (int i = 0; i < items.Count; i++)
            {
                RenderLayer layer = items[i].Layer;
                int at = FindPaper(layer);
                if (at < 0)
                    continue;

                IReadOnlyList<LayerEffect> fx = layer.ShaderEffects!;
                LayerEffect paper = fx[at];
                LayerPicture pic = items[i].Picture;
                bool hasPicture = pic.Texture != IntPtr.Zero;

                sb.Append("\n  [").Append(i).Append("] '").Append(layer.Source.Asset?.Name ?? "?").Append("' ").Append(layer.Source.Asset?.GetType().Name ?? "?")
                  .Append(" | picture ").Append(hasPicture ? $"{pic.Width}x{pic.Height}{(pic.SharedId != 0 ? " shared" : "")}{(pic.HasAlpha ? " alpha" : "")}" : "!! MISSING (the layer is skipped: nothing is drawn for it, the canvas stays empty = black)")
                  .Append(" | opacity ").Append(PaperDebug.F(layer.Opacity))
                  .Append(" | source ").Append(layer.SourceWidth).Append('x').Append(layer.SourceHeight)
                  .Append(layer.InScene3D ? " | 3D" : "").Append(layer.BlendMode != 0 ? $" | blend {layer.BlendMode}" : "");
                if (layer.Opacity <= 0f)
                    sb.Append(" !! opacity 0: the layer is invisible");

                sb.Append("\n      chain: ");
                for (int k = 0; k < fx.Count; k++)
                    sb.Append(k > 0 ? " -> " : "").Append(k == at ? "[" : "").Append(fx[k].Def.Name).Append(k == at ? "]" : "").Append(fx[k].Mask != null ? " (masked)" : "");
                sb.Append("   (paper is effect ").Append(at + 1).Append(" of ").Append(fx.Count).Append(')');

                sb.Append("\n      values: ").Append(PaperDebug.DescribeValues(paper.Def, paper.Values));
                sb.Append("\n      raw floats sent: ").Append(PaperDebug.RawFloats(paper.Values));
                _paperLastSent ??= new float[paper.Values.Length];
                if (_paperLastSent.Length == paper.Values.Length)
                    Array.Copy(paper.Values, _paperLastSent, paper.Values.Length);
                foreach (string problem in PaperDebug.ValueProblems(paper.Def, paper.Values))
                    sb.Append("\n      !! ").Append(problem);

                sb.Append("\n      paper's own mask: ").Append(paper.Mask != null ? "ON" : "off");
                sb.Append("\n      image sets: ");
                foreach (EffectImageSet set in paper.Def.ImageSets)
                    sb.Append(set.Name).Append("@slot").Append(set.Slot).Append(_uploadedImageSets.Contains(set.Slot) ? "=on GPU " : "=!! NOT on GPU (the shader sees an empty 1x1 set: tint only, no relief) ");

                if (s_effectEntryPoint)
                {
                    int length = SR_GetEffectError(_handle, paper.Def.ShaderIndex, error, 1024);
                    sb.Append("\n      native effect state: ").Append(length > 0 ? "!! FAILED: " + Marshal.PtrToStringUTF8((IntPtr)error) : "no compile error reported");
                }

                if (timeText.Length == 0)
                    timeText = "clip time seen by the shader (e.time): " + PaperDebug.F(layer.ShaderSeconds) + " s, aspect " + PaperDebug.F(layer.SourceHeight > 0 ? (double)layer.SourceWidth / layer.SourceHeight : 1.0);
            }

            // the signature leaves out the clip's time, which changes every frame
            string core = sb.ToString();
            bool changed = core != _paperSignature;
            if (changed)
            {
                _paperSignature = core;
                if (++_paperLogCount <= 300)
                    PaperDebug.Log(core + "\n  " + timeText + (appeared ? "\n  (paper has just appeared in the frame)" : ""), PaperTitle("6 frame"));
                else if (_paperLogCount == 301)
                    PaperDebug.Log("(the PAPER FRAME log is capped at 300 entries for this renderer)", PaperTitle("6 frame"));
            }

            if (appeared)
            {
                _paperFirstTicks = Stopwatch.GetTimestamp();
                _paperDumpLate = false;
                PaperDebug.Log(PaperDebug.ShaderDumpReport(), PaperTitle("5 shader dumps"));
                PaperLogCrashLog(true);
            }
            else if (!_paperDumpLate && (Stopwatch.GetTimestamp() - _paperFirstTicks) > 3 * Stopwatch.Frequency)
            {
                _paperDumpLate = true;
                PaperDebug.Log("3 s later: " + PaperDebug.ShaderDumpReport(), PaperTitle("5 shader dumps"));
                PaperLogCrashLog(false);
            }

            if (path == "2D frame")
                PaperLogNativeDiag();
            MaybeProbePaperCanvas(path, paperLayers, changed);
        }
        catch (Exception ex)
        {
            PaperDebug.Log("paper frame diagnostics failed: " + ex.Message, PaperTitle("6 frame"));
        }
    }

    /// <summary>Logs the native crash log's exception headers (the renderer swallows exceptions inside a frame: the frame is then never finished = black). Only when the file changed, unless forced.</summary>
    private void PaperLogCrashLog(bool force)
    {
        string? report = PaperDebug.CrashLogReport(force);
        if (report != null)
            PaperDebug.Log(report, PaperTitle("5 native crash log"));
    }

    /// <summary>
    /// What the NATIVE renderer says about the last frame it drew (SR_GetEffectChainDiag: always filled, independent of SPARKYEDIT_PERF_LOG): per effect layer the mode (MULTI = the effect passes ran,
    /// PLAIN = the layer was drawn WITHOUT its effects, and why), the plan, a pipeline still compiling. Empty = the last frame had NO effect layer at all. Logged when it changes (checked twice a second).
    /// </summary>
    private void PaperLogNativeDiag()
    {
        if (!s_effectDiagEntryPoint || _handle == IntPtr.Zero)
            return;
        long now = Stopwatch.GetTimestamp();
        if (_paperDiagTicks != 0 && (now - _paperDiagTicks) < Stopwatch.Frequency / 2)
            return;
        _paperDiagTicks = now;
        try
        {
            string diag = Marshal.PtrToStringAnsi(SR_GetEffectChainDiag(_handle)) ?? "";
            if (diag.Length == 0)
            {
                if (_paperDiagSig != "<empty>")
                {
                    _paperDiagSig = "<empty>";
                    PaperLogCrashLog(false);
                    PaperDebug.Log("!! NATIVE report of the last drawn frame is EMPTY: the renderer drew no effect layer, although a paper layer was queued (the layer was skipped, the draw was skipped, or the effect chain was dropped)", PaperTitle("5 native chain"));
                }
                return;
            }

            List<EfLayer> layers = ParseEffectDiag(diag);
            int withPaper = layers.Count(l => l.Fx.Any(f => PaperDebug.IsPaper(f.Def)));
            string sig = withPaper == 0
                ? "nopaper:" + layers.Count
                : string.Join("|", layers.Where(l => l.Fx.Any(f => PaperDebug.IsPaper(f.Def))).Select(l => l.Mode + ":" + l.Why + ":" + l.MpState + l.MpWhy + l.MpCompiling + (l.HasPlan ? l.PlanText : "")));
            if (sig == _paperDiagSig)
                return;
            _paperDiagSig = sig;

            string raw = diag.Length > 2500 ? diag[..2500] + " ..." : diag;
            if (withPaper == 0)
                PaperLogCrashLog(false);
            if (withPaper == 0)
                PaperDebug.Log($"!! the native report of the last drawn frame has {layers.Count} effect layer(s) but NONE with paper:\n{raw}", PaperTitle("5 native chain"));
            else
            {
                PaperDebug.Log("raw native report (SR_GetEffectChainDiag):\n" + raw, PaperTitle("5 native chain raw"));
                PaperLogChain(layers);
            }
        }
        catch (EntryPointNotFoundException)
        {
            s_effectDiagEntryPoint = false;
        }
        catch (Exception ex)
        {
            PaperDebug.Log("the native diag log failed: " + ex.Message, PaperTitle("5 native chain"));
        }
    }

    /// <summary>Stage 7: reads the finished canvas back and measures it. Only for the 2D frame, rationed (see the class comment). Failures are logged too (the first 5).</summary>
    private void MaybeProbePaperCanvas(string path, int paperLayers, bool changed)
    {
        if (!PaperDebug.ProbeEnabled || path != "2D frame" || _paperProbeCount >= 120)
            return;
        if (_paperProbeOk == 0 && _paperProbeFails >= 60)
            return; // never worked: stop asking

        long now = Stopwatch.GetTimestamp();
        double sinceLast = (now - _paperProbeTicks) / (double)Stopwatch.Frequency;
        bool due = _paperProbeOk < 3 || sinceLast >= 2.0 || (changed && sinceLast >= 0.25);
        if (!due)
            return;

        _paperProbeTicks = now;
        if (!TryReadCanvas(ref _paperProbeBuf, out int w, out int h) || _paperProbeBuf == null)
        {
            if (_paperProbeFails == 0)
                PaperLogCrashLog(false);
            if (++_paperProbeFails <= 5)
                PaperDebug.Log($"CANVAS PROBE failed #{_paperProbeFails} (paper frame {_paperFrames}, {paperLayers} paper layer(s), {path}): {ReadbackError}", PaperTitle("7 probe"));
            return;
        }

        _paperProbeOk++;
        _paperProbeCount++;
        string stats = PaperDebug.DescribeFrame(_paperProbeBuf, w, h, out bool black);
        PaperDebug.Log($"CANVAS PROBE #{_paperProbeCount} (paper frame {_paperFrames}, {paperLayers} paper layer(s)): {stats}", PaperTitle(black ? "7 probe BLACK" : "7 probe"));
    }
}
