// Pipelines/TextShadowPipeline.cpp: the pipelines of the GPU drop shadow of text layers (mask, jump flood, dilate, downsample, blur). The passes themselves are in Frame/TextShadow.cpp.
#include "Internal/RendererContext.h"
#include "Shaders/LayerShaders.h"
#include "Shaders/ScreenShaders.h"
#include "Shaders/TextShadowShaders.h"

bool SRRenderer::CreateTextShadowPipelines()
{
    if (!TextAtlasTex || !TextCb)
        return false;

    BufferDesc cbd;
    cbd.Name           = "Sparky text shadow constants";
    cbd.Size           = sizeof(TsConsts);
    cbd.Usage          = USAGE_DYNAMIC;
    cbd.BindFlags      = BIND_UNIFORM_BUFFER;
    cbd.CPUAccessFlags = CPU_ACCESS_WRITE;
    Device->CreateBuffer(cbd, nullptr, &TsCb);
    if (!TsCb)
        return false;

    SamplerDesc linearClamp{FILTER_TYPE_LINEAR, FILTER_TYPE_LINEAR, FILTER_TYPE_LINEAR, TEXTURE_ADDRESS_CLAMP, TEXTURE_ADDRESS_CLAMP, TEXTURE_ADDRESS_CLAMP};

    // ---- the mask pass: text vertices (the layer's glyph quads) -> R16F, coverage accumulated with "over"
    {
        ShaderCreateInfo sci;
        sci.SourceLanguage  = SHADER_SOURCE_LANGUAGE_HLSL;
        sci.CompileFlags    = SHADER_COMPILE_FLAG_PACK_MATRIX_ROW_MAJOR;
        sci.EntryPoint      = "main";
        RefCntAutoPtr<IShader> vs, ps;
        sci.Desc.ShaderType = SHADER_TYPE_VERTEX;
        sci.Desc.Name       = "Sparky text shadow mask VS";
        sci.Source          = kTextVS;
        SparkyCreateShader(Device, sci, &vs);
        sci.Desc.ShaderType = SHADER_TYPE_PIXEL;
        sci.Desc.Name       = "Sparky text shadow mask PS";
        sci.Source          = kTsMaskPS;
        SparkyCreateShader(Device, sci, &ps);
        if (!vs || !ps)
            return false;

        LayoutElement textLayout[] = {
            LayoutElement{0, 0, 2, VT_FLOAT32, False}, // Pos
            LayoutElement{1, 0, 2, VT_FLOAT32, False}, // UV
            LayoutElement{2, 0, 4, VT_FLOAT32, False}, // Color
            LayoutElement{3, 0, 4, VT_FLOAT32, False}, // Mode
        };

        GraphicsPipelineStateCreateInfo ci;
        ci.PSODesc.Name         = "Sparky text shadow mask PSO";
        ci.PSODesc.PipelineType = PIPELINE_TYPE_GRAPHICS;
        ci.GraphicsPipeline.NumRenderTargets             = 1;
        ci.GraphicsPipeline.RTVFormats[0]                = TEX_FORMAT_R16_FLOAT;
        ci.GraphicsPipeline.DSVFormat                    = TEX_FORMAT_UNKNOWN;
        ci.GraphicsPipeline.PrimitiveTopology            = PRIMITIVE_TOPOLOGY_TRIANGLE_LIST;
        ci.GraphicsPipeline.RasterizerDesc.CullMode      = CULL_MODE_NONE;
        ci.GraphicsPipeline.RasterizerDesc.ScissorEnable = False;
        ci.GraphicsPipeline.DepthStencilDesc.DepthEnable = False;

        RenderTargetBlendDesc& bd = ci.GraphicsPipeline.BlendDesc.RenderTargets[0];
        bd.BlendEnable    = True;
        bd.SrcBlend       = BLEND_FACTOR_ONE;
        bd.DestBlend      = BLEND_FACTOR_INV_SRC_COLOR; // dst = src + dst * (1 - src): the union of overlapping glyphs
        bd.BlendOp        = BLEND_OPERATION_ADD;
        bd.SrcBlendAlpha  = BLEND_FACTOR_ONE;
        bd.DestBlendAlpha = BLEND_FACTOR_ZERO;
        bd.BlendOpAlpha   = BLEND_OPERATION_ADD;

        ci.GraphicsPipeline.InputLayout.LayoutElements = textLayout;
        ci.GraphicsPipeline.InputLayout.NumElements    = 4;
        ci.pVS = vs;
        ci.pPS = ps;

        ci.PSODesc.ResourceLayout.DefaultVariableType = SHADER_RESOURCE_VARIABLE_TYPE_MUTABLE;
        ImmutableSamplerDesc samplers[] = {{SHADER_TYPE_PIXEL, "g_Sampler", linearClamp}};
        ci.PSODesc.ResourceLayout.ImmutableSamplers    = samplers;
        ci.PSODesc.ResourceLayout.NumImmutableSamplers = 1;

        Device->CreateGraphicsPipelineState(ci, &TsMaskPso);
        if (!TsMaskPso)
            return false;
        TsMaskPso->CreateShaderResourceBinding(&TsMaskSrb, true);
        if (!TsMaskSrb)
            return false;
        if (IShaderResourceVariable* v = TsMaskSrb->GetVariableByName(SHADER_TYPE_PIXEL, "g_Atlas"))
            v->Set(TextAtlasTex->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE));
        if (IShaderResourceVariable* v = TsMaskSrb->GetVariableByName(SHADER_TYPE_VERTEX, "TextConstants"))
            v->Set(TextCb);
    }

    // ---- the full screen passes (6 vertices from kBlitVS, no vertex buffer)
    RefCntAutoPtr<IShader> fsVs;
    {
        ShaderCreateInfo sci;
        sci.SourceLanguage  = SHADER_SOURCE_LANGUAGE_HLSL;
        sci.EntryPoint      = "main";
        sci.Desc.ShaderType = SHADER_TYPE_VERTEX;
        sci.Desc.Name       = "Sparky text shadow VS";
        sci.Source          = kBlitVS;
        SparkyCreateShader(Device, sci, &fsVs);
        if (!fsVs)
            return false;
    }

    auto make = [&](const char* name, const char* psBody, TEXTURE_FORMAT fmt, bool usesMask, RefCntAutoPtr<IPipelineState>& pso, RefCntAutoPtr<IShaderResourceBinding>& srb) {
        const std::string src = std::string(kTsHead) + psBody;
        ShaderCreateInfo  sci;
        sci.SourceLanguage  = SHADER_SOURCE_LANGUAGE_HLSL;
        sci.EntryPoint      = "main";
        sci.Desc.ShaderType = SHADER_TYPE_PIXEL;
        sci.Desc.Name       = name;
        sci.Source          = src.c_str();
        RefCntAutoPtr<IShader> ps;
        SparkyCreateShader(Device, sci, &ps);
        if (!ps)
            return false;

        GraphicsPipelineStateCreateInfo ci;
        ci.PSODesc.Name         = name;
        ci.PSODesc.PipelineType = PIPELINE_TYPE_GRAPHICS;
        ci.GraphicsPipeline.NumRenderTargets             = 1;
        ci.GraphicsPipeline.RTVFormats[0]                = fmt;
        ci.GraphicsPipeline.DSVFormat                    = TEX_FORMAT_UNKNOWN;
        ci.GraphicsPipeline.PrimitiveTopology            = PRIMITIVE_TOPOLOGY_TRIANGLE_LIST;
        ci.GraphicsPipeline.RasterizerDesc.CullMode      = CULL_MODE_NONE;
        ci.GraphicsPipeline.RasterizerDesc.ScissorEnable = False;
        ci.GraphicsPipeline.DepthStencilDesc.DepthEnable = False;
        ci.GraphicsPipeline.BlendDesc.RenderTargets[0].BlendEnable = False;
        ci.pVS = fsVs;
        ci.pPS = ps;

        ci.PSODesc.ResourceLayout.DefaultVariableType = SHADER_RESOURCE_VARIABLE_TYPE_MUTABLE;
        ShaderResourceVariableDesc vars[2] = {
            {SHADER_TYPE_PIXEL, "g_Src", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC},
            {SHADER_TYPE_PIXEL, "g_Mask", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC},
        };
        ci.PSODesc.ResourceLayout.Variables    = vars;
        ci.PSODesc.ResourceLayout.NumVariables = usesMask ? 2u : 1u;

        Device->CreateGraphicsPipelineState(ci, &pso);
        if (!pso)
            return false;
        pso->CreateShaderResourceBinding(&srb, true);
        if (!srb)
            return false;
        if (IShaderResourceVariable* v = srb->GetVariableByName(SHADER_TYPE_PIXEL, "TsConstants"))
            v->Set(TsCb);
        return true;
    };

    return make("Sparky text shadow copy", kTsCopyPS, TEX_FORMAT_R16_FLOAT, false, TsCopyPso, TsCopySrb) &&
           make("Sparky text shadow seed", kTsSeedPS, TEX_FORMAT_RG32_FLOAT, false, TsSeedPso, TsSeedSrb) &&
           make("Sparky text shadow jump flood", kTsJfaPS, TEX_FORMAT_RG32_FLOAT, false, TsJfaPso, TsJfaSrb) &&
           make("Sparky text shadow dilate", kTsDilatePS, TEX_FORMAT_R16_FLOAT, true, TsDilatePso, TsDilateSrb) &&
           make("Sparky text shadow downsample", kTsDownPS, TEX_FORMAT_R16_FLOAT, false, TsDownPso, TsDownSrb) &&
           make("Sparky text shadow blur", kTsBlurPS, TEX_FORMAT_R16_FLOAT, false, TsBlurPso, TsBlurSrb);
}
