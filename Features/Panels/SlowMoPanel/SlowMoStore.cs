namespace SparkyEdit.SlowMoPanel;

using SparkyEdit.DepthPanel;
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

internal sealed class SlowMoSpanMeta
{
    [JsonPropertyName("start_frame")]
    public int StartFrame { get; init; }

    [JsonPropertyName("end_frame")]
    public int EndFrame { get; init; }

    [JsonPropertyName("start_sec")]
    public double StartSec { get; init; }

    [JsonPropertyName("end_sec")]
    public double EndSec { get; init; }

    [JsonPropertyName("multiplier")]
    public int Multiplier { get; init; }

    [JsonPropertyName("output_fps")]
    public double OutputFps { get; init; }

    [JsonPropertyName("file")]
    public string File { get; init; } = string.Empty;
}

internal sealed class SlowMoSourceMeta
{
    [JsonPropertyName("version")]
    public int Version { get; init; } = 1;

    [JsonPropertyName("source_path")]
    public string SourcePath { get; init; } = string.Empty;

    [JsonPropertyName("source_name")]
    public string SourceName { get; init; } = string.Empty;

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

    [JsonPropertyName("updated_at_utc")]
    public string UpdatedAtUtc { get; set; } = string.Empty;

    [JsonPropertyName("spans")]
    public List<SlowMoSpanMeta> Spans { get; set; } = [];

    [JsonIgnore]
    public string? CacheDir { get; set; }
}

/// <summary>
/// Persists per-source AI Slow-Mo metadata and interpolated MP4 spans under <c>&lt;project folder&gt;/SlowMo</c>.
/// </summary>
internal static class SlowMoStore
{
    private const string FolderName = "SlowMo";
    private const string MetaFileName = "slowmo.meta.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly ConcurrentDictionary<string, (DateTime StampUtc, SlowMoSourceMeta Meta)> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly object WriteLock = new();

    public static string Folder => AiPanelUi.ProjectSubfolder(FolderName);

    public static event Action? Changed;

    public static string NormalizePath(string path)
    {
        try
        {
            return Path.GetFullPath(path.Trim()).Replace('\\', '/');
        }
        catch
        {
            return path.Trim().Replace('\\', '/');
        }
    }

    public static string SourceCacheDir(string sourcePath)
    {
        string norm = NormalizePath(sourcePath).ToLowerInvariant();
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(norm));
        string shortHash = Convert.ToHexString(hash)[..16].ToLowerInvariant();
        string stem = Sanitize(Path.GetFileNameWithoutExtension(sourcePath));
        return Path.Combine(Folder, $"{stem}_{shortHash}");
    }

    public static string SpanOutputPath(string cacheDir, int startFrame, int endFrame, int multiplier) =>
        Path.Combine(cacheDir, $"span_{startFrame:000000}_{endFrame:000000}_x{multiplier}.mp4");

    public static SlowMoSourceMeta? TryLoad(string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
            return null;

        string dir = SourceCacheDir(sourcePath);
        string metaPath = Path.Combine(dir, MetaFileName);
        if (!File.Exists(metaPath))
        {
            Cache.TryRemove(metaPath, out _);
            return null;
        }

        DateTime stamp = File.GetLastWriteTimeUtc(metaPath);
        if (Cache.TryGetValue(metaPath, out var cached) && cached.StampUtc == stamp)
            return cached.Meta;

        try
        {
            string json = File.ReadAllText(metaPath, Encoding.UTF8);
            var meta = JsonSerializer.Deserialize<SlowMoSourceMeta>(json);
            if (meta == null)
                return null;

            meta.CacheDir = dir;
            if (!IsSourceFingerprintValid(sourcePath, meta))
                return null;

            Cache[metaPath] = (stamp, meta);
            return meta;
        }
        catch
        {
            return null;
        }
    }

    public static List<SlowMoSourceMeta> LoadAllInProject()
    {
        List<SlowMoSourceMeta> list = [];
        string root = Folder;
        if (!Directory.Exists(root))
            return list;

        try
        {
            foreach (string dir in Directory.EnumerateDirectories(root))
            {
                string metaPath = Path.Combine(dir, MetaFileName);
                if (!File.Exists(metaPath))
                    continue;
                try
                {
                    var meta = JsonSerializer.Deserialize<SlowMoSourceMeta>(File.ReadAllText(metaPath, Encoding.UTF8));
                    if (meta == null || string.IsNullOrWhiteSpace(meta.SourcePath))
                        continue;
                    meta.CacheDir = dir;
                    if (IsSourceFingerprintValid(meta.SourcePath, meta))
                        list.Add(meta);
                }
                catch { }
            }
        }
        catch { }
        return list;
    }

    public static SlowMoSourceMeta LoadOrCreate(
        string sourcePath,
        int width,
        int height,
        double fps,
        int frameCount)
    {
        SlowMoSourceMeta? existing = TryLoad(sourcePath);
        if (existing != null)
        {
            if (width > 0) existing.SourceWidth = width;
            if (height > 0) existing.SourceHeight = height;
            if (fps > 0) existing.SourceFps = fps;
            if (frameCount > 0) existing.SourceFrameCount = frameCount;
            return existing;
        }

        (long size, string mtime) = ReadFingerprint(sourcePath);
        return new SlowMoSourceMeta
        {
            SourcePath = sourcePath,
            SourceName = Path.GetFileName(sourcePath),
            SourceSizeBytes = size,
            SourceMtimeUtc = mtime,
            SourceWidth = width,
            SourceHeight = height,
            SourceFps = fps,
            SourceFrameCount = frameCount,
            CacheDir = SourceCacheDir(sourcePath),
        };
    }

    public static void UpsertSpan(SlowMoSourceMeta meta, SlowMoSpanMeta span)
    {
        lock (WriteLock)
        {
            string dir = meta.CacheDir ?? SourceCacheDir(meta.SourcePath);
            meta.CacheDir = dir;
            Directory.CreateDirectory(dir);

            meta.Spans.RemoveAll(s => s.StartFrame == span.StartFrame && s.EndFrame == span.EndFrame && s.Multiplier == span.Multiplier);
            meta.Spans.Add(span);
            meta.Spans.Sort((a, b) => a.StartFrame != b.StartFrame ? a.StartFrame.CompareTo(b.StartFrame) : a.Multiplier.CompareTo(b.Multiplier));
            meta.UpdatedAtUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);

            string metaPath = Path.Combine(dir, MetaFileName);
            File.WriteAllText(metaPath, JsonSerializer.Serialize(meta, JsonOptions), Encoding.UTF8);
            DateTime stamp = File.GetLastWriteTimeUtc(metaPath);
            Cache[metaPath] = (stamp, meta);
        }

        Changed?.Invoke();
    }

    public static IReadOnlyList<FrameSpan> CoveredSpans(string sourcePath, int multiplier)
    {
        SlowMoSourceMeta? meta = TryLoad(sourcePath);
        if (meta == null)
            return [];
        string dir = meta.CacheDir ?? SourceCacheDir(sourcePath);
        List<FrameSpan> spans = [];
        foreach (SlowMoSpanMeta s in meta.Spans)
        {
            if (s.Multiplier != multiplier)
                continue;
            string file = ResolveSpanFile(dir, s.File);
            if (File.Exists(file))
                spans.Add(new FrameSpan(s.StartFrame, s.EndFrame));
        }
        return DepthRanges.MergeSpans(spans);
    }

    public static void ClearSource(string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
            return;

        string dir = SourceCacheDir(sourcePath);
        string metaPath = Path.Combine(dir, MetaFileName);
        Cache.TryRemove(metaPath, out _);

        lock (WriteLock)
        {
            try
            {
                if (Directory.Exists(dir))
                    Directory.Delete(dir, recursive: true);
            }
            catch { }
        }

        Changed?.Invoke();
    }

    public static string ResolveSpanFile(string cacheDir, string file) =>
        Path.IsPathRooted(file) ? file : Path.Combine(cacheDir, file);

    private static bool IsSourceFingerprintValid(string sourcePath, SlowMoSourceMeta meta)
    {
        if (!File.Exists(sourcePath))
            return true;
        (long size, string mtime) = ReadFingerprint(sourcePath);
        if (meta.SourceSizeBytes > 0 && size > 0 && meta.SourceSizeBytes != size)
            return false;
        if (!string.IsNullOrEmpty(meta.SourceMtimeUtc) && !string.IsNullOrEmpty(mtime) &&
            !string.Equals(meta.SourceMtimeUtc, mtime, StringComparison.Ordinal))
            return false;
        return true;
    }

    private static (long Size, string MtimeUtc) ReadFingerprint(string path)
    {
        try
        {
            if (!File.Exists(path))
                return (0, string.Empty);
            var fi = new FileInfo(path);
            return (fi.Length, fi.LastWriteTimeUtc.ToString("O", CultureInfo.InvariantCulture));
        }
        catch
        {
            return (0, string.Empty);
        }
    }

    private static string Sanitize(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "media";
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
            sb.Append(char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_');
        string s = sb.ToString().Trim('_');
        if (s.Length > 32)
            s = s[..32];
        return s.Length == 0 ? "media" : s;
    }
}
