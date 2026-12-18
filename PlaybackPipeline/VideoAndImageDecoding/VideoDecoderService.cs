namespace SparkyEdit.PlaybackPipeline.VideoAndImageDecoding;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading;
using SparkyEdit.PlaybackPipeline.GpuRendering;

/// <summary>
/// The application's one door to VideoDecoder.dll. A lazy singleton over <see cref="GpuVideoDecoder"/>:
/// <code>
/// // optional, once, before the first use (e.g. to share Diligent's device or ask for shared handles):
/// VideoDecoderService.Configure(flags: GpuDecoderFlags.ConvertRgb | GpuDecoderFlags.SharedOutput);
///
/// if (VideoDecoderService.Instance.TryGetFrame(path, sourceSeconds, out GpuVideoFrame f, owner: clip.Id))
///     DrawOnQuad(f.RgbTexture);   // zero copy: still on the GPU
/// </code>
/// Behaviour:
/// - Nothing touches the GPU until the first call that needs it. A failure to start is reported through <see cref="LastError"/>
///   and a false return, not an exception, so a missing GPU does not crash the editor.
/// - One open <see cref="GpuVideoClip"/> per (file, owner). Each clip has its own read position, so give every timeline clip
///   its own owner id (two clips of the same file at different source times must not share a read position).
/// - Least recently used clips are closed past <see cref="Capacity"/>. Files that failed to open are remembered
///   (<see cref="ForgetFailures"/> clears that), so a broken file costs one attempt, not one per frame.
/// - Thread safe. Decoding itself is serialized inside <see cref="GpuVideoDecoder"/>.
/// Frames are BORROWED: a frame stays valid until <see cref="GpuVideoDecoder.RingSize"/> newer pictures were produced on the
/// same clip, or until that clip is released or evicted. Do not keep one across frames.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class VideoDecoderService : IDisposable
{
    // ---------------------------------------------------------------- singleton + configuration

    private static readonly object ConfigGate = new();
    private static IntPtr _cfgDevice;
    private static int _cfgGpuIndex;
    // Shared handles + fence unless Direct3D 11 was forced: that is what lets the Direct3D 12 renderer sample the pictures with no copy (see RenderBackend)
    private static GpuDecoderFlags _cfgFlags = RenderBackend.DecoderFlags;
    private static bool _created;

    private static readonly Lazy<VideoDecoderService> LazyInstance =
        new(() =>
        {
            lock (ConfigGate)
            {
                _created = true;
                return new VideoDecoderService(_cfgDevice, _cfgGpuIndex, _cfgFlags);
            }
        }, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>The service. Creating it does not start the GPU decoder; the first open or frame request does.</summary>
    public static VideoDecoderService Instance => LazyInstance.Value;

    /// <summary>
    /// Optional. Chooses how the decoder starts. Call it once, before <see cref="Instance"/> is first used.
    /// </summary>
    /// <param name="d3d11Device">Zero: the DLL creates its own device. Otherwise a host ID3D11Device* created with VIDEO_SUPPORT and BGRA_SUPPORT.</param>
    /// <param name="gpuIndex">0 = first hardware GPU (ignored with a host device).</param>
    /// <param name="flags">What each picture comes with (see <see cref="GpuDecoderFlags"/>).</param>
    /// <exception cref="InvalidOperationException">The service already exists, so the settings can no longer change.</exception>
    public static void Configure(IntPtr d3d11Device = default, int gpuIndex = 0, GpuDecoderFlags flags = GpuDecoderFlags.ConvertRgb)
    {
        lock (ConfigGate)
        {
            if (_created)
                throw new InvalidOperationException("VideoDecoderService.Configure must run before the service is first used.");
            _cfgDevice = d3d11Device;
            _cfgGpuIndex = gpuIndex;
            _cfgFlags = flags;
        }
    }

    /// <summary>
    /// Chooses the GPU the decoder (and so the Direct3D 12 renderer, which follows the decoder's adapter) starts on, keeping every other setting.
    /// Same rule as <see cref="Configure"/>: it only has an effect before <see cref="Instance"/> is first used; later calls are ignored.
    /// </summary>
    /// <param name="gpuIndex">0 = first hardware GPU.</param>
    public static void ConfigureGpu(int gpuIndex)
    {
        lock (ConfigGate)
        {
            if (!_created)
                _cfgGpuIndex = Math.Max(0, gpuIndex);
        }
    }

    // ---------------------------------------------------------------- state

    private sealed class Entry
    {
        public required GpuVideoClip Clip { get; init; }
        public long LastUse;
    }

    private readonly object _lock = new();
    private readonly Dictionary<string, Entry> _clips = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _failed = new(StringComparer.OrdinalIgnoreCase);

    private readonly IntPtr _device;
    private readonly int _gpuIndex;
    private readonly GpuDecoderFlags _flags;

    private GpuVideoDecoder? _decoder;
    private bool _startFailed;
    private bool _disposed;
    private long _tick;
    private int _capacity = 32;
    private string? _lastError;

    private VideoDecoderService(IntPtr device, int gpuIndex, GpuDecoderFlags flags)
    {
        _device = device;
        _gpuIndex = gpuIndex;
        _flags = flags;
    }

    // ---------------------------------------------------------------- properties

    /// <summary>Most clips kept open at once (default 32). Lowering it closes the extra least recently used ones.</summary>
    public int Capacity
    {
        get { lock (_lock) return _capacity; }
        set
        {
            lock (_lock)
            {
                _capacity = Math.Max(1, value);
                EvictIfFull(keepRoom: false);
            }
        }
    }

    /// <summary>Number of clips currently open.</summary>
    public int OpenClipCount
    {
        get { lock (_lock) return _clips.Count; }
    }

    /// <summary>Why the last call that returned false / null failed.</summary>
    public string? LastError
    {
        get { lock (_lock) return _lastError; }
    }

    /// <summary>True once the GPU decoder started. Starts it if it has not been tried yet.</summary>
    public bool IsAvailable
    {
        get { lock (_lock) return EnsureDecoder() != null; }
    }

    /// <summary>Name of the GPU that decodes, or null when the decoder could not start.</summary>
    public string? GpuName
    {
        get { lock (_lock) return EnsureDecoder()?.GpuName; }
    }

    /// <summary>ID3D11Device* the decoder uses (borrowed, valid until <see cref="Dispose"/>), or zero when it could not start.</summary>
    public IntPtr D3D11Device
    {
        get { lock (_lock) return EnsureDecoder()?.D3D11Device ?? IntPtr.Zero; }
    }

    /// <summary>LUID of the GPU that decodes, (HighPart &lt;&lt; 32) | LowPart; 0 when the decoder could not start.</summary>
    public ulong AdapterLuid
    {
        get { lock (_lock) return EnsureDecoder()?.AdapterLuid ?? 0; }
    }

    /// <summary>Gives the decoder the Direct3D 12 renderer's shared fence (see <see cref="GpuVideoDecoder.SetConsumerFence"/>).</summary>
    public bool SetConsumerFence(IntPtr sharedFenceHandle)
    {
        GpuVideoDecoder? decoder;
        lock (_lock)
            decoder = EnsureDecoder();
        if (decoder == null)
            return false;
        if (decoder.SetConsumerFence(sharedFenceHandle))
            return true;
        SetError(decoder.LastError ?? "The consumer fence could not be set.");
        return false;
    }

    /// <summary>A renderer frame that reads decoder pictures was submitted (see <see cref="GpuVideoDecoder.NotifyConsumerSubmitted"/>). Never blocks.</summary>
    public void NotifyConsumerSubmitted(ulong fenceValue)
    {
        GpuVideoDecoder? decoder = _decoder;   // no lock: the UI thread calls this every frame and a decode may hold the service busy
        decoder?.NotifyConsumerSubmitted(fenceValue);
    }

    /// <summary>What every open video decodes with right now (Linux). No service lock and no wait for a decode, so the UI may call it any time. Empty on Windows or before the decoder started.</summary>
    public List<ClipDecoderInfo> ClipDecoders()
    {
        GpuVideoDecoder? decoder = _decoder;
        return decoder?.QueryClipDecoders() ?? [];
    }

    private readonly object _statusLock = new();
    private long _statusAtTicks;
    private string _statusText = string.Empty;

    /// <summary>
    /// The text for the viewer's decoder line, built from the LIVE state of each video: "NVDEC direct 3/3" only when all three really are on it; otherwise the true split and the reason
    /// of the first one that is not ("NVDEC direct 2/3 (!) 1 on FFmpeg CUDA"). Videos not asked for in the last 1.5 s are ignored while any is active. At most 4 refreshes a second.
    /// <paramref name="deviceName"/> is used where no per-video state exists (Windows, nothing opened yet).
    /// </summary>
    public string DecoderStatusText(string deviceName)
    {
        lock (_statusLock)
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (_statusText.Length > 0 && (now - _statusAtTicks) * 1000 / System.Diagnostics.Stopwatch.Frequency < 250)
                return _statusText;
            _statusText = DescribeDecoders(ClipDecoders(), deviceName);
            _statusAtTicks = now;
            return _statusText;
        }
    }

    /// <summary>Pure text builder behind <see cref="DecoderStatusText"/> (also used by the autotest report).</summary>
    public static string DescribeDecoders(List<ClipDecoderInfo> all, string deviceName)
    {
        if (all.Count == 0)
            return deviceName;
        List<ClipDecoderInfo> used = all.FindAll(c => c.IdleMs is >= 0 and <= 1500);
        bool idle = used.Count == 0;
        if (idle)
            used = all.FindAll(c => c.IdleMs >= 0);
        if (used.Count == 0)
            return deviceName + " (no video decoded yet)";

        int direct = used.FindAll(c => c.Kind == ClipDecoderKind.NvdecDirect).Count;
        string head;
        if (direct == used.Count)
            head = $"NVDEC direct {direct}/{used.Count}";
        else if (direct == 0)
        {
            // everything on one other path: say exactly that, with the reason of the first (not an alarm: on an AMD / Intel card this is the normal state)
            ClipDecoderKind k = used[0].Kind;
            bool same = used.TrueForAll(c => c.Kind == k);
            head = same ? $"{ClipDecoderInfo.KindName(k)} {used.Count}/{used.Count} (not NVDEC direct)"
                        : "no video on NVDEC direct: " + Others(used);
        }
        else
            head = $"NVDEC direct {direct}/{used.Count} (!) " + Others(used.FindAll(c => c.Kind != ClipDecoderKind.NvdecDirect));

        ClipDecoderInfo bad = used.Find(c => c.Kind != ClipDecoderKind.NvdecDirect && c.Reason.Length > 0);   // default (Path == null) when there is none
        if (bad.Path != null)
            head += $"\n  {System.IO.Path.GetFileName(bad.Path)}: {bad.Reason}";
        return idle ? head + " [idle]" : head;

        static string Others(List<ClipDecoderInfo> list)
        {
            List<string> parts = [];
            foreach (var g in list.GroupBy(c => c.Kind))
                parts.Add($"{g.Count()} on {ClipDecoderInfo.KindName(g.Key)}");
            return string.Join(", ", parts);
        }
    }

    /// <summary>NT HANDLE of the shared fence (zero without <see cref="GpuDecoderFlags.SharedOutput"/>).</summary>
    public IntPtr SharedFenceHandle
    {
        get { lock (_lock) return EnsureDecoder()?.SharedFenceHandle ?? IntPtr.Zero; }
    }

    // ---------------------------------------------------------------- clips

    /// <summary>
    /// Returns the open clip for the file and owner, opening it when needed. Null when it cannot be opened (see <see cref="LastError"/>).
    /// The clip's Width, Height, Fps, Duration and FrameCount describe the file; do not Dispose it yourself, use <see cref="Release"/>.
    /// </summary>
    public GpuVideoClip? GetClip(string path, int owner = 0)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        // The one door to the native decoder (tracking, roto, captures all come through here): it handles hardware video formats only and
        // CRASHES THE PROCESS on anything else. A GIF is decoded from the mp4 the cache job makes of it, never itself.
        if (SparkyEdit.AssetPanel.GifMedia.IsGifPath(path))
        {
            SetError("A GIF is played from its converted video (not made yet).");
            return null;
        }

        string key = MakeKey(path, owner);

        lock (_lock)
        {
            if (_disposed)
            {
                _lastError = "The video decoder service is disposed.";
                return null;
            }

            if (_clips.TryGetValue(key, out Entry? hit))
            {
                hit.LastUse = ++_tick;
                return hit.Clip;
            }

            if (_failed.Contains(key))
                return null;

            if (!System.IO.File.Exists(path))
            {
                _failed.Add(key);
                _lastError = "File not found: " + path;
                return null;
            }

            GpuVideoDecoder? decoder = EnsureDecoder();
            if (decoder == null)
                return null; // _lastError was set by EnsureDecoder; not remembered as a file failure

            try
            {
                GpuVideoClip clip = decoder.Open(path);
                EvictIfFull(keepRoom: true);
                _clips[key] = new Entry { Clip = clip, LastUse = ++_tick };
                return clip;
            }
            catch (Exception ex)
            {
                _failed.Add(key);
                _lastError = $"{System.IO.Path.GetFileName(path)}: {ex.Message}";
                return null;
            }
        }
    }

    /// <summary>Opens (or finds) the file and reports what it is, without decoding anything. False when it cannot be opened.</summary>
    public bool TryProbe(string path, out VideoInfo info)
    {
        GpuVideoClip? clip = GetClip(path);
        if (clip == null)
        {
            info = default;
            return false;
        }

        info = new VideoInfo(clip.Path, clip.Width, clip.Height, clip.Fps, clip.Duration, clip.FrameCount, clip.AllIntra);
        return true;
    }

    // ---------------------------------------------------------------- frames

    /// <summary>
    /// Decodes the picture at <paramref name="seconds"/> (source time, frame accurate) of the file for this owner.
    /// False when it could not be produced; <see cref="LastError"/> says why.
    /// </summary>
    public bool TryGetFrame(string path, double seconds, out GpuVideoFrame frame, int owner = 0)
    {
        GpuVideoClip? clip = GetClip(path, owner);
        if (clip == null)
        {
            frame = default;
            return false;
        }

        return TryGetFrame(clip, seconds, out frame);
    }

    /// <summary>
    /// Linux zero copy: the picture at <paramref name="seconds"/> left in VRAM (see <see cref="GpuVideoDecoder.DevFrame"/>). False = not possible for this file: use <see cref="TryGetFrame(string,double,out GpuVideoFrame,int)"/> instead.
    /// </summary>
    public bool TryGetDevFrame(string path, double seconds, out GpuVideoDecoder.DevFrame frame, int owner = 0)
    {
        frame = default;
        GpuVideoClip? clip = GetClip(path, owner);
        if (clip == null)
            return false;
        GpuVideoDecoder? decoder;
        lock (_lock)
            decoder = _disposed ? null : _decoder;
        if (decoder == null)
            return false;
        using (SparkyEdit.Dev.Perf.PerfRecorder.Span("VideoDecoder.GetFrameDev"))
            return decoder.GetDevFrame(clip, seconds, out frame);
    }

    /// <summary>
    /// The GPU UUID of the decoder (for the zero copy check). False = the decoder has not started yet (ask again later). True with a null <paramref name="uuid"/> = it runs, but has no zero copy path.
    /// </summary>
    public bool TryGetDeviceUuid(out byte[]? uuid)
    {
        GpuVideoDecoder? decoder;
        lock (_lock)
            decoder = _disposed ? null : _decoder;
        uuid = decoder?.DeviceUuid;
        return decoder != null;
    }

    /// <summary>Same, for a clip you got from <see cref="GetClip"/>. If the clip was evicted meanwhile this returns false.</summary>
    public bool TryGetFrame(GpuVideoClip clip, double seconds, out GpuVideoFrame frame)
    {
        GpuVideoDecoder? decoder;
        lock (_lock)
            decoder = _disposed ? null : _decoder;

        if (decoder == null)
        {
            frame = default;
            SetError("The video decoder service is not running.");
            return false;
        }

        // Outside the service lock: decoding can take a while and the decoder already serializes its own calls.
        using (SparkyEdit.Dev.Perf.PerfRecorder.Span("VideoDecoder.GetFrame"))
        {
            if (decoder.GetFrame(clip, seconds, out frame))
                return true;
        }

        SetError(decoder.LastError ?? "The frame could not be decoded.");
        return false;
    }

    /// <summary>
    /// Reads a window of 8-bit luma of the picture at <paramref name="seconds"/> through the SAME decoder the viewer plays with (for analysis such as tracking).
    /// Use a clip of an owner id of its own (see <see cref="GetClip"/>) so the read position never fights with playback. Skips the RGB conversion.
    /// </summary>
    public bool TryReadLuma(GpuVideoClip clip, double seconds, int x, int y, int w, int h, Span<byte> dst, int pitch, out double pts)
    {
        pts = 0;
        GpuVideoDecoder? decoder;
        lock (_lock)
            decoder = _disposed ? null : _decoder;

        if (decoder == null)
        {
            SetError("The video decoder service is not running.");
            return false;
        }

        if (decoder.ReadLuma(clip, seconds, x, y, w, h, dst, pitch, out pts))
            return true;

        SetError(decoder.LastError ?? "The luma window could not be read.");
        return false;
    }

    // ---------------------------------------------------------------- still-image textures

    /// <summary>
    /// Creates a GPU texture (B8G8R8A8, on the decoder's own device) from CPU pixels: the upload half of <see cref="ImageTextureService"/>.
    /// Safe from any thread and independent of decoding (it never waits for a frame being decoded). The caller owns the texture
    /// (<see cref="ReleaseTexture"/>). False when it could not be created (<see cref="LastError"/>).
    /// </summary>
    public bool TryCreateTexture(int width, int height, IntPtr[] levelPixels, int[] levelPitches, out IntPtr texture)
    {
        GpuVideoDecoder? decoder;
        lock (_lock)
            decoder = EnsureDecoder();

        texture = IntPtr.Zero;
        if (decoder == null)
            return false;

        // Direct3D 12: the image becomes a texture of the renderer's own device (the decoder's D3D11 textures cannot be sampled by it unshared).
        // Direct3D 11: a texture on the decoder's device, which the renderer shares.
        string? error;
        texture = RenderBackend.UsesRendererTextures
            ? RenderBackend.CreateTexture(width, height, levelPixels, levelPitches, out error)
            : decoder.CreateTexture(width, height, levelPixels, levelPitches, out error);
        if (texture != IntPtr.Zero)
            return true;

        SetError(error ?? "The image texture could not be created.");
        return false;
    }

    /// <summary>Releases a texture from <see cref="TryCreateTexture"/>.</summary>
    public static void ReleaseTexture(IntPtr texture)
    {
        if (RenderBackend.UsesRendererTexturesActive)
            RenderBackend.ReleaseTexture(texture);
        else
            GpuVideoDecoder.ReleaseTexture(texture);
    }

    // ---------------------------------------------------------------- release

    /// <summary>Closes the clip for this file and owner (e.g. the timeline clip was deleted). Frames taken from it become invalid.</summary>
    public void Release(string path, int owner = 0)
    {
        string key = MakeKey(path, owner);
        lock (_lock)
        {
            if (_clips.Remove(key, out Entry? entry))
                entry.Clip.Dispose();
            _failed.Remove(key);
        }
    }

    /// <summary>Closes every clip of the file, whatever the owner (e.g. the file was re-encoded or deleted).</summary>
    public void ReleaseFile(string path)
    {
        string prefix = MakeKey(path, 0);
        prefix = prefix[..prefix.LastIndexOf('|')] + "|";

        lock (_lock)
        {
            foreach (string key in _clips.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
            {
                _clips[key].Clip.Dispose();
                _clips.Remove(key);
            }
            _failed.RemoveWhere(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>Closes every open clip (e.g. a project was closed). The GPU decoder itself stays up.</summary>
    public void ReleaseAll()
    {
        lock (_lock)
        {
            foreach (Entry entry in _clips.Values)
                entry.Clip.Dispose();
            _clips.Clear();
        }
    }

    /// <summary>Forgets which files failed to open, so they are tried again (e.g. after a proxy was rebuilt).</summary>
    public void ForgetFailures()
    {
        lock (_lock)
        {
            _failed.Clear();
            _lastError = null;
        }
    }

    // ---------------------------------------------------------------- shutdown

    /// <summary>Closes every clip and the GPU decoder. Call once when the application exits.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;

            foreach (Entry entry in _clips.Values)
                entry.Clip.Dispose();
            _clips.Clear();

            _decoder?.Dispose();
            _decoder = null;
        }
    }

    // ---------------------------------------------------------------- internals (call with _lock held unless noted)

    private GpuVideoDecoder? EnsureDecoder()
    {
        if (_disposed)
        {
            _lastError = "The video decoder service is disposed.";
            return null;
        }

        if (_decoder != null)
            return _decoder;

        if (_startFailed)
            return null;

        try
        {
            _decoder = new GpuVideoDecoder(_device, _gpuIndex, _flags);
        }
        catch (Exception ex) // GpuVideoException, DllNotFoundException, BadImageFormatException, EntryPointNotFoundException...
        {
            _startFailed = true;
            _lastError = ex is DllNotFoundException
                ? "VideoDecoder.dll (or one of the FFmpeg DLLs it needs) was not found next to the executable: " + ex.Message
                : ex.Message;
        }

        return _decoder;
    }

    private void EvictIfFull(bool keepRoom)
    {
        // keepRoom: true makes space for one more entry that is about to be added.
        int limit = keepRoom ? _capacity - 1 : _capacity;
        while (_clips.Count > Math.Max(0, limit))
        {
            string oldest = _clips.MinBy(p => p.Value.LastUse).Key;
            _clips[oldest].Clip.Dispose();
            _clips.Remove(oldest);
        }
    }

    private void SetError(string message)
    {
        lock (_lock)
            _lastError = message;
    }

    private static string MakeKey(string path, int owner)
    {
        string full;
        try { full = System.IO.Path.GetFullPath(path); }
        catch { full = path; }
        return full + "|" + owner;
    }
}

/// <summary>What a video file is, without decoding it.</summary>
public readonly record struct VideoInfo(string Path, int Width, int Height, double Fps, double Duration, int FrameCount, bool AllIntra);
