namespace SparkyEdit.PlaybackPipeline.VideoAndImageDecoding;

using SkiaSharp;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;

public enum ImageState
{
    /// <summary>The texture is on the GPU and can be drawn.</summary>
    Ready,
    /// <summary>Being decoded in the background. <see cref="ImageTextureService.ImageReady"/> fires when it is done.</summary>
    Loading,
    /// <summary>Cannot be shown (<see cref="ImageTextureService.LastError"/> says why). Retried when the file changes or after <see cref="ImageTextureService.ForgetFailures"/>.</summary>
    Failed,
}

/// <summary>A still image on the GPU. BORROWED from <see cref="ImageTextureService"/>: draw it in the same frame, never keep or Release it.</summary>
public readonly record struct ImageTexture(IntPtr Texture, int Width, int Height, bool HasAlpha);

/// <summary>
/// The application's one door for still images (PNG, JPEG, WebP, BMP, GIF first frame...). The sibling of <see cref="VideoDecoderService"/>,
/// but an image is decoded ONCE and reused, so this is a cache, not a decoder:
/// <code>
/// ImageState s = ImageTextureService.Instance.TryGet(path, out ImageTexture t);   // never blocks
/// if (s == ImageState.Ready) DrawOnQuad(t.Texture);
/// </code>
/// How it works
/// - TryGet NEVER decodes and never waits: a miss queues the file for two background threads and returns <see cref="ImageState.Loading"/>.
///   <see cref="ImageReady"/> fires (on a worker thread) when a picture is ready, so the viewer can draw again. <see cref="Prefetch"/> warms the cache.
/// - A worker decodes with Skia (sRGB, EXIF orientation applied, oversize images shrunk), builds the mip chain, and creates the texture
///   on the decoder's own D3D11 device (<see cref="VideoDecoderService.TryCreateTexture"/>). That needs no device context and no lock, so the draw
///   thread is never held up. The render path only looks the texture up.
/// - Memory is bounded by <see cref="ByteBudget"/> (least recently used first; anything drawn in the last second is kept). An evicted, replaced
///   or released texture is NOT freed at once: it is retired and freed by <see cref="BeginFrame"/>, i.e. after the frame that may still hold it was drawn.
/// - An edited file is noticed (length + write time, checked at most once a second) and reloaded.
/// - Dispose it BEFORE <see cref="VideoDecoderService"/>.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed unsafe class ImageTextureService : IDisposable
{
    // ---------------------------------------------------------------- singleton

    private static readonly Lazy<ImageTextureService> LazyInstance = new(() => new ImageTextureService(), LazyThreadSafetyMode.ExecutionAndPublication);

    public static ImageTextureService Instance => LazyInstance.Value;

    /// <summary>Disposes the service if it was ever created (for shutdown, so it is not created just to be disposed).</summary>
    public static void DisposeIfCreated()
    {
        if (LazyInstance.IsValueCreated)
            LazyInstance.Value.Dispose();
    }

    // ---------------------------------------------------------------- settings

    /// <summary>Most GPU memory the cached textures may use (default 512 MB). A soft limit: textures drawn in the last second are never evicted.</summary>
    public long ByteBudget { get; set; } = 512L << 20;

    /// <summary>Longest side of a texture; bigger images are shrunk while decoding (default 8192, never above the GPU's 16384).</summary>
    public int MaxDimension { get; set; } = 8192;

    /// <summary>Images with more pixels than this are refused (default 200 million) so a corrupt or hostile header cannot exhaust memory.</summary>
    public long MaxSourcePixels { get; set; } = 200_000_000;

    /// <summary>Build a mip chain (+33% memory) so images shown smaller than their size do not shimmer. Needs a sampler that uses mips.</summary>
    public bool GenerateMips { get; set; } = true;

    /// <summary>
    /// Premultiplied alpha (default) or straight. TEST this against SceneRenderer's blend state with a semi-transparent PNG: premultiplied needs
    /// ONE / INV_SRC_ALPHA blending, straight needs SRC_ALPHA / INV_SRC_ALPHA. Premultiplied is also the correct one for filtering and mips.
    /// Only affects images decoded after it changed.
    /// </summary>
    public bool PremultiplyAlpha { get; set; } = false; // SceneRenderer blends with SRC_ALPHA / INV_SRC_ALPHA and its shader outputs the texture's RGB as is: it needs STRAIGHT alpha

    /// <summary>Raised on a worker thread after an image became <see cref="ImageState.Ready"/> or <see cref="ImageState.Failed"/>. Argument: the path given to TryGet / Prefetch.</summary>
    public event Action<string>? ImageReady;

    // ---------------------------------------------------------------- state

    private sealed class Entry
    {
        public required string Path { get; init; }
        public ImageState State;
        public IntPtr Texture;
        public int Width, Height;
        public bool HasAlpha;
        public long Bytes;
        public string? Error;
        public long FileLength;
        public DateTime FileWriteUtc;
        public long LastUseMs;
        public long NextStatMs;
    }

    private sealed record Job(string Key, Entry Entry);

    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<IntPtr> _retired = [];
    private readonly Stack<Job> _queue = new();          // newest first: while scrubbing, the latest request matters most
    private readonly SemaphoreSlim _work = new(0);
    private readonly Thread[] _workers;
    private long _totalBytes;
    private bool _disposed;
    private string? _lastError;

    private ImageTextureService()
    {
        _workers = new Thread[2];
        for (int i = 0; i < _workers.Length; i++)
        {
            _workers[i] = new Thread(WorkerLoop) { IsBackground = true, Name = "SparkyEdit image decoder " + (i + 1) };
            _workers[i].Start();
        }
    }

    /// <summary>Why the last call that returned <see cref="ImageState.Failed"/> failed.</summary>
    public string? LastError
    {
        get { lock (_gate) return _lastError; }
    }

    /// <summary>GPU bytes of all cached textures (including mips).</summary>
    public long CachedBytes
    {
        get { lock (_gate) return _totalBytes; }
    }

    /// <summary>Number of images cached or loading.</summary>
    public int Count
    {
        get { lock (_gate) return _entries.Count; }
    }

    // ---------------------------------------------------------------- API

    /// <summary>
    /// The texture of the image, if it is ready. Never decodes and never waits. First sight of a file queues it and returns
    /// <see cref="ImageState.Loading"/>; draw again when <see cref="ImageReady"/> fires.
    /// </summary>
    public ImageState TryGet(string path, out ImageTexture texture)
    {
        texture = default;
        if (string.IsNullOrWhiteSpace(path))
            return SetFailed("No image path.");

        string key = KeyOf(path);
        long now = Environment.TickCount64;

        lock (_gate)
        {
            if (_disposed)
                return SetFailed("The image service is disposed.");

            if (_entries.TryGetValue(key, out Entry? entry))
            {
                // an edited (or newly appeared) file must show its new pixels: look at the file at most once a second
                if (entry.State != ImageState.Loading && now >= entry.NextStatMs)
                {
                    entry.NextStatMs = now + 1000;
                    if (FileChanged(path, entry))
                    {
                        Remove(key, entry);
                        entry = null;
                    }
                }
            }

            if (entry == null)
            {
                Enqueue(key, path);
                return ImageState.Loading;
            }

            entry.LastUseMs = now;
            switch (entry.State)
            {
                case ImageState.Ready:
                    texture = new ImageTexture(entry.Texture, entry.Width, entry.Height, entry.HasAlpha);
                    return ImageState.Ready;
                case ImageState.Failed:
                    _lastError = entry.Error;
                    return ImageState.Failed;
                default:
                    return ImageState.Loading;
            }
        }
    }

    /// <summary>Starts loading the image if it is not cached yet (e.g. when a clip is added), so it is ready when it is first drawn.</summary>
    public void Prefetch(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        string key = KeyOf(path);
        lock (_gate)
        {
            if (!_disposed && !_entries.ContainsKey(key))
                Enqueue(key, path);
        }
    }

    /// <summary>
    /// Call once at the start of every frame, before the layers are decoded (<see cref="Preview.LayerDecoder.DecodeScene"/> does). The previous
    /// frame has been drawn by then, so textures that were evicted or replaced meanwhile can finally be freed.
    /// </summary>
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
            foreach (IntPtr texture in free)
                VideoDecoderService.ReleaseTexture(texture);
    }

    /// <summary>Forgets one image (e.g. its asset was removed). Its texture is freed at the next <see cref="BeginFrame"/>.</summary>
    public void Release(string path)
    {
        string key = KeyOf(path);
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out Entry? entry))
                Remove(key, entry);
        }
    }

    /// <summary>Forgets every image (e.g. a project was closed).</summary>
    public void ReleaseAll()
    {
        lock (_gate)
        {
            foreach (Entry entry in _entries.Values)
                Retire(entry);
            _entries.Clear();
            _queue.Clear();
            _totalBytes = 0;
        }
    }

    /// <summary>Forgets which images failed, so they are tried again.</summary>
    public void ForgetFailures()
    {
        lock (_gate)
        {
            foreach (string key in _entries.Where(p => p.Value.State == ImageState.Failed).Select(p => p.Key).ToList())
                _entries.Remove(key);
            _lastError = null;
        }
    }

    /// <summary>Stops the workers and frees every texture at once. Call it before <see cref="VideoDecoderService.Dispose"/>, with nothing drawing.</summary>
    public void Dispose()
    {
        List<IntPtr> free = [];
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;

            foreach (Entry entry in _entries.Values)
                if (entry.Texture != IntPtr.Zero)
                    free.Add(entry.Texture);
            free.AddRange(_retired);
            _entries.Clear();
            _retired.Clear();
            _queue.Clear();
            _totalBytes = 0;
        }

        _work.Release(_workers.Length);                 // wake the workers so they see _disposed and leave
        foreach (Thread worker in _workers)
            worker.Join(3000);

        foreach (IntPtr texture in free)
            VideoDecoderService.ReleaseTexture(texture);
    }

    // ---------------------------------------------------------------- queue + workers (call with _gate held where noted)

    private void Enqueue(string key, string path)          // _gate held
    {
        Entry entry = new() { Path = path, State = ImageState.Loading, LastUseMs = Environment.TickCount64 };
        StampFile(path, entry);
        _entries[key] = entry;
        _queue.Push(new Job(key, entry));
        _work.Release();
    }

    private void WorkerLoop()
    {
        while (true)
        {
            _work.Wait();

            Job? job;
            lock (_gate)
            {
                if (_disposed)
                    return;
                if (!_queue.TryPop(out job))
                    continue;
                // dropped (Release / ReleaseAll / replaced) while it waited
                if (!_entries.TryGetValue(job.Key, out Entry? current) || !ReferenceEquals(current, job.Entry))
                    continue;
            }

            Process(job);
        }
    }

    private void Process(Job job)
    {
        string? error = null;
        ImageData? data = null;
        IntPtr texture = IntPtr.Zero;

        try
        {
            data = Decode(job.Entry.Path, out error);
            if (data != null)
            {
                IntPtr[] pixels = data.Levels.Select(l => l.Data).ToArray();
                int[] pitches = data.Levels.Select(l => l.Width * 4).ToArray();
                if (!VideoDecoderService.Instance.TryCreateTexture(data.Levels[0].Width, data.Levels[0].Height, pixels, pitches, out texture))
                {
                    error = VideoDecoderService.Instance.LastError ?? "The image texture could not be created.";
                    texture = IntPtr.Zero;
                }
            }
        }
        catch (Exception ex)   // Skia / out of memory / anything: a bad image must never take the worker (or the editor) down
        {
            error = ex.Message;
            texture = IntPtr.Zero;
        }

        int width = data?.Levels[0].Width ?? 0, height = data?.Levels[0].Height ?? 0;
        bool hasAlpha = data?.HasAlpha ?? false;
        long bytes = data?.Levels.Sum(l => l.Bytes) ?? 0;
        data?.Dispose();

        bool publish = false;
        lock (_gate)
        {
            bool stillWanted = !_disposed && _entries.TryGetValue(job.Key, out Entry? cur) && ReferenceEquals(cur, job.Entry);
            if (!stillWanted)
            {
                // released while it loaded: nobody ever saw this texture, so it can be freed right now
                if (texture != IntPtr.Zero)
                    VideoDecoderService.ReleaseTexture(texture);
                return;
            }

            Entry entry = job.Entry;
            if (texture != IntPtr.Zero)
            {
                entry.State = ImageState.Ready;
                entry.Texture = texture;
                entry.Width = width;
                entry.Height = height;
                entry.HasAlpha = hasAlpha;
                entry.Bytes = bytes;
                _totalBytes += bytes;
                EvictIfOver();
            }
            else
            {
                entry.State = ImageState.Failed;
                entry.Error = $"{Path.GetFileName(job.Entry.Path)}: {error ?? "could not be loaded"}";
                _lastError = entry.Error;
            }
            publish = true;
        }

        if (publish)
        {
            try { ImageReady?.Invoke(job.Entry.Path); }
            catch { /* a listener that is gone must not hurt the worker */ }
        }
    }

    // ---------------------------------------------------------------- cache (call with _gate held)

    private void Remove(string key, Entry entry)
    {
        _entries.Remove(key);
        Retire(entry);
        _totalBytes -= entry.Bytes;
        if (_totalBytes < 0)
            _totalBytes = 0;
    }

    /// <summary>The frame being drawn may hold this texture: it is freed by the next <see cref="BeginFrame"/>.</summary>
    private void Retire(Entry entry)
    {
        if (entry.Texture != IntPtr.Zero)
        {
            _retired.Add(entry.Texture);
            entry.Texture = IntPtr.Zero;
        }
    }

    private void EvictIfOver()
    {
        long now = Environment.TickCount64;
        while (_totalBytes > ByteBudget)
        {
            KeyValuePair<string, Entry>? oldest = null;
            foreach (KeyValuePair<string, Entry> pair in _entries)
            {
                Entry e = pair.Value;
                if (e.State != ImageState.Ready || now - e.LastUseMs < 1000)   // loading, or drawn in the last second: keep
                    continue;
                if (oldest == null || e.LastUseMs < oldest.Value.Value.LastUseMs)
                    oldest = pair;
            }

            if (oldest == null)
                break;   // everything is in use: stay over budget until something ages
            Remove(oldest.Value.Key, oldest.Value.Value);
        }
    }

    private static void StampFile(string path, Entry entry)
    {
        try
        {
            FileInfo info = new(path);
            if (info.Exists)
            {
                entry.FileLength = info.Length;
                entry.FileWriteUtc = info.LastWriteTimeUtc;
            }
        }
        catch { /* unreadable: the load will say so */ }
        entry.NextStatMs = Environment.TickCount64 + 1000;
    }

    private static bool FileChanged(string path, Entry entry)
    {
        try
        {
            FileInfo info = new(path);
            if (!info.Exists)
                return false;   // deleted: keep showing the texture we have (a Failed entry stays failed)
            return info.Length != entry.FileLength || info.LastWriteTimeUtc != entry.FileWriteUtc;
        }
        catch
        {
            return false;
        }
    }

    private ImageState SetFailed(string message)
    {
        lock (_gate)
            _lastError = message;
        return ImageState.Failed;
    }

    private static string KeyOf(string path)
    {
        try { return Path.GetFullPath(path); }
        catch { return path; }
    }

    // ---------------------------------------------------------------- decoding (worker threads, no lock held)

    /// <summary>One mip level in native memory (BGRA8, tightly packed).</summary>
    private sealed class Level : IDisposable
    {
        public IntPtr Data { get; private set; }
        public int Width { get; }
        public int Height { get; }
        public long Bytes => (long)Width * Height * 4;

        private Level(int width, int height)
        {
            Width = width;
            Height = height;
            Data = (IntPtr)NativeMemory.Alloc((nuint)((long)width * height * 4));
        }

        public static Level Allocate(int width, int height) => new(width, height);

        public void Dispose()
        {
            if (Data != IntPtr.Zero)
            {
                NativeMemory.Free((void*)Data);
                Data = IntPtr.Zero;
            }
        }
    }

    private sealed class ImageData(List<Level> levels, bool hasAlpha) : IDisposable
    {
        public List<Level> Levels { get; } = levels;
        public bool HasAlpha { get; } = hasAlpha;

        public void Dispose()
        {
            foreach (Level level in Levels)
                level.Dispose();
        }
    }

    private static readonly SKColorSpace Srgb = SKColorSpace.CreateSrgb();

    private ImageData? Decode(string path, out string? error)
    {
        error = null;
        using SKCodec? codec = SKCodec.Create(path);
        if (codec == null)
        {
            error = "unsupported or damaged image";   // e.g. SVG / HEIC / TIFF are not handled by Skia
            return null;
        }

        SKImageInfo source = codec.Info;
        if (source.Width <= 0 || source.Height <= 0)
        {
            error = "the image has no size";
            return null;
        }

        if ((long)source.Width * source.Height > MaxSourcePixels)
        {
            error = $"the image is too large ({source.Width}x{source.Height})";
            return null;
        }

        int maxDim = Math.Clamp(MaxDimension, 16, 16384);
        int width = source.Width, height = source.Height;
        int longest = Math.Max(width, height);
        if (longest > maxDim)
        {
            // some codecs (JPEG) decode straight to 1/2, 1/4, 1/8 size: far cheaper than decoding everything and shrinking
            SKSizeI scaled = codec.GetScaledDimensions((float)maxDim / longest);
            if (scaled.Width > 0 && scaled.Height > 0 && scaled.Width < width)
            {
                width = scaled.Width;
                height = scaled.Height;
            }
        }

        SKImageInfo info = new(width, height, SKColorType.Bgra8888, PremultiplyAlpha ? SKAlphaType.Premul : SKAlphaType.Unpremul, Srgb);
        Level level = Level.Allocate(width, height);
        try
        {
            SKCodecResult result = codec.GetPixels(info, level.Data);   // rows are info.RowBytes = width * 4 (Bgra8888); there is no (info, ptr, rowBytes) overload
            if (result != SKCodecResult.Success && result != SKCodecResult.IncompleteInput)   // a truncated file still shows what it has
            {
                error = "decoding failed (" + result + ")";
                level.Dispose();
                return null;
            }

            int origin = (int)codec.EncodedOrigin;   // EXIF orientation 1..8
            if (origin >= 2 && origin <= 8)
                level = Orient(level, origin);

            while (Math.Max(level.Width, level.Height) > maxDim)
            {
                Level smaller = Halve(level);       // the codec could not scale: shrink with a box filter
                level.Dispose();
                level = smaller;
            }
        }
        catch
        {
            level.Dispose();
            throw;
        }

        List<Level> levels = [level];
        try
        {
            if (GenerateMips)
            {
                Level current = level;
                while (current.Width > 1 || current.Height > 1)
                {
                    current = Halve(current);
                    levels.Add(current);
                }
            }
        }
        catch
        {
            foreach (Level l in levels)
                l.Dispose();
            throw;
        }

        return new ImageData(levels, source.AlphaType != SKAlphaType.Opaque);
    }

    /// <summary>Applies an EXIF orientation (2..8). Consumes <paramref name="src"/>.</summary>
    private static Level Orient(Level src, int origin)
    {
        int w = src.Width, h = src.Height;
        bool swap = origin >= 5;
        int dw = swap ? h : w, dh = swap ? w : h;
        Level dst = Level.Allocate(dw, dh);

        uint* sp = (uint*)src.Data;
        uint* dp = (uint*)dst.Data;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int dx, dy;
                switch (origin)
                {
                    case 2: dx = w - 1 - x; dy = y; break;                 // mirror
                    case 3: dx = w - 1 - x; dy = h - 1 - y; break;         // rotate 180
                    case 4: dx = x; dy = h - 1 - y; break;                 // flip
                    case 5: dx = y; dy = x; break;                         // transpose
                    case 6: dx = h - 1 - y; dy = x; break;                 // rotate 90 clockwise
                    case 7: dx = h - 1 - y; dy = w - 1 - x; break;         // transverse
                    default: dx = y; dy = w - 1 - x; break;                // 8: rotate 270 clockwise
                }
                dp[(long)dy * dw + dx] = sp[(long)y * w + x];
            }
        }

        src.Dispose();
        return dst;
    }

    /// <summary>A new level of half the size (2x2 box filter, exact for premultiplied pixels). Does not consume <paramref name="src"/>: the caller frees it when it no longer needs it.</summary>
    private static Level Halve(Level src)
    {
        int dw = Math.Max(1, src.Width / 2), dh = Math.Max(1, src.Height / 2);
        Level dst = Level.Allocate(dw, dh);

        byte* sp = (byte*)src.Data;
        byte* dp = (byte*)dst.Data;
        int sw = src.Width, sh = src.Height;
        for (int y = 0; y < dh; y++)
        {
            long row0 = (long)Math.Min(2 * y, sh - 1) * sw * 4;
            long row1 = (long)Math.Min(2 * y + 1, sh - 1) * sw * 4;
            for (int x = 0; x < dw; x++)
            {
                long c0 = (long)Math.Min(2 * x, sw - 1) * 4;
                long c1 = (long)Math.Min(2 * x + 1, sw - 1) * 4;
                byte* o = dp + ((long)y * dw + x) * 4;
                for (int c = 0; c < 4; c++)
                    o[c] = (byte)((sp[row0 + c0 + c] + sp[row0 + c1 + c] + sp[row1 + c0 + c] + sp[row1 + c1 + c] + 2) >> 2);
            }
        }

        return dst;
    }
}
