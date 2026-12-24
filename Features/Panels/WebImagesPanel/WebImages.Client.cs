namespace SparkyEdit.WebImagesPanel;

using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Newtonsoft.Json.Linq;
using SkiaSharp;
using SparkyEdit.TtsPanel;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Direct keyless image search client for Bing (<c>bing.com/images/async</c>) and DuckDuckGo (<c>duckduckgo.com/i.js</c>).
/// Requests go straight from the user's machine with no central API quota.
/// </summary>
internal static class WebImagesClient
{
    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private const int BingPageSize = 35;
    private const int MaxThumbnailCacheEntries = 300;
    private const int MaxAnimatedCacheEntries = 64;
    private const int MaxAnimatedPreviewDim = 180;
    private const int MaxAnimatedFrames = 60;

    private static readonly HttpClient GeneralHttp = CreateHttpClient(useCookies: false);
    private static readonly HttpClient DuckDuckGoHttp = CreateHttpClient(useCookies: true);

    private static readonly SemaphoreSlim ThumbSlots = new(6);
    private static readonly ConcurrentDictionary<string, Task<Bitmap?>> ThumbCache = new(StringComparer.Ordinal);
    private static readonly SemaphoreSlim AnimSlots = new(4);
    private static readonly ConcurrentDictionary<string, Task<AnimatedGifData?>> AnimCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, string> DdgVqdCache = new(StringComparer.OrdinalIgnoreCase);

    private static readonly Regex BingMetaRegex = new(@"m=""([^""]+)""", RegexOptions.Compiled);
    private static readonly Regex DdgVqdRegex = new(@"vqd=([\d-]+)|vqd=['""]([^'""]+)['""]", RegexOptions.Compiled);

    private static readonly string[] SupportedImageExtensions = [".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif"];

    private static HttpClient CreateHttpClient(bool useCookies)
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            UseCookies = useCookies,
            AllowAutoRedirect = true,
        };
        if (useCookies)
            handler.CookieContainer = new CookieContainer();

        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(15),
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Sec-Ch-Ua", "\"Google Chrome\";v=\"131\", \"Chromium\";v=\"131\", \"Not_A Brand\";v=\"24\"");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Sec-Ch-Ua-Mobile", "?0");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Sec-Ch-Ua-Platform", "\"Windows\"");
        return client;
    }

    public static Task<WebImagePage> SearchAsync(
        WebImageProvider provider,
        string query,
        WebImageFilter filter,
        string? nextToken,
        CancellationToken ct)
    {
        string trimmed = (query ?? string.Empty).Trim();
        if (trimmed.Length == 0)
            return Task.FromResult(new WebImagePage(Array.Empty<WebImageResult>(), null, false));

        return provider switch
        {
            WebImageProvider.Bing => SearchBingAsync(trimmed, filter, nextToken, ct),
            WebImageProvider.DuckDuckGo => SearchDuckDuckGoAsync(trimmed, filter, nextToken, ct),
            WebImageProvider.Gifs => SearchGiphyAsync(trimmed, filter, nextToken, ct),
            _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, null),
        };
    }

    private static async Task<WebImagePage> SearchBingAsync(
        string query,
        WebImageFilter filter,
        string? nextToken,
        CancellationToken ct)
    {
        int first = 1;
        if (!string.IsNullOrWhiteSpace(nextToken) && int.TryParse(nextToken, out int parsed) && parsed > 0)
            first = parsed;

        string url = $"https://www.bing.com/images/async?q={Uri.EscapeDataString(query)}&first={first}&count={BingPageSize}&mmasync=1";
        string? qft = filter switch
        {
            WebImageFilter.TransparentPng => "+filterui:photo-transparent",
            WebImageFilter.Photo => "+filterui:photo-photo",
            WebImageFilter.Clipart => "+filterui:photo-clipart",
            _ => null,
        };
        if (qft != null)
            url += "&qft=" + Uri.EscapeDataString(qft);

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("Referer", "https://www.bing.com/images");
        req.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");

        using HttpResponseMessage resp = await GeneralHttp.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        var items = new List<WebImageResult>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match match in BingMetaRegex.Matches(body))
        {
            string decoded = WebUtility.HtmlDecode(match.Groups[1].Value);
            JObject obj;
            try
            {
                obj = JObject.Parse(decoded);
            }
            catch
            {
                continue;
            }

            string? imageUrl = obj.Value<string>("murl");
            if (string.IsNullOrWhiteSpace(imageUrl) || !seen.Add(imageUrl))
                continue;

            string? thumbUrl = obj.Value<string>("turl");
            if (string.IsNullOrWhiteSpace(thumbUrl))
                thumbUrl = imageUrl;

            string title = obj.Value<string>("t")?.Trim() ?? string.Empty;
            if (title.Length == 0)
                title = obj.Value<string>("desc")?.Trim() ?? query;

            string id = obj.Value<string>("mid")
                ?? obj.Value<string>("md5")
                ?? ShortHash(imageUrl);

            items.Add(new WebImageResult(
                Id: id,
                Provider: WebImageProvider.Bing,
                Title: title,
                ImageUrl: imageUrl,
                ThumbnailUrl: thumbUrl,
                SourcePageUrl: obj.Value<string>("purl"),
                Width: 0,
                Height: 0));
        }

        string next = (first + BingPageSize).ToString();
        bool hasMore = items.Count >= 10;
        return new WebImagePage(items, hasMore ? next : null, hasMore);
    }

    private static async Task<WebImagePage> SearchDuckDuckGoAsync(
        string query,
        WebImageFilter filter,
        string? nextToken,
        CancellationToken ct)
    {
        string fParam = filter switch
        {
            WebImageFilter.TransparentPng => ",,,type:transparent,,",
            WebImageFilter.Photo => ",,,type:photo,,",
            WebImageFilter.Clipart => ",,,type:clipart,,",
            _ => ",,,,,",
        };

        string? vqd;
        if (nextToken == null || !DdgVqdCache.TryGetValue(query, out vqd))
        {
            vqd = await FetchDuckDuckGoVqdAsync(query, ct).ConfigureAwait(false);
            DdgVqdCache[query] = vqd;
        }

        string json = string.Empty;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            string url;
            if (string.IsNullOrWhiteSpace(nextToken))
            {
                url = $"https://duckduckgo.com/i.js?l=us-en&o=json&q={Uri.EscapeDataString(query)}&vqd={Uri.EscapeDataString(vqd)}&f={fParam}&p=1";
            }
            else
            {
                string rel = nextToken.TrimStart('/');
                url = "https://duckduckgo.com/" + rel;
                if (!rel.Contains("vqd=", StringComparison.OrdinalIgnoreCase))
                    url += (rel.Contains('?') ? "&" : "?") + "vqd=" + Uri.EscapeDataString(vqd);
            }

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("Referer", "https://duckduckgo.com/");
            req.Headers.TryAddWithoutValidation("Accept", "application/json, text/javascript, */*; q=0.01");
            req.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
            req.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "empty");
            req.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "cors");
            req.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-origin");

            using HttpResponseMessage resp = await DuckDuckGoHttp.SendAsync(req, ct).ConfigureAwait(false);
            if (attempt == 0 && (resp.StatusCode == HttpStatusCode.Forbidden || resp.StatusCode == HttpStatusCode.TooManyRequests))
            {
                DdgVqdCache.TryRemove(query, out _);
                await Task.Delay(350, ct).ConfigureAwait(false);
                vqd = await FetchDuckDuckGoVqdAsync(query, ct).ConfigureAwait(false);
                DdgVqdCache[query] = vqd;
                continue;
            }

            resp.EnsureSuccessStatusCode();
            json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            break;
        }

        JObject root = JObject.Parse(json);
        var items = new List<WebImageResult>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (root["results"] is JArray results)
        {
            foreach (JToken token in results)
            {
                if (token is not JObject obj)
                    continue;

                string? imageUrl = obj.Value<string>("image");
                if (string.IsNullOrWhiteSpace(imageUrl) || !seen.Add(imageUrl))
                    continue;

                string? thumbUrl = obj.Value<string>("thumbnail");
                if (string.IsNullOrWhiteSpace(thumbUrl))
                    thumbUrl = imageUrl;

                string title = obj.Value<string>("title")?.Trim() ?? string.Empty;
                if (title.Length == 0)
                    title = query;

                int width = obj.Value<int?>("width") ?? 0;
                int height = obj.Value<int?>("height") ?? 0;

                items.Add(new WebImageResult(
                    Id: ShortHash(imageUrl),
                    Provider: WebImageProvider.DuckDuckGo,
                    Title: title,
                    ImageUrl: imageUrl,
                    ThumbnailUrl: thumbUrl,
                    SourcePageUrl: obj.Value<string>("url"),
                    Width: width,
                    Height: height));
            }
        }

        string? next = root.Value<string>("next");
        bool hasMore = !string.IsNullOrWhiteSpace(next) && items.Count > 0;
        return new WebImagePage(items, hasMore ? next : null, hasMore);
    }

    private static async Task<WebImagePage> SearchGiphyAsync(
        string query,
        WebImageFilter filter,
        string? nextToken,
        CancellationToken ct)
    {
        const int limit = 30;
        int offset = 0;
        if (!string.IsNullOrWhiteSpace(nextToken) && int.TryParse(nextToken, out int parsed) && parsed >= 0)
            offset = parsed;

        string effectiveQuery = filter == WebImageFilter.TransparentPng ? query + " sticker" : query;
        string url = $"https://giphy.com/api/v1/proxy-gif/search/?q={Uri.EscapeDataString(effectiveQuery)}&limit={limit}&offset={offset}";

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("Accept", "application/json");
        req.Headers.TryAddWithoutValidation("Referer", "https://giphy.com/");

        using HttpResponseMessage resp = await GeneralHttp.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        JObject root = JObject.Parse(json);
        var items = new List<WebImageResult>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (root["data"] is JArray data)
        {
            foreach (JToken token in data)
            {
                if (token is not JObject obj)
                    continue;

                JObject? images = obj["images"] as JObject;
                string? imageUrl = images?["original"]?.Value<string>("url")
                    ?? images?["downsized"]?.Value<string>("url")
                    ?? images?["fixed_width"]?.Value<string>("url");
                if (string.IsNullOrWhiteSpace(imageUrl) || !seen.Add(imageUrl))
                    continue;

                string? thumbUrl = images?["fixed_width_still"]?.Value<string>("url")
                    ?? images?["downsized_still"]?.Value<string>("url")
                    ?? images?["preview_gif"]?.Value<string>("url")
                    ?? imageUrl;

                string? animatedPreviewUrl = images?["fixed_width_small"]?.Value<string>("url")
                    ?? images?["preview_gif"]?.Value<string>("url")
                    ?? images?["fixed_width"]?.Value<string>("url")
                    ?? imageUrl;

                string title = obj.Value<string>("title")?.Trim() ?? string.Empty;
                if (title.Length == 0)
                    title = query;

                int width = int.TryParse(images?["original"]?.Value<string>("width"), out int w) ? w : 0;
                int height = int.TryParse(images?["original"]?.Value<string>("height"), out int h) ? h : 0;
                string id = obj.Value<string>("id") ?? ShortHash(imageUrl);

                items.Add(new WebImageResult(
                    Id: id,
                    Provider: WebImageProvider.Gifs,
                    Title: title,
                    ImageUrl: imageUrl,
                    ThumbnailUrl: thumbUrl,
                    SourcePageUrl: obj.Value<string>("url"),
                    Width: width,
                    Height: height,
                    IsAnimated: true,
                    AnimatedPreviewUrl: animatedPreviewUrl));
            }
        }

        JObject? pagination = root["pagination"] as JObject;
        int count = pagination?.Value<int?>("count") ?? items.Count;
        int curOffset = pagination?.Value<int?>("offset") ?? offset;
        bool more = pagination?.Value<bool?>("more") ?? (items.Count >= limit);
        bool hasMore = more && items.Count > 0;
        string? next = hasMore ? (curOffset + count).ToString() : null;
        return new WebImagePage(items, next, hasMore);
    }

    private static async Task<string> FetchDuckDuckGoVqdAsync(string query, CancellationToken ct)
    {
        string url = $"https://duckduckgo.com/?q={Uri.EscapeDataString(query)}&iax=images&ia=images";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");

        using HttpResponseMessage resp = await DuckDuckGoHttp.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        Match match = DdgVqdRegex.Match(body);
        if (!match.Success)
            throw new InvalidOperationException("DuckDuckGo did not return a search token (it may be temporarily throttling requests).");

        string vqd = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
        if (string.IsNullOrWhiteSpace(vqd))
            throw new InvalidOperationException("DuckDuckGo returned an empty search token.");

        return vqd;
    }

    public static Task<Bitmap?> LoadThumbnailAsync(string url, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(url))
            return Task.FromResult<Bitmap?>(null);

        if (ThumbCache.TryGetValue(url, out Task<Bitmap?>? cached))
            return cached;

        if (ThumbCache.Count > MaxThumbnailCacheEntries)
            ThumbCache.Clear();

        Task<Bitmap?> task = FetchThumbnailAsync(url, ct);
        return ThumbCache.GetOrAdd(url, task);
    }

    public static Task<AnimatedGifData?> LoadAnimatedPreviewAsync(string url, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(url))
            return Task.FromResult<AnimatedGifData?>(null);

        if (AnimCache.TryGetValue(url, out Task<AnimatedGifData?>? cached))
            return cached;

        if (AnimCache.Count > MaxAnimatedCacheEntries)
            AnimCache.Clear();

        Task<AnimatedGifData?> task = FetchAnimatedPreviewAsync(url, ct);
        return AnimCache.GetOrAdd(url, task);
    }

    private static async Task<AnimatedGifData?> FetchAnimatedPreviewAsync(string url, CancellationToken ct)
    {
        await AnimSlots.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            using HttpResponseMessage resp = await GeneralHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return null;

            byte[] bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (bytes.Length == 0)
                return null;

            return DecodeAnimatedGif(bytes);
        }
        catch
        {
            return null;
        }
        finally
        {
            AnimSlots.Release();
        }
    }

    private static unsafe AnimatedGifData? DecodeAnimatedGif(byte[] bytes)
    {
        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            using SKCodec? codec = SKCodec.Create(ms);
            if (codec == null || codec.FrameCount <= 1)
                return null;

            int srcW = codec.Info.Width;
            int srcH = codec.Info.Height;
            if (srcW <= 0 || srcH <= 0)
                return null;

            int targetW = srcW;
            int targetH = srcH;
            int maxDim = Math.Max(srcW, srcH);
            if (maxDim > MaxAnimatedPreviewDim)
            {
                float scale = (float)MaxAnimatedPreviewDim / maxDim;
                targetW = Math.Max(1, (int)Math.Round(srcW * scale));
                targetH = Math.Max(1, (int)Math.Round(srcH * scale));
            }

            bool needsScale = targetW != srcW || targetH != srcH;
            SKCodecFrameInfo[] infos = codec.FrameInfo;
            int frameCount = Math.Min(codec.FrameCount, infos.Length);
            if (frameCount <= 1)
                return null;

            int step = frameCount > MaxAnimatedFrames
                ? (int)Math.Ceiling((double)frameCount / MaxAnimatedFrames)
                : 1;

            var decodeInfo = new SKImageInfo(srcW, srcH, SKColorType.Bgra8888, SKAlphaType.Premul);
            var targetInfo = new SKImageInfo(targetW, targetH, SKColorType.Bgra8888, SKAlphaType.Premul);

            using var canvasBmp = new SKBitmap(decodeInfo);
            using var scaledBmp = needsScale ? new SKBitmap(targetInfo) : null;
            using var scaledCanvas = scaledBmp != null ? new SKCanvas(scaledBmp) : null;
            SKBitmap? prevSnapshot = null;

            var frames = new List<Bitmap>();
            var delays = new List<int>();
            int pendingDelayMs = 0;

            try
            {
                for (int i = 0; i < frameCount; i++)
                {
                    SKCodecFrameInfo info = infos[i];
                    int rawDelay = info.Duration;
                    int delayMs = rawDelay < 20 ? 100 : rawDelay;

                    if (info.RequiredFrame == -1)
                        canvasBmp.Erase(SKColors.Transparent);

                    int priorFrame = info.RequiredFrame;
                    var opts = priorFrame >= 0
                        ? new SKCodecOptions(i, priorFrame)
                        : new SKCodecOptions(i);

                    SKCodecResult result = codec.GetPixels(decodeInfo, canvasBmp.GetPixels(), opts);
                    if (result != SKCodecResult.Success && result != SKCodecResult.IncompleteInput)
                        continue;

                    bool keepFrame = (i % step == 0) || i == frameCount - 1;
                    pendingDelayMs += delayMs;
                    if (keepFrame)
                    {
                        SKBitmap sourceBmp = canvasBmp;
                        if (scaledBmp != null && scaledCanvas != null)
                        {
                            scaledCanvas.Clear(SKColors.Transparent);
                            scaledCanvas.DrawBitmap(canvasBmp, new SKRect(0, 0, targetW, targetH), new SKPaint { IsAntialias = true, FilterQuality = SKFilterQuality.Medium });
                            sourceBmp = scaledBmp;
                        }

                        var wb = new WriteableBitmap(
                            new PixelSize(targetW, targetH),
                            new Vector(96, 96),
                            PixelFormats.Bgra8888,
                            AlphaFormat.Premul);

                        using (ILockedFramebuffer fb = wb.Lock())
                        {
                            int srcRowBytes = sourceBmp.RowBytes;
                            int dstRowBytes = fb.RowBytes;
                            int copyBytes = Math.Min(srcRowBytes, dstRowBytes);
                            byte* srcPtr = (byte*)sourceBmp.GetPixels();
                            byte* dstPtr = (byte*)fb.Address;
                            for (int y = 0; y < targetH; y++)
                                Buffer.MemoryCopy(srcPtr + y * srcRowBytes, dstPtr + y * dstRowBytes, dstRowBytes, copyBytes);
                        }

                        frames.Add(wb);
                        delays.Add(pendingDelayMs);
                        pendingDelayMs = 0;
                    }

                    // Apply frame disposal for subsequent delta frames.
                    if (i + 1 < frameCount)
                    {
                        SKCodecFrameInfo nextInfo = infos[i + 1];
                        if (nextInfo.RequiredFrame >= 0)
                        {
                            if (info.DisposalMethod == SKCodecAnimationDisposalMethod.RestoreBackgroundColor)
                            {
                                canvasBmp.Erase(SKColors.Transparent);
                            }
                            else if (info.DisposalMethod == SKCodecAnimationDisposalMethod.RestorePrevious && prevSnapshot != null)
                            {
                                Buffer.MemoryCopy(
                                    (void*)prevSnapshot.GetPixels(),
                                    (void*)canvasBmp.GetPixels(),
                                    canvasBmp.ByteCount,
                                    Math.Min(prevSnapshot.ByteCount, canvasBmp.ByteCount));
                            }
                            else if (info.DisposalMethod == SKCodecAnimationDisposalMethod.Keep)
                            {
                                prevSnapshot ??= new SKBitmap(decodeInfo);
                                Buffer.MemoryCopy(
                                    (void*)canvasBmp.GetPixels(),
                                    (void*)prevSnapshot.GetPixels(),
                                    prevSnapshot.ByteCount,
                                    Math.Min(canvasBmp.ByteCount, prevSnapshot.ByteCount));
                            }
                        }
                    }
                }
            }
            finally
            {
                prevSnapshot?.Dispose();
            }

            return frames.Count > 0 ? new AnimatedGifData(frames, delays) : null;
        }
        catch
        {
            return null;
        }
    }

    internal static async Task<byte[]?> DownloadThumbnailBytesAsync(string url, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;

        await ThumbSlots.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            using HttpResponseMessage resp = await GeneralHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return null;

            byte[] bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            return bytes.Length == 0 ? null : bytes;
        }
        catch
        {
            return null;
        }
        finally
        {
            ThumbSlots.Release();
        }
    }

    private static async Task<Bitmap?> FetchThumbnailAsync(string url, CancellationToken ct)
    {
        byte[]? bytes = await DownloadThumbnailBytesAsync(url, ct).ConfigureAwait(false);
        return bytes == null ? null : DecodeBitmap(bytes);
    }

    private static Bitmap? DecodeBitmap(byte[] bytes)
    {
        try
        {
            using var ms = new MemoryStream(bytes);
            return new Bitmap(ms);
        }
        catch
        {
            try
            {
                using SKBitmap? sk = SKBitmap.Decode(bytes);
                if (sk == null)
                    return null;
                using SKImage img = SKImage.FromBitmap(sk);
                using SKData? data = img.Encode(SKEncodedImageFormat.Png, 90);
                if (data == null)
                    return null;
                using var png = new MemoryStream(data.ToArray());
                return new Bitmap(png);
            }
            catch
            {
                return null;
            }
        }
    }

    /// <summary>
    /// Downloads the image into the project's <c>WebImages</c> subfolder (falling back to its thumbnail if the origin host blocks hotlinking).
    /// Returns an existing file immediately if the same URL was already downloaded.
    /// </summary>
    public static async Task<string> DownloadToProjectAsync(WebImageResult item, CancellationToken ct)
    {
        string folder = AiPanelUi.ProjectSubfolder("WebImages");
        Directory.CreateDirectory(folder);

        string safeTitle = SanitizeFileName(item.Title, 48);
        string baseName = $"{safeTitle}_{ShortHash(item.ImageUrl)}";

        foreach (string ext in SupportedImageExtensions)
        {
            string existing = Path.Combine(folder, baseName + ext);
            if (File.Exists(existing) && new FileInfo(existing).Length > 0)
                return existing;
        }

        byte[]? bytes = null;
        string? savedExt = null;

        (bytes, savedExt) = await TryDownloadImageAsync(item.ImageUrl, item.SourcePageUrl, ct).ConfigureAwait(false);

        if ((bytes == null || savedExt == null) &&
            !string.IsNullOrWhiteSpace(item.ThumbnailUrl) &&
            !string.Equals(item.ThumbnailUrl, item.ImageUrl, StringComparison.OrdinalIgnoreCase))
        {
            (bytes, savedExt) = await TryDownloadImageAsync(item.ThumbnailUrl, null, ct).ConfigureAwait(false);
        }

        if (bytes == null || savedExt == null)
            throw new InvalidOperationException("Could not download this image (origin blocked or unsupported format).");

        string finalPath = Path.Combine(folder, baseName + savedExt);
        string tempPath = finalPath + ".tmp";
        await File.WriteAllBytesAsync(tempPath, bytes, ct).ConfigureAwait(false);
        File.Move(tempPath, finalPath, overwrite: true);
        return finalPath;
    }

    private static async Task<(byte[]? Bytes, string? Extension)> TryDownloadImageAsync(
        string url,
        string? sourcePageUrl,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(url))
            return (null, null);

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            string? referer = !string.IsNullOrWhiteSpace(sourcePageUrl)
                ? sourcePageUrl
                : TryGetOrigin(url);
            if (!string.IsNullOrWhiteSpace(referer))
                req.Headers.TryAddWithoutValidation("Referer", referer);
            req.Headers.TryAddWithoutValidation("Accept", "image/avif,image/webp,image/apng,image/svg+xml,image/*,*/*;q=0.8");

            using HttpResponseMessage resp = await GeneralHttp.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (null, null);

            byte[] raw = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (raw.Length < 12)
                return (null, null);

            string? directExt = DetectSupportedExtension(raw);
            if (directExt != null)
                return (raw, directExt);

            // Re-encode other image formats (e.g. GIF, ICO) into PNG so AssetPanel accepts them and alpha is kept.
            using SKBitmap? sk = SKBitmap.Decode(raw);
            if (sk == null)
                return (null, null);
            using SKImage img = SKImage.FromBitmap(sk);
            using SKData? png = img.Encode(SKEncodedImageFormat.Png, 100);
            return png == null ? (null, null) : (png.ToArray(), ".png");
        }
        catch
        {
            return (null, null);
        }
    }

    private static string? DetectSupportedExtension(byte[] b)
    {
        if (b.Length >= 8 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47)
            return ".png";
        if (b.Length >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF)
            return ".jpg";
        if (b.Length >= 12 &&
            b[0] == (byte)'R' && b[1] == (byte)'I' && b[2] == (byte)'F' && b[3] == (byte)'F' &&
            b[8] == (byte)'W' && b[9] == (byte)'E' && b[10] == (byte)'B' && b[11] == (byte)'P')
            return ".webp";
        if (b.Length >= 6 && b[0] == (byte)'G' && b[1] == (byte)'I' && b[2] == (byte)'F' && b[3] == (byte)'8')
            return ".gif";
        if (b.Length >= 2 && b[0] == (byte)'B' && b[1] == (byte)'M')
            return ".bmp";
        return null;
    }

    private static string? TryGetOrigin(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) && (uri.Scheme == "http" || uri.Scheme == "https"))
            return $"{uri.Scheme}://{uri.Authority}/";
        return null;
    }

    private static string ShortHash(string value)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash.AsSpan(0, 4)).ToLowerInvariant();
    }

    private static string SanitizeFileName(string name, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "web_image";

        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(Math.Min(name.Length, maxLen));
        foreach (char c in name.Trim())
        {
            if (Array.IndexOf(invalid, c) >= 0 || c == ' ' || c == '\t' || c == '\r' || c == '\n')
            {
                if (sb.Length > 0 && sb[^1] != '_')
                    sb.Append('_');
            }
            else if (sb.Length < maxLen)
            {
                sb.Append(c);
            }

            if (sb.Length >= maxLen)
                break;
        }

        string cleaned = sb.ToString().Trim('_', '.');
        return cleaned.Length == 0 ? "web_image" : cleaned;
    }
}
