namespace SparkyEdit.VocalIsolatorPanel;

using SparkyEdit.Features;
using SparkyEdit.TtsPanel;
using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

internal sealed class VocalIsolatorMeta
{
    [JsonPropertyName("version")]
    public int Version { get; init; } = 1;

    [JsonPropertyName("source_path")]
    public string SourcePath { get; init; } = string.Empty;

    [JsonPropertyName("source_size_bytes")]
    public long SourceSizeBytes { get; init; }

    [JsonPropertyName("source_mtime_utc")]
    public string SourceMtimeUtc { get; init; } = string.Empty;

    [JsonPropertyName("range_mode")]
    public string RangeMode { get; init; } = "whole";

    [JsonPropertyName("source_start_sec")]
    public double SourceStartSec { get; init; }

    [JsonPropertyName("duration_sec")]
    public double DurationSec { get; init; }

    [JsonPropertyName("chunk_seconds")]
    public double ChunkSeconds { get; init; } = 8.0;

    [JsonPropertyName("overlap_seconds")]
    public double OverlapSeconds { get; init; } = 2.0;

    [JsonPropertyName("model_id")]
    public string ModelId { get; init; } = "voice-isolator-v1";

    [JsonPropertyName("vocals_file")]
    public string VocalsFile { get; init; } = string.Empty;

    [JsonPropertyName("noise_file")]
    public string NoiseFile { get; init; } = string.Empty;

    [JsonPropertyName("output_duration_sec")]
    public double OutputDurationSec { get; init; }

    [JsonPropertyName("sample_rate")]
    public int SampleRate { get; init; }

    [JsonPropertyName("updated_at_utc")]
    public string UpdatedAtUtc { get; init; } = string.Empty;
}

internal sealed record CachedStems(string VocalsPath, string NoisePath, VocalIsolatorMeta Meta);

/// <summary>
/// Persists per-project cached vocals and noise WAV stems plus <c>meta.json</c> under
/// <c>&lt;project folder&gt;/VocalIsolator/&lt;stem_hash12&gt;</c>.
/// </summary>
internal static class VocalIsolatorStore
{
    private const string FolderName = "VocalIsolator";
    private const string MetaFileName = "meta.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly object WriteLock = new();

    public static string Folder => AiPanelUi.ProjectSubfolder(FolderName);

    public static event Action? Changed;

    public static bool IsGeneratedStemPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        try
        {
            string full = Path.GetFullPath(path);
            string folderPrefix = Path.GetFullPath(Folder).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            if (full.StartsWith(folderPrefix, StringComparison.OrdinalIgnoreCase))
                return true;

            string? dir = Path.GetDirectoryName(full);
            string? parent = dir != null ? Path.GetDirectoryName(dir) : null;
            if (dir != null
                && parent != null
                && string.Equals(Path.GetFileName(parent), FolderName, StringComparison.OrdinalIgnoreCase)
                && string.Equals(Path.GetExtension(full), ".wav", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        catch { }

        return false;
    }

    public static string CacheDirFor(string sourcePath, bool wholeSource, double startSec, double durSec)
    {
        string normalizedPath = Path.GetFullPath(sourcePath).Trim().Replace('\\', '/').ToLowerInvariant();
        string rangeMode = wholeSource ? "whole" : "clip";
        string keyPayload = wholeSource
            ? $"{normalizedPath}|{rangeMode}"
            : string.Create(CultureInfo.InvariantCulture, $"{normalizedPath}|{rangeMode}|{startSec:F3}|{durSec:F3}");

        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(keyPayload));
        string hash12 = Convert.ToHexString(digest, 0, 6).ToLowerInvariant();
        string stem = SparkyPaths.SanitizeName(Path.GetFileNameWithoutExtension(sourcePath));
        if (string.IsNullOrWhiteSpace(stem))
            stem = "Audio";
        if (stem.Length > 40)
            stem = stem[..40].Trim();

        return Path.Combine(Folder, $"{stem}_{hash12}");
    }

    public static CachedStems? TryGetValid(
        string sourcePath,
        bool wholeSource,
        double startSec,
        double durSec,
        double chunkSeconds)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            return null;

        string cacheDir = CacheDirFor(sourcePath, wholeSource, startSec, durSec);
        string metaPath = Path.Combine(cacheDir, MetaFileName);
        if (!File.Exists(metaPath))
            return null;

        VocalIsolatorMeta? meta;
        try
        {
            meta = JsonSerializer.Deserialize<VocalIsolatorMeta>(File.ReadAllText(metaPath, Encoding.UTF8));
        }
        catch
        {
            return null;
        }

        if (meta == null || meta.Version != 1)
            return null;

        var srcInfo = new FileInfo(sourcePath);
        string currentMtime = srcInfo.LastWriteTimeUtc.ToString("o", CultureInfo.InvariantCulture);
        if (meta.SourceSizeBytes != srcInfo.Length || !string.Equals(meta.SourceMtimeUtc, currentMtime, StringComparison.Ordinal))
            return null;

        if (Math.Abs(meta.ChunkSeconds - chunkSeconds) >= 0.01)
            return null;

        string expectedMode = wholeSource ? "whole" : "clip";
        if (!string.Equals(meta.RangeMode, expectedMode, StringComparison.Ordinal))
            return null;
        if (!wholeSource && (Math.Abs(meta.SourceStartSec - startSec) >= 0.002 || Math.Abs(meta.DurationSec - durSec) >= 0.002))
            return null;

        if (string.IsNullOrWhiteSpace(meta.VocalsFile) || string.IsNullOrWhiteSpace(meta.NoiseFile))
            return null;

        string vocalsPath = Path.Combine(cacheDir, meta.VocalsFile);
        string noisePath = Path.Combine(cacheDir, meta.NoiseFile);
        if (!IsValidWavFile(vocalsPath) || !IsValidWavFile(noisePath))
            return null;

        return new CachedStems(vocalsPath, noisePath, meta);
    }

    public static (string VocalsPath, string NoisePath) PrepareOutputPaths(
        string cacheDir,
        string displayName,
        bool wholeSource,
        double startSec,
        double durSec,
        bool avoidExistingPaths,
        Func<string, bool> isPathInUse)
    {
        Directory.CreateDirectory(cacheDir);

        string rawBase = Path.GetFileNameWithoutExtension(displayName);
        if (string.IsNullOrWhiteSpace(rawBase))
            rawBase = displayName;
        string safeBase = SparkyPaths.SanitizeName(rawBase);
        if (string.IsNullOrWhiteSpace(safeBase))
            safeBase = "Audio";
        if (safeBase.Length > 48)
            safeBase = safeBase[..48].Trim();

        string rangeTag = wholeSource
            ? string.Empty
            : string.Create(CultureInfo.InvariantCulture, $" [{startSec:0.0}s-{startSec + durSec:0.0}s]");

        for (int n = 1; n < 10_000; n++)
        {
            string suffix = n == 1 ? string.Empty : $" ({n})";
            string vocalsName = SparkyPaths.SanitizeName($"{safeBase}{rangeTag} - Vocals{suffix}") + ".wav";
            string noiseName = SparkyPaths.SanitizeName($"{safeBase}{rangeTag} - Noise{suffix}") + ".wav";
            string vocalsPath = Path.Combine(cacheDir, vocalsName);
            string noisePath = Path.Combine(cacheDir, noiseName);

            bool busy = isPathInUse(vocalsPath) || isPathInUse(noisePath) || IsFileLocked(vocalsPath) || IsFileLocked(noisePath);
            bool existsConflict = avoidExistingPaths && (File.Exists(vocalsPath) || File.Exists(noisePath));
            if (!busy && !existsConflict)
                return (vocalsPath, noisePath);
        }

        string fallbackId = Guid.NewGuid().ToString("N")[..6];
        return (
            Path.Combine(cacheDir, $"{safeBase} - Vocals {fallbackId}.wav"),
            Path.Combine(cacheDir, $"{safeBase} - Noise {fallbackId}.wav"));
    }

    public static VocalIsolatorMeta BuildMeta(
        string sourcePath,
        bool wholeSource,
        double startSec,
        double durSec,
        double chunkSeconds,
        double overlapSeconds,
        string vocalsPath,
        string noisePath,
        double outputDurationSec,
        int sampleRate)
    {
        var info = new FileInfo(sourcePath);
        return new VocalIsolatorMeta
        {
            Version = 1,
            SourcePath = sourcePath,
            SourceSizeBytes = info.Length,
            SourceMtimeUtc = info.LastWriteTimeUtc.ToString("o", CultureInfo.InvariantCulture),
            RangeMode = wholeSource ? "whole" : "clip",
            SourceStartSec = wholeSource ? 0.0 : startSec,
            DurationSec = wholeSource ? 0.0 : durSec,
            ChunkSeconds = chunkSeconds,
            OverlapSeconds = overlapSeconds,
            ModelId = "voice-isolator-v1",
            VocalsFile = Path.GetFileName(vocalsPath),
            NoiseFile = Path.GetFileName(noisePath),
            OutputDurationSec = outputDurationSec,
            SampleRate = sampleRate,
            UpdatedAtUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
        };
    }

    public static void Save(string cacheDir, VocalIsolatorMeta meta)
    {
        lock (WriteLock)
        {
            Directory.CreateDirectory(cacheDir);
            string metaPath = Path.Combine(cacheDir, MetaFileName);
            string tmp = Path.Combine(cacheDir, $".partial-{Guid.NewGuid():N}.json");
            try
            {
                File.WriteAllText(tmp, JsonSerializer.Serialize(meta, JsonOptions), Encoding.UTF8);
                File.Move(tmp, metaPath, overwrite: true);
            }
            finally
            {
                if (File.Exists(tmp))
                {
                    try { File.Delete(tmp); } catch { }
                }
            }
        }

        Changed?.Invoke();
    }

    public static void Clear(string cacheDir)
    {
        lock (WriteLock)
        {
            if (!Directory.Exists(cacheDir))
                return;

            string metaPath = Path.Combine(cacheDir, MetaFileName);
            if (File.Exists(metaPath))
            {
                try { File.Delete(metaPath); } catch { }
            }

            foreach (string wav in Directory.GetFiles(cacheDir, "*.wav"))
            {
                try { File.Delete(wav); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }

            try
            {
                if (Directory.GetFileSystemEntries(cacheDir).Length == 0)
                    Directory.Delete(cacheDir, recursive: false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        Changed?.Invoke();
    }

    private static bool IsValidWavFile(string path)
    {
        try
        {
            return File.Exists(path) && new FileInfo(path).Length > 44;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsFileLocked(string path)
    {
        if (!File.Exists(path))
            return false;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }
}
