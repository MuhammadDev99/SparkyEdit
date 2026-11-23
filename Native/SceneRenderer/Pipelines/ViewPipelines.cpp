// Pipelines/ViewPipelines.cpp: the scene view pipelines (host geometry and HUD pictures). Split out of the former SceneRenderer.cpp; the code is unchanged.
#include "Internal/RendererContext.h"
#include "Shaders/ScreenShaders.h"

// Scene view pipelines: the host's pre-projected geometry (depth tested / on top) and the HUD pictures. Optional like the overlay: without them the scene view
// still shows the world, just without grid, gizmos and toolbar.
bool SRRenderer::CreateViewPipelines()
{
    ShaderCreateInfo sci;
    sci.SourceLanguage = SHADER_SOURCE_LANGUAGE_HLSL;

    RefCntAutoPtr<IShader> geoVs, geoPs, hudVs, hudPs;
    sci.Desc.ShaderType = SHADER_TYPE_VERTEX;
    sci.EntryPoint      = "main";
    sci.Desc.Name       = "Sparky geometry VS";
    sci.Source          = kGeoVS;
    SparkyCreateShader(Device, sci, &geoVs);
    sci.Desc.ShaderType = SHADER_TYPE_PIXEL;
    sci.Desc.Name       = "Sparky geometry PS";
    sci.Source          = kGeoPS;
    SparkyCreateShader(Device, sci, &geoPs);
    sci.Desc.ShaderType = SHADER_TYPE_VERTEX;
    sci.Desc.Name       = "Sparky HUD VS";
    sci.Source          = kHudVS;
    SparkyCreateShader(Device, sci, &hudVs);
    sci.Desc.ShaderType = SHADER_TYPE_PIXEL;
    sci.Desc.Name       = "Sparky HUD PS";
    sci.Source          = kHudPS;
    SparkyCreateShader(Device, sci, &hudPs);
    if (!geoVs || !geoPs || !hudVs || !hudPs)
        return false;

    const SwapChainDesc& sc = Swap->GetDesc();

    // Geometry: drawn inside the canvas pass, so it shares the canvas' formats and sample count
    LayoutElement geoLayout[] = {
        LayoutElement{0, 0, 4, VT_FLOAT32, False},
        LayoutElement{1, 0, 4, VT_FLOAT32, False},
    };
    for (int pass = 0; pass < 2; ++pass)
    {
        GraphicsPipelineStateCreateInfo ci;
        ci.PSODesc.Name         = pass == 0 ? "Sparky geometry (depth)" : "Sparky geometry (top)";
        ci.PSODesc.PipelineType = PIPELINE_TYPE_GRAPHICS;

        ci.GraphicsPipeline.NumRenderTargets             = 1;
        ci.GraphicsPipeline.RTVFormats[0]                = sc.ColorBufferFormat;
        ci.GraphicsPipeline.DSVFormat                    = TEX_FORMAT_D32_FLOAT;
        ci.GraphicsPipeline.SmplDesc.Count               = (Uint8)SampleCount;
        ci.GraphicsPipeline.PrimitiveTopology            = PRIMITIVE_TOPOLOGY_TRIANGLE_LIST;
        ci.GraphicsPipeline.RasterizerDesc.CullMode      = CULL_MODE_NONE;
        ci.GraphicsPipeline.RasterizerDesc.ScissorEnable = False;
        ci.GraphicsPipeline.DepthStencilDesc.DepthEnable      = pass == 0 ? True : False;
        ci.GraphicsPipeline.DepthStencilDesc.DepthWriteEnable = False;
        ci.GraphicsPipeline.DepthStencilDesc.DepthFunc        = COMPARISON_FUNC_LESS_EQUAL;

        RenderTargetBlendDesc& bd = ci.GraphicsPipeline.BlendDesc.RenderTargets[0];
        bd.BlendEnable    = True;
        bd.SrcBlend       = BLEND_FACTOR_SRC_ALPHA;
        bd.DestBlend      = BLEND_FACTOR_INV_SRC_ALPHA;
        bd.BlendOp        = BLEND_OPERATION_ADD;
        bd.SrcBlendAlpha  = BLEND_FACTOR_ONE;
        bd.DestBlendAlpha = BLEND_FACTOR_INV_SRC_ALPHA;
        bd.BlendOpAlpha   = BLEND_OPERATION_ADD;

        ci.GraphicsPipeline.InputLayout.LayoutElements = geoLayout;
        ci.GraphicsPipeline.InputLayout.NumElements    = 2;
        ci.pVS = geoVs;
        ci.pPS = geoPs;
        ci.PSODesc.ResourceLayout.DefaultVariableType = SHADER_RESOURCE_VARIABLE_TYPE_MUTABLE;

        Device->CreateGraphicsPipelineState(ci, &GeoPso[pass]);
        if (!GeoPso[pass])
            return false;
        GeoPso[pass]->CreateShaderResourceBinding(&GeoSrb[pass], true);
        if (!GeoSrb[pass])
            return false;
    }

    // HUD: straight into the swap chain, after the canvas blit (no depth, single sample)
    {
        GraphicsPipelineStateCreateInfo ci;
        ci.PSODesc.Name         = "Sparky HUD PSO";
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

        ci.pVS = hudVs;
        ci.pPS = hudPs;
        ci.PSODesc.ResourceLayout.DefaultVariableType = SHADER_RESOURCE_VARIABLE_TYPE_MUTABLE;
        SamplerDesc          sd{FILTER_TYPE_LINEAR, FILTER_TYPE_LINEAR, FILTER_TYPE_LINEAR, TEXTURE_ADDRESS_CLAMP, TEXTURE_ADDRESS_CLAMP, TEXTURE_ADDRESS_CLAMP};
        ImmutableSamplerDesc samplers[] = {{SHADER_TYPE_PIXEL, "g_Sampler", sd}};
        ci.PSODesc.ResourceLayout.ImmutableSamplers    = samplers;
        ci.PSODesc.ResourceLayout.NumImmutableSamplers = 1;

        Device->CreateGraphicsPipelineState(ci, &HudPso);
        if (!HudPso)
            return false;

        BufferDesc cb;
        cb.Name           = "Sparky HUD constants";
        cb.Size           = sizeof(HudConsts);
        cb.Usage          = USAGE_DYNAMIC;
        cb.BindFlags      = BIND_UNIFORM_BUFFER;
        cb.CPUAccessFlags = CPU_ACCESS_WRITE;
        Device->CreateBuffer(cb, nullptr, &HudCb);
        if (!HudCb)
            return false;
    }
    return true;
}
