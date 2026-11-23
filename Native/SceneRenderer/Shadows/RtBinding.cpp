// Shadows/RtBinding.cpp: ray query shader probing and binding the TLAS into the receiver pipelines. Split out of the former SceneRenderer.cpp; the code is unchanged.
#include "Internal/RendererContext.h"
#include "Shaders/MeshShaders.h"
#include "Shaders/RtTraceShaders.h"

// Builds the ray query variants of the mesh and model pixel shaders (DXC, SM 6.5). If either does not compile, ray traced shadows are off (nothing casts a shadow).
void SRRenderer::ProbeRtShaders()
{
    RtShadersOk = false;
    RtMeshPs.Release();
    RtModelPs.Release();
    if (!RtWanted || !Rt.Supported())
        return;
    if (!Rt.PlaceholderTlas())
    {
        RtStatus = "the ray tracing structures could not be created: " + (g_lastError.empty() ? std::string("unknown error") : g_lastError);
        OutputDebugStringA(("SceneRenderer: ray traced shadows: " + RtStatus + "\n").c_str());
        return;
    }
    if (!Rt.InitCutouts())
    {
        RtStatus = "the alpha data of the cut out parts could not be created: " + Rt.Cutouts().Problem();
        OutputDebugStringA(("SceneRenderer: ray traced shadows: " + RtStatus + "\n").c_str());
        return;
    }
    {
        // g_RtMask is a dynamic variable of the receivers' pipelines: every draw binds something to it (the real mask, or this where the mask is not used)
        TextureDesc md;
        md.Name      = "Sparky shadow mask (dummy)";
        md.Type      = RESOURCE_DIM_TEX_2D_ARRAY;
        md.Width     = 1;
        md.Height    = 1;
        md.ArraySize = 2;
        md.MipLevels = 1;
        md.Format    = TEX_FORMAT_RGBA16_FLOAT;
        md.BindFlags = BIND_SHADER_RESOURCE;
        md.Usage     = USAGE_DEFAULT;
        MaskDummy.Release();
        Device->CreateTexture(md, nullptr, &MaskDummy);
        if (!MaskDummy)
        {
            RtStatus = "the shadow mask placeholder texture could not be created";
            OutputDebugStringA(("SceneRenderer: ray traced shadows: " + RtStatus + "\n").c_str());
            return;
        }
    }
    auto compile = [&](bool model, RefCntAutoPtr<IShader>& out) {
        const std::string src = std::string("#define RT_SHADOWS 1\n") + (GetEnvInt("SPARKYEDIT_RT_DEBUG", 0) != 0 ? "#define RT_DEBUG 1\n" : "") + (model ? "#define MODEL 1\n" : "") + kMeshCommon + kMeshPS + kRtTraceCore + kMeshPSRt + kMeshSampleBase + kMeshPS2;
        ShaderCreateInfo sci;
        sci.SourceLanguage  = SHADER_SOURCE_LANGUAGE_HLSL;
        sci.ShaderCompiler  = SHADER_COMPILER_DXC;
        sci.HLSLVersion     = {6, 5};
        sci.CompileFlags    = SHADER_COMPILE_FLAG_PACK_MATRIX_ROW_MAJOR;
        sci.EntryPoint      = "main";
        sci.Desc.ShaderType = SHADER_TYPE_PIXEL;
        sci.Desc.Name       = model ? "Sparky model PS (RT)" : "Sparky mesh PS (RT)";
        sci.Source          = src.c_str();
        SparkyCreateShader(Device, sci, &out);
        return out != nullptr;
    };
    if (!compile(false, RtMeshPs) || !compile(true, RtModelPs))
    {
        RtStatus = "the ray query shaders did not compile (dxcompiler.dll / dxil.dll missing?): " + (g_lastError.empty() ? std::string("unknown error") : g_lastError);
        OutputDebugStringA(("SceneRenderer: ray traced shadows: " + RtStatus + "\n").c_str());
        RtMeshPs.Release();
        RtModelPs.Release();
        return;
    }
    RtShadersOk = true;
    RtStatus    = "on";
    OutputDebugStringA("SceneRenderer: ray traced sun shadows available (inline ray tracing)\n");
}

bool SRRenderer::BindTlas(IShaderResourceBinding* srb, SHADER_TYPE stage)
{
    if (!srb || !RtShadersOk)
        return false;
    ITopLevelAS* t = Rt.Tlas() ? Rt.Tlas() : Rt.PlaceholderTlas();
    if (!t)
        return false;
    // The alpha data of the cut out parts: three objects that are replaced by bigger ones when they fill up (the pool's epoch is part of TlasEpoch(), so they are bound again like the TLAS)
    if (IBuffer* ct = Rt.Cutouts().Table())
        if (IShaderResourceVariable* v = srb->GetVariableByName(stage, "g_CutTable"))
            v->Set(ct->GetDefaultView(BUFFER_VIEW_SHADER_RESOURCE));
    if (IBuffer* cd = Rt.Cutouts().Heap())
        if (IShaderResourceVariable* v = srb->GetVariableByName(stage, "g_CutData"))
            v->Set(cd->GetDefaultView(BUFFER_VIEW_SHADER_RESOURCE));
    if (ITexture* ca = Rt.Cutouts().Alpha())
        if (IShaderResourceVariable* v = srb->GetVariableByName(stage, "g_CutAlpha"))
            v->Set(ca->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE));
    if (IShaderResourceVariable* v = srb->GetVariableByName(stage, "g_SunTLAS"))
    {
        v->Set(t);
        return true;
    }
    return false;
}

void SRRenderer::BindTlasEverywhere()
{
    const bool meshOk = BindTlas(MeshSrb);
    for (int i = 0; i < 2; ++i)
    {
        if (MaskTraceSrb[i])
            BindTlas(MaskTraceSrb[i], SHADER_TYPE_COMPUTE);
        if (MaskTraceStillSrb[i])
            BindTlas(MaskTraceStillSrb[i], SHADER_TYPE_COMPUTE);
    }
    int        parts = 0, bound = 0;
    for (MeshData& m : ModelParts)
        if (m.Used && m.Srb)
        {
            ++parts;
            if (BindTlas(m.Srb))
                ++bound;
        }
    RtBoundEpoch = Rt.TlasEpoch();
    char b[160];
    std::snprintf(b, sizeof(b), "TLAS bound (epoch %u): mesh %s, model parts %d of %d%s", (unsigned)RtBoundEpoch, meshOk ? "ok" : "MISSING g_SunTLAS", bound, parts,
                  (meshOk && bound == parts) ? "" : " <-- NOT ALL BOUND");
    RtBindInfo = b;
}
