namespace SparkyEdit.Mcp;

using Newtonsoft.Json.Linq;
using SkiaSharp;
using SparkyEdit.AssetPanel;
using SparkyEdit.Features;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.TimelinePanel.Features;
using SparkyEdit.WebImagesPanel;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetCore = global::SparkyEdit.AssetPanel.Core;
using AssetPlacement = global::SparkyEdit.TimelinePanel.Features.AssetPlacement;
using TlTimeline = global::SparkyEdit.TimelinePanel.Core.Timeline;

/// <summary>
/// Exposes SparkyEdit's Web Images panel (Bing, DuckDuckGo, and GIPHY GIFs) to MCP:
/// <list type="bullet">
/// <item><c>web_image_search</c>: searches Bing / DuckDuckGo / GIFs and returns numbered 4×4 contact sheets (16 images per sheet) so the AI can visually pick the right one.</item>
/// <item><c>web_image_add</c>: downloads a chosen result (by 1-based index, id, or direct URL), imports it into Assets (PNG/JPG/WEBP image or looping .gif video), and optionally places it on the timeline.</item>
/// </list>
/// </summary>
internal static class McpWebImages
{
    private const int SheetCols = 4;
    private const int SheetRows = 4;
    private const int SheetCapacity = SheetCols * SheetRows; // 16 images per 4x4 sheet
    private const int CellSize = 220;
    private const int Gutter = 6;

    private static readonly object StateLock = new();
    private static readonly List<WebImageResult> LastResults = new();
    private static readonly Dictionary<string, WebImageResult> ById = new(StringComparer.OrdinalIgnoreCase);
    private static WebImageProvider _lastProvider = WebImageProvider.Bing;
    private static string _lastQuery = string.Empty;
    private static WebImageFilter _lastFilter = WebImageFilter.All;
    private static string? _lastNextToken;

    public static void Register(McpTools tools)
    {
        tools.AddExternal(
            "web_image_search",
            "Searches Bing Images, DuckDuckGo Images, or GIFs (GIPHY) and returns numbered 4×4 contact sheets (16 images per sheet) so you can SEE the candidates and pick the exact right one. " +
            "Then call web_image_add with the chosen #index (or id) and optional place settings to download, import into Assets, and place on the timeline. " +
            "Use filter: \"transparent\" for PNG cutouts or transparent sticker GIFs. Pass more: true for the next page.",
            """
            {
              "type": "object",
              "properties": {
                "query": { "type": "string", "description": "What to search for, e.g. \"spongebob\". Not needed when more: true." },
                "provider": { "type": "string", "enum": ["bing", "duckduckgo", "gifs"], "description": "Search source: bing (default), duckduckgo, or gifs (animated GIPHY GIFs)." },
                "filter": { "type": "string", "enum": ["all", "transparent", "photo", "clipart"], "description": "Default all. Use transparent for PNG cutouts or sticker GIFs." },
                "limit": { "type": "integer", "description": "How many results to return (1-32, default 16 = one 4×4 contact sheet)." },
                "more": { "type": "boolean", "description": "Fetch the next page of the previous search." }
              }
            }
            """,
            SearchAsync,
            readOnly: true);

        tools.AddExternal(
            "web_image_add",
            "Downloads an image or animated GIF (by #index or id from the last web_image_search contact sheet, or by direct url), imports it into the project's Assets panel " +
            "(static images as ImageAsset; animated .gif files as looping VideoAsset), optionally places it on the timeline in one undo step, and returns asset metadata + a preview image.",
            """
            {
              "type": "object",
              "properties": {
                "index": { "type": "integer", "description": "1-based number (#1..#N) from the last web_image_search contact sheet." },
                "id": { "type": "string", "description": "Item id from web_image_search." },
                "url": { "type": "string", "description": "Direct image or GIF URL (optional alternative to index/id)." },
                "title": { "type": "string", "description": "Optional asset name override." },
                "place": {
                  "description": "Optional: pass true (or {}) to place at playhead, or { \"track\": 1, \"start\": 0, \"duration\": 5, \"x\": 50, \"y\": 50, \"scale\": 100, \"width\": 50, \"height\": 50, \"rotation\": 0, \"opacity\": 100, \"blend_mode\": \"Normal\" }."
                }
              }
            }
            """,
            (a, ct) => AddAsync(tools, a, ct));
    }

    // ------------------------------------------------------------------ search

    private static async Task<McpResult> SearchAsync(JObject a, CancellationToken ct)
    {
        bool more = Args.Bool(a, "more") ?? false;
        int limit = Math.Clamp(Args.Int(a, "limit") ?? SheetCapacity, 1, SheetCapacity * 2);

        WebImageProvider provider;
        WebImageFilter filter;
        string query;
        string? nextToken;

        lock (StateLock)
        {
            if (more)
            {
                if (string.IsNullOrWhiteSpace(_lastQuery) || string.IsNullOrWhiteSpace(_lastNextToken))
                    return McpResult.Error("No next page available. Call web_image_search with a query first.");
                provider = _lastProvider;
                filter = _lastFilter;
                query = _lastQuery;
                nextToken = _lastNextToken;
            }
            else
            {
                query = (Args.Str(a, "query") ?? string.Empty).Trim();
                if (query.Length == 0)
                    return McpResult.Error("query is required (or pass more: true to load the next page).");

                provider = ParseProvider(Args.Str(a, "provider"));
                filter = ParseFilter(Args.Str(a, "filter"));
                nextToken = null;
            }
        }

        WebImagePage page;
        try
        {
            page = await WebImagesClient.SearchAsync(provider, query, filter, nextToken, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return McpResult.Error($"Web image search failed ({provider}): {ex.Message}");
        }

        var chosen = page.Items.Take(limit).ToList();
        lock (StateLock)
        {
            LastResults.Clear();
            LastResults.AddRange(chosen);
            foreach (WebImageResult item in chosen)
                ById[item.Id] = item;
            _lastProvider = provider;
            _lastQuery = query;
            _lastFilter = filter;
            _lastNextToken = page.HasMore ? page.NextToken : null;
        }

        if (chosen.Count == 0)
            return McpResult.Text($"No results found on {ProviderLabel(provider)} for \"{query}\" (filter: {FilterLabel(filter)}).");

        // Download thumbnails concurrently (WebImagesClient.ThumbSlots caps concurrency).
        Task<byte[]?[]> thumbTasks = Task.WhenAll(chosen.Select(i => WebImagesClient.DownloadThumbnailBytesAsync(i.ThumbnailUrl, ct)));
        byte[]?[] thumbBytes = await thumbTasks.ConfigureAwait(false);

        int sheetCount = (chosen.Count + SheetCapacity - 1) / SheetCapacity;
        var text = new StringBuilder();
        text.AppendLine($"Web image search: {ProviderLabel(provider)} | query=\"{query}\" | filter={FilterLabel(filter)} | showing {chosen.Count} result(s) across {sheetCount} sheet(s) (4×4 grid).");
        for (int i = 0; i < chosen.Count; i++)
        {
            WebImageResult it = chosen[i];
            string dims = it.Width > 0 && it.Height > 0 ? $" ({it.Width}×{it.Height})" : string.Empty;
            string gif = it.IsAnimated ? " [GIF]" : string.Empty;
            string shortTitle = it.Title.Length > 70 ? it.Title[..67] + "..." : it.Title;
            text.AppendLine($"#{i + 1} [{it.Id}] {shortTitle}{dims}{gif}");
        }
        text.AppendLine();
        text.AppendLine("Pick an item and call web_image_add with { \"index\": <number>, \"place\": { \"track\": 1, \"start\": 0, \"duration\": 5 } } (or use \"id\").");
        if (page.HasMore && !string.IsNullOrWhiteSpace(page.NextToken))
            text.AppendLine("More results available: call web_image_search with { \"more\": true }.");

        McpResult result = McpResult.Text(text.ToString().TrimEnd());

        for (int s = 0; s < sheetCount; s++)
        {
            int start = s * SheetCapacity;
            int count = Math.Min(SheetCapacity, chosen.Count - start);
            byte[] sheetJpeg = RenderContactSheet(chosen, thumbBytes, start, count);
            result.AddImage(sheetJpeg, "image/jpeg");
        }

        return result;
    }

    // ------------------------------------------------------------------ add

    private static async Task<McpResult> AddAsync(McpTools tools, JObject a, CancellationToken ct)
    {
        WebImageResult? item = ResolveItem(a, out string? resolveError);
        if (item == null)
            return McpResult.Error(resolveError!);

        bool hasProject = await McpCreate.OnUiAsync(() => Task.FromResult(TimelineContext.Instance.ActiveTimeline != null)).ConfigureAwait(false);
        if (!hasProject)
            return McpResult.Error("No project is open in SparkyEdit.");

        string localPath;
        try
        {
            localPath = await WebImagesClient.DownloadToProjectAsync(item, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return McpResult.Error($"Could not download \"{item.Title}\": {ex.Message}");
        }

        string fullPath = Path.GetFullPath(localPath);
        (Asset? asset, int pixelsW, int pixelsH, string? importErr) = await McpCreate.OnUiAsync(async () =>
        {
            if (TimelineContext.Instance.ActiveTimeline == null)
                return ((Asset?)null, 0, 0, "Project was closed before the media could be imported.");

            Asset? FindExisting()
            {
                AssetsResult items = AssetCore.Instance.GetProjectItems();
                return (Asset?)items.Videos.FirstOrDefault(v => string.Equals(v.SourcePath, fullPath, StringComparison.OrdinalIgnoreCase))
                    ?? items.Images.FirstOrDefault(im => string.Equals(im.SourcePath, fullPath, StringComparison.OrdinalIgnoreCase));
            }

            Asset? made = FindExisting();
            if (made == null)
            {
                AssetsResult loaded = await AssetCore.Instance.LoadMediaAsync([fullPath]);
                made = (Asset?)loaded.Videos.FirstOrDefault()
                    ?? loaded.Images.FirstOrDefault()
                    ?? FindExisting();
            }

            if (made == null)
                return ((Asset?)null, 0, 0, "File downloaded, but AssetCore could not import it.");

            int w = 1920;
            int h = 1080;
            if (made is ImageAsset img && img.Metadata != null && img.Metadata.Width > 0 && img.Metadata.Height > 0)
            {
                w = img.Metadata.Width;
                h = img.Metadata.Height;
            }
            else if (made is VideoAsset vid && vid.Metadata != null && vid.Metadata.Width > 0 && vid.Metadata.Height > 0)
            {
                w = vid.Metadata.Width;
                h = vid.Metadata.Height;
            }
            else if (item.Width > 0 && item.Height > 0)
            {
                w = item.Width;
                h = item.Height;
            }

            return (made, w, h, (string?)null);
        }).ConfigureAwait(false);

        if (asset == null)
            return McpResult.Error(importErr!);

        JToken? placeToken = a["place"];
        bool wantsPlace = placeToken != null && placeToken.Type != JTokenType.Null &&
                          !(placeToken.Type == JTokenType.Boolean && !(bool)placeToken);

        var json = new JObject
        {
            ["assetId"] = asset.Id,
            ["assetName"] = asset.Name,
            ["assetType"] = asset.Type.ToString(),
            ["isAnimated"] = string.Equals(Path.GetExtension(fullPath), ".gif", StringComparison.OrdinalIgnoreCase),
            ["path"] = fullPath,
            ["width"] = pixelsW,
            ["height"] = pixelsH,
            ["sourceUrl"] = item.ImageUrl,
        };

        if (wantsPlace)
        {
            try
            {
                string note = await PlaceAssetAsync(tools, asset, pixelsW, pixelsH, placeToken!, ct).ConfigureAwait(false);
                json["placed"] = true;
                json["placementNote"] = note;
            }
            catch (Exception ex)
            {
                json["placed"] = false;
                json["placementError"] = ex.Message;
            }
        }
        else
        {
            json["placed"] = false;
        }

        McpResult result = McpResult.Text(json.ToString(Newtonsoft.Json.Formatting.Indented));
        byte[]? preview = BuildPreviewJpeg(fullPath, maxDim: 512);
        if (preview != null)
            result.AddImage(preview, "image/jpeg");
        return result;
    }

    private static WebImageResult? ResolveItem(JObject a, out string? error)
    {
        error = null;
        string? titleOverride = Args.Str(a, "title")?.Trim();

        if (Args.Int(a, "index") is { } idx)
        {
            lock (StateLock)
            {
                if (idx < 1 || idx > LastResults.Count)
                {
                    error = $"index {idx} is out of range (last search returned {LastResults.Count} item(s)). Call web_image_search first.";
                    return null;
                }
                WebImageResult found = LastResults[idx - 1];
                return string.IsNullOrEmpty(titleOverride) ? found : found with { Title = titleOverride };
            }
        }

        string? id = Args.Str(a, "id")?.Trim();
        if (!string.IsNullOrEmpty(id))
        {
            lock (StateLock)
            {
                if (!ById.TryGetValue(id, out WebImageResult? found))
                {
                    error = $"Unknown image id \"{id}\". Call web_image_search first or pass a direct url.";
                    return null;
                }
                return string.IsNullOrEmpty(titleOverride) ? found : found with { Title = titleOverride };
            }
        }

        string? url = Args.Str(a, "url")?.Trim();
        if (!string.IsNullOrEmpty(url))
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
            {
                error = "url must be an absolute http:// or https:// URL.";
                return null;
            }
            bool isGif = uri.AbsolutePath.EndsWith(".gif", StringComparison.OrdinalIgnoreCase);
            string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url)).AsSpan(0, 4)).ToLowerInvariant();
            string name = !string.IsNullOrEmpty(titleOverride)
                ? titleOverride
                : Path.GetFileNameWithoutExtension(uri.AbsolutePath);
            if (string.IsNullOrWhiteSpace(name))
                name = "web_image";
            return new WebImageResult(hash, isGif ? WebImageProvider.Gifs : WebImageProvider.Bing, name, url, url, null, 0, 0, isGif);
        }

        error = "Provide index (1-based from web_image_search), id, or url.";
        return null;
    }

    private static async Task<string> PlaceAssetAsync(
        McpTools tools,
        Asset asset,
        int pixelsW,
        int pixelsH,
        JToken placeToken,
        CancellationToken ct)
    {
        if (placeToken is JObject place && place.HasValues)
        {
            (bool ok, string? problem, double cw, double ch, double playheadSec) = await McpCreate.OnUiAsync(() =>
            {
                TlTimeline? timeline = TimelineContext.Instance.ActiveTimeline;
                if (timeline == null)
                    return Task.FromResult<(bool, string?, double, double, double)>((false, "No project is open in the editor.", 0, 0, 0));
                if (ExportJob.IsRunning)
                    return Task.FromResult<(bool, string?, double, double, double)>((false, "An export is running.", 0, 0, 0));
                (int w, int h) = ExportJob.CanvasSize(timeline.Width, timeline.Height);
                double fps = timeline.FrameRate.ToFps();
                if (fps <= 0)
                    fps = 30.0;
                return Task.FromResult<(bool, string?, double, double, double)>((true, null, w, h, timeline.PlayheadPosition / fps));
            }).ConfigureAwait(false);
            if (!ok)
                throw new InvalidOperationException(problem!);

            double fit = ScenePolicy.ScaleHundredIsFitToCanvas ? Math.Min(cw / Math.Max(1, pixelsW), ch / Math.Max(1, pixelsH)) : 1.0;
            double scalePercent = 100.0;
            if (Args.Num(place, "width") is { } widthPct && widthPct > 0)
                scalePercent = widthPct / 100.0 * cw / (Math.Max(1, pixelsW) * fit) * 100.0;
            else if (Args.Num(place, "height") is { } heightPct && heightPct > 0)
                scalePercent = heightPct / 100.0 * ch / (Math.Max(1, pixelsH) * fit) * 100.0;
            else if (Args.Num(place, "scale") is { } raw && raw > 0)
                scalePercent = raw;

            double x = Args.Num(place, "x") ?? 50;
            double y = Args.Num(place, "y") ?? 50;
            double posX = (x - 50.0) / ScenePolicy.PositionPercentOfCanvas;
            double posY = (y - 50.0) / ScenePolicy.PositionPercentOfCanvas * (ScenePolicy.PositionYPointsDown ? 1.0 : -1.0);
            int track = Math.Max(0, Args.Int(place, "track") ?? 1);
            double start = Math.Max(0, Args.Num(place, "start") ?? playheadSec);
            double duration = Args.Num(place, "duration") is { } d && d > 0 ? d : 5.0;
            double rotation = Args.Num(place, "rotation") ?? 0.0;
            double opacity = Args.Num(place, "opacity") ?? 100.0;

            var script = new StringBuilder();
            script.AppendLine($"var c = Sparky.Timeline.AddClip(Sparky.Assets.Get({asset.Id})!, track: {track}, start: {N(start)}, duration: {N(duration)});");
            script.AppendLine($"c.SetPosition({N(posX)}, {N(posY)});");
            script.AppendLine($"c.SetScale({N(scalePercent)});");
            if (Math.Abs(rotation) > 1e-6)
                script.AppendLine($"c.SetRotation({N(rotation)});");
            if (opacity < 99.999)
                script.AppendLine($"c.SetOpacity({N(Math.Clamp(opacity, 0, 100))});");
            if (Args.Str(place, "blend_mode")?.Replace("\\", string.Empty).Replace("\"", string.Empty) is { Length: > 0 } blend)
                script.AppendLine($"c.SetBlendMode(\"{blend}\");");
            script.AppendLine($"Log($\"Placed clip #{{c.Id}} on track {{c.Track}} at {{c.Start:0.###}}s\");");

            McpResult res = await tools.RunScriptCodeAsync(script.ToString(), null, ct).ConfigureAwait(false);
            string text = string.Join("\n", res.ToJson()["content"]?.OfType<JObject>().Select(c => (string?)c["text"]).Where(t => t != null) ?? []);
            if (res.IsError)
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(text) ? "Could not place image on timeline." : text);
            return text;
        }

        await McpCreate.OnUiAsync(() =>
        {
            using var _ = ChangeTracker.Track(label: "MCP Place Web Image");
            AssetPlacement.PlaceAtPlayhead([asset]);
            return Task.FromResult(true);
        }).ConfigureAwait(false);
        return $"Placed \"{asset.Name}\" at playhead (one undo step).";
    }

    // ------------------------------------------------------------------ 4×4 contact sheet rendering

    private static byte[] RenderContactSheet(
        IReadOnlyList<WebImageResult> items,
        IReadOnlyList<byte[]?> thumbBytes,
        int startIndex,
        int count)
    {
        int rows = (count + SheetCols - 1) / SheetCols;
        int cols = Math.Min(SheetCols, count);
        int width = cols * CellSize + (cols + 1) * Gutter;
        int height = rows * CellSize + (rows + 1) * Gutter;

        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        SKCanvas canvas = surface.Canvas;
        canvas.Clear(new SKColor(18, 20, 24));

        using var checkerLight = new SKPaint { Color = new SKColor(44, 48, 55), IsAntialias = false };
        using var checkerDark = new SKPaint { Color = new SKColor(30, 33, 38), IsAntialias = false };
        using var borderPaint = new SKPaint { Color = new SKColor(72, 78, 88), Style = SKPaintStyle.Stroke, StrokeWidth = 1f, IsAntialias = false };
        using var badgeBg = new SKPaint { Color = new SKColor(0, 0, 0, 210), IsAntialias = true };
        using var gifBg = new SKPaint { Color = new SKColor(34, 118, 220, 230), IsAntialias = true };
        using var whiteText = new SKPaint { Color = SKColors.White, IsAntialias = true };
        using var mutedText = new SKPaint { Color = new SKColor(180, 186, 196), IsAntialias = true };
        using var indexFont = new SKFont(SKTypeface.Default, 18f);
        using var tagFont = new SKFont(SKTypeface.Default, 12f);
        using var imgPaint = new SKPaint { IsAntialias = true };

        for (int i = 0; i < count; i++)
        {
            int idx = startIndex + i;
            int col = i % SheetCols;
            int row = i / SheetCols;
            int x = Gutter + col * (CellSize + Gutter);
            int y = Gutter + row * (CellSize + Gutter);
            var cellRect = new SKRect(x, y, x + CellSize, y + CellSize);

            // Checkerboard background so transparent PNGs/stickers stand out clearly.
            canvas.Save();
            canvas.ClipRect(cellRect);
            canvas.DrawRect(cellRect, checkerDark);
            const int tile = 16;
            for (int ty = 0; ty < CellSize; ty += tile)
            {
                for (int tx = 0; tx < CellSize; tx += tile)
                {
                    if (((tx / tile) + (ty / tile)) % 2 == 0)
                        canvas.DrawRect(new SKRect(x + tx, y + ty, x + tx + tile, y + ty + tile), checkerLight);
                }
            }

            byte[]? raw = idx < thumbBytes.Count ? thumbBytes[idx] : null;
            bool drew = false;
            if (raw != null && raw.Length > 0)
            {
                try
                {
                    using SKBitmap? bmp = SKBitmap.Decode(raw);
                    if (bmp != null && bmp.Width > 0 && bmp.Height > 0)
                    {
                        float scale = Math.Min((float)CellSize / bmp.Width, (float)CellSize / bmp.Height);
                        float drawW = bmp.Width * scale;
                        float drawH = bmp.Height * scale;
                        float dx = x + (CellSize - drawW) * 0.5f;
                        float dy = y + (CellSize - drawH) * 0.5f;
                        canvas.DrawBitmap(bmp, new SKRect(dx, dy, dx + drawW, dy + drawH), imgPaint);
                        drew = true;
                    }
                }
                catch
                {
                    drew = false;
                }
            }

            if (!drew)
            {
                const string missing = "no preview";
                float mw = tagFont.MeasureText(missing);
                canvas.DrawText(missing, x + (CellSize - mw) * 0.5f, y + CellSize * 0.5f, tagFont, mutedText);
            }

            // #index badge in top-left corner.
            string label = $"#{idx + 1}";
            float lw = indexFont.MeasureText(label);
            var badgeRect = new SKRect(x + 6, y + 6, x + 6 + lw + 12, y + 32);
            canvas.DrawRoundRect(badgeRect, 5, 5, badgeBg);
            canvas.DrawText(label, badgeRect.Left + 6, badgeRect.Top + 20, indexFont, whiteText);

            // GIF tag in top-right if animated.
            if (items[idx].IsAnimated)
            {
                const string gifLabel = "GIF";
                float gw = tagFont.MeasureText(gifLabel);
                var gifRect = new SKRect(x + CellSize - gw - 16, y + 6, x + CellSize - 6, y + 26);
                canvas.DrawRoundRect(gifRect, 4, 4, gifBg);
                canvas.DrawText(gifLabel, gifRect.Left + 5, gifRect.Top + 14.5f, tagFont, whiteText);
            }

            canvas.Restore();
            canvas.DrawRect(cellRect, borderPaint);
        }

        using SKImage image = surface.Snapshot();
        using SKData data = image.Encode(SKEncodedImageFormat.Jpeg, 85);
        return data.ToArray();
    }

    private static byte[]? BuildPreviewJpeg(string path, int maxDim)
    {
        try
        {
            using SKBitmap? bmp = SKBitmap.Decode(path);
            if (bmp == null || bmp.Width <= 0 || bmp.Height <= 0)
                return null;

            float scale = Math.Min(1f, (float)maxDim / Math.Max(bmp.Width, bmp.Height));
            int w = Math.Max(1, (int)Math.Round(bmp.Width * scale));
            int h = Math.Max(1, (int)Math.Round(bmp.Height * scale));
            using var surface = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul));
            SKCanvas canvas = surface.Canvas;
            canvas.Clear(new SKColor(28, 30, 34));
            using var paint = new SKPaint { IsAntialias = true };
            canvas.DrawBitmap(bmp, new SKRect(0, 0, w, h), paint);
            using SKImage img = surface.Snapshot();
            using SKData data = img.Encode(SKEncodedImageFormat.Jpeg, 85);
            return data.ToArray();
        }
        catch
        {
            return null;
        }
    }

    private static WebImageProvider ParseProvider(string? raw) => (raw ?? "bing").Trim().ToLowerInvariant() switch
    {
        "duckduckgo" or "ddg" => WebImageProvider.DuckDuckGo,
        "gifs" or "gif" or "giphy" => WebImageProvider.Gifs,
        _ => WebImageProvider.Bing,
    };

    private static WebImageFilter ParseFilter(string? raw) => (raw ?? "all").Trim().ToLowerInvariant() switch
    {
        "transparent" or "transparentpng" or "png" or "sticker" => WebImageFilter.TransparentPng,
        "photo" or "photos" => WebImageFilter.Photo,
        "clipart" => WebImageFilter.Clipart,
        _ => WebImageFilter.All,
    };

    private static string ProviderLabel(WebImageProvider p) => p switch
    {
        WebImageProvider.DuckDuckGo => "DuckDuckGo",
        WebImageProvider.Gifs => "GIFs (GIPHY)",
        _ => "Bing",
    };

    private static string FilterLabel(WebImageFilter f) => f switch
    {
        WebImageFilter.TransparentPng => "transparent",
        WebImageFilter.Photo => "photo",
        WebImageFilter.Clipart => "clipart",
        _ => "all",
    };

    private static string N(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);
}
