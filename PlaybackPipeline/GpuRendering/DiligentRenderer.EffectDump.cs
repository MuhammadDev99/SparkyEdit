namespace SparkyEdit.PlaybackPipeline.GpuRendering;

using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

/// <summary>
/// SPARKYEDIT_FX_DUMP=&lt;folder&gt;: saves a PNG of the finished frame (the canvas, at the project's resolution, no viewer overlay) next to the EffectPerformance log line of the same second,
/// so a look can be compared before / after a renderer change (Stage 0 of the multi pass chain plan: golden pictures).
///   SPARKYEDIT_FX_DUMP_EVERY=&lt;n&gt;  one PNG every n-th EffectPerformance line (default 1 = once per second while effect layers are drawn)
///   SPARKYEDIT_FX_DUMP_MAX=&lt;n&gt;    stop after n PNGs per renderer (default 60) so the folder cannot fill the disk
/// The file name carries the renderer, a counter, the canvas size and the GPU frame time, e.g. fx_r2_0007_1920x1080_gpu23.12ms.png, and the log gets a line "dumped ..." in the same group.
/// Only when the variable is set. The read back waits for the GPU once, so the frame it is taken in is a little slower: this is a diagnostic switch, leave it off for normal work.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed unsafe partial class DiligentRenderer
{
    private static readonly string? s_fxDumpDir = ReadFxDumpDir();
    private static readonly int s_fxDumpEvery = ReadFxDumpInt("SPARKYEDIT_FX_DUMP_EVERY", 1, 1);
    private static readonly int s_fxDumpMax = ReadFxDumpInt("SPARKYEDIT_FX_DUMP_MAX", 60, 1);

    private byte[]? _fxDumpBuf;
    private int _fxDumpLines, _fxDumpCount;
    private bool _fxDumpFailedNoted;

    private static string? ReadFxDumpDir()
    {
        string? v = Environment.GetEnvironmentVariable("SPARKYEDIT_FX_DUMP");
        return string.IsNullOrWhiteSpace(v) ? null : v.Trim();
    }

    private static int ReadFxDumpInt(string name, int fallback, int min)
    {
        return int.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) && n >= min ? n : fallback;
    }

    /// <summary>Called by LogEffectPerformance right after its compact line (so only in seconds that drew effect layers). Never throws.</summary>
    private void MaybeDumpEffectFrame(double gpuFrameMs, double effectLayers)
    {
        if (s_fxDumpDir == null || _fxDumpCount >= s_fxDumpMax)
            return;
        if (++_fxDumpLines % s_fxDumpEvery != 0)
            return;

        try
        {
            if (!TryReadCanvas(ref _fxDumpBuf, out int w, out int h) || _fxDumpBuf == null)
            {
                if (!_fxDumpFailedNoted)
                {
                    _fxDumpFailedNoted = true;
                    SparkyLogger.Log("SPARKYEDIT_FX_DUMP: the frame could not be read back: " + ReadbackError, "info", EffectPerfGroup);
                }
                return;
            }

            Directory.CreateDirectory(s_fxDumpDir);
            string name = string.Create(CultureInfo.InvariantCulture, $"fx_r{_spId}_{++_fxDumpCount:0000}_{w}x{h}_gpu{gpuFrameMs:0.00}ms.png");
            string path = Path.Combine(s_fxDumpDir, name);

            // BGRA8, top row first: the same memory layout as a top down 32 bit GDI+ bitmap (the alpha byte is ignored, the PNG is opaque)
            using (var bmp = new System.Drawing.Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppRgb))
            {
                System.Drawing.Imaging.BitmapData bd = bmp.LockBits(new System.Drawing.Rectangle(0, 0, w, h), System.Drawing.Imaging.ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
                try
                {
                    for (int y = 0; y < h; y++)
                        Marshal.Copy(_fxDumpBuf, y * w * 4, bd.Scan0 + y * bd.Stride, w * 4);
                }
                finally
                {
                    bmp.UnlockBits(bd);
                }
                bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
            }

            SparkyLogger.Log($"dumped {name} ({effectLayers.ToString("0.0", CultureInfo.InvariantCulture)} effect layers/frame) -> {path}"
                + (_fxDumpCount >= s_fxDumpMax ? " | this was the last one (SPARKYEDIT_FX_DUMP_MAX)" : ""), "info", EffectPerfGroup);
        }
        catch (Exception ex)
        {
            if (!_fxDumpFailedNoted)
            {
                _fxDumpFailedNoted = true;
                SparkyLogger.Log("SPARKYEDIT_FX_DUMP failed: " + ex.Message, "info", EffectPerfGroup);
            }
        }
    }
}
