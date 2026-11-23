// Shadows/MaskPipelines.cpp: the shadow mask compute pipelines and textures. Split out of the former SceneRenderer.cpp; the code is unchanged.
#include "Internal/RendererContext.h"
#include "Shaders/MaskShaders.h"
#include "Shaders/RtTraceShaders.h"

// ---------------------------------------------------------------- the shadow mask pass (RtMode 10..16)
bool SRRenderer::MaskParams(int mode, int& rays, bool& adaptive, int& scale)
{
    switch (mode)
    {
    case 10: rays = 8;  adaptive = true;  scale = 2; return true; // High: 1/2 resolution (1/4 pixels), up to 8 rays
    case 11: rays = 4;  adaptive = true;  scale = 3; return true; // Medium: 1/3 resolution (1/9 pixels), up to 4 rays
    case 12: rays = 1;  adaptive = false; scale = 4; return true; // Low: 1/4 resolution (1/16 pixels), 1 ray
    case 13: rays = 1;  adaptive = false; scale = 1; return true;
    case 14: rays = 0;  adaptive = false; scale = 2; return true; // no rays: the pass without its cost
    case 15: rays = 12; adaptive = true;  scale = 1; return true; // Ultra: full resolution, up to 12 rays
    case 16: rays = 16; adaptive = false; scale = 1; return true; // True RT (no hacks): full resolution, 16 rays from scratch every frame
    default: return false;
    }
}

bool SRRenderer::MaskModeOn() const
{
    int  rays = 0, scale = 0;
    bool adaptive = false;
    return RtShadersOk && ((RtActiveFrame && RtLight >= 0) || RtBulbBits != 0) && CanvasDsReadable && MaskPsoOk && MaskParams(RtMode, rays, adaptive, scale); // the sun and / or a traced bulb
}

// The two compute pipelines (trace, filter up). Optional: when they cannot be built the mask variants fall back to rays traced in the receivers.
bool SRRenderer::CreateMaskPipelines()
{
    MaskPsoOk = false;
    MaskTracePso.Release();
    MaskTraceStillPso.Release();
    MaskUpPso.Release();
    MaskDepthPso.Release();
    MaskBlurHPso.Release();
    MaskBlurVPso.Release();
    if (!RtShadersOk)
        return false;
    auto make = [&](const char* name, const std::string& src, RefCntAutoPtr<IPipelineState>& pso) {
        ShaderCreateInfo sci;
        sci.SourceLanguage  = SHADER_SOURCE_LANGUAGE_HLSL;
        sci.ShaderCompiler  = SHADER_COMPILER_DXC;
        sci.HLSLVersion     = {6, 5};
        sci.CompileFlags    = SHADER_COMPILE_FLAG_PACK_MATRIX_ROW_MAJOR;
        sci.EntryPoint      = "main";
        sci.Desc.ShaderType = SHADER_TYPE_COMPUTE;
        sci.Desc.Name       = name;
        sci.Source          = src.c_str();
        RefCntAutoPtr<IShader> cs;
        SparkyCreateShader(Device, sci, &cs);
        if (!cs)
            return false;
        ComputePipelineStateCreateInfo ci;
        ci.PSODesc.Name         = name;
        ci.PSODesc.PipelineType = PIPELINE_TYPE_COMPUTE;
        ci.PSODesc.ResourceLayout.DefaultVariableType = SHADER_RESOURCE_VARIABLE_TYPE_MUTABLE;
        ci.pCS = cs;
        Device->CreateComputePipelineState(ci, &pso);
        return pso != nullptr;
    };
    const std::string head = "#define SAMPLES " + std::to_string(std::max(SampleCount, 1)) + "\n";
    const std::string depthSrc = head + kMaskCommonCS + kMaskResolveCS;
    // How often a converged penumbra pixel of a still scene is traced again: once in N frames (a power of two, 1..32; default 16, was 8). SPARKYEDIT_RT_PENUMBRA_PERIOD=8 is the previous behaviour, 4 the oldest.
    int penPeriod = 1;
    {
        const int want = std::min(std::max((int)GetEnvInt("SPARKYEDIT_RT_PENUMBRA_PERIOD", 16), 1), 32);
        while (penPeriod * 2 <= want)
            penPeriod *= 2;
    }
    const std::string penDef = "#define MASK_PENUMBRA_PERIOD " + std::to_string(penPeriod) + "u\n";
    const std::string traceSrc = head + "#define RT_SHADOWS 1\n" + penDef + kMaskCommonCS + kMaskNearestCS + kRtTraceCore + kMaskTraceCS + kMaskTraceMainCS + kMaskTraceMain2CS;
    // The in place variant (a still camera: its history is the half it writes, so a settled tile is skipped without a single read or write of the grid). Optional: SPARKYEDIT_RT_INPLACE=0 leaves it out.
    const std::string traceStillSrc = head + "#define RT_SHADOWS 1\n#define MASK_INPLACE 1\n" + penDef + kMaskCommonCS + kMaskNearestCS + kRtTraceCore + kMaskTraceCS + kMaskTraceMainCS + kMaskTraceMain2CS;
    const std::string upSrc    = head + kMaskCommonCS + kMaskNearestCS + kMaskUpCS;
    // The denoiser: SPARKYEDIT_RT_DENOISE_FAST=0 is the filter as it was; SPARKYEDIT_RT_DENOISE_GSM=0 keeps the fast one but reads the textures in every tap (no groupshared memory).
    // SPARKYEDIT_RT_DENOISE_V2=0 keeps the 8x8 groupshared denoiser (BLUR_GSM 1); SPARKYEDIT_RT_DENOISE_STRIDE=0 makes the v2 denoiser take every tap on wide kernels too.
    const bool blurFast = GetEnvInt("SPARKYEDIT_RT_DENOISE_FAST", 1) != 0;
    const bool blurGsm  = blurFast && GetEnvInt("SPARKYEDIT_RT_DENOISE_GSM", 1) != 0;
    const bool blurV2   = blurGsm && GetEnvInt("SPARKYEDIT_RT_DENOISE_V2", 1) != 0;
    // 0 (default) = every tap (prevents 2x/3x pixel grid striping on 1-2 ray temporal penumbrae), 1 = every 2nd tap on wide kernels (sigma >= 3), 2 = every 3rd tap when sigma >= 4.5
    const int  blurStride = std::min(std::max((int)GetEnvInt("SPARKYEDIT_RT_DENOISE_STRIDE", 0), 0), 2);
    auto blurSrc = [&](int dir, int mode) {
        return head + "#define BLUR_DIR " + std::to_string(dir) + "\n#define BLUR_FAST " + (blurFast ? "1" : "0") + "\n#define BLUR_GSM " + std::to_string(mode) + "\n#define BLUR_STRIDE " + std::to_string(blurStride) + "\n" + kMaskCommonCS + kMaskBlurCS + kMaskBlurV2CS; // two strings: one literal may not be longer than ~16 KB
    };
    int  blurMode = blurV2 ? 2 : (blurGsm ? 1 : 0);
    bool blurOk   = make("Sparky shadow mask (denoise x)", blurSrc(0, blurMode), MaskBlurHPso) && make("Sparky shadow mask (denoise y)", blurSrc(1, blurMode), MaskBlurVPso);
    if (!blurOk && blurMode == 2)
    {
        // The tile flag aware variant did not build on this machine: the 8x8 groupshared one
        OutputDebugStringA(("SceneRenderer: the tile flag aware denoiser could not be built, using the 8x8 groupshared one: " + g_lastError + "\n").c_str());
        g_lastError.clear();
        MaskBlurHPso.Release();
        MaskBlurVPso.Release();
        blurMode = 1;
        blurOk   = make("Sparky shadow mask (denoise x)", blurSrc(0, blurMode), MaskBlurHPso) && make("Sparky shadow mask (denoise y)", blurSrc(1, blurMode), MaskBlurVPso);
    }
    if (!blurOk && blurMode == 1)
    {
        // The groupshared variant did not build on this machine: the same denoiser without it
        OutputDebugStringA(("SceneRenderer: the groupshared denoiser could not be built, using the plain fast one: " + g_lastError + "\n").c_str());
        g_lastError.clear();
        MaskBlurHPso.Release();
        MaskBlurVPso.Release();
        blurMode = 0;
        blurOk   = make("Sparky shadow mask (denoise x)", blurSrc(0, blurMode), MaskBlurHPso) && make("Sparky shadow mask (denoise y)", blurSrc(1, blurMode), MaskBlurVPso);
    }
    MaskBlurV2 = blurOk && blurMode == 2;
    if (!make("Sparky shadow mask (depth)", depthSrc, MaskDepthPso) || !make("Sparky shadow mask (trace)", traceSrc, MaskTracePso) ||
        !make("Sparky shadow mask (filter)", upSrc, MaskUpPso) || !blurOk)
    {
        OutputDebugStringA(("SceneRenderer: the shadow mask pass could not be built, the receivers trace their own rays: " + g_lastError + "\n").c_str());
        g_lastError.clear();
        MaskTracePso.Release();
        MaskTraceStillPso.Release();
        MaskUpPso.Release();
        MaskDepthPso.Release();
        MaskBlurHPso.Release();
        MaskBlurVPso.Release();
        return false;
    }
    if (GetEnvInt("SPARKYEDIT_RT_INPLACE", 1) != 0 && !make("Sparky shadow mask (trace, in place)", traceStillSrc, MaskTraceStillPso))
    {
        OutputDebugStringA(("SceneRenderer: the in place shadow trace could not be built, using the ping pong one only: " + g_lastError + "\n").c_str());
        g_lastError.clear();
        MaskTraceStillPso.Release();
    }
    if (!MaskCb)
    {
        BufferDesc cb;
        cb.Name           = "Sparky shadow mask constants";
        cb.Size           = sizeof(MaskConsts);
        cb.Usage          = USAGE_DYNAMIC;
        cb.BindFlags      = BIND_UNIFORM_BUFFER;
        cb.CPUAccessFlags = CPU_ACCESS_WRITE;
        Device->CreateBuffer(cb, nullptr, &MaskCb);
        if (!MaskCb)
        {
            MaskTracePso.Release();
            MaskUpPso.Release();
            MaskDepthPso.Release();
            MaskBlurHPso.Release();
            MaskBlurVPso.Release();
            return false;
        }
    }
    MaskPsoOk = true;
    return true;
}

void SRRenderer::ReleaseMask()
{
    MaskDepthSrb.Release();
    for (int i = 0; i < 2; ++i)
    {
        MaskTraceSrb[i].Release();
        MaskTraceStillSrb[i].Release();
        MaskUpSrb[i].Release();
        MaskBlurHSrb[i].Release();
        MaskBlurVSrb[i].Release();
        MaskHalfVis[i].Release();
        MaskHalfDepth[i].Release();
        MaskHalfAge[i].Release();
    }
    MaskBlurTmp.Release();
    MaskDen.Release();
    MaskTileFlag.Release();
    MaskTileSettle.Release();
    MaskDenForeign = true; // the textures are new: the next pass denoises everything
    MaskNearest.Release();
    MaskTex.Release();
    MaskLive  = false;
    MaskHistValid = false; // the history textures are gone
    MaskPing      = 0;
    MaskScale = MaskW = MaskH = 0;
}

// The mask textures and the bindings of the two passes for the current canvas size and reduction.
bool SRRenderer::EnsureMask(int scale)
{
    if (MaskTraceSrb[0] && MaskTraceSrb[1] && MaskScale == scale && MaskW == RtW && MaskH == RtH && (scale == 1 || (MaskUpSrb[0] && MaskUpSrb[1])))
        return true;
    ReleaseMask();
    if (!MaskPsoOk || !CanvasDS || !CanvasDsReadable || scale < 1)
        return false;

    const int hw = (RtW + scale - 1) / scale, hh = (RtH + scale - 1) / scale;
    auto mk = [&](const char* name, int w, int h, RefCntAutoPtr<ITexture>& t, TEXTURE_FORMAT fmt = TEX_FORMAT_R32_FLOAT, int slices = 1) {
        TextureDesc td;
        td.Name      = name;
        td.Type      = slices > 1 ? RESOURCE_DIM_TEX_2D_ARRAY : RESOURCE_DIM_TEX_2D;
        td.Width     = (Uint32)w;
        td.Height    = (Uint32)h;
        if (slices > 1)
            td.ArraySize = (Uint32)slices;
        td.MipLevels = 1;
        td.Format    = fmt;
        td.BindFlags = BIND_SHADER_RESOURCE | BIND_UNORDERED_ACCESS;
        td.Usage     = USAGE_DEFAULT;
        Device->CreateTexture(td, nullptr, &t);
        return t != nullptr;
    };
    bool pp = mk("Sparky shadow mask (nearest depth)", RtW, RtH, MaskNearest);
    for (int i = 0; i < 2 && pp; ++i) // the ping pong pair: traced result + penumbra, the depth it was traced for, rays accumulated
        pp = mk(i == 0 ? "Sparky shadow mask (traced 0)" : "Sparky shadow mask (traced 1)", hw, hh, MaskHalfVis[i], TEX_FORMAT_RGBA16_FLOAT, 4) &&
             mk(i == 0 ? "Sparky shadow mask (depth 0)" : "Sparky shadow mask (depth 1)", hw, hh, MaskHalfDepth[i]) &&
             mk(i == 0 ? "Sparky shadow mask (age 0)" : "Sparky shadow mask (age 1)", hw, hh, MaskHalfAge[i], TEX_FORMAT_RG16_FLOAT);
    if (!pp || !mk("Sparky shadow mask (denoise tmp)", hw, hh, MaskBlurTmp, TEX_FORMAT_RGBA16_FLOAT, 2) ||
        !mk("Sparky shadow mask (denoised)", hw, hh, MaskDen, TEX_FORMAT_RGBA16_FLOAT, 2) ||
        !mk("Sparky shadow mask (tile flags)", (hw + 7) / 8, (hh + 7) / 8, MaskTileFlag, TEX_FORMAT_R32_UINT) || // one texel per 8x8 tile of the grid
        !mk("Sparky shadow mask (tile settle)", (hw + 7) / 8, (hh + 7) / 8, MaskTileSettle, TEX_FORMAT_R32_UINT))
    {
        ReleaseMask();
        return false;
    }
    // The canvas sized mask the receivers read: the up pass' result, or (reduction 1: the grid IS the canvas, nothing to filter up) the denoised grid itself
    if (scale == 1)
        MaskTex = MaskDen;
    else if (!mk("Sparky shadow mask", RtW, RtH, MaskTex, TEX_FORMAT_RGBA16_FLOAT, 2))
    {
        ReleaseMask();
        return false;
    }

    auto setv = [&](IShaderResourceBinding* srb, const char* name, IDeviceObject* obj) {
        IShaderResourceVariable* v = srb->GetVariableByName(SHADER_TYPE_COMPUTE, name);
        if (!v)
            return false;
        v->Set(obj);
        return true;
    };
    ITextureView* depthSrv   = CanvasDS->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE);
    ITextureView* nearestSrv = MaskNearest->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE);
    MaskDepthPso->CreateShaderResourceBinding(&MaskDepthSrb, true);
    bool ok = MaskDepthSrb && depthSrv && nearestSrv;
    if (ok)
        ok = setv(MaskDepthSrb, "g_Depth", depthSrv) && setv(MaskDepthSrb, "MaskConstants", MaskCb) &&
             setv(MaskDepthSrb, "g_OutNearest", MaskNearest->GetDefaultView(TEXTURE_VIEW_UNORDERED_ACCESS));
    // The bindings that touch the ping pong pair, once per half w (= the half the trace WRITES; the other half is last frame's result)
    for (int w = 0; w < 2 && ok; ++w)
    {
        const int      hist   = 1 - w;
        ITextureView*  visSrv = MaskHalfVis[w]->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE);
        ITextureView*  depSrv = MaskHalfDepth[w]->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE);
        ITextureView*  ageSrv = MaskHalfAge[w]->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE);
        MaskTracePso->CreateShaderResourceBinding(&MaskTraceSrb[w], true);
        MaskBlurHPso->CreateShaderResourceBinding(&MaskBlurHSrb[w], true);
        MaskBlurVPso->CreateShaderResourceBinding(&MaskBlurVSrb[w], true);
        ok = MaskTraceSrb[w] && MaskBlurHSrb[w] && MaskBlurVSrb[w];
        if (ok)
            ok = setv(MaskTraceSrb[w], "g_Nearest", nearestSrv) && setv(MaskTraceSrb[w], "MaskConstants", MaskCb) &&
                 setv(MaskTraceSrb[w], "g_OutVis", MaskHalfVis[w]->GetDefaultView(TEXTURE_VIEW_UNORDERED_ACCESS)) &&
                 setv(MaskTraceSrb[w], "g_OutDepth", MaskHalfDepth[w]->GetDefaultView(TEXTURE_VIEW_UNORDERED_ACCESS)) &&
                 setv(MaskTraceSrb[w], "g_OutAge", MaskHalfAge[w]->GetDefaultView(TEXTURE_VIEW_UNORDERED_ACCESS)) &&
                 setv(MaskTraceSrb[w], "g_OutFlag", MaskTileFlag->GetDefaultView(TEXTURE_VIEW_UNORDERED_ACCESS)) &&
                 setv(MaskTraceSrb[w], "g_OutSettle", MaskTileSettle->GetDefaultView(TEXTURE_VIEW_UNORDERED_ACCESS)) &&
                 setv(MaskTraceSrb[w], "g_HistVis", MaskHalfVis[hist]->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE)) &&
                 setv(MaskTraceSrb[w], "g_HistDepth", MaskHalfDepth[hist]->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE)) &&
                 setv(MaskTraceSrb[w], "g_HistAge", MaskHalfAge[hist]->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE)) && BindTlas(MaskTraceSrb[w], SHADER_TYPE_COMPUTE);
        // The in place trace of half w: it reads and writes the SAME half (its history), through UAVs. Optional: when anything fails the ping pong trace is used alone.
        if (ok && MaskTraceStillPso && (w == 0 || MaskTraceStillSrb[0]))
        {
            MaskTraceStillPso->CreateShaderResourceBinding(&MaskTraceStillSrb[w], true);
            const bool sok = MaskTraceStillSrb[w] && setv(MaskTraceStillSrb[w], "g_Nearest", nearestSrv) && setv(MaskTraceStillSrb[w], "MaskConstants", MaskCb) &&
                             setv(MaskTraceStillSrb[w], "g_OutVis", MaskHalfVis[w]->GetDefaultView(TEXTURE_VIEW_UNORDERED_ACCESS)) &&
                             setv(MaskTraceStillSrb[w], "g_OutDepth", MaskHalfDepth[w]->GetDefaultView(TEXTURE_VIEW_UNORDERED_ACCESS)) &&
                             setv(MaskTraceStillSrb[w], "g_OutAge", MaskHalfAge[w]->GetDefaultView(TEXTURE_VIEW_UNORDERED_ACCESS)) &&
                             setv(MaskTraceStillSrb[w], "g_OutFlag", MaskTileFlag->GetDefaultView(TEXTURE_VIEW_UNORDERED_ACCESS)) &&
                             setv(MaskTraceStillSrb[w], "g_OutSettle", MaskTileSettle->GetDefaultView(TEXTURE_VIEW_UNORDERED_ACCESS)) && BindTlas(MaskTraceStillSrb[w], SHADER_TYPE_COMPUTE);
            if (!sok)
            {
                MaskTraceStillSrb[0].Release();
                MaskTraceStillSrb[1].Release();
            }
        }
        // the denoiser: along x (trace output -> tmp), then along y (tmp -> denoised); both read the penumbra widths of the trace output, the grid's depth and the rays accumulated
        if (ok)
            ok = setv(MaskBlurHSrb[w], "MaskConstants", MaskCb) && setv(MaskBlurHSrb[w], "g_Src", visSrv) && setv(MaskBlurHSrb[w], "g_Pen", visSrv) &&
                 setv(MaskBlurHSrb[w], "g_HalfDepth", depSrv) && setv(MaskBlurHSrb[w], "g_Age", ageSrv) && setv(MaskBlurHSrb[w], "g_Out", MaskBlurTmp->GetDefaultView(TEXTURE_VIEW_UNORDERED_ACCESS)) &&
                 setv(MaskBlurVSrb[w], "MaskConstants", MaskCb) && setv(MaskBlurVSrb[w], "g_Src", MaskBlurTmp->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE)) && setv(MaskBlurVSrb[w], "g_Pen", visSrv) &&
                 setv(MaskBlurVSrb[w], "g_HalfDepth", depSrv) && setv(MaskBlurVSrb[w], "g_Age", ageSrv) && setv(MaskBlurVSrb[w], "g_Out", MaskDen->GetDefaultView(TEXTURE_VIEW_UNORDERED_ACCESS));
        if (ok && MaskBlurV2)
        {
            // only the tile flag aware denoiser reads the flags (the other variants have no such variable: that is fine, so the result is not checked)
            if (IShaderResourceVariable* fv = MaskBlurHSrb[w]->GetVariableByName(SHADER_TYPE_COMPUTE, "g_Flag"))
                fv->Set(MaskTileFlag->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE));
            if (IShaderResourceVariable* fv = MaskBlurVSrb[w]->GetVariableByName(SHADER_TYPE_COMPUTE, "g_Flag"))
                fv->Set(MaskTileFlag->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE));
        }
        if (ok && scale > 1)
        {
            MaskUpPso->CreateShaderResourceBinding(&MaskUpSrb[w], true);
            ok = MaskUpSrb[w] && setv(MaskUpSrb[w], "g_Nearest", nearestSrv) && setv(MaskUpSrb[w], "MaskConstants", MaskCb) &&
                 setv(MaskUpSrb[w], "g_HalfDen", MaskDen->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE)) &&
                 setv(MaskUpSrb[w], "g_HalfVis", visSrv) &&
                 setv(MaskUpSrb[w], "g_HalfDepth", depSrv) &&
                 setv(MaskUpSrb[w], "g_OutMask", MaskTex->GetDefaultView(TEXTURE_VIEW_UNORDERED_ACCESS));
        }
    }
    if (!ok)
    {
        OutputDebugStringA("SceneRenderer: the shadow mask bindings could not be made, the receivers trace their own rays\n");
        ReleaseMask();
        MaskPsoOk = false; // for good: the compute shaders do not match what this code binds
        return false;
    }
    MaskScale = scale;
    MaskW     = RtW;
    MaskH     = RtH;
    return true;
}
