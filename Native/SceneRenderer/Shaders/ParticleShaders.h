// ParticleShaders.h: HLSL of the GPU particle pass (SR_AddParticles). One instanced draw per cloud: 6 vertices (two triangles) per particle, the particle itself is the per instance vertex
// (ParticleInstance in Internal/Types.h). The vertex shader makes a camera facing quad around the particle's world position; the pixel shader draws a soft round, lit puff with procedural
// cloudy detail (no texture), so nothing is rasterized or uploaded by the CPU.
#pragma once

inline constexpr const char* kParticleVS = R"(
cbuffer ParticleConstants
{
    float4x4 g_Camera;  // world -> clip (row vectors), the matrix the meshes use
    float4   g_Right;   // xyz: world direction of the screen's +x
    float4   g_Up;      // xyz: world direction of the screen's +y
    float4   g_Params;  // x: falloff exponent, y: wispiness, z: layer opacity, w: 1 = additive
    float4   g_Params2;
};

struct VSIn
{
    float4 PosRadius   : ATTRIB0;
    float4 RotAlphaTex : ATTRIB1;
    float4 Color       : ATTRIB2;
    float4 Motion      : ATTRIB3;   // xyz: world velocity (direction), w: streak length (multiple of the radius, 1 = round)
    uint   VertexId    : SV_VertexID;
};

struct PSIn
{
    float4 Pos   : SV_POSITION;
    float2 UV    : TEXCOORD0;   // -1..1 across the puff, already turned by the particle's rotation
    float4 Color : COLOR0;      // rgb colour, a = the particle's alpha
    float2 Tex   : TEXCOORD1;   // where in the noise this particle looks
    float2 Local : TEXCOORD2;   // -1..1 across the quad in SCREEN space (not turned): the light comes from a fixed direction on screen
};

static const float2 kCorner[6] = {
    float2(-1.0, -1.0), float2(1.0, -1.0), float2(1.0, 1.0),
    float2(-1.0, -1.0), float2(1.0, 1.0), float2(-1.0, 1.0)
};

void main(in VSIn i, out PSIn o)
{
    float2 c     = kCorner[i.VertexId % 6u];

    // Shrink the quad to where the puff can still show. The brightest pixel of a puff is its alpha x the layer opacity x the most the cloudy detail can lift it (1 + 0.6 wispiness); the soft edge falls
    // off as (1 - r^2)^exponent, so beyond r^2 = 1 - (threshold / brightest)^(1 / exponent) nothing reaches the 8 bit canvas (a puff that never gets there collapses to nothing). The pixel shader still
    // sees the same 0..1 puff coordinates, so every visible pixel is exactly what it was: only pixels that were blended invisibly are no longer shaded.
    float peak = i.RotAlphaTex.y * g_Params.z * (1.0 + 0.6 * g_Params.y);
    float cut2 = 1.0 - pow(saturate(0.0012 / max(peak, 1e-6)), 1.0 / max(g_Params.x, 0.05));
    float cut  = sqrt(saturate(cut2));
    c *= cut;
    o.Local = c;

    // A streak (rain, fast sparks): the quad is stretched along the particle's motion as the camera sees it. A particle that flies straight at or away from the camera has no sideways motion on screen,
    // so it keeps a round puff; one that flies across the screen gets the full length.
    float3 axU = g_Right.xyz;
    float3 axV = g_Up.xyz;
    float  len = 1.0;
    if (i.Motion.w > 1.0001)
    {
        float2 d  = float2(dot(i.Motion.xyz, g_Right.xyz), dot(i.Motion.xyz, g_Up.xyz));
        float  dl = length(d);
        float  vl = length(i.Motion.xyz);
        if (dl > 1e-6 && vl > 1e-6)
        {
            d  /= dl;
            axU = d.x * g_Right.xyz + d.y * g_Up.xyz;
            axV = -d.y * g_Right.xyz + d.x * g_Up.xyz;
            len = 1.0 + (i.Motion.w - 1.0) * saturate(dl / vl);
        }
    }

    float3 world = i.PosRadius.xyz + (axU * (c.x * len) + axV * c.y) * i.PosRadius.w;
    o.Pos = mul(float4(world, 1.0), g_Camera);

    float cs = cos(i.RotAlphaTex.x);
    float sn = sin(i.RotAlphaTex.x);
    o.UV    = float2(c.x * cs - c.y * sn, c.x * sn + c.y * cs);
    o.Color = float4(i.Color.rgb, i.RotAlphaTex.y);
    o.Tex   = i.RotAlphaTex.zw;
}
)";

inline constexpr const char* kParticlePS = R"(
cbuffer ParticleConstants
{
    float4x4 g_Camera;
    float4   g_Right;
    float4   g_Up;
    float4   g_Params;
    float4   g_Params2;
};

struct PSIn
{
    float4 Pos   : SV_POSITION;
    float2 UV    : TEXCOORD0;
    float4 Color : COLOR0;
    float2 Tex   : TEXCOORD1;
    float2 Local : TEXCOORD2;
};

// Value noise on an INTEGER hash. (The first version hashed with frac(p * 123.34 ...) in float: the corner of a lattice cell is reached as (i + 1) from one cell and as i from the next, and a GPU
// compiler is free to fuse / reorder those float operations differently in each place, so two cells disagreed about their shared corner and the puff showed hard straight seams: the shards.
// With integer lattice coordinates every cell computes the very same bits for a corner.)
uint PHash(uint x)
{
    x ^= x >> 16;
    x *= 0x7feb352du;
    x ^= x >> 15;
    x *= 0x846ca68bu;
    x ^= x >> 16;
    return x;
}

float PLattice(int ix, int iy)
{
    uint h = PHash((asuint(ix) * 73856093u) ^ (asuint(iy) * 19349663u) ^ 0x9E3779B9u);
    return float(h >> 8) * (1.0 / 16777216.0);
}

float VNoise(float2 p)
{
    float2 fl = floor(p);
    float2 f  = p - fl;
    f = f * f * f * (f * (f * 6.0 - 15.0) + 10.0);
    int ix = (int)fl.x;
    int iy = (int)fl.y;
    float a = PLattice(ix, iy);
    float b = PLattice(ix + 1, iy);
    float c = PLattice(ix, iy + 1);
    float d = PLattice(ix + 1, iy + 1);
    return lerp(lerp(a, b, f.x), lerp(c, d, f.x), f.y);
}

// Five octaves, each turned a little against the last (so the bumps do not line up on one grid), stretched to roughly 0..1 (the CPU puff is built the same way, see ParticleRenderer.BuildPuff)
float Puff(float2 p)
{
    float sum  = 0.0;
    float amp  = 0.5;
    float norm = 0.0;
    [unroll]
    for (int k = 0; k < 5; ++k)
    {
        sum  += VNoise(p) * amp;
        norm += amp;
        p    = float2(p.x * 0.8 - p.y * 0.6, p.x * 0.6 + p.y * 0.8) * 2.03 + 17.1;
        amp *= 0.5;
    }
    return saturate((sum / norm - 0.28) / 0.44);
}

float4 main(in PSIn i) : SV_TARGET
{
    float r2 = dot(i.UV, i.UV);
    if (r2 >= 1.0)
        discard;

    // The cloudy detail eats into the rim where it is thin, so the outline is a ring of bumps instead of a perfect circle (it only ever removes, so the vertex shader's quad still holds every pixel)
    float w  = g_Params.y;
    float t  = 0.5;
    float re = r2;
    if (w > 0.0)
    {
        t  = Puff(i.UV * 1.6 + i.Tex * 13.7);
        re = r2 + w * 0.5 * max(0.0, 0.6 - t);
        if (re >= 1.0)
            discard;
    }

    float a = pow(saturate(1.0 - re), g_Params.x);
    if (w > 0.0)
        a *= 1.0 - w + w * t * 1.6;
    a = saturate(a * i.Color.a * g_Params.z);
    if (a <= 0.0005)
        discard;

    // Puffs that cover what is behind them are a little sphere lit from the upper left in front; glowing (additive) ones and plain discs are not. The numbers match ParticleRenderer.cs: keep both in step.
    float3 rgb = i.Color.rgb;
    float  lit = (g_Params.w > 0.5) ? 0.0 : smoothstep(0.1, 0.45, w);
    if (lit > 0.0)
    {
        float nz = sqrt(max(0.0, 1.0 - dot(i.Local, i.Local)));
        float d  = saturate(dot(float3(i.Local, nz), float3(-0.3522, 0.7547, 0.5535)) * 0.5 + 0.5 + (t - 0.5) * 0.35);
        rgb *= 1.0 - float3(0.45, 0.38, 0.20) * ((1.0 - d) * lit);
    }
    return float4(rgb, a);
}
)";

// ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------
// GPU DRIVEN EMITTER (SR_AddEmitter). No vertex buffer at all: the vertex shader gets only its instance number k, works out particle (First + k) in closed form from the emitter's few dozen numbers
// (EmitterConstants) and builds the same camera facing quad the cloud pass does. The pixel shader is kParticlePS. The formulas are the HLSL twin of ParticleSimulation3D (Maker.TryMake) in the host (C#): keep
// both in step (the hash, the value noise and every step of the particle's life).
// ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------
inline constexpr const char* kEmitterVS = R"(
cbuffer ParticleConstants
{
    float4x4 g_Camera;  // world -> clip (row vectors), the matrix the meshes use
    float4   g_Right;   // xyz: world direction of the screen's +x
    float4   g_Up;      // xyz: world direction of the screen's +y
    float4   g_Params;  // x: falloff exponent, y: wispiness, z: layer opacity, w: 1 = additive
    float4   g_Params2;
};

cbuffer EmitterConstants
{
    float4x4 g_World;   // emitter space -> world (row vectors)
    uint4    g_Idx;     // x: first particle number, y: how many, z: seed, w: shape (0 point, 1 line, 2 disc, 3 box, 7 box kept inside)
    float4   g_Time;    // x: seconds since the emitter started (prewarm included), y: 1 / rate, z: lifetime, w: lifetime variation
    float4   g_Emit;    // xyz: emitter centre (emitter space), w: emitter width
    float4   g_Emit2;   // x: emitter height, y: emitter depth, z: drag, w: turbulence
    float4   g_Air;     // xyz: terminal velocity (wind, buoyancy / drag), w: turbulence scale
    float4   g_Axis;    // xyz: launch axis, w: cos of the cone's half angle
    float4   g_Side;    // xyz: across the axis (in the picture plane), w: turbulence time
    float4   g_Motion;  // x: speed, y: speed variation, z: size at birth, w: size at death
    float4   g_Look;    // x: size variation, y: opacity, z: fade in, w: fade out
    float4   g_Col0;    // rgb: colour at birth, w: spin (radians per second)
    float4   g_Col1;    // rgb: colour at death, w: mean scale of g_World (a puff is round)
};

struct PSIn
{
    float4 Pos   : SV_POSITION;
    float2 UV    : TEXCOORD0;
    float4 Color : COLOR0;
    float2 Tex   : TEXCOORD1;
    float2 Local : TEXCOORD2;
};

static const float2 kCorner[6] = {
    float2(-1.0, -1.0), float2(1.0, -1.0), float2(1.0, 1.0),
    float2(-1.0, -1.0), float2(1.0, 1.0), float2(-1.0, 1.0)
};
static const float kTwoPi = 6.28318530717959;

uint EmHash(uint x)
{
    x ^= x >> 16;
    x *= 0x7feb352du;
    x ^= x >> 15;
    x *= 0x846ca68bu;
    x ^= x >> 16;
    return x;
}

// A repeatable random number 0..1 for (seed, particle, channel): bit for bit ParticleRenderer.Rand
float EmRand(uint seed, uint i, uint channel)
{
    uint h = EmHash((seed * 0x9E3779B1u) ^ EmHash(i * 0x85EBCA6Bu + channel * 0xC2B2AE35u));
    return float(h >> 8) * (1.0 / 16777216.0);
}

float EmLattice(int x, int y, int z, int salt)
{
    uint h = EmHash((asuint(x) * 73856093u) ^ (asuint(y) * 19349663u) ^ (asuint(z) * 83492791u) ^ (asuint(salt) * 2654435761u));
    return float(h >> 8) * (2.0 / 16777216.0) - 1.0;
}

float EmNoise3(float x, float y, float z, int salt)
{
    int ix = (int)floor(x), iy = (int)floor(y), iz = (int)floor(z);
    float fx = x - ix, fy = y - iy, fz = z - iz;
    float ux = fx * fx * (3.0 - 2.0 * fx), uy = fy * fy * (3.0 - 2.0 * fy), uz = fz * fz * (3.0 - 2.0 * fz);

    float c000 = EmLattice(ix, iy, iz, salt),         c100 = EmLattice(ix + 1, iy, iz, salt);
    float c010 = EmLattice(ix, iy + 1, iz, salt),     c110 = EmLattice(ix + 1, iy + 1, iz, salt);
    float c001 = EmLattice(ix, iy, iz + 1, salt),     c101 = EmLattice(ix + 1, iy, iz + 1, salt);
    float c011 = EmLattice(ix, iy + 1, iz + 1, salt), c111 = EmLattice(ix + 1, iy + 1, iz + 1, salt);

    float x00 = c000 + (c100 - c000) * ux, x10 = c010 + (c110 - c010) * ux;
    float x01 = c001 + (c101 - c001) * ux, x11 = c011 + (c111 - c011) * ux;
    float y0 = x00 + (x10 - x00) * uy, y1 = x01 + (x11 - x01) * uy;
    return y0 + (y1 - y0) * uz;
}

float EmNoise4(float x, float y, float z, float w, int salt)
{
    int iw = (int)floor(w);
    float fw = w - iw;
    float uw = fw * fw * (3.0 - 2.0 * fw);
    float a = EmNoise3(x, y, z, salt * 131 + iw);
    float b = EmNoise3(x, y, z, salt * 131 + iw + 1);
    return a + (b - a) * uw;
}

float EmSmooth(float e0, float e1, float x)
{
    float t = saturate((x - e0) / max(1e-6, e1 - e0));
    return t * t * (3.0 - 2.0 * t);
}

// One axis of keeping a particle inside its box (bit for bit ParticleRenderer.WrapIntoBox): v wrapped into the box of full length `size` round c, so what leaves one face comes back in
// through the opposite one. fade is 1 inside and falls to 0 at the faces. An axis with no length is left alone.
float EmWrap(float v, float c, float size, inout float fade)
{
    if (size <= 1e-5)
        return v;
    float rel = v - c;
    rel -= size * floor(rel / size + 0.5);
    float inside = 0.5 - abs(rel) / size;
    fade *= EmSmooth(0.0, 0.12, inside);
    return c + rel;
}

// Particle number `idx`: false when it is not alive (unborn, dead, invisible)
bool EmSimulate(uint idx, out float3 pos, out float radius, out float alpha, out float turn, out float3 color, out float2 tex)
{
    pos = float3(0.0, 0.0, 0.0);
    radius = 0.0;
    alpha = 0.0;
    turn = 0.0;
    color = float3(0.0, 0.0, 0.0);
    tex = float2(0.0, 0.0);

    uint  i   = idx & 0x7FFFFFFFu;
    uint  sd  = g_Idx.z;
    float age = g_Time.x - float(idx) * g_Time.y;
    if (age < 0.0)
        return false;
    float life = max(0.05, g_Time.z * (1.0 + g_Time.w * (EmRand(sd, i, 0u) * 2.0 - 1.0)));
    if (age >= life)
        return false;

    // where it is born
    float3 e = g_Emit.xyz;
    float  ra = EmRand(sd, i, 1u), rb = EmRand(sd, i, 2u);
    if (g_Idx.w == 1u)
    {
        e.x += (ra - 0.5) * g_Emit.w;
    }
    else if (g_Idx.w == 2u)
    {
        float rad = sqrt(ra) * 0.5 * g_Emit.w;
        float ang = rb * kTwoPi;
        e.x += cos(ang) * rad;
        e.z += sin(ang) * rad;
    }
    else if (g_Idx.w == 3u || g_Idx.w == 7u)
    {
        e.x += (ra - 0.5) * g_Emit.w;
        e.y += (rb - 0.5) * g_Emit2.x;
        e.z += (EmRand(sd, i, 14u) - 0.5) * g_Emit2.y;
    }

    // launch direction: a uniform point of the cone's cap, then speed
    float  cosT  = 1.0 - EmRand(sd, i, 3u) * (1.0 - g_Axis.w);
    float  sinT  = sqrt(max(0.0, 1.0 - cosT * cosT));
    float  phi   = EmRand(sd, i, 11u) * kTwoPi;
    float3 dir   = g_Axis.xyz * cosT + (g_Side.xyz * cos(phi) + float3(0.0, 0.0, 1.0) * sin(phi)) * sinT;
    float  speed = g_Motion.x * (1.0 + g_Motion.y * (EmRand(sd, i, 4u) * 2.0 - 1.0));
    float3 v0    = dir * speed;

    // drag turns the launch velocity into the air's: x(t) = x0 + vT t + (v0 - vT)(1 - e^-kt)/k
    float  k      = g_Emit2.z;
    float  travel = (1.0 - exp(-k * age)) / k;
    float3 p      = e + g_Air.xyz * age + (v0 - g_Air.xyz) * travel;

    // the swirling air
    float turb = g_Emit2.w;
    if (turb > 0.0)
    {
        float ramp = 1.0 - exp(-age * 3.0);
        float ts   = g_Air.w;
        float sx = p.x * ts, sy = p.y * ts, sz = p.z * ts;
        p.x += EmNoise4(sx, sy, sz, g_Side.w, 11) * turb * ramp;
        p.y += EmNoise4(sx + 31.7, sy - 17.3, sz + 7.9, g_Side.w, 23) * turb * ramp;
        p.z += EmNoise4(sx - 13.1, sy + 5.3, sz - 29.4, g_Side.w, 37) * turb * ramp;
    }

    // a box that keeps its particles inside: what leaves one face comes back through the opposite one, fading near the faces
    float boxFade = 1.0;
    if (g_Idx.w == 7u)
    {
        p.x = EmWrap(p.x, g_Emit.x, g_Emit.w, boxFade);
        p.y = EmWrap(p.y, g_Emit.y, g_Emit2.x, boxFade);
        p.z = EmWrap(p.z, g_Emit.z, g_Emit2.y, boxFade);
        if (boxFade <= 0.0005)
            return false;
    }

    float f = age / life;
    radius = lerp(g_Motion.z, g_Motion.w, f) * (1.0 + g_Look.x * (EmRand(sd, i, 5u) * 2.0 - 1.0));
    if (radius <= 1e-4)
        return false;

    float fadeIn  = g_Look.z > 0.0001 ? EmSmooth(0.0, g_Look.z, f) : 1.0;
    float fadeOut = g_Look.w > 0.0001 ? 1.0 - EmSmooth(1.0 - g_Look.w, 1.0, f) : 1.0;
    alpha = g_Look.y * fadeIn * fadeOut * boxFade;
    if (alpha <= 0.0005)
        return false;

    turn  = EmRand(sd, i, 6u) * kTwoPi + g_Col0.w * age * (0.5 + EmRand(sd, i, 7u));
    float shade = 0.94 + 0.12 * EmRand(sd, i, 8u);
    color = min(float3(1.0, 1.0, 1.0), (g_Col0.xyz + (g_Col1.xyz - g_Col0.xyz) * f) * shade);
    tex   = float2(EmRand(sd, i, 9u), EmRand(sd, i, 10u));
    pos   = p;
    return true;
}

void main(in uint vertexId : SV_VertexID, in uint instanceId : SV_InstanceID, out PSIn o)
{
    o.Pos   = float4(0.0, 0.0, 2.0, 1.0);   // outside the depth range: a dead particle draws nothing
    o.UV    = float2(0.0, 0.0);
    o.Color = float4(0.0, 0.0, 0.0, 0.0);
    o.Tex   = float2(0.0, 0.0);
    o.Local = float2(0.0, 0.0);

    if (instanceId >= g_Idx.y)
        return;

    float3 pos, color;
    float  radius, alpha, turn;
    float2 tex;
    if (!EmSimulate(g_Idx.x + instanceId, pos, radius, alpha, turn, color, tex))
        return;

    float2 c = kCorner[vertexId % 6u];

    // Shrink the quad to where the puff can still show (see kParticleVS)
    float peak = alpha * g_Params.z * (1.0 + 0.6 * g_Params.y);
    float cut2 = 1.0 - pow(saturate(0.0012 / max(peak, 1e-6)), 1.0 / max(g_Params.x, 0.05));
    c *= sqrt(saturate(cut2));
    o.Local = c;

    float3 world = mul(float4(pos, 1.0), g_World).xyz + (g_Right.xyz * c.x + g_Up.xyz * c.y) * (radius * g_Col1.w);
    o.Pos = mul(float4(world, 1.0), g_Camera);

    float cs = cos(turn);
    float sn = sin(turn);
    o.UV    = float2(c.x * cs - c.y * sn, c.x * sn + c.y * cs);
    o.Color = float4(color, alpha);
    o.Tex   = tex;
}
)";

// ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------
// PICTURE EMITTER (Stage 09, SR_SetLastEmitterPicture): the same emitter, but a particle is BORN at a pixel of a picture (a clip's picture, optionally its depth and matte) and takes its colour.
// The pipeline's vertex shader is kSparkyFront (SparkyFront.gen.h: the very text the dissolvefront effect compiles) + kEmitterVS with its `main` renamed MainClassic (left in, never called) + the block below, so the
// shared hash / noise / look code exists once and the classic emitter shader is untouched (ParticlePipeline.cpp builds the text).
//
// WHERE a particle is born. Particle i is born at emitter time i / rate. The front's progress at that moment is pb = saturate((i / rate - RevealT0) * RevealInv). With a front (mode 1..3) the particle is born ON the front:
// up to 8 tries, each picks a point along the front line (SpFrontPoint, q from the hash) and accepts it with the probability of the picture's weight there (alpha / luma / matte / edge), so the density follows the
// subject. A particle with no accepted try, or born before the front starts or after it ended, is simply not alive (raise Rate for a sparse subject). Without a front (mode 0) the 8 tries are uniform over the picture
// and the particle lives its whole life. ASSEMBLE (flag 2) runs the same life backwards: the particle ARRIVES at its pixel at the end of its life, the front is read at the arrival time and it flies in along the free
// trajectory played backwards. Nothing is stored and nothing is read back: every number is a function of the particle's number, the emitter's numbers and the picture (scrubbing and export give the same particles).
// ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------
inline constexpr const char* kEmitterPictureVSAdd = R"(

cbuffer PictureConstants
{
    float4 g_POrigin;  // xyz: emitter space position of picture uv (0, 0) (top left); w: weight (0 alpha, 1 luma, 2 matte, 3 edge)
    float4 g_PAxisU;   // xyz: emitter space vector for +1 in u (across the picture); w: flags: 1 colour from the picture, 2 assemble, 4 depth bound, 8 matte bound, 16 matte is the picture's alpha
    float4 g_PAxisV;   // xyz: emitter space vector for +1 in v (down the picture); w: depth: emitter units of Z over the depth picture's range (0 = flat)
    float4 g_PSize;    // x, y: colour picture size in pixels, z: picture aspect (w / h), w: reserved
    float4 g_PFront;   // x: front mode (0 none, 1 sweep, 2 organic sweep, 3 radial), y: angle (radians), z: roughness, w: noise scale
    float4 g_PFront2;  // x: softness (edge width), y: seed, z: reveal start on the emitter's clock (seconds, prewarm included), w: 1 / reveal seconds
};

Texture2D g_PicColor;
Texture2D g_PicDepth;
Texture2D g_PicMatte;

float EmPicLuma(float3 c)
{
    return dot(c, float3(0.2126, 0.7152, 0.0722));
}

float EmPicWeight(float2 uv)
{
    int2   sz = max((int2)g_PSize.xy, int2(1, 1));
    int2   px = clamp((int2)(uv * g_PSize.xy), int2(0, 0), sz - 1);
    uint   fl = (uint)(g_PAxisU.w + 0.5);
    int    m  = (int)(g_POrigin.w + 0.5);
    float4 c  = g_PicColor.Load(int3(px, 0));
    if (m == 0)
        return c.a;
    if (m == 2)
    {
        if ((fl & 8u) != 0u)
        {
            uint mw, mh;
            g_PicMatte.GetDimensions(mw, mh);
            return g_PicMatte.Load(int3(clamp((int2)(uv * float2(mw, mh)), int2(0, 0), int2((int)mw - 1, (int)mh - 1)), 0)).r;
        }
        return c.a;   // flag 16 or nothing bound: the picture's own alpha is the matte
    }
    float luma = EmPicLuma(c.rgb);
    if (m == 1)
        return luma * c.a;
    // edge: how fast the alpha / luma changes across one texel
    float4 cx = g_PicColor.Load(int3(clamp(px + int2(1, 0), int2(0, 0), sz - 1), 0));
    float4 cy = g_PicColor.Load(int3(clamp(px + int2(0, 1), int2(0, 0), sz - 1), 0));
    float  g  = abs(cx.a - c.a) + abs(cy.a - c.a) + 0.5 * (abs(EmPicLuma(cx.rgb) - luma) + abs(EmPicLuma(cy.rgb) - luma));
    return saturate(g * 6.0) * c.a;
}

// Particle number `idx` born from the picture: false when it is not alive
bool EmSimulatePicture(uint idx, out float3 pos, out float radius, out float alpha, out float turn, out float3 color, out float2 tex)
{
    pos = float3(0.0, 0.0, 0.0);
    radius = 0.0;
    alpha = 0.0;
    turn = 0.0;
    color = float3(0.0, 0.0, 0.0);
    tex = float2(0.0, 0.0);

    uint  i        = idx & 0x7FFFFFFFu;
    uint  sd       = g_Idx.z;
    uint  fl       = (uint)(g_PAxisU.w + 0.5);
    bool  assemble = (fl & 2u) != 0u;
    float age      = g_Time.x - float(idx) * g_Time.y;
    if (age < 0.0)
        return false;
    float life = max(0.05, g_Time.z * (1.0 + g_Time.w * (EmRand(sd, i, 0u) * 2.0 - 1.0)));
    if (age >= life)
        return false;

    // the moment the front is read: the birth (disintegrate) or the arrival at the end of the life (assemble)
    int   fmode  = (int)(g_PFront.x + 0.5);
    float tFront = float(idx) * g_Time.y + (assemble ? life : 0.0);
    float pb     = saturate((tFront - g_PFront2.z) * g_PFront2.w);
    if (fmode > 0 && (tFront < g_PFront2.z || pb >= 1.0))
        return false;

    float aspect = max(g_PSize.z, 0.01);
    float soft   = max(g_PFront2.x, 0.001);
    float thr    = clamp(SpFrontThreshold(pb, soft), 0.0, 1.0);

    float2 uv   = float2(0.5, 0.5);
    bool   have = false;
    [unroll]
    for (int k = 0; k < 8; k++)
    {
        if (have)
            continue;
        float2 c;
        float  q = EmRand(sd, i, 40u + (uint)k * 2u);
        float  a = EmRand(sd, i, 41u + (uint)k * 2u);
        if (fmode > 0)
        {
            if (!SpFrontPoint(thr, q, aspect, fmode, g_PFront.y, g_PFront.z, g_PFront.w, g_PFront2.y, c))
                continue;
        }
        else
        {
            c = float2(q, EmRand(sd, i, 120u + (uint)k));
        }
        if (a < EmPicWeight(c))
        {
            uv   = c;
            have = true;
        }
    }
    if (!have)
        return false;

    float3 e = g_POrigin.xyz + g_PAxisU.xyz * uv.x + g_PAxisV.xyz * uv.y;
    if (g_PAxisV.w > 0.0 && (fl & 4u) != 0u)
    {
        uint dw, dh;
        g_PicDepth.GetDimensions(dw, dh);
        float dz = g_PicDepth.Load(int3(clamp((int2)(uv * float2(dw, dh)), int2(0, 0), int2((int)dw - 1, (int)dh - 1)), 0)).r;   // 1 = nearest
        e.z += (dz - 0.5) * g_PAxisV.w;
    }

    // launch (the same cone and speed as the classic emitter) and the drag / air / swirl displacement from the birth point
    float  cosT  = 1.0 - EmRand(sd, i, 3u) * (1.0 - g_Axis.w);
    float  sinT  = sqrt(max(0.0, 1.0 - cosT * cosT));
    float  phi   = EmRand(sd, i, 11u) * kTwoPi;
    float3 dir   = g_Axis.xyz * cosT + (g_Side.xyz * cos(phi) + float3(0.0, 0.0, 1.0) * sin(phi)) * sinT;
    float  speed = g_Motion.x * (1.0 + g_Motion.y * (EmRand(sd, i, 4u) * 2.0 - 1.0));
    float3 v0    = dir * speed;
    float  kd    = max(g_Emit2.z, 0.001);
    float  turb  = g_Emit2.w;

    float3 d0 = float3(0.0, 0.0, 0.0);   // displacement at `age`
    float3 d1 = float3(0.0, 0.0, 0.0);   // displacement at the end of the life (assemble only)
    [unroll]
    for (int s = 0; s < 2; s++)
    {
        float  a    = (s == 0) ? age : life;
        float  trav = (1.0 - exp(-kd * a)) / kd;
        float3 d    = g_Air.xyz * a + (v0 - g_Air.xyz) * trav;
        if (turb > 0.0)
        {
            float  ramp = 1.0 - exp(-a * 3.0);
            float  ts   = g_Air.w;
            float3 pp   = e + d;
            d.x += EmNoise4(pp.x * ts, pp.y * ts, pp.z * ts, g_Side.w, 11) * turb * ramp;
            d.y += EmNoise4(pp.x * ts + 31.7, pp.y * ts - 17.3, pp.z * ts + 7.9, g_Side.w, 23) * turb * ramp;
            d.z += EmNoise4(pp.x * ts - 13.1, pp.y * ts + 5.3, pp.z * ts - 29.4, g_Side.w, 37) * turb * ramp;
        }
        if (s == 0)
            d0 = d;
        else
            d1 = d;
    }
    float3 p = assemble ? e + (d0 - d1) : e + d0;

    float f = age / life;
    radius = lerp(g_Motion.z, g_Motion.w, f) * (1.0 + g_Look.x * (EmRand(sd, i, 5u) * 2.0 - 1.0));
    if (radius <= 1e-4)
        return false;

    float fadeIn  = g_Look.z > 0.0001 ? EmSmooth(0.0, g_Look.z, f) : 1.0;
    float fadeOut = g_Look.w > 0.0001 ? 1.0 - EmSmooth(1.0 - g_Look.w, 1.0, f) : 1.0;
    alpha = g_Look.y * fadeIn * fadeOut;
    if (alpha <= 0.0005)
        return false;

    turn = EmRand(sd, i, 6u) * kTwoPi + g_Col0.w * age * (0.5 + EmRand(sd, i, 7u));
    float  shade = 0.94 + 0.12 * EmRand(sd, i, 8u);
    float3 c0    = g_Col0.xyz;
    if ((fl & 1u) != 0u)
        c0 = g_PicColor.Load(int3(clamp((int2)(uv * g_PSize.xy), int2(0, 0), max((int2)g_PSize.xy, int2(1, 1)) - 1), 0)).rgb;
    color = min(float3(1.0, 1.0, 1.0), (c0 + (g_Col1.xyz - c0) * f) * shade);
    tex   = float2(EmRand(sd, i, 9u), EmRand(sd, i, 10u));
    pos   = p;
    return true;
}

void main(in uint vertexId : SV_VertexID, in uint instanceId : SV_InstanceID, out PSIn o)
{
    o.Pos   = float4(0.0, 0.0, 2.0, 1.0);
    o.UV    = float2(0.0, 0.0);
    o.Color = float4(0.0, 0.0, 0.0, 0.0);
    o.Tex   = float2(0.0, 0.0);
    o.Local = float2(0.0, 0.0);

    if (instanceId >= g_Idx.y)
        return;

    float3 pos, color;
    float  radius, alpha, turn;
    float2 tex;
    if (!EmSimulatePicture(g_Idx.x + instanceId, pos, radius, alpha, turn, color, tex))
        return;

    float2 c    = kCorner[vertexId % 6u];
    float  peak = alpha * g_Params.z * (1.0 + 0.6 * g_Params.y);
    float  cut2 = 1.0 - pow(saturate(0.0012 / max(peak, 1e-6)), 1.0 / max(g_Params.x, 0.05));
    c *= sqrt(saturate(cut2));
    o.Local = c;

    float3 world = mul(float4(pos, 1.0), g_World).xyz + (g_Right.xyz * c.x + g_Up.xyz * c.y) * (radius * g_Col1.w);
    o.Pos = mul(float4(world, 1.0), g_Camera);

    float cs = cos(turn);
    float sn = sin(turn);
    o.UV    = float2(c.x * cs - c.y * sn, c.x * sn + c.y * cs);
    o.Color = float4(color, alpha);
    o.Tex   = tex;
}
)";
