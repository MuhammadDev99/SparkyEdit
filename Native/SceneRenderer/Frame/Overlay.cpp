// Frame/Overlay.cpp: the viewer overlay, the scene view geometry and the HUD pictures. Split out of the former SceneRenderer.cpp; the code is unchanged.
#include "Internal/RendererContext.h"

// Draws the on-screen controls over the finished window picture (called from Blit, before Present). Window pixels, no letterbox.
// Every quad becomes 6 vertices in ONE dynamic vertex buffer and the whole overlay is ONE Draw: the cost does not depend on how many quads there are
// (it used to be one constant-buffer update and one Draw per quad, which is why the count had to be capped). Triangles are rasterised in the order
// they are submitted, so the quads still blend over each other exactly in the order the host gave them.
void SRRenderer::DrawOverlay()
{
    if (Overlay.empty() || !OverlayPso || !OverlaySrb)
        return;

    const OutputDesc sc = OutputSize(); // the visible part of the swap chain
    if (sc.Width == 0 || sc.Height == 0)
        return;

    const float invW = 2.f / (float)sc.Width;
    const float invH = 2.f / (float)sc.Height;

    OverlayVerts.clear();
    OverlayVerts.reserve(Overlay.size() * 6);
    static constexpr int kCorner[6] = {0, 1, 2, 0, 2, 3};
    for (const OverlayQuad& q : Overlay)
    {
        for (int k = 0; k < 6; ++k)
        {
            const int c = kCorner[k];
            ViewVertex v;
            v.P[0] = q.P[c * 2] * invW - 1.f;
            v.P[1] = 1.f - q.P[c * 2 + 1] * invH;
            v.P[2] = 0.f;
            v.P[3] = 1.f;
            std::memcpy(v.C, q.Color, sizeof(v.C));
            OverlayVerts.push_back(v);
        }
    }

    const Uint32 need = (Uint32)OverlayVerts.size();
    if (!OverlayVb || OverlayVbCapacity < need)
    {
        Uint32 cap = std::max<Uint32>(2048u, OverlayVbCapacity);
        while (cap < need)
            cap *= 2;
        BufferDesc bd;
        bd.Name           = "Sparky overlay vertices";
        bd.Size           = (Uint64)cap * sizeof(ViewVertex);
        bd.Usage          = USAGE_DYNAMIC;
        bd.BindFlags      = BIND_VERTEX_BUFFER;
        bd.CPUAccessFlags = CPU_ACCESS_WRITE;
        OverlayVb.Release();
        Device->CreateBuffer(bd, nullptr, &OverlayVb);
        if (!OverlayVb)
        {
            OverlayVbCapacity = 0;
            return;
        }
        OverlayVbCapacity = cap;
    }

    {
        MapHelper<ViewVertex> map(Ctx, OverlayVb, MAP_WRITE, MAP_FLAG_DISCARD);
        std::memcpy(map.operator->(), OverlayVerts.data(), (size_t)need * sizeof(ViewVertex));
    }

    Viewport vp;
    vp.TopLeftX = 0.f;
    vp.TopLeftY = 0.f;
    vp.Width    = (float)sc.Width;
    vp.Height   = (float)sc.Height;

    IBuffer* vbs[]  = {OverlayVb};
    Uint64   offs[] = {0};

    // Smooth edges: draw into the multisampled target first, resolve it, then lay the result over the window. The quads blend exactly as before
    // (what is left in the cleared target is premultiplied colour, which is what the composite pass expects).
    if (OverlayMsPso && OverlayMsSrb && OverlayCompPso && EnsureOverlayTargets((int)sc.Width, (int)sc.Height))
    {
        ITextureView* msRtv = OverlayMS->GetDefaultView(TEXTURE_VIEW_RENDER_TARGET);
        Ctx->SetRenderTargets(1, &msRtv, nullptr, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
        const float clear[] = {0.f, 0.f, 0.f, 0.f};
        Ctx->ClearRenderTarget(msRtv, clear, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
        Ctx->SetViewports(1, &vp, sc.Width, sc.Height);
        Ctx->SetPipelineState(OverlayMsPso);
        Ctx->CommitShaderResources(OverlayMsSrb, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
        Ctx->SetVertexBuffers(0, 1, vbs, offs, RESOURCE_STATE_TRANSITION_MODE_TRANSITION, SET_VERTEX_BUFFERS_FLAG_RESET);
        DrawAttribs da;
        da.NumVertices = need;
        Ctx->Draw(da);

        ResolveTextureSubresourceAttribs ra;
        ra.SrcTextureTransitionMode = RESOURCE_STATE_TRANSITION_MODE_TRANSITION;
        ra.DstTextureTransitionMode = RESOURCE_STATE_TRANSITION_MODE_TRANSITION;
        Ctx->ResolveTextureSubresource(OverlayMS, OverlayRT, ra);

        // back to the window, and the resolved overlay over it
        ITextureView* rtv = Swap->GetCurrentBackBufferRTV();
        Ctx->SetRenderTargets(1, &rtv, nullptr, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
        Ctx->SetViewports(1, &vp, sc.Width, sc.Height);
        Ctx->SetPipelineState(OverlayCompPso);
        Ctx->CommitShaderResources(OverlayCompSrb, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
        DrawAttribs comp;
        comp.NumVertices = 6;
        Ctx->Draw(comp);
        return;
    }

    // No multisampling (switched off, or not available): straight into the window
    Ctx->SetViewports(1, &vp, sc.Width, sc.Height);
    Ctx->SetPipelineState(OverlayPso);
    Ctx->CommitShaderResources(OverlaySrb, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
    Ctx->SetVertexBuffers(0, 1, vbs, offs, RESOURCE_STATE_TRANSITION_MODE_TRANSITION, SET_VERTEX_BUFFERS_FLAG_RESET);

    DrawAttribs da;
    da.NumVertices = need;
    Ctx->Draw(da);
}

// (Re)creates the multisampled overlay target and its resolve texture when the window size changed. False when they cannot be made (the caller draws without them).
bool SRRenderer::EnsureOverlayTargets(int w, int h)
{
    if (OverlayMS && OverlayRT && OverlayCompSrb && OverlayTexW == w && OverlayTexH == h)
        return true;
    if (OverlayTexFailed && OverlayTexW == w && OverlayTexH == h)
        return false;

    OverlayCompSrb.Release();
    OverlayMS.Release();
    OverlayRT.Release();
    OverlayTexW      = w;
    OverlayTexH      = h;
    OverlayTexFailed = true;
    if (w <= 0 || h <= 0)
        return false;

    TextureDesc td;
    td.Name      = "Sparky overlay (resolved)";
    td.Type      = RESOURCE_DIM_TEX_2D;
    td.Width     = (Uint32)w;
    td.Height    = (Uint32)h;
    td.MipLevels = 1;
    td.Format    = Swap->GetDesc().ColorBufferFormat;
    td.BindFlags = BIND_SHADER_RESOURCE | BIND_RENDER_TARGET;
    td.Usage     = USAGE_DEFAULT;
    Device->CreateTexture(td, nullptr, &OverlayRT);

    td.Name        = "Sparky overlay (multisampled)";
    td.SampleCount = (Uint32)SampleCount;
    td.BindFlags   = BIND_RENDER_TARGET;
    Device->CreateTexture(td, nullptr, &OverlayMS);

    if (OverlayRT && OverlayMS)
    {
        OverlayCompPso->CreateShaderResourceBinding(&OverlayCompSrb, true);
        if (OverlayCompSrb)
        {
            if (IShaderResourceVariable* v = OverlayCompSrb->GetVariableByName(SHADER_TYPE_PIXEL, "g_Overlay"))
            {
                v->Set(OverlayRT->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE));
                OverlayTexFailed = false;
            }
        }
    }
    if (OverlayTexFailed)
    {
        g_lastError.clear();
        OverlayCompSrb.Release();
        OverlayMS.Release();
        OverlayRT.Release();
        return false;
    }
    return true;
}

// Draws the host's pre-projected triangles of one pass (called from RenderCanvas, inside the canvas pass).
void SRRenderer::DrawGeo(int pass)
{
    const std::vector<ViewVertex>& v = ViewGeo[pass];
    if (v.empty() || !GeoPso[pass] || !GeoSrb[pass])
        return;

    const Uint32 need = (Uint32)v.size();
    if (!GeoVb || GeoVbCapacity < need)
    {
        Uint32 cap = std::max<Uint32>(4096u, GeoVbCapacity);
        while (cap < need)
            cap *= 2;
        BufferDesc bd;
        bd.Name           = "Sparky view geometry";
        bd.Size           = (Uint64)cap * sizeof(ViewVertex);
        bd.Usage          = USAGE_DYNAMIC;
        bd.BindFlags      = BIND_VERTEX_BUFFER;
        bd.CPUAccessFlags = CPU_ACCESS_WRITE;
        GeoVb.Release();
        Device->CreateBuffer(bd, nullptr, &GeoVb);
        if (!GeoVb)
        {
            GeoVbCapacity = 0;
            return;
        }
        GeoVbCapacity = cap;
    }

    {
        MapHelper<ViewVertex> map(Ctx, GeoVb, MAP_WRITE, MAP_FLAG_DISCARD);
        std::memcpy(map.operator->(), v.data(), (size_t)need * sizeof(ViewVertex));
    }

    Ctx->SetPipelineState(GeoPso[pass]);
    Ctx->CommitShaderResources(GeoSrb[pass], RESOURCE_STATE_TRANSITION_MODE_TRANSITION);

    IBuffer* vbs[]  = {GeoVb};
    Uint64   offs[] = {0};
    Ctx->SetVertexBuffers(0, 1, vbs, offs, RESOURCE_STATE_TRANSITION_MODE_TRANSITION, SET_VERTEX_BUFFERS_FLAG_RESET);

    DrawAttribs da;
    da.NumVertices = need;
    Ctx->Draw(da);
}

// Draws the HUD pictures over the finished window picture (called from Blit, before Present). Window pixels.
void SRRenderer::DrawHud()
{
    if (!HudPso || !HudCb)
        return;

    const OutputDesc sc = OutputSize(); // the visible part of the swap chain
    if (sc.Width == 0 || sc.Height == 0)
        return;

    bool any = false;
    for (const HudImage& h : Hud)
        any = any || (h.Visible && h.Tex && h.Srb);
    if (!any)
        return;

    Viewport vp;
    vp.TopLeftX = 0.f;
    vp.TopLeftY = 0.f;
    vp.Width    = (float)sc.Width;
    vp.Height   = (float)sc.Height;
    Ctx->SetViewports(1, &vp, sc.Width, sc.Height);
    Ctx->SetPipelineState(HudPso);

    for (const HudImage& h : Hud)
    {
        if (!h.Visible || !h.Tex || !h.Srb)
            continue;
        {
            MapHelper<HudConsts> cb(Ctx, HudCb, MAP_WRITE, MAP_FLAG_DISCARD);
            cb->Rect[0]   = (float)h.X;
            cb->Rect[1]   = (float)h.Y;
            cb->Rect[2]   = (float)h.W;
            cb->Rect[3]   = (float)h.H;
            cb->Screen[0] = (float)sc.Width;
            cb->Screen[1] = (float)sc.Height;
            cb->Screen[2] = 0.f;
            cb->Screen[3] = 0.f;
        }
        Ctx->CommitShaderResources(h.Srb, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
        DrawAttribs da;
        da.NumVertices = 6;
        Ctx->Draw(da);
    }
}
