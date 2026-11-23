// TextShadowShaders.h: HLSL for the GPU drop shadow of a text layer (mask -> spread by jump flooding -> downsample -> separable Gaussian).
// Every pass reads its input with Load (exact texels, no filtering) and treats everything outside the pass's region as empty, so the scratch
// textures may be bigger than the region in use and keep stale data outside of it.
// The vertex shaders are kTextVS (mask pass, the text vertex layout) and kBlitVS (the full screen quad of every other pass).
#pragma once

// Mask pass: the union of fill and outline coverage of every glyph, accumulated with "over" (blend ONE, INV_SRC_COLOR into an R16F target).
// Color.a carries the letter's own alpha (letter animation), so a half faded letter casts a half strong shadow.
inline constexpr const char* kTsMaskPS = R"(
Texture2D    g_Atlas;
SamplerState g_Sampler;

struct PSIn
{
    float4 Pos   : SV_POSITION;
    float2 UV    : TEXCOORD0;
    float4 Color : COLOR0;
    float4 Mode  : TEXCOORD1;
};

float4 main(in PSIn i) : SV_TARGET
{
    float4 s = g_Atlas.Sample(g_Sampler, i.UV);
    float  c = saturate(max(s.r, s.g) * i.Color.a);
    return float4(c, c, c, c);
}
)";

// Shared header of the full screen passes.
//   g_A: xy = size of the region this pass writes, zw = size of the region it reads
//   g_B: x = jump flood step, y = sigma (pixels of the source), zw = blur direction
//   g_C: x = spread in pixels
inline constexpr const char* kTsHead = R"(
cbuffer TsConstants
{
    float4 g_A;
    float4 g_B;
    float4 g_C;
};

Texture2D g_Src;
Texture2D g_Mask;

struct PSIn
{
    float4 Pos : SV_POSITION;
    float2 UV  : TEXCOORD0;
};
)";

// The passes below are compiled as kTsHead + their own text.
inline constexpr const char* kTsCopyPS = R"(
float4 main(in PSIn i) : SV_TARGET
{
    int2 p = int2(i.Pos.xy);
    float v = 0.0;
    if (p.x < (int)g_A.x && p.y < (int)g_A.y)
        v = g_Src.Load(int3(p, 0)).r;
    return float4(v, v, v, v);
}
)";

// Seeds of the jump flood: every pixel that is at least half covered is its own seed (its position), the others have none (-1).
inline constexpr const char* kTsSeedPS = R"(
float4 main(in PSIn i) : SV_TARGET
{
    int2 p = int2(i.Pos.xy);
    if (p.x >= (int)g_A.x || p.y >= (int)g_A.y)
        return float4(-1.0, -1.0, 0.0, 0.0);
    float c = g_Src.Load(int3(p, 0)).r;
    if (c >= 0.5)
        return float4((float)p.x, (float)p.y, 0.0, 0.0);
    return float4(-1.0, -1.0, 0.0, 0.0);
}
)";

// One jump flood pass: every pixel takes the nearest seed among the 9 pixels one step away.
inline constexpr const char* kTsJfaPS = R"(
float4 main(in PSIn i) : SV_TARGET
{
    int2   p    = int2(i.Pos.xy);
    int    jump = (int)g_B.x;
    float  best = 1e30;
    float2 bs   = float2(-1.0, -1.0);
    float2 pf   = float2(p);
    for (int dy = -1; dy <= 1; ++dy)
    {
        for (int dx = -1; dx <= 1; ++dx)
        {
            int2 q = p + int2(dx, dy) * jump;
            if (q.x < 0 || q.y < 0 || q.x >= (int)g_A.x || q.y >= (int)g_A.y)
                continue;
            float2 s = g_Src.Load(int3(q, 0)).xy;
            if (s.x < 0.0)
                continue;
            float2 d  = s - pf;
            float  dd = dot(d, d);
            if (dd < best)
            {
                best = dd;
                bs   = s;
            }
        }
    }
    return float4(bs, 0.0, 0.0);
}
)";

// The grown shape: coverage of a pixel = how far its centre lies inside (shape grown by the spread), one pixel wide ramp (anti aliased).
// The distance to the shape is the distance to the nearest seed centre minus how far the true edge lies beyond that centre (coverage - 0.5).
// g_Src = seeds, g_Mask = the mask.
inline constexpr const char* kTsDilatePS = R"(
float4 main(in PSIn i) : SV_TARGET
{
    int2 p = int2(i.Pos.xy);
    float res = 0.0;
    if (p.x < (int)g_A.x && p.y < (int)g_A.y)
    {
        float c  = g_Mask.Load(int3(p, 0)).r;
        float2 s = g_Src.Load(int3(p, 0)).xy;
        res = c;
        if (s.x >= 0.0)
        {
            float cs   = g_Mask.Load(int3(int2(s), 0)).r;
            float dist = length(s - float2(p)) - (cs - 0.5);
            res = max(c, saturate(0.5 + g_C.x - dist));
        }
    }
    return float4(res, res, res, res);
}
)";

// 2x2 box reduction (chained, they make exact 4x4, 8x8 ... boxes).
inline constexpr const char* kTsDownPS = R"(
float4 main(in PSIn i) : SV_TARGET
{
    int2 p = int2(i.Pos.xy);
    float s = 0.0;
    if (p.x < (int)g_A.x && p.y < (int)g_A.y)
    {
        for (int dy = 0; dy < 2; ++dy)
        {
            for (int dx = 0; dx < 2; ++dx)
            {
                int2 q = p * 2 + int2(dx, dy);
                if (q.x < (int)g_A.z && q.y < (int)g_A.w)
                    s += g_Src.Load(int3(q, 0)).r;
            }
        }
        s *= 0.25;
    }
    return float4(s, s, s, s);
}
)";

// One direction of the Gaussian. Outside of the region counts as empty (the weights are normalised over the whole kernel, not over the part inside).
inline constexpr const char* kTsBlurPS = R"(
float4 main(in PSIn i) : SV_TARGET
{
    int2  p     = int2(i.Pos.xy);
    float sigma = max(g_B.y, 0.05);
    float acc   = 0.0;
    if (p.x < (int)g_A.x && p.y < (int)g_A.y)
    {
        int   r    = min((int)ceil(3.0 * sigma), 40);
        int2  dir  = int2((int)g_B.z, (int)g_B.w);
        float k    = -0.5 / (sigma * sigma);
        float wsum = 0.0;
        for (int t = -r; t <= r; ++t)
        {
            float w = exp(k * (float)(t * t));
            wsum += w;
            int2 q = p + dir * t;
            if (q.x < 0 || q.y < 0 || q.x >= (int)g_A.x || q.y >= (int)g_A.y)
                continue;
            acc += w * g_Src.Load(int3(q, 0)).r;
        }
        acc /= wsum;
    }
    return float4(acc, acc, acc, acc);
}
)";
