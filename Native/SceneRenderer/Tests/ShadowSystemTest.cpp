// ShadowSystem unit tests with a mock GPU: casters are painted into a CPU depth grid (their id), so a partial redraw can be compared with a redraw from scratch.
#include <algorithm>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <functional>
#include <random>
#define private public
#include "ShadowSystem.h"
#undef private

static int g_fail = 0;
#define CHECK(c, ...) do { if (!(c)) { ++g_fail; std::printf("  FAIL line %d: %s  ", __LINE__, #c); std::printf(__VA_ARGS__); std::printf("\n"); } } while (0)

struct Pt { float p[3]; };
struct TestCaster { int id; std::vector<Pt> pts; };
static Mat4 Translate(float x, float y, float z, float s) { Mat4 m = Scale(s, s, s); m.m[12] = x; m.m[13] = y; m.m[14] = z; return m; }
static std::vector<Pt> SpherePts(const float* c, float r)
{
    std::vector<Pt> v; const int N = 300;
    for (int i = 0; i < N; ++i) { float y = 1.f - 2.f * (i + 0.5f) / N, rad = std::sqrt(1 - y * y), a = 2.399963f * i; v.push_back({{c[0] + r * rad * std::cos(a), c[1] + r * y, c[2] + r * rad * std::sin(a)}}); }
    v.push_back({{c[0], c[1], c[2]}});
    return v;
}

struct MockGpu : IShadowBackend
{
    int size = 2048; uint32_t epoch = 1; bool rect = true; bool resizeOk = true; int resizeCalls = 0;
    std::vector<int> depth; ShadowRect vp{}, sc{}; int draws = 0, passes = 0, clearAlls = 0, clearRects = 0;
    static constexpr int INF = 1 << 30;
    MockGpu() { depth.assign((size_t)size * size, INF); }
    void Reset(int s) { size = s; depth.assign((size_t)s * s, INF); }
    int TextureSize() const override { return size; }
    uint32_t TextureEpoch() const override { return epoch; }
    bool ResizeTexture(int s) override { ++resizeCalls; if (!resizeOk) return false; size = s; ++epoch; depth.assign((size_t)s * s, INF); return true; }
    bool CanClearRect() const override { return rect; }
    void BeginPass() override { ++passes; }
    void ClearAll() override { ++clearAlls; std::fill(depth.begin(), depth.end(), INF); }
    void SetViewport(const ShadowRect& r) override { vp = r; }
    void SetScissor(const ShadowRect& r) override { sc = r; }
    void ClearRect(const ShadowRect& r) override
    {
        ++clearRects;
        for (int y = std::max(r.Y0, sc.Y0); y < std::min(r.Y1, sc.Y1); ++y) for (int x = std::max(r.X0, sc.X0); x < std::min(r.X1, sc.X1); ++x) depth[(size_t)y * size + x] = INF;
    }
    void DrawCaster(const void* h, const Mat4& m) override { ++draws; Paint(depth, size, *(const TestCaster*)h, m, vp, sc); }
    static void Paint(std::vector<int>& d, int size, const TestCaster& tc, const Mat4& m, const ShadowRect& vp, const ShadowRect& sc)
    {
        float x0 = 1e30f, x1 = -1e30f, y0 = 1e30f, y1 = -1e30f; bool any = false;
        for (const Pt& q : tc.pts)
        {
            const float* a = m.m; const float* p = q.p;
            float cx = p[0]*a[0]+p[1]*a[4]+p[2]*a[8]+a[12], cy = p[0]*a[1]+p[1]*a[5]+p[2]*a[9]+a[13], cz = p[0]*a[2]+p[1]*a[6]+p[2]*a[10]+a[14], cw = p[0]*a[3]+p[1]*a[7]+p[2]*a[11]+a[15];
            if (!(cw > 1e-6f)) continue;
            if (cz / cw < 0.f || cz / cw > 1.f) continue;
            float nx = cx / cw, ny = cy / cw;
            float tx = vp.X0 + (nx * 0.5f + 0.5f) * (vp.X1 - vp.X0), ty = vp.Y0 + (0.5f - ny * 0.5f) * (vp.Y1 - vp.Y0);
            x0 = std::min(x0, tx); x1 = std::max(x1, tx); y0 = std::min(y0, ty); y1 = std::max(y1, ty); any = true;
        }
        if (!any) return;
        int ix0 = std::max({(int)std::floor(x0), vp.X0, sc.X0}), ix1 = std::min({(int)std::ceil(x1), vp.X1, sc.X1});
        int iy0 = std::max({(int)std::floor(y0), vp.Y0, sc.Y0}), iy1 = std::min({(int)std::ceil(y1), vp.Y1, sc.Y1});
        for (int y = iy0; y < iy1; ++y) for (int x = ix0; x < ix1; ++x) { int& v = d[(size_t)y * size + x]; v = std::min(v, tc.id); }
    }
};

struct Scene
{
    std::vector<TestCaster> tc; std::vector<ShadowCasterDesc> descs;
    void Add(int id, float x, float y, float z, float diam) { TestCaster t; t.id = id; float c[3] = {x, y, z}; t.pts = SpherePts(c, 0.5f * diam); tc.push_back(t); }
    void Build()
    {
        descs.clear();
        for (size_t i = 0; i < tc.size(); ++i)
        {
            ShadowCasterDesc d; d.Handle = &tc[i]; d.Mesh = 1;
            const Pt& c = tc[i].pts.back(); float r = 0; for (auto& q : tc[i].pts) { float dx = q.p[0]-c.p[0], dy=q.p[1]-c.p[1], dz=q.p[2]-c.p[2]; r = std::max(r, std::sqrt(dx*dx+dy*dy+dz*dz)); }
            d.Model = Translate(c.p[0], c.p[1], c.p[2], 2.f * r); descs.push_back(d);
        }
    }
    void Move(size_t i, float dx, float dy, float dz, float diam) { const Pt& c = tc[i].pts.back(); float n[3] = {c.p[0]+dx, c.p[1]+dy, c.p[2]+dz}; tc[i].pts = SpherePts(n, 0.5f * diam); }
};

static ShadowCamera Cam(int w = 1280, int h = 720, float dist = 0.f, float span = 10.f)
{
    ShadowCamera c; c.CanvasW = w; c.CanvasH = h; c.Eye[0] = 0; c.Eye[1] = 0; c.Eye[2] = dist > 0 ? dist : 1e4f; c.HasFocus = true; c.Focus[0] = c.Focus[1] = c.Focus[2] = 0.f;
    float halfH = span * 0.5f, halfW = halfH * w / h; c.ViewProj = Identity(); c.ViewProj.m[0] = 1.f / halfW; c.ViewProj.m[5] = 1.f / halfH; return c;
}
static SRLight Sun(float x, float y, float z, bool cast = true) { SRLight l{}; l.VecType[0]=x; l.VecType[1]=y; l.VecType[2]=z; l.VecType[3]=0; l.ColorIntensity[3]=1; l.RangePad[1]=cast?1.f:0.f; return l; }
static SRLight Bulb(float x, float y, float z, float range, bool cast = true) { SRLight l{}; l.VecType[0]=x; l.VecType[1]=y; l.VecType[2]=z; l.VecType[3]=1; l.ColorIntensity[3]=1; l.RangePad[0]=range; l.RangePad[1]=cast?1.f:0.f; return l; }

static std::vector<int> Truth(const ShadowConstants& K, const SRLight& light, const Scene& s, int size)
{
    std::vector<int> d((size_t)size * size, MockGpu::INF);
    if (K.Info[1] < 0.5f)
    {
        for (int k = 0; k < K.Cascades; ++k)
        {
            Mat4 vp; std::memcpy(vp.m, K.CascVP[k], sizeof(vp.m));
            const int x = (int)K.CascRect[k][0], y = (int)K.CascRect[k][1], t = (int)K.CascRect[k][2];
            ShadowRect r{x, y, x + t, y + t};
            for (auto& tc : s.tc) MockGpu::Paint(d, size, tc, vp, r, r);
        }
        return d;
    }
    const int fs = (int)K.CubeFace; const float near_ = K.CubeNear, far_ = K.CubeFar, pad = 1.f + 6.f / fs;
    Mat4 proj{}; proj.m[0] = 1.f / pad; proj.m[5] = 1.f / pad; proj.m[10] = far_ / (near_ - far_); proj.m[11] = -1.f; proj.m[14] = near_ * far_ / (near_ - far_);
    static const float kDir[6][3] = {{1,0,0},{-1,0,0},{0,1,0},{0,-1,0},{0,0,1},{0,0,-1}}; static const float kUp[6][3] = {{0,1,0},{0,1,0},{0,0,1},{0,0,1},{0,1,0},{0,1,0}};
    for (int f = 0; f < 6; ++f)
    {
        float tg[3] = {light.VecType[0]+kDir[f][0], light.VecType[1]+kDir[f][1], light.VecType[2]+kDir[f][2]}; Mat4 vp = Mul(LookAt(light.VecType, tg, kUp[f]), proj);
        ShadowRect r{(f%3)*fs, (f/3)*fs, (f%3)*fs+fs, (f/3)*fs+fs};
        for (auto& t : s.tc) MockGpu::Paint(d, size, t, vp, r, r);
    }
    return d;
}
static std::vector<int> Mask(const std::vector<int>& d, int size, const ShadowConstants& K)
{
    std::vector<int> o(d.size(), MockGpu::INF);
    if (K.Info[1] < 0.5f)
    {
        for (int k = 0; k < K.Cascades; ++k) { const int x = (int)K.CascRect[k][0], y = (int)K.CascRect[k][1], t = (int)K.CascRect[k][2]; for (int yy = y; yy < y + t; ++yy) for (int xx = x; xx < x + t; ++xx) o[(size_t)yy*size+xx] = d[(size_t)yy*size+xx]; }
        return o;
    }
    const int fs = (int)K.CubeFace;
    for (int f = 0; f < 6; ++f) for (int y = (f/3)*fs; y < (f/3)*fs+fs; ++y) for (int x = (f%3)*fs; x < (f%3)*fs+fs; ++x) o[(size_t)y*size+x] = d[(size_t)y*size+x];
    return o;
}
static bool Same(const MockGpu& g, const ShadowSystem& sys, const SRLight& l, const Scene& s)
{
    auto t = Truth(sys.Constants(), l, s, g.size); auto a = Mask(g.depth, g.size, sys.Constants()); auto b = Mask(t, g.size, sys.Constants());
    return a == b;
}
static void Frame(ShadowSystem& sys, MockGpu& g, const std::vector<SRLight>& lights, Scene& s, const ShadowCamera& cam)
{ s.Build(); g.draws = g.passes = g.clearAlls = g.clearRects = 0; sys.Render(lights, 8, s.descs, cam, g); }

int main()
{
    std::mt19937 rng(7); auto rnd = [&](float a, float b) { return std::uniform_real_distribution<float>(a, b)(rng); };
    auto pick = [&](Scene& s) { return (size_t)rnd(0, (float)s.tc.size() - 0.01f); };

    std::printf("T1 sun: full, kept, partial, full on light move\n");
    {
        ShadowSystem sys; sys.Settings.Enabled = true; MockGpu g; Scene s;
        for (int i = 0; i < 6; ++i) s.Add(i, rnd(-3, 3), rnd(-1, 2), rnd(-3, 3), rnd(0.5f, 1.2f));
        std::vector<SRLight> L = {Sun(0.3f, 1.f, 0.5f)}; auto cam = Cam();
        Frame(sys, g, L, s, cam);
        CHECK(sys.Constants().Active, "active"); CHECK(sys.LastFrame().Mode == ShadowFrameInfo::Full, "mode %d", sys.LastFrame().Mode); CHECK(sys.LastFrame().Views == sys.LastFrame().Cascades && sys.LastFrame().Cascades >= 1, "views = cascades"); const int fullDraws = g.draws; CHECK(fullDraws >= 6, "draws %d", fullDraws);
        CHECK(Same(g, sys, L[0], s), "truth after full");
        ShadowConstants k0 = sys.Constants();
        Frame(sys, g, L, s, cam);
        CHECK(sys.LastFrame().Mode == ShadowFrameInfo::Kept, "mode %d", sys.LastFrame().Mode); CHECK(g.passes == 0 && g.draws == 0, "kept = no GPU work");
        s.Move(2, 0.05f, 0, 0, 0.8f);
        Frame(sys, g, L, s, cam);
        CHECK(std::memcmp(k0.CascVP, sys.Constants().CascVP, sizeof(k0.CascVP)) == 0, "cascades keep their matrices while a caster moves a little");
        CHECK(sys.LastFrame().Mode == ShadowFrameInfo::Partial, "mode %d", sys.LastFrame().Mode); CHECK(g.draws < fullDraws, "partial draws %d (a full redraw is %d)", g.draws, fullDraws);
        CHECK(Same(g, sys, L[0], s), "truth after partial");
        L[0] = Sun(-0.5f, 1.f, 0.2f); Frame(sys, g, L, s, cam);
        CHECK(sys.LastFrame().Mode == ShadowFrameInfo::Full, "light moved -> full"); CHECK(Same(g, sys, L[0], s), "truth after light move");
    }
    std::printf("T2 sun: 150 random frames equal a redraw from scratch\n");
    {
        ShadowSystem sys; sys.Settings.Enabled = true; MockGpu g; Scene s; int nextId = 0;
        for (int i = 0; i < 8; ++i) s.Add(nextId++, rnd(-4, 4), rnd(-1, 2), rnd(-4, 4), rnd(0.4f, 1.2f));
        std::vector<SRLight> L = {Sun(0.4f, 1.f, 0.3f)}; auto cam = Cam(); int bad = 0, cnt[3] = {0, 0, 0};
        for (int fr = 0; fr < 150; ++fr)
        {
            int k = (int)rnd(0, 4);
            if (k == 0) s.Move(pick(s), rnd(-.3f, .3f), rnd(-.2f, .2f), rnd(-.3f, .3f), rnd(0.4f, 1.2f));
            if (k == 1 && s.tc.size() < 14) s.Add(nextId++, rnd(-4, 4), rnd(-1, 2), rnd(-4, 4), rnd(0.4f, 1.f));
            if (k == 2 && s.tc.size() > 3) s.tc.erase(s.tc.begin() + (long)pick(s));
            if (fr == 70) L[0] = Sun(-0.4f, 1.f, 0.6f);
            if (k == 3) { cam.Focus[0] += rnd(-0.4f, 0.4f); cam.Focus[2] += rnd(-0.4f, 0.4f); } // the camera walks
            Frame(sys, g, L, s, cam); ++cnt[sys.LastFrame().Mode];
            if (!Same(g, sys, L[0], s)) ++bad;
        }
        CHECK(bad == 0, "%d frames differ", bad); std::printf("  kept %d, partial %d, full %d\n", cnt[0], cnt[1], cnt[2]);
    }
    std::printf("T3 point light: 6 views, kept, per-face partial, truth\n");
    {
        ShadowSystem sys; sys.Settings.Enabled = true; MockGpu g; Scene s; int nextId = 0;
        for (int i = 0; i < 8; ++i) s.Add(nextId++, rnd(-3, 3), rnd(-1, 2), rnd(-3, 3), rnd(0.4f, 1.f));
        std::vector<SRLight> L = {Bulb(0.f, 3.f, 0.f, 12.f)}; auto cam = Cam();
        Frame(sys, g, L, s, cam);
        CHECK(sys.Constants().Active && sys.Constants().Info[1] == 1.f, "cube"); CHECK(sys.LastFrame().Views == 6, "views"); CHECK(sys.LastFrame().Mode == ShadowFrameInfo::Full, "full first");
        CHECK(Same(g, sys, L[0], s), "truth after full");
        Frame(sys, g, L, s, cam); CHECK(sys.LastFrame().Mode == ShadowFrameInfo::Kept && g.passes == 0, "kept");
        int bad = 0, cnt[3] = {0, 0, 0};
        for (int fr = 0; fr < 150; ++fr)
        {
            int k = (int)rnd(0, 4);
            if (k == 0) s.Move(pick(s), rnd(-.4f, .4f), rnd(-.3f, .3f), rnd(-.4f, .4f), rnd(0.4f, 1.f));
            if (k == 1 && s.tc.size() < 14) s.Add(nextId++, rnd(-5, 5), rnd(-2, 3), rnd(-5, 5), rnd(0.4f, 1.f));
            if (k == 2 && s.tc.size() > 3) s.tc.erase(s.tc.begin() + (long)pick(s));
            if (fr == 90) L[0] = Bulb(1.f, 2.5f, -1.f, 12.f);
            Frame(sys, g, L, s, cam); ++cnt[sys.LastFrame().Mode];
            if (!Same(g, sys, L[0], s)) ++bad;
        }
        CHECK(bad == 0, "%d frames differ", bad); CHECK(cnt[1] > 0, "cube must redraw incrementally"); std::printf("  kept %d, partial %d, full %d\n", cnt[0], cnt[1], cnt[2]);
    }
    std::printf("T4 switching sun <-> point, light choice\n");
    {
        ShadowSystem sys; sys.Settings.Enabled = true; MockGpu g; Scene s; for (int i = 0; i < 6; ++i) s.Add(i, rnd(-3, 3), rnd(-1, 2), rnd(-3, 3), rnd(0.5f, 1.2f)); auto cam = Cam(); int bad = 0;
        std::vector<SRLight> sun = {Sun(0.2f, 1.f, 0.4f)}, bulb = {Bulb(0, 3, 0, 14)};
        for (int i = 0; i < 6; ++i) { auto& L = (i % 2 == 0) ? sun : bulb; Frame(sys, g, L, s, cam); if (!Same(g, sys, L[0], s)) ++bad; }
        CHECK(bad == 0, "%d switches wrong", bad);
        std::vector<SRLight> both = {Bulb(0, 3, 0, 14), Sun(0.2f, 1.f, 0.4f)}; Frame(sys, g, both, s, cam); CHECK(sys.LastFrame().Light == ShadowFrameInfo::Sun && sys.Constants().Light == 1, "sun wins");
        std::vector<SRLight> noSun = {Bulb(0, 3, 0, 14), Sun(0.2f, 1.f, 0.4f, false)}; Frame(sys, g, noSun, s, cam); CHECK(sys.LastFrame().Light == ShadowFrameInfo::Point && sys.Constants().Light == 0, "bulb when sun may not cast");
        std::vector<SRLight> none = {Sun(0.2f, 1.f, 0.4f, false)}; Frame(sys, g, none, s, cam); CHECK(!sys.Constants().Active && sys.Constants().Info[0] < 0, "inactive");
    }
    std::printf("T5 resolution: bulb vs sun map size\n");
    {
        for (int maxSize : {2048, 4096, 8192}) for (float range : {8.f, 40.f})
        {
            ShadowSystem sunSys, ptSys; sunSys.Settings.Enabled = ptSys.Settings.Enabled = true; sunSys.Settings.MaxSize = ptSys.Settings.MaxSize = maxSize;
            MockGpu gs, gp; gs.Reset(maxSize); gp.Reset(maxSize);
            Scene s; for (int i = 0; i < 6; ++i) s.Add(i, rnd(-3, 3), rnd(-1, 2), rnd(-3, 3), rnd(0.5f, 1.2f)); auto cam = Cam(1280, 720, 0.f, 12.f);
            std::vector<SRLight> sun = {Sun(0.2f, 1.f, 0.4f)}, bulb = {Bulb(0, 3, 0, range)};
            for (int k = 0; k < 4; ++k) { Frame(sunSys, gs, sun, s, cam); Frame(ptSys, gp, bulb, s, cam); }
            std::printf("  level N %5d range %4.0f: sun map %5d | bulb map %5d (faces %4d)  [old bulb code: %d]\n", maxSize, range, gs.size, gp.size, (int)ptSys.Constants().CubeFace, maxSize);
            CHECK(gs.size == maxSize, "the sun map is exactly the level (%d)", gs.size);
            CHECK(gp.size <= 16384 && gp.size >= 3 * (int)ptSys.Constants().CubeFace, "bulb map %d is three faces of %d", gp.size, (int)ptSys.Constants().CubeFace);
        }
        // the point: the shadow map is the resolution setting whatever the camera sees
        {
            int sz[3]; int k = 0;
            for (float span : {40.f, 12.f, 3.f})
            {
                ShadowSystem p; p.Settings.Enabled = true; p.Settings.MaxSize = 8192; MockGpu g; g.Reset(8192);
                Scene s; for (int i = 0; i < 6; ++i) s.Add(i, (i - 2.5f) * 0.8f, 0.f, (i % 2) * 1.5f, 0.8f); std::vector<SRLight> b = {Bulb(0, 3, 0, 20)};
                for (int f = 0; f < 4; ++f) Frame(p, g, b, s, Cam(1280, 720, 0.f, span));
                sz[k++] = g.size;
            }
            std::printf("  bulb map zoomed out / mid / in: %d / %d / %d (must be the same)\n", sz[0], sz[1], sz[2]);
            CHECK(sz[0] == sz[1] && sz[1] == sz[2], "the bulb map is fixed: it must not follow the camera");
        }
        ShadowSystem a; a.Settings.Enabled = true; a.Settings.Adaptive = false; a.Settings.MaxSize = 4096; MockGpu g; g.Reset(1024);
        Scene s; for (int i = 0; i < 4; ++i) s.Add(i, rnd(-2, 2), 0, rnd(-2, 2), 1.f); std::vector<SRLight> sun = {Sun(0, 1, 0.2f)}; Frame(a, g, sun, s, Cam()); CHECK(g.size == 4096, "non adaptive = ceiling (%d)", g.size);
    }
    std::printf("T6 one softness = one filter width (in texels) for every light\n");
    {
        float prev = 0.f;
        for (float soft : {0.f, 0.35f, 1.f})
        {
            ShadowSystem a, b; a.Settings.Enabled = b.Settings.Enabled = true; a.Settings.Adaptive = b.Settings.Adaptive = false; a.Settings.Softness = b.Settings.Softness = soft; a.Settings.MaxSize = b.Settings.MaxSize = 2048;
            MockGpu ga, gb; Scene s; for (int i = 0; i < 4; ++i) s.Add(i, rnd(-2, 2), 0, rnd(-2, 2), 1.f);
            std::vector<SRLight> sun = {Sun(0, 1, 0.2f)}, bulb = {Bulb(0, 3, 0, 6)}; Frame(a, ga, sun, s, Cam()); Frame(b, gb, bulb, s, Cam());
            CHECK(a.Constants().Info2[3] == b.Constants().Info2[3], "filter width sun %.3f bulb %.3f", a.Constants().Info2[3], b.Constants().Info2[3]);
            CHECK(a.Constants().Info2[3] >= prev && a.Constants().Info2[3] >= 1.f, "softness widens the filter"); prev = a.Constants().Info2[3];
        }
    }
    std::printf("T7 culling distance applies to every light\n");
    {
        Scene s; s.Add(0, 0, 0, 0, 1); s.Add(1, 1, 0, 0, 1); s.Add(2, 500, 0, 0, 1); auto cam = Cam(); cam.Cull = true; cam.CullDistance = 50.f; cam.Eye[2] = 5.f;
        for (int pt = 0; pt < 2; ++pt) { ShadowSystem a; a.Settings.Enabled = true; MockGpu g; std::vector<SRLight> L = {pt ? Bulb(0, 3, 0, 900) : Sun(0, 1, 0.2f)}; Frame(a, g, L, s, cam); CHECK(a.LastFrame().Casters == 2, "%s casters %d", pt ? "bulb" : "sun", a.LastFrame().Casters); }
    }
    std::printf("T8 no scissored clear -> whole redraw; failing allocation lowers the ceiling\n");
    {
        ShadowSystem a; a.Settings.Enabled = true; MockGpu g; g.rect = false; Scene s; for (int i = 0; i < 6; ++i) s.Add(i, rnd(-3, 3), rnd(-1, 2), rnd(-3, 3), 1.f);
        for (int pt = 0; pt < 2; ++pt) { std::vector<SRLight> L = {pt ? Bulb(0, 3, 0, 14) : Sun(0.3f, 1, 0.1f)}; Frame(a, g, L, s, Cam()); CHECK(Same(g, a, L[0], s), "truth"); s.Move(1, 0.3f, 0, 0.2f, 1.f); Frame(a, g, L, s, Cam()); CHECK(g.clearRects == 0 && g.clearAlls == 1, "no rect clears (%d, %d)", g.clearRects, g.clearAlls); CHECK(Same(g, a, L[0], s), "truth 2"); }
        ShadowSystem b; b.Settings.Enabled = true; b.Settings.MaxSize = 16384; MockGpu g2; g2.Reset(512); g2.resizeOk = false; Scene s2; s2.Add(0, 0, 0, 0, 3.f); std::vector<SRLight> L = {Sun(0, 1, 0.1f)}; Frame(b, g2, L, s2, Cam(3840, 2160, 0.f, 2.f));
        CHECK(b.Settings.MaxSize == 512, "ceiling lowered to %d", b.Settings.MaxSize); CHECK(b.Constants().Active, "still draws with the old map");
    }
    std::printf("T9 disabled / geometry change / strength 0\n");
    {
        ShadowSystem a; a.Settings.Enabled = false; MockGpu g; Scene s; s.Add(0, 0, 0, 0, 1); std::vector<SRLight> L = {Sun(0, 1, 0.2f)}; Frame(a, g, L, s, Cam()); CHECK(!a.Constants().Active && g.passes == 0, "off");
        a.Settings.Enabled = true; Frame(a, g, L, s, Cam()); CHECK(a.Constants().Active, "on"); Frame(a, g, L, s, Cam()); CHECK(a.LastFrame().Mode == ShadowFrameInfo::Kept, "kept");
        a.GeometryChanged(); Frame(a, g, L, s, Cam()); CHECK(a.LastFrame().Mode == ShadowFrameInfo::Full, "geometry change -> full");
        a.Settings.Strength = 0.f; Frame(a, g, L, s, Cam()); CHECK(!a.Constants().Active, "strength 0");
    }
    std::printf("T10 corner pinned caster, bulb inside a caster\n");
    {
        ShadowSystem a; a.Settings.Enabled = true; MockGpu g; Scene s; s.Add(0, 0, 0, 0, 2.f); s.Add(1, 3, 0, 0, 1.f); s.Build();
        s.descs[1].Warped = true; static const float c8[8][3] = {{-.5f,.5f,.5f},{.5f,.5f,.5f},{.5f,-.5f,.5f},{-.5f,-.5f,.5f},{-.5f,.5f,-.5f},{.5f,.5f,-.5f},{.5f,-.5f,-.5f},{-.5f,-.5f,-.5f}}; std::memcpy(s.descs[1].Warp, c8, sizeof(c8));
        s.tc[1].pts.clear(); for (auto& q : c8) s.tc[1].pts.push_back({{3 + q[0], q[1], q[2]}});
        std::vector<SRLight> L = {Bulb(0, 0, 0, 10)}; a.Render(L, 8, s.descs, Cam(), g); CHECK(a.Constants().Active, "bulb inside a caster still casts"); CHECK(g.draws >= 2, "draws %d", g.draws);
        L = {Sun(0, 1, 0.1f)}; a.Render(L, 8, s.descs, Cam(), g); CHECK(a.Constants().Active, "sun with a pinned caster");
    }
    std::printf("T12 orbiting camera must not make the bulb redraw its whole cube every frame\n");
    {
        ShadowSystem sys; sys.Settings.Enabled = true; sys.Settings.MaxSize = 8192; MockGpu g; g.Reset(8192); Scene s;
        for (int i = 0; i < 12; ++i) s.Add(i, (i - 6) * 1.5f, (i % 3) * 0.5f, ((i * 7) % 5 - 2) * 2.f, 1.f);
        std::vector<SRLight> L = {Bulb(0, 4, 0, 60)}; int full = 0, kept = 0, n = 200;
        for (int fr = 0; fr < n; ++fr)
        {
            float a = fr * 0.01f, span = 14.f + 6.f * std::sin(a * 3.f);          // the camera zooms / orbits a little every frame
            auto cam = Cam(1280, 720, 12.f + 3.f * std::sin(a * 2.f), span); cam.Eye[0] = 8.f * std::sin(a); cam.Eye[2] = 12.f * std::cos(a);
            Frame(sys, g, L, s, cam); full += sys.LastFrame().Mode == ShadowFrameInfo::Full; kept += sys.LastFrame().Mode == ShadowFrameInfo::Kept;
        }
        std::printf("  %d frames: full redraws %d, kept %d\n", n, full, kept);
        CHECK(full <= 25, "bulb redrew the whole cube %d times while only the camera moved", full);
    }
    std::printf("T13 quality levels: a higher level never gives the bulb a smaller face\n");
    {
        int prevFace = 0;
        for (int level : {512, 1024, 2048, 4096, 8192})
        {
            ShadowSystem b; b.Settings.Enabled = true; b.Settings.MaxSize = level; MockGpu gb; gb.Reset(level);
            Scene s; for (int i = 0; i < 10; ++i) s.Add(i, (i - 4.5f) * 1.4f, (i % 3) * 0.4f, ((i * 5) % 7 - 3) * 1.1f, 0.9f);
            std::vector<SRLight> bulb = {Bulb(1.f, 4.f, 0.5f, 60.f)}; auto cam = Cam(1280, 720, 0.f, 14.f);
            for (int k = 0; k < 3; ++k) Frame(b, gb, bulb, s, cam);
            const float fsz = b.Constants().CubeFace;
            std::printf("  level %5d: bulb face %4d, map %5d\n", level, (int)fsz, gb.size);
            CHECK((int)fsz >= prevFace, "a higher level must not give a smaller face (%d after %d)", (int)fsz, prevFace); prevFace = (int)fsz;
        }
    }
    std::printf("T14 bulb: a moving bulb does not reallocate the map every frame; no memory -> keeps the old map and stops trying; level change shrinks it\n");
    {
        ShadowSystem sys; sys.Settings.Enabled = true; sys.Settings.MaxSize = 4096; MockGpu g; g.Reset(4096); Scene s;
        for (int i = 0; i < 10; ++i) s.Add(i, (i - 5) * 1.5f, (i % 3) * 0.5f, ((i * 7) % 5 - 2) * 2.f, 1.f);
        int before = -1;
        for (int fr = 0; fr < 120; ++fr)
        {
            std::vector<SRLight> L = {Bulb(2.f * std::sin(fr * 0.05f), 4.f + 0.5f * std::sin(fr * 0.11f), 2.f * std::cos(fr * 0.05f), 60.f)};
            Frame(sys, g, L, s, Cam()); if (fr == 1) before = g.resizeCalls;
        }
        std::printf("  120 frames of a bulb circling: %d texture reallocations after the first frames\n", g.resizeCalls - before);
        CHECK(g.resizeCalls - before <= 2, "bulb reallocated the map %d times while it only moved a little", g.resizeCalls - before);

        ShadowSystem b2; b2.Settings.Enabled = true; b2.Settings.MaxSize = 8192; MockGpu g2; g2.Reset(1024); g2.resizeOk = false; std::vector<SRLight> L2 = {Bulb(0, 4, 0, 60.f)};
        for (int fr = 0; fr < 20; ++fr) Frame(b2, g2, L2, s, Cam());
        CHECK(b2.Constants().Active && g2.size == 1024, "bulb still draws with the map that exists (%d)", g2.size);
        CHECK(g2.resizeCalls <= 3, "bulb retried the allocation %d times", g2.resizeCalls);
        b2.Settings.MaxSize = 4096; b2.ApplySettings(g2); g2.resizeOk = true; const int calls = g2.resizeCalls;
        for (int fr = 0; fr < 5; ++fr) Frame(b2, g2, L2, s, Cam());
        CHECK(g2.size > 1024, "after a level change the bulb tries again (%d)", g2.size); CHECK(g2.resizeCalls > calls, "level change must retry");

        ShadowSystem c; c.Settings.Enabled = true; c.Settings.MaxSize = 8192; MockGpu g3; g3.Reset(2048);
        std::vector<SRLight> L3 = {Bulb(0, 4, 0, 60.f)}; Frame(c, g3, L3, s, Cam()); const int big = g3.size;
        c.Settings.MaxSize = 1024; c.ApplySettings(g3); CHECK(g3.size == 1024, "lower level frees the big bulb map at once (%d -> %d)", big, g3.size);
        const int calls3 = g3.resizeCalls; c.ApplySettings(g3); c.ApplySettings(g3); CHECK(g3.resizeCalls == calls3, "ApplySettings every frame must not touch the texture");
    }
    std::printf("T15 sun sharpness does not depend on what is in the scene\n");
    {
        for (int maxSize : {1024, 4096})
        {
            float texel[2][4] = {}, radius[2][4] = {}; int count[2] = {};
            for (int variant = 0; variant < 2; ++variant)
            {
                ShadowSystem a; a.Settings.Enabled = true; a.Settings.MaxSize = maxSize; MockGpu g; g.Reset(maxSize); Scene s;
                if (variant == 0) { s.Add(0, 0, 0, 0, 1.f); }
                else { for (int i = 0; i < 300; ++i) s.Add(i, rnd(-400, 400), rnd(-5, 40), rnd(-400, 400), rnd(0.5f, 6.f)); }
                std::vector<SRLight> L = {Sun(0.3f, 1.f, 0.2f)}; Frame(a, g, L, s, Cam());
                count[variant] = a.LastFrame().Cascades; for (int k = 0; k < count[variant]; ++k) { texel[variant][k] = a.Constants().CascInfo[k][0]; radius[variant][k] = a.Constants().CascInfo[k][2]; }
            }
            bool same = count[0] == count[1]; for (int k = 0; same && k < count[0]; ++k) same = texel[0][k] == texel[1][k] && radius[0][k] == radius[1][k];
            std::printf("  level %d: %d cascades, texel %.4f..%.4f (1 caster) vs %.4f..%.4f (300 casters spread over 800 units)\n", maxSize, count[0], texel[0][0], texel[0][count[0] - 1], texel[1][0], texel[1][count[1] - 1]);
            CHECK(same, "the cascades must not depend on the scene");
        }
    }
    std::printf("T16 max distance: nothing beyond it is a caster of any cascade, nothing near is lost\n");
    {
        ShadowSystem a; a.Settings.Enabled = true; a.Settings.MaxDistance = 50.f; MockGpu g; Scene s;
        s.Add(0, 0, 0, 0, 1.f); s.Add(1, 20, 0, 5, 1.f); s.Add(2, 300, 0, 0, 1.f); s.Add(3, 0, 0, -400, 2.f);
        std::vector<SRLight> L = {Sun(0.f, 1.f, 0.f)}; Frame(a, g, L, s, Cam());
        int drawn[4] = {0, 0, 0, 0}; // which caster ids reached some cascade: probe the mock depth (the id is what is painted)
        for (int v : g.depth) if (v >= 0 && v < 4) drawn[v] = 1;
        std::printf("  casters drawn: near %d, 20 away %d, 300 away %d, 400 away %d (max distance 50)\n", drawn[0], drawn[1], drawn[2], drawn[3]);
        CHECK(drawn[0] && drawn[1], "casters inside the max distance must be in the map"); CHECK(!drawn[2] && !drawn[3], "casters beyond the max distance (and not toward the sun of anything inside) must not be drawn");
        CHECK(std::fabs(a.Constants().Focus[3] - 50.f) < 1e-3f, "max distance reaches the shader");
        float last = a.Constants().CascInfo[a.LastFrame().Cascades - 1][2]; CHECK(std::fabs(last - 50.f) < 1e-2f, "the last cascade ends at the max distance (%.3f)", last);
        // a tall caster between the sun and the cascade is still a caster (its shadow falls inside): the sun is low in the sky, the caster stands 70 units away toward it
        ShadowSystem b; b.Settings.Enabled = true; b.Settings.MaxDistance = 50.f; MockGpu g2; Scene s2; s2.Add(7, 70.f, 0.f, 0.f, 6.f);
        std::vector<SRLight> low = {Sun(1.f, 0.f, 0.f)}; Frame(b, g2, low, s2, Cam());
        int any = 0; for (int v : g2.depth) if (v == 7) any = 1; CHECK(any, "a caster in the line between the sun and the area is kept however far it is");
    }
    std::printf("T17 the distance -> quality curve shapes the cascades\n");
    {
        auto run = [&](const std::function<float(float)>& qOfU, int& n, float* rad, float* tex)
        {
            ShadowSystem a; a.Settings.Enabled = true; a.Settings.MaxSize = 4096; a.Settings.MaxDistance = 200.f; for (int i = 0; i < ShadowSettings::kCurveSamples; ++i) a.Settings.Quality[i] = qOfU((float)i / (ShadowSettings::kCurveSamples - 1));
            MockGpu g; g.Reset(4096); Scene s; s.Add(0, 0, 0, 0, 1.f); std::vector<SRLight> L = {Sun(0.2f, 1.f, 0.1f)}; Frame(a, g, L, s, Cam());
            n = a.LastFrame().Cascades; for (int k = 0; k < n; ++k) { rad[k] = a.Constants().CascInfo[k][2]; tex[k] = a.Constants().CascInfo[k][0]; }
        };
        int nFlat, nSteep, nGentle; float rF[4], tF[4], rS[4], tS[4], rG[4], tG[4];
        run([](float) { return 1.f; }, nFlat, rF, tF);
        run([](float u) { float d = u * u; return std::max(0.02f, d < 0.02f ? 1.f : 0.02f / d); }, nSteep, rS, tS);
        run([](float u) { return 1.f - 0.75f * u; }, nGentle, rG, tG);
        std::printf("  flat: %d cascade(s); steep (1/distance): %d, radii %.1f %.1f %.1f %.1f, texels %.4f..%.4f; gentle: %d, radii %.1f %.1f %.1f %.1f, texels %.4f..%.4f\n", nFlat, nSteep, rS[0], rS[1], rS[2], rS[3], tS[0], tS[nSteep - 1], nGentle, rG[0], rG[1], rG[2], rG[3], tG[0], tG[nGentle - 1]);
        CHECK(nFlat == 1 && std::fabs(rF[0] - 200.f) < 1e-2f, "a flat curve needs one cascade over the whole distance");
        CHECK(nSteep >= 3, "a steep curve uses several cascades (%d)", nSteep);
        for (int k = 1; k < nSteep; ++k) CHECK(rS[k] > rS[k - 1] && tS[k] > tS[k - 1], "cascades grow with distance");
        CHECK(std::fabs(rS[nSteep - 1] - 200.f) < 1e-2f, "ends at the max distance");
        CHECK(tS[nSteep - 1] / tS[0] > 4.f, "steep: the far texels are much bigger than the near ones (%.1fx)", tS[nSteep - 1] / tS[0]);
        CHECK(tG[nGentle - 1] / tG[0] < tS[nSteep - 1] / tS[0], "gentle curve: less difference between near and far than the steep one");
        CHECK(tS[0] < tF[0], "steep: the nearest texel is sharper than one flat map over the same distance (%.4f vs %.4f)", tS[0], tF[0]);
    }
    std::printf("T18 camera: rotation changes nothing, small moves only redraw the nearest cascade, far cascades stay put\n");
    {
        ShadowSystem a; a.Settings.Enabled = true; a.Settings.MaxSize = 4096; MockGpu g; g.Reset(4096); Scene s;
        for (int i = 0; i < 20; ++i) s.Add(i, rnd(-30, 30), rnd(0, 3), rnd(-30, 30), 1.f);
        std::vector<SRLight> L = {Sun(0.3f, 1.f, 0.2f)}; auto cam = Cam(); Frame(a, g, L, s, cam); ShadowConstants k0 = a.Constants(); const int n = a.LastFrame().Cascades;
        auto cam2 = cam; cam2.ViewProj.m[0] *= 0.5f; cam2.Eye[0] = 99.f; Frame(a, g, L, s, cam2); // the view changes, the focus does not
        CHECK(a.LastFrame().Mode == ShadowFrameInfo::Kept, "rotating / zooming the camera must not redraw the shadow");
        int near0 = 0, far0 = 0; const int steps = 200;
        for (int i = 1; i <= steps; ++i)
        {
            auto c3 = cam; c3.Focus[0] = 0.01f * (float)i; // walk 2 units
            ShadowConstants before = a.Constants(); Frame(a, g, L, s, c3);
            if (std::memcmp(before.CascVP[0], a.Constants().CascVP[0], 64) != 0) ++near0;
            if (n > 1 && std::memcmp(before.CascVP[n - 1], a.Constants().CascVP[n - 1], 64) != 0) ++far0;
            CHECK(Same(g, a, L[0], s), "truth while walking");
        }
        std::printf("  walking 2 units in %d frames: nearest cascade moved %d times, farthest %d times (%d cascades, radii %.1f .. %.1f)\n", steps, near0, far0, n, k0.CascInfo[0][2], k0.CascInfo[n - 1][2]);
        CHECK(n < 2 || near0 > far0, "the nearest cascade steps more often than the farthest");
        CHECK(near0 < steps / 2, "the cascade steps, it does not follow every frame (%d of %d)", near0, steps);
    }
    std::printf("T19 min / max resolution: max is a cap on sharpness, min the floor of the far detail, a too small map coarsens everything evenly\n");
    {
        auto run = [&](int map, float dmax, float minRes, float maxRes, bool steep, int& n, float* rad, float* tex)
        {
            ShadowSystem a; a.Settings.Enabled = true; a.Settings.MaxSize = map; a.Settings.MaxDistance = dmax; a.Settings.MinResolution = minRes; a.Settings.MaxResolution = maxRes;
            for (int i = 0; i < ShadowSettings::kCurveSamples; ++i) { const float u = (float)i / (ShadowSettings::kCurveSamples - 1); a.Settings.Quality[i] = steep ? std::max(0.05f, 1.f - 0.95f * u) : 1.f; }
            MockGpu g; g.Reset(map); Scene s; s.Add(0, 0, 0, 0, 1.f); std::vector<SRLight> L = {Sun(0.2f, 1.f, 0.1f)}; Frame(a, g, L, s, Cam());
            n = a.LastFrame().Cascades; for (int k = 0; k < n; ++k) { rad[k] = a.Constants().CascInfo[k][2]; tex[k] = a.Constants().CascInfo[k][0]; }
        };
        int n1, n2, n3; float r1[4], t1[4], r2[4], t2[4], r3[4], t3[4];
        run(8192, 50.f, 2.f, 10.f, true, n1, r1, t1);   // plenty of map: the nearest texel must not be finer than 1 / 10
        run(512, 400.f, 2.f, 10.f, true, n2, r2, t2);   // far too small a map: coarser than wanted, and the shadow still reaches the max distance
        run(2048, 100.f, 1.f, 10.f, false, n3, r3, t3); // flat graph: every texel wants 10 / unit
        std::printf("  big map: %d cascades, near texel %.4f (cap 0.1), far %.4f; small map: %d, near %.4f, far %.4f; flat: %d, texel %.4f\n", n1, t1[0], t1[n1 - 1], n2, t2[0], t2[n2 - 1], n3, t3[0]);
        CHECK(t1[0] >= 0.1f * 0.97f, "max resolution caps the sharpness (%.4f)", t1[0]);
        CHECK(t1[0] < 0.1f * 1.4f, "...and the nearest texel is close to the cap when the map allows it (%.4f)", t1[0]);
        CHECK(std::fabs(r1[n1 - 1] - 50.f) < 1e-2f && std::fabs(r2[n2 - 1] - 400.f) < 1e-2f, "the last cascade ends at the max distance");
        CHECK(t2[0] > 0.1f * 1.5f, "a map too small for the graph gives coarser texels than the cap (%.4f)", t2[0]);
        CHECK(t1[n1 - 1] <= 1.f / 2.f * 1.4f, "the far texels are not coarser than the min resolution when the map allows (%.4f)", t1[n1 - 1]);
        CHECK(n3 >= 1 && t3[0] >= 0.1f * 0.97f, "flat graph at the cap (%.4f)", t3[0]);
    }
    std::printf("T20/T21 the point light has EXACTLY the sun's sharpness at its reference distance, for any graph (flat graphs at several heights, the real default graph, relative and absolute mode)\n");
    {
        auto scene = [&](Scene& s) { for (int i = 0; i < 10; ++i) s.Add(i, (i - 4.5f) * 11.2f, (i % 3) * 3.2f, ((i * 5) % 7 - 3) * 8.8f, 7.2f); };
        // quality shape: flat at h, or the default graph's shape (1, 0.7 @ 0.1, 0.3 @ 0.4, 0)
        auto fill = [&](ShadowSystem& a, float h)
        {
            for (int i = 0; i < ShadowSettings::kCurveSamples; ++i)
            {
                const float u = (float)i / (ShadowSettings::kCurveSamples - 1), d = u * u;
                float q = h;
                if (h < 0.f) q = d < .1f ? 1.f - 3.f * d : d < .4f ? .7f - (d - .1f) * (.4f / .3f) : std::max(.05f, .3f - (d - .4f) * .5f);
                a.Settings.Quality[i] = q;
            }
        };
        int   faces[6]; int fi = 0;
        float worst = 0.f;
        for (float minRes : {0.f, 1.f}) for (float h : {1.f, 0.6f, 0.3f, -1.f})
        {
            const float maxRes = minRes > 0.f ? 9.f : 0.f; // absolute mode: a feasible range; relative mode: only the shape counts
            // the bulb
            ShadowSystem b; b.Settings.Enabled = true; b.Settings.MaxSize = 2048; b.Settings.MaxDistance = 100.f; b.Settings.MinResolution = minRes > 0.f ? 0.15f : 1.f; b.Settings.MaxResolution = maxRes; fill(b, h);
            MockGpu gb; gb.Reset(2048); Scene sb; scene(sb); std::vector<SRLight> bulb = {Bulb(8.f, 32.f, 4.f, 480.f)}; auto cam = Cam(1280, 720, 0.f, 14.f);
            for (int k = 0; k < 3; ++k) Frame(b, gb, bulb, sb, cam);
            const float fs = b.Constants().CubeFace;
            const float dc = std::sqrt((b.centre_[0] - 8.f) * (b.centre_[0] - 8.f) + (b.centre_[1] - 32.f) * (b.centre_[1] - 32.f) + (b.centre_[2] - 4.f) * (b.centre_[2] - 4.f));
            const float dRef = std::min(std::clamp(dc, 0.5f * b.R_, b.R_), 480.f);
            const float bulbTexel = 2.f * (1.f + 6.f / fs) * dRef / fs; // world size of a texel at dRef, as the shader computes it
            // the sun, same settings: the texel of the cascade that covers dRef
            ShadowSystem a; a.Settings.Enabled = true; a.Settings.MaxSize = 2048; a.Settings.MaxDistance = 100.f; a.Settings.MinResolution = b.Settings.MinResolution; a.Settings.MaxResolution = maxRes; fill(a, h);
            MockGpu ga; ga.Reset(2048); Scene sa; scene(sa); std::vector<SRLight> sun = {Sun(0.2f, 1.f, 0.1f)}; Frame(a, ga, sun, sa, Cam());
            const int n = a.LastFrame().Cascades; int k = 0; while (k < n - 1 && dRef > a.Constants().CascInfo[k][2]) ++k;
            const float sunTexel = a.Constants().CascInfo[k][0];
            const float err = std::fabs(bulbTexel / sunTexel - 1.f); worst = std::max(worst, err);
            if (fi < 6) faces[fi++] = (int)fs;
            std::printf("  %s h %5.2f: dRef %.2f, sun texel %.4f (cascade %d of %d), bulb texel %.4f (face %d)  off by %.2f%%\n", minRes > 0.f ? "absolute" : "relative", h, dRef, sunTexel, k, n, bulbTexel, (int)fs, 100.f * err);
            CHECK(err < 0.02f, "bulb texel %.4f vs sun texel %.4f at the reference distance", bulbTexel, sunTexel);
        }
        std::printf("  worst difference %.2f%%\n", 100.f * worst);
    }
    std::printf("T22 dragging the graph moves the bulb's face at once, and a still graph does not redraw the cube\n");
    {
        ShadowSystem b; b.Settings.Enabled = true; b.Settings.MaxSize = 2048; b.Settings.MaxDistance = 100.f; b.Settings.MinResolution = 0.15f; b.Settings.MaxResolution = 9.f; MockGpu gb; gb.Reset(2048);
        Scene s; for (int i = 0; i < 10; ++i) s.Add(i, (i - 4.5f) * 11.2f, (i % 3) * 3.2f, ((i * 5) % 7 - 3) * 8.8f, 7.2f);
        std::vector<SRLight> bulb = {Bulb(8.f, 32.f, 4.f, 480.f)}; auto cam = Cam(1280, 720, 0.f, 14.f);
        int last = 1 << 30, first = 0; bool ok = true;
        for (float h : {1.f, 0.85f, 0.7f, 0.55f, 0.4f, 0.25f})
        {
            for (int i = 0; i < ShadowSettings::kCurveSamples; ++i) b.Settings.Quality[i] = h;
            for (int k = 0; k < 2; ++k) Frame(b, gb, bulb, s, cam);
            const int f = (int)b.Constants().CubeFace; if (f >= last) ok = false; if (!first) first = f; last = f;
        }
        CHECK(ok && last * 3 <= first, "every step down makes the face smaller (%d -> %d)", first, last);
    }
    std::printf(g_fail ? "\n%d FAILED\n" : "\nall tests passed\n", g_fail);
    return g_fail ? 1 : 0;
}
