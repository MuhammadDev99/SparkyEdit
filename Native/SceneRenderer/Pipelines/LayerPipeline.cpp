// Pipelines/LayerPipeline.cpp: the flat layer pipeline (video / image quads) and the MSAA sample count pick. Split out of the former SceneRenderer.cpp; the code is unchanged.
#include "Internal/RendererContext.h"
#include "Shaders/LayerShaders.h"
#include "Shaders/SparkyStdUse.h" // SparkyPicParticlesEnabled (Stage 09)
#include "Shaders/DepthMeshUse.h"  // SparkyDepthMeshEnabled (Stage 10)

bool SRRenderer::CreatePipeline()
{
    struct StageRestore // diagnostics: the crash log's stage names the pipeline that was being built (a crash inside the shader compiler has no other hint)
    {
        const char* Prev = g_stage;
        ~StageRestore() { g_stage = Prev; }
    } stageRestore;
    g_stage = "CreatePipeline: layer shaders (VS/PS)";
    GraphicsPipelineStateCreateInfo ci;
    ci.PSODesc.Name         = "Sparky layer PSO";
    ci.PSODesc.PipelineType = PIPELINE_TYPE_GRAPHICS;

    const SwapChainDesc& sc                     = Swap->GetDesc();
    ci.GraphicsPipeline.NumRenderTargets        = 1;
    ci.GraphicsPipeline.RTVFormats[0]           = sc.ColorBufferFormat;
    SampleCount                                 = PickSampleCount();
    ci.GraphicsPipeline.DSVFormat               = TEX_FORMAT_D32_FLOAT; // the canvas has a depth buffer (meshes use it); flat layers neither test nor write it
    ci.GraphicsPipeline.SmplDesc.Count          = (Uint8)SampleCount;
    ci.GraphicsPipeline.PrimitiveTopology       = PRIMITIVE_TOPOLOGY_TRIANGLE_LIST;
    ci.GraphicsPipeline.RasterizerDesc.CullMode = CULL_MODE_NONE;
    ci.GraphicsPipeline.RasterizerDesc.ScissorEnable = True; // layers never draw into the letterbox bars
    ci.GraphicsPipeline.DepthStencilDesc.DepthEnable = False;

    // Straight alpha: layers composite with their opacity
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

    RefCntAutoPtr<IShader> vs, ps;
    sci.Desc.ShaderType = SHADER_TYPE_VERTEX;
    sci.EntryPoint      = "main";
    sci.Desc.Name       = "Sparky VS";
    sci.Source          = kVS;
    SparkyCreateShader(Device, sci, &vs);

    sci.Desc.ShaderType = SHADER_TYPE_PIXEL;
    sci.Desc.Name       = "Sparky PS";
    sci.Source          = kPS;
    SparkyCreateShader(Device, sci, &ps);
    if (!vs || !ps)
        return false;

    ci.pVS = vs;
    ci.pPS = ps;

    // Every variable is mutable: each layer slot has its own SRB (its textures and its constant buffer)
    ci.PSODesc.ResourceLayout.DefaultVariableType = SHADER_RESOURCE_VARIABLE_TYPE_MUTABLE;
    // Anisotropic, not plain trilinear: with trilinear the mip level follows the MOST shrunk axis, so squashing a picture's height to 10% also
    // blurred its width (a mip 10x smaller in both directions). Anisotropic keeps each axis at its own detail level. For layers that are
    // not squashed, or that have no mips (decoded video), it behaves exactly like linear.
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

    Device->CreateGraphicsPipelineState(ci, &Pso);
    if (!Pso)
        return false;

    // 1x MSAA, no-depth flat layer pipeline for direct-to-swapchain 2D frames (skips CanvasMS, CanvasDS, and Blit).
    {
        GraphicsPipelineStateCreateInfo dci = ci;
        dci.PSODesc.Name                                = "Sparky layer PSO (direct 2D)";
        dci.GraphicsPipeline.DSVFormat                  = TEX_FORMAT_UNKNOWN;
        dci.GraphicsPipeline.SmplDesc.Count             = 1;
        dci.GraphicsPipeline.DepthStencilDesc.DepthEnable = False;
        Device->CreateGraphicsPipelineState(dci, &PsoDirect);
        if (!PsoDirect)
            g_lastError.clear();
    }

    // Pictures of the 3D scene: same shaders and resources (so the same SRBs), but depth tested against the meshes and written like them.
    // Optional: without it they are drawn flat in painter's order, as before.
    ci.PSODesc.Name = "Sparky layer PSO (depth)";
    ci.GraphicsPipeline.DepthStencilDesc.DepthEnable      = True;
    ci.GraphicsPipeline.DepthStencilDesc.DepthWriteEnable = True;
    ci.GraphicsPipeline.DepthStencilDesc.DepthFunc        = COMPARISON_FUNC_LESS;
    Device->CreateGraphicsPipelineState(ci, &PsoDepth);

    // Pictures with soft alpha edges (a particle emitter's picture): the same, but depth is only TESTED. A particle picture is mostly faint, see through pixels; if they wrote depth the
    // whole quad's soft rim would hide whatever is drawn behind it afterwards (another particle layer, a mesh) and show the dark background there: a black halo around the particles.
    ci.PSODesc.Name = "Sparky layer PSO (depth, soft)";
    ci.GraphicsPipeline.DepthStencilDesc.DepthWriteEnable = False;
    Device->CreateGraphicsPipelineState(ci, &PsoDepthSoft);

    // Stage 10: the DEPTH MESH pipeline: PsoDepth with the grid vertex shader (kVSDepthGrid) and ONE vertex stream (a float z per vertex). Same pixel shader, constant buffer and resource layout, so every binding
    // of a layer fits it. Optional: when it cannot be made (or SPARKYEDIT_FX_DEPTHMESH=off) PsoDepthGrid stays null and a depth mesh is drawn as the flat quad.
    PsoDepthGrid.Release();
    if (SparkyDepthMeshEnabled())
    {
        RefCntAutoPtr<IShader> gridVs;
        sci.Desc.ShaderType = SHADER_TYPE_VERTEX;
        sci.EntryPoint      = "main";
        sci.Desc.Name       = "Sparky depth grid VS";
        sci.Source          = kVSDepthGrid;
        SparkyCreateShader(Device, sci, &gridVs);
        if (gridVs)
        {
            LayoutElement                   gridLayout[] = {LayoutElement{0, 0, 1, VT_FLOAT32, False}}; // ATTRIB0 = z, buffer slot 0
            GraphicsPipelineStateCreateInfo gci          = ci;
            gci.PSODesc.Name                                       = "Sparky layer PSO (depth grid)";
            gci.pVS                                                = gridVs;
            gci.GraphicsPipeline.InputLayout.LayoutElements        = gridLayout;
            gci.GraphicsPipeline.InputLayout.NumElements           = 1;
            gci.GraphicsPipeline.DepthStencilDesc.DepthWriteEnable = True; // a displaced picture hides what is behind it, like PsoDepth
            Device->CreateGraphicsPipelineState(gci, &PsoDepthGrid);
        }
        if (!PsoDepthGrid)
        {
            OutputDebugStringA("SceneRenderer: the depth mesh pipeline could not be created, depth meshes are drawn as flat pictures\n");
            g_lastError.clear();
        }
    }


    TextureDesc td;
    td.Name      = "Sparky dummy";
    td.Type      = RESOURCE_DIM_TEX_2D;
    td.Width     = 1;
    td.Height    = 1;
    td.Format    = TEX_FORMAT_R8_UNORM;
    td.BindFlags = BIND_SHADER_RESOURCE;
    td.Usage     = USAGE_DEFAULT;
    const uint8_t     dummyZero = 0;
    TextureSubResData dummySub{&dummyZero, 1};
    TextureData       dummyInit{&dummySub, 1};
    Device->CreateTexture(td, &dummyInit, &Dummy);
    g_stage = "CreatePipeline: background + blit pipelines";
    if (!(Dummy != nullptr && CreateBackground() && CreateBlitPipelines()))
        return false;

    // The overlay is optional: if it cannot be created the viewer still works, just without on-screen controls
    g_stage = "CreatePipeline: overlay pipeline";
    if (!CreateOverlayPipeline())
    {
        OutputDebugStringA("SceneRenderer: the overlay pipeline could not be created, the viewer has no on-screen controls\n");
        g_lastError.clear();
        OverlayPso.Release();
        OverlaySrb.Release();
        OverlayVb.Release();
        OverlayVbCapacity = 0;
        OverlayMsPso.Release();
        OverlayMsSrb.Release();
        OverlayCompPso.Release();
    }

    // The scene view's geometry and HUD pipelines are optional as well (only the Scene Viewer window needs them)
    g_stage = "CreatePipeline: scene view pipelines";
    if (!CreateViewPipelines())
    {
        OutputDebugStringA("SceneRenderer: the scene view pipelines could not be created, the scene viewer has no grid, gizmos or toolbar\n");
        g_lastError.clear();
        for (int i = 0; i < 2; ++i)
        {
            GeoPso[i].Release();
            GeoSrb[i].Release();
        }
        HudPso.Release();
        HudCb.Release();
    }

    // GPU text pipeline (glyph atlas + batched quads)
    g_stage = "CreatePipeline: text pipelines";
    if (!CreateTextPipelines())
    {
        OutputDebugStringA("SceneRenderer: the GPU text pipeline could not be created\n");
        g_lastError.clear();
        TextAtlasTex.Release();
        TextPso.Release();
        TextPsoDepth.Release();
        TextRtPso.Release();
        TextSrb.Release();
        TextRtSrb.Release();
        TextCb.Release();
    }
    else
    {
        // GPU drop shadows for text (optional: without them the C# side keeps baking shadows on the CPU, see SR_TextShadowSupported)
        g_stage = "CreatePipeline: text shadow pipelines";
        TsReady = CreateTextShadowPipelines();
        if (!TsReady)
        {
            OutputDebugStringA("SceneRenderer: the GPU text shadow pipelines could not be created, text shadows are drawn from the CPU glyph cache\n");
            g_lastError.clear();
        }
    }

    // GPU particles (optional: without them the host keeps drawing the CPU picture of an emitter as a flat layer, see SR_ParticlesSupported)
    g_stage = "CreatePipeline: particle pipelines";
    ParticlesReady = CreateParticlePipelines();
    if (!ParticlesReady)
    {
        OutputDebugStringA(("SceneRenderer: the GPU particle pipeline could not be created: " + g_lastError + "\n").c_str());
        g_lastError.clear();
        ParticlePso[0].Release();
        ParticlePso[1].Release();
        ParticleSrb[0].Release();
        ParticleSrb[1].Release();
        ParticleCb.Release();
    }

    // GPU driven emitters (optional, on top of the particle pass: the host falls back to simulating the cloud itself, see SR_EmittersSupported)
    g_stage = "CreatePipeline: emitter pipelines";
    EmittersReady = ParticlesReady && CreateEmitterPipelines();
    // Stage 09: the picture emitter (optional, on top of the emitter pass: failing leaves the classic emitters alone, shape 8 is then drawn as a box)
    g_stage = "CreatePipeline: picture emitter pipelines";
    EmitterPicReady = EmittersReady && SparkyPicParticlesEnabled() && CreateEmitterPicturePipelines();
    if (EmittersReady && !EmitterPicReady && SparkyPicParticlesEnabled())
    {
        OutputDebugStringA((std::string("SceneRenderer: the picture emitter pipeline could not be created, picture emitters are drawn as boxes: ") + g_lastError + "\n").c_str());
        g_lastError.clear();
        EmitterPicPso[0].Release();
        EmitterPicPso[1].Release();
        EmitterPicSrb[0].Release();
        EmitterPicSrb[1].Release();
        EmitterPicCb.Release();
    }
    if (ParticlesReady && !EmittersReady)
    {
        OutputDebugStringA((std::string("SceneRenderer: the GPU emitter pipeline could not be created, 3D clouds are simulated by the host: ") + g_lastError + "\n").c_str());
        g_lastError.clear();
        EmitterPso[0].Release();
        EmitterPso[1].Release();
        EmitterSrb[0].Release();
        EmitterSrb[1].Release();
        EmitterCb.Release();
    }

    // Ray traced sun shadows (optional): D3D12 with inline ray tracing. Decided before the receiver pipelines are built (they take the ray query shaders)
    g_stage = "CreatePipeline: ray tracing init + probe";
    if (!RtWanted)
        RtStatus = "switched off by SPARKYEDIT_RT_SHADOWS=0";
    else if (Rt.Init(Device, Ctx))
        ProbeRtShaders();
    else
        RtStatus = Rt.Reason().empty() ? "ray tracing is not available" : Rt.Reason();

    // The meshes are optional too: without them the C# side falls back to its CPU-rendered picture (SR_MeshSupported tells it)
    g_stage = "CreatePipeline: mesh pipeline";
    if (!CreateMeshPipeline() || !CreateMeshes())
    {
        MeshError = g_lastError.empty() ? "The mesh pipeline could not be created" : g_lastError;
        g_lastError.clear();
        OutputDebugStringA(("SceneRenderer: no 3D meshes: " + MeshError + "\n").c_str());
        MeshReady = false;
        MeshPso.Release();
        MeshSrb.Release();
        MeshCb.Release();
        LightCb.Release();
        for (MeshData& m : Meshes)
            m = MeshData{};
    }
    else
    {
        MeshReady = true;

        // The shadow mask pass (optional, needs the ray query shaders; see RtMode 10..15)
        g_stage = "CreatePipeline: shadow mask pipelines";
        if (RtShadersOk && !CreateMaskPipelines())
            RtDiag = "the shadow mask pass is not available, the receivers trace their own rays";

        // Imported models are optional on top of the meshes
        g_stage = "CreatePipeline: model pipeline";
        ModelReady = CreateModelPipeline();
        if (!ModelReady)
        {
            OutputDebugStringA(("SceneRenderer: no imported models: " + g_lastError + "\n").c_str());
            g_lastError.clear();
            ModelPso.Release();
            ModelBlendPso.Release();
            WhiteTex.Release();
        }
    }
    return true;
}

int SRRenderer::PickSampleCount()
{
    static const Uint32 want = GetEnvInt("SPARKYEDIT_MSAA", 4); // 0 / 1: off, 2, 4, 8
    if (want < 2)
        return 1;
    const Uint32 c = (Uint32)Device->GetTextureFormatInfoExt(Swap->GetDesc().ColorBufferFormat).SampleCounts &
                     (Uint32)Device->GetTextureFormatInfoExt(TEX_FORMAT_D32_FLOAT).SampleCounts;
    if (want >= 8 && (c & (Uint32)SAMPLE_COUNT_8))
        return 8;
    if (want >= 4 && (c & (Uint32)SAMPLE_COUNT_4))
        return 4;
    if (c & (Uint32)SAMPLE_COUNT_2)
        return 2;
    return 1;
}

bool SRRenderer::CreateTextPipelines()
{
    TextureDesc td;
    td.Name      = "Sparky text glyph atlas";
    td.Type      = RESOURCE_DIM_TEX_2D;
    td.Width     = (Uint32)kTextAtlasSize;
    td.Height    = (Uint32)kTextAtlasSize;
    td.MipLevels = 1;
    td.Format    = TEX_FORMAT_BGRA8_UNORM;
    td.BindFlags = BIND_SHADER_RESOURCE;
    td.Usage     = USAGE_DEFAULT;
    Device->CreateTexture(td, nullptr, &TextAtlasTex);
    if (!TextAtlasTex)
        return false;

    StateTransitionDesc initBarrier(TextAtlasTex, RESOURCE_STATE_UNKNOWN, RESOURCE_STATE_SHADER_RESOURCE, STATE_TRANSITION_FLAG_UPDATE_STATE);
    Ctx->TransitionResourceStates(1, &initBarrier);

    BufferDesc cbd;
    cbd.Name           = "Sparky text constants";
    cbd.Size           = sizeof(TextConsts);
    cbd.Usage          = USAGE_DYNAMIC;
    cbd.BindFlags      = BIND_UNIFORM_BUFFER;
    cbd.CPUAccessFlags = CPU_ACCESS_WRITE;
    Device->CreateBuffer(cbd, nullptr, &TextCb);
    if (!TextCb)
        return false;

    ShaderCreateInfo sci;
    sci.SourceLanguage = SHADER_SOURCE_LANGUAGE_HLSL;
    sci.CompileFlags   = SHADER_COMPILE_FLAG_PACK_MATRIX_ROW_MAJOR;

    RefCntAutoPtr<IShader> vs, ps, rtPs;
    sci.Desc.ShaderType = SHADER_TYPE_VERTEX;
    sci.EntryPoint      = "main";
    sci.Desc.Name       = "Sparky text VS";
    sci.Source          = kTextVS;
    SparkyCreateShader(Device, sci, &vs);

    sci.Desc.ShaderType = SHADER_TYPE_PIXEL;
    sci.Desc.Name       = "Sparky text PS";
    sci.Source          = kTextPS;
    SparkyCreateShader(Device, sci, &ps);

    sci.Desc.Name = "Sparky text RT PS";
    sci.Source    = kTextRtPS;
    SparkyCreateShader(Device, sci, &rtPs);
    if (!vs || !ps || !rtPs)
        return false;

    LayoutElement textLayout[] = {
        LayoutElement{0, 0, 2, VT_FLOAT32, False}, // Pos
        LayoutElement{1, 0, 2, VT_FLOAT32, False}, // UV
        LayoutElement{2, 0, 4, VT_FLOAT32, False}, // Color
        LayoutElement{3, 0, 4, VT_FLOAT32, False}, // Mode
    };

    const SwapChainDesc& sc = Swap->GetDesc();
    GraphicsPipelineStateCreateInfo ci;
    ci.PSODesc.Name         = "Sparky text PSO";
    ci.PSODesc.PipelineType = PIPELINE_TYPE_GRAPHICS;

    ci.GraphicsPipeline.NumRenderTargets             = 1;
    ci.GraphicsPipeline.RTVFormats[0]                = sc.ColorBufferFormat;
    ci.GraphicsPipeline.DSVFormat                    = TEX_FORMAT_D32_FLOAT;
    ci.GraphicsPipeline.SmplDesc.Count               = (Uint8)SampleCount;
    ci.GraphicsPipeline.PrimitiveTopology            = PRIMITIVE_TOPOLOGY_TRIANGLE_LIST;
    ci.GraphicsPipeline.RasterizerDesc.CullMode      = CULL_MODE_NONE;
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

    ci.GraphicsPipeline.InputLayout.LayoutElements = textLayout;
    ci.GraphicsPipeline.InputLayout.NumElements    = 4;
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

    // g_Shadow (the layer's GPU drop shadow) changes from draw to draw: a dynamic variable, set before each commit (see RenderCanvas.cpp)
    ShaderResourceVariableDesc textVars[] = {{SHADER_TYPE_PIXEL, "g_Shadow", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC}};
    ci.PSODesc.ResourceLayout.Variables    = textVars;
    ci.PSODesc.ResourceLayout.NumVariables = 1;

    Device->CreateGraphicsPipelineState(ci, &TextPso);
    if (!TextPso)
        return false;

    // 3D depth-tested text PSO: LESS_EQUAL so all passes of the same text layer (shadow -> outline -> fill -> caret) at the same Z pass
    ci.PSODesc.Name = "Sparky text PSO (depth)";
    ci.GraphicsPipeline.DepthStencilDesc.DepthEnable      = True;
    ci.GraphicsPipeline.DepthStencilDesc.DepthWriteEnable = True;
    ci.GraphicsPipeline.DepthStencilDesc.DepthFunc        = COMPARISON_FUNC_LESS_EQUAL;
    Device->CreateGraphicsPipelineState(ci, &TextPsoDepth);

    // Offscreen single-sample RT PSO (premultiplied Porter-Duff OVER) for text layers with shader transitions / effects / <100% opacity
    ci.PSODesc.Name                                  = "Sparky text RT PSO";
    ci.GraphicsPipeline.DSVFormat                    = TEX_FORMAT_UNKNOWN;
    ci.GraphicsPipeline.SmplDesc.Count               = 1;
    ci.GraphicsPipeline.RasterizerDesc.ScissorEnable = False;
    ci.GraphicsPipeline.DepthStencilDesc.DepthEnable = False;
    bd.SrcBlend                                      = BLEND_FACTOR_ONE;
    bd.DestBlend                                     = BLEND_FACTOR_INV_SRC_ALPHA;
    bd.SrcBlendAlpha                                 = BLEND_FACTOR_ONE;
    bd.DestBlendAlpha                                = BLEND_FACTOR_INV_SRC_ALPHA;
    ci.pPS                                           = rtPs;
    Device->CreateGraphicsPipelineState(ci, &TextRtPso);
    if (!TextRtPso)
        return false;

    // 1x1 empty shadow: bound as g_Shadow wherever a layer has no GPU shadow
    {
        TextureDesc sd;
        sd.Name      = "Sparky text shadow (empty)";
        sd.Type      = RESOURCE_DIM_TEX_2D;
        sd.Width     = 1;
        sd.Height    = 1;
        sd.MipLevels = 1;
        sd.Format    = TEX_FORMAT_R16_FLOAT;
        sd.BindFlags = BIND_SHADER_RESOURCE;
        sd.Usage     = USAGE_DEFAULT;
        Uint32             zero[4] = {0, 0, 0, 0};
        TextureSubResData  sub;
        sub.pData  = zero;
        sub.Stride = 16;
        TextureData init;
        init.pSubResources    = &sub;
        init.NumSubresources  = 1;
        Device->CreateTexture(sd, &init, &TsDummy);
        if (!TsDummy)
            return false;
    }

    ITextureView* atlasSrv = TextAtlasTex->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE);
    ITextureView* shadowSrv = TsDummy->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE);
    auto bindSrb = [&](IPipelineState* pso, RefCntAutoPtr<IShaderResourceBinding>& srb) {
        pso->CreateShaderResourceBinding(&srb, true);
        if (!srb)
            return false;
        if (IShaderResourceVariable* v = srb->GetVariableByName(SHADER_TYPE_PIXEL, "g_Atlas"))
            v->Set(atlasSrv);
        if (IShaderResourceVariable* v = srb->GetVariableByName(SHADER_TYPE_PIXEL, "g_Shadow"))
            v->Set(shadowSrv);
        if (IShaderResourceVariable* v = srb->GetVariableByName(SHADER_TYPE_VERTEX, "TextConstants"))
            v->Set(TextCb);
        if (IShaderResourceVariable* v = srb->GetVariableByName(SHADER_TYPE_PIXEL, "TextConstants"))
            v->Set(TextCb);
        return true;
    };
    return bindSrb(TextPso, TextSrb) && bindSrb(TextRtPso, TextRtSrb);
}
