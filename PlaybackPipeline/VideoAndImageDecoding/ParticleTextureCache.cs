namespace SparkyEdit.PlaybackPipeline.VideoAndImageDecoding;

using SparkyEdit.PlaybackPipeline.SceneComposition;
using System;
using System.Collections.Generic;
using System.Runtime.Versioning;
using System.Threading;

/// <summary>
/// GPU pictures of the particle emitters (<see cref="ParticleRenderer"/> output uploaded as a texture on the decoder's device, so the renderer draws it through the same zero-copy path as a still image).
/// One texture per (settings, moment). A particle picture changes every frame, so only the last few are kept (the viewers and the export often ask for the same frame twice); a texture that is evicted is
/// not freed at once, the frame being drawn may still hold it: <see cref="BeginFrame"/> frees it. Same rule as <see cref="PrimitiveTextureCache"/>.
/// Dispose it BEFORE <see cref="VideoDecoderService"/>.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed unsafe class ParticleTextureCache : IDisposable
{
    private static readonly Lazy<ParticleTextureCache> LazyInstance = new(() => new ParticleTextureCache(), LazyThreadSafetyMode.ExecutionAndPublication);

    public static ParticleTextureCache Instance => LazyInstance.Value;

    public static void DisposeIfCreated()
    {
        if (LazyInstance.IsValueCreated)
            LazyInstance.Value.Dispose();
    }

    private const int MaxEntries = 6;

    private readonly record struct Key(string Json, long Microseconds);

    private sealed class Entry
    {
        public IntPtr Texture;
        public int Width;
        public int Height;
        public long LastUse;
    }

    private readonly object _gate = new();
    private readonly object _renderGate = new();   // the renderer reuses its buffers: one picture at a time
    private readonly Dictionary<Key, Entry> _entries = [];
    private readonly List<IntPtr> _retired = [];
    private long _tick;
    private bool _disposed;

    private ParticleTextureCache() { }

    /// <summary>The picture of the emitter in <paramref name="json"/> <paramref name="seconds"/> after its clip starts (BGRA texture, straight alpha).</summary>
    public bool TryGet(string json, double seconds, out IntPtr texture, out int width, out int height, out string? error)
    {
        texture = IntPtr.Zero;
        width = height = 0;
        error = null;

        Key key = new(json, (long)Math.Round(Math.Max(0.0, seconds) * 1_000_000.0));
        lock (_gate)
        {
            if (_disposed)
            {
                error = "The particle cache is disposed.";
                return false;
            }
            if (_entries.TryGetValue(key, out Entry? hit))
            {
                hit.LastUse = ++_tick;
                texture = hit.Texture;
                width = hit.Width;
                height = hit.Height;
                return true;
            }
        }

        ParticleSettings settings = ParticleSettings.FromJson(json);
        IntPtr created;
        int w, h;
        lock (_renderGate)
        {
            byte[] pixels = ParticleRenderer.Render(settings, seconds, out w, out h);
            fixed (byte* p = pixels)
            {
                IntPtr[] levels = [(IntPtr)p];
                int[] pitches = [w * 4];
                if (!VideoDecoderService.Instance.TryCreateTexture(w, h, levels, pitches, out created))
                {
                    error = VideoDecoderService.Instance.LastError ?? "The particle texture could not be created.";
                    return false;
                }
            }
        }

        lock (_gate)
        {
            if (_disposed)
            {
                VideoDecoderService.ReleaseTexture(created);
                error = "The particle cache is disposed.";
                return false;
            }
            if (_entries.TryGetValue(key, out Entry? other))   // another thread was faster
            {
                VideoDecoderService.ReleaseTexture(created);
                other.LastUse = ++_tick;
                texture = other.Texture;
                width = other.Width;
                height = other.Height;
                return true;
            }

            _entries[key] = new Entry { Texture = created, Width = w, Height = h, LastUse = ++_tick };
            while (_entries.Count > MaxEntries)
            {
                Key? oldest = null;
                long oldestUse = long.MaxValue;
                foreach (KeyValuePair<Key, Entry> pair in _entries)
                {
                    if (pair.Value.LastUse < oldestUse)
                    {
                        oldestUse = pair.Value.LastUse;
                        oldest = pair.Key;
                    }
                }
                if (oldest is not { } victim)
                    break;
                _retired.Add(_entries[victim].Texture);   // may be in the frame being built: freed by the next BeginFrame
                _entries.Remove(victim);
            }
        }

        texture = created;
        width = w;
        height = h;
        return true;
    }

    /// <summary>Call at the start of every frame (<c>LayerDecoder.DecodeScene</c> does): textures evicted meanwhile are free to go.</summary>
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
            if (_disposed)
                return;
            _disposed = true;
            foreach (Entry e in _entries.Values)
                free.Add(e.Texture);
            free.AddRange(_retired);
            _entries.Clear();
            _retired.Clear();
        }
        foreach (IntPtr t in free)
            VideoDecoderService.ReleaseTexture(t);
    }
}
