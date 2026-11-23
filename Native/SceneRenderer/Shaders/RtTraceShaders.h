// RtTraceShaders.h: HLSL source strings (kRtTraceCore, kMeshPSRt). Split out of the former SceneRenderer.cpp; the code is unchanged.
// Header only: each string is `inline constexpr`, so every module that compiles it shares one copy.
#pragma once

// ---- ray traced sun shadow, the shared core (RT_SHADOWS only: compiled with DXC, shader model 6.5, inline ray queries on the RT cores) ----
// Used by the receivers' pixel shaders (kMeshPSRt below: the draws that trace their own rays) and by the shadow mask compute shader (kMaskTraceCS).
inline constexpr const char* kRtTraceCore = R"(
#ifdef RT_SHADOWS
RaytracingAccelerationStructure g_SunTLAS;

// Alpha data of the cut out parts (grass sprites, leaves, fences), see RtCutoutPack.h (that file also holds the C++ reference of the code below, unit tested).
// Their BLAS is not opaque: the ray query stops at every candidate triangle of such a part and CutoutPasses decides whether the texel the ray crossed is solid.
ByteAddressBuffer     g_CutTable; // one entry (8 words) per part: where its triangles are, its alpha slice and size, cut off, base alpha
ByteAddressBuffer     g_CutData;  // the heap: every part's indices and UVs
Texture2DArray<float> g_CutAlpha;

float CutTexel(uint slice, int x, int y)
{
    return g_CutAlpha.Load(int4(x, y, (int)slice, 0));
}

// id = the instance's custom id (RtCutoutPack.h CustomId: the model part index in the low 22 bits, the draw's texture filter above), prim = PrimitiveIndex,
// bc = barycentrics (weights of vertices 1 and 2). A pixelated / nearest model (3D Options) reads ONE texel, like the visible texture does; a smooth one blends 4.
bool CutoutPasses(uint id, uint prim, float2 bc, bool onlyOneTexel)
{
    uint part  = id & 0x3FFFFFu;
    onlyOneTexel = onlyOneTexel || (id >> 22) != 0u;
    uint e     = part * 32u; // table entry: 8 words
    // words 0..3 in ONE 16 byte read (it was one read per word, each waiting for the one before): triangles, UVs, alpha slice, size
    uint4 eA    = g_CutTable.Load4(e);
    uint  slice = eA.z;
    if (slice == 0xFFFFFFFFu)
        return true; // no texture: every hit counts
    uint3  tri = g_CutData.Load3(eA.x * 4u + prim * 12u);
    uint   uvO = eA.y * 4u;
    float2 uv0 = asfloat(g_CutData.Load2(uvO + tri.x * 8u));
    float2 uv1 = asfloat(g_CutData.Load2(uvO + tri.y * 8u));
    float2 uv2 = asfloat(g_CutData.Load2(uvO + tri.z * 8u));
    float2 uv  = uv0 + (uv1 - uv0) * bc.x + (uv2 - uv0) * bc.y;

    uint  wh = eA.w;
    int2  d  = int2((int)(wh & 0xFFFFu), (int)(wh >> 16));
    uint2 cb = g_CutTable.Load2(e + 16u); // words 4, 5: cut off, base alpha
    float cutoff = asfloat(cb.x);
    float baseA  = asfloat(cb.y);

    if (onlyOneTexel) // one texel, no filtering: 4 reads less per candidate
    {
        int2 i = min(int2(frac(uv) * float2(d)), d - 1);
        return CutTexel(slice, i.x, i.y) * baseA >= cutoff;
    }
    // bilinear, repeat addressing: the same filter the receiver's own alpha test uses on the visible texture of a smooth filtered model
    float2 p  = frac(uv) * float2(d) - 0.5;
    float2 fl = floor(p);
    float2 fr = p - fl;
    int2   i0, i1;
    if ((((d.x - 1) & d.x) | ((d.y - 1) & d.y)) == 0)
    {
        // a power of two picture (the usual one): the wrap is a mask (exactly the same numbers as the modulo below, also for negative values), not two integer divisions per axis
        i0 = (int2)fl & (d - 1);
        i1 = ((int2)fl + 1) & (d - 1);
    }
    else
    {
        i0 = (((int2)fl % d) + d) % d;
        i1 = ((((int2)fl + 1) % d) + d) % d;
    }
    float  a00 = CutTexel(slice, i0.x, i0.y), a10 = CutTexel(slice, i1.x, i0.y);
    float  a01 = CutTexel(slice, i0.x, i1.y), a11 = CutTexel(slice, i1.x, i1.y);
    float  a   = lerp(lerp(a00, a10, fr.x), lerp(a01, a11, fr.x), fr.y);
    return a * baseA >= cutoff;
}

// Interleaved gradient noise: a different rotation of the sample pattern per pixel, so the penumbra is fine grain instead of banding
float RtNoise(float2 p)
{
    return frac(52.9829189 * frac(dot(p, float2(0.06711056, 0.00583715))));
}

// 1 = the sun reaches this point, 0 = something is in the way. One ray for a hard shadow; a cone of rays for a soft one (tanA = tan of the cone's half angle).
// Any hit ends the search: a shadow ray only has to know IF something is in the way. Opaque triangles commit by themselves; a cut out part's triangle is only a
// candidate and counts when its texel is solid (CutoutPasses), so leaves and grass cast the shape of their texture, traced like everything else.
// rays: rays per pixel in a penumbra (1, 8 or 12). adaptive (8 or more rays): the first 4 (a spread over the whole cone) decide, only where they disagree (a penumbra) the rest
// is traced too. cutMode: 0 bilinear alpha, 1 one texel, 2 every candidate rejected, 3 every candidate accepted. biasScale: the shadow settings' bias scale.
// tBlock (out): distance from the receiver to the nearest blocker any ray met (1e30 = no ray was blocked). With the cone's half angle it is the physical width of the penumbra
// (2 * tanA * tBlock): the larger the gap between caster and receiver, the wider the soft edge. The shadow mask pass uses it for the contact hardening (kMaskUpCS).
float RtTraceT(float3 wpos, float3 n, float3 l, float2 pixel, float footprint, float tanA, int rays, bool adaptive, int cutMode, float biasScale, out float tBlock)
{
    tBlock = 1e30;
    float tMin = 1e30;
    float ndl  = saturate(dot(n, l));
    // The ray starts a little off the surface so a face never shadows itself. The offset follows the SIZE OF ONE PIXEL on the surface (footprint, world units),
    // so it is right whatever the scale of the model is (an imported world is scaled to fit a sphere of diameter 1: a fixed offset was bigger than a block there and
    // made light leak / shadows appear in the wrong places). A floor covers the float precision of far away positions. More at a grazing angle.
    float  mag  = max(abs(wpos.x), max(abs(wpos.y), abs(wpos.z)));
    float  bias = max(footprint * 1.5, mag * 4e-6 + 1e-6) * biasScale * (1.0 + 2.0 * (1.0 - ndl));
    float3 o    = wpos + n * bias + (dot(n, l) < 0.05 ? l * (footprint * 2.5 * biasScale) : float3(0.0, 0.0, 0.0));

    int    count = tanA > 0.0005 ? max(rays, 1) : 1;
    float3 t     = normalize(abs(l.y) < 0.99 ? cross(l, float3(0.0, 1.0, 0.0)) : cross(l, float3(1.0, 0.0, 0.0)));
    float3 b     = cross(l, t);
    float  rot   = RtNoise(pixel) * 6.2831853;

    // The order the rays are traced in: the first 4 (or 2 for count == 4) are spread over the whole cone
    static const int kOrder12[12] = {0, 3, 6, 9, 1, 2, 4, 5, 7, 8, 10, 11};
    static const int kOrder8[8]   = {0, 2, 4, 6, 1, 3, 5, 7};
    static const int kOrder4[4]   = {0, 2, 1, 3};
    bool adapt = adaptive && count >= 4;
    int  first = adapt ? (count >= 8 ? 4 : 2) : count;

    float lit = 0.0;
    [loop] for (int s = 0; s < count; ++s)
    {
        if (s == first)
        {
            if (lit < 0.5 || lit > (float)first - 0.5) // all of them agree: fully shadowed or fully lit
            {
                tBlock = tMin;
                return lit / (float)first;
            }
            first = count;
        }
        int   i = count == 12 ? kOrder12[s] : (count == 8 ? kOrder8[s] : (count == 4 ? kOrder4[s] : s));
        float r = sqrt((i + 0.5) / (float)count) * tanA;
        float a = (float)i * 2.39996323 + rot;
        float3 d = normalize(l + (t * cos(a) + b * sin(a)) * r);

        RayDesc ray;
        ray.Origin    = o;
        ray.Direction = d;
        ray.TMin      = 0.0;
        ray.TMax      = 100000.0;

        RayQuery<RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH> q;
        q.TraceRayInline(g_SunTLAS, RAY_FLAG_NONE, 0xFF, ray);
        // A ray through a forest meets hundreds of leaf cards, and 8 rays per pixel at full resolution make that a GPU hang (TDR). At most 32 alpha tested candidates are looked at
        // per ray in True RT mode (cutMode < 0), or 4 in real-time modes; what is still in the way after that counts as shadow (as RtBlocked does for the bulbs).
        int candidates = 0;
        int maxCand    = cutMode < 0 ? 32 : 4;
        while (q.Proceed())
        {
            if (q.CandidateType() == CANDIDATE_NON_OPAQUE_TRIANGLE)
            {
                bool oneTex = cutMode == 1 || (cutMode >= 0 && candidates > 1);
                bool solid  = ++candidates > maxCand ? true : (cutMode == 3 ? true : (cutMode == 2 ? false : CutoutPasses(q.CandidateInstanceID(), q.CandidatePrimitiveIndex(), q.CandidateTriangleBarycentrics(), oneTex)));
                if (solid)
                    q.CommitNonOpaqueTriangleHit();
            }
        }
        if (q.CommittedStatus() == COMMITTED_NOTHING)
            lit += 1.0;
        else
            tMin = min(tMin, q.CommittedRayT());
    }
    tBlock = tMin;
    return lit / (float)count;
}

float RtTrace(float3 wpos, float3 n, float3 l, float2 pixel, float footprint, float tanA, int rays, bool adaptive, int cutMode, float biasScale)
{
    float tBlock;
    return RtTraceT(wpos, n, l, pixel, footprint, tanA, rays, adaptive, cutMode, biasScale, tBlock);
}

// 1 = something solid is in the way on the segment o -> o + d * tmax (d is a unit vector). The same query as RtTrace (opaque triangles commit by themselves, a cut out
// part's candidate counts when its texel is solid), but bounded: a bulb sits IN the scene, so what lies behind it must not shadow anything.
// tHit (out): where along the ray the blocker is (0 when nothing blocks). RtBlocked below is the same query without it.
bool RtBlockedT(float3 o, float3 d, float tmax, int cutMode, bool cullCutouts, out float tHit)
{
    tHit = 0.0;
    RayDesc ray;
    ray.Origin    = o;
    ray.Direction = d;
    ray.TMin      = 0.0;
    ray.TMax      = tmax;

    RayQuery<RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH> q;
    // cullCutouts: grass / leaves (alpha tested parts) are skipped by the traversal itself: no candidates, no alpha reads (this is what keeps a bulb's rays cheap in a forest)
    if (cullCutouts)
        q.TraceRayInline(g_SunTLAS, RAY_FLAG_CULL_NON_OPAQUE, 0xFF, ray);
    else
        q.TraceRayInline(g_SunTLAS, RAY_FLAG_NONE, 0xFF, ray);
    // A ray through a forest meets hundreds of leaf cards: the number of alpha tested candidates it may look at is bounded (what is still in the way after that counts
    // as shadow), so one ray can never run away and hang the GPU.
    int candidates = 0;
    int maxCand    = cutMode < 0 ? 32 : 4;
    while (q.Proceed())
    {
        if (q.CandidateType() == CANDIDATE_NON_OPAQUE_TRIANGLE)
        {
            bool oneTex = cutMode == 1 || (cutMode >= 0 && candidates > 1);
            bool solid  = ++candidates > maxCand ? true : (cutMode == 3 ? true : (cutMode == 2 ? false : CutoutPasses(q.CandidateInstanceID(), q.CandidatePrimitiveIndex(), q.CandidateTriangleBarycentrics(), oneTex)));
            if (solid)
                q.CommitNonOpaqueTriangleHit();
        }
    }
    if (q.CommittedStatus() == COMMITTED_NOTHING)
        return false;
    tHit = q.CommittedRayT();
    return true;
}

bool RtBlocked(float3 o, float3 d, float tmax, int cutMode, bool cullCutouts)
{
    float tHit;
    return RtBlockedT(o, d, tmax, cutMode, cullCutouts, tHit);
}

// 1 = the point light (a bulb) at lp reaches this point, 0 = something is in the way. One ray to the middle of the bulb for a hard shadow; for a soft one the rays go to points
// spread over a ball of the given radius (what a real bulb is), so the penumbra widens with the distance between the shadow and the thing that casts it, exactly as it does in life.
// rays / adaptive / cutMode / biasScale: as RtTrace.
// tBlock (out): distance from the receiver to the nearest blocker any ray met (1e30 = none); with the ball's radius and the bulb's distance it gives the penumbra's width.
float RtTraceBulbT(float3 wpos, float3 n, float3 lp, float radius, float2 pixel, float footprint, int rays, bool adaptive, int cutMode, float biasScale, bool cullCutouts, out float tBlock)
{
    tBlock = 1e30;
    float tMin = 1e30;
    float3 toL = lp - wpos;
    float3 lDir = toL / max(length(toL), 1e-4);
    float  ndl = saturate(dot(n, lDir));
    float  mag  = max(abs(wpos.x), max(abs(wpos.y), abs(wpos.z)));
    float  bias = max(footprint * 1.5, mag * 4e-6 + 1e-6) * biasScale * (1.0 + 2.0 * (1.0 - ndl)); // see RtTrace
    float3 o    = wpos + n * bias + (dot(n, lDir) < 0.05 ? lDir * (footprint * 2.5 * biasScale) : float3(0.0, 0.0, 0.0));

    float3 c  = lp - o;
    float  cd = length(c);
    float3 lc = c / max(cd, 1e-4);

    int    count = radius > 1e-4 ? max(rays, 1) : 1;
    float3 t     = normalize(abs(lc.y) < 0.99 ? cross(lc, float3(0.0, 1.0, 0.0)) : cross(lc, float3(1.0, 0.0, 0.0)));
    float3 b     = cross(lc, t);
    float  rot   = RtNoise(pixel) * 6.2831853;

    static const int kOrder12[12] = {0, 3, 6, 9, 1, 2, 4, 5, 7, 8, 10, 11};
    static const int kOrder8[8]   = {0, 2, 4, 6, 1, 3, 5, 7};
    bool adapt = adaptive && count >= 8;
    int  first = adapt ? 4 : count;

    float lit = 0.0;
    [loop] for (int s = 0; s < count; ++s)
    {
        if (s == first)
        {
            if (lit < 0.5 || lit > (float)first - 0.5)
            {
                tBlock = tMin;
                return lit / (float)first;
            }
            first = count;
        }
        int    i = count == 12 ? kOrder12[s] : (count == 8 ? kOrder8[s] : s);
        float  r = sqrt((i + 0.5) / (float)count) * radius;
        float  a = (float)i * 2.39996323 + rot;
        float3 p = lp + (t * cos(a) + b * sin(a)) * r;

        float3 dv  = p - o;
        float  len = length(dv);
        if (len < 1e-4)
        {
            lit += 1.0; // the point is on the bulb itself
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

float RtTraceBulb(float3 wpos, float3 n, float3 lp, float radius, float2 pixel, float footprint, int rays, bool adaptive, int cutMode, float biasScale, bool cullCutouts)
{
    float tBlock;
    return RtTraceBulbT(wpos, n, lp, radius, pixel, footprint, rays, adaptive, cutMode, biasScale, cullCutouts, tBlock);
}
#endif
)";

// ---- the receivers' side of the ray traced sun ----
inline constexpr const char* kMeshPSRt = R"(
#ifdef RT_SHADOWS
// The shadow mask of this frame (SRRenderer::RunMaskPass): the sun's visibility per canvas pixel, traced by a compute shader at reduced resolution from the depth buffer and
// filtered up to the canvas size, so the texel at SV_POSITION.xy is this pixel's. A draw reads it when g_Flags.z is 1; every other draw (see through surfaces, the mask
// pass switched off) traces its own rays here. (Bound per draw: it is replaced whenever the canvas changes size.)
Texture2DArray<float4> g_RtMask; // slice 0: x = the sun's visibility, yzw = traced bulbs 0..2; slice 1: xyzw = traced bulbs 3..6 (slice 2: the sun's penumbra width in pixels)

bool RtOpaqueRay(float3 o, float3 d)
{
    RayDesc ray;
    ray.Origin    = o;
    ray.Direction = d;
    ray.TMin      = 0.0;
    ray.TMax      = 100000.0;
    RayQuery<RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH | RAY_FLAG_CULL_NON_OPAQUE> q;
    q.TraceRayInline(g_SunTLAS, RAY_FLAG_NONE, 0xFF, ray);
    q.Proceed();
    return q.CommittedStatus() != COMMITTED_NOTHING;
}

float RtSunVisibility(float3 wpos, float3 n, float3 l, float2 pixel, float footprint)
{
    float  tanA = g_RtInfo.y;
    float  ndl  = saturate(dot(n, l));
    float  mag  = max(abs(wpos.x), max(abs(wpos.y), abs(wpos.z)));
    float  bias = max(footprint * 1.5, mag * 4e-6 + 1e-6) * g_RtInfo.z * (1.0 + 2.0 * (1.0 - ndl));
    float3 o    = wpos + n * bias;

    int2   ip     = int2(pixel);
    int    quadId = (ip.x & 1) + ((ip.y & 1) << 1);
    float  sx     = (ip.x & 1) != 0 ? -0.5 : 0.5;
    float  sy     = (ip.y & 1) != 0 ? -0.5 : 0.5;
    float  rot    = RtNoise(float2(ip >> 1)) * 6.2831853;
    float3 t      = normalize(abs(l.y) < 0.99 ? cross(l, float3(0.0, 1.0, 0.0)) : cross(l, float3(1.0, 0.0, 0.0)));
    float3 b      = cross(l, t);

    // Step 1: 1 hardware opaque-only ray per pixel, stratified across the 2x2 quad (4 directions around the sun cone per quad).
    float v0 = 1.0;
    if (dot(n, l) > 0.0)
    {
        float  r0 = tanA > 0.0005 ? sqrt(((float)(quadId * 4) + 0.5) / 16.0) * tanA : 0.0;
        float  a0 = (float)(quadId * 4) * 2.39996323 + rot;
        float3 d0 = normalize(l + (t * cos(a0) + b * sin(a0)) * r0);
        v0 = RtOpaqueRay(o, d0) ? 0.0 : 1.0;
    }

    // Share the 4 rays across the 2x2 pixel quad via fine derivatives (uniform control flow).
    // If all 4 pixels in the quad agree (fully lit or fully shadowed), stop immediately after 1 ray/pixel.
    float qx   = v0 + sx * ddx_fine(v0);
    float qAvg = qx + sy * ddy_fine(qx);
    if (tanA <= 0.0005 || qAvg <= 0.01 || qAvg >= 0.99)
        return qAvg;

    // Step 2: Only on the narrow penumbra edge where the 4 quad rays disagreed, trace 3 more opaque-only rays per pixel (16 cone samples per 2x2 quad).
    float lit = v0;
    if (dot(n, l) > 0.0)
    {
        [unroll] for (int s = 1; s < 4; ++s)
        {
            int    idx = s * 4 + quadId;
            float  r   = sqrt(((float)idx + 0.5) / 16.0) * tanA;
            float  a   = (float)idx * 2.39996323 + rot;
            float3 d   = normalize(l + (t * cos(a) + b * sin(a)) * r);
            if (!RtOpaqueRay(o, d))
                lit += 1.0;
        }
    }
    float v   = lit * 0.25;
    float vx  = v + sx * ddx_fine(v);
    float vxy = vx + sy * ddy_fine(vx);
    return lerp(v, vxy, 0.9);
}

// 1 when point light k is traced with rays (the host decides: a bulb with Cast Shadows ticked, while the ray tracing path is up)
bool RtBulbTraced(int k)
{
    float4 v = k < 4 ? g_RtBulbA : g_RtBulbB;
    int    c = k & 3;
    return (c == 0 ? v.x : (c == 1 ? v.y : (c == 2 ? v.z : v.w))) > 0.5;
}

// The slot (0..6) of traced bulb k in the shadow mask: g_RtBulbA / B hold slot + 1 for a traced bulb (the host numbers them in light order, like the mask pass)
int RtBulbSlot(int k)
{
    float4 v = k < 4 ? g_RtBulbA : g_RtBulbB;
    int    c = k & 3;
    return (int)((c == 0 ? v.x : (c == 1 ? v.y : (c == 2 ? v.z : v.w))) + 0.5) - 1;
}

// That bulb's visibility at this canvas pixel
float RtBulbMask(int slot, int2 px)
{
    float4 m = g_RtMask.Load(int4(px, slot < 3 ? 0 : 1, 0));
    int    c = slot < 3 ? slot + 1 : slot - 3;
    return c == 0 ? m.x : (c == 1 ? m.y : (c == 2 ? m.z : m.w));
}

float RtBulbMaskCached(int slot, float4 m0, float4 m1)
{
    float4 m = slot < 3 ? m0 : m1;
    int    c = slot < 3 ? slot + 1 : slot - 3;
    return c == 0 ? m.x : (c == 1 ? m.y : (c == 2 ? m.z : m.w));
}
#endif
)";
