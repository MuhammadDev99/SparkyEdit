// Api/SceneSettings.cpp: scene settings: camera, lights, shadows, fidelity, culling, bulb settings. Split out of the former SceneRenderer.cpp; the code is unchanged.
#include "Internal/RendererContext.h"

// Ray traced bulb shadows (Scene Settings, DiligentRenderer.ApplyBulbShadows). Takes effect on the next frame, for every renderer window.
//   enabled: 1 = bulbs that cast shadows are ray traced, 0 = bulbs cast no shadow
//   maxBulbs: how many bulbs are traced at once, 1..7 (more bulbs = more GPU work; the others cast no shadow)
//   highQuality: -1 = follow the RTX shadow quality slider (default), 1 = traced for every pixel (sharp), 0 = for every 2nd pixel (4x cheaper, a little softer)
//   foliage: 1 = leaves and grass cast bulb shadows, 0 = they do not (cheaper)
//   raysPerPixel: 1..4, rays per pixel and bulb (more = smoother soft shadows)
SR_API void SR_SetBulbShadows(SRRenderer* /*r: the settings are global to every renderer window*/, int enabled, int maxBulbs, int highQuality, int foliage, int raysPerPixel)
{
    g_bsEnabled     = enabled != 0 ? 1 : 0;
    g_bsMaxBulbs    = std::clamp(maxBulbs, 1, 7);
    g_bsHighQuality = highQuality < 0 ? -1 : (highQuality != 0 ? 1 : 0);
    g_bsFoliage     = foliage != 0 ? 1 : 0;
    g_bsRays        = std::clamp(raysPerPixel, 1, 4);
}

// Contact hardening shadows (Scene Settings -> "Contact-hardening shadows"). Takes effect on the next frame, for every renderer window.
//   enabled: 1 = the ray traced sun's shadow edges stay sharp where the shadow touches its caster and soften with the distance (the reduced resolution shadow mask no longer smears them
//            to one constant width), 0 = the mask is filtered up as before.
SR_API void SR_SetContactHardeningShadows(SRRenderer* /*r: the setting is global to every renderer window*/, int enabled)
{
    g_contactHardening = enabled != 0 ? 1 : 0;
}

// ---- 3D ----

SR_API int SR_MeshSupported(SRRenderer* r)
{
    return r && r->MeshReady ? 1 : 0;
}

SR_API const char* SR_MeshError(SRRenderer* r)
{
    return r ? r->MeshError.c_str() : "";
}

// perspectiveDistance: 0 = orthographic camera; > 0 = a perspective camera on +Z looking at the canvas centre, this far from the z = 0 plane (world units).
SR_API void SR_SetCamera(SRRenderer* r, float perspectiveDistance)
{
    if (r)
        r->CameraDistance = perspectiveDistance > 0.f ? perspectiveDistance : 0.f;
}

// Depth of field of the camera (the Camera clip's Depth of Field switch). Perspective cameras only; keeps its values until changed.
//   enabled: 1 = what is nearer or farther than the focus plane is blurred (bokeh, also a near field blur when something comes close to the camera), 0 = off.
//   focusDistance: distance of the plane that is in focus from the camera, world units (> 0).
//   amount: 0..100, how blurred out of focus gets (100 = the farthest background is blurred with a radius of 3 % of the canvas height).
SR_API void SR_SetDepthOfField(SRRenderer* r, int enabled, float focusDistance, float amount)
{
    if (!r)
        return;
    r->DofEnabled       = enabled != 0;
    r->DofFocusDistance = std::isfinite(focusDistance) && focusDistance > 0.f ? focusDistance : 0.f;
    r->DofAmount        = std::isfinite(amount) ? std::clamp(amount, 0.f, 100.f) : 0.f;
}

// The Sky clip (see SceneRenderer.h). Non-finite numbers become 0 so a bad keyframe cannot poison the shader.
SR_API void SR_SetSky(SRRenderer* r, int enabled, const float* packed, int floatCount)
{
    if (!r)
        return;
    constexpr int kSkyFloats = 56;
    if (enabled == 0 || !packed || floatCount < kSkyFloats)
    {
        r->SkyEnabled = false;
        return;
    }
    for (int i = 0; i < kSkyFloats; ++i)
        r->SkyData[i] = std::isfinite(packed[i]) ? packed[i] : 0.f;
    r->SkyEnabled = true;
}

// 1 when the receivers can trace the sun's shadow with the RT cores (D3D12, DXR 1.1, the ray query shaders compiled).
SR_API int SR_RayTracedShadowsSupported(SRRenderer* r)
{
    return r && r->RtShadersOk && r->Rt.Supported() ? 1 : 0;
}

SR_API const char* SR_RayTracedShadowsFrameInfo(SRRenderer* r)
{
    return r ? r->RtDiag.c_str() : "no renderer";
}

// Measuring variant of the ray traced sun (see SRRenderer::RtMode). 0 = as shipped, 16 = true raytraced shadows (no hacks).
SR_API void SR_SetRayTracedShadowsMode(SRRenderer* r, int mode)
{
    if (r)
        r->RtMode = std::clamp(mode, 0, 16);
}

// One line for the perf log: the active variant and what the TLAS holds / the resolution
SR_API const char* SR_RayTracedShadowsBench(SRRenderer* r)
{
    return r ? r->RtBench.c_str() : "no renderer";
}

SR_API const char* SR_RayTracedShadowsStatus(SRRenderer* r)
{
    return r ? r->RtStatus.c_str() : "no renderer";
}

// Ray traced shadows on / off (off or unsupported: nothing casts a shadow). Default on.
SR_API void SR_SetRayTracedShadows(SRRenderer* r, int enabled)
{
    if (r)
        r->RtWanted = enabled != 0;
}

// Shadow cost probe (the host's A/B mode). state: -1 = follow the settings (shadows exactly as the user has them), 0 = Off (everything shadow related is skipped: no caster gather, TLAS, light
// select, pre pass, mask pass, ray queries in the colour shaders), 1 = pre pass only (early Z, nothing else), 2 = Full. Takes effect with the next frame; the GPU times are filed per state.
SR_API void SR_SetShadowCostForce(SRRenderer* r, int state)
{
    if (r)
        r->CostForce = state < 0 ? -1 : std::min(state, 2);
}

// The shadow state of the last recorded frame: 0 off, 1 pre pass only, 2 full.
SR_API int SR_GetShadowCostState(SRRenderer* r)
{
    return r ? r->CostState : 0;
}

SR_API void SR_SetShadows(SRRenderer* r, int enabled, float strength)
{
    if (!r)
        return;
    r->RtSet.Enabled  = enabled != 0;
    r->RtSet.Strength = std::isfinite(strength) ? std::clamp(strength, 0.f, 1.f) : 0.85f;
}

SR_API void SR_SetShadowTypes(SRRenderer* /*r*/, int sunType, int lightType)
{
    g_sunShadowType   = sunType != 0 ? 1 : 0;
    g_lightShadowType = lightType != 0 ? 1 : 0;
}

SR_API void SR_SetFidelity(SRRenderer* r, float shadowSoftness, float shadowBias, float specular)
{
    if (!r)
        return;
    r->RtSet.Softness  = std::isfinite(shadowSoftness) ? std::clamp(shadowSoftness, 0.f, 1.f) : 0.35f;
    r->RtSet.BiasScale = std::isfinite(shadowBias) ? std::clamp(shadowBias, 0.1f, 4.f) : 1.f;
    r->SpecularScale   = std::isfinite(specular) ? std::clamp(specular, 0.f, 3.f) : 1.f;
}

// Culling distance of the Scene Viewer's free camera (world units, 0 = off). Meshes and model parts that lie completely farther than this from
// the camera are not drawn. Has no effect on the camera viewer / the final render.
SR_API void SR_SetCullDistance(SRRenderer* r, float distance)
{
    if (!r)
        return;
    r->CullDistance = std::isfinite(distance) ? std::max(distance, 0.f) : 0.f;
}

// Present interval of the Scene Viewer's free camera: 0 = no vsync (frames are presented as fast as the GPU finishes them, for measuring), 1 = vsync, -1 = back to the default
// (vsync unless SPARKYEDIT_VIEW_PRESENT_INTERVAL says otherwise). No effect on the camera viewer / the final render. Cheap: call it as often as you like.
// 1 while the Scene Viewer's last Present is still running on its presenter thread (a draw now would be skipped): the host leaves the render lock alone and tries again.
SR_API int SR_PresentBusy(SRRenderer* r)
{
    return r && r->PresentInFlight.load() ? 1 : 0;
}

// Diagnostics of the presenter thread (then reset), 24 doubles: v[0] sum and v[1] max of "queued -> Present started" ms, v[2] Presents that began while another renderer's Present was running,
// v[3] their total ms, v[4..7] Presents shorter than 1 / 4 / 8 ms / longer.
SR_API void SR_AsyncPresentDiag(SRRenderer* r, double* v)
{
    if (!r || !v)
        return;
    std::lock_guard<std::mutex> lock(r->AP.Mtx);
    v[0] = r->AP.WakeSumMs;
    v[1] = r->AP.WakeMaxMs;
    v[2] = r->AP.OverlapCount;
    v[3] = r->AP.OverlapMs;
    for (int i = 0; i < 4; ++i)
    {
        v[4 + i]           = r->AP.Bucket[i];
        r->AP.Bucket[i]    = 0;
    }
    r->AP.WakeSumMs = r->AP.WakeMaxMs = r->AP.OverlapMs = 0;
    r->AP.OverlapCount = 0;
    // v[8..12]: Presents by number of frames already queued for the display (not available, 0, 1, 2, 3+); v[13..17]: of those, the ones that took 4 ms or more;
    // v[18..20]: the swap chain's BufferCount, SwapEffect (DXGI_SWAP_EFFECT) and Flags.
    for (int i = 0; i < 5; ++i)
    {
        v[8 + i]  = r->AP.Depth[i];
        v[13 + i] = r->AP.LongByDepth[i];
        r->AP.Depth[i] = r->AP.LongByDepth[i] = 0;
    }
    v[18] = r->AP.DescBuffers;
    v[19] = r->AP.DescEffect;
    v[20] = r->AP.DescFlags;
    v[21] = r->AP.MaxLatency;
}

// Camera viewer: present the frames drawn from now on on the presenter thread (1), or synchronously as before (0). Set around the preview worker's frames, under the host's render lock.
SR_API void SR_SetAsyncPresent(SRRenderer* r, int on)
{
    if (r)
        r->AsyncPresentWanted = on != 0;
}

// Camera viewer: 1 = the frames drawn from now on only fill the canvas texture (no blit to the window, no Present), 0 = normal. Set under the host's render lock around a background read.
SR_API void SR_SetOffscreen(SRRenderer* r, int on)
{
    if (r)
        r->OffscreenOnly = on != 0;
}

// Export: 1 = the frames drawn from now on are the final render (the multi pass effect chain runs its passes at the source's size and never lowers them), 0 = preview. Set under the host's render lock around the export's frame.
SR_API void SR_SetFinalQuality(SRRenderer* r, int on)
{
    if (r)
        r->FinalQuality = on != 0;
}

// Waits (at most ms) until the renderer's last asynchronous Present has finished. Takes no lock: the host calls it OUTSIDE its render lock so the wait does not block the other viewer.
// Returns 1 when idle, 0 on timeout.
SR_API int SR_WaitPresentIdle(SRRenderer* r, int ms)
{
    return !r || r->WaitPresentIdleFor(ms) ? 1 : 0;
}

// Scene Viewer presenter thread: how many Presents finished since the last call, their total and worst duration in ms (then reset). For the lock probe.
SR_API void SR_AsyncPresentStats(SRRenderer* r, double* sumMs, double* maxMs, int* count)
{
    if (!r || !sumMs || !maxMs || !count)
        return;
    std::lock_guard<std::mutex> lock(r->AP.Mtx);
    *sumMs = r->AP.SumMs;
    *maxMs = r->AP.MaxMs;
    *count = r->AP.Count;
    r->AP.SumMs = r->AP.MaxMs = 0;
    r->AP.Count = 0;
}

SR_API void SR_SetViewDrawWhilePresenting(SRRenderer* r, int on)
{
    if (r)
        r->ViewDrawWhilePresenting = on != 0;
}

SR_API void SR_SetViewPresentInterval(SRRenderer* r, int interval)
{
    if (!r)
        return;
    r->ViewPresentInterval = interval < 0 ? -1 : std::min(interval, 4);
}

SR_API void SR_SetLights(SRRenderer* r, const float* ambientRgb, const SRLight* lights, int count)
{
    if (!r)
        return;
    if (ambientRgb)
        for (int i = 0; i < 3; ++i)
            r->Ambient[i] = ambientRgb[i];
    r->Lights.clear();
    if (lights && count > 0)
        r->Lights.assign(lights, lights + std::min(count, kMaxLights));
}
