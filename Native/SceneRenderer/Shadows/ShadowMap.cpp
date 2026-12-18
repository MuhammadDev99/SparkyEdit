// Shadows/ShadowMap.cpp: Normal (non-raytraced) cascaded directional shadow map for the Sun.
// Works on D3D12, D3D11, and Vulkan without DXR 1.1 (GTX 10-series, RX 580, and as an optional SunShadowType).
#include "Internal/RendererContext.h"
#include "Shaders/MeshShaders.h"

namespace
{

inline void TransformPoint(const Mat4& m, float x, float y, float z, float out[3])
{
    out[0] = x * m.m[0] + y * m.m[4] + z * m.m[8]  + m.m[12];
    out[1] = x * m.m[1] + y * m.m[5] + z * m.m[9]  + m.m[13];
    out[2] = x * m.m[2] + y * m.m[6] + z * m.m[10] + m.m[14];
}

inline void ExpandAabbByMesh(const MeshData& md, const Mat4& model, float sMin[3], float sMax[3])
{
    const float bMin[3] = {md.HasBounds ? md.BoundMin[0] : -1.f, md.HasBounds ? md.BoundMin[1] : -1.f, md.HasBounds ? md.BoundMin[2] : -1.f};
    const float bMax[3] = {md.HasBounds ? md.BoundMax[0] : 1.f, md.HasBounds ? md.BoundMax[1] : 1.f, md.HasBounds ? md.BoundMax[2] : 1.f};
    for (int i = 0; i < 8; ++i)
    {
        float p[3];
        TransformPoint(model, (i & 1) ? bMax[0] : bMin[0], (i & 2) ? bMax[1] : bMin[1], (i & 4) ? bMax[2] : bMin[2], p);
        for (int a = 0; a < 3; ++a)
        {
            sMin[a] = std::min(sMin[a], p[a]);
            sMax[a] = std::max(sMax[a], p[a]);
        }
    }
}

inline Mat4 OrthoZeroToOneRH(float halfExtent, float nearZ, float farZ)
{
    Mat4 p{};
    p.m[0]  = 1.f / halfExtent;
    p.m[5]  = 1.f / halfExtent;
    p.m[10] = -1.f / (farZ - nearZ);
    p.m[14] = -nearZ / (farZ - nearZ);
    p.m[15] = 1.f;
    return p;
}

} // namespace

bool SRRenderer::EnsureSunShadowMap(int size)
{
    if (!Device || !Ctx)
        return false;

    if (!SunSmDummy || !SunSmDummySrv)
    {
        TextureDesc td;
        td.Name      = "Sparky Sun ShadowMap Dummy";
        td.Type      = RESOURCE_DIM_TEX_2D_ARRAY;
        td.Width     = 1;
        td.Height    = 1;
        td.ArraySize = kSunCascadeCount;
        td.MipLevels = 1;
        td.Format    = TEX_FORMAT_D32_FLOAT;
        td.BindFlags = BIND_DEPTH_STENCIL | BIND_SHADER_RESOURCE;
        td.Usage     = USAGE_DEFAULT;
        Device->CreateTexture(td, nullptr, &SunSmDummy);
        if (SunSmDummy)
        {
            TextureViewDesc svd;
            svd.ViewType        = TEXTURE_VIEW_SHADER_RESOURCE;
            svd.TextureDim      = RESOURCE_DIM_TEX_2D_ARRAY;
            svd.FirstArraySlice = 0;
            svd.NumArraySlices  = kSunCascadeCount;
            SunSmDummy->CreateView(svd, &SunSmDummySrv);

            for (int c = 0; c < kSunCascadeCount; ++c)
            {
                TextureViewDesc dvd;
                dvd.ViewType        = TEXTURE_VIEW_DEPTH_STENCIL;
                dvd.TextureDim      = RESOURCE_DIM_TEX_2D_ARRAY;
                dvd.FirstArraySlice = (Uint32)c;
                dvd.NumArraySlices  = 1;
                RefCntAutoPtr<ITextureView> dsv;
                SunSmDummy->CreateView(dvd, &dsv);
                if (dsv)
                {
                    ITextureView* dsvPtr = dsv.RawPtr();
                    Ctx->SetRenderTargets(0, nullptr, dsvPtr, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
                    Ctx->ClearDepthStencil(dsvPtr, CLEAR_DEPTH_FLAG, 1.f, 0, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
                }
            }
        }
    }

    if (size <= 0)
        return SunSmDummySrv != nullptr;

    if (SunSmTex && SunSmSize == size && SunSmSrv)
        return true;

    SunSmTex.Release();
    SunSmSrv.Release();
    for (int c = 0; c < kSunCascadeCount; ++c)
        SunSmDsv[c].Release();
    SunSmSize = 0;

    TextureDesc td;
    td.Name      = "Sparky Sun ShadowMap";
    td.Type      = RESOURCE_DIM_TEX_2D_ARRAY;
    td.Width     = (Uint32)size;
    td.Height    = (Uint32)size;
    td.ArraySize = kSunCascadeCount;
    td.MipLevels = 1;
    td.Format    = TEX_FORMAT_D32_FLOAT;
    td.BindFlags = BIND_DEPTH_STENCIL | BIND_SHADER_RESOURCE;
    td.Usage     = USAGE_DEFAULT;
    Device->CreateTexture(td, nullptr, &SunSmTex);
    if (!SunSmTex)
        return false;

    for (int c = 0; c < kSunCascadeCount; ++c)
    {
        TextureViewDesc dvd;
        dvd.ViewType        = TEXTURE_VIEW_DEPTH_STENCIL;
        dvd.TextureDim      = RESOURCE_DIM_TEX_2D_ARRAY;
        dvd.FirstArraySlice = (Uint32)c;
        dvd.NumArraySlices  = 1;
        SunSmTex->CreateView(dvd, &SunSmDsv[c]);
        if (!SunSmDsv[c])
            return false;
    }

    TextureViewDesc svd;
    svd.ViewType        = TEXTURE_VIEW_SHADER_RESOURCE;
    svd.TextureDim      = RESOURCE_DIM_TEX_2D_ARRAY;
    svd.FirstArraySlice = 0;
    svd.NumArraySlices  = kSunCascadeCount;
    SunSmTex->CreateView(svd, &SunSmSrv);
    if (!SunSmSrv)
        return false;

    SunSmSize = size;
    return true;
}

bool SRRenderer::CreateShadowMapPipelines()
{
    if (SmPipelinesTried)
        return SmPipelinesOk;
    SmPipelinesTried = true;

    if (!Device || !MeshCb)
        return false;

    ShaderCreateInfo sci;
    sci.SourceLanguage = SHADER_SOURCE_LANGUAGE_HLSL;
    sci.CompileFlags   = SHADER_COMPILE_FLAG_PACK_MATRIX_ROW_MAJOR;
    sci.EntryPoint     = "main";

    GraphicsPipelineStateCreateInfo ci;
    ci.PSODesc.PipelineType                              = PIPELINE_TYPE_GRAPHICS;
    ci.GraphicsPipeline.NumRenderTargets                 = 0;
    ci.GraphicsPipeline.DSVFormat                        = TEX_FORMAT_D32_FLOAT;
    ci.GraphicsPipeline.SmplDesc.Count                   = 1;
    ci.GraphicsPipeline.PrimitiveTopology                = PRIMITIVE_TOPOLOGY_TRIANGLE_LIST;
    ci.GraphicsPipeline.RasterizerDesc.CullMode          = CULL_MODE_NONE;
    ci.GraphicsPipeline.RasterizerDesc.ScissorEnable     = True;
    ci.GraphicsPipeline.RasterizerDesc.DepthBias         = 0;
    ci.GraphicsPipeline.RasterizerDesc.SlopeScaledDepthBias = 1.5f;
    ci.GraphicsPipeline.RasterizerDesc.DepthBiasClamp    = 0.01f;
    ci.GraphicsPipeline.DepthStencilDesc.DepthEnable     = True;
    ci.GraphicsPipeline.DepthStencilDesc.DepthWriteEnable = True;
    ci.GraphicsPipeline.DepthStencilDesc.DepthFunc       = COMPARISON_FUNC_LESS_EQUAL;
    ci.PSODesc.ResourceLayout.DefaultVariableType        = SHADER_RESOURCE_VARIABLE_TYPE_MUTABLE;

    // 1. Opaque shadow caster pipeline (position-only stream, fallback to full stream)
    {
        const std::string vsPosSrc = std::string(kMeshCommon) + kMeshDepthPosCommon + kMeshDepthVS;
        ShaderCreateInfo  vsi      = sci;
        vsi.Desc.ShaderType        = SHADER_TYPE_VERTEX;
        vsi.Desc.Name              = "Sparky SM depth VS";
        vsi.Source                 = vsPosSrc.c_str();
        RefCntAutoPtr<IShader> vsPos;
        SparkyCreateShader(Device, vsi, &vsPos);

        SmMeshPosStream = false;
        if (vsPos)
        {
            LayoutElement                   posLayout[] = {LayoutElement{0, 0, 3, VT_FLOAT32, False}};
            GraphicsPipelineStateCreateInfo pci         = ci;
            pci.PSODesc.Name                                = "Sparky SM mesh PSO";
            pci.pVS                                         = vsPos;
            pci.GraphicsPipeline.InputLayout.LayoutElements = posLayout;
            pci.GraphicsPipeline.InputLayout.NumElements    = 1;
            Device->CreateGraphicsPipelineState(pci, &SmMeshPso);
            SmMeshPosStream = SmMeshPso != nullptr;
        }
        if (!SmMeshPso)
        {
            const std::string vsFullSrc = std::string(kMeshCommon) + kMeshVS;
            vsi.Desc.Name               = "Sparky SM mesh VS";
            vsi.Source                  = vsFullSrc.c_str();
            RefCntAutoPtr<IShader> vsFull;
            SparkyCreateShader(Device, vsi, &vsFull);
            if (vsFull)
            {
                LayoutElement layout[] = {
                    LayoutElement{0, 0, 3, VT_FLOAT32, False},
                    LayoutElement{1, 0, 3, VT_FLOAT32, False},
                    LayoutElement{2, 0, 2, VT_FLOAT32, False},
                };
                GraphicsPipelineStateCreateInfo pci = ci;
                pci.PSODesc.Name                                = "Sparky SM mesh PSO (full)";
                pci.pVS                                         = vsFull;
                pci.GraphicsPipeline.InputLayout.LayoutElements = layout;
                pci.GraphicsPipeline.InputLayout.NumElements    = 3;
                Device->CreateGraphicsPipelineState(pci, &SmMeshPso);
            }
        }
        if (SmMeshPso)
        {
            SmMeshPso->CreateShaderResourceBinding(&SmMeshSrb, true);
            if (IShaderResourceVariable* v = SmMeshSrb ? SmMeshSrb->GetVariableByName(SHADER_TYPE_VERTEX, "MeshConstants") : nullptr)
                v->Set(MeshCb);
            else
            {
                SmMeshSrb.Release();
                SmMeshPso.Release();
            }
        }
    }

    // 2. Cutout alpha-tested model shadow caster pipeline
    {
        const std::string vsCutSrc = std::string(kMeshCommon) + kMeshDepthPosCommon + kMeshDepthCutoutVS;
        const std::string psCutSrc = std::string("#define MODEL 1\n#define DEPTH_LITE 1\n") + kMeshCommon + kMeshSampleBase + kMeshDepthPS;
        ShaderCreateInfo  vsi      = sci;
        vsi.Desc.ShaderType        = SHADER_TYPE_VERTEX;
        vsi.Desc.Name              = "Sparky SM cutout VS";
        vsi.Source                 = vsCutSrc.c_str();
        ShaderCreateInfo psi       = sci;
        psi.Desc.ShaderType        = SHADER_TYPE_PIXEL;
        psi.Desc.Name              = "Sparky SM cutout PS";
        psi.Source                 = psCutSrc.c_str();
        RefCntAutoPtr<IShader> vsCut, psCut;
        SparkyCreateShader(Device, vsi, &vsCut);
        SparkyCreateShader(Device, psi, &psCut);
        if (vsCut && psCut)
        {
            LayoutElement cutLayout[2];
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

            SamplerDesc sd{FILTER_TYPE_ANISOTROPIC, FILTER_TYPE_ANISOTROPIC, FILTER_TYPE_ANISOTROPIC, TEXTURE_ADDRESS_WRAP, TEXTURE_ADDRESS_WRAP, TEXTURE_ADDRESS_WRAP};
            sd.MaxAnisotropy = 16;
            ImmutableSamplerDesc       samplers[] = {{SHADER_TYPE_PIXEL, "g_BaseSampler", sd}};
            ShaderResourceVariableDesc vars[]     = {{SHADER_TYPE_PIXEL, "g_BaseTex", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC}};

            GraphicsPipelineStateCreateInfo pci = ci;
            pci.PSODesc.Name                                = "Sparky SM cutout PSO";
            pci.pVS                                         = vsCut;
            pci.pPS                                         = psCut;
            pci.GraphicsPipeline.InputLayout.LayoutElements = cutLayout;
            pci.GraphicsPipeline.InputLayout.NumElements    = 2;
            pci.PSODesc.ResourceLayout.Variables            = vars;
            pci.PSODesc.ResourceLayout.NumVariables         = 1;
            pci.PSODesc.ResourceLayout.ImmutableSamplers    = samplers;
            pci.PSODesc.ResourceLayout.NumImmutableSamplers = 1;
            Device->CreateGraphicsPipelineState(pci, &SmModelCutoutPso);
            if (SmModelCutoutPso)
            {
                SmModelCutoutPso->CreateShaderResourceBinding(&SmModelCutoutSrb, true);
                bool ok = SmModelCutoutSrb != nullptr;
                if (ok)
                {
                    if (IShaderResourceVariable* v = SmModelCutoutSrb->GetVariableByName(SHADER_TYPE_VERTEX, "MeshConstants"))
                        v->Set(MeshCb);
                    else
                        ok = false;
                    if (IShaderResourceVariable* v = SmModelCutoutSrb->GetVariableByName(SHADER_TYPE_PIXEL, "MeshConstants"))
                        v->Set(MeshCb);
                    SmCutoutBaseTexVar = SmModelCutoutSrb->GetVariableByName(SHADER_TYPE_PIXEL, "g_BaseTex");
                    if (!SmCutoutBaseTexVar)
                        ok = false;
                }
                if (!ok)
                {
                    SmCutoutBaseTexVar = nullptr;
                    SmModelCutoutSrb.Release();
                    SmModelCutoutPso.Release();
                }
            }
        }
    }

    SmPipelinesOk = SmMeshPso != nullptr && SmMeshSrb != nullptr;
    if (!SmPipelinesOk)
        g_lastError.clear();
    return SmPipelinesOk;
}

void SRRenderer::RenderSunShadowMap(const Mat4& /*camera*/)
{
    SmSunLight = -1;
    if (!EnsureSunShadowMap(0))
        return;

    if (!RtSet.Enabled || RtSet.Strength <= 0.001f || RtActiveFrame || CostForce == 0 || CostForce == 1)
        return;

    int sunIdx = -1;
    const int nLights = std::min((int)Lights.size(), kMaxLights);
    for (int i = 0; i < nLights; ++i)
    {
        const SRLight& l = Lights[(size_t)i];
        if (l.RangePad[1] > 0.5f && l.VecType[3] < 0.5f)
        {
            sunIdx = i;
            break;
        }
    }
    if (sunIdx < 0)
        return;

    std::vector<const DrawCmd*> casters;
    casters.reserve(Draws.size());
    float sMin[3] = {1e30f, 1e30f, 1e30f};
    float sMax[3] = {-1e30f, -1e30f, -1e30f};
    for (const DrawCmd& d : Draws)
    {
        if (d.Mesh < 0 || d.Opacity < 0.5f || d.Unlit || IsBlendedModel(d))
            continue;
        if (d.Mesh >= 2)
        {
            const size_t k = (size_t)(d.Mesh - 2);
            if (!ModelReady || k >= ModelParts.size() || !ModelParts[k].Used)
                continue;
            ExpandAabbByMesh(ModelParts[k], d.Model, sMin, sMax);
        }
        else
        {
            ExpandAabbByMesh(Meshes[d.Mesh], d.Model, sMin, sMax);
        }
        casters.push_back(&d);
    }
    if (casters.empty() || !MeshReady || !MeshCb)
        return;

    const int res = (RtMode == 12) ? 1024 : ((RtMode == 11) ? 1536 : 2048);
    if (!EnsureSunShadowMap(res) || !CreateShadowMapPipelines())
        return;

    float sceneCenter[3] = {0.5f * (sMin[0] + sMax[0]), 0.5f * (sMin[1] + sMax[1]), 0.5f * (sMin[2] + sMax[2])};
    float dx = sMax[0] - sMin[0], dy = sMax[1] - sMin[1], dz = sMax[2] - sMin[2];
    float sceneRadius = std::max(2.f, 0.5f * std::sqrt(dx * dx + dy * dy + dz * dz));

    const float r0 = std::clamp(sceneRadius * 0.14f, 4.f, 18.f);
    const float r1 = std::clamp(sceneRadius * 0.38f, r0 * 2.5f, 75.f);
    const float r2 = std::max(sceneRadius * 1.1f, r1 * 2.f);
    const float radii[kSunCascadeCount] = {r0, r1, r2};

    float sunDir[3] = {Lights[(size_t)sunIdx].VecType[0], Lights[(size_t)sunIdx].VecType[1], Lights[(size_t)sunIdx].VecType[2]};
    const float sl  = std::sqrt(sunDir[0] * sunDir[0] + sunDir[1] * sunDir[1] + sunDir[2] * sunDir[2]);
    if (sl < 1e-6f)
        return;
    sunDir[0] /= sl; sunDir[1] /= sl; sunDir[2] /= sl;
    const float up[3] = {0.f, std::fabs(sunDir[1]) > 0.98f ? 0.f : 1.f, std::fabs(sunDir[1]) > 0.98f ? 1.f : 0.f};

    float eye[3] = {
        ViewActive ? ViewEye[0] : 0.f,
        ViewActive ? ViewEye[1] : 0.f,
        ViewActive ? ViewEye[2] : CameraDistance
    };

    for (int c = 0; c < kSunCascadeCount; ++c)
    {
        const float r          = radii[c];
        SmSplits[c]            = r;
        SmTexelWorld[c]        = (2.f * r) / (float)SunSmSize;
        float center[3]        = {
            c < 2 ? std::clamp(eye[0], sMin[0] - r * 0.5f, sMax[0] + r * 0.5f) : sceneCenter[0],
            c < 2 ? std::clamp(eye[1], sMin[1] - r * 0.5f, sMax[1] + r * 0.5f) : sceneCenter[1],
            c < 2 ? std::clamp(eye[2], sMin[2] - r * 0.5f, sMax[2] + r * 0.5f) : sceneCenter[2]
        };

        const float lightDist = sceneRadius * 2.f;
        float lightEye[3]     = {center[0] + sunDir[0] * lightDist, center[1] + sunDir[1] * lightDist, center[2] + sunDir[2] * lightDist};
        Mat4 V                = LookAt(lightEye, center, up);

        // Snap light-space XY to texel grid to reduce shadow shimmering during camera movement
        const float texel = SmTexelWorld[c];
        float cView[3];
        TransformPoint(V, center[0], center[1], center[2], cView);
        const float snapX = std::floor(cView[0] / texel) * texel - cView[0];
        const float snapY = std::floor(cView[1] / texel) * texel - cView[1];
        V.m[12] += snapX;
        V.m[13] += snapY;

        float minDist = 1e30f, maxDist = -1e30f;
        for (int i = 0; i < 8; ++i)
        {
            float vp[3];
            TransformPoint(V, (i & 1) ? sMax[0] : sMin[0], (i & 2) ? sMax[1] : sMin[1], (i & 4) ? sMax[2] : sMin[2], vp);
            const float d = -vp[2]; // LookAt looks down -Z
            minDist = std::min(minDist, d);
            maxDist = std::max(maxDist, d);
        }
        const float nearZ = std::max(0.1f, minDist - 2.f);
        const float farZ  = std::max(nearZ + 1.f, maxDist + 2.f);
        const Mat4  P     = OrthoZeroToOneRH(r, nearZ, farZ);
        SmLightVP[c]      = Mul(V, P);
    }

    for (int c = 0; c < kSunCascadeCount; ++c)
    {
        ITextureView* dsv = SunSmDsv[c].RawPtr();
        Ctx->SetRenderTargets(0, nullptr, dsv, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
        Ctx->ClearDepthStencil(dsv, CLEAR_DEPTH_FLAG, 1.f, 0, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);

        Viewport vp;
        vp.TopLeftX = 0.f;
        vp.TopLeftY = 0.f;
        vp.Width    = (float)SunSmSize;
        vp.Height   = (float)SunSmSize;
        vp.MinDepth = 0.f;
        vp.MaxDepth = 1.f;
        Ctx->SetViewports(1, &vp, (Uint32)SunSmSize, (Uint32)SunSmSize);

        Rect sc{0, 0, SunSmSize, SunSmSize};
        Ctx->SetScissorRects(1, &sc, (Uint32)SunSmSize, (Uint32)SunSmSize);

        for (const DrawCmd* dc : casters)
        {
            const DrawCmd& d = *dc;
            const bool     isModel = d.Mesh >= 2;
            const MeshData& m      = isModel ? ModelParts[(size_t)(d.Mesh - 2)] : Meshes[d.Mesh];
            if (!m.VB || !m.IB || m.IndexCount == 0)
                continue;

            const bool useCutout = isModel && m.Cutout && SmModelCutoutPso && SmModelCutoutSrb && SmCutoutBaseTexVar;
            const bool posStream = !useCutout && SmMeshPosStream && m.PosVB != nullptr;
            if (!useCutout && SmMeshPosStream && !m.PosVB)
                continue; // SmMeshPso expects PosVB

            {
                MapHelper<MeshConsts> cb(Ctx, MeshCb, MAP_WRITE, MAP_FLAG_DISCARD);
                std::memset(cb.operator->(), 0, sizeof(MeshConsts));
                std::memcpy(cb->World, d.Model.m, sizeof(cb->World));
                std::memcpy(cb->Camera, SmLightVP[c].m, sizeof(cb->Camera));
                cb->Color[3] = d.Opacity;
                for (int k = 0; k < 4; ++k)
                    cb->Crop[k] = d.Cropped ? d.Crop[k] : 0.f;
                cb->WarpOn[0] = d.Warped ? 1.f : 0.f;
                if (isModel)
                {
                    cb->WarpOn[1] = m.Cutout ? 1.f : 0.f;
                    cb->WarpOn[2] = m.Cutoff;
                    cb->WarpOn[3] = m.BaseAlpha;
                    cb->Warp[0][3] = (float)std::clamp(d.Filter, 0, 2);
                }
                else if (d.Warped)
                {
                    for (int k = 0; k < 8; ++k)
                    {
                        cb->Warp[k][0] = d.Warp[k][0];
                        cb->Warp[k][1] = d.Warp[k][1];
                        cb->Warp[k][2] = d.Warp[k][2];
                    }
                }
            }

            IPipelineState*         pso = useCutout ? SmModelCutoutPso.RawPtr() : SmMeshPso.RawPtr();
            IShaderResourceBinding* srb = useCutout ? SmModelCutoutSrb.RawPtr() : SmMeshSrb.RawPtr();
            Ctx->SetPipelineState(pso);
            if (useCutout)
            {
                ITextureView* baseSrv = m.BaseTexSrv ? m.BaseTexSrv : (WhiteTex ? WhiteTex->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE) : nullptr);
                if (baseSrv)
                    SmCutoutBaseTexVar->Set(baseSrv);
            }
            Ctx->CommitShaderResources(srb, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);

            IBuffer* vbs[]  = {posStream ? m.PosVB.RawPtr() : m.VB.RawPtr()};
            Uint64   offs[] = {0};
            Ctx->SetVertexBuffers(0, 1, vbs, offs, RESOURCE_STATE_TRANSITION_MODE_TRANSITION, SET_VERTEX_BUFFERS_FLAG_RESET);
            Ctx->SetIndexBuffer(m.IB, 0, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);

            DrawIndexedAttribs da;
            da.IndexType  = VT_UINT32;
            da.NumIndices = m.IndexCount;
            Ctx->DrawIndexed(da);
        }
    }

    SmSunLight = sunIdx;
}
