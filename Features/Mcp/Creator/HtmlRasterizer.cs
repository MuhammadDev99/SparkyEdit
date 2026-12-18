namespace SparkyEdit.Mcp.Creator;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SkiaSharp;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

/// <summary>The HTML could not be drawn (no browser, a bad selector, a timeout ...). The message is meant for the AI.</summary>
internal sealed class HtmlRenderException(string message) : Exception(message);

/// <summary>What to draw and how. Sizes are CSS pixels.</summary>
internal sealed record HtmlRenderOptions
{
    public required string Html { get; init; }

    /// <summary>Layout width of the page (what <c>100%</c> / <c>vw</c> mean).</summary>
    public int Width { get; init; } = 1024;

    /// <summary>Layout height; null = as tall as the content.</summary>
    public int? Height { get; init; }

    /// <summary>Device pixel ratio: 2 = twice as many pixels, crisper when the picture is shown large.</summary>
    public double Scale { get; init; } = 1;

    /// <summary>Cut away the fully transparent margins (so the picture is as big as what is drawn). Ignored with <see cref="Selector"/>.</summary>
    public bool Trim { get; init; } = true;

    /// <summary>Transparent margin added around the cropped picture (CSS px).</summary>
    public int Padding { get; init; }

    /// <summary>Crop to the box of the first element matching this CSS selector.</summary>
    public string? Selector { get; init; }

    /// <summary>Pause every CSS animation / transition at this many seconds before drawing.</summary>
    public double? FreezeAt { get; init; }
}

/// <summary>The full-size picture and, when it is bigger than asked for, a smaller one to show to the AI.</summary>
internal sealed class HtmlRendered : IDisposable
{
    public required BuiltImage Full { get; init; }
    public BuiltImage? Preview { get; init; }
    public List<string> Warnings { get; } = [];

    public BuiltImage Shown => Preview ?? Full;

    public void Dispose()
    {
        Full.Dispose();
        Preview?.Dispose();
    }
}

/// <summary>
/// HTML + CSS -> transparent PNG. A throw-away headless Edge (or Chrome) is started, driven over the DevTools protocol (a loopback WebSocket, nothing to install: Edge ships with Windows),
/// given the HTML with a fully transparent page background, and asked for a screenshot. The browser is killed afterwards and its profile folder deleted.
/// <para>The AI's HTML is untrusted, and the MCP server sits on loopback, so the page is locked down three ways: a Content-Security-Policy that allows only inline CSS and data: pictures / fonts
/// (so no scripts, frames or network), a dead proxy for everything including loopback, and a DevTools request filter that fails every request except data: / about:. The page is injected into about:blank
/// (not loaded from a file), so it also cannot navigate to file:// and read local files.</para>
/// </summary>
internal static class HtmlRasterizer
{
    private const int MaxSide = ImageBuilder.MaxSide;
    private const int MaxHtmlChars = 1_000_000;
    private const long MaxEmbeddedBytes = 24L * 1024 * 1024;
    private const int MinSide = 16;

    private const string Csp = "default-src 'none'; style-src 'unsafe-inline'; img-src data:; font-src data:; base-uri 'none'; form-action 'none'";

    private static readonly Regex McpImageRef = new(@"mcp-image:([^""'()<>]+?\.(?:png|jpe?g|webp|gif))", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ExternalRef = new(@"(?:\b(?:src|href|poster)\s*=\s*[""']?\s*https?:|url\(\s*[""']?\s*https?:|@import)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex HeadOpen = new(@"<head(?:\s[^>]*)?>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex HtmlOpen = new(@"<html(?:\s[^>]*)?>", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // ------------------------------------------------------------------ entry point

    /// <param name="previewSide">Longest side of the picture returned for the AI to look at; a smaller second picture is made when the full one is bigger.</param>
    public static async Task<HtmlRendered> RenderAsync(HtmlRenderOptions options, string name, int previewSide, CancellationToken ct)
    {
        string? exe = FindBrowser();
        if (exe == null)
            throw new HtmlRenderException("No Microsoft Edge or Google Chrome was found (Edge is part of Windows 10 / 11). Install one, or set the environment variable SPARKY_BROWSER to the full path of msedge.exe / chrome.exe and restart SparkyEdit.");

        var warnings = new List<string>();
        string html = PrepareHtml(options.Html, warnings);

        CleanStaleProfiles();
        string profile = Path.Combine(Path.GetTempPath(), "sparkyedit-html-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(profile);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        CancellationToken token = timeout.Token;

        Process? proc = null;
        Cdp? cdp = null;
        try
        {
            proc = Process.Start(BrowserStartInfo(exe, profile)) ?? throw new HtmlRenderException("The browser could not be started.");
            int port = await WaitForPortAsync(profile, proc, token);
            string socket = await FindPageSocketAsync(port, token);
            cdp = new Cdp();
            await cdp.ConnectAsync(new Uri(socket), token);

            HtmlRendered rendered = await ShootAsync(cdp, options, html, name, previewSide, warnings, token);
            return rendered;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new HtmlRenderException("The browser needed longer than 30 seconds. Is the HTML very heavy (huge blur, thousands of elements)?");
        }
        finally
        {
            cdp?.Dispose();
            if (proc != null)
            {
                try
                {
                    if (!proc.HasExited)
                        proc.Kill(true);
                    await Task.Run(() => proc.WaitForExit(2000));
                }
                catch (Exception)
                {
                }
                proc.Dispose();
            }
            TryDelete(profile);
        }
    }

    // ------------------------------------------------------------------ the drawing session

    private static async Task<HtmlRendered> ShootAsync(Cdp cdp, HtmlRenderOptions o, string html, string name, int previewSide, List<string> warnings, CancellationToken ct)
    {
        await cdp.CallAsync("Page.enable", null, ct);
        await cdp.CallAsync("Runtime.enable", null, ct);
        await cdp.CallAsync("Log.enable", null, ct);

        // every request except data: / about: is failed (see Cdp.HandleEvent)
        await cdp.CallAsync("Fetch.enable", new JObject { ["patterns"] = new JArray(new JObject { ["urlPattern"] = "*" }) }, ct);

        // a see-through page
        await cdp.CallAsync("Emulation.setDefaultBackgroundColorOverride", new JObject { ["color"] = new JObject { ["r"] = 0, ["g"] = 0, ["b"] = 0, ["a"] = 0 } }, ct);

        int vw = o.Width;
        int startHeight = o.Height ?? MinSide;
        await cdp.CallAsync("Emulation.setDeviceMetricsOverride", Metrics(vw, startHeight, 1), ct);

        JObject tree = await cdp.CallAsync("Page.getFrameTree", null, ct);
        string frameId = (string?)tree["frameTree"]?["frame"]?["id"] ?? throw new HtmlRenderException("The browser did not report its page.");
        await cdp.CallAsync("Page.setDocumentContent", new JObject { ["frameId"] = frameId, ["html"] = html }, ct);

        // fonts and pictures decoded
        await EvalAsync(cdp, "(async () => { try { await document.fonts.ready; await Promise.all(Array.from(document.images).map(i => i.decode().catch(() => {}))); } catch (e) {} return true; })()", ct);

        if (o.FreezeAt is double at)
        {
            string t = at.ToString("0.###", CultureInfo.InvariantCulture);
            await EvalAsync(cdp, "(async () => { document.getAnimations().forEach(a => { try { a.pause(); a.currentTime = " + t + " * 1000; } catch (e) {} }); await new Promise(r => setTimeout(r, 60)); return true; })()", ct);
        }

        // how big is the content
        JObject size = JObject.Parse(await EvalAsync(cdp, "JSON.stringify({ w: Math.max(document.documentElement.scrollWidth, document.body ? document.body.scrollWidth : 0), h: Math.max(document.documentElement.scrollHeight, document.body ? document.body.scrollHeight : 0) })", ct));
        int contentW = (int)Math.Ceiling((double?)size["w"] ?? 0);
        int contentH = (int)Math.Ceiling((double?)size["h"] ?? 0);

        if (contentW > vw)
            warnings.Add($"The content is {contentW} px wide but width is {vw}: the right part is cut off. Raise width or make the layout narrower.");
        int vh = o.Height ?? Math.Clamp(contentH, MinSide, MaxSide);
        if (o.Height == null && contentH > MaxSide)
            warnings.Add($"The content is {contentH} px tall; only the top {MaxSide} px are drawn.");
        if (o.Height != null && contentH > o.Height.Value)
            warnings.Add($"The content is {contentH} px tall but height is {o.Height}: the bottom is cut off.");

        // an element to crop to
        JObject? clip = null;
        if (!string.IsNullOrEmpty(o.Selector))
        {
            string literal = JsonConvert.ToString(o.Selector);
            string found;
            try
            {
                found = await EvalAsync(cdp, "(() => { const e = document.querySelector(" + literal + "); if (!e) return 'null'; const r = e.getBoundingClientRect(); return JSON.stringify({ x: r.left + window.scrollX, y: r.top + window.scrollY, w: r.width, h: r.height }); })()", ct);
            }
            catch (HtmlRenderException)
            {
                throw new HtmlRenderException($"selector {o.Selector} is not a valid CSS selector.");
            }
            if (found == "null")
                throw new HtmlRenderException($"selector {o.Selector} matches no element in the HTML.");
            JObject box = JObject.Parse(found);
            double bw = (double?)box["w"] ?? 0, bh = (double?)box["h"] ?? 0;
            if (bw < 1 || bh < 1)
                throw new HtmlRenderException($"The element {o.Selector} has no size (display: none, or empty).");
            double x0 = Math.Max(0, ((double?)box["x"] ?? 0) - o.Padding);
            double y0 = Math.Max(0, ((double?)box["y"] ?? 0) - o.Padding);
            double x1 = ((double?)box["x"] ?? 0) + bw + o.Padding;
            double y1 = ((double?)box["y"] ?? 0) + bh + o.Padding;
            vw = Math.Clamp((int)Math.Ceiling(Math.Max(vw, x1)), MinSide, MaxSide);
            vh = Math.Clamp((int)Math.Ceiling(Math.Max(vh, y1)), MinSide, MaxSide);
            clip = new JObject { ["x"] = x0, ["y"] = y0, ["width"] = Math.Min(x1 - x0, vw - x0), ["height"] = Math.Min(y1 - y0, vh - y0), ["scale"] = 1 };
        }

        // the biggest scale that keeps the picture within the size limit
        double outW = clip != null ? (double)clip["width"]! : vw;
        double outH = clip != null ? (double)clip["height"]! : vh;
        double scale = Math.Clamp(o.Scale, 0.25, 4);
        double maxScale = MaxSide / Math.Max(1.0, Math.Max(outW, outH));
        if (scale > maxScale)
        {
            if (o.Scale > 1)
                warnings.Add($"scale was lowered to {maxScale:0.##} so that the picture stays within {MaxSide} px.");
            scale = maxScale;
        }

        async Task<BuiltImage> ShotAsync(double s)
        {
            await cdp.CallAsync("Emulation.setDeviceMetricsOverride", Metrics(vw, vh, s), ct);
            var p = new JObject { ["format"] = "png", ["fromSurface"] = true };
            if (clip != null)
                p["clip"] = clip;
            JObject r = await cdp.CallAsync("Page.captureScreenshot", p, ct);
            byte[] png = Convert.FromBase64String((string?)r["data"] ?? throw new HtmlRenderException("The browser returned no picture."));
            SKBitmap bmp = SKBitmap.Decode(png) ?? throw new HtmlRenderException("The browser's picture could not be read.");
            int pad = (int)Math.Round(o.Padding * s);
            SKBitmap final = clip != null ? bmp : TrimAndPad(bmp, o.Trim, pad, warnings);
            return new BuiltImage { Bitmap = final, Name = name, Width = final.Width, Height = final.Height, Layers = 1, Transparent = HasTransparency(final) };
        }

        BuiltImage full = await ShotAsync(scale);

        BuiltImage? preview = null;
        int longest = Math.Max(full.Width, full.Height);
        if (longest > previewSide)
        {
            // the same page again, drawn smaller (a second look at the same document; no second browser)
            int before = warnings.Count;
            preview = await ShotAsync(scale * previewSide / longest);
            if (warnings.Count > before)
                warnings.RemoveRange(before, warnings.Count - before);
        }

        var result = new HtmlRendered { Full = full, Preview = preview };
        result.Warnings.AddRange(warnings.Distinct());
        string[] blocked, messages;
        lock (cdp.Blocked)
            blocked = cdp.Blocked.Take(5).ToArray();
        lock (cdp.Messages)
            messages = cdp.Messages.Take(5).ToArray();
        foreach (string b in blocked)
            result.Warnings.Add("A request was blocked: " + b + ". Pages cannot load anything from outside: embed pictures as data: URIs, or use mcp-image:Name.png for a picture from the MCP Images folder.");
        foreach (string m in messages)
            result.Warnings.Add("The browser says: " + m);
        return result;
    }

    private static JObject Metrics(int width, int height, double scale) => new()
    {
        ["width"] = width,
        ["height"] = height,
        ["deviceScaleFactor"] = scale,
        ["mobile"] = false
    };

    internal static async Task<string> EvalAsync(Cdp cdp, string expression, CancellationToken ct)
    {
        JObject r = await cdp.CallAsync("Runtime.evaluate", new JObject { ["expression"] = expression, ["awaitPromise"] = true, ["returnByValue"] = true }, ct);
        if (r["exceptionDetails"] is JObject ex)
        {
            string text = (string?)ex["exception"]?["description"] ?? (string?)ex["text"] ?? "error";
            throw new HtmlRenderException("The page could not be read: " + text.Split('\n')[0]);
        }
        return r["result"]?["value"]?.ToString() ?? string.Empty;
    }

    // ------------------------------------------------------------------ the picture

    /// <summary>Crops to the pixels that are drawn (alpha 3+ of 255, so a ghost of a shadow does not count) and adds a transparent margin.</summary>
    private static SKBitmap TrimAndPad(SKBitmap src, bool trim, int pad, List<string> warnings)
    {
        int w = src.Width, h = src.Height;
        int x0 = 0, y0 = 0, x1 = w, y1 = h;

        if (trim)
        {
            if (!ContentBounds(src, out x0, out y0, out x1, out y1))
            {
                warnings.Add("Nothing visible was drawn: the picture is fully transparent. (Text without a colour in a dark default? Check that the elements have a size and a colour.)");
                return src;
            }
        }
        int cw = x1 - x0, ch = y1 - y0;
        if (x0 == 0 && y0 == 0 && cw == w && ch == h && pad == 0)
            return src;

        using var sub = new SKBitmap();
        if (!src.ExtractSubset(sub, SKRectI.Create(x0, y0, cw, ch)))
            return src;
        var info = new SKImageInfo(cw + 2 * pad, ch + 2 * pad, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        surface.Canvas.Clear(SKColors.Transparent);
        surface.Canvas.DrawBitmap(sub, pad, pad);
        using SKImage image = surface.Snapshot();
        SKBitmap result = SKBitmap.FromImage(image);
        src.Dispose();
        return result;
    }

    private static bool ContentBounds(SKBitmap bmp, out int x0, out int y0, out int x1, out int y1)
    {
        int w = bmp.Width, h = bmp.Height;
        x0 = w;
        y0 = h;
        x1 = 0;
        y1 = 0;
        if (bmp.BytesPerPixel != 4)
        {
            x0 = 0;
            y0 = 0;
            x1 = w;
            y1 = h;
            return true;
        }
        ReadOnlySpan<byte> px = bmp.GetPixelSpan();
        int rowBytes = bmp.RowBytes;
        int minX = w, minY = h, maxX = -1, maxY = -1;
        for (int y = 0; y < h; y++)
        {
            int row = y * rowBytes;
            for (int x = 0; x < w; x++)
            {
                if (px[row + x * 4 + 3] < 3)
                    continue;
                if (x < minX)
                    minX = x;
                if (x > maxX)
                    maxX = x;
                if (y < minY)
                    minY = y;
                maxY = y;
            }
        }
        if (maxX < 0)
            return false;
        x0 = minX;
        y0 = minY;
        x1 = maxX + 1;
        y1 = maxY + 1;
        return true;
    }

    private static bool HasTransparency(SKBitmap bmp)
    {
        if (bmp.BytesPerPixel != 4)
            return false;
        ReadOnlySpan<byte> px = bmp.GetPixelSpan();
        int rowBytes = bmp.RowBytes;
        for (int y = 0; y < bmp.Height; y++)
        {
            int row = y * rowBytes;
            for (int x = 0; x < bmp.Width; x++)
            {
                if (px[row + x * 4 + 3] < 255)
                    return true;
            }
        }
        return false;
    }

    // ------------------------------------------------------------------ the HTML

    /// <summary>Adds the locked-down head (CSP, no margin, see-through) and swaps mcp-image:Name.png for the picture's bytes.</summary>
    private static string PrepareHtml(string html, List<string> warnings)
    {
        if (html.Length > MaxHtmlChars)
            throw new HtmlRenderException($"The HTML is {html.Length:N0} characters; the limit is {MaxHtmlChars:N0}. Use a repeat in CSS (gradients, background-image patterns) instead of many elements.");

        if (html.Contains("<script", StringComparison.OrdinalIgnoreCase))
            warnings.Add("Scripts are never run (the picture is made from HTML and CSS only). Draw with CSS, inline SVG or CSS animations (freeze_at).");
        if (ExternalRef.IsMatch(html))
            warnings.Add("External links (http / https, @import) are blocked. Embed pictures as data: URIs, or use mcp-image:Name.png; fonts: use installed families by name (install_font) in font-family.");

        html = EmbedImages(html, warnings);

        string head = "<meta charset=\"utf-8\"><meta http-equiv=\"Content-Security-Policy\" content=\"" + Csp + "\"><style>html,body{margin:0;padding:0;background:transparent}</style>";

        Match headTag = HeadOpen.Match(html);
        if (headTag.Success)
            return html.Insert(headTag.Index + headTag.Length, head);

        Match htmlTag = HtmlOpen.Match(html);
        if (htmlTag.Success)
            return html.Insert(htmlTag.Index + htmlTag.Length, "<head>" + head + "</head>");

        return "<!DOCTYPE html><html><head>" + head + "</head><body>" + html + "</body></html>";
    }

    /// <summary>mcp-image:Name.png (from Documents\SparkyEdit\MCP Images, spaces as %20) becomes a data: URI, so earlier pictures can be part of the HTML.</summary>
    internal static string EmbedImages(string html, List<string> warnings)
    {
        long total = 0;
        var cache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        const string blank = "data:image/gif;base64,R0lGODlhAQABAAAAACH5BAEKAAEALAAAAAABAAEAAAICTAEAOw==";

        return McpImageRef.Replace(html, m =>
        {
            string file = Uri.UnescapeDataString(m.Groups[1].Value);
            if (cache.TryGetValue(file, out string? known))
                return known;

            string uri = blank;
            if (file != Path.GetFileName(file) || file.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                warnings.Add($"mcp-image:{file} is not a plain file name.");
            }
            else
            {
                string path = Path.Combine(ImageBuilder.ImageFolder, file);
                if (!File.Exists(path))
                {
                    warnings.Add($"There is no picture \"{file}\" in {ImageBuilder.ImageFolder}.");
                }
                else
                {
                    byte[] bytes = File.ReadAllBytes(path);
                    total += bytes.Length;
                    if (total > MaxEmbeddedBytes)
                        throw new HtmlRenderException("The embedded pictures are bigger than 24 MB together.");
                    string mime = Path.GetExtension(file).ToLowerInvariant() switch
                    {
                        ".jpg" or ".jpeg" => "image/jpeg",
                        ".webp" => "image/webp",
                        ".gif" => "image/gif",
                        _ => "image/png"
                    };
                    uri = "data:" + mime + ";base64," + Convert.ToBase64String(bytes);
                }
            }
            cache[file] = uri;
            return uri;
        });
    }

    // ------------------------------------------------------------------ the browser

    internal static string? FindBrowser()
    {
        string? fromEnv = Environment.GetEnvironmentVariable("SPARKY_BROWSER");
        if (!string.IsNullOrWhiteSpace(fromEnv) && File.Exists(fromEnv))
            return fromEnv;

        if (!OperatingSystem.IsWindows())
        {
            string[] linuxPaths =
            [
                "/usr/bin/google-chrome",
                "/usr/bin/google-chrome-stable",
                "/usr/bin/chromium",
                "/usr/bin/chromium-browser",
                "/usr/bin/microsoft-edge",
                "/snap/bin/chromium",
            ];
            foreach (string p in linuxPaths)
            {
                if (File.Exists(p))
                    return p;
            }
            return null;
        }

        string?[] roots =
        [
            Environment.GetEnvironmentVariable("ProgramFiles(x86)"),
            Environment.GetEnvironmentVariable("ProgramFiles"),
            Environment.GetEnvironmentVariable("LocalAppData")
        ];
        string[] relative =
        [
            Path.Combine("Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine("Google", "Chrome", "Application", "chrome.exe")
        ];
        foreach (string rel in relative)
        {
            foreach (string? root in roots)
            {
                if (string.IsNullOrEmpty(root))
                    continue;
                string path = Path.Combine(root, rel);
                if (File.Exists(path))
                    return path;
            }
        }
        return null;
    }

    internal static ProcessStartInfo BrowserStartInfo(string exe, string profile, bool allowWebGl = false)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
        var args = new List<string>
        {
            "--headless=new",
            allowWebGl ? "--enable-webgl" : "--disable-gpu",
            "--hide-scrollbars", "--mute-audio",
            "--no-first-run", "--no-default-browser-check", "--disable-extensions", "--disable-sync", "--disable-component-update",
            "--disable-background-networking", "--disable-default-apps",
            "--force-color-profile=srgb", "--font-render-hinting=none",
            // nothing leaves the page: every request goes to a dead proxy, loopback included (the MCP server lives there)
            "--proxy-server=http://127.0.0.1:9", "--proxy-bypass-list=<-loopback>",
            "--remote-debugging-port=0", "--user-data-dir=" + profile,
            "--window-size=1024,1024",
        };
        if (allowWebGl)
            args.Add("--ignore-gpu-blocklist");
        args.Add("about:blank");
        foreach (string a in args)
            psi.ArgumentList.Add(a);
        return psi;
    }

    internal static async Task<int> WaitForPortAsync(string profile, Process proc, CancellationToken ct)
    {
        string file = Path.Combine(profile, "DevToolsActivePort");
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (proc.HasExited)
                throw new HtmlRenderException($"The browser closed right after it started (exit code {proc.ExitCode}).");
            if (File.Exists(file))
            {
                try
                {
                    string[] lines = File.ReadAllLines(file);
                    if (lines.Length > 0 && int.TryParse(lines[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int port) && port > 0)
                        return port;
                }
                catch (IOException)
                {
                }
            }
            await Task.Delay(50, ct);
        }
    }

    internal static async Task<string> FindPageSocketAsync(int port, CancellationToken ct)
    {
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(5) };
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                string json = await http.GetStringAsync($"http://127.0.0.1:{port}/json/list", ct);
                foreach (JObject target in JArray.Parse(json).OfType<JObject>())
                {
                    if ((string?)target["type"] == "page" && (string?)target["webSocketDebuggerUrl"] is { Length: > 0 } url)
                        return url;
                }
            }
            catch (HttpRequestException)
            {
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
            }
            await Task.Delay(100, ct);
        }
    }

    /// <summary>Profile folders of runs that were killed before they could clean up.</summary>
    internal static void CleanStaleProfiles()
    {
        try
        {
            foreach (string dir in Directory.GetDirectories(Path.GetTempPath(), "sparkyedit-html-*"))
            {
                if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(dir) > TimeSpan.FromHours(1))
                    TryDelete(dir);
            }
        }
        catch (Exception)
        {
        }
    }

    internal static void TryDelete(string dir)
    {
        try
        {
            Directory.Delete(dir, true);
        }
        catch (Exception)
        {
        }
    }

    // ------------------------------------------------------------------ DevTools protocol

    /// <summary>The few DevTools calls this needs, over one WebSocket: commands with answers, plus the events that matter (blocked requests, browser messages).</summary>
    internal sealed class Cdp : IDisposable
    {
        private readonly ClientWebSocket _ws = new();
        private readonly SemaphoreSlim _sendLock = new(1, 1);
        private readonly ConcurrentDictionary<int, TaskCompletionSource<JObject>> _pending = new();
        private readonly CancellationTokenSource _stop = new();
        private int _id;
        private Task? _pump;

        public List<string> Blocked { get; } = [];
        public List<string> Messages { get; } = [];

        public async Task ConnectAsync(Uri uri, CancellationToken ct)
        {
            _ws.Options.Proxy = null;
            await _ws.ConnectAsync(uri, ct);
            _pump = Task.Run(PumpAsync);
        }

        public async Task<JObject> CallAsync(string method, JObject? parameters, CancellationToken ct)
        {
            int id = Interlocked.Increment(ref _id);
            var tcs = new TaskCompletionSource<JObject>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[id] = tcs;
            try
            {
                await SendAsync(id, method, parameters, ct);
                using CancellationTokenRegistration reg = ct.Register(() => tcs.TrySetCanceled(ct));
                JObject response = await tcs.Task;
                if (response["error"] is JObject error)
                    throw new HtmlRenderException($"{method}: {(string?)error["message"] ?? "failed"}");
                return response["result"] as JObject ?? new JObject();
            }
            finally
            {
                _pending.TryRemove(id, out _);
            }
        }

        private async Task SendAsync(int id, string method, JObject? parameters, CancellationToken ct)
        {
            string json = new JObject { ["id"] = id, ["method"] = method, ["params"] = parameters ?? new JObject() }.ToString(Formatting.None);
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            await _sendLock.WaitAsync(ct);
            try
            {
                await _ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct);
            }
            finally
            {
                _sendLock.Release();
            }
        }

        private async Task PumpAsync()
        {
            var buffer = new byte[64 * 1024];
            using var message = new MemoryStream();
            try
            {
                while (_ws.State == WebSocketState.Open && !_stop.IsCancellationRequested)
                {
                    message.SetLength(0);
                    WebSocketReceiveResult received;
                    do
                    {
                        received = await _ws.ReceiveAsync(new ArraySegment<byte>(buffer), _stop.Token);
                        if (received.MessageType == WebSocketMessageType.Close)
                            return;
                        message.Write(buffer, 0, received.Count);
                    }
                    while (!received.EndOfMessage);

                    JObject msg = JObject.Parse(Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length));
                    if (msg["method"] is { } m)
                    {
                        HandleEvent((string)m!, msg["params"] as JObject);
                    }
                    else if (msg["id"] is { } idToken && _pending.TryGetValue((int)idToken, out TaskCompletionSource<JObject>? tcs))
                    {
                        tcs.TrySetResult(msg);
                    }
                }
            }
            catch (Exception)
            {
                // closed or cancelled: the waiting calls are failed below
            }
            finally
            {
                foreach (TaskCompletionSource<JObject> tcs in _pending.Values)
                    tcs.TrySetException(new HtmlRenderException("The browser closed the connection."));
            }
        }

        private void HandleEvent(string method, JObject? p)
        {
            if (p == null)
                return;
            switch (method)
            {
                case "Fetch.requestPaused":
                {
                    string requestId = (string?)p["requestId"] ?? string.Empty;
                    string url = (string?)p["request"]?["url"] ?? string.Empty;
                    bool allowed = url.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || url.StartsWith("about:", StringComparison.OrdinalIgnoreCase);
                    if (!allowed)
                    {
                        lock (Blocked)
                        {
                            string shown = url.Length > 80 ? url[..80] + "..." : url;
                            if (Blocked.Count < 20 && !Blocked.Contains(shown))
                                Blocked.Add(shown);
                        }
                    }
                    _ = FireAsync(allowed ? "Fetch.continueRequest" : "Fetch.failRequest", allowed
                        ? new JObject { ["requestId"] = requestId }
                        : new JObject { ["requestId"] = requestId, ["errorReason"] = "BlockedByClient" });
                    break;
                }
                case "Log.entryAdded":
                {
                    string level = (string?)p["entry"]?["level"] ?? string.Empty;
                    string text = (string?)p["entry"]?["text"] ?? string.Empty;
                    if ((level is "error" or "warning") && text.Length > 0 && !text.Contains("ERR_BLOCKED_BY_CLIENT", StringComparison.Ordinal))
                    {
                        lock (Messages)
                        {
                            if (Messages.Count < 12 && !Messages.Contains(text))
                                Messages.Add(text.Length > 200 ? text[..200] + "..." : text);
                        }
                    }
                    break;
                }
            }
        }

        private async Task FireAsync(string method, JObject parameters)
        {
            try
            {
                await SendAsync(Interlocked.Increment(ref _id), method, parameters, _stop.Token);
            }
            catch (Exception)
            {
            }
        }

        public void Dispose()
        {
            try
            {
                _stop.Cancel();
            }
            catch (Exception)
            {
            }
            _ws.Dispose();
            _sendLock.Dispose();
            _stop.Dispose();
        }
    }
}
