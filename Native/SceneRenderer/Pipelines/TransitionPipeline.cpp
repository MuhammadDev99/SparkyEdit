// Pipelines/TransitionPipeline.cpp: the shader transitions' pipelines. A transition is a piece of HLSL the host registers by index
// (SR_RegisterTransitionShader); its pipeline is built the first time a layer is drawn with it (never at startup: hundreds of transitions
// must not cost hundreds of compiles). A transition that fails to compile is remembered as failed (SR_GetTransitionError says why) and its
// layers are drawn with the plain pipeline plus a cross dissolve instead (see RenderCanvas.cpp), so a bad file never takes the renderer down.
#include "Internal/RendererContext.h"
#include "Shaders/LayerShaders.h"
#include "Shaders/SparkyStdUse.h"

IPipelineState* SRRenderer::GetTransitionPso(int effect)
{
    auto it = TransitionEffects.find(effect);
    if (it == TransitionEffects.end())
        return nullptr;

    TransitionEffect& fx = it->second;
    if (fx.Pso)
        return fx.Pso.RawPtr();
    if (fx.Tried)
        return nullptr; // already failed: do not try again every frame
    fx.Tried = true;

    if (!Device || !Swap)
    {
        fx.Failed = true;
        fx.Error  = "the renderer is not ready";
        return nullptr;
    }

    // The same pipeline as the plain layer (LayerPipeline.cpp), with another pixel shader
    GraphicsPipelineStateCreateInfo ci;
    ci.PSODesc.Name         = "Sparky transition PSO";
    ci.PSODesc.PipelineType = PIPELINE_TYPE_GRAPHICS;

    const SwapChainDesc& sc                     = Swap->GetDesc();
    ci.GraphicsPipeline.NumRenderTargets        = 1;
    ci.GraphicsPipeline.RTVFormats[0]           = sc.ColorBufferFormat;
    ci.GraphicsPipeline.DSVFormat               = TEX_FORMAT_D32_FLOAT;
    ci.GraphicsPipeline.SmplDesc.Count          = (Uint8)SampleCount;
    ci.GraphicsPipeline.PrimitiveTopology       = PRIMITIVE_TOPOLOGY_TRIANGLE_LIST;
    ci.GraphicsPipeline.RasterizerDesc.CullMode = CULL_MODE_NONE;
    ci.GraphicsPipeline.RasterizerDesc.ScissorEnable = True;
    ci.GraphicsPipeline.DepthStencilDesc.DepthEnable = False;

    RenderTargetBlendDesc& bd = ci.GraphicsPipeline.BlendDesc.RenderTargets[0];
    bd.BlendEnable    = True;
    bd.SrcBlend       = BLEND_FACTOR_SRC_ALPHA;
    bd.DestBlend      = BLEND_FACTOR_INV_SRC_ALPHA;
    bd.BlendOp        = BLEND_OPERATION_ADD;
    bd.SrcBlendAlpha  = BLEND_FACTOR_ONE;
    bd.DestBlendAlpha = BLEND_FACTOR_INV_SRC_ALPHA;
    bd.BlendOpAlpha   = BLEND_OPERATION_ADD;

    ShaderCreateInfo sci;
    sci.SourceLanguage = SHADER_SOURCE_LANGUAGE_HLSL;
    sci.CompileFlags   = SHADER_COMPILE_FLAG_PACK_MATRIX_ROW_MAJOR;

    RefCntAutoPtr<IDataBlob> vsOut, psOut;
    RefCntAutoPtr<IShader>   vs, ps;

    sci.Desc.ShaderType = SHADER_TYPE_VERTEX;
    sci.EntryPoint      = "main";
    sci.Desc.Name       = "Sparky transition VS";
    sci.Source          = kVS;
    SparkyCreateShader(Device, sci, &vs, &vsOut);

    // Stage 01: the standard library goes right before the transition's own source; `sparky:linear` = unclamped HDR Fetch. #line 1: compiler messages count the lines of the transition's own source.
    const std::string psSource = std::string(SparkyHdrDefine(SparkySourceIsLinear(fx.Source))) + kPSTransitionHead + "\n" + SparkyStdText() + SparkyTransitionTexText(fx.Source) + "#line 1\n" + fx.Source + "\n" + kPSTransitionMain;
    sci.Desc.ShaderType = SHADER_TYPE_PIXEL;
    sci.Desc.Name       = "Sparky transition PS";
    sci.Source          = psSource.c_str();
    SparkyCreateShader(Device, sci, &ps, &psOut); // the third argument receives the compiler's messages

    if (!vs || !ps)
    {
        fx.Failed = true;
        fx.Error  = "the shader did not compile";
        if (psOut && psOut->GetSize() > 0)
            fx.Error += ":\n" + std::string(psOut->GetConstDataPtr<char>(), psOut->GetSize()); // the blob is not guaranteed to be null terminated
        OutputDebugStringA(("SceneRenderer: transition " + std::to_string(effect) + ": " + fx.Error + "\n").c_str());
        return nullptr;
    }

    ci.pVS = vs;
    ci.pPS = ps;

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

    Device->CreateGraphicsPipelineState(ci, &fx.Pso);
    if (!fx.Pso)
    {
        fx.Failed = true;
        fx.Error  = "the pipeline could not be created";
        OutputDebugStringA(("SceneRenderer: transition " + std::to_string(effect) + ": " + fx.Error + "\n").c_str());
        return nullptr;
    }
    return fx.Pso.RawPtr();
}

// The same transition as the LAST PASS of a layer that carries effects. The layer's effects have run into textures first; this pipeline draws the layer's quad onto the canvas
// with the transition's shader, and its Fetch() reads the last texture (padded picture space, see kPSTransitionMpFetch). Same canvas pipeline state as the plain transition (BuildLayerPso, variant 1:
// canvas format, MSAA, scissor, blending), so the layer is drawn into the canvas exactly like any other layer. Built the first time a layer needs it; a transition that fails here is remembered (the
// reason goes to the effect report) and its layers are drawn through the plain transition (GetTransitionPso) without their effects.
IPipelineState* SRRenderer::GetTransitionMpPso(int effect, std::string* why)
{
    auto it = TransitionEffects.find(effect);
    if (it == TransitionEffects.end())
    {
        if (why)
            *why = "the transition is not registered";
        return nullptr;
    }
    TransitionEffect& fx = it->second;
    if (fx.PsoMp)
        return fx.PsoMp.RawPtr();
    if (fx.TriedMp)
    {
        if (why)
            *why = fx.ErrorMp.empty() ? "the transition pass did not build" : fx.ErrorMp;
        return nullptr;
    }
    fx.TriedMp = true;

    // kPSTransitionHead with its Fetch renamed (the picture space Fetch of the pass is put after it, exactly as MultipassPreamble does for the effect passes)
    std::string head = kPSTransitionHead;
    const size_t p   = head.find(kPSMpFetchName);
    if (p != std::string::npos)
        head.replace(p, std::char_traits<char>::length(kPSMpFetchName), kPSMpFetchNewName);
    const std::string src = std::string(SparkyHdrDefine(SparkySourceIsLinear(fx.Source))) + head + "\n" + kPSTransitionMpFetch + "\n" + SparkyStdText() + SparkyTransitionTexText(fx.Source) + "#line 1\n" + fx.Source + "\n" + kPSTransitionMpMain;

    std::string error;
    fx.PsoMp = BuildLayerPso(src, "Sparky transition PSO (last pass)", error, false, false);
    if (!fx.PsoMp)
    {
        fx.ErrorMp = error.empty() ? "the transition pass did not build" : error;
        OutputDebugStringA(("SceneRenderer: transition " + std::to_string(effect) + " as the last pass of a layer with effects: " + fx.ErrorMp + "\n").c_str());
        if (why)
            *why = fx.ErrorMp;
        return nullptr;
    }
    return fx.PsoMp.RawPtr();
}

// Stage 03: the PAIR pipeline of a transition (`"mode": "pair"`): one full canvas pass that sees both clips (see kPSPairDecl). The source is the transition's own (it defines `Transition(PairInput t)`);
// the pixel shader is kPSTransitionHead + kPSPairDecl + the standard library + the source + kPSPairMain, drawn with the layer vertex shader (a full canvas quad), so the resource layout is the layer's.
// Built on the first use, asynchronously when the host allows it. While it is COMPILING, or when it failed, the plain cross dissolve pair pipeline (built once, from kPSPairFallbackSource) is
// returned instead and *fallback is set: the cut is still a transition and nothing waits. A failure is remembered (SR_GetTransitionError says why). Null only when even the fallback cannot be built.
IPipelineState* SRRenderer::GetTransitionPairPso(int effect, bool* fallback)
{
    if (fallback)
        *fallback = false;

    auto it = TransitionEffects.find(effect);
    if (it != TransitionEffects.end())
    {
        TransitionEffect& fx = it->second;
        if (!fx.PsoPair && !fx.TriedPair)
        {
            fx.TriedPair = true;
            const std::string src = std::string(SparkyHdrDefine(SparkySourceIsLinear(fx.Source))) + kPSTransitionHead + "\n" + kPSPairDecl + "\n" + SparkyStdText() + SparkyTransitionTexText(fx.Source) + "#line 1\n" + fx.Source + "\n" + kPSPairMain;
            std::string       error;
            const bool        async = AsyncPipelinesWanted && !FinalQuality;
            fx.PsoPair              = BuildLayerPso(src, "Sparky pair transition PSO", error, false, false, async);
            if (!fx.PsoPair)
            {
                fx.Failed = true;
                fx.Error  = error.empty() ? "the pair shader did not build" : error;
                OutputDebugStringA(("SceneRenderer: pair transition " + std::to_string(effect) + ": " + fx.Error + "\n").c_str());
            }
        }
        if (fx.PsoPair)
        {
            const PIPELINE_STATE_STATUS st = fx.PsoPair->GetStatus(FinalQuality);
            if (st == PIPELINE_STATE_STATUS_READY)
                return fx.PsoPair.RawPtr();
            if (st == PIPELINE_STATE_STATUS_FAILED)
            {
                fx.Failed = true;
                fx.Error  = "the pair shader did not compile";
                fx.PsoPair.Release();
                OutputDebugStringA(("SceneRenderer: pair transition " + std::to_string(effect) + ": " + fx.Error + "\n").c_str());
            }
        }
        if (!fx.PairLogged)
        {
            fx.PairLogged = true;
            OutputDebugStringA(("SceneRenderer: pair transition " + std::to_string(effect) + ": legacy=pair shader " + (fx.Failed ? "failed" : "not ready") + ", cross dissolve\n").c_str());
        }
    }

    // the cross dissolve stand-in
    if (!PairFallbackPso && !PairFallbackTried)
    {
        PairFallbackTried     = true;
        const std::string src = std::string(kPSTransitionHead) + "\n" + kPSPairDecl + "#line 1\n" + kPSPairFallbackSource + "\n" + kPSPairMain;
        std::string       error;
        PairFallbackPso = BuildLayerPso(src, "Sparky pair fallback PSO", error, false, false, false);
        if (!PairFallbackPso)
            OutputDebugStringA(("SceneRenderer: the pair transition fallback did not build: " + error + "\n").c_str());
    }
    if (fallback)
        *fallback = true;
    return PairFallbackPso.RawPtr();
}
