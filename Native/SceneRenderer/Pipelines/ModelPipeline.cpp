// Pipelines/ModelPipeline.cpp: the pipelines for imported glTF model parts. Split out of the former SceneRenderer.cpp; the code is unchanged.
#include "Internal/RendererContext.h"
#include "Shaders/MeshShaders.h"
#include "Shaders/RtTraceShaders.h"

bool SRRenderer::CreateModelPipeline()
{
    GraphicsPipelineStateCreateInfo ci;
    ci.PSODesc.Name         = "Sparky model PSO";
    ci.PSODesc.PipelineType = PIPELINE_TYPE_GRAPHICS;

    const SwapChainDesc& sc                     = Swap->GetDesc();
    ci.GraphicsPipeline.NumRenderTargets        = 1;
    ci.GraphicsPipeline.RTVFormats[0]           = sc.ColorBufferFormat;
    ci.GraphicsPipeline.DSVFormat               = TEX_FORMAT_D32_FLOAT;
    ci.GraphicsPipeline.SmplDesc.Count          = (Uint8)SampleCount;
    ci.GraphicsPipeline.PrimitiveTopology       = PRIMITIVE_TOPOLOGY_TRIANGLE_LIST;
    ci.GraphicsPipeline.RasterizerDesc.CullMode = CULL_MODE_NONE; // two sided (the pixel shader flips the normal of a back face)
    ci.GraphicsPipeline.RasterizerDesc.ScissorEnable = True;
    ci.GraphicsPipeline.DepthStencilDesc.DepthEnable      = True;
    ci.GraphicsPipeline.DepthStencilDesc.DepthWriteEnable = True;
    ci.GraphicsPipeline.DepthStencilDesc.DepthFunc        = COMPARISON_FUNC_LESS_EQUAL; // LESS_EQUAL: the optional depth pre pass has written the depth of this very fragment

    RenderTargetBlendDesc& bd = ci.GraphicsPipeline.BlendDesc.RenderTargets[0];
    bd.BlendEnable    = True;
    bd.SrcBlend       = BLEND_FACTOR_SRC_ALPHA;
    bd.DestBlend      = BLEND_FACTOR_INV_SRC_ALPHA;
    bd.BlendOp        = BLEND_OPERATION_ADD;
    bd.SrcBlendAlpha  = BLEND_FACTOR_ONE;
    bd.DestBlendAlpha = BLEND_FACTOR_INV_SRC_ALPHA;
    bd.BlendOpAlpha   = BLEND_OPERATION_ADD;

    const std::string vsSource = std::string(kMeshCommon) + kMeshVS;
    const std::string psSource = std::string("#define MODEL 1\n") + kMeshCommon + kMeshPS + kRtTraceCore + kMeshPSRt + kMeshSampleBase + kMeshPS2; // without RT_SHADOWS this is the plain lit shader: no shadows

    ShaderCreateInfo sci;
    sci.SourceLanguage = SHADER_SOURCE_LANGUAGE_HLSL;
    sci.CompileFlags   = SHADER_COMPILE_FLAG_PACK_MATRIX_ROW_MAJOR;

    RefCntAutoPtr<IShader> vs, ps;
    sci.Desc.ShaderType = SHADER_TYPE_VERTEX;
    sci.EntryPoint      = "main";
    sci.Desc.Name       = "Sparky model VS";
    sci.Source          = vsSource.c_str();
    SparkyCreateShader(Device, sci, &vs);

    sci.Desc.ShaderType = SHADER_TYPE_PIXEL;
    sci.Desc.Name       = "Sparky model PS";
    sci.Source          = psSource.c_str();
    SparkyCreateShader(Device, sci, &ps);
    RefCntAutoPtr<IShader> unshadowedPs = ps; // see the mesh pipeline
    RefCntAutoPtr<IShader> rtVs;
    if (RtModelPs)
    {
        ps = RtModelPs;
        // the ray query pixel shader is DXIL: the vertex shader of the same pipeline must be DXIL too (see the mesh pipeline)
        ShaderCreateInfo vci = sci;
        vci.ShaderCompiler  = SHADER_COMPILER_DXC;
        vci.HLSLVersion     = {6, 5};
        vci.Desc.ShaderType = SHADER_TYPE_VERTEX;
        vci.Desc.Name       = "Sparky model VS (RT)";
        vci.Source          = vsSource.c_str();
        SparkyCreateShader(Device, vci, &rtVs);
    }
    if (!vs || !ps)
    {
        g_lastError = "The model shaders did not compile";
        return false;
    }

    ci.pVS = rtVs ? rtVs : vs;
    ci.pPS = ps;

    LayoutElement layout[] = {
        LayoutElement{0, 0, 3, VT_FLOAT32, False},
        LayoutElement{1, 0, 3, VT_FLOAT32, False},
        LayoutElement{2, 0, 2, VT_FLOAT32, False},
    };
    ci.GraphicsPipeline.InputLayout.LayoutElements = layout;
    ci.GraphicsPipeline.InputLayout.NumElements    = 3;

    ci.PSODesc.ResourceLayout.DefaultVariableType = SHADER_RESOURCE_VARIABLE_TYPE_MUTABLE;
    // g_BaseTex is DYNAMIC so Stage 11 scene transitions can bind live GPU role textures (PairRT[0/1]) per draw with zero CPU readback.
    // g_RtMask (ray query variant only) is replaced whenever the canvas changes size.
    ShaderResourceVariableDesc rtVars[] = {
        {SHADER_TYPE_PIXEL, "g_BaseTex", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC},
        {SHADER_TYPE_PIXEL, "g_RtMask", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC},
        {SHADER_TYPE_PIXEL, "g_SunShadowMap", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC},
        {SHADER_TYPE_PIXEL, "g_PbrAlbedo", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC},
        {SHADER_TYPE_PIXEL, "g_PbrMetallic", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC},
        {SHADER_TYPE_PIXEL, "g_PbrRoughness", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC},
        {SHADER_TYPE_PIXEL, "g_PbrNormal", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC},
        {SHADER_TYPE_PIXEL, "g_PbrAo", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC},
        {SHADER_TYPE_PIXEL, "g_PbrEmissiveTex", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC},
        {SHADER_TYPE_PIXEL, "g_PbrOpacityTex", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC},
    };
    ShaderResourceVariableDesc baseOnlyVars[] = {
        {SHADER_TYPE_PIXEL, "g_BaseTex", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC},
        {SHADER_TYPE_PIXEL, "g_SunShadowMap", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC},
        {SHADER_TYPE_PIXEL, "g_PbrAlbedo", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC},
        {SHADER_TYPE_PIXEL, "g_PbrMetallic", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC},
        {SHADER_TYPE_PIXEL, "g_PbrRoughness", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC},
        {SHADER_TYPE_PIXEL, "g_PbrNormal", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC},
        {SHADER_TYPE_PIXEL, "g_PbrAo", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC},
        {SHADER_TYPE_PIXEL, "g_PbrEmissiveTex", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC},
        {SHADER_TYPE_PIXEL, "g_PbrOpacityTex", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC},
    };
    if (RtModelPs)
    {
        ci.PSODesc.ResourceLayout.Variables    = rtVars;
        ci.PSODesc.ResourceLayout.NumVariables = _countof(rtVars);
    }
    else
    {
        ci.PSODesc.ResourceLayout.Variables    = baseOnlyVars;
        ci.PSODesc.ResourceLayout.NumVariables = _countof(baseOnlyVars);
    }
    // Anisotropic: a ground plane seen at a shallow angle (a Minecraft map stretching to the horizon) is shrunk much more along one axis than the other.
    // Trilinear takes the mip of the most shrunk axis, which smears it; anisotropic keeps the detail along the other axis. (Where the footprint is round it
    // behaves exactly like trilinear.)
    SamplerDesc sd{FILTER_TYPE_ANISOTROPIC, FILTER_TYPE_ANISOTROPIC, FILTER_TYPE_ANISOTROPIC, TEXTURE_ADDRESS_WRAP, TEXTURE_ADDRESS_WRAP, TEXTURE_ADDRESS_WRAP};
    sd.MaxAnisotropy = 16;
    SamplerDesc smSd{FILTER_TYPE_COMPARISON_LINEAR, FILTER_TYPE_COMPARISON_LINEAR, FILTER_TYPE_COMPARISON_POINT,
                     TEXTURE_ADDRESS_CLAMP, TEXTURE_ADDRESS_CLAMP, TEXTURE_ADDRESS_CLAMP};
    smSd.ComparisonFunc = COMPARISON_FUNC_LESS_EQUAL;
    SamplerDesc pbrSd{FILTER_TYPE_LINEAR, FILTER_TYPE_LINEAR, FILTER_TYPE_LINEAR,
                      TEXTURE_ADDRESS_WRAP, TEXTURE_ADDRESS_WRAP, TEXTURE_ADDRESS_WRAP};
    ImmutableSamplerDesc samplers[] = {
        {SHADER_TYPE_PIXEL, "g_BaseSampler", sd},
        {SHADER_TYPE_PIXEL, "g_SunShadowSampler", smSd},
        {SHADER_TYPE_PIXEL, "g_PbrSampler", pbrSd},
    };
    ci.PSODesc.ResourceLayout.ImmutableSamplers    = samplers;
    ci.PSODesc.ResourceLayout.NumImmutableSamplers = _countof(samplers);

    Device->CreateGraphicsPipelineState(ci, &ModelPso);
    if (!ModelPso && RtModelPs && unshadowedPs)
    {
        RtStatus = "the ray traced model pipeline could not be created: " + (g_lastError.empty() ? std::string("unknown error") : g_lastError) + " [Diligent messages:" + g_errorTrail + "]";
        OutputDebugStringA(("SceneRenderer: " + RtStatus + "\n").c_str());
        g_lastError.clear();
        RtShadersOk = false;
        RtMeshPs.Release();
        RtModelPs.Release();
        ci.PSODesc.ResourceLayout.Variables    = baseOnlyVars;
        ci.PSODesc.ResourceLayout.NumVariables = _countof(baseOnlyVars);
        ci.pVS = vs;
        ci.pPS = unshadowedPs;
        Device->CreateGraphicsPipelineState(ci, &ModelPso);
    }
    if (!ModelPso)
    {
        g_lastError = "The model pipeline could not be created";
        return false;
    }

    // The depth pre pass pipelines (see RendererContext.h): same vertex shader and states as ModelPso, colour writes off. Opaque parts get NO pixel shader; cut out parts get the tiny
    // alpha test shader (kMeshDepthPS: the same SampleBase + clips as the full shader). Optional: a part without one is drawn by the prepass with ModelPso as before.
    if (DepthOnlyPrepass)
    {
        GraphicsPipelineStateCreateInfo dci = ci; // ci.pVS is the final vertex shader here (after the unshadowed fallback, if it happened)
        dci.GraphicsPipeline.BlendDesc.RenderTargets[0].BlendEnable           = False;
        dci.GraphicsPipeline.BlendDesc.RenderTargets[0].RenderTargetWriteMask = COLOR_MASK_NONE;
        dci.PSODesc.ResourceLayout.Variables    = nullptr; // g_RtMask belongs to the full pixel shader
        dci.PSODesc.ResourceLayout.NumVariables = 0;

        // opaque parts: no pixel shader, so no sampler either
        dci.PSODesc.Name                                = "Sparky model depth PSO";
        dci.pPS                                         = nullptr;
        dci.PSODesc.ResourceLayout.ImmutableSamplers    = nullptr;
        dci.PSODesc.ResourceLayout.NumImmutableSamplers = 0;

        // The cheaper depth only vertex shaders (SPARKYEDIT_RT_DEPTHVS, see RendererContext.h): clip position only, opaque parts read the position only stream, cut out parts read position + uv
        // out of the normal vertex buffer. All three shaders must compile for the new path; otherwise (or when a pipeline cannot be made) the colour vertex shader is used as before.
        const bool        depthDxc     = rtVs && ci.pVS == rtVs.RawPtr(); // same shader format as the colour vertex shader (DXIL when the ray query variant is in use)
        const std::string depthOpaqueVs = std::string(kMeshCommon) + kMeshDepthPosCommon + kMeshDepthVS;
        const std::string depthCutoutVs = std::string(kMeshCommon) + kMeshDepthPosCommon + kMeshDepthCutoutVS;
        const std::string depthLitePs   = std::string("#define MODEL 1\n#define DEPTH_LITE 1\n") + kMeshCommon + kMeshSampleBase + kMeshDepthPS;
        RefCntAutoPtr<IShader> dvsOpaque, dvsCutout, dpsLite;
        if (DepthVs)
        {
            auto make = [&](SHADER_TYPE type, const char* name, const std::string& src, RefCntAutoPtr<IShader>& out) {
                ShaderCreateInfo x = sci;
                x.Desc.ShaderType  = type;
                x.EntryPoint       = "main";
                x.Desc.Name        = name;
                x.Source           = src.c_str();
                if (depthDxc)
                {
                    x.ShaderCompiler = SHADER_COMPILER_DXC;
                    x.HLSLVersion    = {6, 5};
                }
                SparkyCreateShader(Device, x, &out);
            };
            make(SHADER_TYPE_VERTEX, "Sparky model depth VS", depthOpaqueVs, dvsOpaque);
            make(SHADER_TYPE_VERTEX, "Sparky model depth VS (cutout)", depthCutoutVs, dvsCutout);
            make(SHADER_TYPE_PIXEL, "Sparky model depth PS (lite)", depthLitePs, dpsLite);
        }
        const bool newVs = dvsOpaque && dvsCutout && dpsLite;
        if (DepthVs && !newVs)
        {
            OutputDebugStringA("SceneRenderer: the depth only vertex shaders for model parts did not compile, the pre pass uses the colour vertex shader\n");
            g_lastError.clear();
        }

        LayoutElement posLayout[] = {LayoutElement{0, 0, 3, VT_FLOAT32, False}}; // position only: a 12 byte vertex (MeshData::PosVB)
        LayoutElement cutLayout[2];                                                // position + uv out of the 32 byte MeshVertex (position at 0, uv at 24)
        cutLayout[0].InputIndex     = 0;
        cutLayout[0].BufferSlot     = 0;
        cutLayout[0].NumComponents  = 3;
        cutLayout[0].ValueType      = VT_FLOAT32;
        cutLayout[0].IsNormalized   = False;
        cutLayout[0].RelativeOffset = 0;
        cutLayout[0].Stride         = (Uint32)sizeof(MeshVertex);
        cutLayout[1].InputIndex     = 2;
        cutLayout[1].BufferSlot     = 0;
        cutLayout[1].NumComponents  = 2;
        cutLayout[1].ValueType      = VT_FLOAT32;
        cutLayout[1].IsNormalized   = False;
        cutLayout[1].RelativeOffset = (Uint32)(sizeof(float) * 6);
        cutLayout[1].Stride         = (Uint32)sizeof(MeshVertex);

        ModelDepthPosStream = false;
        if (newVs)
        {
            GraphicsPipelineStateCreateInfo pci = dci;
            pci.pVS                                         = dvsOpaque;
            pci.GraphicsPipeline.InputLayout.LayoutElements = posLayout;
            pci.GraphicsPipeline.InputLayout.NumElements    = 1;
            Device->CreateGraphicsPipelineState(pci, &ModelDepthPso);
            ModelDepthPosStream = ModelDepthPso != nullptr;
            if (!ModelDepthPso)
                g_lastError.clear();
        }
        if (!ModelDepthPso)
            Device->CreateGraphicsPipelineState(dci, &ModelDepthPso);

        // cut out parts: the alpha test only. Its shader format must match the vertex shader of the pipeline (DXIL when the ray query variant's vertex shader is in use).
        ImmutableSamplerDesc baseSamplers[] = {{SHADER_TYPE_PIXEL, "g_BaseSampler", sd}};
        if (newVs)
        {
            GraphicsPipelineStateCreateInfo pci = dci;
            pci.PSODesc.Name                                = "Sparky model depth PSO (cutout)";
            pci.pVS                                         = dvsCutout;
            pci.pPS                                         = dpsLite;
            pci.PSODesc.ResourceLayout.ImmutableSamplers    = baseSamplers;
            pci.PSODesc.ResourceLayout.NumImmutableSamplers = 1;
            pci.GraphicsPipeline.InputLayout.LayoutElements = cutLayout;
            pci.GraphicsPipeline.InputLayout.NumElements    = 2;
            Device->CreateGraphicsPipelineState(pci, &ModelDepthCutoutPso);
            if (!ModelDepthCutoutPso)
                g_lastError.clear();
        }
        if (!ModelDepthCutoutPso)
        {
            const std::string depthSrc = std::string("#define MODEL 1\n") + kMeshCommon + kMeshSampleBase + kMeshDepthPS;
            ShaderCreateInfo  dsi      = sci;
            dsi.Desc.ShaderType = SHADER_TYPE_PIXEL;
            dsi.EntryPoint      = "main";
            dsi.Desc.Name       = "Sparky model depth PS";
            dsi.Source          = depthSrc.c_str();
            if (depthDxc)
            {
                dsi.ShaderCompiler = SHADER_COMPILER_DXC;
                dsi.HLSLVersion    = {6, 5};
            }
            RefCntAutoPtr<IShader> dps;
            SparkyCreateShader(Device, dsi, &dps);
            if (dps)
            {
                dci.PSODesc.Name                                = "Sparky model depth PSO (cutout)";
                dci.pPS                                         = dps;
                dci.PSODesc.ResourceLayout.ImmutableSamplers    = baseSamplers;
                dci.PSODesc.ResourceLayout.NumImmutableSamplers = 1;
                Device->CreateGraphicsPipelineState(dci, &ModelDepthCutoutPso);
            }
        }
        if (!ModelDepthPso || !ModelDepthCutoutPso)
        {
            // All or nothing, so a log is easy to read: without both, the prepass draws every part with the full shader
            OutputDebugStringA("SceneRenderer: the depth only prepass pipelines for model parts could not be created, the full shader is used for the prepass\n");
            g_lastError.clear();
            ModelDepthPso.Release();
            ModelDepthCutoutPso.Release();
            ModelDepthPosStream = false;
        }
    }

    // Same pipeline for alpha blended parts, with the depth write off (optional: without it they are drawn like the other parts)
    ci.PSODesc.Name = "Sparky model PSO (blend)";
    ci.GraphicsPipeline.DepthStencilDesc.DepthWriteEnable = False;
    Device->CreateGraphicsPipelineState(ci, &ModelBlendPso);
    if (!ModelBlendPso)
        OutputDebugStringA("SceneRenderer: the blended model pipeline could not be created, transparent materials are drawn solid\n");

    // Fast opaque/cutout colour pipeline after depth prepass (useMask == true): depth was already written by the prepass and d.Opacity >= 0.999,
    // so disabling DepthWrite and alpha blending skips redundant 4x MSAA depth writes and ROP read-modify-write blending while sharing m.Srb.
    {
        GraphicsPipelineStateCreateInfo mci = ci;
        mci.PSODesc.Name = "Sparky model PSO (mask)";
        mci.GraphicsPipeline.DepthStencilDesc.DepthWriteEnable = False;
        mci.GraphicsPipeline.BlendDesc.RenderTargets[0].BlendEnable = False;
        Device->CreateGraphicsPipelineState(mci, &ModelMaskPso);
        if (!ModelMaskPso)
            g_lastError.clear();
    }

    // 1x1 white: bound for a part whose material has no texture
    TextureDesc td;
    td.Name      = "Sparky model white";
    td.Type      = RESOURCE_DIM_TEX_2D;
    td.Width     = 1;
    td.Height    = 1;
    td.Format    = TEX_FORMAT_RGBA8_UNORM;
    td.BindFlags = BIND_SHADER_RESOURCE;
    td.Usage     = USAGE_IMMUTABLE;
    const Uint8        px[4] = {255, 255, 255, 255};
    TextureSubResData  sub;
    sub.pData  = px;
    sub.Stride = 4;
    TextureData data;
    data.pSubResources    = &sub;
    data.NumSubresources  = 1;
    Device->CreateTexture(td, &data, &WhiteTex);
    if (!WhiteTex)
    {
        g_lastError = "The model placeholder texture could not be created";
        return false;
    }

    td.Name = "Sparky PBR flat normal";
    const Uint8 nPx[4] = {128, 128, 255, 255};
    sub.pData = nPx;
    Device->CreateTexture(td, &data, &FlatNormalTex);
    if (!FlatNormalTex)
    {
        g_lastError = "The PBR flat normal placeholder texture could not be created";
        return false;
    }
    return true;
}
