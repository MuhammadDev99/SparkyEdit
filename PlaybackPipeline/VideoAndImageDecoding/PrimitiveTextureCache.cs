namespace SparkyEdit.PlaybackPipeline.VideoAndImageDecoding;

using SparkyEdit.AssetPanel;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.Versioning;
using System.Threading;
using SparkyEdit.PlaybackPipeline.SceneComposition;

/// <summary>
/// GPU pictures of the built-in 3D objects and imported glTF models (<see cref="PrimitiveRasterizer"/> / <see cref="ModelRasterizer"/> output uploaded as a texture on the decoder's device, so the renderer
/// draws them through the same zero-copy path as a still image). One texture per (shape, rotation rounded to a quarter degree).
/// A texture that is evicted is not freed at once: the frame being drawn may still hold it, so <see cref="BeginFrame"/> frees it. Same rule as
/// <see cref="ImageTextureService"/>. A miss renders on the calling (draw) thread, a few milliseconds.
/// Dispose it BEFORE <see cref="VideoDecoderService"/>.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed unsafe class PrimitiveTextureCache : IDisposable
{
    private static readonly Lazy<PrimitiveTextureCache> LazyInstance = new(() => new PrimitiveTextureCache(), LazyThreadSafetyMode.ExecutionAndPublication);

    public static PrimitiveTextureCache Instance => LazyInstance.Value;

    public static void DisposeIfCreated()
    {
        if (LazyInstance.IsValueCreated)
            LazyInstance.Value.Dispose();
    }

    private const int MaxEntries = 48;

    private readonly record struct Key(PrimitiveShape Shape, string? Model, ModelTextureFilter Filter, int X, int Y, int Z, bool Perspective, int FovTenths);

    private sealed class Entry
    {
        public IntPtr Texture;
        public long LastUse;
    }

    private readonly object _gate = new();
    private readonly Dictionary<Key, Entry> _entries = [];
    private readonly List<IntPtr> _retired = [];
    private long _tick;
    private bool _disposed;

    private PrimitiveTextureCache() { }

    /// <summary>The picture (BGRA texture, straight alpha, <paramref name="size"/> x <paramref name="size"/>) of the shape at this rotation (degrees).</summary>
    public bool TryGet(PrimitiveShape shape, Vector3 rotation, bool perspective, out IntPtr texture, out int size, out string? error)
        => TryGetCore(shape, null, ModelTextureFilter.Smooth, rotation, perspective, out texture, out size, out error);

    /// <summary>The picture of the glTF model in <paramref name="modelPath"/> (see <see cref="ModelImporter.ResolvePath"/>) at this rotation (degrees), textures sampled as <paramref name="filter"/>. False with an error when the model cannot be read.</summary>
    public bool TryGetModel(string modelPath, ModelTextureFilter filter, Vector3 rotation, bool perspective, out IntPtr texture, out int size, out string? error)
        => TryGetCore(PrimitiveShape.Cube, modelPath, filter, rotation, perspective, out texture, out size, out error);

    private bool TryGetCore(PrimitiveShape shape, string? modelPath, ModelTextureFilter filter, Vector3 rotation, bool perspective, out IntPtr texture, out int size, out string? error)
    {
        size = PrimitiveRasterizer.Size;
        error = null;
        texture = IntPtr.Zero;

        Key key = new(shape, modelPath == null ? null : System.IO.Path.GetFullPath(modelPath), modelPath == null ? ModelTextureFilter.Smooth : filter, Quantize(rotation.X), Quantize(rotation.Y), Quantize(rotation.Z), perspective, perspective ? (int)Math.Round(SceneProjection.FieldOfViewDegrees * 10) : 0);
        lock (_gate)
        {
            if (_disposed)
            {
                error = "The primitive cache is disposed.";
                return false;
            }
            if (_entries.TryGetValue(key, out Entry? hit))
            {
                hit.LastUse = ++_tick;
                texture = hit.Texture;
                return true;
            }
        }

        Vector3 snapped = new(key.X / 4f, key.Y / 4f, key.Z / 4f);
        byte[] pixels;
        if (modelPath != null)
        {
            ModelData? model = ModelImporter.TryLoad(modelPath, out string? loadError);
            if (model == null)
            {
                error = loadError ?? "The 3D model could not be read.";
                return false;
            }
            pixels = ModelRasterizer.Render(model, snapped, PrimitiveRasterizer.Size, perspective, filter);
        }
        else
        {
            pixels = PrimitiveRasterizer.Render(shape, snapped, PrimitiveRasterizer.Size, perspective);
        }

        IntPtr created;
        fixed (byte* p = pixels)
        {
            IntPtr[] levels = [(IntPtr)p];
            int[] pitches = [PrimitiveRasterizer.Size * 4];
            if (!VideoDecoderService.Instance.TryCreateTexture(PrimitiveRasterizer.Size, PrimitiveRasterizer.Size, levels, pitches, out created))
            {
                error = VideoDecoderService.Instance.LastError ?? "The 3D object texture could not be created.";
                return false;
            }
        }

        lock (_gate)
        {
            if (_disposed)
            {
                VideoDecoderService.ReleaseTexture(created);
                error = "The primitive cache is disposed.";
                return false;
            }
            if (_entries.TryGetValue(key, out Entry? other))   // another thread was faster
            {
                VideoDecoderService.ReleaseTexture(created);
                other.LastUse = ++_tick;
                texture = other.Texture;
                return true;
            }

            _entries[key] = new Entry { Texture = created, LastUse = ++_tick };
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
        return true;
    }

    /// <summary>Call at the start of every frame (<see cref="Preview.LayerDecoder.DecodeScene"/> does): textures evicted meanwhile are free to go.</summary>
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

    private static int Quantize(float degrees) => (int)MathF.Round(degrees * 4f);
}
