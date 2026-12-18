// Real 3D for Custom Elements (contract output "geometry"). Include this instead of element.h when an element sends triangles and lights.
//
// An element is a function  void build(World&, const Req&)  and a main() that calls el::runWorld(argc, argv, build).
//   - build() fills a World with mesh parts and lights. Everything is a function of Req::time (stateless, so scrubbing and export always agree).
//   - The editor draws those meshes itself in the 3D scene: lit, depth tested, shadowed, visible from the Scene Viewer's free camera.
//   - The same World is also rasterized into the BGRA picture every worker must send. That picture is the fallback (card thumbnail, 2D mode, an editor
//     without geometry support): a flat front view, not a stand in for the real thing.
//
// Space: canvas heights (1 = the canvas height), origin at the clip's centre, +X right, +Y up, +Z toward the viewer.
// Part ids are stable between frames. A part with the same vertex count, triangles and colour is updated in place on the GPU (cheap): keep the TOPOLOGY of a part
// fixed and only move its vertices; hide a piece by collapsing it to a point, not by removing it. A part that is no longer sent is freed.
//
// Wire format (see PlaybackPipeline/VideoAndImageDecoding/CustomWorldReader.cs):
//   response header flags bit 2 (value 4) = a world section follows the picture:  u32 byteLength, then the section.
//   section: "SPWD" u32 version u32 blockCount, then blocks { char[4] type, u32 byteLength, payload }.  MESH and LITE are defined; a reader skips unknown types.
#pragma once
#include "element.h"
#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <limits>
#include <utility>
#include <vector>

namespace el {

// ------------------------------------------------------------------------------------------------ vectors
struct V3 { float x = 0, y = 0, z = 0; };
inline V3 operator+(V3 a, V3 b) { return {a.x + b.x, a.y + b.y, a.z + b.z}; }
inline V3 operator-(V3 a, V3 b) { return {a.x - b.x, a.y - b.y, a.z - b.z}; }
inline V3 operator*(V3 a, float s) { return {a.x * s, a.y * s, a.z * s}; }
inline V3 operator*(float s, V3 a) { return a * s; }
inline float dot(V3 a, V3 b) { return a.x * b.x + a.y * b.y + a.z * b.z; }
inline V3 cross(V3 a, V3 b) { return {a.y * b.z - a.z * b.y, a.z * b.x - a.x * b.z, a.x * b.y - a.y * b.x}; }
inline float len(V3 a) { return std::sqrt(dot(a, a)); }
inline V3 norm(V3 a) { float l = len(a); return l > 1e-12f ? a * (1.f / l) : V3{0, 1, 0}; }
inline V3 lerp3(V3 a, V3 b, float t) { return a + (b - a) * t; }
inline float smooth01(float x) { x = clamp01(x); return x * x * (3.f - 2.f * x); }
inline float smoothstepf(float a, float b, float x) { return smooth01((x - a) / (b - a)); }

// Rotation of p about the unit axis by ang radians (Rodrigues).
inline V3 rotate(V3 p, V3 axis, float ang) {
    float c = std::cos(ang), s = std::sin(ang);
    return p * c + cross(axis, p) * s + axis * (dot(axis, p) * (1.f - c));
}

// A random unit vector from three hash inputs (uniform on the sphere).
inline V3 randomDir(uint32_t a, uint32_t b = 0, uint32_t c = 0) {
    float z = rnd(a, b, c * 2 + 0) * 2.f - 1.f, t = rnd(a, b, c * 2 + 1) * 2.f * kPi, r = std::sqrt(std::max(0.f, 1.f - z * z));
    return {r * std::cos(t), z, r * std::sin(t)};
}

// ------------------------------------------------------------------------------------------------ meshes
enum : uint32_t { kUnlit = 1, kSeeThrough = 2, kDoubleSided = 4 };

// Triangles with 8 floats per vertex: position, normal, uv. Front faces are counter clockwise seen from outside.
struct Mesh {
    std::vector<float> v;
    std::vector<uint32_t> i;

    uint32_t vertexCount() const { return (uint32_t)(v.size() / 8); }
    V3 pos(uint32_t k) const { return {v[k * 8], v[k * 8 + 1], v[k * 8 + 2]}; }
    V3 nrm(uint32_t k) const { return {v[k * 8 + 3], v[k * 8 + 4], v[k * 8 + 5]}; }

    uint32_t add(V3 p, V3 n, float u = 0, float w = 0) {
        uint32_t k = vertexCount();
        v.insert(v.end(), {p.x, p.y, p.z, n.x, n.y, n.z, u, w});
        return k;
    }
    void tri(uint32_t a, uint32_t b, uint32_t c) { i.insert(i.end(), {a, b, c}); }
    // A triangle wound so that its face looks the way the vertex normals point (fixes the winding of generated surfaces).
    void triOriented(uint32_t a, uint32_t b, uint32_t c) {
        V3 g = cross(pos(b) - pos(a), pos(c) - pos(a));
        if (dot(g, nrm(a) + nrm(b) + nrm(c)) < 0.f) std::swap(b, c);
        tri(a, b, c);
    }
    void append(const Mesh& o) {
        uint32_t base = vertexCount();
        v.insert(v.end(), o.v.begin(), o.v.end());
        for (uint32_t k : o.i) i.push_back(k + base);
    }
};

// A parametric surface p(u, v), u and v in 0..1, with outward normals from the derivatives (cross(dp/du, dp/dv); flip = false means that points outward
// when u runs around and v runs from the top pole to the bottom pole). Poles (where a derivative vanishes) take the normal of a point just next to them.
template <class F>
Mesh surface(int nu, int nv, F f, bool flip = false) {
    Mesh m;
    auto normalAt = [&](float u, float v) {
        auto n_at = [&](float uu, float vv) {
            const float h = 1e-3f;
            float u0 = std::max(0.f, uu - h), u1 = std::min(1.f, uu + h), v0 = std::max(0.f, vv - h), v1 = std::min(1.f, vv + h);
            return cross(f(u1, vv) - f(u0, vv), f(uu, v1) - f(uu, v0));
        };
        V3 n = n_at(u, v);
        if (len(n) < 1e-12f) n = n_at(u, v < 0.5f ? v + 0.02f : v - 0.02f);
        n = norm(n);
        return flip ? n * -1.f : n;
    };
    for (int j = 0; j <= nv; ++j)
        for (int k = 0; k <= nu; ++k) {
            float u = (float)k / nu, v = (float)j / nv;
            m.add(f(u, v), normalAt(u, v), u, v);
        }
    for (int j = 0; j < nv; ++j)
        for (int k = 0; k < nu; ++k) {
            uint32_t a = (uint32_t)(j * (nu + 1) + k), b = a + 1, c = a + (uint32_t)(nu + 1), d = c + 1;
            m.triOriented(a, b, d);
            m.triOriented(a, d, c);
        }
    return m;
}

// A unit sphere. Level 1 (the default) is an icosahedron cut once: 42 vertices, 80 triangles. Level 0 is the plain icosahedron: 12 vertices, 20 triangles, for
// things there are thousands of (droplets, sparks). Positions are the normals.
inline Mesh makeUnitSphere(int level) {
    {
        Mesh m;
        const float t = (1.f + std::sqrt(5.f)) / 2.f;
        V3 base[12] = {{-1, t, 0}, {1, t, 0}, {-1, -t, 0}, {1, -t, 0}, {0, -1, t}, {0, 1, t}, {0, -1, -t}, {0, 1, -t}, {t, 0, -1}, {t, 0, 1}, {-t, 0, -1}, {-t, 0, 1}};
        for (V3 p : base) { V3 n = norm(p); m.add(n, n); }
        uint32_t faces[20][3] = {{0, 11, 5}, {0, 5, 1}, {0, 1, 7}, {0, 7, 10}, {0, 10, 11}, {1, 5, 9}, {5, 11, 4}, {11, 10, 2}, {10, 7, 6}, {7, 1, 8},
                                 {3, 9, 4}, {3, 4, 2}, {3, 2, 6}, {3, 6, 8}, {3, 8, 9}, {4, 9, 5}, {2, 4, 11}, {6, 2, 10}, {8, 6, 7}, {9, 8, 1}};
        std::vector<std::pair<uint64_t, uint32_t>> cache;
        auto mid = [&](uint32_t a, uint32_t b) {
            uint64_t key = ((uint64_t)std::min(a, b) << 32) | std::max(a, b);
            for (auto& e : cache) if (e.first == key) return e.second;
            V3 n = norm((m.pos(a) + m.pos(b)) * 0.5f);
            uint32_t k = m.add(n, n);
            cache.push_back({key, k});
            return k;
        };
        for (auto& f : faces) {
            uint32_t a = f[0], b = f[1], c = f[2];
            if (level <= 0) { m.triOriented(a, b, c); continue; }
            uint32_t ab = mid(a, b), bc = mid(b, c), ca = mid(c, a);
            m.triOriented(a, ab, ca); m.triOriented(b, bc, ab); m.triOriented(c, ca, bc); m.triOriented(ab, bc, ca);
        }
        return m;
    }
}

inline const Mesh& unitSphere(int level = 1) {
    static const Mesh s0 = makeUnitSphere(0), s1 = makeUnitSphere(1);
    return level <= 0 ? s0 : s1;
}

// Adds a sphere. A radius of 0 collapses it to a point (the way to hide a piece without changing the part's topology).
inline void addSphere(Mesh& m, V3 centre, float radius, int level = 1) {
    const Mesh& s = unitSphere(level);
    uint32_t base = m.vertexCount();
    for (uint32_t k = 0; k < s.vertexCount(); ++k) m.add(centre + s.pos(k) * radius, s.nrm(k));
    for (uint32_t k : s.i) m.i.push_back(k + base);
}

// ------------------------------------------------------------------------------------------------ the world of one frame
struct World {
    struct Part { uint32_t id; Mesh mesh; float r, g, b, a, opacity; uint32_t flags; };
    struct Light { uint32_t type; V3 vec; Col color; float intensity, range; uint32_t cast; };
    std::vector<Part> parts;
    std::vector<Light> lights;

    // One mesh part. opacity < 1 needs kSeeThrough (water, glass); it is drawn after the solid parts.
    void mesh(uint32_t id, Mesh m, Col c, float opacity = 1.f, uint32_t flags = 0) {
        if (m.i.empty() || m.v.empty()) return;
        parts.push_back({id, std::move(m), c.r, c.g, c.b, 1.f, opacity, flags});
    }
    // A sun: dirTowardLight is the direction toward the light.
    void sun(V3 dirTowardLight, Col c, float intensity, bool castShadow = true) { lights.push_back({0, norm(dirTowardLight), c, intensity, 0.f, castShadow ? 1u : 0u}); }
    // A bulb at p (world space of the clip), fading to nothing at range.
    void bulb(V3 p, Col c, float intensity, float range, bool castShadow = false) { lights.push_back({1, p, c, intensity, range, castShadow ? 1u : 0u}); }

    void serialize(std::vector<uint8_t>& out) const {
        out.clear();
        auto u32 = [&](uint32_t x) { uint8_t b[4]; std::memcpy(b, &x, 4); out.insert(out.end(), b, b + 4); };
        auto f32 = [&](float x) { uint8_t b[4]; std::memcpy(b, &x, 4); out.insert(out.end(), b, b + 4); };
        out.insert(out.end(), {'S', 'P', 'W', 'D'});
        u32(1);
        u32((uint32_t)parts.size() + (lights.empty() ? 0u : 1u));
        for (const Part& p : parts) {
            out.insert(out.end(), {'M', 'E', 'S', 'H'});
            u32(36u + p.mesh.vertexCount() * 32u + (uint32_t)p.mesh.i.size() * 4u);
            u32(p.id); u32(p.mesh.vertexCount()); u32((uint32_t)p.mesh.i.size());
            f32(p.r); f32(p.g); f32(p.b); f32(p.a); f32(p.opacity); u32(p.flags);
            for (float x : p.mesh.v) f32(x);
            for (uint32_t k : p.mesh.i) u32(k);
        }
        if (!lights.empty()) {
            out.insert(out.end(), {'L', 'I', 'T', 'E'});
            u32(4u + (uint32_t)lights.size() * 40u);
            u32((uint32_t)lights.size());
            for (const Light& l : lights) {
                u32(l.type); f32(l.vec.x); f32(l.vec.y); f32(l.vec.z); f32(l.color.r); f32(l.color.g); f32(l.color.b); f32(l.intensity); f32(l.range); u32(l.cast);
            }
        }
    }
};

// ------------------------------------------------------------------------------------------------ the flat fallback picture
// A small software rasterizer: a front view with a mild perspective, one key light, solid parts with a depth buffer, then see-through parts far to near.
// It is a picture of the world, good enough for a thumbnail and for 2D mode. It has no shadows and no anti aliasing.
inline void rasterize(Canvas& c, const World& w) {
    const float camZ = 3.0f, H = (float)c.h, W = (float)c.w;
    std::vector<float> zbuf((size_t)c.w * c.h, -1e9f);
    const V3 keyDir = norm({-0.45f, 0.65f, 0.62f});

    struct Item { float depth; const World::Part* part; uint32_t t; };
    std::vector<Item> glass;

    auto project = [&](V3 p, float& X, float& Y) { float s = camZ / std::max(0.05f, camZ - p.z); X = W * 0.5f + p.x * s * H; Y = H * 0.5f - p.y * s * H; };

    auto drawTri = [&](const World::Part& part, uint32_t t, bool seeThrough) {
        const Mesh& m = part.mesh;
        uint32_t ia = m.i[t * 3], ib = m.i[t * 3 + 1], ic = m.i[t * 3 + 2];
        V3 pa = m.pos(ia), pb = m.pos(ib), pc = m.pos(ic);
        if (!(part.flags & kDoubleSided)) {                       // the renderer culls back faces: so does the picture
            V3 g = cross(pb - pa, pc - pa), toCam = V3{0, 0, camZ} - pa;
            if (dot(g, toCam) <= 0.f) return;
        }
        float ax, ay, bx, by, cx, cy;
        project(pa, ax, ay); project(pb, bx, by); project(pc, cx, cy);
        float area = (bx - ax) * (cy - ay) - (by - ay) * (cx - ax);
        if (std::fabs(area) < 1e-9f) return;
        int x0 = std::max(0, (int)std::floor(std::min({ax, bx, cx}))), x1 = std::min(c.w - 1, (int)std::ceil(std::max({ax, bx, cx})));
        int y0 = std::max(0, (int)std::floor(std::min({ay, by, cy}))), y1 = std::min(c.h - 1, (int)std::ceil(std::max({ay, by, cy})));
        V3 na = m.nrm(ia), nb = m.nrm(ib), nc = m.nrm(ic);
        Col base{part.r, part.g, part.b};
        for (int y = y0; y <= y1; ++y)
            for (int x = x0; x <= x1; ++x) {
                float px = x + 0.5f, py = y + 0.5f;
                float w0 = ((bx - px) * (cy - py) - (by - py) * (cx - px)) / area;
                float w1 = ((cx - px) * (ay - py) - (cy - py) * (ax - px)) / area;
                float w2 = 1.f - w0 - w1;
                if (w0 < -1e-4f || w1 < -1e-4f || w2 < -1e-4f) continue;
                float z = w0 * pa.z + w1 * pb.z + w2 * pc.z;
                size_t zi = (size_t)y * c.w + x;
                if (z <= zbuf[zi]) continue;                       // not in front of what is already there (solids), or behind a solid (glass)
                V3 n = norm(na * w0 + nb * w1 + nc * w2);
                if (n.z < 0.f) n = n * -1.f;                       // lit from the side the viewer sees
                float diff = std::max(0.f, dot(n, keyDir));
                float spec = std::pow(std::max(0.f, dot(norm(keyDir + V3{0, 0, 1}), n)), 48.f) * 0.35f;
                Col col{base.r * (0.30f + 0.70f * diff) + spec, base.g * (0.30f + 0.70f * diff) + spec, base.b * (0.30f + 0.70f * diff) + spec};
                if (!seeThrough) { zbuf[zi] = z; c.blend(x, y, col, 1.f, false); }
                else {
                    float rim = 1.f - std::fabs(n.z);
                    c.blend(x, y, col, clamp01(part.opacity * (0.75f + 0.9f * rim)), false);
                }
            }
    };

    for (const World::Part& part : w.parts) {
        bool seeThrough = (part.flags & kSeeThrough) && part.opacity < 0.999f;
        uint32_t tris = (uint32_t)part.mesh.i.size() / 3;
        if (!seeThrough) { for (uint32_t t = 0; t < tris; ++t) drawTri(part, t, false); continue; }
        for (uint32_t t = 0; t < tris; ++t) {
            const Mesh& m = part.mesh;
            float d = (m.pos(m.i[t * 3]).z + m.pos(m.i[t * 3 + 1]).z + m.pos(m.i[t * 3 + 2]).z) / 3.f;
            glass.push_back({d, &part, t});
        }
    }
    std::sort(glass.begin(), glass.end(), [](const Item& a, const Item& b) { return a.depth < b.depth; });   // far (small z) first
    for (const Item& it : glass) drawTri(*it.part, it.t, true);
}

// ------------------------------------------------------------------------------------------------ the worker
using WorldFn = void (*)(World&, const Req&);
inline WorldFn& worldFn() { static WorldFn f = nullptr; return f; }

inline void worldPicture(Canvas& c, const Req& r) {
    World w;
    worldFn()(w, r);
    rasterize(c, w);
}

// Checks a world without the editor:  worker --stats <seconds>   prints every part's size and bounds and flags what the renderer would choke on.
inline int worldStats(int argc, char** argv) {
    Req r;
    r.time = argc > 2 ? std::atof(argv[2]) : 1.0;
    World w;
    worldFn()(w, r);
    int bad = 0;
    for (const World::Part& p : w.parts) {
        uint32_t vc = p.mesh.vertexCount(), nan = 0, wrongWinding = 0, degenerate = 0, maxIdx = 0;
        V3 lo{1e9f, 1e9f, 1e9f}, hi{-1e9f, -1e9f, -1e9f};
        for (uint32_t k = 0; k < vc; ++k) {
            for (int a = 0; a < 8; ++a) if (!std::isfinite(p.mesh.v[k * 8 + a])) ++nan;
            V3 q = p.mesh.pos(k);
            lo = {std::min(lo.x, q.x), std::min(lo.y, q.y), std::min(lo.z, q.z)};
            hi = {std::max(hi.x, q.x), std::max(hi.y, q.y), std::max(hi.z, q.z)};
        }
        for (uint32_t k : p.mesh.i) maxIdx = std::max(maxIdx, k);
        for (size_t t = 0; t + 2 < p.mesh.i.size(); t += 3) {
            V3 g = cross(p.mesh.pos(p.mesh.i[t + 1]) - p.mesh.pos(p.mesh.i[t]), p.mesh.pos(p.mesh.i[t + 2]) - p.mesh.pos(p.mesh.i[t]));
            if (len(g) < 1e-14f) { ++degenerate; continue; }
            if (dot(g, p.mesh.nrm(p.mesh.i[t]) + p.mesh.nrm(p.mesh.i[t + 1]) + p.mesh.nrm(p.mesh.i[t + 2])) < 0.f) ++wrongWinding;
        }
        bool ok = nan == 0 && p.mesh.i.size() % 3 == 0 && maxIdx < vc;
        if (!ok) ++bad;
        std::printf("part %3u  %6u verts %6zu tris  bounds (%.3f %.3f %.3f)..(%.3f %.3f %.3f)  opacity %.2f flags %u  nan %u degenerate %u wrong-winding %u %s\n",
                    p.id, vc, p.mesh.i.size() / 3, lo.x, lo.y, lo.z, hi.x, hi.y, hi.z, p.opacity, p.flags, nan, degenerate, wrongWinding, ok ? "" : "  <-- INVALID");
    }
    for (const World::Light& l : w.lights)
        std::printf("light %s  (%.3f %.3f %.3f)  intensity %.2f range %.2f\n", l.type ? "bulb" : "sun ", l.vec.x, l.vec.y, l.vec.z, l.intensity, l.range);
    std::vector<uint8_t> section;
    w.serialize(section);
    std::printf("t=%.2f: %zu parts, %zu lights, world section %zu bytes\n", r.time, w.parts.size(), w.lights.size(), section.size());
    return bad ? 1 : 0;
}

// The worker loop for a world element: like el::run, and when the editor's request says "world": true the response also carries the world section.
inline int runWorld(int argc, char** argv, WorldFn fn) {
    worldFn() = fn;
    if (argc > 1 && std::strcmp(argv[1], "--test") == 0) return selfTest(argc, argv, worldPicture);
    if (argc > 1 && std::strcmp(argv[1], "--stats") == 0) return worldStats(argc, argv);
    Canvas canvas;
    std::vector<uint8_t> bgra, section;
    std::string line;
    char buf[65536];
    while (std::fgets(buf, sizeof buf, stdin) != nullptr) {
        line.assign(buf);
        while (!line.empty() && line.back() != '\n' && std::fgets(buf, sizeof buf, stdin)) line += buf;
        if (line.find('{') == std::string::npos) continue;
        try {
            Req r = parseRequest(line);
            const JVal* wantsWorld = r.root.get("world");
            const JVal* wantsPicture = r.root.get("picture");
            // "picture": false = the editor draws the real 3D content and never shows the flat picture, so skip the (expensive) CPU drawing and send a tiny transparent one
            bool geometryOnly = wantsWorld && wantsWorld->boolean(false) && wantsPicture && !wantsPicture->boolean(true);
            int picW = r.width, picH = r.height;
            World w;
            fn(w, r);
            if (geometryOnly) {
                picW = 16; picH = 16;
                bgra.assign((size_t)picW * picH * 4, 0);
            } else {
                canvas.init(r.width, r.height);
                rasterize(canvas, w);
                canvas.toBGRA(bgra);
            }
            if (wantsWorld && wantsWorld->boolean(false)) {
                w.serialize(section);
                uint32_t sectionLen = (uint32_t)section.size();
                uint8_t header[16] = {'S', 'P', 'C', 'F'};
                uint32_t wd = (uint32_t)picW, ht = (uint32_t)picH, flags = 1u | 4u;
                std::memcpy(header + 4, &wd, 4);
                std::memcpy(header + 8, &ht, 4);
                std::memcpy(header + 12, &flags, 4);
                std::fwrite(header, 1, 16, stdout);
                std::fwrite(bgra.data(), 1, bgra.size(), stdout);
                std::fwrite(&sectionLen, 1, 4, stdout);
                std::fwrite(section.data(), 1, section.size(), stdout);
                std::fflush(stdout);
            } else {
                writeFrame((uint32_t)r.width, (uint32_t)r.height, 1u, bgra.data(), bgra.size());
            }
        } catch (const std::exception& e) {
            std::string msg = e.what();
            writeFrame((uint32_t)msg.size(), 1u, 2u, msg.data(), msg.size());
        }
    }
    return 0;
}

} // namespace el
