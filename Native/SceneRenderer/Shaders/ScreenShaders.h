// ScreenShaders.h: HLSL source strings (kBlitVS, kBlitPS, kOverlayVS, kOverlayPS, kGeoVS, kGeoPS, kHudVS, kHudPS). Split out of the former SceneRenderer.cpp; the code is unchanged.
// Header only: each string is `inline constexpr`, so every module that compiles it shares one copy.
#pragma once

// ---- canvas -> window blit ----
// The layers are composited into an offscreen texture of exactly the project's resolution; this puts that texture into the letterboxed
// area of the window. The sampler (point when enlarging, linear when shrinking) is what makes a low project resolution look pixelated.
inline constexpr const char* kBlitVS = R"(
struct VSOut
{
    float4 Pos : SV_POSITION;
    float2 UV  : TEXCOORD0;
};

void main(in uint id : SV_VertexID, out VSOut o)
{
    float2 q[6];
    q[0] = float2(0, 0); q[1] = float2(1, 0); q[2] = float2(1, 1);
    q[3] = float2(0, 0); q[4] = float2(1, 1); q[5] = float2(0, 1);
    float2 p = q[id];
    o.Pos = float4(p.x * 2.0 - 1.0, 1.0 - p.y * 2.0, 0.0, 1.0); // covers the whole viewport (the letterbox rect)
    o.UV  = p;
}
)";

inline constexpr const char* kBlitPS = R"(
Texture2D    g_Canvas;
SamplerState g_Sampler;

struct PSIn
{
    float4 Pos : SV_POSITION;
    float2 UV  : TEXCOORD0;
};

float4 main(in PSIn i) : SV_TARGET
{
    return float4(g_Canvas.Sample(g_Sampler, i.UV).rgb, 1.0);
}
)";

// ---- viewer overlay (on-screen controls) ----
// One solid quad per draw, given as 4 corners in window pixels. Drawn straight into the swap chain after the canvas blit.
inline constexpr const char* kOverlayVS = R"(
cbuffer OverlayConstants
{
    float4 g_P01;    // corner 0 (xy), corner 1 (zw), window pixels
    float4 g_P23;    // corner 2 (xy), corner 3 (zw)
    float4 g_Color;  // straight alpha
    float4 g_Screen; // xy: window size in pixels
};

struct VSOut
{
    float4 Pos   : SV_POSITION;
    float4 Color : COLOR0;
};

void main(in uint id : SV_VertexID, out VSOut o)
{
    float2 c[4];
    c[0] = g_P01.xy; c[1] = g_P01.zw; c[2] = g_P23.xy; c[3] = g_P23.zw;
    uint ix[6];
    ix[0] = 0; ix[1] = 1; ix[2] = 2; ix[3] = 0; ix[4] = 2; ix[5] = 3;
    float2 p = c[ix[id]];
    o.Pos   = float4(p.x / g_Screen.x * 2.0 - 1.0, 1.0 - p.y / g_Screen.y * 2.0, 0.0, 1.0);
    o.Color = g_Color;
}
)";

inline constexpr const char* kOverlayPS = R"(
struct PSIn
{
    float4 Pos   : SV_POSITION;
    float4 Color : COLOR0;
};

float4 main(in PSIn i) : SV_TARGET
{
    return i.Color;
}
)";

// The overlay is drawn into a multisampled offscreen target (smooth edges), resolved, and put over the window with this: pixel for pixel, premultiplied alpha
// (the quads blended into a cleared target leave premultiplied colour behind). Used with kBlitVS over a full window viewport.
inline constexpr const char* kOverlayCompositePS = R"(
Texture2D g_Overlay;

struct PSIn
{
    float4 Pos : SV_POSITION;
    float2 UV  : TEXCOORD0;
};

float4 main(in PSIn i) : SV_TARGET
{
    return g_Overlay.Load(int3(int2(i.Pos.xy), 0));
}
)";

// ---- scene view: pre-projected geometry (grid, gizmos, selection boxes) ----
// The host (C#) does the projection with the very camera it gave to SR_SetViewCamera, so a vertex is already a clip space position.
inline constexpr const char* kGeoVS = R"(
struct VSIn
{
    float4 Pos : ATTRIB0;
    float4 Col : ATTRIB1;
};

struct VSOut
{
    float4 Pos : SV_POSITION;
    float4 Col : COLOR0;
};

void main(in VSIn i, out VSOut o)
{
    o.Pos = i.Pos;
    o.Col = i.Col;
}
)";

inline constexpr const char* kGeoPS = R"(
struct PSIn
{
    float4 Pos : SV_POSITION;
    float4 Col : COLOR0;
};

float4 main(in PSIn i) : SV_TARGET
{
    return i.Col;
}
)";

// ---- scene view: HUD pictures (toolbar, info cards) in window pixels ----
inline constexpr const char* kHudVS = R"(
cbuffer HudConstants
{
    float4 g_Rect;   // x, y, width, height in window pixels
    float4 g_Screen; // xy: window size in pixels
};

struct VSOut
{
    float4 Pos : SV_POSITION;
    float2 UV  : TEXCOORD0;
};

void main(in uint id : SV_VertexID, out VSOut o)
{
    float2 q[6];
    q[0] = float2(0, 0); q[1] = float2(1, 0); q[2] = float2(1, 1);
    q[3] = float2(0, 0); q[4] = float2(1, 1); q[5] = float2(0, 1);
    float2 p  = q[id];
    float2 px = g_Rect.xy + p * g_Rect.zw;
    o.Pos = float4(px.x / g_Screen.x * 2.0 - 1.0, 1.0 - px.y / g_Screen.y * 2.0, 0.0, 1.0);
    o.UV  = p;
}
)";

inline constexpr const char* kHudPS = R"(
Texture2D    g_Tex;
SamplerState g_Sampler;

struct PSIn
{
    float4 Pos : SV_POSITION;
    float2 UV  : TEXCOORD0;
};

float4 main(in PSIn i) : SV_TARGET
{
    return g_Tex.Sample(g_Sampler, i.UV);
}
)";
