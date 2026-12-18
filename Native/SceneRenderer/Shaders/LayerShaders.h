// LayerShaders.h: HLSL source strings (kVS, kPS). Split out of the former SceneRenderer.cpp; the code is unchanged.
// Header only: each string is `inline constexpr`, so every module that compiles it shares one copy.
#pragma once

// ---- HLSL ----
// g_Mvp is uploaded row-major (SHADER_COMPILE_FLAG_PACK_MATRIX_ROW_MAJOR), so mul(rowVector, matrix) matches System.Numerics directly.
inline constexpr const char* kVS = R"(
cbuffer Constants
{
    float4x4 g_Mvp;
    float4   g_Mode; // x: 0 = BGRA, 1 = NV12, 2 = I420. y: 1 = BT.709, 0 = BT.601. z: opacity
    float4   g_Trans;   // transition shader only (see kPSTransitionHead): progress, incoming, partner, seed
    float4   g_TParams; // transition shader only: the transition's parameters
    float4   g_TIn;     // transition shader only: x = aspect ratio
    float4   g_FxP[512]; // effect shader only (see kPSEffect*): the parameters of up to kMaxFx chained effects, 16 floats (four float4) each (512 = kMaxFx * 4: keep in step)
    float4   g_FxIn;    // effect shader only: x = time (seconds since the clip's first frame), y = aspect ratio
    float4   g_FxM[512];   // effect shader only: the masks of the chained effects, 16 floats (four float4) each (512 = kMaxFx * 4: keep in step), see SparkyMaskCoverage
    float4   g_FxPts[512]; // effect shader only: polygon vertices of the Custom masks, two per float4 (512 = kMaskPoolPoints / 2: keep in step)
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
    float2 p = q[id];
    float2 local = float2(p.x - 0.5, 0.5 - p.y); // picture top = +Y (world is Y up)
    o.Pos = mul(float4(local, 0.0, 1.0), g_Mvp);
    o.UV  = p;
}
)";

// Stage 10: the vertex shader of a DEPTH MESH (a picture of the 3D scene drawn as a displaced grid, Frame/DepthGrid.cpp). Same constant buffer, outputs and pixel shader as kVS, so every resource binding of a
// layer fits it. The vertex number tells where on the picture a vertex is; the one vertex stream (z, ATTRIB0) pushes it out of the picture's plane (the layer's unit, the model matrix scales it like x and y).
// The grid size travels in g_TIn.x / .y (a transition's input, never used together with a depth mesh).
inline constexpr const char* kVSDepthGrid = R"(
cbuffer Constants
{
    float4x4 g_Mvp;
    float4   g_Mode;
    float4   g_Trans;
    float4   g_TParams;
    float4   g_TIn;     // depth grid: x = cells across, y = cells down
    float4   g_FxP[512];
    float4   g_FxIn;
    float4   g_FxM[512];
    float4   g_FxPts[512];
};

struct VSOut
{
    float4 Pos : SV_POSITION;
    float2 UV  : TEXCOORD0;
};

void main(in uint id : SV_VertexID, in float z : ATTRIB0, out VSOut o)
{
    uint   cols  = (uint)max(g_TIn.x + 0.5, 1.0);
    uint   rows  = (uint)max(g_TIn.y + 0.5, 1.0);
    uint   ix    = id % (cols + 1u);
    uint   iy    = id / (cols + 1u);
    float2 p     = float2((float)ix / (float)cols, (float)iy / (float)rows);
    float2 local = float2(p.x - 0.5, 0.5 - p.y); // picture top = +Y, as in kVS
    o.Pos = mul(float4(local, z, 1.0), g_Mvp);
    o.UV  = p;
}
)";

inline constexpr const char* kPS = R"(
cbuffer Constants
{
    float4x4 g_Mvp;
    float4   g_Mode;
    float4   g_Trans;
    float4   g_TParams;
    float4   g_TIn;
    float4   g_FxP[512];
    float4   g_FxIn;
    float4   g_FxM[512];
    float4   g_FxPts[512];
};

Texture2D    g_TexA; // BGRA picture, or the Y plane
Texture2D    g_TexB; // UV plane (NV12) or U plane (I420)
Texture2D    g_TexC; // V plane (I420)
Texture2DArray g_FxTex0; // effect image sets (see Frame/EffectTextures.cpp): dynamic, rebound by the host when an image set is loaded. Never part of a layer's own picture.
Texture2DArray g_FxTex1;
Texture2DArray g_FxTex2;
Texture2DArray g_FxTex3;
Texture2DArray g_FxTex4;
Texture2DArray g_FxTex5;
Texture2DArray g_FxTex6;
Texture2DArray g_FxTex7;
Texture2D g_AuxDepth; // Stage 05: the depth picture of the layer's source (255 = nearest, see FetchDepth); dynamic, bound per draw (SR_SetLastDrawAux), a 1x1 placeholder otherwise
Texture2D g_AuxMatte; // Stage 05: a matte picture of the layer's source (same binding); the 1x1 placeholder when there is none
Texture2D g_AuxBackdrop; // Stage 07: a copy of the canvas under the layer (a rectangle, full mip chain); dynamic, bound by the draw that asked (BindBackdrop), a 1x1 placeholder otherwise
Texture2DArray g_AuxTime; // Stage 08: the clip's source pictures of the effects' time window (one slice per frame, see kPSTimeDecl); dynamic, bound per draw (BindTemporal), a 1x1 placeholder otherwise
StructuredBuffer<float4> g_FxPX; // EXTENDED effect parameters (floats 16..127 of an effect, see SparkyParam): ONE structured buffer of kMaxFx * kFxExtVec4 float4, dynamic, written per draw by UploadFxExt (Frame/EffectTextures.cpp)
SamplerState g_Sampler;

// Never true (g_Mode.x is a layout number or -1), but the compiler cannot know: it keeps g_FxTex0..7 and g_FxPX in every shader built on this head, so all of them have the very same
// resource layout as the layer pipeline and the bindings of a layer fit them (an unused resource is dropped from a shader's layout). Same trick as Touch() in BlurShaders.h.
float4 SparkyFxKeep()
{
    if (g_Mode.x > 100.0)
        return g_FxTex0.SampleLevel(g_Sampler, float3(0, 0, 0), 0) + g_FxTex1.SampleLevel(g_Sampler, float3(0, 0, 0), 0) + g_FxTex2.SampleLevel(g_Sampler, float3(0, 0, 0), 0) + g_FxTex3.SampleLevel(g_Sampler, float3(0, 0, 0), 0)
             + g_FxTex4.SampleLevel(g_Sampler, float3(0, 0, 0), 0) + g_FxTex5.SampleLevel(g_Sampler, float3(0, 0, 0), 0) + g_FxTex6.SampleLevel(g_Sampler, float3(0, 0, 0), 0) + g_FxTex7.SampleLevel(g_Sampler, float3(0, 0, 0), 0)
             + g_AuxDepth.SampleLevel(g_Sampler, float2(0, 0), 0) + g_AuxMatte.SampleLevel(g_Sampler, float2(0, 0), 0) + g_AuxBackdrop.SampleLevel(g_Sampler, float2(0, 0), 0) + g_AuxTime.SampleLevel(g_Sampler, float3(0, 0, 0), 0)
             + g_FxPX[0];
    return float4(0, 0, 0, 0);
}

struct PSIn
{
    float4 Pos : SV_POSITION;
    float2 UV  : TEXCOORD0;
};

float4 main(in PSIn i) : SV_TARGET
{
    float4 a = g_TexA.Sample(g_Sampler, i.UV);
    if (g_Mode.x > 2.5)
        return float4(0, 0, 0, g_Mode.z) + SparkyFxKeep(); // canvas background (SparkyFxKeep() is 0: it only keeps the effect image sets in the layout)
    if (g_Mode.x < -0.5)
    {
        float alpha = g_Mode.z * a.a; // premultiplied offscreen text render target -> straight alpha
        if (alpha < 0.004)
            discard;
        float3 rgb = a.a > 0.0001 ? saturate(a.rgb / a.a) : float3(0, 0, 0);
        return float4(rgb, alpha);
    }
    if (g_Mode.x < 0.5)
    {
        float alpha = g_Mode.z * lerp(1.0, a.a, g_Mode.w); // g_Mode.w = 1: the picture has its own (straight) alpha
        if (alpha < 0.004)
            discard; // nothing to see: and in the depth tested pipeline it must not hide what is behind it either
        return float4(a.rgb, alpha);
    }

    float2 c;
    if (g_Mode.x < 1.5)
        c = g_TexB.Sample(g_Sampler, i.UV).rg;
    else
        c = float2(g_TexB.Sample(g_Sampler, i.UV).r, g_TexC.Sample(g_Sampler, i.UV).r);

    // limited range (16..235 / 16..240) to full range
    float y = (a.r - 16.0 / 255.0) * (255.0 / 219.0);
    c = (c - 128.0 / 255.0) * (255.0 / 224.0); // c.x = Cb (U), c.y = Cr (V)

    float3 rgb;
    if (g_Mode.y > 0.5)
        rgb = float3(y + 1.5748 * c.y, y - 0.1873 * c.x - 0.4681 * c.y, y + 1.8556 * c.x); // BT.709
    else
        rgb = float3(y + 1.4020 * c.y, y - 0.3441 * c.x - 0.7141 * c.y, y + 1.7720 * c.x); // BT.601
    return float4(saturate(rgb), g_Mode.z);
}
)";

// ---- Shader transitions ----
// A transition's .hlsl defines  float4 Transition(TransitionInput t)  and nothing else. The host builds the pixel shader as
//     kPSTransitionHead + <the transition's source> + kPSTransitionMain
// and draws the layer with it instead of kPS. Every layer of the transition runs it: the outgoing clip (t.incoming = 0) and the incoming one
// (t.incoming = 1), the incoming drawn over the outgoing one. Fetch() gives the layer's own picture (YUV already converted) at any uv,
// so a transition can displace, split channels, blur, ... The returned alpha is multiplied by the layer's opacity.
//
// Same resources and cbuffer layout as kPS (so the layer slots' SRBs fit this pipeline too).
inline constexpr const char* kPSTransitionHead = R"(
cbuffer Constants
{
    float4x4 g_Mvp;
    float4   g_Mode;
    float4   g_Trans;
    float4   g_TParams;
    float4   g_TIn;
    float4   g_FxP[512];
    float4   g_FxIn;
    float4   g_FxM[512];
    float4   g_FxPts[512];
};

Texture2D    g_TexA;
Texture2D    g_TexB;
Texture2D    g_TexC;
Texture2DArray g_FxTex0; // effect image sets (see Frame/EffectTextures.cpp): dynamic, rebound by the host when an image set is loaded. Never part of a layer's own picture.
Texture2DArray g_FxTex1;
Texture2DArray g_FxTex2;
Texture2DArray g_FxTex3;
Texture2DArray g_FxTex4;
Texture2DArray g_FxTex5;
Texture2DArray g_FxTex6;
Texture2DArray g_FxTex7;
Texture2D g_AuxDepth; // Stage 05: the depth picture of the layer's source (255 = nearest, see FetchDepth); dynamic, bound per draw (SR_SetLastDrawAux), a 1x1 placeholder otherwise
Texture2D g_AuxMatte; // Stage 05: a matte picture of the layer's source (same binding); the 1x1 placeholder when there is none
Texture2D g_AuxBackdrop; // Stage 07: a copy of the canvas under the layer (a rectangle, full mip chain); dynamic, bound by the draw that asked (BindBackdrop), a 1x1 placeholder otherwise
Texture2DArray g_AuxTime; // Stage 08: the clip's source pictures of the effects' time window (one slice per frame, see kPSTimeDecl); dynamic, bound per draw (BindTemporal), a 1x1 placeholder otherwise
StructuredBuffer<float4> g_FxPX; // EXTENDED effect parameters (floats 16..127 of an effect, see SparkyParam): ONE structured buffer of kMaxFx * kFxExtVec4 float4, dynamic, written per draw by UploadFxExt (Frame/EffectTextures.cpp)
SamplerState g_Sampler;

// Never true (g_Mode.x is a layout number or -1), but the compiler cannot know: it keeps g_FxTex0..7 and g_FxPX in every shader built on this head, so all of them have the very same
// resource layout as the layer pipeline and the bindings of a layer fit them (an unused resource is dropped from a shader's layout). Same trick as Touch() in BlurShaders.h.
float4 SparkyFxKeep()
{
    if (g_Mode.x > 100.0)
        return g_FxTex0.SampleLevel(g_Sampler, float3(0, 0, 0), 0) + g_FxTex1.SampleLevel(g_Sampler, float3(0, 0, 0), 0) + g_FxTex2.SampleLevel(g_Sampler, float3(0, 0, 0), 0) + g_FxTex3.SampleLevel(g_Sampler, float3(0, 0, 0), 0)
             + g_FxTex4.SampleLevel(g_Sampler, float3(0, 0, 0), 0) + g_FxTex5.SampleLevel(g_Sampler, float3(0, 0, 0), 0) + g_FxTex6.SampleLevel(g_Sampler, float3(0, 0, 0), 0) + g_FxTex7.SampleLevel(g_Sampler, float3(0, 0, 0), 0)
             + g_AuxDepth.SampleLevel(g_Sampler, float2(0, 0), 0) + g_AuxMatte.SampleLevel(g_Sampler, float2(0, 0), 0) + g_AuxBackdrop.SampleLevel(g_Sampler, float2(0, 0), 0) + g_AuxTime.SampleLevel(g_Sampler, float3(0, 0, 0), 0)
             + g_FxPX[0];
    return float4(0, 0, 0, 0);
}

struct PSIn
{
    float4 Pos : SV_POSITION;
    float2 UV  : TEXCOORD0;
};

// The layer's picture at uv: rgb and its alpha (1 unless the picture carries its own, see g_Mode.w). Clamp addressing.
float4 Fetch(float2 uv)
{
    float4 a = g_TexA.Sample(g_Sampler, uv);
    if (g_Mode.x < -0.5)
    {
#ifdef SPARKY_HDR_FETCH
        float3 rgb = a.a > 0.0001 ? a.rgb / a.a : float3(0, 0, 0);            // `sparky:linear` effects / transitions: the pass texture is RGBA16F, values above 1.0 (glow, light) stay
#else
        float3 rgb = a.a > 0.0001 ? saturate(a.rgb / a.a) : float3(0, 0, 0); // everything else: clamped, exactly as it always was
#endif
        return float4(rgb, a.a);
    }
    if (g_Mode.x < 0.5)
        return float4(a.rgb, lerp(1.0, a.a, g_Mode.w));

    float2 c;
    if (g_Mode.x < 1.5)
        c = g_TexB.Sample(g_Sampler, uv).rg;
    else
        c = float2(g_TexB.Sample(g_Sampler, uv).r, g_TexC.Sample(g_Sampler, uv).r);

    float y = (a.r - 16.0 / 255.0) * (255.0 / 219.0);
    c = (c - 128.0 / 255.0) * (255.0 / 224.0);

    float3 rgb;
    if (g_Mode.y > 0.5)
        rgb = float3(y + 1.5748 * c.y, y - 0.1873 * c.x - 0.4681 * c.y, y + 1.8556 * c.x);
    else
        rgb = float3(y + 1.4020 * c.y, y - 0.3441 * c.x - 0.7141 * c.y, y + 1.7720 * c.x);
    return float4(saturate(rgb), 1.0);
}

struct TransitionInput
{
    float2 uv;        // 0..1 over the picture, y down
    float  progress;  // 0 = the transition just began, 1 = it is done
    float  incoming;  // 1 = this layer is the clip arriving, 0 = the one leaving
    float  partner;   // 1 = the other clip of the cut is drawn as well (a Between transition), 0 = this clip is alone (Head / Tail)
    float  seed;      // 0..1, the same for both layers of one transition: use it to make the two sides agree on a random pattern
    float  aspect;    // picture width / height
    float4 values;    // the transition's parameters, in the order its .sptrans declares them
    float2 screen;       // 0..1 over the whole CANVAS, y down: the same point on screen for both clips of a cut, whatever their size or position
    float  screenAspect; // canvas width / height
    float  cover;        // 1 = the arriving clip hides the leaving one completely (the leaving one may stay solid underneath), 0 = it does not (the leaving one must go away by itself)
    float4 toUv;         // how this clip's own uv changes when screen changes: uv = t.uv + (dot(toUv.xy, ds), dot(toUv.zw, ds)); use ScreenToUv()
};

// Builds the input of this pixel. t.uv / t.aspect are the clip's OWN picture (sample it with Fetch); t.screen / t.screenAspect are the canvas:
// a transition that sweeps, opens or dissolves ACROSS THE SCREEN (wipes, iris, blocks) measures in t.screen so that a clip that is smaller than the canvas, moved or
// scaled is cut by the same edge as the clip it meets. Must be called from the top of main (it uses derivatives).
TransitionInput MakeTransitionInput(PSIn i)
{
    TransitionInput t;
    t.uv       = i.UV;
    t.progress = g_Trans.x;
    t.incoming = g_Trans.y;
    t.partner  = g_Trans.z;
    t.seed     = g_Trans.w;
    t.aspect   = g_TIn.x;
    t.values   = g_TParams;

    float2 canvas  = max(float2(g_TIn.y, g_TIn.z), float2(1.0, 1.0));
    t.screen       = i.Pos.xy / canvas;
    t.screenAspect = canvas.x / canvas.y;
    t.cover        = g_TIn.w;

    // d(screen)/d(pixel) and d(uv)/d(pixel) give d(uv)/d(screen), also for a layer that is turned or seen in perspective (it is then right locally)
    float2 sx = ddx(t.screen);
    float2 sy = ddy(t.screen);
    float2 ux = ddx(i.UV);
    float2 uy = ddy(i.UV);
    float  det = sx.x * sy.y - sy.x * sx.y;
    t.toUv = float4(1.0, 0.0, 0.0, 1.0);
    if (abs(det) > 1e-12)
    {
        float k   = 1.0 / det;
        float m00 = sy.y * k,  m01 = -sy.x * k;
        float m10 = -sx.y * k, m11 = sx.x * k;
        t.toUv = float4(ux.x * m00 + uy.x * m10, ux.x * m01 + uy.x * m11,
                        ux.y * m00 + uy.y * m10, ux.y * m01 + uy.y * m11);
    }
    return t;
}

// The point of THIS clip's picture (uv) that sits at the canvas point s (0..1). Outside 0..1 = outside the clip.
float2 ScreenToUv(TransitionInput t, float2 s)
{
    float2 d = s - t.screen;
    return t.uv + float2(dot(t.toUv.xy, d), dot(t.toUv.zw, d));
}

// Parameter i of a layer transition (0..127): 0..3 = t.values (g_TParams), 4..15 = g_FxP[1..3], 16..127 = g_FxPX[0..27].
float SparkyParam(TransitionInput t, int i)
{
    if (i < 0 || i >= 128)
        return 0.0;
    if (i < 4)
        return t.values[i];
    if (i < 16)
        return g_FxP[i >> 2][i & 3];
    return g_FxPX[(i - 16) >> 2][i & 3];
}
)";

inline constexpr const char* kPSTransitionMain = R"(
float4 main(in PSIn i) : SV_TARGET
{
    if (g_Mode.x > 2.5)
        return float4(0, 0, 0, g_Mode.z) + SparkyFxKeep(); // canvas background (SparkyFxKeep() is 0: it only keeps the effect image sets in the layout)

    TransitionInput t = MakeTransitionInput(i);

    float4 o = Transition(t);
    float alpha = g_Mode.z * o.a;
    if (alpha < 0.004)
        discard;
    return float4(o.rgb, alpha);
}
)";

// Stage 04: the image set helpers (FxMirror ... FxTexAutoLod) are ONE text shared by the effect declaration and by every transition that declares textures (kPSFxTexHelpers).
// A macro, not a constant, so kPSEffectDecl stays one literal of adjacent pieces: its text is byte for byte what it was before.
#define SPARKY_FX_TEX_HELPERS_TEXT R"(// ---- Effect image sets (the "textures" of a .speffect) ----
// An effect that lists "textures" in its .speffect gets each image set as a Texture2DArray (one slice per image, R8 or RGBA8, a full mip chain, hardware filtered). The host defines one macro per set at the top of the
// effect's source: SPARKY_TEX_<NAME> (the NAME of the set in capitals) is that array. Images come from Resources/EffectTextures/<folder>/ next to the exe, loaded once (Frame/EffectTextures.cpp): no decode and no
// extra pass while playing, a sample costs one texture fetch inside the effect's own pass. A set that is not loaded is a 1x1 array (FxTexSize = 1).
// uv is in image units (0..1 over one image); outside it the image is MIRRORED (continuous, and exactly what clamp addressing gives at the very edge, so there is no seam and no extra sampler is needed).
float FxMirror(float x)
{
    float t = x - 2.0 * floor(x * 0.5);
    return t > 1.0 ? 2.0 - t : t;
}

float2 FxMirror2(float2 uv)
{
    return float2(FxMirror(uv.x), FxMirror(uv.y));
}

int FxTexLayers(Texture2DArray t)
{
    uint w, h, n;
    t.GetDimensions(w, h, n);
    return (int)n;
}

float2 FxTexSize(Texture2DArray t)
{
    uint w, h, n;
    t.GetDimensions(w, h, n);
    return float2((float)w, (float)h);
}

// The image `slice` (clamped to the set) at uv, at mip level `lod` (SampleLevel: legal inside branches and loops).
float4 FxTexLod(Texture2DArray t, float2 uv, int slice, float lod)
{
    uint w, h, n;
    t.GetDimensions(w, h, n);
    return t.SampleLevel(g_Sampler, float3(FxMirror2(uv), (float)clamp(slice, 0, (int)n - 1)), lod);
}

// The mip level at which the images show 1:1 on screen when sampled at imageUv. Call it from the top of Effect (it uses derivatives), once, and pass the result to FxTexLod.
float FxTexAutoLod(Texture2DArray t, float2 imageUv)
{
    float2 texels = FxTexSize(t);
    float2 dx     = ddx(imageUv) * texels;
    float2 dy     = ddy(imageUv) * texels;
    return max(0.0, 0.5 * log2(max(max(dot(dx, dx), dot(dy, dy)), 1.0e-8)));
}

)"
inline constexpr const char* kPSFxTexHelpers = SPARKY_FX_TEX_HELPERS_TEXT;

// ---- Stage 05: depth and matte for EFFECTS (markers `// sparky:depth`, `// sparky:matte`) ----
// Added to a pass shader only when some effect of the pass carries one of the markers (SparkySourceUsesAux, Shaders/SparkyStdUse.h): everything else compiles exactly as before.
// THE LAYOUT: g_AuxDepth / g_AuxMatte are declared in every head that shares the layer layout (next to g_FxTex0..7) and kept alive by SparkyFxKeep(); they are DYNAMIC variables bound per draw (BindDrawAux), 1x1 placeholders otherwise.
// The aux pictures belong to the layer's SOURCE and are in PICTURE space (uv 0..1 over the picture, the same uv as Fetch in picture units), so they need no padding transform: a pass in padded space
// hands the effect picture units already, and outside 0..1 the picture has no depth (far) and no matte (background).
// The host says what exists through g_TParams (a transition's inputs, unused in every effect pass; FillAuxConsts in Internal/Types.h):
//     g_TParams.x = 1 when g_AuxDepth holds the source's depth picture          g_TParams.y = 1 when the matte is the ALPHA of the effect's input picture (roto cut-outs, keyed footage, PNG cut-outs), 2 when g_AuxMatte holds a matte picture
// The depth picture is what the Depth panel makes: a gray picture where 255 = nearest. FetchDepth turns it round: 0 = near ... 1 = far. Without depth every function degrades quietly:
// FetchDepth = 0.5, DepthNormal = facing the viewer, HasDepth() = 0. An effect should look at HasDepth() / HasMatte() and then do nothing (or something plain) instead of something wrong.
inline constexpr const char* kPSAuxDecl = R"(
float HasDepth() { return g_TParams.x > 0.5 ? 1.0 : 0.0; }
float HasMatte() { return g_TParams.y > 0.5 ? 1.0 : 0.0; }

// 0 = near ... 1 = far. Bilinear, clamped; far outside the picture; 0.5 when the source has no depth.
float FetchDepth(float2 uv)
{
    float d      = 1.0 - g_AuxDepth.SampleLevel(g_Sampler, saturate(uv), 0).r;
    bool  inside = all(uv >= 0.0) && all(uv <= 1.0);
    d            = g_TParams.x > 0.5 ? d : 0.5;
    return inside ? d : 1.0;
}

// 1 = subject, 0 = background, soft edges. Alpha of the input picture, or the matte picture; 0 when neither exists.
float FetchMatte(float2 uv)
{
    float a      = Fetch(uv).a;                                            // (both taps always run: no texture fetch inside a divergent branch)
    float m      = g_AuxMatte.SampleLevel(g_Sampler, saturate(uv), 0).r;
    bool  inside = all(uv >= 0.0) && all(uv <= 1.0);
    float v      = g_TParams.y > 1.5 ? m : (g_TParams.y > 0.5 ? a : 0.0);
    return inside ? v : 0.0;
}

// The surface normal of the depth picture, view space: x right, y UP, z toward the viewer (flat = (0, 0, 1)). The surface is a relief whose nearest point stands `relief` picture heights
// above its farthest point (0.15 is a gentle bas-relief, 0.5 is deep). Central differences over a wide, 1-2-1 weighted FetchDepth kernel (taps on a 480 row grid, see the 3 argument overload): a depth picture has only 256 steps (8 bit) and comes from a lossy video,
// the smoothing keeps lit surfaces from stair stepping and blocks. Without depth the normal is (0, 0, 1).
// `reach` = the half width of the filter in steps of the 480 row grid (1 = sharp and noisy, 5 = default, 10 = very soft). The slope is a central difference at +-smooth with the three rows / columns
// across it weighted 1-2-1: a wide, separable-like kernel that averages away the 8 bit steps AND the block noise of the lossy depth video (16 px macroblocks), which a 2 tap filter only turns into stripes.
float3 DepthNormal(float2 uv, float relief, float reach)
{
    float  s  = clamp(reach, 1.0, 16.0);
    float  h  = 1.0 / 480.0;                                  // one step in picture heights
    float2 sx = float2(h * s / max(g_FxIn.y, 0.0001), 0.0);   // the reach along x in uv (the picture is g_FxIn.y times wider than tall)
    float2 sy = float2(0.0, h * s);
    float2 px = sx * 0.75;                                    // spread across the difference
    float2 py = sy * 0.75;
    float gx = 0.25 * ((FetchDepth(uv + sx - py) - FetchDepth(uv - sx - py))
                     + (FetchDepth(uv + sx + py) - FetchDepth(uv - sx + py)))
             + 0.5  *  (FetchDepth(uv + sx)      - FetchDepth(uv - sx));
    float gy = 0.25 * ((FetchDepth(uv + sy - px) - FetchDepth(uv - sy - px))
                     + (FetchDepth(uv + sy + px) - FetchDepth(uv - sy + px)))
             + 0.5  *  (FetchDepth(uv + sy)      - FetchDepth(uv - sy));
    // height = -relief * depth (near = high); slope over the 2 s step distance; normal = (-dh/dx, -dh/dy, 1), y UP
    float  k  = relief / (2.0 * s * h);
    return normalize(float3(gx * k, -gy * k, 1.0));
}
float3 DepthNormal(float2 uv, float relief) { return DepthNormal(uv, relief, 5.0); }
float3 DepthNormal(float2 uv) { return DepthNormal(uv, 0.15); }
)";

// ---- Stage 08: TEMPORAL access for EFFECTS (marker `// sparky:time(min, max)`) ----
// Added to a pass shader together with the aux block (SparkySourceUsesAux counts the marker): everything else compiles exactly as before.
// WHAT IT IS: FetchAt(uv, n) = the clip's decoded SOURCE picture n frames away from the current one, NOT the result of the effects before it (an effect that needs those at other times goes FIRST in the chain).
// Deterministic: the host decodes the frames at the source time of the current frame plus n * the clip's step per frame, so playback, scrubbing and export read the same pictures (no history, no feedback).
// An offset n is in frames of the clip AS PLAYED: speed 2 steps two source frames per offset, a reversed clip walks the file backwards (so -1 is always "the picture the viewer saw one frame earlier"),
// clamped to the clip's source range (past an end = the edge frame). The window is declared by the marker: min..max offsets (|offset| <= 12, span <= 12, it always contains 0).
// g_AuxTime is a Texture2DArray, one slice per frame of the window (Frame/Temporal.cpp), a DYNAMIC variable of the layer layout bound per draw (BindTemporal), a 1x1 placeholder otherwise.
// THE HOST'S INPUT: g_TParams.w = 0 when no frames are bound, else 112 + (the first offset of the bound window); the number of slices is read from the array.
// Without frames (a still image, a project clip, SPARKYEDIT_FX_TEMPORAL=off, an older DLL, a frame that could not be decoded) FetchAt / FetchAtLerp return Fetch(uv): the effect's own input.
// FetchAt is a plain read of the SOURCE: the planner treats an effect that only calls FetchAt like a pointwise one. The frames are 8 bit display pictures.
inline constexpr const char* kPSTimeDecl = R"(
// g_TParams.w is also a transition's own parameter in a pass that carries a transition: the frames only count when a real window (two or more slices) is bound too (the placeholder has one).
float HasTemporal()
{
    uint w, h, n;
    g_AuxTime.GetDimensions(w, h, n);
    return (g_TParams.w > 50.0 && n >= 2) ? 1.0 : 0.0;
}
int TimeWindowMin() { return HasTemporal() > 0.5 ? (int)round(g_TParams.w) - 112 : 0; }
int TimeWindowMax()
{
    uint w, h, n;
    g_AuxTime.GetDimensions(w, h, n);
    return HasTemporal() > 0.5 ? TimeWindowMin() + (int)n - 1 : 0;
}

// The clip's source picture frameOffset frames from this one at the picture uv (the same units as Fetch; outside 0..1 = transparent black). Offsets outside the window repeat its edge frame.
float4 FetchAt(float2 uv, int frameOffset)
{
    if (HasTemporal() < 0.5)
        return Fetch(uv);
    uint w, h, n;
    g_AuxTime.GetDimensions(w, h, n);
    int    slice  = clamp(frameOffset - TimeWindowMin(), 0, (int)n - 1);
    float4 c      = g_AuxTime.SampleLevel(g_Sampler, float3(saturate(uv), (float)slice), 0);
    bool   inside = all(uv >= 0.0) && all(uv <= 1.0);
    return inside ? float4(c.rgb, lerp(1.0, c.a, g_Mode.w)) : float4(0.0, 0.0, 0.0, 0.0);
}

// Between two neighbouring frames (frameOffset may have a fraction).
float4 FetchAtLerp(float2 uv, float frameOffset)
{
    float f = floor(frameOffset);
    return lerp(FetchAt(uv, (int)f), FetchAt(uv, (int)f + 1), frameOffset - f);
}
)";

// ---- Stage 07: the BACKDROP for EFFECTS (marker `// sparky:backdrop`) ----
// Added to a pass shader only when some effect of the pass carries the marker (SparkySourceUsesBackdrop, Shaders/SparkyStdUse.h): everything else compiles exactly as before.
// WHAT IT IS: the canvas as it is when the layer's turn comes (the 3D scene and every layer below it in draw order), copied right before the layer is drawn (Frame/Backdrop.cpp). Only the rectangle the layer
// covers (plus its reach, `sparky:backdrop-reach <percent>`) is copied, with a full mip chain; neighbouring layers that do not overlap share one copy. g_AuxBackdrop is a DYNAMIC variable of the layer layout.
// ONLY THE LAYER'S LAST PASS (the one drawn onto the canvas) has a backdrop: earlier passes run before the canvas has anything under the layer. There HasBackdrop() = 0 and FetchBackdrop = transparent black:
// an effect must return something plain then. Put such an effect LAST in the layer's effect list. No backdrop in transitions, on adjustment layers, on 3D objects (isolate), with a blend mode, in the scene view.
// The canvas is in the display format (8 bit, not HDR): values above 1.0 do not exist in it.
// THE HOST'S INPUTS (the effect passes never use these constants for anything else; kPSEffectMpFetch only reads g_Trans.xy):
//     g_TIn      = the copied rectangle in canvas PIXELS: x, y (top left), z, w (size)      g_Trans.zw = the canvas size in pixels      g_TParams.z = 1 when g_AuxBackdrop holds a backdrop
// THE MAPPING: the canvas point of the pixel being shaded is SV_POSITION (exact for any transform, perspective included). A picture uv that is NOT this pixel's is mapped with the local Jacobian of the picture
// uv -> canvas pixels (like ScreenToUv of a transition): exact for move / scale / rotate, locally right in perspective. SparkyBackdropInit runs once at the top of main (it needs derivatives).
inline constexpr const char* kPSBackdropDecl = R"(
static float4 g_SpBdJ = float4(1.0, 0.0, 0.0, 1.0); // d(canvas px)/d(picture uv): (dx/du, dx/dv, dy/du, dy/dv)
static float2 g_SpBdP = float2(0.0, 0.0);           // the canvas pixel of this pixel
static float2 g_SpBdU = float2(0.0, 0.0);           // the picture uv of this pixel

void SparkyBackdropInit(float4 svPos, float2 pictureUv)
{
    float2 a   = ddx(pictureUv);                      // picture uv per canvas pixel step in x
    float2 b   = ddy(pictureUv);                      // ... in y
    float  det = a.x * b.y - b.x * a.y;
    g_SpBdP    = svPos.xy;
    g_SpBdU    = pictureUv;
    if (abs(det) > 1e-14)
    {
        float k  = 1.0 / det;                         // inverse of [a b]: canvas px per picture uv
        g_SpBdJ  = float4(b.y * k, -b.x * k, -a.y * k, a.x * k);
    }
}

float HasBackdrop() { return g_TParams.z > 0.5 ? 1.0 : 0.0; }

// Where a picture uv lands on the canvas (0..1, y down). Beyond the layer's quad the mapping continues (it is linear).
float2 PictureToCanvas(float2 uv)
{
    float2 d  = uv - g_SpBdU;
    float2 px = g_SpBdP + float2(g_SpBdJ.x * d.x + g_SpBdJ.y * d.y, g_SpBdJ.z * d.x + g_SpBdJ.w * d.y);
    return px / max(g_Trans.zw, float2(1.0, 1.0));
}

// The copy at a canvas uv and mip level: straight alpha 1 (the canvas is opaque). The lookup is kept inside the copied rectangle (shrunk by half a texel of that mip), so the edge repeats instead of
// reading what lies outside the copy.
float4 SparkyBackdropAt(float2 canvasUv, float lod)
{
    uint  w, h, levels;
    g_AuxBackdrop.GetDimensions(0, w, h, levels);
    float2 tex = float2((float)w, (float)h);
    float2 px  = canvasUv * max(g_Trans.zw, float2(1.0, 1.0)) - g_TIn.xy;           // pixels from the rectangle's top left
    float2 m   = 0.5 * exp2(lod);
    px         = clamp(px, m, max(g_TIn.zw - m, m));
    float4 c   = g_AuxBackdrop.SampleLevel(g_Sampler, px / tex, lod);
    return float4(c.rgb, 1.0);
}

// The canvas under the layer at the picture uv: the sharp picture. Transparent black (a = 0) when there is no backdrop (earlier pass, transition, kill switch ...): check HasBackdrop() to do something plain.
float4 FetchBackdrop(float2 uv)
{
    float4 c = SparkyBackdropAt(PictureToCanvas(uv), 0.0);
    return g_TParams.z > 0.5 ? c : float4(0.0, 0.0, 0.0, 0.0);
}

// The same, blurred: `radius` in CANVAS HEIGHTS (0.02 = 2 % of the frame height), read from the mip chain with five taps (cheap at any radius, smooth because of the tap spread). Stay within the declared reach.
float4 FetchBackdropBlur(float2 uv, float radius)
{
    uint  w, h, levels;
    g_AuxBackdrop.GetDimensions(0, w, h, levels);
    float canvasPx = max(g_Trans.w, 1.0);
    float lod      = clamp(log2(max(max(radius, 0.0) * canvasPx, 1.0)), 0.0, (float)levels - 1.0);
    float2 c       = PictureToCanvas(uv);
    float2 st      = (0.75 * exp2(lod)) / max(g_Trans.zw, float2(1.0, 1.0));       // 0.75 texel of that mip, in canvas uv
    float4 s = SparkyBackdropAt(c, lod) * 0.28;
    s += SparkyBackdropAt(c + float2( st.x,  st.y), lod) * 0.18;
    s += SparkyBackdropAt(c + float2(-st.x,  st.y), lod) * 0.18;
    s += SparkyBackdropAt(c + float2( st.x, -st.y), lod) * 0.18;
    s += SparkyBackdropAt(c + float2(-st.x, -st.y), lod) * 0.18;
    return g_TParams.z > 0.5 ? s : float4(0.0, 0.0, 0.0, 0.0);
}
)";

// ---- Shader effects (the Effects panel) ----
// An effect's .hlsl defines  float4 Effect(EffectInput e)  (plus any helper functions / constants it needs) and nothing else.
// THE CONTRACT: Fetch(uv) is THIS EFFECT'S INPUT PICTURE (the result of every effect before it), at any uv. e.color is the same picture at e.uv.
// The host splits a layer's chain into PASSES (Frame/ChainPlanner.h): an effect that calls Fetch starts a pass (its input has to exist as a texture), the effects that only use e.color are fused into the pass
// in front of them. The host builds the pixel shader of ONE pass as
//     kPSTransitionHead [+ the picture space Fetch] + kPSEffectDecl + <the effects of the pass, each wrapped by the host so that their names cannot clash> + <a generated main>
// No effect ever runs another effect: what an effect costs is paid once per pixel of its pass, however many times it calls Fetch.
// The returned alpha is multiplied by the layer's opacity. Up to kMaxFx effects per layer (the cbuffer has room for exactly that many; g_FxP[512] = kMaxFx * 4).
inline constexpr const char* kPSEffectDecl = R"(
struct EffectInput
{
    float2 uv;      // 0..1 over the picture, y down
    float4 color;   // the layer at uv so far (straight alpha)
    float  time;    // seconds since the clip's first frame, at the clip's own speed
    float  aspect;  // picture width / height
    float4 values;  // this effect's parameters, in the order its .speffect declares them: floats 0..3
    float4 values2; // floats 4..7
    float4 values3; // floats 8..11
    float4 values4; // floats 12..15 (a colour always sits inside one of the four, a point never straddles two)
    float4 mask0;   // this effect's mask: the host fills it, an effect never reads it (see SparkyMaskCoverage)
    float4 mask1;
    float4 mask2;
    float4 mask3;
    int    extBase; // index in g_FxPX of this effect's first extended float4 (set by the host: slot * kFxExtVec4); an effect never touches it, SparkyParam reads it
};

// Parameter i of this effect, i = its FLOAT POSITION 0..127 (a parameter's "offset": floats 0..15 are values..values4, float 15 is the master strength, 16..127 are the EXTENDED parameters in g_FxPX).
// SparkyParam4 / SparkyParam2: a colour (position a multiple of 4) / a point (position even, never straddling a float4) as the C# packer lays them out.
float SparkyParam(EffectInput e, int i)
{
    if (i < 16)
    {
        float4 v = i < 4 ? e.values : (i < 8 ? e.values2 : (i < 12 ? e.values3 : e.values4));
        return v[i & 3];
    }
    float4 x = g_FxPX[e.extBase + ((i - 16) >> 2)];
    return x[i & 3];
}
float4 SparkyParam4(EffectInput e, int i)
{
    if (i < 16)
        return i < 4 ? e.values : (i < 8 ? e.values2 : (i < 12 ? e.values3 : e.values4));
    return g_FxPX[e.extBase + ((i - 16) >> 2)];
}
float2 SparkyParam2(EffectInput e, int i)
{
    float4 v = SparkyParam4(e, i & ~3);
    return (i & 2) ? v.zw : v.xy;
}

)" SPARKY_FX_TEX_HELPERS_TEXT R"(// The MASK of an effect: 1 where the effect shows, 0 where the picture stays as it was, soft in between. Header (16 floats, EffectMask.Pack in C#):
//   mask0.x  mode: 0 = no mask, 1 = rectangle, 2 = ellipse, 3 = custom polygon     mask0.y  invert (0 / 1)
//   mask0.z  feather: half width of the soft edge, in picture heights               mask0.w  expansion: grows (+) / shrinks (-) the shape, in picture heights
//   mask1.xy centre of a rectangle / ellipse (picture units 0..1, y down)           mask1.zw half size of it (picture units: fractions of the width / height)
//   mask2.x  rotation (radians)   mask2.y  corner roundness 0..1 (rectangle)        mask2.z  opacity of the mask 0..1 (0 = as if there were none)
//   mask2.w  index of the first vertex of a Custom polygon in g_FxPts               mask3.x  its vertex count (closed polygon, 3 or more, picture units, y down)
//   mask3.y  1 = the polygon has BRIDGE edges (a hole joined to the outside by a zero width seam): a vertex equal to the one before it marks the edge that follows as a bridge; such an edge is walked twice, so it
//            only counts for the inside / outside test and is left out of the edge distance (no hairline along the seam)
//   mask3.z / mask3.w  the effect's DATA (not a mask): where it starts in g_FxPts and how many points it has, see SparkyDataAt below
// Distances are measured in picture heights (x scaled by the aspect), so circles stay round and the feather has the same width in every direction.
float2 SparkyMaskVertex(int k)
{
    float4 v = g_FxPts[clamp(k, 0, 1023) >> 1];
    return (k & 1) ? v.zw : v.xy;
}

// EFFECT DATA: lists of 2D points an effect carries (the curves of Curves, EffectData.Pack in C#). They live in the same pool as the mask vertices:
//   mask3.z  index of the effect's first data point in g_FxPts      mask3.w  how many data points it has (0 = none)
// Layout of the data: point 0 = (block count, 0); point 1 + b = (start, count) of block b, the start counted from the data's first point; then the points of the blocks, one block after the other.
float2 SparkyDataAt(EffectInput e, int i)
{
    return SparkyMaskVertex((int)(e.mask3.z + 0.5) + i);
}
int SparkyDataBlocks(EffectInput e)
{
    return e.mask3.w < 0.5 ? 0 : (int)(SparkyDataAt(e, 0).x + 0.5);
}
int SparkyDataCount(EffectInput e, int b)
{
    return (b < 0 || b >= SparkyDataBlocks(e)) ? 0 : (int)(SparkyDataAt(e, 1 + b).y + 0.5);
}
float2 SparkyDataPoint(EffectInput e, int b, int i)
{
    return SparkyDataAt(e, (int)(SparkyDataAt(e, 1 + b).x + 0.5) + i);
}
// A curve through the points of block b (sorted by x): the output (0..1) for the input x. A monotone cubic (Fritsch-Carlson): it never overshoots between two points, so a curve through
// rising points never dips. Same formulas as CurveMath.Eval in C# (the Effect Controls draw the curve with it): change them together. No points: the identity.
float SparkyCurveSlope(EffectInput e, int b, int n, int j)
{
    float2 c = SparkyDataPoint(e, b, j);
    if (j == 0)
    {
        float2 nx = SparkyDataPoint(e, b, 1);
        return (nx.y - c.y) / max(nx.x - c.x, 0.00001);
    }
    float2 pv = SparkyDataPoint(e, b, j - 1);
    if (j == n - 1)
        return (c.y - pv.y) / max(c.x - pv.x, 0.00001);
    float2 nx2 = SparkyDataPoint(e, b, j + 1);
    float d0 = (c.y - pv.y) / max(c.x - pv.x, 0.00001);
    float d1 = (nx2.y - c.y) / max(nx2.x - c.x, 0.00001);
    return d0 * d1 <= 0.0 ? 0.0 : (d0 + d1) * 0.5;
}
float SparkyCurve(EffectInput e, int b, float x)
{
    int n = SparkyDataCount(e, b);
    if (n <= 0)
        return x;
    float2 first = SparkyDataPoint(e, b, 0);
    if (n == 1 || x <= first.x)
        return first.y;
    float2 last = SparkyDataPoint(e, b, n - 1);
    if (x >= last.x)
        return last.y;
    int k = 0;
    [loop]
    for (int i = 1; i < n - 1; i++)
    {
        if (x >= SparkyDataPoint(e, b, i).x)
            k = i;
    }
    float2 p0 = SparkyDataPoint(e, b, k);
    float2 p1 = SparkyDataPoint(e, b, k + 1);
    float h  = max(p1.x - p0.x, 0.00001);
    float d  = (p1.y - p0.y) / h;
    float m0 = SparkyCurveSlope(e, b, n, k);
    float m1 = SparkyCurveSlope(e, b, n, k + 1);
    if (abs(d) < 0.0000001)
    {
        m0 = 0.0;
        m1 = 0.0;
    }
    else
    {
        float a = m0 / d, c = m1 / d, s = a * a + c * c;
        if (s > 9.0)
        {
            float lim = 3.0 / sqrt(s);
            m0 = lim * a * d;
            m1 = lim * c * d;
        }
    }
    float t  = saturate((x - p0.x) / h);
    float t2 = t * t, t3 = t2 * t;
    return (2.0 * t3 - 3.0 * t2 + 1.0) * p0.y + (t3 - 2.0 * t2 + t) * h * m0 + (-2.0 * t3 + 3.0 * t2) * p1.y + (t3 - t2) * h * m1;
}

float SparkyMaskCoverage(EffectInput e)
{
    float aa = max(fwidth(e.uv.y), 0.0001); // one pixel in picture heights: the edge is never harder than this
    int mode = (int)(e.mask0.x + 0.5);
    if (mode <= 0)
        return 1.0;

    float2 A = float2(e.aspect, 1.0);
    float  d = 0.0;
    if (mode < 3)
    {
        float2 p  = (e.uv - e.mask1.xy) * A;
        float  cs = cos(e.mask2.x), sn = sin(e.mask2.x);
        p         = float2(p.x * cs + p.y * sn, -p.x * sn + p.y * cs); // into the shape's own (unrotated) frame
        float2 hs = max(e.mask1.zw * A, float2(0.0001, 0.0001));
        if (mode == 1)
        {
            float  r = saturate(e.mask2.y) * min(hs.x, hs.y);
            float2 q = abs(p) - hs + r;
            d        = length(max(q, 0.0)) + min(max(q.x, q.y), 0.0) - r;
        }
        else
        {
            float k0 = length(p / hs);
            float k1 = length(p / (hs * hs));
            d        = k1 > 0.000001 ? k0 * (k0 - 1.0) / k1 : -min(hs.x, hs.y);
        }
    }
    else
    {
        int n = (int)(e.mask3.x + 0.5);
        if (n < 3)
            return 1.0;
        int    s0    = (int)(e.mask2.w + 0.5);
        float2 p     = e.uv * A;
        float2 prev  = SparkyMaskVertex(s0 + n - 1) * A;
        float  best  = 1.0e20;
        float  sign_ = 1.0;
        bool   hasBridges = e.mask3.y > 0.5;
        bool   skipEdge   = false; // the edge now walked follows a repeated vertex: a bridge edge
        if (hasBridges)
        {
            float2 beforePrev = SparkyMaskVertex(s0 + n - 2) * A;
            float2 dd         = prev - beforePrev;
            skipEdge          = dot(dd, dd) < 0.000000000001;
        }
        [loop]
        for (int k = 0; k < n; k++)
        {
            float2 cur = SparkyMaskVertex(s0 + k) * A;
            float2 ed  = prev - cur;
            float2 w   = p - cur;
            float2 b   = w - ed * saturate(dot(w, ed) / max(dot(ed, ed), 0.000000000001));
            if (!skipEdge)
                best = min(best, dot(b, b));
            bool3  c   = bool3(p.y >= cur.y, p.y < prev.y, ed.x * w.y > ed.y * w.x);
            if (all(c) || all(!c))
                sign_ = -sign_;
            skipEdge = hasBridges && dot(ed, ed) < 0.000000000001;
            prev = cur;
        }
        d = sign_ * sqrt(best);
    }

    d -= e.mask0.w;
    float cov = saturate(0.5 - d / max(2.0 * e.mask0.z, aa * 1.5));
    cov       = cov * cov * (3.0 - 2.0 * cov);
    if (e.mask0.y > 0.5)
        cov = 1.0 - cov;
    return lerp(1.0, cov, saturate(e.mask2.z));
}
)";

inline constexpr const char* kPSEffectMainBegin = R"(
float4 main(in PSIn i) : SV_TARGET
{
    if (g_Mode.x > 2.5)
        return float4(0, 0, 0, g_Mode.z) + SparkyFxKeep(); // canvas background (SparkyFxKeep() is 0: it only keeps the effect image sets in the layout)
)";

// The start of a one pass layer (no room around the picture): the layer's own picture
inline constexpr const char* kPSEffectStartPlain = R"(
    float4 o = Fetch(i.UV);
)";

// ---- Multi pass renderer, Stage 4 (pad): "padded picture space" ----
// Every texture a layer's passes write (and the quad of its last pass) covers the PICTURE PLUS the layer's room on each side (room = per side, in picture widths / heights; 0 = no pad effect on the layer).
// Inside a pass the pixel's uv is turned into PICTURE units (0..1 = the picture, outside = the room), the effects work in those, and Fetch() turns picture units into the texture's own uv again:
//     g_FxIn.zw  = the room of this pass's OUTPUT (the same for every pass of the layer)         [unused by every other shader: FxIn.zw was always 0]
//     g_Trans.xy = the room of this pass's INPUT: 0 when it reads the layer's own picture (pass 0), the layer's room when it reads the texture of the pass before   [a transition's progress / incoming are 0 here:
//                  transitions are never part of a pass shader]
// With no room (g_FxIn.zw = 0) Fetch is the plain texture fetch (clamped at the edge) and the pixel's uv is its own: exactly the Stage 2 / 3 behaviour.
// Built from kPSTransitionHead by EffectPipeline.cpp: its Fetch is renamed SparkyFetchTex (kPSMpFetchName) and this Fetch is put after it. SPARKY_MULTIPASS is defined at the top of such a shader (the C# pad wrapper tests it).
inline constexpr const char* kPSMpFetchName    = "float4 Fetch(float2 uv)";
inline constexpr const char* kPSMpFetchNewName = "float4 SparkyFetchTex(float2 uv)";

inline constexpr const char* kPSEffectMpFetch = R"(
// Fetch(uv): this effect's INPUT picture at uv, uv in picture units. Where the input has nothing (outside its texture) it is transparent black, so an effect sees the room around the picture as empty.
float4 Fetch(float2 uv)
{
    if (g_FxIn.z <= 0.0 && g_FxIn.w <= 0.0)
        return SparkyFetchTex(uv);                           // no room: the picture's own uv, clamped at the edge, as ever
    float2 tuv = (uv - 0.5) / (1.0 + 2.0 * g_Trans.xy) + 0.5; // picture units -> the input texture's uv
    float4 c   = SparkyFetchTex(saturate(tuv));              // (sampled before the test: no texture fetch inside a divergent branch)
    bool   inside = all(tuv >= 0.0) && all(tuv <= 1.0);
    return inside ? c : float4(0.0, 0.0, 0.0, 0.0);
}
)";

// ---- Multi pass renderer, Stage 7 (transitions): the transition is the LAST pass of a layer with effects ----
// The layer's effects have run into textures (padded picture space, premultiplied); this pass draws the layer's quad onto the canvas with the transition's pixel shader, reading the last texture:
// Fetch(uv) = what the effects made of the picture at uv (picture units), transparent black outside the texture. t.uv / t.toUv are in PICTURE units too (the quad is the padded one, so the pixel's own
// uv is turned into picture units first; derivatives of that give the right toUv). Screen position (t.screen) comes from SV_POSITION as always: this is why the transition cannot run before the effects.
//     g_FxIn.zw = the room of the texture AND of the quad (the same: the host only takes the layer when they match)    g_Trans / g_TIn / g_TParams = the transition's inputs, as in a plain transition
// With no room the Fetch is the plain texture fetch (clamped at the edge).
inline constexpr const char* kPSTransitionMpFetch = R"(
float4 Fetch(float2 uv)
{
    if (g_FxIn.z <= 0.0 && g_FxIn.w <= 0.0)
        return SparkyFetchTex(uv);
    float2 tuv = (uv - 0.5) / (1.0 + 2.0 * g_FxIn.zw) + 0.5;
    float4 c   = SparkyFetchTex(saturate(tuv));
    bool   inside = all(tuv >= 0.0) && all(tuv <= 1.0);
    return inside ? c : float4(0.0, 0.0, 0.0, 0.0);
}
)";

inline constexpr const char* kPSTransitionMpMain = R"(
float4 main(in PSIn i) : SV_TARGET
{
    if (g_Mode.x > 2.5)
        return float4(0, 0, 0, g_Mode.z) + SparkyFxKeep(); // canvas background (SparkyFxKeep() is 0: it only keeps the effect image sets in the layout)

    PSIn j = i;
    j.UV   = (i.UV - 0.5) * (1.0 + 2.0 * g_FxIn.zw) + 0.5; // the pixel in picture units
    TransitionInput t = MakeTransitionInput(j);

    float4 o = Transition(t);
    float alpha = g_Mode.z * o.a;
    if (alpha < 0.004)
        discard;
    return float4(o.rgb, alpha);
}
)";

// ---- Stage 03: pair transitions (`"mode": "pair"`) ----
// ONE pass over the whole canvas that sees BOTH clips. The host draws each clip of the transition alone into a canvas sized texture first (its effects, transform and opacity included; premultiplied,
// transparent where the clip is not): g_TexA = the leaving clip, g_TexB = the arriving clip. The pass is built as
//     kPSTransitionHead + kPSPairDecl + <the standard library> + <the transition's source> + kPSPairMain
// and draws a full canvas quad with the layer vertex shader, so every pair pipeline has the same resource layout as the layer pipeline.
// Constants of this pass (the shared cbuffer, nothing added):  g_Trans = progress, hasFrom, hasTo, seed    g_TIn.x = aspect    g_FxIn.x = time, g_FxIn.y = duration    g_FxP[0..3] = the 15 parameters.
// The result is STRAIGHT alpha and is blended onto the canvas with the usual "over".
inline constexpr const char* kPSPairDecl = R"(
struct PairInput
{
    float2 uv;        // 0..1 over the CANVAS, y down (the same point for both clips)
    float  aspect;    // canvas width / height
    float  progress;  // 0..1
    float  seed;      // 0..1, stable per transition instance
    float  time;      // seconds since the transition began
    float  duration;  // transition length in seconds
    float  hasFrom;   // 1 = the leaving clip exists (0 at a Head transition)
    float  hasTo;     // 1 = the arriving clip exists (0 at a Tail transition)
    float4 values;    // parameters 1..4
    float4 values2;   // parameters 5..8
    float4 values3;   // parameters 9..12
    float4 values4;   // parameters 13..16
};

// The leaving clip as it appears on the canvas (transform, effects and opacity applied), straight alpha, transparent outside it. Not clamped: HDR values survive when the canvas format keeps them.
float4 FetchFrom(float2 uv)
{
    float4 a      = g_TexA.SampleLevel(g_Sampler, saturate(uv), 0);
    bool   inside = all(uv >= 0.0) && all(uv <= 1.0) && g_Trans.y > 0.5;
    float3 rgb    = a.a > 0.0001 ? a.rgb / a.a : float3(0.0, 0.0, 0.0);
    return inside ? float4(rgb, a.a) : float4(0.0, 0.0, 0.0, 0.0);
}

// The arriving clip, same rules.
float4 FetchTo(float2 uv)
{
    float4 a      = g_TexB.SampleLevel(g_Sampler, saturate(uv), 0);
    bool   inside = all(uv >= 0.0) && all(uv <= 1.0) && g_Trans.z > 0.5;
    float3 rgb    = a.a > 0.0001 ? a.rgb / a.a : float3(0.0, 0.0, 0.0);
    return inside ? float4(rgb, a.a) : float4(0.0, 0.0, 0.0, 0.0);
}

// top over bottom, both straight alpha
float4 SparkyPairOver(float4 top, float4 bottom)
{
    float  ao = top.a + bottom.a * (1.0 - top.a);
    float3 c  = ao > 0.0001 ? (top.rgb * top.a + bottom.rgb * bottom.a * (1.0 - top.a)) / ao : float3(0.0, 0.0, 0.0);
    return float4(c, ao);
}

PairInput MakePairInput(PSIn i)
{
    PairInput t;
    t.uv       = i.UV;
    t.aspect   = g_TIn.x;
    t.progress = g_Trans.x;
    t.hasFrom  = g_Trans.y;
    t.hasTo    = g_Trans.z;
    t.seed     = g_Trans.w;
    t.time     = g_FxIn.x;
    t.duration = g_FxIn.y;
    t.values   = g_FxP[0];
    t.values2  = g_FxP[1];
    t.values3  = g_FxP[2];
    t.values4  = g_FxP[3];
    return t;
}

// Parameter i of a pair transition (0..127): 0..15 = t.values..t.values4, 16..127 = g_FxPX[0..27].
float SparkyParam(PairInput t, int i)
{
    if (i < 0 || i >= 128)
        return 0.0;
    if (i < 16)
    {
        float4 v = i < 4 ? t.values : (i < 8 ? t.values2 : (i < 12 ? t.values3 : t.values4));
        return v[i & 3];
    }
    return g_FxPX[(i - 16) >> 2][i & 3];
}
)";

inline constexpr const char* kPSPairMain = R"(
float4 main(in PSIn i) : SV_TARGET
{
    if (g_Mode.x > 2.5)
        return float4(0, 0, 0, g_Mode.z) + SparkyFxKeep(); // never true here (g_Mode.x = -1), it only keeps the effect image sets in the layout
    PairInput t = MakePairInput(i);
    float4 o = Transition(t);
    if (o.a < 0.002)
        discard;
    return o;
}
)";

// What plays while a pair shader compiles or when it failed: the arriving clip fades in over the leaving one (a Tail fades the leaving clip out).
inline constexpr const char* kPSPairFallbackSource = R"(
float4 Transition(PairInput t)
{
    float4 a = FetchFrom(t.uv);
    float4 b = FetchTo(t.uv);
    if (t.hasTo < 0.5)
        a.a *= 1.0 - t.progress;
    b.a *= t.progress;
    return SparkyPairOver(b, a);
}
)";


// The start of a pass without a transition (multi pass renderer): the pixel in picture units, and what the pass receives there
inline constexpr const char* kPSEffectStartMultipass = R"(
    float2 sparkyUv = (i.UV - 0.5) * (1.0 + 2.0 * g_FxIn.zw) + 0.5;
    float4 o = Fetch(sparkyUv);
)";

inline constexpr const char* kPSEffectMainEnd = R"(
    float alpha = g_Mode.z * o.a;
    if (alpha < 0.004)
        discard;
    return float4(o.rgb, alpha);
}
)";

// The end of the chain when it is drawn into an RGBA16F texture (a pass before the last one) instead of onto the canvas: premultiplied colour, nothing is discarded, the layer's opacity is not applied
// (the layer is drawn from that texture later, with its opacity then). Used with a pipeline that has blending off, so every pixel of the texture is written exactly as returned here.
inline constexpr const char* kPSEffectMainEndPremul = R"(
    return float4(o.rgb * o.a, o.a);
}
)";

// ---- GPU text layer shaders (glyph atlas + batched quads) ----
inline constexpr const char* kTextVS = R"(
cbuffer TextConstants
{
    float4x4 g_Mvp;
    float4   g_Params; // x = layer opacity
    float4   g_Plane;
};

struct VSIn
{
    float2 Pos   : ATTRIB0;
    float2 UV    : ATTRIB1;
    float4 Color : ATTRIB2;
    float4 Mode  : ATTRIB3;
};

struct PSIn
{
    float4 Pos   : SV_POSITION;
    float2 UV    : TEXCOORD0;
    float4 Color : COLOR0;
    float4 Mode  : TEXCOORD1;
};

void main(in VSIn i, out PSIn o)
{
    float2 local = float2(i.Pos.x - 0.5, 0.5 - i.Pos.y);
    o.Pos   = mul(float4(local, 0.0, 1.0), g_Mvp);
    // The passes of one text layer (selection, shadow, outline, fill, caret) are separate quads in the same plane. In the depth tested 3D view their interpolated
    // depths differ by rounding noise, so they z-fought (stippled fills, glyphs showing only their shadow). Every pass is pulled a fixed hair toward the camera
    // (Mode.y = pass index, g_Params.y = step in NDC depth, 0 for flat layers) so the draw order always wins. Shifts clip.z by -step * pass * clip.w.
    o.Pos.z -= g_Params.y * i.Mode.y * o.Pos.w; // fallback only: with g_Plane.w = 1 the pixel shader writes the depth itself and g_Params.y is 0
    o.UV    = i.UV;
    o.Color = i.Color;
    o.Mode  = i.Mode;
}
)";

inline constexpr const char* kTextPS = R"(
cbuffer TextConstants
{
    float4x4 g_Mvp;
    float4   g_Params;
    float4   g_Plane;
};

Texture2D    g_Atlas;
Texture2D    g_Shadow; // the GPU drop shadow of this layer (R = coverage), mode 4; a 1x1 empty texture when the layer has none
SamplerState g_Sampler;

struct PSIn
{
    float4 Pos   : SV_POSITION;
    float2 UV    : TEXCOORD0;
    float4 Color : COLOR0;
    float4 Mode  : TEXCOORD1;
};

// Depth tested text (g_Params.w = 1). Every pass of a layer (shadow, outline, fill, ...) and every glyph quad is a separate pair of triangles in ONE plane. The hardware's
// interpolated depth of two different triangles differs by noise that grows with the size of the triangle (a close up of big letters easily has 1e-6 and more), so any
// fixed or slope scaled offset between the passes is lost in it and outline / fill flip from pixel to pixel (stippled glyph edges, boxes around the letters).
// g_Plane therefore holds the layer's plane in canvas pixels (z = a * x + b * y + c): the depth is computed from SV_Position.xy with the same three numbers for every
// pass and every quad, so two passes get the BIT IDENTICAL depth at a pixel, LESS_EQUAL always lets the later pass through and the draw order wins at every angle.
// (The layer order is already in the plane: layerDepthNudge shifted the matrix the plane was made from.)
// g_Plane.w = 0 (a plane that could not be made: edge on, behind the camera): the old interpolated depth with the slope scaled offsets.
void main(in PSIn i, out float4 col : SV_TARGET, out float depth : SV_Depth)
{
    if (g_Plane.w > 0.5)
    {
        depth = g_Plane.x * i.Pos.x + g_Plane.y * i.Pos.y + g_Plane.z;
    }
    else
    {
        float slope = min(max(abs(ddx(i.Pos.z)), abs(ddy(i.Pos.z))), 2e-4);
        float bias  = min(g_Params.z * 8.0 * slope, 3e-3) + (i.Mode.y * slope);
        depth = i.Pos.z - bias * g_Params.w;
    }

    float cov = 1.0;
    if (i.Mode.x > 0.5)
    {
        float4 s = g_Atlas.Sample(g_Sampler, i.UV);
        if (i.Mode.x < 1.5)
            cov = s.r;
        else if (i.Mode.x < 2.5)
            cov = s.g;
        else if (i.Mode.x < 3.5)
            cov = s.b;
        else
            cov = g_Shadow.Sample(g_Sampler, i.UV).r; // mode 4: UV runs 0..1 over the layer
    }
    float alpha = i.Color.a * cov * g_Params.x;
    if (alpha < 0.002)
        discard;
    col = float4(i.Color.rgb, alpha);
}
)";

inline constexpr const char* kTextRtPS = R"(
cbuffer TextConstants
{
    float4x4 g_Mvp;
    float4   g_Params;
    float4   g_Plane;
};

Texture2D    g_Atlas;
Texture2D    g_Shadow; // the GPU drop shadow of this layer (R = coverage), mode 4; a 1x1 empty texture when the layer has none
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
    float cov = 1.0;
    if (i.Mode.x > 0.5)
    {
        float4 s = g_Atlas.Sample(g_Sampler, i.UV);
        if (i.Mode.x < 1.5)
            cov = s.r;
        else if (i.Mode.x < 2.5)
            cov = s.g;
        else if (i.Mode.x < 3.5)
            cov = s.b;
        else
            cov = g_Shadow.Sample(g_Sampler, i.UV).r; // mode 4: UV runs 0..1 over the layer
    }
    float alpha = i.Color.a * cov * g_Params.x;
    if (alpha < 0.002)
        discard;
    return float4(i.Color.rgb * alpha, alpha);
}
)";

