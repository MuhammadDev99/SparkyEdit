// Api/ReadbackApi.cpp: CPU readback of the finished canvas texture (the picture at the project's resolution, BEFORE the letterboxed blit into the
// window: no surround, no viewer overlay). Used by the export (one call per frame) and by "Copy frame" in the viewer.
#include "Internal/RendererContext.h"
#include <cstring>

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
