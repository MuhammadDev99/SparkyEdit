namespace SparkyEdit.PlaybackPipeline.VideoAndImageDecoding;

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

/// <summary>What one open video decodes with, right now (Linux; mirrors VD_DEC_* in VideoDecoder.h).</summary>
public enum ClipDecoderKind { Unknown = 0, NvdecDirect = 1, FfmpegCuda = 2, FfmpegVaapi = 3, Cpu = 4 }

/// <summary>The live decoder of one open video. <see cref="Reason"/> says why it is not on NVDEC direct (empty when it is). <see cref="IdleMs"/>: ms since a picture was last requested from it, -1 = never.</summary>
public readonly record struct ClipDecoderInfo(string Path, ClipDecoderKind Kind, string Reason, int IdleMs)
{
    public static string KindName(ClipDecoderKind k) => k switch
    {
        ClipDecoderKind.NvdecDirect => "NVDEC direct",
        ClipDecoderKind.FfmpegCuda  => "FFmpeg CUDA",
        ClipDecoderKind.FfmpegVaapi => "FFmpeg VAAPI",
        ClipDecoderKind.Cpu         => "CPU",
        _                           => "unknown",
    };
}

/// <summary>Thrown when VideoDecoder.dll could not start or open a file. The message comes from the DLL.</summary>
public sealed class GpuVideoException(string message) : Exception(message);

[Flags]
public enum GpuDecoderFlags : uint
{
    None = 0,
    /// <summary>Also produce a ready-to-sample RGB texture per picture (one small GPU pass inside the DLL).</summary>
    ConvertRgb = 1,
    /// <summary>RGB textures get NT shared handles and a shared fence. For a renderer on D3D12 or on another device. Implies ConvertRgb.</summary>
    SharedOutput = 2,
}

public enum GpuYuvFormat { Nv12 = 0, P010 = 1 }

[StructLayout(LayoutKind.Sequential)]
public struct Float4 { public float X, Y, Z, W; }

/// <summary>YUV to RGB constants (7 x float4, same as the cbuffer in the README's reference shader).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuFrameColor
{
    public Float4 R0, R1, R2, Off, UvScale, UvMaxLuma, UvMaxChroma;
}

/// <summary>
/// One decoded picture. Every pointer is BORROWED from the DLL: it stays valid until <see cref="GpuVideoDecoder.RingSize"/>
/// newer pictures were produced on the same clip, or until the clip is disposed. Never Release() any of them.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuVideoFrame
{
    /// <summary>Time of this picture in the file, in seconds.</summary>
    public double Pts;
    /// <summary>Visible size in pixels.</summary>
    public int Width, Height;
    /// <summary>Display width / height (includes the pixel aspect ratio): use it for the quad's aspect.</summary>
    public double DisplayAspect;

    /// <summary>ID3D11Texture2D* (render target + shader resource). Zero unless <see cref="GpuDecoderFlags.ConvertRgb"/>.</summary>
    public IntPtr RgbTexture;
    /// <summary>Still images only: the picture has an alpha channel (straight alpha), so the renderer must use it instead of drawing the picture opaque.</summary>
    public bool HasAlpha;
    /// <summary>DXGI_FORMAT of <see cref="RgbTexture"/> (B8G8R8A8_UNORM = 87, R10G10B10A2_UNORM = 24).</summary>
    public int RgbDxgiFormat;
    /// <summary>NT HANDLE for OpenSharedHandle. Zero unless <see cref="GpuDecoderFlags.SharedOutput"/>. Do not CloseHandle.</summary>
    public IntPtr RgbSharedHandle;
    /// <summary>SharedOutput only: make your queue wait for this value on <see cref="GpuVideoDecoder.SharedFenceHandle"/> before reading.</summary>
    public ulong FenceValue;
    /// <summary>Identifies <see cref="RgbTexture"/> for as long as it lives (a recreated texture gets a new id): the key for a cache of imported textures. SharedOutput only.</summary>
    public ulong RgbId;

    /// <summary>The decoder's own NV12/P010 texture array (always filled).</summary>
    public int YuvFormat;
    public IntPtr YuvTexture;
    public uint YuvSlice;
    public uint YuvTexWidth, YuvTexHeight;
    public IntPtr YuvSrvLuma;
    public IntPtr YuvSrvChroma;
    public GpuFrameColor Color;

    public readonly GpuYuvFormat Yuv => (GpuYuvFormat)YuvFormat;
}

/// <summary>A video file opened on a <see cref="GpuVideoDecoder"/>. Keep one per timeline clip (each has its own read position).</summary>
public sealed class GpuVideoClip : IDisposable
{
    private readonly GpuVideoDecoder _owner;
    internal IntPtr Handle;

    public string Path { get; }
    public int Width { get; }
    public int Height { get; }
    public double Fps { get; }
    public double Duration { get; }
    public int FrameCount { get; }

    /// <summary>Every frame is a keyframe: seeking costs one decode, so scrubbing is equally smooth everywhere.</summary>
    public bool AllIntra { get; }

    internal GpuVideoClip(GpuVideoDecoder owner, IntPtr handle, string path, in GpuVideoDecoder.NativeInfo info)
    {
        _owner = owner;
        Handle = handle;
        Path = path;
        Width = info.Width;
        Height = info.Height;
        Fps = info.Fps;
        Duration = info.Duration;
        FrameCount = info.FrameCount;
        AllIntra = info.AllIntra != 0;
    }

    public void Dispose() => _owner.Close(this);
}

/// <summary>
/// GPU video decoding (FFmpeg + D3D11VA) with no window, no swap chain and no presenting. You say which picture (a time in the
/// file); it decodes exactly that frame and returns it as GPU textures for your renderer (Diligent) to draw. No audio, no clock.
/// <code>
/// using var dec = new GpuVideoDecoder();                       // or new GpuVideoDecoder(diligentD3D11Device)
/// using var clip = dec.Open(@"C:\clips\a.mp4");
/// if (dec.GetFrame(clip, 12.345, out GpuVideoFrame f))
///     DrawOnQuad(f.RgbTexture);                                // zero copy: still on the GPU
/// </code>
/// Thread safe: calls are serialized, so the UI thread and a presenter thread may both use it.
/// </summary>
public sealed class GpuVideoDecoder : IDisposable
{
    private const string Dll = "VideoDecoder";

    /// <summary>A frame stays valid until this many newer pictures were produced on the same clip.</summary>
    public const int RingSize = 4;

    private readonly object _gate = new();
    private readonly List<GpuVideoClip> _clips = [];
    // Separate from _gate on purpose: a decode holds _gate for milliseconds, and the HUD must be able to ask "what decodes this clip" without waiting for it. Held only for a native
    // read of a few bytes. Close / Dispose take it around vd_close / vd_destroy, so a query never touches a freed clip. Lock order: _gate, then _kindGate; never the other way.
    private readonly object _kindGate = new();
    private readonly List<GpuVideoClip> _kindClips = [];
    private bool _kindUnsupported;
    private IntPtr _handle;

    static GpuVideoDecoder()
    {
        // Guards the hand-written struct against the C header (checked: sizeof(VdFrame) == 224 on x64).
        if (Marshal.SizeOf<GpuVideoFrame>() != 224 || Marshal.SizeOf<GpuFrameColor>() != 112 || Marshal.SizeOf<NativeInfo>() != 32)
            throw new InvalidOperationException("GpuVideoFrame does not match VdFrame in VideoDecoder.h.");
    }

    /// <summary>Name of the GPU that decodes.</summary>
    public string GpuName { get; }

    /// <summary>ID3D11Device* in use (not AddRef'd; valid until Dispose). Let Diligent attach to it for a single shared device.</summary>
    public IntPtr D3D11Device { get; }

    /// <summary>NT HANDLE of the shared fence, or zero without <see cref="GpuDecoderFlags.SharedOutput"/>.</summary>
    public IntPtr SharedFenceHandle { get; }

    /// <summary>LUID of the GPU the decoder runs on, (HighPart &lt;&lt; 32) | LowPart. A Direct3D 12 renderer has to use the same adapter.</summary>
    public ulong AdapterLuid => _handle == IntPtr.Zero ? 0 : vd_adapter_luid(_handle);

    /// <summary>Why the last call that returned false failed.</summary>
    public string? LastError { get; private set; }

    /// <param name="d3d11Device">Zero: the DLL creates its own device. Otherwise the host's ID3D11Device*, which must have
    /// been created with D3D11_CREATE_DEVICE_VIDEO_SUPPORT and BGRA_SUPPORT (the DLL AddRef()s it).</param>
    /// <param name="gpuIndex">0 = first hardware GPU (ignored with a host device).</param>
    public GpuVideoDecoder(IntPtr d3d11Device = default, int gpuIndex = 0, GpuDecoderFlags flags = GpuDecoderFlags.ConvertRgb)
    {
        _handle = vd_create(d3d11Device, gpuIndex, (uint)flags);
        if (_handle == IntPtr.Zero)
            throw new GpuVideoException("VideoDecoder could not start: " + Error());
        GpuName = Marshal.PtrToStringUTF8(vd_gpu_name(_handle)) ?? "";
        D3D11Device = vd_d3d11_device(_handle);
        SharedFenceHandle = vd_shared_fence_handle(_handle);
    }

    /// <summary>
    /// SharedOutput only: gives the decoder the NT handle of the fence the renderer signals after every frame that read decoder pictures. The decoder
    /// then waits (GPU side) for it before it overwrites a picture. False when it could not be opened (<see cref="LastError"/>).
    /// </summary>
    public bool SetConsumerFence(IntPtr sharedFenceHandle)
    {
        IntPtr handle = _handle;
        if (handle == IntPtr.Zero) { LastError = "The decoder is disposed."; return false; }
        if (vd_set_consumer_fence(handle, sharedFenceHandle) == 0)
            return true;
        LastError = Error();
        return false;
    }

    /// <summary>
    /// The renderer has submitted a frame that reads decoder pictures and will signal its fence with <paramref name="fenceValue"/> when the GPU is done.
    /// Lock free (does not wait for a decode in progress): call it right after the frame was submitted.
    /// </summary>
    public void NotifyConsumerSubmitted(ulong fenceValue)
    {
        IntPtr handle = _handle;   // not under _gate on purpose, like CreateTexture
        if (handle != IntPtr.Zero)
            vd_consumer_submitted(handle, fenceValue);
    }

    /// <summary>Opens a video file. Throws <see cref="GpuVideoException"/> when it cannot be opened or the GPU cannot decode it.</summary>
    public GpuVideoClip Open(string path)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            NativeInfo info = default;
            IntPtr clip = vd_open(_handle, path, ref info);
            if (clip == IntPtr.Zero)
                throw new GpuVideoException(Error());
            GpuVideoClip result = new(this, clip, path, info);
            _clips.Add(result);
            lock (_kindGate)
                _kindClips.Add(result);
            return result;
        }
    }

    /// <summary>
    /// Decodes the picture at <paramref name="seconds"/> (source time; frame accurate: the picture at or just before it).
    /// Asking for the picture you already have returns it again without decoding.
    /// Returns false when it could not be produced (see <see cref="LastError"/>); <paramref name="frame"/> is then default.
    /// </summary>
    public bool GetFrame(GpuVideoClip clip, double seconds, out GpuVideoFrame frame)
    {
        lock (_gate)
        {
            frame = default;
            if (_handle == IntPtr.Zero) { LastError = "The decoder is disposed."; return false; }
            if (clip.Handle == IntPtr.Zero) { LastError = "The clip is closed."; return false; }
            if (vd_get_frame(_handle, clip.Handle, seconds, out frame) != 0)
            {
                frame = default;
                LastError = Error();
                return false;
            }
            return true;
        }
    }

    /// <summary>
    /// Decodes the picture at <paramref name="seconds"/> (source time, like <see cref="GetFrame"/>) and copies a window of its brightness (8-bit luma)
    /// into <paramref name="dst"/>. Only the window leaves the GPU (a few KB), never the picture. The window may reach outside the picture: the
    /// border pixels repeat. Meant for analysis (tracking): use a decoder of its own (<c>new GpuVideoDecoder(default, 0, GpuDecoderFlags.None)</c>)
    /// so it never shares a device context with the viewer. Returns false on failure (see <see cref="LastError"/>).
    /// </summary>
    /// <param name="dst">At least <paramref name="pitch"/> * (h - 1) + w bytes.</param>
    public unsafe bool ReadLuma(GpuVideoClip clip, double seconds, int x, int y, int w, int h, Span<byte> dst, int pitch, out double pts)
    {
        pts = 0;
        if (w < 1 || h < 1 || w > 2048 || h > 2048 || pitch < w || dst.Length < (long)pitch * (h - 1) + w)
        {
            LastError = "ReadLuma: the window or the buffer does not fit.";
            return false;
        }
        lock (_gate)
        {
            if (_handle == IntPtr.Zero) { LastError = "The decoder is disposed."; return false; }
            if (clip.Handle == IntPtr.Zero) { LastError = "The clip is closed."; return false; }
            fixed (byte* p = dst)
            {
                if (vd_read_luma(_handle, clip.Handle, seconds, x, y, w, h, p, pitch, out pts) != 0)
                {
                    LastError = Error();
                    return false;
                }
            }
            return true;
        }
    }

    /// <summary>
    /// Creates a B8G8R8A8 GPU texture on this decoder's device from CPU pixels (still images). Does NOT take the decoder's lock: it can run on
    /// a background thread while another thread decodes or draws. The caller owns the texture (<see cref="ReleaseTexture"/>). The decoder must
    /// not be disposed during the call.
    /// </summary>
    /// <param name="levelPixels">One pointer per mip level (level 0 is width x height, each next one half the size, at least 1).</param>
    /// <param name="levelPitches">Bytes per row of each level.</param>
    public IntPtr CreateTexture(int width, int height, IntPtr[] levelPixels, int[] levelPitches, out string? error)
    {
        error = null;
        IntPtr handle = _handle;   // not under _gate on purpose: a decode in progress must not delay an image upload
        if (handle == IntPtr.Zero) { error = "The decoder is disposed."; return IntPtr.Zero; }
        if (levelPixels.Length == 0 || levelPixels.Length != levelPitches.Length) { error = "Bad mip level arrays."; return IntPtr.Zero; }

        IntPtr texture = vd_texture_create(handle, width, height, levelPixels.Length, levelPixels, levelPitches);
        if (texture == IntPtr.Zero)
            error = Error();
        return texture;
    }

    /// <summary>Releases a texture from <see cref="CreateTexture"/>. Safe after the decoder was disposed (the texture keeps the device alive).</summary>
    public static void ReleaseTexture(IntPtr texture)
    {
        if (texture != IntPtr.Zero)
            vd_texture_release(texture);
    }

    /// <summary>
    /// What every open video decodes with RIGHT NOW (Linux only; empty elsewhere or when the DLL predates the call). Read from the native clip state, which is recomputed at every change
    /// (open, NVDEC direct stopped, hardware to CPU), so this cannot say "NVDEC direct" for a clip that fell back. Never waits for a decode.
    /// </summary>
    public List<ClipDecoderInfo> QueryClipDecoders()
    {
        List<ClipDecoderInfo> list = [];
        if (!OperatingSystem.IsLinux() || _kindUnsupported)
            return list;
        byte[] buf = new byte[320];
        lock (_kindGate)
        {
            foreach (GpuVideoClip c in _kindClips)
            {
                if (c.Handle == IntPtr.Zero)
                    continue;
                int kind, idle;
                try
                {
                    kind = vd_clip_decoder(c.Handle, buf, buf.Length, out idle);
                }
                catch (EntryPointNotFoundException)
                {
                    _kindUnsupported = true;
                    return [];
                }
                int n = Array.IndexOf(buf, (byte)0);
                string reason = Encoding.UTF8.GetString(buf, 0, n < 0 ? buf.Length : n);
                list.Add(new ClipDecoderInfo(c.Path, Enum.IsDefined((ClipDecoderKind)kind) ? (ClipDecoderKind)kind : ClipDecoderKind.Unknown, reason, idle));
            }
        }
        return list;
    }

    internal void Close(GpuVideoClip clip)
    {
        lock (_gate)
        {
            if (clip.Handle == IntPtr.Zero) return;
            lock (_kindGate)
            {
                if (_handle != IntPtr.Zero)          // after Dispose the DLL already closed it
                    vd_close(clip.Handle);
                clip.Handle = IntPtr.Zero;
                _kindClips.Remove(clip);
            }
            _clips.Remove(clip);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_handle == IntPtr.Zero) return;
            lock (_kindGate)
            {
                foreach (GpuVideoClip c in _clips) c.Handle = IntPtr.Zero;   // vd_destroy closes them
                _clips.Clear();
                _kindClips.Clear();
                vd_destroy(_handle);
                _handle = IntPtr.Zero;
            }
        }
    }

    private void ThrowIfDisposed()
    {
        if (_handle == IntPtr.Zero) throw new ObjectDisposedException(nameof(GpuVideoDecoder));
    }

    private static string Error() => Marshal.PtrToStringUTF8(vd_last_error()) ?? "unknown error";

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeInfo
    {
        public int Width, Height;
        public double Fps, Duration;
        public int FrameCount, AllIntra;
    }

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr vd_create(IntPtr d3d11Device, int gpuIndex, uint flags);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void vd_destroy(IntPtr d);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr vd_d3d11_device(IntPtr d);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr vd_gpu_name(IntPtr d);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr vd_shared_fence_handle(IntPtr d);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern ulong vd_adapter_luid(IntPtr d);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int vd_set_consumer_fence(IntPtr d, IntPtr sharedFenceHandle);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void vd_consumer_submitted(IntPtr d, ulong fenceValue);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr vd_open(IntPtr d, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, ref NativeInfo info);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void vd_close(IntPtr c);

    /// <summary>Linux: live decoder of one clip (VD_DEC_*). `reason` gets the text of why it is not on NVDEC direct.</summary>
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int vd_clip_decoder(IntPtr c, [Out] byte[] reason, int reasonLen, out int idleMs);

    /// <summary>Linux zero copy: the NV12 picture stays in VRAM (a CUDA allocation the renderer imports through an fd). Mirrors VdDevFrame in VideoDecoder.h (72 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct DevFrame
    {
        public double Pts;
        public int Width, Height;
        public double DisplayAspect;
        public int Layout;          // 1 = NV12
        public int Fd;              // belongs to the decoder: never close it
        public ulong Id;            // identifies the allocation
        public ulong Alloc, Bytes;
        public uint Pitch, UvOffset;
        public ulong PicId;         // changes with every picture written into the allocation
    }

    private static bool s_devEntryPoints = true;
    private byte[]? _deviceUuid;
    private bool _deviceUuidAsked;

    /// <summary>
    /// Linux, NVIDIA: the picture at <paramref name="seconds"/> as a VRAM picture, nothing copied to the CPU. False = no device picture possible for this clip (software decode, 10 bit,
    /// zero copy off) or a failure: use <see cref="GetFrame"/> for the same time (it does not decode again).
    /// </summary>
    public bool GetDevFrame(GpuVideoClip clip, double seconds, out DevFrame frame)
    {
        frame = default;
        if (!OperatingSystem.IsLinux() || !s_devEntryPoints)
            return false;
        lock (_gate)
        {
            if (_handle == IntPtr.Zero || clip.Handle == IntPtr.Zero)
                return false;
            try
            {
                int rc = vd_get_frame_dev(_handle, clip.Handle, seconds, out frame);
                if (rc == 0)
                    return true;
                if (rc < 0)
                    LastError = Error();
            }
            catch (EntryPointNotFoundException)
            {
                s_devEntryPoints = false; // an older VideoDecoder library
            }
            frame = default;
            return false;
        }
    }

    /// <summary>UUID of the GPU the decoder runs on, or null when there is no zero copy path (the renderer compares it with its own Vulkan device).</summary>
    public byte[]? DeviceUuid
    {
        get
        {
            lock (_gate)
            {
                if (_deviceUuidAsked || _handle == IntPtr.Zero || !OperatingSystem.IsLinux() || !s_devEntryPoints)
                    return _deviceUuid;
                _deviceUuidAsked = true;
                try
                {
                    byte[] id = new byte[16];
                    _deviceUuid = vd_device_uuid(_handle, id) == 0 ? id : null;
                }
                catch (EntryPointNotFoundException)
                {
                    s_devEntryPoints = false;
                }
                return _deviceUuid;
            }
        }
    }

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int vd_get_frame_dev(IntPtr d, IntPtr c, double seconds, out DevFrame frame);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int vd_device_uuid(IntPtr d, [Out] byte[] uuidOut);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int vd_get_frame(IntPtr d, IntPtr c, double seconds, out GpuVideoFrame frame);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe int vd_read_luma(IntPtr d, IntPtr c, double seconds, int x, int y, int w, int h, byte* dst, int dstPitch, out double ptsOut);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr vd_texture_create(IntPtr d, int width, int height, int levels, [In] IntPtr[] pixels, [In] int[] rowPitches);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void vd_texture_release(IntPtr texture);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr vd_last_error();
}
