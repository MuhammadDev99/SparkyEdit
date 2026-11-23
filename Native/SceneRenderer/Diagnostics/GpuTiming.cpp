// Diagnostics/GpuTiming.cpp: GPU timestamp queries and their read back. Split out of the former SceneRenderer.cpp.
#include "Internal/RendererContext.h"

// ===================== GPU timing =====================
// Four timestamps per frame (0 start, 1 after the ray tracing setup, 2 after the scene pass, 3 before Present) in a ring of kGpuRing frames, plus "sub" timestamps inside the
// scene pass (between 1 and 2) and inside the blit (between 2 and 3). The results are read a few frames late and never waited for, so measuring costs next to nothing.
// SPARKYEDIT_GPU_TIMING=0 switches it off. SPARKYEDIT_SHADOW_PERF_DRAWS=1 adds timestamps around a rotating sample of the individual draws (see GpuSubDraw).
void SRRenderer::GpuInit()
{
    GpuTiming      = false;
    GpuDrawProfile = GetEnvInt("SPARKYEDIT_SHADOW_PERF_DRAWS", 0) != 0;
    if (GetEnvInt("SPARKYEDIT_GPU_TIMING", 1) == 0 || !Device)
        return;
    if (Device->GetDeviceInfo().Features.TimestampQueries != DEVICE_FEATURE_STATE_ENABLED)
        return;
    for (GpuSlot& s : GpuRing)
    {
        for (RefCntAutoPtr<IQuery>& q : s.Q)
        {
            QueryDesc qd;
            qd.Name = "Sparky GPU timestamp";
            qd.Type = QUERY_TYPE_TIMESTAMP;
            Device->CreateQuery(qd, &q);
            if (!q)
                return; // GpuTiming stays false
        }
    }
    GpuTiming = true;
    LastStats.GpuState = 1;
}

void SRRenderer::GpuBegin()
{
    GpuFrameOpen = false;
    if (!GpuTiming || g_deviceLost || DeviceLost)
        return;
    GpuSlot& s = GpuRing[GpuCur];
    if (s.Pending)
        return; // the GPU is more than kGpuRing frames behind: this frame is simply not measured (a query must be read before it is written again)
    s.Marked        = 0;
    s.N             = 0;
    s.CostState     = -1;
    s.CostSettled   = false;
    s.FinalQ        = FinalQuality; // Stage 9: the governor ignores export frames
    std::memset(s.Aux, 0, sizeof(s.Aux));
    for (int& f : s.Fixed)
        f = -1;
    GpuFrameOpen    = true;
}

void SRRenderer::GpuMark(int i)
{
    if (!GpuFrameOpen || g_deviceLost || DeviceLost)
        return;
    GpuSlot& s = GpuRing[GpuCur];
    if (s.Marked & (1u << i))
        return;
    {
        SparkyPerf::Scoped perfQ(SparkyPerf::GpuTimestampRecord);
        Ctx->EndQuery(s.Q[s.N]);
    }
    s.Fixed[i]  = s.N;
    // the time since the last sub timestamp up to the end of the scene pass is the MSAA resolve; up to the last timestamp of the blit it is the blit's tail
    s.Tag[s.N]  = i == 2 ? SparkyPerf::GpuResolve : (i == 3 ? SparkyPerf::GpuBlitTail : -1);
    s.Aux[s.N]  = 0;
    ++s.N;
    s.Marked |= 1u << i;
}

// A timestamp INSIDE the scene pass (between fixed timestamps 1 and 2) or INSIDE the blit (between 2 and 3): the GPU time since the previous timestamp is added to `phase`
// (a SparkyPerf::Gpu* phase) and to every parent of it. Written in order, any number of times per frame (the time of the same phase adds up). Ignored anywhere else.
// The sub phases add up exactly to GpuScenePass / GpuBlit. Room is kept for the fixed timestamps; when the frame runs out of room the rest is folded into the next one.
// (phaseIfFirst is not used any more: kept so older callers still compile.)
void SRRenderer::GpuSub(int phase, int phaseIfFirst)
{
    (void)phaseIfFirst;
    GpuSubDraw(phase, 0);
}

// GpuSub for one profiled draw: the segment (everything since the previous timestamp: this draw's state changes and its draw call) also goes to the per draw table.
void SRRenderer::GpuSubDraw(int phase, uint64_t aux)
{
    if (!GpuFrameOpen || g_deviceLost || DeviceLost)
        return;
    GpuSlot& s = GpuRing[GpuCur];
    const bool inScene = s.Fixed[1] >= 0 && s.Fixed[2] < 0;
    const bool inBlit  = s.Fixed[2] >= 0 && s.Fixed[3] < 0;
    if ((!inScene && !inBlit) || s.N >= kGpuMaxMarks - 2)
        return;
    {
        SparkyPerf::Scoped perfQ(SparkyPerf::GpuTimestampRecord);
        Ctx->EndQuery(s.Q[s.N]);
    }
    s.Tag[s.N] = phase;
    s.Aux[s.N] = aux;
    ++s.N;
}

void SRRenderer::GpuEnd()
{
    if (!GpuTiming || g_deviceLost || DeviceLost)
    {
        GpuFrameOpen = false;
        return;
    }
    if (GpuFrameOpen)
    {
        GpuSlot& s = GpuRing[GpuCur];
        if (s.Marked == 15u && s.N <= kGpuMaxMarks)
        {
            s.Pending = true;
            s.Seq     = ++GpuSeq;
            GpuCur    = (GpuCur + 1) % kGpuRing;
        }
        GpuFrameOpen = false;
    }
    Ctx->FinishFrame(); // D3D11: closes the frame's disjoint timestamp query, without it no timestamp ever resolves
    GpuPoll();
}

void SRRenderer::GpuPoll()
{
    if (g_deviceLost || DeviceLost)
        return;
    // Oldest first: GpuCur is the next slot to be written, so it is also the oldest one
    for (int k = 0; k < kGpuRing; ++k)
    {
        GpuSlot& s = GpuRing[(GpuCur + k) % kGpuRing];
        if (!s.Pending)
            continue;
        QueryDataTimestamp d[kGpuMaxMarks];
        const int          n = s.N;
        bool ready = true;
        for (int i = 0; i < n && ready; ++i)
            ready = s.Q[i]->GetData(&d[i], sizeof(d[i]), false);
        if (!ready)
            break; // later frames are not ready either
        for (int i = 0; i < n; ++i)
            s.Q[i]->GetData(&d[i], sizeof(d[i]), true); // release the results, the queries can be written again

        s.Pending = false;
        const Uint64 f = d[0].Frequency;
        bool ok = f != 0;
        for (int i = 1; i < n && ok; ++i)
            ok = d[i].Frequency == f && d[i].Counter >= d[i - 1].Counter;
        if (!ok)
            continue; // a disjoint frame (clock change / power state): no valid numbers for it
        // the four fixed timestamps (positions in the sequence; the sub timestamps sit between 1 and 2 (scene pass) and between 2 and 3 (blit))
        const Uint64 c0 = d[s.Fixed[0]].Counter, c1 = d[s.Fixed[1]].Counter, c2 = d[s.Fixed[2]].Counter, c3 = d[s.Fixed[3]].Counter;
        const double toMs = 1000.0 / (double)f;
        LastStats.GpuShadowMs = (double)(c1 - c0) * toMs;
        LastStats.GpuSceneMs  = (double)(c2 - c1) * toMs;
        LastStats.GpuBlitMs   = (double)(c3 - c2) * toMs;
        LastStats.GpuTotalMs  = LastStats.GpuShadowMs + LastStats.GpuSceneMs + LastStats.GpuBlitMs;
        LastStats.GpuState    = 2;
        // nanoseconds for the ShadowPerformance log (one sample per measured frame)
        const double toNs = 1e9 / (double)f;
        PerfAcc.Add(SparkyPerf::GpuTlasBuild, (uint64_t)((double)(c1 - c0) * toNs));
        PerfAcc.Add(SparkyPerf::GpuScenePass, (uint64_t)((double)(c2 - c1) * toNs));
        PerfAcc.Add(SparkyPerf::GpuBlit,      (uint64_t)((double)(c3 - c2) * toNs));
        // Every segment between two neighbouring timestamps inside the scene pass / the blit goes to its phase AND to every parent of it (so GpuMaskTrace is the sum of its bands,
        // GpuSceneSetup the sum of clear + light upload, ...). GpuScenePass / GpuBlit have their own exact fixed timestamps above: the climb stops below them.
        // The sums of one frame are added once per phase, so "calls" of a GPU phase = measured frames in which it ran and its max = the worst frame.
        uint64_t frameNs[SparkyPerf::PhaseCount];
        bool     touched[SparkyPerf::PhaseCount];
        std::memset(frameNs, 0, sizeof(frameNs));
        std::memset(touched, 0, sizeof(touched));
        auto addSegments = [&](int kFrom, int kTo) {
            for (int j = kFrom; j <= kTo && j < n; ++j)
            {
                if (j < 1 || s.Tag[j] < 0)
                    continue;
                const uint64_t ns = (uint64_t)((double)(d[j].Counter - d[j - 1].Counter) * toNs);
                for (int q = s.Tag[j]; q >= 0 && q != SparkyPerf::GpuScenePass && q != SparkyPerf::GpuBlit; q = SparkyPerf::PhaseParent(q))
                {
                    frameNs[q] += ns;
                    touched[q] = true;
                }
                if (s.Aux[j] != 0)
                    PerfAcc.DrawProf.Add(s.Aux[j], ns);
            }
        };
        addSegments(s.Fixed[1] + 1, s.Fixed[2]);
        addSegments(s.Fixed[2] + 1, s.Fixed[3]);
        for (int p = 0; p < SparkyPerf::PhaseCount; ++p)
            if (touched[p])
                PerfAcc.Add(p, frameNs[p]);
        // Stage 9: the governor is fed the effect GPU time of this frame (multi pass textures + effect layers' own draws); frames without any effect work do not count
        {
            const uint64_t fxNs = frameNs[SparkyPerf::GpuMpPasses] + frameNs[SparkyPerf::GpuFlatFx];
            if (s.FinalQ)
                GovernorFeed(0.0, true);
            else if (fxNs > 0)
                GovernorFeed((double)fxNs / 1e6, false);
        }
        // The same GPU samples again, filed by the shadow state the frame was recorded in (off / pre pass only / full), skipping the frames right after a state change.
        // These are what the host's [ShadowCost] block compares: per state average, min / median / p99 (histogram) and max.
        if (s.CostState >= 0 && s.CostSettled)
        {
            PerfAcc.AddState(s.CostState, SparkyPerf::GpuTlasBuild, (uint64_t)((double)(c1 - c0) * toNs));
            PerfAcc.AddState(s.CostState, SparkyPerf::GpuScenePass, (uint64_t)((double)(c2 - c1) * toNs));
            PerfAcc.AddState(s.CostState, SparkyPerf::GpuBlit,      (uint64_t)((double)(c3 - c2) * toNs));
            for (int p = 0; p < SparkyPerf::PhaseCount; ++p)
                if (touched[p])
                    PerfAcc.AddState(s.CostState, p, frameNs[p]);
        }
    }
}
