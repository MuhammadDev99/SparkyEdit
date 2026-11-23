// Shadows/MaskPass.cpp: the shadow mask pass (trace, filter up, denoise) and its governor. Split out of the former SceneRenderer.cpp; the code is unchanged.
#include "Internal/RendererContext.h"
#include <algorithm>
#include <cmath>

// Traces the sun's rays for the visible surface of the depth buffer as it is now (after a depth pre pass) and leaves the result in MaskTex. The canvas targets are unbound
// for it (the depth buffer is read by the compute shader) and bound again afterwards, with the viewport and scissor the scene pass uses.
bool SRRenderer::RunMaskPass(const Mat4& camera, ITextureView* rtv, ITextureView* dsv)
{
    SparkyPerf::Scoped perfTotal(SparkyPerf::MaskPassTotal); // the whole CPU mask pass (declared first: ends last)
    SparkyPerf::Lap perf(SparkyPerf::MaskEnsure); // nanosecond phases (ShadowPerf.h); an early return ends the running phase
    MaskLive = false;
    int  rays = 0, scale = 0;
    bool adaptive = false;
    if (!MaskModeOn() || !MaskParams(RtMode, rays, adaptive, scale) || (RtLight >= 0 && (size_t)RtLight >= Lights.size()) || !MaskCb)
        return false;
    const bool trueRt = (RtMode == 16);
    // Traced bulbs are never traced at full resolution (RT variants 13 / 15): that is 4x the rays of the reduced grid and hung the GPU with 2 bulbs in a forest.
    // SPARKYEDIT_RT_BULB_FULLRES=1 allows it (and True RT mode 16 always traces full resolution).
    // By default the RTX shadow quality slider decides (Ultra = every pixel, High = every 2nd pixel, Medium = every 3rd, Low = every 4th), for the bulbs exactly as for the sun. SR_SetBulbShadows can force it.
    if (!trueRt && RtBulbBits != 0 && g_bsHighQuality.load() >= 0)
        scale = g_bsHighQuality.load() != 0 ? 1 : std::max(scale, 2);
    if (!trueRt && RtGovLevel > 0) // the governor (see below) lowers the quality when the trace is too expensive for the frame budget
    {
        static const int kRayCap[5] = {1000, 4, 2, 1, 1};
        rays = std::min(rays, kRayCap[std::clamp(RtGovLevel, 0, 4)]);
        if (RtGovLevel >= 4)
            scale = std::max(scale, 2);
    }
    // Dual-viewport throttling on the shared D3D12 device (opt-in via SPARKYEDIT_RT_DUAL_THROTTLE=1)
    static const bool s_dualThrottle = GetEnvInt("SPARKYEDIT_RT_DUAL_THROTTLE", 0) != 0;
    if (!trueRt && s_dualThrottle && D12)
    {
        const uint64_t nowNs = SparkyPerf::NowNs();
        if (ViewActive && Rt.LastStats().Rebuilt)
        {
            g_lastSceneViewActiveNs.store(nowNs, std::memory_order_relaxed);
        }
        else if (!ViewActive)
        {
            const uint64_t lastActive = g_lastSceneViewActiveNs.load(std::memory_order_relaxed);
            if (lastActive != 0 && nowNs >= lastActive && (nowNs - lastActive) < 250000000ull) // within 250 ms of active Scene Viewer animation
            {
                scale = std::max(scale, 2);
                rays  = std::min(rays, 2);
            }
        }
    }
    bool ensured;
    {
        SparkyPerf::FineScoped perfEns(SparkyPerf::MaskEnsureCall);
        ensured = EnsureMask(scale);
    }
    if (!ensured)
        return false;
    Mat4 inv;
    if (!Inverse(camera, inv))
        return false;

    // ---- temporal accumulation (see kMaskTraceMainCS). Only the FIRST mask pass of a canvas frame accumulates: a frame with flat layers in the middle runs more passes, each with
    // its own depth buffer, and those are traced from scratch (they write the half of the ping pong pair that is not the history, so they never spoil it).
    SparkyPerf::FineScoped perfHist(SparkyPerf::MaskHistKey);
    static const bool s_temporal = GetEnvInt("SPARKYEDIT_RT_TEMPORAL", 1) != 0;
    const int         run        = MaskRunsThisFrame++;
    const bool        accumulate = !trueRt && s_temporal && run == 0;
    bool  histUsable = accumulate && MaskHistValid && MaskHistSerial + 1 == MaskFrameSerial && MaskPrevCamValid;
    // "Did the camera move?" decides whether converged pixels may be skipped (kMaskTraceMainCS). An exact byte compare is defeated by float noise in a camera that is not really moving
    // (a matrix rebuilt from angles every frame), so a change of at most 1e-6 of an element's size counts as standing still: that is far below a thousandth of a pixel.
    bool camMoved = !MaskPrevCamValid;
    if (!camMoved)
    {
        for (int i = 0; i < 16; ++i)
        {
            const float a = MaskPrevCam.m[i], b = camera.m[i];
            if (std::fabs(a - b) > 1e-6f * std::max(1.f, std::max(std::fabs(a), std::fabs(b))))
            {
                camMoved = true;
                break;
            }
        }
    }
    // IN PLACE trace: a still camera (the history is used at the same texel, so a thread only touches its own) writes into the half that holds the history, so a settled tile of the grid is
    // skipped without a single read or write (see kMaskTraceMainCS). A moving camera (or the first frame, a cut short trace ...) uses the ping pong pair as before.
    // SPARKYEDIT_RT_INPLACE=0 turns it off, SPARKYEDIT_RT_MOVESKIP=0 stops a moving camera from skipping converged lit / shadowed pixels.
    const bool still = histUsable && !camMoved && MaskTraceStillPso && MaskTraceStillSrb[0] && MaskTraceStillSrb[1];
    const int  w     = still ? MaskPing : 1 - MaskPing; // the half this pass writes (still: the history half itself; else the other one, MaskPing, is last frame's result)
    static const bool s_moveSkip = GetEnvInt("SPARKYEDIT_RT_MOVESKIP", 1) != 0;
    // A key of everything that changes WHAT the shadow looks like without moving the camera: the light, the traced bulbs, the ray settings. A caster that moved shows as a TLAS rebuild.
    uint64_t key = 1469598103934665603ull;
    auto     mix = [&](const void* data, size_t n) {
        const unsigned char* b = (const unsigned char*)data;
        for (size_t i = 0; i < n; ++i)
            key = (key ^ b[i]) * 1099511628211ull;
    };
    {
        const float* sv = RtLight >= 0 ? Lights[(size_t)RtLight].VecType : nullptr;
        if (sv)
            mix(sv, 4 * sizeof(float));
        const float soft[4] = {SunTanHalfAngle(), BulbBallFraction(), RtSet.BiasScale, (float)(g_contactHardening.load() != 0)};
        mix(soft, sizeof(soft));
        for (int bi = 0; bi < kMaxLights; ++bi)
            if ((RtBulbBits & (1u << bi)) && (size_t)bi < Lights.size())
            {
                mix(Lights[(size_t)bi].VecType, 3 * sizeof(float));
                mix(Lights[(size_t)bi].RangePad, sizeof(float));
            }
        const int cfg[8] = {rays, adaptive ? 1 : 0, scale, (int)RtBulbBits, RtLight, std::clamp(g_bsRays.load(), 1, 4), g_bsFoliage.load(), RtGovLevel};
        mix(cfg, sizeof(cfg));
    }
    // What changed since the previous frame. A light / setting change, or a TLAS rebuild whose movers cannot be boxed (first build, a replaced mesh, hundreds of movers), cuts the whole
    // screen's history (`changed`). When only a few instances moved, only the pixels whose sun / bulb rays can cross their old or new place are treated as changed (the shader tests them
    // against the dirty boxes): the rest of the screen keeps its converged history and its skipping. SPARKYEDIT_RT_LOCALCHANGE=0 restores the whole screen behaviour.
    static const bool s_localChange = GetEnvInt("SPARKYEDIT_RT_LOCALCHANGE", 1) != 0;
    static_assert(kMaskDirtyBoxes == SparkyRt::kMaxDirtyBoxes, "the shader constants hold kMaskDirtyBoxes boxes");
    const bool tlasRebuilt = Rt.LastStats().Rebuilt;
    const std::vector<SparkyRt::DirtyBox>& dirtyBoxes = Rt.DirtyBoxes();
    const bool localMode   = s_localChange && tlasRebuilt && !Rt.DirtyAll();
    const bool changed     = histUsable && (key != MaskPrevKey || (tlasRebuilt && !localMode));
    const int  nDirty      = (histUsable && !changed && localMode) ? (int)std::min<size_t>(dirtyBoxes.size(), (size_t)kMaskDirtyBoxes) : 0;
    const bool localDirty  = nDirty > 0; // some pixels are changed, most are not
    // The denoiser (tile flag aware variant, see kMaskBlurCS BLUR_GSM 2). The trace pass stamps the tiles that hold a penumbra with this number; the denoiser skips the others.
    // A still scene (the camera and the lights did not move, nothing was rebuilt, a usable history, and MaskDen holds what the previous frame's FIRST pass wrote) lets it update only every
    // 2nd thread group per frame: SPARKYEDIT_RT_DENOISE_HALF=0 turns that off. SPARKYEDIT_RT_DENOISE_RAYS=1 blurs by the rays really accumulated (up to the cap) instead of the nominal count.
    // SPARKYEDIT_RT_DENOISE_HALF: 0 (default) = every active penumbra group every frame (prevents checkerboard mismatch between H and V passes), 1 = every 2nd group, 2 = every 4th group
    static const int  s_denHalfMode = std::min(std::max((int)GetEnvInt("SPARKYEDIT_RT_DENOISE_HALF", 0), 0), 2);
    static const int  kQuarterAfter = std::max((int)GetEnvInt("SPARKYEDIT_RT_DENOISE_QUARTER_AFTER", 32), 1); // 16 rays accumulate in ~10 - 16 frames; wait twice that
    static const bool s_denRays = GetEnvInt("SPARKYEDIT_RT_DENOISE_RAYS", 0) != 0;
    const uint32_t    stamp     = ++MaskStamp;
    const bool        denHalf   = MaskBlurV2 && s_denHalfMode > 0 && histUsable && !camMoved && !changed && !localDirty && !MaskDenForeign;
    if (accumulate)
        MaskStillRun = denHalf ? MaskStillRun + 1 : 0; // any camera move, change, cut or lost history starts the count again
    const uint32_t denMode = !denHalf ? 0u : ((s_denHalfMode >= 2 && MaskStillRun >= kQuarterAfter) ? 2u : 1u);
    perfHist.Stop();

    auto fillCb = [&](int rowOffset) {
        MapHelper<MaskConsts> cb(Ctx, MaskCb, MAP_WRITE, MAP_FLAG_DISCARD);
        std::memset(cb.operator->(), 0, sizeof(MaskConsts));
        std::memcpy(cb->InvVP, inv.m, sizeof(cb->InvVP));
        static const float kNoSun[4] = {0.f, 0.f, 1.f, 0.f}; // no sun this frame (only a bulb is traced): the sun's rays are off below
        const float*       v         = RtLight >= 0 ? Lights[(size_t)RtLight].VecType : kNoSun;
        const float  n = std::sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2]);
        const float  k = n > 1e-12f ? 1.f / n : 0.f;
        cb->Sun[0]     = v[0] * k;
        cb->Sun[1]     = v[1] * k;
        cb->Sun[2]     = n > 1e-12f ? v[2] * k : 1.f;
        cb->Sun[3]     = SunTanHalfAngle(); // the same tan(half angle) the receivers use (RtInfo[1])
        if (ViewActive)
        {
            cb->Eye[0] = ViewEye[0];
            cb->Eye[1] = ViewEye[1];
            cb->Eye[2] = ViewEye[2];
            cb->Eye[3] = 1.f;
        }
        else
        {
            cb->Eye[2] = CameraDistance;
            cb->Eye[3] = CameraDistance > 0.f ? 1.f : 0.f;
        }
        cb->Trace[0] = RtLight >= 0 ? (float)rays : 0.f;
        cb->Trace[1] = adaptive ? 1.f : 0.f;
        // cutMode: -1 = True RT (32 cutout candidates per ray, full bilinear alpha on every candidate); 0 = High/Ultra (bilinear alpha); 1 = Low/Medium (fast single-texel alpha)
        cb->Trace[2] = trueRt ? -1.f : ((RtMode == 11 || RtMode == 12) ? 1.f : 0.f);
        cb->Trace[3] = RtSet.BiasScale;
        cb->Dim[0]   = RtW;
        cb->Dim[1]   = RtH;
        cb->Dim[2]   = (RtW + scale - 1) / scale;
        cb->Dim[3]   = (RtH + scale - 1) / scale;
        cb->Misc[0]  = scale;
        // Contact hardening: the up pass steepens the filtered edge to the penumbra width the trace pass measured (the sun's cone at the blocker's distance)
        cb->Misc[1]  = (g_contactHardening.load() != 0 && RtLight >= 0 && rays >= 1) ? 1 : 0;
        cb->Misc[3]  = rowOffset; // first row of the trace band (kMaskTraceCS)
        // The traced bulbs (up to 7, in light order: the same numbering as g_RtBulbA / B), traced in this pass like the sun
        int nb = 0;
        for (int bi = 0; bi < kMaxLights && nb < 7; ++bi)
        {
            if (!(RtBulbBits & (1u << bi)) || (size_t)bi >= Lights.size())
                continue;
            const SRLight& bl = Lights[(size_t)bi];
            cb->Bulb[nb][0]   = bl.VecType[0];
            cb->Bulb[nb][1]   = bl.VecType[1];
            cb->Bulb[nb][2]   = bl.VecType[2];
            cb->Bulb[nb][3]   = bl.RangePad[0];
            ++nb;
        }
        cb->BulbInfo[0] = BulbBallFraction(); // the same ball the receivers used (RtBulbInfo[0] * Range)
        cb->BulbInfo[1] = trueRt ? 8.f : (float)std::min(std::clamp(g_bsRays.load(), 1, 4), (RtGovLevel >= 2 || RtMode == 12) ? 1 : 4);
        cb->BulbInfo[2] = trueRt ? 0.f : ((g_bsFoliage.load() != 0 && RtGovLevel < 3 && RtMode != 12) ? 0.f : 1.f); // 1 = skip leaves / grass (Low skips bulb foliage; True RT always traces foliage)
        cb->BulbInfo[3] = (float)nb;
        cb->Misc[2]     = (g_contactHardening.load() != 0 && nb > 0) ? 1 : 0; // contact hardening of the bulbs' edges in the up pass
        std::memcpy(cb->PrevVP, camMoved ? MaskPrevCam.m : camera.m, sizeof(cb->PrevVP));
        cb->Temporal[0]  = histUsable ? 1.f : 0.f;
        cb->Temporal[1]  = (histUsable && camMoved) ? 1.f : 0.f;
        cb->Temporal[2]  = (float)(MaskSampleCounter & 1023u);
        const float modeCapR = (RtMode == 12) ? 2.f : ((RtMode == 11) ? 6.f : ((RtMode == 10) ? 12.f : 16.f));
        cb->Temporal[3]  = trueRt ? (float)rays : std::min(modeCapR, std::max((camMoved ? 8.f : 16.f), (float)rays)); // a moving camera blurs the history a little with every reprojection: it is kept shorter
        cb->Temporal2[0] = changed ? 1.f : 0.f;
        cb->Temporal2[1] = s_moveSkip ? 1.f : 0.f; // a moving camera may skip converged, fully lit / shadowed pixels
        cb->Temporal2[2] = (float)nDirty;          // local changes: how many dirty boxes follow in cb->Dirty (0 = none)
        for (int bi = 0; bi < nDirty; ++bi)
        {
            const SparkyRt::DirtyBox& db = dirtyBoxes[(size_t)bi];
            for (int ax = 0; ax < 3; ++ax)
            {
                cb->Dirty[2 * bi][ax]     = db.Min[ax];
                cb->Dirty[2 * bi + 1][ax] = db.Max[ax];
            }
            const float dx = 0.5f * (db.Max[0] - db.Min[0]);
            const float dy = 0.5f * (db.Max[1] - db.Min[1]);
            const float dz = 0.5f * (db.Max[2] - db.Min[2]);
            cb->Dirty[2 * bi][3]     = std::sqrt(dx * dx + dy * dy + dz * dz); // precomputed half-diagonal r for DirtyRayCrosses
            cb->Dirty[2 * bi + 1][3] = 0.f;
        }
        cb->Denoise[3]   = accumulate ? 1u : 0u;  // only the accumulating pass writes the tile settle record
        cb->Denoise[0]   = stamp;
        cb->Denoise[1]   = denMode;
        cb->Denoise[2]   = s_denRays ? 1u : 0u;
    };
    perf.To(SparkyPerf::MaskConstants);
    fillCb(0);
    {
        // info counters of this mask pass (SparkyPerf::InfoMask*: sum / calls = the average per pass)
        int nbInfo = 0;
        for (int bi = 0; bi < kMaxLights && nbInfo < 7; ++bi)
            if ((RtBulbBits & (1u << bi)) && (size_t)bi < Lights.size())
                ++nbInfo;
        PerfAcc.Add(SparkyPerf::InfoMaskPixels,   (uint64_t)((RtW + scale - 1) / scale) * (uint64_t)((RtH + scale - 1) / scale));
        PerfAcc.Add(SparkyPerf::InfoMaskScale,    (uint64_t)scale);
        PerfAcc.Add(SparkyPerf::InfoMaskSunRays,  RtLight >= 0 ? (uint64_t)rays : 0u);
        PerfAcc.Add(SparkyPerf::InfoMaskAdaptive, adaptive ? 1u : 0u);
        PerfAcc.Add(SparkyPerf::InfoMaskBulbs,    (uint64_t)nbInfo);
        PerfAcc.Add(SparkyPerf::InfoMaskBulbRays, nbInfo > 0 ? (uint64_t)std::min(std::clamp(g_bsRays.load(), 1, 4), RtGovLevel >= 2 ? 1 : 4) : 0u);
        PerfAcc.Add(SparkyPerf::InfoMaskGovLevel, (uint64_t)std::max(RtGovLevel, 0));
        PerfAcc.Add(SparkyPerf::InfoMaskCasters,  (uint64_t)std::max<int>(RtCasterCount, 0));
        // why the converged pixel skip does or does not run: it needs HistUsable = 1, CamMoved = 0 and Changed = 0 (average per pass: 1.0 = every pass)
        PerfAcc.Add(SparkyPerf::InfoMaskHistUsable, histUsable ? 1u : 0u);
        PerfAcc.Add(SparkyPerf::InfoMaskCamMoved,   camMoved ? 1u : 0u);
        PerfAcc.Add(SparkyPerf::InfoMaskChanged,    changed ? 1u : 0u);
        PerfAcc.Add(SparkyPerf::InfoMaskDirtyBoxes, (uint64_t)nDirty);
    }

    perf.To(SparkyPerf::MaskBacklogWait);
    {
        SparkyPerf::FineScoped perfUnbind(SparkyPerf::MaskUnbindTargets);
        Ctx->SetRenderTargets(0, nullptr, nullptr, RESOURCE_STATE_TRANSITION_MODE_TRANSITION); // the depth buffer is read below
    }

    // Governor. Windows kills a GPU job that runs longer than ~2 s (TDR, 0x887A0006) and everything after that crashes, so the trace must never be ONE huge dispatch.
    // It is cut into bands; while it is timed (the first frames, after every level change, and whenever the scene pass is not cheap) every band is waited for, and when
    // the budget is used up the rest of the frame is skipped (those rows keep last frame's shadow) and the next frames trace with fewer rays. Cheap scenes run unguarded.
    // SPARKYEDIT_RT_GUARD=0 switches it off, SPARKYEDIT_RT_BUDGET_MS (default 250) is the most a frame may spend tracing.
    static const bool   s_guard    = GetEnvInt("SPARKYEDIT_RT_GUARD", 1) != 0;
    static const double s_budgetMs = (double)std::max<int>(20, (int)GetEnvInt("SPARKYEDIT_RT_BUDGET_MS", 250));
    const bool guarded = !trueRt && s_guard && (RtGovArmed || LastStats.GpuState != 2 || LastStats.GpuSceneMs > s_budgetMs / 8.0);
    auto traceT0 = std::chrono::steady_clock::now();
    auto sinceT0 = [&] { return std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - traceT0).count(); };
    if (guarded)
    {
        SparkyPerf::FineScoped perfGuardWait(SparkyPerf::MaskGuardWait); // the CPU waits for ALL the GPU work queued so far
        Ctx->Flush(); // what was queued before (depth pre pass, TLAS, earlier frames) must not count as the trace's time
        Ctx->WaitForIdle();
        const double backlogMs = sinceT0();
        if (backlogMs > s_budgetMs / 2.0)
            CrashLogf("shadow trace: the GPU work queued BEFORE the trace (depth pre pass, TLAS update, earlier frames) took %.0f ms to finish: that is what is slow, not the trace", backlogMs);
        if (CheckDeviceLost("before the shadow trace"))
            return false;
        traceT0 = std::chrono::steady_clock::now(); // the trace's own time starts here
    }

    perf.To(SparkyPerf::MaskDepthResolve);
    const Uint32 hw = (Uint32)((RtW + scale - 1) / scale), hh = (Uint32)((RtH + scale - 1) / scale);
    // Pass 0: the nearest depth of every pixel, resolved once (see kMaskResolveCS)
    DispatchComputeAttribs da;
    {
        SparkyPerf::FineLap dl(SparkyPerf::MaskDepthSetup);
        Ctx->SetPipelineState(MaskDepthPso);
        Ctx->CommitShaderResources(MaskDepthSrb, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
        da.ThreadGroupCountX = ((Uint32)RtW + 7) / 8;
        da.ThreadGroupCountY = ((Uint32)RtH + 7) / 8;
        da.ThreadGroupCountZ = 1;
        dl.To(SparkyPerf::MaskDepthDispatch);
        Ctx->DispatchCompute(da);
    }
    GpuSub(SparkyPerf::GpuMaskDepthResolve);

    bool histUsableAfter = accumulate; // false when the trace was cut short: the rows that were not traced hold older data than the history assumes
    perf.To(SparkyPerf::MaskTrace);
    {
        const Uint32 groupsY     = (hh + 7) / 8;
        // The trace is cut into bands so no single dispatch can run long enough for a TDR (see the governor above). Every cut costs a dispatch, a barrier, a timestamp and a tail where the
        // GPU waits for the slowest rays (a band with nothing to trace still costs ~0.035 ms in the log: 16 of them are ~0.5 ms a frame). A frame that continues a usable history in a
        // scene that did not change only adds 1 - 2 rays per pixel, so it needs far fewer cuts; everything else (no history, changes, a guarded frame) keeps all 16.
        // SPARKYEDIT_RT_BANDS=n (1..16) forces the count for testing.
        static const int s_bandsEnv = GetEnvInt("SPARKYEDIT_RT_BANDS", 0);
        const Uint32     kBands     = s_bandsEnv >= 1 ? (Uint32)std::min(s_bandsEnv, 16) : ((!guarded && histUsable && !changed) ? 1u : 16u);
        const Uint32 rowsPerBand = std::max<Uint32>(1, (groupsY + kBands - 1) / kBands);
        bool         cutShort    = false;
        int          bandsDone   = 0;
        const auto   bandT0      = std::chrono::steady_clock::now();
        for (Uint32 g0 = 0; g0 < groupsY; g0 += rowsPerBand)
        {
            const Uint32 n = std::min(rowsPerBand, groupsY - g0);
            SparkyPerf::FineLap bl(SparkyPerf::MaskTraceCb); // per band: constants / pipeline + commit / dispatch / guarded wait (ends with the iteration)
            fillCb((int)(g0 * 8));
            bl.To(SparkyPerf::MaskTraceCommit);
            Ctx->SetPipelineState(still ? MaskTraceStillPso.RawPtr() : MaskTracePso.RawPtr());
            Ctx->CommitShaderResources(still ? MaskTraceStillSrb[w].RawPtr() : MaskTraceSrb[w].RawPtr(), RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
            da.ThreadGroupCountX = (hw + 7) / 8;
            da.ThreadGroupCountY = n;
            da.ThreadGroupCountZ = 1;
            bl.To(SparkyPerf::MaskTraceDispatch);
            Ctx->DispatchCompute(da);
            GpuSub(SparkyPerf::GpuMaskBand00 + std::min<int>((int)(g0 / rowsPerBand), 15)); // GPU timing: this band's own time
            ++bandsDone;
            if (guarded)
            {
                bl.To(SparkyPerf::MaskTraceGuardWait);
                Ctx->Flush();
                Ctx->WaitForIdle();
                if (CheckDeviceLost("shadow trace band"))
                    return false; // the GPU is gone: no more GPU calls this frame
                if (g0 + n < groupsY && sinceT0() > s_budgetMs)
                {
                    cutShort = true; // out of budget: the remaining rows keep last frame's shadow
                    histUsableAfter = false;
                    break;
                }
            }
        }
        PerfAcc.Add(SparkyPerf::InfoMaskGuarded,  guarded ? 1u : 0u);
        PerfAcc.Add(SparkyPerf::InfoMaskBands,    (uint64_t)bandsDone);
        PerfAcc.Add(SparkyPerf::InfoMaskCutShort, cutShort ? 1u : 0u);
        perf.To(SparkyPerf::MaskGovernor);
        if (guarded)
        {
            const double ms = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - bandT0).count();
            if (cutShort || ms > s_budgetMs)
            {
                if (RtGovLevel < 4)
                {
                    ++RtGovLevel;
                    CrashLogf("shadow trace governor: %s (%.0f ms for the trace, budget %.0f ms) -> quality level %d", cutShort ? "frame cut short" : "over budget", ms, s_budgetMs, RtGovLevel);
                }
                RtGovCalm  = 0;
                RtGovArmed = true;
            }
            else
            {
                RtGovArmed = RtGovArmed && ms > s_budgetMs / 8.0; // a cheap frame: from now on only timed while the scene pass is not cheap
                if (RtGovLevel > 0 && ms < s_budgetMs * 0.15 && ++RtGovCalm > 120)
                {
                    --RtGovLevel; // try the better level again; the next frame is timed
                    RtGovCalm  = 0;
                    RtGovArmed = true;
                }
                else if (ms >= s_budgetMs * 0.15)
                    RtGovCalm = 0;
            }
        }
        else if (RtGovLevel > 0 && ++RtGovCalm > 240) // unguarded = the scene pass is cheap: recover
        {
            --RtGovLevel;
            RtGovCalm  = 0;
            RtGovArmed = true;
        }
    }
    // The denoiser: along x, then along y, over the reduced grid
    perf.To(SparkyPerf::MaskDenoise);
    {
        SparkyPerf::FineLap dn(SparkyPerf::MaskDenoiseH);
        Ctx->SetPipelineState(MaskBlurHPso);
        Ctx->CommitShaderResources(MaskBlurHSrb[w], RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
        da.ThreadGroupCountX = MaskBlurV2 ? (hw + 31) / 32 : (hw + 7) / 8; // the tile flag aware denoiser: 32 x 8 texels per group along x, 8 x 32 along y
        da.ThreadGroupCountY = (hh + 7) / 8;
        da.ThreadGroupCountZ = 1;
        Ctx->DispatchCompute(da);
        GpuSub(SparkyPerf::GpuMaskDenoiseH);
        dn.To(SparkyPerf::MaskDenoiseV);
        Ctx->SetPipelineState(MaskBlurVPso);
        Ctx->CommitShaderResources(MaskBlurVSrb[w], RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
        if (MaskBlurV2)
        {
            da.ThreadGroupCountX = (hw + 7) / 8;
            da.ThreadGroupCountY = (hh + 31) / 32;
        }
        Ctx->DispatchCompute(da);
        GpuSub(SparkyPerf::GpuMaskDenoiseV);
    }
    if (scale > 1)
    {
        perf.To(SparkyPerf::MaskUpsample);
        Ctx->SetPipelineState(MaskUpPso);
        Ctx->CommitShaderResources(MaskUpSrb[w], RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
        da.ThreadGroupCountX = ((Uint32)RtW + 7) / 8;
        da.ThreadGroupCountY = ((Uint32)RtH + 7) / 8;
        Ctx->DispatchCompute(da);
        GpuSub(SparkyPerf::GpuMaskUpsample);
    }

    perf.To(SparkyPerf::MaskRebind);
    SparkyPerf::FineLap rb(SparkyPerf::MaskRebindTargets);
    Ctx->SetRenderTargets(1, &rtv, dsv, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
    rb.To(SparkyPerf::MaskRebindViewport);
    Viewport vp;
    vp.TopLeftX = 0.f;
    vp.TopLeftY = 0.f;
    vp.Width    = (float)RtW;
    vp.Height   = (float)RtH;
    Ctx->SetViewports(1, &vp, (Uint32)RtW, (Uint32)RtH);
    Rect scissor;
    scissor.left   = 0;
    scissor.top    = 0;
    scissor.right  = RtW;
    scissor.bottom = RtH;
    Ctx->SetScissorRects(1, &scissor, (Uint32)RtW, (Uint32)RtH);
    rb.To(SparkyPerf::kNone);
    if (accumulate)
    {
        MaskPing         = w; // this frame's result is the next frame's history
        MaskHistValid    = histUsableAfter;
        MaskHistSerial   = MaskFrameSerial;
        MaskPrevCam      = camera;
        MaskPrevCamValid = true;
        MaskPrevKey      = key;
        ++MaskSampleCounter;
    }
    MaskDenForeign = !accumulate; // a later pass of a frame leaves MaskDen with another depth buffer's mask: the next first pass must denoise every group
    MaskLive = true;
    return true;
}
