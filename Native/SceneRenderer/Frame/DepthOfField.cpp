// Frame/DepthOfField.cpp: the camera's Depth of Field (SR_SetDepthOfField). Run by RenderCanvas.cpp at the moment the 3D scene is finished and its depth buffer is about to be thrown away
// (the first flat layer, an adjustment layer, or the end of the frame): the canvas is snapshotted, then
//   pass 1  snapshot + canvas depth buffer -> DofTex (RGBA16F): colour and the signed circle of confusion of every pixel          (kDofCocPS)
//   pass 2  DofTex -> DofGatherTex (RGBA16F): every pixel gathers the colour of the pixels whose circle reaches it (bokeh, near + far field), sampling with an ordered 4x4 pattern  (kDofGatherPS)
//   pass 3  DofGatherTex -> the canvas: a 5x5 filter in which the 4x4 pattern cancels exactly, leaving a smooth, noise free disc blur                                           (kDofPostPS)
// Flat 2D layers come after the 3D scene and are drawn over the result, so they stay sharp. Perspective cameras only (an orthographic camera has no distance to focus on).
#include "Internal/RendererContext.h"
#include "Shaders/DofShaders.h"
#include "Shaders/LayerShaders.h"

#include <string>

namespace
{
    constexpr float kDofMaxRadiusFraction = 0.03f; // Blur Amount 100 % = the farthest background is blurred with a radius of 3 % of the canvas height
    constexpr float kDofNearFactor        = 1.5f;  // the widest near field blur is this much wider than the farthest background's
    constexpr int   kDofMinTaps           = 24;
    constexpr int   kDofMaxTaps           = 64;    // x16 phases of the 4x4 pattern = ~1000 samples of the disc per pixel after the post filter
} // namespace

bool SRRenderer::EnsureDofPipelines()
{
    if (DofPipelinesTried)
        return DofPipelinesOk;
    DofPipelinesTried = true;
    if (!Device || !Swap)
        return false;

    ShaderCreateInfo sci;
    sci.SourceLanguage  = SHADER_SOURCE_LANGUAGE_HLSL;
    sci.CompileFlags    = SHADER_COMPILE_FLAG_PACK_MATRIX_ROW_MAJOR;
    sci.Desc.ShaderType = SHADER_TYPE_VERTEX;
    sci.EntryPoint      = "main";
    sci.Desc.Name       = "Sparky depth of field VS";
    sci.Source          = kVS;
    SparkyCreateShader(Device, sci, &DofVs);
    if (!DofVs)
    {
        OutputDebugStringA("SceneRenderer: the depth of field vertex shader did not compile\n");
        return false;
    }

    const std::string samples = "#define SAMPLES " + std::to_string(std::max(SampleCount, 1)) + "\n";

    auto make = [&](const char* body, const char* name, TEXTURE_FORMAT format, Uint8 sampleCount, RefCntAutoPtr<IPipelineState>& out) -> bool {
        const std::string src = samples + std::string(kPSTransitionHead) + "\n" + body;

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
            std::string msg = std::string("SceneRenderer: depth of field shader ") + name + " did not compile";
            if (psOut && psOut->GetSize() > 0)
                msg += ":\n" + std::string(psOut->GetConstDataPtr<char>(), psOut->GetSize());
            OutputDebugStringA((msg + "\n").c_str());
            return false;
        }

        GraphicsPipelineStateCreateInfo ci;
        ci.PSODesc.Name         = name;
        ci.PSODesc.PipelineType = PIPELINE_TYPE_GRAPHICS;

        ci.GraphicsPipeline.NumRenderTargets             = 1;
        ci.GraphicsPipeline.RTVFormats[0]                = format;
        ci.GraphicsPipeline.DSVFormat                    = TEX_FORMAT_UNKNOWN;
        ci.GraphicsPipeline.SmplDesc.Count               = sampleCount;
        ci.GraphicsPipeline.PrimitiveTopology            = PRIMITIVE_TOPOLOGY_TRIANGLE_LIST;
        ci.GraphicsPipeline.RasterizerDesc.CullMode      = CULL_MODE_NONE;
        ci.GraphicsPipeline.RasterizerDesc.ScissorEnable = False;
        ci.GraphicsPipeline.DepthStencilDesc.DepthEnable = False;
        ci.GraphicsPipeline.BlendDesc.RenderTargets[0].BlendEnable = False; // both passes overwrite their target

        ci.pVS = DofVs;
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
        ci.PSODesc.ResourceLayout.ImmutableSamplers    = samplers;
        ci.PSODesc.ResourceLayout.NumImmutableSamplers = 1;

        Device->CreateGraphicsPipelineState(ci, &out);
        if (!out)
            OutputDebugStringA((std::string("SceneRenderer: the depth of field pipeline ") + name + " could not be created\n").c_str());
        return out != nullptr;
    };

    // pass 1 and 2 render into DofTex / DofGatherTex (RGBA16F, no MSAA), pass 3 into the canvas itself (its format, its sample count)
    DofPipelinesOk = make(kDofCocPS, "Sparky depth of field (circle of confusion)", TEX_FORMAT_RGBA16_FLOAT, 1, DofCocPso) &&
                     make(kDofGatherPS, "Sparky depth of field (gather)", TEX_FORMAT_RGBA16_FLOAT, 1, DofGatherPso) &&
                     make(kDofPostPS, "Sparky depth of field (post filter)", Swap->GetDesc().ColorBufferFormat, (Uint8)std::max(SampleCount, 1), DofPostPso);
    if (!DofPipelinesOk)
    {
        DofCocPso.Release();
        DofGatherPso.Release();
        DofPostPso.Release();
    }
    return DofPipelinesOk;
}

// DofTex + the bindings of the two passes, for the current canvas size / depth buffer / snapshot texture.
bool SRRenderer::EnsureDofTargets()
{
    if (!CanvasDS || !CanvasDsReadable || !AdjSnap || RtW <= 0 || RtH <= 0 || !DofCocPso || !DofGatherPso || !DofPostPso)
        return false;
    if (DofTex && DofGatherTex && DofCocSrb && DofGatherSrb && DofPostSrb && DofCb && DofW == RtW && DofH == RtH && DofForDs == CanvasDS.RawPtr() && DofForSnap == AdjSnap.RawPtr())
        return true;

    DofCocSrb.Release();
    DofGatherSrb.Release();
    DofPostSrb.Release();
    DofTex.Release();
    DofGatherTex.Release();
    DofW = DofH = 0;
    DofForDs = DofForSnap = nullptr;

    if (!DofCb)
    {
        BufferDesc bd;
        bd.Name           = "Sparky depth of field constants";
        bd.Size           = sizeof(Consts);
        bd.Usage          = USAGE_DYNAMIC;
        bd.BindFlags      = BIND_UNIFORM_BUFFER;
        bd.CPUAccessFlags = CPU_ACCESS_WRITE;
        Device->CreateBuffer(bd, nullptr, &DofCb);
        if (!DofCb)
            return false;
    }

    TextureDesc td;
    td.Name      = "Sparky depth of field (colour + circle of confusion)";
    td.Type      = RESOURCE_DIM_TEX_2D;
    td.Width     = (Uint32)RtW;
    td.Height    = (Uint32)RtH;
    td.MipLevels = 1;
    td.Format    = TEX_FORMAT_RGBA16_FLOAT;
    td.BindFlags = BIND_SHADER_RESOURCE | BIND_RENDER_TARGET;
    td.Usage     = USAGE_DEFAULT;
    td.ClearValue.Format = td.Format;
    Device->CreateTexture(td, nullptr, &DofTex);
    if (!DofTex)
        return false;
    td.Name = "Sparky depth of field (gather result)";
    Device->CreateTexture(td, nullptr, &DofGatherTex);
    if (!DofGatherTex)
    {
        DofTex.Release();
        return false;
    }

    auto bind = [&](IShaderResourceBinding* srb, SHADER_TYPE stage, const char* name, IDeviceObject* obj) {
        if (IShaderResourceVariable* v = srb->GetVariableByName(stage, name))
            v->Set(obj);
    };

    DofCocPso->CreateShaderResourceBinding(&DofCocSrb, true);
    DofGatherPso->CreateShaderResourceBinding(&DofGatherSrb, true);
    DofPostPso->CreateShaderResourceBinding(&DofPostSrb, true);
    if (!DofCocSrb || !DofGatherSrb || !DofPostSrb)
    {
        DofCocSrb.Release();
        DofGatherSrb.Release();
        DofPostSrb.Release();
        DofTex.Release();
        DofGatherTex.Release();
        return false;
    }
    bind(DofCocSrb, SHADER_TYPE_PIXEL, "g_TexA", AdjSnap->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE));
    bind(DofCocSrb, SHADER_TYPE_PIXEL, "g_Depth", CanvasDS->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE));
    bind(DofCocSrb, SHADER_TYPE_VERTEX, "Constants", DofCb);
    bind(DofCocSrb, SHADER_TYPE_PIXEL, "Constants", DofCb);
    bind(DofGatherSrb, SHADER_TYPE_PIXEL, "g_TexA", DofTex->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE));
    bind(DofGatherSrb, SHADER_TYPE_VERTEX, "Constants", DofCb);
    bind(DofGatherSrb, SHADER_TYPE_PIXEL, "Constants", DofCb);
    bind(DofPostSrb, SHADER_TYPE_PIXEL, "g_TexA", DofGatherTex->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE));
    bind(DofPostSrb, SHADER_TYPE_VERTEX, "Constants", DofCb);
    bind(DofPostSrb, SHADER_TYPE_PIXEL, "Constants", DofCb);

    DofW      = RtW;
    DofH      = RtH;
    DofForDs  = CanvasDS.RawPtr();
    DofForSnap = AdjSnap.RawPtr();
    return true;
}

// Applies the depth of field to the canvas as it is right now. `rtv` / `dsv` are the canvas targets of the frame (the multisampled ones when there is MSAA); they are bound again
// (with the viewport and scissor) before this returns true. Returns false, and leaves the canvas untouched, when the effect is off or cannot run (no readable depth buffer, shader failed).
bool SRRenderer::ApplyDepthOfField(ITextureView* rtv, ITextureView* dsv, const Viewport& vp, const Rect& scissor)
{
    if (!DofWanted() || !CanvasDsReadable)
        return false;
    const float radius = DofAmount * 0.01f * kDofMaxRadiusFraction * (float)RtH; // pixels, the farthest background
    if (radius < 0.5f)
        return false;
    if (!EnsureAdjust() || !EnsureDofPipelines() || !EnsureDofTargets())
        return false;

    const Mat4 ortho = Scale(2.f, 2.f, 1.f); // kVS maps the unit quad to the whole render target with this

    // The canvas is read: unbind it, resolve the multisampled colour and copy it into the snapshot (the same steps as an adjustment layer)
    Ctx->SetRenderTargets(0, nullptr, nullptr, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
    if (CanvasMS)
    {
        ResolveTextureSubresourceAttribs ra;
        ra.SrcTextureTransitionMode = RESOURCE_STATE_TRANSITION_MODE_TRANSITION;
        ra.DstTextureTransitionMode = RESOURCE_STATE_TRANSITION_MODE_TRANSITION;
        Ctx->ResolveTextureSubresource(CanvasMS, CanvasRT, ra);
    }
    CopyTextureAttribs ca;
    ca.pSrcTexture              = CanvasRT;
    ca.pDstTexture              = AdjSnap;
    ca.SrcTextureTransitionMode = RESOURCE_STATE_TRANSITION_MODE_TRANSITION;
    ca.DstTextureTransitionMode = RESOURCE_STATE_TRANSITION_MODE_TRANSITION;
    Ctx->CopyTexture(ca);

    const float rmax = radius * kDofNearFactor;
    const int   taps = std::min(std::max((int)(rmax * 1.0f) + 16, kDofMinTaps), kDofMaxTaps);

    // ---- pass 1: colour + circle of confusion
    {
        ITextureView* dofRtv = DofTex->GetDefaultView(TEXTURE_VIEW_RENDER_TARGET);
        Ctx->SetRenderTargets(1, &dofRtv, nullptr, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
        Ctx->SetViewports(1, &vp, (Uint32)RtW, (Uint32)RtH);
        {
            MapHelper<Consts> map(Ctx, DofCb, MAP_WRITE, MAP_FLAG_DISCARD);
            Consts*           c = map.operator->();
            std::memset(c, 0, sizeof(Consts));
            std::memcpy(c->Mvp, ortho.m, sizeof(c->Mvp));
            c->FxP[0][0] = DofFocusDistance;
            c->FxP[0][1] = CameraDistance;
            c->FxP[0][2] = radius;
            c->FxP[0][3] = kDofNearFactor;
        }
        Ctx->SetPipelineState(DofCocPso);
        Ctx->CommitShaderResources(DofCocSrb, RESOURCE_STATE_TRANSITION_MODE_TRANSITION); // also moves the depth buffer to a readable state
        DrawAttribs da;
        da.NumVertices = 6;
        Ctx->Draw(da);
    }

    // ---- pass 2: gather into DofGatherTex
    {
        ITextureView* gatherRtv = DofGatherTex->GetDefaultView(TEXTURE_VIEW_RENDER_TARGET);
        Ctx->SetRenderTargets(1, &gatherRtv, nullptr, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
        Ctx->SetViewports(1, &vp, (Uint32)RtW, (Uint32)RtH);
        {
            MapHelper<Consts> map(Ctx, DofCb, MAP_WRITE, MAP_FLAG_DISCARD);
            Consts*           c = map.operator->();
            std::memset(c, 0, sizeof(Consts));
            std::memcpy(c->Mvp, ortho.m, sizeof(c->Mvp));
            c->FxP[0][0] = DofFocusDistance;
            c->FxP[0][1] = CameraDistance;
            c->FxP[0][2] = radius;
            c->FxP[0][3] = kDofNearFactor;
            c->FxP[0][4] = (float)taps;
            c->FxP[0][5] = rmax;
            c->FxP[0][6] = 1.f / (float)RtW;
            c->FxP[0][7] = 1.f / (float)RtH;
        }
        Ctx->SetPipelineState(DofGatherPso);
        Ctx->CommitShaderResources(DofGatherSrb, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
        DrawAttribs da;
        da.NumVertices = 6;
        Ctx->Draw(da);
    }

    // ---- pass 3: the post filter into the canvas
    {
        Ctx->SetRenderTargets(1, &rtv, nullptr, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
        Ctx->SetViewports(1, &vp, (Uint32)RtW, (Uint32)RtH);
        {
            MapHelper<Consts> map(Ctx, DofCb, MAP_WRITE, MAP_FLAG_DISCARD);
            Consts*           c = map.operator->();
            std::memset(c, 0, sizeof(Consts));
            std::memcpy(c->Mvp, ortho.m, sizeof(c->Mvp));
            c->FxP[0][6] = 1.f / (float)RtW;
            c->FxP[0][7] = 1.f / (float)RtH;
        }
        Ctx->SetPipelineState(DofPostPso);
        Ctx->CommitShaderResources(DofPostSrb, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
        DrawAttribs da;
        da.NumVertices = 6;
        Ctx->Draw(da);
    }

    // the canvas targets again, as the pass loop expects them
    Ctx->SetRenderTargets(1, &rtv, dsv, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
    Ctx->SetViewports(1, &vp, (Uint32)RtW, (Uint32)RtH);
    Ctx->SetScissorRects(1, &scissor, (Uint32)RtW, (Uint32)RtH);
    return true;
}
