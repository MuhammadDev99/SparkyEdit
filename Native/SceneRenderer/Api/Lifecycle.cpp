// Api/Lifecycle.cpp: creating, resizing and destroying renderers (SR_Create*, SR_Destroy, SR_Resize, SR_LastError). Split out of the former SceneRenderer.cpp; the code is unchanged.
#include "Internal/RendererContext.h"

// ===================== C API =====================

SR_API const char* SR_LastError() { return g_lastError.c_str(); }

// Shared by SR_Create and SR_CreateShared. hostDevice != null: attach to that ID3D11Device* (D3D11 only) instead of creating one.
SRRenderer* CreateImpl(void* hwnd, uint32_t width, uint32_t height, int backend, void* hostDevice, bool processD3D12)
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
        // Experiment (ScrubTrace: with the Scene Viewer open the camera viewer's Present(0) blocks 4-8 ms on about every second frame, closed it takes < 1 ms): SPARKYEDIT_SWAP_BUFFERS=n
        // (2..6) makes every swap chain n buffers deep instead of Diligent's default (2), so a Present does not have to wait for the compositor to release a buffer. Unset = unchanged.
        // Default 4 (was Diligent's 2): with 2 buffers one is on screen and one is queued, so even Present(0, ALLOW_TEARING) has to wait for the compositor to release a buffer
        // and the viewer cannot draw faster than the monitor refreshes (an RTX 3090 sat at exactly 165 fps on a 165 Hz monitor). With 4 the newest frame replaces a queued one
        // and Present returns at once. SPARKYEDIT_SWAP_BUFFERS=2 brings the old behaviour back.
        if (const Uint32 buffers = GetEnvInt("SPARKYEDIT_SWAP_BUFFERS", 4); buffers >= 2 && buffers <= 6)
            sc.BufferCount = buffers;
        Win32NativeWindow window{hwnd};

        if (backend == SR_D3D12)
        {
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

        if (!r->Device || !r->Ctx || !r->Swap)
        {
            if (g_lastError.empty())
                g_lastError = "Could not create the Diligent device or swap chain";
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
    delete r; // members are released in reverse order: draws, slots, PSO, swap chain, context, device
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
