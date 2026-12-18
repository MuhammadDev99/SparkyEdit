// Frame/PairComposite.cpp: Stage 03 pair transitions. The two clips of a transition were drawn ALONE into PairRT[0] (leaving) / PairRT[1] (arriving), see RenderCanvas.cpp; this runs the transition's pair shader
// over the whole canvas with both as inputs and blends its (straight alpha) result onto the canvas. The pipeline comes from GetTransitionPairPso (its own shader, or the cross dissolve while it compiles).
#include "Internal/RendererContext.h"

#include <cstdio>
#include <cstring>

bool SRRenderer::CompositePair(int mask, const DrawCmd& cmd, ITextureView* canvasRtv, ITextureView* dsv, const Viewport& vp, const Rect& scissor)
{
    if (mask == 0 || !PairRT[0] || !PairRT[1] || !PairSrb || !PairCb)
        return false;

    bool            fallback = false;
    IPipelineState* pso      = GetTransitionPairPso(cmd.PairEffect, &fallback);
    if (!pso)
        return false;

    // The role targets are done: resolve the multisampled ones (only the roles that were drawn), then the canvas is the target again.
    Ctx->SetRenderTargets(0, nullptr, nullptr, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
    for (int k = 0; k < 2; ++k)
    {
        if ((mask & (1 << k)) == 0 || !PairMS[k])
            continue;
        ResolveTextureSubresourceAttribs ra;
        ra.SrcTextureTransitionMode = RESOURCE_STATE_TRANSITION_MODE_TRANSITION;
        ra.DstTextureTransitionMode = RESOURCE_STATE_TRANSITION_MODE_TRANSITION;
        Ctx->ResolveTextureSubresource(PairMS[k], PairRT[k], ra);
    }
    Ctx->SetRenderTargets(1, &canvasRtv, dsv, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
    Ctx->SetViewports(1, &vp, (Uint32)RtW, (Uint32)RtH);
    Ctx->SetScissorRects(1, &scissor, (Uint32)RtW, (Uint32)RtH);
    Ctx->SetPipelineState(pso);

    {
        MapHelper<Consts> cb(Ctx, PairCb, MAP_WRITE, MAP_FLAG_DISCARD);
        std::memset(static_cast<Consts*>(cb), 0, sizeof(Consts));
        // a full canvas quad: the layer vertex shader maps the unit quad (-0.5 .. 0.5) through the matrix, so a scale of 2 reaches the whole clip space (row major)
        cb->Mvp[0]  = 2.f;
        cb->Mvp[5]  = 2.f;
        cb->Mvp[10] = 1.f;
        cb->Mvp[15] = 1.f;
        cb->Mode[0] = -1.f;
        cb->Mode[1] = 0.f;
        cb->Mode[2] = 1.f;
        cb->Mode[3] = 1.f;
        cb->Trans[0] = cmd.PairProgress;
        cb->Trans[1] = (mask & 1) ? cmd.PairHasFrom : 0.f; // hasFrom: only a role that was really drawn this frame (the other target may hold an old picture)
        cb->Trans[2] = (mask & 2) ? cmd.PairHasTo : 0.f;
        cb->Trans[3] = cmd.PairSeed;
        cb->TIn[0]   = cmd.PairAspect;
        cb->TIn[1]   = (float)CanvasW;
        cb->TIn[2]   = (float)CanvasH;
        cb->TIn[3]   = 1.f;
        for (int k = 0; k < 16 && k < kFxFloats; ++k)
            cb->FxP[0][k] = cmd.PairParams[k];
        cb->FxIn[0] = cmd.PairTime;
        cb->FxIn[1] = cmd.PairDuration;
    }
    if (cmd.TransExt)
        UploadTransExt(*cmd.TransExt);
    Ctx->CommitShaderResources(PairSrb, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
    DrawAttribs da;
    da.NumVertices = 6;
    Ctx->Draw(da);
    ++PairFrameCount;

    if (FxDiagNow)
    {
        char line[200];
        std::snprintf(line, sizeof(line), "PAIR effect=%d roles=%d fallback=%d progress=%.3f %s\n", cmd.PairEffect, mask, fallback ? 1 : 0, (double)cmd.PairProgress,
                      fallback ? "legacy=pair shader not ready or failed" : "");
        FxDiagBuild += line;
        if (mask != 3)
            FxDiagBuild += (cmd.PairHasFrom > 0.5f && cmd.PairHasTo > 0.5f) ? "PAIR legacy=pair partner missing\n" : "";
    }
    return true;
}
