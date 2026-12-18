namespace SparkyEdit.PlaybackPipeline.GpuRendering;

using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using SparkyEdit.PlaybackPipeline.VideoAndImageDecoding;

/// <summary>
/// Which graphics API the preview renderers use: Direct3D 12 (default) or Direct3D 11. Decided ONCE per process, the first time something needs it
/// (the first renderer or the first still-image texture), and never changes afterwards.
///
/// Direct3D 12 keeps the zero-copy path from the video decoder, which stays on D3D11VA:
///   * the decoder's RGB pictures are shared with the D3D12 device through NT handles (GpuDecoderFlags.SharedOutput),
///   * the decoder signals a shared fence after every picture, the D3D12 queue waits for it before it samples the picture,
///   * the renderer signals a shared fence of its own after every frame that read pictures, the decoder waits for it before it overwrites one.
/// Both devices must be on the same GPU (the D3D12 device is created on the decoder's adapter, by LUID).
///
/// Falls back to Direct3D 11 (the renderer attaches to the decoder's device, as before) when D3D12 cannot be used: an older SceneRenderer.dll /
/// VideoDecoder.dll without the D3D12 entry points, Windows older than 10 1703, no D3D12 on that GPU. The reason is logged.
/// SPARKYEDIT_RENDERER=d3d11 forces Direct3D 11 (read once, at start).
/// </summary>
public static unsafe class RenderBackend
{
    private const string Dll = "SceneRenderer";

    private static readonly object Gate = new();
    private static volatile bool s_resolved;
    private static volatile bool s_d3d12;
    private static volatile bool s_vulkan;
    private static long s_lastNotified;

    /// <summary>false only when SPARKYEDIT_RENDERER=d3d11.</summary>
    public static bool PreferD3D12 { get; } =
        !string.Equals(Environment.GetEnvironmentVariable("SPARKYEDIT_RENDERER"), "d3d11", StringComparison.OrdinalIgnoreCase);

    /// <summary>What the decoder has to be started with so that either backend works (shared handles + fence when D3D12 may be used).</summary>
    public static GpuDecoderFlags DecoderFlags =>
        PreferD3D12 ? GpuDecoderFlags.ConvertRgb | GpuDecoderFlags.SharedOutput : GpuDecoderFlags.ConvertRgb;

    /// <summary>Why D3D12 is not in use (null while it is, or before the decision).</summary>
    public static string? FallbackReason { get; private set; }

    /// <summary>The backend in use. The first call decides (it starts the video decoder).</summary>
    public static bool IsD3D12
    {
        get
        {
            Resolve();
            return s_d3d12;
        }
    }

    /// <summary>True once D3D12 was chosen. Never decides anything itself (safe to call from anywhere, e.g. when releasing a texture).</summary>
    public static bool IsD3D12Active => s_d3d12;

    /// <summary>True when running on Vulkan (Linux).</summary>
    public static bool IsVulkan
    {
        get
        {
            Resolve();
            return s_vulkan;
        }
    }

    public static bool IsVulkanActive => s_vulkan;

    /// <summary>True when still-image textures are created on the renderer device via SR_TextureCreate (D3D12 or Vulkan).</summary>
    public static bool UsesRendererTextures => IsD3D12 || IsVulkan;

    public static bool UsesRendererTexturesActive => s_d3d12 || s_vulkan;

    public static string Name => IsVulkan ? "Diligent Vulkan" : IsD3D12 ? "Diligent D3D12" : "Diligent D3D11";

    /// <summary>Makes the decision if it was not made yet. Call it before anything is created on the GPU for the renderers.</summary>
    public static void Resolve()
    {
        if (s_resolved)
            return;
        lock (Gate)
        {
            if (s_resolved)
                return;
            string? reason = null;
            bool ok = false;
            if (!OperatingSystem.IsWindows())
            {
                try
                {
                    ok = SR_InitVulkan() != 0;
                    if (!ok)
                        reason = LastError();
                }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
                {
                    reason = "libSceneRenderer.so is missing or older than this build (rebuild: python3 BuildDlls.py): " + ex.Message;
                }
                FallbackReason = ok ? null : reason;
                s_vulkan = ok;
                s_d3d12 = false;
                s_resolved = true;
                SparkyLogger.Log(ok ? "Renderer: Vulkan (Diligent)."
                                    : "Renderer: Vulkan failed (" + (string.IsNullOrEmpty(reason) ? "unknown error" : reason) + ").", "Renderer");
                return;
            }
            try
            {
                ok = TryInitD3D12(out reason);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                reason = "SceneRenderer.dll / VideoDecoder.dll is older than this build (rebuild: python BuildDlls.py): " + ex.Message;
            }
            FallbackReason = ok ? null : reason;
            s_d3d12 = ok;
            s_resolved = true;
            SparkyLogger.Log(ok ? "Renderer: Direct3D 12, zero copy from the video decoder (shared textures + fences)."
                                : "Renderer: Direct3D 11" + (string.IsNullOrEmpty(reason) ? "." : " (" + reason + ")."), "Renderer");
        }
    }

    private static bool TryInitD3D12(out string? reason)
    {
        reason = null;
        if (!PreferD3D12)
        {
            reason = "SPARKYEDIT_RENDERER=d3d11";
            return false;
        }

        VideoDecoderService decoders = VideoDecoderService.Instance;
        if (!decoders.IsAvailable)
        {
            reason = "the video decoder could not start: " + (decoders.LastError ?? "unknown error");
            return false;
        }

        IntPtr fence = decoders.SharedFenceHandle;
        ulong luid = decoders.AdapterLuid;
        if (fence == IntPtr.Zero)
        {
            reason = "the video decoder was started without shared output";
            return false;
        }

        if (SR_InitD3D12(luid, fence) == 0)
        {
            reason = "no Direct3D 12 device on the decoder's GPU: " + LastError();
            return false;
        }

        IntPtr consumer = SR_ConsumerFenceHandle();
        if (consumer == IntPtr.Zero || !decoders.SetConsumerFence(consumer))
        {
            reason = "the decoder could not open the renderer's fence: " + (decoders.LastError ?? "unknown error");
            return false;
        }
        return true;
    }

    /// <summary>
    /// Call right after every renderer frame was submitted (SR_EndFrame). Tells the decoder which fence value the GPU will reach when it is done
    /// reading the decoder pictures of that frame, so it never overwrites one that is still being sampled. No-op on Direct3D 11.
    /// </summary>
    public static void NotifyFrameSubmitted()
    {
        if (!s_d3d12)
            return;
        long v = (long)SR_LastConsumerValue();
        if (v == 0 || Interlocked.Exchange(ref s_lastNotified, v) == v)
            return;   // no frame read decoder pictures since the last call
        VideoDecoderService.Instance.NotifyConsumerSubmitted((ulong)v);
    }

    /// <summary>Still image as a Direct3D 12 texture (BGRA8, mips). The caller owns it (<see cref="ReleaseTexture"/>).</summary>
    internal static IntPtr CreateTexture(int width, int height, IntPtr[] levelPixels, int[] levelPitches, out string? error)
    {
        error = null;
        IntPtr texture = SR_TextureCreate(width, height, levelPixels.Length, levelPixels, levelPitches);
        if (texture == IntPtr.Zero)
            error = LastError();
        return texture;
    }

    internal static void ReleaseTexture(IntPtr texture)
    {
        if (texture != IntPtr.Zero)
            SR_TextureRelease(texture);
    }

    private static string LastError()
    {
        try
        {
            string s = Marshal.PtrToStringAnsi(SR_LastError()) ?? string.Empty;
            return string.IsNullOrWhiteSpace(s) ? "unknown error" : s;
        }
        catch
        {
            return "unknown error";
        }
    }

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_InitD3D12(ulong adapterLuid, IntPtr decoderFenceHandle);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_InitVulkan();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SR_ConsumerFenceHandle();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern ulong SR_LastConsumerValue();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SR_TextureCreate(int width, int height, int levels, [In] IntPtr[] pixels, [In] int[] pitches);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_TextureRelease(IntPtr texture);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SR_LastError();
}
