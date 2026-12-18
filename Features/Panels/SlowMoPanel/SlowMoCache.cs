namespace SparkyEdit.SlowMoPanel;

using SparkyEdit.Features;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

/// <summary>
/// Fast read-only lookup for AI-interpolated video spans used during Speed Ramp playback and export.
/// </summary>
public static class SlowMoCache
{
    private sealed record CachedSpan(double StartSec, double EndSec, int Multiplier, string FilePath);

    private static readonly object Gate = new();
    private static readonly Dictionary<string, CachedSpan[]> Index = new(StringComparer.OrdinalIgnoreCase);
    private static int _version;

    static SlowMoCache()
    {
        SlowMoStore.Changed += Invalidate;
        SparkyContext.ActiveProjectChanged += Invalidate;
    }

    /// <summary>Raised (any thread) when cached interpolated spans are added or cleared.</summary>
    public static event Action? Changed;

    /// <summary>Increments whenever cached spans change, so the viewer invalidates its frame signature.</summary>
    public static int Version => Volatile.Read(ref _version);

    internal static void NotifyChanged() => Invalidate();

    private static void Invalidate()
    {
        lock (Gate)
            Index.Clear();
        Interlocked.Increment(ref _version);
        Changed?.Invoke();
    }

    /// <summary>
    /// Looks up a cached AI-interpolated MP4 covering <paramref name="sourceSeconds"/> of <paramref name="sourcePath"/>.
    /// Returns <c>true</c> with the MP4 path and local timestamp (<c>sourceSeconds - span.StartSec</c>) when found.
    /// </summary>
    public static bool TryGetInterpolatedMedia(string? sourcePath, double sourceSeconds, out string mediaPath, out double localSeconds)
    {
        mediaPath = string.Empty;
        localSeconds = 0.0;
        if (string.IsNullOrWhiteSpace(sourcePath) || !double.IsFinite(sourceSeconds) || sourceSeconds < 0.0)
            return false;

        string key = SlowMoStore.NormalizePath(sourcePath);
        CachedSpan[] spans;
        lock (Gate)
        {
            if (!Index.TryGetValue(key, out spans!))
            {
                spans = LoadSpansForSource(sourcePath);
                Index[key] = spans;
            }
        }

        if (spans.Length == 0)
            return false;

        CachedSpan? best = null;
        for (int i = 0; i < spans.Length; i++)
        {
            CachedSpan s = spans[i];
            if (sourceSeconds < s.StartSec - 1e-4 || sourceSeconds > s.EndSec + 1e-4)
                continue;
            if (!File.Exists(s.FilePath))
                continue;
            if (best == null || s.Multiplier > best.Multiplier)
                best = s;
        }

        if (best == null)
            return false;

        mediaPath = best.FilePath;
        localSeconds = Math.Clamp(sourceSeconds - best.StartSec, 0.0, Math.Max(0.0, best.EndSec - best.StartSec));
        return true;
    }

    /// <summary>Registers an in-memory span entry directly (primarily for unit/self-tests).</summary>
    internal static void SetTestEntries(string sourcePath, params (double StartSec, double EndSec, int Multiplier, string FilePath)[] entries)
    {
        string key = SlowMoStore.NormalizePath(sourcePath);
        var arr = new CachedSpan[entries.Length];
        for (int i = 0; i < entries.Length; i++)
            arr[i] = new CachedSpan(entries[i].StartSec, entries[i].EndSec, entries[i].Multiplier, entries[i].FilePath);
        lock (Gate)
            Index[key] = arr;
        Interlocked.Increment(ref _version);
        Changed?.Invoke();
    }

    private static CachedSpan[] LoadSpansForSource(string sourcePath)
    {
        SlowMoSourceMeta? meta = SlowMoStore.TryLoad(sourcePath);
        if (meta == null || meta.Spans.Count == 0)
            return [];

        string dir = meta.CacheDir ?? SlowMoStore.SourceCacheDir(sourcePath);
        List<CachedSpan> list = new(meta.Spans.Count);
        foreach (SlowMoSpanMeta s in meta.Spans)
        {
            string full = SlowMoStore.ResolveSpanFile(dir, s.File);
            if (File.Exists(full))
                list.Add(new CachedSpan(s.StartSec, s.EndSec, s.Multiplier, full));
        }
        return [.. list];
    }
}
