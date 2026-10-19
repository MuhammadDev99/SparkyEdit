// ShadowSystem.cpp: see ShadowSystem.h. Everything here is light independent except PlanSun / PlanPoint, which only describe how a light sees the scene.
#include "ShadowSystem.h"

#include <algorithm>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <cstring>

namespace
{

constexpr uint64_t kFnvBasis = 1469598103934665603ull;

void FnvMix(uint64_t& h, const void* data, size_t bytes)
{
    const unsigned char* b = static_cast<const unsigned char*>(data);
    for (size_t k = 0; k < bytes; ++k)
    {
        h ^= b[k];
        h *= 1099511628211ull;
    }
}

bool Finite3(const float* v)
{
    return std::isfinite(v[0]) && std::isfinite(v[1]) && std::isfinite(v[2]);
}

bool Overlap(const ShadowRect& a, const ShadowRect& b)
{
    return a.X0 < b.X1 && b.X0 < a.X1 && a.Y0 < b.Y1 && b.Y0 < a.Y1;
}

// A new map size (between frames). When growing fails (out of video memory: a 16384 map is 1 GB) the ceiling drops to what exists, so the adaptive size does not retry
// the allocation every frame.
bool ResizeMap(IShadowBackend& be, ShadowSettings& st, int size)
{
    size = std::clamp(size, 512, 16384);
    const int cur = be.TextureSize();
    if (size == cur)
        return true;
    if (be.ResizeTexture(size))
        return true;
    if (size > cur)
        st.MaxSize = std::max(cur, 512);
    return false;
}

// Face sizes a point light's cube may have (texels). 3 faces side by side must fit the largest texture (16384), hence the top rung. Steps of about 1.25x: a smaller
// step would reallocate the map for every little move of the bulb, a bigger one would waste memory.
constexpr int kFaceLadder[] = {96, 128, 160, 192, 256, 320, 384, 512, 640, 768, 1024, 1280, 1536, 2048, 2560, 3072, 4096, 5120, 5461};

// The smallest rung that holds `want` texels, but the face of the previous frame is kept while it is big enough and not more than 1.6x too big (the bulb or a caster
// moving a little must not reallocate and redraw the whole cube).
int PickFaceSize(float want, int prevFace)
{
    if (prevFace > 0 && (float)prevFace >= want && (float)prevFace <= 1.6f * want)
        return prevFace;
    for (int f : kFaceLadder)
        if ((float)f >= want)
            return f;
    return kFaceLadder[sizeof(kFaceLadder) / sizeof(kFaceLadder[0]) - 1];
}

// World size of one texel of a sun cascade of radius R in a tile of `tile` texels: the sphere of radius R plus the room the snapping needs and a margin for the filter and the
// normal offset must fit the tile, and a texel is never finer than the max resolution (floor). PlanSun and the point light (which matches the sun's sharpness) both use it.
float CascadeTexel(float R, float floorTexel, int tile)
{
    const float S     = (float)tile;
    const float stepT = (float)std::max(1, tile / 20);
    const float half  = std::max(0.5f * S - 0.5f * stepT - 12.f, 0.25f * S);
    return std::max(R / half, floorTexel);
}

constexpr float kSoftnessTexels = 7.f; // filter width at softness 1, in texels of the sharpest map the setting allows (softness 0 = 1 texel = bilinear)

} // namespace

// ============================================================================================================================================================
// Shared helpers
// ============================================================================================================================================================

// Filter width in texels of the receiver's shadow filter: 1 (bilinear, as sharp as the map allows) .. 8. It is fixed in TEXELS of the sharpest map the settings allow, so
// a bigger ceiling really gives a sharper shadow. When the adaptive size made the map smaller (texelsVsCeiling < 1) the width shrinks with it: the edge keeps its width
// in the world. The same mapping for every kind of light.
float ShadowSystem::FilterWidth(float texelsVsCeiling) const
{
    float w = std::clamp(1.f + Settings.Softness * kSoftnessTexels, 1.f, 8.f);
    if (texelsVsCeiling < 1.f)
        w = std::max(1.f, w * texelsVsCeiling);
    return w;
}

// The map size (side, texels) for `needTexels` texels across: the smallest of 512..16384 that holds it, never above the ceiling. Grows at once, shrinks only with a clear
// margin (no flip flopping while the camera moves).
int ShadowSystem::PickMapSize(float needTexels, int current) const
{
    static const int kLadder[] = {512, 1024, 2048, 4096, 8192, 16384};
    int              want      = Settings.MaxSize;
    for (int sz : kLadder)
        if ((float)sz >= needTexels)
        {
            want = sz;
            break;
        }
    want       = std::min(want, Settings.MaxSize);
    int target = current;
    if (want > current || needTexels <= 0.45f * (float)current)
        target = want;
    return std::min(target, Settings.MaxSize);
}

// How magnified an object is on screen: pixels per world unit at the point of the sphere nearest to the camera (the most magnified point), and that point.
// Used to find the shadow resolution the screen can actually show.
bool ShadowSystem::Magnification(const ShadowCamera& cam, const Sph& s, float& pxPerUnit, float p[3]) const
{
    const float* cm  = cam.ViewProj.m;
    auto         pix = [&](const float* q, float& x, float& y) {
        const float cx = q[0] * cm[0] + q[1] * cm[4] + q[2] * cm[8] + cm[12];
        const float cy = q[0] * cm[1] + q[1] * cm[5] + q[2] * cm[9] + cm[13];
        const float cw = q[0] * cm[3] + q[1] * cm[7] + q[2] * cm[11] + cm[15];
        if (!(cw > 1e-5f))
            return false;
        x = cx / cw * 0.5f * (float)cam.CanvasW;
        y = cy / cw * 0.5f * (float)cam.CanvasH;
        return true;
    };

    p[0] = s.c[0];
    p[1] = s.c[1];
    p[2] = s.c[2];
    if (s.r > 0.f)
    {
        float       dir[3] = {cam.Eye[0] - s.c[0], cam.Eye[1] - s.c[1], cam.Eye[2] - s.c[2]};
        const float dl     = std::sqrt(dir[0] * dir[0] + dir[1] * dir[1] + dir[2] * dir[2]);
        if (dl > 1e-6f)
        {
            const float off = std::min(s.r, 0.9f * dl) / dl;
            for (int a = 0; a < 3; ++a)
                p[a] += dir[a] * off;
        }
    }
    const float delta = std::max(1e-4f, 1e-3f * R_);
    float       x0, y0, sum = 0.f;
    if (!pix(p, x0, y0))
        return false;
    for (int a = 0; a < 3; ++a)
    {
        float q[3] = {p[0], p[1], p[2]};
        q[a] += delta;
        float x1, y1;
        if (!pix(q, x1, y1))
            return false;
        sum += (x1 - x0) * (x1 - x0) + (y1 - y0) * (y1 - y0);
    }
    // The three axes together cross the screen plane twice, so this is the pixels per world unit
    pxPerUnit = std::sqrt(sum * 0.5f) / delta;
    return std::isfinite(pxPerUnit);
}

// Extent of the spheres sphBegin..sphEnd in an orthographic light view: x / y in world units, z = depth in front of the light.
ShadowSystem::Ext ShadowSystem::MeasureOrtho(const Mat4& view, int sphBegin, int sphEnd) const
{
    Ext          e;
    const float* vm = view.m;
    for (int k = sphBegin; k < sphEnd; ++k)
    {
        const Sph& s = spheres_[(size_t)k];
        float      v[3];
        v[0] = s.c[0] * vm[0] + s.c[1] * vm[4] + s.c[2] * vm[8] + vm[12];
        v[1] = s.c[0] * vm[1] + s.c[1] * vm[5] + s.c[2] * vm[9] + vm[13];
        v[2] = s.c[0] * vm[2] + s.c[1] * vm[6] + s.c[2] * vm[10] + vm[14]; // negative in front of the light
        const float dep = -v[2];
        e.z0 = std::min(e.z0, dep - s.r);
        e.z1 = std::max(e.z1, dep + s.r);
        e.x0 = std::min(e.x0, v[0] - s.r);
        e.x1 = std::max(e.x1, v[0] + s.r);
        e.y0 = std::min(e.y0, v[1] - s.r);
        e.y1 = std::max(e.y1, v[1] + s.r);
    }
    return e;
}

// The rectangle of the view's map region a caster can touch (its bounding spheres seen from the light, a few texels of room). Works for both view kinds. Anything that
// cannot be bounded safely (a sphere that reaches the light's own plane, non finite numbers) gets the whole region: that only costs speed, never correctness.
ShadowRect ShadowSystem::ProjectRect(const View& v, const Caster& c) const
{
    const ShadowRect& rg = v.Region;
    const float       W  = (float)(rg.X1 - rg.X0);
    const float       H  = (float)(rg.Y1 - rg.Y0);

    float        x0 = 1e30f, x1 = -1e30f, y0 = 1e30f, y1 = -1e30f;
    const float* vm = v.ViewM.m;
    for (int k = c.SphBegin; k < c.SphEnd; ++k)
    {
        const Sph& s = spheres_[(size_t)k];
        float      p[3];
        p[0] = s.c[0] * vm[0] + s.c[1] * vm[4] + s.c[2] * vm[8] + vm[12];
        p[1] = s.c[0] * vm[1] + s.c[1] * vm[5] + s.c[2] * vm[9] + vm[13];
        p[2] = s.c[0] * vm[2] + s.c[1] * vm[6] + s.c[2] * vm[10] + vm[14];
        if (!v.Persp)
        {
            x0 = std::min(x0, p[0] - s.r);
            x1 = std::max(x1, p[0] + s.r);
            y0 = std::min(y0, p[1] - s.r);
            y1 = std::max(y1, p[1] + s.r);
        }
        else
        {
            // Exact extent of a sphere's x / z (and y / z) over its silhouette: the tangent planes through the light that contain the y (x) axis
            const float dep = -p[2];
            const float dd  = dep * dep - s.r * s.r;
            if (!(dep > 1e-4f) || !(dd > 1e-6f))
                return rg;
            for (int ax = 0; ax < 2; ++ax)
            {
                const float a    = p[ax];
                const float root = s.r * std::sqrt(std::max(a * a + dd, 0.f));
                float&      mn   = ax == 0 ? x0 : y0;
                float&      mx   = ax == 0 ? x1 : y1;
                mn               = std::min(mn, (a * dep - root) / dd);
                mx               = std::max(mx, (a * dep + root) / dd);
            }
        }
    }

    const float fx0 = (float)rg.X0 + (((x0 - v.MidX) / v.E) * 0.5f + 0.5f) * W;
    const float fx1 = (float)rg.X0 + (((x1 - v.MidX) / v.E) * 0.5f + 0.5f) * W;
    const float fy0 = (float)rg.Y0 + (0.5f - ((y1 - v.MidY) / v.E) * 0.5f) * H; // texel y runs downward
    const float fy1 = (float)rg.Y0 + (0.5f - ((y0 - v.MidY) / v.E) * 0.5f) * H;
    if (!std::isfinite(fx0 + fx1 + fy0 + fy1))
        return rg;

    // a few texels of room: rounding, and the rasterizer touching texels a hair outside the bound
    ShadowRect r;
    r.X0 = (int)std::floor(std::clamp(fx0, (float)rg.X0 - 4.f, (float)rg.X1 + 4.f)) - 3;
    r.X1 = (int)std::ceil(std::clamp(fx1, (float)rg.X0 - 4.f, (float)rg.X1 + 4.f)) + 3;
    r.Y0 = (int)std::floor(std::clamp(fy0, (float)rg.Y0 - 4.f, (float)rg.Y1 + 4.f)) - 3;
    r.Y1 = (int)std::ceil(std::clamp(fy1, (float)rg.Y0 - 4.f, (float)rg.Y1 + 4.f)) + 3;
    r.X0 = std::clamp(r.X0, rg.X0, rg.X1);
    r.X1 = std::clamp(r.X1, rg.X0, rg.X1);
    r.Y0 = std::clamp(r.Y0, rg.Y0, rg.Y1);
    r.Y1 = std::clamp(r.Y1, rg.Y0, rg.Y1);
    return r;
}

// ============================================================================================================================================================
// Scene: the casters, gathered ONCE for whatever light casts
// ============================================================================================================================================================

// Fills casters_ / spheres_ / centre_ / R_. A caster is bounded by one sphere (a unit cube reaches half its diagonal, a sphere or a model fitted to a sphere of diameter 1
// reaches 0.5), or, when corner pinned, by its 8 pinned corners (the pin is a trilinear blend, so the bent shape stays inside their hull). A caster completely beyond the
// culling distance is not a caster at all (it is not drawn in the scene either).
bool ShadowSystem::GatherScene(const std::vector<ShadowCasterDesc>& descs, const ShadowCamera& cam)
{
    casters_.clear();
    spheres_.clear();
    casters_.reserve(descs.size());
    spheres_.reserve(descs.size());

    auto beyondFar = [&](const float* c, float r) {
        const float dx = c[0] - cam.Eye[0], dy = c[1] - cam.Eye[1], dz = c[2] - cam.Eye[2];
        return std::sqrt(dx * dx + dy * dy + dz * dz) - r > cam.CullDistance;
    };

    for (const ShadowCasterDesc& d : descs)
    {
        const float* m  = d.Model.m;
        const float  n0 = std::sqrt(m[0] * m[0] + m[1] * m[1] + m[2] * m[2]);
        const float  n1 = std::sqrt(m[4] * m[4] + m[5] * m[5] + m[6] * m[6]);
        const float  n2 = std::sqrt(m[8] * m[8] + m[9] * m[9] + m[10] * m[10]);

        Caster c;
        c.D        = &d;
        c.SphBegin = (int)spheres_.size();

        if (d.Warped)
        {
            Sph  corners[8];
            bool anyNear = false;
            for (int k = 0; k < 8; ++k)
            {
                const float* w = d.Warp[k];
                Sph          s;
                s.c[0]     = w[0] * m[0] + w[1] * m[4] + w[2] * m[8] + m[12];
                s.c[1]     = w[0] * m[1] + w[1] * m[5] + w[2] * m[9] + m[13];
                s.c[2]     = w[0] * m[2] + w[1] * m[6] + w[2] * m[10] + m[14];
                s.r        = 0.f;
                corners[k] = s;
                anyNear    = anyNear || !cam.Cull || !beyondFar(s.c, 0.f);
            }
            if (!anyNear)
                continue;
            for (const Sph& s : corners)
                spheres_.push_back(s);
            for (int a = 0; a < 3; ++a)
            {
                float mean = 0.f;
                for (const Sph& s : corners)
                    mean += s.c[a];
                c.C[a] = mean / 8.f;
            }
            float rr = 0.f;
            for (const Sph& s : corners)
            {
                const float dx = s.c[0] - c.C[0], dy = s.c[1] - c.C[1], dz = s.c[2] - c.C[2];
                rr             = std::max(rr, std::sqrt(dx * dx + dy * dy + dz * dz));
            }
            c.R = rr;
        }
        else
        {
            Sph s;
            s.c[0] = m[12];
            s.c[1] = m[13];
            s.c[2] = m[14];
            s.r    = d.Mesh == 0 ? 0.5f * std::sqrt(n0 * n0 + n1 * n1 + n2 * n2) : 0.5f * std::max(n0, std::max(n1, n2));
            if (cam.Cull && beyondFar(s.c, s.r))
                continue;
            spheres_.push_back(s);
            for (int a = 0; a < 3; ++a)
                c.C[a] = s.c[a];
            c.R = s.r;
        }
        c.SphEnd = (int)spheres_.size();

        // fingerprint of its state: mesh, matrix, corner pin
        uint64_t h = kFnvBasis;
        FnvMix(h, &d.Mesh, sizeof(d.Mesh));
        FnvMix(h, d.Model.m, sizeof(d.Model.m));
        const int warped = d.Warped ? 1 : 0;
        FnvMix(h, &warped, sizeof(warped));
        if (d.Warped)
            FnvMix(h, d.Warp, sizeof(d.Warp));
        c.Hash = h;
        casters_.push_back(c);
    }
    if (spheres_.empty())
        return false;

    float lo[3] = {1e30f, 1e30f, 1e30f}, hi[3] = {-1e30f, -1e30f, -1e30f};
    for (const Sph& s : spheres_)
        for (int a = 0; a < 3; ++a)
        {
            lo[a] = std::min(lo[a], s.c[a] - s.r);
            hi[a] = std::max(hi[a], s.c[a] + s.r);
        }
    for (int a = 0; a < 3; ++a)
        centre_[a] = (lo[a] + hi[a]) * 0.5f;
    R_ = 1e-3f;
    for (const Sph& s : spheres_)
    {
        const float dx = s.c[0] - centre_[0], dy = s.c[1] - centre_[1], dz = s.c[2] - centre_[2];
        R_             = std::max(R_, std::sqrt(dx * dx + dy * dy + dz * dz) + s.r);
    }
    return std::isfinite(R_) && R_ <= 1e5f;
}

// ============================================================================================================================================================
// Light planner: SUN. Up to 4 cascades, orthographic views centred on the camera, one square tile of the map each.
// ============================================================================================================================================================
//
// WHY CASCADES. A sun lights the whole world, so one map has to be spread over some area. Spreading it over "the scene" (the old way) made a shadow's sharpness depend on how
// many objects there were and where: add a far away tree and every shadow got blurrier. Now the area is chosen by the SETTINGS and the camera, never by the scene:
//
//   * Max distance (world units): receivers farther than this from the focus (the camera) get no sun shadow (it fades out over the last 15%).
//   * The distance -> quality graph (Settings.Quality): how sharp the shadow should be at each distance, relative to the sharpest. Only its shape counts.
//   * Cascade k is a square view centred on the focus that covers a sphere of radius Radius[k]; with a tile of S texels one texel is about 2 * Radius[k] / S world units, so
//     the nearer cascades are sharper. PlanCascades() picks the radii so that texel size follows 1 / quality as closely as 4 cascades allow, using the whole map. The radii are a
//     function of the settings alone (never of the camera, never of the scene).
//   * The receiver picks the cascade by its distance from the focus (and blends into the next one at the border), so rotating the camera changes nothing at all. Moving the
//     camera moves the cascades in whole steps (a few percent of a tile) on the texel grid, so the shadow texels never swim, and a cascade is only redrawn when it steps.
//
// Casters: everything that can touch a cascade's square (looking along the light), however far it is toward the sun. The depth range of a cascade runs from the highest such
// caster down to the lowest receiver in the sphere, rounded to coarse steps so it does not change from frame to frame.

namespace
{
uint64_t HashFloats(const float* v, int n)
{
    uint64_t h = kFnvBasis;
    FnvMix(h, v, sizeof(float) * (size_t)n);
    return h;
}
} // namespace

// Cascade radii for the settings (the distance -> quality curve, the max distance and the map size). See the planner's comment. The search finds the smallest "texel size
// scale" s such that 4 cascades starting at the focus and each as big as the curve allows reach the max distance: a cascade that covers up to a distance e (from the focus)
// has texels of 2 e / S, which must not exceed s / quality at any distance inside it. A flat curve needs only one cascade (and then it gets the whole map).
void ShadowSystem::PlanCascades(float dmax, int mapSize)
{
    const uint64_t curveHash = HashFloats(Settings.Quality, ShadowSettings::kCurveSamples);
    const float maxRes = std::isfinite(Settings.MaxResolution) ? std::clamp(Settings.MaxResolution, 0.f, 1e4f) : 0.f;
    const float minRes = maxRes > 0.f ? std::clamp(std::isfinite(Settings.MinResolution) ? Settings.MinResolution : 1.f, 1e-3f, maxRes) : 0.f;
    if (Cascade_.Valid && Cascade_.Dmax == dmax && Cascade_.MapSize == mapSize && Cascade_.CurveHash == curveHash && Cascade_.MinRes == minRes && Cascade_.MaxRes == maxRes)
        return;

    constexpr int kN = ShadowSettings::kCurveSamples;
    auto qAt = [&](float d) {
        const float u = std::sqrt(std::clamp(d / dmax, 0.f, 1.f));
        const float x = u * (float)(kN - 1);
        const int   i = std::min((int)x, kN - 2);
        const float f = x - (float)i;
        const float q = Settings.Quality[i] * (1.f - f) + Settings.Quality[i + 1] * f;
        const float qc = std::clamp(std::isfinite(q) ? q : 1.f, 0.02f, 1.f);
        return maxRes > 0.f ? minRes + qc * (maxRes - minRes) : qc; // absolute mode: wanted shadow texels per world unit
    };
    auto qMax = [&](float a, float b) {
        float m = 0.f;
        for (int i = 0; i <= 48; ++i)
            m = std::max(m, qAt(a + (b - a) * (float)i / 48.f));
        return m;
    };
    const float S = (float)std::max(mapSize / 2, 64);
    auto        need = [&](float from, float e) { return 2.f * e / S * qMax(from, e); }; // the texel size scale a cascade up to e needs, if the quality at distance `from` .. e counts

    // Greedy: each cascade reaches as far as the scale s allows. false = 4 cascades do not reach the max distance.
    auto run = [&](float scale, float* radius, int& count) {
        float from = 0.f;
        count      = 0;
        for (int k = 0; k < ShadowConstants::kMaxCascades; ++k)
        {
            float e;
            if (need(from, dmax) <= scale)
                e = dmax;
            else
            {
                float lo = from, hi = dmax;
                for (int it = 0; it < 30; ++it)
                {
                    const float mid = 0.5f * (lo + hi);
                    (need(from, mid) <= scale ? lo : hi) = mid;
                }
                e = lo;
            }
            if (!(e > from + 1e-4f * dmax))
                return false; // no progress: this scale is too fine
            radius[count++] = e;
            from            = e;
            if (e >= dmax * 0.9999f)
            {
                radius[count - 1] = dmax;
                return true;
            }
        }
        return false;
    };

    // Relative mode: the smallest scale that works (the whole map is spent). Absolute mode: the texel size is wanted at 1 / density, never finer (scale >= 1: the cap on sharpness),
    // coarser by the same factor only when the map cannot do it.
    float lo = 0.f, hi = need(0.f, dmax) + 1e-6f; // hi always works (one cascade up to the max distance)
    float radius[ShadowConstants::kMaxCascades] = {};
    int   count = 1;
    if (maxRes > 0.f)
    {
        float r[ShadowConstants::kMaxCascades];
        int   c;
        if (run(1.f, r, c))
            hi = 1.f;
        else
            lo = 1.f;
    }
    for (int it = 0; it < 40 && !(maxRes > 0.f && hi == 1.f); ++it)
    {
        const float mid = 0.5f * (lo + hi);
        float       r[ShadowConstants::kMaxCascades];
        int         c;
        (run(mid, r, c) ? hi : lo) = mid;
    }
    if (!run(hi, radius, count))
    {
        count     = 1;
        radius[0] = dmax;
    }
    for (int k = count; k < ShadowConstants::kMaxCascades; ++k)
        radius[k] = dmax;

    Cascade_.Valid     = true;
    Cascade_.Dmax      = dmax;
    Cascade_.MapSize   = mapSize;
    Cascade_.CurveHash = curveHash;
    Cascade_.MinRes    = minRes;
    Cascade_.MaxRes    = maxRes;
    Cascade_.Count     = count;
    for (int k = 0; k < ShadowConstants::kMaxCascades; ++k)
    {
        Cascade_.Radius[k] = radius[k];
        Cascade_.Floor[k]  = (maxRes > 0.f && k < count) ? 1.f / std::max(qMax(k > 0 ? radius[k - 1] : 0.f, radius[k]), 1e-6f) : 0.f;
    }
}

bool ShadowSystem::PlanSun(const SRLight& light, int li, const ShadowCamera& cam, IShadowBackend& be)
{
    const float len = std::sqrt(light.VecType[0] * light.VecType[0] + light.VecType[1] * light.VecType[1] + light.VecType[2] * light.VecType[2]);
    if (!(len > 1e-6f))
        return false;
    float L[3];
    for (int a = 0; a < 3; ++a)
        L[a] = light.VecType[a] / len; // unit direction toward the light
    if (!Finite3(L))
        return false;

    // The focus: where the camera is. Without one (or with a broken one) the middle of the casters.
    float F[3] = {centre_[0], centre_[1], centre_[2]};
    if (cam.HasFocus && Finite3(cam.Focus))
        for (int a = 0; a < 3; ++a)
            F[a] = cam.Focus[a];
    const float dmax = std::clamp(std::isfinite(Settings.MaxDistance) ? Settings.MaxDistance : 100.f, 0.5f, 1e5f);

    // Map size: fixed, the resolution setting (ApplySettings keeps the texture at exactly that size).
    if (be.TextureSize() != Settings.MaxSize)
        ResizeMap(be, Settings, Settings.MaxSize);
    const int texSize = be.TextureSize();

    PlanCascades(dmax, texSize);
    const int n    = Cascade_.Count;
    const int tile = n == 1 ? texSize : texSize / 2; // one cascade gets the whole map, 2..4 share 2 x 2 tiles

    // The light's axes (the same basis the old fitted view used): right, up, and L itself (toward the light)
    const bool  vertical = std::fabs(L[1]) > 0.99f; // looking straight down / up: Y cannot be the up hint
    const float upHint[3] = {0.f, vertical ? 0.f : 1.f, vertical ? 1.f : 0.f};
    const float origin[3] = {0.f, 0.f, 0.f};
    const Mat4  basis     = LookAt(L, origin, upHint); // eye = L, target = 0: rotation columns x, y, z (z = L)
    const float rx[3] = {basis.m[0], basis.m[4], basis.m[8]};
    const float ry[3] = {basis.m[1], basis.m[5], basis.m[9]};
    auto        dot3  = [](const float* a, const float* b) { return a[0] * b[0] + a[1] * b[1] + a[2] * b[2]; };
    const float fx = dot3(F, rx), fy = dot3(F, ry), fz = dot3(F, L);

    // The casters in light space (position across the light, height toward the light, radius)
    struct LS { float u, v, h, r; };
    std::vector<LS> ls;
    ls.reserve(spheres_.size());
    for (const Sph& sp : spheres_)
        ls.push_back({dot3(sp.c, rx), dot3(sp.c, ry), dot3(sp.c, L), sp.r});

    views_.clear();
    K_        = ShadowConstants{};
    K_.Active = true;
    K_.Light  = li;
    K_.Cascades = n;

    const float strength = std::clamp(Settings.Strength, 0.f, 1.f);
    for (int k = 0; k < n; ++k)
    {
        const float R = Cascade_.Radius[k];
        const float S = (float)tile;

        // Texel size: the sphere of radius R plus the room the snapping needs (half a step) and a margin for the filter and the normal offset, inside the tile
        const float stepT = (float)std::max(1, tile / 20);
        const float tex   = CascadeTexel(R, Cascade_.Floor[k], tile); // never finer than the max resolution (a big map then covers more than R, which only costs texels)
        const float E     = tex * 0.5f * S;   // half side of the square view, world units
        const float snap  = tex * stepT;      // the centre moves in steps of this (a whole number of texels)

        const float sx = std::floor(fx / snap + 0.5f) * snap;
        const float sy = std::floor(fy / snap + 0.5f) * snap;

        // Height range: from the highest caster that touches the square (or the top of the receivers' sphere) down to the bottom of the receivers' sphere
        const float zq = 0.25f * R;
        float       hHi = fz + R;
        std::vector<int> casters;
        casters.reserve(casters_.size());
        for (size_t i = 0; i < casters_.size(); ++i)
        {
            const Caster& c = casters_[i];
            bool          touches = false;
            float         top     = -1e30f;
            for (int q = c.SphBegin; q < c.SphEnd; ++q)
            {
                const LS& s2 = ls[(size_t)q];
                if (std::fabs(s2.u - sx) - s2.r < E && std::fabs(s2.v - sy) - s2.r < E)
                {
                    touches = true;
                    top     = std::max(top, s2.h + s2.r);
                }
            }
            if (!touches)
                continue;
            casters.push_back((int)i);
            hHi = std::max(hHi, top);
        }
        const float hLo = std::floor((fz - R) / zq) * zq;
        hHi             = std::ceil(hHi / zq) * zq;
        const float zPad = 0.02f * (hHi - hLo) + 0.01f;
        const float zEye = hHi + zPad;             // depth in front of the light = zEye - height
        const float farD = (zEye - hLo) + zPad;

        Mat4 view = Identity();
        view.m[0] = rx[0]; view.m[1] = ry[0]; view.m[2]  = L[0];
        view.m[4] = rx[1]; view.m[5] = ry[1]; view.m[6]  = L[1];
        view.m[8] = rx[2]; view.m[9] = ry[2]; view.m[10] = L[2];
        view.m[12] = -sx;
        view.m[13] = -sy;
        view.m[14] = -zEye;
        Mat4 proj{};
        proj.m[0]  = 1.f / E;
        proj.m[5]  = 1.f / E;
        proj.m[10] = -1.f / farD; // depth = (distance in front of the light) / far: linear
        proj.m[15] = 1.f;

        View v;
        v.VP     = Mul(view, proj);
        v.ViewM  = view;
        v.Persp  = false;
        v.MidX   = 0.f;
        v.MidY   = 0.f;
        v.E      = E;
        const int tx = (k % 2) * tile, ty = (k / 2) * tile;
        v.Region = ShadowRect{tx, ty, tx + tile, ty + tile};
        v.Casters = std::move(casters);
        views_.push_back(std::move(v));

        const float bias = 1.5f * tex / farD * Settings.BiasScale;
        std::memcpy(K_.CascVP[k], views_.back().VP.m, sizeof(K_.CascVP[k]));
        K_.CascRect[k][0] = (float)tx;
        K_.CascRect[k][1] = (float)ty;
        K_.CascRect[k][2] = S;
        K_.CascInfo[k][0] = tex;
        K_.CascInfo[k][1] = bias;
        K_.CascInfo[k][2] = R;
        K_.CascInfo[k][3] = std::max(0.1f * R, 1e-4f);
        Info_.CascadeRadius[k] = R;
        Info_.CascadeTexel[k]  = tex;
    }
    // The last cascade ends at the max distance: no blend band beyond it (the fade out takes over)
    K_.CascInfo[n - 1][3] = 1.f;

    std::memcpy(K_.VP, K_.CascVP[0], sizeof(K_.VP));
    K_.Focus[0] = F[0];
    K_.Focus[1] = F[1];
    K_.Focus[2] = F[2];
    K_.Focus[3] = dmax;
    K_.Info[0]  = (float)li;
    K_.Info[1]  = 0.f;
    K_.Info[2]  = strength;
    K_.Info[3]  = K_.CascInfo[0][1];
    K_.Info2[0] = (float)tile;
    K_.Info2[1] = K_.CascInfo[0][0];
    K_.Info2[2] = Settings.BiasScale;
    K_.Info2[3] = FilterWidth(1.f);

    Info_.Light    = ShadowFrameInfo::Sun;
    Info_.MapSize  = texSize;
    Info_.Cascades = n;
    return true;
}

// ============================================================================================================================================================
// Light planner: POINT LIGHT. A cube map: six perspective views, one tile of the map each (face f: column f % 3, row f / 3).
// ============================================================================================================================================================
//
// Nothing is fitted to where the casters are: the map depends only on the bulb's position and Range and on the casters inside that range, so moving an object elsewhere,
// a bulb inside a tree, or objects all around the bulb all just work. The faces look along +X -X +Y -Y +Z -Z from the bulb with a little more than 90 degrees, near = a few
// centimetres, far = the light's Range. Each caster is only drawn into the faces it can reach.
//
// RESOLUTION. Same sharpness as the sun at the same quality level (Settings.MaxSize): the sun spreads MaxSize texels over the scene, so one texel is (scene size / MaxSize) world
// units; the faces are sized so that a texel has that world size at the distance of the middle of the scene (see the block in the code). Camera independent.
bool ShadowSystem::PlanPoint(const SRLight& light, int li, const ShadowCamera& cam, IShadowBackend& be)
{
    const float range = light.RangePad[0];
    if (!std::isfinite(range) || !(range > 0.f) || !Finite3(light.VecType))
        return false;
    const float eye[3] = {light.VecType[0], light.VecType[1], light.VecType[2]};
    const float farD   = range;
    const float nearD  = std::max(0.05f, range * 0.002f);
    if (!(farD > nearD * 2.f))
        return false;

    static const float kDir[6][3] = {{1, 0, 0}, {-1, 0, 0}, {0, 1, 0}, {0, -1, 0}, {0, 0, 1}, {0, 0, -1}};
    static const float kUp[6][3]  = {{0, 1, 0}, {0, 1, 0}, {0, 0, 1}, {0, 0, 1}, {0, 1, 0}, {0, 1, 0}}; // the same table as kCubeDir / kCubeUp in the shader

    // Casters per face: inside the bulb's reach and inside the face's 90 degree pyramid (a sphere test with some slack for the filter margin)
    std::vector<int> faceCasters[6];
    std::vector<int> inRange;
    std::vector<float> nearness(casters_.size(), 0.f); // distance of the caster's nearest point from the bulb: drawn near to far, so the depth test throws the hidden fragments away early
    for (size_t i = 0; i < casters_.size(); ++i)
    {
        const Caster& c = casters_[i];
        const float   v[3] = {c.C[0] - eye[0], c.C[1] - eye[1], c.C[2] - eye[2]};
        const float   dist = std::sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2]);
        if (dist - c.R > farD)
            continue; // completely out of the light's reach
        inRange.push_back((int)i);
        nearness[i] = dist - c.R;
        for (int f = 0; f < 6; ++f)
        {
            const float* F = kDir[f];
            // right = cross(F, up), the basis the shader and LookAt use; the four side planes of the pyramid are (F +- right) and (F +- up), normalised
            const float R[3] = {F[1] * kUp[f][2] - F[2] * kUp[f][1], F[2] * kUp[f][0] - F[0] * kUp[f][2], F[0] * kUp[f][1] - F[1] * kUp[f][0]};
            const float U[3] = {R[1] * F[2] - R[2] * F[1], R[2] * F[0] - R[0] * F[2], R[0] * F[1] - R[1] * F[0]};
            const float slack = c.R + 0.05f * dist + 0.02f;
            const float df = v[0] * F[0] + v[1] * F[1] + v[2] * F[2];
            const float dr = v[0] * R[0] + v[1] * R[1] + v[2] * R[2];
            const float du = v[0] * U[0] + v[1] * U[1] + v[2] * U[2];
            const float k  = 0.70710678f;
            if ((df + dr) * k >= -slack && (df - dr) * k >= -slack && (df + du) * k >= -slack && (df - du) * k >= -slack)
                faceCasters[f].push_back((int)i);
        }
    }
    if (inRange.empty())
        return false;
    for (std::vector<int>& fc : faceCasters)
        std::stable_sort(fc.begin(), fc.end(), [&](int a, int b) { return nearness[(size_t)a] < nearness[(size_t)b]; });

    // RESOLUTION: EXACTLY the sun's sharpness at the reference distance.
    //   The sun's texel (world units) at a distance on the graph's axis comes from the sun's own plan: the same settings (map size, max distance, graph, min / max resolution),
    //   the cascade that covers that distance, the same CascadeTexel formula. The bulb's reference distance dRef (the middle of the lit scene, kept between half and one scene radius,
    //   never beyond the light's Range) is read on that axis. A cube face of `fs` texels shows 2 * pad * d / fs world units per texel at distance d along the face axis (pad = 1 + 6 / fs,
    //   the margin the shader keeps for its filter), so   fs = (dRef + sqrt(dRef^2 + 12 dRef T)) / T   makes a bulb texel at dRef exactly T, the sun's texel.
    //   A perspective view cannot do more: its texels are finer than T nearer than dRef and coarser farther (the sun's are the same size everywhere in a cascade), so the two match
    //   at dRef only. The face is used at exactly that size (the map is allocated on a ladder of sizes so that it is not reallocated for every little move, and may be a bit bigger).
    //   Nothing here depends on the camera.
    const float dCentre = std::sqrt((centre_[0] - eye[0]) * (centre_[0] - eye[0]) + (centre_[1] - eye[1]) * (centre_[1] - eye[1]) + (centre_[2] - eye[2]) * (centre_[2] - eye[2]));
    const float dRef    = std::min(std::clamp(dCentre, 0.5f * R_, R_), farD);
    const float dGraph  = std::clamp(std::isfinite(Settings.MaxDistance) ? Settings.MaxDistance : 100.f, 0.5f, 1e5f);
    const int   sunMap  = std::clamp(Settings.MaxSize, 512, 16384);
    PlanCascades(dGraph, sunMap);
    int cascade = 0;
    while (cascade < Cascade_.Count - 1 && dRef > Cascade_.Radius[cascade])
        ++cascade;
    const float sunTexel = CascadeTexel(Cascade_.Radius[cascade], Cascade_.Floor[cascade], Cascade_.Count == 1 ? sunMap : sunMap / 2);
    const float wantFs   = (std::isfinite(sunTexel) && sunTexel > 0.f && dRef > 0.f) ? (dRef + std::sqrt(dRef * dRef + 12.f * dRef * sunTexel)) / sunTexel : (float)kFaceLadder[0];

    const bool refKept = std::fabs(sunTexel - PrevRefTexel_) <= 0.005f * sunTexel; // the graph was moved: no hysteresis, the face follows it at once
    PrevRefTexel_      = sunTexel;
    int sideWanted = std::clamp(3 * PickFaceSize(wantFs, (refKept && be.TextureSize() == 3 * PrevFace_) ? PrevFace_ : 0), 512, 16384);
    if (BulbSideCap_ > 0)
        sideWanted = std::min(sideWanted, BulbSideCap_);
    if (be.TextureSize() != sideWanted && !be.ResizeTexture(sideWanted) && sideWanted > be.TextureSize())
        BulbSideCap_ = std::max(be.TextureSize(), 512); // out of video memory: stay with the map that exists and do not try to grow again until the settings change
    const int texSize = be.TextureSize();
    const int rung    = texSize / 3; // the biggest face the map holds
    if (rung < 32)
        return false;
    int fs = std::min(rung, std::max(16, (int)std::lround(wantFs)));
    if (PrevUsedFs_ >= 16 && PrevUsedFs_ <= rung && std::fabs((float)PrevUsedFs_ - wantFs) <= 0.005f * wantFs)
        fs = PrevUsedFs_; // within half a percent: keep it, so a bulb or caster moving a hair does not redraw the whole cube
    PrevUsedFs_ = fs;
    fsCeiling_  = (float)fs;
    PrevFace_   = rung;

    const float padF = 1.f + 6.f / (float)fs; // the same margin as the shader's: filter taps stay inside the face
    Mat4        proj{};
    proj.m[0]  = 1.f / padF;
    proj.m[5]  = 1.f / padF;
    proj.m[10] = farD / (nearD - farD);
    proj.m[11] = -1.f;
    proj.m[14] = nearD * farD / (nearD - farD);
    proj.m[15] = 0.f;

    views_.clear();
    for (int f = 0; f < 6; ++f)
    {
        const float target3[3] = {eye[0] + kDir[f][0], eye[1] + kDir[f][1], eye[2] + kDir[f][2]};
        View        v;
        v.ViewM  = LookAt(eye, target3, kUp[f]);
        v.VP     = Mul(v.ViewM, proj);
        v.Persp  = true;
        v.MidX   = 0.f;
        v.MidY   = 0.f;
        v.E      = padF;
        v.Region = ShadowRect{(f % 3) * fs, (f / 3) * fs, (f % 3) * fs + fs, (f / 3) * fs + fs};
        v.Casters = std::move(faceCasters[f]);
        views_.push_back(std::move(v));
    }

    K_        = ShadowConstants{};
    K_.Active = true;
    K_.Light  = li;
    const Mat4 id = Identity();
    std::memcpy(K_.VP, id.m, sizeof(K_.VP));
    K_.Info[0]  = (float)li;
    K_.Info[1]  = 1.f; // 1 = cube map (point light)
    K_.Info[2]  = std::clamp(Settings.Strength, 0.f, 1.f);
    K_.Info[3]  = 0.f;
    K_.Info2[0] = (float)texSize;
    K_.Info2[1] = 0.f;
    K_.Info2[2] = Settings.BiasScale;
    K_.Info2[3] = FilterWidth(1.f);
    K_.CubeNear = nearD;
    K_.CubeFar  = farD;
    K_.CubeFace = (float)fs;

    Info_.Light    = ShadowFrameInfo::Point;
    Info_.MapSize  = texSize;
    Info_.FaceSize = fs;
    return true;
}

// ============================================================================================================================================================
// Executor: the same for every kind of light
// ============================================================================================================================================================
//
// The map depends only on the light and the casters, not on the camera: orbiting the scene view, a paused frame or a change of flat layers leave it as it is and the whole
// depth pass is skipped. Per view, every caster gets a fingerprint of its state and the rectangle of the view's texels it covers. Compared with last frame's list (a
// multiset difference, so the order of the draws does not matter), the casters that are new, gone or changed say which rectangles are out of date. Only those are redrawn.
namespace
{
enum PlanMode { kSkip = 0, kPartial = 1, kFull = 2 };
}

void ShadowSystem::Execute(IShadowBackend& be)
{
    const int      size  = be.TextureSize();
    const uint32_t epoch = be.TextureEpoch();
    const bool     canRect = Settings.Incremental && be.CanClearRect();
    const size_t   nv    = views_.size();

    std::vector<ViewState> now(nv);
    for (size_t vi = 0; vi < nv; ++vi)
    {
        const View& v = views_[vi];
        now[vi].VP     = v.VP;
        now[vi].Region = v.Region;
        now[vi].Recs.reserve(v.Casters.size());
        for (int ci : v.Casters)
        {
            const Caster& c = casters_[(size_t)ci];
            now[vi].Recs.push_back(Rec{c.Hash, ProjectRect(v, c)});
        }
    }

    // The map is only reusable when it was drawn with the very same layout and the geometry has not changed since
    const bool layoutSame = PrevValid_ && PrevSize_ == size && PrevEpoch_ == epoch && PrevGen_ == Generation_ && Prev_.size() == nv;

    struct ViewPlan
    {
        int                    Mode = (int)kFull;
        std::vector<ShadowRect> Dirty;
        double                 Frac = 1.0;
    };
    std::vector<ViewPlan> plan(nv);

    for (size_t vi = 0; vi < nv; ++vi)
    {
        ViewPlan& pl = plan[vi];
        const View& v = views_[vi];
        const bool same = layoutSame && std::memcmp(Prev_[vi].VP.m, v.VP.m, sizeof(v.VP.m)) == 0 && Prev_[vi].Region == v.Region;
        if (!same)
            continue; // Full

        // multiset difference of the casters' fingerprints
        const std::vector<Rec>& cur  = now[vi].Recs;
        const std::vector<Rec>& prev = Prev_[vi].Recs;
        std::vector<size_t>     ci(cur.size()), pi(prev.size());
        for (size_t k = 0; k < ci.size(); ++k)
            ci[k] = k;
        for (size_t k = 0; k < pi.size(); ++k)
            pi[k] = k;
        std::sort(ci.begin(), ci.end(), [&](size_t a, size_t b) { return cur[a].Hash < cur[b].Hash; });
        std::sort(pi.begin(), pi.end(), [&](size_t a, size_t b) { return prev[a].Hash < prev[b].Hash; });
        std::vector<ShadowRect> dirty;
        auto                    add = [&](const Rec& r) {
            if (r.Rect.X1 > r.Rect.X0 && r.Rect.Y1 > r.Rect.Y0)
                dirty.push_back(r.Rect);
        };
        size_t x = 0, y = 0;
        while (x < ci.size() && y < pi.size())
        {
            const Rec& cr = cur[ci[x]];
            const Rec& pr = prev[pi[y]];
            if (cr.Hash == pr.Hash)
            {
                ++x;
                ++y;
            }
            else if (cr.Hash < pr.Hash)
            {
                add(cr); // new, or moved here
                ++x;
            }
            else
            {
                add(pr); // gone, or moved away from here
                ++y;
            }
        }
        for (; x < ci.size(); ++x)
            add(cur[ci[x]]);
        for (; y < pi.size(); ++y)
            add(prev[pi[y]]);

        if (dirty.empty())
        {
            pl.Mode = kSkip; // nothing changed: this part of the map is exactly right
            pl.Frac = 0.0;
            continue;
        }
        if (!canRect)
            continue; // Full

        auto collapse = [&]() {
            ShadowRect u = dirty[0];
            for (const ShadowRect& r : dirty)
            {
                u.X0 = std::min(u.X0, r.X0);
                u.Y0 = std::min(u.Y0, r.Y0);
                u.X1 = std::max(u.X1, r.X1);
                u.Y1 = std::max(u.Y1, r.Y1);
            }
            dirty.assign(1, u);
        };
        if (dirty.size() > 64)
            collapse();
        // Rectangles that touch or overlap (or lie close together) become one: fewer scissored passes
        const int gap = std::max(8, (v.Region.X1 - v.Region.X0) / 128);
        for (bool again = true; again && dirty.size() > 1;)
        {
            again = false;
            for (size_t i = 0; i < dirty.size() && !again; ++i)
                for (size_t j = i + 1; j < dirty.size(); ++j)
                    if (dirty[i].X0 <= dirty[j].X1 + gap && dirty[j].X0 <= dirty[i].X1 + gap && dirty[i].Y0 <= dirty[j].Y1 + gap && dirty[j].Y0 <= dirty[i].Y1 + gap)
                    {
                        dirty[i].X0 = std::min(dirty[i].X0, dirty[j].X0);
                        dirty[i].Y0 = std::min(dirty[i].Y0, dirty[j].Y0);
                        dirty[i].X1 = std::max(dirty[i].X1, dirty[j].X1);
                        dirty[i].Y1 = std::max(dirty[i].Y1, dirty[j].Y1);
                        dirty.erase(dirty.begin() + (std::ptrdiff_t)j);
                        again = true;
                        break;
                    }
        }
        if (dirty.size() > 24)
            collapse();

        double area = 0.0;
        for (const ShadowRect& r : dirty)
            area += (double)(r.X1 - r.X0) * (double)(r.Y1 - r.Y0);
        const double regionArea = (double)(v.Region.X1 - v.Region.X0) * (double)(v.Region.Y1 - v.Region.Y0);
        pl.Frac                 = regionArea > 0.0 ? area / regionArea : 1.0;
        size_t incDraws = 0;
        for (const ShadowRect& r : dirty)
            for (const Rec& c : cur)
                if (Overlap(c.Rect, r))
                    ++incDraws;
        // Most of the view out of date, or the casters in the dirty parts would be drawn more often than in one whole redraw: no gain
        if (pl.Frac > 0.6 || incDraws > cur.size() + dirty.size())
            continue; // Full
        pl.Mode  = kPartial;
        pl.Dirty = std::move(dirty);
    }

    bool anyWork = false, allFull = true;
    for (const ViewPlan& pl : plan)
    {
        anyWork = anyWork || pl.Mode != kSkip;
        allFull = allFull && pl.Mode == kFull;
    }

    Info_.Views   = (int)nv;
    Info_.Casters = (int)casters_.size();
    if (!anyWork)
    {
        Info_.Mode      = ShadowFrameInfo::Kept;
        Info_.DrawCalls = 0;
        Prev_           = std::move(now); // identical to what is there, but keeps the layout current
        return;
    }

    // Without a scissored depth reset a changed view cannot be redrawn alone: everything is cleared and drawn again
    bool clearAll = allFull;
    if (!canRect)
    {
        clearAll = true;
        for (ViewPlan& pl : plan)
            pl.Mode = kFull;
    }

    int    drawCalls = 0;
    double fracSum   = 0.0;
    int    fracN     = 0;
    bool   anyFull   = false;

    be.BeginPass();
    if (clearAll)
        be.ClearAll();
    for (size_t vi = 0; vi < nv; ++vi)
    {
        const View&     v  = views_[vi];
        const ViewPlan& pl = plan[vi];
        if (pl.Mode == kSkip)
            continue;
        be.SetViewport(v.Region);
        if (pl.Mode == kFull)
        {
            anyFull = true;
            be.SetScissor(v.Region);
            if (!clearAll)
                be.ClearRect(v.Region);
            const std::vector<Rec>& cur = now[vi].Recs; // cur[k] belongs to v.Casters[k]
            for (size_t k = 0; k < v.Casters.size(); ++k)
            {
                if (cur[k].Rect.X1 <= cur[k].Rect.X0 || cur[k].Rect.Y1 <= cur[k].Rect.Y0)
                    continue; // the caster cannot touch this view's part of the map
                be.DrawCaster(casters_[(size_t)v.Casters[k]].D->Handle, v.VP);
                ++drawCalls;
            }
        }
        else
        {
            // Only the out of date rectangles: reset their depth, then draw every caster that reaches into them (the unchanged ones too, the reset wiped them there).
            // The scissor keeps everything outside the rectangle untouched; inside it the result is the same as in a whole redraw (same matrix, same rasterization).
            fracSum += pl.Frac;
            ++fracN;
            const std::vector<Rec>& cur = now[vi].Recs;
            for (const ShadowRect& r : pl.Dirty)
            {
                be.SetScissor(r);
                be.ClearRect(r);
                for (size_t i = 0; i < cur.size(); ++i)
                    if (Overlap(cur[i].Rect, r))
                    {
                        be.DrawCaster(casters_[(size_t)v.Casters[i]].D->Handle, v.VP);
                        ++drawCalls;
                    }
            }
        }
    }

    Info_.Mode          = anyFull ? ShadowFrameInfo::Full : ShadowFrameInfo::Partial;
    Info_.DrawCalls     = drawCalls;
    Info_.DirtyFraction = fracN ? fracSum / fracN : 1.0;

    Prev_      = std::move(now);
    PrevValid_ = true;
    PrevSize_  = size;
    PrevEpoch_ = epoch;
    PrevGen_   = Generation_;
}

// ============================================================================================================================================================
// Entry points
// ============================================================================================================================================================

void ShadowSystem::ApplySettings(IShadowBackend& be)
{
    Settings.MaxSize = std::clamp(Settings.MaxSize, 512, 16384);
    // The host pushes its settings every frame. Only a real change of the quality level touches the texture: the planners size it to what the light needs (the sun: exactly
    // MaxSize, a bulb: three faces), so resetting it here every frame would fight them.
    if (Settings.MaxSize == AppliedMax_)
        return;
    AppliedMax_  = Settings.MaxSize;
    BulbSideCap_ = 0; // a new level may fit in memory where the old one did not
    ResizeMap(be, Settings, Settings.MaxSize); // frees a map that was bigger than the new level needs; a bulb regrows it on its next frame
}

// Plans and draws this frame's shadow map for THE shadow light: the first Sun that may cast, else the first point light that may.
void ShadowSystem::Render(const std::vector<SRLight>& lights, int lightCount, const std::vector<ShadowCasterDesc>& descs, const ShadowCamera& cam, IShadowBackend& be)
{
    K_    = ShadowConstants{};
    Info_ = ShadowFrameInfo{};
    views_.clear();
    if (!Settings.Enabled || Settings.Strength <= 0.001f || lights.empty() || be.TextureSize() <= 0)
        return;

    // 1. The light: only one that is allowed to cast (RangePad[1], the Light effect's Cast Shadows switch). A sun wins over a bulb.
    const int n  = std::min((int)lights.size(), lightCount);
    int       li = -1;
    for (int i = 0; i < n && li < 0; ++i)
        if (lights[(size_t)i].VecType[3] < 0.5f && lights[(size_t)i].RangePad[1] > 0.5f)
            li = i;
    for (int i = 0; i < n && li < 0; ++i)
        if (lights[(size_t)i].RangePad[1] > 0.5f)
            li = i;
    if (li < 0)
        return;
    const SRLight& light = lights[(size_t)li];
    const bool     point = light.VecType[3] > 0.5f;

    // 2. The casters (one list for every kind of light), 3. how this light sees them, 4. draw
    if (!GatherScene(descs, cam))
        return;
    const bool ok = point ? PlanPoint(light, li, cam, be) : PlanSun(light, li, cam, be);
    if (!ok)
    {
        K_ = ShadowConstants{};
        views_.clear();
        return;
    }

    const auto t0 = std::chrono::steady_clock::now();
    Execute(be);
    if (Info_.Mode != ShadowFrameInfo::Kept)
    {
        ++Stat_.Redraws;
        Stat_.Draws += Info_.DrawCalls;
        Stat_.CpuMs += std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t0).count();
    }
    LogStats(cam);
}

// SPARKYEDIT_SHADOW_STATS=1 -> SceneRenderer_shadow.log in the working directory, one line per second: where the shadow cost goes. One log for every kind of light.
void ShadowSystem::LogStats(const ShadowCamera& cam)
{
    if (!Settings.StatsLog)
        return;
    ++Stat_.Frames;
    if (Info_.Mode == ShadowFrameInfo::Kept)
        ++Stat_.Kept;
    else if (Info_.Mode == ShadowFrameInfo::Partial)
    {
        ++Stat_.Partial;
        Stat_.DirtySum += Info_.DirtyFraction;
    }
    else
        ++Stat_.Full;

    const uint64_t now = (uint64_t)std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now().time_since_epoch()).count();
    if (now < Stat_.NextLogMs)
        return;
    Stat_.NextLogMs = now + 1000;

    FILE* f = nullptr;
#if defined(_MSC_VER)
    if (fopen_s(&f, "SceneRenderer_shadow.log", "a") != 0)
        f = nullptr;
#else
    f = std::fopen("SceneRenderer_shadow.log", "a");
#endif
    if (f)
    {
        std::fprintf(f,
                     "%s light, %d view(s), frames %d: kept %d, partial %d (avg %.1f%% of a view), full %d | casters %d, draws per redraw %.0f, CPU submit %.2f ms per redraw | "
                     "map %d px, face %d px, ceiling %d, adaptive %s, culling %s, incremental %s\n",
                     Info_.Light == ShadowFrameInfo::Point ? "point" : "sun", Info_.Views, Stat_.Frames, Stat_.Kept, Stat_.Partial,
                     Stat_.Partial ? 100.0 * Stat_.DirtySum / Stat_.Partial : 0.0, Stat_.Full, Info_.Casters, Stat_.Redraws ? (double)Stat_.Draws / Stat_.Redraws : 0.0,
                     Stat_.Redraws ? Stat_.CpuMs / Stat_.Redraws : 0.0, Info_.MapSize, Info_.FaceSize, Settings.MaxSize, Settings.Adaptive ? "on" : "off",
                     cam.Cull ? "on" : "off", Settings.Incremental ? "on" : "off");
        if (Info_.Light == ShadowFrameInfo::Sun)
        {
            std::fprintf(f, "    cascades %d (radius / texel):", Info_.Cascades);
            for (int k = 0; k < Info_.Cascades; ++k)
                std::fprintf(f, " %.2f / %.4f", Info_.CascadeRadius[k], Info_.CascadeTexel[k]);
            std::fprintf(f, " | casters per cascade:");
            for (const View& v : views_)
                std::fprintf(f, " %zu", v.Casters.size());
            std::fprintf(f, "\n");
        }
        if (Info_.Light == ShadowFrameInfo::Point)
        {
            std::fprintf(f, "    casters per face:");
            for (const View& v : views_)
                std::fprintf(f, " %zu", v.Casters.size());
            std::fprintf(f, "\n");
        }
        std::fclose(f);
    }
    Stat_.Frames = Stat_.Kept = Stat_.Partial = Stat_.Full = 0;
    Stat_.DirtySum = 0.0;
    Stat_.Redraws = 0;
    Stat_.Draws = 0;
    Stat_.CpuMs = 0.0;
}
