// SkyShaders.h: HLSL for the Sky clip (see Frame/SkyWeather.cpp). Three passes, all full screen quads:
//
//   kSkyPS      the BACKDROP, drawn right after the canvas is cleared and before any layer: gradient sky, sun glow + disc, moon with its phase, stars, one cloud layer, lightning flash.
//   kPrecipPS   rain and snow into a SMALL offscreen target (canvas / g_FxP[12].w per axis). This is the expensive ray march, so it only shades a fraction of the canvas' pixels.
//   kWeatherPS  fog + the upsampled precipitation, BLENDED over the canvas at the moment the 3D scene is finished (the same hook as the depth of field, so flat 2D layers drawn afterwards stay clean).
//               It reads the canvas depth buffer: fog thickens with the distance of what is drawn; rain and snow are real flakes in world space (MarchPrecip) that only count where they are nearer than what is drawn.
//
// All are compiled as "#define SAMPLES n" + kPSTransitionHead (the shared cbuffer + PSIn) + kSkyCommon [+ kSkyWeatherCommon for the two weather passes] + their own text, with the vertex shader kVS.
// The parameters travel in g_FxP (float4 slots), filled by SceneSky.Pack (C#) + SRRenderer::UploadSky (the last five slots are the renderer's own):
//   g_FxP[0]   xyz = direction toward the sun (world)             w = haze
//   g_FxP[1]   xyz = direction toward the moon                    w = moon visibility 0..1
//   g_FxP[2]   xyz = sun colour                                   w = overcast 0..1
//   g_FxP[3]   xyz = zenith colour                                w = star brightness 0..1
//   g_FxP[4]   xyz = horizon colour                               w = cloud coverage 0..1
//   g_FxP[5]   xyz = sunlit cloud colour                          w = cloud density 0..1
//   g_FxP[6]   xyz = cloud shade colour                           w = time in seconds since the clip began
//   g_FxP[7]   xyz = world vector of the picture's +X edge        w = cloud drift speed
//   g_FxP[8]   xyz = world vector of the picture's +Y edge        w = lightning flash 0..1
//   g_FxP[9]   xyz = world vector to the picture centre           w = camera distance (0 = orthographic)
//   g_FxP[10]  xyz = fog colour                                   w = fog density per world unit
//   g_FxP[11]  x = rain 0..1, y = snow 0..1, z = wind -1..1                w = world units per metre (the flakes' sizes)
//   g_FxP[12]  x = moon lit fraction                              z = 1: the scene view (rays come from the inverse view projection below)    w = (renderer) scale of the small precipitation target, 0 = none
//   g_FxP[13]  xyz = eye: the camera's place in the world (scene view: the free camera; clip camera: SceneSky.WithView)      w = canvas aspect ratio
//   g_FxP[14..17]  inverse view projection, row by row (scene view)
// World: X right, Y up, Z toward the viewer, north = -Z.
#pragma once

inline constexpr const char* kSkyCommon = R"SKY(
// INTEGER hashes (PCG). The float hash this replaces (frac of products of thousands) lost so many bits that the same lattice point hashed differently depending on how the compiler
// fused the arithmetic, which tore the clouds into blocks along the lattice lines. These are exact: a lattice point always gets the same number. Inputs are floored.
uint Pcg(uint v)
{
    uint s = v * 747796405u + 2891336453u;
    uint w = ((s >> ((s >> 28u) + 4u)) ^ s) * 277803737u;
    return (w >> 22u) ^ w;
}

float Hash21(float2 p)
{
    int2 c = int2(floor(p));
    uint h = Pcg((uint)c.x + Pcg((uint)c.y));
    return (float)(h >> 8) * (1.0 / 16777216.0);
}

float Hash31S(float3 p, uint salt)
{
    int3 c = int3(floor(p));
    uint h = Pcg((uint)c.x + Pcg((uint)c.y + Pcg((uint)c.z + salt * 2654435761u)));
    return (float)(h >> 8) * (1.0 / 16777216.0);
}

float Hash31(float3 p)
{
    return Hash31S(p, 0u);
}

float Noise2(float2 p)
{
    float2 i = floor(p);
    float2 f = frac(p);
    f = f * f * (3.0 - 2.0 * f);
    float a = Hash21(i);
    float b = Hash21(i + float2(1, 0));
    float c = Hash21(i + float2(0, 1));
    float d = Hash21(i + float2(1, 1));
    return lerp(lerp(a, b, f.x), lerp(c, d, f.x), f.y);
}

float Fbm(float2 p)
{
    float v = 0.0;
    float a = 0.5;
    [unroll] for (int k = 0; k < 4; ++k)
    {
        v += a * Noise2(p);
        p = p * 2.03 + float2(17.1, 9.7);
        a *= 0.5;
    }
    return v / 0.9375;
}

float Ign(float2 p)
{
    return frac(52.9829189 * frac(dot(p, float2(0.06711056, 0.00583715)))); // interleaved gradient noise
}

float2 NdcOf(float2 uv)
{
    return float2(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0);
}

// The world direction of the ray through this pixel. The direction is AFFINE in the pixel's NDC position: x * g_FxP[7] + y * g_FxP[8] + g_FxP[9] (xyz). For a clip camera
// SceneSky.WithView fills those, for the scene view SRRenderer::UploadSky does (from the view projection, in double precision, no matrix inverse).
float3 SkyRay(float2 uv)
{
    float2 n = NdcOf(uv);
    return normalize(n.x * g_FxP[7].xyz + n.y * g_FxP[8].xyz + g_FxP[9].xyz);
}
)SKY";

inline constexpr const char* kSkyPS = R"SKY(
float4 main(in PSIn i) : SV_TARGET
{
    float3 sunDir   = g_FxP[0].xyz;
    float3 moonDir  = g_FxP[1].xyz;
    float  moonLvl  = g_FxP[1].w;
    float3 sunCol   = g_FxP[2].xyz;
    float  overcast = g_FxP[2].w;
    float3 zenith   = g_FxP[3].xyz;
    float  stars    = g_FxP[3].w;
    float3 horizon  = g_FxP[4].xyz;
    float  cover    = g_FxP[4].w;
    float3 cLit     = g_FxP[5].xyz;
    float  dens     = g_FxP[5].w;
    float3 cShade   = g_FxP[6].xyz;
    float  time     = g_FxP[6].w;
    float  drift    = g_FxP[7].w;
    float  flash    = g_FxP[8].w;
    float  illum    = g_FxP[12].x;

    float3 r  = SkyRay(i.UV);
    float  up = r.y;

    // ---- gradient: horizon to zenith, a darker band below the horizon
    float3 col = lerp(horizon, zenith, pow(saturate(up), 0.5));
    col = lerp(col, horizon * 0.45, smoothstep(0.0, -0.25, up));

    float daylight = smoothstep(-0.12, 0.08, sunDir.y);
    float cs       = dot(r, sunDir);
    float clear    = 1.0 - overcast * 0.85;

    // ---- sun glow
    float glow = pow(saturate(cs), 48.0) * 0.55 + pow(saturate(cs), 6.0) * 0.10;
    col += sunCol * glow * daylight * clear;

    // ---- stars: points on a 3D grid of directions, a few percent of the cells hold one
    if (stars > 0.001 && up > -0.05)
    {
        float3 q    = r * 140.0;
        float3 cell = floor(q);
        float3 f    = frac(q);
        float  h    = Hash31(cell);
        if (h > 0.965)
        {
            float3 c    = float3(Hash31S(cell, 1u), Hash31S(cell, 2u), Hash31S(cell, 3u)) * 0.6 + 0.2;
            float  d    = length(f - c);
            float  s    = smoothstep(0.16, 0.0, d) * (0.4 + 0.6 * frac(h * 37.0));
            s *= 0.75 + 0.25 * sin(time * (2.0 + h * 3.0) + h * 50.0);
            float3 tint = lerp(float3(1.0, 0.85, 0.7), float3(0.75, 0.85, 1.0), frac(h * 91.0));
            col += tint * s * stars * smoothstep(-0.02, 0.12, up);
        }
    }

    // ---- moon: a lit sphere, the sun decides which side
    if (moonLvl > 0.001)
    {
        float cm = dot(r, moonDir);
        const float mr = 0.022;                               // angular radius, radians
        if (cm > cos(mr * 2.2))
        {
            float3 rt  = normalize(cross(float3(0, 1, 0), moonDir) + float3(1e-5, 0, 0));
            float3 up2 = cross(moonDir, rt);
            float2 m   = float2(dot(r, rt), dot(r, up2)) / sin(mr);
            float  d2  = dot(m, m);
            float3 nrm = rt * m.x + up2 * m.y - moonDir * sqrt(max(1.0 - d2, 0.0));   // faces the viewer
            float  lit = smoothstep(-0.05, 0.25, dot(normalize(nrm), sunDir));
            float  maria = 0.72 + 0.28 * Noise2(m * 3.5 + 4.0);
            float3 mc  = lerp(float3(0.02, 0.025, 0.04), float3(1.0, 0.97, 0.90) * maria, lit);
            float  edge = smoothstep(1.0, 0.93, sqrt(d2));
            float  vis  = moonLvl * (1.0 - overcast * 0.9) * lerp(1.0, 0.55, daylight);
            col = lerp(col, mc, edge * vis);
        }
        col += float3(0.45, 0.55, 0.80) * pow(saturate(cm), 300.0) * 0.14 * moonLvl * illum * (1.0 - daylight) * (1.0 - overcast);
    }

    // ---- sun disc (clouds below will cover it)
    const float sr = 0.020;
    float disc = smoothstep(cos(sr * 1.25), cos(sr * 0.95), cs) * smoothstep(-0.03, 0.0, up);
    col += sunCol * disc * 3.0 * daylight * clear;

    // ---- clouds: one layer on a plane overhead, lit from the side the sun is on
    if (cover > 0.01 && up > 0.0)
    {
        float  h   = max(up + 0.12, 0.05);
        float2 p   = (r.xz / h) * 0.9 + float2(time * drift * 0.06, time * drift * 0.025) + 11.0;
        float  n   = Fbm(p);
        float  thr = lerp(0.78, 0.30, cover);
        float  soft = lerp(0.35, 0.10, dens);
        float  a   = smoothstep(thr, thr + soft, n) * smoothstep(0.0, 0.16, up);

        float2 toSun  = normalize(sunDir.xz + float2(1e-4, 0.0)) * 0.10;
        float  n2     = Fbm(p + toSun);
        float  shade  = saturate(0.5 + (n - n2) * 5.0);
        float  body   = saturate((n - thr) / (soft + 0.25));
        float3 cc     = lerp(cShade, cLit, shade * (1.0 - 0.55 * body * dens));
        cc += cLit * pow(saturate(cs), 8.0) * (1.0 - a * 0.5) * 0.35 * daylight;      // silver lining toward the sun
        a *= lerp(0.55, 1.0, dens);
        col = lerp(col, cc, a);
        col += flash * 0.9 * a * float3(0.75, 0.80, 1.0);                            // lightning lights the clouds from inside
    }

    col += float3(0.70, 0.75, 0.95) * flash * 0.35 * (0.4 + 0.6 * (1.0 - saturate(up)));
    col += (Ign(i.Pos.xy) - 0.5) / 255.0;                                            // dither: no banding in the gradient
    return float4(saturate(col), 1.0);
}
)SKY";

// ================================================================================================================================================================================
// WEATHER (fog + rain + snow). Two passes, built so that the expensive part runs at a FRACTION of the canvas resolution:
//
//   kPrecipPS   rain and snow ONLY, drawn into a small offscreen RGBA16F target (canvas size / g_FxP[12].w on each axis, no MSAA). Premultiplied colour + alpha. This is the ray march
//               through the flake grid, the only expensive thing in the Sky clip. At the default scale of 2 it shades a quarter of the pixels, at 3 a ninth.
//   kWeatherPS  full resolution, blended over the canvas: the fog (cheap, analytic, needs the exact depth so object silhouettes stay crisp) + the small precipitation target, bilinear
//               upsampled. g_FxP[12].w = 0 means "no precipitation": the small target is not read.
//
// g_FxP[12].w (renderer owned, set in SRRenderer::UploadSky) = the scale of the small target.
// ================================================================================================================================================================================
inline constexpr const char* kSkyWeatherCommon = R"SKY(
#if SAMPLES > 1
Texture2DMS<float> g_Depth;
#else
Texture2D<float> g_Depth;
#endif

uint3 DepthSize()
{
    uint w, h, s;
#if SAMPLES > 1
    g_Depth.GetDimensions(w, h, s);
#else
    g_Depth.GetDimensions(w, h);
#endif
    return uint3(w, h, 1u);
}

// The nearest depth of all the samples of one canvas pixel (MSAA: the nearest of the samples, so an object edge counts as the object)
float DepthAt(int2 p)
{
    float depth = 1.0;
#if SAMPLES > 1
    [unroll] for (int s = 0; s < SAMPLES; ++s)
        depth = min(depth, g_Depth.Load(p, s));
#else
    depth = g_Depth.Load(int3(p, 0));
#endif
    return depth;
}

// World units from the camera of what the depth buffer holds at this pixel
float SceneDist(float2 uv, float depth)
{
    if (g_FxP[12].z > 0.5)
    {
        float4x4 inv = float4x4(g_FxP[14], g_FxP[15], g_FxP[16], g_FxP[17]);
        float4   p   = mul(float4(NdcOf(uv), depth, 1.0), inv);
        return length(p.xyz / p.w - g_FxP[13].xyz);
    }
    float d = g_FxP[9].w;                                      // perspective: depth = 0.9 - 0.1 * z / (d - z), see RenderCanvas.cpp
    if (d > 0.0)
        return d / (10.0 * max(1.0 - depth, 1e-6));
    return 10.0 + (depth - 0.5) * 100.0;                       // orthographic camera: depth is linear in z
}

// ---- rain and snow: real particles in WORLD space ---------------------------------------------------------------------------------------------------------------------------
// The weather is a cloud of flakes / drops that lives in the world, not a picture stuck to the screen. The world is cut into a grid of cells; every cell holds a few flakes at fixed
// jittered places (hashed from the cell's integer address: nothing is stored, the grid is endless). The pixel's ray is walked through the grid cell by cell (Amanatides-Woo), nearest first,
// and every flake it passes close to is composited front to back. So: a moving camera sees real parallax (near flakes sweep by, far ones crawl), flakes shrink with distance by
// perspective, objects hide the flakes behind them (a flake only counts when it is nearer than what the depth buffer holds), and a flake is lit by the sky like the rest of the scene.
// Motion: the grid is not moved, the RAY is: the flakes fall by shifting the ray's origin by -velocity * time (the same thing seen from the flakes' own frame), so a flake never
// changes cell and nothing pops. All sizes are in metres (g_FxP[11].w = world units per metre).
//
// COST: this runs for every pixel of the small target, up to kSteps cells per pixel, three flakes per cell. The hash is therefore ONE pcg3d (3 results from ~20 integer operations) per flake
// to decide "is there a flake and how big", and a second one only for the flakes that exist, instead of nine chained scalar hashes per flake as before.

// pcg3d (Jarzynski & Olano, "Hash Functions for GPU Rendering"): three well mixed 32 bit values from three
uint3 Pcg3(uint3 v)
{
    v = v * 1664525u + 1013904223u;
    v.x += v.y * v.z;  v.y += v.z * v.x;  v.z += v.x * v.y;
    v ^= v >> 16u;
    v.x += v.y * v.z;  v.y += v.z * v.x;  v.z += v.x * v.y;
    return v;
}

float3 U01(uint3 h)
{
    return float3(h >> 8u) * (1.0 / 16777216.0);
}

// Closest distance between the ray o + t r (r unit length) and the segment a + s e, s in 0..1. `t` is where on the ray that is (negative: behind the eye)
float RaySegDist(float3 o, float3 r, float3 a, float3 e, out float t)
{
    float3 w0 = o - a;
    float  b  = dot(r, e);
    float  c  = dot(e, e);
    float  d  = dot(r, w0);
    float  f  = dot(e, w0);
    float  den = c - b * b;
    float  s   = den > 1e-9 ? saturate((f - b * d) / den) : 0.0;
    t = s * b - d;
    return length(w0 + r * t - e * s);
}

// How much of the pixel a flake of world radius `rw` at distance `t` covers when the ray passes `d` from its centre. A flake smaller than a pixel is drawn one pixel big and
// dimmed by the ratio, so far flakes shimmer less and stay a faint dust instead of vanishing or popping.
float FlakeCover(float d, float rw, float t, float pixAng, float softness)
{
    float pw   = max(t * pixAng, 1e-5);                 // world size of one pixel at this distance
    float re   = max(rw, pw * 0.75);
    float soft = max(pw, re * softness);
    float cov  = saturate((re - d) / soft + 0.5);
    return cov * cov * (3.0 - 2.0 * cov) * min(1.0, rw / re);
}

// Distance from p to the segment a-b
float SdSeg(float2 p, float2 a, float2 b)
{
    float2 pa = p - a, ba = b - a;
    float  h  = saturate(dot(pa, ba) / dot(ba, ba));
    return length(pa - ba * h);
}

// Walks the ray (origin o, unit direction r) through the flake grid and composites the flakes whose closest point lies between tMin and tMax (world units from the eye) over (acc = premultiplied
// colour, accA = alpha), front to back. kSteps = the most cells it visits.
//   rainMode: streaks (a drop's motion blur) instead of round flakes.  amount 0..1: how many cells hold flakes.  vel: the way the flakes move, metres per second (world axes).
//   shaped: snow only. A flake that covers enough pixels is drawn as a six armed ice crystal (tumbling), smaller ones fade to the plain soft dot.
void MarchPrecip(float3 o, float3 r, float tMin, float tMax, int kSteps, bool shaped, float pixAng, float timeS, bool rainMode, float amount, float3 vel, float3 col, inout float3 acc, inout float accA)
{
    float       M      = g_FxP[11].w;
    float       cellW  = (rainMode ? 1.5 : 1.1) * M;
    float3      ow     = o - vel * M * timeS;           // the ray as the falling flakes see it
    float3      p      = ow / cellW;
    int3        cell   = (int3)floor(p);
    float3      pos    = step(0.0, r);                  // 1 where the ray moves toward +, 0 toward -
    int3        sgn    = int3(pos * 2.0 - 1.0);
    float3      inv    = 1.0 / max(abs(r), 1e-6);
    float3      frc    = p - float3(cell);
    float3      tNext  = lerp(frc, 1.0 - frc, pos) * inv;   // distance (in cells) to the first cell wall on each axis
    float3      dirV   = normalize(vel);
    float       tCur   = 0.0;
    uint        baseSalt = rainMode ? 101u : 0u;
    float       range  = 20.0 * M;                      // the weather thins out with distance (and is gone at the end of the walk)
    float       tMaxCells = tMax / cellW;               // the walk's end in cell units (one compare per step instead of a multiply)
    const float sway   = 0.0708 * M;                    // the most a snowflake flutters (0.05 on x and on z)
    float3      sideU  = normalize(cross(r, abs(r.y) < 0.99 ? float3(0, 1, 0) : float3(1, 0, 0)));   // the picture plane's axes, for the crystal's shape
    float3      sideV  = cross(r, sideU);

    [loop] for (int n = 0; n < kSteps; ++n)
    {
        if (tCur > tMaxCells || accA > 0.97)
            break;

        // a cell the ray has left before tMin holds nothing that is wanted: do not even hash it (the flake lies inside its cell, so its closest point is within a flake of the ray's stretch through it)
        float exitT = min(tNext.x, min(tNext.y, tNext.z)) * cellW;
        if (exitT + 0.2 * M >= tMin)
        {
            uint3 cu = (uint3)cell;
            [unroll] for (int k = 0; k < 3; ++k)
            {
                uint3  key = uint3(cu.x, cu.y, cu.z + (baseSalt + (uint)k * 7u) * 2654435761u);
                float3 a   = U01(Pcg3(key));                 // x: is there a flake, y: its size, z: its flutter phase
                if (a.x >= amount)
                    continue;

                float3 j  = U01(Pcg3(key ^ uint3(0x68E31DA4u, 0xB5297A4Du, 0x1B56C4E9u)));
                float  sz = a.y;
                float3 c0 = (float3(cell) + 0.15 + 0.7 * j) * cellW;  // where the flake is, in the flakes' own frame

                float t = 0.0, d = 1e9, rw = 0.0, cov = 0.0;
                if (rainMode)
                {
                    float3 e = -dirV * (0.22 + 0.22 * sz) * M;                  // the streak trails behind the drop
                    d  = RaySegDist(ow, r, c0, e, t);
                    rw = (0.0035 + 0.0035 * sz) * M;
                    if (t > tMin && t < tMax)
                        cov = FlakeCover(d, rw, t, pixAng, 0.25) * 0.55;
                }
                else
                {
                    rw = (0.010 + 0.016 * sz) * M;

                    // CHEAP REJECT before the flutter (sin, cos) and the coverage maths: the flake sways by at most `sway`, so if the ray misses the UNswayed flake by more
                    // than the farthest the flake's shape can reach plus that sway, the flake cannot touch this pixel. Exact: it only skips work that would give zero.
                    // On a GPU a warp runs the expensive part when ANY of its pixels needs it, so a rare, cheap test here keeps the other ~97 % of the flake slots cheap.
                    float3 w0  = c0 - ow;
                    float  t0  = dot(w0, r);
                    float3 pr0 = w0 - r * t0;
                    float  pwU = max((t0 + sway) * pixAng, 1e-5);               // the largest pixel footprint this flake can have
                    float  cut = 1.25 * max(rw * 1.4, 0.75 * pwU) + 0.5 * pwU + sway;   // the crystal's arms reach 1.4 rw; FlakeCover is 0 beyond 1.25 re + 0.5 pw
                    if (t0 < -sway || t0 + sway < tMin || t0 > tMax + sway || dot(pr0, pr0) > cut * cut)
                        continue;

                    float ph = a.z * 6.2831853;
                    c0.xz += float2(sin(timeS * 1.4 + ph), cos(timeS * 1.1 + ph * 1.7)) * (0.05 * M);   // flutter
                    float3 w = c0 - ow;
                    t = dot(w, r);
                    if (t > tMin && t < tMax)
                    {
                        float3 pr = w - r * t;
                        d   = length(pr);
                        cov = FlakeCover(d, rw, t, pixAng, 0.5) * 0.95;

                        // an ice crystal (dendrite): a hexagonal core, six arms with two pairs of side branches, tumbling slowly. Only where the flake is big enough on screen to show it
                        // (radius > ~2.5 px), blended in from there. Drawn in units of rw in the plane facing the ray; 6 fold symmetry by folding the angle into half a sector.
                        float pw     = max(t * pixAng, 1e-5);
                        float shapeA = shaped ? saturate((rw / pw - 2.5) / 3.0) : 0.0;
                        if (shapeA > 0.0)
                        {
                            float  ang = atan2(dot(pr, sideV), dot(pr, sideU)) + ph + timeS * (sz - 0.5) * 0.8;
                            float  af  = abs(frac(ang * 0.95492966) - 0.5) * 1.0471976;     // 0 on an arm's axis .. 30 degrees between two arms (frac: right for negative angles too)
                            float  dn  = d / rw;
                            float2 q   = dn * float2(cos(af), sin(af));
                            const float L = 1.3;
                            float sd = SdSeg(q, float2(0, 0), float2(L, 0)) - 0.09;                                     // the arm
                            sd = min(sd, SdSeg(q, float2(0.5 * L, 0), float2(0.5 * L + 0.24, 0.42)) - 0.06);           // the inner branch
                            sd = min(sd, SdSeg(q, float2(0.8 * L, 0), float2(0.8 * L + 0.15, 0.26)) - 0.05);           // the outer branch
                            sd = min(sd, dn - 0.26);                                                                    // the core
                            float soft = max(pw, 0.05 * rw);
                            float c2   = saturate(0.5 - sd * rw / soft);
                            c2   = c2 * c2 * (3.0 - 2.0 * c2);
                            cov  = lerp(cov, c2 * 0.97, shapeA);
                        }
                    }
                }

                if (cov > 0.0)
                {
                    float fade = smoothstep(0.12 * M, 0.5 * M, t) * exp(-t / range);   // not a blob in the lens, not a wall at the far end
                    float a2   = cov * fade;
                    acc  += (1.0 - accA) * col * a2;
                    accA += (1.0 - accA) * a2;
                }
            }
        }

        // the next cell the ray enters
        if (tNext.x <= tNext.y && tNext.x <= tNext.z)
        {
            cell.x += sgn.x; tCur = tNext.x; tNext.x += inv.x;
        }
        else if (tNext.y <= tNext.z)
        {
            cell.y += sgn.y; tCur = tNext.y; tNext.y += inv.y;
        }
        else
        {
            cell.z += sgn.z; tCur = tNext.z; tNext.z += inv.z;
        }
    }
}

// The rain and snow seen by one pixel between tLo and tHi metres' worth of distance. `depth` = the nearest depth of the pixel (or of its block), uv = where its ray goes.
void Precip(float2 uv, float depth, float tLo, float tHi, int kSteps, bool shaped, out float3 pacc, out float pa)
{
    bool   isSky  = depth >= 0.99999;
    float  dist   = isSky ? 1e4 : SceneDist(uv, depth);
    float3 r      = SkyRay(uv);
    float  time   = g_FxP[6].w;
    float  flash  = g_FxP[8].w;
    float  rain   = g_FxP[11].x;
    float  snow   = g_FxP[11].y;
    float  wind   = g_FxP[11].z;
    float3 eye    = g_FxP[13].xyz;
    float  pixAng = max(length(ddx(r)), length(ddy(r)));                    // the angle one pixel of the target covers
    float  M      = g_FxP[11].w;
    float  reach  = (rain > 0.001 ? 26.0 : 22.0) * M;
    float  tMax   = min(isSky ? reach : min(dist, reach), tHi);             // an object hides the flakes behind it
    float3 rainCol = lerp(g_FxP[4].xyz, float3(1, 1, 1), 0.55) + flash;
    float3 snowCol = lerp(float3(1, 1, 1), g_FxP[4].xyz, 0.15) + flash * 0.5;

    pacc = float3(0, 0, 0);
    pa   = 0.0;
    if (tMax <= tLo)
        return;
    if (rain > 0.001)
        MarchPrecip(eye, r, tLo, tMax, kSteps, false, pixAng, time, true, rain * 0.85, float3(wind * 4.0, -9.0, 0.0), rainCol, pacc, pa);
    if (snow > 0.001)
        MarchPrecip(eye, r, tLo, tMax, kSteps, shaped, pixAng, time, false, snow * 0.8, float3(wind * 2.5, -1.3, 0.0), snowCol, pacc, pa);
}
)SKY";

// Pass 1: the FAR rain and snow (everything farther than the near distance, see kWeatherPS) into the small target. One pixel of it stands for a block of scale x scale canvas pixels: the block's
// NEAREST depth decides how far the flakes may go (an object hides the flakes behind it; taking the nearest keeps flakes from ever being drawn over an object's edge).
// Far flakes are a few pixels at most, so the lower resolution costs them nothing; this is where the long walks through the grid are.
inline constexpr const char* kPrecipPS = R"SKY(
float4 main(in PSIn i) : SV_TARGET
{
    const int  scale = max((int)(g_FxP[12].w + 0.5), 1);
    uint3      dsz   = DepthSize();
    int2       maxP  = int2((int)dsz.x - 1, (int)dsz.y - 1);
    int2       base  = int2(i.Pos.xy) * scale;

    float depth = 1.0;
    [loop] for (int y = 0; y < scale; ++y)
        [loop] for (int x = 0; x < scale; ++x)
            depth = min(depth, DepthAt(min(base + int2(x, y), maxP)));

    float2 uv   = (float2(i.Pos.xy) + 0.5) * (float)scale / float2(dsz.xy);   // the middle of the block, in canvas uv
    float  tNear = scale > 1 ? 6.0 * g_FxP[11].w : 0.0;                        // scale 1 = the whole walk at full resolution

    float3 pacc;
    float  pa;
    Precip(uv, depth, tNear, 1e9, 48, false, pacc, pa);
    return float4(pacc, pa);   // premultiplied
}
)SKY";

// Pass 2, full resolution, blended over the canvas: the fog, the NEAR rain and snow (the first 6 metres: few cells, so cheap, and these are the big flakes that must be sharp and shaped like
// crystals) and the far ones from the small target, upsampled (bilinear on premultiplied values).
// (g_TexA = the small target, g_Sampler = linear clamp)
inline constexpr const char* kWeatherPS = R"SKY(
float4 main(in PSIn i) : SV_TARGET
{
    int2  p     = int2(i.Pos.xy);
    float depth = DepthAt(p);

    bool   isSky  = depth >= 0.99999;
    float  dist   = isSky ? 1e4 : SceneDist(i.UV, depth);
    float3 r      = SkyRay(i.UV);
    float  flash  = g_FxP[8].w;

    float3 acc  = float3(0, 0, 0);   // premultiplied colour
    float  accA = 0.0;

    // ---- fog: farther = thicker; the sky itself only fogs near the horizon
    float fd = g_FxP[10].w;
    if (fd > 0.0)
    {
        float fa = isSky ? (1.0 - exp(-fd * 120.0)) * exp(-max(r.y, 0.0) * 4.0) : 1.0 - exp(-fd * dist);
        float3 fc = g_FxP[10].xyz + flash * 0.4;
        acc  = fc * fa;
        accA = fa;
    }

    // ---- rain and snow: the near part here at full resolution, the far part from the small target (kPrecipPS), both over the fog
    float scale = g_FxP[12].w;
    if (scale > 0.5)
    {
        float3 nacc = float3(0, 0, 0);
        float  na   = 0.0;
        if (scale > 1.5)
            Precip(i.UV, depth, 0.0, 6.0 * g_FxP[11].w, 16, true, nacc, na);

        uint lw, lh;
        g_TexA.GetDimensions(lw, lh);
        float2 luv = i.Pos.xy / (scale * float2(lw, lh));                   // canvas pixel centre -> small target uv (one small texel = scale canvas pixels)
        float4 pr  = g_TexA.SampleLevel(g_Sampler, luv, 0);

        float3 pacc = nacc + pr.rgb * (1.0 - na);                           // near over far
        float  pa   = na + pr.a * (1.0 - na);
        acc  = pacc + acc * (1.0 - pa);
        accA = pa + accA * (1.0 - pa);
    }

    float3 rgb = accA > 1e-5 ? acc / accA : float3(0, 0, 0);
    return float4(saturate(rgb), saturate(accA));
}
)SKY";
