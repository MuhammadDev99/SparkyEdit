namespace SparkyEdit.RotoPanel;

using SparkyEdit.PlaybackPipeline.FrameScheduling;
using SparkyEdit.PlaybackPipeline.VideoAndImageDecoding;
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

/// <summary>
/// Persists per-clip soft alpha matte videos produced by MatAnyone-E under
/// <c>LocalApplicationData/SparkyEdit/Cache/RotoMattes/</c> so the playback pipeline can sample
/// pixel-accurate soft alpha directly on the GPU without modifying the <c>.sparky</c> schema.
/// </summary>
public static class RotoMatteStore
{
    public sealed record MatteEntry(string MattePath, double StartSec, double EndSec, double Fps, int Width, int Height);

    private static readonly object Gate = new();
    private static readonly string StoreDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SparkyEdit", "Cache", "RotoMattes");
    private static readonly string IndexPath = Path.Combine(StoreDir, "index.json");
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private static Dictionary<string, List<MatteEntry>>? _entries;

    private static Dictionary<string, List<MatteEntry>> LoadLocked()
    {
        if (_entries != null)
            return _entries;

        _entries = new Dictionary<string, List<MatteEntry>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (File.Exists(IndexPath))
            {
                string json = File.ReadAllText(IndexPath);
                var loaded = JsonSerializer.Deserialize<Dictionary<string, List<MatteEntry>>>(json, JsonOpts);
                if (loaded != null)
                {
                    foreach ((string k, List<MatteEntry> v) in loaded)
                        _entries[NormalizePath(k)] = v ?? [];
                }
            }
        }
        catch
        {
            // Ignore corrupt index and start fresh
        }
        return _entries;
    }

    private static void SaveLocked(Dictionary<string, List<MatteEntry>> entries)
    {
        Directory.CreateDirectory(StoreDir);
        string tmp = IndexPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(entries, JsonOpts));
        File.Move(tmp, IndexPath, overwrite: true);
    }

    private static string NormalizePath(string path)
    {
        try { return Path.GetFullPath(path); }
        catch { return path; }
    }

    public static string NewMattePath(string sourcePath, double startSec, double endSec)
    {
        Directory.CreateDirectory(StoreDir);
        string key = $"{NormalizePath(sourcePath)}|{startSec:F3}|{endSec:F3}";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        string hex = Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
        return Path.Combine(StoreDir, $"matte_{hex}.mp4");
    }

    public static void Register(string sourcePath, string mattePath, double startSec, double endSec, double fps, int width, int height)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || string.IsNullOrWhiteSpace(mattePath))
            return;

        string normSrc = NormalizePath(sourcePath);
        string normMatte = NormalizePath(mattePath);
        lock (Gate)
        {
            var entries = LoadLocked();
            if (!entries.TryGetValue(normSrc, out List<MatteEntry>? list))
            {
                list = [];
                entries[normSrc] = list;
            }
            list.RemoveAll(e => string.Equals(e.MattePath, normMatte, StringComparison.OrdinalIgnoreCase)
                || (Math.Abs(e.StartSec - startSec) < 0.05 && Math.Abs(e.EndSec - endSec) < 0.05));
            list.Add(new MatteEntry(normMatte, startSec, endSec, fps, width, height));
            SaveLocked(entries);
        }

        VideoDecoderService.Instance.ReleaseFile(normMatte);
    }

    public static bool HasMatte(string? sourcePath, double sourceSeconds)
        => TryGetMatteMedia(sourcePath, sourceSeconds, out _, out _);

    public static bool TryGetMatteMedia(string? sourcePath, double sourceSeconds, out string mattePath, out double matteSeconds)
    {
        mattePath = string.Empty;
        matteSeconds = 0.0;
        if (string.IsNullOrWhiteSpace(sourcePath) || sourceSeconds < -0.05)
            return false;

        string normSrc = NormalizePath(sourcePath);
        lock (Gate)
        {
            var entries = LoadLocked();
            if (!entries.TryGetValue(normSrc, out List<MatteEntry>? list) || list.Count == 0)
                return false;

            for (int i = list.Count - 1; i >= 0; i--)
            {
                MatteEntry e = list[i];
                if (sourceSeconds >= e.StartSec - 0.05 && sourceSeconds <= e.EndSec + 0.05 && File.Exists(e.MattePath))
                {
                    mattePath = e.MattePath;
                    matteSeconds = Math.Clamp(sourceSeconds - e.StartSec, 0.0, Math.Max(0.0, e.EndSec - e.StartSec));
                    return true;
                }
            }
        }
        return false;
    }
}
