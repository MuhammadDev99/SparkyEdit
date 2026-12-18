namespace SparkyEdit.Features;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

/// <summary>Everything made for one media file. Paths are absolute while a job runs; the metadata file stores them cache-relative.</summary>
internal sealed class CacheArtifacts
{
    public string? VideoProxy;
    public readonly List<string> AudioTracks = new();
    /// <summary>Index-aligned with <see cref="AudioTracks"/>; "" where the waveform could not be made.</summary>
    public readonly List<string> PeakTracks = new();
    /// <summary>Index-aligned with <see cref="AudioTracks"/>; "" where the poster could not be made.</summary>
    public readonly List<string> AudioPosters = new();
    public string? ImageProxy;
    public string? Poster;
    public JsonObject? Filmstrip;

    private static JsonArray Strings(IEnumerable<string> items)
        => new(items.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray());

    public JsonObject ToJson() => new()
    {
        ["VideoProxy"] = VideoProxy,
        ["AudioTracks"] = Strings(AudioTracks),
        ["PeakTracks"] = Strings(PeakTracks),
        ["AudioPosters"] = Strings(AudioPosters),
        ["ImageProxy"] = ImageProxy,
        ["Poster"] = Poster,
        ["Filmstrip"] = Filmstrip?.DeepClone(),
    };
}

/// <summary>The metadata JSON files (<c>Metadata/&lt;fileId&gt;.json</c> and <c>Metadata/content_&lt;contentHash&gt;.json</c>) and their validity rules.</summary>
internal static class CacheMetadata
{
    /// <summary>Bump when the layout or meaning of cached artifacts changes. Older metadata is then rebuilt.
    /// 3: image proxy is a lossless PNG with alpha (was a JPEG, which flattened transparency).</summary>
    public const int Version = 3;

    /// <summary>Metadata files always live in &lt;cache root&gt;/Metadata/.</summary>
    public static string CacheRootOf(string metaPath)
        => Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(metaPath))) ?? string.Empty;

    private static string? OnlyString(JsonNode? node)
        => node is JsonValue v && v.TryGetValue(out string? s) ? s : null;

    public static JsonObject Create(
        string metaPath, string fileId, string contentHash, string sourcePath, string mediaType,
        double duration, JsonNode? format, JsonObject artifacts, JsonObject timings)
    {
        string cacheRoot = CacheRootOf(metaPath);
        var metadata = new JsonObject
        {
            ["CacheVersion"] = Version,
            ["Hash"] = fileId,
            ["FileId"] = fileId,
            ["ContentHash"] = contentHash,
            ["SourcePath"] = sourcePath,
            ["SourceName"] = Path.GetFileName(sourcePath),
            ["MediaType"] = mediaType,
            ["DurationSeconds"] = duration,
            ["Timings"] = timings.DeepClone(),
            ["Format"] = format?.DeepClone() ?? new JsonObject(),
            ["Artifacts"] = CacheFiles.MapArtifactPaths(artifacts, p => CacheFiles.ToCacheRelative(p, cacheRoot)),
        };
        CacheFiles.WriteJsonAtomic(metaPath, metadata);
        return metadata;
    }

    /// <summary>A cache entry counts only if it is from this generator version and everything it lists still exists.</summary>
    public static bool ArtifactsValid(JsonObject meta, string cacheRoot)
    {
        try
        {
            if (CacheProbe.Number(meta["CacheVersion"]) != Version)
                return false;
            if (meta["Artifacts"] is not JsonObject raw)
                return false;

            JsonObject arts = CacheFiles.MapArtifactPaths(raw, p => CacheFiles.FromCacheRelative(p, cacheRoot));

            string? mediaType = OnlyString(meta["MediaType"]);
            if (mediaType == "Video" && string.IsNullOrEmpty(OnlyString(arts["VideoProxy"])))
                return false;
            if (mediaType == "Image" && string.IsNullOrEmpty(OnlyString(arts["ImageProxy"])))
                return false;
            if (mediaType == "Audio" && !(arts["AudioTracks"] is JsonArray { Count: > 0 }))
                return false;

            var paths = new List<string>();
            foreach (var (key, value) in arts)
            {
                if (key == "Filmstrip")
                {
                    if (value is JsonObject film && film["Sheets"] is JsonArray sheets)
                        paths.AddRange(sheets.Select(OnlyString).OfType<string>());
                }
                else if (OnlyString(value) is { Length: > 0 } single)
                    paths.Add(single);
                else if (value is JsonArray list)
                    paths.AddRange(list.Select(OnlyString).OfType<string>().Where(p => p.Length > 0));
            }
            if (!paths.All(CacheFiles.FileOk))
                return false;

            if (arts["PeakTracks"] is JsonArray peaks)
                return peaks.Select(OnlyString).OfType<string>().Where(p => p.Length > 0).All(CachePeaks.IsCurrent);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or FormatException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>The metadata at <paramref name="path"/> if it exists and is still valid, otherwise null.</summary>
    public static JsonObject? LoadValid(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;
            if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject meta)
                return null;
            return ArtifactsValid(meta, CacheRootOf(path)) ? meta : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    public static double RoundSeconds(double seconds) => Math.Round(seconds, 2);
}
