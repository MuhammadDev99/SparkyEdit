// Pipelines/BlitOverlayPipelines.cpp: the canvas -> window blit pipelines and the viewer overlay pipeline. Split out of the former SceneRenderer.cpp; the code is unchanged.
#include "Internal/RendererContext.h"
#include "Shaders/ScreenShaders.h"

bool SRRenderer::CreateBlitPipelines()
{
    ShaderCreateInfo sci;
    sci.SourceLanguage = SHADER_SOURCE_LANGUAGE_HLSL;

    RefCntAutoPtr<IShader> vs, ps;
    sci.Desc.ShaderType = SHADER_TYPE_VERTEX;
    sci.EntryPoint      = "main";
    sci.Desc.Name       = "Sparky blit VS";
    sci.Source          = kBlitVS;
    SparkyCreateShader(Device, sci, &vs);

    sci.Desc.ShaderType = SHADER_TYPE_PIXEL;
    sci.Desc.Name       = "Sparky blit PS";
    sci.Source          = kBlitPS;
    SparkyCreateShader(Device, sci, &ps);
    if (!vs || !ps)
        return false;

    const SwapChainDesc& sc = Swap->GetDesc();

    auto make = [&](bool point, RefCntAutoPtr<IPipelineState>& pso) {
        GraphicsPipelineStateCreateInfo ci;
        ci.PSODesc.Name         = point ? "Sparky blit (point)" : "Sparky blit (linear)";
        ci.PSODesc.PipelineType = PIPELINE_TYPE_GRAPHICS;

        ci.GraphicsPipeline.NumRenderTargets        = 1;
        ci.GraphicsPipeline.RTVFormats[0]           = sc.ColorBufferFormat;
        ci.GraphicsPipeline.DSVFormat               = TEX_FORMAT_UNKNOWN;
        ci.GraphicsPipeline.PrimitiveTopology       = PRIMITIVE_TOPOLOGY_TRIANGLE_LIST;
        ci.GraphicsPipeline.RasterizerDesc.CullMode = CULL_MODE_NONE;
        ci.GraphicsPipeline.RasterizerDesc.ScissorEnable = False; // the viewport is the letterbox rect
        ci.GraphicsPipeline.DepthStencilDesc.DepthEnable = False;
        ci.GraphicsPipeline.BlendDesc.RenderTargets[0].BlendEnable = False; // opaque copy

        ci.pVS = vs;
        ci.pPS = ps;

        ci.PSODesc.ResourceLayout.DefaultVariableType = SHADER_RESOURCE_VARIABLE_TYPE_MUTABLE;
        const FILTER_TYPE f = point ? FILTER_TYPE_POINT : FILTER_TYPE_LINEAR;
        SamplerDesc          sd{f, f, f, TEXTURE_ADDRESS_CLAMP, TEXTURE_ADDRESS_CLAMP, TEXTURE_ADDRESS_CLAMP};
        ImmutableSamplerDesc samplers[] = {{SHADER_TYPE_PIXEL, "g_Sampler", sd}};
        ci.PSODesc.ResourceLayout.ImmutableSamplers    = samplers;
        ci.PSODesc.ResourceLayout.NumImmutableSamplers = 1;

        Device->CreateGraphicsPipelineState(ci, &pso);
        return pso != nullptr;
    };

    return make(true, BlitPoint) && make(false, BlitLinear);
}

bool SRRenderer::CreateOverlayPipeline()
{
    ShaderCreateInfo sci;
    sci.SourceLanguage = SHADER_SOURCE_LANGUAGE_HLSL;

    RefCntAutoPtr<IShader> vs, ps;
    sci.Desc.ShaderType = SHADER_TYPE_VERTEX;
    sci.EntryPoint      = "main";
    sci.Desc.Name       = "Sparky overlay VS";
    sci.Source          = kGeoVS; // pass-through: DrawOverlay turns the window pixels into clip space on the CPU, so the whole overlay is one vertex buffer and one Draw
    SparkyCreateShader(Device, sci, &vs);

    sci.Desc.ShaderType = SHADER_TYPE_PIXEL;
    sci.Desc.Name       = "Sparky overlay PS";
    sci.Source          = kOverlayPS;
    SparkyCreateShader(Device, sci, &ps);
    if (!vs || !ps)
        return false;

    const SwapChainDesc& sc = Swap->GetDesc();

    GraphicsPipelineStateCreateInfo ci;
    ci.PSODesc.Name         = "Sparky overlay PSO";
    ci.PSODesc.PipelineType = PIPELINE_TYPE_GRAPHICS;

    ci.GraphicsPipeline.NumRenderTargets             = 1;
    ci.GraphicsPipeline.RTVFormats[0]                = sc.ColorBufferFormat;
    ci.GraphicsPipeline.DSVFormat                    = TEX_FORMAT_UNKNOWN;
    ci.GraphicsPipeline.PrimitiveTopology            = PRIMITIVE_TOPOLOGY_TRIANGLE_LIST;
    ci.GraphicsPipeline.RasterizerDesc.CullMode      = CULL_MODE_NONE;
    ci.GraphicsPipeline.RasterizerDesc.ScissorEnable = False;
    ci.GraphicsPipeline.DepthStencilDesc.DepthEnable = False;

    RenderTargetBlendDesc& bd = ci.GraphicsPipeline.BlendDesc.RenderTargets[0];
    bd.BlendEnable    = True;
    bd.SrcBlend       = BLEND_FACTOR_SRC_ALPHA;
    bd.DestBlend      = BLEND_FACTOR_INV_SRC_ALPHA;
    bd.BlendOp        = BLEND_OPERATION_ADD;
    bd.SrcBlendAlpha  = BLEND_FACTOR_ONE;
    bd.DestBlendAlpha = BLEND_FACTOR_INV_SRC_ALPHA;
    bd.BlendOpAlpha   = BLEND_OPERATION_ADD;

    LayoutElement overlayLayout[] = {
        LayoutElement{0, 0, 4, VT_FLOAT32, False}, // clip space position (ViewVertex.P)
        LayoutElement{1, 0, 4, VT_FLOAT32, False}, // straight alpha colour (ViewVertex.C)
    };
    ci.GraphicsPipeline.InputLayout.LayoutElements = overlayLayout;
    ci.GraphicsPipeline.InputLayout.NumElements    = 2;

    ci.pVS = vs;
    ci.pPS = ps;
    ci.PSODesc.ResourceLayout.DefaultVariableType = SHADER_RESOURCE_VARIABLE_TYPE_MUTABLE;

    Device->CreateGraphicsPipelineState(ci, &OverlayPso);
    if (!OverlayPso)
        return false;

    OverlayPso->CreateShaderResourceBinding(&OverlaySrb, true);
    if (!OverlaySrb)
        return false;

    // Smooth edges (optional): the same quads into a multisampled target, and the pass that puts the resolved picture over the window
    if (SampleCount > 1)
    {
        ci.PSODesc.Name                     = "Sparky overlay PSO (multisampled)";
        ci.GraphicsPipeline.SmplDesc.Count = (Uint8)SampleCount;
        Device->CreateGraphicsPipelineState(ci, &OverlayMsPso);
        if (OverlayMsPso)
            OverlayMsPso->CreateShaderResourceBinding(&OverlayMsSrb, true);

        RefCntAutoPtr<IShader> blitVs, compPs;
        sci.Desc.ShaderType = SHADER_TYPE_VERTEX;
        sci.Desc.Name       = "Sparky overlay composite VS";
        sci.Source          = kBlitVS;
        SparkyCreateShader(Device, sci, &blitVs);
        sci.Desc.ShaderType = SHADER_TYPE_PIXEL;
        sci.Desc.Name       = "Sparky overlay composite PS";
        sci.Source          = kOverlayCompositePS;
        SparkyCreateShader(Device, sci, &compPs);
        if (blitVs && compPs)
        {
            GraphicsPipelineStateCreateInfo cc;
            cc.PSODesc.Name         = "Sparky overlay composite PSO";
            cc.PSODesc.PipelineType = PIPELINE_TYPE_GRAPHICS;
            cc.GraphicsPipeline.NumRenderTargets             = 1;
            cc.GraphicsPipeline.RTVFormats[0]                = sc.ColorBufferFormat;
            cc.GraphicsPipeline.DSVFormat                    = TEX_FORMAT_UNKNOWN;
            cc.GraphicsPipeline.PrimitiveTopology            = PRIMITIVE_TOPOLOGY_TRIANGLE_LIST;
            cc.GraphicsPipeline.RasterizerDesc.CullMode      = CULL_MODE_NONE;
            cc.GraphicsPipeline.DepthStencilDesc.DepthEnable = False;
            RenderTargetBlendDesc& cb = cc.GraphicsPipeline.BlendDesc.RenderTargets[0];
            cb.BlendEnable    = True;
            cb.SrcBlend       = BLEND_FACTOR_ONE; // premultiplied
            cb.DestBlend      = BLEND_FACTOR_INV_SRC_ALPHA;
            cb.BlendOp        = BLEND_OPERATION_ADD;
            cb.SrcBlendAlpha  = BLEND_FACTOR_ONE;
            cb.DestBlendAlpha = BLEND_FACTOR_INV_SRC_ALPHA;
            cb.BlendOpAlpha   = BLEND_OPERATION_ADD;
            cc.pVS = blitVs;
            cc.pPS = compPs;
            cc.PSODesc.ResourceLayout.DefaultVariableType = SHADER_RESOURCE_VARIABLE_TYPE_MUTABLE;
            Device->CreateGraphicsPipelineState(cc, &OverlayCompPso);
        }
        if (!OverlayMsPso || !OverlayMsSrb || !OverlayCompPso)
        {
            g_lastError.clear();
            OverlayMsPso.Release();
            OverlayMsSrb.Release();
            OverlayCompPso.Release();
#ifdef _WIN32
            OutputDebugStringA("SceneRenderer: the smooth overlay pipelines could not be created, the on-screen controls have jagged edges\n");
#else
            std::fprintf(stderr, "SceneRenderer: the smooth overlay pipelines could not be created, the on-screen controls have jagged edges\n");
#endif
        }
    }
    return true;
}
