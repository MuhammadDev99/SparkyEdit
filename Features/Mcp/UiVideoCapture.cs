namespace SparkyEdit.Mcp;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Newtonsoft.Json.Linq;
using SparkyEdit.EffectControlsPanel;
using SparkyEdit.Features;
using SparkyEdit.PlaybackPipeline.GpuRendering;
using SparkyEdit.ScriptPanel.Api;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.TimelinePanel.Features;
using SparkyEdit.ViewerPanel;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TimelineCore = global::SparkyEdit.TimelinePanel.Core.Timeline;

/// <summary>
/// Offscreen UI video capture: renders SparkyEdit's MainWindow via Avalonia <see cref="RenderTargetBitmap"/> and composites
/// the live native <see cref="VideoSurface"/> and <see cref="VeldridTimelineCanvas"/> backbuffers at each timeline frame,
/// piping raw BGRA frames directly to ffmpeg — works even when SparkyEdit is covered by other windows or minimized.
/// </summary>
internal static class UiVideoCapture
{
    public static async Task<McpResult> CaptureAsync(JObject a, CancellationToken ct)
    {
        string? reqPanel = Args.Str(a, "panel");
        int? reqSelectClipId = Args.Int(a, "select_clip_id");
        // optional, comma-separated EffectDef ids to collapse in Effect Controls (e.g. "transform,opacity") so a lower section such as Speed Ramp is on screen
        string? reqCollapse = Args.Str(a, "collapse_sections");
        if (!string.IsNullOrWhiteSpace(reqPanel) || reqSelectClipId.HasValue || !string.IsNullOrWhiteSpace(reqCollapse))
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!string.IsNullOrWhiteSpace(reqPanel))
                    DockWorkspaceManager.Current?.FocusOrOpenPanel(reqPanel.Trim());
                if (reqSelectClipId is int cid)
                {
                    var clip = TimelineEditor.Clips.GetAll().FirstOrDefault(c => c.Id == cid);
                    if (clip != null)
                        TimelineEditor.Clips.Select([new SelectClip(clip, ClipSelectType.Full)]);
                }
                if (!string.IsNullOrWhiteSpace(reqCollapse))
                    foreach (string id in reqCollapse.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        EffectControlsContext.Instance.SetCollapsed(id, true);
            });
            await Task.Delay(300, ct);
        }

        var info = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            TimelineCore? tl = TimelineContext.Instance.ActiveTimeline;
            var desktop = Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
            Window? win = desktop?.MainWindow;
            if (tl == null || win == null)
                return (ok: false, error: "No open project / MainWindow.", win: (Window?)null,
                        surfaces: Array.Empty<VideoSurface>(), timelines: Array.Empty<VeldridTimelineCanvas>(),
                        keyframes: Array.Empty<KeyframeLaneCanvas>(),
                        fpsProject: 60.0, dur: 10.0, origFrame: 0, w: 0, h: 0, projName: "SparkyEdit");

            double projectFps = Math.Max(1.0, ApiUtil.Fps());
            int lastFrame = Math.Max(1, tl.Tracks.SelectMany(t => t.Clips).Select(c => c.End).DefaultIfEmpty((int)Math.Round(10.0 * projectFps)).Max());
            double durSec = lastFrame / projectFps;
            int w = Math.Max(2, ((int)Math.Round(win.ClientSize.Width)) & ~1);
            int h = Math.Max(2, ((int)Math.Round(win.ClientSize.Height)) & ~1);
            VideoSurface[] surfaces = win.GetVisualDescendants().OfType<VideoSurface>()
                .Where(s => s.IsVisible && s.Bounds.Width >= 2 && s.Bounds.Height >= 2).ToArray();
            VeldridTimelineCanvas[] timelines = win.GetVisualDescendants().OfType<VeldridTimelineCanvas>()
                .Where(t => t.IsVisible && t.Bounds.Width >= 2 && t.Bounds.Height >= 2).ToArray();
            KeyframeLaneCanvas[] keyframes = win.GetVisualDescendants().OfType<KeyframeLaneCanvas>()
                .Where(k => k.IsVisible && k.Bounds.Width >= 2 && k.Bounds.Height >= 2).ToArray();
            return (ok: true, error: string.Empty, win: (Window?)win, surfaces, timelines, keyframes,
                    fpsProject: projectFps, dur: durSec, origFrame: tl.PlayheadPosition, w, h, projName: tl.Name);
        });

        if (!info.ok || info.win == null)
            return McpResult.Error(info.error);

        double start = Math.Max(0.0, Args.Num(a, "start") ?? 0.0);
        double end = Math.Max(start + 0.1, Args.Num(a, "end") ?? info.dur);
        int fps = Math.Clamp(Args.Int(a, "fps") ?? 30, 1, 60);
        double duration = end - start;
        int totalFrames = Math.Max(1, (int)Math.Round(duration * fps));

        string? outPath = Args.Str(a, "out_path");
        if (string.IsNullOrWhiteSpace(outPath))
        {
            string exportsDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "SparkyEdit", "MCP Exports");
            Directory.CreateDirectory(exportsDir);
            string fname = Args.Str(a, "filename");
            if (string.IsNullOrWhiteSpace(fname))
                fname = $"{SanitizeFileName(info.projName)}_UI.mp4";
            else if (!fname.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
                fname += ".mp4";
            outPath = Path.Combine(exportsDir, fname);
        }
        else
        {
            outPath = Path.GetFullPath(outPath);
            Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
        }

        string? ffmpeg = FindFfmpeg();
        if (ffmpeg == null)
            return McpResult.Error("ffmpeg not found.");

        foreach (VideoSurface s in info.surfaces)
            s.SetCaptureBackBuffer(true);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            foreach (VeldridTimelineCanvas tc in info.timelines)
                tc.SetCaptureBackBuffer(true);
            foreach (KeyframeLaneCanvas kc in info.keyframes)
                kc.SetCaptureBackBuffer(true);
        });

        var psi = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-y");
        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-loglevel");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("rawvideo");
        psi.ArgumentList.Add("-pix_fmt");
        psi.ArgumentList.Add("bgra");
        psi.ArgumentList.Add("-s");
        psi.ArgumentList.Add($"{info.w}x{info.h}");
        psi.ArgumentList.Add("-r");
        psi.ArgumentList.Add(fps.ToString());
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add("-");
        psi.ArgumentList.Add("-c:v");
        psi.ArgumentList.Add("libx264");
        psi.ArgumentList.Add("-preset");
        psi.ArgumentList.Add("fast");
        psi.ArgumentList.Add("-crf");
        psi.ArgumentList.Add("16");
        psi.ArgumentList.Add("-pix_fmt");
        psi.ArgumentList.Add("yuv420p");
        psi.ArgumentList.Add("-movflags");
        psi.ArgumentList.Add("+faststart");
        psi.ArgumentList.Add(outPath);

        using Process ffProc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start ffmpeg.");
        Task<string> errTask = ffProc.StandardError.ReadToEndAsync(ct);

        byte[] frameBgra = new byte[info.w * info.h * 4];
        byte[]?[] surfBufs = new byte[]?[info.surfaces.Length];
        byte[]?[] tlBufs = new byte[]?[info.timelines.Length];
        byte[]?[] kfBufs = new byte[]?[info.keyframes.Length];

        var (hasOrigView, origZoom, origScrollX, origScrollY, origTrackHeights, tlPanel) = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            TimelineViewState? state = TimelineContext.Instance.ActiveState;
            TimelinePanelControl? panel = info.win.GetVisualDescendants().OfType<TimelinePanelControl>().FirstOrDefault();
            if (state == null || panel == null || state.ViewportWidth <= 0)
                return (false, 1.0f, 0.0f, 0.0f, Array.Empty<double>(), panel);

            float oz = state.Zoom, ox = state.ScrollOffsetX, oy = state.ScrollOffsetY;
            double[] origHeights = new double[state.Tracks.Count];
            for (int i = 0; i < origHeights.Length; i++)
                origHeights[i] = state.Tracks[i].Height;

            panel.HorizontalScrollbar.FitRange(start * info.fpsProject, end * info.fpsProject);
            panel.VerticalScrollbar.FitAllTracks();
            panel.VerticalScrollbar.ScrollTo(double.MaxValue);
            return (true, oz, ox, oy, origHeights, panel);
        });
        if (hasOrigView)
            await Task.Delay(120, ct);

        try
        {
            for (int f = 0; f < totalFrames; f++)
            {
                ct.ThrowIfCancellationRequested();
                double tSec = start + (double)f / fps;
                int targetFrame = Math.Max(0, (int)Math.Round(tSec * info.fpsProject));

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    TimelineEditor.Timeline.SetPlayhead(targetFrame);
                    foreach (VeldridTimelineCanvas tc in info.timelines)
                        tc.Invalidate();
                    foreach (KeyframeLaneCanvas kc in info.keyframes)
                        kc.Invalidate();
                });
                await Task.Delay(30, ct);
                RenderThread.Invoke(() => { });
                await Task.Delay(15, ct);
                RenderThread.Invoke(() => { });

                var (surfRects, tlRects, kfRects) = await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    CaptureControlToBgra(info.win, info.w, info.h, frameBgra);
                    var sr = new (int, int, int, int)[info.surfaces.Length];
                    for (int i = 0; i < info.surfaces.Length; i++)
                        sr[i] = MeasureInWindow(info.surfaces[i], info.win);
                    var tr = new (int, int, int, int)[info.timelines.Length];
                    for (int i = 0; i < info.timelines.Length; i++)
                        tr[i] = MeasureInWindow(info.timelines[i], info.win);
                    var kr = new (int, int, int, int)[info.keyframes.Length];
                    for (int i = 0; i < info.keyframes.Length; i++)
                        kr[i] = MeasureInWindow(info.keyframes[i], info.win);
                    return (sr, tr, kr);
                });

                for (int i = 0; i < info.surfaces.Length; i++)
                {
                    (int dx, int dy, int dw, int dh) = surfRects[i];
                    if (dw <= 0 || dh <= 0)
                        continue;
                    if (info.surfaces[i].TryCopyBackBuffer(ref surfBufs[i], out int bw, out int bh) && bw > 0 && bh > 0 && surfBufs[i] is { } src)
                        BlitBilinearOpaque(src, bw, bh, frameBgra, info.w, info.h, dx, dy, dw, dh);
                }

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    for (int i = 0; i < info.timelines.Length; i++)
                    {
                        (int dx, int dy, int dw, int dh) = tlRects[i];
                        if (dw <= 0 || dh <= 0)
                            continue;
                        if (info.timelines[i].TryCopyBackBuffer(ref tlBufs[i], out int bw, out int bh) && bw > 0 && bh > 0 && tlBufs[i] is { } src)
                            BlitBilinearOpaque(src, bw, bh, frameBgra, info.w, info.h, dx, dy, dw, dh);
                    }
                    for (int i = 0; i < info.keyframes.Length; i++)
                    {
                        (int dx, int dy, int dw, int dh) = kfRects[i];
                        if (dw <= 0 || dh <= 0)
                            continue;
                        if (info.keyframes[i].TryCopyBackBuffer(ref kfBufs[i], out int bw, out int bh) && bw > 0 && bh > 0 && kfBufs[i] is { } src)
                            BlitBilinearOpaque(src, bw, bh, frameBgra, info.w, info.h, dx, dy, dw, dh);
                    }
                });

                await ffProc.StandardInput.BaseStream.WriteAsync(frameBgra, 0, frameBgra.Length, ct);
            }

            await ffProc.StandardInput.BaseStream.FlushAsync(ct);
            ffProc.StandardInput.Close();
            await ffProc.WaitForExitAsync(ct);

            string errText = await errTask;
            if (ffProc.ExitCode != 0)
                return McpResult.Error($"ffmpeg exited with code {ffProc.ExitCode}: {errText}");
        }
        finally
        {
            foreach (VideoSurface s in info.surfaces)
                s.SetCaptureBackBuffer(false);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                foreach (VeldridTimelineCanvas tc in info.timelines)
                    tc.SetCaptureBackBuffer(false);
                foreach (KeyframeLaneCanvas kc in info.keyframes)
                    kc.SetCaptureBackBuffer(false);
                TimelineEditor.Timeline.SetPlayhead(info.origFrame);
                if (hasOrigView && TimelineContext.Instance.ActiveState is { } stRestore && tlPanel != null)
                {
                    for (int i = 0; i < origTrackHeights.Length && i < stRestore.Tracks.Count; i++)
                        stRestore.Tracks[i].Height = origTrackHeights[i];
                    foreach (var h in tlPanel.GetVisualDescendants().OfType<TrackViewHeader>())
                        h.SyncHeight();
                    stRestore.Zoom = origZoom;
                    tlPanel.HorizontalScrollbar.ScrollToFrame(origScrollX / Math.Max(0.0001f, origZoom));
                    tlPanel.VerticalScrollbar.ScrollTo(origScrollY);
                }
            });
            try
            {
                if (!ffProc.HasExited)
                {
                    ffProc.StandardInput.Close();
                    ffProc.Kill();
                }
            }
            catch { }
        }

        long sizeBytes = File.Exists(outPath) ? new FileInfo(outPath).Length : 0;
        var result = new JObject
        {
            ["path"] = outPath,
            ["width"] = info.w,
            ["height"] = info.h,
            ["fps"] = fps,
            ["frames"] = totalFrames,
            ["durationSeconds"] = Math.Round(duration, 3),
            ["sizeBytes"] = sizeBytes,
        };
        return McpResult.Text(result.ToString(Newtonsoft.Json.Formatting.Indented));
    }

    public static async Task<McpResult> SetTimelineViewAsync(JObject a, CancellationToken ct)
    {
        return await Dispatcher.UIThread.InvokeAsync(() =>
        {
            TimelineCore? tl = TimelineContext.Instance.ActiveTimeline;
            var desktop = Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
            Window? win = desktop?.MainWindow;
            TimelinePanelControl? panel = win?.GetVisualDescendants().OfType<TimelinePanelControl>().FirstOrDefault();
            if (tl == null || panel == null)
                return McpResult.Error("No open TimelinePanelControl.");

            double fps = Math.Max(1.0, ApiUtil.Fps());
            double? start = Args.Num(a, "start");
            double? end = Args.Num(a, "end");
            if (start.HasValue || end.HasValue)
            {
                double s = Math.Max(0.0, start ?? 0.0);
                double e = Math.Max(s + 0.1, end ?? 10.0);
                panel.HorizontalScrollbar.FitRange(s * fps, e * fps);
            }
            if (Args.Bool(a, "fit_tracks") == true)
                panel.VerticalScrollbar.FitAllTracks();
            if (Args.Num(a, "scroll_x") is double sx)
                panel.HorizontalScrollbar.ScrollToFrame(sx * fps);
            if (Args.Num(a, "scroll_y") is double sy)
                panel.VerticalScrollbar.ScrollTo(sy);

            return McpResult.Text("Timeline scrollbars updated.");
        });
    }

    private static (int x, int y, int w, int h) MeasureInWindow(Control control, Window win)
    {
        if (control.Bounds.Width < 2 || control.Bounds.Height < 2)
            return default;
        Point? tl = control.TranslatePoint(new Point(0, 0), win);
        Point? br = control.TranslatePoint(new Point(control.Bounds.Width, control.Bounds.Height), win);
        if (!tl.HasValue || !br.HasValue)
            return default;
        int x0 = (int)Math.Round(tl.Value.X);
        int y0 = (int)Math.Round(tl.Value.Y);
        int x1 = (int)Math.Round(br.Value.X);
        int y1 = (int)Math.Round(br.Value.Y);
        return (x0, y0, Math.Max(0, x1 - x0), Math.Max(0, y1 - y0));
    }

    private static unsafe void CaptureControlToBgra(Control root, int w, int h, byte[] dstBgra)
    {
        using RenderTargetBitmap bitmap = new(new PixelSize(w, h), new Vector(96.0, 96.0));
        bitmap.Render(root);
        fixed (byte* p = dstBgra)
            bitmap.CopyPixels(new PixelRect(0, 0, w, h), (IntPtr)p, dstBgra.Length, w * 4);
    }

    private static void BlitBilinearOpaque(byte[] src, int sw, int sh, byte[] dst, int dwTotal, int dhTotal, int dx, int dy, int dw, int dh)
    {
        int xStart = Math.Max(0, dx);
        int yStart = Math.Max(0, dy);
        int xEnd = Math.Min(dwTotal, dx + dw);
        int yEnd = Math.Min(dhTotal, dy + dh);
        if (xStart >= xEnd || yStart >= yEnd)
            return;

        for (int y = yStart; y < yEnd; y++)
        {
            float fy = ((y - dy + 0.5f) / dh) * sh - 0.5f;
            int y0 = Math.Clamp((int)MathF.Floor(fy), 0, sh - 1);
            int y1 = Math.Clamp(y0 + 1, 0, sh - 1);
            float ty = Math.Clamp(fy - y0, 0f, 1f);
            int dstRow = y * dwTotal * 4;
            int row0 = y0 * sw * 4;
            int row1 = y1 * sw * 4;

            for (int x = xStart; x < xEnd; x++)
            {
                float fx = ((x - dx + 0.5f) / dw) * sw - 0.5f;
                int x0 = Math.Clamp((int)MathF.Floor(fx), 0, sw - 1);
                int x1 = Math.Clamp(x0 + 1, 0, sw - 1);
                float tx = Math.Clamp(fx - x0, 0f, 1f);

                float w00 = (1f - tx) * (1f - ty);
                float w10 = tx * (1f - ty);
                float w01 = (1f - tx) * ty;
                float w11 = tx * ty;

                int i00 = row0 + x0 * 4;
                int i10 = row0 + x1 * 4;
                int i01 = row1 + x0 * 4;
                int i11 = row1 + x1 * 4;
                int di = dstRow + x * 4;

                dst[di]     = (byte)(src[i00] * w00 + src[i10] * w10 + src[i01] * w01 + src[i11] * w11);
                dst[di + 1] = (byte)(src[i00 + 1] * w00 + src[i10 + 1] * w10 + src[i01 + 1] * w01 + src[i11 + 1] * w11);
                dst[di + 2] = (byte)(src[i00 + 2] * w00 + src[i10 + 2] * w10 + src[i01 + 2] * w01 + src[i11 + 2] * w11);
                dst[di + 3] = 255;
            }
        }
    }

    private static string SanitizeFileName(string name)
    {
        foreach (char c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        return string.IsNullOrWhiteSpace(name) ? "SparkyEdit" : name.Trim();
    }

    private static string? FindFfmpeg()
    {
        string baseDir = AppContext.BaseDirectory;
        string[] candidates =
        [
            Path.Combine(baseDir, "lib", "ffmpeg-tools-linux", "ffmpeg"),
            Path.Combine(baseDir, "lib", "ffmpeg-tools", "ffmpeg.exe"),
            "/usr/bin/ffmpeg",
            "ffmpeg",
        ];
        foreach (string c in candidates)
        {
            if (c == "ffmpeg" || File.Exists(c))
                return c;
        }
        return null;
    }
}
