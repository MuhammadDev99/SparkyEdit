namespace SparkyEdit.Features;

using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// The part of the Sketchfab Data API v3 (https://docs.sketchfab.com/data-api/v3) the editor uses:
///   GET /v3/search?type=models        public, no token needed
///   GET /v3/models/{uid}              public, license and author
///   GET /v3/models/{uid}/download     needs the user's API token ("Authorization: Token ..."); answers with temporary file links
/// The links from the download endpoint point at a file host and are fetched WITHOUT the token (they are signed, and the token must not leave Sketchfab).
/// Every failure is a <see cref="SketchfabException"/> with a message fit for the user; cancellation is an <see cref="OperationCanceledException"/>.
/// </summary>
public sealed class SketchfabClient : ISingleton<SketchfabClient>
{
    public static SketchfabClient Instance { get; } = new();

    private const string ApiRoot = "https://api.sketchfab.com/v3";

    private readonly HttpClient _api = new() { Timeout = TimeSpan.FromSeconds(30) };
    private readonly HttpClient _files = new() { Timeout = Timeout.InfiniteTimeSpan }; // big files: the caller's token ends the transfer, not a clock

    private SketchfabClient()
    {
        _api.DefaultRequestHeaders.UserAgent.ParseAdd("SparkyEdit/1.0");
        _files.DefaultRequestHeaders.UserAgent.ParseAdd("SparkyEdit/1.0");
    }

    // =========================================================================
    // SEARCH
    // =========================================================================

    public Task<SketchfabPage> SearchAsync(SketchfabSearchOptions options, CancellationToken ct)
    {
        var url = new StringBuilder($"{ApiRoot}/search?type=models&count=24");

        if (!string.IsNullOrWhiteSpace(options.Query))
            url.Append("&q=").Append(Uri.EscapeDataString(options.Query.Trim()));
        if (options.DownloadableOnly)
            url.Append("&downloadable=true");

        switch (options.Sort)
        {
            case SketchfabSort.MostLiked: url.Append("&sort_by=-likeCount"); break;
            case SketchfabSort.MostViewed: url.Append("&sort_by=-viewCount"); break;
            case SketchfabSort.Newest: url.Append("&sort_by=-publishedAt"); break;
        }

        return GetPageAsync(url.ToString(), ct);
    }

    /// <summary>The next page, from <see cref="SketchfabPage.NextUrl"/>. Only Sketchfab's own API addresses are followed.</summary>
    public Task<SketchfabPage> NextPageAsync(string nextUrl, CancellationToken ct)
    {
        if (!nextUrl.StartsWith(ApiRoot + "/", StringComparison.OrdinalIgnoreCase))
            throw new SketchfabException("Sketchfab returned an unexpected address for the next page.");
        return GetPageAsync(nextUrl, ct);
    }

    private async Task<SketchfabPage> GetPageAsync(string url, CancellationToken ct)
    {
        JObject root = await GetJsonAsync(url, token: null, ct);

        var models = new List<SketchfabModel>();
        if (root["results"] is JArray results)
        {
            foreach (JToken item in results)
            {
                string uid = (string?)item["uid"] ?? string.Empty;
                if (uid.Length == 0)
                    continue;

                models.Add(new SketchfabModel
                {
                    Uid = uid,
                    Name = (string?)item["name"] ?? "Untitled",
                    Author = (string?)item["user"]?["displayName"] ?? (string?)item["user"]?["username"] ?? string.Empty,
                    ThumbnailUrl = PickThumbnail(item["thumbnails"]?["images"] as JArray),
                    PreviewUrl = PickThumbnail(item["thumbnails"]?["images"] as JArray, 500),
                    ViewerUrl = (string?)item["viewerUrl"] ?? $"https://sketchfab.com/3d-models/{uid}",
                    FaceCount = (int?)item["faceCount"] ?? 0,
                    LikeCount = (int?)item["likeCount"] ?? 0,
                    ViewCount = (int?)item["viewCount"] ?? 0,
                    IsDownloadable = (bool?)item["isDownloadable"] ?? false,
                });
            }
        }

        string? next = (string?)root["next"];
        return new SketchfabPage(models, string.IsNullOrWhiteSpace(next) ? null : next);
    }

    /// <summary>The smallest thumbnail that is at least 200 px wide (cards are small), else the biggest there is.</summary>
    private static string PickThumbnail(JArray? images, int minWidth = 200)
    {
        if (images == null || images.Count == 0)
            return string.Empty;

        var sorted = images
            .Select(i => (Url: (string?)i["url"] ?? string.Empty, Width: (int?)i["width"] ?? 0))
            .Where(i => i.Url.Length > 0)
            .OrderBy(i => i.Width)
            .ToList();

        if (sorted.Count == 0)
            return string.Empty;

        return (sorted.FirstOrDefault(i => i.Width >= minWidth).Url is { Length: > 0 } fit) ? fit : sorted[^1].Url;
    }

    // =========================================================================
    // DETAILS + DOWNLOAD
    // =========================================================================

    /// <summary>One model by its uid (name, author, triangle count, downloadable, license). Throws <see cref="SketchfabException"/> when it cannot be read.</summary>
    public async Task<SketchfabModelInfo> GetModelAsync(string uid, CancellationToken ct)
    {
        JObject m = await GetJsonAsync($"{ApiRoot}/models/{Uri.EscapeDataString(uid)}", token: null, ct);
        string id = (string?)m["uid"] ?? uid;
        var model = new SketchfabModel
        {
            Uid = id,
            Name = (string?)m["name"] ?? "Untitled",
            Author = (string?)m["user"]?["displayName"] ?? (string?)m["user"]?["username"] ?? string.Empty,
            ThumbnailUrl = PickThumbnail(m["thumbnails"]?["images"] as JArray),
            PreviewUrl = PickThumbnail(m["thumbnails"]?["images"] as JArray, 500),
            ViewerUrl = (string?)m["viewerUrl"] ?? $"https://sketchfab.com/3d-models/{id}",
            FaceCount = (int?)m["faceCount"] ?? 0,
            LikeCount = (int?)m["likeCount"] ?? 0,
            ViewCount = (int?)m["viewCount"] ?? 0,
            IsDownloadable = (bool?)m["isDownloadable"] ?? false,
        };
        return new SketchfabModelInfo(model, (string?)m["license"]?["label"] ?? (string?)m["license"]?["fullName"] ?? string.Empty);
    }

    /// <summary>License, author and preview picture of a model, for the files saved next to the download. Null when it could not be read (not worth failing a download for).</summary>
    public async Task<SketchfabDetails?> TryGetDetailsAsync(string uid, CancellationToken ct)
    {
        try
        {
            JObject model = await GetJsonAsync($"{ApiRoot}/models/{Uri.EscapeDataString(uid)}", token: null, ct);
            return new SketchfabDetails(
                (string?)model["license"]?["label"] ?? (string?)model["license"]?["fullName"] ?? string.Empty,
                (string?)model["user"]?["displayName"] ?? string.Empty,
                PickThumbnail(model["thumbnails"]?["images"] as JArray));
        }
        catch (SketchfabException)
        {
            return null;
        }
    }

    /// <summary>A picture from a URL (a thumbnail), or null when it cannot be fetched.</summary>
    public async Task<byte[]?> TryGetBytesAsync(string url, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;

        try
        {
            using HttpResponseMessage response = await Wrap(() => _api.GetAsync(url, ct), ct);
            return response.IsSuccessStatusCode ? await response.Content.ReadAsByteArrayAsync(ct) : null;
        }
        catch (SketchfabException)
        {
            return null;
        }
    }

    /// <summary>
    /// Asks Sketchfab for the download links of a model. glTF (a zip) is preferred: it is what the model import unpacks;
    /// a .glb is taken when that is all there is.
    /// </summary>
    public async Task<SketchfabArchive> GetArchiveAsync(string uid, string apiToken, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(apiToken))
            throw new SketchfabException("Downloading from Sketchfab needs your API token.", isAuthProblem: true);

        JObject root = await GetJsonAsync($"{ApiRoot}/models/{Uri.EscapeDataString(uid)}/download", apiToken.Trim(), ct);

        if (root["gltf"] is JObject gltf && (string?)gltf["url"] is { Length: > 0 } gltfUrl)
            return new SketchfabArchive(gltfUrl, (long?)gltf["size"] ?? 0, ".zip");

        if (root["glb"] is JObject glb && (string?)glb["url"] is { Length: > 0 } glbUrl)
            return new SketchfabArchive(glbUrl, (long?)glb["size"] ?? 0, ".glb");

        throw new SketchfabException("Sketchfab offers no glTF file for this model.");
    }

    /// <summary>
    /// Downloads <paramref name="url"/> to <paramref name="destination"/>. Written to "&lt;destination&gt;.part" and renamed when complete, so a cancelled or failed
    /// download never leaves something that looks like a finished file. <paramref name="progress"/> gets 0..1 (stays 0 when the size is unknown).
    /// </summary>
    public async Task DownloadFileAsync(string url, string destination, long expectedSize, IProgress<double>? progress, CancellationToken ct)
    {
        string temp = destination + ".part";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);

            using HttpResponseMessage response = await Wrap(() => _files.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct), ct);
            if (!response.IsSuccessStatusCode)
                throw ToException(response, string.Empty);

            long total = response.Content.Headers.ContentLength ?? expectedSize;

            await using (Stream source = await response.Content.ReadAsStreamAsync(ct))
            await using (var target = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                byte[] buffer = new byte[81920];
                long done = 0;
                int lastPercent = -1;
                int read;
                while ((read = await source.ReadAsync(buffer.AsMemory(), ct)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, read), ct);
                    done += read;
                    if (total > 0)
                    {
                        int percent = (int)Math.Min(100, done * 100 / total);
                        if (percent != lastPercent) // one report per whole percent: the UI does not need more
                        {
                            lastPercent = percent;
                            progress?.Report(percent / 100.0);
                        }
                    }
                }
            }

            File.Move(temp, destination, overwrite: true);
            progress?.Report(1.0);
        }
        catch (IOException ex)
        {
            throw new SketchfabException($"Could not save the file: {ex.Message}", inner: ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new SketchfabException($"No permission to write to the downloads folder: {ex.Message}", inner: ex);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    // =========================================================================
    // HTTP
    // =========================================================================

    private async Task<JObject> GetJsonAsync(string url, string? token, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrEmpty(token))
            request.Headers.Authorization = new AuthenticationHeaderValue("Token", token);

        using HttpResponseMessage response = await Wrap(() => _api.SendAsync(request, ct), ct);
        string body = await response.Content.ReadAsStringAsync(ct);

        if (!response.IsSuccessStatusCode)
            throw ToException(response, body);

        try
        {
            return JObject.Parse(body);
        }
        catch (Newtonsoft.Json.JsonException ex)
        {
            throw new SketchfabException("Sketchfab sent an answer that could not be read.", inner: ex);
        }
    }

    /// <summary>Network failures and timeouts become a <see cref="SketchfabException"/>; the caller's own cancellation stays an <see cref="OperationCanceledException"/>.</summary>
    private static async Task<HttpResponseMessage> Wrap(Func<Task<HttpResponseMessage>> send, CancellationToken ct)
    {
        try
        {
            return await send();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new SketchfabException("Sketchfab did not answer in time. Check your connection and try again.");
        }
        catch (HttpRequestException ex)
        {
            throw new SketchfabException("Could not reach Sketchfab. Check your connection and try again.", inner: ex);
        }
    }

    private static SketchfabException ToException(HttpResponseMessage response, string body)
    {
        string? detail = null;
        try { detail = (string?)JObject.Parse(body)["detail"]; } catch (Exception) { }

        switch (response.StatusCode)
        {
            case HttpStatusCode.Unauthorized:
                return new SketchfabException("Sketchfab refused the API token. Check that it was copied completely.", isAuthProblem: true);

            case HttpStatusCode.Forbidden:
                return new SketchfabException(
                    string.IsNullOrWhiteSpace(detail)
                        ? "Sketchfab does not allow this download (the author may have turned downloads off, or the model is paid)."
                        : detail);

            case HttpStatusCode.NotFound:
                return new SketchfabException("Sketchfab no longer has this model, or its download link expired.");

            case HttpStatusCode.TooManyRequests:
                string wait = response.Headers.RetryAfter?.Delta is { } delta ? $" Try again in {Math.Ceiling(delta.TotalSeconds)} seconds." : " Try again in a minute.";
                return new SketchfabException("Sketchfab is limiting how fast requests can be made." + wait);

            default:
                return new SketchfabException($"Sketchfab answered with an error ({(int)response.StatusCode}){(string.IsNullOrWhiteSpace(detail) ? string.Empty : ": " + detail)}.");
        }
    }
}
