namespace SparkyEdit.Mcp;

using Avalonia.Threading;
using SparkyEdit.Features;
using SparkyEdit.PlaybackPipeline.FrameScheduling;
using SparkyEdit.PlaybackPipeline.GpuRendering;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.ScriptPanel.Api;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.ViewerPanel;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Threading.Tasks;
using TlTimeline = global::SparkyEdit.TimelinePanel.Core.Timeline;

/// <summary>A picture for the AI (PNG) with a line of text about it, or the reason there is none.</summary>
internal readonly record struct ShotResult(byte[]? Png, string Description, string? Error)
{
    public static ShotResult Fail(string error) => new(null, string.Empty, error);
}

/// <summary>A frame as RGB pixels (top row first), for putting several into one picture. Rgb is null when the frame could not be made.</summary>
internal readonly record struct RawShot(byte[]? Rgb, int Width, int Height, string Description, string? Error)
{
    public static RawShot Fail(string error) => new(null, 0, 0, string.Empty, error);
}

/// <summary>Optional 1:1 pixel crop rectangle in canvas coordinates.</summary>
internal readonly record struct CropRect(int X, int Y, int Width, int Height);

/// <summary>
/// "What does the video look like at time T": renders the timeline frame through the SAME path as an export (VideoSurface.RenderAndRead), so the picture is exact:
/// project resolution, no letterbox, no editor controls. Nothing is shown in the viewer and the playhead does not move (restoreShownPicture puts the viewer's picture back).
/// </summary>
internal static class FrameCapture
{
    private sealed record Plan(RenderScene Scene, List<LayerSource> Sources, VideoSurface Surface, int Frame, double Seconds);

    public static async Task<ShotResult> CaptureAsync(double? seconds, int maxWidth, bool useProxy, CropRect? crop = null)
    {
        (Plan? plan, string? problem) = await Dispatcher.UIThread.InvokeAsync(() => MakePlan(seconds, useProxy));
        if (plan == null)
            return ShotResult.Fail(problem ?? "The frame could not be planned.");

        // Render thread work happens inside RenderAndRead; keep the UI thread free meanwhile.
        return await Task.Run(() => Render(plan, maxWidth, useProxy, crop));
    }

    /// <summary>Like <see cref="CaptureAsync"/> but returns the pixels (RGB, at most <paramref name="maxWidth"/> wide) instead of a PNG. Used by screenshot_strip and the project thumbnail (seconds null = the playhead).</summary>
    public static async Task<RawShot> CaptureRawAsync(double? seconds, int maxWidth, bool useProxy)
    {
        (Plan? plan, string? problem) = await Dispatcher.UIThread.InvokeAsync(() => MakePlan(seconds, useProxy));
        if (plan == null)
            return RawShot.Fail(problem ?? "The frame could not be planned.");
        return await Task.Run(() => RenderRaw(plan, maxWidth, useProxy));
    }

    /// <summary>UI thread: everything that touches the live timeline.</summary>
    private static (Plan?, string?) MakePlan(double? seconds, bool useProxy)
    {
        TlTimeline? timeline = TimelineContext.Instance.ActiveTimeline;
        if (timeline == null)
            return (null, "No project is open in the editor.");
        if (ExportJob.IsRunning)
            return (null, "An export is running; the picture cannot be rendered until it has finished.");

        CameraViewerWindow? viewer = CameraViewerWindow.Current;
        VideoSurface? surface = viewer?.Surface;
        if (viewer == null || surface == null)
            return (null, "The video viewer is not open.");
        if (surface.State != SurfaceState.Ready)
            return (null, "The viewer is not ready (" + (surface.FailureReason ?? surface.State.ToString()) + ").");

        double fps = ApiUtil.Fps();
        double time = seconds ?? timeline.PlayheadPosition / fps;
        if (!double.IsFinite(time) || time < 0)
            return (null, "time must be a number of seconds, 0 or more.");
        int frame = ApiUtil.ToFrames(time);

        (int width, int height) = ExportJob.CanvasSize(timeline.Width, timeline.Height);
        ResolveResult resolved = ClipResolver.Resolve(timeline, frame);
        RenderScene scene;
        using (ContentMotionCache.Blocking()) // Auto Motion Blur: the capture cannot wait for the background measuring
            scene = SceneBuilder.Build(resolved, frame, width, height, null);
        var sources = new List<LayerSource>(scene.Layers.Count);
        foreach (RenderLayer layer in scene.Layers)
            sources.Add(LayerSource.From(layer.Source, preferProxy: useProxy));

        return (new Plan(scene, sources, surface, frame, frame / fps), null);
    }

    private static ShotResult Render(Plan plan, int maxWidth, bool useProxy, CropRect? crop = null)
    {
        RawShot raw = RenderRaw(plan, maxWidth, useProxy, crop);
        if (raw.Rgb == null)
            return ShotResult.Fail(raw.Error ?? "The frame could not be rendered.");
        return new ShotResult(Png.EncodeRgb(raw.Rgb, raw.Width, raw.Height), raw.Description, null);
    }

    private static RawShot RenderRaw(Plan plan, int maxWidth, bool useProxy, CropRect? crop = null)
    {
        var items = new List<RenderItem>(8);
        byte[]? bgra = null;
        int w = 0, h = 0;
        DecodeSummary summary = default;
        string? error = null;

        // A still image of the frame may still be loading: wait for it (up to 15 s), then draw without it, like the export does.
        long giveUp = Stopwatch.GetTimestamp() + 15 * Stopwatch.Frequency;
        bool drawWhileLoading = false;
        while (true)
        {
            FrameReadResult result = plan.Surface.RenderAndRead(plan.Scene, plan.Sources, items, drawWhileLoading, ref bgra, out w, out h, out summary, out error, restoreShownPicture: true);
            if (result == FrameReadResult.ImagesLoading)
            {
                if (Stopwatch.GetTimestamp() > giveUp)
                    drawWhileLoading = true;
                else
                    System.Threading.Thread.Sleep(20);
                continue;
            }
            if (result == FrameReadResult.Failed)
                return RawShot.Fail("The frame could not be rendered: " + (error ?? "unknown error"));
            break;
        }

        if (bgra == null || w <= 0 || h <= 0)
            return RawShot.Fail("The renderer returned no picture.");

        int outW, outH;
        byte[] rgb = crop is { } c
            ? CropBgraToRgb(bgra, w, h, c, maxWidth, out outW, out outH)
            : BgraToRgb(bgra, w, h, Math.Min(maxWidth, w), out outW, out outH);

        string text = string.Format(CultureInfo.InvariantCulture,
            "Timeline frame {0} ({1:0.###} s), {2}x{3}{4}{5}. {6} layer(s) in the frame, {7} drawn{8}.",
            plan.Frame, plan.Seconds, w, h,
            crop is { } cr ? $" (crop {cr.X},{cr.Y} {cr.Width}x{cr.Height})" : string.Empty,
            outW != (crop?.Width ?? w) ? $" (shown at {outW}x{outH})" : string.Empty,
            plan.Scene.Layers.Count, summary.Decoded, useProxy ? ", from proxy media" : string.Empty);
        if (plan.Scene.Layers.Count == 0)
            text += " Nothing is on the timeline at this time (black picture).";
        if (summary.FirstError != null)
            text += " Warning: " + summary.FirstError;
        return new RawShot(rgb, outW, outH, text, null);
    }

    /// <summary>Extracts a clamped sub-rectangle from BGRA (top row first) and converts to RGB (downscaling only if wider than <paramref name="maxWidth"/>).</summary>
    internal static byte[] CropBgraToRgb(byte[] bgra, int w, int h, CropRect crop, int maxWidth, out int outW, out int outH)
    {
        int x0 = Math.Clamp(crop.X, 0, Math.Max(0, w - 1));
        int y0 = Math.Clamp(crop.Y, 0, Math.Max(0, h - 1));
        int cw = Math.Clamp(crop.Width, 1, w - x0);
        int ch = Math.Clamp(crop.Height, 1, h - y0);

        var sub = new byte[cw * ch * 4];
        for (int y = 0; y < ch; y++)
            Buffer.BlockCopy(bgra, ((y0 + y) * w + x0) * 4, sub, y * cw * 4, cw * 4);

        return BgraToRgb(sub, cw, ch, Math.Min(maxWidth, cw), out outW, out outH);
    }

    /// <summary>BGRA (top row first) to RGB, shrunk with a box filter to <paramref name="targetWidth"/> (never enlarged).</summary>
    internal static byte[] BgraToRgb(byte[] bgra, int w, int h, int targetWidth, out int outW, out int outH)
    {
        outW = Math.Max(1, targetWidth);
        outH = Math.Max(1, (int)Math.Round((double)h * outW / w));
        var rgb = new byte[outW * outH * 3];

        if (outW == w && outH == h)
        {
            for (int i = 0, o = 0; i < w * h * 4; i += 4, o += 3)
            {
                rgb[o] = bgra[i + 2];
                rgb[o + 1] = bgra[i + 1];
                rgb[o + 2] = bgra[i];
            }
            return rgb;
        }

        for (int y = 0; y < outH; y++)
        {
            int y0 = (int)((long)y * h / outH);
            int y1 = Math.Max(y0 + 1, (int)((long)(y + 1) * h / outH));
            for (int x = 0; x < outW; x++)
            {
                int x0 = (int)((long)x * w / outW);
                int x1 = Math.Max(x0 + 1, (int)((long)(x + 1) * w / outW));
                long r = 0, g = 0, b = 0;
                int n = 0;
                for (int sy = y0; sy < y1 && sy < h; sy++)
                {
                    int row = sy * w * 4;
                    for (int sx = x0; sx < x1 && sx < w; sx++)
                    {
                        int i = row + sx * 4;
                        b += bgra[i];
                        g += bgra[i + 1];
                        r += bgra[i + 2];
                        n++;
                    }
                }
                int o = (y * outW + x) * 3;
                rgb[o] = (byte)(r / n);
                rgb[o + 1] = (byte)(g / n);
                rgb[o + 2] = (byte)(b / n);
            }
        }
        return rgb;
    }
}

/// <summary>A minimal PNG writer (8 bit RGB, no interlace): the editor needs no image library for screenshots.</summary>
internal static class Png
{
    private static readonly uint[] CrcTable = MakeCrcTable();

    private static uint[] MakeCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }

    private static uint Crc(byte[] type, byte[] data)
    {
        uint c = 0xFFFFFFFFu;
        foreach (byte b in type)
            c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
        foreach (byte b in data)
            c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
        return c ^ 0xFFFFFFFFu;
    }

    private static void WriteChunk(Stream s, string type, byte[] data)
    {
        byte[] t = System.Text.Encoding.ASCII.GetBytes(type);
        WriteBe(s, (uint)data.Length);
        s.Write(t, 0, 4);
        s.Write(data, 0, data.Length);
        WriteBe(s, Crc(t, data));
    }

    private static void WriteBe(Stream s, uint v)
    {
        s.WriteByte((byte)(v >> 24));
        s.WriteByte((byte)(v >> 16));
        s.WriteByte((byte)(v >> 8));
        s.WriteByte((byte)v);
    }

    public static byte[] EncodeRgb(byte[] rgb, int width, int height) => Encode(rgb, width, height, 3);

    /// <summary>8 bit RGBA (straight alpha), row 0 on top.</summary>
    public static byte[] EncodeRgba(byte[] rgba, int width, int height) => Encode(rgba, width, height, 4);

    private static byte[] Encode(byte[] rgb, int width, int height, int channels)
    {
        using var output = new MemoryStream(rgb.Length / 2 + 1024);
        output.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A], 0, 8);

        using (var ihdr = new MemoryStream(13))
        {
            WriteBe(ihdr, (uint)width);
            WriteBe(ihdr, (uint)height);
            ihdr.WriteByte(8); // bit depth
            ihdr.WriteByte(channels == 4 ? (byte)6 : (byte)2); // colour type: RGB or RGBA
            ihdr.WriteByte(0);
            ihdr.WriteByte(0);
            ihdr.WriteByte(0);
            WriteChunk(output, "IHDR", ihdr.ToArray());
        }

        using (var raw = new MemoryStream(rgb.Length + height))
        {
            using (var z = new ZLibStream(raw, CompressionLevel.Fastest, leaveOpen: true))
            {
                int stride = width * channels;
                for (int y = 0; y < height; y++)
                {
                    z.WriteByte(0); // filter: none
                    z.Write(rgb, y * stride, stride);
                }
            }
            WriteChunk(output, "IDAT", raw.ToArray());
        }

        WriteChunk(output, "IEND", []);
        return output.ToArray();
    }
}
