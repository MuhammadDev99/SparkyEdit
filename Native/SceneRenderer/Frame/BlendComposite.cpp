// Frame/BlendComposite.cpp: blend modes (Opacity > Blend Mode). A blended layer is drawn ALONE into the isolate target (IsoMS / IsoRT, transparent, premultiplied, see EnsureIsolate), the canvas so far is
// copied into the adjustment snapshot (AdjSnap, see EnsureAdjust), and one full canvas pass (Shaders/BlendShaders.h, kBlendPS) writes the mixed result back into the canvas.
#include "Internal/RendererContext.h"
#include "Shaders/ScreenShaders.h"
#include "Shaders/BlendShaders.h"

// Builds the composite pipeline once. The canvas is opaque, so the pass overwrites (no blend state): the shader does the whole mixing. It has to match the canvas pass: the canvas format, its sample count
// and its depth buffer format (the canvas is bound as the target while it runs), with the depth test off.
bool SRRenderer::EnsureBlend()
{
    if (BlendPso && BlendSrb && BlendCb)
        return true;
    if (BlendFailed || !Device || !Swap)
        return false;
    BlendFailed = true; // set first: any early return below means "this device cannot do it", never retried

    ShaderCreateInfo sci;
    sci.SourceLanguage = SHADER_SOURCE_LANGUAGE_HLSL;
    RefCntAutoPtr<IShader> vs, ps;
    sci.Desc.ShaderType = SHADER_TYPE_VERTEX;
    sci.EntryPoint      = "main";
    sci.Desc.Name       = "Sparky blend VS";
    sci.Source          = kBlitVS;
    SparkyCreateShader(Device, sci, &vs);
    sci.Desc.ShaderType = SHADER_TYPE_PIXEL;
    sci.Desc.Name       = "Sparky blend PS";
    sci.Source          = kBlendPS;
    SparkyCreateShader(Device, sci, &ps);
    if (!vs || !ps)
    {
        OutputDebugStringA("SceneRenderer: the blend mode shader did not compile, layers are drawn with the Normal mode\n");
        return false;
    }

    const SwapChainDesc& sc = Swap->GetDesc();
    GraphicsPipelineStateCreateInfo ci;
    ci.PSODesc.Name         = "Sparky blend composite PSO";
    ci.PSODesc.PipelineType = PIPELINE_TYPE_GRAPHICS;
    ci.GraphicsPipeline.NumRenderTargets             = 1;
    ci.GraphicsPipeline.RTVFormats[0]                = sc.ColorBufferFormat;
    ci.GraphicsPipeline.DSVFormat                    = TEX_FORMAT_D32_FLOAT;
    ci.GraphicsPipeline.SmplDesc.Count               = (Uint8)SampleCount;
    ci.GraphicsPipeline.PrimitiveTopology            = PRIMITIVE_TOPOLOGY_TRIANGLE_LIST;
    ci.GraphicsPipeline.RasterizerDesc.CullMode      = CULL_MODE_NONE;
    ci.GraphicsPipeline.RasterizerDesc.ScissorEnable = True;
    ci.GraphicsPipeline.DepthStencilDesc.DepthEnable      = False;
    ci.GraphicsPipeline.DepthStencilDesc.DepthWriteEnable = False;
    ci.GraphicsPipeline.BlendDesc.RenderTargets[0].BlendEnable = False;
    ci.pVS = vs;
    ci.pPS = ps;
    ci.PSODesc.ResourceLayout.DefaultVariableType = SHADER_RESOURCE_VARIABLE_TYPE_MUTABLE;
    Device->CreateGraphicsPipelineState(ci, &BlendPso);
    if (!BlendPso)
    {
        g_lastError.clear();
        OutputDebugStringA("SceneRenderer: the blend mode pipeline could not be created, layers are drawn with the Normal mode\n");
        return false;
    }

    BufferDesc bd;
    bd.Name           = "Sparky blend constants";
    bd.Size           = 16;
    bd.Usage          = USAGE_DYNAMIC;
    bd.BindFlags      = BIND_UNIFORM_BUFFER;
    bd.CPUAccessFlags = CPU_ACCESS_WRITE;
    Device->CreateBuffer(bd, nullptr, &BlendCb);
    if (!BlendCb)
        return false;

    BlendPso->CreateShaderResourceBinding(&BlendSrb, true);
    if (!BlendSrb)
        return false;
    if (IShaderResourceVariable* v = BlendSrb->GetVariableByName(SHADER_TYPE_PIXEL, "BlendConstants"))
        v->Set(BlendCb);

    BlendFailed = false;
    return true;
}

// Mixes the blended layer (IsoRT) into the canvas. The caller has drawn the layer into IsoMS / IsoRT (EnsureIsolate made them) and has not touched the canvas since it was last drawn into.
// Steps: unbind, resolve the layer's target, resolve the canvas (MSAA) and copy it into AdjSnap, bind the canvas again, run the composite pass over all of it. Returns false (nothing drawn) when the
// pipeline or the snapshot cannot be had: the caller then puts the layer on the canvas in the ordinary way.
bool SRRenderer::CompositeBlend(int mode, int matteMode, bool matteCaptured, ITextureView* canvasRtv, ITextureView* dsv, const Viewport& vp, const Rect& scissor)
{
    if ((mode <= 0 && matteMode <= 0) || !IsoRT || !EnsureBlend() || !EnsureAdjust())
        return false;

    Ctx->SetRenderTargets(0, nullptr, nullptr, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
    {
        ResolveTextureSubresourceAttribs ra;
        ra.SrcTextureTransitionMode = RESOURCE_STATE_TRANSITION_MODE_TRANSITION;
        ra.DstTextureTransitionMode = RESOURCE_STATE_TRANSITION_MODE_TRANSITION;
        if (IsoMS)
            Ctx->ResolveTextureSubresource(IsoMS, IsoRT, ra);
        if (CanvasMS)
            Ctx->ResolveTextureSubresource(CanvasMS, CanvasRT, ra);
    }
    CopyTextureAttribs ca;
    ca.pSrcTexture              = CanvasRT;
    ca.pDstTexture              = AdjSnap;
    ca.SrcTextureTransitionMode = RESOURCE_STATE_TRANSITION_MODE_TRANSITION;
    ca.DstTextureTransitionMode = RESOURCE_STATE_TRANSITION_MODE_TRANSITION;
    Ctx->CopyTexture(ca);

    Ctx->SetRenderTargets(1, &canvasRtv, dsv, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
    Ctx->SetViewports(1, &vp, (Uint32)RtW, (Uint32)RtH);
    Ctx->SetScissorRects(1, &scissor, (Uint32)RtW, (Uint32)RtH);

    Ctx->SetPipelineState(BlendPso);
    {
        MapHelper<float> cb(Ctx, BlendCb, MAP_WRITE, MAP_FLAG_DISCARD);
        cb[0] = (float)mode;
        cb[1] = (float)matteMode;
        cb[2] = matteCaptured ? 1.f : 0.f;
        cb[3] = 0.f;
    }
    if (IShaderResourceVariable* v = BlendSrb->GetVariableByName(SHADER_TYPE_PIXEL, "g_Backdrop"))
        v->Set(AdjSnap->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE));
    if (IShaderResourceVariable* v = BlendSrb->GetVariableByName(SHADER_TYPE_PIXEL, "g_Source"))
        v->Set(IsoRT->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE));
    if (IShaderResourceVariable* v = BlendSrb->GetVariableByName(SHADER_TYPE_PIXEL, "g_Matte"))
    {
        ITexture* mt = (matteMode > 0 && matteCaptured && PairRT[1]) ? PairRT[1].RawPtr() : Dummy.RawPtr();
        v->Set(mt ? mt->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE) : nullptr);
    }
    Ctx->CommitShaderResources(BlendSrb, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
    DrawAttribs da;
    da.NumVertices = 6;
    Ctx->Draw(da);
    return true;
}
