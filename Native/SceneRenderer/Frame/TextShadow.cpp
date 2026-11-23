// Frame/TextShadow.cpp: the GPU drop shadow of text layers. Per layer (only when its shadow key changed, otherwise the slot keeps last frame's picture):
//   1. mask    glyph quads (fill U outline coverage, "over" accumulated) -> T0
//   2. spread  jump flooding distance from the mask -> grown mask (exact round edges, any radius, smooth)  [only with a spread]
//   3. blur    chained 2x2 box reductions while the Gaussian would be wide, then the separable Gaussian -> the slot's ShadowTex  [only with a blur]
// Everything runs one pass after the other on shared scratch textures, so 100 layers cost scratch memory once.
#include "Internal/RendererContext.h"

namespace
{
constexpr int   kTsMaxSide  = 4096;
constexpr float kTsMaxSigma = 6.f; // widest Gaussian run on the (downsampled) picture, in its own pixels: at least 3 pixels per sigma remain, so the GPU's linear stretch shows no kinks

int RoundUp(int v, int m)
{
    return (v + m - 1) / m * m;
}
} // namespace

bool SRRenderer::EnsureTsScratch(int w, int h, bool seeds)
{
    auto make = [&](TEXTURE_FORMAT fmt, int tw, int th, const char* name, RefCntAutoPtr<ITexture>& out) {
        TextureDesc td;
        td.Name      = name;
        td.Type      = RESOURCE_DIM_TEX_2D;
        td.Width     = (Uint32)tw;
        td.Height    = (Uint32)th;
        td.MipLevels = 1;
        td.Format    = fmt;
        td.BindFlags = BIND_SHADER_RESOURCE | BIND_RENDER_TARGET;
        td.Usage     = USAGE_DEFAULT;
        td.ClearValue.Format   = fmt;
        td.ClearValue.Color[0] = td.ClearValue.Color[1] = td.ClearValue.Color[2] = td.ClearValue.Color[3] = 0.f;
        Device->CreateTexture(td, nullptr, &out);
        return out != nullptr;
    };

    if (!TsT[0] || !TsT[1] || TsTW < w || TsTH < h)
    {
        const int nw = RoundUp(std::max(w, TsTW), 256), nh = RoundUp(std::max(h, TsTH), 256);
        TsT[0].Release();
        TsT[1].Release();
        if (!make(TEX_FORMAT_R16_FLOAT, nw, nh, "Sparky text shadow scratch 0", TsT[0]) || !make(TEX_FORMAT_R16_FLOAT, nw, nh, "Sparky text shadow scratch 1", TsT[1]))
        {
            TsT[0].Release();
            TsT[1].Release();
            TsTW = TsTH = 0;
            return false;
        }
        TsTW = nw;
        TsTH = nh;
    }
    if (seeds && (!TsS[0] || !TsS[1] || TsSW < w || TsSH < h))
    {
        const int nw = RoundUp(std::max(w, TsSW), 256), nh = RoundUp(std::max(h, TsSH), 256);
        TsS[0].Release();
        TsS[1].Release();
        if (!make(TEX_FORMAT_RG32_FLOAT, nw, nh, "Sparky text shadow seeds 0", TsS[0]) || !make(TEX_FORMAT_RG32_FLOAT, nw, nh, "Sparky text shadow seeds 1", TsS[1]))
        {
            TsS[0].Release();
            TsS[1].Release();
            TsSW = TsSH = 0;
            return false;
        }
        TsSW = nw;
        TsSH = nh;
    }
    return true;
}

ITextureView* SRRenderer::ShadowViewFor(const DrawCmd& d)
{
    if (d.IsText && d.ShadowReady && d.Slot >= 0 && d.Slot < (int)Slots.size() && Slots[d.Slot].ShadowTex)
        return Slots[d.Slot].ShadowTex->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE);
    return TsDummy ? TsDummy->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE) : nullptr;
}

// Renders one layer's shadow into s.ShadowTex. The shared text vertex buffer must already be uploaded.
bool SRRenderer::RenderTextShadow(Slot& s, const DrawCmd& d)
{
    // ---- the size of the shadow picture. scale = picture pixels per layer pixel (the layer is TextWidth x TextHeight logical pixels).
    double scale = std::clamp((double)d.ShadowScale, 0.25, 4.0);
    scale        = std::min(scale, (double)kTsMaxSide / (double)std::max(d.TextWidth, d.TextHeight));
    const double sigmaNom  = (double)d.ShadowBlur * scale;
    const double spreadNom = (double)d.ShadowSpread * scale;

    // d = how many picture pixels one pixel of the blurred result covers (a power of two): the Gaussian is run on the reduced picture
    int down = 1;
    while (sigmaNom / (double)down > (double)kTsMaxSigma && down < 64)
        down *= 2;

    // The picture is a whole multiple of `down` so every reduced pixel covers exactly `down` picture pixels (the layer maps 0..1 onto the picture, no drift)
    const int lw = std::max(1, (int)std::ceil((double)d.TextWidth * scale / (double)down));
    const int lh = std::max(1, (int)std::ceil((double)d.TextHeight * scale / (double)down));
    const int pw = lw * down, ph = lh * down;
    if (pw > kTsMaxSide + 64 || ph > kTsMaxSide + 64)
        return false;

    const double sx = (double)pw / (double)d.TextWidth, sy = (double)ph / (double)d.TextHeight;
    const double sigmaX = (double)d.ShadowBlur * sx, sigmaY = (double)d.ShadowBlur * sy;
    const float  spread = (float)((double)d.ShadowSpread * 0.5 * (sx + sy));
    (void)spreadNom;
    const bool grow = spread > 0.05f;
    const bool blur = d.ShadowBlur > 0.01f;

    if (!EnsureTsScratch(pw, ph, grow))
        return false;

    // ---- the slot's result texture, exactly lw x lh
    const int finalW = blur ? lw : pw, finalH = blur ? lh : ph;
    if (!s.ShadowTex || s.ShadowW != finalW || s.ShadowH != finalH)
    {
        s.ShadowTex.Release();
        s.ShadowKey = 0;
        TextureDesc td;
        td.Name      = "Sparky text shadow";
        td.Type      = RESOURCE_DIM_TEX_2D;
        td.Width     = (Uint32)finalW;
        td.Height    = (Uint32)finalH;
        td.MipLevels = 1;
        td.Format    = TEX_FORMAT_R16_FLOAT;
        td.BindFlags = BIND_SHADER_RESOURCE | BIND_RENDER_TARGET;
        td.Usage     = USAGE_DEFAULT;
        td.ClearValue.Format = td.Format;
        Device->CreateTexture(td, nullptr, &s.ShadowTex);
        if (!s.ShadowTex)
            return false;
        s.ShadowW = finalW;
        s.ShadowH = finalH;
    }

    auto rtvOf = [&](ITexture* t) { return t->GetDefaultView(TEXTURE_VIEW_RENDER_TARGET); };
    auto srvOf = [&](ITexture* t) { return t->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE); };
    auto setTarget = [&](ITexture* t, int w, int h) {
        ITextureView* rtv = rtvOf(t);
        Ctx->SetRenderTargets(1, &rtv, nullptr, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
        Viewport vp;
        vp.TopLeftX = 0.f;
        vp.TopLeftY = 0.f;
        vp.Width    = (float)w;
        vp.Height   = (float)h;
        Ctx->SetViewports(1, &vp, (Uint32)w, (Uint32)h);
    };

    // One full screen pass: reads `src` (and `mask`) over a region of rw x rh... writes a region of ow x oh of `dst`.
    auto pass = [&](IPipelineState* pso, IShaderResourceBinding* srb, ITexture* dst, int ow, int oh, ITexture* src, ITexture* mask, int rw, int rh, float step, float sigma, float dirX, float dirY, float spreadPx) {
        setTarget(dst, ow, oh);
        {
            MapHelper<TsConsts> cb(Ctx, TsCb, MAP_WRITE, MAP_FLAG_DISCARD);
            cb->A[0] = (float)ow;
            cb->A[1] = (float)oh;
            cb->A[2] = (float)rw;
            cb->A[3] = (float)rh;
            cb->B[0] = step;
            cb->B[1] = sigma;
            cb->B[2] = dirX;
            cb->B[3] = dirY;
            cb->C[0] = spreadPx;
            cb->C[1] = cb->C[2] = cb->C[3] = 0.f;
        }
        if (IShaderResourceVariable* v = srb->GetVariableByName(SHADER_TYPE_PIXEL, "g_Src"))
            v->Set(srvOf(src));
        if (mask)
            if (IShaderResourceVariable* v = srb->GetVariableByName(SHADER_TYPE_PIXEL, "g_Mask"))
                v->Set(srvOf(mask));
        Ctx->SetPipelineState(pso);
        Ctx->CommitShaderResources(srb, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
        DrawAttribs da;
        da.NumVertices = 6;
        Ctx->Draw(da);
    };

    // ---- 1. mask: the layer's glyph quads (positions already include the shadow offset)
    {
        setTarget(TsT[0], pw, ph);
        ITextureView* rtv = rtvOf(TsT[0]);
        const float   clearZero[] = {0.f, 0.f, 0.f, 0.f};
        Ctx->ClearRenderTarget(rtv, clearZero, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);

        const Mat4 ortho = Scale(2.f, 2.f, 1.f);
        {
            MapHelper<TextConsts> cb(Ctx, TextCb, MAP_WRITE, MAP_FLAG_DISCARD);
            std::memcpy(cb->Mvp, ortho.m, sizeof(cb->Mvp));
            cb->Params[0] = cb->Params[1] = cb->Params[2] = cb->Params[3] = 0.f;
            cb->Plane[0] = cb->Plane[1] = cb->Plane[2] = cb->Plane[3] = 0.f;
        }
        Ctx->SetPipelineState(TsMaskPso);
        Ctx->CommitShaderResources(TsMaskSrb, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
        IBuffer* vbs[]  = {TextVb};
        Uint64   offs[] = {0};
        Ctx->SetVertexBuffers(0, 1, vbs, offs, RESOURCE_STATE_TRANSITION_MODE_TRANSITION, SET_VERTEX_BUFFERS_FLAG_RESET);
        DrawAttribs da;
        da.NumVertices         = d.ShadowVertexCount;
        da.StartVertexLocation = d.ShadowFirstVertex;
        Ctx->Draw(da);
    }

    int cur = 0; // which of TsT holds the current picture (region pw x ph)

    // ---- 2. spread: nearest covered pixel by jump flooding, then the distance decides the grown coverage
    if (grow)
    {
        int stepStart = 1;
        while (stepStart < (int)std::ceil(spread) + 2)
            stepStart *= 2;

        pass(TsSeedPso, TsSeedSrb, TsS[0], pw, ph, TsT[cur], nullptr, pw, ph, 0.f, 0.f, 0.f, 0.f, 0.f);
        int seed = 0;
        for (int step = stepStart; step >= 1; step /= 2)
        {
            pass(TsJfaPso, TsJfaSrb, TsS[1 - seed], pw, ph, TsS[seed], nullptr, pw, ph, (float)step, 0.f, 0.f, 0.f, 0.f);
            seed = 1 - seed;
        }
        pass(TsJfaPso, TsJfaSrb, TsS[1 - seed], pw, ph, TsS[seed], nullptr, pw, ph, 1.f, 0.f, 0.f, 0.f, 0.f); // one more step 1 pass (JFA+1) fixes the rare wrong nearest seeds
        seed = 1 - seed;

        pass(TsDilatePso, TsDilateSrb, TsT[1 - cur], pw, ph, TsS[seed], TsT[cur], pw, ph, 0.f, 0.f, 0.f, 0.f, spread);
        cur = 1 - cur;
    }

    // ---- 3. blur (or just copy into the slot's texture)
    if (!blur)
    {
        pass(TsCopyPso, TsCopySrb, s.ShadowTex, pw, ph, TsT[cur], nullptr, pw, ph, 0.f, 0.f, 0.f, 0.f, 0.f);
    }
    else
    {
        int rw = pw, rh = ph;
        for (int dn = down; dn > 1; dn /= 2)
        {
            const int nw = std::max(1, (rw + 1) / 2), nh = std::max(1, (rh + 1) / 2);
            pass(TsDownPso, TsDownSrb, TsT[1 - cur], nw, nh, TsT[cur], nullptr, rw, rh, 0.f, 0.f, 0.f, 0.f, 0.f);
            cur = 1 - cur;
            rw  = nw;
            rh  = nh;
        }
        // A box of `down` pixels adds (down^2 - 1) / 12 to the variance: take it off, what is left is run as the Gaussian on the reduced picture
        auto reduced = [&](double sigma) {
            const double v = sigma * sigma - ((double)down * down - 1.0) / 12.0;
            return (float)std::max(std::sqrt(std::max(v, 0.0)) / (double)down, 0.05);
        };
        pass(TsBlurPso, TsBlurSrb, TsT[1 - cur], rw, rh, TsT[cur], nullptr, rw, rh, 0.f, reduced(sigmaX), 1.f, 0.f, 0.f);
        pass(TsBlurPso, TsBlurSrb, s.ShadowTex, rw, rh, TsT[1 - cur], nullptr, rw, rh, 0.f, reduced(sigmaY), 0.f, 1.f, 0.f);
    }
    return true;
}

// Resolves every text draw's shadow for this frame (rendering the ones whose key changed). Call after the frame's text vertices are uploaded and before any pass that draws text.
void SRRenderer::PrepareTextShadows()
{
    ++TsFrame;
    for (DrawCmd& d : Draws)
    {
        d.ShadowReady = false;
        if (!d.IsText || d.ShadowVertexCount == 0 || !TsReady || d.Slot < 0 || d.Slot >= (int)Slots.size() || !TextVb)
            continue;
        Slot& s = Slots[d.Slot];
        if (s.ShadowTex && s.ShadowKey == d.ShadowKey && d.ShadowKey != 0)
        {
            d.ShadowReady = true; // unchanged: last frame's picture
            continue;
        }
        if (RenderTextShadow(s, d))
        {
            s.ShadowKey   = d.ShadowKey;
            d.ShadowReady = true;
        }
        else
            s.ShadowKey = 0;
    }
}
