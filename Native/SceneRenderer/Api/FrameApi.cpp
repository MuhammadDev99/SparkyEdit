// Api/FrameApi.cpp: frame control and statistics (SR_BeginFrame, SR_EndFrame, SR_Redraw, SR_Clear, SR_GetFrameStats, shadow perf). Split out of the former SceneRenderer.cpp; the code is unchanged.
#include "Internal/RendererContext.h"

#include <algorithm>
#include <cstdio>
#include <string>
#include <vector>

SR_API void SR_BeginFrame(SRRenderer* r, int canvasWidth, int canvasHeight)
{
    if (!r)
        return;
    r->Draws.clear();
    r->FrameTextVertices.clear();
    r->FrameParticles.clear();
    r->FrameEmitters.clear();
    r->FramePictures.clear();
    r->FrameGrids.clear();
    r->FrameSceneLights.clear();
    r->TextVbDirty = false;
    ++r->FrameId;
    r->CanvasW = canvasWidth > 0 ? canvasWidth : 1920;
    r->CanvasH = canvasHeight > 0 ? canvasHeight : 1080;
}

SR_API void SR_EndFrame(SRRenderer* r)
{
    CtxLock     ctxLock;
    NativeScope scope("SR_EndFrame");
    const bool  heapDue = DiagHeapFrameDue();
    if (heapDue)
        DiagHeapCheck("start of SR_EndFrame", false);
    if (r && r->Swap)
        GuardedCall("SR_EndFrame", [&] { r->Draw(true); });
    if (heapDue)
        DiagHeapCheck("end of SR_EndFrame", false);
}

SR_API void SR_GetFrameStats(SRRenderer* r, SRFrameStats* out)
{
    if (r && out)
        *out = r->LastStats;
}

// ShadowPerformance log (ShadowPerf.h): number of phases, their names, and the totals since the start (nanoseconds + calls).
SR_API int SR_ShadowPerfCount()
{
    return SparkyPerf::PhaseCount;
}

SR_API const char* SR_ShadowPerfName(int phase)
{
    return SparkyPerf::PhaseName(phase);
}

// Kept for the old host: the CPU leaves of the original log are no longer the first N phases (see SR_ShadowPerfInCpuSum), so this is the number of phases flagged as such.
SR_API int SR_ShadowPerfCpuShadowCount()
{
    int n = 0;
    for (int i = 0; i < SparkyPerf::PhaseCount; ++i)
        n += SparkyPerf::PhaseInCpuSum(i);
    return n;
}

SR_API int SR_ShadowPerfParent(int phase)
{
    return SparkyPerf::PhaseParent(phase);
}

SR_API int SR_ShadowPerfKind(int phase)
{
    return SparkyPerf::PhaseKind(phase);
}

SR_API int SR_ShadowPerfInCpuSum(int phase)
{
    return SparkyPerf::PhaseInCpuSum(phase);
}

SR_API const char* SR_ShadowPerfDesc(int phase)
{
    return SparkyPerf::PhaseDesc(phase);
}

// Cost category of a phase: 0 scene (needed with shadows off too), 1 shadow exclusive (only exists because of shadows), 2 shadow shared (holds shadow and unrelated work: use a delta against Off).
SR_API int SR_ShadowPerfCategory(int phase)
{
    return SparkyPerf::PhaseCategory(phase);
}

// GPU phases split by shadow state (0 off, 1 pre pass only, 2 full): the totals since the renderer was made for that state (ns / calls, only settled frames) and the biggest sample since the
// last call (reading resets it). Returns how many phases it wrote.
SR_API int SR_ShadowPerfReadState(SRRenderer* r, int state, uint64_t* ns, uint64_t* calls, uint64_t* maxNs, int capacity)
{
    if (!r || !ns || !calls || state < 0 || state >= SparkyPerf::kStateCount)
        return 0;
    const int n = std::min(capacity, (int)SparkyPerf::PhaseCount);
    for (int i = 0; i < n; ++i)
    {
        ns[i]    = r->PerfAcc.SNs[state][i].load(std::memory_order_relaxed);
        calls[i] = r->PerfAcc.SCalls[state][i].load(std::memory_order_relaxed);
        if (maxNs)
            maxNs[i] = r->PerfAcc.SMax[state][i].exchange(0, std::memory_order_relaxed);
    }
    return n;
}

// The sample histogram of one GPU phase in one state (counts per bucket, since the renderer was made): 4 buckets per octave, bucket 0 = under 1 us, bucket b starts at 1 us * 2^((b - 1) / 4).
// Returns the number of buckets written (SparkyPerf::kHistBuckets = 128 at most).
SR_API int SR_ShadowPerfReadHist(SRRenderer* r, int state, int phase, uint32_t* buckets, int capacity)
{
    if (!r || !buckets || state < 0 || state >= SparkyPerf::kStateCount || phase < 0 || phase >= SparkyPerf::PhaseCount)
        return 0;
    const int n = std::min(capacity, (int)SparkyPerf::kHistBuckets);
    for (int i = 0; i < n; ++i)
        buckets[i] = r->PerfAcc.Hist[state][phase][i].load(std::memory_order_relaxed);
    return n;
}

SR_API int SR_ShadowPerfReadMax(SRRenderer* r, uint64_t* maxNs, int capacity)
{
    if (!r || !maxNs)
        return 0;
    const int n = std::min(capacity, (int)SparkyPerf::PhaseCount);
    for (int i = 0; i < n; ++i)
        maxNs[i] = r->PerfAcc.Max[i].exchange(0, std::memory_order_relaxed);
    return n;
}

SR_API double SR_ShadowPerfTimerCostNs()
{
    return SparkyPerf::TimerCostNs();
}

SR_API const char* SR_GetEffectChainDiag(SRRenderer* r)
{
    return r ? r->FxDiag.c_str() : "";
}

SR_API void SR_SetAsyncPipelines(SRRenderer* r, int on)
{
    if (r)
        r->AsyncPipelinesWanted = on != 0;
}

SR_API int SR_PollPipelines(SRRenderer* r)
{
    if (!r)
        return 0;
    r->CheckPendingPipelines(); // no frame needed: a paused viewer renders none, and the finished-check used to run only inside one
    const uint64_t n  = r->PsoReadyEvents;
    r->PsoReadyEvents = 0;
    return n > 0x7fffffffull ? 0x7fffffff : (int)n;
}

SR_API int SR_PendingPipelines(SRRenderer* r)
{
    return r ? (int)r->PsoPendingKeys.size() : 0;
}

SR_API const char* SR_GetEffectCompileReport(SRRenderer* r)
{
    static thread_local std::string report;
    report.clear();
    if (!r)
        return report.c_str();
    for (const std::string& line : r->PsoEvents)
    {
        report += line;
        report += '\n';
    }
    r->PsoEvents.clear();
    char tail[96];
    std::snprintf(tail, sizeof(tail), "S pending=%d held=%llu\n", (int)r->PsoPendingKeys.size(), (unsigned long long)r->PsoHeldLayers);
    r->PsoHeldLayers = 0;
    report += tail;
    return report.c_str();
}

SR_API const char* SR_GetEffectClassReport(SRRenderer* r)
{
    static thread_local std::string report;
    report.clear();
    if (!r)
        return report.c_str();
    std::vector<int> ids;
    for (const auto& kv : r->ShaderEffects)
        ids.push_back(kv.first);
    std::sort(ids.begin(), ids.end());
    int samples = 0, host = 0, pad = 0, anim = 0;
    for (int id : ids)
    {
        const ShaderEffect& fx = r->ShaderEffects[id];
        report += fx.ClassLine;
        report += '\n';
        if (fx.GpuGaussian)
            ++host;
        else if (fx.SamplesInput)
            ++samples;
        pad += fx.UsesPad ? 1 : 0;
        anim += fx.Animated ? 1 : 0;
    }
    report += "SUMMARY registered=" + std::to_string(ids.size()) + " samples=" + std::to_string(samples) + " pointwise=" + std::to_string((int)ids.size() - samples - host) + " host=" + std::to_string(host) +
              " pad=" + std::to_string(pad) + " animated=" + std::to_string(anim) + "\n";
    return report.c_str();
}

SR_API int SR_ShadowPerfTopDraws(SRRenderer* r, int capacity, int* mesh, int* pass, int* cls, uint32_t* tris, uint64_t* ns, uint64_t* calls, uint64_t* maxNs)
{
    if (!r || capacity <= 0 || !mesh || !pass || !cls || !tris || !ns || !calls || !maxNs)
        return 0;
    std::vector<SparkyPerf::DrawStat> top((size_t)capacity);
    const int n = r->PerfAcc.DrawProf.TakeTop(capacity, top.data());
    for (int i = 0; i < n; ++i)
    {
        mesh[i]  = top[(size_t)i].Mesh;
        pass[i]  = top[(size_t)i].Pass;
        cls[i]   = top[(size_t)i].Cls;
        tris[i]  = top[(size_t)i].Tris;
        ns[i]    = top[(size_t)i].Ns;
        calls[i] = top[(size_t)i].Calls;
        maxNs[i] = top[(size_t)i].Max;
    }
    return n;
}

SR_API int SR_ShadowPerfRead(SRRenderer* r, uint64_t* ns, uint64_t* calls, int capacity)
{
    if (!r || !ns || !calls)
        return 0;
    const int n = std::min(capacity, (int)SparkyPerf::PhaseCount);
    for (int i = 0; i < n; ++i)
    {
        ns[i]    = r->PerfAcc.Ns[i].load(std::memory_order_relaxed);
        calls[i] = r->PerfAcc.Calls[i].load(std::memory_order_relaxed);
    }
    return n;
}

SR_API void SR_Redraw(SRRenderer* r)
{
    CtxLock     ctxLock;
    NativeScope scope("SR_Redraw");
    if (r && r->Swap)
        GuardedCall("SR_Redraw", [&] { r->Draw(false); }); // the canvas texture is still there: just scale it into the resized window
}

SR_API void SR_Clear(SRRenderer* r)
{
    CtxLock     ctxLock;
    NativeScope scope("SR_Clear");
    if (!r || !r->Swap)
        return;
    r->Draws.clear();
    r->FrameTextVertices.clear();
    r->FrameParticles.clear();
    r->FrameEmitters.clear();
    r->FramePictures.clear();
    r->FrameGrids.clear();
    r->FrameSceneLights.clear();
    r->TextVbDirty = false;
    r->Draw(true); // no layers: a black canvas
    r->Slots.clear(); // frees the textures; Diligent keeps them alive until the GPU has finished with them
}
