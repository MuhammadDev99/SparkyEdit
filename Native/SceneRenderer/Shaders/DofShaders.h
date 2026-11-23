// DofShaders.h: HLSL for the camera's Depth of Field (see Frame/DepthOfField.cpp). Two full screen passes over a snapshot of the canvas:
//
//   kDofCocPS     snapshot colour + the canvas depth buffer -> RGBA16F: rgb = the colour, a = the SIGNED circle of confusion in canvas pixels (negative = nearer than the focus plane,
//                 positive = farther). Depth -> distance from the camera is the inverse of the mesh camera of RenderCanvas.cpp (perspective: depth = 0.9 - 0.1 * z / (d - z)):
//                 distance = d / (10 * (1 - depth)), d = the camera's distance from the z = 0 plane. Nothing drawn (depth 1) = infinitely far.
//   kDofGatherPS  scatter-as-gather bokeh: every pixel collects the colour of the pixels around it whose own circle of confusion reaches it. A sample that lies BEHIND the pixel may never be
//                 wider than twice the pixel's own blur, so a sharp object keeps its edge in front of a blurred background, while a blurred object in FRONT of a sharp one spreads over it
//                 (near field blur, the thing you see when something comes close to the camera). The sample pattern is a golden angle spiral turned by a per pixel noise.
//                 HIGH QUALITY: no random noise. Every pixel takes the same spiral but shifted along it by one of 16 ordered phases (a 4x4 Bayer pattern), so a 4x4 block of pixels together
//                 has sampled the disc 16 times more densely than one pixel did. It writes the colour and the pixel's EFFECTIVE blur size (alpha) into a texture of its own.
//   kDofPostPS    the 5x5 filter with weights [1 2 2 2 1] x [1 2 2 2 1]: every phase of the pattern lands in it exactly once, so the pattern cancels and what is left is a smooth disc blur
//                 (the density of ~16x the taps). Neighbours with another blur size are left out (a sharp edge stays sharp), and pixels that are (nearly) in focus pass through untouched.
//
// The parameters travel in the cbuffer that is already there (see Consts in Internal/Types.h):
//   g_FxP[0]   x = focus distance (world units), y = camera distance d (world units), z = blur radius of the farthest background in pixels (R), w = widest near blur as a multiple of R
//   g_FxP[1]   x = number of taps, y = widest radius any pixel can have (pixels), z, w = size of one texel (1 / width, 1 / height)
//   g_Mode.x   never > 100 (it only keeps g_TexA / g_Sampler alive in the passes that do not need them, like Touch() of the blur passes)
// Every pass is compiled as "#define SAMPLES n" + kPSTransitionHead (the shared cbuffer, g_TexA, g_Sampler) + its own text, with the vertex shader kVS.
#pragma once

inline constexpr const char* kDofCocPS = R"(
#if SAMPLES > 1
Texture2DMS<float> g_Depth;
#else
Texture2D<float> g_Depth;
#endif

float4 main(in PSIn i) : SV_TARGET
{
    int2   p   = int2(i.Pos.xy);
    float3 col = g_TexA.Load(int3(p, 0)).rgb;
    if (g_Mode.x > 100.0)
        col += g_TexA.SampleLevel(g_Sampler, i.UV, 0).rgb; // never: keeps the sampler in the pass

    // the NEAREST surface of the pixel (the minimum over its samples): the one the pixel's colour mostly belongs to
    float d = 1.0;
#if SAMPLES > 1
    [unroll] for (int s = 0; s < SAMPLES; ++s)
        d = min(d, g_Depth.Load(p, s));
#else
    d = g_Depth.Load(int3(p, 0));
#endif

    float dist = g_FxP[0].y / (10.0 * max(1.0 - d, 1e-6));          // from the camera, world units (huge where nothing was drawn)
    float t    = (dist - g_FxP[0].x) / max(dist, 1e-4);              // thin lens: 0 in focus, -> 1 far away, negative and growing fast when it comes close
    t          = clamp(t, -g_FxP[0].w, 1.0);
    return float4(col, g_FxP[0].z * t);
}
)";

inline constexpr const char* kDofGatherPS = R"(
static const float kBayer[16] = { 0.0, 8.0, 2.0, 10.0,  12.0, 4.0, 14.0, 6.0,  3.0, 11.0, 1.0, 9.0,  15.0, 7.0, 13.0, 5.0 };

float4 main(in PSIn i) : SV_TARGET
{
    float4 c0   = g_TexA.SampleLevel(g_Sampler, i.UV, 0);
    float  cc   = c0.a;          // this pixel's signed circle of confusion (pixels)
    float  csz  = abs(cc);

    int    taps  = (int)g_FxP[1].x;
    float  rmax  = g_FxP[1].y;
    float2 texel = g_FxP[1].zw;

    // this pixel's place in the 4x4 pattern: the spiral is shifted along its length by a fraction of one step (0..1, 16 different values over a 4x4 block)
    int2   q     = int2(i.Pos.xy) & 3;
    float  phase = (kBayer[q.y * 4 + q.x] + 0.5) / 16.0;

    float3 acc   = c0.rgb;
    float  wsum  = 1.0;
    float  szsum = 0.0;
    [loop] for (int k = 0; k < taps; ++k)
    {
        float  u   = (float)k + phase;
        float  r   = sqrt(u / (float)taps) * rmax;
        float  a   = u * 2.3999632;
        float2 off = float2(cos(a), sin(a)) * r;
        float4 s   = g_TexA.SampleLevel(g_Sampler, i.UV + off * texel, 0);

        float size = abs(s.a);
        if (s.a > cc)                       // the sample is behind this pixel: it may not smear over something sharper than itself
            size = min(size, csz * 2.0);
        float m = smoothstep(r - 0.5, r + 0.5, size);   // 1 where the sample's circle reaches this pixel
        acc   += s.rgb * m;
        wsum  += m;
        szsum += size * m;
    }

    // how blurred the RESULT is: the pixel's own blur, or (in front of a sharp pixel: near field) the mean blur of the samples that reached it
    float ew  = wsum - 1.0;
    float eff = max(csz, (szsum / max(ew, 1e-4)) * saturate(ew));
    return float4(acc / wsum, eff);
}
)";

inline constexpr const char* kDofPostPS = R"(
float4 main(in PSIn i) : SV_TARGET
{
    float4 c   = g_TexA.SampleLevel(g_Sampler, i.UV, 0);
    float  eff = c.a;                                    // the effective blur (pixels) the gather left in alpha
    float  f   = saturate((eff - 1.0) / 4.0);            // 0 = in focus (untouched) -> 1 = blurred enough that the 5x5 filter costs nothing
    if (f <= 0.0)
        return float4(c.rgb, 1.0);

    float2 texel = g_FxP[1].zw;
    static const float kW[5] = { 1.0, 2.0, 2.0, 2.0, 1.0 };   // every one of the 4 phases of the 4x4 pattern gets the same total weight

    float3 acc  = float3(0.0, 0.0, 0.0);
    float  wsum = 0.0;
    [unroll] for (int y = -2; y <= 2; ++y)
    {
        [unroll] for (int x = -2; x <= 2; ++x)
        {
            float4 n    = g_TexA.SampleLevel(g_Sampler, i.UV + float2((float)x, (float)y) * texel, 0);
            float  diff = abs(n.a - eff);
            float  e    = saturate(1.0 - diff / max(1.0, 0.35 * eff));   // a neighbour of another blur size does not mix in
            float  w    = kW[x + 2] * kW[y + 2] * e;
            acc  += n.rgb * w;
            wsum += w;
        }
    }
    float3 col = acc / max(wsum, 1e-4);
    return float4(lerp(c.rgb, col, f), 1.0);
}
)";
