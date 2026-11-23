// MaskShaders.h: HLSL source strings (kMaskCommonCS, kMaskResolveCS, kMaskNearestCS, kMaskTraceCS, kMaskTraceMainCS + kMaskTraceMain2CS, kMaskUpCS, kMaskBlurCS). Split out of the former SceneRenderer.cpp; the code is unchanged.
// Header only: each string is `inline constexpr`, so every module that compiles it shares one copy.
#pragma once

// ---- shadow mask pass (compute; RT_SHADOWS builds only, see SRRenderer::RunMaskPass) ----
// The sun's rays are traced HERE, not in the receivers' pixel shaders: from the depth buffer of the depth pre pass, one thread per pixel of a reduced resolution grid
// (every g_Misc.x th canvas pixel), so a ray is traced only for the VISIBLE surface (no overdraw, no 2x2 pixel quads of tiny triangles). A second pass filters the result up
// to the canvas size, weighting the neighbouring mask texels by how well their depth fits the pixel's, and the receivers just read one texel.
// SAMPLES (defined in front) = sample count of the canvas depth buffer.
inline constexpr const char* kMaskCommonCS = R"(
cbuffer MaskConstants
{
    float4x4 g_InvVP;   // canvas clip space -> world (row vector convention like every matrix here)
    float4   g_Sun;     // xyz: direction TOWARD the sun (unit), w: tan of the sun's half angle (penumbra)
    float4   g_Eye;     // xyz: camera position, w: 1 = perspective camera, 0 = orthographic (view vector is +Z)
    float4   g_Trace;   // x: rays per pixel in a penumbra (0 = trace nothing, measuring only), y: 1 = adaptive, z: cut out test (0 bilinear alpha, 1 one texel), w: bias scale
    int4     g_Dim;     // x, y: canvas size in pixels, z, w: size of the reduced resolution mask
    int4     g_Misc;    // w: first row (in mask texels) of the band the trace pass handles in this dispatch (0 for the other passes); x: the reduction (mask texel i, j is the canvas pixel i * x, j * x), y: 1 = contact hardening of the sun's edges in the up pass (see kMaskUpCS), z: the same for the bulbs
    float4   g_Bulb[7];   // the ray traced bulbs (up to 7): xyz: world position, w: Range
    float4   g_BulbInfo;  // x: radius of a bulb's glowing ball as a fraction of its Range, y: rays per pixel, z: 1 = skip cut out parts (leaves, grass), w: number of traced bulbs (0..7)
    float4x4 g_PrevVP;    // the previous frame's canvas clip matrix (temporal reprojection)
    float4   g_Temporal;  // x: 1 = the history textures hold the previous frame of THIS view, y: 1 = the camera moved since (reproject), z: frame counter (sample sequence), w: most rays one pixel may accumulate
    float4   g_Temporal2; // x: 1 = a caster / light / setting changed since the previous frame (history is short lived), y: 1 = a moving camera may skip converged pixels, z: number of dirty boxes (g_DirtyBox)
    uint4    g_Denoise;   // x: stamp of this mask pass (tile flags), y: 1 = the denoiser updates only every 2nd group (still scene), z: 1 = the denoiser counts the rays really accumulated
    float4   g_DirtyBox[64]; // local changes (g_Temporal2.z boxes): [2 i] = min xyz, [2 i + 1] = max xyz, world space: the old and new places of what moved since the previous frame
};

float3 WorldPos(int2 p, float d)
{
    float2 ndc = float2(((float)p.x + 0.5) / (float)g_Dim.x * 2.0 - 1.0, 1.0 - ((float)p.y + 0.5) / (float)g_Dim.y * 2.0);
    float4 w   = mul(float4(ndc, d, 1.0), g_InvVP);
    return w.xyz / w.w;
}

// LOCAL CHANGE. When only a few casters moved (g_Temporal2.z boxes: where they were and where they are now), only the pixels whose rays can cross one of the boxes have a stale history;
// every other pixel keeps its converged history and its skipping. A ray (a cone: radius coneTan * distance, plus `pad` for the ray's start offset and the pixel's size) is tested against
// each box inflated by the cone radius at the box's far side: a conservative slab test, so a pixel is never kept that could have changed.
float3 DirtySafeDir(float3 d)
{
    return float3(abs(d.x) < 1e-6 ? (d.x < 0.0 ? -1e-6 : 1e-6) : d.x, abs(d.y) < 1e-6 ? (d.y < 0.0 ? -1e-6 : 1e-6) : d.y, abs(d.z) < 1e-6 ? (d.z < 0.0 ? -1e-6 : 1e-6) : d.z);
}

bool DirtyRayCrosses(float3 P, float3 dir, float tMax, float coneTan, float pad)
{
    float3 inv = 1.0 / DirtySafeDir(dir);
    int    n   = min((int)g_Temporal2.z, 32);
    [loop] for (int i = 0; i < n; ++i)
    {
        float4 b0 = g_DirtyBox[2 * i];
        float3 lo = b0.xyz;
        float3 hi = g_DirtyBox[2 * i + 1].xyz;
        float  r  = pad + coneTan * (length(0.5 * (lo + hi) - P) + b0.w);
        lo -= r;
        hi += r;
        float3 t0 = (lo - P) * inv;
        float3 t1 = (hi - P) * inv;
        float3 tn = min(t0, t1);
        float3 tf = max(t0, t1);
        float  tEnter = max(max(tn.x, tn.y), max(tn.z, 0.0));
        float  tExit  = min(min(tf.x, tf.y), min(tf.z, tMax));
        if (tEnter <= tExit)
            return true;
    }
    return false;
}

// Can any of this surface point's rays (the sun's cone, the lines to the traced bulbs in range) cross a dirty box? Always false without boxes.
bool DirtyPixelAffected(float3 P, float pad)
{
    if (g_Temporal2.z < 0.5)
        return false;
    if (g_Trace.x > 0.5 && DirtyRayCrosses(P, g_Sun.xyz, 1e7, g_Sun.w, pad))
        return true;
    [loop] for (int bj = 0; bj < (int)g_BulbInfo.w && bj < 7; ++bj)
    {
        float3 toB   = g_Bulb[bj].xyz - P;
        float  distB = length(toB);
        if (distB >= g_Bulb[bj].w)
            continue;
        float dd = max(distB, 1e-4);
        if (DirtyRayCrosses(P, toB / dd, distB, g_BulbInfo.x * g_Bulb[bj].w / dd, pad))
            return true;
    }
    return false;
}
)";

// Pass 0: the canvas depth buffer is multisampled (SAMPLES > 1), and both passes below look at 5 neighbouring pixels for every thread (the normal, the depth step). Reading all
// the samples of all of them again and again was a lot of memory traffic, so the NEAREST depth of every pixel (the minimum over its samples) is resolved ONCE into a plain
// single sample texture, and the passes below read that. Same numbers as before, far fewer reads.
inline constexpr const char* kMaskResolveCS = R"(
#if SAMPLES > 1
Texture2DMS<float> g_Depth;
#else
Texture2D<float> g_Depth;
#endif
RWTexture2D<float> g_OutNearest;

[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    if ((int)id.x >= g_Dim.x || (int)id.y >= g_Dim.y)
        return;
    int2  p = int2(id.xy);
    float d = 1.0;
#if SAMPLES > 1
    [unroll] for (int s = 0; s < SAMPLES; ++s)
        d = min(d, g_Depth.Load(p, s));
#else
    d = g_Depth.Load(int3(p, 0));
#endif
    g_OutNearest[id.xy] = d;
}
)";

// What pass 1 and pass 2 read: the resolved nearest depth of pass 0. Depth of the NEAREST surface of a pixel (any of its samples): that is the one a pixel shader invocation
// of the pixel mostly belongs to (a leaf edge whose first sample is a hole still gets the leaf's depth). 1 = nothing drawn.
inline constexpr const char* kMaskNearestCS = R"(
Texture2D<float> g_Nearest;

float NearestDepth(int2 p)
{
    p = clamp(p, int2(0, 0), g_Dim.xy - 1);
    return g_Nearest.Load(int3(p, 0));
}
)";

// Pass 1: traces. Output: the sun's visibility and the depth of the surface it was traced for, one texel per g_Misc.x x g_Misc.x canvas pixels.
inline constexpr const char* kMaskTraceCS = R"(
#ifndef MASK_INPLACE
#define MASK_INPLACE 0
#endif
#if !MASK_INPLACE
Texture2DArray<float4> g_HistVis;   // the previous frame's accumulated result (same layout as g_OutVis)
Texture2D<float>       g_HistDepth; // the depth it was accumulated for
Texture2D<float2>      g_HistAge;   // rays accumulated per pixel: x = sun, y = bulbs
#endif
RWTexture2DArray<float4> g_OutVis; // slice 0: x = the sun's visibility, yzw = traced bulbs 0..2; slice 1: xyzw = traced bulbs 3..6; slice 2: x = width of the sun's penumbra in canvas pixels (1000 = no blocker), yzw = the same for bulbs 0..2; slice 3: xyzw = bulbs 3..6
RWTexture2D<float> g_OutDepth;
RWTexture2D<float2> g_OutAge;
RWTexture2D<uint> g_OutFlag;       // one texel per 8x8 tile of the grid: stamped (g_Denoise.x) when the tile holds a partly shadowed texel; the denoiser skips the tiles that are not
RWTexture2D<uint> g_OutSettle;     // one texel per 8x8 tile: bit 0 = every pixel of the tile was converged (still camera, nothing changed), bit 1 = the tile holds a partly shadowed texel
groupshared uint  s_Dirty;
groupshared uint  s_Unsettled;
groupshared uint  s_Part;

// The history of a texel. The IN PLACE variant (MASK_INPLACE 1, a still camera only: a thread reads just its own texel) reads it through the output UAVs, so a tile that is skipped
// writes nothing at all; the other variant reads the other half of the ping pong pair.
#if MASK_INPLACE
float4 HistVis(int2 t, int s) { return g_OutVis[uint3(t, s)]; }
float  HistDepth(int2 t)      { return g_OutDepth[t]; }
float2 HistAge(int2 t)        { return g_OutAge[t]; }
#else
float4 HistVis(int2 t, int s) { return g_HistVis.Load(int4(t, s, 0)); }
float  HistDepth(int2 t)      { return g_HistDepth.Load(int3(t, 0)); }
float2 HistAge(int2 t)        { return g_HistAge.Load(int3(t, 0)); }
#endif

// TEMPORAL ACCUMULATION. A pixel is no longer solved from scratch every frame: its result is reprojected from the previous frame (same texel when the camera stood still, else the
// bilinear blend of the previous grid texels that lie on the same surface), and only a ray or two is added per frame, with a sample pattern that changes every frame (R2 sequence
// with a per pixel offset), so the average converges to what 8 rays gave. Rays are counted: the blend weight of this frame's rays is rays / min(count + rays, cap).
//   - no usable history (first frame, disocclusion, camera cut, resize): the full ray budget, exactly as before
//   - the scene changed (g_Temporal2.x: a caster moved, a light or a setting changed): the history is cut down to 2 rays' worth, so shadows follow within a frame or two
//   - this frame's rays flatly contradict a confident history (lit vs shadowed): the history is thrown away and the pixel is traced with the full budget at once
//   - a converged pixel that is fully lit or fully shadowed, in a still scene, is traced only every MASK_SKIP_PERIOD th frame (4; carried over unchanged in between; the schedule is per 8x8 tile)
#define TEMPORAL_CHANGED_CAP 3.0
#define MASK_SKIP_PERIOD 16u    // a converged, fully lit / shadowed pixel of a still scene is traced once in this many frames (was 4: a change of the scene resets everything anyway)
#ifndef MASK_PENUMBRA_PERIOD
#define MASK_PENUMBRA_PERIOD 16u // the same for a converged pixel that holds a penumbra (was 4; SPARKYEDIT_RT_PENUMBRA_PERIOD, a power of two up to 32). Still scenes only: a changed scene resets the history anyway
#endif

float2 MaskR2(float k, float2 pixel)
{
    return frac(float2(RtNoise(pixel), RtNoise(pixel.yx + 17.0)) + k * float2(0.7548776662, 0.5698402909));
}

// One shadow ray toward the sun: true = blocked (tHit = distance of the nearest solid hit). Bounded at 8 alpha candidates per ray (like RtBlockedT).
bool MaskSunRay(float3 o, float3 dir, int cutMode, out float tHit)
{
    tHit = 1e30;
    RayDesc ray;
    ray.Origin    = o;
    ray.Direction = dir;
    ray.TMin      = 0.0;
    ray.TMax      = 100000.0;
    RayQuery<RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH> q;
    q.TraceRayInline(g_SunTLAS, RAY_FLAG_NONE, 0xFF, ray);
    int candidates = 0;
    while (q.Proceed())
    {
        if (q.CandidateType() == CANDIDATE_NON_OPAQUE_TRIANGLE)
        {
            bool solid = ++candidates > 4 ? true : (cutMode == 3 ? true : (cutMode == 2 ? false : CutoutPasses(q.CandidateInstanceID(), q.CandidatePrimitiveIndex(), q.CandidateTriangleBarycentrics(), cutMode == 1 || candidates > 1)));
            if (solid)
                q.CommitNonOpaqueTriangleHit();
        }
    }
    if (q.CommittedStatus() == COMMITTED_NOTHING)
        return false;
    tHit = q.CommittedRayT();
    return true;
}

// The sun's visibility from `rays` rays of the frame's sample sequence (seq = index of the first one). Like RtTraceT otherwise.
float MaskSunTemporal(float3 wpos, float3 n, float3 l, float2 pixel, float footprint, float tanA, int rays, float seq, int cutMode, float biasScale, out float tBlock)
{
    tBlock = 1e30;
    float tMin = 1e30;
    float ndl  = saturate(dot(n, l));
    float mag  = max(abs(wpos.x), max(abs(wpos.y), abs(wpos.z)));
    float bias = max(footprint * 1.5, mag * 4e-6 + 1e-6) * biasScale * (1.0 + 2.0 * (1.0 - ndl));
    float3 o   = wpos + n * bias + (dot(n, l) < 0.05 ? l * (footprint * 2.5 * biasScale) : float3(0.0, 0.0, 0.0));
    int    count = tanA > 0.0005 ? max(rays, 1) : 1;
    float3 t   = normalize(abs(l.y) < 0.99 ? cross(l, float3(0.0, 1.0, 0.0)) : cross(l, float3(1.0, 0.0, 0.0)));
    float3 b   = cross(l, t);
    float lit = 0.0;
    [loop] for (int s = 0; s < count; ++s)
    {
        if (s == 2 && (lit < 0.5 || lit > 1.5))
        {
            tBlock = tMin;
            return lit * 0.5;
        }
        float2 u = MaskR2(seq + (float)s, pixel);
        float  r = sqrt(u.x) * tanA;
        float  a = u.y * 6.2831853;
        float3 d = normalize(l + (t * cos(a) + b * sin(a)) * r);
        float  tH;
        if (MaskSunRay(o, d, cutMode, tH))
            tMin = min(tMin, tH);
        else
            lit += 1.0;
    }
    tBlock = tMin;
    return lit / (float)count;
}

// The same for a bulb: rays to points spread over the bulb's ball, from the frame's sample sequence
float MaskBulbTemporal(float3 wpos, float3 n, float3 lp, float radius, float2 pixel, float footprint, int rays, float seq, int cutMode, float biasScale, bool cullCutouts, out float tBlock)
{
    tBlock = 1e30;
    float tMin = 1e30;
    float3 toL = lp - wpos;
    float3 lDir = toL / max(length(toL), 1e-4);
    float  ndl = saturate(dot(n, lDir));
    float  mag  = max(abs(wpos.x), max(abs(wpos.y), abs(wpos.z)));
    float  bias = max(footprint * 1.5, mag * 4e-6 + 1e-6) * biasScale * (1.0 + 2.0 * (1.0 - ndl));
    float3 o    = wpos + n * bias + (dot(n, lDir) < 0.05 ? lDir * (footprint * 2.5 * biasScale) : float3(0.0, 0.0, 0.0));
    float3 c  = lp - o;
    float  cd = length(c);
    float3 lc = c / max(cd, 1e-4);
    int    count = radius > 1e-4 ? max(rays, 1) : 1;
    float3 t     = normalize(abs(lc.y) < 0.99 ? cross(lc, float3(0.0, 1.0, 0.0)) : cross(lc, float3(1.0, 0.0, 0.0)));
    float3 b     = cross(lc, t);
    float lit = 0.0;
    [loop] for (int s = 0; s < count; ++s)
    {
        float2 u = MaskR2(seq + (float)s, pixel);
        float  r = sqrt(u.x) * radius;
        float  a = u.y * 6.2831853;
        float3 p = lp + (t * cos(a) + b * sin(a)) * r;
        float3 dv  = p - o;
        float  len = length(dv);
        if (len < 1e-4)
        {
            lit += 1.0;
            continue;
        }
        float tH;
        if (!RtBlockedT(o, dv / len, len * 0.998, cutMode, cullCutouts, tH))
            lit += 1.0;
        else
            tMin = min(tMin, tH);
    }
    tBlock = tMin;
    return lit / (float)count;
}

// Contradiction: the history is confident (almost lit or almost shadowed) and this frame's rays say the opposite.
// `strict` (a still camera and nothing changed): the only thing that can disagree with the history then is RAY NOISE, not a changed scene (a moved caster or a changed light already
// cuts the history through g_Temporal2). A penumbra pixel whose true visibility is 0.93 shows "shadowed" on 7 % of the 1 - 2 ray tests, and with the old 0.9 / 0.1 bounds every such
// test threw the history away (back to 8 rays, the tile is awake again for ~8 frames), so any tile with a wide penumbra never settled and was traced at full price every frame.
// A still scene therefore only counts a history that is flatly lit (> 0.99) or flatly shadowed (< 0.01) as confident. A moving camera keeps the old bounds (reprojection can be wrong).
bool MaskContradicts(float history, float fresh, bool strict)
{
    const float hi = strict ? 0.99 : 0.9;
    const float lo = strict ? 0.01 : 0.1;
    return (history > hi && fresh < 0.1) || (history < lo && fresh > 0.9);
}

)";

// Pass 1, the entry point (a separate string: one string literal may not be longer than ~16 KB)
inline constexpr const char* kMaskTraceMainCS = R"(
[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID, uint gi : SV_GroupIndex)
{
    uint2 gid  = uint2(id.x, id.y + (uint)g_Misc.w); // the trace pass runs in horizontal bands (see RunMaskPass): g_Misc.w is the band's first row
    uint2 tile = gid >> 3;                           // this thread group = one 8x8 tile of the grid
    const bool inb = (int)gid.x < g_Dim.z && (int)gid.y < g_Dim.w; // no early return: every thread of the group reaches the barriers
    if (gi == 0u)
    {
        s_Dirty = 0u;
        s_Unsettled = 0u;
        s_Part = 0u;
    }
    GroupMemoryBarrierWithGroupSync();
    int2  p   = min(int2(gid) * g_Misc.x, g_Dim.xy - 1);
    float d   = inb ? NearestDepth(p) : 1.0;
    bool  knownBoxDirty = false;
    bool  boxDirtyVal   = false;
#if MASK_INPLACE
    // TILE SKIP (a still camera, nothing changed): a tile whose pixels were all converged the last time it was evaluated, and whose depth is still the same, is not looked at again until
    // its turn: no normals, no history, no rays, no writes (the history IS the output). Only the denoiser's tile flag is stamped again.
    bool  lightTry = false;
    uint  settleBits = 0u;
    if (g_Temporal.x > 0.5 && g_Temporal.y < 0.5 && g_Temporal2.x < 0.5)
    {
        settleBits = g_OutSettle[tile];
        lightTry   = (settleBits & 1u) != 0u;
    }
    if (lightTry && inb)
    {
        bool dirty = g_OutDepth[gid] != d;
        // Because pad covers a 4-pixel radius around each tested point, testing 1 thread per 2x2 quad ((gi & 9u) == 0u)
        // covers the entire 8x8 tile while cutting WorldPos + DirtyPixelAffected work on settled tiles by 4x.
        if (!dirty && d < 1.0 && g_Temporal2.z > 0.5 && (gi & 9u) == 0u)
        {
            float3 Pt  = WorldPos(p, d);
            int2   po  = p.x + 1 < g_Dim.x ? p + int2(1, 0) : p - int2(1, 0);
            float  pad = 4.0 * (float)g_Misc.x * length(WorldPos(po, d) - Pt);
            boxDirtyVal   = DirtyPixelAffected(Pt, pad);
            knownBoxDirty = true;
            dirty         = boxDirtyVal;
        }
        if (dirty)
            InterlockedOr(s_Dirty, 1u);
    }
    GroupMemoryBarrierWithGroupSync();
    if (lightTry && s_Dirty == 0u)
    {
        if (gi == 0u && (settleBits & 2u) != 0u)
            InterlockedMax(g_OutFlag[tile], g_Denoise.x);
        return;
    }
#endif
    bool  settledPx = true; // this pixel needs nothing more from the rays (see g_OutSettle)
    float vis = 1.0;
    float penumbraPx = 1000.0; // physical width of the sun's penumbra here, in canvas pixels (see the contact hardening in kMaskUpCS)
    float bv[7] = {1.0, 1.0, 1.0, 1.0, 1.0, 1.0, 1.0};
    float bp[7] = {1000.0, 1000.0, 1000.0, 1000.0, 1000.0, 1000.0, 1000.0}; // the same for the bulbs
    float2 cnt = float2(0.0, 0.0); // rays accumulated: x = sun, y = bulbs
    if (inb && d < 1.0 && (g_Trace.x > 0.5 || g_BulbInfo.w > 0.5))
    {
        settledPx = false;
        float3 P = WorldPos(p, d);

        // The surface's normal from the depth of the neighbours (the side with the smaller depth step on each axis, so a silhouette does not bend it), turned toward the viewer
        // like the receiver does for a two sided surface. Its pixel footprint (world size of one canvas pixel) sizes the ray's offset off the surface.
        int2   ox = int2(1, 0), oy = int2(0, 1);
        float  dR = NearestDepth(p + ox), dL = NearestDepth(p - ox), dD = NearestDepth(p + oy), dU = NearestDepth(p - oy);
        float  ddR = abs(dR - d), ddL = abs(d - dL), ddD = abs(dD - d), ddU = abs(d - dU);
        float3 exR = WorldPos(p + ox, dR) - P, exL = P - WorldPos(p - ox, dL);
        float3 eyD = WorldPos(p + oy, dD) - P, eyU = P - WorldPos(p - oy, dU);
        float3 ex  = ddR < ddL ? exR : exL;
        float3 ey  = ddD < ddU ? eyD : eyU;
        float3 V   = g_Eye.w > 0.5 ? normalize(g_Eye.xyz - P) : float3(0.0, 0.0, 1.0);
        float3 n   = cross(ey, ex);
        float  nl  = length(n);
        n = nl > 1e-20 ? n / nl : V;
        if (dot(n, V) < 0.0)
            n = -n;
        float baseFp = max(length(ex), length(ey));
        // At a 90-degree crease between a sun-facing horizontal face and a back-facing vertical face, the vertical face is often more parallel to the screen (smaller |dz|),
        // which would assign the back-facing normal to the crease pixel. If the other side of the crease is continuous (not a silhouette jump) and faces the sun, prefer it.
        if (g_Trace.x > 0.5 && dot(n, g_Sun.xyz) <= 0.05)
        {
            float3 eyAlt = ddD < ddU ? eyU : eyD;
            if (length(eyAlt) <= 6.0 * baseFp)
            {
                float3 nA  = cross(eyAlt, ex);
                float  nlA = length(nA);
                if (nlA > 1e-20)
                {
                    nA /= nlA;
                    if (dot(nA, V) < 0.0) nA = -nA;
                    if (dot(nA, g_Sun.xyz) > dot(n, g_Sun.xyz)) { n = nA; ey = eyAlt; }
                }
            }
            float3 exAlt = ddR < ddL ? exL : exR;
            if (length(exAlt) <= 6.0 * baseFp)
            {
                float3 nA  = cross(ey, exAlt);
                float  nlA = length(nA);
                if (nlA > 1e-20)
                {
                    nA /= nlA;
                    if (dot(nA, V) < 0.0) nA = -nA;
                    if (dot(nA, g_Sun.xyz) > dot(n, g_Sun.xyz)) { n = nA; ex = exAlt; }
                }
            }
        }
        float footprint = max(length(ex), length(ey));
        float gStep     = max(min(ddR, ddL), min(ddD, ddU)); // how fast the depth changes per canvas pixel here (tolerance of the history test)

        // ---- which channels are traced here (always trace regardless of depth-normal sign so MSAA / upsampled crease edges never inherit an untraced vis = 1.0)
        bool sunOn = g_Trace.x > 0.5;
        bool bOn[7] = {false, false, false, false, false, false, false};
        bool bAny   = false;
        [loop] for (int bj = 0; bj < (int)g_BulbInfo.w && bj < 7; ++bj)
        {
            float3 toB   = g_Bulb[bj].xyz - P;
            float  distB = length(toB);
            bOn[bj] = distB < g_Bulb[bj].w;
            bAny    = bAny || bOn[bj];
        }

        // ---- the history of this surface point
        bool   have = false;
        float  wUsed = 1.0; // how much of the reprojected history was usable (1 = all 4 texels, or the same texel)
        float4 hA = float4(1.0, 1.0, 1.0, 1.0), hB = float4(1.0, 1.0, 1.0, 1.0);
        float4 hPA = float4(1000.0, 1000.0, 1000.0, 1000.0), hPB = float4(1000.0, 1000.0, 1000.0, 1000.0);
        float2 hC = float2(0.0, 0.0);
        if (g_Temporal.x > 0.5)
        {
            if (g_Temporal.y < 0.5)
            {
                // the camera stood still: the same texel, if the same surface is still there
                int2  hh = int2(gid);
                float dh = HistDepth(hh);
                if (abs(dh - d) <= 4e-6 + 0.5 * gStep)
                {
                    hA  = HistVis(hh, 0);
                    hB  = HistVis(hh, 1);
                    hPA = HistVis(hh, 2);
                    hPB = HistVis(hh, 3);
                    hC  = HistAge(hh);
                    have = true;
                }
            }
            else
            {
                // the camera moved: where was this point in the previous frame? Blend the 4 surrounding texels that lie on its surface.
                float4 pc = mul(float4(P, 1.0), g_PrevVP);
                if (pc.w > 1e-6)
                {
                    float2 ndc = pc.xy / pc.w;
                    float  ez  = pc.z / pc.w;
                    float2 u   = float2((ndc.x * 0.5 + 0.5) * (float)g_Dim.x, (0.5 - ndc.y * 0.5) * (float)g_Dim.y);
                    u = (u - 0.5) / (float)g_Misc.x;
                    int2   i0  = int2(floor(u));
                    float2 f   = u - float2(i0);
                    float  tol = 1.5 * (float)g_Misc.x * gStep + 1e-5;
                    float  wsum = 0.0;
                    float4 sA = float4(0.0, 0.0, 0.0, 0.0), sB = sA, sPA = sA, sPB = sA;
                    float2 sC = float2(0.0, 0.0);
                    [unroll] for (int j = 0; j < 2; ++j)
                    {
                        [unroll] for (int i = 0; i < 2; ++i)
                        {
                            int2 tt = i0 + int2(i, j);
                            if (tt.x < 0 || tt.y < 0 || tt.x >= g_Dim.z || tt.y >= g_Dim.w)
                                continue;
                            float wb = (i == 0 ? 1.0 - f.x : f.x) * (j == 0 ? 1.0 - f.y : f.y);
                            float w  = wb * saturate(1.0 - abs(HistDepth(tt) - ez) / tol);
                            if (w <= 0.0)
                                continue;
                            sA  += w * HistVis(tt, 0);
                            sB  += w * HistVis(tt, 1);
                            sPA += w * HistVis(tt, 2);
                            sPB += w * HistVis(tt, 3);
                            sC  += w * HistAge(tt);
                            wsum += w;
                        }
                    }
                    if (wsum > 0.3)
                    {
                        wUsed = wsum;
                        hA = sA / wsum; hB = sB / wsum; hPA = sPA / wsum; hPB = sPB / wsum; hC = sC / wsum;
                        have = true;
                    }
                }
            }
        }
        float hv[7] = {hA.y, hA.z, hA.w, hB.x, hB.y, hB.z, hB.w};
        float hp[7] = {hPA.y, hPA.z, hPA.w, hPB.x, hPB.y, hPB.z, hPB.w};

        // changed: everywhere (a light / setting / unboxable caster change), or per-light when a moved caster's box lies on that light's ray
        const bool  globalChanged = g_Temporal2.x > 0.5;
        const bool  hasBoxes      = have && !globalChanged && g_Temporal2.z > 0.5;
        const float boxPad        = 1.5 * footprint;
        const bool  sunChanged    = globalChanged || (hasBoxes && sunOn && DirtyRayCrosses(P, g_Sun.xyz, 1e7, g_Sun.w, boxPad));
        bool        bChanged[7]   = {false, false, false, false, false, false, false};
        bool        anyBulbChanged = globalChanged && bAny;
        if (hasBoxes && bAny)
        {
            [loop] for (int bj = 0; bj < (int)g_BulbInfo.w && bj < 7; ++bj)
            {
                if (!bOn[bj])
                    continue;
                float3 toB   = g_Bulb[bj].xyz - P;
                float  distB = length(toB);
                float  dd    = max(distB, 1e-4);
                if (DirtyRayCrosses(P, toB / dd, distB, g_BulbInfo.x * g_Bulb[bj].w / dd, boxPad))
                {
                    bChanged[bj]   = true;
                    anyBulbChanged = true;
                }
            }
        }
        const bool  changed = sunChanged || anyBulbChanged;
        const float capR    = max(g_Temporal.w, 1.0);
        const float nomS    = max(g_Trace.x, 1.0);
        const int   nomB    = max((int)g_BulbInfo.y, 1);
        if (have && sunChanged)
        {
            hC.x = min(hC.x, TEMPORAL_CHANGED_CAP);
        }
        if (have && anyBulbChanged)
        {
            hC.y = min(hC.y, TEMPORAL_CHANGED_CAP);
        }

        // A converged pixel of a still scene is not traced every frame: a fully lit / shadowed one once in MASK_SKIP_PERIOD frames, one with a penumbra once in MASK_PENUMBRA_PERIOD
        // (it used to be traced every frame for ever). A moving camera may skip the fully lit / shadowed pixels whose whole reprojection footprint was usable (g_Temporal2.y):
        // resampling equal values changes nothing, so that is exact.
        bool skip = false;
        const bool stillCam = g_Temporal.y < 0.5;
        if (have && !changed && (stillCam || (g_Temporal2.y > 0.5 && wUsed >= 0.99)))
        {
            float4 partA = step(0.02, hA) * step(hA, 0.98);
            float4 partB = step(0.02, hB) * step(hB, 0.98);
            bool   sure  = dot(partA, float4(1.0, 1.0, 1.0, 1.0)) + dot(partB, float4(1.0, 1.0, 1.0, 1.0)) < 0.5;
            float  needR = sure ? min(capR, 4.0) : (g_Temporal2.z > 0.5 ? min(capR, 6.0) : capR);
            bool   done  = (!sunOn || hC.x >= needR - 0.5) && (!bAny || hC.y >= needR - 0.5);
            // The turn comes from the 8x8 TILE (= this thread group, whole waves), not from the pixel: the same share of pixels is skipped, but a wave whose pixels are all converged
            // skips together and never enters the ray traversal. A per pixel pattern left about a quarter of the lanes of every wave tracing, so the waves still paid for it.
            uint   period = sure ? MASK_SKIP_PERIOD : MASK_PENUMBRA_PERIOD;
            uint   turn   = (tile.x * 3u + tile.y * 5u) % period;
            // When the camera is still and nothing changed at this pixel, once accumulated to needR it stays locked (zero temporal boiling / TV static).
            skip      = done && (stillCam || (sure && (((uint)g_Temporal.z % period) != turn)));
            settledPx = done && stillCam;
        }

        if (skip)
        {
            vis        = hA.x;
            penumbraPx = hPA.x;
            [unroll] for (int k = 0; k < 7; ++k)
            {
                bv[k] = hv[k];
                bp[k] = hp[k];
            }
            cnt = hC;
        }
        else
        {
)";

// the rest of the trace pass's entry point (a second string for the same reason: the first part ends in the middle of main)
inline constexpr const char* kMaskTraceMain2CS = R"(
            // ---- the sun
            if (sunOn)
            {
                float tB = 1e30;
                if (have && !sunChanged && hC.x >= 4.0 && (hA.x <= 0.02 || hA.x >= 0.98))
                {
                    // Only a bulb was dirty on this pixel; the sun ray does not cross any dirty box and is already converged
                    vis        = hA.x;
                    penumbraPx = hPA.x;
                    cnt.x      = hC.x;
                }
                else if (have)
                {
                    int   rs  = (g_Trace.x >= 8.0 && (sunChanged || (hA.x > 0.02 && hA.x < 0.98))) ? 2 : 1;
                    // Use temporally locked per-pixel sample indices (0 when dirty, floor(hC.x) while accumulating) instead of the free-running frame counter g_Temporal.z
                    // so ray directions do not jitter from frame to frame and cause TV-static boiling.
                    float seq = (sunChanged && stillCam) ? 0.0 : floor(hC.x);
                    float vn  = MaskSunTemporal(P, n, g_Sun.xyz, float2(p) + 0.5, footprint, g_Sun.w, rs, seq, (int)g_Trace.z, g_Trace.w, tB);
                    bool  contradict = !sunChanged && !stillCam && MaskContradicts(hA.x, vn, false);
                    float baseC = contradict ? max(min(hC.x, 2.0), 1.0) : max(hC.x, 1.0);
                    float nc = min(baseC + (float)rs, capR);
                    float a  = (float)rs / nc;
                    vis   = lerp(hA.x, vn, a);
                    cnt.x = nc;
                    if (contradict)
                        settledPx = false;
                    float pn = 1000.0;
                    if (tB < 1e29)
                    {
                        float ndlS = max(saturate(dot(n, g_Sun.xyz)), 0.15);
                        pn = min(2.0 * g_Sun.w * tB / ndlS / max(footprint, 1e-9), 1000.0);
                    }
                    penumbraPx = pn < 999.0 ? ((sunChanged || contradict || hPA.x >= 999.0) ? pn : lerp(hPA.x, pn, a)) : (vis >= 0.98 ? 1000.0 : hPA.x);
                }
                else if (g_Temporal.x > 0.5)
                {
                    // Disoccluded / first-frame pixel during temporal accumulation: up to 4 rays with fixed sequence index 0
                    int rs = min((int)g_Trace.x, 4);
                    vis   = MaskSunTemporal(P, n, g_Sun.xyz, float2(p) + 0.5, footprint, g_Sun.w, rs, 0.0, (int)g_Trace.z, g_Trace.w, tB);
                    cnt.x = (float)min(rs, 2);
                    settledPx = false;
                    if (tB < 1e29)
                    {
                        float ndlS = max(saturate(dot(n, g_Sun.xyz)), 0.15);
                        penumbraPx = min(2.0 * g_Sun.w * tB / ndlS / max(footprint, 1e-9), 1000.0);
                    }
                }
                else
                {
                    vis   = RtTraceT(P, n, g_Sun.xyz, float2(p) + 0.5, footprint, g_Sun.w, (int)g_Trace.x, g_Trace.y > 0.5, (int)g_Trace.z, g_Trace.w, tB);
                    cnt.x = nomS;
                    settledPx = false; // traced from scratch: it has fewer rays than the cap again (settledPx was decided before the trace and would let the tile be skipped with this pixel half done)
                    if (tB < 1e29)
                    {
                        // The sun is a cone: the penumbra is as wide as the cone is at the blocker's distance, stretched along the surface when the sun is low
                        float ndlS = max(saturate(dot(n, g_Sun.xyz)), 0.15);
                        penumbraPx = min(2.0 * g_Sun.w * tB / ndlS / max(footprint, 1e-9), 1000.0);
                    }
                }
            }

            // ---- the ray traced bulbs (up to 7): one ray (or a few) per visible pixel of the grid. Leaves / grass cast only when g_BulbInfo.z is 0 (bounded: at most 4 alpha candidates per ray).
            if (bAny)
            {
                float bn[7]  = {1.0, 1.0, 1.0, 1.0, 1.0, 1.0, 1.0};
                float bpn[7] = {1000.0, 1000.0, 1000.0, 1000.0, 1000.0, 1000.0, 1000.0};
                int   rb     = 1;
                if (have && !anyBulbChanged && hC.y >= 4.0)
                {
                    // Only the sun was dirty on this pixel; the bulb rays do not cross any dirty box
                    [unroll] for (int bk = 0; bk < 7; ++bk)
                    {
                        bv[bk] = hv[bk];
                        bp[bk] = hp[bk];
                    }
                    cnt.y = hC.y;
                }
                else if (have)
                {
                    bool contradict = false;
                    [loop] for (int bi = 0; bi < (int)g_BulbInfo.w && bi < 7; ++bi)
                    {
                        if (!bOn[bi])
                            continue;
                        if (hasBoxes && !bChanged[bi] && hC.y >= 4.0 && (hv[bi] <= 0.02 || hv[bi] >= 0.98))
                        {
                            bn[bi]  = hv[bi];
                            bpn[bi] = hp[bi];
                            continue;
                        }
                        float3 toB   = g_Bulb[bi].xyz - P;
                        float  distB = length(toB);
                        float  ballR = g_BulbInfo.x * g_Bulb[bi].w;
                        float  tB;
                        float  bSeq = (bChanged[bi] && stillCam) ? 0.0 : floor(hC.y);
                        bn[bi] = MaskBulbTemporal(P, n, g_Bulb[bi].xyz, ballR, float2(p) + 0.5, footprint, rb, bSeq, 1, g_Trace.w, g_BulbInfo.z > 0.5, tB);
                        if (tB < 1e29)
                        {
                            // The bulb is a ball: the penumbra is as wide as the ball is, seen from the blocker, carried to the receiver (similar triangles), stretched along a slanted surface
                            float ndlB = max(saturate(dot(n, toB / max(distB, 1e-4))), 0.15);
                            bpn[bi] = min(2.0 * ballR * tB / max(distB - tB, 1e-3 * distB) / ndlB / max(footprint, 1e-9), 1000.0);
                        }
                        contradict = contradict || (!anyBulbChanged && !stillCam && MaskContradicts(hv[bi], bn[bi], false));
                    }
                    float baseC = contradict ? max(min(hC.y, 2.0), 1.0) : max(hC.y, 1.0);
                    float nc = min(baseC + (float)rb, capR);
                    float a  = (float)rb / nc;
                    [unroll] for (int bk = 0; bk < 7; ++bk)
                    {
                        if (!bOn[bk])
                            continue;
                        bv[bk] = lerp(hv[bk], bn[bk], a);
                        bp[bk] = bpn[bk] < 999.0 ? ((bChanged[bk] || contradict || hp[bk] >= 999.0) ? bpn[bk] : lerp(hp[bk], bpn[bk], a)) : (bv[bk] >= 0.98 ? 1000.0 : hp[bk]);
                    }
                    cnt.y = nc;
                    if (contradict)
                        settledPx = false;
                }
                else if (g_Temporal.x > 0.5)
                {
                    [loop] for (int bi = 0; bi < (int)g_BulbInfo.w && bi < 7; ++bi)
                    {
                        if (!bOn[bi])
                            continue;
                        float3 toB   = g_Bulb[bi].xyz - P;
                        float  distB = length(toB);
                        float  ballR = g_BulbInfo.x * g_Bulb[bi].w;
                        float  tB;
                        bv[bi] = MaskBulbTemporal(P, n, g_Bulb[bi].xyz, ballR, float2(p) + 0.5, footprint, 1, 0.0, 1, g_Trace.w, g_BulbInfo.z > 0.5, tB);
                        if (tB < 1e29)
                        {
                            float ndlB = max(saturate(dot(n, toB / max(distB, 1e-4))), 0.15);
                            bp[bi] = min(2.0 * ballR * tB / max(distB - tB, 1e-3 * distB) / ndlB / max(footprint, 1e-9), 1000.0);
                        }
                    }
                    cnt.y = 1.0;
                    settledPx = false;
                }
                else
                {
                    [loop] for (int bi = 0; bi < (int)g_BulbInfo.w && bi < 7; ++bi)
                    {
                        if (!bOn[bi])
                            continue;
                        float3 toB   = g_Bulb[bi].xyz - P;
                        float  distB = length(toB);
                        float  ballR = g_BulbInfo.x * g_Bulb[bi].w;
                        float  tB;
                        int    bCutMode = g_Trace.z < -0.5 ? -1 : 1;
                        bv[bi] = RtTraceBulbT(P, n, g_Bulb[bi].xyz, ballR, float2(p) + 0.5, footprint, nomB, false, bCutMode, g_Trace.w, g_BulbInfo.z > 0.5, tB);
                        if (tB < 1e29)
                        {
                            float ndlB = max(saturate(dot(n, toB / max(distB, 1e-4))), 0.15);
                            bp[bi] = min(2.0 * ballR * tB / max(distB - tB, 1e-3 * distB) / ndlB / max(footprint, 1e-9), 1000.0);
                        }
                    }
                    cnt.y = (float)nomB;
                    settledPx = false; // see the sun above
                }
            }
        }
    }
    if (inb)
    {
        g_OutVis[uint3(gid, 0)] = float4(vis, bv[0], bv[1], bv[2]);
        g_OutVis[uint3(gid, 1)] = float4(bv[3], bv[4], bv[5], bv[6]);
        g_OutVis[uint3(gid, 2)] = float4(penumbraPx, bp[0], bp[1], bp[2]);
        g_OutVis[uint3(gid, 3)] = float4(bp[3], bp[4], bp[5], bp[6]);
        g_OutDepth[gid] = d;
        g_OutAge[gid]   = cnt;
    }
    // tile flag for the denoiser: a traced channel with a value strictly between 0.02 and 0.98 (or a tile containing both lit > 0.02 and shadowed < 0.98 texels) means there is a penumbra to smooth here
    bool part = g_Trace.x > 0.5 && vis > 0.02 && vis < 0.98;
    uint mixBits = (inb && d < 1.0 && g_Trace.x > 0.5) ? ((vis < 0.98 ? 1u : 0u) | (vis > 0.02 ? 2u : 0u)) : 0u;
    [unroll] for (int fb = 0; fb < 7; ++fb)
    {
        if (fb < (int)g_BulbInfo.w)
        {
            part = part || (bv[fb] > 0.02 && bv[fb] < 0.98);
            if (inb && d < 1.0)
                mixBits |= (bv[fb] < 0.98 ? 4u : 0u) | (bv[fb] > 0.02 ? 8u : 0u);
        }
    }
    part = part && inb;
    if (inb && !settledPx)
        InterlockedOr(s_Unsettled, 1u);
    if (part || mixBits != 0u)
        InterlockedOr(s_Part, (part ? 16u : 0u) | mixBits);
    GroupMemoryBarrierWithGroupSync();
    const bool tileHasPenumbra = (s_Part & 16u) != 0u || (s_Part & 3u) == 3u || (s_Part & 12u) == 12u;
    if (gi == 0u && tileHasPenumbra)
        InterlockedMax(g_OutFlag[tile], g_Denoise.x);
    if (gi == 0u && g_Denoise.w != 0u)
        g_OutSettle[tile] = (s_Unsettled == 0u ? 1u : 0u) | (tileHasPenumbra ? 2u : 0u);
}
)";

// Pass 2: the canvas sized mask. A pixel on the grid takes its texel as it is; the others blend the (up to 4) surrounding texels, each weighted by the bilinear weight
// and by how close its depth is to the pixel's, relative to how fast the depth changes there (so a texel of another object across an edge gets no say).
inline constexpr const char* kMaskUpCS = R"(
Texture2DArray<float4> g_HalfVis; // the trace pass' output: slices 2 and 3 hold the penumbra widths (the values themselves are read from g_HalfDen)
Texture2DArray<float4> g_HalfDen; // the same values after the denoiser (kMaskBlurCS): slice 0 = sun + bulbs 0..2, slice 1 = bulbs 3..6
Texture2D<float>   g_HalfDepth;
RWTexture2DArray<float4> g_OutMask;

[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    if ((int)id.x >= g_Dim.x || (int)id.y >= g_Dim.y)
        return;
    int2 p    = int2(id.xy);
    int  s    = g_Misc.x;
    int2 h0   = p / s;
    int2 r    = p - h0 * s;
    int2 hmax = g_Dim.zw - 1;
    if (r.x == 0 && r.y == 0)
    {
        int2 hh = min(h0, hmax);
        g_OutMask[uint3(id.xy, 0)] = g_HalfDen.Load(int4(hh, 0, 0));
        g_OutMask[uint3(id.xy, 1)] = g_HalfDen.Load(int4(hh, 1, 0));
        return;
    }

    float d0 = NearestDepth(p);
    if (d0 >= 1.0)
    {
        g_OutMask[uint3(id.xy, 0)] = float4(1.0, 1.0, 1.0, 1.0);
        g_OutMask[uint3(id.xy, 1)] = float4(1.0, 1.0, 1.0, 1.0);
        return;
    }
    // How fast the depth changes here (the smaller step of each axis, so an edge does not widen the tolerance), times the distance to the farthest texel used
    float dR = NearestDepth(p + int2(1, 0)), dL = NearestDepth(p - int2(1, 0)), dD = NearestDepth(p + int2(0, 1)), dU = NearestDepth(p - int2(0, 1));
    float g   = max(min(abs(dR - d0), abs(d0 - dL)), min(abs(dD - d0), abs(d0 - dU)));
    float tol = 1.5 * (float)s * g + 2e-6;

    float2 f    = float2(r) / (float)s;
    float4 sumA = float4(0.0, 0.0, 0.0, 0.0), sumB = float4(0.0, 0.0, 0.0, 0.0);
    float  wsum = 0.0;
    float  best = 1e30;
    float4 bestA = float4(1.0, 1.0, 1.0, 1.0), bestB = float4(1.0, 1.0, 1.0, 1.0);
    float  sunMin = 1.0, sunMax = 0.0; // the sun's visibility over the texels that really take part (contact hardening, below)
    float  penMin = 1000.0;            // the narrowest penumbra (canvas pixels) among them
    // the same for every channel (the sun and the bulbs): A = slice 0 (sun, bulbs 0..2), B = slice 1 (bulbs 3..6)
    float4 minA = float4(1.0, 1.0, 1.0, 1.0), maxA = float4(0.0, 0.0, 0.0, 0.0), penA = float4(1000.0, 1000.0, 1000.0, 1000.0);
    float4 minB = float4(1.0, 1.0, 1.0, 1.0), maxB = float4(0.0, 0.0, 0.0, 0.0), penB = float4(1000.0, 1000.0, 1000.0, 1000.0);
    [unroll] for (int j = 0; j < 2; ++j)
    {
        [unroll] for (int i = 0; i < 2; ++i)
        {
            float wb = (i == 0 ? 1.0 - f.x : f.x) * (j == 0 ? 1.0 - f.y : f.y);
            if (wb <= 0.0)
                continue;
            int2  h  = min(h0 + int2(i, j), hmax);
            float dz = abs(g_HalfDepth.Load(int3(h, 0)) - d0);
            float4 vA = g_HalfDen.Load(int4(h, 0, 0));
            float4 vB = g_HalfDen.Load(int4(h, 1, 0));
            float w  = wb * saturate(1.0 - dz / tol);
            sumA += w * vA;
            sumB += w * vB;
            wsum += w;
            if (w > 0.02)
            {
                sunMin = min(sunMin, vA.x);
                sunMax = max(sunMax, vA.x);
                penMin = min(penMin, g_HalfVis.Load(int4(h, 2, 0)).x);
                minA = min(minA, vA); maxA = max(maxA, vA); penA = min(penA, g_HalfVis.Load(int4(h, 2, 0)));
                minB = min(minB, vB); maxB = max(maxB, vB); penB = min(penB, g_HalfVis.Load(int4(h, 3, 0)));
            }
            if (dz < best)
            {
                best  = dz;
                bestA = vA;
                bestB = vB;
            }
        }
    }
    // no texel fits: the one that is nearest in depth
    float4 outA = wsum > 1e-4 ? sumA / wsum : bestA;
    float4 outB = wsum > 1e-4 ? sumB / wsum : bestB;

    // CONTACT HARDENING of the sun. A real shadow is razor sharp where it touches its caster and only softens with the distance from it: the sun is a cone, so the penumbra is
    // as wide as the cone at the blocker's distance. The trace pass measured exactly that (slice 2: the penumbra's width in canvas pixels, from the nearest blocker's distance).
    // This pass blends the grid texels linearly, which smears every edge over one grid step (g_Misc.x pixels), so a sharp contact shadow looked as blurry as a distant one.
    // Where the texels around this pixel disagree (an edge passes between them) the blend is a ramp g_Misc.x pixels wide; the true ramp is penMin pixels wide, so it is made
    // steeper by the ratio, around its middle. A penumbra that is as wide as the grid or wider (the ratio is 1) is left exactly as it was, so soft shadows stay soft.
    if (g_Misc.y != 0 && wsum > 1e-4 && sunMax - sunMin > 0.25)
    {
        float k = clamp((float)s / max(penMin, 1.0), 1.0, 8.0);
        outA.x  = saturate((outA.x - 0.5) * k + 0.5);
    }
    // The same for the bulbs (g_Misc.z): every bulb's channel is steepened to the width of ITS penumbra
    if (g_Misc.z != 0 && wsum > 1e-4)
    {
        float4 kA = clamp((float)s / max(penA, 1.0), 1.0, 8.0);
        float4 kB = clamp((float)s / max(penB, 1.0), 1.0, 8.0);
        float4 sA = saturate((outA - 0.5) * kA + 0.5);
        float4 sB = saturate((outB - 0.5) * kB + 0.5);
        outA.yzw = lerp(outA.yzw, sA.yzw, step(0.25, maxA.yzw - minA.yzw)); // only where an edge passes between the texels
        outB     = lerp(outB, sB, step(0.25, maxB - minB));
    }

    g_OutMask[uint3(id.xy, 0)] = outA;
    g_OutMask[uint3(id.xy, 1)] = outB;
}
)";

// Pass 1b: the denoiser (two separable passes over the reduced grid: BLUR_DIR 0 = along x, 1 = along y). The rays of the trace pass are few and every pixel rotates its sample
// pattern, so a penumbra comes out as grain. This is the filter of NVIDIA's ray traced shadow denoiser (Shadow denoising in ray-tracing applications, US 10,740,954; the idea
// behind NRD / SIGMA): the width of the filter is the width of the penumbra the trace pass measured from the blocker's distance (g_Pen, canvas pixels), scaled down by the
// square root of the number of rays (more rays = less noise = less blur), the kernel is a Gaussian, the two directions run as separate passes, and a neighbour only counts when it
// lies on the same surface (depth predicted from the slope, so a floor at an angle is accepted and the edge of an object is not). A texel never borrows from a neighbour whose
// own penumbra is narrower than the distance between them, and never lends to one: that keeps a contact shadow razor sharp next to a soft one.
inline constexpr const char* kMaskBlurCS = R"(
Texture2DArray<float4> g_Src;      // what to blur: slice 0 = sun + bulbs 0..2, slice 1 = bulbs 3..6
Texture2DArray<float4> g_Pen;      // the trace pass' output: slice 2 = penumbra width (canvas pixels) of the sun, bulbs 0..2; slice 3 = bulbs 3..6
Texture2D<float>       g_HalfDepth;
Texture2D<float2>      g_Age;      // rays accumulated per texel (x: sun, y: bulbs)
RWTexture2DArray<float4> g_Out;

#ifndef BLUR_DIR
#define BLUR_DIR 0
#endif
// BLUR_FAST 1: only the channels that are traced this frame are filtered (see ActiveChannels). BLUR_FAST 0 is the filter as it was. (SPARKYEDIT_RT_DENOISE_FAST)
#ifndef BLUR_FAST
#define BLUR_FAST 0
#endif
// BLUR_GSM 1 (needs BLUR_FAST 1): the taps read depth, penumbra and source values from groupshared memory filled once per thread group. (SPARKYEDIT_RT_DENOISE_GSM)
#ifndef BLUR_GSM
#define BLUR_GSM 0
#endif
#define BLUR_SIGMA_MAX 6.0   // widest Gaussian, in grid texels (its taps reach 2.5 sigma)
#define BLUR_TAPS 15

// sigma in grid texels per channel (x: the sun, yzw: the bulbs) from the penumbra width in canvas pixels
// rays: the rays this texel has accumulated per channel, never more than the nominal count (an accumulated texel is as clean as the nominal rays made it, so it is blurred exactly as before;
// a texel that is still young has fewer rays and is blurred wider)
float4 BlurSigma(float4 pen, float4 rays)
{
    float  s    = (float)g_Misc.x;
    return clamp(0.3 * pen / s / sqrt(rays), 0.0, BLUR_SIGMA_MAX);
}

// Which channels the trace pass really traced this frame: the sun (g_Trace.x > 0) and the first g_BulbInfo.w bulbs. The trace pass leaves every other channel at "no blocker found"
// (penumbra 1000 canvas pixels), which BlurSigma turns into the widest Gaussian: with those channels in the filter, sMax was always 6 (so the sMax < 0.5 early out below could never fire,
// and every pixel in a penumbra got the full tap radius), and the unused channels cost loads and exp() calls for values nobody reads. Nothing reads a channel that is not traced (the
// receivers read the sun only when it is traced, a bulb only by its slot), so they are left out: sigma 0 = no filtering, the value is passed through.
// With BLUR_FAST 0 every channel counts, as before.
void ActiveChannels(out float4 actA, out float4 actB, out bool useB)
{
#if BLUR_FAST
    int nb = clamp((int)g_BulbInfo.w, 0, 7);
    actA = float4(g_Trace.x > 0.5 ? 1.0 : 0.0, nb > 0 ? 1.0 : 0.0, nb > 1 ? 1.0 : 0.0, nb > 2 ? 1.0 : 0.0);
    actB = float4(nb > 3 ? 1.0 : 0.0, nb > 4 ? 1.0 : 0.0, nb > 5 ? 1.0 : 0.0, nb > 6 ? 1.0 : 0.0);
    useB = nb > 3; // the whole second slice (bulbs 3..6) is skipped when fewer than 4 bulbs are traced
#else
    actA = float4(1.0, 1.0, 1.0, 1.0);
    actB = float4(1.0, 1.0, 1.0, 1.0);
    useB = true;
#endif
}

float MaxOf(float4 a, float4 b)
{
    return max(max(max(a.x, a.y), max(a.z, a.w)), max(max(b.x, b.y), max(b.z, b.w)));
}

#if BLUR_GSM == 0
[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    if ((int)id.x >= g_Dim.z || (int)id.y >= g_Dim.w)
        return;
    int2   h    = int2(id.xy);
    int2   hmax = g_Dim.zw - 1;
    int2   dir  = BLUR_DIR == 0 ? int2(1, 0) : int2(0, 1);
    float4 actA, actB;
    bool   useB;
    ActiveChannels(actA, actB, useB);
    float4 cA   = g_Src.Load(int4(h, 0, 0));
    float4 cB   = useB ? g_Src.Load(int4(h, 1, 0)) : float4(1.0, 1.0, 1.0, 1.0); // slice 1 is not read by anyone when useB is false: a defined value is stored
    float  dc   = g_HalfDepth.Load(int3(h, 0));
    float2 ag   = g_Age.Load(int3(h, 0));
    float  nomS = max(g_Trace.x, 1.0), nomB = max(g_BulbInfo.y, 1.0);
    float  rS   = clamp(ag.x, 1.0, nomS), rB = clamp(ag.y, 1.0, nomB);
    float4 rays = float4(rS, rB, rB, rB);
    float4 sgA  = BlurSigma(g_Pen.Load(int4(h, 2, 0)), rays) * actA;
    float4 sgB  = useB ? BlurSigma(g_Pen.Load(int4(h, 3, 0)), rays) * actB : float4(0.0, 0.0, 0.0, 0.0);
    float  sMax = MaxOf(sgA, sgB);
    if (dc >= 1.0 || sMax < 0.5)
    {
        g_Out[uint3(id.xy, 0)] = cA;
        g_Out[uint3(id.xy, 1)] = cB;
        return;
    }
    // Most of the picture is fully lit or fully shadowed: four probes along the filter direction tell whether anything differs near this texel at all. If not there is nothing to
    // smooth (a Gaussian of equal values is the same value) and the 30 taps below are skipped. A penumbra narrower than the probe spacing has a narrow sigma anyway.
    float4 uA = float4(0.0, 0.0, 0.0, 0.0), uB = float4(0.0, 0.0, 0.0, 0.0);
    [unroll] for (int q = 0; q < 4; ++q)
    {
        int  off = q == 0 ? -5 : (q == 1 ? -2 : (q == 2 ? 2 : 5));
        int2 hp  = clamp(h + dir * off, int2(0, 0), hmax);
        uA = max(uA, abs(g_Src.Load(int4(hp, 0, 0)) - cA));
        if (useB)
            uB = max(uB, abs(g_Src.Load(int4(hp, 1, 0)) - cB));
    }
    if (MaxOf(uA * actA, uB * actB) < 0.01)
    {
        g_Out[uint3(id.xy, 0)] = cA;
        g_Out[uint3(id.xy, 1)] = cB;
        return;
    }
    // the slope of the depth along the filter direction (the smaller of the two one sided steps, so the edge of an object does not widen the tolerance)
    float dP = g_HalfDepth.Load(int3(clamp(h + dir, int2(0, 0), hmax), 0));
    float dM = g_HalfDepth.Load(int3(clamp(h - dir, int2(0, 0), hmax), 0));
    float gP = dP - dc, gM = dc - dM;
    float gd = abs(gP) < abs(gM) ? gP : gM;

    float4 accA = cA, accB = cB, wA = float4(1.0, 1.0, 1.0, 1.0), wB = float4(1.0, 1.0, 1.0, 1.0); // the texel itself, weight 1
    [loop] for (int k = -BLUR_TAPS; k <= BLUR_TAPS; ++k)
    {
        if (k == 0)
            continue;
        float fk = abs((float)k);
        if (fk > 2.5 * sMax)
            continue;
        int2 h2 = h + dir * k;
        if (h2.x < 0 || h2.y < 0 || h2.x > hmax.x || h2.y > hmax.y)
            continue;
        float d2   = g_HalfDepth.Load(int3(h2, 0));
        float dzp  = abs(d2 - (dc + (float)k * gd)); // against the depth a plane of this slope would have there
        float tolD = 0.15 * abs((float)k * gd) + 3.0 * abs(gd) + 4e-6;
        float wd   = saturate(1.0 - dzp / tolD);
        if (wd <= 0.0)
            continue;
        float4 eA = min(sgA, BlurSigma(g_Pen.Load(int4(h2, 2, 0)), rays)); // the narrower of the two penumbrae decides (sgA is 0 for a channel that is not traced: it stays 0)
        float4 kA = exp(-0.5 * fk * fk / max(eA * eA, 1e-4)) * step(0.5, eA) * step(fk, 2.5 * eA) * wd;
        accA += kA * g_Src.Load(int4(h2, 0, 0));
        wA += kA;
        if (useB)
        {
            float4 eB = min(sgB, BlurSigma(g_Pen.Load(int4(h2, 3, 0)), rays));
            float4 kB = exp(-0.5 * fk * fk / max(eB * eB, 1e-4)) * step(0.5, eB) * step(fk, 2.5 * eB) * wd;
            accB += kB * g_Src.Load(int4(h2, 1, 0));
            wB += kB;
        }
    }
    g_Out[uint3(id.xy, 0)] = accA / wA;
    g_Out[uint3(id.xy, 1)] = useB ? accB / wB : cB;
}
#elif BLUR_GSM == 1
// ---- groupshared variant ----
// A thread group is 8 x 8 texels; along the filter direction every texel needs up to BLUR_TAPS neighbours on each side. The group loads its 8 x (8 + 2 * BLUR_TAPS) window of depth,
// penumbra and source values ONCE (each texel read by the thread that owns it, plus the halo), and the taps read that instead of the textures again (30 taps x 5 loads per texel
// otherwise). The window is only loaded when some texel of the group needs filtering at all (a group over a fully lit or fully shadowed area never pays for it).
// The arithmetic of the taps is the one above, value for value: only where the numbers come from changed.
#define BLUR_TILE (8 + 2 * BLUR_TAPS)
groupshared float4 s_SrcA[BLUR_TILE * 8];
groupshared float4 s_SrcB[BLUR_TILE * 8];
groupshared float4 s_PenA[BLUR_TILE * 8];
groupshared float4 s_PenB[BLUR_TILE * 8];
groupshared float  s_Depth[BLUR_TILE * 8];
groupshared uint   s_Need;

[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID, uint3 gt : SV_GroupThreadID, uint3 gg : SV_GroupID, uint gi : SV_GroupIndex)
{
    int2   hmax   = g_Dim.zw - 1;
    int2   dir    = BLUR_DIR == 0 ? int2(1, 0) : int2(0, 1);
    bool   inside = (int)id.x < g_Dim.z && (int)id.y < g_Dim.w;
    int2   h      = int2(id.xy);
    float4 actA, actB;
    bool   useB;
    ActiveChannels(actA, actB, useB);

    if (gi == 0)
        s_Need = 0;
    GroupMemoryBarrierWithGroupSync();

    // Phase 1, per texel, from the textures: the same early outs as above. `need` = this texel has a penumbra to filter.
    float4 cA = float4(1.0, 1.0, 1.0, 1.0), cB = float4(1.0, 1.0, 1.0, 1.0), sgA = float4(0.0, 0.0, 0.0, 0.0), sgB = float4(0.0, 0.0, 0.0, 0.0), rays = float4(1.0, 1.0, 1.0, 1.0);
    float  dc = 1.0, sMax = 0.0;
    bool   need = false;
    if (inside)
    {
        cA = g_Src.Load(int4(h, 0, 0));
        if (useB)
            cB = g_Src.Load(int4(h, 1, 0));
        dc = g_HalfDepth.Load(int3(h, 0));
        float2 ag   = g_Age.Load(int3(h, 0));
        float  nomS = max(g_Trace.x, 1.0), nomB = max(g_BulbInfo.y, 1.0);
        float  rS   = clamp(ag.x, 1.0, nomS), rB = clamp(ag.y, 1.0, nomB);
        rays = float4(rS, rB, rB, rB);
        sgA  = BlurSigma(g_Pen.Load(int4(h, 2, 0)), rays) * actA;
        if (useB)
            sgB = BlurSigma(g_Pen.Load(int4(h, 3, 0)), rays) * actB;
        sMax = MaxOf(sgA, sgB);
        if (!(dc >= 1.0 || sMax < 0.5))
        {
            float4 uA = float4(0.0, 0.0, 0.0, 0.0), uB = float4(0.0, 0.0, 0.0, 0.0);
            [unroll] for (int q = 0; q < 4; ++q)
            {
                int  off = q == 0 ? -5 : (q == 1 ? -2 : (q == 2 ? 2 : 5));
                int2 hp  = clamp(h + dir * off, int2(0, 0), hmax);
                uA = max(uA, abs(g_Src.Load(int4(hp, 0, 0)) - cA));
                if (useB)
                    uB = max(uB, abs(g_Src.Load(int4(hp, 1, 0)) - cB));
            }
            need = MaxOf(uA * actA, uB * actB) >= 0.01;
        }
    }
    if (need)
        InterlockedOr(s_Need, 1u);
    GroupMemoryBarrierWithGroupSync();

    // Phase 2: the window, loaded by the whole group, only when somebody needs it (s_Need is the same for every thread here)
    const int along0  = (BLUR_DIR == 0 ? (int)gg.x : (int)gg.y) * 8 - BLUR_TAPS; // grid coordinate (along the filter direction) of window entry 0
    const int across0 = (BLUR_DIR == 0 ? (int)gg.y : (int)gg.x) * 8;             // grid coordinate across the filter direction of window row 0
    if (s_Need != 0)
    {
        [loop] for (uint i = gi; i < (uint)(BLUR_TILE * 8); i += 64)
        {
            int  al = (int)(i % (uint)BLUR_TILE);
            int  ac = (int)(i / (uint)BLUR_TILE);
            int2 hc = BLUR_DIR == 0 ? int2(along0 + al, across0 + ac) : int2(across0 + ac, along0 + al);
            hc = clamp(hc, int2(0, 0), hmax); // outside the grid: never used (the taps skip it), any valid texel will do
            s_Depth[i] = g_HalfDepth.Load(int3(hc, 0));
            s_SrcA[i]  = g_Src.Load(int4(hc, 0, 0));
            s_PenA[i]  = g_Pen.Load(int4(hc, 2, 0));
            if (useB)
            {
                s_SrcB[i] = g_Src.Load(int4(hc, 1, 0));
                s_PenB[i] = g_Pen.Load(int4(hc, 3, 0));
            }
        }
    }
    GroupMemoryBarrierWithGroupSync(); // every thread reaches this one, whatever s_Need says

    if (!inside)
        return;
    if (!need)
    {
        g_Out[uint3(id.xy, 0)] = cA;
        g_Out[uint3(id.xy, 1)] = cB;
        return;
    }

    float dP = g_HalfDepth.Load(int3(clamp(h + dir, int2(0, 0), hmax), 0));
    float dM = g_HalfDepth.Load(int3(clamp(h - dir, int2(0, 0), hmax), 0));
    float gP = dP - dc, gM = dc - dM;
    float gd = abs(gP) < abs(gM) ? gP : gM;

    const int me = (BLUR_DIR == 0 ? (int)gt.y : (int)gt.x) * BLUR_TILE + (BLUR_DIR == 0 ? (int)gt.x : (int)gt.y) + BLUR_TAPS; // this texel's entry in the window

    float4 accA = cA, accB = cB, wA = float4(1.0, 1.0, 1.0, 1.0), wB = float4(1.0, 1.0, 1.0, 1.0);
    [loop] for (int k = -BLUR_TAPS; k <= BLUR_TAPS; ++k)
    {
        if (k == 0)
            continue;
        float fk = abs((float)k);
        if (fk > 2.5 * sMax)
            continue;
        int2 h2 = h + dir * k;
        if (h2.x < 0 || h2.y < 0 || h2.x > hmax.x || h2.y > hmax.y)
            continue;
        int   ci   = me + k;
        float d2   = s_Depth[ci];
        float dzp  = abs(d2 - (dc + (float)k * gd));
        float tolD = 0.15 * abs((float)k * gd) + 3.0 * abs(gd) + 4e-6;
        float wd   = saturate(1.0 - dzp / tolD);
        if (wd <= 0.0)
            continue;
        float4 eA = min(sgA, BlurSigma(s_PenA[ci], rays));
        float4 kA = exp(-0.5 * fk * fk / max(eA * eA, 1e-4)) * step(0.5, eA) * step(fk, 2.5 * eA) * wd;
        accA += kA * s_SrcA[ci];
        wA += kA;
        if (useB)
        {
            float4 eB = min(sgB, BlurSigma(s_PenB[ci], rays));
            float4 kB = exp(-0.5 * fk * fk / max(eB * eB, 1e-4)) * step(0.5, eB) * step(fk, 2.5 * eB) * wd;
            accB += kB * s_SrcB[ci];
            wB += kB;
        }
    }
    g_Out[uint3(id.xy, 0)] = accA / wA;
    g_Out[uint3(id.xy, 1)] = useB ? accB / wB : cB;
}
)";

// The tile flag aware denoiser (BLUR_GSM 2): the rest of the #if of kMaskBlurCS, a separate string because one string literal may not be longer than ~16 KB. Always appended right after kMaskBlurCS.
inline constexpr const char* kMaskBlurV2CS = R"(
#else
// ---- BLUR_GSM 2: tile flag aware, wide thread groups, packed groupshared window ----
// Same filter as the variants above (same sigma, same depth test, same "narrower penumbra decides"), organised differently:
//  * g_Flag: the trace pass stamps every 8x8 tile of the grid that holds a partly shadowed texel (a value strictly between 0.02 and 0.98) with the number of its pass. A thread group first
//    looks at the tiles its taps can reach (the same row 2 tiles either side for the pass along x; 2 tiles in every direction for the pass along y, because the pass along x has spread
//    values sideways). Without a stamp there is nothing to smooth: the texels are copied (no depth, penumbra, age or probe reads, no window).
//  * 32 x 8 (x pass) / 8 x 32 (y pass) texels per group: the window of taps is 62 x 8 for 256 outputs, 1.9x over-read instead of 4.75x for 8 x 8 groups.
//  * the window holds half precision copies (the textures are 16 bit float anyway: lossless): 36 bytes a texel instead of 68, so far more groups fit on a unit at once.
//  * the probes that decide "is anything different near this texel" read the window, not the textures.
//  * only the channels that are traced take part in the taps (uniform branches), the sigma factor of a texel is computed once, and the loop stops at the widest tap that can have weight.
//  * a channel with a wide kernel (sigma > 3 texels) takes every second tap (its weights are the Gaussian at a spacing of 2 texels: the sums are the same to well under a 1/255 step).
//  * slice 1 (bulbs 3..6) is not written when no such bulb is traced (nobody reads it then, see RtBulbMask).
//  * still scene (g_Denoise.y): every second group is skipped each frame (the textures keep what the group wrote last time). The trace pass that feeds it adds a ray or two per frame to a converged
//    history, so what a group would write differs from what it wrote one frame ago by far less than the noise left after the filter.
Texture2D<uint> g_Flag;
// BLUR_STRIDE 1: a channel whose sigma is above 3 texels takes every second tap; 2 (default): and every third tap when sigma is at least 4.5 (SPARKYEDIT_RT_DENOISE_STRIDE=0 / 1 / 2)
#ifndef BLUR_STRIDE
#define BLUR_STRIDE 1
#endif

#if BLUR_DIR == 0
#define BLUR_GX 32
#define BLUR_GY 8
#else
#define BLUR_GX 8
#define BLUR_GY 32
#endif
#define BLUR_THREADS 256
#define BLUR_WIN (32 + 2 * BLUR_TAPS)   // window length along the filter direction
#define BLUR_WSIZE (BLUR_WIN * 8)       // x 8 rows / columns across it
groupshared uint2 s_SrcA[BLUR_WSIZE];
groupshared uint2 s_SrcB[BLUR_WSIZE];
groupshared uint2 s_PenA[BLUR_WSIZE];
groupshared uint2 s_PenB[BLUR_WSIZE];
groupshared float s_Depth[BLUR_WSIZE];
groupshared uint  s_Active;

uint2 PackH4(float4 v)
{
    return uint2(f32tof16(v.x) | (f32tof16(v.y) << 16), f32tof16(v.z) | (f32tof16(v.w) << 16));
}
float4 UnpackH4(uint2 u)
{
    return float4(f16tof32(u.x & 0xFFFFu), f16tof32(u.x >> 16), f16tof32(u.y & 0xFFFFu), f16tof32(u.y >> 16));
}

// the Gaussian of one channel at distance fk, for the sigma e that decides here (0 when the kernel has no reach: e < 0.5 or fk > 2.5 e)
float BlurKern(float fk, float e)
{
    return (e >= 0.5 && fk <= 2.5 * e) ? exp2(-0.7213475 * fk * fk / (e * e)) : 0.0;
}

[numthreads(BLUR_GX, BLUR_GY, 1)]
void main(uint3 id : SV_DispatchThreadID, uint3 gt : SV_GroupThreadID, uint3 gg : SV_GroupID, uint gi : SV_GroupIndex)
{
    // still scene: every second group rests this frame (a checkerboard of groups that changes every frame)
    // g_Denoise.y: 1 = every 2nd group runs per frame, 2 = every 4th (a scene that has been still for a while: the history is converged, see RunMaskPass)
    if (g_Denoise.y != 0u)
    {
        const uint dm = g_Denoise.y >= 2u ? 3u : 1u;
        if (((gg.x + gg.y + (uint)g_Temporal.z) & dm) != dm)
            return;
    }

    const int2 hmax   = g_Dim.zw - 1;
    const int2 dir    = BLUR_DIR == 0 ? int2(1, 0) : int2(0, 1);
    const bool inside = (int)id.x < g_Dim.z && (int)id.y < g_Dim.w;
    const int2 h      = int2(id.xy);
    float4 actA, actB;
    bool   useB;
    ActiveChannels(actA, actB, useB);

    // ---- is there anything to smooth in this group's reach? (tile flags)
    if (gi == 0)
        s_Active = 0;
    GroupMemoryBarrierWithGroupSync();
    {
        const int2 tiles = (g_Dim.zw + 7) / 8;
#if BLUR_DIR == 0
        if (gi < 8u)
        {
            int2 t = int2((int)gg.x * 4 - 2 + (int)gi, (int)gg.y);
            if (t.x >= 0 && t.x < tiles.x && t.y < tiles.y && g_Flag.Load(int3(t, 0)) >= g_Denoise.x)
                InterlockedOr(s_Active, 1u);
        }
#else
        if (gi < 40u)
        {
            int2 t = int2((int)gg.x - 2 + (int)(gi % 5u), (int)gg.y * 4 - 2 + (int)(gi / 5u));
            if (t.x >= 0 && t.x < tiles.x && t.y >= 0 && t.y < tiles.y && g_Flag.Load(int3(t, 0)) >= g_Denoise.x)
                InterlockedOr(s_Active, 1u);
        }
#endif
    }
    GroupMemoryBarrierWithGroupSync();
    if (s_Active == 0u)
    {
        // nothing partly shadowed within reach: the filter would return the texel itself
        if (inside)
        {
            g_Out[uint3(id.xy, 0)] = g_Src.Load(int4(h, 0, 0));
            if (useB)
                g_Out[uint3(id.xy, 1)] = g_Src.Load(int4(h, 1, 0));
        }
        return;
    }

    // ---- the window of depth, penumbra and source values (half precision), loaded by the whole group
    const int along0  = (BLUR_DIR == 0 ? (int)gg.x : (int)gg.y) * 32 - BLUR_TAPS; // grid coordinate (along the filter direction) of window entry 0
    const int across0 = (BLUR_DIR == 0 ? (int)gg.y : (int)gg.x) * 8;               // grid coordinate across the filter direction of window row 0
    [loop] for (uint i = gi; i < (uint)BLUR_WSIZE; i += BLUR_THREADS)
    {
        int  al = (int)(i % (uint)BLUR_WIN);
        int  ac = (int)(i / (uint)BLUR_WIN);
        int2 hc = BLUR_DIR == 0 ? int2(along0 + al, across0 + ac) : int2(across0 + ac, along0 + al);
        hc = clamp(hc, int2(0, 0), hmax); // outside the grid: a copy of the edge texel (what clamping the probe coordinates did before; the taps skip those entries)
        s_Depth[i] = g_HalfDepth.Load(int3(hc, 0));
        s_SrcA[i]  = PackH4(g_Src.Load(int4(hc, 0, 0)));
        s_PenA[i]  = PackH4(g_Pen.Load(int4(hc, 2, 0)));
        if (useB)
        {
            s_SrcB[i] = PackH4(g_Src.Load(int4(hc, 1, 0)));
            s_PenB[i] = PackH4(g_Pen.Load(int4(hc, 3, 0)));
        }
    }
    GroupMemoryBarrierWithGroupSync();
    if (!inside)
        return;

    const int me = (BLUR_DIR == 0 ? (int)gt.y : (int)gt.x) * BLUR_WIN + (BLUR_DIR == 0 ? (int)gt.x : (int)gt.y) + BLUR_TAPS; // this texel's entry in the window

    const float4 cA = UnpackH4(s_SrcA[me]);
    const float4 cB = useB ? UnpackH4(s_SrcB[me]) : float4(1.0, 1.0, 1.0, 1.0);
    const float  dc = s_Depth[me];
    const float2 ag = g_Age.Load(int3(h, 0));
    const float  nomS = max(g_Trace.x, 1.0), nomB = max(g_BulbInfo.y, 1.0);
    // g_Denoise.z: count the rays the history really holds (up to the accumulation cap) instead of the nominal count: a converged texel of a still camera is cleaner, so it is blurred less
    const float  capS = g_Denoise.z != 0u ? max(g_Temporal.w, nomS) : nomS;
    const float  capB = g_Denoise.z != 0u ? max(g_Temporal.w, nomB) : nomB;
    const float  rS   = clamp(ag.x, 1.0, capS), rB = clamp(ag.y, 1.0, capB);
    const float4 sigK = (0.3 / (float)g_Misc.x) * rsqrt(float4(rS, rB, rB, rB)); // sigma = pen * sigK (BlurSigma, with the divisions done once)
    const float4 sgA  = clamp(UnpackH4(s_PenA[me]) * sigK, 0.0, BLUR_SIGMA_MAX) * actA;
    const float4 sgB  = useB ? clamp(UnpackH4(s_PenB[me]) * sigK, 0.0, BLUR_SIGMA_MAX) * actB : float4(0.0, 0.0, 0.0, 0.0);
    const float  sMax = MaxOf(sgA, sgB);
    if (dc >= 1.0 || sMax < 0.5)
    {
        g_Out[uint3(id.xy, 0)] = cA;
        if (useB)
            g_Out[uint3(id.xy, 1)] = cB;
        return;
    }
    // six probes along the filter direction (including +/-1): if nothing differs near this texel there is nothing to smooth
    float4 uA = float4(0.0, 0.0, 0.0, 0.0), uB = float4(0.0, 0.0, 0.0, 0.0);
    [unroll] for (int q = 0; q < 6; ++q)
    {
        const int off = q == 0 ? -5 : (q == 1 ? -2 : (q == 2 ? -1 : (q == 3 ? 1 : (q == 4 ? 2 : 5))));
        uA = max(uA, abs(UnpackH4(s_SrcA[me + off]) - cA));
        if (useB)
            uB = max(uB, abs(UnpackH4(s_SrcB[me + off]) - cB));
    }
    if (MaxOf(uA * actA, uB * actB) < 0.01)
    {
        g_Out[uint3(id.xy, 0)] = cA;
        if (useB)
            g_Out[uint3(id.xy, 1)] = cB;
        return;
    }

    const float dP = s_Depth[me + 1];
    const float dM = s_Depth[me - 1];
    const float gP = dP - dc, gM = dc - dM;
    const float gd = abs(gP) < abs(gM) ? gP : gM;

    // which channels take part (uniform over the group), and which of them have a wide kernel (every second tap)
    const bool aX = actA.x > 0.5, aY = actA.y > 0.5, aZ = actA.z > 0.5, aW = actA.w > 0.5;
    const bool bX = useB && actB.x > 0.5, bY = useB && actB.y > 0.5, bZ = useB && actB.z > 0.5, bW = useB && actB.w > 0.5;
    const float4 wideA = (BLUR_STRIDE != 0 ? 1.0 : 0.0) * step(3.0, sgA), wideB = (BLUR_STRIDE != 0 ? 1.0 : 0.0) * step(3.0, sgB);
    // every channel that is filtered at all (sigma >= 0.5) is wide: the loop itself takes every second tap
    const bool allWide = BLUR_STRIDE != 0 && (MaxOf(float4(1.0, 1.0, 1.0, 1.0) - max(wideA, step(sgA, 0.4999)), float4(1.0, 1.0, 1.0, 1.0) - max(wideB, step(sgB, 0.4999)))) < 0.5;
    // BLUR_STRIDE 2: when every filtered channel has sigma >= 4.5 texels the taps are 3 apart (spacing / sigma <= 0.67, the same ratio the stride 2 rule has at sigma 3)
    const bool allVeryWide = BLUR_STRIDE >= 2 && allWide && (MaxOf(float4(1.0, 1.0, 1.0, 1.0) - max(step(4.5, sgA), step(sgA, 0.4999)), float4(1.0, 1.0, 1.0, 1.0) - max(step(4.5, sgB), step(sgB, 0.4999)))) < 0.5;
    const int  tapStep = allVeryWide ? 3 : (allWide ? 2 : 1);
    const int  kMax    = min(BLUR_TAPS, (int)floor(2.5 * sMax));
    const int  pos     = BLUR_DIR == 0 ? h.x : h.y;
    const int  posMax  = BLUR_DIR == 0 ? hmax.x : hmax.y;

    float4 accA = cA, accB = cB, wA = float4(1.0, 1.0, 1.0, 1.0), wB = float4(1.0, 1.0, 1.0, 1.0); // the texel itself, weight 1
    [loop] for (int k = tapStep; k <= kMax; k += tapStep)
    {
        const float fk   = (float)k;
        const bool  even = tapStep > 1 || (k & 1) == 0; // with a stride every visited tap is on the grid
        [unroll] for (int sd = 0; sd < 2; ++sd)
        {
            const int ks = sd == 0 ? -k : k;
            if (pos + ks < 0 || pos + ks > posMax)
                continue;
            const int   ci   = me + ks;
            const float d2   = s_Depth[ci];
            const float dzp  = abs(d2 - (dc + (float)ks * gd));
            const float tolD = 0.15 * abs((float)ks * gd) + 3.0 * abs(gd) + 4e-6;
            const float wd   = saturate(1.0 - dzp / tolD);
            if (wd <= 0.0)
                continue;
            const float4 eA = min(sgA, clamp(UnpackH4(s_PenA[ci]) * sigK, 0.0, BLUR_SIGMA_MAX)); // the narrower of the two penumbrae decides
            float4 kA = float4(0.0, 0.0, 0.0, 0.0);
            if (aX && (even || wideA.x < 0.5)) kA.x = BlurKern(fk, eA.x) * wd;
            if (aY && (even || wideA.y < 0.5)) kA.y = BlurKern(fk, eA.y) * wd;
            if (aZ && (even || wideA.z < 0.5)) kA.z = BlurKern(fk, eA.z) * wd;
            if (aW && (even || wideA.w < 0.5)) kA.w = BlurKern(fk, eA.w) * wd;
            accA += kA * UnpackH4(s_SrcA[ci]);
            wA += kA;
            if (useB)
            {
                const float4 eB = min(sgB, clamp(UnpackH4(s_PenB[ci]) * sigK, 0.0, BLUR_SIGMA_MAX));
                float4 kB = float4(0.0, 0.0, 0.0, 0.0);
                if (bX && (even || wideB.x < 0.5)) kB.x = BlurKern(fk, eB.x) * wd;
                if (bY && (even || wideB.y < 0.5)) kB.y = BlurKern(fk, eB.y) * wd;
                if (bZ && (even || wideB.z < 0.5)) kB.z = BlurKern(fk, eB.z) * wd;
                if (bW && (even || wideB.w < 0.5)) kB.w = BlurKern(fk, eB.w) * wd;
                accB += kB * UnpackH4(s_SrcB[ci]);
                wB += kB;
            }
        }
    }
    g_Out[uint3(id.xy, 0)] = accA / wA;
    if (useB)
        g_Out[uint3(id.xy, 1)] = accB / wB;
}
#endif
)";
