namespace SparkyEdit.Features;

using SparkyEdit.PlaybackPipeline.AudioOutput;
using SparkyEdit.PlaybackPipeline.FrameScheduling;
using SparkyEdit.PlaybackPipeline.GpuRendering;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.ViewerPanel;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

/// <summary>
/// Renders a range of the timeline to a video file.
///
///   UI thread     plans each frame (<see cref="ClipResolver"/> + <see cref="SceneBuilder"/>: the only code that may touch the timeline), one frame ahead of the renderer.
///   worker        decodes the layers on the GPU, draws the frame into the canvas and reads the canvas back (<see cref="VideoSurface.RenderAndRead"/>, one critical section),
///                 so the picture is exactly what the viewer shows at the project's resolution, without the on-screen controls.
///   ffmpeg.exe    gets the raw BGRA frames on stdin (written while the next frame renders) and the mixed audio from a temp WAV (<see cref="AudioMixdown"/>).
///
/// The camera viewer's surface does the drawing, so the viewer shows the export while it runs; <see cref="IsRunning"/> keeps the viewer's own
/// ticks and the playback away. Originals are used, never proxies. The file is written next to its final name and renamed when ffmpeg finished,
/// so cancelling or a failure never destroys an existing file.
/// </summary>
internal static class ExportJob
{
    /// <summary>True while an export runs: the camera viewer stops drawing its own pictures (it would fight the export for the surface).</summary>
    public static bool IsRunning { get; private set; }

    /// <summary>The size of the canvas the renderer makes for a project (it caps a side at 8192, keeping the aspect).</summary>
    public static (int Width, int Height) CanvasSize(int width, int height)
    {
        const int max = 8192;
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        if (width > max || height > max)
        {
            double k = (double)max / Math.Max(width, height);
            width = Math.Max(1, (int)Math.Round(width * k));
            height = Math.Max(1, (int)Math.Round(height * k));
        }
        return (width, height);
    }

    private readonly record struct Planned(RenderScene Scene, List<LayerSource> Sources);

    private readonly record struct RenderStep(bool Ok, int Width, int Height, string? Issue, string? Error, int Slot = -1);

    private readonly record struct InFlightFrame(int Slot, int Frame);

    /// <summary>UI thread. Runs the export. Progress is reported on the UI thread; cancelling <paramref name="ct"/> stops it and removes the partial file.</summary>
    public static async Task<ExportResult> RunAsync(ExportSettings settings, Action<ExportProgress> report, CancellationToken ct)
    {
        if (IsRunning)
            return Fail("An export is already running.");

        Timeline? timeline = TimelineContext.Instance.ActiveTimeline;
        CameraViewerWindow? viewer = CameraViewerWindow.Current;
        VideoSurface? surface = viewer?.Surface;
        if (timeline == null || viewer == null || surface == null)
            return Fail("There is no timeline or viewer to render from.");
        if (surface.State != SurfaceState.Ready)
            return Fail("The viewer is not ready (renderer is not running), so nothing can be rendered.");
        string? ffmpeg = FfmpegTools.Find("ffmpeg");
        if (ffmpeg == null)
            return Fail("ffmpeg was not found (it has to be next to SparkyEdit or on PATH).");
        int total = settings.FrameCount;
        if (total <= 0)
            return Fail("The range to export is empty.");

        double fps = timeline.FrameRate.ToFps();
        (int width, int height) = CanvasSize(timeline.Width, timeline.Height);
        string finalPath = settings.OutputPath;
        bool sequence = settings.Codec == ExportCodec.PngSequence; // the output is a folder of numbered pictures, not a file
        if (sequence)
            finalPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(finalPath));
        string partPath = sequence ? finalPath + ".exporting" : Path.ChangeExtension(finalPath, ".exporting" + ExportFormats.Extension(settings.Codec));
        string encoderOutput = sequence ? Path.Combine(partPath, Path.GetFileName(finalPath) + "_%05d.png") : partPath;
        string? wavPath = null;
        Process? process = null;
        FfmpegTools.StderrTail? stderr = null;
        Stopwatch clock = Stopwatch.StartNew();

        IsRunning = true;
        try
        {
            PlaybackManager.Instance.StopPlayback();
            if (sequence)
            {
                if (Directory.Exists(partPath))
                    Directory.Delete(partPath, true); // left over from a crashed export
                Directory.CreateDirectory(partPath);
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(finalPath))!);
            }

            // subtitles are read from the live timeline now (UI thread); the file is written when the export succeeded
            List<SubtitleCue>? cues = settings.Subtitles != ExportSubtitles.None
                ? SubtitleExporter.ExtractFromTimeline(timeline, settings.StartFrame, settings.EndFrame)
                : null;

            // ---- audio: mixed first (fast, CPU only), then handed to ffmpeg as a file ----
            if (settings.IncludeAudio && ExportFormats.HasAudio(settings.Codec))
            {
                (long n0, long n1) = AudioMixdown.SampleRange(timeline, settings.StartFrame, settings.EndFrame);
                AudioPlan? plan = AudioMixdown.Plan(timeline, n0, n1); // UI thread: reads the editor's lists
                if (plan != null)
                {
                    report(new ExportProgress(0, total, clock.Elapsed, "Mixing the audio"));
                    string path = Path.Combine(Path.GetTempPath(), "SparkyEdit-export-" + Guid.NewGuid().ToString("N") + ".wav");
                    wavPath = path;
                    await Task.Run(() => AudioMixdown.WriteWav(plan, n0, n1, path, null, ct), ct);
                }
            }

            // ---- encoder: the GPU (NVENC / AMF / Quick Sync / VAAPI) when it works, else the CPU ----
            bool hardware = false;
            string encodeWith = ffmpeg;
            string? vaapiDevice = null;
            string? cpuReason = null;
            if (settings.UseHardware && ExportFormats.HasHardware(settings.Codec))
            {
                report(new ExportProgress(0, total, clock.Elapsed, "Checking the GPU encoder"));
                hardware = await ExportFormats.HardwareAvailableAsync(settings.Codec, ct);
                if (!hardware)
                {
                    cpuReason = HardwareEncoders.ShortReason(settings.Codec);
                }
                // 10-bit HEVC is only wired for NVENC; another hardware encoder would silently make 8-bit, so the CPU encodes instead
                else if (settings.ColorDepth == ExportColorDepth.Bit10 && ExportFormats.HasTenBit(settings.Codec)
                    && ExportFormats.ProvenHardwareEncoder(settings.Codec) is { } proven && !proven.EndsWith("_nvenc", StringComparison.Ordinal))
                {
                    hardware = false;
                    cpuReason = "10-bit colour is only available on the CPU with this GPU encoder";
                }
                // the hardware encoders stop at 4096 (H.264) / 8192 (HEVC) pixels on a side: a bigger picture would make them refuse to open
                else if (!HardwareEncoders.SupportsSize(settings.Codec, width, height))
                {
                    hardware = false;
                    cpuReason = $"{width}x{height} is bigger than the GPU encoder takes for {ExportFormats.Label(settings.Codec)}";
                }

                if (hardware && HardwareEncoders.Proven(settings.Codec) is { } choice)
                {
                    encodeWith = choice.FfmpegPath; // the very ffmpeg the probe proved (the bundled one and a system one can differ in what the driver accepts)
                    vaapiDevice = choice.VaapiDevice;
                }
            }

            // ---- async readback + GPU NV12 ----
            bool useAsync = surface.AsyncReadbackSupported;
            bool useNv12 = useAsync && ExportFormats.CanUseRawNv12(settings);
            (int outW, int outH) = useNv12 ? ExportFormats.OutputSize(settings, width, height) : (width, height);
            int frameBytes = useNv12 ? outW * outH * 3 / 2 : width * height * 4;

            // ---- ffmpeg ----
            List<string> encodeArgs = ExportFormats.Arguments(settings, width, height, fps, wavPath, encoderOutput, hardware, vaapiDevice: vaapiDevice, rawNv12: useNv12);
            ProcessStartInfo info = FfmpegTools.CreateStartInfo("ffmpeg", encodeArgs, binaryStdout: true, exe: encodeWith);
            info.RedirectStandardInput = true;
            info.RedirectStandardOutput = false; // ffmpeg prints nothing to stdout here; its errors come on stderr

            process = Process.Start(info) ?? throw new InvalidOperationException("ffmpeg could not be started.");
            stderr = new FfmpegTools.StderrTail(process.StandardError);
            Stream stdin = process.StandardInput.BaseStream;

            // ---- frames ----
            List<RenderItem> items = new(8);      // the worker's list (one render at a time)
            int incomplete = 0;
            string? firstIssue = null;
            long lastReport = 0;

            if (useAsync)
            {
                const int ringDepth = 3;
                Queue<InFlightFrame> inFlight = new(ringDepth);
                ConcurrentBag<byte[]> pool = new();
                Channel<(byte[] Buf, int Len)> writeChannel = Channel.CreateBounded<(byte[] Buf, int Len)>(
                    new BoundedChannelOptions(4) { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });
                Task writerTask = Task.Run(async () =>
                {
                    await foreach ((byte[] buf, int len) in writeChannel.Reader.ReadAllAsync(ct))
                    {
                        await stdin.WriteAsync(buf.AsMemory(0, len), ct);
                        pool.Add(buf);
                    }
                }, ct);

                long lastPreviewTick = 0;
                long previewIntervalTicks = Stopwatch.Frequency / 4; // ~4 fps live preview, rest offscreen (no VSync wall)

                Planned current = Plan(timeline, settings.StartFrame, settings.UseProxies);
                for (int i = 0; i < total; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    Planned job = current;
                    int frame = settings.StartFrame + i;
                    long nowBefore = Stopwatch.GetTimestamp();
                    bool offscreen = i > 0 && (nowBefore - lastPreviewTick) < previewIntervalTicks;
                    if (!offscreen)
                        lastPreviewTick = nowBefore;

                    Task<RenderStep> render = Task.Run(() => RenderOneBegin(surface, job, items, offscreen, useNv12, outW, outH, ct), ct);
                    if (i + 1 < total)
                        current = Plan(timeline, frame + 1, settings.UseProxies); // meanwhile: the next frame (UI thread)
                    RenderStep step = await render;

                    if (!step.Ok)
                        return await FailedAsync(process, partPath, stderr, "Frame " + frame + " could not be rendered: " + step.Error);
                    if (step.Width != outW || step.Height != outH)
                        return await FailedAsync(process, partPath, stderr, $"The renderer made a {step.Width}x{step.Height} picture, the export expected {outW}x{outH}.");
                    if (step.Issue != null)
                    {
                        incomplete++;
                        firstIssue ??= step.Issue + " (frame " + frame + ")";
                    }

                    inFlight.Enqueue(new InFlightFrame(step.Slot, frame));

                    if (inFlight.Count >= ringDepth)
                    {
                        InFlightFrame oldest = inFlight.Dequeue();
                        byte[] buf = pool.TryTake(out byte[]? reused) && reused.Length >= frameBytes ? reused : new byte[frameBytes];
                        if (!surface.FinishRead(oldest.Slot, buf, frameBytes, out string? readErr))
                            return await FailedAsync(process, partPath, stderr, "Frame " + oldest.Frame + " could not be read back: " + (readErr ?? "unknown error"));
                        await writeChannel.Writer.WriteAsync((buf, frameBytes), ct);
                    }

                    long now = Stopwatch.GetTimestamp();
                    if (i == total - 1 || (now - lastReport) * 1000 / Stopwatch.Frequency >= 100)
                    {
                        lastReport = now;
                        report(new ExportProgress(i + 1, total, clock.Elapsed, "Rendering"));
                    }
                }

                // Drain remaining in-flight readback slots
                while (inFlight.Count > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    InFlightFrame oldest = inFlight.Dequeue();
                    byte[] buf = pool.TryTake(out byte[]? reused) && reused.Length >= frameBytes ? reused : new byte[frameBytes];
                    if (!surface.FinishRead(oldest.Slot, buf, frameBytes, out string? readErr))
                        return await FailedAsync(process, partPath, stderr, "Frame " + oldest.Frame + " could not be read back: " + (readErr ?? "unknown error"));
                    await writeChannel.Writer.WriteAsync((buf, frameBytes), ct);
                }

                writeChannel.Writer.Complete();
                await writerTask;
            }
            else
            {
                byte[]?[] buffers = new byte[]?[2];   // two frames in flight: one is rendered while the other is written to ffmpeg
                Task?[] writes = new Task?[2];

                Planned current = Plan(timeline, settings.StartFrame, settings.UseProxies);
                for (int i = 0; i < total; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    int slot = i & 1;
                    if (writes[slot] is { } pending)
                    {
                        await pending; // the buffer of two frames ago is free again
                        writes[slot] = null;
                    }

                    Planned job = current;
                    int frame = settings.StartFrame + i;
                    Task<RenderStep> render = Task.Run(() => RenderOne(surface, job, items, buffers, slot, ct), ct);
                    if (i + 1 < total)
                        current = Plan(timeline, frame + 1, settings.UseProxies); // meanwhile: the next frame (UI thread)
                    RenderStep step = await render;

                    if (!step.Ok)
                        return await FailedAsync(process, partPath, stderr, "Frame " + frame + " could not be rendered: " + step.Error);
                    if (step.Width != width || step.Height != height)
                        return await FailedAsync(process, partPath, stderr, $"The renderer made a {step.Width}x{step.Height} picture, the export expected {width}x{height}.");
                    if (step.Issue != null)
                    {
                        incomplete++;
                        firstIssue ??= step.Issue + " (frame " + frame + ")";
                    }

                    writes[slot] = WriteAsync(stdin, buffers[slot]!, width * height * 4, ct);

                    long now = Stopwatch.GetTimestamp();
                    if (i == total - 1 || (now - lastReport) * 1000 / Stopwatch.Frequency >= 100)
                    {
                        lastReport = now;
                        report(new ExportProgress(i + 1, total, clock.Elapsed, "Rendering"));
                    }
                }

                foreach (Task? write in writes)
                {
                    if (write != null)
                        await write;
                }
            }

            report(new ExportProgress(total, total, clock.Elapsed, "Finishing the file"));
            stdin.Close();
            await process.WaitForExitAsync(ct);
            string tail = await Task.Run(stderr.Text);
            if (process.ExitCode != 0)
                return await FailedAsync(process, partPath, stderr, "ffmpeg stopped with code " + process.ExitCode + (tail.Length > 0 ? ": " + tail : "."));

            if (sequence)
            {
                if (Directory.Exists(finalPath))
                    Directory.Delete(finalPath, true); // the window asked before replacing it
                Directory.Move(partPath, finalPath);
            }
            else
            {
                File.Move(partPath, finalPath, overwrite: true);
            }

            string? encoderUsed = hardware ? ExportFormats.ProvenHardwareEncoder(settings.Codec) : null;
            string message = $"Exported {total:N0} frames in {FormatDuration(clock.Elapsed)} ({(encoderUsed != null ? "GPU encoder, " + ExportFormats.HardwareLabel(encoderUsed) : sequence ? "PNG images" : "CPU encoder")}{(settings.UseProxies ? ", proxies" : string.Empty)}).";
            if (!hardware && settings.UseHardware && ExportFormats.HasHardware(settings.Codec))
                message += " The GPU encoder was not used, so the CPU encoded" + (string.IsNullOrEmpty(cpuReason) ? "." : ": " + cpuReason + ".");
            if (cues is { Count: > 0 })
            {
                string subtitlePath = (sequence ? finalPath : Path.ChangeExtension(finalPath, null)) + (settings.Subtitles == ExportSubtitles.Vtt ? ".vtt" : ".srt");
                try
                {
                    if (settings.Subtitles == ExportSubtitles.Vtt)
                        SubtitleExporter.WriteVtt(subtitlePath, cues);
                    else
                        SubtitleExporter.WriteSrt(subtitlePath, cues);
                    message += " Subtitles: " + Path.GetFileName(subtitlePath) + ".";
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    message += " The subtitle file could not be written: " + ex.Message;
                }
            }
            if (incomplete > 0)
                message += $" {incomplete:N0} frame(s) were missing a layer that could not be loaded: {firstIssue}";
            return new ExportResult(ExportOutcome.Done, message, finalPath);
        }
        catch (OperationCanceledException)
        {
            KillAndClean(process, partPath);
            return new ExportResult(ExportOutcome.Cancelled, "The export was cancelled.");
        }
        catch (Exception ex)
        {
            // A write to a dead ffmpeg ends here ("pipe is broken"): ffmpeg's own message says what was wrong
            KillAndClean(process, partPath);
            string tail = stderr != null ? await Task.Run(stderr.Text) : string.Empty;
            return Fail("The export failed: " + ex.Message + (tail.Length > 0 ? " ffmpeg said: " + tail : string.Empty));
        }
        finally
        {
            process?.Dispose();
            surface.ResetAsyncReadback();
            if (wavPath != null)
            {
                try
                {
                    File.Delete(wavPath);
                }
                catch (IOException)
                {
                    // a temp file: the system cleans up
                }
            }
            IsRunning = false;
            viewer.Refresh(); // the viewer draws the playhead frame again
        }
    }

    /// <summary>UI thread: everything the worker needs for one frame, worked out from the live timeline.</summary>
    private static Planned Plan(Timeline timeline, int frame, bool useProxies)
    {
        ResolveResult resolved = ClipResolver.Resolve(timeline, frame);
        RenderScene scene;
        using (ContentMotionCache.Blocking()) // Auto Motion Blur: the footage's movement of this frame is measured now, not "a little later" like in the viewer
            scene = SceneBuilder.Build(resolved, frame, timeline.Width, timeline.Height, null);
        List<LayerSource> sources = new(scene.Layers.Count);
        foreach (RenderLayer layer in scene.Layers)
            sources.Add(LayerSource.From(layer.Source, preferProxy: useProxies, previewOnly: false));
        return new Planned(scene, sources);
    }

    /// <summary>Worker thread: decodes, draws, and queues async readback for one frame (NV12 or BGRA).</summary>
    private static RenderStep RenderOneBegin(VideoSurface surface, Planned job, List<RenderItem> items, bool offscreen, bool nv12, int outW, int outH, CancellationToken ct)
    {
        long giveUpAt = Stopwatch.GetTimestamp() + 15 * Stopwatch.Frequency;
        bool drawWhileLoading = false;
        while (true)
        {
            FrameReadResult result = surface.RenderAndBeginRead(job.Scene, job.Sources, items, drawWhileLoading, offscreen, nv12, outW, outH,
                                                                out int slot, out int w, out int h, out DecodeSummary summary, out string? error, finalQuality: true);
            switch (result)
            {
                case FrameReadResult.ImagesLoading:
                    ct.ThrowIfCancellationRequested();
                    if (Stopwatch.GetTimestamp() > giveUpAt)
                        drawWhileLoading = true;
                    else
                        Thread.Sleep(20);
                    continue;
                case FrameReadResult.Failed:
                    return new RenderStep(false, 0, 0, null, error ?? "unknown error");
                default:
                    return new RenderStep(true, w, h, summary.FirstError, null, slot);
            }
        }
    }

    /// <summary>Worker thread: decodes, draws and reads back one frame. A still image that is still loading is waited for (up to 15 s), then the frame is drawn without it.</summary>
    private static RenderStep RenderOne(VideoSurface surface, Planned job, List<RenderItem> items, byte[]?[] buffers, int slot, CancellationToken ct)
    {
        long giveUpAt = Stopwatch.GetTimestamp() + 15 * Stopwatch.Frequency;
        bool drawWhileLoading = false;
        while (true)
        {
            FrameReadResult result = surface.RenderAndRead(job.Scene, job.Sources, items, drawWhileLoading, ref buffers[slot],
                                                            out int w, out int h, out DecodeSummary summary, out string? error, finalQuality: true);
            switch (result)
            {
                case FrameReadResult.ImagesLoading:
                    ct.ThrowIfCancellationRequested();
                    if (Stopwatch.GetTimestamp() > giveUpAt)
                        drawWhileLoading = true;
                    else
                        Thread.Sleep(20);
                    continue;
                case FrameReadResult.Failed:
                    return new RenderStep(false, 0, 0, null, error ?? "unknown error");
                default:
                    return new RenderStep(true, w, h, summary.FirstError, null);
            }
        }
    }

    private static async Task WriteAsync(Stream stdin, byte[] data, int count, CancellationToken ct) =>
        await stdin.WriteAsync(data.AsMemory(0, count), ct);

    private static async Task<ExportResult> FailedAsync(Process process, string partPath, FfmpegTools.StderrTail stderr, string message)
    {
        KillAndClean(process, partPath);
        string tail = await Task.Run(stderr.Text);
        return Fail(tail.Length > 0 && !message.Contains(tail, StringComparison.Ordinal) ? message + " ffmpeg said: " + tail : message);
    }

    private static void KillAndClean(Process? process, string partPath)
    {
        if (process != null)
            FfmpegTools.Kill(process);
        try
        {
            if (Directory.Exists(partPath))
                Directory.Delete(partPath, true);
            else if (File.Exists(partPath))
                File.Delete(partPath);
        }
        catch (IOException)
        {
            // still held for a moment: it is only the partial file
        }
    }

    private static ExportResult Fail(string message) => new(ExportOutcome.Failed, message);

    public static string FormatDuration(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
}
