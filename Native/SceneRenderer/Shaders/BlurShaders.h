// BlurShaders.h: HLSL for the GPU Gaussian blur of the "Gaussian Blur" effect (see Frame/GaussianBlur.cpp).
// Everything runs on the GPU as full screen passes into RGBA16F render targets that hold PREMULTIPLIED colour:
//   convert / reduce-first  the layer's picture (BGRA / NV12 / I420 / text target, read through the layer's own bindings) -> premultiplied
//   reduce                  exact 2x2 box reduction of a premultiplied texture (chained while the Gaussian would be wide)
//   blur                    ONE direction of the separable Gaussian, two taps per fetch through the hardware's bilinear filter
// Every pass is compiled as kPSTransitionHead (the shared cbuffer, g_TexA / g_TexB / g_TexC, g_Sampler, Fetch) + kBlurCommon + its own text, with the vertex shader kVS and the
// bindings of an ordinary layer, so a layer's bindings fit these pipelines too.
//
// The per pass parameters travel in the cbuffer that is already there (see Consts in Internal/Types.h):
//   g_Mode   the layout of the source exactly as for an ordinary draw (first passes only)
//   g_FxP[0] x, y = direction of the blur, z = sigma in texels of the INPUT, w = 1: repeat the edge pixels, 0: use only what is inside the picture
//   g_FxP[1] x, y = size of the input texture in texels, z, w = size of the output
#pragma once

inline constexpr const char* kBlurCommon = R"(
// Fetch() with an explicit level: legal inside loops and branches (no derivatives needed)
float4 FetchL(float2 uv)
{
    float4 a = g_TexA.SampleLevel(g_Sampler, uv, 0);
    if (g_Mode.x < -0.5)
    {
        float3 rgb = a.a > 0.0001 ? saturate(a.rgb / a.a) : float3(0, 0, 0);
        return float4(rgb, a.a);
    }
    if (g_Mode.x < 0.5)
        return float4(a.rgb, lerp(1.0, a.a, g_Mode.w));

    float2 c;
    if (g_Mode.x < 1.5)
        c = g_TexB.SampleLevel(g_Sampler, uv, 0).rg;
    else
        c = float2(g_TexB.SampleLevel(g_Sampler, uv, 0).r, g_TexC.SampleLevel(g_Sampler, uv, 0).r);

    float y = (a.r - 16.0 / 255.0) * (255.0 / 219.0);
    c = (c - 128.0 / 255.0) * (255.0 / 224.0);

    float3 rgb;
    if (g_Mode.y > 0.5)
        rgb = float3(y + 1.5748 * c.y, y - 0.1873 * c.x - 0.4681 * c.y, y + 1.8556 * c.x);
    else
        rgb = float3(y + 1.4020 * c.y, y - 0.3441 * c.x - 0.7141 * c.y, y + 1.7720 * c.x);
    return float4(saturate(rgb), 1.0);
}

float4 Premul(float4 s)
{
    return float4(s.rgb * s.a, s.a);
}

// Never true (g_Mode.x is a layout number or -1), but the compiler cannot know: it keeps g_TexA / g_TexB / g_TexC in every pass, so all the blur pipelines
// have the very same resource layout as the layer pipeline and the bindings of a layer fit them.
float4 Touch()
{
    if (g_Mode.x > 100.0)
        return g_TexA.SampleLevel(g_Sampler, float2(0, 0), 0) + g_TexB.SampleLevel(g_Sampler, float2(0, 0), 0) + g_TexC.SampleLevel(g_Sampler, float2(0, 0), 0) + SparkyFxKeep();
    return SparkyFxKeep(); // 0, but keeps g_FxTex0..7 in the layout (see kPSTransitionHead)
}
)";

// Level 0 -> premultiplied (no reduction needed: the Gaussian is narrow; also used to pad an unpadded input into a padded multi-pass source)
inline constexpr const char* kBlurConvertPS = R"(
float4 main(in PSIn i) : SV_TARGET
{
    if (g_FxP[0].x > 0.0 || g_FxP[0].y > 0.0)
    {
        float2 uv = (i.UV - 0.5) * (1.0 + 2.0 * g_FxP[0].xy) + 0.5;
        bool   on = all(uv >= 0.0) && all(uv <= 1.0);
        return (on ? Premul(FetchL(saturate(uv))) : float4(0.0, 0.0, 0.0, 0.0)) + Touch();
    }
    return Premul(FetchL(i.UV)) + Touch();
}
)";

// Level 0 -> level 1 straight from the layer: every output texel is the exact average of the 2x2 source texels around it (four fetches at texel centres)
inline constexpr const char* kBlurReduceFirstPS = R"(
float4 main(in PSIn i) : SV_TARGET
{
    float2 h = 0.5 / max(g_FxP[1].xy, float2(1.0, 1.0));
    float4 s = Premul(FetchL(i.UV + float2(-h.x, -h.y)))
             + Premul(FetchL(i.UV + float2( h.x, -h.y)))
             + Premul(FetchL(i.UV + float2(-h.x,  h.y)))
             + Premul(FetchL(i.UV + float2( h.x,  h.y)));
    return s * 0.25 + Touch();
}
)";

// Level n -> level n + 1: one bilinear fetch at the corner shared by four texels is their exact average
inline constexpr const char* kBlurReducePS = R"(
float4 main(in PSIn i) : SV_TARGET
{
    return g_TexA.SampleLevel(g_Sampler, i.UV, 0) + Touch();
}
)";

// One direction of the Gaussian over a premultiplied texture. Taps t = 1..r are taken in pairs (t, t + 1): one bilinear fetch at the weighted
// centre of the pair, weighted with the sum of the two weights, gives exactly the two-tap result, so a radius of 3 sigma costs about 1.5 sigma fetches per side.
// Edge: repeat = 1 -> the sampler's clamp repeats the border pixels; repeat = 0 -> taps outside the picture are left out and the rest is renormalised.
inline constexpr const char* kBlurPS = R"(
float4 main(in PSIn i) : SV_TARGET
{
    float2 dir   = g_FxP[0].xy;
    float  sigma = max(g_FxP[0].z, 0.05);
    bool   rep   = g_FxP[0].w > 0.5;
    float2 texel = 1.0 / max(g_FxP[1].xy, float2(1.0, 1.0));

    int   r = min((int)ceil(3.0 * sigma), 120);
    float k = -0.5 / (sigma * sigma);

    float4 acc  = g_TexA.SampleLevel(g_Sampler, i.UV, 0);
    float  wsum = 1.0;
    for (int t = 1; t <= r; t += 2)
    {
        float w1 = exp(k * (float)(t * t));
        float w2 = (t + 1 <= r) ? exp(k * (float)((t + 1) * (t + 1))) : 0.0;
        float w  = w1 + w2;
        float o  = ((float)t * w1 + (float)(t + 1) * w2) / w;

        float2 d  = dir * texel * o;
        float2 ua = i.UV + d;
        float2 ub = i.UV - d;
        float  ia = 1.0, ib = 1.0;
        if (!rep)
        {
            ia = (ua.x >= 0.0 && ua.x <= 1.0 && ua.y >= 0.0 && ua.y <= 1.0) ? 1.0 : 0.0;
            ib = (ub.x >= 0.0 && ub.x <= 1.0 && ub.y >= 0.0 && ub.y <= 1.0) ? 1.0 : 0.0;
        }
        acc  += w * (ia * g_TexA.SampleLevel(g_Sampler, ua, 0) + ib * g_TexA.SampleLevel(g_Sampler, ub, 0));
        wsum += w * (ia + ib);
    }
    return acc / wsum + Touch();
}
)";

// Composite the unblurred input (g_TexA, premultiplied) and the blurred result (g_TexB, premultiplied) using the effect's mask in g_FxM[0..3] / g_FxPts.
// g_FxIn.y = picture aspect ratio, g_FxIn.zw = room (inRoomX, inRoomY) around the picture inside the texture.
inline constexpr const char* kBlurMaskCompositePS = R"(
float4 main(in PSIn i) : SV_TARGET
{
    EffectInput e = (EffectInput)0;
    e.uv     = (i.UV - 0.5) * (1.0 + 2.0 * g_FxIn.zw) + 0.5;
    e.aspect = max(g_FxIn.y, 0.0001);
    e.mask0  = g_FxM[0];
    e.mask1  = g_FxM[1];
    e.mask2  = g_FxM[2];
    e.mask3  = g_FxM[3];
    float  cov  = SparkyMaskCoverage(e);
    float4 orig = g_TexA.SampleLevel(g_Sampler, i.UV, 0);
    float4 blur = g_TexB.SampleLevel(g_Sampler, i.UV, 0);
    return lerp(orig, blur, cov) + Touch();
}
)";
