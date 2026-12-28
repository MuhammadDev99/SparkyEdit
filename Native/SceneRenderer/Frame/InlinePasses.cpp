// Frame/InlinePasses.cpp: the effect passes of adjustment layers and isolated 3D objects.
//
// Adjustment layers (the source is a snapshot of the canvas) and isolated 3D objects (the source is the isolate target) cannot be drawn by PrepareChainPasses: their source only exists when the canvas pass reaches
// them. The canvas pass already has to stop for them (it unbinds the canvas to copy / resolve it), so their texture passes run at that very moment:
//
//     InlineChainWanted  (CPU only)  the plan has 2+ passes and nothing the inline path cannot do. (ic.OnePass: the plan has ONE pass, the caller draws it with GetOnePassPso)
//     InlineChainRun                 draws every pass but the last into pool textures at the canvas' size (x SPARKYEDIT_FX_QUALITY in preview), the canvas stays unbound
//     (the caller)                   binds the canvas again and draws the LAST pass with ic.Pso, reading ic.Srb (a pool texture, Mode.x = -1)
//     InlineChainEnd                 gives the last texture back to the pool
//
// Same rules as Frame/PassExecutor.cpp: Fetch() = this pass's input, no effect re-runs another, each pass uploads only its own effects' values and masks, premultiplied RGBA16F textures, nothing silent:
// whatever is not drawn as passes carries a named reason (ic.Why) that DiagInlineLayer prints. Adjustment layers and isolated objects never have room around the picture (the scene builder gives them no pad),
// so every pass is canvas sized and the pass's uv IS the canvas' uv. A chain with a pad effect that nevertheless carries room does nothing (named in ic.Why), and so does the scene view (the world is
// shown, not the picture; those layers are not drawn at all there).
// A Gaussian Blur in the chain is a NODE at its real position (SRRenderer::RunHostBlurPass, Frame/GaussianBlur.cpp), run here with the canvas unbound like every other texture pass: it blurs the snapshot /
// the object's picture when it comes first, else the texture of the pass before it. A chain that ENDS with a blur has an empty last pass ("present"): the canvas pass draws the blur's result with the plain layer
// pipeline (ic.Present, ic.Pso = Pso).
#include "Internal/RendererContext.h"

#include <algorithm>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <string>

namespace
{
    constexpr int   kMinPassDim    = 64;
    constexpr int   kMaxPassDim    = 4096;  // preview cap (export = the canvas' own size)
    constexpr int   kBucket        = 64;
    constexpr int   kMaxExportDim  = 16384;
    constexpr int   kPadFloat      = 7;     // keep in step with PassExecutor.cpp / MotionBlurMotion.PadFloat

    int RoundUpBucket(int target, int cap)
    {
        cap          = std::max(cap, 1);
        const int lo = std::min(kMinPassDim, cap);
        target       = std::min(std::max(target, lo), cap);
        return std::min(((target + kBucket - 1) / kBucket) * kBucket, cap);
    }
} // namespace

bool SRRenderer::InlineChainWanted(const DrawCmd& d, PlanSource kind, InlineChain& ic)
{
    ic = InlineChain{};
    if (!Device || !Ctx || !Pso || !Dummy || ShaderEffects.empty() || d.FxCount <= 0)
        return false;
    if (GetEnvInt("SPARKYEDIT_FX_PASSES", 1) == 0)
        return false; // diagnostics: the pass renderer is off (see PassExecutor.cpp)

    PlanInput pin;
    pin.FxIds        = d.FxIds;
    pin.Count        = std::min(d.FxCount, (int)kMaxFx);
    pin.Source       = kind;
    pin.InTransition = false;
    pin.DepthOrView  = false;
    const PassPlan plan = PlanChain(pin, [this](int id) { return FxClassOf(id); });
    ic.Passes           = (int)plan.Passes.size();
    if (plan.Passes.empty())
        return false; // nothing usable in the chain: the caller's usual "no usable effect" handling applies
    // room around the picture on a layer that has none by construction: the layer does nothing rather than draw a stretched picture
    for (int e = 0; e < pin.Count; ++e)
    {
        const FxClass fc = FxClassOf(d.FxIds[e]);
        if (!fc.Known || fc.Failed || !fc.UsesPad)
            continue;
        if (d.FxParams[e][kPadFloat] > 0.f || d.FxParams[e][kPadFloat + 1] > 0.f)
        {
            ic.Why = "a pad effect with room on an adjustment layer / 3D object (the scene builder gives these no room)";
            return false;
        }
    }
    if (plan.Passes.size() < 2)
    {
        ic.OnePass = true; // that one pass is drawn with GetOnePassPso
        return false;
    }
    // the pipeline of the last pass must build, or the layer would be drawn with nothing
    // A chain that ends with a Gaussian Blur has an empty last pass (the plain layer pipeline draws the blur's result): nothing to build.
    if (!plan.Passes.back().IsPresent)
    {
        const PlanPass&  last = plan.Passes.back();
        std::vector<int> lastIds;
        for (int fx : last.Fx)
            lastIds.push_back(d.FxIds[fx]);
        FxMask          lastKept;
        const uint64_t  wait0   = PsoWaitCount;
        IPipelineState* lastPso = GetPassPso(lastIds.data(), (int)lastIds.size(), 1, &lastKept);
        if (!lastPso || lastKept.none())
        {
            // still compiling in the background (not failed): the caller draws the layer without effects for now
            ic.Compiling = PsoWaitCount != wait0;
            ic.Why       = ic.Compiling ? "the last pass is still compiling (the layer is drawn without its effects until it is ready)" : "the last pass could not be built";
            return false;
        }
    }
    ic.Wanted = true;
    return true;
}

bool SRRenderer::InlineChainRun(const DrawCmd& d, PlanSource kind, IShaderResourceBinding* srcSrb, float srcLayout, IBuffer* cbuf, InlineChain& ic)
{
    struct StageRestore
    {
        const char* Prev = g_stage;
        ~StageRestore() { g_stage = Prev; }
    } stageRestore;
    g_stage = "InlineChainRun (adjustment layer / isolated object passes)";
    ic.Ok = false;
    if (!ic.Wanted || !srcSrb || !cbuf)
    {
        ic.Why = "the layer's source or constant buffer is not available";
        return false;
    }

    PlanInput pin;
    pin.FxIds        = d.FxIds;
    pin.Count        = std::min(d.FxCount, (int)kMaxFx);
    pin.Source       = kind;
    pin.InTransition = false;
    pin.DepthOrView  = false;
    const PassPlan plan = PlanChain(pin, [this](int id) { return FxClassOf(id); });
    if (plan.Passes.size() < 2)
    {
        ic.Why = "the plan changed since InlineChainWanted";
        return false;
    }

    // ---- the pipeline of the last pass first: when it cannot be built the layer is not worth any texture pass
    const PlanPass&  last = plan.Passes.back();
    std::vector<int> lastIds;
    for (int fx : last.Fx)
        lastIds.push_back(d.FxIds[fx]);
    FxMask          lastKept;
    const bool      present = last.IsPresent; // Stage 6: the chain ends with a Gaussian Blur
    IPipelineState* lastPso = present ? Pso.RawPtr() : GetPassPso(lastIds.data(), (int)lastIds.size(), 1, &lastKept);
    if (!lastPso || (!present && lastKept.none()))
    {
        ic.Why = "the last pass could not be built";
        return false;
    }

    // ---- size: the canvas (preview: x quality, rounded up to a multiple of 64, at most 4096; export: the canvas' own size)
    const int fullW = CanvasW > 0 ? CanvasW : RtW, fullH = CanvasH > 0 ? CanvasH : RtH;
    if (fullW <= 0 || fullH <= 0)
    {
        ic.Why = "no canvas size";
        return false;
    }
    int W = 0, H = 0;
    if (FinalQuality)
    {
        W = std::min(fullW, kMaxExportDim);
        H = std::min(fullH, kMaxExportDim);
    }
    else
    {
        const float q = FxQualityEffective(); // Stage 9: x the governor's step
        W             = RoundUpBucket((int)std::ceil((float)fullW * q), std::min(fullW, kMaxPassDim));
        H             = RoundUpBucket((int)std::ceil((float)fullH * q), std::min(fullH, kMaxPassDim));
    }
    // ---- budget: textures other layers hold right now (busy) + what this layer holds at once (the input of a pass and its output: 2, one when there is a single texture pass)
    const int      texPasses = (int)plan.Passes.size() - 1;
    const int      live      = texPasses >= 2 ? 2 : 1;
    const uint64_t budget    = FxPoolBudgetBytes();
    uint64_t       busy      = 0;
    for (const PoolTex& p : TexPool)
        busy += p.Busy ? p.Bytes() : 0ull;
    // Stage 6: the textures of the Gaussian Blur nodes of this chain (estimate; they are not pool textures, but they are memory) at a pass size of w x h
    auto hostBytes = [&](int w, int h) {
        uint64_t b = 0;
        for (const PlanPass& pp : plan.Passes)
        {
            if (pp.IsMulti && !pp.Fx.empty())
            {
                b += MultiNodeEstimate(d.FxIds[pp.Fx[0]], w, h); // Stage 06: the sub-pass textures of a multi pass effect
                continue;
            }
            if (!pp.IsHost || pp.Fx.empty())
                continue;
            const float r = d.FxParams[pp.Fx[0]][0];
            if (!std::isfinite(r) || !(r > 0.001f))
                continue;
            const int k  = BlurLevelsFor(r * 0.01f * (float)w);
            const int lw = std::max(1, (w + (1 << k) - 1) >> k), lh = std::max(1, (h + (1 << k) - 1) >> k);
            uint64_t  px = 2ull * (uint64_t)lw * (uint64_t)lh;
            if (k >= 2)
                px += (uint64_t)w * (uint64_t)h / 3ull;
            b += px * 8ull;
        }
        return b;
    };
    bool degraded = false;
    if (!FinalQuality)
    {
        int guard = 0;
        while (busy + hostBytes(W, H) + (uint64_t)live * (uint64_t)W * (uint64_t)H * 8ull > budget && (W > kMinPassDim || H > kMinPassDim) && guard++ < 64)
        {
            auto shrink = [](int v) {
                if (v <= kMinPassDim)
                    return v;
                int nv = ((int)((float)v * 0.75f) / kBucket) * kBucket;
                if (nv >= v)
                    nv = v - kBucket;
                return std::max(nv, kMinPassDim);
            };
            W        = shrink(W);
            H        = shrink(H);
            degraded = true;
        }
    }
    if (busy + hostBytes(W, H) + (uint64_t)live * (uint64_t)W * (uint64_t)H * 8ull > budget)
        MpOverBudget = 1;
    ic.W        = W;
    ic.H        = H;
    ic.FullW    = fullW;
    ic.FullH    = fullH;
    ic.Degraded = degraded;

    // ---- the passes before the last one, into pool textures
    IShaderResourceBinding* inSrb    = srcSrb;
    ITexture*               inTex    = (kind == PlanSource::Isolate) ? IsoRT.RawPtr() : AdjSnap.RawPtr();
    float                   inLayout = srcLayout;
    int                     inPool   = -1;
    int                     ran = 0, skipped = 0, hostRan = 0, hostIdle = 0, multiRan = 0, multiSub = 0;
    int                     curW = W, curH = H; // Stage 6: the size of the picture the next pass reads (what a blur node works at); no room on these layers (inRoom = 0)
    for (size_t pi = 0; pi + 1 < plan.Passes.size(); ++pi)
    {
        const PlanPass&  pass = plan.Passes[pi];

        // ---- Stage 6: a Gaussian Blur node (canvas unbound, like every pass here)
        if (pass.IsHost)
        {
            HostBlurResult hb;
            if (!RunHostBlurPass(d, pass.Fx.empty() ? -1 : pass.Fx[0], inSrb, inLayout < -0.5f ? inTex : nullptr, cbuf, inLayout, 0.f, 0.f, curW, curH, 0.f, 0.f, hb))
            {
                if (inPool >= 0)
                    TexPool[(size_t)inPool].Busy = false;
                ic.Why = hb.Why && hb.Why[0] ? hb.Why : "the Gaussian Blur could not run";
                return false;
            }
            if (hb.Idle)
            {
                ++hostIdle; // radius 0: the picture goes on unchanged
                continue;
            }
            GpuSub(SparkyPerf::GpuMpPass0 + (pi < 5 ? (int)pi : 5)); // GPU timing: this pass (summed over the layers of the frame)
            if (inPool >= 0)
                TexPool[(size_t)inPool].Busy = false; // the blur has read it (recorded)
            inPool   = -1;
            inSrb    = hb.Srb;
            inTex    = hb.Tex;
            inLayout = -1.f; // premultiplied
            curW     = hb.W;
            curH     = hb.H;
            ++hostRan;
            ++ran;
            ++MpTexPasses;
            MpPixels += (uint64_t)hb.W * (uint64_t)hb.H;
            continue;
        }

        // ---- Stage 06: a multi pass effect node (Frame/MultiPass.cpp), canvas unbound like every pass here. No room on these layers (inRoom = 0).
        if (pass.IsMulti)
        {
            MultiPassResult mr;
            if (!RunMultiPassNode(d, pass.Fx.empty() ? -1 : pass.Fx[0], inSrb, inLayout < -0.5f ? inTex : nullptr, cbuf, inLayout, 0.f, 0.f, curW, curH, 0.f, 0.f, 0.f, 0.f, mr))
            {
                if (inPool >= 0)
                    TexPool[(size_t)inPool].Busy = false;
                ic.Why = mr.Why && mr.Why[0] ? mr.Why : "the multi pass effect could not run";
                return false;
            }
            if (mr.Skipped)
            {
                ++skipped; // a sub-pass pipeline is still compiling or failed: nothing drawn, the picture goes on unchanged
                continue;
            }
            GpuSub(SparkyPerf::GpuMpPass0 + (pi < 5 ? (int)pi : 5));
            if (inPool >= 0)
                TexPool[(size_t)inPool].Busy = false;
            inPool   = -1;
            inSrb    = mr.Srb;
            inTex    = nullptr;
            inLayout = -1.f;
            curW     = mr.W;
            curH     = mr.H;
            ++multiRan;
            multiSub += mr.Ran;
            ++ran;
            ++MpTexPasses;
            MpPixels += mr.Pixels;
            continue;
        }

        std::vector<int> ids;
        for (int fx : pass.Fx)
            ids.push_back(d.FxIds[fx]);
        FxMask          kept;
        IPipelineState* pso = GetPassPso(ids.data(), (int)ids.size(), 0, &kept);
        if (!pso || kept.none())
        {
            ++skipped; // nothing of this pass compiles (those effects are marked failed now): its input goes on unchanged
            continue;
        }
        const int out = AcquirePoolTex(W, H);
        if (out < 0)
        {
            if (inPool >= 0)
                TexPool[(size_t)inPool].Busy = false;
            ic.Why = "an effect pass texture could not be created";
            return false;
        }

        ITextureView* ptv = TexPool[(size_t)out].Tex->GetDefaultView(TEXTURE_VIEW_RENDER_TARGET);
        Ctx->SetRenderTargets(1, &ptv, nullptr, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
        Viewport vp;
        vp.TopLeftX = 0.f;
        vp.TopLeftY = 0.f;
        vp.Width    = (float)W;
        vp.Height   = (float)H;
        Ctx->SetViewports(1, &vp, (Uint32)W, (Uint32)H);
        int fxExtIdx[kMaxFx]; // chain index of the effect in each shader slot (extended parameters, see UploadFxExt)
        int fxExtN = 0;
        {
            MapHelper<Consts> cb(Ctx, cbuf, MAP_WRITE, MAP_FLAG_DISCARD);
            std::memset(cb.operator->(), 0, sizeof(Consts));
            const Mat4 full = Scale(2.f, 2.f, 1.f); // the unit quad of kVS over the whole render target: uv 0..1 = the canvas
            std::memcpy(cb->Mvp, full.m, sizeof(cb->Mvp));
            cb->Mode[0] = inLayout;
            cb->Mode[1] = 0.f;
            cb->Mode[2] = 1.f; // the layer's opacity is applied by the last pass
            cb->Mode[3] = 0.f;
            cb->TIn[0]  = 1.f;
            cb->TIn[1]  = 1.f;
            cb->TIn[2]  = 1.f;
            cb->TIn[3]  = 1.f;
            int slot = 0;
            for (size_t k = 0; k < pass.Fx.size(); ++k)
            {
                if (!kept.test(k))
                    continue;
                for (int f = 0; f < kFxFloats; ++f)
                    cb->FxP[slot][f] = d.FxParams[pass.Fx[k]][f];
                fxExtIdx[slot] = pass.Fx[k];
                ++slot;
                fxExtN = slot;
            }
            cb->FxIn[0] = d.FxTime;
            cb->FxIn[1] = d.FxAspect;
            if (d.FxMasks)
            {
                int mslot = 0;
                for (size_t k = 0; k < pass.Fx.size(); ++k)
                {
                    if (!kept.test(k))
                        continue;
                    for (int f = 0; f < kMaskFloats; ++f)
                        cb->FxM[mslot][f] = d.FxMasks->M[pass.Fx[k]][f];
                    ++mslot;
                }
                std::memcpy(cb->FxPts, d.FxMasks->Pts, (size_t)std::min(d.FxMasks->PointCount, kMaskPoolPoints) * 2 * sizeof(float));
            }
        }
        Ctx->SetPipelineState(pso);
        UploadFxExt(d, fxExtIdx, fxExtN);
        Ctx->CommitShaderResources(inSrb, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
        DrawAttribs da;
        da.NumVertices = 6;
        Ctx->Draw(da);
        GpuSub(SparkyPerf::GpuMpPass0 + (pi < 5 ? (int)pi : 5)); // GPU timing: this pass (summed over the layers of the frame)

        if (inPool >= 0)
            TexPool[(size_t)inPool].Busy = false; // the pass that read it has been recorded: the next pass may write into it
        inPool   = out;
        inSrb    = PoolSrbCb(out, cbuf);
        inTex    = TexPool[(size_t)out].Tex.RawPtr();
        inLayout = -1.f; // premultiplied
        curW     = W;
        curH     = H;
        if (!inSrb)
        {
            TexPool[(size_t)out].Busy = false;
            ic.Why                    = "an effect pass texture could not be created";
            return false;
        }
        ++ran;
        ++MpTexPasses;
        MpPixels += (uint64_t)W * (uint64_t)H;
    }

    ic.Ok       = true;
    ic.Ran      = ran;
    ic.Skipped  = skipped;
    ic.Tex      = inPool;
    ic.Layout   = inLayout;
    ic.Srb      = inSrb;
    ic.FinalTex = inTex;
    ic.Pso      = lastPso;
    ic.PsoDepth = nullptr;
    if (present)
    {
        ic.PsoDepth = PsoDepth.RawPtr();
    }
    else
    {
        FxMask          depthKept;
        IPipelineState* depthPso = GetPassPso(lastIds.data(), (int)lastIds.size(), 2, &depthKept); // the same pass, depth tested + written (an isolated object's depth stamp)
        if (depthPso && !depthKept.none())
            ic.PsoDepth = depthPso;
    }
    ic.Kept     = lastKept;
    ic.Fx       = last.Fx;
    ic.Present  = present;
    ic.HostRan  = hostRan;
    ic.HostIdle = hostIdle;
    ic.MultiRan = multiRan;
    ic.MultiSub = multiSub;
    ++MpLayerCount;
    if (W < fullW || H < fullH)
        ++MpScaled;
    if (degraded)
        ++MpDegradedCount;
    return true;
}

void SRRenderer::InlineChainEnd(InlineChain& ic)
{
    if (ic.Tex >= 0 && ic.Tex < (int)TexPool.size())
        TexPool[(size_t)ic.Tex].Busy = false;
    ic.Tex = -1;
}

// The L / P / M lines of the EffectPerformance report for a draw the flat layer branch does not report (adjustment layer, isolated 3D object). Same format as the flat layers' lines, so the host's parser
// attaches them the same way. mode: MULTI = drawn as passes (or the plan has one pass), PLAIN = the effects did not run this frame (the reason is on the M line).
void SRRenderer::DiagInlineLayer(const DrawCmd& d, size_t di, PlanSource kind, const InlineChain& ic, int fxOrd, float coverPx)
{
    if (!FxDiagNow)
        return;
    const bool  multi = ic.Ok || ic.OnePass;
    const char* mode  = multi ? "MULTI" : "PLAIN";
    const char* why   = "";

    char head[400];
    std::snprintf(head, sizeof(head), "L %d draw=%d slot=-1 src=%dx%d cover=%llu mode=%s kind=%s why=", fxOrd, (int)di, CanvasW, CanvasH, (unsigned long long)coverPx, mode,
                  kind == PlanSource::Adjust ? "adjust" : "isolate");
    FxDiagBuild += head;
    FxDiagBuild += why;
    FxDiagBuild += " fx=";
    for (int e = 0; e < d.FxCount && e < kMaxFx; ++e)
    {
        auto       it     = ShaderEffects.find(d.FxIds[e]);
        const bool failed = it == ShaderEffects.end() || it->second.Failed;
        char       b[48];
        std::snprintf(b, sizeof(b), "%d%s:", d.FxIds[e], failed ? "!" : "");
        FxDiagBuild += b;
        for (int k = 0; k < kFxFloats; ++k)
        {
            std::snprintf(b, sizeof(b), "%g%s", (double)d.FxParams[e][k], k + 1 < kFxFloats ? "," : "");
            FxDiagBuild += b;
        }
        if (e + 1 < d.FxCount && e + 1 < kMaxFx)
            FxDiagBuild += ";";
    }
    FxDiagBuild += "\n";

    PlanInput pin;
    pin.FxIds        = d.FxIds;
    pin.Count        = std::min(d.FxCount, (int)kMaxFx);
    pin.Source       = kind;
    const PassPlan plan = PlanChain(pin, [this](int id) { return FxClassOf(id); });
    char           pl[160];
    std::snprintf(pl, sizeof(pl), "P draw=%d passes=%d tex=%d skipped=%d pad=%d plan=", (int)di, (int)plan.Passes.size(), plan.TexturePasses(), plan.Skipped, plan.PadFx);
    FxDiagBuild += pl;
    FxDiagBuild += FormatPlanNamed(plan, d.FxIds); // Stage 06: multi pass effects spelled out as <id>#<pass>
    FxDiagBuild += "\n";

    {
        const char* state = ic.Ok ? "multi" : (ic.OnePass ? "one" : "plain");
        char        ml[480];
        std::snprintf(ml, sizeof(ml), "M draw=%d state=%s passes=%d ran=%d skipped=%d size=%dx%d src=%dx%d degraded=%d quality=%s padx=0.0000 pady=0.0000 full=%dx%d blur=%d blurIdle=%d multi=%d multiSub=%d why=", (int)di, state, ic.Passes,
                      ic.Ran, ic.Skipped, ic.Ok ? ic.W : 0, ic.Ok ? ic.H : 0, CanvasW, CanvasH, ic.Degraded ? 1 : 0, FinalQuality ? "final" : "preview", ic.FullW, ic.FullH, ic.HostRan, ic.HostIdle, ic.MultiRan, ic.MultiSub);
        FxDiagBuild += ml;
        FxDiagBuild += multi ? "" : (ic.Why.empty() ? "no usable effect" : ic.Why.c_str());
        FxDiagBuild += "\n";
    }
}
