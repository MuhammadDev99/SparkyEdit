// Frame/MultiPass.cpp: Stage 06 of the VFX unlock plan, MULTI PASS EFFECTS (`"passes"` in a .speffect, docs/vfx-unlock/stage-06-multipass-effects.md).
//
// A multi pass effect is a NODE of the effect chain, at its real position, exactly like the Gaussian Blur (Frame/GaussianBlur.cpp; plan text "<id>#<n>", PlanPass::IsMulti). The planner never fuses anything into it or
// behind it. The node reads the picture before it (the layer's own picture, a pass texture, a blur result or another node's result) and runs the effect's sub-passes in order, each into a texture of its own:
//   * the size of a sub-pass texture = the size of the picture the node reads (curW x curH: the layer's pass size, so preview and export follow Stage 3) x the pass's `scale`, at least 16 px;
//   * every texture covers the SAME extent as the node's input (picture + the room a pad effect gave the layer), so a sub-pass reads another one with the plain picture space mapping (kPSEffectMpFetch) and the node's
//     result takes the next pass's place like any pass texture (premultiplied RGBA16F, Mode.x = -1);
//   * the textures live in SRRenderer::MultiWorks (not in the pool), one MultiWork per node of the frame, kept while the sizes stay the same, given back after a few seconds unused. They count in the pool budget
//     estimate (PassExecutor.cpp: MultiNodeEstimate) and in the pool KB of the report;
//   * a sub-pass that reads `source` and has no extra is drawn straight from the node's input binding (inSrb, whatever its layout). A pass that reads `source` AND has extras needs the source as a texture (g_TexB / g_TexC
//     are its extras there): the node's own input texture when it is one already (a premultiplied pass texture, HDR intact), else a premultiplied RGBA16F copy made with the blur's convert shader;
//   * every sub-pass sees the effect's parameters and mask in constants slot 0. The strength / mask mix is part of the FINAL pass's generated shader (Pipelines/EffectPipeline.cpp GetSubPassPso).
// A node is all or nothing: if any pipeline of its passes is still compiling (Stage 8) or failed, nothing is drawn and the input goes on unchanged (the report says why=building / the effect is marked failed).
// SPARKYEDIT_FX_MULTIPASS_EFFECTS=off draws only the final pass, every input and extra bound to the node's own input (a degraded but safe look).
// Not cached by the static result cache (Stage 9): a layer with a node among its texture passes is simply not kept (PassExecutor.cpp says so in the report).
#include "Internal/RendererContext.h"
#include "Shaders/MultiPassShaders.h"
#include "Shaders/SparkyStdUse.h"

#include <algorithm>
#include <cmath>
#include <cstring>

namespace
{
    int PassDim(int base, float scale)
    {
        return std::max(std::min(16, std::max(base, 1)), (int)std::lround((double)base * (double)scale));
    }
} // namespace

uint64_t SRRenderer::MultiNodeEstimate(int effectId, int w, int h) const
{
    auto it = ShaderEffects.find(effectId);
    if (it == ShaderEffects.end() || !it->second.MultiPass)
        return 0;
    uint64_t b = 0;
    for (const SubPass& sp : it->second.Passes)
        b += (uint64_t)PassDim(w, sp.Scale) * (uint64_t)PassDim(h, sp.Scale) * (sp.Format == 1 ? 4ull : 8ull);
    return b + (uint64_t)w * (uint64_t)h * 8ull; // + the copy of the input some effects need
}

uint64_t SRRenderer::MultiWorkBytes() const
{
    uint64_t b = 0;
    for (const MultiWork& w : MultiWorks)
    {
        for (const auto& t : w.Tex)
        {
            if (t)
                b += (uint64_t)t->GetDesc().Width * (uint64_t)t->GetDesc().Height * (t->GetDesc().Format == TEX_FORMAT_R11G11B10_FLOAT ? 4ull : 8ull);
        }
        if (w.SrcCopy)
            b += (uint64_t)w.SrcCopy->GetDesc().Width * (uint64_t)w.SrcCopy->GetDesc().Height * 8ull;
    }
    return b;
}

// Nodes that were not needed this frame give their textures back after a few seconds (called at the start of PrepareChainPasses with last frame's count)
void SRRenderer::TrimMultiWorks()
{
    for (size_t i = (size_t)MultiUsed; i < MultiWorks.size(); ++i)
    {
        if (MultiWorks[i].Effect >= 0 && FrameId > MultiWorks[i].LastFrame + 300)
            MultiWorks[i] = MultiWork{};
    }
}

// FormatPlan (Frame/ChainPlanner.cpp) with the multi pass nodes spelled out: "1|9#bright|9#down1|9#final|3" (the effect's host index, '#', the pass's name). The log line "P draw=..." prints it.
std::string SRRenderer::FormatPlanNamed(const PassPlan& plan, const int* fxIds) const
{
    std::string s;
    for (size_t p = 0; p < plan.Passes.size(); ++p)
    {
        if (p > 0)
            s += '|';
        const PlanPass& pass = plan.Passes[p];
        if (pass.IsPresent)
        {
            s += '-';
            continue;
        }
        if (pass.IsTransition)
        {
            s += 'T';
            continue;
        }
        if (pass.IsMulti && !pass.Fx.empty())
        {
            const int id = fxIds[pass.Fx[0]];
            auto      it = ShaderEffects.find(id);
            if (it != ShaderEffects.end() && !it->second.Passes.empty())
            {
                for (size_t k = 0; k < it->second.Passes.size(); ++k)
                    s += (k ? "|" : "") + std::to_string(id) + "#" + it->second.Passes[k].Name;
                continue;
            }
        }
        if (pass.IsHost)
            s += 'B';
        for (size_t k = 0; k < pass.Fx.size(); ++k)
        {
            if (k > 0)
                s += '+';
            s += std::to_string(fxIds[pass.Fx[k]]);
            if (pass.IsMulti)
                s += "#" + std::to_string(pass.SubPasses);
        }
    }
    return s.empty() ? "none" : s;
}

bool SRRenderer::RunMultiPassNode(const DrawCmd& d, int fx, IShaderResourceBinding* inSrb, ITexture* inTex, IBuffer* cb, float inLayout, float inHd, float alpha, int outW, int outH, float inRoomX, float inRoomY, float outRoomX, float outRoomY, MultiPassResult& out)
{
    out = MultiPassResult{};
    if (fx < 0 || fx >= kMaxFx)
    {
        out.Why = "the multi pass effect index is out of range";
        return false;
    }
    const int effectId = d.FxIds[fx];
    auto      eit      = ShaderEffects.find(effectId);
    if (eit == ShaderEffects.end() || !eit->second.MultiPass || eit->second.Passes.empty())
    {
        out.Why = "the effect has no pass table";
        return false;
    }
    if (!Device || !Ctx || !Pso || !Dummy || !inSrb || !cb || outW <= 0 || outH <= 0)
    {
        out.Why = "the picture the multi pass effect reads is not available";
        return false;
    }
    const ShaderEffect& effect   = eit->second;
    const int           n        = (int)effect.Passes.size();
    const bool          degraded = !MultiPassEffectsEnabled(); // kill switch: only the final pass, every input and extra = the node's own input
    const int           first    = degraded ? n - 1 : 0;

    // ---- every pipeline first (all or nothing)
    std::vector<IPipelineState*> pso((size_t)n, nullptr);
    for (int i = first; i < n; ++i)
    {
        bool building = false;
        pso[(size_t)i] = GetSubPassPso(effectId, i, &building);
        if (!pso[(size_t)i])
        {
            out.Skipped = true; // compiling (PsoWaitCount moved: the layer reports it) or the effect was marked failed just now (the next frame's plan leaves it out)
            return true;
        }
    }

    // ---- the work: textures of this node
    if ((int)MultiWorks.size() <= MultiUsed)
        MultiWorks.resize((size_t)MultiUsed + 1);
    MultiWork& w = MultiWorks[(size_t)MultiUsed];
    ++MultiUsed;
    w.LastFrame = FrameId;

    if (!w.Cb)
    {
        BufferDesc bd;
        bd.Name           = "Sparky multi pass constants";
        bd.Size           = sizeof(Consts);
        bd.Usage          = USAGE_DYNAMIC;
        bd.BindFlags      = BIND_UNIFORM_BUFFER;
        bd.CPUAccessFlags = CPU_ACCESS_WRITE;
        Device->CreateBuffer(bd, nullptr, &w.Cb);
        if (!w.Cb)
        {
            out.Why = "the multi pass constant buffer could not be created";
            return false;
        }
    }

    if (w.Effect != effectId || w.BaseW != outW || w.BaseH != outH || w.Count != n)
    {
        RefCntAutoPtr<IBuffer> keepCb = w.Cb;
        w        = MultiWork{};
        w.Cb     = keepCb;
        w.Effect = effectId;
        w.BaseW  = outW;
        w.BaseH  = outH;
        w.Count  = n;
        w.LastFrame = FrameId;
        for (int i = first; i < n; ++i)
        {
            const SubPass& sp = effect.Passes[(size_t)i];
            w.W[i]            = PassDim(outW, sp.Scale);
            w.H[i]            = PassDim(outH, sp.Scale);
            TextureDesc td;
            td.Name      = "Sparky multi pass texture";
            td.Type      = RESOURCE_DIM_TEX_2D;
            td.Width     = (Uint32)w.W[i];
            td.Height    = (Uint32)w.H[i];
            td.MipLevels = 1;
            td.Format    = (sp.Format == 1 && i + 1 < n) ? TEX_FORMAT_R11G11B10_FLOAT : TEX_FORMAT_RGBA16_FLOAT;
            td.BindFlags = BIND_SHADER_RESOURCE | BIND_RENDER_TARGET;
            td.Usage     = USAGE_DEFAULT;
            td.ClearValue.Format = td.Format;
            Device->CreateTexture(td, nullptr, &w.Tex[i]);
            if (!w.Tex[i])
            {
                w = MultiWork{};
                out.Why = "a multi pass effect texture could not be created";
                return false;
            }
        }
    }

    // ---- the picture the node reads, as a texture, when a pass needs it that way (source + extras, or when padding from inRoom to outRoom)
    const bool needPad    = std::fabs(outRoomX - inRoomX) > 1e-4f || std::fabs(outRoomY - inRoomY) > 1e-4f;
    bool       needSrcTex = needPad;
    for (int i = first; i < n; ++i)
    {
        const SubPass& sp = effect.Passes[(size_t)i];
        if (degraded ? (sp.ExtraCount > 0 || sp.Input >= 0) : (sp.Input < 0 && sp.ExtraCount > 0))
            needSrcTex = true;
    }
    ITexture*   srcTex = needPad ? nullptr : inTex;
    const float noP[4] = {0.f, 0.f, 0.f, 0.f};
    const float padP[4] = {outRoomX, outRoomY, 0.f, 0.f};
    if (needSrcTex && !srcTex)
    {
        if (!EnsureBlurPipelines())
        {
            out.Why = "the convert pipeline of the multi pass effect could not be built";
            return false;
        }
        if (!w.SrcCopy || w.SrcCopy->GetDesc().Width != (Uint32)outW || w.SrcCopy->GetDesc().Height != (Uint32)outH)
        {
            w.SrcCopy.Release();
            TextureDesc td;
            td.Name      = "Sparky multi pass source copy";
            td.Type      = RESOURCE_DIM_TEX_2D;
            td.Width     = (Uint32)outW;
            td.Height    = (Uint32)outH;
            td.MipLevels = 1;
            td.Format    = TEX_FORMAT_RGBA16_FLOAT;
            td.BindFlags = BIND_SHADER_RESOURCE | BIND_RENDER_TARGET;
            td.Usage     = USAGE_DEFAULT;
            td.ClearValue.Format = td.Format;
            Device->CreateTexture(td, nullptr, &w.SrcCopy);
            if (!w.SrcCopy)
            {
                out.Why = "the source copy of the multi pass effect could not be created";
                return false;
            }
        }
        const float p1[4] = {(float)outW, (float)outH, (float)outW, (float)outH};
        BlurRun(BlurConvertPso, inSrb, cb, w.SrcCopy.RawPtr(), outW, outH, inLayout, inHd, alpha, needPad ? padP : noP, p1);
        srcTex = w.SrcCopy.RawPtr();
    }

    ITextureView* dummyView = Dummy->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE);
    auto          viewOf    = [&](ITexture* t) -> ITextureView* { return t ? t->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE) : dummyView; };

    // the binding sub-pass i is drawn with when it reads textures (g_TexA = input, g_TexB / g_TexC / g_AuxMatte = extras), made again when one of the textures changed
    auto ownSrb = [&](int i, ITexture* a, ITexture* b, ITexture* c) -> IShaderResourceBinding* {
        const void* key[4] = {a, b, c, nullptr};
        if (w.Srb[i] && std::memcmp(w.SrbKey[i], key, sizeof(key)) == 0)
            return w.Srb[i].RawPtr();
        w.Srb[i].Release();
        CreateLayerSrb(Pso.RawPtr(), w.Srb[i]);
        if (!w.Srb[i])
            return nullptr;
        auto bind = [&](SHADER_TYPE stage, const char* name, IDeviceObject* obj) {
            if (IShaderResourceVariable* v = w.Srb[i]->GetVariableByName(stage, name))
                v->Set(obj);
        };
        bind(SHADER_TYPE_PIXEL, "g_TexA", viewOf(a));
        bind(SHADER_TYPE_PIXEL, "g_TexB", viewOf(b));
        bind(SHADER_TYPE_PIXEL, "g_TexC", viewOf(c));
        bind(SHADER_TYPE_VERTEX, "Constants", w.Cb);
        bind(SHADER_TYPE_PIXEL, "Constants", w.Cb);
        std::memcpy(w.SrbKey[i], key, sizeof(key));
        return w.Srb[i].RawPtr();
    };

    const bool usesAux = SparkySourceUsesAux(effect.Source);
    uint64_t   pixels  = 0;
    int        ran     = 0;

    for (int i = first; i < n; ++i)
    {
        const SubPass& sp = effect.Passes[(size_t)i];
        // what this pass reads
        ITexture* in    = nullptr; // null = the node's input (direct)
        ITexture* ex[3] = {nullptr, nullptr, nullptr};
        if (degraded)
        {
            for (int k = 0; k < sp.ExtraCount; ++k)
                ex[k] = srcTex;
        }
        else
        {
            in = sp.Input >= 0 ? w.Tex[sp.Input].RawPtr() : nullptr;
            for (int k = 0; k < sp.ExtraCount; ++k)
                ex[k] = w.Tex[sp.Extra[k]].RawPtr();
        }
        const bool              direct = !needPad && in == nullptr && sp.ExtraCount == 0; // reads the node's input binding as it is
        IShaderResourceBinding* srb    = nullptr;
        IBuffer*                cbuf   = cb;
        float                   layout = inLayout, hd = inHd, alp = alpha;
        if (!direct)
        {
            ITexture* a = in ? in : srcTex;
            srb         = ownSrb(i, a, ex[0], ex[1]);
            if (!srb)
            {
                out.Why = "a multi pass effect binding could not be created";
                return false;
            }
            cbuf   = w.Cb;
            layout = -1.f; // premultiplied pass texture
            hd     = 0.f;
            alp    = 0.f;
        }
        else
            srb = inSrb;

        ITexture*     dst = w.Tex[i].RawPtr();
        ITextureView* rtv = dst->GetDefaultView(TEXTURE_VIEW_RENDER_TARGET);
        Ctx->SetRenderTargets(1, &rtv, nullptr, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
        Viewport vp;
        vp.TopLeftX = 0.f;
        vp.TopLeftY = 0.f;
        vp.Width    = (float)w.W[i];
        vp.Height   = (float)w.H[i];
        Ctx->SetViewports(1, &vp, (Uint32)w.W[i], (Uint32)w.H[i]);
        {
            MapHelper<Consts> map(Ctx, cbuf, MAP_WRITE, MAP_FLAG_DISCARD);
            Consts*           c = map.operator->();
            std::memset(c, 0, sizeof(Consts));
            const Mat4 full = Scale(2.f, 2.f, 1.f);
            std::memcpy(c->Mvp, full.m, sizeof(c->Mvp));
            c->Mode[0] = layout;
            c->Mode[1] = hd;
            c->Mode[2] = 1.f;
            c->Mode[3] = alp;
            c->TIn[0] = c->TIn[1] = c->TIn[2] = c->TIn[3] = 1.f;
            FillAuxConsts(*c, d);
            c->FxIn[0]  = d.FxTime;
            c->FxIn[1]  = d.FxAspect;
            c->FxIn[2]  = outRoomX;
            c->FxIn[3]  = outRoomY;
            c->Trans[0] = outRoomX;
            c->Trans[1] = outRoomY;
            c->Trans[2] = (1.f + 2.f * outRoomX) / (float)w.W[i];
            c->Trans[3] = (1.f + 2.f * outRoomY) / (float)w.H[i];
            for (int f = 0; f < kFxFloats; ++f)
                c->FxP[0][f] = d.FxParams[fx][f];
            if (d.FxMasks)
            {
                for (int f = 0; f < kMaskFloats; ++f)
                    c->FxM[0][f] = d.FxMasks->M[fx][f];
                std::memcpy(c->FxPts, d.FxMasks->Pts, (size_t)std::min(d.FxMasks->PointCount, kMaskPoolPoints) * 2 * sizeof(float));
            }
        }
        Ctx->SetPipelineState(pso[(size_t)i]);
        {
            const int oneFx = fx; // this pass runs one effect, in slot 0
            UploadFxExt(d, &oneFx, 1);
        }
        const bool thirdExtra = !direct && sp.ExtraCount >= 3;
        if (usesAux)
            BindDrawAux(srb, d); // the depth / matte picture of this draw (no-op without)
        if (thirdExtra)
        {
            if (IShaderResourceVariable* v = srb->GetVariableByName(SHADER_TYPE_PIXEL, "g_AuxMatte"))
                v->Set(viewOf(ex[2])); // the third extra travels as g_AuxMatte (a dynamic variable), set AFTER the draw's own aux pictures (an effect with sparky:matte gets two extras at most)
        }
        Ctx->CommitShaderResources(srb, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
        DrawAttribs da;
        da.NumVertices = 6;
        Ctx->Draw(da);
        if (usesAux)
            ClearDrawAux(srb, d);
        if (thirdExtra)
            BindAux(srb, nullptr, nullptr); // the placeholders again
        ++ran;
        pixels += (uint64_t)w.W[i] * (uint64_t)w.H[i];
    }

    // ---- the result: the last sub-pass's texture, bound the way the next pass reads a pass texture
    ITexture* lastTex = w.Tex[n - 1].RawPtr();
    if (!w.ResultSrb || w.ResultCb.RawPtr() != cb || w.ResultKey != lastTex)
    {
        w.ResultSrb.Release();
        CreateLayerSrb(Pso.RawPtr(), w.ResultSrb);
        if (!w.ResultSrb)
        {
            out.Why = "the multi pass effect result could not be bound";
            return false;
        }
        auto bind = [&](SHADER_TYPE stage, const char* name, IDeviceObject* obj) {
            if (IShaderResourceVariable* v = w.ResultSrb->GetVariableByName(stage, name))
                v->Set(obj);
        };
        bind(SHADER_TYPE_PIXEL, "g_TexA", viewOf(lastTex));
        bind(SHADER_TYPE_PIXEL, "g_TexB", dummyView);
        bind(SHADER_TYPE_PIXEL, "g_TexC", dummyView);
        bind(SHADER_TYPE_VERTEX, "Constants", cb);
        bind(SHADER_TYPE_PIXEL, "Constants", cb);
        w.ResultCb  = cb;
        w.ResultKey = lastTex;
    }
    out.Srb    = w.ResultSrb.RawPtr();
    out.W      = w.W[n - 1];
    out.H      = w.H[n - 1];
    out.Ran    = ran;
    out.Pixels = pixels;
    return true;
}
