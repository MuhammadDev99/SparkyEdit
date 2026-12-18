namespace SparkyEdit.Mcp.Creator;

using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

internal sealed record AudioReactiveSample(double Energy, double BeatPhase, bool IsBeat, double Bpm);

internal sealed record AudioReactiveTrack(double StartSeconds, double EndSeconds, double Bpm, double[] Beats, double[] Energy)
{
    public AudioReactiveSample SampleAt(double localSeconds)
    {
        double absT = StartSeconds + Math.Max(0.0, localSeconds);
        double energy = 0.0;
        if (Energy.Length == 1)
        {
            energy = Math.Clamp(Energy[0], 0.0, 1.0);
        }
        else if (Energy.Length > 1 && EndSeconds > StartSeconds)
        {
            double u = Math.Clamp((absT - StartSeconds) / (EndSeconds - StartSeconds), 0.0, 1.0) * (Energy.Length - 1);
            int i0 = (int)Math.Floor(u);
            int i1 = Math.Min(Energy.Length - 1, i0 + 1);
            double frac = u - i0;
            energy = Math.Clamp(Energy[i0] * (1.0 - frac) + Energy[i1] * frac, 0.0, 1.0);
        }

        bool isBeat = false;
        double beatPhase = 0.0;
        if (Beats.Length > 0)
        {
            int next = Array.BinarySearch(Beats, absT);
            if (next >= 0)
            {
                isBeat = true;
                beatPhase = 0.0;
            }
            else
            {
                int idx = ~next;
                double prevBeat = idx > 0 ? Beats[idx - 1] : double.NegativeInfinity;
                double nextBeat = idx < Beats.Length ? Beats[idx] : double.PositiveInfinity;
                isBeat = (absT - prevBeat) <= 0.045 || (nextBeat - absT) <= 0.045;
                if (idx > 0 && idx < Beats.Length && nextBeat > prevBeat)
                    beatPhase = Math.Clamp((absT - prevBeat) / (nextBeat - prevBeat), 0.0, 1.0);
                else if (Bpm > 0)
                    beatPhase = (absT * Bpm / 60.0) % 1.0;
            }
        }
        else if (Bpm > 0)
        {
            beatPhase = (absT * Bpm / 60.0) % 1.0;
        }

        return new AudioReactiveSample(energy, beatPhase, isBeat, Bpm);
    }
}

internal sealed record AnimatedHtmlOptions
{
    public required string Html { get; init; }
    public string Name { get; init; } = "WebClip";
    public int Width { get; init; } = 1280;
    public int Height { get; init; } = 720;
    public int Fps { get; init; } = 24;
    public double Duration { get; init; } = 3.0;
    public bool Transparent { get; init; } = true;
    public AudioReactiveTrack? Audio { get; init; }
}

internal sealed record AnimatedWebVideo(string Path, int Width, int Height, int Fps, int TotalFrames, bool CacheHit, List<string> Warnings);

/// <summary>
/// Deterministic animated HTML5 / Canvas2D / SVG / WebGL2 / Three.js clip renderer.
/// Runs offline in a network-locked headless browser, stepping <c>window.renderFrame({ t, frame, fps, duration, width, height })</c>
/// frame-by-frame (or CSS animations if no <c>renderFrame</c> is defined) and encoding hash-cached transparent VP9 or H.264 video.
/// </summary>
internal static class HtmlAnimator
{
    private const int MaxHtmlChars = 1_000_000;
    private static readonly Regex ExternalRef = new(@"(?:\b(?:src|href|poster)\s*=\s*[""']?\s*https?:|url\(\s*[""']?\s*https?:|@import)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex HeadOpen = new(@"<head(?:\s[^>]*)?>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex HtmlOpen = new(@"<html(?:\s[^>]*)?>", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string OutputFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "SparkyEdit", "MCP WebClips");

    public static string BuildCsp() =>
        "default-src 'none'; script-src 'unsafe-inline' 'unsafe-eval' blob:; style-src 'unsafe-inline'; img-src data: blob:; font-src data:; connect-src 'none'; frame-src 'none'; base-uri 'none'; form-action 'none'";

    public static string ComputeHash(AnimatedHtmlOptions o)
    {
        int w = Math.Clamp(o.Width, 64, 1920);
        int h = Math.Clamp(o.Height, 64, 1080);
        int fps = Math.Clamp(o.Fps, 1, 60);
        double dur = Math.Clamp(o.Duration, 0.1, 30.0);
        string audioSig = o.Audio is { } a
            ? $"|a:{a.Bpm.ToString("0.##", CultureInfo.InvariantCulture)}:{a.Beats.Length}:{(a.Beats.Length > 0 ? a.Beats[0].ToString("0.###", CultureInfo.InvariantCulture) : "")}:{a.Energy.Length}"
            : string.Empty;
        string key = $"{o.Html}\n|{w}x{h}|{fps}|{dur.ToString("0.###", CultureInfo.InvariantCulture)}|{o.Transparent}{audioSig}";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return Convert.ToHexString(hash[..16]).ToLowerInvariant();
    }

    internal static string PrepareAnimatedHtml(string html, bool transparent, List<string> warnings)
    {
        if (html.Length > MaxHtmlChars)
            throw new HtmlRenderException($"The HTML is {html.Length:N0} characters; the limit is {MaxHtmlChars:N0}.");
        if (ExternalRef.IsMatch(html))
            warnings.Add("External links (http/https, @import) are blocked in offline sandbox mode. Inline your JS/CSS or embed assets as data: URIs or mcp-image:Name.png.");

        html = HtmlRasterizer.EmbedImages(html, warnings);

        string bg = transparent ? "transparent" : "#000000";
        string head = $"<meta charset=\"utf-8\"><meta http-equiv=\"Content-Security-Policy\" content=\"{BuildCsp()}\"><style>html,body{{margin:0;padding:0;overflow:hidden;background:{bg}}}</style>";

        Match headTag = HeadOpen.Match(html);
        if (headTag.Success)
            return html.Insert(headTag.Index + headTag.Length, head);
        Match htmlTag = HtmlOpen.Match(html);
        if (htmlTag.Success)
            return html.Insert(htmlTag.Index + htmlTag.Length, "<head>" + head + "</head>");
        return "<!DOCTYPE html><html><head>" + head + "</head><body>" + html + "</body></html>";
    }

    /// <summary>Renders <paramref name="sampleFrames"/> evenly spaced frames into a labeled contact strip without touching the timeline or assets.</summary>
    public static async Task<(byte[] Png, List<string> Warnings)> PreviewStripAsync(AnimatedHtmlOptions options, int sampleFrames, CancellationToken ct)
    {
        int n = Math.Clamp(sampleFrames, 2, 16);
        int w = Math.Clamp(options.Width, 64, 1920);
        int h = Math.Clamp(options.Height, 64, 1080);
        int fps = Math.Clamp(options.Fps, 1, 60);
        double dur = Math.Clamp(options.Duration, 0.1, 30.0);
        int totalFrames = Math.Max(1, (int)Math.Round(dur * fps));

        int previewW = Math.Min(480, w);
        int previewH = Math.Max(1, (int)Math.Round((double)h * previewW / w));
        var warnings = new List<string>();
        var cells = new List<StripCell>(n);

        await RunBrowserSessionAsync(options with { Width = w, Height = h, Fps = fps, Duration = dur }, warnings, async (cdp, token) =>
        {
            for (int i = 0; i < n; i++)
            {
                token.ThrowIfCancellationRequested();
                int frame = n == 1 ? 0 : (int)Math.Round((double)(totalFrames - 1) * i / (n - 1));
                double t = frame / (double)fps;
                byte[] png = await CaptureStepPngAsync(cdp, t, frame, fps, dur, w, h, options.Audio?.SampleAt(t), token);
                using var bmp = SkiaSharp.SKBitmap.Decode(png) ?? throw new HtmlRenderException("Failed to decode browser frame.");
                byte[] rgb = BitmapToRgb(bmp, previewW, previewH);
                cells.Add(new StripCell(rgb, previewW, previewH, $"{t.ToString("0.##", CultureInfo.InvariantCulture)}s f{frame}"));
            }
        }, ct);

        int cols = StripComposer.AutoColumns(cells.Count);
        byte[] stripRgb = StripComposer.Compose(cells, cols, out int sw, out int sh);
        return (Png.EncodeRgb(stripRgb, sw, sh), warnings.Distinct().ToList());
    }

    /// <summary>Renders all frames and encodes a hash-cached video file (<c>.webm</c> with alpha or <c>.mp4</c>).</summary>
    public static async Task<AnimatedWebVideo> RenderVideoAsync(AnimatedHtmlOptions options, CancellationToken ct)
    {
        int w = Math.Clamp(options.Width, 64, 1920) & ~1;
        int h = Math.Clamp(options.Height, 64, 1080) & ~1;
        int fps = Math.Clamp(options.Fps, 1, 60);
        double dur = Math.Clamp(options.Duration, 0.1, 30.0);
        int totalFrames = Math.Max(1, (int)Math.Round(dur * fps));

        Directory.CreateDirectory(OutputFolder);
        string hash = ComputeHash(options with { Width = w, Height = h, Fps = fps, Duration = dur });
        string ext = options.Transparent ? ".webm" : ".mp4";
        string outPath = Path.Combine(OutputFolder, $"web_{hash}{ext}");
        var warnings = new List<string>();

        if (File.Exists(outPath) && new FileInfo(outPath).Length > 0)
            return new AnimatedWebVideo(outPath, w, h, fps, totalFrames, CacheHit: true, warnings);

        string? ffmpeg = FindFfmpeg();
        if (ffmpeg == null)
            throw new HtmlRenderException("ffmpeg was not found to encode the animated web clip.");

        string tmpPath = outPath + ".tmp" + ext;
        var psi = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardError = true,
        };
        string[] ffArgs = options.Transparent
            ? ["-y", "-v", "error", "-f", "image2pipe", "-vcodec", "png", "-framerate", fps.ToString(CultureInfo.InvariantCulture), "-i", "-", "-c:v", "libvpx-vp9", "-pix_fmt", "yuva420p", "-b:v", "0", "-crf", "24", "-deadline", "realtime", "-cpu-used", "4", tmpPath]
            : ["-y", "-v", "error", "-f", "image2pipe", "-vcodec", "png", "-framerate", fps.ToString(CultureInfo.InvariantCulture), "-i", "-", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-preset", "fast", "-crf", "18", "-movflags", "+faststart", tmpPath];
        foreach (string a in ffArgs)
            psi.ArgumentList.Add(a);

        using Process ffProc = Process.Start(psi) ?? throw new HtmlRenderException("Could not start ffmpeg.");
        Task<string> stderrTask = ffProc.StandardError.ReadToEndAsync(ct);

        try
        {
            await RunBrowserSessionAsync(options with { Width = w, Height = h, Fps = fps, Duration = dur }, warnings, async (cdp, token) =>
            {
                for (int frame = 0; frame < totalFrames; frame++)
                {
                    token.ThrowIfCancellationRequested();
                    double t = frame / (double)fps;
                    byte[] png = await CaptureStepPngAsync(cdp, t, frame, fps, dur, w, h, options.Audio?.SampleAt(t), token);
                    await ffProc.StandardInput.BaseStream.WriteAsync(png, token);
                }
                await ffProc.StandardInput.BaseStream.FlushAsync(token);
                ffProc.StandardInput.Close();
            }, ct);

            await ffProc.WaitForExitAsync(ct);
            string err = await stderrTask;
            if (ffProc.ExitCode != 0)
                throw new HtmlRenderException("ffmpeg failed encoding animated web clip: " + err);

            if (File.Exists(outPath))
                File.Delete(outPath);
            File.Move(tmpPath, outPath);
        }
        finally
        {
            try { if (!ffProc.HasExited) ffProc.Kill(true); } catch { }
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
        }

        return new AnimatedWebVideo(outPath, w, h, fps, totalFrames, CacheHit: false, warnings.Distinct().ToList());
    }

    private static async Task RunBrowserSessionAsync(
        AnimatedHtmlOptions o, List<string> warnings, Func<HtmlRasterizer.Cdp, CancellationToken, Task> body, CancellationToken ct)
    {
        string? exe = HtmlRasterizer.FindBrowser();
        if (exe == null)
            throw new HtmlRenderException("No Chrome/Edge browser found. Set SPARKY_BROWSER to its executable path.");

        string html = PrepareAnimatedHtml(o.Html, o.Transparent, warnings);
        HtmlRasterizer.CleanStaleProfiles();
        string profile = Path.Combine(Path.GetTempPath(), "sparkyedit-html-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(profile);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(120));
        CancellationToken token = timeout.Token;

        Process? proc = null;
        HtmlRasterizer.Cdp? cdp = null;
        try
        {
            proc = Process.Start(HtmlRasterizer.BrowserStartInfo(exe, profile, allowWebGl: true))
                ?? throw new HtmlRenderException("The browser could not be started.");
            int port = await HtmlRasterizer.WaitForPortAsync(profile, proc, token);
            string socket = await HtmlRasterizer.FindPageSocketAsync(port, token);
            cdp = new HtmlRasterizer.Cdp();
            await cdp.ConnectAsync(new Uri(socket), token);

            await cdp.CallAsync("Page.enable", null, token);
            await cdp.CallAsync("Runtime.enable", null, token);
            await cdp.CallAsync("Log.enable", null, token);
            await cdp.CallAsync("Fetch.enable", new JObject { ["patterns"] = new JArray(new JObject { ["urlPattern"] = "*" }) }, token);
            if (o.Transparent)
                await cdp.CallAsync("Emulation.setDefaultBackgroundColorOverride", new JObject { ["color"] = new JObject { ["r"] = 0, ["g"] = 0, ["b"] = 0, ["a"] = 0 } }, token);
            await cdp.CallAsync("Emulation.setDeviceMetricsOverride", new JObject { ["width"] = o.Width, ["height"] = o.Height, ["deviceScaleFactor"] = 1, ["mobile"] = false }, token);

            JObject tree = await cdp.CallAsync("Page.getFrameTree", null, token);
            string frameId = (string?)tree["frameTree"]?["frame"]?["id"] ?? throw new HtmlRenderException("Browser did not report its frame.");
            await cdp.CallAsync("Page.setDocumentContent", new JObject { ["frameId"] = frameId, ["html"] = html }, token);
            await HtmlRasterizer.EvalAsync(cdp, "(async () => { try { await document.fonts.ready; } catch (e) {} return true; })()", token);

            await body(cdp, token);

            lock (cdp.Blocked)
                foreach (string b in cdp.Blocked.Take(5))
                    warnings.Add("Blocked external request: " + b);
            lock (cdp.Messages)
                foreach (string m in cdp.Messages.Take(5))
                    warnings.Add("Browser console: " + m);
        }
        finally
        {
            cdp?.Dispose();
            if (proc != null)
            {
                try { if (!proc.HasExited) proc.Kill(true); await Task.Run(() => proc.WaitForExit(2000)); } catch { }
                proc.Dispose();
            }
            HtmlRasterizer.TryDelete(profile);
        }
    }

    private static async Task<byte[]> CaptureStepPngAsync(HtmlRasterizer.Cdp cdp, double t, int frame, int fps, double dur, int w, int h, AudioReactiveSample? audio, CancellationToken ct)
    {
        AudioReactiveSample a = audio ?? new AudioReactiveSample(0.0, 0.0, false, 0.0);
        string expr = string.Format(CultureInfo.InvariantCulture,
            "(async () => {{ " +
            "if (typeof window.renderFrame === 'function') {{ " +
            "  await window.renderFrame({{ t: {0:0.######}, frame: {1}, fps: {2}, duration: {3:0.######}, width: {4}, height: {5}, audio: {{ energy: {6:0.####}, beatPhase: {7:0.####}, isBeat: {8}, bpm: {9:0.##} }} }}); " +
            "}} else {{ " +
            "  document.getAnimations().forEach(a => {{ try {{ a.pause(); a.currentTime = {0:0.######} * 1000; }} catch (e) {{}} }}); " +
            "}} " +
            "await new Promise(r => requestAnimationFrame(() => requestAnimationFrame(r))); " +
            "return true; " +
            "}})()", t, frame, fps, dur, w, h, a.Energy, a.BeatPhase, a.IsBeat ? "true" : "false", a.Bpm);

        await HtmlRasterizer.EvalAsync(cdp, expr, ct);
        JObject r = await cdp.CallAsync("Page.captureScreenshot", new JObject { ["format"] = "png", ["fromSurface"] = true }, ct);
        return Convert.FromBase64String((string?)r["data"] ?? throw new HtmlRenderException("Browser returned empty screenshot."));
    }

    private static byte[] BitmapToRgb(SkiaSharp.SKBitmap bmp, int targetW, int targetH)
    {
        using SkiaSharp.SKBitmap scaled = (bmp.Width == targetW && bmp.Height == targetH)
            ? bmp.Copy()
            : bmp.Resize(new SkiaSharp.SKImageInfo(targetW, targetH, SkiaSharp.SKColorType.Rgba8888, SkiaSharp.SKAlphaType.Premul), SkiaSharp.SKSamplingOptions.Default);
        var rgb = new byte[targetW * targetH * 3];
        ReadOnlySpan<byte> px = scaled.GetPixelSpan();
        int rb = scaled.RowBytes;
        for (int y = 0; y < targetH; y++)
        {
            int row = y * rb;
            for (int x = 0; x < targetW; x++)
            {
                int i = row + x * 4;
                int o = (y * targetW + x) * 3;
                // composite over dark checkerboard-like backdrop for transparent regions in preview strip
                byte a = px[i + 3];
                byte bg = ((x / 12 + y / 12) & 1) == 0 ? (byte)28 : (byte)38;
                rgb[o] = (byte)(px[i] + bg * (255 - a) / 255);
                rgb[o + 1] = (byte)(px[i + 1] + bg * (255 - a) / 255);
                rgb[o + 2] = (byte)(px[i + 2] + bg * (255 - a) / 255);
            }
        }
        return rgb;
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
