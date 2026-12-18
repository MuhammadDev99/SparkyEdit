// BlendShaders.h: the HLSL of the blend mode composite (kBlendPS). Header only, like ScreenShaders.h. Used with kBlitVS over the whole canvas (viewport = canvas, so SV_Position is the canvas pixel).
//
// A layer with a Blend Mode (Opacity effect, SR_SetLastDrawBlend) is drawn ALONE into a transparent target (IsoRT, premultiplied colour + alpha, its opacity already in it), the canvas so far is copied
// (AdjSnap), and this shader writes   result = (1 - a) * backdrop + a * Blend(backdrop, source)   back into the canvas (the W3C compositing formula; the canvas is opaque, so backdrop alpha is 1).
// The mode numbers are BlendModes.Names (C#) and SparkyBlend below: Normal, Darken, Multiply, Color Burn, Linear Burn, Lighten, Screen, Color Dodge, Add, Overlay, Soft Light, Hard Light,
// Linear Light, Vivid Light, Pin Light, Difference, Exclusion, Subtract, Divide, Hue, Saturation, Color, Luminosity. Dev/blend_test.py compiles the functions below as C++ and checks them.
// Everything between "BEGIN BLEND FUNCTIONS" and "END BLEND FUNCTIONS" is plain math (no resources): the test extracts exactly that text.
#pragma once

inline constexpr const char* kBlendPS = R"(
Texture2D g_Backdrop;
Texture2D g_Source;
Texture2D g_Matte;

cbuffer BlendConstants
{
    float4 g_Blend; // x = mode (see above), y = matteMode (0..4), z = matteCaptured (0/1)
};

struct PSIn
{
    float4 Pos : SV_POSITION;
    float2 UV  : TEXCOORD0;
};

// BEGIN BLEND FUNCTIONS
float SparkyLum(float3 c) { return dot(c, float3(0.3, 0.59, 0.11)); }

float3 SparkyClipColor(float3 c)
{
    float l = SparkyLum(c);
    float n = min(min(c.r, c.g), c.b);
    float x = max(max(c.r, c.g), c.b);
    if (n < 0.0) c = l + (c - l) * l / (l - n);
    if (x > 1.0) c = l + (c - l) * (1.0 - l) / (x - l);
    return c;
}

float3 SparkySetLum(float3 c, float l) { return SparkyClipColor(c + (l - SparkyLum(c))); }

float SparkySat(float3 c) { return max(max(c.r, c.g), c.b) - min(min(c.r, c.g), c.b); }

float3 SparkySetSat(float3 c, float s)
{
    float mn = min(min(c.r, c.g), c.b);
    float mx = max(max(c.r, c.g), c.b);
    if (mx > mn)
        return (c - mn) * s / (mx - mn);
    return float3(0.0, 0.0, 0.0);
}

float SparkyBurn(float b, float s)
{
    if (b >= 1.0) return 1.0;
    if (s <= 0.0) return 0.0;
    return 1.0 - min(1.0, (1.0 - b) / s);
}

float SparkyDodge(float b, float s)
{
    if (b <= 0.0) return 0.0;
    if (s >= 1.0) return 1.0;
    return min(1.0, b / (1.0 - s));
}

float SparkyHardLight(float b, float s)
{
    return s <= 0.5 ? 2.0 * b * s : 1.0 - 2.0 * (1.0 - b) * (1.0 - s);
}

float SparkySoftLight(float b, float s)
{
    if (s <= 0.5)
        return b - (1.0 - 2.0 * s) * b * (1.0 - b);
    float d = b <= 0.25 ? ((16.0 * b - 12.0) * b + 4.0) * b : sqrt(b);
    return b + (2.0 * s - 1.0) * (d - b);
}

// The separable modes, one channel. b = backdrop, s = source.
float SparkyChannel(int mode, float b, float s)
{
    if (mode == 1)  return min(b, s);                                   // Darken
    if (mode == 2)  return b * s;                                       // Multiply
    if (mode == 3)  return SparkyBurn(b, s);                            // Color Burn
    if (mode == 4)  return max(b + s - 1.0, 0.0);                       // Linear Burn
    if (mode == 5)  return max(b, s);                                   // Lighten
    if (mode == 6)  return b + s - b * s;                               // Screen
    if (mode == 7)  return SparkyDodge(b, s);                           // Color Dodge
    if (mode == 8)  return min(b + s, 1.0);                             // Add
    if (mode == 9)  return SparkyHardLight(s, b);                       // Overlay (Hard Light with the layers swapped)
    if (mode == 10) return SparkySoftLight(b, s);                       // Soft Light
    if (mode == 11) return SparkyHardLight(b, s);                       // Hard Light
    if (mode == 12) return clamp(b + 2.0 * s - 1.0, 0.0, 1.0);          // Linear Light
    if (mode == 13) return s <= 0.5 ? SparkyBurn(b, 2.0 * s) : SparkyDodge(b, 2.0 * s - 1.0); // Vivid Light
    if (mode == 14) return s <= 0.5 ? min(b, 2.0 * s) : max(b, 2.0 * s - 1.0);                // Pin Light
    if (mode == 15) return abs(b - s);                                  // Difference
    if (mode == 16) return b + s - 2.0 * b * s;                         // Exclusion
    if (mode == 17) return max(b - s, 0.0);                             // Subtract
    if (mode == 18) return s <= 0.0 ? 1.0 : min(1.0, b / s);           // Divide
    return s;                                                           // Normal
}

// B(backdrop, source): the blended colour before it is mixed in by the source's alpha. Modes 19..22 are the non separable ones (hue / saturation / colour / luminosity).
float3 SparkyBlend(int mode, float3 b, float3 s)
{
    if (mode == 19) return SparkySetLum(SparkySetSat(s, SparkySat(b)), SparkyLum(b)); // Hue
    if (mode == 20) return SparkySetLum(SparkySetSat(b, SparkySat(s)), SparkyLum(b)); // Saturation
    if (mode == 21) return SparkySetLum(s, SparkyLum(b));                              // Color
    if (mode == 22) return SparkySetLum(b, SparkyLum(s));                              // Luminosity
    return float3(SparkyChannel(mode, b.r, s.r), SparkyChannel(mode, b.g, s.g), SparkyChannel(mode, b.b, s.b));
}
// END BLEND FUNCTIONS

float4 main(in PSIn i) : SV_TARGET
{
    int2   px  = int2(i.Pos.xy);
    float3 cb  = g_Backdrop.Load(int3(px, 0)).rgb;
    float4 src = g_Source.Load(int3(px, 0));      // premultiplied
    int    matteMode = (int)(g_Blend.y + 0.5);
    if (matteMode > 0)
    {
        float4 m = g_Blend.z > 0.5 ? g_Matte.Load(int3(px, 0)) : float4(0.0, 0.0, 0.0, 0.0);
        float  mask = (matteMode == 1) ? saturate(m.a)
                    : (matteMode == 2) ? (1.0 - saturate(m.a))
                    : (matteMode == 3) ? saturate(dot(m.rgb, float3(0.299, 0.587, 0.114)))
                    : (1.0 - saturate(dot(m.rgb, float3(0.299, 0.587, 0.114))));
        src *= mask;
    }
    float  a   = saturate(src.a);
    if (a <= 0.0)
        return float4(cb, 1.0);
    float3 cs = saturate(src.rgb / a);
    float3 bl = SparkyBlend((int)(g_Blend.x + 0.5), cb, cs);
    return float4(lerp(cb, saturate(bl), a), 1.0);
}
)";
