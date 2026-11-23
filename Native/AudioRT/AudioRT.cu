// AudioRT.cu - ray traced spatial audio on the GPU. See AudioRT.h for the API.
//
// Pipeline of art_render (all of it on the GPU):
//   1. the scene (instances of meshes) is flattened to world triangles and a BVH is built on the GPU (Morton codes, radix sort, Karras tree, bottom-up bounds)
//   2. per keyframe: rays leave the speaker (directivity per octave band). Every bounce is either mirror like (a specular segment; a small sphere round the head catches those)
//      or diffuse (next event estimation: a shadow ray to the head). Direct sound is analytic, with the walls in between letting a share through.
//      Early arrivals are kept as separate taps (time, direction, energy per band); the rest goes into an energy histogram (ear x band x 10 ms)
//   3. the filter of a keyframe, per ear, in the frequency domain: taps (delay = phase, interaural time and level difference) + the late tail
//      (histogram energy shaped noise, generated per band once, FFT'd)
//   4. time variant convolution: Hann windows (hop = blockFrames) of the input, each multiplied by the filter of its keyframe, overlap added.
//      Left and right are packed into one complex inverse FFT.
// "Level" convention: all energies are intensities for a speaker of power 1; the output is scaled by sqrt(4 pi) so the direct sound at 1 m has amplitude 1.
#include "ArtCompat.h"
#include "AudioRT.h"

#include <string>
#include <map>
#include <mutex>
#include <numeric>

#ifndef ART_CPU_TEST
#include <cufft.h>   // the live streams use cuFFT (one launch per transform instead of ~13 small kernels); the kernels below stay as the fallback and for art_render
#endif

#define ART_PI 3.14159265358979f
#define ART_BLOCK 128
#define ART_GRID(n) ((unsigned)(((long long)(n) + ART_BLOCK - 1) / ART_BLOCK))

// ============================================================================================================== data
struct Tri { V3 a, b, c; int mat; int orig; };
struct BB { V3 mn, mx; };
struct I2 { int x, y; };
struct Tap { float t; float ax, ay, az; float sg; float E[ART_BANDS]; float pad[3]; };   // 16 floats

struct SceneView { int n; const Tri* tris; const BB* bb; const I2* child; };

ART_DEV inline float2 f2(float x, float y) { float2 r; r.x = x; r.y = y; return r; }

// ear shadowing of the head per band (intensity: far ear 1 - s, near ear 1 + s for a source straight to that side)
ART_DEV inline float headShadow(int b)
{
    const float s[ART_BANDS] = { 0.0f, 0.02f, 0.05f, 0.12f, 0.25f, 0.45f, 0.65f, 0.8f };
    return s[b];
}
ART_DEV inline float airDb(int b)   // dB per metre
{
    const float a[ART_BANDS] = { 0.0f, 0.0005f, 0.001f, 0.003f, 0.01f, 0.03f, 0.1f, 0.3f };
    return a[b];
}

// power complementary weights of the 8 bands at frequency f: band lo gets cos^2, lo+1 gets sin^2 (they sum to 1)
ART_DEV inline void bandWeights(float freq, int* lo, float* wLo2, float* wHi2)
{
    float p = log2f(fmaxf(freq, 1.0f) / 62.5f);
    p = fminf(fmaxf(p, 0.0f), 7.0f);
    int l = (int)floorf(p);
    if (l > 6) l = 6;
    float t = p - (float)l;
    float c = cosf(0.5f * ART_PI * t), s = sinf(0.5f * ART_PI * t);
    *lo = l;
    *wLo2 = c * c;
    *wHi2 = s * s;
}

// ============================================================================================================== rng
ART_DEV inline uint32_t hash32(uint32_t x)
{
    x ^= x >> 16; x *= 0x7feb352dU; x ^= x >> 15; x *= 0x846ca68bU; x ^= x >> 16;
    return x;
}
struct Rng
{
    uint32_t s;
    ART_DEV inline float next() { s = s * 1664525u + 1013904223u; return (float)(hash32(s) >> 8) * (1.0f / 16777216.0f); }
};

// ============================================================================================================== scene build kernels
__global__ void k_transform(const V3* pos, const uint32_t* idx, const uint8_t* mat, int triCount, const float* m, Tri* out, int outBase)
{
    int i = (int)ART_TID();
    if (i >= triCount) return;
    V3 p[3];
    for (int k = 0; k < 3; k++)
    {
        V3 q = pos[idx[i * 3 + k]];
        p[k] = v3(q.x * m[0] + q.y * m[4] + q.z * m[8] + m[12],
                  q.x * m[1] + q.y * m[5] + q.z * m[9] + m[13],
                  q.x * m[2] + q.y * m[6] + q.z * m[10] + m[14]);
    }
    Tri t; t.a = p[0]; t.b = p[1]; t.c = p[2]; t.mat = mat ? (int)mat[i] : 0; t.orig = outBase + i;
    out[outBase + i] = t;
}

__global__ void k_pad(Tri* tris, int from, int to)   // pads to at least 2 triangles (the tree needs two leaves)
{
    int i = (int)ART_TID();
    if (i >= to - from) return;
    tris[from + i] = tris[0];
}

ART_DEV inline uint32_t expandBits(uint32_t v)
{
    v = (v * 0x00010001u) & 0xFF0000FFu;
    v = (v * 0x00000101u) & 0x0F00F00Fu;
    v = (v * 0x00000011u) & 0xC30C30C3u;
    v = (v * 0x00000005u) & 0x49249249u;
    return v;
}

__global__ void k_morton(const Tri* tris, int n, V3 smin, V3 sinv, uint64_t* keys)
{
    int i = (int)ART_TID();
    if (i >= n) return;
    V3 c = (tris[i].a + tris[i].b + tris[i].c) * (1.0f / 3.0f);
    float x = fminf(fmaxf((c.x - smin.x) * sinv.x, 0.0f), 0.999999f);
    float y = fminf(fmaxf((c.y - smin.y) * sinv.y, 0.0f), 0.999999f);
    float z = fminf(fmaxf((c.z - smin.z) * sinv.z, 0.0f), 0.999999f);
    uint32_t code = (expandBits((uint32_t)(x * 1024.0f)) << 2) | (expandBits((uint32_t)(y * 1024.0f)) << 1) | expandBits((uint32_t)(z * 1024.0f));
    keys[i] = ((uint64_t)code << 32) | (uint32_t)i;
}

__global__ void k_reorder(const Tri* src, const uint64_t* keys, int n, Tri* dst)
{
    int i = (int)ART_TID();
    if (i >= n) return;
    dst[i] = src[(uint32_t)(keys[i] & 0xFFFFFFFFull)];
}

ART_DEV inline int delta(const uint64_t* k, int n, int i, int j)
{
    if (j < 0 || j >= n) return -1;
    return art_clz64(k[i] ^ k[j]);
}

// Karras 2012: internal node i of n - 1. Unified child index: < n - 1 = internal node, >= n - 1 = leaf (index - (n - 1))
__global__ void k_karras(const uint64_t* keys, int n, I2* child, int* parent)
{
    int i = (int)ART_TID();
    if (i >= n - 1) return;
    int d = (delta(keys, n, i, i + 1) - delta(keys, n, i, i - 1)) > 0 ? 1 : -1;
    int dmin = delta(keys, n, i, i - d);
    int lmax = 2;
    while (delta(keys, n, i, i + lmax * d) > dmin) lmax *= 2;
    int l = 0;
    for (int t = lmax / 2; t >= 1; t /= 2)
        if (delta(keys, n, i, i + (l + t) * d) > dmin) l += t;
    int j = i + l * d;
    int dn = delta(keys, n, i, j);
    int s = 0;
    int t = l;
    do
    {
        t = (t + 1) / 2;
        if (delta(keys, n, i, i + (s + t) * d) > dn) s += t;
    } while (t > 1);
    int g = i + s * d + (d < 0 ? d : 0);
    int lo = i < j ? i : j, hi = i < j ? j : i;
    I2 c;
    c.x = (lo == g) ? (n - 1 + g) : g;
    c.y = (hi == g + 1) ? (n - 1 + g + 1) : g + 1;
    child[i] = c;
    parent[c.x] = i;
    parent[c.y] = i;
}

ART_DEV inline BB ldbb(const BB* p)   // reads what another thread wrote (bypasses stale caches)
{
    const volatile float* f = (const volatile float*)p;
    BB r; r.mn = v3(f[0], f[1], f[2]); r.mx = v3(f[3], f[4], f[5]);
    return r;
}

__global__ void k_bounds(const Tri* tris, int n, BB* bb, const int* parent, int* cnt, const I2* child)
{
    int k = (int)ART_TID();
    if (k >= n) return;
    int node = n - 1 + k;
    const Tri& t = tris[k];
    BB b;
    b.mn = v3(fminf(t.a.x, fminf(t.b.x, t.c.x)), fminf(t.a.y, fminf(t.b.y, t.c.y)), fminf(t.a.z, fminf(t.b.z, t.c.z)));
    b.mx = v3(fmaxf(t.a.x, fmaxf(t.b.x, t.c.x)), fmaxf(t.a.y, fmaxf(t.b.y, t.c.y)), fmaxf(t.a.z, fmaxf(t.b.z, t.c.z)));
    bb[node] = b;
    __threadfence();
    for (;;)
    {
        int p = parent[node];
        if (p < 0) return;
        int old = atomicAdd(&cnt[p], 1);
        if (old == 0) return;   // the other child gets here later and finishes the parent
        __threadfence();
        I2 c = child[p];
        BB x = ldbb(&bb[c.x]), y = ldbb(&bb[c.y]);
        BB u;
        u.mn = v3(fminf(x.mn.x, y.mn.x), fminf(x.mn.y, y.mn.y), fminf(x.mn.z, y.mn.z));
        u.mx = v3(fmaxf(x.mx.x, y.mx.x), fmaxf(x.mx.y, y.mx.y), fmaxf(x.mx.z, y.mx.z));
        bb[p] = u;
        __threadfence();
        node = p;
    }
}

// ============================================================================================================== traversal
ART_DEV inline bool hitBox(const BB& b, V3 o, V3 inv, float tmax)
{
    float t0 = 0.0f, t1 = tmax;
    float a = (b.mn.x - o.x) * inv.x, c = (b.mx.x - o.x) * inv.x;
    t0 = fmaxf(t0, fminf(a, c)); t1 = fminf(t1, fmaxf(a, c));
    a = (b.mn.y - o.y) * inv.y; c = (b.mx.y - o.y) * inv.y;
    t0 = fmaxf(t0, fminf(a, c)); t1 = fminf(t1, fmaxf(a, c));
    a = (b.mn.z - o.z) * inv.z; c = (b.mx.z - o.z) * inv.z;
    t0 = fmaxf(t0, fminf(a, c)); t1 = fminf(t1, fmaxf(a, c));
    return t0 <= t1;
}

ART_DEV inline float hitTri(const Tri& tr, V3 o, V3 d, float tmax)
{
    V3 e1 = tr.b - tr.a, e2 = tr.c - tr.a;
    V3 p = cross(d, e2);
    float det = dot(e1, p);
    if (fabsf(det) < 1e-12f) return -1.0f;
    float inv = 1.0f / det;
    V3 s = o - tr.a;
    float u = dot(s, p) * inv;
    if (u < 0.0f || u > 1.0f) return -1.0f;
    V3 q = cross(s, e1);
    float v = dot(d, q) * inv;
    if (v < 0.0f || u + v > 1.0f) return -1.0f;
    float t = dot(e2, q) * inv;
    return (t > 1e-5f && t < tmax) ? t : -1.0f;
}

ART_DEV inline float safeInv(float x) { return 1.0f / (fabsf(x) < 1e-20f ? (x < 0.0f ? -1e-20f : 1e-20f) : x); }

// closest hit (or any hit) along o + t d, t < tmax. Returns t or -1.
ART_DEV inline float traceRay(const SceneView& sc, V3 o, V3 d, float tmax, int* triOut, bool anyHit)
{
    if (sc.n == 0) return -1.0f;
    V3 inv = v3(safeInv(d.x), safeInv(d.y), safeInv(d.z));
    int stack[64];
    int sp = 0;
    stack[sp++] = 0;
    float best = tmax;
    int bt = -1;
    while (sp > 0)
    {
        int node = stack[--sp];
        if (node >= sc.n - 1)
        {
            int ti = node - (sc.n - 1);
            float t = hitTri(sc.tris[ti], o, d, best);
            if (t > 0.0f) { best = t; bt = ti; if (anyHit) break; }
            continue;
        }
        I2 ch = sc.child[node];
        bool h0 = hitBox(sc.bb[ch.x], o, inv, best);
        bool h1 = hitBox(sc.bb[ch.y], o, inv, best);
        if (h0 && sp < 62) stack[sp++] = ch.x;
        if (h1 && sp < 62) stack[sp++] = ch.y;
    }
    if (bt < 0) return -1.0f;
    if (triOut) *triOut = bt;
    return best;
}

ART_DEV inline V3 faceNormal(const Tri& t, V3 d)   // unit normal on the side the ray came from
{
    V3 n = normalize(cross(t.b - t.a, t.c - t.a));
    return dot(n, d) > 0.0f ? n * -1.0f : n;
}

// ============================================================================================================== acoustics
ART_DEV inline float dirGain(const ArtJob& job, int band, float cosTheta)   // average over the sphere = 1
{
    float q = job.directivity * (0.15f + 0.85f * (float)band / 7.0f);
    q = fminf(fmaxf(q, 0.0f), 0.95f);
    float c1 = 1.0f + cosTheta;
    return (1.0f - q) + q * 0.75f * c1 * c1;
}

ART_DEV inline void addTap(const ArtJob& job, Tap* taps, int* tapCount, float* hist, int nb, int histBin, int tapCap,
                           float t, V3 a, float sg, const float* E, V3 headRight, float tEarlyEnd)
{
    if (t < 0.0f) t = 0.0f;
    if (t * (float)job.sampleRate >= (float)job.irFrames - 1.0f) return;
    float emax = 0.0f;
    for (int b = 0; b < ART_BANDS; b++) emax = fmaxf(emax, E[b]);
    if (!(emax > 1e-12f)) return;

    if (t < tEarlyEnd)
    {
        int idx = atomicAdd(tapCount, 1);
        if (idx < tapCap)
        {
            Tap& tp = taps[idx];
            tp.t = t; tp.ax = a.x; tp.ay = a.y; tp.az = a.z; tp.sg = sg;
            for (int b = 0; b < ART_BANDS; b++) tp.E[b] = E[b];
            return;
        }
    }
    int bin = (int)(t * (float)job.sampleRate / (float)histBin);
    if (bin >= nb) bin = nb - 1;
    float ar = dot(a, headRight);
    for (int ear = 0; ear < 2; ear++)
    {
        float sgn = ear == 0 ? -1.0f : 1.0f;
        for (int b = 0; b < ART_BANDS; b++)
        {
            float gi = fmaxf(0.0f, 1.0f + headShadow(b) * sgn * ar);
            atomicAdd(&hist[(ear * ART_BANDS + b) * nb + bin], E[b] * gi);
        }
    }
}

// ---- soft direct sound: a wall edge (a door frame) must fade the direct sound in over a stretch of path, not switch it ------------------------------------
// The direct sound is the average (in AMPLITUDE) of ART_SOFT_N bent paths speaker -> P -> head. P lies on a disc across the path in its middle, the disc being the first Fresnel zone of
// the band (radius 0.5 sqrt(lambda d): wide for the bass, narrow for the treble, clamped to 0.1 .. 1.5 m). Every wall a path crosses lets its transmission through, so a clear path
// counts 1 and a walled one sqrt(T): half the disc covered = -6 dB (the knife edge of diffraction theory), all of it = the wall's transmission, all clear = exactly the old result.
// The pattern is the same for every call (a golden angle spiral), so the result changes smoothly with the pose, with no noise.
#define ART_SOFT_N 16
ART_DEV inline float softRadius(int b, float dist, float speed)
{
    const float f[ART_BANDS] = { 63.0f, 125.0f, 250.0f, 500.0f, 1000.0f, 2000.0f, 4000.0f, 8000.0f };
    float r = 0.5f * sqrtf((speed / f[b]) * dist);
    r = fminf(fmaxf(r, 0.1f), 1.5f);
    return fminf(r, 0.45f * dist);
}
ART_DEV inline void softBasis(V3 dir, V3* u, V3* v)
{
    V3 w = fabsf(dir.y) > 0.9f ? v3(1.0f, 0.0f, 0.0f) : v3(0.0f, 1.0f, 0.0f);
    *u = normalize(cross(w, dir));
    *v = cross(dir, *u);
}
ART_DEV inline V3 softPoint(V3 mid, V3 u, V3 v, float radius, int j)
{
    float r = radius * sqrtf(((float)j + 0.5f) / (float)ART_SOFT_N);
    float a = (float)j * 2.3999632f;
    return mid + u * (r * cosf(a)) + v * (r * sinf(a));
}

ART_DEV inline float segTransmit(const SceneView& sc, const ArtMaterial* mats, V3 a, V3 b, int band, float tscale)
{
    V3 to = b - a;
    float len = length(to);
    if (len < 1e-5f) return 1.0f;
    V3 d = to * (1.0f / len);
    float T = 1.0f, rem = len;
    V3 o = a;
    for (int it = 0; it < 8 && rem > 0.0f; it++)
    {
        int ti = -1;
        float t = traceRay(sc, o, d, rem, &ti, false);
        if (t < 0.0f) break;
        T *= powf(fminf(fmaxf(mats[sc.tris[ti].mat].transmit[band], 1e-6f), 1.0f), tscale);
        o = o + d * (t + 1e-3f);
        rem -= t + 1e-3f;
        if (T < 1e-9f) break;
    }
    return T;
}

ART_DEV inline void softDirect(const SceneView& sc, const ArtMaterial* mats, const ArtJob& job, V3 emit, V3 head, V3 dir, float dist, float* T)
{
    V3 u, v;
    softBasis(dir, &u, &v);
    V3 mid = (emit + head) * 0.5f;
    for (int b = 0; b < ART_BANDS; b++)
    {
        float R = softRadius(b, dist, job.speedOfSound);
        float amp = 0.0f;
        for (int j = 0; j < ART_SOFT_N; j++)
        {
            V3 P = softPoint(mid, u, v, R, j);
            amp += sqrtf(segTransmit(sc, mats, emit, P, b, job.transmissionScale) * segTransmit(sc, mats, P, head, b, job.transmissionScale));
        }
        amp *= 1.0f / (float)ART_SOFT_N;
        T[b] = amp * amp;
    }
}

__global__ void k_direct(SceneView sc, const ArtMaterial* mats, ArtJob job, const ArtKeyframe* keys, int keyIdx, int slot,
                         Tap* taps, int* tapCount, float* hist, int nb, int histBin, int tapCap)
{
    if (ART_TID() != 0) return;
    ArtKeyframe k = keys[keyIdx];
    V3 emit = v3(k.emitterPos[0], k.emitterPos[1], k.emitterPos[2]);
    V3 head = v3(k.headPos[0], k.headPos[1], k.headPos[2]);
    V3 fwd = normalize(v3(k.emitterFwd[0], k.emitterFwd[1], k.emitterFwd[2]));
    V3 headRight = v3(k.headRight[0], k.headRight[1], k.headRight[2]);

    V3 to = head - emit;
    float dist = length(to);
    V3 dir = dist > 1e-6f ? to * (1.0f / dist) : v3(0.0f, 0.0f, 1.0f);
    float T[ART_BANDS];
    for (int b = 0; b < ART_BANDS; b++) T[b] = 1.0f;

    softDirect(sc, mats, job, emit, head, dir, dist, T);   // every wall between speaker and head lets a share through, softly (see above)

    float d = fmaxf(dist, 0.25f);
    float E[ART_BANDS];
    for (int b = 0; b < ART_BANDS; b++)
    {
        float air = powf(10.0f, -airDb(b) * job.airScale * dist * 0.1f);
        E[b] = dirGain(job, b, dot(fwd, dir)) * T[b] * air / (4.0f * ART_PI * d * d);
    }
    float dd = dist / job.speedOfSound;
    float tShift = job.alignDirect ? dd : 0.0f;
    addTap(job, taps + (long long)slot * tapCap, tapCount + slot, hist + (long long)slot * 2 * ART_BANDS * nb, nb, histBin, tapCap,
           dd - tShift, dir * -1.0f, 1.0f, E, headRight, 1e30f);
}

__global__ void k_trace(SceneView sc, const ArtMaterial* mats, ArtJob job, const ArtKeyframe* keys, int keyIdx, int slot,
                        Tap* taps, int* tapCount, float* hist, int nb, int histBin, int tapCap, int rayBase, int rayCount)
{
    int r = (int)ART_TID();
    if (r >= rayCount) return;
    int ray = rayBase + r;

    ArtKeyframe k = keys[keyIdx];
    V3 emit = v3(k.emitterPos[0], k.emitterPos[1], k.emitterPos[2]);
    V3 head = v3(k.headPos[0], k.headPos[1], k.headPos[2]);
    V3 fwd = normalize(v3(k.emitterFwd[0], k.emitterFwd[1], k.emitterFwd[2]));
    V3 headRight = v3(k.headRight[0], k.headRight[1], k.headRight[2]);
    float dd = length(head - emit) / job.speedOfSound;
    float tShift = job.alignDirect ? dd : 0.0f;
    float tEarlyEnd = job.earlySeconds + dd - tShift;
    float detectR = 0.12f;   // metres: the sphere round the head that catches mirror paths
    float tMax = (float)job.irFrames / (float)job.sampleRate + dd;

    Tap* mytaps = taps + (long long)slot * tapCap;
    int* mycount = tapCount + slot;
    float* myhist = hist + (long long)slot * 2 * ART_BANDS * nb;

    Rng rng; rng.s = hash32(job.seed ^ (uint32_t)keyIdx * 0x9E3779B1u ^ (uint32_t)ray * 0x85EBCA6Bu);
    // uniform direction on the sphere
    float u1 = rng.next(), u2 = rng.next();
    float cz = 1.0f - 2.0f * u1;
    float sz = sqrtf(fmaxf(0.0f, 1.0f - cz * cz));
    float ph = 2.0f * ART_PI * u2;
    V3 dir = v3(sz * cosf(ph), sz * sinf(ph), cz);

    float T[ART_BANDS];
    float t0sum = 0.0f;
    float invN = 1.0f / (float)job.raysPerKey;
    for (int b = 0; b < ART_BANDS; b++) { T[b] = dirGain(job, b, dot(fwd, dir)) * invN; t0sum += T[b]; }

    V3 pos = emit;
    float dist = 0.0f;
    bool allSpecular = true;

    for (int bounce = 0; bounce <= job.maxBounces; bounce++)
    {
        int ti = -1;
        float tHit = traceRay(sc, pos, dir, 1e9f, &ti, false);
        float segLen = tHit < 0.0f ? 1e9f : tHit;

        // the head sphere catches mirror paths (not the direct sound, that is analytic)
        if (allSpecular && bounce >= 1)
        {
            V3 oc = head - pos;
            float tca = dot(oc, dir);
            if (tca > 0.0f && tca < segLen)
            {
                float d2 = dot(oc, oc) - tca * tca;
                if (d2 < detectR * detectR)
                {
                    float E[ART_BANDS];
                    float tt = (dist + tca) / job.speedOfSound;
                    for (int b = 0; b < ART_BANDS; b++)
                        E[b] = T[b] * powf(10.0f, -airDb(b) * job.airScale * (dist + tca) * 0.1f) / (ART_PI * detectR * detectR);
                    addTap(job, mytaps, mycount, myhist, nb, histBin, tapCap, tt - tShift, dir * -1.0f, 1.0f, E, headRight, tEarlyEnd);
                }
            }
        }
        if (tHit < 0.0f) break;

        dist += tHit;
        if (dist / job.speedOfSound > tMax) break;
        V3 p = pos + dir * tHit;
        const Tri& tri = sc.tris[ti];
        V3 n = faceNormal(tri, dir);
        const ArtMaterial& m = mats[tri.mat];
        float s = fminf(fmaxf(m.scatter * job.scatterScale, 0.0f), 1.0f);

        float sum = 0.0f;
        for (int b = 0; b < ART_BANDS; b++)
        {
            float refl = 1.0f - fminf(fmaxf(m.absorb[b] * job.absorptionScale, 0.0f), 1.0f);
            T[b] *= refl * powf(10.0f, -airDb(b) * job.airScale * tHit * 0.1f);
            sum += T[b];
        }
        if (sum < t0sum * 1e-6f) break;

        // next event estimation: the diffuse share of this bounce, seen from the head
        if (s > 0.0f)
        {
            V3 from = p + n * 1e-3f;
            V3 toHead = head - from;
            float d2 = dot(toHead, toHead);
            float d = sqrtf(d2);
            if (d > 1e-4f)
            {
                V3 u = toHead * (1.0f / d);
                float cosT = dot(n, u);
                if (cosT > 0.0f && traceRay(sc, from, u, d - 2e-3f, nullptr, true) < 0.0f)
                {
                    float dc2 = fmaxf(d2, 0.01f);
                    float E[ART_BANDS];
                    float tt = (dist + d) / job.speedOfSound;
                    for (int b = 0; b < ART_BANDS; b++)
                        E[b] = T[b] * s * cosT / (ART_PI * dc2) * powf(10.0f, -airDb(b) * job.airScale * d * 0.1f);
                    float sg = (hash32(job.seed + (uint32_t)(ray * 31 + bounce) * 2654435761u) & 1u) ? 1.0f : -1.0f;   // diffuse echoes are incoherent
                    addTap(job, mytaps, mycount, myhist, nb, histBin, tapCap, tt - tShift, u * -1.0f, sg, E, headRight, tEarlyEnd);
                }
            }
        }

        // continue: diffuse (cosine weighted) with probability s, otherwise mirror
        if (rng.next() < s)
        {
            allSpecular = false;
            V3 w = fabsf(n.x) > 0.9f ? v3(0.0f, 1.0f, 0.0f) : v3(1.0f, 0.0f, 0.0f);
            V3 tx = normalize(cross(w, n));
            V3 ty = cross(n, tx);
            float a1 = rng.next(), a2 = rng.next();
            float rr = sqrtf(a1), pp = 2.0f * ART_PI * a2;
            dir = normalize(tx * (rr * cosf(pp)) + ty * (rr * sinf(pp)) + n * sqrtf(fmaxf(0.0f, 1.0f - a1)));
        }
        else
        {
            dir = normalize(dir - n * (2.0f * dot(dir, n)));
        }
        pos = p + n * 1e-3f;
    }
}

// ============================================================================================================== FFT (radix 2, batched, in place)
__global__ void k_bitrev(float2* d, int N, int logN, int batch)
{
    long long g = ART_TID();
    if (g >= (long long)batch * N) return;
    int b = (int)(g / N), i = (int)(g % N);
    int r = 0;
    for (int k = 0; k < logN; k++) r |= ((i >> k) & 1) << (logN - 1 - k);
    if (r > i)
    {
        float2 t = d[(long long)b * N + i];
        d[(long long)b * N + i] = d[(long long)b * N + r];
        d[(long long)b * N + r] = t;
    }
}

__global__ void k_fft_stage(float2* d, int N, int half, int batch, float sign)
{
    long long g = ART_TID();
    long long per = N / 2;
    if (g >= (long long)batch * per) return;
    int b = (int)(g / per), i = (int)(g % per);
    int group = i / half, j = i % half;
    long long i0 = (long long)b * N + (long long)group * 2 * half + j;
    long long i1 = i0 + half;
    float s, c;
    sincosf(sign * ART_PI * (float)j / (float)half, &s, &c);
    float2 a = d[i0], x = d[i1];
    float2 w = f2(x.x * c - x.y * s, x.x * s + x.y * c);
    d[i0] = f2(a.x + w.x, a.y + w.y);
    d[i1] = f2(a.x - w.x, a.y - w.y);
}

// ============================================================================================================== synthesis kernels
// the late tail in the time domain: noise per band shaped by the histogram. Packed: re = left, im = right
__global__ void k_late_ir(const float* hist, int nb, int histBin, const float* nz /* [2][8][N] */, int N, int irFrames, int slots, float2* out)
{
    long long g = ART_TID();
    if (g >= (long long)slots * N) return;
    int slot = (int)(g / N), n = (int)(g % N);
    float re = 0.0f, im = 0.0f;
    if (n < irFrames)
    {
        float pos = ((float)n + 0.5f) / (float)histBin - 0.5f;
        int i0 = (int)floorf(pos);
        float fr = pos - (float)i0;
        int i1 = i0 + 1;
        if (i0 < 0) i0 = 0;
        if (i1 < 0) i1 = 0;
        if (i0 > nb - 1) i0 = nb - 1;
        if (i1 > nb - 1) i1 = nb - 1;
        const float* h = hist + (long long)slot * 2 * ART_BANDS * nb;
        for (int ear = 0; ear < 2; ear++)
        {
            float acc = 0.0f;
            for (int b = 0; b < ART_BANDS; b++)
            {
                const float* hb = h + (ear * ART_BANDS + b) * nb;
                float e = hb[i0] + (hb[i1] - hb[i0]) * fr;
                if (e > 0.0f) acc += nz[((long long)ear * ART_BANDS + b) * N + n] * sqrtf(4.0f * ART_PI * e / (float)histBin);
            }
            if (ear == 0) re = acc; else im = acc;
        }
    }
    out[g] = f2(re, im);
}

// one filter per slot: early taps + the FFT of the late tail -> Hc(f) = HL(f) + i HR(f) (the packed spectrum of both ears)
__global__ void k_spec(const Tap* taps, const int* tapCount, int tapCap, const ArtKeyframe* keys, int keyBase, const float2* late, int N, int slot, ArtJob job, float2* spec)
{
    int f = (int)ART_TID();
    if (f >= N) return;
    int fs = f <= N / 2 ? f : f - N;
    int fm = fs < 0 ? -fs : fs;
    float freq = (float)fm * (float)job.sampleRate / (float)N;
    int lo; float wl, wh;
    bandWeights(freq, &lo, &wl, &wh);

    ArtKeyframe k = keys[keyBase + slot];
    V3 headRight = v3(k.headRight[0], k.headRight[1], k.headRight[2]);
    int count = tapCount[slot];
    if (count > tapCap) count = tapCap;
    const Tap* tp = taps + (long long)slot * tapCap;

    float hr[2] = { 0, 0 }, hi[2] = { 0, 0 };
    for (int ear = 0; ear < 2; ear++)
    {
        float sgn = ear == 0 ? -1.0f : 1.0f;
        float accRe = 0.0f, accIm = 0.0f;
        for (int i = 0; i < count; i++)
        {
            const Tap& t = tp[i];
            float ar = t.ax * headRight.x + t.ay * headRight.y + t.az * headRight.z;
            float g0 = fmaxf(0.0f, 1.0f + headShadow(lo) * sgn * ar);
            float g1 = fmaxf(0.0f, 1.0f + headShadow(lo + 1) * sgn * ar);
            float e = wl * t.E[lo] * g0 + wh * t.E[lo + 1] * g1;
            if (!(e > 0.0f)) continue;
            float amp = t.sg * sqrtf(4.0f * ART_PI * e);
            float te = t.t - sgn * ar * (job.earSpacing * 0.5f) / job.speedOfSound;
            if (te < 0.0f) te = 0.0f;
            float ts = te * (float)job.sampleRate;
            float ti = floorf(ts), tf = ts - ti;
            long long c1 = ((long long)fs * (long long)ti) % (long long)N;
            if (c1 < 0) c1 += N;
            float cyc = (float)c1 / (float)N + (float)fs * tf / (float)N;
            float s, c;
            sincosf(-2.0f * ART_PI * cyc, &s, &c);
            accRe += amp * c;
            accIm += amp * s;
        }
        hr[ear] = accRe; hi[ear] = accIm;
    }

    // late tail: U = FFT(left + i right)  ->  L = (U(f) + conj(U(-f))) / 2,  R = (U(f) - conj(U(-f))) / 2i
    float2 u = late[(long long)slot * N + f];
    float2 uc = late[(long long)slot * N + ((N - f) % N)];
    float lre = 0.5f * (u.x + uc.x), lim = 0.5f * (u.y - uc.y);
    float rre = 0.5f * (u.y + uc.y), rim = -0.5f * (u.x - uc.x);   // (a - conj b) / 2i = -i (a - conj b) / 2

    float Lr = hr[0] + lre, Li = hi[0] + lim;
    float Rr = hr[1] + rre, Ri = hi[1] + rim;
    spec[(long long)slot * N + f] = f2(Lr - Ri, Li + Rr);   // HL + i HR
}

__global__ void k_input(const float* mono, int inFrames, int B, int N, int w0, int windows, float2* x)
{
    long long g = ART_TID();
    if (g >= (long long)windows * N) return;
    int w = (int)(g / N), n = (int)(g % N);
    float v = 0.0f;
    if (n < 2 * B)
    {
        long long idx = (long long)(w0 + w - 1) * B + n;
        if (idx >= 0 && idx < inFrames)
        {
            float win = 0.5f - 0.5f * cosf(2.0f * ART_PI * (float)n / (float)(2 * B));
            v = mono[idx] * win;
        }
    }
    x[g] = f2(v, 0.0f);
}

__global__ void k_mul(float2* x, const float2* spec, int N, int windows, int staticFilter, int specBase)
{
    long long g = ART_TID();
    if (g >= (long long)windows * N) return;
    int w = (int)(g / N), f = (int)(g % N);
    float2 h = spec[(long long)(staticFilter ? 0 : w) * N + f];
    float2 a = x[g];
    x[g] = f2(a.x * h.x - a.y * h.y, a.x * h.y + a.y * h.x);
}

__global__ void k_ola(const float2* y, int N, int B, int w0, int windows, int span, int outLen, float* outL, float* outR)
{
    long long g = ART_TID();
    if (g >= (long long)windows * span) return;
    int w = (int)(g / span), n = (int)(g % span);
    long long idx = (long long)(w0 + w - 1) * B + n;
    if (idx < 0 || idx >= outLen) return;
    float2 v = y[(long long)w * N + n];
    float s = 1.0f / (float)N;
    atomicAdd(&outL[idx], v.x * s);
    atomicAdd(&outR[idx], v.y * s);
}

__global__ void k_noise_fill(float2* buf, int N, int band, uint32_t seed)
{
    int f = (int)ART_TID();
    if (f >= N) return;
    int fm = f <= N / 2 ? f : N - f;
    float freq = (float)fm * 48000.0f / (float)N;   // band edges are fixed in Hz; the table is made for 48 kHz and used at the job's rate
    int lo; float wl, wh;
    bandWeights(freq, &lo, &wl, &wh);
    float w2 = lo == band ? wl : (lo + 1 == band ? wh : 0.0f);
    float w = sqrtf(w2);
    float ph = 2.0f * ART_PI * (float)(hash32(seed ^ (uint32_t)(band * 7919) ^ ((uint32_t)f * 0x9E3779B1u)) >> 8) / 16777216.0f;
    float c = sqrtf(2.0f * (float)N);
    buf[f] = f2(c * w * cosf(ph), c * w * sinf(ph));
}

__global__ void k_noise_split(const float2* buf, int N, int band, float* nz)
{
    int n = (int)ART_TID();
    if (n >= N) return;
    float s = 1.0f / (float)N;
    nz[((long long)0 * ART_BANDS + band) * N + n] = buf[n].x * s;
    nz[((long long)1 * ART_BANDS + band) * N + n] = buf[n].y * s;
}

// ============================================================================================================== host
namespace
{
struct ArtErr {};
std::mutex g_lock;   // one offline render at a time (and mesh create / destroy)
std::mutex g_reg;    // the registry (meshes): short, never held while an offline render runs, so live streams never wait for an export
std::string g_error;
bool g_ready = false;
ArtMaterial* d_mats = nullptr;
int g_matCount = 0;

struct MeshGpu
{
    V3* pos = nullptr; uint32_t* idx = nullptr; uint8_t* mat = nullptr; int tris = 0; V3 mn, mx;
    Tri* btris = nullptr; BB* bbb = nullptr; I2* bchild = nullptr; int bn = 0;   // bottom level tree for the live streams (mesh space), built on first use
};
void freeMesh(MeshGpu& m)
{
    cudaFree(m.pos); cudaFree(m.idx);
    if (m.mat) cudaFree(m.mat);
    if (m.btris) cudaFree(m.btris);
    if (m.bbb) cudaFree(m.bbb);
    if (m.bchild) cudaFree(m.bchild);
}
std::map<int, MeshGpu> g_meshes;
int g_nextMesh = 1;

void fail(const std::string& m) { g_error = m; throw ArtErr(); }
#define ART_CHECK(call) do { cudaError_t e_ = (call); if (e_ != cudaSuccess) fail(std::string(#call) + ": " + cudaGetErrorString(e_)); } while (0)
#define ART_EXPAND(x) x
#define ART_KERNEL(...) do { ART_EXPAND(ART_LAUNCH(__VA_ARGS__)); ART_CHECK(cudaGetLastError()); } while (0)

// device memory that frees itself, also when an error unwinds the render
struct Dev
{
    void* p = nullptr;
    Dev() {}
    Dev(const Dev&) = delete;
    ~Dev() { if (p) cudaFree(p); }
    void alloc(size_t bytes) { if (p) cudaFree(p); p = nullptr; ART_CHECK(cudaMalloc(&p, bytes ? bytes : 4)); }
    template <class T> T* as() const { return (T*)p; }
    void* release() { void* r = p; p = nullptr; return r; }
};

struct Scene
{
    Dev tris, bb, child, parent;
    int n = 0;
    SceneView view() const { SceneView v; v.n = n; v.tris = tris.as<Tri>(); v.bb = bb.as<BB>(); v.child = child.as<I2>(); return v; }
};

void buildScene(const ArtEpoch& ep, Scene& sc)
{
    sc.n = 0;
    long long total = 0;
    V3 mn = v3(1e30f, 1e30f, 1e30f), mx = v3(-1e30f, -1e30f, -1e30f);
    std::vector<MeshGpu> ms((size_t)ep.count);   // copies of the registry entries: the registry lock is not held while the GPU works
    {
        std::lock_guard<std::mutex> rl(g_reg);
        for (int i = 0; i < ep.count; i++)
        {
            auto it = g_meshes.find(ep.instances[i].mesh);
            if (it == g_meshes.end()) fail("unknown mesh id in a scene");
            ms[(size_t)i] = it->second;
        }
    }
    for (int i = 0; i < ep.count; i++)
    {
        const MeshGpu& m = ms[(size_t)i];
        total += m.tris;
        const float* w = ep.instances[i].world;
        for (int c = 0; c < 8; c++)
        {
            V3 q = v3((c & 1) ? m.mx.x : m.mn.x, (c & 2) ? m.mx.y : m.mn.y, (c & 4) ? m.mx.z : m.mn.z);
            V3 p = v3(q.x * w[0] + q.y * w[4] + q.z * w[8] + w[12], q.x * w[1] + q.y * w[5] + q.z * w[9] + w[13], q.x * w[2] + q.y * w[6] + q.z * w[10] + w[14]);
            mn = v3(fminf(mn.x, p.x), fminf(mn.y, p.y), fminf(mn.z, p.z));
            mx = v3(fmaxf(mx.x, p.x), fmaxf(mx.y, p.y), fmaxf(mx.z, p.z));
        }
    }
    if (total == 0) return;
    if (total > 60000000ll) fail("the scene has too many triangles for the acoustic model");

    int n = (int)total;
    int n2 = n < 2 ? 2 : n;
    Dev raw, keys, sorted;
    raw.alloc((size_t)n2 * sizeof(Tri));
    int base = 0;
    for (int i = 0; i < ep.count; i++)
    {
        const MeshGpu& m = ms[(size_t)i];
        if (m.tris == 0) continue;
        Dev w;
        w.alloc(16 * sizeof(float));
        ART_CHECK(cudaMemcpy(w.p, ep.instances[i].world, 16 * sizeof(float), cudaMemcpyHostToDevice));
        ART_KERNEL(k_transform, ART_GRID(m.tris), ART_BLOCK, m.pos, m.idx, m.mat, m.tris, w.as<float>(), raw.as<Tri>(), base);
        ART_CHECK(cudaDeviceSynchronize());
        base += m.tris;
    }
    if (n < 2) { ART_KERNEL(k_pad, 1, 1, raw.as<Tri>(), n, 2); n = 2; }

    V3 ext = mx - mn;
    V3 sinv = v3(1.0f / fmaxf(ext.x, 1e-6f), 1.0f / fmaxf(ext.y, 1e-6f), 1.0f / fmaxf(ext.z, 1e-6f));
    keys.alloc((size_t)n * sizeof(uint64_t));
    ART_KERNEL(k_morton, ART_GRID(n), ART_BLOCK, raw.as<Tri>(), n, mn, sinv, keys.as<uint64_t>());
    art_sort_u64(keys.as<uint64_t>(), n);
    sc.tris.alloc((size_t)n * sizeof(Tri));
    ART_KERNEL(k_reorder, ART_GRID(n), ART_BLOCK, raw.as<Tri>(), keys.as<uint64_t>(), n, sc.tris.as<Tri>());

    sc.child.alloc((size_t)(n - 1) * sizeof(I2));
    sc.parent.alloc((size_t)(2 * n - 1) * sizeof(int));
    sc.bb.alloc((size_t)(2 * n - 1) * sizeof(BB));
    Dev cnt;
    cnt.alloc((size_t)(n - 1) * sizeof(int));
    ART_CHECK(cudaMemset(sc.parent.p, 0xFF, (size_t)(2 * n - 1) * sizeof(int)));
    ART_CHECK(cudaMemset(cnt.p, 0, (size_t)(n - 1) * sizeof(int)));
    ART_KERNEL(k_karras, ART_GRID(n - 1), ART_BLOCK, keys.as<uint64_t>(), n, sc.child.as<I2>(), sc.parent.as<int>());
    ART_CHECK(cudaDeviceSynchronize());
    ART_KERNEL(k_bounds, ART_GRID(n), ART_BLOCK, sc.tris.as<Tri>(), n, sc.bb.as<BB>(), sc.parent.as<int>(), cnt.as<int>(), sc.child.as<I2>());
    ART_CHECK(cudaDeviceSynchronize());
    sc.n = n;
}

void fft(float2* d, int batch, int N, bool inverse)
{
    int logN = 0;
    while ((1 << logN) < N) logN++;
    ART_KERNEL(k_bitrev, ART_GRID((long long)batch * N), ART_BLOCK, d, N, logN, batch);
    for (int half = 1; half < N; half *= 2)
        ART_KERNEL(k_fft_stage, ART_GRID((long long)batch * (N / 2)), ART_BLOCK, d, N, half, batch, inverse ? 1.0f : -1.0f);
    ART_CHECK(cudaDeviceSynchronize());
}

bool cancelled(volatile int* c) { return c && *c != 0; }
}   // namespace

void art_streams_clear();   // streams: end of this file

ART_API const char* art_last_error(void) { return g_error.c_str(); }

ART_API int art_init(int device, char* nameOut, int cap)
{
    std::lock_guard<std::mutex> lock(g_lock);
    try
    {
        int n = 0;
        ART_CHECK(cudaGetDeviceCount(&n));
        if (n <= 0) fail("no CUDA device found");
        ART_CHECK(cudaSetDevice(device));
        cudaSetDeviceFlags(cudaDeviceScheduleBlockingSync);   // host waits sleep instead of spinning (ignored if the context already exists)
        cudaGetLastError();
        cudaDeviceProp p;
        ART_CHECK(cudaGetDeviceProperties(&p, device));
        if (nameOut && cap > 0) { std::strncpy(nameOut, p.name, (size_t)cap - 1); nameOut[cap - 1] = 0; }
        g_ready = true;
        return 0;
    }
    catch (ArtErr&) { return 1; }
}

ART_API void art_shutdown(void)
{
    std::lock_guard<std::mutex> lock(g_lock);
    art_streams_clear();
    std::lock_guard<std::mutex> rl(g_reg);
    for (auto& kv : g_meshes) freeMesh(kv.second);
    g_meshes.clear();
    if (d_mats) cudaFree(d_mats);
    d_mats = nullptr;
    g_ready = false;
}

ART_API int art_set_materials(const ArtMaterial* m, int count)
{
    std::lock_guard<std::mutex> lock(g_lock);
    try
    {
        if (!g_ready) fail("art_init was not called");
        if (count < 1 || count > 64) fail("1..64 materials");
        ArtMaterial* fresh = nullptr;
        ART_CHECK(cudaMalloc((void**)&fresh, sizeof(ArtMaterial) * count));
        ART_CHECK(cudaMemcpy(fresh, m, sizeof(ArtMaterial) * count, cudaMemcpyHostToDevice));
        ArtMaterial* old = d_mats;
        d_mats = fresh;   // streams read the pointer when they queue a hop
        g_matCount = count;
        if (old) { cudaDeviceSynchronize(); cudaFree(old); }
        return 0;
    }
    catch (ArtErr&) { return 1; }
}

ART_API int art_mesh_create(const float* positions, int vc, const uint32_t* indices, int ic, const uint8_t* triMat)
{
    std::lock_guard<std::mutex> lock(g_lock);
    MeshGpu m;
    try
    {
        if (!g_ready) fail("art_init was not called");
        if (vc < 0 || ic < 0 || ic % 3 != 0) fail("bad mesh");
        m.tris = ic / 3;
        V3 mn = v3(1e30f, 1e30f, 1e30f), mx = v3(-1e30f, -1e30f, -1e30f);
        for (int i = 0; i < vc; i++)
        {
            V3 p = v3(positions[i * 3], positions[i * 3 + 1], positions[i * 3 + 2]);
            mn = v3(fminf(mn.x, p.x), fminf(mn.y, p.y), fminf(mn.z, p.z));
            mx = v3(fmaxf(mx.x, p.x), fmaxf(mx.y, p.y), fmaxf(mx.z, p.z));
        }
        m.mn = mn; m.mx = mx;
        ART_CHECK(cudaMalloc((void**)&m.pos, sizeof(V3) * (vc ? vc : 1)));
        ART_CHECK(cudaMalloc((void**)&m.idx, sizeof(uint32_t) * (ic ? ic : 1)));
        ART_CHECK(cudaMemcpy(m.pos, positions, sizeof(V3) * vc, cudaMemcpyHostToDevice));
        ART_CHECK(cudaMemcpy(m.idx, indices, sizeof(uint32_t) * ic, cudaMemcpyHostToDevice));
        if (triMat && m.tris > 0)
        {
            ART_CHECK(cudaMalloc((void**)&m.mat, (size_t)m.tris));
            ART_CHECK(cudaMemcpy(m.mat, triMat, (size_t)m.tris, cudaMemcpyHostToDevice));
        }
        std::lock_guard<std::mutex> rl(g_reg);
        int id = g_nextMesh++;
        g_meshes[id] = m;
        return id;
    }
    catch (ArtErr&)
    {
        if (m.pos) cudaFree(m.pos);
        if (m.idx) cudaFree(m.idx);
        if (m.mat) cudaFree(m.mat);
        return -1;
    }
}

ART_API void art_mesh_destroy(int id)
{
    std::lock_guard<std::mutex> lock(g_lock);
    std::lock_guard<std::mutex> rl(g_reg);
    auto it = g_meshes.find(id);
    if (it == g_meshes.end()) return;
    cudaDeviceSynchronize();   // a hop of a stream may still trace this mesh
    freeMesh(it->second);
    g_meshes.erase(it);
}

ART_API int art_render(const ArtJob* jobIn, const ArtKeyframe* keysIn, const ArtEpoch* epochs, int epochCount,
                       const float* monoIn, float* outLeft, float* outRight, volatile int* cancel)
{
    std::lock_guard<std::mutex> lock(g_lock);
    try
    {
        if (!g_ready || !d_mats) fail("art_init / art_set_materials were not called");
        ArtJob job = *jobIn;
        if (job.inFrames <= 0 || job.blockFrames < 64 || job.irFrames < 16 || job.keyCount < 1 || job.sampleRate < 8000) fail("bad job");
        if (job.speedOfSound <= 1.0f) job.speedOfSound = 343.0f;
        if (job.maxBounces < 1) job.maxBounces = 1;
        if (job.raysPerKey < 256) job.raysPerKey = 256;
        const int B = job.blockFrames;
        const int windowCount = (job.inFrames + B - 1) / B + 1;
        const bool dynamic = job.keyCount > 1;
        if (dynamic && job.keyCount < windowCount) fail("keyCount is smaller than the number of windows");
        const int outLen = job.inFrames + job.irFrames;

        int N = 1;
        while (N < 2 * B + job.irFrames) N *= 2;
        const int span = 2 * B + job.irFrames < N ? 2 * B + job.irFrames : N;

        const int histBin = 480;
        const int nb = job.irFrames / histBin + 2;
        const int tapCap = 32768;

        // batch: how many keys / windows are processed together
        size_t perSlot = (size_t)N * sizeof(float2) * 3;
        int Wb = (int)((size_t)200 * 1024 * 1024 / perSlot);
        if (Wb < 1) Wb = 1;
        if (Wb > 16) Wb = 16;
        const int slots = dynamic ? Wb : 1;

        Dev dMono, dOutL, dOutR, dKeys, nz, dTaps, dTapCount, dHist, xbuf, ibuf, spec;
        dMono.alloc((size_t)job.inFrames * sizeof(float));
        ART_CHECK(cudaMemcpy(dMono.p, monoIn, (size_t)job.inFrames * sizeof(float), cudaMemcpyHostToDevice));
        dOutL.alloc((size_t)outLen * sizeof(float));
        dOutR.alloc((size_t)outLen * sizeof(float));
        ART_CHECK(cudaMemset(dOutL.p, 0, (size_t)outLen * sizeof(float)));
        ART_CHECK(cudaMemset(dOutR.p, 0, (size_t)outLen * sizeof(float)));
        int keyUse = dynamic ? job.keyCount : 1;
        dKeys.alloc((size_t)keyUse * sizeof(ArtKeyframe));
        ART_CHECK(cudaMemcpy(dKeys.p, keysIn, (size_t)keyUse * sizeof(ArtKeyframe), cudaMemcpyHostToDevice));
        dTaps.alloc((size_t)slots * tapCap * sizeof(Tap));
        dTapCount.alloc((size_t)slots * sizeof(int));
        dHist.alloc((size_t)slots * 2 * ART_BANDS * nb * sizeof(float));
        xbuf.alloc((size_t)Wb * N * sizeof(float2));
        ibuf.alloc((size_t)slots * N * sizeof(float2));
        spec.alloc((size_t)slots * N * sizeof(float2));

        // noise tables of the late tail (once)
        if (job.raytrace)
        {
            nz.alloc((size_t)2 * ART_BANDS * N * sizeof(float));
            Dev tmp;
            tmp.alloc((size_t)N * sizeof(float2));
            for (int b = 0; b < ART_BANDS; b++)
            {
                ART_KERNEL(k_noise_fill, ART_GRID(N), ART_BLOCK, tmp.as<float2>(), N, b, job.seed + 17u);
                fft(tmp.as<float2>(), 1, N, true);
                ART_KERNEL(k_noise_split, ART_GRID(N), ART_BLOCK, tmp.as<float2>(), N, b, nz.as<float>());
            }
            ART_CHECK(cudaDeviceSynchronize());
        }

        Scene scene;
        int curEpoch = -2;
        auto ensureScene = [&](int epoch)
        {
            if (epoch == curEpoch) return;
            if (epoch < 0 || epoch >= epochCount) fail("keyframe points at an unknown epoch");
            scene = Scene();
            buildScene(epochs[epoch], scene);
            curEpoch = epoch;
        };

        // builds the filters of keys [k0, k0 + count) into spec slots 0..count-1
        auto buildFilters = [&](int k0, int count)
        {
            ART_CHECK(cudaMemset(dTapCount.p, 0, (size_t)slots * sizeof(int)));
            ART_CHECK(cudaMemset(dHist.p, 0, (size_t)slots * 2 * ART_BANDS * nb * sizeof(float)));
            for (int s = 0; s < count; s++)
            {
                if (cancelled(cancel)) fail("cancelled");
                ArtKeyframe kk;
                ART_CHECK(cudaMemcpy(&kk, dKeys.as<ArtKeyframe>() + (k0 + s), sizeof(ArtKeyframe), cudaMemcpyDeviceToHost));
                ensureScene(kk.epoch);
                ART_KERNEL(k_direct, 1, 1, scene.view(), d_mats, job, dKeys.as<ArtKeyframe>(), k0 + s, s, dTaps.as<Tap>(), dTapCount.as<int>(), dHist.as<float>(), nb, histBin, tapCap);
                if (job.raytrace)
                {
                    const int chunk = 131072;
                    for (int base = 0; base < job.raysPerKey; base += chunk)
                    {
                        int cnt = job.raysPerKey - base < chunk ? job.raysPerKey - base : chunk;
                        ART_KERNEL(k_trace, ART_GRID(cnt), ART_BLOCK, scene.view(), d_mats, job, dKeys.as<ArtKeyframe>(), k0 + s, s,
                                   dTaps.as<Tap>(), dTapCount.as<int>(), dHist.as<float>(), nb, histBin, tapCap, base, cnt);
                        ART_CHECK(cudaDeviceSynchronize());
                    }
                }
            }
            ART_CHECK(cudaDeviceSynchronize());
            const float* nzp = job.raytrace ? nz.as<float>() : nullptr;
            if (job.raytrace)
            {
                ART_KERNEL(k_late_ir, ART_GRID((long long)count * N), ART_BLOCK, dHist.as<float>(), nb, histBin, nzp, N, job.irFrames, count, ibuf.as<float2>());
                fft(ibuf.as<float2>(), count, N, false);
            }
            else
            {
                ART_CHECK(cudaMemset(ibuf.p, 0, (size_t)slots * N * sizeof(float2)));
            }
            for (int s = 0; s < count; s++)
            {
                ART_KERNEL(k_spec, ART_GRID(N), ART_BLOCK, dTaps.as<Tap>(), dTapCount.as<int>(), tapCap, dKeys.as<ArtKeyframe>(), k0, ibuf.as<float2>(), N, s, job, spec.as<float2>());
                ART_CHECK(cudaDeviceSynchronize());
            }
        };

        if (!dynamic) buildFilters(0, 1);

        for (int w0 = 0; w0 < windowCount; w0 += Wb)
        {
            if (cancelled(cancel)) fail("cancelled");
            int cnt = windowCount - w0 < Wb ? windowCount - w0 : Wb;
            if (dynamic) buildFilters(w0, cnt);
            ART_KERNEL(k_input, ART_GRID((long long)cnt * N), ART_BLOCK, dMono.as<float>(), job.inFrames, B, N, w0, cnt, xbuf.as<float2>());
            fft(xbuf.as<float2>(), cnt, N, false);
            ART_KERNEL(k_mul, ART_GRID((long long)cnt * N), ART_BLOCK, xbuf.as<float2>(), spec.as<float2>(), N, cnt, dynamic ? 0 : 1, 0);
            fft(xbuf.as<float2>(), cnt, N, true);
            ART_KERNEL(k_ola, ART_GRID((long long)cnt * span), ART_BLOCK, xbuf.as<float2>(), N, B, w0, cnt, span, outLen, dOutL.as<float>(), dOutR.as<float>());
            ART_CHECK(cudaDeviceSynchronize());
        }

        ART_CHECK(cudaMemcpy(outLeft, dOutL.p, (size_t)outLen * sizeof(float), cudaMemcpyDeviceToHost));
        ART_CHECK(cudaMemcpy(outRight, dOutR.p, (size_t)outLen * sizeof(float), cudaMemcpyDeviceToHost));
        return 0;
    }
    catch (ArtErr&) { return 1; }
}

// ============================================================================================================== live streaming
// A stream renders one speaker hop by hop (see AudioRT.h). Per hop, all on the GPU, nothing waited for:
//   input    : the source read with the moving delay of the direct sound (= Doppler), cubic interpolation; frame = previous block + this block (overlap-save, 2 hops)
//   filter   : only when the pose changed. Rays from the speaker with FIXED seeds (the filter changes smoothly with the pose). Early echoes stay separate taps, the rest goes into an
//              energy histogram with 4 channels (E, E ax, E ay, E az per band): the ear shading is linear in the direction, so a turning head only re-synthesises, no re-trace.
//              The filter is made per PARTITION of one hop: late tail in the time domain (band noise shaped by the histogram) + one batched FFT; the echoes are added in the
//              frequency domain of the first partitions only (cost = taps x 2 hops of bins).
//   convolve : uniformly partitioned: spectra of the last P input frames x the P filter partitions, summed, one inverse FFT. The previous and the new filter are both run
//              and faded into each other over the hop (no clicks when the room changes).
// Everything in the filter is relative to the direct sound (the direct delay is the input delay); ART_PRE samples of pre-delay keep the ear offsets and the
// fractional delays of the first echoes causal.
#define ART_HCH 4
#define ART_PRE 16
#define ART_SLOTS 8
#define ART_KS(kernel, grid, block, stream, ...) do { ART_EXPAND(ART_LAUNCHS(kernel, grid, block, stream, __VA_ARGS__)); ART_CHECK(cudaGetLastError()); } while (0)

struct TNode { V3 mn; V3 mx; int a; int b; };            // a < 0: leaf, instance = -a - 1; otherwise the children a and b
struct GInst { SceneView blas; float inv[12]; float w[12]; };   // 4 rows of 3 of the matrix (row 3 = translation): p' = p * M
struct World { const TNode* nodes; const GInst* inst; int nodeCount; int instCount; };
struct WHit { int inst; int tri; };

ART_HD inline V3 xfP(const float* m, V3 p) { return v3(p.x * m[0] + p.y * m[3] + p.z * m[6] + m[9], p.x * m[1] + p.y * m[4] + p.z * m[7] + m[10], p.x * m[2] + p.y * m[5] + p.z * m[8] + m[11]); }
ART_HD inline V3 xfD(const float* m, V3 d) { return v3(d.x * m[0] + d.y * m[3] + d.z * m[6], d.x * m[1] + d.y * m[4] + d.z * m[7], d.x * m[2] + d.y * m[5] + d.z * m[8]); }

// closest (or any) hit in the world. The ray goes into the mesh space of each instance with the direction NOT normalised, so t is the same in both spaces.
ART_DEV inline float traceWorld(const World& w, V3 o, V3 d, float tmax, WHit* hit, bool anyHit)
{
    if (w.nodeCount == 0) return -1.0f;
    V3 inv = v3(safeInv(d.x), safeInv(d.y), safeInv(d.z));
    int stack[64];
    int sp = 0;
    stack[sp++] = 0;
    float best = tmax;
    int bi = -1, bt = -1;
    while (sp > 0)
    {
        const TNode& nd = w.nodes[stack[--sp]];
        BB b; b.mn = nd.mn; b.mx = nd.mx;
        if (!hitBox(b, o, inv, best)) continue;
        if (nd.a < 0)
        {
            int ii = -nd.a - 1;
            const GInst& g = w.inst[ii];
            V3 lo = xfP(g.inv, o);
            V3 ld = xfD(g.inv, d);
            int ti = -1;
            float t = traceRay(g.blas, lo, ld, best, &ti, anyHit);
            if (t > 0.0f) { best = t; bi = ii; bt = ti; if (anyHit) break; }
            continue;
        }
        if (sp < 62) { stack[sp++] = nd.a; stack[sp++] = nd.b; }
    }
    if (bi < 0) return -1.0f;
    if (hit) { hit->inst = bi; hit->tri = bt; }
    return best;
}

ART_DEV inline Tri worldTri(const GInst& g, int ti)
{
    Tri t = g.blas.tris[ti];
    t.a = xfP(g.w, t.a); t.b = xfP(g.w, t.b); t.c = xfP(g.w, t.c);
    return t;
}

// like addTap, but the histogram keeps 4 channels per band: E, E ax, E ay, E az
// tapOk: whether this echo MAY become a separate tap. The caller decides it from the ray's number (never from the order the GPU threads arrive in), so the same rays are the discrete echoes in
// every trace; the energy of the others goes into the histogram. (With first come first served the discrete set changed at random from trace to trace: audible as crackle and level jumps.)
ART_DEV inline void addTapW(const ArtJob& job, Tap* taps, int* tapCount, float* hist, int nb, int histBin, int tapCap, float t, V3 a, float sg, const float* E, float tEarlyEnd, bool tapOk)
{
    if (t < 0.0f) t = 0.0f;
    if (t * (float)job.sampleRate >= (float)job.irFrames - 1.0f) return;
    float emax = 0.0f;
    for (int b = 0; b < ART_BANDS; b++) emax = fmaxf(emax, E[b]);
    if (!(emax > 1e-12f)) return;
    if (tapOk && t < tEarlyEnd)
    {
        int idx = atomicAdd(tapCount, 1);
        if (idx < tapCap)
        {
            Tap& tp = taps[idx];
            tp.t = t; tp.ax = a.x; tp.ay = a.y; tp.az = a.z; tp.sg = sg;
            for (int b = 0; b < ART_BANDS; b++) tp.E[b] = E[b];
            return;
        }
    }
    int bin = (int)(t * (float)job.sampleRate / (float)histBin);
    if (bin >= nb) bin = nb - 1;
    for (int b = 0; b < ART_BANDS; b++)
    {
        atomicAdd(&hist[(0 * ART_BANDS + b) * nb + bin], E[b]);
        atomicAdd(&hist[(1 * ART_BANDS + b) * nb + bin], E[b] * a.x);
        atomicAdd(&hist[(2 * ART_BANDS + b) * nb + bin], E[b] * a.y);
        atomicAdd(&hist[(3 * ART_BANDS + b) * nb + bin], E[b] * a.z);
    }
}

ART_DEV inline float segTransmitW(const World& wd, const ArtMaterial* mats, V3 a, V3 b, int band, float tscale)
{
    V3 to = b - a;
    float len = length(to);
    if (len < 1e-5f) return 1.0f;
    V3 d = to * (1.0f / len);
    float T = 1.0f, rem = len;
    V3 o = a;
    for (int it = 0; it < 8 && rem > 0.0f; it++)
    {
        WHit h;
        float t = traceWorld(wd, o, d, rem, &h, false);
        if (t < 0.0f) break;
        T *= powf(fminf(fmaxf(mats[wd.inst[h.inst].blas.tris[h.tri].mat].transmit[band], 1e-6f), 1.0f), tscale);
        o = o + d * (t + 1e-3f);
        rem -= t + 1e-3f;
        if (T < 1e-9f) break;
    }
    return T;
}

ART_DEV inline void softDirectW(const World& wd, const ArtMaterial* mats, const ArtJob& job, V3 emit, V3 head, V3 dir, float dist, float* T)
{
    V3 u, v;
    softBasis(dir, &u, &v);
    V3 mid = (emit + head) * 0.5f;
    for (int b = 0; b < ART_BANDS; b++)
    {
        float R = softRadius(b, dist, job.speedOfSound);
        float amp = 0.0f;
        for (int j = 0; j < ART_SOFT_N; j++)
        {
            V3 P = softPoint(mid, u, v, R, j);
            amp += sqrtf(segTransmitW(wd, mats, emit, P, b, job.transmissionScale) * segTransmitW(wd, mats, P, head, b, job.transmissionScale));
        }
        amp *= 1.0f / (float)ART_SOFT_N;
        T[b] = amp * amp;
    }
}

__global__ void k_w_direct(World wd, const ArtMaterial* mats, ArtJob job, ArtKeyframe k, Tap* taps, int* tapCount, float* hist, int nb, int histBin, int tapCap)
{
    if (ART_TID() != 0) return;
    V3 emit = v3(k.emitterPos[0], k.emitterPos[1], k.emitterPos[2]);
    V3 head = v3(k.headPos[0], k.headPos[1], k.headPos[2]);
    V3 fwd = normalize(v3(k.emitterFwd[0], k.emitterFwd[1], k.emitterFwd[2]));
    V3 to = head - emit;
    float dist = length(to);
    V3 dir = dist > 1e-6f ? to * (1.0f / dist) : v3(0.0f, 0.0f, 1.0f);
    float T[ART_BANDS];
    for (int b = 0; b < ART_BANDS; b++) T[b] = 1.0f;
    softDirectW(wd, mats, job, emit, head, dir, dist, T);   // every wall between speaker and head lets a share through, softly (see softDirect)
    float d = fmaxf(dist, 0.25f);
    float E[ART_BANDS];
    for (int b = 0; b < ART_BANDS; b++)
    {
        float air = powf(10.0f, -airDb(b) * job.airScale * dist * 0.1f);
        E[b] = dirGain(job, b, dot(fwd, dir)) * T[b] * air / (4.0f * ART_PI * d * d);
    }
    addTapW(job, taps, tapCount, hist, nb, histBin, tapCap, 0.0f, dir * -1.0f, 1.0f, E, 1e30f, true);
}

__global__ void k_w_trace(World wd, const ArtMaterial* mats, ArtJob job, ArtKeyframe k, Tap* taps, int* tapCount, float* hist, int nb, int histBin, int tapCap, int rayCount)
{
    int ray = (int)ART_TID();
    if (ray >= rayCount) return;
    V3 emit = v3(k.emitterPos[0], k.emitterPos[1], k.emitterPos[2]);
    V3 head = v3(k.headPos[0], k.headPos[1], k.headPos[2]);
    V3 fwd = normalize(v3(k.emitterFwd[0], k.emitterFwd[1], k.emitterFwd[2]));
    float dd = length(head - emit) / job.speedOfSound;   // everything is relative to the direct sound
    float tEarlyEnd = job.earlySeconds;
    float tMax = (float)job.irFrames / (float)job.sampleRate + dd;
    // Only the first tapRays rays may become discrete early echoes (about tapCap / (bounces + 1) of them, so the cap is practically never hit); the others feed the histogram.
    // Decided by the ray number, so it is the same set in every trace.
    const int tapRays = tapCap / (job.maxBounces + 1) > 1 ? tapCap / (job.maxBounces + 1) : 1;
    const bool tapOk = ray < tapRays;

    Rng rng; rng.s = hash32(job.seed ^ (uint32_t)ray * 0x85EBCA6Bu);   // the same rays every update
    float u1 = rng.next(), u2 = rng.next();
    float cz = 1.0f - 2.0f * u1;
    float sz = sqrtf(fmaxf(0.0f, 1.0f - cz * cz));
    float ph = 2.0f * ART_PI * u2;
    V3 dir = v3(sz * cosf(ph), sz * sinf(ph), cz);

    float T[ART_BANDS];
    float t0sum = 0.0f;
    float invN = 1.0f / (float)job.raysPerKey;
    for (int b = 0; b < ART_BANDS; b++) { T[b] = dirGain(job, b, dot(fwd, dir)) * invN; t0sum += T[b]; }

    V3 pos = emit;
    float dist = 0.0f;
    bool allSpecular = true;
    for (int bounce = 0; bounce <= job.maxBounces; bounce++)
    {
        WHit h; h.inst = -1; h.tri = -1;
        float tHit = traceWorld(wd, pos, dir, 1e9f, &h, false);
        float segLen = tHit < 0.0f ? 1e9f : tHit;

        if (allSpecular && bounce >= 1)
        {
            // Mirror paths: a ray counts when it passes the head within detectR. A 12 cm sphere was hit by only a handful of the rays, so an echo was there in one trace and gone in the next, and a single hit
            // was several times louder than the direct sound (crackle, +-15 dB). The sphere now grows with the path length (a cone of rays) and the hit is weighted smoothly (1 at the centre, 0 at the
            // edge), so an echo fades in and out as the head moves and every hit is much weaker.
            V3 oc = head - pos;
            float tca = dot(oc, dir);
            float pathLen = dist + fmaxf(tca, 0.0f);
            float detectR = fminf(fmaxf(0.1f * pathLen, 0.3f), 1.5f);
            if (tca > 0.0f && tca < segLen)
            {
                float d2 = dot(oc, oc) - tca * tca;
                if (d2 < detectR * detectR)
                {
                    float w = 1.0f - d2 / (detectR * detectR);   // integrates to (pi r^2) / 2 over the disc
                    float E[ART_BANDS];
                    float tt = (dist + tca) / job.speedOfSound;
                    for (int b = 0; b < ART_BANDS; b++)
                        E[b] = T[b] * w * powf(10.0f, -airDb(b) * job.airScale * (dist + tca) * 0.1f) / (0.5f * ART_PI * detectR * detectR);
                    addTapW(job, taps, tapCount, hist, nb, histBin, tapCap, tt - dd, dir * -1.0f, 1.0f, E, tEarlyEnd, tapOk);
                }
            }
        }
        if (tHit < 0.0f) break;

        dist += tHit;
        if (dist / job.speedOfSound > tMax) break;
        V3 p = pos + dir * tHit;
        const GInst& gi = wd.inst[h.inst];
        Tri tri = worldTri(gi, h.tri);
        V3 n = faceNormal(tri, dir);
        const ArtMaterial& m = mats[tri.mat];
        float s = fminf(fmaxf(m.scatter * job.scatterScale, 0.0f), 1.0f);

        float sum = 0.0f;
        for (int b = 0; b < ART_BANDS; b++)
        {
            float refl = 1.0f - fminf(fmaxf(m.absorb[b] * job.absorptionScale, 0.0f), 1.0f);
            T[b] *= refl * powf(10.0f, -airDb(b) * job.airScale * tHit * 0.1f);
            sum += T[b];
        }
        if (sum < t0sum * 1e-6f) break;

        if (s > 0.0f)   // next event estimation: the diffuse share of this bounce, seen from the head
        {
            V3 from = p + n * 1e-3f;
            V3 toHead = head - from;
            float d2 = dot(toHead, toHead);
            float d = sqrtf(d2);
            if (d > 1e-4f)
            {
                V3 u = toHead * (1.0f / d);
                float cosT = dot(n, u);
                if (cosT > 0.0f && traceWorld(wd, from, u, d - 2e-3f, nullptr, true) < 0.0f)
                {
                    float dc2 = fmaxf(d2, 0.01f);
                    float E[ART_BANDS];
                    float tt = (dist + d) / job.speedOfSound;
                    for (int b = 0; b < ART_BANDS; b++)
                        E[b] = T[b] * s * cosT / (ART_PI * dc2) * powf(10.0f, -airDb(b) * job.airScale * d * 0.1f);
                    float sg = (hash32(job.seed + (uint32_t)(ray * 31 + bounce) * 2654435761u) & 1u) ? 1.0f : -1.0f;   // diffuse echoes are incoherent
                    addTapW(job, taps, tapCount, hist, nb, histBin, tapCap, tt - dd, u * -1.0f, sg, E, tEarlyEnd, tapOk);
                }
            }
        }

        if (rng.next() < s)
        {
            allSpecular = false;
            V3 w = fabsf(n.x) > 0.9f ? v3(0.0f, 1.0f, 0.0f) : v3(1.0f, 0.0f, 0.0f);
            V3 tx = normalize(cross(w, n));
            V3 ty = cross(n, tx);
            float a1 = rng.next(), a2 = rng.next();
            float rr = sqrtf(a1), pp = 2.0f * ART_PI * a2;
            dir = normalize(tx * (rr * cosf(pp)) + ty * (rr * sinf(pp)) + n * sqrtf(fmaxf(0.0f, 1.0f - a1)));
        }
        else
        {
            dir = normalize(dir - n * (2.0f * dot(dir, n)));
        }
        pos = p + n * 1e-3f;
    }
}

// late tail of partition p (time p*B .. (p+1)*B), time domain, packed re = left, im = right; the second half of the 2B frame is zero
__global__ void k_late_part(const float* hist, int nb, int histBin, const float* nz /* [2][8][Nn] */, int Nn, int B, int P, ArtKeyframe k, float2* out)
{
    long long g = ART_TID();
    int N2 = 2 * B;
    if (g >= (long long)P * N2) return;
    int p = (int)(g / N2), n = (int)(g % N2);
    float re = 0.0f, im = 0.0f;
    if (n < B)
    {
        int idx = p * B + n;
        float pos = ((float)idx + 0.5f) / (float)histBin - 0.5f;
        int i0 = (int)floorf(pos);
        float fr = pos - (float)i0;
        int i1 = i0 + 1;
        if (i0 < 0) i0 = 0;
        if (i1 < 0) i1 = 0;
        if (i0 > nb - 1) i0 = nb - 1;
        if (i1 > nb - 1) i1 = nb - 1;
        for (int ear = 0; ear < 2; ear++)
        {
            float sgn = ear == 0 ? -1.0f : 1.0f;
            float acc = 0.0f;
            for (int b = 0; b < ART_BANDS; b++)
            {
                float m[4];
                for (int c = 0; c < 4; c++)
                {
                    const float* hb = hist + (c * ART_BANDS + b) * nb;
                    m[c] = hb[i0] + (hb[i1] - hb[i0]) * fr;
                }
                float e = m[0] + headShadow(b) * sgn * (m[1] * k.headRight[0] + m[2] * k.headRight[1] + m[3] * k.headRight[2]);
                if (e > 0.0f) acc += nz[((long long)ear * ART_BANDS + b) * Nn + idx] * sqrtf(4.0f * ART_PI * e / (float)histBin);
            }
            if (ear == 0) re = acc; else im = acc;
        }
    }
    out[g] = f2(re, im);
}

// filter spectra: Hc(f) = HL(f) + i HR(f) of every partition = FFT of the late part + the early echoes (only partitions < Pe)
__global__ void k_spec_part(const Tap* taps, const int* tapCount, int tapCap, int Pe, const float2* late /* null = no late tail */, int B, int P, ArtJob job, ArtKeyframe k, float2* spec)
{
    long long g = ART_TID();
    int N2 = 2 * B;
    if (g >= (long long)P * N2) return;
    int p = (int)(g / N2), f = (int)(g % N2);
    int fs = f <= N2 / 2 ? f : f - N2;
    int fm = fs < 0 ? -fs : fs;

    float hr[2] = { 0, 0 }, hi[2] = { 0, 0 };
    if (p < Pe)
    {
        float freq = (float)fm * (float)job.sampleRate / (float)N2;
        int lo; float wl, wh;
        bandWeights(freq, &lo, &wl, &wh);
        float M = (float)(N2 / 2);
        float e0 = 0.8f * M;
        float taper = 1.0f;   // fractional delays need the top of the band empty, or they wrap round the partition
        if ((float)fm > e0) { float c = cosf(0.5f * ART_PI * ((float)fm - e0) / (M - e0)); taper = c * c; }
        V3 headRight = v3(k.headRight[0], k.headRight[1], k.headRight[2]);
        int count = *tapCount;
        if (count > tapCap) count = tapCap;
        float sr = (float)job.sampleRate;
        float lo0 = (float)(p * B) - 40.0f, hi0 = (float)((p + 1) * B) + 40.0f;
        for (int ear = 0; ear < 2; ear++)
        {
            float sgn = ear == 0 ? -1.0f : 1.0f;
            float accRe = 0.0f, accIm = 0.0f;
            for (int i = 0; i < count; i++)
            {
                const Tap& t = taps[i];
                float raw = t.t * sr + (float)ART_PRE;
                if (raw < lo0 || raw >= hi0) continue;
                float ar = t.ax * headRight.x + t.ay * headRight.y + t.az * headRight.z;
                float g0 = fmaxf(0.0f, 1.0f + headShadow(lo) * sgn * ar);
                float g1 = fmaxf(0.0f, 1.0f + headShadow(lo + 1) * sgn * ar);
                float e = wl * t.E[lo] * g0 + wh * t.E[lo + 1] * g1;
                if (!(e > 0.0f)) continue;
                float amp = t.sg * sqrtf(4.0f * ART_PI * e) * taper;
                float te = t.t - sgn * ar * (job.earSpacing * 0.5f) / job.speedOfSound;
                float ts = te * sr + (float)ART_PRE - (float)(p * B);
                if (ts + (float)(p * B) < 2.0f) ts = 2.0f - (float)(p * B);
                float ti = floorf(ts), tf = ts - ti;
                long long c1 = ((long long)fs * (long long)ti) % (long long)N2;
                if (c1 < 0) c1 += N2;
                float cyc = (float)c1 / (float)N2 + (float)fs * tf / (float)N2;
                float s, c;
                sincosf(-2.0f * ART_PI * cyc, &s, &c);
                accRe += amp * c;
                accIm += amp * s;
            }
            hr[ear] = accRe; hi[ear] = accIm;
        }
    }
    float lre = 0.0f, lim = 0.0f, rre = 0.0f, rim = 0.0f;
    if (late)   // U = FFT(left + i right)  ->  L = (U(f) + conj(U(-f))) / 2,  R = (U(f) - conj(U(-f))) / 2i
    {
        float2 u = late[(long long)p * N2 + f];
        float2 uc = late[(long long)p * N2 + ((N2 - f) % N2)];
        lre = 0.5f * (u.x + uc.x); lim = 0.5f * (u.y - uc.y);
        rre = 0.5f * (u.y + uc.y); rim = -0.5f * (u.x - uc.x);
    }
    float Lr = hr[0] + lre, Li = hi[0] + lim;
    float Rr = hr[1] + rre, Ri = hi[1] + rim;
    spec[g] = f2(Lr - Ri, Li + Rr);
}

ART_DEV inline float ringAt(const float* ring, int mask, long long i) { return i < 0 ? 0.0f : ring[i & (long long)mask]; }

ART_DEV inline float cubicAt(const float* ring, int mask, double pos)
{
    long long i = (long long)floor(pos);
    float t = (float)(pos - (double)i);
    float y0 = ringAt(ring, mask, i - 1), y1 = ringAt(ring, mask, i), y2 = ringAt(ring, mask, i + 1), y3 = ringAt(ring, mask, i + 2);
    return 0.5f * ((2.0f * y1) + (y2 - y0) * t + (2.0f * y0 - 5.0f * y1 + 4.0f * y2 - y3) * t * t + (3.0f * y1 - y0 - 3.0f * y2 + y3) * t * t * t);
}

// the frame of one hop: previous block (its own delay ramp) then this block; sample i of a block is read at  srcPos0 + i - delay(i) + PRE
__global__ void k_input_hop(const float* ring, int mask, int B, double sp0p, double d0p, double d1p, double sp0, double d0, double d1, float g0p, float g1p, float g0, float g1, float2* x)
{
    int n = (int)ART_TID();
    if (n >= 2 * B) return;
    bool second = n >= B;
    int i = second ? n - B : n;
    double sp = second ? sp0 : sp0p, da = second ? d0 : d0p, db = second ? d1 : d1p;
    float ga = second ? g0 : g0p, gb = second ? g1 : g1p;
    double pos = sp + (double)i - (da + (db - da) * (double)i / (double)B) + (double)ART_PRE;
    x[n] = f2(cubicAt(ring, mask, pos) * (ga + (gb - ga) * ((float)i / (float)B)), 0.0f);
}

// frames of the R hops before hop0 with a constant delay: frame of hop h covers source positions srcPos0 - (hop0 - h + 1) B + n
__global__ void k_input_pre(const float* ring, int mask, int B, int R, double srcPos0, double delay, float2* x)
{
    long long g = ART_TID();
    int N2 = 2 * B;
    if (g >= (long long)R * N2) return;
    int r = (int)(g / N2), n = (int)(g % N2);
    long long back = (long long)(R - r) + 1;   // hop h = hop0 - R + r  ->  hop0 - h + 1 = R - r + 1
    double pos = srcPos0 - (double)(back * B) + (double)n - delay + (double)ART_PRE;
    x[g] = f2(cubicAt(ring, mask, pos), 0.0f);
}

// y[set][f] = sum over partitions p of X[(slot - p) mod P][f] * H_set[p][f]
__global__ void k_mac(const float2* X, const float2* hA, const float2* hB, int P, int N2, int slot, int sets, float2* y)
{
    long long g = ART_TID();
    if (g >= (long long)sets * N2) return;
    int set = (int)(g / N2), f = (int)(g % N2);
    const float2* h = set == 0 ? hA : hB;
    float ar = 0.0f, ai = 0.0f;
    for (int p = 0; p < P; p++)
    {
        int sl = slot - p;
        if (sl < 0) sl += P;
        float2 a = X[(long long)sl * N2 + f];
        float2 b = h[(long long)p * N2 + f];
        ar += a.x * b.x - a.y * b.y;
        ai += a.x * b.y + a.y * b.x;
    }
    y[g] = f2(ar, ai);
}

// last half of the inverse FFT = the new block (overlap-save); fade from the old filter to the new one over the block
__global__ void k_stream_out(const float2* y, int B, int sets, float* out)
{
    int i = (int)ART_TID();
    if (i >= B) return;
    int N2 = 2 * B;
    float s = 1.0f / (float)N2;
    float2 a = y[B + i];
    float l = a.x, r = a.y;
    if (sets > 1)
    {
        float2 b = y[N2 + B + i];
        float w = ((float)i + 0.5f) / (float)B;
        l = l + (b.x - l) * w;
        r = r + (b.y - r) * w;
    }
    out[i] = l * s;
    out[B + i] = r * s;
}

// ---------------------------------------------------------------------------------------------------------------------------------- host
namespace
{
#ifndef ART_CPU_TEST
// cuFFT plans: one per (stream, N, batch), created on first use (art_stream_create warms the ones the hot path needs). Same convention as the kernels:
// natural order, forward = exp(-i), inverse = exp(+i), both unnormalised.
struct FftKey
{
    cudaStream_t st; int N, batch;
    bool operator<(const FftKey& o) const { return st != o.st ? (uintptr_t)st < (uintptr_t)o.st : (N != o.N ? N < o.N : batch < o.batch); }
};
std::map<FftKey, cufftHandle> g_fftPlans;
std::mutex g_fftLock;

bool fftPlanGet(cudaStream_t st, int N, int batch, cufftHandle* out)
{
    std::lock_guard<std::mutex> l(g_fftLock);
    FftKey k{ st, N, batch };
    auto it = g_fftPlans.find(k);
    if (it != g_fftPlans.end()) { *out = it->second; return true; }
    cufftHandle plan;
    if (cufftPlan1d(&plan, N, CUFFT_C2C, batch) != CUFFT_SUCCESS) return false;
    if (cufftSetStream(plan, st) != CUFFT_SUCCESS) { cufftDestroy(plan); return false; }
    g_fftPlans[k] = plan;
    *out = plan;
    return true;
}

void fftPlansDrop(cudaStream_t st)
{
    std::lock_guard<std::mutex> l(g_fftLock);
    for (auto it = g_fftPlans.begin(); it != g_fftPlans.end();)
    {
        if (it->first.st == st) { cufftDestroy(it->second); it = g_fftPlans.erase(it); }
        else ++it;
    }
}

bool fftCu(float2* d, int batch, int N, bool inverse, cudaStream_t st)
{
    cufftHandle plan;
    if (!fftPlanGet(st, N, batch, &plan)) return false;
    return cufftExecC2C(plan, (cufftComplex*)d, (cufftComplex*)d, inverse ? CUFFT_INVERSE : CUFFT_FORWARD) == CUFFT_SUCCESS;
}
#endif

void fftS(float2* d, int batch, int N, bool inverse, cudaStream_t st)
{
#ifndef ART_CPU_TEST
    if (fftCu(d, batch, N, inverse, st)) return;
#endif
    int logN = 0;
    while ((1 << logN) < N) logN++;
    ART_KS(k_bitrev, ART_GRID((long long)batch * N), ART_BLOCK, st, d, N, logN, batch);
    for (int half = 1; half < N; half *= 2)
        ART_KS(k_fft_stage, ART_GRID((long long)batch * (N / 2)), ART_BLOCK, st, d, N, half, batch, inverse ? 1.0f : -1.0f);
}

bool inv4(const float* m, float* o)   // inverse of a 4x4 (row major); false = singular
{
    double a[4][8];
    for (int i = 0; i < 4; i++)
        for (int j = 0; j < 4; j++) { a[i][j] = m[i * 4 + j]; a[i][4 + j] = i == j ? 1.0 : 0.0; }
    for (int c = 0; c < 4; c++)
    {
        int pv = c;
        for (int r = c + 1; r < 4; r++) if (std::fabs(a[r][c]) > std::fabs(a[pv][c])) pv = r;
        if (std::fabs(a[pv][c]) < 1e-12) return false;
        if (pv != c) for (int j = 0; j < 8; j++) std::swap(a[pv][j], a[c][j]);
        double d = a[c][c];
        for (int j = 0; j < 8; j++) a[c][j] /= d;
        for (int r = 0; r < 4; r++)
        {
            if (r == c) continue;
            double f = a[r][c];
            if (f == 0.0) continue;
            for (int j = 0; j < 8; j++) a[r][j] -= f * a[c][j];
        }
    }
    for (int i = 0; i < 4; i++)
        for (int j = 0; j < 4; j++) o[i * 4 + j] = (float)a[i][4 + j];
    return true;
}

// the bottom level tree of a mesh: mesh space, built once with the same kernels as the scene (identity matrix). Caller holds g_reg.
void buildBlas(MeshGpu& m)
{
    if (m.btris || m.tris == 0) return;
    int n = m.tris < 2 ? 2 : m.tris;
    Dev raw, keys, tris, child, parent, bb, cnt, w;
    raw.alloc((size_t)n * sizeof(Tri));
    float ident[16] = { 1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,0,1 };
    w.alloc(16 * sizeof(float));
    ART_CHECK(cudaMemcpy(w.p, ident, sizeof(ident), cudaMemcpyHostToDevice));
    ART_KERNEL(k_transform, ART_GRID(m.tris), ART_BLOCK, m.pos, m.idx, m.mat, m.tris, w.as<float>(), raw.as<Tri>(), 0);
    if (m.tris < 2) ART_KERNEL(k_pad, 1, 1, raw.as<Tri>(), m.tris, 2);
    V3 ext = m.mx - m.mn;
    V3 sinv = v3(1.0f / fmaxf(ext.x, 1e-6f), 1.0f / fmaxf(ext.y, 1e-6f), 1.0f / fmaxf(ext.z, 1e-6f));
    keys.alloc((size_t)n * sizeof(uint64_t));
    ART_KERNEL(k_morton, ART_GRID(n), ART_BLOCK, raw.as<Tri>(), n, m.mn, sinv, keys.as<uint64_t>());
    art_sort_u64(keys.as<uint64_t>(), n);
    tris.alloc((size_t)n * sizeof(Tri));
    ART_KERNEL(k_reorder, ART_GRID(n), ART_BLOCK, raw.as<Tri>(), keys.as<uint64_t>(), n, tris.as<Tri>());
    child.alloc((size_t)(n - 1) * sizeof(I2));
    parent.alloc((size_t)(2 * n - 1) * sizeof(int));
    bb.alloc((size_t)(2 * n - 1) * sizeof(BB));
    cnt.alloc((size_t)(n - 1) * sizeof(int));
    ART_CHECK(cudaMemset(parent.p, 0xFF, (size_t)(2 * n - 1) * sizeof(int)));
    ART_CHECK(cudaMemset(cnt.p, 0, (size_t)(n - 1) * sizeof(int)));
    ART_KERNEL(k_karras, ART_GRID(n - 1), ART_BLOCK, keys.as<uint64_t>(), n, child.as<I2>(), parent.as<int>());
    ART_CHECK(cudaDeviceSynchronize());
    ART_KERNEL(k_bounds, ART_GRID(n), ART_BLOCK, tris.as<Tri>(), n, bb.as<BB>(), parent.as<int>(), cnt.as<int>(), child.as<I2>());
    ART_CHECK(cudaDeviceSynchronize());
    m.btris = (Tri*)tris.release(); m.bbb = (BB*)bb.release(); m.bchild = (I2*)child.release(); m.bn = n;
}

int tlasBuild(std::vector<TNode>& nodes, const std::vector<BB>& bx, std::vector<int>& ids, int lo, int hi)
{
    int idx = (int)nodes.size();
    nodes.push_back(TNode());
    BB u; u.mn = bx[(size_t)ids[(size_t)lo]].mn; u.mx = bx[(size_t)ids[(size_t)lo]].mx;
    for (int i = lo + 1; i < hi; i++)
    {
        const BB& b = bx[(size_t)ids[(size_t)i]];
        u.mn = v3(std::min(u.mn.x, b.mn.x), std::min(u.mn.y, b.mn.y), std::min(u.mn.z, b.mn.z));
        u.mx = v3(std::max(u.mx.x, b.mx.x), std::max(u.mx.y, b.mx.y), std::max(u.mx.z, b.mx.z));
    }
    TNode nd; nd.mn = u.mn; nd.mx = u.mx; nd.a = 0; nd.b = 0;
    if (hi - lo == 1) { nd.a = -ids[(size_t)lo] - 1; nodes[(size_t)idx] = nd; return idx; }
    V3 e = u.mx - u.mn;
    int axis = (e.x >= e.y && e.x >= e.z) ? 0 : (e.y >= e.z ? 1 : 2);
    int mid = (lo + hi) / 2;
    std::nth_element(ids.begin() + lo, ids.begin() + mid, ids.begin() + hi, [&](int a, int b)
    {
        const BB& x = bx[(size_t)a]; const BB& y = bx[(size_t)b];
        float cx = axis == 0 ? x.mn.x + x.mx.x : (axis == 1 ? x.mn.y + x.mx.y : x.mn.z + x.mx.z);
        float cy = axis == 0 ? y.mn.x + y.mx.x : (axis == 1 ? y.mn.y + y.mx.y : y.mn.z + y.mx.z);
        return cx < cy;
    });
    nd.a = tlasBuild(nodes, bx, ids, lo, mid);
    nd.b = tlasBuild(nodes, bx, ids, mid, hi);
    nodes[(size_t)idx] = nd;
    return idx;
}

struct InFlight { long long hop = 0; cudaEvent_t t0 = nullptr, t1 = nullptr, t2 = nullptr; float* pin = nullptr; int* pinTaps = nullptr; int flags = 0; };

struct Stream
{
    ArtStreamParams p;
    ArtJob job;
    int B = 0, N2 = 0, P = 0, Pe = 0, Nn = 0, nb = 0, histBin = 480, tapCap = 0, ringMask = 0;
    cudaStream_t st = nullptr;
    Dev ring, X, ir0, ir1, late, nz, taps, tapCount, hist, y, outDev, tlasNodes[ART_SLOTS], tlasInst[ART_SLOTS];
    float2* ir[2] = { nullptr, nullptr };
    int curIr = 0;
    long long hop0 = 0, nextHop = 0;
    int slotBase = 0;
    double prevSp0 = 0, prevD0 = 0, prevD1 = 0;
    float prevG0 = 1.0f, prevG1 = 1.0f;
    bool primed = false;
    World world = { nullptr, nullptr, 0, 0 };
    // pinned staging: scene, source, results
    char* pinNodes[ART_SLOTS] = {}; char* pinInst[ART_SLOTS] = {}; cudaEvent_t tlasDone[ART_SLOTS] = {}; bool tlasUsed[ART_SLOTS] = {};
    int sceneCounter = 0;
    enum { SrcChunk = 8192, SrcSlots = 16 };
    float* pinSrc[SrcSlots] = {}; cudaEvent_t srcDone[SrcSlots] = {}; bool srcUsed[SrcSlots] = {}; int srcNext = 0;
    InFlight fl[ART_SLOTS];
    int flHead = 0, flCount = 0;
    std::mutex m;

    ~Stream()
    {
        if (st) cudaStreamSynchronize(st);
        for (int i = 0; i < ART_SLOTS; i++)
        {
            if (pinNodes[i]) cudaFreeHost(pinNodes[i]);
            if (pinInst[i]) cudaFreeHost(pinInst[i]);
            if (tlasDone[i]) cudaEventDestroy(tlasDone[i]);
            if (fl[i].pin) cudaFreeHost(fl[i].pin);
            if (fl[i].pinTaps) cudaFreeHost(fl[i].pinTaps);
            if (fl[i].t0) cudaEventDestroy(fl[i].t0);
            if (fl[i].t1) cudaEventDestroy(fl[i].t1);
            if (fl[i].t2) cudaEventDestroy(fl[i].t2);
        }
        for (int i = 0; i < SrcSlots; i++)
        {
            if (pinSrc[i]) cudaFreeHost(pinSrc[i]);
            if (srcDone[i]) cudaEventDestroy(srcDone[i]);
        }
#ifndef ART_CPU_TEST
        if (st) fftPlansDrop(st);
#endif
        if (st) cudaStreamDestroy(st);
    }

    void init(const ArtStreamParams& in)
    {
        p = in;
        if (p.sampleRate < 8000) fail("bad sample rate");
        if (p.hop < 256 || p.hop > 4096 || (p.hop & (p.hop - 1)) != 0) fail("hop must be a power of two, 256..4096");
        if (p.irFrames < 2 * p.hop) fail("irFrames must be at least two hops");
        if (p.maxBounces < 1) p.maxBounces = 1;
        if (p.maxInstances <= 0) p.maxInstances = 4096;
        if (p.maxInstances > 65536) fail("too many instances");
        if (p.maxTaps <= 0) p.maxTaps = 2048;
        if (p.maxTaps > 32768) p.maxTaps = 32768;
        if (p.sourceRing <= 0) p.sourceRing = 524288;
        if ((p.sourceRing & (p.sourceRing - 1)) != 0 || p.sourceRing < 8 * p.hop) fail("sourceRing must be a power of two of at least 8 hops");
        if (p.speedOfSound <= 1.0f) p.speedOfSound = 343.0f;
        B = p.hop; N2 = 2 * B;
        P = (p.irFrames + B - 1) / B;
        Nn = 1;
        while (Nn < P * B) Nn *= 2;
        float earlySamples = p.earlySeconds * (float)p.sampleRate + (float)ART_PRE + 64.0f;
        Pe = (int)std::ceil(earlySamples / (float)B) + 1;
        if (Pe > P) Pe = P;
        nb = (P * B) / histBin + 2;
        tapCap = p.maxTaps;
        ringMask = p.sourceRing - 1;

        std::memset(&job, 0, sizeof(job));
        job.sampleRate = p.sampleRate; job.irFrames = P * B; job.maxBounces = p.maxBounces; job.raytrace = p.raytrace; job.alignDirect = 1;
        job.directivity = p.directivity; job.absorptionScale = p.absorptionScale; job.scatterScale = p.scatterScale; job.transmissionScale = p.transmissionScale;
        job.airScale = p.airScale; job.speedOfSound = p.speedOfSound; job.earSpacing = p.earSpacing; job.earlySeconds = p.earlySeconds; job.seed = p.seed;

        ART_CHECK(cudaStreamCreateWithFlags(&st, cudaStreamNonBlocking));
        ring.alloc((size_t)p.sourceRing * sizeof(float));
        ART_CHECK(cudaMemset(ring.p, 0, (size_t)p.sourceRing * sizeof(float)));
        X.alloc((size_t)P * N2 * sizeof(float2));
        ir0.alloc((size_t)P * N2 * sizeof(float2));
        ir1.alloc((size_t)P * N2 * sizeof(float2));
        ART_CHECK(cudaMemset(ir0.p, 0, (size_t)P * N2 * sizeof(float2)));
        ART_CHECK(cudaMemset(ir1.p, 0, (size_t)P * N2 * sizeof(float2)));
        ir[0] = ir0.as<float2>(); ir[1] = ir1.as<float2>();
        late.alloc((size_t)P * N2 * sizeof(float2));
        taps.alloc((size_t)tapCap * sizeof(Tap));
        tapCount.alloc(sizeof(int));
        hist.alloc((size_t)ART_HCH * ART_BANDS * nb * sizeof(float));
        y.alloc((size_t)2 * N2 * sizeof(float2));
        outDev.alloc((size_t)2 * B * sizeof(float));
        for (int i = 0; i < ART_SLOTS; i++)
        {
            tlasNodes[i].alloc((size_t)p.maxInstances * 2 * sizeof(TNode));
            tlasInst[i].alloc((size_t)p.maxInstances * sizeof(GInst));
            ART_CHECK(cudaMallocHost((void**)&pinNodes[i], (size_t)p.maxInstances * 2 * sizeof(TNode)));
            ART_CHECK(cudaMallocHost((void**)&pinInst[i], (size_t)p.maxInstances * sizeof(GInst)));
            ART_CHECK(cudaEventCreateWithFlags(&tlasDone[i], cudaEventBlockingSync));
            ART_CHECK(cudaMallocHost((void**)&fl[i].pin, (size_t)2 * B * sizeof(float)));
            ART_CHECK(cudaMallocHost((void**)&fl[i].pinTaps, sizeof(int)));
            ART_CHECK(cudaEventCreateWithFlags(&fl[i].t0, cudaEventBlockingSync));
            ART_CHECK(cudaEventCreateWithFlags(&fl[i].t1, cudaEventBlockingSync));
            ART_CHECK(cudaEventCreateWithFlags(&fl[i].t2, cudaEventBlockingSync));
        }
        for (int i = 0; i < SrcSlots; i++)
        {
            ART_CHECK(cudaMallocHost((void**)&pinSrc[i], (size_t)SrcChunk * sizeof(float)));
            ART_CHECK(cudaEventCreateWithFlags(&srcDone[i], cudaEventBlockingSync));
        }

#ifndef ART_CPU_TEST
        { cufftHandle w; fftPlanGet(st, N2, 1, &w); fftPlanGet(st, N2, 2, &w); fftPlanGet(st, N2, P, &w); fftPlanGet(st, Nn, 1, &w); }   // plans now, not inside a hop
#endif
        // noise tables of the late tail (once per stream)
        nz.alloc((size_t)2 * ART_BANDS * Nn * sizeof(float));
        Dev tmp;
        tmp.alloc((size_t)Nn * sizeof(float2));
        for (int b = 0; b < ART_BANDS; b++)
        {
            ART_KS(k_noise_fill, ART_GRID(Nn), ART_BLOCK, st, tmp.as<float2>(), Nn, b, p.seed + 17u);
            fftS(tmp.as<float2>(), 1, Nn, true, st);
            ART_KS(k_noise_split, ART_GRID(Nn), ART_BLOCK, st, tmp.as<float2>(), Nn, b, nz.as<float>());
        }
        ART_CHECK(cudaStreamSynchronize(st));
    }

    // builds the filter of this pose into the spectra of set `set`
    void synth(const ArtStreamStep& s, int flags, int set)
    {
        if (!g_ready || !d_mats) fail("art_init / art_set_materials were not called");
        ArtJob jb = job;
        jb.raysPerKey = s.rays < 256 ? 256 : s.rays;
        if (flags & 1)
        {
            ART_CHECK(cudaMemsetAsync(tapCount.p, 0, sizeof(int), st));
            ART_CHECK(cudaMemsetAsync(hist.p, 0, (size_t)ART_HCH * ART_BANDS * nb * sizeof(float), st));
            ART_KS(k_w_direct, 1, 1, st, world, d_mats, jb, s.key, taps.as<Tap>(), tapCount.as<int>(), hist.as<float>(), nb, histBin, tapCap);
            if (p.raytrace)
                ART_KS(k_w_trace, ART_GRID(jb.raysPerKey), ART_BLOCK, st, world, d_mats, jb, s.key, taps.as<Tap>(), tapCount.as<int>(), hist.as<float>(), nb, histBin, tapCap, jb.raysPerKey);
        }
        const float2* lp = nullptr;
        if (p.raytrace)
        {
            ART_KS(k_late_part, ART_GRID((long long)P * N2), ART_BLOCK, st, hist.as<float>(), nb, histBin, nz.as<float>(), Nn, B, P, s.key, late.as<float2>());
            fftS(late.as<float2>(), P, N2, false, st);
            lp = late.as<float2>();
        }
        ART_KS(k_spec_part, ART_GRID((long long)P * N2), ART_BLOCK, st, taps.as<Tap>(), tapCount.as<int>(), tapCap, Pe, lp, B, P, jb, s.key, ir[set]);
    }

    int slotOf(long long hop) const
    {
        long long v = (hop - hop0 + slotBase) % P;
        if (v < 0) v += P;
        return (int)v;
    }
};

std::mutex g_streamsLock;
std::map<int, Stream*> g_streams;
int g_nextStream = 1;

Stream* findStream(int h)
{
    std::lock_guard<std::mutex> l(g_streamsLock);
    auto it = g_streams.find(h);
    if (it == g_streams.end()) fail("unknown stream");
    return it->second;
}
}   // namespace

void art_streams_clear()
{
    std::lock_guard<std::mutex> l(g_streamsLock);
    for (auto& kv : g_streams) delete kv.second;
    g_streams.clear();
}

ART_API int art_mesh_prepare(int id)
{
    try
    {
        std::lock_guard<std::mutex> rl(g_reg);
        auto it = g_meshes.find(id);
        if (it == g_meshes.end()) fail("unknown mesh id");
        buildBlas(it->second);
        return 0;
    }
    catch (ArtErr&) { return 1; }
}

ART_API int art_stream_create(const ArtStreamParams* params)
{
    Stream* s = nullptr;
    try
    {
        if (!g_ready) fail("art_init was not called");
        s = new Stream();
        s->init(*params);
        std::lock_guard<std::mutex> l(g_streamsLock);
        int id = g_nextStream++;
        g_streams[id] = s;
        return id;
    }
    catch (ArtErr&) { delete s; return -1; }
}

ART_API void art_stream_destroy(int h)
{
    Stream* s = nullptr;
    {
        std::lock_guard<std::mutex> l(g_streamsLock);
        auto it = g_streams.find(h);
        if (it == g_streams.end()) return;
        s = it->second;
        g_streams.erase(it);
    }
    { std::lock_guard<std::mutex> l(s->m); }
    delete s;
}

ART_API int art_stream_set_scene(int h, const ArtInstance* inst, int count)
{
    try
    {
        Stream* s = findStream(h);
        std::lock_guard<std::mutex> l(s->m);
        if (count < 0 || count > s->p.maxInstances) fail("too many instances for this stream");
        int slot = s->sceneCounter++ % ART_SLOTS;
        if (s->tlasUsed[slot]) ART_CHECK(cudaEventSynchronize(s->tlasDone[slot]));
        GInst* gi = (GInst*)s->pinInst[slot];
        std::vector<BB> boxes;
        std::vector<int> ids;
        int used = 0;
        {
            std::lock_guard<std::mutex> rl(g_reg);
            for (int i = 0; i < count; i++)
            {
                auto it = g_meshes.find(inst[i].mesh);
                if (it == g_meshes.end()) fail("unknown mesh id in a scene");
                MeshGpu& m = it->second;
                if (m.tris == 0) continue;
                buildBlas(m);
                GInst g;
                std::memset(&g, 0, sizeof(g));
                g.blas.n = m.bn; g.blas.tris = m.btris; g.blas.bb = m.bbb; g.blas.child = m.bchild;
                float iv[16];
                if (!inv4(inst[i].world, iv)) continue;   // a squashed instance cannot be hit
                for (int r = 0; r < 4; r++)
                    for (int c = 0; c < 3; c++) { g.inv[r * 3 + c] = iv[r * 4 + c]; g.w[r * 3 + c] = inst[i].world[r * 4 + c]; }
                const float* w = inst[i].world;
                BB b; b.mn = v3(1e30f, 1e30f, 1e30f); b.mx = v3(-1e30f, -1e30f, -1e30f);
                for (int c = 0; c < 8; c++)
                {
                    V3 q = v3((c & 1) ? m.mx.x : m.mn.x, (c & 2) ? m.mx.y : m.mn.y, (c & 4) ? m.mx.z : m.mn.z);
                    V3 pp = v3(q.x * w[0] + q.y * w[4] + q.z * w[8] + w[12], q.x * w[1] + q.y * w[5] + q.z * w[9] + w[13], q.x * w[2] + q.y * w[6] + q.z * w[10] + w[14]);
                    b.mn = v3(std::min(b.mn.x, pp.x), std::min(b.mn.y, pp.y), std::min(b.mn.z, pp.z));
                    b.mx = v3(std::max(b.mx.x, pp.x), std::max(b.mx.y, pp.y), std::max(b.mx.z, pp.z));
                }
                gi[used] = g;
                boxes.push_back(b);
                ids.push_back(used);
                used++;
            }
        }
        std::vector<TNode> nodes;
        if (used > 0) tlasBuild(nodes, boxes, ids, 0, used);
        if (!nodes.empty()) std::memcpy(s->pinNodes[slot], nodes.data(), nodes.size() * sizeof(TNode));
        if (used > 0)
        {
            ART_CHECK(cudaMemcpyAsync(s->tlasNodes[slot].p, s->pinNodes[slot], nodes.size() * sizeof(TNode), cudaMemcpyHostToDevice, s->st));
            ART_CHECK(cudaMemcpyAsync(s->tlasInst[slot].p, s->pinInst[slot], (size_t)used * sizeof(GInst), cudaMemcpyHostToDevice, s->st));
        }
        ART_CHECK(cudaEventRecord(s->tlasDone[slot], s->st));
        s->tlasUsed[slot] = true;
        s->world.nodes = s->tlasNodes[slot].as<TNode>();
        s->world.inst = s->tlasInst[slot].as<GInst>();
        s->world.nodeCount = (int)nodes.size();
        s->world.instCount = used;
        return 0;
    }
    catch (ArtErr&) { return 1; }
}

ART_API int art_stream_push_source(int h, int64_t absPos, const float* mono, int count)
{
    try
    {
        Stream* s = findStream(h);
        std::lock_guard<std::mutex> l(s->m);
        if (absPos < 0) { mono += -absPos; count += (int)absPos; absPos = 0; if (count <= 0) return 0; }
        while (count > 0)
        {
            int c = count < Stream::SrcChunk ? count : Stream::SrcChunk;
            int slot = s->srcNext++ % Stream::SrcSlots;
            if (s->srcUsed[slot]) ART_CHECK(cudaEventSynchronize(s->srcDone[slot]));
            std::memcpy(s->pinSrc[slot], mono, (size_t)c * sizeof(float));
            int start = (int)(absPos & (int64_t)s->ringMask);
            int first = c < s->p.sourceRing - start ? c : s->p.sourceRing - start;
            ART_CHECK(cudaMemcpyAsync(s->ring.as<float>() + start, s->pinSrc[slot], (size_t)first * sizeof(float), cudaMemcpyHostToDevice, s->st));
            if (first < c)
                ART_CHECK(cudaMemcpyAsync(s->ring.as<float>(), s->pinSrc[slot] + first, (size_t)(c - first) * sizeof(float), cudaMemcpyHostToDevice, s->st));
            ART_CHECK(cudaEventRecord(s->srcDone[slot], s->st));
            s->srcUsed[slot] = true;
            mono += c; absPos += c; count -= c;
        }
        return 0;
    }
    catch (ArtErr&) { return 1; }
}

ART_API int art_stream_reset(int h, const ArtStreamStep* first, int prerollHops)
{
    try
    {
        Stream* s = findStream(h);
        std::lock_guard<std::mutex> l(s->m);
        ART_CHECK(cudaStreamSynchronize(s->st));
        s->flCount = 0; s->flHead = 0;
        int R = prerollHops < 0 ? 0 : (prerollHops > s->P - 1 ? s->P - 1 : prerollHops);
        ART_CHECK(cudaMemsetAsync(s->X.p, 0, (size_t)s->P * s->N2 * sizeof(float2), s->st));
        s->hop0 = first->hop; s->nextHop = first->hop; s->slotBase = R;
        s->synth(*first, 1, 0);
        s->curIr = 0;
        if (R > 0)
        {
            ART_KS(k_input_pre, ART_GRID((long long)R * s->N2), ART_BLOCK, s->st, s->ring.as<float>(), s->ringMask, s->B, R, first->srcPos0, first->delay0, s->X.as<float2>());
            fftS(s->X.as<float2>(), R, s->N2, false, s->st);
        }
        s->prevSp0 = first->srcPos0 - (double)s->B; s->prevD0 = first->delay0; s->prevD1 = first->delay0;
        s->prevG0 = 1.0f; s->prevG1 = 1.0f;
        s->primed = true;
        return 0;
    }
    catch (ArtErr&) { return 1; }
}

ART_API int art_stream_step(int h, const ArtStreamStep* sp)
{
    try
    {
        Stream* s = findStream(h);
        std::lock_guard<std::mutex> l(s->m);
        if (!s->primed) fail("art_stream_reset was not called");
        if (s->flCount >= ART_SLOTS) fail("too many hops queued: collect first");
        if (sp->hop != s->nextHop) fail("hops must be queued in order");
        InFlight& f = s->fl[(s->flHead + s->flCount) % ART_SLOTS];
        const int B = s->B, N2 = s->N2;
        ART_CHECK(cudaEventRecord(f.t0, s->st));
        int upd = sp->flags & 3;
        int nset = 1 - s->curIr;
        if (upd) s->synth(*sp, sp->flags, nset);
        ART_CHECK(cudaEventRecord(f.t1, s->st));

        int slot = s->slotOf(sp->hop);
        float2* xs = s->X.as<float2>() + (size_t)slot * N2;
        const float hg0 = sp->gain0 > 0.0f ? sp->gain0 : 1.0f, hg1 = sp->gain1 > 0.0f ? sp->gain1 : 1.0f;
        ART_KS(k_input_hop, ART_GRID(N2), ART_BLOCK, s->st, s->ring.as<float>(), s->ringMask, B, s->prevSp0, s->prevD0, s->prevD1, sp->srcPos0, sp->delay0, sp->delay1, s->prevG0, s->prevG1, hg0, hg1, xs);
        fftS(xs, 1, N2, false, s->st);
        int sets = upd ? 2 : 1;
        ART_KS(k_mac, ART_GRID((long long)sets * N2), ART_BLOCK, s->st, s->X.as<float2>(), s->ir[s->curIr], s->ir[upd ? nset : s->curIr], s->P, N2, slot, sets, s->y.as<float2>());
        fftS(s->y.as<float2>(), sets, N2, true, s->st);
        ART_KS(k_stream_out, ART_GRID(B), ART_BLOCK, s->st, s->y.as<float2>(), B, sets, s->outDev.as<float>());
        ART_CHECK(cudaMemcpyAsync(f.pin, s->outDev.p, (size_t)2 * B * sizeof(float), cudaMemcpyDeviceToHost, s->st));
        ART_CHECK(cudaMemcpyAsync(f.pinTaps, s->tapCount.p, sizeof(int), cudaMemcpyDeviceToHost, s->st));
        ART_CHECK(cudaEventRecord(f.t2, s->st));

        f.hop = sp->hop; f.flags = sp->flags;
        s->flCount++;
        s->nextHop++;
        if (upd) s->curIr = nset;
        s->prevSp0 = sp->srcPos0; s->prevD0 = sp->delay0; s->prevD1 = sp->delay1; s->prevG0 = hg0; s->prevG1 = hg1;
        return 0;
    }
    catch (ArtErr&) { return 1; }
}

ART_API int art_stream_collect(int h, int wait, float* outL, float* outR, ArtStreamResult* res)
{
    try
    {
        Stream* s = findStream(h);
        std::lock_guard<std::mutex> l(s->m);
        if (s->flCount == 0) return 0;
        InFlight& f = s->fl[s->flHead];
        if (wait)
        {
            ART_CHECK(cudaEventSynchronize(f.t2));
        }
        else
        {
            cudaError_t e = cudaEventQuery(f.t2);
            if (e == cudaErrorNotReady) { cudaGetLastError(); return 0; }
            ART_CHECK(e);
        }
        std::memcpy(outL, f.pin, (size_t)s->B * sizeof(float));
        std::memcpy(outR, f.pin + s->B, (size_t)s->B * sizeof(float));
        if (res)
        {
            float a = 0.0f, b = 0.0f;
            ART_CHECK(cudaEventElapsedTime(&a, f.t0, f.t1));
            ART_CHECK(cudaEventElapsedTime(&b, f.t0, f.t2));
            res->hop = f.hop; res->traceMs = (f.flags & 3) ? a : 0.0f; res->totalMs = b; res->flags = f.flags; res->tapCount = *f.pinTaps;
        }
        s->flHead = (s->flHead + 1) % ART_SLOTS;
        s->flCount--;
        return 1;
    }
    catch (ArtErr&) { return -1; }
}
