namespace SparkyEdit.PlaybackPipeline.VideoAndImageDecoding;

using SparkyEdit.PlaybackPipeline.FrameScheduling;
using SparkyEdit.PlaybackPipeline.GpuRendering;
using System;
using System.Collections.Generic;
using System.Runtime.Versioning;
using System.Threading;

/// <summary>
/// GPU pictures of project clips: the isolated timeline of a project drawn off screen at its own resolution (<see cref="LayerDecoder.RenderProjectPicture"/>), read back and
/// uploaded as a texture, so the renderer draws it through the same path as a still image. One texture per (project, signature of its frame): the signature covers the moment and
/// everything that decides the picture, so a frame that is asked for twice (the viewers and the export often do) is drawn once, and any edit inside the project makes a new picture.
/// Only the last few are kept; an evicted texture is freed by <see cref="BeginFrame"/>, not at once (the frame being drawn may still hold it). Same rule as <see cref="ParticleTextureCache"/>.
/// Dispose it BEFORE <see cref="VideoDecoderService"/>.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed unsafe class ProjectTextureCache : IDisposable
{
    private static readonly Lazy<ProjectTextureCache> LazyInstance = new(() => new ProjectTextureCache(), LazyThreadSafetyMode.ExecutionAndPublication);

    public static ProjectTextureCache Instance => LazyInstance.Value;

    public static void DisposeIfCreated()
    {
        if (LazyInstance.IsValueCreated)
            LazyInstance.Value.Dispose();
    }

    private const int MaxEntries = 8;

    private readonly record struct Key(int AssetId, int Signature);

    private sealed class Entry
    {
        public IntPtr Texture;
        public int Width;
        public int Height;
        public long LastUse;
    }

    private readonly object _gate = new();
    private readonly Dictionary<Key, Entry> _entries = [];
    private readonly List<IntPtr> _retired = [];
    private byte[]? _pixels;   // reused by every picture: drawing happens on the render thread, one at a time
    private long _tick;
    private bool _disposed;

    private ProjectTextureCache() { }

    /// <summary>
    /// Render thread. The picture of the project at the moment <paramref name="plan"/> describes (BGRA texture, opaque). Drawn now when it is not cached. The texture stays valid until the
    /// frame after the one that asked for it (see <see cref="BeginFrame"/>).
    /// </summary>
    public bool TryGet(DiligentRenderer renderer, ProjectPlan plan, out IntPtr texture, out int width, out int height, out string? error)
    {
        texture = IntPtr.Zero;
        width = height = 0;
        error = null;

        Key key = new(plan.AssetId, plan.Signature);
        lock (_gate)
        {
            if (_disposed)
            {
                error = "The project cache is disposed.";
                return false;
            }
            if (plan.Cacheable && _entries.TryGetValue(key, out Entry? hit))
            {
                hit.LastUse = ++_tick;
                texture = hit.Texture;
                width = hit.Width;
                height = hit.Height;
                return true;
            }
        }

        // (the projects inside this one are drawn first, by the same call: the picture is made from the inside out)
        IntPtr created;
        int w, h;
        if (RenderBackend.UsesRendererTextures && LayerDecoder.TryRenderProjectTextureGpu(renderer, plan, out created, out w, out h, out _))
        {
            // GPU-to-GPU copy succeeded: zero CPU readback, zero alpha loop, zero re-upload.
        }
        else
        {
            if (!LayerDecoder.RenderProjectPicture(renderer, plan, ref _pixels, out w, out h, out error))
                return false;

            fixed (byte* p = _pixels)
            {
                IntPtr[] levels = [(IntPtr)p];
                int[] pitches = [w * 4];
                if (!VideoDecoderService.Instance.TryCreateTexture(w, h, levels, pitches, out created))
                {
                    error = VideoDecoderService.Instance.LastError ?? "The project's texture could not be created.";
                    return false;
                }
            }
        }

        lock (_gate)
        {
            if (_disposed)
            {
                VideoDecoderService.ReleaseTexture(created);
                error = "The project cache is disposed.";
                return false;
            }

            if (!plan.Cacheable)
            {
                // Not reusable: the texture is only for this frame
                _retired.Add(created);
            }
            else
            {
                if (_entries.TryGetValue(key, out Entry? old))
                {
                    _retired.Add(old.Texture);
                    _entries.Remove(key);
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
        }

        texture = created;
        width = w;
        height = h;
        return true;
    }

    /// <summary>Call at the start of every outer frame (<c>LayerDecoder.DecodeScene</c> does): textures evicted meanwhile are free to go.</summary>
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

    /// <summary>Forgets every picture of this project (it was deleted or its timeline was replaced).</summary>
    public void Forget(int assetId)
    {
        lock (_gate)
        {
            var gone = new List<Key>();
            foreach (Key k in _entries.Keys)
                if (k.AssetId == assetId)
                    gone.Add(k);
            foreach (Key k in gone)
            {
                _retired.Add(_entries[k].Texture);
                _entries.Remove(k);
            }
        }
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
