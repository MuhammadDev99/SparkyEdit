// Frame/Lighting.cpp: uploading the scene lights and ray traced shadow settings to the light constant buffer. Split out of the former SceneRenderer.cpp; the code is unchanged.
#include "Internal/RendererContext.h"

void SRRenderer::UpdateLights()
{
    if (!LightCb)
        return;
    MapHelper<LightConsts> cb(Ctx, LightCb, MAP_WRITE, MAP_FLAG_DISCARD);
    std::memset(cb.operator->(), 0, sizeof(LightConsts));
    cb->Ambient[0] = Ambient[0];
    cb->Ambient[1] = Ambient[1];
    cb->Ambient[2] = Ambient[2];
    const int n = std::min((int)Lights.size(), kMaxLights);
    cb->Count[0] = (float)n;
    for (int i = 0; i < n; ++i)
    {
        const SRLight& l = Lights[(size_t)i];
        for (int k = 0; k < 3; ++k)
        {
            cb->Vec[i][k]   = l.VecType[k];
            cb->Color[i][k] = l.ColorIntensity[k] * l.ColorIntensity[3];
        }
        cb->Vec[i][3]   = l.VecType[3];
        cb->Color[i][3] = l.RangePad[0];
    }

    cb->Fidelity[0] = SpecularScale;
    cb->RtInfo[0]   = RtMode == 6 ? -1.f : (float)RtLight; // always set: the memset above would make "light 0" of a zero
    cb->RtInfo2[0]  = (RtMode == 3 || RtMode == 9) ? 1.f : 12.f;
    cb->RtInfo2[1]  = (RtMode == 1 || RtMode == 2 || RtMode == 7) ? 1.f : 0.f;
    cb->RtInfo2[2]  = RtMode == 2 ? 1.f : (RtMode == 4 ? 2.f : 0.f);
    {
        // Shadow mask variants: what the draws that do NOT read the mask (see through surfaces, or everything when the mask pass cannot run) trace themselves
        int  rays = 0, scale = 0;
        bool adaptive = false;
        if (MaskParams(RtMode, rays, adaptive, scale))
        {
            cb->RtInfo2[0] = (float)std::max(rays, 1);
            cb->RtInfo2[1] = adaptive ? 1.f : 0.f;
            cb->RtInfo2[2] = RtMode == 16 ? -1.f : 0.f;
        }
    }
    cb->RtInfo[1]   = RtLight >= 0 ? SunTanHalfAngle() : 0.f;
    cb->RtInfo[2]   = RtSet.BiasScale;
    cb->RtInfo[3]   = RtLight >= 0 ? RtSet.Strength : 0.f;
    // Ray traced bulbs. The softness slider sizes the bulb's glowing ball: at the top it is 3% of the light's Range across its radius, so half way out to the edge of the
    // Range the penumbra is as wide as the sun's (tan 0.06). 0 = a point: one ray, a hard edge.
    {
        int slot = 0; // slot + 1 of every traced bulb, in light order (the mask pass numbers them the same way); at most 7 fit the mask
        for (int i = 0; i < n && slot < 7; ++i)
            if (RtBulbBits & (1u << i))
                (i < 4 ? cb->RtBulbA[i] : cb->RtBulbB[i - 4]) = (float)(++slot);
    }
    cb->RtBulbInfo[0] = BulbBallFraction();
    cb->RtBulbInfo[1] = (float)std::clamp(g_bsRays.load(), 1, 4); // rays per pixel and bulb (1 = the cheapest)
    cb->RtBulbInfo[2] = g_bsFoliage.load() != 0 ? 1.f : 0.f; // 1 (default): leaves / grass cast from the bulb too, traced in the compute mask pass; 0: skipped. (old note: 0 was the build that did not hang): the ray query skips leaves / grass (cheapest); 1: they cast from a bulb too (one texel alpha, at most 8 candidates per ray) - THIS HUNG THE GPU (TDR, then an nvlddmkm.sys bugcheck)
    cb->RtBulbInfo[3] = RtBulbBits ? RtSet.Strength : 0.f;

    cb->SmInfo[0] = (float)SmSunLight;
    cb->SmInfo[1] = SmSunLight >= 0 ? RtSet.Strength : 0.f;
    cb->SmInfo[2] = RtSet.BiasScale;
    cb->SmInfo[3] = RtSet.Softness;
    cb->SmSplits[0] = SmSplits[0];
    cb->SmSplits[1] = SmSplits[1];
    cb->SmSplits[2] = SmSplits[2];
    cb->SmSplits[3] = SunSmSize > 0 ? (1.f / (float)SunSmSize) : 0.f;
    cb->SmTexelWorld[0] = SmTexelWorld[0];
    cb->SmTexelWorld[1] = SmTexelWorld[1];
    cb->SmTexelWorld[2] = SmTexelWorld[2];
    for (int c = 0; c < kSunCascadeCount; ++c)
        std::memcpy(cb->SmLightVP[c], SmLightVP[c].m, sizeof(cb->SmLightVP[c]));
}

void SRRenderer::UpdateLightsCustom(const float* ambientRgb, const std::vector<SRLight>& lights)
{
    if (!LightCb)
        return;
    MapHelper<LightConsts> cb(Ctx, LightCb, MAP_WRITE, MAP_FLAG_DISCARD);
    std::memset(cb.operator->(), 0, sizeof(LightConsts));
    cb->Ambient[0] = ambientRgb ? ambientRgb[0] : 0.26f;
    cb->Ambient[1] = ambientRgb ? ambientRgb[1] : 0.27f;
    cb->Ambient[2] = ambientRgb ? ambientRgb[2] : 0.30f;
    const int n = std::min((int)lights.size(), kMaxLights);
    cb->Count[0] = (float)n;
    for (int i = 0; i < n; ++i)
    {
        const SRLight& l = lights[(size_t)i];
        for (int k = 0; k < 3; ++k)
        {
            cb->Vec[i][k]   = l.VecType[k];
            cb->Color[i][k] = l.ColorIntensity[k] * l.ColorIntensity[3];
        }
        cb->Vec[i][3]   = l.VecType[3];
        cb->Color[i][3] = l.RangePad[0];
    }
    cb->Fidelity[0] = SpecularScale;
    cb->RtInfo[0]   = -1.f; // no ray-traced sun shadow inside a private scene transition block
    cb->SmInfo[0]   = -1.f;
}
