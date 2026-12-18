// Api/D3D12Api.cpp: the process wide D3D12 device, still image textures, the decoder fences (SR_InitD3D12 ...). Split out of the former SceneRenderer.cpp; the code is unchanged.
#include "Internal/RendererContext.h"

// D3D12 zero copy, producer side: the decoder (D3D11, another queue) signals its fence after converting a picture. Before the first draw that
// samples one of those pictures the queue waits for the highest value in use. GPU side wait, the CPU does not block.
void SRRenderer::WaitProducers()
{
#ifdef _WIN32
    if (!D12 || !g_d12.Producer)
        return;
    uint64_t need = 0;
    for (const DrawCmd& d : Draws)
        need = std::max(std::max(std::max(need, d.Fence), d.AuxFence), d.TmpFence); // Stage 05: depth/matte; Stage 08: temporal
    if (need == 0)
        return;

    Ctx->Flush(); // whatever was recorded so far goes out first: only the work submitted after the Wait is held back
    if (ICommandQueue* cq = Ctx->LockCommandQueue())
        static_cast<ICommandQueueD3D12*>(cq)->GetD3D12CommandQueue()->Wait(g_d12.Producer.Get(), need); // an immediate context's queue is the engine's own ICommandQueueD3D12
    Ctx->UnlockCommandQueue();
#endif
}

void SRRenderer::SignalConsumers()
{
#ifdef _WIN32
    if (!D12 || !g_d12.Consumer)
        return;

    std::vector<StateTransitionDesc> back;
    for (const DrawCmd& d : Draws)
    {
        // Stage 05: the depth / matte pictures of a draw are decoder pictures too: they go back with the colour
        for (ITexture* cross : {d.Cross, d.AuxCrossDepth, d.AuxCrossMatte, d.PicCross}) // Stage 09: picture emitter too
        {
            if (!cross)
                continue;
            bool known = false;
            for (const StateTransitionDesc& b : back)
                known = known || b.pResource == static_cast<IDeviceObject*>(cross);
            if (!known)
                back.emplace_back(cross, RESOURCE_STATE_UNKNOWN, RESOURCE_STATE_COMMON, STATE_TRANSITION_FLAG_UPDATE_STATE);
        }
        for (int k = 0; k < d.TmpCount && k < DrawCmd::kMaxTmp; ++k) // Stage 08: the pictures of a time window are decoder pictures too
        {
            ITexture* cross = d.TmpCross[k];
            if (!cross)
                continue;
            bool known = false;
            for (const StateTransitionDesc& b : back)
                known = known || b.pResource == static_cast<IDeviceObject*>(cross);
            if (!known)
                back.emplace_back(cross, RESOURCE_STATE_UNKNOWN, RESOURCE_STATE_COMMON, STATE_TRANSITION_FLAG_UPDATE_STATE);
        }
    }
    if (back.empty())
        return; // nothing of the decoder was read this frame

    Ctx->TransitionResourceStates((Uint32)back.size(), back.data());
    Ctx->Flush();

    const uint64_t value = ++g_d12.ConsumerValue;
    if (ICommandQueue* cq = Ctx->LockCommandQueue())
        static_cast<ICommandQueueD3D12*>(cq)->GetD3D12CommandQueue()->Signal(g_d12.Consumer.Get(), value);
    Ctx->UnlockCommandQueue();
    g_d12.LastSignalled.store(value);
#endif
}

// ---------------------------------------------------------------- D3D12 / Vulkan device, still-image textures, fences

SR_API int SR_InitD3D12(uint64_t adapterLuid, void* decoderFenceHandle)
{
#ifdef _WIN32
    g_lastError.clear();
    if (g_d12.Ready)
        return 1;
    if (!decoderFenceHandle)
    {
        g_lastError = "SR_InitD3D12 needs the decoder's shared fence handle";
        return 0;
    }

    try
    {
        InstallCrashDiagnostics();
        IEngineFactoryD3D12* f = LoadAndGetEngineFactoryD3D12();
        if (!f)
        {
            if (g_lastError.empty())
                g_lastError = "Could not load the Direct3D 12 engine";
            return 0;
        }
        f->SetMessageCallback(OnDiligentMessage);

        auto luidOf = [](IRenderDeviceD3D12* d) {
            const LUID l = d->GetD3D12Device()->GetAdapterLuid();
            return ((uint64_t)(uint32_t)l.HighPart << 32) | (uint64_t)l.LowPart;
        };
        // The default adapter first; on a machine with several GPUs it may not be the one the decoder runs on, then try them one by one
        auto tryAdapter = [&](Uint32 adapterId) -> bool {
            EngineD3D12CreateInfo ci;
            ci.AdapterId                 = adapterId;
            ci.Features.TimestampQueries = DEVICE_FEATURE_STATE_OPTIONAL;
            ci.Features.RayTracing       = DEVICE_FEATURE_STATE_OPTIONAL; // see the swap chain device above
            SparkyConfigureAsyncCompile(ci); // Stage 8: async shader compilation on the device is OPT-IN (SPARKYEDIT_FX_ASYNC_DEVICE=1), see Internal/Common.h
                ci.QueryPoolSizes[QUERY_TYPE_TIMESTAMP] = 4096; // GPU timing needs kGpuRing x kGpuMaxMarks = 576 per renderer; the default pool ran out (see SceneRenderer_crash.log)
            RefCntAutoPtr<IRenderDevice>  dev;
            RefCntAutoPtr<IDeviceContext> ctx;
            f->CreateDeviceAndContextsD3D12(ci, &dev, &ctx);
            if (!dev || !ctx)
                return false;
            RefCntAutoPtr<IRenderDeviceD3D12> d12(dev, IID_RenderDeviceD3D12);
            if (!d12)
                return false;
            if (adapterLuid != 0 && luidOf(d12.RawPtr()) != adapterLuid)
                return false;
            g_d12.Device = dev;
            g_d12.Ctx    = ctx;
            g_d12.Dev12  = d12;
            return true;
        };
        bool ok = tryAdapter(DEFAULT_ADAPTER_ID);
        if (!ok)
        {
            Uint32 n = 0;
            f->EnumerateAdapters(Version{11, 0}, n, nullptr);
            for (Uint32 i = 0; i < n && !ok; ++i)
                ok = tryAdapter(i);
        }
        if (!ok)
        {
            if (g_lastError.empty())
                g_lastError = "No Direct3D 12 device on the decoder's GPU";
            g_d12.Reset();
            return 0;
        }

        ID3D12Device* nd = g_d12.Dev12->GetD3D12Device();
        HRESULT hr = nd->OpenSharedHandle((HANDLE)decoderFenceHandle, IID_PPV_ARGS(g_d12.Producer.GetAddressOf()));
        if (FAILED(hr))
        {
            g_lastError = "Could not open the decoder's shared fence in D3D12 (HRESULT " + std::to_string((unsigned)hr) + ")";
            g_d12.Reset();
            return 0;
        }
        hr = nd->CreateFence(0, D3D12_FENCE_FLAG_SHARED, IID_PPV_ARGS(g_d12.Consumer.GetAddressOf()));
        if (SUCCEEDED(hr))
            hr = nd->CreateSharedHandle(g_d12.Consumer.Get(), nullptr, GENERIC_ALL, nullptr, &g_d12.ConsumerHandle);
        if (FAILED(hr))
        {
            g_lastError = "Could not create the shared consumer fence (HRESULT " + std::to_string((unsigned)hr) + ")";
            g_d12.Reset();
            return 0;
        }
        g_d12.Ready = true;
        return 1;
    }
    catch (const std::exception& e)
    {
        g_lastError = e.what();
    }
    catch (...)
    {
        g_lastError = "Unknown exception while creating the D3D12 device";
    }
    g_d12.Reset();
    return 0;
#else
    (void)adapterLuid;
    (void)decoderFenceHandle;
    g_lastError = "SR_InitD3D12 is only supported on Windows";
    return 0;
#endif
}

// NT handle of the shared fence this DLL signals after every frame that read decoder pictures (give it to vd_set_consumer_fence), or null.
SR_API void* SR_ConsumerFenceHandle()
{
#ifdef _WIN32
    return g_d12.Ready ? g_d12.ConsumerHandle : nullptr;
#else
    return nullptr;
#endif
}

// The value signalled on that fence by the last frame that read decoder pictures (0 = none yet). Pass it to vd_consumer_submitted after SR_EndFrame.
SR_API uint64_t SR_LastConsumerValue() { return g_d12.LastSignalled.load(); }

// A renderer on the process-wide D3D12 device (SR_InitD3D12 first): only the swap chain is new.
SR_API SRRenderer* SR_CreateD3D12Shared(void* hwnd, uint32_t width, uint32_t height)
{
    return CreateImpl(hwnd, width, height, SR_D3D12, nullptr, true);
}

SR_API int SR_InitVulkan()
{
#if VULKAN_SUPPORTED && !defined(_WIN32)
    g_lastError.clear();
    if (g_d12.Ready)
        return 1;
    try
    {
        InstallCrashDiagnostics();
        IEngineFactoryVk* f = LoadAndGetEngineFactoryVk();
        if (!f)
        {
            if (g_lastError.empty())
                g_lastError = "Could not load the Vulkan engine";
            return 0;
        }
        f->SetMessageCallback(OnDiligentMessage);
        EngineVkCreateInfo ci;
        ci.AdapterId                 = SparkySelectVulkanAdapterId();
        ci.pDxCompilerPath           = SparkyFindDxCompilerPath();
        ci.Features.TimestampQueries = DEVICE_FEATURE_STATE_OPTIONAL;
        ci.Features.RayTracing       = DEVICE_FEATURE_STATE_OPTIONAL;
        SparkyConfigureAsyncCompile(ci);
        ci.QueryPoolSizes[QUERY_TYPE_TIMESTAMP] = 4096;
        f->CreateDeviceAndContextsVk(ci, &g_d12.Device, &g_d12.Ctx);
        if (!g_d12.Device || !g_d12.Ctx)
        {
            if (g_lastError.empty())
                g_lastError = "Could not create the Vulkan device";
            g_d12.Reset();
            return 0;
        }
        g_d12.Ready = true;
        return 1;
    }
    catch (const std::exception& e)
    {
        g_lastError = e.what();
    }
    catch (...)
    {
        g_lastError = "Unknown exception while creating the Vulkan device";
    }
    g_d12.Reset();
    return 0;
#else
    g_lastError = "Vulkan backend is not compiled in";
    return 0;
#endif
}

SR_API SRRenderer* SR_CreateVulkanShared(void* display, void* windowHandle, uint32_t width, uint32_t height)
{
    return CreateImpl(windowHandle, width, height, SR_VULKAN, nullptr, true, display);
}

// Still image for a D3D12 renderer: BGRA8, `levels` mip levels (pixels[i] / pitches[i] describe level i), copied. Returns an ITexture* the CALLER
// owns (SR_TextureRelease), valid for every D3D12 renderer of the process, or null. Safe from any thread (Diligent resource creation is thread safe).
SR_API void* SR_TextureCreate(int width, int height, int levels, const void* const* pixels, const int* pitches)
{
    if (!g_d12.Ready || g_deviceLost || !g_d12.Device || !pixels || !pitches || width <= 0 || height <= 0 || levels < 1 || levels > 16)
    {
        g_lastError = "SR_TextureCreate: bad argument or SR_InitD3D12 has not run";
        return nullptr;
    }
    try
    {
        std::vector<TextureSubResData> subs((size_t)levels);
        for (int i = 0; i < levels; ++i)
        {
            if (!pixels[i] || pitches[i] <= 0)
            {
                g_lastError = "SR_TextureCreate: a mip level has no pixels";
                return nullptr;
            }
            subs[(size_t)i] = TextureSubResData{pixels[i], (Uint64)pitches[i]};
        }
        TextureDesc td;
        td.Name      = "Sparky image";
        td.Type      = RESOURCE_DIM_TEX_2D;
        td.Width     = (Uint32)width;
        td.Height    = (Uint32)height;
        td.MipLevels = (Uint32)levels;
        td.Format    = TEX_FORMAT_BGRA8_UNORM;
        td.BindFlags = BIND_SHADER_RESOURCE;
        td.Usage     = USAGE_IMMUTABLE;
        TextureData data;
        data.pSubResources   = subs.data();
        data.NumSubresources = (Uint32)levels;
        RefCntAutoPtr<ITexture> tex;
        g_d12.Device->CreateTexture(td, &data, &tex);
        if (!tex)
        {
            if (g_lastError.empty())
                g_lastError = "Diligent could not create the image texture";
            return nullptr;
        }
        return tex.Detach();
    }
    catch (const std::exception& e)
    {
        g_lastError = e.what();
        return nullptr;
    }
}

SR_API void SR_TextureRelease(void* texture)
{
    if (texture)
        static_cast<ITexture*>(texture)->Release();
}
