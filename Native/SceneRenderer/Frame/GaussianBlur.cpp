// Frame/GaussianBlur.cpp: the GPU Gaussian blur of the "Gaussian Blur" effect (Effects/Blur/gaussianblur.*). Nothing here touches the CPU's pixels: every step is a full screen
// draw on the GPU into an RGBA16F render target (premultiplied colour), the source is read straight from the layer's own texture(s).
//
// The blur is a NODE of the effect chain, at its real position (RunHostBlurPass below, called by Frame/PassExecutor.cpp for ordinary layers and by Frame/InlinePasses.cpp for adjustment layers /
// isolated 3D objects). It blurs the picture the effects in front of it made (or the layer's own picture when it comes first); every Gaussian Blur of a chain is a node.
//   sigma  = Radius% of the picture width, in texels of the source (the same in x and y)
//   k      = number of 2x2 box reductions so that the Gaussian runs with a sigma of at most 8 texels (exact, separable, and cheap: the cost does not grow with the radius)
//   passes   k = 0: convert -> P0                 k >= 1: reduce(input) -> level 1, reduce -> level 2 ... -> P0 (level k)
//            then horizontal Gaussian P0 -> P1, vertical Gaussian P1 -> P0
//   the next pass reads P0 (BlurResultSrbFor): GPU bilinear filtering stretches the reduced result back over the picture.
// The Gaussian itself uses the bilinear trick (two taps per fetch), see kBlurPS. All of it is shared through BlurPicture.
#include "Internal/RendererContext.h"

#include <algorithm>
#include <cmath>

namespace
{
    int LevelSize(int v, int level)
    {
        return std::max(1, (v + (1 << level) - 1) >> level);
    }
} // namespace

bool SRRenderer::EnsureBlurWork(BlurWork& w, int srcW, int srcH, int levels)
{
    if (!w.Cb)
    {
        BufferDesc bd;
        bd.Name           = "Sparky blur constants";
        bd.Size           = sizeof(Consts);
        bd.Usage          = USAGE_DYNAMIC;
        bd.BindFlags      = BIND_UNIFORM_BUFFER;
        bd.CPUAccessFlags = CPU_ACCESS_WRITE;
        Device->CreateBuffer(bd, nullptr, &w.Cb);
        if (!w.Cb)
            return false;
    }

    if (w.P[0] && w.P[1] && w.PSrb[0] && w.PSrb[1] && w.SrcW == srcW && w.SrcH == srcH && w.Levels == levels)
        return true;

    for (auto& t : w.Chain)
        t.Release();
    for (auto& b : w.ChainSrb)
        b.Release();
    for (auto& t : w.P)
        t.Release();
    for (auto& b : w.PSrb)
        b.Release();
    w.ResultSrb.Release();
    w.ResultCb.Release();
    w.ResultKey = nullptr;
    w.MaskCompSrb.Release();
    w.MaskCompTexA = nullptr;
    w.MaskCompTexB = nullptr;
    if (w.SrcW != srcW || w.SrcH != srcH)
    {
        w.MaskSrc.Release();
        w.MaskOut.Release();
    }
    w.Levels = -1;

    auto makeTex = [&](int tw, int th, const char* name, RefCntAutoPtr<ITexture>& out) -> bool {
        TextureDesc td;
        td.Name      = name;
        td.Type      = RESOURCE_DIM_TEX_2D;
        td.Width     = (Uint32)tw;
        td.Height    = (Uint32)th;
        td.MipLevels = 1;
        td.Format    = TEX_FORMAT_RGBA16_FLOAT;
        td.BindFlags = BIND_SHADER_RESOURCE | BIND_RENDER_TARGET;
        td.Usage     = USAGE_DEFAULT;
        td.ClearValue.Format = td.Format;
        Device->CreateTexture(td, nullptr, &out);
        return out != nullptr;
    };
    auto makeSrb = [&](ITexture* tex, IBuffer* cb, RefCntAutoPtr<IShaderResourceBinding>& out) -> bool {
        CreateLayerSrb(Pso.RawPtr(), out);
        if (!out)
            return false;
        ITextureView* dummy = Dummy->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE);
        auto bind = [&](SHADER_TYPE stage, const char* name, IDeviceObject* obj) {
            if (IShaderResourceVariable* v = out->GetVariableByName(stage, name))
                v->Set(obj);
        };
        bind(SHADER_TYPE_PIXEL, "g_TexA", tex->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE));
        bind(SHADER_TYPE_PIXEL, "g_TexB", dummy);
        bind(SHADER_TYPE_PIXEL, "g_TexC", dummy);
        bind(SHADER_TYPE_VERTEX, "Constants", cb);
        bind(SHADER_TYPE_PIXEL, "Constants", cb);
        return true;
    };

    bool ok = true;
    for (int j = 1; j < levels && ok; ++j) // levels 1 .. k-1
        ok = makeTex(LevelSize(srcW, j), LevelSize(srcH, j), "Sparky blur level", w.Chain[j - 1]) && makeSrb(w.Chain[j - 1], w.Cb, w.ChainSrb[j - 1]);
    for (int i = 0; i < 2 && ok; ++i) // level k
        ok = makeTex(LevelSize(srcW, levels), LevelSize(srcH, levels), "Sparky blur ping pong", w.P[i]) && makeSrb(w.P[i], w.Cb, w.PSrb[i]);
    if (!ok)
    {
        for (auto& t : w.Chain)
            t.Release();
        for (auto& b : w.ChainSrb)
            b.Release();
        for (auto& t : w.P)
            t.Release();
        for (auto& b : w.PSrb)
            b.Release();
        return false;
    }
    w.SrcW   = srcW;
    w.SrcH   = srcH;
    w.Levels = levels;
    return true;
}

// What a blurred picture is finally drawn with: g_TexA = tex (P[0] or MaskOut), Constants = cb (the slot's own buffer, or the adjustment constants: the draw writes its constants there like any layer).
IShaderResourceBinding* SRRenderer::BlurResultSrbFor(BlurWork& w, ITexture* tex, IBuffer* cb)
{
    if (!cb || !tex)
        return nullptr;
    if (w.ResultSrb && w.ResultCb.RawPtr() == cb && w.ResultKey == tex)
        return w.ResultSrb.RawPtr();

    w.ResultSrb.Release();
    CreateLayerSrb(Pso.RawPtr(), w.ResultSrb);
    if (!w.ResultSrb)
        return nullptr;
    ITextureView* dummy = Dummy->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE);
    auto bind = [&](SHADER_TYPE stage, const char* name, IDeviceObject* obj) {
        if (IShaderResourceVariable* v = w.ResultSrb->GetVariableByName(stage, name))
            v->Set(obj);
    };
    bind(SHADER_TYPE_PIXEL, "g_TexA", tex->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE));
    bind(SHADER_TYPE_PIXEL, "g_TexB", dummy);
    bind(SHADER_TYPE_PIXEL, "g_TexC", dummy);
    bind(SHADER_TYPE_VERTEX, "Constants", cb);
    bind(SHADER_TYPE_PIXEL, "Constants", cb);
    w.ResultCb  = cb;
    w.ResultKey = tex;
    return w.ResultSrb.RawPtr();
}

// One full screen pass. cb is the buffer the srb's "Constants" is bound to (the source's for passes that read the picture, the work's own for the others).
void SRRenderer::BlurRun(IPipelineState* pso, IShaderResourceBinding* srb, IBuffer* cb, ITexture* dst, int ow, int oh, float mode0, float mode1, float mode3, const float p0[4], const float p1[4])
{
    const Mat4 ortho = Scale(2.f, 2.f, 1.f); // kVS maps the unit quad to the whole render target with this
    ITextureView* rtv = dst->GetDefaultView(TEXTURE_VIEW_RENDER_TARGET);
    Ctx->SetRenderTargets(1, &rtv, nullptr, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
    Viewport vp;
    vp.TopLeftX = 0.f;
    vp.TopLeftY = 0.f;
    vp.Width    = (float)ow;
    vp.Height   = (float)oh;
    Ctx->SetViewports(1, &vp, (Uint32)ow, (Uint32)oh);
    {
        MapHelper<Consts> map(Ctx, cb, MAP_WRITE, MAP_FLAG_DISCARD);
        Consts*           c = map.operator->();
        std::memset(c, 0, sizeof(Consts));
        std::memcpy(c->Mvp, ortho.m, sizeof(c->Mvp));
        c->Mode[0] = mode0;
        c->Mode[1] = mode1;
        c->Mode[3] = mode3;
        for (int k = 0; k < 4; ++k)
        {
            c->FxP[0][k]     = p0[k];
            c->FxP[0][4 + k] = p1[k];
        }
    }
    Ctx->SetPipelineState(pso);
    Ctx->CommitShaderResources(srb, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
    DrawAttribs da;
    da.NumVertices = 6;
    Ctx->Draw(da);
}

// Reduce (or just convert) the picture srcSrb (w0 x h0, layout / hd / alpha as for an ordinary draw, srcCb = the buffer its "Constants" is bound to) and blur it into w.P[0].
// Leaves the render targets / viewport to the caller. False: nothing was produced (the picture is then drawn plain).
bool SRRenderer::BlurPicture(BlurWork& w, IShaderResourceBinding* srcSrb, IBuffer* srcCb, int w0, int h0, float layout, float hd, float alpha, float radiusPct, bool repeat, float refW)
{
    // how far to reduce (the radius is a percentage of refW: the picture's width; a padded pass texture is wider than the picture, so the node passes the picture's width)
    const float sigmaFull = radiusPct * 0.01f * (refW > 0.f ? refW : (float)w0);
    const int   k         = BlurLevelsFor(sigmaFull);
    const float sigmaLevel = sigmaFull / (float)(1 << k);
    const int   lw = LevelSize(w0, k), lh = LevelSize(h0, k);

    if (!EnsureBlurWork(w, w0, h0, k))
        return false;
    w.LastFrame = FrameId;

    const float noP[4] = {0.f, 0.f, 0.f, 0.f};

    // reduce (or just convert) into level k = P[0]
    if (k == 0)
    {
        const float p1[4] = {(float)w0, (float)h0, (float)w0, (float)h0};
        BlurRun(BlurConvertPso, srcSrb, srcCb, w.P[0], w0, h0, layout, hd, alpha, noP, p1);
    }
    else
    {
        for (int j = 1; j <= k; ++j)
        {
            const int   iw = LevelSize(w0, j - 1), ih = LevelSize(h0, j - 1), ow = LevelSize(w0, j), oh = LevelSize(h0, j);
            const float p1[4] = {(float)iw, (float)ih, (float)ow, (float)oh};
            ITexture*   dst   = (j == k) ? w.P[0].RawPtr() : w.Chain[j - 1].RawPtr();
            if (j == 1)
                BlurRun(BlurReduceFirstPso, srcSrb, srcCb, dst, ow, oh, layout, hd, alpha, noP, p1);
            else
                BlurRun(BlurReducePso, w.ChainSrb[j - 2], w.Cb, dst, ow, oh, 0.f, 0.f, 0.f, noP, p1);
        }
    }

    // the Gaussian, one direction after the other: P[0] -> P[1] (horizontal), P[1] -> P[0] (vertical)
    const float edge    = repeat ? 1.f : 0.f;
    const float size[4] = {(float)lw, (float)lh, (float)lw, (float)lh};
    const float ph[4]   = {1.f, 0.f, sigmaLevel, edge};
    const float pv[4]   = {0.f, 1.f, sigmaLevel, edge};
    BlurRun(BlurPso, w.PSrb[0], w.Cb, w.P[1], lw, lh, 0.f, 0.f, 0.f, ph, size);
    BlurRun(BlurPso, w.PSrb[1], w.Cb, w.P[0], lw, lh, 0.f, 0.f, 0.f, pv, size);
    return true;
}

// ================= Stage 6: the Gaussian Blur as a node of the multi pass chain =================

// One Gaussian Blur node of a chain. inSrb = what it blurs (the layer's own picture, or a pass texture, or the result of another blur node), inLayout / inHd / alpha = its layout as for any draw (-1 for a pass
// texture / blur result: premultiplied), cb = the constant buffer inSrb's "Constants" is bound to (the layer slot's, AdjCb, IsoCb: the same one the result is bound to afterwards).
// curW x curH = the size the blur works at (the pass size of the picture it blurs: preview passes are already scaled to the screen); inRoomX = the room around the picture inside it, per side in picture widths:
// the radius is a percentage of the PICTURE's width, not of the padded texture.
// The result covers the SAME extent as the input (picture + the same room), reduced 2^k times. Edges: "repeat" repeats the border pixels of the texture the node blurs, "not repeat" leaves taps outside it out.
// On a layer that has room (a pad effect somewhere in the chain) the texture's border is the border of the ROOM, which holds what the effects before the blur put there (transparent black where nothing did).
// true  = ran (out.Srb) or radius ~0 (out.Idle: nothing drawn, the input goes on unchanged);   false = could not run (out.Why): the caller skips what it cannot run and says so (named in the report).
bool SRRenderer::RunHostBlurPass(const DrawCmd& d, int fx, IShaderResourceBinding* inSrb, ITexture* inTex, IBuffer* cb, float inLayout, float inHd, float alpha, int curW, int curH, float inRoomX, float inRoomY, HostBlurResult& out)
{
    out = HostBlurResult{};
    if (fx < 0 || fx >= kMaxFx)
    {
        out.Why = "the blur effect index is out of range";
        return false;
    }
    const float radiusPct = d.FxParams[fx][0];
    if (!std::isfinite(radiusPct) || !(radiusPct > 0.001f))
    {
        out.Idle = true; // the effect does nothing at radius 0
        return true;
    }
    if (!Device || !Ctx || !Pso || !Dummy || !inSrb || !cb || curW <= 0 || curH <= 0)
    {
        out.Why = "the picture the blur reads is not available";
        return false;
    }
    if (!EnsureBlurPipelines())
    {
        out.Why = "the blur pipelines could not be built";
        return false;
    }
    if ((int)HostBlurWorks.size() <= HostBlurUsed)
        HostBlurWorks.resize((size_t)HostBlurUsed + 1);
    BlurWork&   w        = HostBlurWorks[(size_t)HostBlurUsed];
    const float pictureW = (float)curW / (1.f + 2.f * std::max(inRoomX, 0.f));

    auto ensureFullTex = [&](RefCntAutoPtr<ITexture>& tex, const char* name) -> bool {
        if (tex && (int)tex->GetDesc().Width == curW && (int)tex->GetDesc().Height == curH)
            return true;
        tex.Release();
        TextureDesc td;
        td.Name              = name;
        td.Type              = RESOURCE_DIM_TEX_2D;
        td.Width             = (Uint32)curW;
        td.Height            = (Uint32)curH;
        td.MipLevels         = 1;
        td.Format            = TEX_FORMAT_RGBA16_FLOAT;
        td.BindFlags         = BIND_SHADER_RESOURCE | BIND_RENDER_TARGET;
        td.Usage             = USAGE_DEFAULT;
        td.ClearValue.Format = td.Format;
        Device->CreateTexture(td, nullptr, &tex);
        return tex != nullptr;
    };

    const bool hasMask = d.FxMasks != nullptr && d.FxMasks->M[fx][0] > 0.5f;
    ITexture*  origTex = nullptr;
    if (hasMask)
    {
        if (inLayout < -0.5f && inTex != nullptr)
        {
            origTex = inTex;
        }
        else
        {
            if (!ensureFullTex(w.MaskSrc, "Sparky blur mask source"))
            {
                out.Why = "the blur mask source texture could not be created";
                return false;
            }
            const float noP[4] = {0.f, 0.f, 0.f, 0.f};
            const float p1[4]  = {(float)curW, (float)curH, (float)curW, (float)curH};
            BlurRun(BlurConvertPso, inSrb, cb, w.MaskSrc.RawPtr(), curW, curH, inLayout, inHd, alpha, noP, p1);
            origTex = w.MaskSrc.RawPtr();
        }
    }

    if (!BlurPicture(w, inSrb, cb, curW, curH, inLayout, inHd, alpha, radiusPct, d.FxParams[fx][1] > 0.5f, pictureW))
    {
        out.Why = "the blur textures could not be created";
        return false;
    }
    ++HostBlurUsed;

    ITexture* resultTex = w.P[0].RawPtr();
    if (hasMask && origTex && w.P[0] && w.Cb)
    {
        if (!ensureFullTex(w.MaskOut, "Sparky blur mask output"))
        {
            out.Why = "the blur mask output texture could not be created";
            return false;
        }
        if (!w.MaskCompSrb || w.MaskCompTexA != origTex || w.MaskCompTexB != w.P[0].RawPtr())
        {
            w.MaskCompSrb.Release();
            CreateLayerSrb(Pso.RawPtr(), w.MaskCompSrb);
            if (!w.MaskCompSrb)
            {
                out.Why = "the blur mask composite binding could not be created";
                return false;
            }
            ITextureView* dummy = Dummy->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE);
            auto bind = [&](SHADER_TYPE stage, const char* name, IDeviceObject* obj) {
                if (IShaderResourceVariable* v = w.MaskCompSrb->GetVariableByName(stage, name))
                    v->Set(obj);
            };
            bind(SHADER_TYPE_PIXEL, "g_TexA", origTex->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE));
            bind(SHADER_TYPE_PIXEL, "g_TexB", w.P[0]->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE));
            bind(SHADER_TYPE_PIXEL, "g_TexC", dummy);
            bind(SHADER_TYPE_VERTEX, "Constants", w.Cb.RawPtr());
            bind(SHADER_TYPE_PIXEL, "Constants", w.Cb.RawPtr());
            w.MaskCompTexA = origTex;
            w.MaskCompTexB = w.P[0].RawPtr();
        }

        const Mat4    ortho = Scale(2.f, 2.f, 1.f);
        ITextureView* rtv   = w.MaskOut->GetDefaultView(TEXTURE_VIEW_RENDER_TARGET);
        Ctx->SetRenderTargets(1, &rtv, nullptr, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
        Viewport vp;
        vp.TopLeftX = 0.f;
        vp.TopLeftY = 0.f;
        vp.Width    = (float)curW;
        vp.Height   = (float)curH;
        Ctx->SetViewports(1, &vp, (Uint32)curW, (Uint32)curH);
        {
            MapHelper<Consts> map(Ctx, w.Cb.RawPtr(), MAP_WRITE, MAP_FLAG_DISCARD);
            Consts*           c = map.operator->();
            std::memset(c, 0, sizeof(Consts));
            std::memcpy(c->Mvp, ortho.m, sizeof(c->Mvp));
            c->FxIn[1] = d.FxAspect;
            c->FxIn[2] = inRoomX;
            c->FxIn[3] = inRoomY;
            for (int f = 0; f < kMaskFloats; ++f)
                c->FxM[0][f] = d.FxMasks->M[fx][f];
            std::memcpy(c->FxPts, d.FxMasks->Pts, (size_t)std::min(d.FxMasks->PointCount, kMaskPoolPoints) * 2 * sizeof(float));
        }
        Ctx->SetPipelineState(BlurMaskCompositePso);
        Ctx->CommitShaderResources(w.MaskCompSrb, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
        DrawAttribs da;
        da.NumVertices = 6;
        Ctx->Draw(da);
        resultTex = w.MaskOut.RawPtr();
    }

    IShaderResourceBinding* r = BlurResultSrbFor(w, resultTex, cb);
    if (!r || !resultTex)
    {
        out.Why = "the blur result could not be bound";
        return false;
    }
    const TextureDesc& td = resultTex->GetDesc();
    out.Srb               = r;
    out.Tex               = resultTex;
    out.W                 = (int)td.Width;
    out.H                 = (int)td.Height;
    return true;
}

// Nodes that were not needed this frame give their textures back after a few seconds (called at the start of PrepareChainPasses with last frame's count)
void SRRenderer::TrimHostBlurs()
{
    for (size_t i = (size_t)HostBlurUsed; i < HostBlurWorks.size(); ++i)
    {
        if (HostBlurWorks[i].Levels >= 0 && FrameId > HostBlurWorks[i].LastFrame + 300)
            HostBlurWorks[i] = BlurWork{};
    }
}

uint64_t SRRenderer::HostBlurBytes() const
{
    uint64_t b = 0;
    for (const BlurWork& w : HostBlurWorks)
    {
        for (const auto& t : w.Chain)
        {
            if (t)
                b += (uint64_t)t->GetDesc().Width * (uint64_t)t->GetDesc().Height * 8ull;
        }
        for (const auto& t : w.P)
        {
            if (t)
                b += (uint64_t)t->GetDesc().Width * (uint64_t)t->GetDesc().Height * 8ull;
        }
        if (w.MaskSrc)
            b += (uint64_t)w.MaskSrc->GetDesc().Width * (uint64_t)w.MaskSrc->GetDesc().Height * 8ull;
        if (w.MaskOut)
            b += (uint64_t)w.MaskOut->GetDesc().Width * (uint64_t)w.MaskOut->GetDesc().Height * 8ull;
    }
    return b;
}
