namespace SparkyEdit.DepthPanel;

using SparkyEdit.Features;
using SparkyEdit.TtsPanel;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

internal sealed class DepthFrameSpan
{
    [JsonPropertyName("start")]
    public int Start { get; init; }

    [JsonPropertyName("end")]
    public int End { get; init; }
}

internal sealed class DepthSegmentMeta
{
    [JsonPropertyName("start")]
    public int Start { get; init; }

    [JsonPropertyName("end")]
    public int End { get; init; }

    [JsonPropertyName("file")]
    public string File { get; init; } = string.Empty;

    [JsonPropertyName("disp_low")]
    public double DispLow { get; init; }

    [JsonPropertyName("disp_high")]
    public double DispHigh { get; init; }
}

internal sealed class DepthExportRecord
{
    [JsonPropertyName("key")]
    public string Key { get; init; } = string.Empty;

    [JsonPropertyName("gray_path")]
    public string GrayPath { get; init; } = string.Empty;

    [JsonPropertyName("vis_path")]
    public string VisPath { get; init; } = string.Empty;

    [JsonPropertyName("preview_path")]
    public string PreviewPath { get; init; } = string.Empty;

    [JsonPropertyName("meta_updated_utc")]
    public string MetaUpdatedUtc { get; init; } = string.Empty;

    /// <summary>The source frames that have real depth in the saved media (the rest of a depth video is black). Empty for a depth image.</summary>
    [JsonPropertyName("covered")]
    public List<DepthFrameSpan> Covered { get; init; } = [];
}

internal sealed class DepthSourceMeta
{
    [JsonPropertyName("version")]
    public int Version { get; init; } = 1;

    [JsonPropertyName("source_path")]
    public string SourcePath { get; init; } = string.Empty;

    [JsonPropertyName("source_name")]
    public string SourceName { get; init; } = string.Empty;

    [JsonPropertyName("decode_path")]
    public string DecodePath { get; set; } = string.Empty;

    [JsonPropertyName("used_proxy")]
    public bool UsedProxy { get; set; }

    [JsonPropertyName("media_type")]
    public string MediaType { get; init; } = "video";

    [JsonPropertyName("source_size_bytes")]
    public long SourceSizeBytes { get; init; }

    [JsonPropertyName("source_mtime_utc")]
    public string SourceMtimeUtc { get; init; } = string.Empty;

    [JsonPropertyName("source_width")]
    public int SourceWidth { get; set; }

    [JsonPropertyName("source_height")]
    public int SourceHeight { get; set; }

    [JsonPropertyName("source_fps")]
    public double SourceFps { get; set; }

    [JsonPropertyName("source_frame_count")]
    public int SourceFrameCount { get; set; }

    [JsonPropertyName("model_id")]
    public string ModelId { get; init; } = string.Empty;

    [JsonPropertyName("process_res")]
    public int ProcessRes { get; init; }

    [JsonPropertyName("depth_width")]
    public int DepthWidth { get; set; }

    [JsonPropertyName("depth_height")]
    public int DepthHeight { get; set; }

    [JsonPropertyName("global_disp_low")]
    public double GlobalDispLow { get; set; }

    [JsonPropertyName("global_disp_high")]
    public double GlobalDispHigh { get; set; }

    [JsonPropertyName("updated_at_utc")]
    public string UpdatedAtUtc { get; set; } = string.Empty;

    [JsonPropertyName("covered")]
    public List<DepthFrameSpan> Covered { get; set; } = [];

    [JsonPropertyName("segments")]
    public List<DepthSegmentMeta> Segments { get; set; } = [];

    [JsonPropertyName("exports")]
    public List<DepthExportRecord> Exports { get; set; } = [];

    [JsonIgnore]
    public string? CacheDir { get; set; }

    public IReadOnlyList<FrameSpan> CoveredSpans() =>
        Covered.Select(c => new FrameSpan(c.Start, c.End)).ToList();
}

/// <summary>
/// Persists per-source depth metadata and compressed depth segments under <c>&lt;project folder&gt;/Depth</c>
/// so already-generated video ranges and images are reused across sessions, trims, and selections.
/// </summary>
internal static class DepthStore
{
    private const string FolderName = "Depth";
    private const string MetaFileName = "depth.meta.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly ConcurrentDictionary<string, (DateTime StampUtc, DepthSourceMeta Meta)> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly object WriteLock = new();

    public static string Folder => AiPanelUi.ProjectSubfolder(FolderName);

    public static event Action? Changed;

    public static string CacheKey(string sourcePath, string modelId, int processRes)
    {
        string normalized = $"{sourcePath.Trim().Replace('\\', '/').ToLowerInvariant()}|{modelId.Trim()}|{processRes}";
        byte[] hash = SHA1.HashData(Encoding.UTF8.GetBytes(normalized));
        string hex = Convert.ToHexString(hash, 0, 4).ToLowerInvariant();
        string stem = SparkyPaths.SanitizeName(Path.GetFileNameWithoutExtension(sourcePath));
        return $"source_{stem}_{hex}";
    }

    public static string CacheDirFor(string sourcePath, string modelId, int processRes) =>
        Path.Combine(Folder, CacheKey(sourcePath, modelId, processRes));

    public static DepthSourceMeta? Load(string sourcePath, string modelId, int processRes, string? decodePath = null)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
            return null;

        bool hasCanonical = File.Exists(sourcePath);
        string? probePath = hasCanonical
            ? sourcePath
            : (!string.IsNullOrWhiteSpace(decodePath) && File.Exists(decodePath) ? decodePath : null);
        if (probePath == null)
            return null;

        string cacheDir = CacheDirFor(sourcePath, modelId, processRes);
        string metaPath = Path.Combine(cacheDir, MetaFileName);
        if (!File.Exists(metaPath))
            return null;

        DateTime mtimeUtc = File.GetLastWriteTimeUtc(metaPath);
        DepthSourceMeta? meta = null;
        if (Cache.TryGetValue(metaPath, out var entry) && entry.StampUtc == mtimeUtc)
        {
            meta = entry.Meta;
        }
        else
        {
            try
            {
                string json = File.ReadAllText(metaPath, Encoding.UTF8);
                meta = JsonSerializer.Deserialize<DepthSourceMeta>(json);
            }
            catch
            {
                return null;
            }

            if (meta == null)
                return null;
            meta.CacheDir = cacheDir;
            Cache[metaPath] = (mtimeUtc, meta);
        }

        // Verify source file has not changed since depth was generated (anchored to canonical sourcePath when present).
        if (hasCanonical)
        {
            var info = new FileInfo(sourcePath);
            string currentMtime = info.LastWriteTimeUtc.ToString("o", CultureInfo.InvariantCulture);
            if (meta.SourceSizeBytes != info.Length || !string.Equals(meta.SourceMtimeUtc, currentMtime, StringComparison.Ordinal))
                return null;
        }
        else if (!string.Equals(meta.DecodePath, probePath, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // Filter out segments whose .npz was deleted manually.
        List<DepthSegmentMeta> alive = meta.Segments.Where(s => File.Exists(s.File)).ToList();
        if (alive.Count != meta.Segments.Count)
        {
            meta.Segments = alive;
            meta.Covered = DepthRanges.MergeSpans(alive.Select(s => new FrameSpan(s.Start, s.End)))
                .Select(s => new DepthFrameSpan { Start = s.Start, End = s.End })
                .ToList();
        }

        meta.CacheDir = cacheDir;
        return meta;
    }

    public static DepthSourceMeta RecordSegment(
        string sourcePath,
        string sourceName,
        string decodePath,
        bool usedProxy,
        string mediaType,
        string modelId,
        int processRes,
        int sourceWidth,
        int sourceHeight,
        double sourceFps,
        int sourceFrameCount,
        int depthWidth,
        int depthHeight,
        int startFrame,
        int endFrame,
        string segmentFile,
        double dispLow,
        double dispHigh,
        bool replaceAllExisting = false)
    {
        lock (WriteLock)
        {
            string cacheDir = CacheDirFor(sourcePath, modelId, processRes);
            Directory.CreateDirectory(cacheDir);

            DepthSourceMeta? existing = replaceAllExisting ? null : Load(sourcePath, modelId, processRes, decodePath);
            string statPath = File.Exists(sourcePath) ? sourcePath : decodePath;
            var fileInfo = new FileInfo(statPath);

            List<DepthSegmentMeta> segments = existing?.Segments
                .Where(s => !(s.Start == startFrame && s.End == endFrame) && !(s.Start >= startFrame && s.End <= endFrame) && File.Exists(s.File))
                .ToList() ?? [];

            segments.Add(new DepthSegmentMeta
            {
                Start = startFrame,
                End = endFrame,
                File = segmentFile,
                DispLow = dispLow,
                DispHigh = dispHigh,
            });
            segments.Sort((a, b) => a.Start.CompareTo(b.Start));

            List<DepthFrameSpan> covered = DepthRanges.MergeSpans(segments.Select(s => new FrameSpan(s.Start, s.End)))
                .Select(s => new DepthFrameSpan { Start = s.Start, End = s.End })
                .ToList();

            double gLow = segments.Where(s => s.DispHigh > s.DispLow).Select(s => s.DispLow).DefaultIfEmpty(dispLow).Min();
            double gHigh = segments.Where(s => s.DispHigh > s.DispLow).Select(s => s.DispHigh).DefaultIfEmpty(dispHigh).Max();
            if (gHigh <= gLow)
            {
                gLow = dispLow;
                gHigh = Math.Max(dispHigh, dispLow + 1e-6);
            }

            string nowUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
            var meta = new DepthSourceMeta
            {
                Version = 1,
                SourcePath = sourcePath,
                SourceName = sourceName,
                DecodePath = decodePath,
                UsedProxy = usedProxy,
                MediaType = mediaType,
                SourceSizeBytes = fileInfo.Length,
                SourceMtimeUtc = fileInfo.LastWriteTimeUtc.ToString("o", CultureInfo.InvariantCulture),
                SourceWidth = sourceWidth > 0 ? sourceWidth : (existing?.SourceWidth ?? 0),
                SourceHeight = sourceHeight > 0 ? sourceHeight : (existing?.SourceHeight ?? 0),
                SourceFps = sourceFps > 0 ? sourceFps : (existing?.SourceFps ?? 0.0),
                SourceFrameCount = Math.Max(sourceFrameCount, existing?.SourceFrameCount ?? 0),
                ModelId = modelId,
                ProcessRes = processRes,
                DepthWidth = depthWidth,
                DepthHeight = depthHeight,
                GlobalDispLow = gLow,
                GlobalDispHigh = gHigh,
                UpdatedAtUtc = nowUtc,
                Covered = covered,
                Segments = segments,
                Exports = existing?.Exports ?? [],
                CacheDir = cacheDir,
            };

            WriteMetaLocked(cacheDir, meta);
            Changed?.Invoke();
            return meta;
        }
    }

    public static void RecordExport(
        DepthSourceMeta meta,
        string exportKey,
        string grayPath,
        string visPath,
        string previewPath)
    {
        lock (WriteLock)
        {
            string cacheDir = meta.CacheDir ?? CacheDirFor(meta.SourcePath, meta.ModelId, meta.ProcessRes);
            meta.Exports.RemoveAll(e => string.Equals(e.Key, exportKey, StringComparison.OrdinalIgnoreCase));
            meta.Exports.Add(new DepthExportRecord
            {
                Key = exportKey,
                GrayPath = grayPath,
                VisPath = visPath,
                PreviewPath = previewPath,
                MetaUpdatedUtc = meta.UpdatedAtUtc,
                Covered = meta.Covered.Select(c => new DepthFrameSpan { Start = c.Start, End = c.End }).ToList(),
            });
            WriteMetaLocked(cacheDir, meta);
        }

        Changed?.Invoke(); // the asset card and the viewer's depth view follow the new file
    }

    /// <summary>Key of the ONE depth media (video or image) that is kept per source and rewritten whenever more depth is generated.</summary>
    public const string SourceExportKey = "source";

    /// <summary>Where the one depth media of a source lives: a full length video for a video (black where no depth was generated yet), a PNG for an image.</summary>
    public static string SourceMediaPathFor(string cacheDir, string sourceName, bool isImage)
    {
        string stem = SparkyPaths.SanitizeName(Path.GetFileNameWithoutExtension(sourceName));
        return Path.Combine(cacheDir, "exports", $"{stem}_depth{(isImage ? ".png" : ".mp4")}");
    }

    /// <summary>
    /// A NEW file name for the depth video of a source. The viewer's decoder keeps the current depth video open while the depth view is on, and Windows
    /// refuses to overwrite an open file, so every rewrite goes to a fresh name and <see cref="DeleteOldSourceMedia"/> removes the old one.
    /// </summary>
    public static string NewSourceVideoPath(string cacheDir, string sourceName)
    {
        string stem = SparkyPaths.SanitizeName(Path.GetFileNameWithoutExtension(sourceName));
        return Path.Combine(cacheDir, "exports", $"{stem}_depth_{DateTime.UtcNow.Ticks:x}.mp4");
    }

    /// <summary>Deletes the earlier depth videos of the source (best effort: one still open in the viewer is removed on the next save).</summary>
    public static void DeleteOldSourceMedia(string cacheDir, string sourceName, string keepPath)
    {
        try
        {
            string dir = Path.Combine(cacheDir, "exports");
            if (!Directory.Exists(dir))
                return;
            string stem = SparkyPaths.SanitizeName(Path.GetFileNameWithoutExtension(sourceName));
            foreach (string file in Directory.EnumerateFiles(dir, $"{stem}_depth*.mp4*"))
            {
                if (string.Equals(file, keepPath, StringComparison.OrdinalIgnoreCase))
                    continue;
                try { File.Delete(file); } catch { }
            }
        }
        catch
        {
        }
    }

    /// <summary>The saved depth media of a source when it already contains ALL the depth that is cached (nothing to rewrite).</summary>
    public static bool IsSourceMediaCurrent(DepthSourceMeta meta) =>
        TryGetReusableExport(meta, SourceExportKey, needVis: false, out _);

    /// <summary>
    /// Every source of the project that has depth, ONE entry per source (the newest when the model or resolution was changed in between),
    /// for the depth cards of the Assets panel and the viewer's depth view. Entries whose source or depth file is gone are left out.
    /// </summary>
    public static List<DepthSourceMeta> ListSources()
    {
        var found = new List<DepthSourceMeta>();
        string root;
        try { root = Folder; }
        catch { return found; }
        if (!Directory.Exists(root))
            return found;

        foreach (string dir in Directory.EnumerateDirectories(root))
        {
            string metaPath = Path.Combine(dir, MetaFileName);
            if (!File.Exists(metaPath))
                continue;

            DepthSourceMeta? meta = ReadMetaCached(metaPath, dir);
            if (meta == null || string.IsNullOrWhiteSpace(meta.SourcePath))
                continue;
            if (!File.Exists(meta.SourcePath) && !File.Exists(meta.DecodePath))
                continue;
            if (!TryGetSourceMedia(meta, out _))
                continue;
            found.Add(meta);
        }

        return [.. found
            .GroupBy(m => m.SourcePath, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(m => m.UpdatedAtUtc, StringComparer.Ordinal).First())
            .OrderBy(m => m.SourceName, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>The export record of the source's one depth media, when its file is on disk (it may hold less depth than is cached, see <see cref="DepthExportRecord.Covered"/>).</summary>
    public static bool TryGetSourceMedia(DepthSourceMeta meta, out DepthExportRecord? record)
    {
        record = meta.Exports.FirstOrDefault(e =>
            string.Equals(e.Key, SourceExportKey, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrEmpty(e.GrayPath)
            && File.Exists(e.GrayPath));
        return record != null;
    }

    private static DepthSourceMeta? ReadMetaCached(string metaPath, string cacheDir)
    {
        DateTime mtimeUtc = File.GetLastWriteTimeUtc(metaPath);
        if (Cache.TryGetValue(metaPath, out var entry) && entry.StampUtc == mtimeUtc)
            return entry.Meta;

        DepthSourceMeta? meta;
        try
        {
            meta = JsonSerializer.Deserialize<DepthSourceMeta>(File.ReadAllText(metaPath, Encoding.UTF8));
        }
        catch
        {
            return null;
        }

        if (meta == null)
            return null;
        meta.CacheDir = cacheDir;
        Cache[metaPath] = (mtimeUtc, meta);
        return meta;
    }

    public static bool TryGetReusableExport(
        DepthSourceMeta meta,
        string exportKey,
        bool needVis,
        out DepthExportRecord? record)
    {
        record = meta.Exports.FirstOrDefault(e =>
            string.Equals(e.Key, exportKey, StringComparison.OrdinalIgnoreCase)
            && string.Equals(e.MetaUpdatedUtc, meta.UpdatedAtUtc, StringComparison.Ordinal)
            && !string.IsNullOrEmpty(e.GrayPath)
            && File.Exists(e.GrayPath)
            && (!needVis || (!string.IsNullOrEmpty(e.VisPath) && File.Exists(e.VisPath))));
        return record != null;
    }

    public static void Clear(string sourcePath, string modelId, int processRes)
    {
        lock (WriteLock)
        {
            string cacheDir = CacheDirFor(sourcePath, modelId, processRes);
            string metaPath = Path.Combine(cacheDir, MetaFileName);
            Cache.TryRemove(metaPath, out _);
            if (Directory.Exists(cacheDir))
            {
                try { Directory.Delete(cacheDir, recursive: true); } catch { }
            }
            Changed?.Invoke();
        }
    }

    public static (string Key, string GrayPath, string VisPath, string PreviewPath) ExportPathsFor(
        string cacheDir,
        string sourceName,
        bool isImage,
        int startFrame,
        int endFrame,
        int totalFrames,
        bool includeVis)
    {
        string exportsDir = Path.Combine(cacheDir, "exports");
        string safeStem = SparkyPaths.SanitizeName(Path.GetFileNameWithoutExtension(sourceName));
        if (isImage)
        {
            string key = "image";
            return (
                key,
                Path.Combine(exportsDir, $"{safeStem}_depth.png"),
                includeVis ? Path.Combine(exportsDir, $"{safeStem}_depth_vis.png") : string.Empty,
                Path.Combine(exportsDir, $"{safeStem}_depth_preview.png")
            );
        }

        bool fullSource = startFrame == 0 && totalFrames > 0 && endFrame >= totalFrames;
        string spanTag = fullSource ? "full" : $"f{startFrame}_{endFrame}";
        return (
            spanTag,
            Path.Combine(exportsDir, $"{safeStem}_depth_{spanTag}.mp4"),
            includeVis ? Path.Combine(exportsDir, $"{safeStem}_depth_{spanTag}_vis.mp4") : string.Empty,
            Path.Combine(exportsDir, $"{safeStem}_depth_{spanTag}_preview.png")
        );
    }

    private static void WriteMetaLocked(string cacheDir, DepthSourceMeta meta)
    {
        Directory.CreateDirectory(cacheDir);
        string metaPath = Path.Combine(cacheDir, MetaFileName);
        string tmpPath = metaPath + ".tmp";
        string json = JsonSerializer.Serialize(meta, JsonOptions);
        File.WriteAllText(tmpPath, json, Encoding.UTF8);
        File.Move(tmpPath, metaPath, overwrite: true);
        Cache[metaPath] = (File.GetLastWriteTimeUtc(metaPath), meta);
    }
}
