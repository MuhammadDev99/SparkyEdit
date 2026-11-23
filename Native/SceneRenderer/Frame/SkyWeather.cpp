// Frame/SkyWeather.cpp: the Sky clip (SR_SetSky). Shaders in Shaders/SkyShaders.h:
//   DrawSkyBackdrop  right after the canvas is cleared, before any layer: the procedural sky (gradient, sun, moon, stars, clouds) replaces the flat clear colour.
//   ApplyWeather     at the moment the 3D scene is finished (the same hooks as the depth of field, see RenderCanvas.cpp):
//                      1. rain and snow (the ray march, the only expensive part) into a SMALL offscreen target, canvas / SkyPrecipScale per axis (default 2: a quarter of the pixels)
//                      2. full resolution: the fog from the depth buffer + that small target upsampled, blended over the canvas.
// Both are built on first use, never at startup. Without SR_SetSky (or with an older DLL on the C# side) nothing here runs and the canvas is cleared to black / the scene view colour as before.
#include "Internal/RendererContext.h"
#include "Shaders/LayerShaders.h"
#include "Shaders/SkyShaders.h"

#include <algorithm>
#include <cmath>
#include <cstring>
#include <string>

bool SRRenderer::EnsureSkyPipelines()
{
    if (SkyPipelinesTried)
        return SkyPipelinesOk;
    SkyPipelinesTried = true;
    if (!Device || !Swap)
        return false;

    ShaderCreateInfo sci;
    sci.SourceLanguage  = SHADER_SOURCE_LANGUAGE_HLSL;
    sci.CompileFlags    = SHADER_COMPILE_FLAG_PACK_MATRIX_ROW_MAJOR;
    sci.Desc.ShaderType = SHADER_TYPE_VERTEX;
    sci.EntryPoint      = "main";
    sci.Desc.Name       = "Sparky sky VS";
    sci.Source          = kVS;
    SparkyCreateShader(Device, sci, &SkyVs);
    if (!SkyVs)
    {
        OutputDebugStringA("SceneRenderer: the sky vertex shader did not compile\n");
        return false;
    }

    const std::string samples = "#define SAMPLES " + std::to_string(std::max(SampleCount, 1)) + "\n";

    // backdrop: drawn INTO the canvas pass (canvas colour + depth bound, depth test off, no blend); weather: blended over the canvas with no depth buffer bound (it is read as a texture)
    // kind 0: the backdrop (into the canvas pass: canvas colour + depth bound, no blend)
    // kind 1: the precipitation (into the small RGBA16F target: no MSAA, no depth, no blend)
    // kind 2: the weather composite (blended over the canvas with no depth buffer bound, it is read as a texture; the small target is sampled with a linear clamp sampler)
    auto make = [&](const char* body, const char* name, int kind, RefCntAutoPtr<IPipelineState>& out) -> bool
    {
        const bool weather = kind == 2;
        const std::string src = samples + std::string(kPSTransitionHead) + "\n" + kSkyCommon + "\n" + (kind == 0 ? "" : kSkyWeatherCommon) + "\n" + body;

        RefCntAutoPtr<IDataBlob> psOut;
        RefCntAutoPtr<IShader>   ps;
        ShaderCreateInfo         p;
        p.SourceLanguage  = SHADER_SOURCE_LANGUAGE_HLSL;
        p.CompileFlags    = SHADER_COMPILE_FLAG_PACK_MATRIX_ROW_MAJOR;
        p.Desc.ShaderType = SHADER_TYPE_PIXEL;
        p.EntryPoint      = "main";
        p.Desc.Name       = name;
        p.Source          = src.c_str();
        SparkyCreateShader(Device, p, &ps, &psOut);
        if (!ps)
        {
            std::string msg = std::string("SceneRenderer: sky shader ") + name + " did not compile";
            if (psOut && psOut->GetSize() > 0)
                msg += ":\n" + std::string(psOut->GetConstDataPtr<char>(), psOut->GetSize());
            OutputDebugStringA((msg + "\n").c_str());
            return false;
        }

        GraphicsPipelineStateCreateInfo ci;
        ci.PSODesc.Name         = name;
        ci.PSODesc.PipelineType = PIPELINE_TYPE_GRAPHICS;

        ci.GraphicsPipeline.NumRenderTargets             = 1;
        ci.GraphicsPipeline.RTVFormats[0]                = kind == 1 ? TEX_FORMAT_RGBA16_FLOAT : Swap->GetDesc().ColorBufferFormat;
        ci.GraphicsPipeline.DSVFormat                    = kind == 0 ? TEX_FORMAT_D32_FLOAT : TEX_FORMAT_UNKNOWN;
        ci.GraphicsPipeline.SmplDesc.Count               = kind == 1 ? (Uint8)1 : (Uint8)std::max(SampleCount, 1);
        ci.GraphicsPipeline.PrimitiveTopology            = PRIMITIVE_TOPOLOGY_TRIANGLE_LIST;
        ci.GraphicsPipeline.RasterizerDesc.CullMode      = CULL_MODE_NONE;
        ci.GraphicsPipeline.RasterizerDesc.ScissorEnable = False;
        ci.GraphicsPipeline.DepthStencilDesc.DepthEnable      = False;
        ci.GraphicsPipeline.DepthStencilDesc.DepthWriteEnable = False;

        RenderTargetBlendDesc& bd = ci.GraphicsPipeline.BlendDesc.RenderTargets[0];
        bd.BlendEnable = weather ? True : False;
        if (weather)
        {
            bd.SrcBlend       = BLEND_FACTOR_SRC_ALPHA;
            bd.DestBlend      = BLEND_FACTOR_INV_SRC_ALPHA;
            bd.BlendOp        = BLEND_OPERATION_ADD;
            bd.SrcBlendAlpha  = BLEND_FACTOR_ZERO;   // the canvas stays opaque
            bd.DestBlendAlpha = BLEND_FACTOR_ONE;
            bd.BlendOpAlpha   = BLEND_OPERATION_ADD;
        }

        ci.pVS = SkyVs;
        ci.pPS = ps;
        ci.PSODesc.ResourceLayout.DefaultVariableType = SHADER_RESOURCE_VARIABLE_TYPE_MUTABLE;
        SamplerDesc linearClamp;
        linearClamp.MinFilter = FILTER_TYPE_LINEAR;
        linearClamp.MagFilter = FILTER_TYPE_LINEAR;
        linearClamp.MipFilter = FILTER_TYPE_LINEAR;
        linearClamp.AddressU  = TEXTURE_ADDRESS_CLAMP;
        linearClamp.AddressV  = TEXTURE_ADDRESS_CLAMP;
        linearClamp.AddressW  = TEXTURE_ADDRESS_CLAMP;
        ImmutableSamplerDesc samplers[] = {{SHADER_TYPE_PIXEL, "g_Sampler", linearClamp}};
        if (weather)
        {
            ci.PSODesc.ResourceLayout.ImmutableSamplers    = samplers;
            ci.PSODesc.ResourceLayout.NumImmutableSamplers = 1;
        }

        Device->CreateGraphicsPipelineState(ci, &out);
        if (!out)
            OutputDebugStringA((std::string("SceneRenderer: the sky pipeline ") + name + " could not be created\n").c_str());
        return out != nullptr;
    };

    SkyPipelinesOk = make(kSkyPS, "Sparky sky (backdrop)", 0, SkyPso) && make(kPrecipPS, "Sparky sky (precipitation)", 1, PrecipPso) &&
                     make(kWeatherPS, "Sparky sky (weather)", 2, WeatherPso);
    if (SkyPipelinesOk)
    {
        BufferDesc bd;
        bd.Name           = "Sparky sky constants";
        bd.Size           = sizeof(Consts);
        bd.Usage          = USAGE_DYNAMIC;
        bd.BindFlags      = BIND_UNIFORM_BUFFER;
        bd.CPUAccessFlags = CPU_ACCESS_WRITE;
        Device->CreateBuffer(bd, nullptr, &SkyCb);

        SkyPso->CreateShaderResourceBinding(&SkyBgSrb, true);
        if (!SkyCb || !SkyBgSrb)
            SkyPipelinesOk = false;
        else
        {
            if (IShaderResourceVariable* v = SkyBgSrb->GetVariableByName(SHADER_TYPE_VERTEX, "Constants"))
                v->Set(SkyCb);
            if (IShaderResourceVariable* v = SkyBgSrb->GetVariableByName(SHADER_TYPE_PIXEL, "Constants"))
                v->Set(SkyCb);
        }
    }
    if (!SkyPipelinesOk)
    {
        SkyPso.Release();
        WeatherPso.Release();
        PrecipPso.Release();
        SkyBgSrb.Release();
    }
    return SkyPipelinesOk;
}

// The weather passes read the canvas depth buffer and the precipitation is drawn into a small target: both bindings and the target are made again whenever the canvas is replaced
bool SRRenderer::EnsureWeatherTargets()
{
    if (!CanvasDS || !CanvasDsReadable || !WeatherPso || !PrecipPso || !SkyCb || RtW <= 0 || RtH <= 0)
        return false;

    // The small target holds about half a megapixel whatever the project resolution is (1080p: scale 2 = 960 x 540, 1440p: 3, 4K: 4), so what the weather costs does not grow with the canvas.
    // SPARKYEDIT_WEATHER_SCALE = 1..4 forces a scale (1 = full resolution, the old cost).
    static const int forced = (int)GetEnvInt("SPARKYEDIT_WEATHER_SCALE", 0);
    int              scale  = forced;
    if (scale < 1)
        scale = (int)std::ceil(std::sqrt((double)RtW * (double)RtH / 518400.0) - 1e-6);
    scale          = std::clamp(scale, forced >= 1 ? 1 : 2, 4);
    SkyPrecipScale = scale;
    const int lw           = (RtW + scale - 1) / scale;
    const int lh           = (RtH + scale - 1) / scale;

    if (SkyWxSrb && SkyPrecipSrb && SkyPrecipTex && SkyForDs == CanvasDS.RawPtr() && SkyPrecipW == lw && SkyPrecipH == lh)
        return true;

    SkyWxSrb.Release();
    SkyPrecipSrb.Release();
    SkyPrecipTex.Release();
    SkyForDs    = nullptr;
    SkyPrecipW  = SkyPrecipH = 0;

    TextureDesc td;
    td.Name      = "Sparky sky precipitation (small)";
    td.Type      = RESOURCE_DIM_TEX_2D;
    td.Width     = (Uint32)lw;
    td.Height    = (Uint32)lh;
    td.MipLevels = 1;
    td.Format    = TEX_FORMAT_RGBA16_FLOAT;
    td.BindFlags = BIND_SHADER_RESOURCE | BIND_RENDER_TARGET;
    td.Usage     = USAGE_DEFAULT;
    td.ClearValue.Format = td.Format;
    Device->CreateTexture(td, nullptr, &SkyPrecipTex);
    if (!SkyPrecipTex)
        return false;

    WeatherPso->CreateShaderResourceBinding(&SkyWxSrb, true);
    PrecipPso->CreateShaderResourceBinding(&SkyPrecipSrb, true);
    if (!SkyWxSrb || !SkyPrecipSrb)
    {
        SkyWxSrb.Release();
        SkyPrecipSrb.Release();
        SkyPrecipTex.Release();
        return false;
    }
    auto bind = [&](IShaderResourceBinding* srb, SHADER_TYPE stage, const char* name, IDeviceObject* obj) {
        if (IShaderResourceVariable* v = srb->GetVariableByName(stage, name))
            v->Set(obj);
    };
    ITextureView* depthSrv = CanvasDS->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE);
    for (IShaderResourceBinding* srb : {SkyWxSrb.RawPtr(), SkyPrecipSrb.RawPtr()})
    {
        bind(srb, SHADER_TYPE_VERTEX, "Constants", SkyCb);
        bind(srb, SHADER_TYPE_PIXEL, "Constants", SkyCb);
        bind(srb, SHADER_TYPE_PIXEL, "g_Depth", depthSrv);
    }
    bind(SkyWxSrb, SHADER_TYPE_PIXEL, "g_TexA", SkyPrecipTex->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE));

    SkyForDs   = CanvasDS.RawPtr();
    SkyPrecipW = lw;
    SkyPrecipH = lh;
    return true;
}

// The constants of both passes: the packed sky of SR_SetSky, plus what only the renderer knows (the scene view's rays, the canvas aspect ratio)
void SRRenderer::UploadSky()
{
    MapHelper<Consts> map(Ctx, SkyCb, MAP_WRITE, MAP_FLAG_DISCARD);
    Consts*           c = map.operator->();
    std::memset(c, 0, sizeof(Consts));
    const Mat4 ortho = Scale(2.f, 2.f, 1.f); // kVS maps the unit quad to the whole render target with this
    std::memcpy(c->Mvp, ortho.m, sizeof(c->Mvp));

    float* fx = &c->FxP[0][0]; // g_FxP[n] = fx[4 * n .. 4 * n + 3]
    std::memcpy(fx, SkyData, sizeof(SkyData));
    fx[12 * 4 + 2] = ViewActive ? 1.f : 0.f;
    fx[12 * 4 + 3] = SkyPrecipUpload; // the scale of the small precipitation target while it is drawn, else 0
    fx[13 * 4 + 3] = RtH > 0 ? (float)RtW / (float)RtH : 1.f;
    if (ViewActive)
    {
        // The scene view's rays WITHOUT inverting the matrix (an inverse and a subtraction of the eye lost so much precision that the clouds tore into blocks).
        // Row-vector convention: clip_j = X . col_j (X = world point, w = 1). A ray of constant NDC (x, y) satisfies X . (col0 - x col3) = 0 and X . (col1 - y col3) = 0, so its direction is
        //   d(x, y) = (col0 - x col3) x (col1 - y col3) = a x b  -  x (c x b)  -  y (a x c)        (c x c = 0, so it is affine in x and y)
        // a, b, c, e = the xyz of columns 0, 1, 3 and 2 of the view projection. Done in double.
        const float* m = ViewProj.m;
        auto col = [&](int j, double out[3]) { for (int i = 0; i < 3; ++i) out[i] = (double)m[i * 4 + j]; };
        double a[3], b[3], c[3], e[3];
        col(0, a); col(1, b); col(3, c); col(2, e);
        auto cross = [](const double* u, const double* v, double* o) { o[0] = u[1] * v[2] - u[2] * v[1]; o[1] = u[2] * v[0] - u[0] * v[2]; o[2] = u[0] * v[1] - u[1] * v[0]; };
        double ab[3], cb[3], ac[3];
        cross(a, b, ab); cross(c, b, cb); cross(a, c, ac);
        // facing: the way the clip w grows (perspective), or the way depth grows (orthographic)
        double s = ab[0] * c[0] + ab[1] * c[1] + ab[2] * c[2];
        if (std::fabs(s) < 1e-12)
            s = ab[0] * e[0] + ab[1] * e[1] + ab[2] * e[2];
        const double sign = s < 0.0 ? -1.0 : 1.0;
        for (int i = 0; i < 3; ++i)
        {
            fx[7 * 4 + i] = (float)(-sign * cb[i]); // x
            fx[8 * 4 + i] = (float)(-sign * ac[i]); // y
            fx[9 * 4 + i] = (float)(sign * ab[i]);  // centre
        }
        Mat4 inv;
        if (Inverse(ViewProj, inv))
        {
            fx[13 * 4 + 0] = ViewEye[0];
            fx[13 * 4 + 1] = ViewEye[1];
            fx[13 * 4 + 2] = ViewEye[2];
            std::memcpy(fx + 14 * 4, inv.m, sizeof(inv.m)); // the weather's distances still unproject real depth values
        }
        else
            fx[12 * 4 + 2] = 0.f;
    }
}

// Called by RenderCanvas.cpp with the canvas colour + depth bound, the viewport and scissor set, right after the clear
void SRRenderer::DrawSkyBackdrop()
{
    if (!SkyEnabled || !EnsureSkyPipelines())
        return;
    UploadSky();
    Ctx->SetPipelineState(SkyPso);
    Ctx->CommitShaderResources(SkyBgSrb, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
    DrawAttribs da;
    da.NumVertices = 6;
    Ctx->Draw(da);
}

// Fog, rain and snow over the canvas as it is right now. `rtv` / `dsv` are the canvas targets of the frame; they are bound again (with the viewport and scissor) before this returns true.
// Returns false, and leaves the canvas untouched, when there is no weather or it cannot run (no readable depth buffer, shader failed).
//   pass 1 (only with rain or snow): the flakes, ray marched into the small target. This is where nearly all of the Sky clip's GPU time used to go (a full resolution, multisampled march).
//   pass 2: fog at full resolution + the small target upsampled, blended over the canvas.
bool SRRenderer::ApplyWeather(ITextureView* rtv, ITextureView* dsv, const Viewport& vp, const Rect& scissor)
{
    if (!WeatherWanted() || !CanvasDsReadable)
        return false;
    if (!EnsureSkyPipelines() || !EnsureWeatherTargets())
        return false;

    const bool precip = SkyData[44] > 0.002f || SkyData[45] > 0.002f;
    SkyPrecipUpload   = precip ? (float)SkyPrecipScale : 0.f;
    UploadSky(); // one upload serves both passes

    if (precip)
    {
        ITextureView* pRtv = SkyPrecipTex->GetDefaultView(TEXTURE_VIEW_RENDER_TARGET);
        Ctx->SetRenderTargets(1, &pRtv, nullptr, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
        Viewport pv;
        pv.TopLeftX = 0.f;
        pv.TopLeftY = 0.f;
        pv.Width    = (float)SkyPrecipW;
        pv.Height   = (float)SkyPrecipH;
        Ctx->SetViewports(1, &pv, (Uint32)SkyPrecipW, (Uint32)SkyPrecipH);
        Ctx->SetPipelineState(PrecipPso);
        Ctx->CommitShaderResources(SkyPrecipSrb, RESOURCE_STATE_TRANSITION_MODE_TRANSITION); // also moves the depth buffer to a readable state
        DrawAttribs da;
        da.NumVertices = 6;
        Ctx->Draw(da); // every pixel is written, no clear needed
    }

    // the depth buffer is read as a texture: bind the colour alone
    Ctx->SetRenderTargets(1, &rtv, nullptr, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
    Ctx->SetViewports(1, &vp, (Uint32)RtW, (Uint32)RtH);
    Ctx->SetPipelineState(WeatherPso);
    Ctx->CommitShaderResources(SkyWxSrb, RESOURCE_STATE_TRANSITION_MODE_TRANSITION); // also moves the depth buffer / the small target to a readable state
    DrawAttribs da;
    da.NumVertices = 6;
    Ctx->Draw(da);
    SkyPrecipUpload = 0.f;

    Ctx->SetRenderTargets(1, &rtv, dsv, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
    Ctx->SetViewports(1, &vp, (Uint32)RtW, (Uint32)RtH);
    Ctx->SetScissorRects(1, &scissor, (Uint32)RtW, (Uint32)RtH);
    return true;
}
