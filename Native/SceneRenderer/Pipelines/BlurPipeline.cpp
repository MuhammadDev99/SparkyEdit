// Pipelines/BlurPipeline.cpp: the four pipelines of the GPU Gaussian blur (convert, reduce from the layer, reduce, blur; shaders in Shaders/BlurShaders.h).
// Built the first time a layer with the "Gaussian Blur" effect is drawn, never at startup. They render into RGBA16F (no depth, no MSAA, no blending: every pass overwrites its
// target) and have the resource layout of the layer pipeline (same names, same immutable sampler), so a layer's own bindings can be committed with them.
#include "Internal/RendererContext.h"
#include "Shaders/BlurShaders.h"
#include "Shaders/LayerShaders.h"

#include <string>

bool SRRenderer::EnsureBlurPipelines()
{
    if (BlurPipelinesTried)
        return BlurPipelinesOk;
    BlurPipelinesTried = true;
    if (!Device)
        return false;

    ShaderCreateInfo sci;
    sci.SourceLanguage = SHADER_SOURCE_LANGUAGE_HLSL;
    sci.CompileFlags   = SHADER_COMPILE_FLAG_PACK_MATRIX_ROW_MAJOR;

    sci.Desc.ShaderType = SHADER_TYPE_VERTEX;
    sci.EntryPoint      = "main";
    sci.Desc.Name       = "Sparky blur VS";
    sci.Source          = kVS;
    SparkyCreateShader(Device, sci, &BlurVs);
    if (!BlurVs)
    {
        OutputDebugStringA("SceneRenderer: the Gaussian blur vertex shader did not compile\n");
        return false;
    }

    auto make = [&](const char* body, const char* name, RefCntAutoPtr<IPipelineState>& out, bool withEffectDecl = false) -> bool {
        const std::string src = std::string(kPSTransitionHead) + "\n" + (withEffectDecl ? std::string(kPSEffectDecl) + "\n" : std::string()) + kBlurCommon + "\n" + body;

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
            std::string msg = std::string("SceneRenderer: Gaussian blur shader ") + name + " did not compile";
            if (psOut && psOut->GetSize() > 0)
                msg += ":\n" + std::string(psOut->GetConstDataPtr<char>(), psOut->GetSize());
            OutputDebugStringA((msg + "\n").c_str());
            return false;
        }

        GraphicsPipelineStateCreateInfo ci;
        ci.PSODesc.Name         = name;
        ci.PSODesc.PipelineType = PIPELINE_TYPE_GRAPHICS;

        ci.GraphicsPipeline.NumRenderTargets             = 1;
        ci.GraphicsPipeline.RTVFormats[0]                = TEX_FORMAT_RGBA16_FLOAT;
        ci.GraphicsPipeline.DSVFormat                    = TEX_FORMAT_UNKNOWN;
        ci.GraphicsPipeline.SmplDesc.Count               = 1;
        ci.GraphicsPipeline.PrimitiveTopology            = PRIMITIVE_TOPOLOGY_TRIANGLE_LIST;
        ci.GraphicsPipeline.RasterizerDesc.CullMode      = CULL_MODE_NONE;
        ci.GraphicsPipeline.RasterizerDesc.ScissorEnable = False;
        ci.GraphicsPipeline.DepthStencilDesc.DepthEnable = False;
        ci.GraphicsPipeline.BlendDesc.RenderTargets[0].BlendEnable = False; // every pass overwrites its target (premultiplied colour, alpha included)

        ci.pVS = BlurVs;
        ci.pPS = ps;

        // exactly the resource layout of the layer pipeline (LayerPipeline.cpp / EffectPipeline.cpp)
        ci.PSODesc.ResourceLayout.DefaultVariableType = SHADER_RESOURCE_VARIABLE_TYPE_MUTABLE;
        SamplerDesc linearClamp;
        linearClamp.MinFilter     = FILTER_TYPE_ANISOTROPIC;
        linearClamp.MagFilter     = FILTER_TYPE_ANISOTROPIC;
        linearClamp.MipFilter     = FILTER_TYPE_ANISOTROPIC;
        linearClamp.AddressU      = TEXTURE_ADDRESS_CLAMP;
        linearClamp.AddressV      = TEXTURE_ADDRESS_CLAMP;
        linearClamp.AddressW      = TEXTURE_ADDRESS_CLAMP;
        linearClamp.MaxAnisotropy = 16;
        ImmutableSamplerDesc samplers[] = {{SHADER_TYPE_PIXEL, "g_Sampler", linearClamp}};
        ci.PSODesc.ResourceLayout.ImmutableSamplers    = samplers;
        ci.PSODesc.ResourceLayout.NumImmutableSamplers = 1;
        FxApplyLayout(ci.PSODesc.ResourceLayout); // g_FxTex0..7: the effect image sets, dynamic (Frame/EffectTextures.cpp)

        Device->CreateGraphicsPipelineState(ci, &out);
        if (!out)
            OutputDebugStringA((std::string("SceneRenderer: the Gaussian blur pipeline ") + name + " could not be created\n").c_str());
        return out != nullptr;
    };

    BlurPipelinesOk = make(kBlurConvertPS, "Sparky blur convert", BlurConvertPso) && make(kBlurReduceFirstPS, "Sparky blur reduce (first)", BlurReduceFirstPso) &&
                      make(kBlurReducePS, "Sparky blur reduce", BlurReducePso) && make(kBlurPS, "Sparky blur gaussian", BlurPso) &&
                      make(kBlurMaskCompositePS, "Sparky blur mask composite", BlurMaskCompositePso, true);
    return BlurPipelinesOk;
}
