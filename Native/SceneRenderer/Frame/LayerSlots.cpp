// Frame/LayerSlots.cpp: the per layer slots: constant buffers, textures and bindings. Split out of the former SceneRenderer.cpp; the code is unchanged.
#include "Internal/RendererContext.h"

// (Re)creates a slot's textures when the size or layout changed, and rebinds its SRB.
bool SRRenderer::EnsureCb(Slot& s)
{
    if (s.Cb)
        return true;
    BufferDesc bd;
    bd.Name           = "Sparky constants";
    bd.Size           = sizeof(Consts);
    bd.Usage          = USAGE_DYNAMIC;
    bd.BindFlags      = BIND_UNIFORM_BUFFER;
    bd.CPUAccessFlags = CPU_ACCESS_WRITE;
    Device->CreateBuffer(bd, nullptr, &s.Cb);
    return s.Cb != nullptr;
}

bool SRRenderer::EnsureSlot(Slot& s, int w, int h, int layout)
{
    if (!EnsureCb(s))
        return false;

    if (s.TexA && s.Width == w && s.Height == h && s.Layout == layout && s.Srb)
        return true;

    s.TexA.Release();
    s.TexB.Release();
    s.TexC.Release();
    s.Srb.Release();

    const int cw = (w + 1) / 2, ch = (h + 1) / 2;
    auto make = [&](int tw, int th, TEXTURE_FORMAT fmt, const char* name) {
        TextureDesc td;
        td.Name      = name;
        td.Type      = RESOURCE_DIM_TEX_2D;
        td.Width     = (Uint32)tw;
        td.Height    = (Uint32)th;
        td.Format    = fmt;
        td.BindFlags = BIND_SHADER_RESOURCE;
        td.Usage     = USAGE_DEFAULT;
        RefCntAutoPtr<ITexture> t;
        Device->CreateTexture(td, nullptr, &t);
        return t;
    };

    s.TexA = make(w, h, FormatA(layout), "Sparky A");
    if (layout == SR_NV12)
        s.TexB = make(cw, ch, TEX_FORMAT_RG8_UNORM, "Sparky UV");
    else if (layout == SR_I420)
    {
        s.TexB = make(cw, ch, TEX_FORMAT_R8_UNORM, "Sparky U");
        s.TexC = make(cw, ch, TEX_FORMAT_R8_UNORM, "Sparky V");
    }
    if (!s.TexA || (layout != SR_BGRA && !s.TexB) || (layout == SR_I420 && !s.TexC))
        return false;

    CreateLayerSrb(Pso.RawPtr(), s.Srb);
    if (!s.Srb)
        return false;

    ITextureView* a = s.TexA->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE);
    ITextureView* b = (s.TexB ? s.TexB : Dummy)->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE);
    ITextureView* c = (s.TexC ? s.TexC : Dummy)->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE);
    auto bind = [&](SHADER_TYPE stage, const char* name, IDeviceObject* obj) {
        if (IShaderResourceVariable* v = s.Srb->GetVariableByName(stage, name))
            v->Set(obj);
    };
    bind(SHADER_TYPE_PIXEL, "g_TexA", a);
    bind(SHADER_TYPE_PIXEL, "g_TexB", b);
    bind(SHADER_TYPE_PIXEL, "g_TexC", c);
    bind(SHADER_TYPE_VERTEX, "Constants", s.Cb);
    bind(SHADER_TYPE_PIXEL, "Constants", s.Cb);

    s.Width  = w;
    s.Height = h;
    s.Layout = layout;
    return true;
}

bool SRRenderer::EnsureTextRt(Slot& s, int w, int h)
{
    if (!EnsureCb(s))
        return false;

    constexpr int kMaxSide = 4096;
    w = std::max(1, w);
    h = std::max(1, h);
    if (w > kMaxSide || h > kMaxSide)
    {
        const double k = (double)kMaxSide / (double)std::max(w, h);
        w = std::max(1, (int)std::lround(w * k));
        h = std::max(1, (int)std::lround(h * k));
    }

    if (s.TextRT && s.TextSrb && s.TextRtW == w && s.TextRtH == h)
        return true;

    s.TextRT.Release();
    s.TextSrb.Release();

    TextureDesc td;
    td.Name      = "Sparky text RT";
    td.Type      = RESOURCE_DIM_TEX_2D;
    td.Width     = (Uint32)w;
    td.Height    = (Uint32)h;
    td.MipLevels = 1;
    td.Format    = Swap->GetDesc().ColorBufferFormat;
    td.BindFlags = BIND_SHADER_RESOURCE | BIND_RENDER_TARGET;
    td.Usage     = USAGE_DEFAULT;
    td.ClearValue.Format   = td.Format;
    td.ClearValue.Color[0] = 0.f;
    td.ClearValue.Color[1] = 0.f;
    td.ClearValue.Color[2] = 0.f;
    td.ClearValue.Color[3] = 0.f;
    Device->CreateTexture(td, nullptr, &s.TextRT);
    if (!s.TextRT)
        return false;

    CreateLayerSrb(Pso.RawPtr(), s.TextSrb);
    if (!s.TextSrb)
    {
        s.TextRT.Release();
        return false;
    }

    ITextureView* srv   = s.TextRT->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE);
    ITextureView* dummy = Dummy->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE);
    auto bind = [&](SHADER_TYPE stage, const char* name, IDeviceObject* obj) {
        if (IShaderResourceVariable* v = s.TextSrb->GetVariableByName(stage, name))
            v->Set(obj);
    };
    bind(SHADER_TYPE_PIXEL, "g_TexA", srv);
    bind(SHADER_TYPE_PIXEL, "g_TexB", dummy);
    bind(SHADER_TYPE_PIXEL, "g_TexC", dummy);
    bind(SHADER_TYPE_VERTEX, "Constants", s.Cb);
    bind(SHADER_TYPE_PIXEL, "Constants", s.Cb);

    s.TextRtW = w;
    s.TextRtH = h;
    return true;
}
