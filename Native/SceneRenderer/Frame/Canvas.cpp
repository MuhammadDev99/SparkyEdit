// Frame/Canvas.cpp: the offscreen canvas texture and the black background quad. Split out of the former SceneRenderer.cpp; the code is unchanged.
#include "Internal/RendererContext.h"
#include "Shaders/LayerShaders.h"

#include <algorithm>
#include <string>
#include <mutex>
#include <unordered_map>

// (Re)creates the offscreen canvas texture when the project resolution changed. The canvas is a texture of exactly w x h pixels, so every layer
// is rasterized at the project's resolution no matter how big the window is. Absurd sizes are scaled down (keeping the aspect).
bool SRRenderer::EnsureCanvas(int w, int h)
{
    constexpr int kMaxSide = 8192;
    if (w > kMaxSide || h > kMaxSide)
    {
        const double k = (double)kMaxSide / (double)std::max(w, h);
        w = std::max(1, (int)std::lround(w * k));
        h = std::max(1, (int)std::lround(h * k));
    }

    if (CanvasRT && CanvasDS && RtW == w && RtH == h && BlitPointSrb && BlitLinearSrb)
        return true;

    BlitPointSrb.Release();
    BlitLinearSrb.Release();
    CanvasRT.Release();
    CanvasMS.Release();
    CanvasDS.Release();
    ReleaseMask();
    CanvasDsReadable = false;
    CanvasValid = false;

    TextureDesc td;
    td.Name      = "Sparky canvas";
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
    td.ClearValue.Color[3] = 1.f;
    Device->CreateTexture(td, nullptr, &CanvasRT);
    if (!CanvasRT)
    {
        if (g_lastError.empty())
            g_lastError = "Could not create the canvas render target";
        return false;
    }

    // Depth buffer (and, with MSAA, the multisampled colour target the layers are really drawn into; CanvasRT then only receives the resolve)
    TextureDesc dd;
    dd.Name        = "Sparky canvas depth";
    dd.Type        = RESOURCE_DIM_TEX_2D;
    dd.Width       = (Uint32)w;
    dd.Height      = (Uint32)h;
    dd.MipLevels   = 1;
    dd.SampleCount = (Uint32)SampleCount;
    dd.Format      = TEX_FORMAT_D32_FLOAT;
    dd.BindFlags   = BIND_DEPTH_STENCIL;
    dd.Usage       = USAGE_DEFAULT;
    dd.ClearValue.Format               = dd.Format;
    dd.ClearValue.DepthStencil.Depth   = 1.f;
    dd.ClearValue.DepthStencil.Stencil = 0;
    // The shadow mask pass, the depth of field, the Sky clip's weather and isolated 3D object depth merge read the depth buffer (a typed R32_FLOAT view of it). Fall back to non-readable only if unsupported.
    dd.BindFlags = BIND_DEPTH_STENCIL | BIND_SHADER_RESOURCE;
    Device->CreateTexture(dd, nullptr, &CanvasDS);
    CanvasDsReadable = CanvasDS != nullptr;
    if (!CanvasDS)
    {
        g_lastError.clear();
        dd.BindFlags = BIND_DEPTH_STENCIL;
        Device->CreateTexture(dd, nullptr, &CanvasDS);
    }
    DofDepthFailed = !CanvasDsReadable;
    if (!CanvasDS)
    {
        if (g_lastError.empty())
            g_lastError = "Could not create the canvas depth buffer";
        return false;
    }

    if (SampleCount > 1)
    {
        TextureDesc md = td;
        md.Name        = "Sparky canvas (multisampled)";
        md.SampleCount = (Uint32)SampleCount;
        md.BindFlags   = BIND_RENDER_TARGET;
        Device->CreateTexture(md, nullptr, &CanvasMS);
        if (!CanvasMS)
        {
            if (g_lastError.empty())
                g_lastError = "Could not create the multisampled canvas";
            return false;
        }
    }

    ITextureView* srv = CanvasRT->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE);
    auto bindTo = [&](IPipelineState* pso, RefCntAutoPtr<IShaderResourceBinding>& srb) {
        pso->CreateShaderResourceBinding(&srb, true);
        if (!srb)
            return false;
        if (IShaderResourceVariable* v = srb->GetVariableByName(SHADER_TYPE_PIXEL, "g_Canvas"))
            v->Set(srv);
        return true;
    };
    if (!bindTo(BlitPoint, BlitPointSrb) || !bindTo(BlitLinear, BlitLinearSrb))
        return false;

    RtW = w;
    RtH = h;
    return true;
}

bool SRRenderer::CreateBackground()
{
    BufferDesc bd;
    bd.Name           = "Sparky canvas constants";
    bd.Size           = sizeof(Consts);
    bd.Usage          = USAGE_DYNAMIC;
    bd.BindFlags      = BIND_UNIFORM_BUFFER;
    bd.CPUAccessFlags = CPU_ACCESS_WRITE;
    Device->CreateBuffer(bd, nullptr, &Bg.Cb);
    if (!Bg.Cb)
        return false;

    CreateLayerSrb(Pso.RawPtr(), Bg.Srb);
    if (!Bg.Srb)
        return false;

    ITextureView* d = Dummy->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE);
    auto bind = [&](SHADER_TYPE stage, const char* name, IDeviceObject* obj) {
        if (IShaderResourceVariable* v = Bg.Srb->GetVariableByName(stage, name))
            v->Set(obj);
    };
    bind(SHADER_TYPE_PIXEL, "g_TexA", d);
    bind(SHADER_TYPE_PIXEL, "g_TexB", d);
    bind(SHADER_TYPE_PIXEL, "g_TexC", d);
    bind(SHADER_TYPE_VERTEX, "Constants", Bg.Cb);
    bind(SHADER_TYPE_PIXEL, "Constants", Bg.Cb);
    return true;
}

// The snapshot of the canvas that an adjustment layer's effect chain reads (see RenderCanvas). Same size and format as the canvas, made when first needed and again when the canvas size changes.
// Its bindings are those of an ordinary layer (the effect pipelines are built from the layer pipeline), with the snapshot as the picture (BGRA layout: Mode.x = 0).
bool SRRenderer::EnsureAdjust()
{
    if (!Device || !Swap || !Pso || !Dummy || !CanvasRT || RtW <= 0 || RtH <= 0)
        return false;
    if (AdjSnap && AdjSrb && AdjCb && AdjW == RtW && AdjH == RtH)
        return true;

    AdjSrb.Release();
    AdjSnap.Release();
    AdjW = AdjH = 0;

    if (!AdjCb)
    {
        BufferDesc bd;
        bd.Name           = "Sparky adjustment constants";
        bd.Size           = sizeof(Consts);
        bd.Usage          = USAGE_DYNAMIC;
        bd.BindFlags      = BIND_UNIFORM_BUFFER;
        bd.CPUAccessFlags = CPU_ACCESS_WRITE;
        Device->CreateBuffer(bd, nullptr, &AdjCb);
        if (!AdjCb)
            return false;
    }

    TextureDesc td;
    td.Name      = "Sparky adjustment snapshot";
    td.Type      = RESOURCE_DIM_TEX_2D;
    td.Width     = (Uint32)RtW;
    td.Height    = (Uint32)RtH;
    td.MipLevels = 1;
    td.Format    = Swap->GetDesc().ColorBufferFormat; // the same format as CanvasRT: a plain copy
    td.BindFlags = BIND_SHADER_RESOURCE;
    td.Usage     = USAGE_DEFAULT;
    Device->CreateTexture(td, nullptr, &AdjSnap);
    if (!AdjSnap)
        return false;

    CreateLayerSrb(Pso.RawPtr(), AdjSrb);
    if (!AdjSrb)
    {
        AdjSnap.Release();
        return false;
    }
    ITextureView* dummy = Dummy->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE);
    auto bind = [&](SHADER_TYPE stage, const char* name, IDeviceObject* obj) {
        if (IShaderResourceVariable* v = AdjSrb->GetVariableByName(stage, name))
            v->Set(obj);
    };
    bind(SHADER_TYPE_PIXEL, "g_TexA", AdjSnap->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE));
    bind(SHADER_TYPE_PIXEL, "g_TexB", dummy);
    bind(SHADER_TYPE_PIXEL, "g_TexC", dummy);
    bind(SHADER_TYPE_VERTEX, "Constants", AdjCb);
    bind(SHADER_TYPE_PIXEL, "Constants", AdjCb);

    AdjW = RtW;
    AdjH = RtH;
    return true;
}

// The transparent targets an ISOLATED 3D object is drawn into (SR_BeginIsolate, see RenderCanvas): IsoRT is what the object's effect chain reads (same size and format as the canvas), IsoMS is the
// multisampled target the object is really drawn into when the canvas uses MSAA (the mesh pipelines are built for exactly the canvas' format and sample count). Both are cleared to transparent black
// before every object, so after the resolve IsoRT holds PREMULTIPLIED colour (the mesh pipelines blend colour by SRC_ALPHA and alpha by ONE / INV_SRC_ALPHA: on a transparent target that is c * a, a).
// The bindings are those of an ordinary layer (the effect pipelines are built from the layer pipeline), g_TexA = IsoRT.
// IsoDS: same description as the canvas depth buffer (it is a copy target for it). With the depth of field on, an isolated object is drawn against this copy and NOT into the canvas depth buffer: the
// object's effects (Handheld, Shake ...) move its picture, and the depth of field must not find its original silhouette in the canvas depth (the background behind it would be left sharp).
bool SRRenderer::EnsureIsoDepth()
{
    if (!Device || !CanvasDS || RtW <= 0 || RtH <= 0)
        return false;
    const Diligent::BIND_FLAGS wantFlags = CanvasDsReadable ? (BIND_DEPTH_STENCIL | BIND_SHADER_RESOURCE) : BIND_DEPTH_STENCIL;
    if (IsoDS && IsoDsW == RtW && IsoDsH == RtH && IsoDsSamples == SampleCount && IsoDS->GetDesc().BindFlags == wantFlags)
        return true;
    IsoDS.Release();
    IsoDsW = IsoDsH = IsoDsSamples = 0;
    TextureDesc dd;
    dd.Name        = "Sparky isolated object depth";
    dd.Type        = RESOURCE_DIM_TEX_2D;
    dd.Width       = (Uint32)RtW;
    dd.Height      = (Uint32)RtH;
    dd.MipLevels   = 1;
    dd.SampleCount = (Uint32)SampleCount;
    dd.Format      = TEX_FORMAT_D32_FLOAT;
    dd.BindFlags   = wantFlags;
    dd.Usage       = USAGE_DEFAULT;
    dd.ClearValue.Format               = dd.Format;
    dd.ClearValue.DepthStencil.Depth   = 1.f;
    dd.ClearValue.DepthStencil.Stencil = 0;
    Device->CreateTexture(dd, nullptr, &IsoDS);
    if (!IsoDS)
        return false;
    IsoDsW       = RtW;
    IsoDsH       = RtH;
    IsoDsSamples = SampleCount;
    return true;
}

// Alpha-thresholded depth merge of a deferred isolated 3D object (when subsequent isolated objects, DoF, or Sky weather still read CanvasDS).
// The object was drawn into IsoMS against IsoDS (a copy of CanvasDS), then composited onto CanvasMS after background/enclosing meshes rendered.
// This pass draws a full-screen quad sampling IsoDS depth and the final pre-composite alpha (g_Alpha), discarding where alpha < g_Mode.w and writing IsoDS depth with COMPARISON_FUNC_LESS:
//   pixels where the finished object is substantially opaque update CanvasDS with its real per-pixel depth;
//   pixels that were cut away or only hold translucent blur/glow/shadow halos leave CanvasDS at the background's depth.
// With MSAA the shader reads the nearest of the pixel's samples (matching DepthOfField / SkyWeather).
namespace
{
// The merge pipeline and its binding, one set per renderer. Kept in this file (not as SRRenderer members) so the renderer's header stays as it is.
struct IsoMergeState
{
    RefCntAutoPtr<IPipelineState>         Pso;
    RefCntAutoPtr<IShaderResourceBinding> Srb;
    ITexture*                             For     = nullptr; // the IsoDS the binding was made for
    int                                   Samples = 0;       // the sample count the pipeline was built for
    int                                   BadFor  = 0;       // sample count a build failed for (not tried again)
};
std::unordered_map<const SRRenderer*, IsoMergeState> g_isoMerge;
std::mutex                                           g_isoMergeMtx; // renderers run on different threads (the preview renderer); a node of the map is only ever used by its own renderer
} // namespace

// Called by ~SRRenderer (Frame/Present.cpp) while the device is still alive: drops this renderer's merge pipeline and binding.
void SparkyReleaseIsoDepthMerge(const SRRenderer* r)
{
    std::lock_guard<std::mutex> lock(g_isoMergeMtx);
    g_isoMerge.erase(r);
}

// Used by Frame/RenderCanvas.cpp. True = pso / srb are ready to draw the merge with.
bool SparkyEnsureIsoDepthMerge(SRRenderer& r, IPipelineState*& pso, IShaderResourceBinding*& srb, ITexture* alphaTex)
{
    auto&             Device = r.Device;
    auto&             Swap   = r.Swap;
    auto&             IsoDS  = r.IsoDS;
    auto&             IsoCb  = r.IsoCb;
    IsoMergeState*    stp    = nullptr;
    {
        std::lock_guard<std::mutex> lock(g_isoMergeMtx);
        stp = &g_isoMerge[&r];
    }
    IsoMergeState&    st     = *stp;
    if (!Device || !Swap || !IsoDS || !IsoCb || !r.CanvasDsReadable || !alphaTex)
        return false;
    const int samples = std::max(r.SampleCount, 1);
    if (st.BadFor == samples)
        return false;
    if (st.Pso && st.Srb && st.Samples == samples && st.For == IsoDS.RawPtr())
    {
        if (IShaderResourceVariable* v = st.Srb->GetVariableByName(SHADER_TYPE_PIXEL, "g_Alpha"))
            v->Set(alphaTex->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE));
        pso = st.Pso;
        srb = st.Srb;
        return true;
    }

    st.Srb.Release();
    st.For = nullptr;
    if (!st.Pso || st.Samples != samples)
    {
        st.Pso.Release();
        st.Samples = 0;

        static const char* kMergePS = R"(
cbuffer Constants
{
    float4x4 g_Mvp;
    float4   g_Mode;
};
#if SAMPLES > 1
Texture2DMS<float> g_Depth;
#else
Texture2D<float> g_Depth;
#endif
Texture2D    g_Alpha;
SamplerState g_Sampler;

struct VSOut
{
    float4 Pos : SV_POSITION;
    float2 UV  : TEXCOORD0;
};

void main(in VSOut i, out float depth : SV_Depth)
{
    float a = g_Alpha.SampleLevel(g_Sampler, i.UV, 0).a;
    if (a < g_Mode.w)
        discard;
    int2  p = int2(i.Pos.xy);
    float d = 1.0;
#if SAMPLES > 1
    [unroll] for (int s = 0; s < SAMPLES; ++s)
        d = min(d, g_Depth.Load(p, s));
#else
    d = g_Depth.Load(int3(p, 0));
#endif
    depth = d;
}
)";
        const std::string psSrc = "#define SAMPLES " + std::to_string(samples) + "\n" + kMergePS;

        RefCntAutoPtr<IDataBlob> vsOut, psOut;
        RefCntAutoPtr<IShader>   vs, ps;
        ShaderCreateInfo         sci;
        sci.SourceLanguage  = SHADER_SOURCE_LANGUAGE_HLSL;
        sci.CompileFlags    = SHADER_COMPILE_FLAG_PACK_MATRIX_ROW_MAJOR;
        sci.EntryPoint      = "main";
        sci.Desc.ShaderType = SHADER_TYPE_VERTEX;
        sci.Desc.Name       = "Sparky isolated depth merge VS";
        sci.Source          = kVS;
        SparkyCreateShader(Device, sci, &vs, &vsOut);
        sci.Desc.ShaderType = SHADER_TYPE_PIXEL;
        sci.Desc.Name       = "Sparky isolated depth merge PS";
        sci.Source          = psSrc.c_str();
        SparkyCreateShader(Device, sci, &ps, &psOut);
        if (!vs || !ps)
        {
            std::string msg = "SceneRenderer: the isolated object depth merge shader did not compile";
            if (psOut && psOut->GetSize() > 0)
                msg += ":\n" + std::string(psOut->GetConstDataPtr<char>(), psOut->GetSize());
            OutputDebugStringA((msg + "\n").c_str());
            st.BadFor = samples;
            return false;
        }

        GraphicsPipelineStateCreateInfo ci;
        ci.PSODesc.Name                                       = "Sparky isolated depth merge";
        ci.PSODesc.PipelineType                               = PIPELINE_TYPE_GRAPHICS;
        ci.GraphicsPipeline.NumRenderTargets                  = 0; // depth only
        ci.GraphicsPipeline.DSVFormat                         = TEX_FORMAT_D32_FLOAT;
        ci.GraphicsPipeline.SmplDesc.Count                    = (Uint8)samples;
        ci.GraphicsPipeline.PrimitiveTopology                 = PRIMITIVE_TOPOLOGY_TRIANGLE_LIST;
        ci.GraphicsPipeline.RasterizerDesc.CullMode           = CULL_MODE_NONE;
        ci.GraphicsPipeline.RasterizerDesc.ScissorEnable      = False;
        ci.GraphicsPipeline.DepthStencilDesc.DepthEnable      = True;
        ci.GraphicsPipeline.DepthStencilDesc.DepthWriteEnable = True;
        ci.GraphicsPipeline.DepthStencilDesc.DepthFunc        = COMPARISON_FUNC_LESS;
        ci.pVS                                                = vs;
        ci.pPS                                                = ps;
        ci.PSODesc.ResourceLayout.DefaultVariableType         = SHADER_RESOURCE_VARIABLE_TYPE_MUTABLE;
        ShaderResourceVariableDesc vars[] = {{SHADER_TYPE_PIXEL, "g_Alpha", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC}};
        ci.PSODesc.ResourceLayout.Variables                   = vars;
        ci.PSODesc.ResourceLayout.NumVariables                = 1;
        SamplerDesc linearClamp;
        linearClamp.MinFilter = FILTER_TYPE_LINEAR;
        linearClamp.MagFilter = FILTER_TYPE_LINEAR;
        linearClamp.MipFilter = FILTER_TYPE_LINEAR;
        linearClamp.AddressU  = TEXTURE_ADDRESS_CLAMP;
        linearClamp.AddressV  = TEXTURE_ADDRESS_CLAMP;
        linearClamp.AddressW  = TEXTURE_ADDRESS_CLAMP;
        ImmutableSamplerDesc samplers[] = {{SHADER_TYPE_PIXEL, "g_Sampler", linearClamp}};
        ci.PSODesc.ResourceLayout.ImmutableSamplers           = samplers;
        ci.PSODesc.ResourceLayout.NumImmutableSamplers        = 1;
        Device->CreateGraphicsPipelineState(ci, &st.Pso);
        if (!st.Pso)
        {
            OutputDebugStringA("SceneRenderer: the isolated object depth merge pipeline could not be created\n");
            st.BadFor = samples;
            return false;
        }
        st.Samples = samples;
    }

    st.Pso->CreateShaderResourceBinding(&st.Srb, true);
    if (!st.Srb)
        return false;
    if (IShaderResourceVariable* v = st.Srb->GetVariableByName(SHADER_TYPE_PIXEL, "g_Depth"))
        v->Set(IsoDS->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE));
    if (IShaderResourceVariable* v = st.Srb->GetVariableByName(SHADER_TYPE_VERTEX, "Constants"))
        v->Set(IsoCb);
    if (IShaderResourceVariable* v = st.Srb->GetVariableByName(SHADER_TYPE_PIXEL, "Constants"))
        v->Set(IsoCb);
    if (IShaderResourceVariable* v = st.Srb->GetVariableByName(SHADER_TYPE_PIXEL, "g_Alpha"))
        v->Set(alphaTex->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE));
    st.For = IsoDS.RawPtr();
    pso    = st.Pso;
    srb    = st.Srb;
    return true;
}

bool SRRenderer::EnsureIsolate()
{
    if (!Device || !Swap || !Pso || !Dummy || !CanvasRT || RtW <= 0 || RtH <= 0)
        return false;
    if (IsoRT && IsoSrb && IsoCb && IsoW == RtW && IsoH == RtH && ((SampleCount > 1) == (IsoMS != nullptr)))
        return true;

    IsoSrb.Release();
    IsoRT.Release();
    IsoMS.Release();
    IsoW = IsoH = 0;

    if (!IsoCb)
    {
        BufferDesc bd;
        bd.Name           = "Sparky isolated object constants";
        bd.Size           = sizeof(Consts);
        bd.Usage          = USAGE_DYNAMIC;
        bd.BindFlags      = BIND_UNIFORM_BUFFER;
        bd.CPUAccessFlags = CPU_ACCESS_WRITE;
        Device->CreateBuffer(bd, nullptr, &IsoCb);
        if (!IsoCb)
            return false;
    }

    TextureDesc td;
    td.Name      = "Sparky isolated object";
    td.Type      = RESOURCE_DIM_TEX_2D;
    td.Width     = (Uint32)RtW;
    td.Height    = (Uint32)RtH;
    td.MipLevels = 1;
    td.Format    = Swap->GetDesc().ColorBufferFormat;
    td.BindFlags = BIND_SHADER_RESOURCE | BIND_RENDER_TARGET;
    td.Usage     = USAGE_DEFAULT;
    td.ClearValue.Format   = td.Format;
    td.ClearValue.Color[0] = 0.f;
    td.ClearValue.Color[1] = 0.f;
    td.ClearValue.Color[2] = 0.f;
    td.ClearValue.Color[3] = 0.f;
    Device->CreateTexture(td, nullptr, &IsoRT);
    if (!IsoRT)
        return false;

    if (SampleCount > 1)
    {
        TextureDesc md = td;
        md.Name        = "Sparky isolated object (multisampled)";
        md.SampleCount = (Uint32)SampleCount;
        md.BindFlags   = BIND_RENDER_TARGET;
        Device->CreateTexture(md, nullptr, &IsoMS);
        if (!IsoMS)
        {
            IsoRT.Release();
            return false;
        }
    }

    CreateLayerSrb(Pso.RawPtr(), IsoSrb);
    if (!IsoSrb)
    {
        IsoRT.Release();
        IsoMS.Release();
        return false;
    }
    ITextureView* dummy = Dummy->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE);
    auto bind = [&](SHADER_TYPE stage, const char* name, IDeviceObject* obj) {
        if (IShaderResourceVariable* v = IsoSrb->GetVariableByName(stage, name))
            v->Set(obj);
    };
    bind(SHADER_TYPE_PIXEL, "g_TexA", IsoRT->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE));
    bind(SHADER_TYPE_PIXEL, "g_TexB", dummy);
    bind(SHADER_TYPE_PIXEL, "g_TexC", dummy);
    bind(SHADER_TYPE_VERTEX, "Constants", IsoCb);
    bind(SHADER_TYPE_PIXEL, "Constants", IsoCb);

    IsoW = RtW;
    IsoH = RtH;
    return true;
}

// Stage 03: the two role targets of the pair transitions, their binding (g_TexA = the leaving clip, g_TexB = the arriving clip) and their constants. Same size, format and sample count as the canvas, so
// every layer pipeline draws into them. Made on the first pair transition of a size, kept until the canvas changes size.
bool SRRenderer::EnsurePair()
{
    if (!Device || !Swap || !Pso || !Dummy || !CanvasRT || RtW <= 0 || RtH <= 0)
        return false;
    if (PairRT[0] && PairRT[1] && PairSrb && PairCb && PairW == RtW && PairH == RtH && ((SampleCount > 1) == (PairMS[0] != nullptr)))
        return true;

    auto releaseTargets = [&]() {
        for (int k = 0; k < 2; ++k)
        {
            PairRT[k].Release();
            PairMS[k].Release();
        }
    };
    PairSrb.Release();
    releaseTargets();
    PairW = PairH = 0;

    if (!PairCb)
    {
        BufferDesc bd;
        bd.Name           = "Sparky pair transition constants";
        bd.Size           = sizeof(Consts);
        bd.Usage          = USAGE_DYNAMIC;
        bd.BindFlags      = BIND_UNIFORM_BUFFER;
        bd.CPUAccessFlags = CPU_ACCESS_WRITE;
        Device->CreateBuffer(bd, nullptr, &PairCb);
        if (!PairCb)
            return false;
    }

    for (int k = 0; k < 2; ++k)
    {
        TextureDesc td;
        td.Name      = k == 0 ? "Sparky pair transition (leaving clip)" : "Sparky pair transition (arriving clip)";
        td.Type      = RESOURCE_DIM_TEX_2D;
        td.Width     = (Uint32)RtW;
        td.Height    = (Uint32)RtH;
        td.MipLevels = 1;
        td.Format    = Swap->GetDesc().ColorBufferFormat;
        td.BindFlags = BIND_SHADER_RESOURCE | BIND_RENDER_TARGET;
        td.Usage     = USAGE_DEFAULT;
        td.ClearValue.Format   = td.Format;
        td.ClearValue.Color[0] = 0.f;
        td.ClearValue.Color[1] = 0.f;
        td.ClearValue.Color[2] = 0.f;
        td.ClearValue.Color[3] = 0.f;
        Device->CreateTexture(td, nullptr, &PairRT[k]);
        if (!PairRT[k])
            break;
        if (SampleCount > 1)
        {
            TextureDesc md = td;
            md.SampleCount = (Uint32)SampleCount;
            md.BindFlags   = BIND_RENDER_TARGET;
            Device->CreateTexture(md, nullptr, &PairMS[k]);
            if (!PairMS[k])
                break;
        }
    }
    if (!PairRT[0] || !PairRT[1] || (SampleCount > 1 && (!PairMS[0] || !PairMS[1])))
    {
        releaseTargets();
        return false;
    }

    CreateLayerSrb(Pso.RawPtr(), PairSrb);
    if (!PairSrb)
    {
        releaseTargets();
        return false;
    }
    ITextureView* dummy = Dummy->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE);
    auto bind = [&](SHADER_TYPE stage, const char* name, IDeviceObject* obj) {
        if (IShaderResourceVariable* v = PairSrb->GetVariableByName(stage, name))
            v->Set(obj);
    };
    bind(SHADER_TYPE_PIXEL, "g_TexA", PairRT[0]->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE));
    bind(SHADER_TYPE_PIXEL, "g_TexB", PairRT[1]->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE));
    bind(SHADER_TYPE_PIXEL, "g_TexC", dummy);
    bind(SHADER_TYPE_VERTEX, "Constants", PairCb);
    bind(SHADER_TYPE_PIXEL, "Constants", PairCb);

    PairW = RtW;
    PairH = RtH;
    return true;
}
