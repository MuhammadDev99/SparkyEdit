// Pipelines/MeshPipeline.cpp: the built-in mesh pipeline and the cube / sphere geometry. Split out of the former SceneRenderer.cpp; the code is unchanged.
#include "Internal/RendererContext.h"
#include "Shaders/MeshShaders.h"
#include "Shaders/RtTraceShaders.h"

namespace
{

// Geometry: unit sized (cube edge 1, sphere diameter 1), centred on the origin. Winding does not matter: meshes are drawn with no culling.
void BuildCube(std::vector<MeshVertex>& v, std::vector<Uint32>& idx)
{
    struct Face { float n[3], u[3], v[3]; };
    const Face faces[6] = {
        {{1, 0, 0}, {0, 0, -1}, {0, 1, 0}}, {{-1, 0, 0}, {0, 0, 1}, {0, 1, 0}},
        {{0, 1, 0}, {1, 0, 0}, {0, 0, -1}}, {{0, -1, 0}, {1, 0, 0}, {0, 0, 1}},
        {{0, 0, 1}, {1, 0, 0}, {0, 1, 0}},  {{0, 0, -1}, {-1, 0, 0}, {0, 1, 0}},
    };
    const float cu[4] = {-1, 1, 1, -1}, cv[4] = {-1, -1, 1, 1}; // corner order: uv (0,0) (1,0) (1,1) (0,1)
    for (const Face& f : faces)
    {
        const Uint32 base = (Uint32)v.size();
        for (int c = 0; c < 4; ++c)
        {
            MeshVertex mv{};
            for (int a = 0; a < 3; ++a)
            {
                mv.P[a] = 0.5f * f.n[a] + 0.5f * cu[c] * f.u[a] + 0.5f * cv[c] * f.v[a];
                mv.N[a] = f.n[a];
            }
            mv.UV[0] = cu[c] * 0.5f + 0.5f;
            mv.UV[1] = 1.f - (cv[c] * 0.5f + 0.5f); // picture top is v = 0
            v.push_back(mv);
        }
        const Uint32 q[6] = {0, 1, 2, 0, 2, 3};
        for (Uint32 i : q)
            idx.push_back(base + i);
    }
}

void BuildSphere(std::vector<MeshVertex>& v, std::vector<Uint32>& idx)
{
    constexpr int   kSegments = 48, kRings = 24;
    constexpr float kPi = 3.14159265358979f, kRadius = 0.5f;
    for (int y = 0; y <= kRings; ++y)
    {
        const float tv  = (float)y / kRings;
        const float phi = tv * kPi;
        for (int x = 0; x <= kSegments; ++x)
        {
            const float tu = (float)x / kSegments;
            const float th = tu * 2.f * kPi;
            MeshVertex mv{};
            mv.N[0] = std::sin(phi) * std::cos(th);
            mv.N[1] = std::cos(phi);
            mv.N[2] = std::sin(phi) * std::sin(th);
            for (int a = 0; a < 3; ++a)
                mv.P[a] = mv.N[a] * kRadius;
            mv.UV[0] = tu;
            mv.UV[1] = tv;
            v.push_back(mv);
        }
    }
    for (int y = 0; y < kRings; ++y)
        for (int x = 0; x < kSegments; ++x)
        {
            const Uint32 a = (Uint32)(y * (kSegments + 1) + x), b = a + 1, c = a + (kSegments + 1), d = c + 1;
            const Uint32 q[6] = {a, c, b, b, c, d};
            for (Uint32 i : q)
                idx.push_back(i);
        }
}

} // namespace

bool SRRenderer::CreateMeshPipeline()
{
    GraphicsPipelineStateCreateInfo ci;
    ci.PSODesc.Name         = "Sparky mesh PSO";
    ci.PSODesc.PipelineType = PIPELINE_TYPE_GRAPHICS;

    const SwapChainDesc& sc                     = Swap->GetDesc();
    ci.GraphicsPipeline.NumRenderTargets        = 1;
    ci.GraphicsPipeline.RTVFormats[0]           = sc.ColorBufferFormat;
    ci.GraphicsPipeline.DSVFormat               = TEX_FORMAT_D32_FLOAT;
    ci.GraphicsPipeline.SmplDesc.Count          = (Uint8)SampleCount;
    ci.GraphicsPipeline.PrimitiveTopology       = PRIMITIVE_TOPOLOGY_TRIANGLE_LIST;
    ci.GraphicsPipeline.RasterizerDesc.CullMode = CULL_MODE_NONE; // closed convex solids: the depth test alone hides the back faces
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
    const std::string psSource = std::string(kMeshCommon) + kMeshPS + kRtTraceCore + kMeshPSRt + kMeshSampleBase + kMeshPS2; // without RT_SHADOWS this is the plain lit shader: no shadows

    ShaderCreateInfo sci;
    sci.SourceLanguage = SHADER_SOURCE_LANGUAGE_HLSL;
    sci.CompileFlags   = SHADER_COMPILE_FLAG_PACK_MATRIX_ROW_MAJOR;

    RefCntAutoPtr<IShader> vs, ps;
    sci.Desc.ShaderType = SHADER_TYPE_VERTEX;
    sci.EntryPoint      = "main";
    sci.Desc.Name       = "Sparky mesh VS";
    sci.Source          = vsSource.c_str();
    SparkyCreateShader(Device, sci, &vs);

    sci.Desc.ShaderType = SHADER_TYPE_PIXEL;
    sci.Desc.Name       = "Sparky mesh PS";
    sci.Source          = psSource.c_str();
    SparkyCreateShader(Device, sci, &ps);
    RefCntAutoPtr<IShader> unshadowedPs = ps; // the variant without ray queries (lit, no shadows): used when the ray query one cannot make a pipeline
    RefCntAutoPtr<IShader> rtVs;
    if (RtMeshPs)
    {
        ps = RtMeshPs; // the ray query variant (the receivers trace the shadows)
        // Direct3D 12 refuses a pipeline that mixes shader formats: the ray query pixel shader is DXIL (DXC, shader model 6.5), so the vertex shader must be DXIL too
        ShaderCreateInfo vci = sci;
        vci.ShaderCompiler  = SHADER_COMPILER_DXC;
        vci.HLSLVersion     = {6, 5};
        vci.Desc.ShaderType = SHADER_TYPE_VERTEX;
        vci.Desc.Name       = "Sparky mesh VS (RT)";
        vci.Source          = vsSource.c_str();
        SparkyCreateShader(Device, vci, &rtVs);
    }
    if (!vs || !ps)
        return false;

    ci.pVS = rtVs ? rtVs : vs;
    ci.pPS = ps;

    // position (float3), normal (float3), uv (float2): one interleaved vertex buffer, offsets and stride computed by Diligent
    LayoutElement layout[] = {
        LayoutElement{0, 0, 3, VT_FLOAT32, False},
        LayoutElement{1, 0, 3, VT_FLOAT32, False},
        LayoutElement{2, 0, 2, VT_FLOAT32, False},
    };
    ci.GraphicsPipeline.InputLayout.LayoutElements = layout;
    ci.GraphicsPipeline.InputLayout.NumElements    = 3;

    ci.PSODesc.ResourceLayout.DefaultVariableType = SHADER_RESOURCE_VARIABLE_TYPE_MUTABLE;
    // g_RtMask (ray query variant only), g_SunShadowMap, and g_Pbr* are dynamic variables, set per draw (DrawMesh)
    ShaderResourceVariableDesc rtVars[] = {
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
    ShaderResourceVariableDesc smOnlyVars[] = {
        {SHADER_TYPE_PIXEL, "g_SunShadowMap", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC},
        {SHADER_TYPE_PIXEL, "g_PbrAlbedo", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC},
        {SHADER_TYPE_PIXEL, "g_PbrMetallic", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC},
        {SHADER_TYPE_PIXEL, "g_PbrRoughness", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC},
        {SHADER_TYPE_PIXEL, "g_PbrNormal", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC},
        {SHADER_TYPE_PIXEL, "g_PbrAo", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC},
        {SHADER_TYPE_PIXEL, "g_PbrEmissiveTex", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC},
        {SHADER_TYPE_PIXEL, "g_PbrOpacityTex", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC},
    };
    if (RtMeshPs)
    {
        ci.PSODesc.ResourceLayout.Variables    = rtVars;
        ci.PSODesc.ResourceLayout.NumVariables = _countof(rtVars);
    }
    else
    {
        ci.PSODesc.ResourceLayout.Variables    = smOnlyVars;
        ci.PSODesc.ResourceLayout.NumVariables = _countof(smOnlyVars);
    }
    SamplerDesc smSd{FILTER_TYPE_COMPARISON_LINEAR, FILTER_TYPE_COMPARISON_LINEAR, FILTER_TYPE_COMPARISON_POINT,
                     TEXTURE_ADDRESS_CLAMP, TEXTURE_ADDRESS_CLAMP, TEXTURE_ADDRESS_CLAMP};
    smSd.ComparisonFunc = COMPARISON_FUNC_LESS_EQUAL;
    SamplerDesc pbrSd{FILTER_TYPE_LINEAR, FILTER_TYPE_LINEAR, FILTER_TYPE_LINEAR,
                      TEXTURE_ADDRESS_WRAP, TEXTURE_ADDRESS_WRAP, TEXTURE_ADDRESS_WRAP};
    ImmutableSamplerDesc smSamplers[] = {
        {SHADER_TYPE_PIXEL, "g_SunShadowSampler", smSd},
        {SHADER_TYPE_PIXEL, "g_PbrSampler", pbrSd},
    };
    ci.PSODesc.ResourceLayout.ImmutableSamplers    = smSamplers;
    ci.PSODesc.ResourceLayout.NumImmutableSamplers = _countof(smSamplers);
    // g_SunTLAS stays a mutable variable: a mutable variable is bound ONCE per binding and a rebind is ignored. That is why the renderer's TLAS is one object for good
    // (RtShadows.cpp: created once with a fixed capacity, only rebuilt, never replaced).

    Device->CreateGraphicsPipelineState(ci, &MeshPso);
    if (!MeshPso && RtMeshPs && unshadowedPs)
    {
        // The ray query pixel shader made no pipeline on this machine: ray traced shadows are off for good, the meshes fall back to normal shadow maps
        RtStatus = "the ray traced mesh pipeline could not be created: " + (g_lastError.empty() ? std::string("unknown error") : g_lastError) + " [Diligent messages:" + g_errorTrail + "]";
        OutputDebugStringA(("SceneRenderer: " + RtStatus + "\n").c_str());
        g_lastError.clear();
        RtShadersOk = false;
        RtMeshPs.Release();
        RtModelPs.Release();
        ci.PSODesc.ResourceLayout.Variables    = smOnlyVars; // the unshadowed shader has no g_RtMask, but keeps g_SunShadowMap and g_Pbr*
        ci.PSODesc.ResourceLayout.NumVariables = _countof(smOnlyVars);
        ci.pVS = vs;
        ci.pPS = unshadowedPs;
        Device->CreateGraphicsPipelineState(ci, &MeshPso);
    }
    if (!MeshPso)
        return false;

    // Fast opaque colour pipeline after depth prepass (useMask == true): depth has already been written by the prepass and d.Opacity >= 0.999,
    // so disabling DepthWrite and alpha blending eliminates redundant 4x MSAA depth writes and ROP read-modify-write blending while sharing MeshSrb.
    {
        GraphicsPipelineStateCreateInfo mci = ci;
        mci.PSODesc.Name = "Sparky mesh PSO (mask)";
        mci.GraphicsPipeline.DepthStencilDesc.DepthWriteEnable = False;
        mci.GraphicsPipeline.BlendDesc.RenderTargets[0].BlendEnable = False;
        Device->CreateGraphicsPipelineState(mci, &MeshMaskPso);
        if (!MeshMaskPso)
            g_lastError.clear();
    }

    // The depth pre pass pipeline (see RendererContext.h): same vertex shader and states, no pixel shader, colour writes off. Optional: without it the pre pass uses MeshPso.
    if (DepthOnlyPrepass)
    {
        GraphicsPipelineStateCreateInfo dci = ci;
        dci.PSODesc.Name = "Sparky mesh depth PSO";
        dci.pPS          = nullptr;
        dci.GraphicsPipeline.BlendDesc.RenderTargets[0].BlendEnable           = False;
        dci.GraphicsPipeline.BlendDesc.RenderTargets[0].RenderTargetWriteMask = COLOR_MASK_NONE;
        dci.PSODesc.ResourceLayout.Variables           = nullptr; // g_RtMask / g_SunShadowMap are pixel shader variables
        dci.PSODesc.ResourceLayout.NumVariables        = 0;
        dci.PSODesc.ResourceLayout.ImmutableSamplers   = nullptr;
        dci.PSODesc.ResourceLayout.NumImmutableSamplers = 0;
        // The cheaper depth only vertex shader (clip position only) reading the position only stream. SPARKYEDIT_RT_DEPTHVS=0 skips it; a failure here falls back to the colour vertex shader below.
        MeshDepthPosStream = false;
        if (DepthVs)
        {
            const std::string depthVsSource = std::string(kMeshCommon) + kMeshDepthPosCommon + kMeshDepthVS;
            ShaderCreateInfo  dvi           = sci;
            dvi.Desc.ShaderType = SHADER_TYPE_VERTEX;
            dvi.EntryPoint      = "main";
            dvi.Desc.Name       = "Sparky mesh depth VS";
            dvi.Source          = depthVsSource.c_str();
            if (rtVs && ci.pVS == rtVs.RawPtr()) // same shader format as the colour vertex shader of this pipeline set (DXIL when the ray query variant is in use)
            {
                dvi.ShaderCompiler = SHADER_COMPILER_DXC;
                dvi.HLSLVersion    = {6, 5};
            }
            RefCntAutoPtr<IShader> dvs;
            SparkyCreateShader(Device, dvi, &dvs);
            if (dvs)
            {
                LayoutElement                   posLayout[] = {LayoutElement{0, 0, 3, VT_FLOAT32, False}}; // position only: a 12 byte vertex
                GraphicsPipelineStateCreateInfo pci         = dci;
                pci.pVS                                         = dvs;
                pci.GraphicsPipeline.InputLayout.LayoutElements = posLayout;
                pci.GraphicsPipeline.InputLayout.NumElements    = 1;
                Device->CreateGraphicsPipelineState(pci, &MeshDepthPso);
                MeshDepthPosStream = MeshDepthPso != nullptr;
            }
            if (!MeshDepthPso)
            {
                OutputDebugStringA("SceneRenderer: the depth only vertex shader for meshes could not be used, the pre pass uses the colour vertex shader\n");
                g_lastError.clear();
            }
        }
        if (!MeshDepthPso)
            Device->CreateGraphicsPipelineState(dci, &MeshDepthPso);
        if (!MeshDepthPso)
        {
            OutputDebugStringA("SceneRenderer: the depth only prepass pipeline for meshes could not be created, the full shader is used for the prepass\n");
            g_lastError.clear();
        }
    }

    auto makeCb = [&](const char* name, Uint64 size, RefCntAutoPtr<IBuffer>& out) {
        BufferDesc cb;
        cb.Name           = name;
        cb.Size           = size;
        cb.Usage          = USAGE_DYNAMIC;
        cb.BindFlags      = BIND_UNIFORM_BUFFER;
        cb.CPUAccessFlags = CPU_ACCESS_WRITE;
        Device->CreateBuffer(cb, nullptr, &out);
        return out != nullptr;
    };
    if (!makeCb("Sparky mesh constants", sizeof(MeshConsts), MeshCb) || !makeCb("Sparky light constants", sizeof(LightConsts), LightCb))
        return false;

    MeshPso->CreateShaderResourceBinding(&MeshSrb, true);
    if (!MeshSrb)
        return false;
    if (IShaderResourceVariable* v = MeshSrb->GetVariableByName(SHADER_TYPE_VERTEX, "MeshConstants"))
        v->Set(MeshCb);
    if (IShaderResourceVariable* v = MeshSrb->GetVariableByName(SHADER_TYPE_PIXEL, "MeshConstants"))
        v->Set(MeshCb);
    if (IShaderResourceVariable* v = MeshSrb->GetVariableByName(SHADER_TYPE_PIXEL, "LightConstants"))
        v->Set(LightCb);
    else
    {
        g_lastError = "The mesh pixel shader has no LightConstants buffer";
        return false;
    }
    BindTlas(MeshSrb);
    if (MeshDepthPso)
    {
        MeshDepthPso->CreateShaderResourceBinding(&MeshDepthSrb, true);
        IShaderResourceVariable* dv = MeshDepthSrb ? MeshDepthSrb->GetVariableByName(SHADER_TYPE_VERTEX, "MeshConstants") : nullptr;
        if (dv)
            dv->Set(MeshCb);
        else
        {
            MeshDepthSrb.Release(); // no usable binding: the prepass draws meshes with the full shader
            MeshDepthPso.Release();
        }
    }
    return true;
}

bool SRRenderer::CreateMeshes()
{
    auto upload = [&](MeshData& m, const std::vector<MeshVertex>& v, const std::vector<Uint32>& idx, const char* name) {
        BufferDesc vb;
        vb.Name      = name;
        vb.Usage     = USAGE_IMMUTABLE;
        vb.BindFlags = BIND_VERTEX_BUFFER;
        vb.Size      = (Uint64)(v.size() * sizeof(MeshVertex));
        BufferData vd;
        vd.pData    = v.data();
        vd.DataSize = vb.Size;
        Device->CreateBuffer(vb, &vd, &m.VB);

        BufferDesc ib;
        ib.Name      = name;
        ib.Usage     = USAGE_IMMUTABLE;
        ib.BindFlags = BIND_INDEX_BUFFER;
        ib.Size      = (Uint64)(idx.size() * sizeof(Uint32));
        BufferData id;
        id.pData    = idx.data();
        id.DataSize = ib.Size;
        Device->CreateBuffer(ib, &id, &m.IB);

        // positions only, for the depth only pre pass vertex shader (see RendererContext.h DepthVs)
        if (DepthOnlyPrepass && MeshDepthPosStream)
        {
            std::vector<float> pos;
            pos.reserve(v.size() * 3);
            for (const MeshVertex& mv : v)
            {
                pos.push_back(mv.P[0]);
                pos.push_back(mv.P[1]);
                pos.push_back(mv.P[2]);
            }
            BufferDesc pb;
            pb.Name      = "Sparky mesh positions";
            pb.Usage     = USAGE_IMMUTABLE;
            pb.BindFlags = BIND_VERTEX_BUFFER;
            pb.Size      = (Uint64)(pos.size() * sizeof(float));
            BufferData pd;
            pd.pData    = pos.data();
            pd.DataSize = pb.Size;
            Device->CreateBuffer(pb, &pd, &m.PosVB); // on failure PosVB stays null and DrawMesh draws this mesh in the pre pass with the colour shaders
        }

        m.IndexCount = (Uint32)idx.size();
        ComputeMeshBounds(m, v[0].P, (int)v.size(), 8);
        return m.VB != nullptr && m.IB != nullptr;
    };

    std::vector<MeshVertex> v;
    std::vector<Uint32>     idx;

    BuildCube(v, idx);
    Meshes[0].Specular  = 0.06f;
    Meshes[0].Checker   = 0.f;
    Meshes[0].Edge      = 1.f;
    if (!upload(Meshes[0], v, idx, "Sparky cube"))
        return false;
    if (RtShadersOk)
        Rt.SetGeometry(0, v[0].P, 8, (int)v.size(), idx.data(), (int)idx.size(), true); // kept on the CPU: a corner pinned cube gets a deformed BLAS

    v.clear();
    idx.clear();
    BuildSphere(v, idx);
    Meshes[1].Specular = 0.35f;
    Meshes[1].Checker  = 1.f;
    Meshes[1].Edge     = 0.f;
    if (!upload(Meshes[1], v, idx, "Sparky sphere"))
        return false;
    if (RtShadersOk)
        Rt.SetGeometry(1, v[0].P, 8, (int)v.size(), idx.data(), (int)idx.size(), true);
    return true;
}
