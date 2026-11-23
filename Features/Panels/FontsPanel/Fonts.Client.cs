namespace SparkyEdit.Features;

using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Everything the Fonts window needs from the internet, with no API key anywhere:
///   Fontsource   (api.fontsource.org)                    the list of families, and a small preview file per family
///   Google Fonts (api.github.com + raw.githubusercontent.com, repo google/fonts)   the COMPLETE original TTF files that get installed
/// Fontsource's own files are split into language subsets and would install as incomplete fonts, so they are only used for the preview pictures.
/// Every failure is a <see cref="FontsException"/>; cancellation is an <see cref="OperationCanceledException"/>.
/// </summary>
public sealed class FontsClient : ISingleton<FontsClient>
{
    public static FontsClient Instance { get; } = new();

    private const string FontsourceRoot = "https://api.fontsource.org/v1";
    private const string GitHubContents = "https://api.github.com/repos/google/fonts/contents";
    private const string RawHost = "raw.githubusercontent.com";

    private readonly HttpClient _api = new() { Timeout = TimeSpan.FromSeconds(30) };
    private readonly HttpClient _files = new() { Timeout = Timeout.InfiniteTimeSpan };
    private IReadOnlyList<FontEntry>? _catalog;

    private FontsClient()
    {
        _api.DefaultRequestHeaders.UserAgent.ParseAdd("SparkyEdit/1.0");
        _api.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        _files.DefaultRequestHeaders.UserAgent.ParseAdd("SparkyEdit/1.0");
    }

    // =========================================================================
    // LIST
    // =========================================================================

    public async Task<IReadOnlyList<FontEntry>> GetCatalogAsync(CancellationToken ct)
    {
        if (_catalog != null)
            return _catalog;

        JToken root = JToken.Parse(await GetStringAsync($"{FontsourceRoot}/fonts", ct));
        var list = new List<FontEntry>();
        if (root is JArray items)
        {
            foreach (JToken item in items)
            {
                string id = (string?)item["id"] ?? string.Empty;
                string family = (string?)item["family"] ?? string.Empty;
                string type = (string?)item["type"] ?? "google";
                if (id.Length == 0 || family.Length == 0 || !type.Equals("google", StringComparison.OrdinalIgnoreCase))
                    continue;

                list.Add(new FontEntry(id, family, (string?)item["category"] ?? "other", (bool?)item["variable"] ?? false, (string?)item["license"] ?? string.Empty));
            }
        }

        if (list.Count == 0)
            throw new FontsException("The font list from Fontsource was empty.");

        list.Sort((a, b) => string.Compare(a.Family, b.Family, StringComparison.OrdinalIgnoreCase));
        _catalog = list;
        return list;
    }

    // =========================================================================
    // PREVIEW (a small TTF from Fontsource; only used to draw the family name)
    // =========================================================================

    /// <summary>The bytes of a small TTF of the family, or null when Fontsource has none (the card then shows the name in the normal font).</summary>
    public async Task<byte[]?> TryGetPreviewAsync(string id, CancellationToken ct)
    {
        try
        {
            JObject root = JObject.Parse(await GetStringAsync($"{FontsourceRoot}/fonts/{Uri.EscapeDataString(id)}", ct));
            string? url = FindTtfUrl(root);
            if (url == null || !IsHttps(url))
                return null;

            using HttpResponseMessage response = await _api.GetAsync(url, ct);
            return response.IsSuccessStatusCode ? await response.Content.ReadAsByteArrayAsync(ct) : null;
        }
        catch (Exception ex) when (ex is FontsException or HttpRequestException or Newtonsoft.Json.JsonException)
        {
            return null;
        }
    }

    private static bool IsHttps(string url) => Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) && uri.Scheme == Uri.UriSchemeHttps;

    /// <summary>variants -> weight (400 if there) -> "normal" -> subset (the default one if there) -> url.ttf</summary>
    private static string? FindTtfUrl(JObject root)
    {
        if (root["variants"] is not JObject variants)
            return null;

        JObject? weight = variants["400"] as JObject ?? variants.Properties().Select(p => p.Value as JObject).FirstOrDefault(v => v != null);
        if (weight == null)
            return null;

        JObject? style = weight["normal"] as JObject ?? weight.Properties().Select(p => p.Value as JObject).FirstOrDefault(v => v != null);
        if (style == null)
            return null;

        string def = (string?)root["defSubset"] ?? "latin";
        JObject? subset = style[def] as JObject ?? style.Properties().Select(p => p.Value as JObject).FirstOrDefault(v => v != null);
        return (string?)subset?["url"]?["ttf"];
    }

    // =========================================================================
    // FULL FILES (Google Fonts repository)
    // =========================================================================

    /// <summary>
    /// The TTF files of a family. In the repository a family lives in ofl/, apache/ or ufl/ under its name in lower case without spaces or hyphens
    /// ("open-sans" -> "opensans"). GitHub allows about 60 such requests per hour without an account, which is plenty for installing fonts by hand.
    /// </summary>
    public async Task<IReadOnlyList<FontFileInfo>> GetFilesAsync(string id, CancellationToken ct)
    {
        string folder = new string(id.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        if (folder.Length == 0)
            throw new FontsException("This font has an unusable name.");

        foreach (string license in new[] { "ofl", "apache", "ufl" })
        {
            HttpResponseMessage response;
            try
            {
                response = await _api.GetAsync($"{GitHubContents}/{license}/{folder}", ct);
            }
            catch (HttpRequestException ex)
            {
                throw new FontsException("Could not reach GitHub. Check the internet connection.", ex);
            }
            catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
            {
                throw new FontsException("GitHub did not answer in time.", ex);
            }

            using (response)
            {
                if (response.StatusCode == HttpStatusCode.NotFound)
                    continue;
                if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
                    throw new FontsException("GitHub's hourly limit for requests without an account was reached. Try again in a while.");
                if (!response.IsSuccessStatusCode)
                    throw new FontsException($"GitHub answered {(int)response.StatusCode}.");

                var files = new List<FontFileInfo>();
                if (JToken.Parse(await response.Content.ReadAsStringAsync(ct)) is JArray entries)
                {
                    foreach (JToken e in entries)
                    {
                        string name = (string?)e["name"] ?? string.Empty;
                        string url = (string?)e["download_url"] ?? string.Empty;
                        if (((string?)e["type"]) != "file" || !name.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase) || url.Length == 0)
                            continue;

                        files.Add(new FontFileInfo(System.IO.Path.GetFileName(name), url, (long?)e["size"] ?? 0));
                    }
                }

                if (files.Count > 0)
                    return files;
            }
        }

        throw new FontsException("No installable font files were found for this family in the Google Fonts repository.");
    }

    /// <summary>Saves one file (to a .part file first, so a half download never looks like a finished font). <paramref name="bytesRead"/> gets the bytes of each read.</summary>
    public async Task DownloadFileAsync(string url, string destination, IProgress<long> bytesRead, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps || !uri.Host.Equals(RawHost, StringComparison.OrdinalIgnoreCase))
            throw new FontsException("The font file is not at the expected address.");

        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(destination)!);
        string part = destination + ".part";
        try
        {
            using HttpResponseMessage response = await _files.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
                throw new FontsException($"The font file could not be downloaded ({(int)response.StatusCode}).");

            await using Stream source = await response.Content.ReadAsStreamAsync(ct);
            await using (var target = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                byte[] buffer = new byte[81920];
                int read;
                while ((read = await source.ReadAsync(buffer, ct)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, read), ct);
                    bytesRead.Report(read);
                }
            }

            File.Move(part, destination, overwrite: true);
        }
        catch (HttpRequestException ex)
        {
            throw new FontsException("The font file could not be downloaded. Check the internet connection.", ex);
        }
        finally
        {
            try { if (File.Exists(part)) File.Delete(part); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private async Task<string> GetStringAsync(string url, CancellationToken ct)
    {
        try
        {
            using HttpResponseMessage response = await _api.GetAsync(url, ct);
            if (!response.IsSuccessStatusCode)
                throw new FontsException($"The font service answered {(int)response.StatusCode}.");
            return await response.Content.ReadAsStringAsync(ct);
        }
        catch (HttpRequestException ex)
        {
            throw new FontsException("Could not reach the font service. Check the internet connection.", ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new FontsException("The font service did not answer in time.", ex);
        }
    }
}
