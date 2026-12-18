namespace SparkyEdit.PlaybackPipeline.VideoAndImageDecoding;

using Newtonsoft.Json.Linq;
using SparkyEdit.AssetPanel;
using System;
using System.Collections.Generic;
using System.Runtime.Versioning;
using System.Threading;

/// <summary>
/// GPU texture cache for <see cref="CustomAsset"/> frames rendered by <see cref="CustomClipHost"/>.
/// Mirrors <see cref="ParticleTextureCache"/> so custom clips flow through the zero-copy Diligent pipeline.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed unsafe class CustomTextureCache : IDisposable
{
    private static readonly Lazy<CustomTextureCache> LazyInstance = new(() => new CustomTextureCache(), LazyThreadSafetyMode.ExecutionAndPublication);
    public static CustomTextureCache Instance => LazyInstance.Value;

    public static void DisposeIfCreated()
    {
        if (LazyInstance.IsValueCreated)
            LazyInstance.Value.Dispose();
    }

    private const int MaxEntries = 8;

    private readonly record struct Key(int OwnerId, string ManifestPath, int Frame, int Width, int Height, string ParamsKey);

    private sealed class Entry
    {
        public IntPtr Texture;
        public int Width;
        public int Height;
        public bool HasAlpha;
        public long LastUse;
    }

    private readonly object _gate = new();
    private readonly Dictionary<Key, Entry> _entries = [];
    private readonly List<IntPtr> _retired = [];
    private long _tick;
    private bool _disposed;

    private CustomTextureCache() { }

    public bool TryGet(int ownerId, CustomManifest manifest, int frame, double time, double fps, int width, int height, JObject? paramsObj, CustomCameraPose? camera, out IntPtr texture, out int outW, out int outH, out bool hasAlpha, out string? error)
    {
        texture = IntPtr.Zero;
        outW = outH = 0;
        hasAlpha = true;
        error = null;

        string pKey = (paramsObj ?? new JObject()).ToString(Newtonsoft.Json.Formatting.None) + (camera != null ? "|cam:" + camera.Key : "");
        var key = new Key(ownerId, manifest.ManifestPath, frame, width, height, pKey);

        lock (_gate)
        {
            if (_disposed)
            {
                error = "CustomTextureCache is disposed.";
                return false;
            }
            if (_entries.TryGetValue(key, out Entry? hit))
            {
                hit.LastUse = ++_tick;
                texture = hit.Texture;
                outW = hit.Width;
                outH = hit.Height;
                hasAlpha = hit.HasAlpha;
                return true;
            }
        }

        CustomFrameResult res = CustomClipHost.Instance.RenderFrame(ownerId, manifest, frame, time, fps, width, height, paramsObj, camera: camera);
        if (res.Bgra == null)
        {
            error = res.Error ?? "Custom clip produced no frame.";
            return false;
        }

        IntPtr created;
        fixed (byte* p = res.Bgra)
        {
            IntPtr[] levels = [(IntPtr)p];
            int[] pitches = [res.Width * 4];
            if (!VideoDecoderService.Instance.TryCreateTexture(res.Width, res.Height, levels, pitches, out created))
            {
                error = VideoDecoderService.Instance.LastError ?? "Could not upload custom clip texture.";
                return false;
            }
        }

        lock (_gate)
        {
            if (_disposed)
            {
                VideoDecoderService.ReleaseTexture(created);
                error = "CustomTextureCache is disposed.";
                return false;
            }
            if (_entries.TryGetValue(key, out Entry? other))
            {
                VideoDecoderService.ReleaseTexture(created);
                other.LastUse = ++_tick;
                texture = other.Texture;
                outW = other.Width;
                outH = other.Height;
                hasAlpha = other.HasAlpha;
                return true;
            }

            _entries[key] = new Entry { Texture = created, Width = res.Width, Height = res.Height, HasAlpha = res.HasAlpha, LastUse = ++_tick };
            while (_entries.Count > MaxEntries)
            {
                Key? oldest = null;
                long oldestUse = long.MaxValue;
                foreach (var pair in _entries)
                {
                    if (pair.Value.LastUse < oldestUse)
                    {
                        oldestUse = pair.Value.LastUse;
                        oldest = pair.Key;
                    }
                }
                if (oldest is not { } victim) break;
                _retired.Add(_entries[victim].Texture);
                _entries.Remove(victim);
            }
        }

        texture = created;
        outW = res.Width;
        outH = res.Height;
        hasAlpha = res.HasAlpha;
        return true;
    }

    public void Invalidate(string manifestPath)
    {
        lock (_gate)
        {
            var keys = new List<Key>();
            foreach (var kv in _entries)
            {
                if (string.Equals(kv.Key.ManifestPath, manifestPath, StringComparison.OrdinalIgnoreCase))
                {
                    _retired.Add(kv.Value.Texture);
                    keys.Add(kv.Key);
                }
            }
            foreach (Key k in keys) _entries.Remove(k);
        }
    }

    public void BeginFrame()
    {
        IntPtr[]? free = null;
        lock (_gate)
        {
            if (_retired.Count > 0)
            {
                free = [.. _retired];
                _retired.Clear();
            }
        }
        if (free != null)
            foreach (IntPtr t in free)
                VideoDecoderService.ReleaseTexture(t);
    }

    public void Dispose()
    {
        List<IntPtr> free = [];
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (Entry e in _entries.Values) free.Add(e.Texture);
            free.AddRange(_retired);
            _entries.Clear();
            _retired.Clear();
        }
        foreach (IntPtr t in free)
            VideoDecoderService.ReleaseTexture(t);
    }
}
