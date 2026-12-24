// Frame/Present.cpp: pass 2: canvas -> window blit and present, the device lost check, and the Draw entry point. Split out of the former SceneRenderer.cpp; the code is unchanged.
#include "Internal/RendererContext.h"

// Pass 2: scale the canvas texture into the letterboxed area of the window and present.
void SRRenderer::Blit()
{
    ITextureView* rtv = Swap->GetCurrentBackBufferRTV();
    {
        SparkyPerf::Scoped perfClear(SparkyPerf::BlitClear);
        Ctx->SetRenderTargets(1, &rtv, nullptr, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
        const float surround[] = {SurroundColor[0], SurroundColor[1], SurroundColor[2], 1.f};
        Ctx->ClearRenderTarget(rtv, surround, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
    }
    GpuSub(SparkyPerf::GpuBlitClear); // GPU timing: back buffer clear

    SparkyPerf::Scoped perfBlitDraw(SparkyPerf::BlitDraw);
    const OutputDesc sc = OutputSize(); // the visible part of the swap chain
    if (sc.Width > 0 && sc.Height > 0 && CanvasRT && CanvasValid && BlitPointSrb && BlitLinearSrb)
    {
        // Letterbox the CANVAS into the window
        const float windowAspect = (float)sc.Width / (float)sc.Height;
        const float canvasAspect = (float)CanvasW / (float)CanvasH;
        float fx = 1.f, fy = 1.f;
        if (windowAspect > canvasAspect)
            fx = canvasAspect / windowAspect;
        else
            fy = windowAspect / canvasAspect;

        Int32 left = (Int32)std::lround((1.f - fx) / 2.f * sc.Width);
        Int32 top  = (Int32)std::lround((1.f - fy) / 2.f * sc.Height);
        Int32 w    = std::max<Int32>(1, (Int32)std::lround(fx * sc.Width));
        Int32 h    = std::max<Int32>(1, (Int32)std::lround(fy * sc.Height));
        if (ViewZoom != 1.f || ViewPanX != 0.f || ViewPanY != 0.f)
        {
            // The viewer's zoom (about the centre of the fitted canvas) and pan. Same maths as ViewerGizmo.Letterbox on the host side: keep them equal.
            const double cx = (double)left + (double)w * 0.5 + (double)ViewPanX;
            const double cy = (double)top + (double)h * 0.5 + (double)ViewPanY;
            const Int32 zw = std::max<Int32>(1, (Int32)std::lround((double)w * (double)ViewZoom));
            const Int32 zh = std::max<Int32>(1, (Int32)std::lround((double)h * (double)ViewZoom));
            left = (Int32)std::lround(cx - (double)zw * 0.5);
            top  = (Int32)std::lround(cy - (double)zh * 0.5);
            w = zw;
            h = zh;
        }

        Viewport vp;
        vp.TopLeftX = (float)left;
        vp.TopLeftY = (float)top;
        vp.Width    = (float)w;
        vp.Height   = (float)h;
        Ctx->SetViewports(1, &vp, sc.Width, sc.Height);

        // Enlarging (the window shows more pixels than the canvas has): nearest neighbour, so a low project resolution is visibly pixelated
        // and every canvas pixel is a crisp block. Shrinking: linear, so a big canvas in a small window does not shimmer.
        const bool enlarge = w >= RtW && h >= RtH;
        Ctx->SetPipelineState(enlarge ? BlitPoint.RawPtr() : BlitLinear.RawPtr());
        Ctx->CommitShaderResources(enlarge ? BlitPointSrb.RawPtr() : BlitLinearSrb.RawPtr(), RESOURCE_STATE_TRANSITION_MODE_TRANSITION);

        DrawAttribs da;
        da.NumVertices = 6;
        Ctx->Draw(da);
    }
    perfBlitDraw.Stop();
    GpuSub(SparkyPerf::GpuBlitCanvas); // GPU timing: the canvas -> window draw

    FinishPresent();
}

void SRRenderer::FinishPresent()
{
    const auto overlayT0 = std::chrono::steady_clock::now();
    {
        SparkyPerf::Scoped perfOverlay(SparkyPerf::OverlayRecord);
        DrawOverlay(); // on-screen controls of the viewer, over the picture and the surround
    }
    GpuSub(SparkyPerf::GpuOverlay);
    {
        SparkyPerf::Scoped perfHud(SparkyPerf::HudRecord);
        DrawHud();     // scene view: toolbar and info cards
    }
    GpuSub(SparkyPerf::GpuHud);
    LastStats.OverlayMs = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - overlayT0).count();

    if (CaptureBackBuffer && Swap && !g_deviceLost && !DeviceLost)
    {
        ITextureView* rtv = Swap->GetCurrentBackBufferRTV();
        ITexture*     bb  = rtv ? rtv->GetTexture() : nullptr;
        if (bb)
        {
            const TextureDesc& bd = bb->GetDesc();
            const int bw = (int)bd.Width;
            const int bh = (int)bd.Height;
            if (bw > 0 && bh > 0)
            {
                if (!BackBufferStaging || BackBufferStagingW != bw || BackBufferStagingH != bh)
                {
                    BackBufferStaging.Release();
                    TextureDesc sd;
                    sd.Name           = "Sparky backbuffer readback";
                    sd.Type           = RESOURCE_DIM_TEX_2D;
                    sd.Width          = (Uint32)bw;
                    sd.Height         = (Uint32)bh;
                    sd.MipLevels      = 1;
                    sd.Format         = bd.Format;
                    sd.Usage          = USAGE_STAGING;
                    sd.BindFlags      = BIND_NONE;
                    sd.CPUAccessFlags = CPU_ACCESS_READ;
                    Device->CreateTexture(sd, nullptr, &BackBufferStaging);
                    BackBufferStagingW = BackBufferStaging ? bw : 0;
                    BackBufferStagingH = BackBufferStaging ? bh : 0;
                }
                if (BackBufferStaging)
                {
                    if (Shared || D12)
                        Ctx->InvalidateState();
                    CopyTextureAttribs copy(bb, RESOURCE_STATE_TRANSITION_MODE_TRANSITION, BackBufferStaging, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
                    Ctx->CopyTexture(copy);
                    Ctx->Flush();
                    Ctx->WaitForIdle();

                    MappedTextureSubresource mapped;
                    Ctx->MapTextureSubresource(BackBufferStaging, 0, 0, MAP_READ, MAP_FLAG_NONE, nullptr, mapped);
                    if (mapped.pData)
                    {
                        const OutputDesc sc = OutputSize();
                        const int visW = std::min((int)sc.Width, bw);
                        const int visH = std::min((int)sc.Height, bh);
                        if (visW > 0 && visH > 0)
                        {
                            const size_t rowBytes = (size_t)visW * 4;
                            BackBufferCpu.resize(rowBytes * (size_t)visH);
                            const uint8_t* src = (const uint8_t*)mapped.pData;
                            for (int y = 0; y < visH; ++y)
                                std::memcpy(BackBufferCpu.data() + (size_t)y * rowBytes, src + (size_t)y * (size_t)mapped.Stride, rowBytes);
                            BackBufferW = visW;
                            BackBufferH = visH;
                        }
                        Ctx->UnmapTextureSubresource(BackBufferStaging, 0, 0);
                    }
                }
            }
        }
    }

    // Investigation switches (environment variables, read once):
    //   SPARKYEDIT_PRESENT_INTERVAL=n  Present(n) instead of Present(0)  (1 = vsync)
    //   SPARKYEDIT_GPU_WAIT=1          wait for the GPU after every frame, so SR_EndFrame's time on the C# side is the REAL GPU time of the frame
#ifdef _WIN32
    static const Uint32 s_presentInterval = GetEnvInt("SPARKYEDIT_PRESENT_INTERVAL", 0);
#else
    static const Uint32 s_presentInterval = GetEnvInt("SPARKYEDIT_PRESENT_INTERVAL", 1);
#endif
    static const bool   s_gpuWait         = GetEnvInt("SPARKYEDIT_GPU_WAIT", 0) != 0;

    // Default to 0 (uncapped, like s_presentInterval above) so a frame that slightly exceeds one display refresh (e.g. 9-10 ms on a 112-120 Hz monitor)
    // is not quantized down to half refresh rate (~56-60 fps) by Present(1) blocking for 8+ ms. Set SPARKYEDIT_VIEW_PRESENT_INTERVAL=1 to force vsync.
    static const Uint32 s_viewPresentInterval = GetEnvInt("SPARKYEDIT_VIEW_PRESENT_INTERVAL", 0);

    g_stage = "Present";
    {
        SparkyPerf::Scoped perfCheck(SparkyPerf::PresentDeviceCheck);
        if (g_deviceLost || CheckDeviceLost("before Present")) // Present on a removed device crashes inside the engine
            return;
        GpuMark(3);
    }
    const auto presentT0 = std::chrono::steady_clock::now();
    // Scene Viewer: DXGI Present on a presenter thread, outside the shared lock (SPARKYEDIT_VIEW_ASYNC_PRESENT=0 turns it off)
    static const bool s_asyncViewPresent = GetEnvInt("SPARKYEDIT_VIEW_ASYNC_PRESENT", 1) != 0;
    // The camera viewer does the same when the host asked for it (AsyncPresentWanted: the preview worker's frames while scrubbing). Its Present(0) waited 4-8 ms here, inside the
    // shared lock, while the Scene Viewer's draws could not run (measured, see ScrubTrace): now it waits on the presenter thread and the lock is free for those milliseconds.
    if ((ViewActive || AsyncPresentWanted) && D12 && s_asyncViewPresent)
    {
        bool queued;
        {
            SparkyPerf::Scoped perfPresent(SparkyPerf::PresentCall);
            queued = PresentAsync(ViewActive ? (ViewPresentInterval >= 0 ? (Uint32)ViewPresentInterval : s_viewPresentInterval) : s_presentInterval);
        }
        if (queued)
        {
            LastStats.PresentMs = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - presentT0).count();
            g_stage             = "after Present";
            LastStats.WaitMs    = 0.0;
            return;
        }
    }
    bool presentOk;
    {
        SparkyPerf::Scoped perfPresent(SparkyPerf::PresentCall); // blocks here when the GPU / the display is the bottleneck
        presentOk = SafePresent(Swap.RawPtr(), ViewActive ? (ViewPresentInterval >= 0 ? (Uint32)ViewPresentInterval : s_viewPresentInterval) : s_presentInterval); // the camera viewer: default 0, no vsync, like the Veldrid renderer
    }
    if (!presentOk)
    {
        DeviceLost   = true;
        g_deviceLost = true;
        CrashLogf("==== Present faulted: the GPU device is gone (stage '%s') ====", g_stage ? g_stage : "?");
        return;
    }
    const auto presentT1 = std::chrono::steady_clock::now();
    LastStats.PresentMs  = std::chrono::duration<double, std::milli>(presentT1 - presentT0).count();
    g_stage              = "after Present";
    {
        SparkyPerf::Scoped perfPost(SparkyPerf::PostPresentCheck);
        CheckDeviceLost("after Present");
    }
    LastStats.WaitMs     = 0.0;
    if (s_gpuWait)
    {
        SparkyPerf::Scoped perfWait(SparkyPerf::GpuWaitIdle);
        Ctx->Flush();
        Ctx->WaitForIdle();
        LastStats.WaitMs = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - presentT1).count();
    }
}

// renderCanvas: draw the layers into the canvas again (a new frame). false: only scale the canvas that is already there (the window changed size).
// ---------------------------------------------------------------- Scene Viewer presenter thread
#ifdef _WIN32
static std::atomic<int> g_presentsRunning{0}; // presenter threads (every renderer of the process) currently inside IDXGISwapChain::Present

static HRESULT RawDxgiPresent(IDXGISwapChain* sc, UINT interval, UINT flags)
{
    __try
    {
        return sc->Present(interval, flags);
    }
    __except (GetExceptionCode() == EXCEPTION_ACCESS_VIOLATION ? EXCEPTION_EXECUTE_HANDLER : EXCEPTION_CONTINUE_SEARCH)
    {
        return DXGI_ERROR_DEVICE_REMOVED;
    }
}

// Under the shared lock: the back buffer to PRESENT state, everything recorded submitted, the frame finished (what ISwapChain::Present would do); then the presenter thread
// calls IDXGISwapChain::Present, which may wait for the display as long as it likes without holding anything.
bool SRRenderer::PresentAsync(Uint32 interval)
{
    RefCntAutoPtr<ISwapChainD3D12> sc12(Swap, IID_SwapChainD3D12);
    if (!sc12)
        return false;
    IDXGISwapChain* dxgi = sc12->GetDXGISwapChain();
    ITextureView*   rtv  = Swap->GetCurrentBackBufferRTV();
    if (!dxgi || !rtv || PresentInFlight.load())
        return false;
    StateTransitionDesc toPresent(rtv->GetTexture(), RESOURCE_STATE_UNKNOWN, RESOURCE_STATE_PRESENT, STATE_TRANSITION_FLAG_UPDATE_STATE);
    Ctx->TransitionResourceStates(1, &toPresent);
    Ctx->Flush();
    Ctx->FinishFrame();
    Device->ReleaseStaleResources();
    {
        std::lock_guard<std::mutex> lock(AP.Mtx);
        if (!AP.Thread.joinable())
            AP.Thread = std::thread([this] { AsyncPresentLoop(); });
        AP.Dxgi     = dxgi;
        AP.Interval = (UINT)interval;
        AP.Pending  = true;
        AP.QueuedAt = std::chrono::steady_clock::now();
        PresentInFlight.store(true);
    }
    AP.Cv.notify_all();
    return true;
}

void SRRenderer::AsyncPresentLoop()
{
    for (;;)
    {
        IDXGISwapChain* sc;
        UINT            interval;
        {
            std::unique_lock<std::mutex> lock(AP.Mtx);
            AP.Cv.wait(lock, [this] { return AP.Pending || AP.Stop; });
            if (AP.Stop && !AP.Pending)
                return;
            sc       = AP.Dxgi;
            interval = AP.Interval;
        }
        int           depthSlot = 0; // 0 = the statistics are not available for this swap chain
        UINT          dBuffers = 0, dEffect = 0, dFlags = 0;
        {
            UINT                 lastPresent = 0;
            DXGI_FRAME_STATISTICS fs{};
            if (SUCCEEDED(sc->GetLastPresentCount(&lastPresent)) && SUCCEEDED(sc->GetFrameStatistics(&fs)))
            {
                const int queued = (int)(lastPresent - fs.PresentCount);
                depthSlot        = queued < 0 ? 0 : 1 + (queued > 3 ? 3 : queued);
            }
            DXGI_SWAP_CHAIN_DESC desc{};
            if (SUCCEEDED(sc->GetDesc(&desc)))
            {
                dBuffers = desc.BufferCount;
                dEffect  = (UINT)desc.SwapEffect;
                dFlags   = desc.Flags;
            }
        }
        // EXPERIMENTS for the camera viewer's swap chain (measured: its Present blocks 4-8 ms in about half the frames, the Scene Viewer's chain, built the same way, does not).
        //   SPARKYEDIT_CAM_PRESENT_TEARING=1  Present(0, DXGI_PRESENT_ALLOW_TEARING): the chain was created with ALLOW_TEARING (flags 0x800) but every Present passed 0
        //   SPARKYEDIT_CAM_MAX_LATENCY=n      IDXGISwapChain2::SetMaximumFrameLatency(n) (the chain was created FRAME_LATENCY_WAITABLE, flags 0x40)
        static const bool s_camTearing = GetEnvInt("SPARKYEDIT_CAM_PRESENT_TEARING", 0) != 0;
        static const int  s_camLatency = GetEnvInt("SPARKYEDIT_CAM_MAX_LATENCY", 0);
        UINT presentFlags = 0;
        // Scene Viewer, uncapped (interval 0): DXGI_PRESENT_ALLOW_TEARING (this raw Present bypasses Diligent's own Present, which is what adds the flag). Falls back to flags 0 if the chain cannot tear.
        if (ViewActive && interval == 0)
            presentFlags = 0x00000200UL;
        if (!ViewActive)
        {
            if (s_camTearing && interval == 0)
                presentFlags = 0x00000200UL; // DXGI_PRESENT_ALLOW_TEARING
            if (s_camLatency > 0 && !AP.LatencyApplied)
            {
                IDXGISwapChain2* sc2 = nullptr;
                if (SUCCEEDED(sc->QueryInterface(__uuidof(IDXGISwapChain2), (void**)&sc2)) && sc2)
                {
                    sc2->SetMaximumFrameLatency((UINT)s_camLatency);
                    sc2->Release();
                }
                AP.LatencyApplied = true;
            }
        }
        UINT maxLatency = 0;
        {
            IDXGISwapChain2* sc2 = nullptr;
            if (SUCCEEDED(sc->QueryInterface(__uuidof(IDXGISwapChain2), (void**)&sc2)) && sc2)
            {
                sc2->GetMaximumFrameLatency(&maxLatency);
                sc2->Release();
            }
        }
        const auto    t0 = std::chrono::steady_clock::now();
        const int     othersRunning = g_presentsRunning.fetch_add(1); // > 0: another renderer's Present is in progress right now
        HRESULT hr = RawDxgiPresent(sc, interval, presentFlags); // no lock held: waits for the display here
        if (hr == DXGI_ERROR_INVALID_CALL && presentFlags != 0)
            hr = RawDxgiPresent(sc, interval, 0); // this chain cannot tear: present as before
        g_presentsRunning.fetch_sub(1);
        const double  ms = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t0).count();
        const double  wakeMs = std::chrono::duration<double, std::milli>(t0 - AP.QueuedAt).count(); (void)wakeMs;
        if (hr == DXGI_ERROR_DEVICE_REMOVED || hr == DXGI_ERROR_DEVICE_RESET)
        {
            DeviceLost   = true;
            g_deviceLost = true;
            CrashLogf("==== async Present: the GPU device is gone (0x%08lX) ====", (unsigned long)hr);
        }
        {
            std::lock_guard<std::mutex> lock(AP.Mtx);
            AP.Pending = false;
            AP.SumMs += ms;
            AP.MaxMs = std::max(AP.MaxMs, ms);
            ++AP.Count;
            AP.WakeSumMs += wakeMs;
            AP.WakeMaxMs = std::max(AP.WakeMaxMs, wakeMs);
            if (othersRunning > 0)
            {
                ++AP.OverlapCount;
                AP.OverlapMs += ms;
            }
            ++AP.Bucket[ms < 1.0 ? 0 : ms < 4.0 ? 1 : ms < 8.0 ? 2 : 3];
            ++AP.Depth[depthSlot];
            if (ms >= 4.0)
                ++AP.LongByDepth[depthSlot];
            AP.DescBuffers = dBuffers;
            AP.DescEffect  = dEffect;
            AP.DescFlags   = dFlags;
            AP.MaxLatency  = maxLatency;
            PresentInFlight.store(false);
        }
        AP.Cv.notify_all();
    }
}

void SRRenderer::WaitPresentIdle()
{
    std::unique_lock<std::mutex> lock(AP.Mtx);
    AP.Cv.wait(lock, [this] { return !AP.Pending; });
}

bool SRRenderer::WaitPresentIdleFor(int ms)
{
    std::unique_lock<std::mutex> lock(AP.Mtx);
    return AP.Cv.wait_for(lock, std::chrono::milliseconds(ms < 0 ? 0 : ms), [this] { return !AP.Pending; });
}
#else
bool SRRenderer::PresentAsync(Uint32 /*interval*/) { return false; }
void SRRenderer::AsyncPresentLoop() {}
void SRRenderer::WaitPresentIdle() {}
bool SRRenderer::WaitPresentIdleFor(int /*ms*/) { return true; }
#endif

void SparkyReleaseIsoDepthMerge(const SRRenderer* r); // Frame/Canvas.cpp

SRRenderer::~SRRenderer()
{
    ResetReadback();
    SparkyReleaseIsoDepthMerge(this); // the isolated object depth merge pipeline (Frame/Canvas.cpp) lives outside the class
    {
        std::lock_guard<std::mutex> lock(AP.Mtx);
        AP.Stop = true;
    }
    AP.Cv.notify_all();
    if (AP.Thread.joinable())
        AP.Thread.join();
}

bool SRRenderer::CheckDeviceLost(const char* where)
{
#ifdef _WIN32
    if (DeviceLost)
        return true;
    if (!Dev12)
        return false;
    ID3D12Device* dev = Dev12->GetD3D12Device();
    if (!dev)
        return false;
    const HRESULT hr = dev->GetDeviceRemovedReason();
    if (hr == S_OK)
        return false;
    DeviceLost   = true;
    g_deviceLost = true;
    CrashLogf("==== GPU DEVICE REMOVED (0x%08lX) seen at '%s', last stage '%s' ====", (unsigned long)hr, where, g_stage ? g_stage : "?");
    CrashLogf("  0x887A0006 = hung (timeout), 0x887A0005 = removed, 0x887A0007 = reset, 0x887A0020 = driver internal error, 0x887A0001 = invalid call");
    CrashLogf("  state: %s", g_ctxBuf);
    CrashLogf("  Diligent errors: %s", g_errorTrail.empty() ? "none" : g_errorTrail.c_str());
    DumpDred(dev);
    return true;
#else
    (void)where;
    return DeviceLost;
#endif
}

bool SRRenderer::CanDrawDirect2D() const
{
    static const bool s_direct2d = GetEnvInt("SPARKYEDIT_DIRECT_2D", 1) != 0;
    if (!s_direct2d || !PsoDirect || ViewActive || OffscreenOnly)
        return false;
    if (SkyEnabled || DofWanted() || WeatherWanted())
        return false;
    if (!FrameParticles.empty() || !FrameEmitters.empty() || !FrameTextVertices.empty())
        return false;

    for (const DrawCmd& d : Draws)
    {
        if (d.Mesh >= 0 || d.IsText || d.Depth || d.FxCount != 0 || d.TransEffect != 0 ||
            d.PairRole >= 0 || d.SceneRole >= 0 || d.Blend != 0 ||
            d.Slot < 0 || d.Slot >= (int)Slots.size())
            return false;
    }
    return true;
}

void SRRenderer::DrawDirect2D()
{
    CanvasValid = false;
    {
        SparkyPerf::Scoped perfWaitP(SparkyPerf::DrawWaitProducers);
        WaitProducers();
    }

    const auto drawT0 = std::chrono::steady_clock::now();
    ITextureView* rtv = Swap->GetCurrentBackBufferRTV();
    Ctx->SetRenderTargets(1, &rtv, nullptr, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
    const float surround[] = {SurroundColor[0], SurroundColor[1], SurroundColor[2], 1.f};
    Ctx->ClearRenderTarget(rtv, surround, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);

    const OutputDesc sc = OutputSize(); // the visible part of the swap chain
    if (sc.Width > 0 && sc.Height > 0)
    {
        const float windowAspect = (float)sc.Width / (float)sc.Height;
        const float canvasAspect = (float)CanvasW / (float)CanvasH;
        float fx = 1.f, fy = 1.f;
        if (windowAspect > canvasAspect)
            fx = canvasAspect / windowAspect;
        else
            fy = windowAspect / canvasAspect;

        Int32 left = (Int32)std::lround((1.f - fx) / 2.f * sc.Width);
        Int32 top  = (Int32)std::lround((1.f - fy) / 2.f * sc.Height);
        Int32 w    = std::max<Int32>(1, (Int32)std::lround(fx * sc.Width));
        Int32 h    = std::max<Int32>(1, (Int32)std::lround(fy * sc.Height));
        if (ViewZoom != 1.f || ViewPanX != 0.f || ViewPanY != 0.f)
        {
            const double cx = (double)left + (double)w * 0.5 + (double)ViewPanX;
            const double cy = (double)top + (double)h * 0.5 + (double)ViewPanY;
            const Int32 zw = std::max<Int32>(1, (Int32)std::lround((double)w * (double)ViewZoom));
            const Int32 zh = std::max<Int32>(1, (Int32)std::lround((double)h * (double)ViewZoom));
            left = (Int32)std::lround(cx - (double)zw * 0.5);
            top  = (Int32)std::lround(cy - (double)zh * 0.5);
            w = zw;
            h = zh;
        }

        Rect scissor;
        scissor.left   = std::max<Int32>(0, left);
        scissor.top    = std::max<Int32>(0, top);
        scissor.right  = std::min<Int32>((Int32)sc.Width, left + w);
        scissor.bottom = std::min<Int32>((Int32)sc.Height, top + h);
        if (scissor.right > scissor.left && scissor.bottom > scissor.top)
        {
            Viewport vp;
            vp.TopLeftX = (float)left;
            vp.TopLeftY = (float)top;
            vp.Width    = (float)w;
            vp.Height   = (float)h;
            Ctx->SetViewports(1, &vp, sc.Width, sc.Height);
            Ctx->SetScissorRects(1, &scissor, sc.Width, sc.Height);
            Ctx->SetPipelineState(PsoDirect);

            if (Bg.Srb && Bg.Cb)
            {
                MapHelper<Consts> cb(Ctx, Bg.Cb, MAP_WRITE, MAP_FLAG_DISCARD);
                const Mat4 bgMvp = Scale(2.f, 2.f, 1.f);
                std::memcpy(cb->Mvp, bgMvp.m, sizeof(cb->Mvp));
                cb->Mode[0] = (float)SR_BGRA;
                cb->Mode[1] = 0.f;
                cb->Mode[2] = 1.f;
                cb->Mode[3] = 0.f;
                std::memset(cb->Trans, 0, sizeof(cb->Trans));
                std::memset(cb->TIn, 0, sizeof(cb->TIn));
                std::memset(cb->TParams, 0, sizeof(cb->TParams));
                std::memset(cb->FxP, 0, sizeof(cb->FxP));
                std::memset(cb->FxIn, 0, sizeof(cb->FxIn));
                std::memset(cb->FxM, 0, sizeof(cb->FxM));
                Ctx->CommitShaderResources(Bg.Srb, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
                DrawAttribs da;
                da.NumVertices = 6;
                Ctx->Draw(da);
            }

            const float halfH    = kCanvasWorldHeight / 2.f;
            const float halfW    = halfH * canvasAspect;
            const Mat4  viewProj = Scale(1.f / halfW, 1.f / halfH, 0.f);

            for (const DrawCmd& d : Draws)
            {
                Slot& s = Slots[d.Slot];
                IShaderResourceBinding* srb = d.Srb ? d.Srb : s.Srb.RawPtr();
                if (!srb || !s.Cb)
                    continue;
                {
                    MapHelper<Consts> cb(Ctx, s.Cb, MAP_WRITE, MAP_FLAG_DISCARD);
                    const Mat4 mvp = Mul(d.Model, viewProj);
                    std::memcpy(cb->Mvp, mvp.m, sizeof(cb->Mvp));
                    cb->Mode[0] = d.Srb ? (float)SR_BGRA : (float)s.Layout;
                    cb->Mode[1] = (!d.Srb && s.Hd) ? 1.f : 0.f;
                    cb->Mode[2] = d.Opacity;
                    cb->Mode[3] = d.Alpha;
                    std::memset(cb->Trans, 0, sizeof(cb->Trans));
                    std::memset(cb->TIn, 0, sizeof(cb->TIn));
                    std::memset(cb->TParams, 0, sizeof(cb->TParams));
                    std::memset(cb->FxP, 0, sizeof(cb->FxP));
                    std::memset(cb->FxIn, 0, sizeof(cb->FxIn));
                    std::memset(cb->FxM, 0, sizeof(cb->FxM));
                }
                Ctx->CommitShaderResources(srb, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
                DrawAttribs da;
                da.NumVertices = 6;
                Ctx->Draw(da);
            }

            Rect fullScissor{0, 0, (Int32)sc.Width, (Int32)sc.Height};
            Ctx->SetScissorRects(1, &fullScissor, sc.Width, sc.Height);
        }
    }

    {
        SparkyPerf::Scoped perfSignal(SparkyPerf::DrawSignalConsumers);
        SignalConsumers();
    }
    PerfAcc.Add(SparkyPerf::FrameCount, 0);
    GpuMark(1);
    GpuMark(2);
    LastStats.CanvasMs = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - drawT0).count();
    FinishPresent();
}

void SRRenderer::Draw(bool renderCanvas)
{
    bool renderOnly = false; // Scene Viewer, uncapped: the previous Present is still running: render the scene but do not touch the back buffer
    if (OffscreenOnly != 0)
    {
        renderOnly = true; // a background read: the canvas is drawn and submitted, the window (and a Present that may still be running) is left alone
    }
    else if (PresentInFlight.load())
    {
        if (ViewActive)
        {
            // The back buffer is not ours yet. Capped: skip the draw (the host asks SR_PresentBusy and retries). Uncapped: render the scene anyway, so the draw rate is not tied to the
            // refresh rate; only the blit + Present wait for the previous Present.
            if (!ViewDrawWhilePresenting)
                return;
            renderOnly = true;
        }
        else
        {
            // Camera viewer: its last frame was presented asynchronously. A caller that cannot retry (overlay redraw, clear, playback, export) waits for it here, as it did when
            // the Present was synchronous. The preview worker waits BEFORE it takes the render lock (SR_WaitPresentIdle), so for it this does not wait.
            WaitPresentIdle();
        }
    }
    SparkyPerf::Bind   perfBind(&PerfAcc); // every SparkyPerf timer below this adds to this renderer's PerfAcc
    SparkyPerf::Scoped perfDraw(SparkyPerf::DrawTotal);
    {
        SparkyPerf::Scoped perfGuard(SparkyPerf::DrawGuard);
        if (g_deviceLost || CheckDeviceLost("start of Draw")) // g_deviceLost: another renderer of the process saw the shared device die
            return;
        g_stage = "Draw";
        // A host (the VideoDecoder.dll) may have used the shared immediate context since our last call and changed its pipeline state
        // behind Diligent's back. Forget what Diligent thinks is bound so everything below is set again.
        if (Shared || D12)   // D12: the immediate context is shared with the other renderer(s) of the process
            Ctx->InvalidateState();
        TouchFxExt();        // g_FxPX (extended effect parameters) is part of every binding of the layer layout: map it once per frame, before the first commit (see TouchFxExt)
    }

    if (ViewActive)
    {
        // The scene view is the window itself: a canvas of exactly the window's size, drawn again every time (the camera may have moved)
        const OutputDesc sc = OutputSize(); // the visible part of the swap chain
        CanvasW      = std::max<int>(1, (int)sc.Width);
        CanvasH      = std::max<int>(1, (int)sc.Height);
        renderCanvas = true;
    }

    const auto drawT0 = std::chrono::steady_clock::now();
    LastStats.ShadowMs = LastStats.CanvasMs = LastStats.OverlayMs = 0.0;
    LastStats.Draws    = (int)Draws.size();
    LastStats.ViewActive = ViewActive ? 1 : 0;
    {
        SparkyPerf::Scoped perfGpuBegin(SparkyPerf::DrawGpuBegin);
        GpuBegin();
        GpuMark(0);
    }
    const bool canvasDrawn = renderCanvas || !CanvasValid;
    if (!renderOnly && canvasDrawn && CanDrawDirect2D())
    {
        DrawDirect2D();
        if (g_deviceLost || DeviceLost)
            return;
        LastStats.TotalMs = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - drawT0).count();
        {
            SparkyPerf::Scoped perfGpuEnd(SparkyPerf::DrawGpuEnd);
            GpuEnd();
        }
        return;
    }
    if (canvasDrawn)
    {
        {
            SparkyPerf::Scoped perfWaitP(SparkyPerf::DrawWaitProducers);
            WaitProducers();
        }
        {
            SparkyPerf::Scoped perfCanvas(SparkyPerf::CanvasTotal);
            RenderCanvas();
        }
        if (g_deviceLost || DeviceLost)
            return;
        PerfAcc.Add(SparkyPerf::FrameCount, 0);
        {
            SparkyPerf::Scoped perfSignal(SparkyPerf::DrawSignalConsumers);
            SignalConsumers();
        }
    }
    if (g_deviceLost || DeviceLost)
        return;
    GpuMark(1); // no-ops when RenderCanvas already wrote them (the timestamps must stay in order, so a frame that skipped the scene pass writes them here)
    GpuMark(2);
    LastStats.CanvasMs = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - drawT0).count();
    if (renderOnly)
    {
        // Submit the scene pass. Pipelined async export (OffscreenOnly == 2) immediately queues SR_ReadCanvasBegin which flushes and throttles via ReadbackFence.
        Ctx->Flush();
        Device->ReleaseStaleResources();
        if (OffscreenOnly != 2)
            Ctx->WaitForIdle();
    }
    else
    {
        SparkyPerf::Scoped perfBlit(SparkyPerf::BlitTotal);
        Blit();
    }
    if (g_deviceLost || DeviceLost)
        return;
    LastStats.TotalMs = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - drawT0).count();

    // What the ray traced shadows did (only when the scene pass ran this call)
    if (canvasDrawn)
    {
        LastStats.ShadowActive  = (RtLight >= 0 || RtBulbBits != 0) ? 1 : 0;
        LastStats.ShadowLight   = RtLight >= 0 ? 1 : (RtBulbBits != 0 ? 2 : 0); // 0 none, 1 sun, 2 bulbs
        LastStats.ShadowCasters = RtCasterCount;
    }
    {
        SparkyPerf::Scoped perfGpuEnd(SparkyPerf::DrawGpuEnd);
        GpuEnd();
    }
}
