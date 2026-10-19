// SceneRenderer.dll: composites decoded video layers (BGRA / NV12 / I420) and real 3D meshes (cube, sphere) on Diligent Engine (D3D11 or D3D12).
// Two passes: (1) layers are composited into an offscreen texture of exactly the project's resolution (MSAA + depth buffer), (2) that texture is
// scaled into the letterboxed window (nearest neighbour when enlarging, linear when shrinking). World space: Y up, canvas CanvasWorldHeight tall and
// centred on the origin.
//   * Flat layers (video / images) are quads in painter's order, straight-alpha blending, no depth test (they are "2D layers").
//   * Meshes are lit (ambient + up to kMaxLights directional / point lights, Blinn-Phong) and depth-tested against each other. The depth buffer is
//     cleared whenever a flat layer is drawn, so a flat layer above a mesh in the timeline still covers it and a mesh above a flat layer still covers it.
//   * Shadows (SR_SetShadows, all in ShadowSystem.cpp): one shadow map (D32) for the first Sun (one orthographic view) or, without a Sun, the first Light (a cube map of 6 perspective views). A depth only pass
//     draws every opaque mesh / model part from the light before the canvas pass; the mesh pixel shader looks it up (3x3 bilinear PCF) for that one light.
//     The map is incremental: the light's frame is kept between frames and when a caster moves only the rectangles of the map it touches are redrawn (ShadowSystem).
//     SPARKYEDIT_SHADOW_INCREMENTAL=0 turns that off, SPARKYEDIT_SHADOW_MARGIN=<percent> (default 8) is the room a new frame leaves around the casters, SPARKYEDIT_SHADOW_STATS=1 logs.
//   * Camera: orthographic, or a perspective camera on +Z (SR_SetCamera). Flat layers already have the perspective folded into their matrix by the
//     C# side; meshes get a plain world matrix and the same fold is applied here, so both see the very same camera.

#ifndef NOMINMAX
#    define NOMINMAX
#endif
#include <Windows.h>

#ifndef PLATFORM_WIN32
#    define PLATFORM_WIN32 1
#endif
#ifndef D3D11_SUPPORTED
#    define D3D11_SUPPORTED 1
#endif
#ifndef D3D12_SUPPORTED
#    define D3D12_SUPPORTED 1
#endif

#include <algorithm>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <exception>
#include <memory>
#include <string>
#include <vector>

#include <d3d11_4.h> // ID3D11Device / ID3D11Texture2D / ID3D11Multithread (shared-device path)

#include "Graphics/GraphicsEngineD3D11/interface/EngineFactoryD3D11.h"
#include "Graphics/GraphicsEngineD3D11/interface/RenderDeviceD3D11.h"
#include "Graphics/GraphicsEngineD3D12/interface/EngineFactoryD3D12.h"
#include "Graphics/GraphicsEngine/interface/RenderDevice.h"
#include "Graphics/GraphicsEngine/interface/DeviceContext.h"
#include "Graphics/GraphicsEngine/interface/SwapChain.h"
#include "Graphics/GraphicsTools/interface/MapHelper.hpp"
#include "Common/interface/RefCntAutoPtr.hpp"

#include "SceneRenderer.h"
#include "SceneMath.h"
#include "ShadowSystem.h"

using namespace Diligent;

namespace
{

// Keep in sync with ScenePolicy.CanvasWorldHeight on the C# side
constexpr float kCanvasWorldHeight = 2.0f;

std::string g_lastError;

void DILIGENT_CALL_TYPE OnDiligentMessage(DEBUG_MESSAGE_SEVERITY severity, const Char* message, const char* function, const char* file, int line)
{
    if (severity >= DEBUG_MESSAGE_SEVERITY_ERROR)
    {
        g_lastError = message ? message : "unknown Diligent error";
        if (function)
            g_lastError += std::string(" (") + function + ")";
    }
}

// ---- HLSL ----
// g_Mvp is uploaded row-major (SHADER_COMPILE_FLAG_PACK_MATRIX_ROW_MAJOR), so mul(rowVector, matrix) matches System.Numerics directly.
const char* kVS = R"(
cbuffer Constants
{
    float4x4 g_Mvp;
    float4   g_Mode; // x: 0 = BGRA, 1 = NV12, 2 = I420. y: 1 = BT.709, 0 = BT.601. z: opacity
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

const char* kPS = R"(
cbuffer Constants
{
    float4x4 g_Mvp;
    float4   g_Mode;
};

Texture2D    g_TexA; // BGRA picture, or the Y plane
Texture2D    g_TexB; // UV plane (NV12) or U plane (I420)
Texture2D    g_TexC; // V plane (I420)
SamplerState g_Sampler;

struct PSIn
{
    float4 Pos : SV_POSITION;
    float2 UV  : TEXCOORD0;
};

float4 main(in PSIn i) : SV_TARGET
{
    float4 a = g_TexA.Sample(g_Sampler, i.UV);
    if (g_Mode.x > 2.5)
        return float4(0, 0, 0, g_Mode.z); // canvas background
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

// ---- meshes ----
// Shared by both stages. Matrices are row-major like everywhere else (row vector * matrix).
const char* kMeshCommon = R"(
cbuffer MeshConstants
{
    float4x4 g_World;
    float4x4 g_Normal;  // inverse transpose of g_World's 3x3
    float4x4 g_Camera;  // world -> clip (perspective fold and view-projection already multiplied in)
    float4   g_Color;   // rgb: albedo, a: opacity
    float4   g_Params;  // x: checker pattern, y: edge lines, z: specular strength, w: shininess
    float4   g_Eye;     // xyz: camera position, w: 1 = perspective camera, 0 = orthographic (view vector is +Z)
    float4   g_WarpOn;  // x: 1 = corner pin (the 8 box corners below deform the mesh), 0 = the mesh is drawn as is
    float4   g_Warp[8]; // xyz: where the box corner ends up, in the mesh's own space (box -0.5..0.5). Order: front TL TR BR BL (z = +0.5), back TL TR BR BL (z = -0.5)
};
)";

const char* kMeshVS = R"(
struct VSIn
{
    float3 Pos : ATTRIB0;
    float3 Nrm : ATTRIB1;
    float2 UV  : ATTRIB2;
};

struct VSOut
{
    float4 Clip : SV_POSITION;
    float3 WPos : TEXCOORD0;
    float3 WNrm : TEXCOORD1;
    float2 UV   : TEXCOORD2;
};

void main(in VSIn i, out VSOut o)
{
    float3 pos = i.Pos;
    float3 nrm = i.Nrm;

    if (g_WarpOn.x > 0.5)
    {
        // CORNER PIN on a 3D object: the unit box is bent by moving its 8 corners (trilinear). a: left -> right, b: top -> bottom, c: back -> front.
        float a = i.Pos.x + 0.5;
        float b = 0.5 - i.Pos.y;
        float c = i.Pos.z + 0.5;
        float ia = 1.0 - a, ib = 1.0 - b, ic = 1.0 - c;

        float3 f00 = g_Warp[0].xyz, f10 = g_Warp[1].xyz, f11 = g_Warp[2].xyz, f01 = g_Warp[3].xyz; // front: TL TR BR BL
        float3 k00 = g_Warp[4].xyz, k10 = g_Warp[5].xyz, k11 = g_Warp[6].xyz, k01 = g_Warp[7].xyz; // back:  TL TR BR BL

        float3 front = ia * ib * f00 + a * ib * f10 + a * b * f11 + ia * b * f01;
        float3 back  = ia * ib * k00 + a * ib * k10 + a * b * k11 + ia * b * k01;
        pos = lerp(back, front, c);

        // The slopes of the bend along x (a), y (-b) and z (c): the normal is turned with the inverse transpose of that Jacobian
        float3 frontDa = ib * (f10 - f00) + b * (f11 - f01);
        float3 backDa  = ib * (k10 - k00) + b * (k11 - k01);
        float3 frontDb = ia * (f01 - f00) + a * (f11 - f10);
        float3 backDb  = ia * (k01 - k00) + a * (k11 - k10);
        float3 j0 = lerp(backDa, frontDa, c);
        float3 j1 = -lerp(backDb, frontDb, c);
        float3 j2 = front - back;

        float3 n = i.Nrm.x * cross(j1, j2) + i.Nrm.y * cross(j2, j0) + i.Nrm.z * cross(j0, j1);
        float  det = dot(j0, cross(j1, j2));
        n *= (det < 0.0 ? -1.0 : 1.0);
        nrm = dot(n, n) > 1e-12 ? normalize(n) : i.Nrm;
    }

    float4 wp = mul(float4(pos, 1.0), g_World);
    o.WPos = wp.xyz;
    o.WNrm = mul(float4(nrm, 0.0), g_Normal).xyz;
    o.UV   = i.UV;
    o.Clip = mul(wp, g_Camera);
}
)";

const char* kMeshPS = R"(
cbuffer LightConstants
{
    float4 g_Ambient;        // rgb
    float4 g_LightCount;     // x: number of lights
    float4 g_LightVec[8];    // xyz: direction TOWARD the light (type 0) or world position (type 1), w: type
    float4 g_LightColor[8];  // rgb: colour * intensity, w: range (point lights)
    float4x4 g_ShadowVP;     // world -> shadow map clip (row-vector convention like every matrix here)
    float4   g_ShadowInfo;   // x: index of the light that casts the shadow (-1 = no shadows), y: 1 = perspective map (point light), z: strength 0..1, w: depth bias
    float4   g_ShadowInfo2;  // x: map size in texels, y: world size of one texel (orthographic) / per unit of distance from the light (perspective), z: bias / normal offset scale, w: filter width in texels (>= 1)
    float4   g_Fidelity;     // x: specular highlight multiplier (y, z, w unused)
    float4   g_ShadowInfo3;  // x: edge smoothing 0..1 (0 = off: plain filter; more = wider blur that is then tightened back, so edges follow a smooth contour instead of a texel staircase)
                             // y, z, w: point light cube map only: near, far, face size in texels
    // Sun cascades (up to 4 square views centred on the camera, each a tile of the shadow map; see ShadowSystem.h)
    float4x4 g_CascVP[4];    // world -> that cascade's clip space
    float4   g_CascRect[4];  // x, y: first texel of the cascade's tile, z: tile side in texels
    float4   g_CascInfo[4];  // x: world size of a texel, y: depth bias, z: radius around the focus this cascade serves, w: width of the blend into the next cascade
    float4   g_CascFocus;    // xyz: the focus (camera), w: max shadow distance
    float4   g_CascMeta;     // x: number of cascades
};

Texture2D<float> g_ShadowTex; // depth of the scene seen from the shadow light (0 near .. 1 far)

// One depth texel against the receiver: 1 = lit, 0 = shadowed. The receiver's depth is taken AT THAT TEXEL (plane through the pixel, slope dzdn), which is what
// lets a wide filter sit on a slanted surface without striping. tmin / tmax: the first and last texel of the cascade's tile (taps never read a neighbouring tile).
float ShadowTap(int tx, int ty, float2 q, float z, float2 dzdn, float perTexel, float lim, int2 tmin, int2 tmax)
{
    float dz = clamp(perTexel * (dzdn.x * ((float)tx + 0.5 - q.x) - dzdn.y * ((float)ty + 0.5 - q.y)), -lim, lim);
    int2  t  = clamp(int2(tx, ty), tmin, tmax);
    return (g_ShadowTex.Load(int3(t, 0)) >= z + dz) ? 1.0 : 0.0;
}

// 1 = lit, 0 = in shadow, for ONE cascade (c) of the sun. A box filter of filterW texels (1 = bilinear, bigger = softer edge): every depth texel under the box is
// compared and weighted by how much of it the box covers. wdx / wdy = the screen derivatives of the world position (taken outside every branch by the caller): projected
// with the cascade's matrix they give how fast the receiver's depth changes across the map (dzdn, per NDC unit), so each tap is compared against the receiver's
// depth AT THAT TEXEL: that is what lets a wide filter sit on a slanted surface without striping.
//
// Cost: the exact filter reads (ceil(W) + 1)^2 texels (25 at the default softness, 81 at the softest) for every shadow receiving pixel (two cascades inside a blend band).
float ShadowVisibilityCascade(int c, float3 wpos, float3 n, float ndl, float3 wdx, float3 wdy, float filterW)
{
    float  texel = g_CascInfo[c].x;
    float  bias  = g_CascInfo[c].y;
    float2 org   = g_CascRect[c].xy;
    float  size  = g_CascRect[c].z;

    // Normal offset: moves the lookup point off the surface, more on grazing surfaces. Keeps flat faces from shadowing themselves.
    float3 p = wpos + n * (texel * (1.5 + 2.5 * (1.0 - ndl)) * g_ShadowInfo2.z);

    float4 lc = mul(float4(p, 1.0), g_CascVP[c]);
    if (lc.w <= 1e-5)
        return 1.0;
    float3 sc = lc.xyz / lc.w;
    float2 uv = float2(sc.x * 0.5 + 0.5, 0.5 - sc.y * 0.5);
    if (uv.x < 0.0 || uv.x > 1.0 || uv.y < 0.0 || uv.y > 1.0 || sc.z > 1.0)
        return 1.0;

    // The receiver's plane in this cascade's map (orthographic: a direction keeps w = 0)
    float3 gdx  = mul(float4(wdx, 0.0), g_CascVP[c]).xyz;
    float3 gdy  = mul(float4(wdy, 0.0), g_CascVP[c]).xyz;
    float  gdet = gdx.x * gdy.y - gdx.y * gdy.x;
    float2 dzdn = abs(gdet) > 1e-12 ? float2(gdx.z * gdy.y - gdy.z * gdx.y, gdy.z * gdx.x - gdx.z * gdy.x) / gdet : float2(0.0, 0.0);

    float  z    = sc.z - bias;
    float  sm   = saturate(g_ShadowInfo3.x);  // edge smoothing (0 = off)
    float  Wu   = clamp(filterW, 1.0, 8.0);   // the width the softness slider asks for
    float  W    = max(Wu, 1.0 + 2.0 * sm);    // filter wider than that (up to 3 texels), then tighten the edge back (below): smooth contour instead of a texel staircase
    float2 q    = org + uv * size;           // texel i covers [i, i + 1]
    float2 lo   = q - 0.5 * W;
    float2 hi   = q + 0.5 * W;
    int2   i0   = int2(floor(lo));
    int    taps = (int)ceil(W) + 1;
    int2   tmin = int2(org);
    int2   tmax = int2(org) + int2((int)size - 1, (int)size - 1);

    // Largest depth change per texel that is believed (a nearly edge-on surface gives a huge slope that would only blow the bias up)
    float  maxStep  = bias * 6.0;
    float  perTexel = 2.0 / size;
    float  lim      = maxStep * W;

    // No early-out probing: any sparse probe misses thin shadows (leaf gaps) and returns a flat lit / shadowed value for the pixel, which shows up as dark or
    // bright rectangles inside soft shadows. The exact filter below always runs.

    float sum = 0.0;
#ifdef SHADOW_FAST
    // Same filter, with the per-tap work hoisted: the receiver's depth offset is linear in the texel, so it is a per-row constant plus a per-column step
    // (ShadowTap recomputed both for every tap), and the clamp of the texel index only matters at the tile's border.
    const float stepX = perTexel * dzdn.x;
    const float colB  = stepX * ((float)i0.x + 0.5 - q.x);
    const bool  inner = i0.x >= tmin.x && i0.y >= tmin.y && i0.x + taps - 1 <= tmax.x && i0.y + taps - 1 <= tmax.y;
    [loop] for (int j = 0; j < taps; ++j)
    {
        int   jy = i0.y + j;
        float ty = (float)jy;
        float wy = saturate(min(ty + 1.0, hi.y) - max(ty, lo.y));
        if (wy <= 0.0)
            continue;
        const float rowT = perTexel * dzdn.y * (ty + 0.5 - q.y);
        int         cy   = inner ? jy : clamp(jy, tmin.y, tmax.y);
        [loop] for (int i = 0; i < taps; ++i)
        {
            float tx = (float)(i0.x + i);
            float w  = saturate(min(tx + 1.0, hi.x) - max(tx, lo.x)) * wy;
            if (w <= 0.0)
                continue;
            float dz = clamp(colB + stepX * (float)i - rowT, -lim, lim); // the clamp covers x and y together, like ShadowTap
            int   cx = inner ? (i0.x + i) : clamp(i0.x + i, tmin.x, tmax.x);
            sum += w * ((g_ShadowTex.Load(int3(cx, cy, 0)) >= z + dz) ? 1.0 : 0.0);
        }
    }
#else
    [loop] for (int j = 0; j < taps; ++j)
    {
        int   jy = i0.y + j;
        float ty = (float)jy;
        float wy = saturate(min(ty + 1.0, hi.y) - max(ty, lo.y));
        if (wy <= 0.0)
            continue;
        [loop] for (int i = 0; i < taps; ++i)
        {
            int   ix = i0.x + i;
            float tx = (float)ix;
            float w  = saturate(min(tx + 1.0, hi.x) - max(tx, lo.x)) * wy;
            if (w <= 0.0)
                continue;
            sum += w * ShadowTap(ix, jy, q, z, dzdn, perTexel, lim, tmin, tmax);
        }
    }
#endif
    float vis = sum / (W * W);
    if (sm > 0.0)
    {
        // Blur-then-sharpen: the 0.5 contour of the wider blur is a smooth curve; the contrast curve pulls the penumbra back to about Wu texels.
        // k is capped (1 + smoothing) so the dithered leaf coverage (kShadowCutoutPS) is not pushed into blotches.
        float k = min(W / Wu, 1.0 + sm);
        vis = saturate((vis - 0.5) * k + 0.5);
        vis = vis * vis * (3.0 - 2.0 * vis);
    }
    return vis;
}

// The sun: picks the cascade by the receiver's distance from the focus (the camera), so turning the camera changes nothing, blends into the next (coarser) cascade over
// the last part of the cascade's radius, and fades the shadow out over the last 15% of the max distance. Beyond the max distance: lit.
float ShadowVisibilitySun(float3 wpos, float3 n, float3 l, float3 wdx, float3 wdy, float filterW)
{
    float d    = length(wpos - g_CascFocus.xyz);
    float dmax = g_CascFocus.w;
    if (d >= dmax)
        return 1.0;
    int cnt = (int)(g_CascMeta.x + 0.5);
    int c   = 0;
    [unroll] for (int k = 0; k < 3; ++k)
        if (k + 1 < cnt && d >= g_CascInfo[k].z)
            c = k + 1;

    float ndl = saturate(dot(n, l));
    float vis = ShadowVisibilityCascade(c, wpos, n, ndl, wdx, wdy, filterW);
    if (c + 1 < cnt)
    {
        float bw = max(g_CascInfo[c].w, 1e-4);
        float t  = saturate((d - (g_CascInfo[c].z - bw)) / bw);
        if (t > 0.0)
            vis = lerp(vis, ShadowVisibilityCascade(c + 1, wpos, n, ndl, wdx, wdy, filterW), t);
    }
    float fade = saturate((dmax - d) / max(0.15 * dmax, 1e-4));
    return lerp(1.0, vis, fade);
}

)";

// Second half of the mesh pixel shader (MSVC allows at most ~16380 characters per string literal, so it is two literals joined where the source is built)
const char* kMeshPS2 = R"(
// ---- point light shadow: a cube map, laid out as 3 x 2 square faces in the one shadow texture (face f: column f % 3, row f / 3) ----
// Faces look along +X -X +Y -Y +Z -Z from the bulb with a (slightly more than) 90 degree field of view, near = g_ShadowInfo3.y, far = g_ShadowInfo3.z (the light's Range),
// face size in texels = g_ShadowInfo3.w. The basis of a face is exactly the one the host builds with LookAt(eye, eye + dir, up).
static const float3 kCubeDir[6] = {float3(1, 0, 0), float3(-1, 0, 0), float3(0, 1, 0), float3(0, -1, 0), float3(0, 0, 1), float3(0, 0, -1)};
static const float3 kCubeUp[6]  = {float3(0, 1, 0), float3(0, 1, 0), float3(0, 0, 1), float3(0, 0, 1), float3(0, 1, 0), float3(0, 1, 0)};

// 1 = lit, 0 = in shadow. Plain box filter of g_ShadowInfo2.w texels inside the face. Depth is compared as a distance along the face axis (undone from the map's depth).
float ShadowVisibilityCube(float3 wpos, float3 n, float3 lightPos)
{
    float nearD = g_ShadowInfo3.y;
    float farD  = g_ShadowInfo3.z;
    float fs    = g_ShadowInfo3.w;
    float pad   = 1.0 + 6.0 / fs;

    float3 d0 = wpos - lightPos;
    float3 a0 = abs(d0);
    float  m0 = max(a0.x, max(a0.y, a0.z));
    float  texel = 2.0 * pad * max(m0, 1e-4) / fs;     // world size of one texel at this distance
    float  ndl   = saturate(dot(n, normalize(-d0)));

    // Normal offset: moves the lookup point off the surface, more on grazing surfaces. Keeps flat faces from shadowing themselves.
    float3 p = wpos + n * (texel * (1.5 + 2.5 * (1.0 - ndl)) * g_ShadowInfo2.z);
    float3 d = p - lightPos;
    float3 a = abs(d);

    int face;
    if (a.x >= a.y && a.x >= a.z)
        face = d.x >= 0.0 ? 0 : 1;
    else if (a.y >= a.z)
        face = d.y >= 0.0 ? 2 : 3;
    else
        face = d.z >= 0.0 ? 4 : 5;

    float3 F  = kCubeDir[face];
    float3 R  = normalize(cross(F, kCubeUp[face]));
    float3 U  = cross(R, F);
    float  fw = dot(d, F);
    if (fw <= nearD)
        return 1.0;

    float2 t   = float2(dot(d, R), dot(d, U)) / (fw * pad);
    float2 q   = float2(t.x * 0.5 + 0.5, 0.5 - t.y * 0.5) * fs;   // texel coordinates inside the face
    int2   org = int2(face % 3, face / 3) * (int)fs;
    int    mx  = (int)fs - 1;

    float W    = clamp(g_ShadowInfo2.w, 1.0, 8.0);
    float bias = texel * (1.0 + 0.75 * W) * g_ShadowInfo2.z;
    float2 lo  = q - 0.5 * W;
    float2 hi  = q + 0.5 * W;
    int2   i0  = int2(floor(lo));
    int    taps = (int)ceil(W) + 1;

#ifdef SHADOW_FAST
    // The receiver is lit by a texel when  fw <= lin(s) + bias  with  lin(s) = nearD * farD / (farD - s * (farD - nearD)).  Solved for s once per pixel:
    // lin(s) >= target  <=>  s >= sRef.  So the taps compare the stored depth with sRef (no division per tap). Same result as the legacy loop.
    float target = fw - bias;
    float sRef   = (target <= 0.0) ? -1e30 : (farD - nearD * farD / target) / max(farD - nearD, 1e-6);
#endif

    float sum = 0.0;
    [loop] for (int j = 0; j < taps; ++j)
    {
        float ty = (float)(i0.y + j);
        float wy = saturate(min(ty + 1.0, hi.y) - max(ty, lo.y));
        if (wy <= 0.0)
            continue;
        [loop] for (int i = 0; i < taps; ++i)
        {
            float tx = (float)(i0.x + i);
            float w  = saturate(min(tx + 1.0, hi.x) - max(tx, lo.x)) * wy;
            if (w <= 0.0)
                continue;
            int2  tc  = clamp(int2(i0.x + i, i0.y + j), int2(0, 0), int2(mx, mx));
            float s   = g_ShadowTex.Load(int3(org + tc, 0));
#ifdef SHADOW_FAST
            sum += w * ((s >= sRef) ? 1.0 : 0.0);
#else
            float lin = nearD * farD / max(farD - s * (farD - nearD), 1e-6);   // distance along the face axis that the map holds
            sum += w * ((fw <= lin + bias) ? 1.0 : 0.0);
#endif
        }
    }
    return sum / (W * W);
}

#ifdef MODEL
// Imported glTF model part: base colour texture (a 1x1 white one when the material has none).
// MeshConstants.g_WarpOn (a model is never corner-pinned through x here, y/z/w are free): y = 1 -> alpha cut out below z, y = 2 -> alpha blended, w = the material's base alpha factor.
Texture2D    g_BaseTex;
SamplerState g_BaseSampler;

// Texture filtering of the model, chosen per draw (g_Warp[0].w, unused by models otherwise; the sampler itself stays trilinear / wrap):
//   0 smooth    : the sampler as is (bilinear when magnified, trilinear when shrunk)
//   1 pixelated : NEAREST when magnified (each texel stays a sharp square, what a 16x16 pixel art texture wants), still mip filtered when shrunk so it does not shimmer
//   2 nearest   : like pixelated, but with plain nearest texel, no mips at all (hard, shimmers at a distance)
// One texture read of the given filter mode. lodScale widens the gradients (1 = the mip the hardware would pick); mipped: nearest mode follows the mips too.
float4 SampleBaseLod(float2 uv, float2 dx, float2 dy, float2 size, int mode, float footprint, float lodScale, float snapFrom, bool mipped)
{
    float2 sdx = dx * lodScale;
    float2 sdy = dy * lodScale;

    if (mode <= 0)
        return g_BaseTex.SampleGrad(g_BaseSampler, uv, sdx, sdy);

    if (mode == 1 || mipped)
    {
        // Sampling exactly at a texel centre makes the bilinear filter return that texel alone; the gradients pick the mip level.
        // That only makes sense while a texel is at least a pixel big. Once texels get smaller than a pixel (far away) the snap moves the sample in jumps of
        // one base texel inside a much coarser mip, so distant terrain crawls like noise when the camera moves. The snap therefore fades out between
        // snapFrom and snapFrom + 1 texels per pixel, and the far view is plain trilinear / anisotropic.
        float2 snapped = (floor(uv * size) + 0.5) / size;
        float2 at      = lerp(snapped, uv, smoothstep(snapFrom, snapFrom + 1.0, footprint));
        return g_BaseTex.SampleGrad(g_BaseSampler, at, sdx, sdy);
    }

    int2 dim = int2(size);
    int2 c   = int2(floor(uv * size));
    c = ((c % dim) + dim) % dim; // wrap (the model sampler repeats)
    return g_BaseTex.Load(int3(c, 0));
}

float4 SampleBase(float2 uv)
{
    // Derivatives first, outside any branch (an explicit gradient sample is the same as Sample, and never sits in divergent flow control)
    float2 dx = ddx(uv);
    float2 dy = ddy(uv);

    int mode = (int)(g_Warp[0].w + 0.5);

    float w, h;
    g_BaseTex.GetDimensions(w, h);
    float2 size = float2(w, h);

    float footprint = max(length(dx * size), length(dy * size)); // texels covered by one pixel

    float4 res = SampleBaseLod(uv, dx, dy, size, mode, footprint, 1.0, 0.75, false);

    // Cut out (MASK) and see-through (BLEND) materials: the alpha gets a mild far push of one mip level so the shapes of leaves, grass sprites and glass keep their outline.
    if (g_WarpOn.y > 0.5)
    {
        float lodAlpha = lerp(1.0, 2.0, smoothstep(1.0, 3.0, footprint));
        res.a = SampleBaseLod(uv, dx, dy, size, mode, footprint, lodAlpha, 0.75, false).a;
    }

    return res;
}
#endif

struct PSIn
{
    float4 Clip : SV_POSITION;
    float3 WPos : TEXCOORD0;
    float3 WNrm : TEXCOORD1;
    float2 UV   : TEXCOORD2;
};

float4 main(in PSIn i) : SV_TARGET
{
    float3 n      = normalize(i.WNrm);
    float3 albedo = g_Color.rgb;
    float  alpha  = g_Color.a;

    // How the depth seen from the shadow light changes across the screen (derivatives: outside every branch and loop). Gives the receiver plane for the filter.
    // (the sun's cascades project these with their own matrix: ShadowVisibilitySun)
    float3 wdx  = ddx(i.WPos);
    float3 wdy  = ddy(i.WPos);

#ifdef MODEL
    float4 tex = SampleBase(i.UV);
    albedo *= tex.rgb;
    if (g_WarpOn.y > 1.5)
    {
        // BLEND material (water, glass): the texture's alpha and the material's base alpha make the surface see-through. The pipeline blends it over what
        // is already drawn (depth tested, depth not written), the host draws these after the opaque parts, farthest first.
        alpha *= tex.a * g_WarpOn.w;
        clip(alpha - 0.004);
    }
    else if (g_WarpOn.y > 0.5)
        clip(tex.a * g_WarpOn.w - g_WarpOn.z); // MASK materials are cut out
#endif

    if (g_Params.x > 0.5) // checker (the sphere): makes its rotation visible
    {
        float2 g    = i.UV * float2(12.0, 6.0);
        float  dark = fmod(floor(g.x) + floor(g.y), 2.0);
        albedo *= lerp(1.0, 0.84, dark);
    }
    if (g_Params.y > 0.5) // dark line along the border of every face (the cube)
    {
        float e = min(min(i.UV.x, 1.0 - i.UV.x), min(i.UV.y, 1.0 - i.UV.y));
        albedo *= lerp(0.55, 1.0, smoothstep(0.012, 0.03, e));
    }

    float3 v = g_Eye.w > 0.5 ? normalize(g_Eye.xyz - i.WPos) : float3(0.0, 0.0, 1.0);
#ifdef MODEL
    if (dot(n, v) < 0.0) // two sided: an open surface seen from behind is lit like its front
        n = -n;
#endif

    float3 diffuse = float3(0.0, 0.0, 0.0);
    float3 spec    = float3(0.0, 0.0, 0.0);
    int    count   = (int)g_LightCount.x;
    for (int k = 0; k < count; ++k)
    {
        float3 l   = g_LightVec[k].xyz;
        float  att = 1.0;
        if (g_LightVec[k].w > 0.5) // point light
        {
            float3 d    = l - i.WPos;
            float  dist = length(d);
            l   = d / max(dist, 1e-4);
            // Smooth window over the Range: full strength at the bulb, exactly 0 at Range, zero slope at both ends. The distance is measured in
            // fractions of the Range, so the bright core (hot spot) and the edge of the light both scale with the Range slider. (The old
            // (1 - d / Range)^2 dropped steeply right next to the bulb and was almost flat far out, so with a big Range the spot was set by the
            // surface angle alone and the Range seemed to do nothing.)
            float t = saturate(dist / max(g_LightColor[k].w, 1e-4));
            att = 1.0 - t * t;
            att *= att;
        }
        else
        {
            l = normalize(l);
        }

        // This light casts shadows: its contribution is reduced where the shadow map says something is in the way. A surface that faces away from the light
        // (or lies out of a point light's reach) gets nothing from it anyway, so the shadow is not even looked up there (half of every sphere or cube).
#ifdef SHADOW_FAST
        // The shadow only scales this light's contribution (at most diffuse ndl + specular g_Params.z * g_Fidelity.x, times att and the light colour). When that is
        // under 1/1024 the lookup cannot change an 8 bit pixel, so it is skipped (the far edge of a point light's range, grazing angles).
        const float maxContribution = max(g_LightColor[k].r, max(g_LightColor[k].g, g_LightColor[k].b)) * att * (saturate(dot(n, l)) + g_Params.z * g_Fidelity.x);
        if (k == (int)g_ShadowInfo.x && att > 0.0 && dot(n, l) > 0.0 && maxContribution > (1.0 / 1024.0))
#else
        if (k == (int)g_ShadowInfo.x && att > 0.0 && dot(n, l) > 0.0)
#endif
        {
            float filterW = max(g_ShadowInfo2.w, 1.0);
            float vis;
            if (g_ShadowInfo.y > 0.5)   // point light: cube map
                vis = ShadowVisibilityCube(i.WPos, n, g_LightVec[k].xyz);
            else
                vis = ShadowVisibilitySun(i.WPos, n, l, wdx, wdy, filterW);
            att *= lerp(1.0, vis, g_ShadowInfo.z);
        }

        float ndl = saturate(dot(n, l));
        float3 h  = normalize(l + v);
        diffuse += g_LightColor[k].rgb * (ndl * att);
        if (ndl > 0.0)
            spec += g_LightColor[k].rgb * (pow(saturate(dot(n, h)), g_Params.w) * g_Params.z * att * g_Fidelity.x);
    }

    float3 color = albedo * (g_Ambient.rgb + diffuse) + spec;
    return float4(saturate(color), alpha);
}
)";

// ---- shadow map ----
// The depth only pass uses kMeshVS (corner pins and all) with g_Camera = the light's matrix and no pixel shader. A model part with a cut out material
// (glTF MASK: leaves, fences) needs this tiny pixel shader so its holes do not cast a shadow.
const char* kShadowCutoutPS = R"(
Texture2D    g_BaseTex;
SamplerState g_BaseSampler;

struct PSIn
{
    float4 Clip : SV_POSITION;
    float3 WPos : TEXCOORD0;
    float3 WNrm : TEXCOORD1;
    float2 UV   : TEXCOORD2;
};

void main(in PSIn i)
{
    // Leaves cover only a few texels of the map. Testing the full resolution alpha at ONE point per texel (what this used to do) makes every texel pass or fail
    // on its own, and as the object moves each texel flips at random: the shadow crackles like TV static. Instead the alpha is read with the normal mip selection
    // (averaged over the footprint of the texel), sharpened around the cut off into a coverage 0..1 (alpha to coverage style), and that coverage is turned into
    // a fixed ordered dither pattern of the map. A half covered area then really is about half full of texels, which the receiver's shadow filter averages into
    // a steady grey instead of noise.
    float a     = g_BaseTex.Sample(g_BaseSampler, i.UV).a * g_WarpOn.w;
    float cover = saturate((a - g_WarpOn.z) / max(fwidth(a), 1e-3) + 0.5);
    static const float kBayer[16] = {0.0, 8.0, 2.0, 10.0, 12.0, 4.0, 14.0, 6.0, 3.0, 11.0, 1.0, 9.0, 15.0, 7.0, 13.0, 5.0};
    uint2 p = uint2(i.Clip.xy) & 3u;
    clip(cover - (kBayer[p.y * 4u + p.x] + 0.5) / 16.0);
}
)";

// ---- canvas -> window blit ----
// The layers are composited into an offscreen texture of exactly the project's resolution; this puts that texture into the letterboxed
// area of the window. The sampler (point when enlarging, linear when shrinking) is what makes a low project resolution look pixelated.
const char* kBlitVS = R"(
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

const char* kBlitPS = R"(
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
const char* kOverlayVS = R"(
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

const char* kOverlayPS = R"(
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

// ---- scene view: pre-projected geometry (grid, gizmos, selection boxes) ----
// The host (C#) does the projection with the very camera it gave to SR_SetViewCamera, so a vertex is already a clip space position.
const char* kGeoVS = R"(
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

const char* kGeoPS = R"(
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
const char* kHudVS = R"(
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

const char* kHudPS = R"(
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

struct HudConsts
{
    float Rect[4];
    float Screen[4];
};

struct ViewVertex
{
    float P[4]; // clip space x y z w
    float C[4]; // straight alpha colour
};

struct HudImage
{
    RefCntAutoPtr<ITexture>               Tex;
    RefCntAutoPtr<IShaderResourceBinding> Srb;
    int                                   W = 0, H = 0, X = 0, Y = 0;
    bool                                  Visible = false;
};

struct OverlayConsts
{
    float P01[4];
    float P23[4];
    float Color[4];
    float Screen[4];
};

struct OverlayQuad
{
    float P[8];
    float Color[4];
};

struct Consts
{
    float Mvp[16];
    float Mode[4];
};

constexpr int kMaxLights = 8;

struct MeshConsts
{
    float World[16];
    float Normal[16];
    float Camera[16];
    float Color[4];
    float Params[4];
    float Eye[4];
    float WarpOn[4];
    float Warp[8][4];
};

struct LightConsts
{
    float Ambient[4];
    float Count[4];
    float Vec[kMaxLights][4];
    float Color[kMaxLights][4];
    float ShadowVP[16];
    float ShadowInfo[4];
    float ShadowInfo2[4];
    float Fidelity[4];
    float ShadowInfo3[4];
    float CascVP[4][16];
    float CascRect[4][4];
    float CascInfo[4][4];
    float CascFocus[4];
    float CascMeta[4];
};

// Side of the (square) shadow map. Fixed for the renderer's life: every mesh / model SRB points at this texture. SPARKYEDIT_SHADOW_SIZE overrides it (512..16384).
constexpr int kShadowMapSize = 2048;

struct MeshVertex
{
    float P[3];
    float N[3];
    float UV[2];
};

// One built-in mesh: immutable GPU buffers + its material
struct MeshData
{
    RefCntAutoPtr<IBuffer> VB, IB;
    Uint32 IndexCount = 0;
    float  Albedo[3]  = {0.80f, 0.82f, 0.86f};
    float  Specular   = 0.06f;
    float  Shininess  = 48.f;
    float  Checker    = 0.f;
    float  Edge       = 0.f;

    // imported model parts only (SR_ModelPartCreate)
    bool                                  Used = false;
    RefCntAutoPtr<ITexture>               Tex;
    RefCntAutoPtr<IShaderResourceBinding> Srb;
    RefCntAutoPtr<IShaderResourceBinding> ShadowSrb;   // cut out parts only: the shadow pass's own binding (base colour texture for the alpha test)
    float                                 BaseAlpha = 1.f;
    bool                                  Cutout    = false;
    bool                                  Blend     = false;   // alpha blended (glTF BLEND: water, glass), drawn after the opaque parts
    float                                 Cutoff    = 0.5f;
};

// Geometry: unit sized (cube edge 1, sphere diameter 1), centred on the origin. Winding does not matter: meshes are drawn with no culling.
void BuildCube(std::vector<MeshVertex>& v, std::vector<Uint32>& idx)
{
    struct Face { float n[3], u[3], v[3]; };
    const Face faces[6] = {
        {{1, 0, 0}, {0, 0, -1}, {0, 1, 0}}, {{-1, 0, 0}, {0, 0, 1}, {0, 1, 0}},
        {{0, 1, 0}, {1, 0, 0}, {0, 0, -1}}, {{0, -1, 0}, {1, 0, 0}, {0, 0, 1}},
        {{0, 0, 1}, {1, 0, 0}, {0, 1, 0}},  {{0, 0, -1}, {-1, 0, 0}, {0, 1, 0}},
    };
    const float cu[4] = {-1, 1, 1, -1}, cv[4] = {-1, -1, 1, 1}; // corner order: uv (0,0) (1,0) (1,1) (0,1)
    for (const Face& f : faces)
    {
        const Uint32 base = (Uint32)v.size();
        for (int c = 0; c < 4; ++c)
        {
            MeshVertex mv{};
            for (int a = 0; a < 3; ++a)
            {
                mv.P[a] = 0.5f * f.n[a] + 0.5f * cu[c] * f.u[a] + 0.5f * cv[c] * f.v[a];
                mv.N[a] = f.n[a];
            }
            mv.UV[0] = cu[c] * 0.5f + 0.5f;
            mv.UV[1] = 1.f - (cv[c] * 0.5f + 0.5f); // picture top is v = 0
            v.push_back(mv);
        }
        const Uint32 q[6] = {0, 1, 2, 0, 2, 3};
        for (Uint32 i : q)
            idx.push_back(base + i);
    }
}

void BuildSphere(std::vector<MeshVertex>& v, std::vector<Uint32>& idx)
{
    constexpr int   kSegments = 48, kRings = 24;
    constexpr float kPi = 3.14159265358979f, kRadius = 0.5f;
    for (int y = 0; y <= kRings; ++y)
    {
        const float tv  = (float)y / kRings;
        const float phi = tv * kPi;
        for (int x = 0; x <= kSegments; ++x)
        {
            const float tu = (float)x / kSegments;
            const float th = tu * 2.f * kPi;
            MeshVertex mv{};
            mv.N[0] = std::sin(phi) * std::cos(th);
            mv.N[1] = std::cos(phi);
            mv.N[2] = std::sin(phi) * std::sin(th);
            for (int a = 0; a < 3; ++a)
                mv.P[a] = mv.N[a] * kRadius;
            mv.UV[0] = tu;
            mv.UV[1] = tv;
            v.push_back(mv);
        }
    }
    for (int y = 0; y < kRings; ++y)
        for (int x = 0; x < kSegments; ++x)
        {
            const Uint32 a = (Uint32)(y * (kSegments + 1) + x), b = a + 1, c = a + (kSegments + 1), d = c + 1;
            const Uint32 q[6] = {a, c, b, b, c, d};
            for (Uint32 i : q)
                idx.push_back(i);
        }
}

// A decoder texture (ID3D11Texture2D*) wrapped for Diligent, with its own SRB so a frame costs no rebinding.
struct ExtTex
{
    ID3D11Texture2D*                       Key = nullptr; // identity only; the wrapper below holds its own reference
    RefCntAutoPtr<ITexture>                Tex;
    RefCntAutoPtr<IShaderResourceBinding>  Srb;
    uint64_t                               LastFrame = 0;
};

struct Slot
{
    std::vector<ExtTex>                    Ext;   // zero-copy textures seen on this slot (the decoder rotates a few per clip)
    RefCntAutoPtr<ITexture>                TexA, TexB, TexC;
    RefCntAutoPtr<IBuffer>                 Cb;
    RefCntAutoPtr<IShaderResourceBinding>  Srb;
    int                                    Width = 0, Height = 0, Layout = -1;
    bool                                   Hd = true;
};

struct DrawCmd
{
    int   Slot = -1;
    int   Mesh = -1;   // >= 0: a mesh (index into SRRenderer::Meshes); Model is then the plain WORLD matrix (no perspective fold) and Slot is unused
    IShaderResourceBinding* Srb = nullptr; // set for zero-copy layers (a slot's ExtTex SRB); null = use the slot's own SRB
    Mat4  Model;
    float Opacity;
    float Alpha = 0.f; // 1 = use the picture's own straight alpha (built-in 3D objects)
    bool  Depth = false;   // a picture of the 3D scene: drawn with the mesh camera and depth tested against the meshes
    bool  Warped = false;  // a mesh with a corner pin: Warp holds where its 8 box corners go (mesh space)
    float Warp[8][3] = {};
    int   Filter = 0;      // model parts only: texture filtering, 0 smooth / 1 pixelated / 2 nearest (see SampleBase in the model shader)
};

} // namespace

// Culling distance: true when a (not corner pinned) mesh / model draw lies entirely farther than 'dist' from the eye. Same bounding sphere the shadow pass uses.
static bool DrawBeyondDistance(const DrawCmd& d, const float* eye, float dist)
{
    if (d.Warped || d.Mesh < 0)
        return false;
    const float* m  = d.Model.m;
    const float  n0 = std::sqrt(m[0] * m[0] + m[1] * m[1] + m[2] * m[2]);
    const float  n1 = std::sqrt(m[4] * m[4] + m[5] * m[5] + m[6] * m[6]);
    const float  n2 = std::sqrt(m[8] * m[8] + m[9] * m[9] + m[10] * m[10]);
    const float  r  = d.Mesh == 0 ? 0.5f * std::sqrt(n0 * n0 + n1 * n1 + n2 * n2) : 0.5f * std::max(n0, std::max(n1, n2));
    const float  dx = m[12] - eye[0], dy = m[13] - eye[1], dz = m[14] - eye[2];
    return std::sqrt(dx * dx + dy * dy + dz * dz) - r > dist;
}

static Uint32 GetEnvInt(const char* name, int fallback)
{
    char  buf[32] = {};
    DWORD n       = GetEnvironmentVariableA(name, buf, (DWORD)sizeof(buf));
    if (n == 0 || n >= sizeof(buf))
        return (Uint32)fallback;
    return (Uint32)std::atoi(buf);
}

struct SRRenderer
{
    RefCntAutoPtr<IRenderDevice>   Device;
    RefCntAutoPtr<IDeviceContext>  Ctx;
    RefCntAutoPtr<ISwapChain>      Swap;
    RefCntAutoPtr<IPipelineState>  Pso;
    RefCntAutoPtr<IPipelineState>  PsoDepth;   // the same layer pipeline, depth tested + written: a picture that lives in the 3D scene intersects the meshes
    RefCntAutoPtr<ITexture>        Dummy; // 1x1 R8, bound to the texture slots a layout does not use

    Slot                 Bg;    // the black canvas, drawn first (so its bounds show against the grey window)
    std::vector<Slot>    Slots;
    std::vector<DrawCmd> Draws;
    int CanvasW = 1920, CanvasH = 1080;

    RefCntAutoPtr<IRenderDeviceD3D11> Dev11;     // only when attached to a host D3D11 device (SR_CreateShared)
    bool                              Shared  = false;
    uint64_t                          FrameId = 0;

    // The canvas: layers are drawn into this texture at the project's own resolution, then it is scaled into the window
    RefCntAutoPtr<ITexture>               CanvasRT;
    int                                   RtW = 0, RtH = 0;
    bool                                  CanvasValid = false;   // CanvasRT holds a finished picture (Redraw can just blit it again)
    RefCntAutoPtr<IPipelineState>         BlitPoint, BlitLinear;
    RefCntAutoPtr<IShaderResourceBinding> BlitPointSrb, BlitLinearSrb;

    // On-screen controls of the viewer (see SR_SetOverlay): drawn in window pixels after the blit
    std::vector<OverlayQuad>              Overlay;
    RefCntAutoPtr<IPipelineState>         OverlayPso;
    RefCntAutoPtr<IShaderResourceBinding> OverlaySrb;
    RefCntAutoPtr<IBuffer>                OverlayCb;

    // Depth + multisampling for the canvas. SampleCount 1 = no MSAA (CanvasMS stays null and the layers are drawn straight into CanvasRT).
    int                                   SampleCount = 1;
    RefCntAutoPtr<ITexture>               CanvasMS;
    RefCntAutoPtr<ITexture>               CanvasDS;

    // 3D: camera, lights and the built-in meshes
    float                                 CameraDistance = 0.f;                       // 0 = orthographic, > 0 = perspective camera on +Z at this distance
    float                                 Ambient[3]     = {0.30f, 0.30f, 0.30f};
    std::vector<SRLight>                  Lights;
    RefCntAutoPtr<IPipelineState>         MeshPso;
    RefCntAutoPtr<IShaderResourceBinding> MeshSrb;
    RefCntAutoPtr<IBuffer>                MeshCb, LightCb;
    MeshData                              Meshes[2];                                  // SR_MESH_CUBE, SR_MESH_SPHERE
    bool                                  MeshReady = false;

    // Imported glTF models: same shaders as the meshes (MODEL variant, base colour texture), parts uploaded by SR_ModelPartCreate
    RefCntAutoPtr<IPipelineState>         ModelPso;
    RefCntAutoPtr<IPipelineState>         ModelBlendPso;   // the same pipeline, depth tested but NOT written: see-through surfaces do not hide each other
    RefCntAutoPtr<ITexture>               WhiteTex;
    std::vector<MeshData>                 ModelParts;
    bool                                  ModelReady = false;
    std::string                           MeshError;

    // Shadows (SR_SetShadows). One map for one light: the first Sun, else the first Light. Rendered at the start of every canvas pass.
    RefCntAutoPtr<ITexture>               ShadowTex;
    RefCntAutoPtr<IPipelineState>         ShadowPso;         // depth only, every opaque mesh / model part
    RefCntAutoPtr<IPipelineState>         ShadowCutoutPso;   // + alpha test, for cut out model parts
    RefCntAutoPtr<IShaderResourceBinding> ShadowSrb;
    // The ONE shadow system (ShadowSystem.h/.cpp): picks the light, gathers the casters, sizes the map, detects changes, redraws what changed. This struct only
    // owns the GPU objects and implements IShadowBackend (SRShadowBackend below).
    ShadowSystem                          Shadow;
    int                                   ShadowSize     = kShadowMapSize;   // side of the texture that exists right now
    uint32_t                              ShadowTexEpoch = 1;                // bumped whenever the texture is recreated (its content is gone)
    RefCntAutoPtr<IPipelineState>         ShadowClearPso;                    // resets the depth of a scissor rectangle of the map to 1
    RefCntAutoPtr<IShaderResourceBinding> ShadowClearSrb;
    bool                                  ShadowReady    = false;            // the map and the depth only pipeline exist
    float                                 SpecularScale  = 1.f;              // multiplies every specular highlight
    float                                 CullDistance   = 0.f;              // SR_SetCullDistance: Scene Viewer only. Meshes / models / shadow casters entirely farther than this from the eye are skipped; 0 = off

    // Scene view (free camera, see SR_SetViewCamera): the world is drawn straight into a window-sized canvas with this camera
    bool                                  ViewActive = false;
    SRFrameStats                          LastStats{};           // timings of the last frame (SR_GetFrameStats)

    // GPU timing: timestamp queries (4 per frame: start, after the shadow pass, after the scene pass, before Present) in a ring, read back a few frames late
    // without ever blocking. D3D11 in Diligent only resolves timestamps when FinishFrame() is called once per frame (see Draw).
    static constexpr int kGpuRing = 6;
    struct GpuSlot
    {
        RefCntAutoPtr<IQuery> Q[4];
        bool                  Pending = false;   // the 4 timestamps were written and not read yet
        Uint32                Marked  = 0;       // bit i: timestamp i was written this frame
        Uint64                Seq     = 0;
    };
    GpuSlot  GpuRing[kGpuRing];
    int      GpuCur       = 0;                   // slot of the frame being recorded
    Uint64   GpuSeq       = 0;
    bool     GpuTiming    = false;               // queries exist and the device supports them
    bool     GpuFrameOpen = false;
    bool     ShadowFast   = GetEnvInt("SPARKYEDIT_SHADOW_FAST", 1) != 0;                // the receiver shader built with SHADOW_FAST (false: the legacy filter, after a compile failure or SPARKYEDIT_SHADOW_FAST=0)
    bool     ShadowLookupOn = GetEnvInt("SPARKYEDIT_SHADOW_LOOKUP", 1) != 0;              // SPARKYEDIT_SHADOW_LOOKUP=0 switches the receivers' lookup off (measuring only)
    void GpuInit();
    void GpuBegin();
    void GpuMark(int i);
    void GpuEnd();
    void GpuPoll();

    Mat4                                  ViewProj{};
    float                                 ViewEye[3]   = {0.f, 0.f, 5.f};
    float                                 ViewClear[3] = {0.07f, 0.07f, 0.075f};
    std::vector<ViewVertex>               ViewGeo[2];            // 0: depth tested, 1: on top of everything
    RefCntAutoPtr<IPipelineState>         GeoPso[2];
    RefCntAutoPtr<IShaderResourceBinding> GeoSrb[2];
    RefCntAutoPtr<IBuffer>                GeoVb;
    Uint32                                GeoVbCapacity = 0;      // in vertices
    RefCntAutoPtr<IPipelineState>         HudPso;
    RefCntAutoPtr<IBuffer>                HudCb;
    HudImage                              Hud[8];

    int  PickSampleCount();
    bool CreateViewPipelines();
    void DrawGeo(int pass);
    void DrawHud();
    bool CreateMeshPipeline();
    bool CreateModelPipeline();
    bool CreateMeshes();
    void UpdateLights();
    bool DrawMesh(const DrawCmd& d, const Mat4& camera, bool shadowPass = false);
    bool CreateShadowMap();
    bool MakeShadowTexture(int size, RefCntAutoPtr<ITexture>& out);
    bool ResizeShadowMap(int size);
    void BindShadowTexture();
    bool CreateShadowPipelines();
    void RenderShadowMap(const Mat4& camera);
    bool IsBlendedModel(const DrawCmd& d) const
    {
        if (d.Mesh < 2 || !ModelReady || !ModelBlendPso)
            return false;
        const size_t k = (size_t)(d.Mesh - 2);
        return k < ModelParts.size() && ModelParts[k].Used && ModelParts[k].Blend;
    }
    bool EnsureCb(Slot& s);
    bool CreatePipeline();
    bool CreateBlitPipelines();
    bool CreateOverlayPipeline();
    void DrawOverlay();
    bool CreateBackground();
    bool EnsureSlot(Slot& s, int w, int h, int layout);
    bool EnsureCanvas(int w, int h);
    void RenderCanvas();
    void Blit();
    void Draw(bool renderCanvas);
};

static TEXTURE_FORMAT FormatA(int layout) { return layout == SR_BGRA ? TEX_FORMAT_BGRA8_UNORM : TEX_FORMAT_R8_UNORM; }

bool SRRenderer::CreatePipeline()
{
    GraphicsPipelineStateCreateInfo ci;
    ci.PSODesc.Name         = "Sparky layer PSO";
    ci.PSODesc.PipelineType = PIPELINE_TYPE_GRAPHICS;

    const SwapChainDesc& sc                     = Swap->GetDesc();
    ci.GraphicsPipeline.NumRenderTargets        = 1;
    ci.GraphicsPipeline.RTVFormats[0]           = sc.ColorBufferFormat;
    SampleCount                                 = PickSampleCount();
    ci.GraphicsPipeline.DSVFormat               = TEX_FORMAT_D32_FLOAT; // the canvas has a depth buffer (meshes use it); flat layers neither test nor write it
    ci.GraphicsPipeline.SmplDesc.Count          = (Uint8)SampleCount;
    ci.GraphicsPipeline.PrimitiveTopology       = PRIMITIVE_TOPOLOGY_TRIANGLE_LIST;
    ci.GraphicsPipeline.RasterizerDesc.CullMode = CULL_MODE_NONE;
    ci.GraphicsPipeline.RasterizerDesc.ScissorEnable = True; // layers never draw into the letterbox bars
    ci.GraphicsPipeline.DepthStencilDesc.DepthEnable = False;

    // Straight alpha: layers composite with their opacity
    RenderTargetBlendDesc& bd = ci.GraphicsPipeline.BlendDesc.RenderTargets[0];
    bd.BlendEnable    = True;
    bd.SrcBlend       = BLEND_FACTOR_SRC_ALPHA;
    bd.DestBlend      = BLEND_FACTOR_INV_SRC_ALPHA;
    bd.BlendOp        = BLEND_OPERATION_ADD;
    bd.SrcBlendAlpha  = BLEND_FACTOR_ONE;
    bd.DestBlendAlpha = BLEND_FACTOR_INV_SRC_ALPHA;
    bd.BlendOpAlpha   = BLEND_OPERATION_ADD;

    ShaderCreateInfo sci;
    sci.SourceLanguage = SHADER_SOURCE_LANGUAGE_HLSL;
    sci.CompileFlags   = SHADER_COMPILE_FLAG_PACK_MATRIX_ROW_MAJOR;

    RefCntAutoPtr<IShader> vs, ps;
    sci.Desc.ShaderType = SHADER_TYPE_VERTEX;
    sci.EntryPoint      = "main";
    sci.Desc.Name       = "Sparky VS";
    sci.Source          = kVS;
    Device->CreateShader(sci, &vs);

    sci.Desc.ShaderType = SHADER_TYPE_PIXEL;
    sci.Desc.Name       = "Sparky PS";
    sci.Source          = kPS;
    Device->CreateShader(sci, &ps);
    if (!vs || !ps)
        return false;

    ci.pVS = vs;
    ci.pPS = ps;

    // Every variable is mutable: each layer slot has its own SRB (its textures and its constant buffer)
    ci.PSODesc.ResourceLayout.DefaultVariableType = SHADER_RESOURCE_VARIABLE_TYPE_MUTABLE;
    // Anisotropic, not plain trilinear: with trilinear the mip level follows the MOST shrunk axis, so squashing a picture's height to 10% also
    // blurred its width (a mip 10x smaller in both directions). Anisotropic keeps each axis at its own detail level. For layers that are
    // not squashed, or that have no mips (decoded video), it behaves exactly like linear.
    SamplerDesc linearClamp;
    linearClamp.MinFilter     = FILTER_TYPE_ANISOTROPIC;
    linearClamp.MagFilter     = FILTER_TYPE_ANISOTROPIC;
    linearClamp.MipFilter     = FILTER_TYPE_ANISOTROPIC;
    linearClamp.AddressU      = TEXTURE_ADDRESS_CLAMP;
    linearClamp.AddressV      = TEXTURE_ADDRESS_CLAMP;
    linearClamp.AddressW      = TEXTURE_ADDRESS_CLAMP;
    linearClamp.MaxAnisotropy = 16;
    ImmutableSamplerDesc samplers[] = {{SHADER_TYPE_PIXEL, "g_Sampler", linearClamp}};
    ci.PSODesc.ResourceLayout.ImmutableSamplers    = samplers;
    ci.PSODesc.ResourceLayout.NumImmutableSamplers = 1;

    Device->CreateGraphicsPipelineState(ci, &Pso);
    if (!Pso)
        return false;

    // Pictures of the 3D scene: same shaders and resources (so the same SRBs), but depth tested against the meshes and written like them.
    // Optional: without it they are drawn flat in painter's order, as before.
    ci.PSODesc.Name = "Sparky layer PSO (depth)";
    ci.GraphicsPipeline.DepthStencilDesc.DepthEnable      = True;
    ci.GraphicsPipeline.DepthStencilDesc.DepthWriteEnable = True;
    ci.GraphicsPipeline.DepthStencilDesc.DepthFunc        = COMPARISON_FUNC_LESS;
    Device->CreateGraphicsPipelineState(ci, &PsoDepth);

    TextureDesc td;
    td.Name      = "Sparky dummy";
    td.Type      = RESOURCE_DIM_TEX_2D;
    td.Width     = 1;
    td.Height    = 1;
    td.Format    = TEX_FORMAT_R8_UNORM;
    td.BindFlags = BIND_SHADER_RESOURCE;
    td.Usage     = USAGE_DEFAULT;
    Device->CreateTexture(td, nullptr, &Dummy);
    if (!(Dummy != nullptr && CreateBackground() && CreateBlitPipelines()))
        return false;

    // The overlay is optional: if it cannot be created the viewer still works, just without on-screen controls
    if (!CreateOverlayPipeline())
    {
        OutputDebugStringA("SceneRenderer: the overlay pipeline could not be created, the viewer has no on-screen controls\n");
        g_lastError.clear();
        OverlayPso.Release();
        OverlaySrb.Release();
        OverlayCb.Release();
    }

    // The scene view's geometry and HUD pipelines are optional as well (only the Scene Viewer window needs them)
    if (!CreateViewPipelines())
    {
        OutputDebugStringA("SceneRenderer: the scene view pipelines could not be created, the scene viewer has no grid, gizmos or toolbar\n");
        g_lastError.clear();
        for (int i = 0; i < 2; ++i)
        {
            GeoPso[i].Release();
            GeoSrb[i].Release();
        }
        HudPso.Release();
        HudCb.Release();
    }

    // The meshes are optional too: without them the C# side falls back to its CPU-rendered picture (SR_MeshSupported tells it)
    if (!CreateMeshPipeline() || !CreateMeshes())
    {
        MeshError = g_lastError.empty() ? "The mesh pipeline could not be created" : g_lastError;
        g_lastError.clear();
        OutputDebugStringA(("SceneRenderer: no 3D meshes: " + MeshError + "\n").c_str());
        MeshReady = false;
        MeshPso.Release();
        MeshSrb.Release();
        MeshCb.Release();
        LightCb.Release();
        for (MeshData& m : Meshes)
            m = MeshData{};
    }
    else
    {
        MeshReady = true;

        // Imported models are optional on top of the meshes
        ModelReady = CreateModelPipeline();
        if (!ModelReady)
        {
            OutputDebugStringA(("SceneRenderer: no imported models: " + g_lastError + "\n").c_str());
            g_lastError.clear();
            ModelPso.Release();
            ModelBlendPso.Release();
            WhiteTex.Release();
        }
    }
    return true;
}

int SRRenderer::PickSampleCount()
{
    static const Uint32 want = GetEnvInt("SPARKYEDIT_MSAA", 4); // 0 / 1: off, 2, 4, 8
    if (want < 2)
        return 1;
    const Uint32 c = (Uint32)Device->GetTextureFormatInfoExt(Swap->GetDesc().ColorBufferFormat).SampleCounts &
                     (Uint32)Device->GetTextureFormatInfoExt(TEX_FORMAT_D32_FLOAT).SampleCounts;
    if (want >= 8 && (c & (Uint32)SAMPLE_COUNT_8))
        return 8;
    if (want >= 4 && (c & (Uint32)SAMPLE_COUNT_4))
        return 4;
    if (c & (Uint32)SAMPLE_COUNT_2)
        return 2;
    return 1;
}

bool SRRenderer::CreateMeshPipeline()
{
    GraphicsPipelineStateCreateInfo ci;
    ci.PSODesc.Name         = "Sparky mesh PSO";
    ci.PSODesc.PipelineType = PIPELINE_TYPE_GRAPHICS;

    const SwapChainDesc& sc                     = Swap->GetDesc();
    ci.GraphicsPipeline.NumRenderTargets        = 1;
    ci.GraphicsPipeline.RTVFormats[0]           = sc.ColorBufferFormat;
    ci.GraphicsPipeline.DSVFormat               = TEX_FORMAT_D32_FLOAT;
    ci.GraphicsPipeline.SmplDesc.Count          = (Uint8)SampleCount;
    ci.GraphicsPipeline.PrimitiveTopology       = PRIMITIVE_TOPOLOGY_TRIANGLE_LIST;
    ci.GraphicsPipeline.RasterizerDesc.CullMode = CULL_MODE_NONE; // closed convex solids: the depth test alone hides the back faces
    ci.GraphicsPipeline.RasterizerDesc.ScissorEnable = True;
    ci.GraphicsPipeline.DepthStencilDesc.DepthEnable      = True;
    ci.GraphicsPipeline.DepthStencilDesc.DepthWriteEnable = True;
    ci.GraphicsPipeline.DepthStencilDesc.DepthFunc        = COMPARISON_FUNC_LESS;

    RenderTargetBlendDesc& bd = ci.GraphicsPipeline.BlendDesc.RenderTargets[0];
    bd.BlendEnable    = True;
    bd.SrcBlend       = BLEND_FACTOR_SRC_ALPHA;
    bd.DestBlend      = BLEND_FACTOR_INV_SRC_ALPHA;
    bd.BlendOp        = BLEND_OPERATION_ADD;
    bd.SrcBlendAlpha  = BLEND_FACTOR_ONE;
    bd.DestBlendAlpha = BLEND_FACTOR_INV_SRC_ALPHA;
    bd.BlendOpAlpha   = BLEND_OPERATION_ADD;

    const std::string vsSource = std::string(kMeshCommon) + kMeshVS;
    const std::string psSourceLegacy = std::string(kMeshCommon) + kMeshPS + kMeshPS2;
    const std::string psSourceFast   = std::string("#define SHADOW_FAST 1\n") + psSourceLegacy;
    std::string       psSource       = ShadowFast ? psSourceFast : psSourceLegacy;

    ShaderCreateInfo sci;
    sci.SourceLanguage = SHADER_SOURCE_LANGUAGE_HLSL;
    sci.CompileFlags   = SHADER_COMPILE_FLAG_PACK_MATRIX_ROW_MAJOR;

    RefCntAutoPtr<IShader> vs, ps;
    sci.Desc.ShaderType = SHADER_TYPE_VERTEX;
    sci.EntryPoint      = "main";
    sci.Desc.Name       = "Sparky mesh VS";
    sci.Source          = vsSource.c_str();
    Device->CreateShader(sci, &vs);

    sci.Desc.ShaderType = SHADER_TYPE_PIXEL;
    sci.Desc.Name       = "Sparky mesh PS";
    sci.Source          = psSource.c_str();
    Device->CreateShader(sci, &ps);
    if (!ps && ShadowFast)
    {
        // The fast shadow filter did not compile (this machine's HLSL compiler): fall back to the legacy filter for good
        ShadowFast = false;
        sci.Source = psSourceLegacy.c_str();
        Device->CreateShader(sci, &ps);
    }
    if (!vs || !ps)
        return false;

    ci.pVS = vs;
    ci.pPS = ps;

    // position (float3), normal (float3), uv (float2): one interleaved vertex buffer, offsets and stride computed by Diligent
    LayoutElement layout[] = {
        LayoutElement{0, 0, 3, VT_FLOAT32, False},
        LayoutElement{1, 0, 3, VT_FLOAT32, False},
        LayoutElement{2, 0, 2, VT_FLOAT32, False},
    };
    ci.GraphicsPipeline.InputLayout.LayoutElements = layout;
    ci.GraphicsPipeline.InputLayout.NumElements    = 3;

    ci.PSODesc.ResourceLayout.DefaultVariableType = SHADER_RESOURCE_VARIABLE_TYPE_MUTABLE;

    Device->CreateGraphicsPipelineState(ci, &MeshPso);
    if (!MeshPso)
        return false;

    auto makeCb = [&](const char* name, Uint64 size, RefCntAutoPtr<IBuffer>& out) {
        BufferDesc cb;
        cb.Name           = name;
        cb.Size           = size;
        cb.Usage          = USAGE_DYNAMIC;
        cb.BindFlags      = BIND_UNIFORM_BUFFER;
        cb.CPUAccessFlags = CPU_ACCESS_WRITE;
        Device->CreateBuffer(cb, nullptr, &out);
        return out != nullptr;
    };
    if (!makeCb("Sparky mesh constants", sizeof(MeshConsts), MeshCb) || !makeCb("Sparky light constants", sizeof(LightConsts), LightCb))
        return false;

    // The shadow map: optional. Without it (old GPU, failed pipeline) the meshes are lit as before, only SR_SetShadows does nothing.
    ShadowReady = CreateShadowMap();
    if (!ShadowReady)
        OutputDebugStringA("SceneRenderer: no shadow map, shadows are off\n");

    MeshPso->CreateShaderResourceBinding(&MeshSrb, true);
    if (!MeshSrb)
        return false;
    if (IShaderResourceVariable* v = MeshSrb->GetVariableByName(SHADER_TYPE_PIXEL, "g_ShadowTex"))
        if (ShadowTex)
            v->Set(ShadowTex->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE));
    if (IShaderResourceVariable* v = MeshSrb->GetVariableByName(SHADER_TYPE_VERTEX, "MeshConstants"))
        v->Set(MeshCb);
    if (IShaderResourceVariable* v = MeshSrb->GetVariableByName(SHADER_TYPE_PIXEL, "MeshConstants"))
        v->Set(MeshCb);
    if (IShaderResourceVariable* v = MeshSrb->GetVariableByName(SHADER_TYPE_PIXEL, "LightConstants"))
        v->Set(LightCb);
    else
    {
        g_lastError = "The mesh pixel shader has no LightConstants buffer";
        return false;
    }
    if (ShadowReady)
    {
        ShadowReady = CreateShadowPipelines();
        if (!ShadowReady)
            OutputDebugStringA("SceneRenderer: the shadow pipeline could not be built, shadows are off\n");
    }
    return true;
}

// The shadow map: a square D32 texture that is both the depth target of the shadow pass and a shader resource of the mesh / model pixel shaders.
bool SRRenderer::MakeShadowTexture(int size, RefCntAutoPtr<ITexture>& out)
{
    TextureDesc td;
    td.Name      = "Sparky shadow map";
    td.Type      = RESOURCE_DIM_TEX_2D;
    td.Width     = (Uint32)size;
    td.Height    = (Uint32)size;
    td.MipLevels = 1;
    td.Format    = TEX_FORMAT_D32_FLOAT;
    td.BindFlags = BIND_DEPTH_STENCIL | BIND_SHADER_RESOURCE;
    td.Usage     = USAGE_DEFAULT;
    td.ClearValue.Format             = TEX_FORMAT_D32_FLOAT;
    td.ClearValue.DepthStencil.Depth = 1.f;
    Device->CreateTexture(td, nullptr, &out);
    return out != nullptr;
}

bool SRRenderer::CreateShadowMap()
{
    Shadow.Settings.Incremental = GetEnvInt("SPARKYEDIT_SHADOW_INCREMENTAL", 1) != 0;
    Shadow.Settings.FitMargin   = (float)std::min<Uint32>(GetEnvInt("SPARKYEDIT_SHADOW_MARGIN", 8), 50u) / 100.f;
    Shadow.Settings.StatsLog    = GetEnvInt("SPARKYEDIT_SHADOW_STATS", 0) != 0;
    int size = (int)GetEnvInt("SPARKYEDIT_SHADOW_SIZE", kShadowMapSize); // the starting size; SR_SetFidelity changes it
    size     = std::clamp(size, 512, 16384);
    ShadowSize = size;
    Shadow.Settings.MaxSize = size;

    if (MakeShadowTexture(size, ShadowTex))
        return true;

    // No depth texture that a shader can read (very old GPU): a 1x1 "fully lit" texture keeps the mesh shaders' g_ShadowTex bound, so the meshes
    // still draw. ShadowReady stays false: no shadow pass, no lookups.
    TextureDesc fd;
    fd.Name      = "Sparky shadow placeholder";
    fd.Type      = RESOURCE_DIM_TEX_2D;
    fd.Width     = 1;
    fd.Height    = 1;
    fd.MipLevels = 1;
    fd.Format    = TEX_FORMAT_R32_FLOAT;
    fd.BindFlags = BIND_SHADER_RESOURCE;
    fd.Usage     = USAGE_IMMUTABLE;
    const float       one = 1.f;
    TextureSubResData sub;
    sub.pData  = &one;
    sub.Stride = sizeof(float);
    TextureData data;
    data.pSubResources   = &sub;
    data.NumSubresources = 1;
    Device->CreateTexture(fd, &data, &ShadowTex);
    return false;
}

// Depth only pipelines for the shadow pass: the mesh vertex shader (so a corner pinned object casts the shadow of its bent shape) and, for cut out model
// parts, a pixel shader that discards the holes.
bool SRRenderer::CreateShadowPipelines()
{
    ShaderCreateInfo sci;
    sci.SourceLanguage = SHADER_SOURCE_LANGUAGE_HLSL;
    sci.CompileFlags   = SHADER_COMPILE_FLAG_PACK_MATRIX_ROW_MAJOR;

    const std::string vsSource = std::string(kMeshCommon) + kMeshVS;
    RefCntAutoPtr<IShader> vs;
    sci.Desc.ShaderType = SHADER_TYPE_VERTEX;
    sci.EntryPoint      = "main";
    sci.Desc.Name       = "Sparky shadow VS";
    sci.Source          = vsSource.c_str();
    Device->CreateShader(sci, &vs);
    if (!vs)
        return false;

    GraphicsPipelineStateCreateInfo ci;
    ci.PSODesc.Name         = "Sparky shadow PSO";
    ci.PSODesc.PipelineType = PIPELINE_TYPE_GRAPHICS;
    ci.GraphicsPipeline.NumRenderTargets        = 0;
    ci.GraphicsPipeline.DSVFormat               = TEX_FORMAT_D32_FLOAT;
    ci.GraphicsPipeline.PrimitiveTopology       = PRIMITIVE_TOPOLOGY_TRIANGLE_LIST;
    ci.GraphicsPipeline.RasterizerDesc.CullMode = CULL_MODE_NONE; // two sided: open surfaces (leaves, planes) cast from both sides
    ci.GraphicsPipeline.RasterizerDesc.ScissorEnable        = True;
    ci.GraphicsPipeline.RasterizerDesc.DepthBias            = 100;   // + slope scaled bias: the rest of the acne protection is the normal offset in the pixel shader
    ci.GraphicsPipeline.RasterizerDesc.SlopeScaledDepthBias = 2.f;
    ci.GraphicsPipeline.DepthStencilDesc.DepthEnable      = True;
    ci.GraphicsPipeline.DepthStencilDesc.DepthWriteEnable = True;
    ci.GraphicsPipeline.DepthStencilDesc.DepthFunc        = COMPARISON_FUNC_LESS;

    LayoutElement layout[] = {
        LayoutElement{0, 0, 3, VT_FLOAT32, False},
        LayoutElement{1, 0, 3, VT_FLOAT32, False},
        LayoutElement{2, 0, 2, VT_FLOAT32, False},
    };
    ci.GraphicsPipeline.InputLayout.LayoutElements = layout;
    ci.GraphicsPipeline.InputLayout.NumElements    = 3;
    ci.PSODesc.ResourceLayout.DefaultVariableType  = SHADER_RESOURCE_VARIABLE_TYPE_MUTABLE;
    ci.pVS = vs;
    ci.pPS = nullptr;

    Device->CreateGraphicsPipelineState(ci, &ShadowPso);
    if (!ShadowPso)
        return false;
    ShadowPso->CreateShaderResourceBinding(&ShadowSrb, true);
    if (!ShadowSrb)
        return false;
    if (IShaderResourceVariable* v = ShadowSrb->GetVariableByName(SHADER_TYPE_VERTEX, "MeshConstants"))
        v->Set(MeshCb);

    // Cut out parts: optional (without it they cast a solid shadow)
    const std::string psSource = std::string(kMeshCommon) + kShadowCutoutPS;
    RefCntAutoPtr<IShader> ps;
    sci.Desc.ShaderType = SHADER_TYPE_PIXEL;
    sci.Desc.Name       = "Sparky shadow cutout PS";
    sci.Source          = psSource.c_str();
    Device->CreateShader(sci, &ps);
    if (ps)
    {
        ci.PSODesc.Name = "Sparky shadow cutout PSO";
        ci.pPS          = ps;
        SamplerDesc          sd{FILTER_TYPE_LINEAR, FILTER_TYPE_LINEAR, FILTER_TYPE_LINEAR, TEXTURE_ADDRESS_WRAP, TEXTURE_ADDRESS_WRAP, TEXTURE_ADDRESS_WRAP};
        ImmutableSamplerDesc samplers[] = {{SHADER_TYPE_PIXEL, "g_BaseSampler", sd}};
        ci.PSODesc.ResourceLayout.ImmutableSamplers    = samplers;
        ci.PSODesc.ResourceLayout.NumImmutableSamplers = 1;
        Device->CreateGraphicsPipelineState(ci, &ShadowCutoutPso);
    }
    if (!ShadowCutoutPso)
        OutputDebugStringA("SceneRenderer: cut out model parts will cast solid shadows\n");

    // Depth reset of a rectangle of the map (the scissor): one full screen triangle at depth 1, depth test off (ALWAYS), no depth clip so that exactly 1 is written.
    // Optional: without it the map is always redrawn whole.
    {
        static const char* kShadowClearVS = R"(
void main(in uint id : SV_VertexID, out float4 pos : SV_POSITION)
{
    float2 q = float2((id << 1) & 2, id & 2);
    pos = float4(q * 2.0 - 1.0, 1.0, 1.0);
}
)";
        RefCntAutoPtr<IShader> cvs;
        sci.Desc.ShaderType = SHADER_TYPE_VERTEX;
        sci.EntryPoint      = "main";
        sci.Desc.Name       = "Sparky shadow clear VS";
        sci.Source          = kShadowClearVS;
        Device->CreateShader(sci, &cvs);
        if (cvs)
        {
            GraphicsPipelineStateCreateInfo cci;
            cci.PSODesc.Name         = "Sparky shadow clear PSO";
            cci.PSODesc.PipelineType = PIPELINE_TYPE_GRAPHICS;
            cci.GraphicsPipeline.NumRenderTargets  = 0;
            cci.GraphicsPipeline.DSVFormat         = TEX_FORMAT_D32_FLOAT;
            cci.GraphicsPipeline.PrimitiveTopology = PRIMITIVE_TOPOLOGY_TRIANGLE_LIST;
            cci.GraphicsPipeline.RasterizerDesc.CullMode        = CULL_MODE_NONE;
            cci.GraphicsPipeline.RasterizerDesc.ScissorEnable   = True;
            cci.GraphicsPipeline.RasterizerDesc.DepthClipEnable = False;
            cci.GraphicsPipeline.DepthStencilDesc.DepthEnable      = True;
            cci.GraphicsPipeline.DepthStencilDesc.DepthWriteEnable = True;
            cci.GraphicsPipeline.DepthStencilDesc.DepthFunc        = COMPARISON_FUNC_ALWAYS;
            cci.PSODesc.ResourceLayout.DefaultVariableType = SHADER_RESOURCE_VARIABLE_TYPE_MUTABLE;
            cci.pVS = cvs;
            Device->CreateGraphicsPipelineState(cci, &ShadowClearPso);
            if (ShadowClearPso)
                ShadowClearPso->CreateShaderResourceBinding(&ShadowClearSrb, true);
            if (!ShadowClearSrb)
                ShadowClearPso.Release();
        }
        if (!ShadowClearPso)
            OutputDebugStringA("SceneRenderer: no depth reset pipeline, the shadow map is always redrawn whole\n");
    }
    return true;
}

bool SRRenderer::CreateModelPipeline()
{
    GraphicsPipelineStateCreateInfo ci;
    ci.PSODesc.Name         = "Sparky model PSO";
    ci.PSODesc.PipelineType = PIPELINE_TYPE_GRAPHICS;

    const SwapChainDesc& sc                     = Swap->GetDesc();
    ci.GraphicsPipeline.NumRenderTargets        = 1;
    ci.GraphicsPipeline.RTVFormats[0]           = sc.ColorBufferFormat;
    ci.GraphicsPipeline.DSVFormat               = TEX_FORMAT_D32_FLOAT;
    ci.GraphicsPipeline.SmplDesc.Count          = (Uint8)SampleCount;
    ci.GraphicsPipeline.PrimitiveTopology       = PRIMITIVE_TOPOLOGY_TRIANGLE_LIST;
    ci.GraphicsPipeline.RasterizerDesc.CullMode = CULL_MODE_NONE; // two sided (the pixel shader flips the normal of a back face)
    ci.GraphicsPipeline.RasterizerDesc.ScissorEnable = True;
    ci.GraphicsPipeline.DepthStencilDesc.DepthEnable      = True;
    ci.GraphicsPipeline.DepthStencilDesc.DepthWriteEnable = True;
    ci.GraphicsPipeline.DepthStencilDesc.DepthFunc        = COMPARISON_FUNC_LESS;

    RenderTargetBlendDesc& bd = ci.GraphicsPipeline.BlendDesc.RenderTargets[0];
    bd.BlendEnable    = True;
    bd.SrcBlend       = BLEND_FACTOR_SRC_ALPHA;
    bd.DestBlend      = BLEND_FACTOR_INV_SRC_ALPHA;
    bd.BlendOp        = BLEND_OPERATION_ADD;
    bd.SrcBlendAlpha  = BLEND_FACTOR_ONE;
    bd.DestBlendAlpha = BLEND_FACTOR_INV_SRC_ALPHA;
    bd.BlendOpAlpha   = BLEND_OPERATION_ADD;

    const std::string vsSource = std::string(kMeshCommon) + kMeshVS;
    const std::string psSourceLegacy = std::string("#define MODEL 1\n") + kMeshCommon + kMeshPS + kMeshPS2;
    const std::string psSourceFast   = std::string("#define SHADOW_FAST 1\n") + psSourceLegacy;
    std::string       psSource       = ShadowFast ? psSourceFast : psSourceLegacy;

    ShaderCreateInfo sci;
    sci.SourceLanguage = SHADER_SOURCE_LANGUAGE_HLSL;
    sci.CompileFlags   = SHADER_COMPILE_FLAG_PACK_MATRIX_ROW_MAJOR;

    RefCntAutoPtr<IShader> vs, ps;
    sci.Desc.ShaderType = SHADER_TYPE_VERTEX;
    sci.EntryPoint      = "main";
    sci.Desc.Name       = "Sparky model VS";
    sci.Source          = vsSource.c_str();
    Device->CreateShader(sci, &vs);

    sci.Desc.ShaderType = SHADER_TYPE_PIXEL;
    sci.Desc.Name       = "Sparky model PS";
    sci.Source          = psSource.c_str();
    Device->CreateShader(sci, &ps);
    if (!ps && ShadowFast)
    {
        ShadowFast = false; // see the mesh pipeline: the legacy filter after a compile failure
        sci.Source = psSourceLegacy.c_str();
        Device->CreateShader(sci, &ps);
    }
    if (!vs || !ps)
    {
        g_lastError = "The model shaders did not compile";
        return false;
    }

    ci.pVS = vs;
    ci.pPS = ps;

    LayoutElement layout[] = {
        LayoutElement{0, 0, 3, VT_FLOAT32, False},
        LayoutElement{1, 0, 3, VT_FLOAT32, False},
        LayoutElement{2, 0, 2, VT_FLOAT32, False},
    };
    ci.GraphicsPipeline.InputLayout.LayoutElements = layout;
    ci.GraphicsPipeline.InputLayout.NumElements    = 3;

    ci.PSODesc.ResourceLayout.DefaultVariableType = SHADER_RESOURCE_VARIABLE_TYPE_MUTABLE;
    // Anisotropic: a ground plane seen at a shallow angle (a Minecraft map stretching to the horizon) is shrunk much more along one axis than the other.
    // Trilinear takes the mip of the most shrunk axis, which smears it; anisotropic keeps the detail along the other axis. (Where the footprint is round it
    // behaves exactly like trilinear.) The shadow cut out pass keeps its own plain sampler: it reads the alpha with the normal mip selection on purpose.
    SamplerDesc sd{FILTER_TYPE_ANISOTROPIC, FILTER_TYPE_ANISOTROPIC, FILTER_TYPE_ANISOTROPIC, TEXTURE_ADDRESS_WRAP, TEXTURE_ADDRESS_WRAP, TEXTURE_ADDRESS_WRAP};
    sd.MaxAnisotropy = 16;
    ImmutableSamplerDesc samplers[] = {{SHADER_TYPE_PIXEL, "g_BaseSampler", sd}};
    ci.PSODesc.ResourceLayout.ImmutableSamplers    = samplers;
    ci.PSODesc.ResourceLayout.NumImmutableSamplers = 1;

    Device->CreateGraphicsPipelineState(ci, &ModelPso);
    if (!ModelPso)
    {
        g_lastError = "The model pipeline could not be created";
        return false;
    }

    // Same pipeline for alpha blended parts, with the depth write off (optional: without it they are drawn like the other parts)
    ci.PSODesc.Name = "Sparky model PSO (blend)";
    ci.GraphicsPipeline.DepthStencilDesc.DepthWriteEnable = False;
    Device->CreateGraphicsPipelineState(ci, &ModelBlendPso);
    if (!ModelBlendPso)
        OutputDebugStringA("SceneRenderer: the blended model pipeline could not be created, transparent materials are drawn solid\n");

    // 1x1 white: bound for a part whose material has no texture
    TextureDesc td;
    td.Name      = "Sparky model white";
    td.Type      = RESOURCE_DIM_TEX_2D;
    td.Width     = 1;
    td.Height    = 1;
    td.Format    = TEX_FORMAT_RGBA8_UNORM;
    td.BindFlags = BIND_SHADER_RESOURCE;
    td.Usage     = USAGE_IMMUTABLE;
    const Uint8        px[4] = {255, 255, 255, 255};
    TextureSubResData  sub;
    sub.pData  = px;
    sub.Stride = 4;
    TextureData data;
    data.pSubResources    = &sub;
    data.NumSubresources  = 1;
    Device->CreateTexture(td, &data, &WhiteTex);
    if (!WhiteTex)
    {
        g_lastError = "The model placeholder texture could not be created";
        return false;
    }
    return true;
}

bool SRRenderer::CreateMeshes()
{
    auto upload = [&](MeshData& m, const std::vector<MeshVertex>& v, const std::vector<Uint32>& idx, const char* name) {
        BufferDesc vb;
        vb.Name      = name;
        vb.Usage     = USAGE_IMMUTABLE;
        vb.BindFlags = BIND_VERTEX_BUFFER;
        vb.Size      = (Uint64)(v.size() * sizeof(MeshVertex));
        BufferData vd;
        vd.pData    = v.data();
        vd.DataSize = vb.Size;
        Device->CreateBuffer(vb, &vd, &m.VB);

        BufferDesc ib;
        ib.Name      = name;
        ib.Usage     = USAGE_IMMUTABLE;
        ib.BindFlags = BIND_INDEX_BUFFER;
        ib.Size      = (Uint64)(idx.size() * sizeof(Uint32));
        BufferData id;
        id.pData    = idx.data();
        id.DataSize = ib.Size;
        Device->CreateBuffer(ib, &id, &m.IB);

        m.IndexCount = (Uint32)idx.size();
        return m.VB != nullptr && m.IB != nullptr;
    };

    std::vector<MeshVertex> v;
    std::vector<Uint32>     idx;

    BuildCube(v, idx);
    Meshes[0].Specular  = 0.06f;
    Meshes[0].Checker   = 0.f;
    Meshes[0].Edge      = 1.f;
    if (!upload(Meshes[0], v, idx, "Sparky cube"))
        return false;

    v.clear();
    idx.clear();
    BuildSphere(v, idx);
    Meshes[1].Specular = 0.35f;
    Meshes[1].Checker  = 1.f;
    Meshes[1].Edge     = 0.f;
    return upload(Meshes[1], v, idx, "Sparky sphere");
}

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

    const ShadowConstants& sk = Shadow.Constants();
    std::memcpy(cb->ShadowVP, sk.VP, sizeof(cb->ShadowVP));
    std::memcpy(cb->ShadowInfo, sk.Info, sizeof(cb->ShadowInfo));
    std::memcpy(cb->ShadowInfo2, sk.Info2, sizeof(cb->ShadowInfo2));
    if (!sk.Active || !ShadowLookupOn)
        cb->ShadowInfo[0] = -1.f; // no light is "the shadow light": the pass may still have run, only the receivers' lookups are skipped
    cb->Fidelity[0]    = SpecularScale;
    cb->ShadowInfo3[0] = Shadow.Settings.Smoothing;
    cb->ShadowInfo3[1] = sk.CubeNear;
    cb->ShadowInfo3[2] = sk.CubeFar;
    cb->ShadowInfo3[3] = sk.CubeFace;
    static_assert(ShadowConstants::kMaxCascades == 4, "the light constants hold 4 cascades");
    std::memcpy(cb->CascVP, sk.CascVP, sizeof(cb->CascVP));
    std::memcpy(cb->CascRect, sk.CascRect, sizeof(cb->CascRect));
    std::memcpy(cb->CascInfo, sk.CascInfo, sizeof(cb->CascInfo));
    std::memcpy(cb->CascFocus, sk.Focus, sizeof(cb->CascFocus));
    cb->CascMeta[0] = (float)sk.Cascades;
}

// Draws one mesh. `camera` = world -> clip. Leaves the mesh pipeline bound.
bool SRRenderer::DrawMesh(const DrawCmd& d, const Mat4& camera, bool shadowPass)
{
    if (!MeshReady || d.Mesh < 0 || !MeshPso || !MeshSrb || !MeshCb)
        return false;
    if (shadowPass && (!ShadowReady || !ShadowPso || !ShadowSrb))
        return false;
    const bool isModel = d.Mesh >= 2; // 0 / 1: the built-in meshes, 2 + n: imported model part n
    const MeshData* mp = nullptr;
    if (isModel)
    {
        const size_t k = (size_t)(d.Mesh - 2);
        if (!ModelReady || !ModelPso || k >= ModelParts.size() || !ModelParts[k].Used || !ModelParts[k].Srb)
            return false;
        mp = &ModelParts[k];
    }
    else
    {
        mp = &Meshes[d.Mesh];
    }
    const MeshData& m = *mp;
    if (!m.VB || !m.IB || m.IndexCount == 0)
        return false;

    {
        MapHelper<MeshConsts> cb(Ctx, MeshCb, MAP_WRITE, MAP_FLAG_DISCARD);
        std::memcpy(cb->World, d.Model.m, sizeof(cb->World));
        const Mat4 n = NormalMatrix(d.Model);
        std::memcpy(cb->Normal, n.m, sizeof(cb->Normal));
        std::memcpy(cb->Camera, camera.m, sizeof(cb->Camera));
        cb->Color[0]  = m.Albedo[0];
        cb->Color[1]  = m.Albedo[1];
        cb->Color[2]  = m.Albedo[2];
        cb->Color[3]  = d.Opacity;
        cb->Params[0] = m.Checker;
        cb->Params[1] = m.Edge;
        cb->Params[2] = m.Specular;
        cb->Params[3] = m.Shininess;
        if (ViewActive)
        {
            cb->Eye[0] = ViewEye[0];
            cb->Eye[1] = ViewEye[1];
            cb->Eye[2] = ViewEye[2];
            cb->Eye[3] = 1.f; // a free camera is always a perspective one
        }
        else
        {
            cb->Eye[0] = 0.f;
            cb->Eye[1] = 0.f;
            cb->Eye[2] = CameraDistance;
            cb->Eye[3] = CameraDistance > 0.f ? 1.f : 0.f;
        }
        cb->WarpOn[0] = d.Warped ? 1.f : 0.f;
        cb->WarpOn[1] = cb->WarpOn[2] = cb->WarpOn[3] = 0.f;
        if (isModel)
        {
            cb->WarpOn[1] = m.Blend && ModelBlendPso ? 2.f : (m.Cutout || m.Blend ? 1.f : 0.f);
            cb->WarpOn[2] = m.Cutoff;
            cb->WarpOn[3] = m.BaseAlpha;
        }
        for (int k = 0; k < 8; ++k)
        {
            cb->Warp[k][0] = d.Warp[k][0];
            cb->Warp[k][1] = d.Warp[k][1];
            cb->Warp[k][2] = d.Warp[k][2];
            cb->Warp[k][3] = 0.f;
        }
        if (isModel)
            cb->Warp[0][3] = (float)std::clamp(d.Filter, 0, 2);
    }

    IPipelineState*         meshPso = isModel ? (m.Blend && ModelBlendPso ? ModelBlendPso.RawPtr() : ModelPso.RawPtr()) : MeshPso.RawPtr();
    IShaderResourceBinding* meshSrb = isModel ? m.Srb.RawPtr() : MeshSrb.RawPtr();
    if (shadowPass)
    {
        // Depth only. A cut out part keeps its holes (alpha test); everything else is the plain depth pipeline.
        const bool cutout = isModel && m.Cutout && ShadowCutoutPso && m.ShadowSrb;
        meshPso = cutout ? ShadowCutoutPso.RawPtr() : ShadowPso.RawPtr();
        meshSrb = cutout ? m.ShadowSrb.RawPtr() : ShadowSrb.RawPtr();
    }
    Ctx->SetPipelineState(meshPso);
    Ctx->CommitShaderResources(meshSrb, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);

    IBuffer* vbs[]  = {m.VB};
    Uint64   offs[] = {0};
    Ctx->SetVertexBuffers(0, 1, vbs, offs, RESOURCE_STATE_TRANSITION_MODE_TRANSITION, SET_VERTEX_BUFFERS_FLAG_RESET);
    Ctx->SetIndexBuffer(m.IB, 0, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);

    DrawIndexedAttribs da;
    da.IndexType  = VT_UINT32;
    da.NumIndices = m.IndexCount;
    Ctx->DrawIndexed(da);
    return true;
}

bool SRRenderer::CreateBlitPipelines()
{
    ShaderCreateInfo sci;
    sci.SourceLanguage = SHADER_SOURCE_LANGUAGE_HLSL;

    RefCntAutoPtr<IShader> vs, ps;
    sci.Desc.ShaderType = SHADER_TYPE_VERTEX;
    sci.EntryPoint      = "main";
    sci.Desc.Name       = "Sparky blit VS";
    sci.Source          = kBlitVS;
    Device->CreateShader(sci, &vs);

    sci.Desc.ShaderType = SHADER_TYPE_PIXEL;
    sci.Desc.Name       = "Sparky blit PS";
    sci.Source          = kBlitPS;
    Device->CreateShader(sci, &ps);
    if (!vs || !ps)
        return false;

    const SwapChainDesc& sc = Swap->GetDesc();

    auto make = [&](bool point, RefCntAutoPtr<IPipelineState>& pso) {
        GraphicsPipelineStateCreateInfo ci;
        ci.PSODesc.Name         = point ? "Sparky blit (point)" : "Sparky blit (linear)";
        ci.PSODesc.PipelineType = PIPELINE_TYPE_GRAPHICS;

        ci.GraphicsPipeline.NumRenderTargets        = 1;
        ci.GraphicsPipeline.RTVFormats[0]           = sc.ColorBufferFormat;
        ci.GraphicsPipeline.DSVFormat               = TEX_FORMAT_UNKNOWN;
        ci.GraphicsPipeline.PrimitiveTopology       = PRIMITIVE_TOPOLOGY_TRIANGLE_LIST;
        ci.GraphicsPipeline.RasterizerDesc.CullMode = CULL_MODE_NONE;
        ci.GraphicsPipeline.RasterizerDesc.ScissorEnable = False; // the viewport is the letterbox rect
        ci.GraphicsPipeline.DepthStencilDesc.DepthEnable = False;
        ci.GraphicsPipeline.BlendDesc.RenderTargets[0].BlendEnable = False; // opaque copy

        ci.pVS = vs;
        ci.pPS = ps;

        ci.PSODesc.ResourceLayout.DefaultVariableType = SHADER_RESOURCE_VARIABLE_TYPE_MUTABLE;
        const FILTER_TYPE f = point ? FILTER_TYPE_POINT : FILTER_TYPE_LINEAR;
        SamplerDesc          sd{f, f, f, TEXTURE_ADDRESS_CLAMP, TEXTURE_ADDRESS_CLAMP, TEXTURE_ADDRESS_CLAMP};
        ImmutableSamplerDesc samplers[] = {{SHADER_TYPE_PIXEL, "g_Sampler", sd}};
        ci.PSODesc.ResourceLayout.ImmutableSamplers    = samplers;
        ci.PSODesc.ResourceLayout.NumImmutableSamplers = 1;

        Device->CreateGraphicsPipelineState(ci, &pso);
        return pso != nullptr;
    };

    return make(true, BlitPoint) && make(false, BlitLinear);
}

bool SRRenderer::CreateOverlayPipeline()
{
    ShaderCreateInfo sci;
    sci.SourceLanguage = SHADER_SOURCE_LANGUAGE_HLSL;

    RefCntAutoPtr<IShader> vs, ps;
    sci.Desc.ShaderType = SHADER_TYPE_VERTEX;
    sci.EntryPoint      = "main";
    sci.Desc.Name       = "Sparky overlay VS";
    sci.Source          = kOverlayVS;
    Device->CreateShader(sci, &vs);

    sci.Desc.ShaderType = SHADER_TYPE_PIXEL;
    sci.Desc.Name       = "Sparky overlay PS";
    sci.Source          = kOverlayPS;
    Device->CreateShader(sci, &ps);
    if (!vs || !ps)
        return false;

    const SwapChainDesc& sc = Swap->GetDesc();

    GraphicsPipelineStateCreateInfo ci;
    ci.PSODesc.Name         = "Sparky overlay PSO";
    ci.PSODesc.PipelineType = PIPELINE_TYPE_GRAPHICS;

    ci.GraphicsPipeline.NumRenderTargets             = 1;
    ci.GraphicsPipeline.RTVFormats[0]                = sc.ColorBufferFormat;
    ci.GraphicsPipeline.DSVFormat                    = TEX_FORMAT_UNKNOWN;
    ci.GraphicsPipeline.PrimitiveTopology            = PRIMITIVE_TOPOLOGY_TRIANGLE_LIST;
    ci.GraphicsPipeline.RasterizerDesc.CullMode      = CULL_MODE_NONE;
    ci.GraphicsPipeline.RasterizerDesc.ScissorEnable = False;
    ci.GraphicsPipeline.DepthStencilDesc.DepthEnable = False;

    RenderTargetBlendDesc& bd = ci.GraphicsPipeline.BlendDesc.RenderTargets[0];
    bd.BlendEnable    = True;
    bd.SrcBlend       = BLEND_FACTOR_SRC_ALPHA;
    bd.DestBlend      = BLEND_FACTOR_INV_SRC_ALPHA;
    bd.BlendOp        = BLEND_OPERATION_ADD;
    bd.SrcBlendAlpha  = BLEND_FACTOR_ONE;
    bd.DestBlendAlpha = BLEND_FACTOR_INV_SRC_ALPHA;
    bd.BlendOpAlpha   = BLEND_OPERATION_ADD;

    ci.pVS = vs;
    ci.pPS = ps;
    ci.PSODesc.ResourceLayout.DefaultVariableType = SHADER_RESOURCE_VARIABLE_TYPE_MUTABLE;

    Device->CreateGraphicsPipelineState(ci, &OverlayPso);
    if (!OverlayPso)
        return false;

    BufferDesc cb;
    cb.Name           = "Sparky overlay constants";
    cb.Size           = sizeof(OverlayConsts);
    cb.Usage          = USAGE_DYNAMIC;
    cb.BindFlags      = BIND_UNIFORM_BUFFER;
    cb.CPUAccessFlags = CPU_ACCESS_WRITE;
    Device->CreateBuffer(cb, nullptr, &OverlayCb);
    if (!OverlayCb)
        return false;

    OverlayPso->CreateShaderResourceBinding(&OverlaySrb, true);
    if (!OverlaySrb)
        return false;
    if (IShaderResourceVariable* v = OverlaySrb->GetVariableByName(SHADER_TYPE_VERTEX, "OverlayConstants"))
        v->Set(OverlayCb);
    else
        return false;
    return true;
}

// Draws the on-screen controls over the finished window picture (called from Blit, before Present). Window pixels, no letterbox.
void SRRenderer::DrawOverlay()
{
    if (Overlay.empty() || !OverlayPso || !OverlaySrb || !OverlayCb)
        return;

    const SwapChainDesc& sc = Swap->GetDesc();
    if (sc.Width == 0 || sc.Height == 0)
        return;

    Viewport vp;
    vp.TopLeftX = 0.f;
    vp.TopLeftY = 0.f;
    vp.Width    = (float)sc.Width;
    vp.Height   = (float)sc.Height;
    Ctx->SetViewports(1, &vp, sc.Width, sc.Height);

    Ctx->SetPipelineState(OverlayPso);
    Ctx->CommitShaderResources(OverlaySrb, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);

    for (const OverlayQuad& q : Overlay)
    {
        {
            MapHelper<OverlayConsts> cb(Ctx, OverlayCb, MAP_WRITE, MAP_FLAG_DISCARD);
            cb->P01[0] = q.P[0]; cb->P01[1] = q.P[1]; cb->P01[2] = q.P[2]; cb->P01[3] = q.P[3];
            cb->P23[0] = q.P[4]; cb->P23[1] = q.P[5]; cb->P23[2] = q.P[6]; cb->P23[3] = q.P[7];
            std::memcpy(cb->Color, q.Color, sizeof(cb->Color));
            cb->Screen[0] = (float)sc.Width;
            cb->Screen[1] = (float)sc.Height;
            cb->Screen[2] = 0.f;
            cb->Screen[3] = 0.f;
        }
        DrawAttribs da;
        da.NumVertices = 6;
        Ctx->Draw(da);
    }
}

// Scene view pipelines: the host's pre-projected geometry (depth tested / on top) and the HUD pictures. Optional like the overlay: without them the scene view
// still shows the world, just without grid, gizmos and toolbar.
bool SRRenderer::CreateViewPipelines()
{
    ShaderCreateInfo sci;
    sci.SourceLanguage = SHADER_SOURCE_LANGUAGE_HLSL;

    RefCntAutoPtr<IShader> geoVs, geoPs, hudVs, hudPs;
    sci.Desc.ShaderType = SHADER_TYPE_VERTEX;
    sci.EntryPoint      = "main";
    sci.Desc.Name       = "Sparky geometry VS";
    sci.Source          = kGeoVS;
    Device->CreateShader(sci, &geoVs);
    sci.Desc.ShaderType = SHADER_TYPE_PIXEL;
    sci.Desc.Name       = "Sparky geometry PS";
    sci.Source          = kGeoPS;
    Device->CreateShader(sci, &geoPs);
    sci.Desc.ShaderType = SHADER_TYPE_VERTEX;
    sci.Desc.Name       = "Sparky HUD VS";
    sci.Source          = kHudVS;
    Device->CreateShader(sci, &hudVs);
    sci.Desc.ShaderType = SHADER_TYPE_PIXEL;
    sci.Desc.Name       = "Sparky HUD PS";
    sci.Source          = kHudPS;
    Device->CreateShader(sci, &hudPs);
    if (!geoVs || !geoPs || !hudVs || !hudPs)
        return false;

    const SwapChainDesc& sc = Swap->GetDesc();

    // Geometry: drawn inside the canvas pass, so it shares the canvas' formats and sample count
    LayoutElement geoLayout[] = {
        LayoutElement{0, 0, 4, VT_FLOAT32, False},
        LayoutElement{1, 0, 4, VT_FLOAT32, False},
    };
    for (int pass = 0; pass < 2; ++pass)
    {
        GraphicsPipelineStateCreateInfo ci;
        ci.PSODesc.Name         = pass == 0 ? "Sparky geometry (depth)" : "Sparky geometry (top)";
        ci.PSODesc.PipelineType = PIPELINE_TYPE_GRAPHICS;

        ci.GraphicsPipeline.NumRenderTargets             = 1;
        ci.GraphicsPipeline.RTVFormats[0]                = sc.ColorBufferFormat;
        ci.GraphicsPipeline.DSVFormat                    = TEX_FORMAT_D32_FLOAT;
        ci.GraphicsPipeline.SmplDesc.Count               = (Uint8)SampleCount;
        ci.GraphicsPipeline.PrimitiveTopology            = PRIMITIVE_TOPOLOGY_TRIANGLE_LIST;
        ci.GraphicsPipeline.RasterizerDesc.CullMode      = CULL_MODE_NONE;
        ci.GraphicsPipeline.RasterizerDesc.ScissorEnable = False;
        ci.GraphicsPipeline.DepthStencilDesc.DepthEnable      = pass == 0 ? True : False;
        ci.GraphicsPipeline.DepthStencilDesc.DepthWriteEnable = False;
        ci.GraphicsPipeline.DepthStencilDesc.DepthFunc        = COMPARISON_FUNC_LESS_EQUAL;

        RenderTargetBlendDesc& bd = ci.GraphicsPipeline.BlendDesc.RenderTargets[0];
        bd.BlendEnable    = True;
        bd.SrcBlend       = BLEND_FACTOR_SRC_ALPHA;
        bd.DestBlend      = BLEND_FACTOR_INV_SRC_ALPHA;
        bd.BlendOp        = BLEND_OPERATION_ADD;
        bd.SrcBlendAlpha  = BLEND_FACTOR_ONE;
        bd.DestBlendAlpha = BLEND_FACTOR_INV_SRC_ALPHA;
        bd.BlendOpAlpha   = BLEND_OPERATION_ADD;

        ci.GraphicsPipeline.InputLayout.LayoutElements = geoLayout;
        ci.GraphicsPipeline.InputLayout.NumElements    = 2;
        ci.pVS = geoVs;
        ci.pPS = geoPs;
        ci.PSODesc.ResourceLayout.DefaultVariableType = SHADER_RESOURCE_VARIABLE_TYPE_MUTABLE;

        Device->CreateGraphicsPipelineState(ci, &GeoPso[pass]);
        if (!GeoPso[pass])
            return false;
        GeoPso[pass]->CreateShaderResourceBinding(&GeoSrb[pass], true);
        if (!GeoSrb[pass])
            return false;
    }

    // HUD: straight into the swap chain, after the canvas blit (no depth, single sample)
    {
        GraphicsPipelineStateCreateInfo ci;
        ci.PSODesc.Name         = "Sparky HUD PSO";
        ci.PSODesc.PipelineType = PIPELINE_TYPE_GRAPHICS;

        ci.GraphicsPipeline.NumRenderTargets             = 1;
        ci.GraphicsPipeline.RTVFormats[0]                = sc.ColorBufferFormat;
        ci.GraphicsPipeline.DSVFormat                    = TEX_FORMAT_UNKNOWN;
        ci.GraphicsPipeline.PrimitiveTopology            = PRIMITIVE_TOPOLOGY_TRIANGLE_LIST;
        ci.GraphicsPipeline.RasterizerDesc.CullMode      = CULL_MODE_NONE;
        ci.GraphicsPipeline.RasterizerDesc.ScissorEnable = False;
        ci.GraphicsPipeline.DepthStencilDesc.DepthEnable = False;

        RenderTargetBlendDesc& bd = ci.GraphicsPipeline.BlendDesc.RenderTargets[0];
        bd.BlendEnable    = True;
        bd.SrcBlend       = BLEND_FACTOR_SRC_ALPHA;
        bd.DestBlend      = BLEND_FACTOR_INV_SRC_ALPHA;
        bd.BlendOp        = BLEND_OPERATION_ADD;
        bd.SrcBlendAlpha  = BLEND_FACTOR_ONE;
        bd.DestBlendAlpha = BLEND_FACTOR_INV_SRC_ALPHA;
        bd.BlendOpAlpha   = BLEND_OPERATION_ADD;

        ci.pVS = hudVs;
        ci.pPS = hudPs;
        ci.PSODesc.ResourceLayout.DefaultVariableType = SHADER_RESOURCE_VARIABLE_TYPE_MUTABLE;
        SamplerDesc          sd{FILTER_TYPE_LINEAR, FILTER_TYPE_LINEAR, FILTER_TYPE_LINEAR, TEXTURE_ADDRESS_CLAMP, TEXTURE_ADDRESS_CLAMP, TEXTURE_ADDRESS_CLAMP};
        ImmutableSamplerDesc samplers[] = {{SHADER_TYPE_PIXEL, "g_Sampler", sd}};
        ci.PSODesc.ResourceLayout.ImmutableSamplers    = samplers;
        ci.PSODesc.ResourceLayout.NumImmutableSamplers = 1;

        Device->CreateGraphicsPipelineState(ci, &HudPso);
        if (!HudPso)
            return false;

        BufferDesc cb;
        cb.Name           = "Sparky HUD constants";
        cb.Size           = sizeof(HudConsts);
        cb.Usage          = USAGE_DYNAMIC;
        cb.BindFlags      = BIND_UNIFORM_BUFFER;
        cb.CPUAccessFlags = CPU_ACCESS_WRITE;
        Device->CreateBuffer(cb, nullptr, &HudCb);
        if (!HudCb)
            return false;
    }
    return true;
}

// Draws the host's pre-projected triangles of one pass (called from RenderCanvas, inside the canvas pass).
void SRRenderer::DrawGeo(int pass)
{
    const std::vector<ViewVertex>& v = ViewGeo[pass];
    if (v.empty() || !GeoPso[pass] || !GeoSrb[pass])
        return;

    const Uint32 need = (Uint32)v.size();
    if (!GeoVb || GeoVbCapacity < need)
    {
        Uint32 cap = std::max<Uint32>(4096u, GeoVbCapacity);
        while (cap < need)
            cap *= 2;
        BufferDesc bd;
        bd.Name           = "Sparky view geometry";
        bd.Size           = (Uint64)cap * sizeof(ViewVertex);
        bd.Usage          = USAGE_DYNAMIC;
        bd.BindFlags      = BIND_VERTEX_BUFFER;
        bd.CPUAccessFlags = CPU_ACCESS_WRITE;
        GeoVb.Release();
        Device->CreateBuffer(bd, nullptr, &GeoVb);
        if (!GeoVb)
        {
            GeoVbCapacity = 0;
            return;
        }
        GeoVbCapacity = cap;
    }

    {
        MapHelper<ViewVertex> map(Ctx, GeoVb, MAP_WRITE, MAP_FLAG_DISCARD);
        std::memcpy(map.operator->(), v.data(), (size_t)need * sizeof(ViewVertex));
    }

    Ctx->SetPipelineState(GeoPso[pass]);
    Ctx->CommitShaderResources(GeoSrb[pass], RESOURCE_STATE_TRANSITION_MODE_TRANSITION);

    IBuffer* vbs[]  = {GeoVb};
    Uint64   offs[] = {0};
    Ctx->SetVertexBuffers(0, 1, vbs, offs, RESOURCE_STATE_TRANSITION_MODE_TRANSITION, SET_VERTEX_BUFFERS_FLAG_RESET);

    DrawAttribs da;
    da.NumVertices = need;
    Ctx->Draw(da);
}

// Draws the HUD pictures over the finished window picture (called from Blit, before Present). Window pixels.
void SRRenderer::DrawHud()
{
    if (!HudPso || !HudCb)
        return;

    const SwapChainDesc& sc = Swap->GetDesc();
    if (sc.Width == 0 || sc.Height == 0)
        return;

    bool any = false;
    for (const HudImage& h : Hud)
        any = any || (h.Visible && h.Tex && h.Srb);
    if (!any)
        return;

    Viewport vp;
    vp.TopLeftX = 0.f;
    vp.TopLeftY = 0.f;
    vp.Width    = (float)sc.Width;
    vp.Height   = (float)sc.Height;
    Ctx->SetViewports(1, &vp, sc.Width, sc.Height);
    Ctx->SetPipelineState(HudPso);

    for (const HudImage& h : Hud)
    {
        if (!h.Visible || !h.Tex || !h.Srb)
            continue;
        {
            MapHelper<HudConsts> cb(Ctx, HudCb, MAP_WRITE, MAP_FLAG_DISCARD);
            cb->Rect[0]   = (float)h.X;
            cb->Rect[1]   = (float)h.Y;
            cb->Rect[2]   = (float)h.W;
            cb->Rect[3]   = (float)h.H;
            cb->Screen[0] = (float)sc.Width;
            cb->Screen[1] = (float)sc.Height;
            cb->Screen[2] = 0.f;
            cb->Screen[3] = 0.f;
        }
        Ctx->CommitShaderResources(h.Srb, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
        DrawAttribs da;
        da.NumVertices = 6;
        Ctx->Draw(da);
    }
}

// (Re)creates the offscreen canvas texture when the project resolution changed. The canvas is a texture of exactly w x h pixels, so every layer
// is rasterized at the project's resolution no matter how big the window is. Absurd sizes are scaled down (keeping the aspect).
bool SRRenderer::EnsureCanvas(int w, int h)
{
    constexpr int kMaxSide = 8192;
    if (w > kMaxSide || h > kMaxSide)
    {
        const double k = (double)kMaxSide / (double)std::max(w, h);
        w = std::max(1, (int)std::lround(w * k));
        h = std::max(1, (int)std::lround(h * k));
    }

    if (CanvasRT && CanvasDS && RtW == w && RtH == h && BlitPointSrb && BlitLinearSrb)
        return true;

    BlitPointSrb.Release();
    BlitLinearSrb.Release();
    CanvasRT.Release();
    CanvasMS.Release();
    CanvasDS.Release();
    CanvasValid = false;

    TextureDesc td;
    td.Name      = "Sparky canvas";
    td.Type      = RESOURCE_DIM_TEX_2D;
    td.Width     = (Uint32)w;
    td.Height    = (Uint32)h;
    td.MipLevels = 1;
    td.Format    = Swap->GetDesc().ColorBufferFormat;
    td.BindFlags = BIND_SHADER_RESOURCE | BIND_RENDER_TARGET;
    td.Usage     = USAGE_DEFAULT;
    td.ClearValue.Format   = td.Format;
    td.ClearValue.Color[0] = 0.f;
    td.ClearValue.Color[1] = 0.f;
    td.ClearValue.Color[2] = 0.f;
    td.ClearValue.Color[3] = 1.f;
    Device->CreateTexture(td, nullptr, &CanvasRT);
    if (!CanvasRT)
    {
        if (g_lastError.empty())
            g_lastError = "Could not create the canvas render target";
        return false;
    }

    // Depth buffer (and, with MSAA, the multisampled colour target the layers are really drawn into; CanvasRT then only receives the resolve)
    TextureDesc dd;
    dd.Name        = "Sparky canvas depth";
    dd.Type        = RESOURCE_DIM_TEX_2D;
    dd.Width       = (Uint32)w;
    dd.Height      = (Uint32)h;
    dd.MipLevels   = 1;
    dd.SampleCount = (Uint32)SampleCount;
    dd.Format      = TEX_FORMAT_D32_FLOAT;
    dd.BindFlags   = BIND_DEPTH_STENCIL;
    dd.Usage       = USAGE_DEFAULT;
    dd.ClearValue.Format               = dd.Format;
    dd.ClearValue.DepthStencil.Depth   = 1.f;
    dd.ClearValue.DepthStencil.Stencil = 0;
    Device->CreateTexture(dd, nullptr, &CanvasDS);
    if (!CanvasDS)
    {
        if (g_lastError.empty())
            g_lastError = "Could not create the canvas depth buffer";
        return false;
    }

    if (SampleCount > 1)
    {
        TextureDesc md = td;
        md.Name        = "Sparky canvas (multisampled)";
        md.SampleCount = (Uint32)SampleCount;
        md.BindFlags   = BIND_RENDER_TARGET;
        Device->CreateTexture(md, nullptr, &CanvasMS);
        if (!CanvasMS)
        {
            if (g_lastError.empty())
                g_lastError = "Could not create the multisampled canvas";
            return false;
        }
    }

    ITextureView* srv = CanvasRT->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE);
    auto bindTo = [&](IPipelineState* pso, RefCntAutoPtr<IShaderResourceBinding>& srb) {
        pso->CreateShaderResourceBinding(&srb, true);
        if (!srb)
            return false;
        if (IShaderResourceVariable* v = srb->GetVariableByName(SHADER_TYPE_PIXEL, "g_Canvas"))
            v->Set(srv);
        return true;
    };
    if (!bindTo(BlitPoint, BlitPointSrb) || !bindTo(BlitLinear, BlitLinearSrb))
        return false;

    RtW = w;
    RtH = h;
    return true;
}

bool SRRenderer::CreateBackground()
{
    BufferDesc bd;
    bd.Name           = "Sparky canvas constants";
    bd.Size           = sizeof(Consts);
    bd.Usage          = USAGE_DYNAMIC;
    bd.BindFlags      = BIND_UNIFORM_BUFFER;
    bd.CPUAccessFlags = CPU_ACCESS_WRITE;
    Device->CreateBuffer(bd, nullptr, &Bg.Cb);
    if (!Bg.Cb)
        return false;

    Pso->CreateShaderResourceBinding(&Bg.Srb, true);
    if (!Bg.Srb)
        return false;

    ITextureView* d = Dummy->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE);
    auto bind = [&](SHADER_TYPE stage, const char* name, IDeviceObject* obj) {
        if (IShaderResourceVariable* v = Bg.Srb->GetVariableByName(stage, name))
            v->Set(obj);
    };
    bind(SHADER_TYPE_PIXEL, "g_TexA", d);
    bind(SHADER_TYPE_PIXEL, "g_TexB", d);
    bind(SHADER_TYPE_PIXEL, "g_TexC", d);
    bind(SHADER_TYPE_VERTEX, "Constants", Bg.Cb);
    bind(SHADER_TYPE_PIXEL, "Constants", Bg.Cb);
    return true;
}

// (Re)creates a slot's textures when the size or layout changed, and rebinds its SRB.
bool SRRenderer::EnsureCb(Slot& s)
{
    if (s.Cb)
        return true;
    BufferDesc bd;
    bd.Name           = "Sparky constants";
    bd.Size           = sizeof(Consts);
    bd.Usage          = USAGE_DYNAMIC;
    bd.BindFlags      = BIND_UNIFORM_BUFFER;
    bd.CPUAccessFlags = CPU_ACCESS_WRITE;
    Device->CreateBuffer(bd, nullptr, &s.Cb);
    return s.Cb != nullptr;
}

bool SRRenderer::EnsureSlot(Slot& s, int w, int h, int layout)
{
    if (!EnsureCb(s))
        return false;

    if (s.TexA && s.Width == w && s.Height == h && s.Layout == layout && s.Srb)
        return true;

    s.TexA.Release();
    s.TexB.Release();
    s.TexC.Release();
    s.Srb.Release();

    const int cw = (w + 1) / 2, ch = (h + 1) / 2;
    auto make = [&](int tw, int th, TEXTURE_FORMAT fmt, const char* name) {
        TextureDesc td;
        td.Name      = name;
        td.Type      = RESOURCE_DIM_TEX_2D;
        td.Width     = (Uint32)tw;
        td.Height    = (Uint32)th;
        td.Format    = fmt;
        td.BindFlags = BIND_SHADER_RESOURCE;
        td.Usage     = USAGE_DEFAULT;
        RefCntAutoPtr<ITexture> t;
        Device->CreateTexture(td, nullptr, &t);
        return t;
    };

    s.TexA = make(w, h, FormatA(layout), "Sparky A");
    if (layout == SR_NV12)
        s.TexB = make(cw, ch, TEX_FORMAT_RG8_UNORM, "Sparky UV");
    else if (layout == SR_I420)
    {
        s.TexB = make(cw, ch, TEX_FORMAT_R8_UNORM, "Sparky U");
        s.TexC = make(cw, ch, TEX_FORMAT_R8_UNORM, "Sparky V");
    }
    if (!s.TexA || (layout != SR_BGRA && !s.TexB) || (layout == SR_I420 && !s.TexC))
        return false;

    Pso->CreateShaderResourceBinding(&s.Srb, true);
    if (!s.Srb)
        return false;

    ITextureView* a = s.TexA->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE);
    ITextureView* b = (s.TexB ? s.TexB : Dummy)->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE);
    ITextureView* c = (s.TexC ? s.TexC : Dummy)->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE);
    auto bind = [&](SHADER_TYPE stage, const char* name, IDeviceObject* obj) {
        if (IShaderResourceVariable* v = s.Srb->GetVariableByName(stage, name))
            v->Set(obj);
    };
    bind(SHADER_TYPE_PIXEL, "g_TexA", a);
    bind(SHADER_TYPE_PIXEL, "g_TexB", b);
    bind(SHADER_TYPE_PIXEL, "g_TexC", c);
    bind(SHADER_TYPE_VERTEX, "Constants", s.Cb);
    bind(SHADER_TYPE_PIXEL, "Constants", s.Cb);

    s.Width  = w;
    s.Height = h;
    s.Layout = layout;
    return true;
}

// Points every mesh / model pixel shader at the current shadow map texture.
void SRRenderer::BindShadowTexture()
{
    if (!ShadowTex)
        return;
    ITextureView* srv = ShadowTex->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE);
    if (MeshSrb)
        if (IShaderResourceVariable* v = MeshSrb->GetVariableByName(SHADER_TYPE_PIXEL, "g_ShadowTex"))
            v->Set(srv);
    for (MeshData& m : ModelParts)
        if (m.Used && m.Srb)
            if (IShaderResourceVariable* v = m.Srb->GetVariableByName(SHADER_TYPE_PIXEL, "g_ShadowTex"))
                v->Set(srv);
}

// A new map size (called by the shadow system between frames). The old texture is released once the GPU is done with it; the new one is bound everywhere.
// On failure the old map stays (the shadow system then stops asking for a bigger one, so it does not retry every frame).
bool SRRenderer::ResizeShadowMap(int size)
{
    size = std::clamp(size, 512, 16384);
    if (!ShadowReady || size == ShadowSize)
        return true;
    RefCntAutoPtr<ITexture> fresh;
    if (!MakeShadowTexture(size, fresh))
        return false;
    ShadowTex  = fresh;
    ShadowSize = size;
    ++ShadowTexEpoch; // the new texture is empty
    BindShadowTexture();
    return true;
}

// ---- the GPU side of the shadow system ----
struct SRShadowBackend : IShadowBackend
{
    SRRenderer& R;
    explicit SRShadowBackend(SRRenderer& r) : R(r) {}

    int      TextureSize() const override { return R.ShadowTex ? R.ShadowSize : 0; }
    uint32_t TextureEpoch() const override { return R.ShadowTexEpoch; }
    bool     ResizeTexture(int size) override { return R.ResizeShadowMap(size); }
    bool     CanClearRect() const override { return R.ShadowClearPso && R.ShadowClearSrb; }
    void     BeginPass() override
    {
        ITextureView* dsv = R.ShadowTex->GetDefaultView(TEXTURE_VIEW_DEPTH_STENCIL);
        R.Ctx->SetRenderTargets(0, nullptr, dsv, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
    }
    void ClearAll() override
    {
        R.Ctx->ClearDepthStencil(R.ShadowTex->GetDefaultView(TEXTURE_VIEW_DEPTH_STENCIL), CLEAR_DEPTH_FLAG, 1.f, 0, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
    }
    void SetViewport(const ShadowRect& r) override
    {
        Viewport vp;
        vp.TopLeftX = (float)r.X0;
        vp.TopLeftY = (float)r.Y0;
        vp.Width    = (float)(r.X1 - r.X0);
        vp.Height   = (float)(r.Y1 - r.Y0);
        R.Ctx->SetViewports(1, &vp, (Uint32)R.ShadowSize, (Uint32)R.ShadowSize);
    }
    void SetScissor(const ShadowRect& r) override
    {
        Rect sc;
        sc.left   = r.X0;
        sc.top    = r.Y0;
        sc.right  = r.X1;
        sc.bottom = r.Y1;
        R.Ctx->SetScissorRects(1, &sc, (Uint32)R.ShadowSize, (Uint32)R.ShadowSize);
    }
    void ClearRect(const ShadowRect&) override // the scissor is the rectangle: a full screen triangle that writes depth 1
    {
        R.Ctx->SetPipelineState(R.ShadowClearPso.RawPtr());
        R.Ctx->CommitShaderResources(R.ShadowClearSrb.RawPtr(), RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
        DrawAttribs da;
        da.NumVertices = 3;
        R.Ctx->Draw(da);
    }
    void DrawCaster(const void* handle, const Mat4& viewProj) override { R.DrawMesh(*static_cast<const DrawCmd*>(handle), viewProj, true); }
};

// Hands this frame's draws to the shadow system. Sets what UpdateLights uploads (Shadow.Constants()). The caller sets its own render targets afterwards.
void SRRenderer::RenderShadowMap(const Mat4& camera)
{
    const bool hostWants = Shadow.Settings.Enabled; // the host's switch (SR_SetShadows); no map / pipeline = no shadows

    // Who may cast: opaque meshes / model parts only (a blended model and a faint mesh do not cast)
    std::vector<ShadowCasterDesc> casters;
    casters.reserve(Draws.size());
    for (const DrawCmd& d : Draws)
    {
        if (d.Mesh < 0 || d.Opacity < 0.5f || IsBlendedModel(d))
            continue;
        if (d.Mesh >= 2)
        {
            const size_t k = (size_t)(d.Mesh - 2);
            if (!ModelReady || k >= ModelParts.size() || !ModelParts[k].Used)
                continue;
        }
        ShadowCasterDesc c;
        c.Handle = &d;
        c.Mesh   = d.Mesh;
        c.Model  = d.Model;
        c.Warped = d.Warped;
        if (d.Warped)
            std::memcpy(c.Warp, d.Warp, sizeof(c.Warp));
        casters.push_back(c);
    }

    ShadowCamera cam;
    cam.ViewProj = camera;
    cam.CanvasW  = RtW > 0 ? RtW : CanvasW;
    cam.CanvasH  = RtH > 0 ? RtH : CanvasH;
    if (ViewActive)
        std::memcpy(cam.Eye, ViewEye, sizeof(cam.Eye));
    else
    {
        cam.Eye[0] = cam.Eye[1] = 0.f;
        cam.Eye[2] = CameraDistance > 0.f ? CameraDistance : 1e4f; // orthographic: the camera is "far away on +Z"
    }
    // The sun's cascades are centred on the camera: the scene viewer's eye, a perspective canvas camera, or the middle of the picture (orthographic)
    cam.HasFocus = true;
    if (ViewActive)
        std::memcpy(cam.Focus, ViewEye, sizeof(cam.Focus));
    else
    {
        cam.Focus[0] = cam.Focus[1] = 0.f;
        cam.Focus[2] = CameraDistance > 0.f ? CameraDistance : 0.f;
    }
    cam.Cull         = false; // which objects cast must not depend on where the camera is
    cam.CullDistance = CullDistance;

    SRShadowBackend be(*this);
    Shadow.Settings.Enabled = hostWants && ShadowReady && ShadowTex;
    Shadow.Render(Lights, kMaxLights, casters, cam, be);
    Shadow.Settings.Enabled = hostWants;
}

// Pass 1: composite every layer into the canvas texture, at the project's resolution (CanvasW x CanvasH pixels).
// Draws run in timeline order. A flat layer is a painter's-order quad (no depth). A mesh is depth-tested against the meshes drawn since the last flat layer:
// the depth buffer is cleared every time a flat layer follows a mesh, so flat layers and meshes keep their timeline order, while meshes intersect each other properly.
void SRRenderer::RenderCanvas()
{
    CanvasValid = false;
    if (!EnsureCanvas(CanvasW, CanvasH))
        return;

    // World -> clip: the canvas fills the whole texture (no letterbox here, that happens in the blit)
    const float canvasAspect = (float)CanvasW / (float)CanvasH;
    const float halfH        = kCanvasWorldHeight / 2.f;
    const float halfW        = halfH * canvasAspect;

    // Flat layers: Z is flattened (their matrices already carry the perspective fold when the camera is a perspective one)
    Mat4 viewProj = Scale(1.f / halfW, 1.f / halfH, 0.f);

    // Meshes: the same camera, plus a depth term. clip.z = a * z + b * w, so the depth the GPU sees (clip.z / clip.w) is monotonic in world Z.
    //   orthographic (w = 1):  z in [-R, +R] -> depth 1 .. 0
    //   perspective  (w = 1 - z / d): a = -1 / (10 d), b = 0.9 -> depth 0.9 at z = 0, 1 far away, 0 at z = 0.9 d (nearer than that is cut off)
    Mat4  fold = Identity();
    float a, b;
    if (CameraDistance > 0.f)
    {
        fold.m[11] = -1.f / CameraDistance; // M34, exactly like SceneProjection.Apply on the C# side
        a          = -0.1f / CameraDistance;
        b          = 0.9f;
    }
    else
    {
        constexpr float kOrthoDepthRange = 50.f;
        a = -1.f / (2.f * kOrthoDepthRange);
        b = 0.5f;
    }
    Mat4 meshViewProj{};
    meshViewProj.m[0]  = 1.f / halfW;
    meshViewProj.m[5]  = 1.f / halfH;
    meshViewProj.m[10] = a;
    meshViewProj.m[14] = b;
    meshViewProj.m[15] = 1.f;
    Mat4 camera = Mul(fold, meshViewProj);

    // Scene view: one free camera for everything (flat pictures included, they are world quads there)
    if (ViewActive)
    {
        viewProj     = ViewProj;
        meshViewProj = ViewProj;
        camera       = ViewProj;
    }

    const auto shadowT0 = std::chrono::steady_clock::now();
    RenderShadowMap(camera); // before the canvas pass: it sets its own render target and the lights' shadow constants
    GpuMark(1);
    LastStats.ShadowMs = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - shadowT0).count();

    ITextureView* rtv = (CanvasMS ? CanvasMS : CanvasRT)->GetDefaultView(TEXTURE_VIEW_RENDER_TARGET);
    ITextureView* dsv = CanvasDS->GetDefaultView(TEXTURE_VIEW_DEPTH_STENCIL);
    Ctx->SetRenderTargets(1, &rtv, dsv, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);

    // The canvas itself: opaque black, far depth
    const float black[] = {ViewActive ? ViewClear[0] : 0.f, ViewActive ? ViewClear[1] : 0.f, ViewActive ? ViewClear[2] : 0.f, 1.f};
    Ctx->ClearRenderTarget(rtv, black, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
    Ctx->ClearDepthStencil(dsv, CLEAR_DEPTH_FLAG, 1.f, 0, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);

    Viewport vp;
    vp.TopLeftX = 0.f;
    vp.TopLeftY = 0.f;
    vp.Width    = (float)RtW;
    vp.Height   = (float)RtH;
    Ctx->SetViewports(1, &vp, (Uint32)RtW, (Uint32)RtH);

    Rect scissor;
    scissor.left   = 0;
    scissor.top    = 0;
    scissor.right  = RtW;
    scissor.bottom = RtH;
    Ctx->SetScissorRects(1, &scissor, (Uint32)RtW, (Uint32)RtH);

    UpdateLights();

    bool depthDirty = false; // meshes (or pictures of the 3D scene) have written depth since the last clear
    IPipelineState* bound = nullptr; // the flat-layer pipeline currently set (null: something else, or nothing)

    // Alpha blended model parts (water, glass) wait here until everything opaque of the same depth span is drawn, then go out farthest first.
    // A span ends where a flat layer follows (it covers the depth buffer anyway) and at the end of the frame.
    std::vector<const DrawCmd*> blended;
    auto flushBlended = [&]()
    {
        if (blended.empty())
            return;
        auto farness = [&](const DrawCmd* c)
        {
            // Depth the GPU would see for the part's origin: clip.z / clip.w with the mesh camera (bigger = farther)
            const float x = c->Model.m[12], y = c->Model.m[13], z = c->Model.m[14];
            const float cz = x * camera.m[2] + y * camera.m[6] + z * camera.m[10] + camera.m[14];
            const float cw = x * camera.m[3] + y * camera.m[7] + z * camera.m[11] + camera.m[15];
            return std::fabs(cw) > 1e-6f ? cz / cw : cz;
        };
        std::stable_sort(blended.begin(), blended.end(), [&](const DrawCmd* a, const DrawCmd* b) { return farness(a) > farness(b); });
        for (const DrawCmd* c : blended)
            if (DrawMesh(*c, camera))
                depthDirty = true;
        blended.clear();
        bound = nullptr;
    };

    const bool cullDraws = ViewActive && CullDistance > 0.f;
    for (const DrawCmd& d : Draws)
    {
        if (d.Mesh >= 0)
        {
            if (cullDraws && DrawBeyondDistance(d, ViewEye, CullDistance))
                continue; // entirely beyond the culling distance
            if (IsBlendedModel(d))
            {
                blended.push_back(&d);
                continue;
            }
            if (DrawMesh(d, camera))
            {
                depthDirty = true;
                bound      = nullptr;
            }
            continue;
        }

        if (d.Slot < 0 || d.Slot >= (int)Slots.size())
            continue;
        Slot& s = Slots[d.Slot];
        IShaderResourceBinding* srb = d.Srb ? d.Srb : s.Srb.RawPtr();
        if (!srb || !s.Cb)
            continue;

        // A flat (2D) layer covers whatever is behind it: the depth of the 3D scene is thrown away first. A picture of the 3D scene keeps it.
        const bool depthQuad = (d.Depth || ViewActive) && PsoDepth;
        if (!depthQuad)
            flushBlended(); // a flat layer covers the 3D scene drawn so far: the see-through parts of it must be in by then
        if (depthDirty && !depthQuad)
        {
            Ctx->ClearDepthStencil(dsv, CLEAR_DEPTH_FLAG, 1.f, 0, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
            depthDirty = false;
        }
        IPipelineState* want = depthQuad ? PsoDepth.RawPtr() : Pso.RawPtr();
        if (bound != want)
        {
            Ctx->SetPipelineState(want);
            bound = want;
        }

        {
            MapHelper<Consts> cb(Ctx, s.Cb, MAP_WRITE, MAP_FLAG_DISCARD);
            // A picture of the 3D scene goes through the same camera as the meshes (depth term included): clip.z = a * z + b * w, so it intersects them properly
            const Mat4 mvp = Mul(d.Model, depthQuad ? meshViewProj : viewProj);
            std::memcpy(cb->Mvp, mvp.m, sizeof(cb->Mvp));
            cb->Mode[0] = d.Srb ? (float)SR_BGRA : (float)s.Layout; // zero-copy textures are always RGB
            cb->Mode[1] = (!d.Srb && s.Hd) ? 1.f : 0.f;
            cb->Mode[2] = d.Opacity;
            cb->Mode[3] = d.Alpha;
        }

        Ctx->CommitShaderResources(srb, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
        DrawAttribs da;
        da.NumVertices = 6;
        Ctx->Draw(da);
        if (depthQuad)
            depthDirty = true;
    }

    flushBlended();

    // Scene view: the host's own geometry, over / inside the scene
    if (ViewActive)
    {
        DrawGeo(0);
        DrawGeo(1);
    }

    if (CanvasMS)
    {
        ResolveTextureSubresourceAttribs ra;
        ra.SrcTextureTransitionMode = RESOURCE_STATE_TRANSITION_MODE_TRANSITION;
        ra.DstTextureTransitionMode = RESOURCE_STATE_TRANSITION_MODE_TRANSITION;
        Ctx->ResolveTextureSubresource(CanvasMS, CanvasRT, ra);
    }

    GpuMark(2);
    CanvasValid = true;
}

// Pass 2: scale the canvas texture into the letterboxed area of the window and present.
void SRRenderer::Blit()
{
    ITextureView* rtv = Swap->GetCurrentBackBufferRTV();
    Ctx->SetRenderTargets(1, &rtv, nullptr, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
    const float surround[] = {0.22f, 0.22f, 0.24f, 1}; // the window outside the canvas: lighter than the black canvas so its bounds are visible
    Ctx->ClearRenderTarget(rtv, surround, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);

    const SwapChainDesc& sc = Swap->GetDesc();
    if (sc.Width > 0 && sc.Height > 0 && CanvasRT && CanvasValid && BlitPointSrb && BlitLinearSrb)
    {
        // Letterbox the CANVAS into the window
        const float windowAspect = (float)sc.Width / (float)sc.Height;
        const float canvasAspect = (float)CanvasW / (float)CanvasH;
        float fx = 1.f, fy = 1.f;
        if (windowAspect > canvasAspect)
            fx = canvasAspect / windowAspect;
        else
            fy = windowAspect / canvasAspect;

        const Int32 left = (Int32)std::lround((1.f - fx) / 2.f * sc.Width);
        const Int32 top  = (Int32)std::lround((1.f - fy) / 2.f * sc.Height);
        const Int32 w    = std::max<Int32>(1, (Int32)std::lround(fx * sc.Width));
        const Int32 h    = std::max<Int32>(1, (Int32)std::lround(fy * sc.Height));

        Viewport vp;
        vp.TopLeftX = (float)left;
        vp.TopLeftY = (float)top;
        vp.Width    = (float)w;
        vp.Height   = (float)h;
        Ctx->SetViewports(1, &vp, sc.Width, sc.Height);

        // Enlarging (the window shows more pixels than the canvas has): nearest neighbour, so a low project resolution is visibly pixelated
        // and every canvas pixel is a crisp block. Shrinking: linear, so a big canvas in a small window does not shimmer.
        const bool enlarge = w >= RtW && h >= RtH;
        Ctx->SetPipelineState(enlarge ? BlitPoint.RawPtr() : BlitLinear.RawPtr());
        Ctx->CommitShaderResources(enlarge ? BlitPointSrb.RawPtr() : BlitLinearSrb.RawPtr(), RESOURCE_STATE_TRANSITION_MODE_TRANSITION);

        DrawAttribs da;
        da.NumVertices = 6;
        Ctx->Draw(da);
    }

    const auto overlayT0 = std::chrono::steady_clock::now();
    DrawOverlay(); // on-screen controls of the viewer, over the picture and the surround
    DrawHud();     // scene view: toolbar and info cards
    LastStats.OverlayMs = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - overlayT0).count();

    // Investigation switches (environment variables, read once):
    //   SPARKYEDIT_PRESENT_INTERVAL=n  Present(n) instead of Present(0)  (1 = vsync)
    //   SPARKYEDIT_GPU_WAIT=1          wait for the GPU after every frame, so SR_EndFrame's time on the C# side is the REAL GPU time of the frame
    static const Uint32 s_presentInterval = GetEnvInt("SPARKYEDIT_PRESENT_INTERVAL", 0);
    static const bool   s_gpuWait         = GetEnvInt("SPARKYEDIT_GPU_WAIT", 0) != 0;

    // The scene view is paced by the display: it draws whenever the camera moved, at whatever moment the UI thread gets to it. Presented without vsync those
    // frames land between two refreshes (one is dropped, the next shown twice), which is the stutter of WASD flying even at a high frame rate. With Present(1)
    // every refresh gets exactly one frame (165 fps on a 165 Hz display). SPARKYEDIT_VIEW_PRESENT_INTERVAL=0 switches it off again.
    static const Uint32 s_viewPresentInterval = GetEnvInt("SPARKYEDIT_VIEW_PRESENT_INTERVAL", 1);

    GpuMark(3);
    const auto presentT0 = std::chrono::steady_clock::now();
    Swap->Present(ViewActive ? s_viewPresentInterval : s_presentInterval); // the camera viewer: default 0, no vsync, like the Veldrid renderer
    const auto presentT1 = std::chrono::steady_clock::now();
    LastStats.PresentMs  = std::chrono::duration<double, std::milli>(presentT1 - presentT0).count();
    LastStats.WaitMs     = 0.0;
    if (s_gpuWait)
    {
        Ctx->Flush();
        Ctx->WaitForIdle();
        LastStats.WaitMs = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - presentT1).count();
    }
}

// renderCanvas: draw the layers into the canvas again (a new frame). false: only scale the canvas that is already there (the window changed size).
void SRRenderer::Draw(bool renderCanvas)
{
    // A host (the VideoDecoder.dll) may have used the shared immediate context since our last call and changed its pipeline state
    // behind Diligent's back. Forget what Diligent thinks is bound so everything below is set again.
    if (Shared)
        Ctx->InvalidateState();

    if (ViewActive)
    {
        // The scene view is the window itself: a canvas of exactly the window's size, drawn again every time (the camera may have moved)
        const SwapChainDesc& sc = Swap->GetDesc();
        CanvasW      = std::max<int>(1, (int)sc.Width);
        CanvasH      = std::max<int>(1, (int)sc.Height);
        renderCanvas = true;
    }

    const auto drawT0 = std::chrono::steady_clock::now();
    LastStats.ShadowMs = LastStats.CanvasMs = LastStats.OverlayMs = 0.0;
    LastStats.Draws    = (int)Draws.size();
    LastStats.ViewActive = ViewActive ? 1 : 0;
    GpuBegin();
    GpuMark(0);
    const bool canvasDrawn = renderCanvas || !CanvasValid;
    if (canvasDrawn)
        RenderCanvas();
    GpuMark(1); // no-ops when RenderCanvas already wrote them (the timestamps must stay in order, so a frame that skipped the scene pass writes them here)
    GpuMark(2);
    LastStats.CanvasMs = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - drawT0).count();
    Blit();
    LastStats.TotalMs = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - drawT0).count();

    // What the shadow system did (only when the scene pass ran this call)
    if (canvasDrawn)
    {
        const ShadowFrameInfo& fi = Shadow.LastFrame();
        const ShadowConstants& sk = Shadow.Constants();
        LastStats.ShadowActive     = sk.Active ? 1 : 0;
        LastStats.ShadowMode       = fi.Mode;
        LastStats.ShadowLight      = fi.Light;
        LastStats.ShadowViews      = fi.Views;
        LastStats.ShadowCasters    = fi.Casters;
        LastStats.ShadowDrawCalls  = fi.DrawCalls;
        LastStats.ShadowMapSize    = fi.MapSize;
        LastStats.ShadowFaceSize   = fi.FaceSize;
        LastStats.ShadowFilterMode = ShadowFast ? 1 : 0;
        LastStats.ShadowFilterW    = sk.Info2[3];
        LastStats.ShadowDirty      = (float)fi.DirtyFraction;
        LastStats.ShadowLookup     = ShadowLookupOn ? 1 : 0;
    }
    GpuEnd();
}

// ===================== GPU timing =====================
// Four timestamps per frame (0 start, 1 after the shadow pass, 2 after the scene pass, 3 before Present) in a ring of kGpuRing frames. The results are read a few
// frames late and never waited for, so measuring costs next to nothing. SPARKYEDIT_GPU_TIMING=0 switches it off.
void SRRenderer::GpuInit()
{
    GpuTiming = false;
    if (GetEnvInt("SPARKYEDIT_GPU_TIMING", 1) == 0 || !Device)
        return;
    if (Device->GetDeviceInfo().Features.TimestampQueries != DEVICE_FEATURE_STATE_ENABLED)
        return;
    for (GpuSlot& s : GpuRing)
    {
        for (RefCntAutoPtr<IQuery>& q : s.Q)
        {
            QueryDesc qd;
            qd.Name = "Sparky GPU timestamp";
            qd.Type = QUERY_TYPE_TIMESTAMP;
            Device->CreateQuery(qd, &q);
            if (!q)
                return; // GpuTiming stays false
        }
    }
    GpuTiming = true;
    LastStats.GpuState = 1;
}

void SRRenderer::GpuBegin()
{
    GpuFrameOpen = false;
    if (!GpuTiming)
        return;
    GpuSlot& s = GpuRing[GpuCur];
    if (s.Pending)
        return; // the GPU is more than kGpuRing frames behind: this frame is simply not measured (a query must be read before it is written again)
    s.Marked        = 0;
    GpuFrameOpen    = true;
}

void SRRenderer::GpuMark(int i)
{
    if (!GpuFrameOpen)
        return;
    GpuSlot& s = GpuRing[GpuCur];
    if (s.Marked & (1u << i))
        return;
    Ctx->EndQuery(s.Q[i]);
    s.Marked |= 1u << i;
}

void SRRenderer::GpuEnd()
{
    if (!GpuTiming)
        return;
    if (GpuFrameOpen)
    {
        GpuSlot& s = GpuRing[GpuCur];
        if (s.Marked == 15u)
        {
            s.Pending = true;
            s.Seq     = ++GpuSeq;
            GpuCur    = (GpuCur + 1) % kGpuRing;
        }
        GpuFrameOpen = false;
    }
    Ctx->FinishFrame(); // D3D11: closes the frame's disjoint timestamp query, without it no timestamp ever resolves
    GpuPoll();
}

void SRRenderer::GpuPoll()
{
    // Oldest first: GpuCur is the next slot to be written, so it is also the oldest one
    for (int k = 0; k < kGpuRing; ++k)
    {
        GpuSlot& s = GpuRing[(GpuCur + k) % kGpuRing];
        if (!s.Pending)
            continue;
        QueryDataTimestamp d[4];
        bool ready = true;
        for (int i = 0; i < 4 && ready; ++i)
            ready = s.Q[i]->GetData(&d[i], sizeof(d[i]), false);
        if (!ready)
            break; // later frames are not ready either
        for (int i = 0; i < 4; ++i)
            s.Q[i]->GetData(&d[i], sizeof(d[i]), true); // release the results, the queries can be written again

        s.Pending = false;
        const Uint64 f = d[0].Frequency;
        bool ok = f != 0;
        for (int i = 1; i < 4 && ok; ++i)
            ok = d[i].Frequency == f && d[i].Counter >= d[i - 1].Counter;
        if (!ok)
            continue; // a disjoint frame (clock change / power state): no valid numbers for it
        const double toMs = 1000.0 / (double)f;
        LastStats.GpuShadowMs = (double)(d[1].Counter - d[0].Counter) * toMs;
        LastStats.GpuSceneMs  = (double)(d[2].Counter - d[1].Counter) * toMs;
        LastStats.GpuBlitMs   = (double)(d[3].Counter - d[2].Counter) * toMs;
        LastStats.GpuTotalMs  = LastStats.GpuShadowMs + LastStats.GpuSceneMs + LastStats.GpuBlitMs;
        LastStats.GpuState    = 2;
    }
}

// ===================== C API =====================

SR_API const char* SR_LastError() { return g_lastError.c_str(); }

// Shared by SR_Create and SR_CreateShared. hostDevice != null: attach to that ID3D11Device* (D3D11 only) instead of creating one.
static SRRenderer* CreateImpl(void* hwnd, uint32_t width, uint32_t height, int backend, void* hostDevice)
{
    g_lastError.clear();
    auto r = std::make_unique<SRRenderer>();

    try
    {
        SwapChainDesc sc;
        sc.Width             = std::max(1u, width);
        sc.Height            = std::max(1u, height);
        sc.ColorBufferFormat = TEX_FORMAT_BGRA8_UNORM; // plain UNORM like the Veldrid swapchain (the default is sRGB, which would brighten the picture)
        sc.DepthBufferFormat = TEX_FORMAT_UNKNOWN;     // no depth: painter's order
        Win32NativeWindow window{hwnd};

        if (backend == SR_D3D12)
        {
            if (hostDevice)
            {
                g_lastError = "A shared device is only supported with the D3D11 backend";
                return nullptr;
            }
            IEngineFactoryD3D12* f = LoadAndGetEngineFactoryD3D12();
            if (!f)
                return nullptr;
            f->SetMessageCallback(OnDiligentMessage);
            EngineD3D12CreateInfo ci;
            ci.Features.TimestampQueries = DEVICE_FEATURE_STATE_OPTIONAL; // GPU timing (SPARKYEDIT_GPU_TIMING=0 turns the use off)
            f->CreateDeviceAndContextsD3D12(ci, &r->Device, &r->Ctx);
            if (r->Device && r->Ctx)
                f->CreateSwapChainD3D12(r->Device, r->Ctx, sc, FullScreenModeDesc{}, window, &r->Swap);
        }
        else
        {
            IEngineFactoryD3D11* f = LoadAndGetEngineFactoryD3D11();
            if (!f)
                return nullptr;
            f->SetMessageCallback(OnDiligentMessage);
            EngineD3D11CreateInfo ci;
            ci.Features.TimestampQueries = DEVICE_FEATURE_STATE_OPTIONAL; // GPU timing (SPARKYEDIT_GPU_TIMING=0 turns the use off)
            if (hostDevice)
            {
                ID3D11Device*        dev = static_cast<ID3D11Device*>(hostDevice);
                ID3D11DeviceContext* imm = nullptr;
                dev->GetImmediateContext(&imm); // AddRef'd

                // Diligent and the decoder now share one immediate context. If they run on different threads the runtime must
                // serialize access to it.
                ID3D11Multithread* mt = nullptr;
                if (SUCCEEDED(dev->QueryInterface(__uuidof(ID3D11Multithread), reinterpret_cast<void**>(&mt))) && mt)
                {
                    mt->SetMultithreadProtected(TRUE);
                    mt->Release();
                }

                f->AttachToD3D11Device(dev, imm, ci, &r->Device, &r->Ctx);
                if (imm)
                    imm->Release(); // Diligent holds its own reference
                if (r->Device)
                    r->Dev11 = RefCntAutoPtr<IRenderDeviceD3D11>(r->Device, IID_RenderDeviceD3D11);
                r->Shared = true;
                if (!r->Dev11)
                {
                    g_lastError = "The attached device is not a D3D11 render device";
                    return nullptr;
                }
            }
            else
            {
                f->CreateDeviceAndContextsD3D11(ci, &r->Device, &r->Ctx);
            }
            if (r->Device && r->Ctx)
                f->CreateSwapChainD3D11(r->Device, r->Ctx, sc, FullScreenModeDesc{}, window, &r->Swap);
        }

        if (!r->Device || !r->Ctx || !r->Swap)
        {
            if (g_lastError.empty())
                g_lastError = "Could not create the Diligent device or swap chain";
            return nullptr;
        }
        if (!r->CreatePipeline())
        {
            if (g_lastError.empty())
                g_lastError = "Could not create the pipeline state";
            return nullptr;
        }
        r->GpuInit();
    }
    catch (const std::exception& e)
    {
        g_lastError = e.what();
        return nullptr;
    }
    catch (...)
    {
        g_lastError = "Unknown exception while creating the renderer";
        return nullptr;
    }

    return r.release();
}

SR_API SRRenderer* SR_Create(void* hwnd, uint32_t width, uint32_t height, int backend)
{
    return CreateImpl(hwnd, width, height, backend, nullptr);
}

SR_API SRRenderer* SR_CreateShared(void* hwnd, uint32_t width, uint32_t height, void* d3d11Device)
{
    if (!d3d11Device)
    {
        g_lastError = "SR_CreateShared needs an ID3D11Device*";
        return nullptr;
    }
    return CreateImpl(hwnd, width, height, SR_D3D11, d3d11Device);
}

SR_API void SR_ReleaseExternalTextures(SRRenderer* r);

SR_API void SR_Destroy(SRRenderer* r)
{
    if (!r)
        return;
    if (r->Ctx)
    {
        r->Ctx->Flush();
        r->Ctx->WaitForIdle();
    }
    SR_ReleaseExternalTextures(r);
    delete r; // members are released in reverse order: draws, slots, PSO, swap chain, context, device
}

SR_API void SR_Resize(SRRenderer* r, uint32_t width, uint32_t height)
{
    if (!r || !r->Swap || width == 0 || height == 0)
        return;
    const SwapChainDesc& d = r->Swap->GetDesc();
    if (d.Width == width && d.Height == height)
        return;
    r->Swap->Resize(width, height);
}

SR_API void SR_BeginFrame(SRRenderer* r, int canvasWidth, int canvasHeight)
{
    if (!r)
        return;
    r->Draws.clear();
    ++r->FrameId;
    r->CanvasW = canvasWidth > 0 ? canvasWidth : 1920;
    r->CanvasH = canvasHeight > 0 ? canvasHeight : 1080;
}

SR_API int SR_AddLayer(SRRenderer* r, int slotIndex, const void* pixels, int w, int h, int layout, const float* model, float opacity)
{
    if (!r || !pixels || !model || w <= 0 || h <= 0 || slotIndex < 0 || slotIndex > 64)
        return 0;
    if (layout < SR_BGRA || layout > SR_I420)
        return 0;

    if ((int)r->Slots.size() <= slotIndex)
        r->Slots.resize(slotIndex + 1);
    Slot& s = r->Slots[slotIndex];
    if (!r->EnsureSlot(s, w, h, layout))
        return 0;

    const int cw = (w + 1) / 2, ch = (h + 1) / 2;
    const uint8_t* p = static_cast<const uint8_t*>(pixels);

    auto update = [&](ITexture* tex, const uint8_t* data, int tw, int th, int bytesPerPixel) {
        Box box{0, (Uint32)tw, 0, (Uint32)th};
        TextureSubResData sub;
        sub.pData  = data;
        sub.Stride = (Uint64)tw * bytesPerPixel;
        r->Ctx->UpdateTexture(tex, 0, 0, box, sub, RESOURCE_STATE_TRANSITION_MODE_TRANSITION, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
    };

    switch (layout)
    {
        case SR_BGRA:
            update(s.TexA, p, w, h, 4);
            break;
        case SR_NV12:
            update(s.TexA, p, w, h, 1);
            update(s.TexB, p + (size_t)w * h, cw, ch, 2);
            break;
        case SR_I420:
            update(s.TexA, p, w, h, 1);
            update(s.TexB, p + (size_t)w * h, cw, ch, 1);
            update(s.TexC, p + (size_t)w * h + (size_t)cw * ch, cw, ch, 1);
            break;
    }

    s.Hd = h >= 720 || w >= 1280; // SD material is BT.601, HD and up BT.709

    DrawCmd cmd;
    cmd.Slot = slotIndex;
    std::memcpy(cmd.Model.m, model, sizeof(float) * 16);
    cmd.Opacity = std::clamp(opacity, 0.f, 1.f);
    r->Draws.push_back(cmd);
    return 1;
}

// Queues a draw of a slot that already holds this picture (same size and layout): no upload. Returns 0 when the slot cannot be reused.
SR_API int SR_AddLayerReuse(SRRenderer* r, int slotIndex, int w, int h, int layout, const float* model, float opacity)
{
    if (!r || !model || slotIndex < 0 || slotIndex >= (int)r->Slots.size())
        return 0;
    Slot& s = r->Slots[slotIndex];
    if (!s.TexA || !s.Srb || !s.Cb || s.Width != w || s.Height != h || s.Layout != layout)
        return 0;

    DrawCmd cmd;
    cmd.Slot = slotIndex;
    std::memcpy(cmd.Model.m, model, sizeof(float) * 16);
    cmd.Opacity = std::clamp(opacity, 0.f, 1.f);
    r->Draws.push_back(cmd);
    return 1;
}

// Zero-copy layer: queues a draw of a decoder texture (ID3D11Texture2D*, BGRA / RGB, from the VideoDecoder.dll) without copying a pixel.
// Needs a renderer made with SR_CreateShared (the texture must belong to the same device). The pointer is borrowed: the first time a pointer
// is seen on a slot it is wrapped (and kept alive), after that it is a lookup. The decoder rotates a few textures per clip, so this settles
// after a handful of frames. Returns 0 on failure (SR_LastError says why when it is a setup problem).
SR_API int SR_AddLayerTexture(SRRenderer* r, int slotIndex, void* d3d11Texture2D, const float* model, float opacity)
{
    if (!r || !d3d11Texture2D || !model || slotIndex < 0 || slotIndex > 64)
        return 0;
    if (!r->Shared || !r->Dev11)
    {
        g_lastError = "SR_AddLayerTexture needs a renderer created with SR_CreateShared";
        return 0;
    }

    if ((int)r->Slots.size() <= slotIndex)
        r->Slots.resize(slotIndex + 1);
    Slot& s = r->Slots[slotIndex];
    if (!r->EnsureCb(s))
        return 0;

    ID3D11Texture2D* key = static_cast<ID3D11Texture2D*>(d3d11Texture2D);
    ExtTex* hit = nullptr;
    for (ExtTex& e : s.Ext)
        if (e.Key == key) { hit = &e; break; }

    if (!hit)
    {
        // Keep the cache small. Never drop an entry that a draw queued this frame still points at.
        constexpr size_t kMaxPerSlot = 12;
        if (s.Ext.size() >= kMaxPerSlot)
        {
            size_t victim = s.Ext.size();
            for (size_t i = 0; i < s.Ext.size(); ++i)
                if (s.Ext[i].LastFrame != r->FrameId && (victim == s.Ext.size() || s.Ext[i].LastFrame < s.Ext[victim].LastFrame))
                    victim = i;
            if (victim == s.Ext.size())
            {
                g_lastError = "Too many zero-copy textures in one slot in one frame";
                return 0;
            }
            s.Ext.erase(s.Ext.begin() + victim);
        }

        ExtTex e;
        e.Key = key;
        r->Dev11->CreateTexture2DFromD3DResource(key, RESOURCE_STATE_UNDEFINED, &e.Tex); // AddRef()s the D3D texture
        if (!e.Tex)
        {
            if (g_lastError.empty())
                g_lastError = "Diligent could not wrap the decoder texture";
            return 0;
        }
        ITextureView* view = e.Tex->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE);
        if (!view)
        {
            g_lastError = "The decoder texture has no shader resource view (it needs D3D11_BIND_SHADER_RESOURCE)";
            return 0;
        }

        r->Pso->CreateShaderResourceBinding(&e.Srb, true);
        if (!e.Srb)
            return 0;
        ITextureView* dummy = r->Dummy->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE);
        auto bind = [&](SHADER_TYPE stage, const char* name, IDeviceObject* obj) {
            if (IShaderResourceVariable* v = e.Srb->GetVariableByName(stage, name))
                v->Set(obj);
        };
        bind(SHADER_TYPE_PIXEL, "g_TexA", view);
        bind(SHADER_TYPE_PIXEL, "g_TexB", dummy);
        bind(SHADER_TYPE_PIXEL, "g_TexC", dummy);
        bind(SHADER_TYPE_VERTEX, "Constants", s.Cb);
        bind(SHADER_TYPE_PIXEL, "Constants", s.Cb);

        s.Ext.push_back(std::move(e));
        hit = &s.Ext.back();
    }
    hit->LastFrame = r->FrameId;

    DrawCmd cmd;
    cmd.Slot = slotIndex;
    cmd.Srb  = hit->Srb.RawPtr();
    std::memcpy(cmd.Model.m, model, sizeof(float) * 16);
    cmd.Opacity = std::clamp(opacity, 0.f, 1.f);
    r->Draws.push_back(cmd);
    return 1;
}

// Same as SR_AddLayerTexture, but the picture's alpha channel (straight alpha, BGRA) shapes the layer: pixels with alpha 0 stay transparent.
SR_API int SR_AddLayerTextureAlpha(SRRenderer* r, int slotIndex, void* d3d11Texture2D, const float* model, float opacity)
{
    const int ok = SR_AddLayerTexture(r, slotIndex, d3d11Texture2D, model, opacity);
    if (ok && !r->Draws.empty())
        r->Draws.back().Alpha = 1.f;
    return ok;
}

// Same as SR_AddLayerTexture with flags: 1 = the picture's own straight alpha shapes the layer (like SR_AddLayerTextureAlpha),
// 2 = the picture lives in the 3D scene: it is depth tested against the meshes and the other 3D pictures, so they cut into each other like real geometry.
SR_API int SR_AddLayerTextureEx(SRRenderer* r, int slotIndex, void* d3d11Texture2D, const float* model, float opacity, int flags)
{
    const int ok = SR_AddLayerTexture(r, slotIndex, d3d11Texture2D, model, opacity);
    if (ok && !r->Draws.empty())
    {
        if (flags & 1)
            r->Draws.back().Alpha = 1.f;
        if (flags & 2)
            r->Draws.back().Depth = true;
    }
    return ok;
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

SR_API int SR_ShadowsSupported(SRRenderer* r)
{
    return r && r->ShadowReady ? 1 : 0;
}

SR_API void SR_SetShadows(SRRenderer* r, int enabled, float strength)
{
    if (!r)
        return;
    r->Shadow.Settings.Enabled  = enabled != 0;
    r->Shadow.Settings.Strength = std::isfinite(strength) ? std::clamp(strength, 0.f, 1.f) : 0.85f;
}

SR_API void SR_SetFidelity(SRRenderer* r, int shadowResolution, float shadowSoftness, float shadowBias, float specular)
{
    if (!r)
        return;
    r->Shadow.Settings.Softness  = std::isfinite(shadowSoftness) ? std::clamp(shadowSoftness, 0.f, 1.f) : 0.35f;
    r->Shadow.Settings.BiasScale = std::isfinite(shadowBias) ? std::clamp(shadowBias, 0.1f, 4.f) : 1.f;
    r->SpecularScale   = std::isfinite(specular) ? std::clamp(specular, 0.f, 3.f) : 1.f;
    if (shadowResolution > 0 && r->ShadowReady)
    {
        r->Shadow.Settings.MaxSize = shadowResolution;
        SRShadowBackend be(*r);
        r->Shadow.ApplySettings(be); // only a changed level touches the texture; the sun / bulb planners size it to what they need every frame
    }
}

// Shadow edge smoothing 0..1 (default 0.5): the receiver filter is widened (up to 3 texels) and the edge is then tightened back with a contrast curve, which
// replaces the texel staircase of a low resolution map with a smooth contour. 0 = off (the plain filter). Costs up to 16 instead of 4 lookups at softness 0.
SR_API void SR_SetShadowSmoothing(SRRenderer* r, float smoothing)
{
    if (!r)
        return;
    r->Shadow.Settings.Smoothing = std::isfinite(smoothing) ? std::clamp(smoothing, 0.f, 1.f) : 0.5f;
}

// Absolute limits of the sun's distance graph, in shadow texels per world unit. maxResolution: the graph's top and a CAP (shadows are never sharper, however big the map);
// 0 = relative mode (only the graph's shape counts). minResolution: the graph's bottom (the coarsest far detail wanted). If the map is too small, everything gets coarser evenly.
SR_API void SR_SetShadowResolution(SRRenderer* r, float minResolution, float maxResolution)
{
    if (!r)
        return;
    ShadowSettings& st = r->Shadow.Settings;
    st.MaxResolution   = std::isfinite(maxResolution) ? std::clamp(maxResolution, 0.f, 1e4f) : 0.f;
    st.MinResolution   = std::isfinite(minResolution) ? std::clamp(minResolution, 1e-3f, 1e4f) : 1.f;
}

// Sun shadow range and detail-over-distance curve. maxDistance: world units from the camera (0.5..100000, shadows fade out over the last 15%, farther receivers are lit, farther
// casters are not drawn). quality: `count` samples (resampled to 64) of the wanted detail 0..1 (1 = sharpest) over the distance, the horizontal axis being sqrt(distance / maxDistance)
// (0 = at the camera, 1 = at the max distance). null / count < 2: leave the curve as is. Only the curve's shape counts: the map is always fully used.
SR_API void SR_SetShadowDistance(SRRenderer* r, float maxDistance, const float* quality, int count)
{
    if (!r)
        return;
    ShadowSettings& st = r->Shadow.Settings;
    st.MaxDistance     = std::isfinite(maxDistance) ? std::clamp(maxDistance, 0.5f, 1e5f) : 100.f;
    if (quality && count >= 2)
    {
        constexpr int kN = ShadowSettings::kCurveSamples;
        for (int i = 0; i < kN; ++i)
        {
            const float x  = (float)i / (float)(kN - 1) * (float)(count - 1);
            const int   j  = std::min((int)x, count - 2);
            const float f  = x - (float)j;
            const float q0 = std::isfinite(quality[j]) ? quality[j] : 1.f;
            const float q1 = std::isfinite(quality[j + 1]) ? quality[j + 1] : 1.f;
            st.Quality[i]  = std::clamp(q0 + (q1 - q0) * f, 0.02f, 1.f);
        }
    }
}

// Adaptive shadow resolution: the map is rendered only as large as the screen can show (texelsPerPixel shadow texels per screen pixel at the most
// magnified object), never larger than the SR_SetFidelity ceiling. The filter width follows, so the softness in the world stays the same.
SR_API void SR_SetShadowOptions(SRRenderer* r, int adaptiveResolution, float texelsPerPixel)
{
    if (!r)
        return;
    (void)adaptiveResolution;
    r->Shadow.Settings.Adaptive       = false;
    (void)texelsPerPixel; // the shadow map is always exactly the resolution setting: it no longer follows the camera
    if (r->ShadowReady)
    {
        SRShadowBackend be(*r);
        r->Shadow.ApplySettings(be);
    }
}

// Culling distance of the Scene Viewer's free camera (world units, 0 = off). Meshes, model parts and shadow casters that lie completely farther than this from
// the camera are not drawn (and not drawn into the shadow map, which is then fitted to what remains). Has no effect on the camera viewer / the final render.
SR_API void SR_SetCullDistance(SRRenderer* r, float distance)
{
    if (!r)
        return;
    r->CullDistance = std::isfinite(distance) ? std::max(distance, 0.f) : 0.f;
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

// Queues a mesh (SR_MESH_CUBE / SR_MESH_SPHERE). world = 16 floats: the object's WORLD matrix (unit cube edge 1 / sphere diameter 1 -> world), WITHOUT any
// perspective: the renderer applies the camera itself (SR_SetCamera). Meshes are drawn in the order they are added, interleaved with the flat layers.
SR_API int SR_AddMesh(SRRenderer* r, int mesh, const float* world, float opacity)
{
    if (!r || !world || !r->MeshReady || mesh < 0 || mesh > 1)
        return 0;
    DrawCmd cmd;
    cmd.Mesh = mesh;
    std::memcpy(cmd.Model.m, world, sizeof(float) * 16);
    cmd.Opacity = std::clamp(opacity, 0.f, 1.f);
    r->Draws.push_back(cmd);
    return 1;
}

// Same, with a CORNER PIN: corners = 24 floats = the 8 corners of the mesh's box (x, y, z each) where they end up, in the mesh's own space (the box is -0.5..0.5).
// Order: front face (z = +0.5) top left, top right, bottom right, bottom left, then the back face (z = -0.5) in the same order. The whole mesh is bent with them.
SR_API int SR_AddMeshWarped(SRRenderer* r, int mesh, const float* world, float opacity, const float* corners)
{
    if (!r || !world || !corners || !r->MeshReady || mesh < 0 || mesh > 1)
        return 0;
    DrawCmd cmd;
    cmd.Mesh = mesh;
    std::memcpy(cmd.Model.m, world, sizeof(float) * 16);
    cmd.Opacity = std::clamp(opacity, 0.f, 1.f);
    cmd.Warped  = true;
    std::memcpy(cmd.Warp, corners, sizeof(float) * 24);
    r->Draws.push_back(cmd);
    return 1;
}

// ---- imported models (glTF parts) ----

SR_API int SR_ModelSupported(SRRenderer* r)
{
    return r && r->ModelReady ? 1 : 0;
}

// Uploads one part of a model. verts = vertexCount * 8 floats (position xyz, normal xyz, uv; uv origin top left = row 0 of the picture), indices = indexCount
// 32 bit indices (a triangle list). rgba = the base colour texture (texW x texH x 4 bytes, straight alpha, row 0 = top) or null. baseColor = 4 floats
// (factor, linear 0..1) or null. cutout 1: pixels whose alpha (texture x base alpha) is below `cutoff` are not drawn. cutout 2: the part is alpha BLENDED
// (texture alpha x base alpha), drawn after the opaque parts, farthest first, without writing depth. Returns the part id (>= 0) or -1.
SR_API int SR_ModelPartCreate(SRRenderer* r, const float* verts, int vertexCount, const uint32_t* indices, int indexCount, const unsigned char* rgba, int texW, int texH,
                              const float* baseColor, int cutout, float cutoff)
{
    if (!r || !r->ModelReady || !verts || !indices || vertexCount <= 0 || indexCount < 3 || indexCount % 3 != 0)
        return -1;

    MeshData m;
    BufferDesc vb;
    vb.Name      = "Sparky model vertices";
    vb.Usage     = USAGE_IMMUTABLE;
    vb.BindFlags = BIND_VERTEX_BUFFER;
    vb.Size      = (Uint64)vertexCount * sizeof(MeshVertex);
    BufferData vd;
    vd.pData    = verts;
    vd.DataSize = vb.Size;
    r->Device->CreateBuffer(vb, &vd, &m.VB);

    BufferDesc ib;
    ib.Name      = "Sparky model indices";
    ib.Usage     = USAGE_IMMUTABLE;
    ib.BindFlags = BIND_INDEX_BUFFER;
    ib.Size      = (Uint64)indexCount * sizeof(Uint32);
    BufferData id;
    id.pData    = indices;
    id.DataSize = ib.Size;
    r->Device->CreateBuffer(ib, &id, &m.IB);
    if (!m.VB || !m.IB)
        return -1;
    m.IndexCount = (Uint32)indexCount;

    if (baseColor)
    {
        m.Albedo[0] = std::clamp(baseColor[0], 0.f, 1.f);
        m.Albedo[1] = std::clamp(baseColor[1], 0.f, 1.f);
        m.Albedo[2] = std::clamp(baseColor[2], 0.f, 1.f);
        m.BaseAlpha = std::clamp(baseColor[3], 0.f, 1.f);
    }
    else
    {
        m.Albedo[0] = m.Albedo[1] = m.Albedo[2] = 1.f;
    }
    m.Specular  = 0.12f;
    m.Shininess = 32.f;
    m.Checker   = 0.f;
    m.Edge      = 0.f;
    m.Cutout    = cutout == 1;
    m.Blend     = cutout >= 2;
    m.Cutoff    = std::clamp(cutoff, 0.f, 1.f);

    ITextureView* srv = r->WhiteTex->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE);
    if (rgba && texW > 0 && texH > 0)
    {
        TextureDesc td;
        td.Name      = "Sparky model texture";
        td.Type      = RESOURCE_DIM_TEX_2D;
        td.Width     = (Uint32)texW;
        td.Height    = (Uint32)texH;
        td.Format    = TEX_FORMAT_RGBA8_UNORM;
        td.MipLevels = 0; // the full chain, filled by GenerateMips
        td.BindFlags = BIND_SHADER_RESOURCE | BIND_RENDER_TARGET;
        td.MiscFlags = MISC_TEXTURE_FLAG_GENERATE_MIPS;
        td.Usage     = USAGE_DEFAULT;
        r->Device->CreateTexture(td, nullptr, &m.Tex);
        if (m.Tex)
        {
            Box box{0, (Uint32)texW, 0, (Uint32)texH};
            TextureSubResData sub;
            sub.pData  = rgba;
            sub.Stride = (Uint64)texW * 4;
            r->Ctx->UpdateTexture(m.Tex, 0, 0, box, sub, RESOURCE_STATE_TRANSITION_MODE_TRANSITION, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
            ITextureView* view = m.Tex->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE);
            r->Ctx->GenerateMips(view);
            srv = view;
        }
    }

    r->ModelPso->CreateShaderResourceBinding(&m.Srb, true);
    if (!m.Srb)
        return -1;
    if (IShaderResourceVariable* v = m.Srb->GetVariableByName(SHADER_TYPE_VERTEX, "MeshConstants"))
        v->Set(r->MeshCb);
    if (IShaderResourceVariable* v = m.Srb->GetVariableByName(SHADER_TYPE_PIXEL, "MeshConstants"))
        v->Set(r->MeshCb);
    if (IShaderResourceVariable* v = m.Srb->GetVariableByName(SHADER_TYPE_PIXEL, "LightConstants"))
        v->Set(r->LightCb);
    if (IShaderResourceVariable* v = m.Srb->GetVariableByName(SHADER_TYPE_PIXEL, "g_BaseTex"))
        v->Set(srv);
    if (r->ShadowTex)
        if (IShaderResourceVariable* v = m.Srb->GetVariableByName(SHADER_TYPE_PIXEL, "g_ShadowTex"))
            v->Set(r->ShadowTex->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE));

    // Cut out material: the shadow pass needs the texture too (its own binding, the pipeline differs)
    if (m.Cutout && r->ShadowReady && r->ShadowCutoutPso)
    {
        r->ShadowCutoutPso->CreateShaderResourceBinding(&m.ShadowSrb, true);
        if (m.ShadowSrb)
        {
            if (IShaderResourceVariable* v = m.ShadowSrb->GetVariableByName(SHADER_TYPE_VERTEX, "MeshConstants"))
                v->Set(r->MeshCb);
            if (IShaderResourceVariable* v = m.ShadowSrb->GetVariableByName(SHADER_TYPE_PIXEL, "MeshConstants"))
                v->Set(r->MeshCb);
            if (IShaderResourceVariable* v = m.ShadowSrb->GetVariableByName(SHADER_TYPE_PIXEL, "g_BaseTex"))
                v->Set(srv);
        }
    }
    m.Used = true;
    r->Shadow.GeometryChanged();

    for (size_t i = 0; i < r->ModelParts.size(); ++i)
        if (!r->ModelParts[i].Used)
        {
            r->ModelParts[i] = m;
            return (int)i;
        }
    r->ModelParts.push_back(m);
    return (int)r->ModelParts.size() - 1;
}

SR_API void SR_ModelPartRelease(SRRenderer* r, int part)
{
    if (!r || part < 0 || part >= (int)r->ModelParts.size())
        return;
    r->ModelParts[(size_t)part] = MeshData{};
    r->Shadow.GeometryChanged();
}

// Queues a model part. world = 16 floats like SR_AddMesh (the model is stored centred, fitted to a sphere of diameter 1: the same world matrix as a built-in
// sphere places it). corners = 24 floats of a corner pin (see SR_AddMeshWarped) or null.
SR_API int SR_AddModelPartEx(SRRenderer* r, int part, const float* world, float opacity, const float* corners, int filter)
{
    if (!r || !world || !r->ModelReady || part < 0 || part >= (int)r->ModelParts.size() || !r->ModelParts[(size_t)part].Used)
        return 0;
    DrawCmd cmd;
    cmd.Mesh   = 2 + part;
    cmd.Filter = std::clamp(filter, 0, 2);
    std::memcpy(cmd.Model.m, world, sizeof(float) * 16);
    cmd.Opacity = std::clamp(opacity, 0.f, 1.f);
    if (corners)
    {
        cmd.Warped = true;
        std::memcpy(cmd.Warp, corners, sizeof(float) * 24);
    }
    r->Draws.push_back(cmd);
    return 1;
}

// Same as SR_AddModelPartEx with smooth texture filtering (kept so a host built before the filter option still links).
SR_API int SR_AddModelPart(SRRenderer* r, int part, const float* world, float opacity, const float* corners)
{
    return SR_AddModelPartEx(r, part, world, opacity, corners, 0);
}

// Drops every wrapped decoder texture (and the draws that point at them). Call it when clips are released or the project closes,
// so VRAM held by wrappers of closed clips is freed, and always before destroying the decoder.
SR_API void SR_ReleaseExternalTextures(SRRenderer* r)
{
    if (!r)
        return;
    r->Draws.clear();
    for (Slot& s : r->Slots)
        s.Ext.clear();
}

SR_API void SR_EndFrame(SRRenderer* r)
{
    if (r && r->Swap)
        r->Draw(true);
}

SR_API void SR_GetFrameStats(SRRenderer* r, SRFrameStats* out)
{
    if (r && out)
        *out = r->LastStats;
}

SR_API void SR_Redraw(SRRenderer* r)
{
    if (r && r->Swap)
        r->Draw(false); // the canvas texture is still there: just scale it into the resized window
}

SR_API void SR_Clear(SRRenderer* r)
{
    if (!r || !r->Swap)
        return;
    r->Draws.clear();
    r->Draw(true); // no layers: a black canvas
    r->Slots.clear(); // frees the textures; Diligent keeps them alive until the GPU has finished with them
}

SR_API void SR_SetOverlay(SRRenderer* r, const float* quads, int count)
{
    if (!r)
        return;
    r->Overlay.clear();
    if (!quads || count <= 0)
        return;

    constexpr int kMaxQuads = 256;
    count = std::min(count, kMaxQuads);
    r->Overlay.resize((size_t)count);
    for (int i = 0; i < count; ++i)
    {
        const float* q = quads + (size_t)i * 12;
        std::memcpy(r->Overlay[(size_t)i].P, q, sizeof(float) * 8);
        std::memcpy(r->Overlay[(size_t)i].Color, q + 8, sizeof(float) * 4);
    }
}

// ---- scene view (free camera) ----

SR_API void SR_SetViewCamera(SRRenderer* r, const float* viewProj, const float* eye, const float* clearRgb)
{
    if (!r)
        return;
    if (!viewProj)
    {
        r->ViewActive = false;
        return;
    }
    std::memcpy(r->ViewProj.m, viewProj, sizeof(float) * 16);
    if (eye)
        std::memcpy(r->ViewEye, eye, sizeof(float) * 3);
    if (clearRgb)
        std::memcpy(r->ViewClear, clearRgb, sizeof(float) * 3);
    r->ViewActive = true;
}

SR_API void SR_SetViewGeometry(SRRenderer* r, int pass, const float* verts, int count)
{
    if (!r || pass < 0 || pass > 1)
        return;
    std::vector<ViewVertex>& v = r->ViewGeo[pass];
    v.clear();
    if (!verts || count <= 0)
        return;

    constexpr int kMaxVertices = 1 << 18;
    count = std::min(count, kMaxVertices);
    count -= count % 3; // whole triangles only
    v.resize((size_t)count);
    std::memcpy(v.data(), verts, (size_t)count * sizeof(ViewVertex));
}

SR_API void SR_SetHudImage(SRRenderer* r, int id, const unsigned char* bgra, int w, int h, int x, int y)
{
    if (!r || id < 0 || id >= 8)
        return;
    HudImage& hud = r->Hud[id];

    if (w <= 0 || h <= 0)
    {
        hud.Visible = false;
        return;
    }

    hud.X = x;
    hud.Y = y;
    if (!bgra)
    {
        hud.Visible = hud.Tex != nullptr; // only moved
        return;
    }
    if (!r->HudPso || !r->HudCb)
    {
        hud.Visible = false;
        return;
    }

    if (!hud.Tex || hud.W != w || hud.H != h)
    {
        hud.Srb.Release();
        hud.Tex.Release();

        TextureDesc td;
        td.Name      = "Sparky HUD";
        td.Type      = RESOURCE_DIM_TEX_2D;
        td.Width     = (Uint32)w;
        td.Height    = (Uint32)h;
        td.MipLevels = 1;
        td.Format    = TEX_FORMAT_BGRA8_UNORM;
        td.BindFlags = BIND_SHADER_RESOURCE;
        td.Usage     = USAGE_DEFAULT;
        r->Device->CreateTexture(td, nullptr, &hud.Tex);
        if (!hud.Tex)
        {
            hud.Visible = false;
            return;
        }

        r->HudPso->CreateShaderResourceBinding(&hud.Srb, true);
        if (!hud.Srb)
        {
            hud.Tex.Release();
            hud.Visible = false;
            return;
        }
        if (IShaderResourceVariable* v = hud.Srb->GetVariableByName(SHADER_TYPE_VERTEX, "HudConstants"))
            v->Set(r->HudCb);
        if (IShaderResourceVariable* v = hud.Srb->GetVariableByName(SHADER_TYPE_PIXEL, "g_Tex"))
            v->Set(hud.Tex->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE));
        hud.W = w;
        hud.H = h;
    }

    Box box{0, (Uint32)w, 0, (Uint32)h};
    TextureSubResData sub;
    sub.pData  = bgra;
    sub.Stride = (Uint64)w * 4;
    r->Ctx->UpdateTexture(hud.Tex, 0, 0, box, sub, RESOURCE_STATE_TRANSITION_MODE_TRANSITION, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
    hud.Visible = true;
}
