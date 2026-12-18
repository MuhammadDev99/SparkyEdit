// Api/Lifecycle.cpp: creating, resizing and destroying renderers (SR_Create*, SR_Destroy, SR_Resize, SR_LastError). Split out of the former SceneRenderer.cpp; the code is unchanged.
#include "Internal/RendererContext.h"
#include <cstdlib>

// ===================== C API =====================

SR_API const char* SR_LastError() { return g_lastError.c_str(); }

// Shared by SR_Create, SR_CreateShared, SR_CreateD3D12Shared and SR_CreateVulkanShared. hostDevice != null: attach to that ID3D11Device* (D3D11 only) instead of creating one.
SRRenderer* CreateImpl(void* hwnd, uint32_t width, uint32_t height, int backend, void* hostDevice, bool processD3D12, void* display)
{
    CtxLock ctxLock; // swap chain, pipelines and the placeholder TLAS all use the shared immediate context
    g_lastError.clear();
    auto r = std::make_unique<SRRenderer>();

    try
    {
        SwapChainDesc sc;
        sc.Width             = std::max(1u, width);
        sc.Height            = std::max(1u, height);
        sc.ColorBufferFormat = TEX_FORMAT_BGRA8_UNORM; // plain UNORM like the Veldrid swapchain (the default is sRGB, which would brighten the picture)
        sc.DepthBufferFormat = TEX_FORMAT_UNKNOWN;     // no depth: painter's order
        sc.Usage            |= SWAP_CHAIN_USAGE_COPY_SOURCE;
        if (const Uint32 buffers = GetEnvInt("SPARKYEDIT_SWAP_BUFFERS", 4); buffers >= 2 && buffers <= 6)
            sc.BufferCount = buffers;

        if (backend == SR_VULKAN)
        {
#if VULKAN_SUPPORTED && !defined(_WIN32)
            if (hostDevice)
            {
                g_lastError = "A shared D3D11 device is not supported with Vulkan";
                return nullptr;
            }
            IEngineFactoryVk* f = LoadAndGetEngineFactoryVk();
            if (!f)
                return nullptr;
            f->SetMessageCallback(OnDiligentMessage);
            if (processD3D12)
            {
                if (!g_d12.Ready)
                {
                    g_lastError = "SR_InitVulkan has not succeeded";
                    return nullptr;
                }
                r->Device = g_d12.Device;
                r->Ctx    = g_d12.Ctx;
                r->Vk     = true;
            }
            else
            {
                EngineVkCreateInfo ci;
                ci.AdapterId                 = SparkySelectVulkanAdapterId();
                ci.pDxCompilerPath           = SparkyFindDxCompilerPath();
                ci.Features.TimestampQueries = DEVICE_FEATURE_STATE_OPTIONAL;
                ci.Features.RayTracing       = DEVICE_FEATURE_STATE_OPTIONAL;
                SparkyConfigureAsyncCompile(ci);
                ci.QueryPoolSizes[QUERY_TYPE_TIMESTAMP] = 4096;
                // Zero-copy decoder pictures (Api/DevFrames.cpp): the decoder's CUDA memory is imported through an opaque fd. A missing extension only logs; the host path then stays in use.
                static const char* const kZeroCopyExt[] = {"VK_KHR_external_memory", "VK_KHR_external_memory_fd"};
                const char* zc = std::getenv("SPARKYEDIT_ZERO_COPY");
                if (!(zc && zc[0] == '0'))
                {
                    ci.GraphicsAPIVersion     = Version{1, 1}; // external memory is core in 1.1
                    ci.DeviceExtensionCount   = 2;
                    ci.ppDeviceExtensionNames = kZeroCopyExt;
                }
                f->CreateDeviceAndContextsVk(ci, &r->Device, &r->Ctx);
                r->Vk = true;
            }
            if (r->Device && r->Ctx)
            {
                LinuxNativeWindow window;
                window.WindowId = (Uint32)(uintptr_t)hwnd;
                window.pDisplay = display;
                f->CreateSwapChainVk(r->Device, r->Ctx, sc, window, &r->Swap);
            }
#else
            (void)display;
            g_lastError = "Vulkan backend is not compiled in";
            return nullptr;
#endif
        }
#ifdef _WIN32
        else if (backend == SR_D3D12)
        {
            Win32NativeWindow window{hwnd};
            if (hostDevice)
            {
                g_lastError = "A shared device is only supported with the D3D11 backend";
                return nullptr;
            }
            InstallCrashDiagnostics();
            IEngineFactoryD3D12* f = LoadAndGetEngineFactoryD3D12();
            if (!f)
                return nullptr;
            f->SetMessageCallback(OnDiligentMessage);
            if (processD3D12)
            {
                // The process-wide device made by SR_InitD3D12 (same adapter as the video decoder): this renderer only adds a swap chain
                if (!g_d12.Ready)
                {
                    g_lastError = "SR_InitD3D12 has not succeeded";
                    return nullptr;
                }
                r->Device = g_d12.Device;
                r->Ctx    = g_d12.Ctx;
                r->Dev12  = g_d12.Dev12;
                r->D12    = true;
                f->CreateSwapChainD3D12(r->Device, r->Ctx, sc, FullScreenModeDesc{}, window, &r->Swap);
            }
            else
            {
                EngineD3D12CreateInfo ci;
                ci.Features.TimestampQueries = DEVICE_FEATURE_STATE_OPTIONAL; // GPU timing (SPARKYEDIT_GPU_TIMING=0 turns the use off)
                ci.Features.RayTracing       = DEVICE_FEATURE_STATE_OPTIONAL; // BLAS / TLAS for the ray traced sun shadow (Diligent refuses them unless the device was made with this)
                SparkyConfigureAsyncCompile(ci); // Stage 8: async shader compilation on the device is OPT-IN (SPARKYEDIT_FX_ASYNC_DEVICE=1), see Internal/Common.h
                ci.QueryPoolSizes[QUERY_TYPE_TIMESTAMP] = 4096; // GPU timing needs kGpuRing x kGpuMaxMarks = 576 per renderer; the default pool ran out (see SceneRenderer_crash.log)
                f->CreateDeviceAndContextsD3D12(ci, &r->Device, &r->Ctx);
                if (r->Device)
                    r->Dev12 = RefCntAutoPtr<IRenderDeviceD3D12>(r->Device, IID_RenderDeviceD3D12); // for the device removed check
                if (r->Device && r->Ctx)
                    f->CreateSwapChainD3D12(r->Device, r->Ctx, sc, FullScreenModeDesc{}, window, &r->Swap);
            }
        }
        else
        {
            Win32NativeWindow window{hwnd};
            IEngineFactoryD3D11* f = LoadAndGetEngineFactoryD3D11();
            if (!f)
                return nullptr;
            f->SetMessageCallback(OnDiligentMessage);
            EngineD3D11CreateInfo ci;
            ci.Features.TimestampQueries = DEVICE_FEATURE_STATE_OPTIONAL; // GPU timing (SPARKYEDIT_GPU_TIMING=0 turns the use off)
            SparkyConfigureAsyncCompile(ci); // Stage 8: async shader compilation on the device is OPT-IN (SPARKYEDIT_FX_ASYNC_DEVICE=1), see Internal/Common.h
            if (hostDevice)
            {
                ID3D11Device*        dev = static_cast<ID3D11Device*>(hostDevice);
                ID3D11DeviceContext* imm = nullptr;
                dev->GetImmediateContext(&imm); // AddRef'd

                // Diligent and the decoder now share one immediate context. If they run on different threads the runtime must
                // serialize access to it.
                ID3D11Multithread* mt = nullptr;
                if (SUCCEEDED(dev->QueryInterface(__uuidof(ID3D11Multithread), reinterpret_cast<void**>(&mt))) && mt)
                {
                    mt->SetMultithreadProtected(TRUE);
                    mt->Release();
                }

                f->AttachToD3D11Device(dev, imm, ci, &r->Device, &r->Ctx);
                if (imm)
                    imm->Release(); // Diligent holds its own reference
                if (r->Device)
                    r->Dev11 = RefCntAutoPtr<IRenderDeviceD3D11>(r->Device, IID_RenderDeviceD3D11);
                r->Shared = true;
                if (!r->Dev11)
                {
                    g_lastError = "The attached device is not a D3D11 render device";
                    return nullptr;
                }
            }
            else
            {
                f->CreateDeviceAndContextsD3D11(ci, &r->Device, &r->Ctx);
            }
            if (r->Device && r->Ctx)
                f->CreateSwapChainD3D11(r->Device, r->Ctx, sc, FullScreenModeDesc{}, window, &r->Swap);
        }
#else
        else
        {
            g_lastError = "Direct3D backends are only supported on Windows";
            return nullptr;
        }
#endif

        if (!r->Device || !r->Ctx || !r->Swap)
        {
            if (g_lastError.empty())
                g_lastError = "Could not create the Diligent device or swap chain";
            else if (r->Device && r->Ctx && !r->Swap && !g_errorTrail.empty())
            {
                // g_lastError is only the generic "Failed to create the swap chain": the cause (no present support on this GPU, surface refused, ...) is earlier in the trail
                g_lastError += " [Diligent messages:" + g_errorTrail.substr(g_errorTrail.size() > 700 ? g_errorTrail.size() - 700 : 0) + "]";
            }
            return nullptr;
        }
        if (!r->CreatePipeline())
        {
            if (g_lastError.empty())
                g_lastError = "Could not create the pipeline state";
            return nullptr;
        }
        r->GpuInit();
    }
    catch (const std::exception& e)
    {
        g_lastError = e.what();
        return nullptr;
    }
    catch (...)
    {
        g_lastError = "Unknown exception while creating the renderer";
        return nullptr;
    }

    return r.release();
}

SR_API SRRenderer* SR_Create(void* hwnd, uint32_t width, uint32_t height, int backend)
{
    return CreateImpl(hwnd, width, height, backend, nullptr);
}

SR_API SRRenderer* SR_CreateShared(void* hwnd, uint32_t width, uint32_t height, void* d3d11Device)
{
    if (!d3d11Device)
    {
        g_lastError = "SR_CreateShared needs an ID3D11Device*";
        return nullptr;
    }
    return CreateImpl(hwnd, width, height, SR_D3D11, d3d11Device);
}

SR_API void SR_ReleaseExternalTextures(SRRenderer* r);
void SparkyReleaseDevFrames(SRRenderer* r); // Api/DevFrames.cpp

SR_API void SR_Destroy(SRRenderer* r)
{
    if (!r)
        return;
    r->WaitPresentIdle(); // the Scene Viewer's presenter thread must be done with the swap chain
    CtxLock ctxLock; // Flush / WaitForIdle and the release of GPU objects must not overlap another renderer's frame
    if (r->Ctx && !g_deviceLost && !r->DeviceLost)
    {
        r->Ctx->Flush();
        r->Ctx->WaitForIdle();
    }
    SR_ReleaseExternalTextures(r);
    SparkyReleaseDevFrames(r);
    delete r; // members are released in reverse order: draws, slots, PSO, swap chain, context, device
}

// The visible part of the swap chain (top-left), 0 x 0 = all of it. Render thread, like every SR_ call. See SRRenderer::OutputSize.
SR_API void SR_SetOutputSize(SRRenderer* r, uint32_t width, uint32_t height)
{
    if (!r)
        return;
    r->OutW = width;
    r->OutH = height;
}

SR_API void SR_Resize(SRRenderer* r, uint32_t width, uint32_t height)
{
    if (!r || !r->Swap || g_deviceLost || r->DeviceLost || width == 0 || height == 0)
        return;
    const SwapChainDesc& d = r->Swap->GetDesc();
    if (d.Width == width && d.Height == height)
        return;
    r->WaitPresentIdle(); // ResizeBuffers must not overlap a Present on the presenter thread
    CtxLock ctxLock;
    GuardedCall("SR_Resize", [&] { r->Swap->Resize(width, height); });
}
