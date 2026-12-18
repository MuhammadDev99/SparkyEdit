// Api/ViewApi.cpp: the overlay and the scene view: camera, geometry, HUD pictures. Split out of the former SceneRenderer.cpp; the code is unchanged.
#include "Internal/RendererContext.h"

SR_API void SR_SetOverlay(SRRenderer* r, const float* quads, int count)
{
    if (!r)
        return;
    r->Overlay.clear();
    if (!quads || count <= 0)
        return;

    constexpr int kMaxQuads = 65536; // only a sanity bound against a corrupt count: the overlay is one vertex buffer and one draw, so quads are cheap
    count = std::min(count, kMaxQuads);
    r->Overlay.resize((size_t)count);
    for (int i = 0; i < count; ++i)
    {
        const float* q = quads + (size_t)i * 12;
        std::memcpy(r->Overlay[(size_t)i].P, q, sizeof(float) * 8);
        std::memcpy(r->Overlay[(size_t)i].Color, q + 8, sizeof(float) * 4);
    }
}

SR_API void SR_SetSurroundColor(SRRenderer* r, float rVal, float gVal, float bVal)
{
    if (!r)
        return;
    r->SurroundColor[0] = rVal;
    r->SurroundColor[1] = gVal;
    r->SurroundColor[2] = bVal;
}

SR_API void SR_SetViewTransform(SRRenderer* r, float zoom, float panX, float panY)
{
    if (!r)
        return;
    r->ViewZoom = std::clamp(zoom, 0.01f, 256.f);
    r->ViewPanX = panX;
    r->ViewPanY = panY;
}

// ---- scene view (free camera) ----

SR_API void SR_SetViewCamera(SRRenderer* r, const float* viewProj, const float* eye, const float* clearRgb)
{
    if (!r)
        return;
    if (!viewProj)
    {
        r->ViewActive = false;
        return;
    }
    std::memcpy(r->ViewProj.m, viewProj, sizeof(float) * 16);
    if (eye)
        std::memcpy(r->ViewEye, eye, sizeof(float) * 3);
    if (clearRgb)
        std::memcpy(r->ViewClear, clearRgb, sizeof(float) * 3);
    r->ViewActive = true;
}

SR_API void SR_SetViewGeometry(SRRenderer* r, int pass, const float* verts, int count)
{
    if (!r || pass < 0 || pass > 1)
        return;
    std::vector<ViewVertex>& v = r->ViewGeo[pass];
    v.clear();
    if (!verts || count <= 0)
        return;

    constexpr int kMaxVertices = 1 << 18;
    count = std::min(count, kMaxVertices);
    count -= count % 3; // whole triangles only
    v.resize((size_t)count);
    std::memcpy(v.data(), verts, (size_t)count * sizeof(ViewVertex));
}

SR_API void SR_SetHudImage(SRRenderer* r, int id, const unsigned char* bgra, int w, int h, int x, int y)
{
    if (!r || id < 0 || id >= 8 || g_deviceLost || r->DeviceLost)
        return;
    CtxLock     ctxLock;
    NativeScope scope("SR_SetHudImage");
    r->CheckDeviceLost("SR_SetHudImage");
    if (r->DeviceLost)
        return;
    HudImage& hud = r->Hud[id];

    if (w <= 0 || h <= 0)
    {
        hud.Visible = false;
        return;
    }

    hud.X = x;
    hud.Y = y;
    if (!bgra)
    {
        hud.Visible = hud.Tex != nullptr; // only moved
        return;
    }
    if (!r->HudPso || !r->HudCb)
    {
        hud.Visible = false;
        return;
    }

    if (!hud.Tex || hud.W != w || hud.H != h)
    {
        hud.Srb.Release();
        hud.Tex.Release();

        TextureDesc td;
        td.Name      = "Sparky HUD";
        td.Type      = RESOURCE_DIM_TEX_2D;
        td.Width     = (Uint32)w;
        td.Height    = (Uint32)h;
        td.MipLevels = 1;
        td.Format    = TEX_FORMAT_BGRA8_UNORM;
        td.BindFlags = BIND_SHADER_RESOURCE;
        td.Usage     = USAGE_DEFAULT;
        r->Device->CreateTexture(td, nullptr, &hud.Tex);
        if (!hud.Tex)
        {
            hud.Visible = false;
            return;
        }

        r->HudPso->CreateShaderResourceBinding(&hud.Srb, true);
        if (!hud.Srb)
        {
            hud.Tex.Release();
            hud.Visible = false;
            return;
        }
        if (IShaderResourceVariable* v = hud.Srb->GetVariableByName(SHADER_TYPE_VERTEX, "HudConstants"))
            v->Set(r->HudCb);
        if (IShaderResourceVariable* v = hud.Srb->GetVariableByName(SHADER_TYPE_PIXEL, "g_Tex"))
            v->Set(hud.Tex->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE));
        hud.W = w;
        hud.H = h;
    }

    Box box{0, (Uint32)w, 0, (Uint32)h};
    TextureSubResData sub;
    sub.pData  = bgra;
    sub.Stride = (Uint64)w * 4;
    r->Ctx->UpdateTexture(hud.Tex, 0, 0, box, sub, RESOURCE_STATE_TRANSITION_MODE_TRANSITION, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
    hud.Visible = true;
}
