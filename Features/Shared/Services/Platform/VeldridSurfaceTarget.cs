namespace SparkyEdit.Features;

using System;
using System.Runtime.InteropServices;
using Veldrid;

/// <summary>
/// Wraps a Veldrid <see cref="GraphicsDevice"/> and presentation target.
/// Uses a native swapchain when supported, and on Linux falls back to headless Vulkan + offscreen
/// framebuffer blitted via X11 when the primary Vulkan GPU cannot present to the X11 surface
/// (e.g., multi-GPU setups where physicalDevices[0] is not the display GPU).
/// </summary>
internal sealed class VeldridSurfaceTarget : IDisposable
{
    private readonly IntPtr _hwnd;
    private Swapchain? _swapchain;
    private Texture? _offscreenColor;
    private Texture? _offscreenStaging;
    private Framebuffer? _offscreenFb;
    private byte[] _readbackBuffer = Array.Empty<byte>();
    private uint _width;
    private uint _height;
    private uint _visW, _visH; // the visible (top-left) part of the target, 0 = all of it (Linux: oversized window, see LinuxRenderChild)
    private bool _captureBackBuffer;
    private int _capturedW, _capturedH;

    /// <summary>Visible part of the target in pixels: what the canvas must draw into (viewport, scissor, resolution uniform).</summary>
    public uint VisibleWidth => _visW > 0 ? Math.Min(_visW, Framebuffer.Width) : Framebuffer.Width;
    public uint VisibleHeight => _visH > 0 ? Math.Min(_visH, Framebuffer.Height) : Framebuffer.Height;

    /// <summary>Sets the visible (top-left) part; 0 x 0 = all of it. Cheap: nothing is recreated.</summary>
    public void SetVisibleSize(uint width, uint height)
    {
        _visW = width;
        _visH = height;
    }

    public GraphicsDevice Device { get; }
    public bool IsNativeSwapchain => _swapchain != null;
    public Framebuffer Framebuffer => (_captureBackBuffer && _offscreenFb != null) ? _offscreenFb : (_swapchain?.Framebuffer ?? _offscreenFb!);
    public OutputDescription OutputDescription => Framebuffer.OutputDescription;

    public void SetCaptureBackBuffer(bool enabled)
    {
        _captureBackBuffer = enabled;
        if (enabled)
        {
            uint tw = Math.Max(1u, _swapchain?.Framebuffer.Width ?? _width);
            uint th = Math.Max(1u, _swapchain?.Framebuffer.Height ?? _height);
            if (_offscreenFb == null || _offscreenColor == null || _offscreenColor.Width != tw || _offscreenColor.Height != th)
            {
                _width = tw;
                _height = th;
                CreateOffscreenTargets(tw, th);
            }
        }
        else
        {
            _capturedW = 0;
            _capturedH = 0;
            if (_swapchain != null)
            {
                _offscreenFb?.Dispose();
                _offscreenColor?.Dispose();
                _offscreenStaging?.Dispose();
                _offscreenFb = null;
                _offscreenColor = null;
                _offscreenStaging = null;
            }
        }
    }

    public bool TryCopyBackBuffer(ref byte[]? bgra, out int width, out int height)
    {
        width = _capturedW;
        height = _capturedH;
        if (width <= 0 || height <= 0)
            return false;
        int needed = width * height * 4;
        if (_readbackBuffer.Length < needed)
            return false;
        if (bgra == null || bgra.Length < needed)
            bgra = new byte[needed];
        Buffer.BlockCopy(_readbackBuffer, 0, bgra, 0, needed);
        return true;
    }

    private VeldridSurfaceTarget(GraphicsDevice device, Swapchain? swapchain, IntPtr hwnd, uint width, uint height)
    {
        Device = device;
        _swapchain = swapchain;
        _hwnd = hwnd;
        _width = Math.Max(1, width);
        _height = Math.Max(1, height);

        if (_swapchain == null)
            CreateOffscreenTargets(_width, _height);
    }

    public static VeldridSurfaceTarget Create(IntPtr hwnd, uint width, uint height)
    {
        // These canvases (timeline, keyframes) draw and present on the UI thread. With vsync on, SwapBuffers / image acquire wait for the display (under Xwayland: for the
        // compositor) INSIDE the layout pass, so a panel being dragged ran at a fraction of the display's rate and stalled the whole window. Windows already ran without it.
        // They only draw on demand, so there is nothing to tear while idle. SPARKYEDIT_CANVAS_VSYNC=1 turns vsync back on.
        bool vsync = Environment.GetEnvironmentVariable("SPARKYEDIT_CANVAS_VSYNC") == "1";
        var options = new GraphicsDeviceOptions
        {
            SyncToVerticalBlank = vsync,
            PreferStandardClipSpaceYDirection = true,
        };

        uint w = Math.Max(1, width);
        uint h = Math.Max(1, height);

        if (OperatingSystem.IsWindows())
        {
            var swapchainDesc = new SwapchainDescription(
                SwapchainSource.CreateWin32(hwnd, IntPtr.Zero),
                w,
                h,
                null,
                false);
            GraphicsDevice gd = GraphicsDevice.CreateD3D11(options, swapchainDesc);
            return new VeldridSurfaceTarget(gd, gd.MainSwapchain, hwnd, w, h);
        }

        try
        {
            var swapchainDesc = new SwapchainDescription(
                SwapchainSource.CreateXlib(LinuxX11.Display, hwnd),
                w,
                h,
                null,
                vsync);
            GraphicsDevice gd = GraphicsDevice.CreateVulkan(options, swapchainDesc);
            SparkyLogger.Log("VeldridSurfaceTarget: using native Vulkan swapchain (VSync " + (vsync ? "on" : "off") + ").", "Renderer");
            SparkyEdit.Dev.Perf.PerfRecorder.Note("Timeline.SurfaceMode", vsync ? "VulkanSwapchain (VSync)" : "VulkanSwapchain (no VSync)");
            return new VeldridSurfaceTarget(gd, gd.MainSwapchain, hwnd, w, h);
        }
        catch (VeldridException ex)
        {
            // Veldrid picks physicalDevices[0] without checking vkGetPhysicalDeviceSurfaceSupportKHR;
            // fall back to headless Vulkan + X11 blit so multi-GPU Linux setups still render.
            SparkyLogger.Log("VeldridSurfaceTarget: Vulkan swapchain failed (" + ex.Message + "), falling back to headless Vulkan + XPutImage.", "Renderer");
            SparkyEdit.Dev.Perf.PerfRecorder.Note("Timeline.SurfaceMode", "HeadlessVulkan+XPutImage");
            GraphicsDevice gd = GraphicsDevice.CreateVulkan(options);
            return new VeldridSurfaceTarget(gd, null, hwnd, w, h);
        }
    }

    private void CreateOffscreenTargets(uint width, uint height)
    {
        _offscreenFb?.Dispose();
        _offscreenColor?.Dispose();
        _offscreenStaging?.Dispose();

        ResourceFactory factory = Device.ResourceFactory;
        _offscreenColor = factory.CreateTexture(new TextureDescription(
            width, height, 1, 1, 1,
            PixelFormat.B8_G8_R8_A8_UNorm,
            TextureUsage.RenderTarget,
            TextureType.Texture2D));
        _offscreenStaging = factory.CreateTexture(new TextureDescription(
            width, height, 1, 1, 1,
            PixelFormat.B8_G8_R8_A8_UNorm,
            TextureUsage.Staging,
            TextureType.Texture2D));
        _offscreenFb = factory.CreateFramebuffer(new FramebufferDescription(null, _offscreenColor));

        int needed = (int)(width * height * 4);
        if (_readbackBuffer.Length < needed)
            _readbackBuffer = new byte[needed];
    }

    public void Resize(uint width, uint height)
    {
        if (width == 0 || height == 0)
            return;

        if (_swapchain != null)
        {
            Framebuffer fb = _swapchain.Framebuffer;
            if (fb.Width == width && fb.Height == height)
                return;
            _swapchain.Resize(width, height);
            _width = width;
            _height = height;
            return;
        }

        if (_width == width && _height == height && _offscreenFb != null)
            return;

        _width = width;
        _height = height;
        CreateOffscreenTargets(width, height);
    }

    public void Present(CommandList cl)
    {
        if (_captureBackBuffer && _offscreenColor != null && _offscreenStaging != null)
        {
            int vw = Math.Clamp((int)VisibleWidth, 1, (int)_offscreenColor.Width);
            int vh = Math.Clamp((int)VisibleHeight, 1, (int)_offscreenColor.Height);

            cl.Begin();
            cl.CopyTexture(_offscreenColor, _offscreenStaging);
            cl.End();
            Device.SubmitCommands(cl);
            Device.WaitForIdle();

            int needed = vw * vh * 4;
            if (_readbackBuffer.Length < needed)
                _readbackBuffer = new byte[needed];

            MappedResourceView<byte> capMap = Device.Map<byte>(_offscreenStaging, MapMode.Read);
            try
            {
                int rowBytes = vw * 4;
                int srcPitch = (int)capMap.MappedResource.RowPitch;
                unsafe
                {
                    byte* srcBase = (byte*)capMap.MappedResource.Data;
                    fixed (byte* dstBase = _readbackBuffer)
                    {
                        for (int y = 0; y < vh; y++)
                            Buffer.MemoryCopy(srcBase + y * srcPitch, dstBase + y * rowBytes, rowBytes, rowBytes);
                    }
                }
                _capturedW = vw;
                _capturedH = vh;
            }
            finally
            {
                Device.Unmap(_offscreenStaging);
            }
            return;
        }

        if (_swapchain != null)
        {
            using (SparkyEdit.Dev.Perf.PerfRecorder.Span("Timeline.Veldrid.SwapBuffers"))
                Device.SwapBuffers(_swapchain);
            return;
        }

        if (_offscreenColor == null || _offscreenStaging == null || _hwnd == IntPtr.Zero)
            return;

        using var _ = SparkyEdit.Dev.Perf.PerfRecorder.Span("Timeline.Veldrid.XPutImage");

        cl.Begin();
        cl.CopyTexture(_offscreenColor, _offscreenStaging);
        cl.End();
        Device.SubmitCommands(cl);
        Device.WaitForIdle();

        MappedResourceView<byte> map = Device.Map<byte>(_offscreenStaging, MapMode.Read);
        try
        {
            int rowBytes = (int)_width * 4;
            int srcPitch = (int)map.MappedResource.RowPitch;
            unsafe
            {
                byte* srcBase = (byte*)map.MappedResource.Data;
                fixed (byte* dstBase = _readbackBuffer)
                {
                    if (srcPitch == rowBytes)
                    {
                        Buffer.MemoryCopy(srcBase, dstBase, _readbackBuffer.Length, (long)rowBytes * _height);
                    }
                    else
                    {
                        for (int y = 0; y < (int)_height; y++)
                            Buffer.MemoryCopy(srcBase + y * srcPitch, dstBase + y * rowBytes, rowBytes, rowBytes);
                    }
                }
            }
        }
        finally
        {
            Device.Unmap(_offscreenStaging);
        }

        LinuxX11.BlitBgra(_hwnd, (int)_width, (int)_height, _readbackBuffer);
    }

    public void Dispose()
    {
        _offscreenFb?.Dispose();
        _offscreenColor?.Dispose();
        _offscreenStaging?.Dispose();
        _swapchain?.Dispose();
        Device.Dispose();

        _offscreenFb = null;
        _offscreenColor = null;
        _offscreenStaging = null;
        _swapchain = null;
    }
}
