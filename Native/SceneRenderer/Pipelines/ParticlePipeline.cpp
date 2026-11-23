// Pipelines/ParticlePipeline.cpp: the GPU particle pass (SR_AddParticles). Instanced camera facing billboards with a procedural puff, depth tested against the 3D scene, never writing depth.
// Pipelines are built at startup (optional: SR_ParticlesSupported says whether they exist); the per frame work (sorting, upload, draw) is here too.
#include "Internal/RendererContext.h"
#include "Shaders/ParticleShaders.h"
#include "Shaders/SparkyFront.gen.h"   // Stage 09: the front helpers the picture emitter shares with the dissolvefront effect

bool SRRenderer::CreateParticlePipelines()
{
    BufferDesc cbd;
    cbd.Name           = "Sparky particle constants";
    cbd.Size           = sizeof(ParticleConsts);
    cbd.Usage          = USAGE_DYNAMIC;
    cbd.BindFlags      = BIND_UNIFORM_BUFFER;
    cbd.CPUAccessFlags = CPU_ACCESS_WRITE;
    Device->CreateBuffer(cbd, nullptr, &ParticleCb);
    if (!ParticleCb)
        return false;

    ShaderCreateInfo sci;
    sci.SourceLanguage = SHADER_SOURCE_LANGUAGE_HLSL;
    sci.CompileFlags   = SHADER_COMPILE_FLAG_PACK_MATRIX_ROW_MAJOR;
    sci.EntryPoint     = "main";

    RefCntAutoPtr<IShader> vs, ps;
    sci.Desc.ShaderType = SHADER_TYPE_VERTEX;
    sci.Desc.Name       = "Sparky particle VS";
    sci.Source          = kParticleVS;
    SparkyCreateShader(Device, sci, &vs);
    sci.Desc.ShaderType = SHADER_TYPE_PIXEL;
    sci.Desc.Name       = "Sparky particle PS";
    sci.Source          = kParticlePS;
    SparkyCreateShader(Device, sci, &ps);
    if (!vs || !ps)
        return false;

    // One 64 byte instance (ParticleInstance) = four float4 attributes, stepped per instance
    LayoutElement layout[4];
    for (Uint32 k = 0; k < 4; ++k)
    {
        layout[k].InputIndex          = k;
        layout[k].BufferSlot          = 0;
        layout[k].NumComponents       = 4;
        layout[k].ValueType           = VT_FLOAT32;
        layout[k].IsNormalized        = False;
        layout[k].RelativeOffset      = k * 16;
        layout[k].Stride              = (Uint32)sizeof(ParticleInstance);
        layout[k].Frequency           = INPUT_ELEMENT_FREQUENCY_PER_INSTANCE;
        layout[k].InstanceDataStepRate = 1;
    }

    const SwapChainDesc& sc = Swap->GetDesc();
    for (int variant = 0; variant < 2; ++variant)
    {
        const bool additive = variant == 1;

        GraphicsPipelineStateCreateInfo ci;
        ci.PSODesc.Name         = additive ? "Sparky particle PSO (additive)" : "Sparky particle PSO";
        ci.PSODesc.PipelineType = PIPELINE_TYPE_GRAPHICS;

        ci.GraphicsPipeline.NumRenderTargets             = 1;
        ci.GraphicsPipeline.RTVFormats[0]                = sc.ColorBufferFormat;
        ci.GraphicsPipeline.DSVFormat                    = TEX_FORMAT_D32_FLOAT;
        ci.GraphicsPipeline.SmplDesc.Count               = (Uint8)SampleCount;
        ci.GraphicsPipeline.PrimitiveTopology            = PRIMITIVE_TOPOLOGY_TRIANGLE_LIST;
        ci.GraphicsPipeline.RasterizerDesc.CullMode      = CULL_MODE_NONE;
        ci.GraphicsPipeline.RasterizerDesc.ScissorEnable = True;
        ci.GraphicsPipeline.DepthStencilDesc.DepthEnable      = True;   // hidden behind meshes / 3D pictures ...
        ci.GraphicsPipeline.DepthStencilDesc.DepthWriteEnable = False;  // ... but see through: never occludes anything itself
        ci.GraphicsPipeline.DepthStencilDesc.DepthFunc        = COMPARISON_FUNC_LESS_EQUAL;

        RenderTargetBlendDesc& bd = ci.GraphicsPipeline.BlendDesc.RenderTargets[0];
        bd.BlendEnable    = True;
        bd.SrcBlend       = BLEND_FACTOR_SRC_ALPHA;
        bd.DestBlend      = additive ? BLEND_FACTOR_ONE : BLEND_FACTOR_INV_SRC_ALPHA;
        bd.BlendOp        = BLEND_OPERATION_ADD;
        bd.SrcBlendAlpha  = BLEND_FACTOR_ONE;
        bd.DestBlendAlpha = BLEND_FACTOR_INV_SRC_ALPHA;
        bd.BlendOpAlpha   = BLEND_OPERATION_ADD;

        ci.GraphicsPipeline.InputLayout.LayoutElements = layout;
        ci.GraphicsPipeline.InputLayout.NumElements    = 4;
        ci.pVS = vs;
        ci.pPS = ps;
        ci.PSODesc.ResourceLayout.DefaultVariableType = SHADER_RESOURCE_VARIABLE_TYPE_MUTABLE;

        Device->CreateGraphicsPipelineState(ci, &ParticlePso[variant]);
        if (!ParticlePso[variant])
            return false;
        ParticlePso[variant]->CreateShaderResourceBinding(&ParticleSrb[variant], true);
        if (!ParticleSrb[variant])
            return false;
        if (IShaderResourceVariable* v = ParticleSrb[variant]->GetVariableByName(SHADER_TYPE_VERTEX, "ParticleConstants"))
            v->Set(ParticleCb);
        if (IShaderResourceVariable* v = ParticleSrb[variant]->GetVariableByName(SHADER_TYPE_PIXEL, "ParticleConstants"))
            v->Set(ParticleCb);
    }
    return true;
}

namespace
{
// The world direction of the screen's +x / +y: the first two columns of the camera matrix (row vectors: clip.x = dot(p, column 0) + ...), normalized. Holds for the canvas camera
// (orthographic or perspective on +Z) and for the scene view's look at / perspective matrix (no roll skew).
void CameraAxes(const Mat4& cam, float right[3], float up[3])
{
    const float rx = cam.m[0], ry = cam.m[4], rz = cam.m[8];
    const float ux = cam.m[1], uy = cam.m[5], uz = cam.m[9];
    float       rl = std::sqrt(rx * rx + ry * ry + rz * rz);
    float       ul = std::sqrt(ux * ux + uy * uy + uz * uz);
    if (!(rl > 1e-12f))
        rl = 1.f;
    if (!(ul > 1e-12f))
        ul = 1.f;
    right[0] = rx / rl;
    right[1] = ry / rl;
    right[2] = rz / rl;
    up[0]    = ux / ul;
    up[1]    = uy / ul;
    up[2]    = uz / ul;
}
} // namespace

// Sorts every queued cloud far to near for `camera` (alpha blended puffs must go back to front) and uploads them to the instance buffer. Call once per canvas pass before the draws.
// The buffer is USAGE_DYNAMIC: its contents are only valid for the draws that follow the upload, so it is written on EVERY pass (SR_Redraw draws the queue again with a moved camera).
void SRRenderer::PrepareParticles(const Mat4& camera)
{
    if (!ParticlesReady || FrameParticles.empty())
        return;

    const Uint32 need = (Uint32)FrameParticles.size();
    if (!ParticleVb || ParticleVbCapacity < need)
    {
        Uint32 cap = std::max<Uint32>(2048u, ParticleVbCapacity);
        while (cap < need)
            cap *= 2;
        BufferDesc bd;
        bd.Name           = "Sparky particle instances";
        bd.Size           = (Uint64)cap * sizeof(ParticleInstance);
        bd.Usage          = USAGE_DYNAMIC;
        bd.BindFlags      = BIND_VERTEX_BUFFER;
        bd.CPUAccessFlags = CPU_ACCESS_WRITE;
        ParticleVb.Release();
        Device->CreateBuffer(bd, nullptr, &ParticleVb);
        ParticleVbCapacity = ParticleVb ? cap : 0;
    }
    if (!ParticleVb)
        return;

    SortedParticles = FrameParticles;
    std::vector<std::pair<float, Uint32>> keys;
    for (const DrawCmd& d : Draws)
    {
        if (!d.IsParticles || d.EmitIndex >= 0 || d.PartCount < 2 || (size_t)d.PartFirst + d.PartCount > SortedParticles.size())
            continue;

        keys.clear();
        keys.reserve(d.PartCount);
        for (Uint32 k = 0; k < d.PartCount; ++k)
        {
            const ParticleInstance& p = FrameParticles[d.PartFirst + k];
            const float x = p.PosRadius[0], y = p.PosRadius[1], z = p.PosRadius[2];
            const float cz = x * camera.m[2] + y * camera.m[6] + z * camera.m[10] + camera.m[14];
            const float cw = x * camera.m[3] + y * camera.m[7] + z * camera.m[11] + camera.m[15];
            keys.emplace_back(std::fabs(cw) > 1e-6f ? cz / cw : cz, k); // clip depth: bigger = farther
        }
        std::stable_sort(keys.begin(), keys.end(), [](const std::pair<float, Uint32>& a, const std::pair<float, Uint32>& b) { return a.first > b.first; });
        for (Uint32 k = 0; k < d.PartCount; ++k)
            SortedParticles[d.PartFirst + k] = FrameParticles[d.PartFirst + keys[k].second];
    }

    MapHelper<ParticleInstance> map(Ctx, ParticleVb, MAP_WRITE, MAP_FLAG_DISCARD);
    std::memcpy(map.operator->(), SortedParticles.data(), (size_t)need * sizeof(ParticleInstance));
}

// One cloud, already sorted and uploaded by PrepareParticles. Leaves the particle pipeline bound (the caller forgets its own bound pipeline).
void SRRenderer::DrawParticleCloud(const DrawCmd& d, const Mat4& camera)
{
    if (d.EmitIndex >= 0)
    {
        DrawEmitter(d, camera);
        return;
    }
    if (!ParticlesReady || !ParticleVb || !ParticleCb || d.PartCount == 0)
        return;
    const int variant = d.PartAdditive ? 1 : 0;
    if (!ParticlePso[variant] || !ParticleSrb[variant])
        return;

    Ctx->SetPipelineState(ParticlePso[variant]);
    {
        MapHelper<ParticleConsts> cb(Ctx, ParticleCb, MAP_WRITE, MAP_FLAG_DISCARD);
        std::memcpy(cb->Camera, camera.m, sizeof(cb->Camera));
        float right[3], up[3];
        CameraAxes(camera, right, up);
        cb->Right[0] = right[0]; cb->Right[1] = right[1]; cb->Right[2] = right[2]; cb->Right[3] = 0.f;
        cb->Up[0]    = up[0];    cb->Up[1]    = up[1];    cb->Up[2]    = up[2];    cb->Up[3]    = 0.f;
        cb->Params[0] = d.PartExponent;
        cb->Params[1] = d.PartWisp;
        cb->Params[2] = d.Opacity;
        cb->Params[3] = d.PartAdditive ? 1.f : 0.f;
        cb->Params2[0] = cb->Params2[1] = cb->Params2[2] = cb->Params2[3] = 0.f;
    }
    Ctx->CommitShaderResources(ParticleSrb[variant], RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
    IBuffer* vbs[]  = {ParticleVb};
    Uint64   offs[] = {0};
    Ctx->SetVertexBuffers(0, 1, vbs, offs, RESOURCE_STATE_TRANSITION_MODE_TRANSITION, SET_VERTEX_BUFFERS_FLAG_RESET);

    DrawAttribs da;
    da.NumVertices          = 6;
    da.NumInstances         = d.PartCount;
    da.FirstInstanceLocation = d.PartFirst;
    Ctx->Draw(da);
}

// ---------------------------------------------------------------- GPU driven emitters (SR_AddEmitter)

// Same pipeline state as the cloud pass, but with no vertex buffer and no input layout: the vertex shader (kEmitterVS) makes particle (First + SV_InstanceID) itself.
bool SRRenderer::CreateEmitterPipelines()
{
    BufferDesc cbd;
    cbd.Name           = "Sparky emitter constants";
    cbd.Size           = sizeof(SREmitter);
    cbd.Usage          = USAGE_DYNAMIC;
    cbd.BindFlags      = BIND_UNIFORM_BUFFER;
    cbd.CPUAccessFlags = CPU_ACCESS_WRITE;
    Device->CreateBuffer(cbd, nullptr, &EmitterCb);
    if (!EmitterCb || !ParticleCb)
        return false;

    ShaderCreateInfo sci;
    sci.SourceLanguage = SHADER_SOURCE_LANGUAGE_HLSL;
    sci.CompileFlags   = SHADER_COMPILE_FLAG_PACK_MATRIX_ROW_MAJOR;
    sci.EntryPoint     = "main";

    RefCntAutoPtr<IShader> vs, ps;
    sci.Desc.ShaderType = SHADER_TYPE_VERTEX;
    sci.Desc.Name       = "Sparky emitter VS";
    sci.Source          = kEmitterVS;
    SparkyCreateShader(Device, sci, &vs);
    sci.Desc.ShaderType = SHADER_TYPE_PIXEL;
    sci.Desc.Name       = "Sparky emitter PS";
    sci.Source          = kParticlePS;
    SparkyCreateShader(Device, sci, &ps);
    if (!vs || !ps)
        return false;

    const SwapChainDesc& sc = Swap->GetDesc();
    for (int variant = 0; variant < 2; ++variant)
    {
        const bool additive = variant == 1;

        GraphicsPipelineStateCreateInfo ci;
        ci.PSODesc.Name         = additive ? "Sparky emitter PSO (additive)" : "Sparky emitter PSO";
        ci.PSODesc.PipelineType = PIPELINE_TYPE_GRAPHICS;

        ci.GraphicsPipeline.NumRenderTargets             = 1;
        ci.GraphicsPipeline.RTVFormats[0]                = sc.ColorBufferFormat;
        ci.GraphicsPipeline.DSVFormat                    = TEX_FORMAT_D32_FLOAT;
        ci.GraphicsPipeline.SmplDesc.Count               = (Uint8)SampleCount;
        ci.GraphicsPipeline.PrimitiveTopology            = PRIMITIVE_TOPOLOGY_TRIANGLE_LIST;
        ci.GraphicsPipeline.RasterizerDesc.CullMode      = CULL_MODE_NONE;
        ci.GraphicsPipeline.RasterizerDesc.ScissorEnable = True;
        ci.GraphicsPipeline.DepthStencilDesc.DepthEnable      = True;
        ci.GraphicsPipeline.DepthStencilDesc.DepthWriteEnable = False;
        ci.GraphicsPipeline.DepthStencilDesc.DepthFunc        = COMPARISON_FUNC_LESS_EQUAL;

        RenderTargetBlendDesc& bd = ci.GraphicsPipeline.BlendDesc.RenderTargets[0];
        bd.BlendEnable    = True;
        bd.SrcBlend       = BLEND_FACTOR_SRC_ALPHA;
        bd.DestBlend      = additive ? BLEND_FACTOR_ONE : BLEND_FACTOR_INV_SRC_ALPHA;
        bd.BlendOp        = BLEND_OPERATION_ADD;
        bd.SrcBlendAlpha  = BLEND_FACTOR_ONE;
        bd.DestBlendAlpha = BLEND_FACTOR_INV_SRC_ALPHA;
        bd.BlendOpAlpha   = BLEND_OPERATION_ADD;

        ci.GraphicsPipeline.InputLayout.NumElements = 0;
        ci.pVS = vs;
        ci.pPS = ps;
        ci.PSODesc.ResourceLayout.DefaultVariableType = SHADER_RESOURCE_VARIABLE_TYPE_MUTABLE;

        Device->CreateGraphicsPipelineState(ci, &EmitterPso[variant]);
        if (!EmitterPso[variant])
            return false;
        EmitterPso[variant]->CreateShaderResourceBinding(&EmitterSrb[variant], true);
        if (!EmitterSrb[variant])
            return false;
        if (IShaderResourceVariable* v = EmitterSrb[variant]->GetVariableByName(SHADER_TYPE_VERTEX, "ParticleConstants"))
            v->Set(ParticleCb);
        if (IShaderResourceVariable* v = EmitterSrb[variant]->GetVariableByName(SHADER_TYPE_PIXEL, "ParticleConstants"))
            v->Set(ParticleCb);
        if (IShaderResourceVariable* v = EmitterSrb[variant]->GetVariableByName(SHADER_TYPE_VERTEX, "EmitterConstants"))
            v->Set(EmitterCb);
    }
    return true;
}

// One GPU driven emitter: two small constant buffers and one instanced draw, nothing else. Leaves the emitter pipeline bound (the caller forgets its own bound pipeline).
void SRRenderer::DrawEmitter(const DrawCmd& d, const Mat4& camera)
{
    if (!ParticlesReady || !EmittersReady || !ParticleCb || !EmitterCb || d.PartCount == 0 || (size_t)d.EmitIndex >= FrameEmitters.size())
        return;
    const int variant = d.PartAdditive ? 1 : 0;
    if (!EmitterPso[variant] || !EmitterSrb[variant])
        return;

    // Stage 09: shape 8 = born from a picture. With the picture bound it has its own pipeline; without it (older host path, kill switch, the picture could not be bound) it is drawn as a BOX over the picture's rectangle
    SREmitter        emitter = FrameEmitters[(size_t)d.EmitIndex];
    const bool       isPic   = emitter.Idx[3] == 8u;
    const bool       usePic  = isPic && EmitterPicReady && d.PicIndex >= 0 && (size_t)d.PicIndex < FramePictures.size() && d.PicColor && EmitterPicPso[variant] && EmitterPicSrb[variant] && EmitterPicCb;
    if (isPic && !usePic)
        emitter.Idx[3] = 3u;

    IPipelineState*              pso = usePic ? EmitterPicPso[variant].RawPtr() : EmitterPso[variant].RawPtr();
    IShaderResourceBinding*      srb = usePic ? EmitterPicSrb[variant].RawPtr() : EmitterSrb[variant].RawPtr();
    if (usePic)
    {
        SREmitterPicture pic = FramePictures[(size_t)d.PicIndex];
        const TextureDesc& cd = d.PicColor->GetDesc();
        pic.Size[0] = (float)cd.Width;
        pic.Size[1] = (float)cd.Height;
        if (!(pic.Size[2] > 0.f))
            pic.Size[2] = cd.Height > 0 ? (float)cd.Width / (float)cd.Height : 1.f;
        {
            MapHelper<SREmitterPicture> pcb(Ctx, EmitterPicCb, MAP_WRITE, MAP_FLAG_DISCARD);
            *pcb = pic;
        }
        auto setVs = [&](const char* name, ITexture* t) {
            if (IShaderResourceVariable* v = srb->GetVariableByName(SHADER_TYPE_VERTEX, name))
                v->Set((t ? t : Dummy.RawPtr())->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE));
        };
        setVs("g_PicColor", d.PicColor);
        setVs("g_PicDepth", (pic.AxisU[3] >= 0.f && (((unsigned)(pic.AxisU[3] + 0.5f)) & 4u)) ? d.AuxDepth : nullptr);
        setVs("g_PicMatte", (((unsigned)(pic.AxisU[3] + 0.5f)) & 8u) ? d.AuxMatte : nullptr);
    }

    Ctx->SetPipelineState(pso);
    {
        MapHelper<ParticleConsts> cb(Ctx, ParticleCb, MAP_WRITE, MAP_FLAG_DISCARD);
        std::memcpy(cb->Camera, camera.m, sizeof(cb->Camera));
        float right[3], up[3];
        CameraAxes(camera, right, up);
        cb->Right[0] = right[0]; cb->Right[1] = right[1]; cb->Right[2] = right[2]; cb->Right[3] = 0.f;
        cb->Up[0]    = up[0];    cb->Up[1]    = up[1];    cb->Up[2]    = up[2];    cb->Up[3]    = 0.f;
        cb->Params[0] = d.PartExponent;
        cb->Params[1] = d.PartWisp;
        cb->Params[2] = d.Opacity;
        cb->Params[3] = d.PartAdditive ? 1.f : 0.f;
        cb->Params2[0] = cb->Params2[1] = cb->Params2[2] = cb->Params2[3] = 0.f;
    }
    {
        MapHelper<SREmitter> cb(Ctx, EmitterCb, MAP_WRITE, MAP_FLAG_DISCARD);
        *cb = emitter;
    }
    Ctx->CommitShaderResources(srb, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);

    DrawAttribs da;
    da.NumVertices   = 6;
    da.NumInstances  = d.PartCount;
    Ctx->Draw(da);

    if (usePic) // the pictures are decoder pictures of THIS frame: never leave them referenced by the binding
    {
        for (const char* name : {"g_PicColor", "g_PicDepth", "g_PicMatte"})
            if (IShaderResourceVariable* v = srb->GetVariableByName(SHADER_TYPE_VERTEX, name))
                v->Set(Dummy->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE));
    }
}

// ---------------------------------------------------------------- Stage 09: PICTURE emitters (shape 8, SR_SetLastEmitterPicture)

// The classic emitter's pipeline state with a vertex shader of kSparkyFront + kEmitterVS (its `main` renamed MainClassic, never called) + kEmitterPictureVSAdd (the new `main`). The three picture textures are DYNAMIC
// variables of the vertex stage: DrawEmitter binds the frame's pictures just before CommitShaderResources and puts the 1x1 placeholder back after Draw (a decoder picture must not stay referenced).
bool SRRenderer::CreateEmitterPicturePipelines()
{
    BufferDesc cbd;
    cbd.Name           = "Sparky picture emitter constants";
    cbd.Size           = sizeof(SREmitterPicture);
    cbd.Usage          = USAGE_DYNAMIC;
    cbd.BindFlags      = BIND_UNIFORM_BUFFER;
    cbd.CPUAccessFlags = CPU_ACCESS_WRITE;
    Device->CreateBuffer(cbd, nullptr, &EmitterPicCb);
    if (!EmitterPicCb || !EmitterCb || !ParticleCb || !Dummy)
        return false;

    std::string vsText = kEmitterVS;
    const size_t at = vsText.find("void main(");
    if (at == std::string::npos)
        return false;
    vsText.replace(at, 10, "void MainClassic(");
    vsText = std::string(kSparkyFront) + "\n" + vsText + kEmitterPictureVSAdd;

    ShaderCreateInfo sci;
    sci.SourceLanguage = SHADER_SOURCE_LANGUAGE_HLSL;
    sci.CompileFlags   = SHADER_COMPILE_FLAG_PACK_MATRIX_ROW_MAJOR;
    sci.EntryPoint     = "main";

    RefCntAutoPtr<IShader> vs, ps;
    sci.Desc.ShaderType = SHADER_TYPE_VERTEX;
    sci.Desc.Name       = "Sparky picture emitter VS";
    sci.Source          = vsText.c_str();
    SparkyCreateShader(Device, sci, &vs);
    sci.Desc.ShaderType = SHADER_TYPE_PIXEL;
    sci.Desc.Name       = "Sparky picture emitter PS";
    sci.Source          = kParticlePS;
    SparkyCreateShader(Device, sci, &ps);
    if (!vs || !ps)
        return false;

    const SwapChainDesc& sc = Swap->GetDesc();
    static const ShaderResourceVariableDesc vars[] = {
        {SHADER_TYPE_VERTEX, "g_PicColor", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC},
        {SHADER_TYPE_VERTEX, "g_PicDepth", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC},
        {SHADER_TYPE_VERTEX, "g_PicMatte", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC},
    };
    for (int variant = 0; variant < 2; ++variant)
    {
        const bool additive = variant == 1;

        GraphicsPipelineStateCreateInfo ci;
        ci.PSODesc.Name         = additive ? "Sparky picture emitter PSO (additive)" : "Sparky picture emitter PSO";
        ci.PSODesc.PipelineType = PIPELINE_TYPE_GRAPHICS;

        ci.GraphicsPipeline.NumRenderTargets             = 1;
        ci.GraphicsPipeline.RTVFormats[0]                = sc.ColorBufferFormat;
        ci.GraphicsPipeline.DSVFormat                    = TEX_FORMAT_D32_FLOAT;
        ci.GraphicsPipeline.SmplDesc.Count               = (Uint8)SampleCount;
        ci.GraphicsPipeline.PrimitiveTopology            = PRIMITIVE_TOPOLOGY_TRIANGLE_LIST;
        ci.GraphicsPipeline.RasterizerDesc.CullMode      = CULL_MODE_NONE;
        ci.GraphicsPipeline.RasterizerDesc.ScissorEnable = True;
        ci.GraphicsPipeline.DepthStencilDesc.DepthEnable      = True;
        ci.GraphicsPipeline.DepthStencilDesc.DepthWriteEnable = False;
        ci.GraphicsPipeline.DepthStencilDesc.DepthFunc        = COMPARISON_FUNC_LESS_EQUAL;

        RenderTargetBlendDesc& bd = ci.GraphicsPipeline.BlendDesc.RenderTargets[0];
        bd.BlendEnable    = True;
        bd.SrcBlend       = BLEND_FACTOR_SRC_ALPHA;
        bd.DestBlend      = additive ? BLEND_FACTOR_ONE : BLEND_FACTOR_INV_SRC_ALPHA;
        bd.BlendOp        = BLEND_OPERATION_ADD;
        bd.SrcBlendAlpha  = BLEND_FACTOR_ONE;
        bd.DestBlendAlpha = BLEND_FACTOR_INV_SRC_ALPHA;
        bd.BlendOpAlpha   = BLEND_OPERATION_ADD;

        ci.GraphicsPipeline.InputLayout.NumElements = 0;
        ci.pVS = vs;
        ci.pPS = ps;
        ci.PSODesc.ResourceLayout.DefaultVariableType = SHADER_RESOURCE_VARIABLE_TYPE_MUTABLE;
        ci.PSODesc.ResourceLayout.Variables           = vars;
        ci.PSODesc.ResourceLayout.NumVariables        = (Uint32)(sizeof(vars) / sizeof(vars[0]));

        Device->CreateGraphicsPipelineState(ci, &EmitterPicPso[variant]);
        if (!EmitterPicPso[variant])
            return false;
        EmitterPicPso[variant]->CreateShaderResourceBinding(&EmitterPicSrb[variant], true);
        if (!EmitterPicSrb[variant])
            return false;
        for (const char* name : {"ParticleConstants"})
        {
            if (IShaderResourceVariable* v = EmitterPicSrb[variant]->GetVariableByName(SHADER_TYPE_VERTEX, name))
                v->Set(ParticleCb);
            if (IShaderResourceVariable* v = EmitterPicSrb[variant]->GetVariableByName(SHADER_TYPE_PIXEL, name))
                v->Set(ParticleCb);
        }
        if (IShaderResourceVariable* v = EmitterPicSrb[variant]->GetVariableByName(SHADER_TYPE_VERTEX, "EmitterConstants"))
            v->Set(EmitterCb);
        if (IShaderResourceVariable* v = EmitterPicSrb[variant]->GetVariableByName(SHADER_TYPE_VERTEX, "PictureConstants"))
            v->Set(EmitterPicCb);
        for (const char* name : {"g_PicColor", "g_PicDepth", "g_PicMatte"})
            if (IShaderResourceVariable* v = EmitterPicSrb[variant]->GetVariableByName(SHADER_TYPE_VERTEX, name))
                v->Set(Dummy->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE));
    }
    return true;
}
