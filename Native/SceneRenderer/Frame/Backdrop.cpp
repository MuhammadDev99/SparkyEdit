// Frame/Backdrop.cpp: Stage 07 of the VFX unlock plan, the BACKDROP of an effect (marker `sparky:backdrop`, FetchBackdrop in Shaders/LayerShaders.h kPSBackdropDecl).
//
// What the host does for a flat layer whose LAST pass carries such an effect (Frame/RenderCanvas.cpp, right before that pass is drawn onto the canvas):
//   1. BackdropRectOf: the screen rectangle of the layer's quad (the padded quad of Stage 4 included), grown by the effect's reach (`sparky:backdrop-reach <percent>` of the quad's longer side), clipped to the canvas.
//   2. PlanBackdropGroup: the layers right behind it in draw order that also want a backdrop AND whose rectangles do not overlap any rectangle of the group share ONE copy of the union rectangle
//      (the canvas is resolved / copied once, not once per layer). Nothing else may be drawn between the members: anything drawn in between changes what is under the next layer.
//   3. CaptureBackdrop: resolve the MSAA canvas, copy the rectangle into BackdropTex (top left corner) and build its mip chain (FetchBackdropBlur reads the mips). One texture is kept, made again when a bigger one is needed:
//      the copy and the draw that reads it are in the same command stream in this order, so the next capture can rewrite it.
// The canvas is in the display format (8 bit): the backdrop is not HDR. The cost of a backdrop layer is one canvas resolve (MSAA only, once per group) + one rectangle copy + mips + its own draw; the report line
// "B draw=.. backdrop=<copy|shared|none> ..." says what happened to every layer.
#include <algorithm>
#include <cmath>

#include "Internal/RendererContext.h"

// Does the layer's chain hold an effect with `sparky:backdrop` that compiles?
bool SRRenderer::DrawWantsBackdrop(const DrawCmd& d) const
{
    if (d.FxCount <= 0)
        return false;
    for (int e = 0; e < d.FxCount && e < kMaxFx; ++e)
    {
        auto it = ShaderEffects.find(d.FxIds[e]);
        if (it != ShaderEffects.end() && !it->second.Failed && it->second.UsesBackdrop)
            return true;
    }
    return false;
}

// The reach (fraction of the quad's longer side) the layer's backdrop effects ask for: the largest.
float SRRenderer::BackdropReachOf(const DrawCmd& d) const
{
    float reach = 0.f;
    for (int e = 0; e < d.FxCount && e < kMaxFx; ++e)
    {
        auto it = ShaderEffects.find(d.FxIds[e]);
        if (it != ShaderEffects.end() && !it->second.Failed && it->second.UsesBackdrop)
            reach = std::max(reach, it->second.BackdropReach);
    }
    return reach;
}

// The canvas rectangle (pixels, clipped) that the layer's quad covers plus its reach. False = nothing of it is on the canvas (the layer is not seen).
// d.Model is the unit quad's matrix (the padded quad when a pad effect is on the layer); viewProj is the flat camera. A quad that reaches behind the camera gives the whole canvas.
bool SRRenderer::BackdropRectOf(const DrawCmd& d, const Mat4& viewProj, BackdropRect& out) const
{
    if (RtW <= 0 || RtH <= 0)
        return false;
    const Mat4  mvp   = Mul(d.Model, viewProj);
    const float cx[4] = {-0.5f, 0.5f, 0.5f, -0.5f};
    const float cy[4] = {-0.5f, -0.5f, 0.5f, 0.5f};
    float       minX = 1e30f, minY = 1e30f, maxX = -1e30f, maxY = -1e30f;
    bool        behind = false;
    for (int k = 0; k < 4; ++k)
    {
        const float x = cx[k] * mvp.m[0] + cy[k] * mvp.m[4] + mvp.m[12];
        const float y = cx[k] * mvp.m[1] + cy[k] * mvp.m[5] + mvp.m[13];
        const float w = cx[k] * mvp.m[3] + cy[k] * mvp.m[7] + mvp.m[15];
        if (w < 1e-4f)
        {
            behind = true;
            break;
        }
        const float px = (x / w * 0.5f + 0.5f) * (float)RtW;
        const float py = (0.5f - y / w * 0.5f) * (float)RtH;
        minX = std::min(minX, px);
        maxX = std::max(maxX, px);
        minY = std::min(minY, py);
        maxY = std::max(maxY, py);
    }
    if (behind || !std::isfinite(minX + maxX + minY + maxY))
    {
        out = BackdropRect{0, 0, RtW, RtH};
        return true;
    }
    const float reach = BackdropReachOf(d) * std::max(maxX - minX, maxY - minY) + 2.f; // + 2: a pixel of the bilinear taps on each side
    const int   x0    = std::max(0, (int)std::floor(minX - reach));
    const int   y0    = std::max(0, (int)std::floor(minY - reach));
    const int   x1    = std::min(RtW, (int)std::ceil(maxX + reach));
    const int   y1    = std::min(RtH, (int)std::ceil(maxY + reach));
    if (x1 <= x0 || y1 <= y0)
        return false;
    out = BackdropRect{x0, y0, x1, y1};
    return true;
}

// May this draw take part in a shared copy? Only a plain flat layer whose chain wants a backdrop: everything else changes the canvas in a way the group cannot know about.
bool SRRenderer::BackdropGroupable(const DrawCmd& d) const
{
    if (d.Mesh >= 0 || d.IsAdjust || d.IsIsoBegin || d.IsIsoEnd || d.IsParticles || d.Depth || ViewActive)
        return false;
    if (d.Slot < 0 || d.Slot >= (int)Slots.size() || d.TransEffect > 0 || d.PairRole >= 0 || d.Blend > 0)
        return false;
    return DrawWantsBackdrop(d);
}

// The layers after `first` that share the copy taken for it: consecutive, groupable, not overlapping any rectangle of the group, and the union stays tight (at most 1.5 x the sum of the rectangles' areas).
// unionRect starts as first's rectangle and grows; lastIndex = the last draw index in the group.
void SRRenderer::PlanBackdropGroup(size_t first, const Mat4& viewProj, BackdropRect& unionRect, size_t& lastIndex)
{
    lastIndex = first;
    std::vector<BackdropRect> rects{unionRect};
    int64_t                   sum = (int64_t)unionRect.W() * unionRect.H();
    for (size_t j = first + 1; j < Draws.size() && rects.size() < 8; ++j)
    {
        const DrawCmd& dj = Draws[j];
        if (!BackdropGroupable(dj))
            break;
        BackdropRect rj;
        if (!BackdropRectOf(dj, viewProj, rj))
            break;
        bool overlap = false;
        for (const BackdropRect& r : rects)
            overlap = overlap || (rj.X0 < r.X1 && r.X0 < rj.X1 && rj.Y0 < r.Y1 && r.Y0 < rj.Y1);
        if (overlap)
            break;
        BackdropRect u{std::min(unionRect.X0, rj.X0), std::min(unionRect.Y0, rj.Y0), std::max(unionRect.X1, rj.X1), std::max(unionRect.Y1, rj.Y1)};
        const int64_t s2 = sum + (int64_t)rj.W() * rj.H();
        if ((int64_t)u.W() * u.H() * 2 > s2 * 3)
            break;
        rects.push_back(rj);
        sum       = s2;
        unionRect = u;
        lastIndex = j;
    }
}

// BackdropTex big enough for w x h: sizes are rounded up to 64 (so a moving panel does not make a texture per frame) and the texture is made again when it is too small or more than twice too big (a huge texture
// would make every blur lookup read a deep mip chain of nothing). Full mip chain, same format as the canvas (a plain copy).
bool SRRenderer::EnsureBackdropTex(int w, int h)
{
    if (!Device || !Swap || w <= 0 || h <= 0)
        return false;
    const int bw = (w + 63) / 64 * 64, bh = (h + 63) / 64 * 64;
    if (BackdropTex && BackdropTexW >= bw && BackdropTexH >= bh && BackdropTexW <= bw * 2 && BackdropTexH <= bh * 2)
        return true;
    BackdropTex.Release();
    BackdropTexW = BackdropTexH = 0;
    TextureDesc td;
    td.Name      = "Sparky backdrop";
    td.Type      = RESOURCE_DIM_TEX_2D;
    td.Width     = (Uint32)bw;
    td.Height    = (Uint32)bh;
    td.MipLevels = 0; // the full chain
    td.Format    = Swap->GetDesc().ColorBufferFormat;
    td.BindFlags = BIND_SHADER_RESOURCE | BIND_RENDER_TARGET; // (GenerateMips needs the render target flag)
    td.MiscFlags = MISC_TEXTURE_FLAG_GENERATE_MIPS;
    td.Usage     = USAGE_DEFAULT;
    Device->CreateTexture(td, nullptr, &BackdropTex);
    if (!BackdropTex)
        return false;
    BackdropTexW = bw;
    BackdropTexH = bh;
    return true;
}

// Copies the rectangle of the canvas into BackdropTex (top left) and builds the mips. The canvas must be a finished picture at this point (the 3D scene flushed). Leaves the render targets UNBOUND:
// the caller binds the canvas, the viewport and the scissor again.
bool SRRenderer::CaptureBackdrop(const BackdropRect& r)
{
    if (!BackdropTex || r.Empty() || !CanvasRT)
        return false;
    Ctx->SetRenderTargets(0, nullptr, nullptr, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
    if (CanvasMS)
    {
        ResolveTextureSubresourceAttribs ra;
        ra.SrcTextureTransitionMode = RESOURCE_STATE_TRANSITION_MODE_TRANSITION;
        ra.DstTextureTransitionMode = RESOURCE_STATE_TRANSITION_MODE_TRANSITION;
        Ctx->ResolveTextureSubresource(CanvasMS, CanvasRT, ra);
    }
    Box box;
    box.MinX = (Uint32)r.X0;
    box.MaxX = (Uint32)r.X1;
    box.MinY = (Uint32)r.Y0;
    box.MaxY = (Uint32)r.Y1;
    CopyTextureAttribs ca;
    ca.pSrcTexture              = CanvasRT;
    ca.pSrcBox                  = &box;
    ca.pDstTexture              = BackdropTex;
    ca.DstX                     = 0;
    ca.DstY                     = 0;
    ca.SrcTextureTransitionMode = RESOURCE_STATE_TRANSITION_MODE_TRANSITION;
    ca.DstTextureTransitionMode = RESOURCE_STATE_TRANSITION_MODE_TRANSITION;
    Ctx->CopyTexture(ca);
    Ctx->GenerateMips(BackdropTex->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE));
    return true;
}
