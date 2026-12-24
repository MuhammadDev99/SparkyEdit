// Api/ReadbackApi.cpp: CPU readback of the finished canvas texture (the picture at the project's resolution, BEFORE the letterboxed blit into the
// window: no surround, no viewer overlay). Used by the export (one call per frame) and by "Copy frame" in the viewer.
// Also provides GPU-to-GPU canvas copy (SR_CopyCanvasToTexture) for nested sequences and pipelined 3-slot async readback with optional GPU BGRA->NV12 conversion.
#include "Internal/RendererContext.h"
#include "Shaders/ScreenShaders.h"
#include <algorithm>
#include <cstring>

namespace
{
inline constexpr const char* kNv12YPS = R"(
Texture2D    g_Canvas;
SamplerState g_Sampler;

struct PSIn
{
    float4 Pos : SV_POSITION;
    float2 UV  : TEXCOORD0;
};

float main(in PSIn i) : SV_TARGET
{
    float3 c = g_Canvas.Sample(g_Sampler, i.UV).rgb;
    float y = (16.0 / 255.0) + (219.0 / 255.0) * (0.2126 * c.r + 0.7152 * c.g + 0.0722 * c.b);
    return saturate(y);
}
)";

inline constexpr const char* kNv12UvPS = R"(
Texture2D    g_Canvas;
SamplerState g_Sampler;

struct PSIn
{
    float4 Pos : SV_POSITION;
    float2 UV  : TEXCOORD0;
};

float2 main(in PSIn i) : SV_TARGET
{
    float3 c = g_Canvas.Sample(g_Sampler, i.UV).rgb;
    float u = (128.0 / 255.0) + (224.0 / 255.0) * (-0.114572 * c.r - 0.385428 * c.g + 0.5 * c.b);
    float v = (128.0 / 255.0) + (224.0 / 255.0) * (0.5 * c.r - 0.454153 * c.g - 0.045847 * c.b);
    return float2(saturate(u), saturate(v));
}
)";

bool EnsureNv12Pipelines(SRRenderer* r)
{
    if (r->Nv12YPso && r->Nv12UvPso)
        return true;

    ShaderCreateInfo sci;
    sci.SourceLanguage = SHADER_SOURCE_LANGUAGE_HLSL;
    sci.EntryPoint     = "main";

    RefCntAutoPtr<IShader> vs, yPs, uvPs;
    sci.Desc.ShaderType = SHADER_TYPE_VERTEX;
    sci.Desc.Name       = "Sparky NV12 VS";
    sci.Source          = kBlitVS;
    SparkyCreateShader(r->Device, sci, &vs);

    sci.Desc.ShaderType = SHADER_TYPE_PIXEL;
    sci.Desc.Name       = "Sparky NV12 Y PS";
    sci.Source          = kNv12YPS;
    SparkyCreateShader(r->Device, sci, &yPs);

    sci.Desc.Name = "Sparky NV12 UV PS";
    sci.Source    = kNv12UvPS;
    SparkyCreateShader(r->Device, sci, &uvPs);

    if (!vs || !yPs || !uvPs)
    {
        g_lastError = "SR_ReadCanvasBegin: could not compile NV12 conversion shaders";
        return false;
    }

    auto makePso = [&](const char* name, IShader* ps, TEXTURE_FORMAT rtvFmt, RefCntAutoPtr<IPipelineState>& pso) {
        GraphicsPipelineStateCreateInfo ci;
        ci.PSODesc.Name                                          = name;
        ci.PSODesc.PipelineType                                  = PIPELINE_TYPE_GRAPHICS;
        ci.GraphicsPipeline.NumRenderTargets                     = 1;
        ci.GraphicsPipeline.RTVFormats[0]                        = rtvFmt;
        ci.GraphicsPipeline.DSVFormat                            = TEX_FORMAT_UNKNOWN;
        ci.GraphicsPipeline.PrimitiveTopology                    = PRIMITIVE_TOPOLOGY_TRIANGLE_LIST;
        ci.GraphicsPipeline.RasterizerDesc.CullMode              = CULL_MODE_NONE;
        ci.GraphicsPipeline.RasterizerDesc.ScissorEnable         = False;
        ci.GraphicsPipeline.DepthStencilDesc.DepthEnable         = False;
        ci.GraphicsPipeline.BlendDesc.RenderTargets[0].BlendEnable = False;
        ci.pVS                                                   = vs;
        ci.pPS                                                   = ps;
        ci.PSODesc.ResourceLayout.DefaultVariableType            = SHADER_RESOURCE_VARIABLE_TYPE_MUTABLE;

        SamplerDesc samp;
        samp.MinFilter = samp.MagFilter = samp.MipFilter = FILTER_TYPE_LINEAR;
        samp.AddressU = samp.AddressV = samp.AddressW = TEXTURE_ADDRESS_CLAMP;
        ImmutableSamplerDesc isamp{SHADER_TYPE_PIXEL, "g_Sampler", samp};
        ci.PSODesc.ResourceLayout.ImmutableSamplers    = &isamp;
        ci.PSODesc.ResourceLayout.NumImmutableSamplers = 1;

        r->Device->CreateGraphicsPipelineState(ci, &pso);
    };

    makePso("Sparky NV12 Y PSO", yPs, TEX_FORMAT_R8_UNORM, r->Nv12YPso);
    makePso("Sparky NV12 UV PSO", uvPs, TEX_FORMAT_RG8_UNORM, r->Nv12UvPso);
    if (!r->Nv12YPso || !r->Nv12UvPso)
    {
        r->Nv12YPso.Release();
        r->Nv12UvPso.Release();
        g_lastError = "SR_ReadCanvasBegin: could not create NV12 conversion pipelines";
        return false;
    }
    return true;
}

bool EnsureNv12Targets(SRRenderer* r, int outW, int outH)
{
    if (r->Nv12YRT && r->Nv12UvRT && r->Nv12W == outW && r->Nv12H == outH)
        return true;

    r->Nv12YRT.Release();
    r->Nv12UvRT.Release();

    TextureDesc yd;
    yd.Name      = "Sparky NV12 Y RT";
    yd.Type      = RESOURCE_DIM_TEX_2D;
    yd.Width     = (Uint32)outW;
    yd.Height    = (Uint32)outH;
    yd.MipLevels = 1;
    yd.Format    = TEX_FORMAT_R8_UNORM;
    yd.Usage     = USAGE_DEFAULT;
    yd.BindFlags = BIND_RENDER_TARGET | BIND_SHADER_RESOURCE;
    r->Device->CreateTexture(yd, nullptr, &r->Nv12YRT);

    TextureDesc uvd = yd;
    uvd.Name        = "Sparky NV12 UV RT";
    uvd.Width       = (Uint32)(outW / 2);
    uvd.Height      = (Uint32)(outH / 2);
    uvd.Format      = TEX_FORMAT_RG8_UNORM;
    r->Device->CreateTexture(uvd, nullptr, &r->Nv12UvRT);

    if (!r->Nv12YRT || !r->Nv12UvRT)
    {
        r->Nv12YRT.Release();
        r->Nv12UvRT.Release();
        r->Nv12W = r->Nv12H = 0;
        g_lastError = "SR_ReadCanvasBegin: could not create NV12 render targets";
        return false;
    }
    r->Nv12W = outW;
    r->Nv12H = outH;
    return true;
}

bool EnsureNv12Srbs(SRRenderer* r)
{
    if (r->Nv12YSrb && r->Nv12UvSrb && r->Nv12BoundCanvas == r->CanvasRT.RawPtr())
        return true;

    r->Nv12YSrb.Release();
    r->Nv12UvSrb.Release();
    r->Nv12YPso->CreateShaderResourceBinding(&r->Nv12YSrb, true);
    r->Nv12UvPso->CreateShaderResourceBinding(&r->Nv12UvSrb, true);
    if (!r->Nv12YSrb || !r->Nv12UvSrb)
    {
        r->Nv12YSrb.Release();
        r->Nv12UvSrb.Release();
        r->Nv12BoundCanvas = nullptr;
        g_lastError = "SR_ReadCanvasBegin: could not create NV12 shader resource bindings";
        return false;
    }

    ITextureView* srv = r->CanvasRT->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE);
    if (auto* varY = r->Nv12YSrb->GetVariableByName(SHADER_TYPE_PIXEL, "g_Canvas"))
        varY->Set(srv);
    if (auto* varUv = r->Nv12UvSrb->GetVariableByName(SHADER_TYPE_PIXEL, "g_Canvas"))
        varUv->Set(srv);
    r->Nv12BoundCanvas = r->CanvasRT.RawPtr();
    return true;
}

bool EnsureStagingTex(SRRenderer* r, RefCntAutoPtr<ITexture>& tex, int w, int h, TEXTURE_FORMAT fmt, const char* name)
{
    if (tex)
    {
        const TextureDesc& d = tex->GetDesc();
        if ((int)d.Width == w && (int)d.Height == h && d.Format == fmt)
            return true;
        tex.Release();
    }
    TextureDesc sd;
    sd.Name           = name;
    sd.Type           = RESOURCE_DIM_TEX_2D;
    sd.Width          = (Uint32)w;
    sd.Height         = (Uint32)h;
    sd.MipLevels      = 1;
    sd.Format         = fmt;
    sd.Usage          = USAGE_STAGING;
    sd.BindFlags      = BIND_NONE;
    sd.CPUAccessFlags = CPU_ACCESS_READ;
    r->Device->CreateTexture(sd, nullptr, &tex);
    if (!tex)
    {
        g_lastError = "SR_ReadCanvasBegin: could not create staging texture";
        return false;
    }
    return true;
}
} // namespace

void SRRenderer::ResetReadback()
{
    bool anyInUse = false;
    for (const AsyncReadSlot& s : ReadbackSlots)
        anyInUse |= s.InUse;
    if (anyInUse && Ctx && !g_deviceLost && !DeviceLost)
        Ctx->WaitForIdle();

    for (AsyncReadSlot& s : ReadbackSlots)
    {
        s.BgraStaging.Release();
        s.YStaging.Release();
        s.UvStaging.Release();
        s.FenceValue = 0;
        s.W = s.H = s.Format = 0;
        s.InUse              = false;
    }
    Nv12YRT.Release();
    Nv12UvRT.Release();
    Nv12YPso.Release();
    Nv12UvPso.Release();
    Nv12YSrb.Release();
    Nv12UvSrb.Release();
    Nv12BoundCanvas = nullptr;
    Nv12W = Nv12H = 0;
    ReadbackFence.Release();
    ReadbackFenceNext = 0;
    ReadbackCursor    = 0;
}

// dst == null: only reports the canvas size. Otherwise copies RtW x RtH BGRA8 pixels, top row first.
SR_API int SR_ReadCanvas(SRRenderer* r, uint8_t* dst, int dstPitch, int dstCapacity, int* width, int* height)
{
    CtxLock ctxLock; // copy, Flush, WaitForIdle and Map on the shared immediate context
    if (r && !r->CanvasValid && !r->Draws.empty() && !g_deviceLost && !r->DeviceLost)
        r->RenderCanvas();
    if (!r || !r->CanvasRT || !r->CanvasValid)
    {
        g_lastError = "SR_ReadCanvas: there is no finished canvas yet (nothing has been drawn)";
        return 0;
    }
    if (g_deviceLost || r->DeviceLost)
    {
        g_lastError = "SR_ReadCanvas: the GPU device is lost";
        return 0;
    }

    const int w = r->RtW, h = r->RtH;
    if (width)
        *width = w;
    if (height)
        *height = h;
    if (!dst)
        return 1;

    const size_t rowBytes = (size_t)w * 4;
    if (w <= 0 || h <= 0 || dstPitch < (int)rowBytes || (size_t)dstCapacity < (size_t)dstPitch * (size_t)(h - 1) + rowBytes)
    {
        g_lastError = "SR_ReadCanvas: the destination buffer is too small";
        return 0;
    }

    // The staging texture: same format and size as the canvas, readable by the CPU
    if (!r->CanvasStaging || r->StagingW != w || r->StagingH != h)
    {
        r->CanvasStaging.Release();
        TextureDesc sd;
        sd.Name           = "Sparky canvas readback";
        sd.Type           = RESOURCE_DIM_TEX_2D;
        sd.Width          = (Uint32)w;
        sd.Height         = (Uint32)h;
        sd.MipLevels      = 1;
        sd.Format         = r->CanvasRT->GetDesc().Format;
        sd.Usage          = USAGE_STAGING;
        sd.BindFlags      = BIND_NONE;
        sd.CPUAccessFlags = CPU_ACCESS_READ;
        r->Device->CreateTexture(sd, nullptr, &r->CanvasStaging);
        if (!r->CanvasStaging)
        {
            g_lastError = "SR_ReadCanvas: could not create the readback texture";
            return 0;
        }
        r->StagingW = w;
        r->StagingH = h;
    }

    // The decoder (VideoDecoder.dll) shares this context and may have changed its state behind Diligent's back
    if (r->Shared || r->D12)
        r->Ctx->InvalidateState();

    CopyTextureAttribs copy(r->CanvasRT, RESOURCE_STATE_TRANSITION_MODE_TRANSITION, r->CanvasStaging, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
    r->Ctx->CopyTexture(copy);
    r->Ctx->Flush();
    r->Ctx->WaitForIdle(); // the copy has to be finished before the staging texture is mapped

    MappedTextureSubresource mapped;
    r->Ctx->MapTextureSubresource(r->CanvasStaging, 0, 0, MAP_READ, MAP_FLAG_NONE, nullptr, mapped);
    if (!mapped.pData)
    {
        g_lastError = "SR_ReadCanvas: could not map the readback texture";
        return 0;
    }

    const uint8_t* src = (const uint8_t*)mapped.pData;
    for (int y = 0; y < h; ++y)
        std::memcpy(dst + (size_t)y * (size_t)dstPitch, src + (size_t)y * (size_t)mapped.Stride, rowBytes);

    r->Ctx->UnmapTextureSubresource(r->CanvasStaging, 0, 0);
    return 1;
}

SR_API void SR_SetCaptureBackBuffer(SRRenderer* r, int enabled)
{
    CtxLock ctxLock;
    if (!r)
        return;
    r->CaptureBackBuffer = enabled != 0;
    if (!r->CaptureBackBuffer)
    {
        r->BackBufferStaging.Release();
        r->BackBufferStagingW = 0;
        r->BackBufferStagingH = 0;
        r->BackBufferCpu.clear();
        r->BackBufferW = 0;
        r->BackBufferH = 0;
    }
}

SR_API int SR_ReadBackBuffer(SRRenderer* r, uint8_t* dst, int dstPitch, int dstCapacity, int* width, int* height)
{
    CtxLock ctxLock;
    if (!r || r->BackBufferW <= 0 || r->BackBufferH <= 0 || r->BackBufferCpu.empty())
    {
        g_lastError = "SR_ReadBackBuffer: no captured backbuffer yet";
        return 0;
    }

    const int w = r->BackBufferW, h = r->BackBufferH;
    if (width)
        *width = w;
    if (height)
        *height = h;
    if (!dst)
        return 1;

    const size_t rowBytes = (size_t)w * 4;
    if (dstPitch < (int)rowBytes || (size_t)dstCapacity < (size_t)dstPitch * (size_t)(h - 1) + rowBytes)
    {
        g_lastError = "SR_ReadBackBuffer: the destination buffer is too small";
        return 0;
    }

    for (int y = 0; y < h; ++y)
        std::memcpy(dst + (size_t)y * (size_t)dstPitch, r->BackBufferCpu.data() + (size_t)y * rowBytes, rowBytes);
    return 1;
}

SR_API void* SR_CopyCanvasToTexture(SRRenderer* r, int* width, int* height)
{
    CtxLock ctxLock;
    if (r && !r->CanvasValid && !r->Draws.empty() && !g_deviceLost && !r->DeviceLost)
        r->RenderCanvas();
    if (!r || !r->CanvasRT || !r->CanvasValid || g_deviceLost || r->DeviceLost)
    {
        g_lastError = "SR_CopyCanvasToTexture: no finished canvas available";
        return nullptr;
    }
    if (!r->D12 && !r->Vk)
        return nullptr; // D3D11 shared mode uses VideoDecoder textures: fall back to CPU path

    const int w = r->RtW, h = r->RtH;
    if (w <= 0 || h <= 0)
        return nullptr;

    TextureDesc td;
    td.Name      = "Sparky nested canvas copy";
    td.Type      = RESOURCE_DIM_TEX_2D;
    td.Width     = (Uint32)w;
    td.Height    = (Uint32)h;
    td.MipLevels = 1;
    td.Format    = r->CanvasRT->GetDesc().Format;
    td.Usage     = USAGE_DEFAULT;
    td.BindFlags = BIND_SHADER_RESOURCE;

    RefCntAutoPtr<ITexture> dstTex;
    r->Device->CreateTexture(td, nullptr, &dstTex);
    if (!dstTex)
    {
        g_lastError = "SR_CopyCanvasToTexture: could not create destination texture";
        return nullptr;
    }

    if (r->Shared || r->D12)
        r->Ctx->InvalidateState();

    CopyTextureAttribs copy(r->CanvasRT, RESOURCE_STATE_TRANSITION_MODE_TRANSITION, dstTex, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
    r->Ctx->CopyTexture(copy);

    if (width)
        *width = w;
    if (height)
        *height = h;
    return dstTex.Detach();
}

SR_API int SR_ReadCanvasBegin(SRRenderer* r, int format, int outW, int outH, int* actualW, int* actualH)
{
    CtxLock ctxLock;
    if (r && !r->CanvasValid && r->CanvasW > 0 && r->CanvasH > 0 && !g_deviceLost && !r->DeviceLost)
        r->RenderCanvas();
    if (!r || !r->CanvasRT || !r->CanvasValid)
    {
        g_lastError = "SR_ReadCanvasBegin: there is no finished canvas yet (nothing has been drawn)";
        return -1;
    }
    if (g_deviceLost || r->DeviceLost)
    {
        g_lastError = "SR_ReadCanvasBegin: the GPU device is lost";
        return -1;
    }

    if (!r->ReadbackFence)
    {
        FenceDesc fd;
        fd.Name = "Sparky async readback fence";
        fd.Type = FENCE_TYPE_CPU_WAIT_ONLY;
        r->Device->CreateFence(fd, &r->ReadbackFence);
        if (!r->ReadbackFence)
        {
            g_lastError = "SR_ReadCanvasBegin: could not create fence";
            return -1;
        }
    }

    const int slotIdx = r->ReadbackCursor;
    r->ReadbackCursor = (r->ReadbackCursor + 1) % SRRenderer::kReadbackRing;
    SRRenderer::AsyncReadSlot& slot = r->ReadbackSlots[slotIdx];
    if (slot.InUse)
    {
        r->ReadbackFence->Wait(slot.FenceValue);
        slot.InUse = false;
    }

    if (r->Shared || r->D12)
        r->Ctx->InvalidateState();

    int w = r->RtW, h = r->RtH;
    if (format == 1)
    {
        w = (outW > 0 ? outW : r->RtW) & ~1;
        h = (outH > 0 ? outH : r->RtH) & ~1;
        w = std::max(2, w);
        h = std::max(2, h);

        if (!EnsureNv12Pipelines(r) || !EnsureNv12Targets(r, w, h) || !EnsureNv12Srbs(r))
            return -1;
        if (!EnsureStagingTex(r, slot.YStaging, w, h, TEX_FORMAT_R8_UNORM, "Sparky NV12 Y staging")
            || !EnsureStagingTex(r, slot.UvStaging, w / 2, h / 2, TEX_FORMAT_RG8_UNORM, "Sparky NV12 UV staging"))
            return -1;

        DrawAttribs da;
        da.NumVertices = 6;

        // Y plane
        {
            ITextureView* rtv = r->Nv12YRT->GetDefaultView(TEXTURE_VIEW_RENDER_TARGET);
            r->Ctx->SetRenderTargets(1, &rtv, nullptr, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
            Viewport vp{0.f, 0.f, (float)w, (float)h, 0.f, 1.f};
            r->Ctx->SetViewports(1, &vp, (Uint32)w, (Uint32)h);
            r->Ctx->SetPipelineState(r->Nv12YPso);
            r->Ctx->CommitShaderResources(r->Nv12YSrb, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
            r->Ctx->Draw(da);
        }

        // UV plane
        {
            ITextureView* rtv = r->Nv12UvRT->GetDefaultView(TEXTURE_VIEW_RENDER_TARGET);
            r->Ctx->SetRenderTargets(1, &rtv, nullptr, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
            Viewport vp{0.f, 0.f, (float)(w / 2), (float)(h / 2), 0.f, 1.f};
            r->Ctx->SetViewports(1, &vp, (Uint32)(w / 2), (Uint32)(h / 2));
            r->Ctx->SetPipelineState(r->Nv12UvPso);
            r->Ctx->CommitShaderResources(r->Nv12UvSrb, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
            r->Ctx->Draw(da);
        }

        CopyTextureAttribs copyY(r->Nv12YRT, RESOURCE_STATE_TRANSITION_MODE_TRANSITION, slot.YStaging, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
        r->Ctx->CopyTexture(copyY);
        CopyTextureAttribs copyUv(r->Nv12UvRT, RESOURCE_STATE_TRANSITION_MODE_TRANSITION, slot.UvStaging, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
        r->Ctx->CopyTexture(copyUv);
    }
    else
    {
        if (w <= 0 || h <= 0)
        {
            g_lastError = "SR_ReadCanvasBegin: invalid canvas dimensions";
            return -1;
        }
        if (!EnsureStagingTex(r, slot.BgraStaging, w, h, r->CanvasRT->GetDesc().Format, "Sparky async BGRA staging"))
            return -1;

        CopyTextureAttribs copy(r->CanvasRT, RESOURCE_STATE_TRANSITION_MODE_TRANSITION, slot.BgraStaging, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
        r->Ctx->CopyTexture(copy);
    }

    const uint64_t fv = ++r->ReadbackFenceNext;
    r->Ctx->EnqueueSignal(r->ReadbackFence, fv);
    r->Ctx->Flush();

    slot.FenceValue = fv;
    slot.W          = w;
    slot.H          = h;
    slot.Format     = format == 1 ? 1 : 0;
    slot.InUse      = true;

    if (actualW)
        *actualW = w;
    if (actualH)
        *actualH = h;
    return slotIdx;
}

SR_API int SR_ReadCanvasFinish(SRRenderer* r, int slotIdx, uint8_t* dst, int dstCapacity)
{
    if (!r || slotIdx < 0 || slotIdx >= SRRenderer::kReadbackRing || !dst)
    {
        g_lastError = "SR_ReadCanvasFinish: invalid argument";
        return 0;
    }

    SRRenderer::AsyncReadSlot& slot = r->ReadbackSlots[slotIdx];
    if (!slot.InUse)
    {
        g_lastError = "SR_ReadCanvasFinish: slot is not in use";
        return 0;
    }

    if (g_deviceLost || r->DeviceLost)
    {
        slot.InUse  = false;
        g_lastError = "SR_ReadCanvasFinish: the GPU device is lost";
        return 0;
    }

    if (r->ReadbackFence)
        r->ReadbackFence->Wait(slot.FenceValue);

    CtxLock ctxLock;
    const int w = slot.W, h = slot.H;
    if (slot.Format == 1)
    {
        const size_t yBytes  = (size_t)w * (size_t)h;
        const size_t uvBytes = (size_t)w * (size_t)(h / 2);
        if ((size_t)dstCapacity < yBytes + uvBytes)
        {
            slot.InUse  = false;
            g_lastError = "SR_ReadCanvasFinish: destination buffer is too small for NV12";
            return 0;
        }

        MappedTextureSubresource mapY;
        r->Ctx->MapTextureSubresource(slot.YStaging, 0, 0, MAP_READ, MAP_FLAG_DO_NOT_WAIT, nullptr, mapY);
        if (!mapY.pData)
            r->Ctx->MapTextureSubresource(slot.YStaging, 0, 0, MAP_READ, MAP_FLAG_NONE, nullptr, mapY);
        if (!mapY.pData)
        {
            slot.InUse  = false;
            g_lastError = "SR_ReadCanvasFinish: could not map NV12 Y staging texture";
            return 0;
        }
        const uint8_t* srcY = (const uint8_t*)mapY.pData;
        for (int y = 0; y < h; ++y)
            std::memcpy(dst + (size_t)y * (size_t)w, srcY + (size_t)y * (size_t)mapY.Stride, (size_t)w);
        r->Ctx->UnmapTextureSubresource(slot.YStaging, 0, 0);

        MappedTextureSubresource mapUv;
        r->Ctx->MapTextureSubresource(slot.UvStaging, 0, 0, MAP_READ, MAP_FLAG_DO_NOT_WAIT, nullptr, mapUv);
        if (!mapUv.pData)
            r->Ctx->MapTextureSubresource(slot.UvStaging, 0, 0, MAP_READ, MAP_FLAG_NONE, nullptr, mapUv);
        if (!mapUv.pData)
        {
            slot.InUse  = false;
            g_lastError = "SR_ReadCanvasFinish: could not map NV12 UV staging texture";
            return 0;
        }
        const uint8_t* srcUv = (const uint8_t*)mapUv.pData;
        uint8_t*       dstUv = dst + yBytes;
        for (int y = 0; y < h / 2; ++y)
            std::memcpy(dstUv + (size_t)y * (size_t)w, srcUv + (size_t)y * (size_t)mapUv.Stride, (size_t)w);
        r->Ctx->UnmapTextureSubresource(slot.UvStaging, 0, 0);
    }
    else
    {
        const size_t rowBytes = (size_t)w * 4;
        if ((size_t)dstCapacity < rowBytes * (size_t)h)
        {
            slot.InUse  = false;
            g_lastError = "SR_ReadCanvasFinish: destination buffer is too small for BGRA";
            return 0;
        }

        MappedTextureSubresource mapped;
        r->Ctx->MapTextureSubresource(slot.BgraStaging, 0, 0, MAP_READ, MAP_FLAG_DO_NOT_WAIT, nullptr, mapped);
        if (!mapped.pData)
            r->Ctx->MapTextureSubresource(slot.BgraStaging, 0, 0, MAP_READ, MAP_FLAG_NONE, nullptr, mapped);
        if (!mapped.pData)
        {
            slot.InUse  = false;
            g_lastError = "SR_ReadCanvasFinish: could not map BGRA staging texture";
            return 0;
        }
        const uint8_t* src = (const uint8_t*)mapped.pData;
        for (int y = 0; y < h; ++y)
            std::memcpy(dst + (size_t)y * rowBytes, src + (size_t)y * (size_t)mapped.Stride, rowBytes);
        r->Ctx->UnmapTextureSubresource(slot.BgraStaging, 0, 0);
    }

    slot.InUse = false;
    return 1;
}

SR_API void SR_ReadCanvasReset(SRRenderer* r)
{
    if (!r)
        return;
    CtxLock ctxLock;
    r->ResetReadback();
}
