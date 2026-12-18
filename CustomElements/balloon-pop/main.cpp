// Balloon Pop: a water balloon that bursts. Real 3D (contract output "geometry"): the editor draws these meshes itself, so you can orbit it in the Scene Viewer.
//
//   before the pop   a translucent latex balloon with water inside and a knot, bobbing; it swells and trembles in the last half second
//   the pop          the shell splits into curling, shrinking latex shards that fly out; a short light flash
//   the water        keeps the balloon's shape for a moment, stretching, then breaks into droplets that fall with gravity
//   the floor        (optional) droplets splash and a puddle grows
//
// Everything is a function of the request time (no state), so scrubbing and export agree. The water is a droplet system, not a fluid simulation, and has no refraction.
#include "../common/world.h"

using namespace el;

namespace {

constexpr float kFloorY = -0.40f;     // canvas heights; the canvas spans -0.5..0.5
constexpr uint32_t kIdShell = 1, kIdKnot = 2, kIdBody = 3, kIdShards = 4, kIdDrops = 5, kIdPuddle = 6, kIdFloor = 7;
constexpr float kLatexOpacity = 0.60f, kWaterOpacity = 0.72f;
constexpr float kHold = 0.16f;        // seconds the water keeps the balloon's shape after the pop
constexpr int kShards = 24;
const Col kWater{0.28f, 0.58f, 0.95f};

struct Cfg {
    float popT, size, water, gravity, g, r;
    Col color;
    uint32_t seed;
    bool floorOn;
};

Cfg readCfg(const Req& rq) {
    Cfg c;
    c.popT = clampf(rq.num("bpPop", 1.6f), 0.2f, 20.f);
    c.size = clampf(rq.num("bpSize", 1.f), 0.3f, 3.f);
    c.water = clamp01(rq.num("bpWater", 0.8f));
    c.gravity = clampf(rq.num("bpGravity", 1.f), 0.f, 5.f);
    c.g = 2.4f * c.gravity;           // canvas heights per second squared
    c.r = 0.20f * c.size;             // the balloon's radius
    c.color = rq.col("bpColor", {0.92f, 0.18f, 0.24f});
    c.seed = (uint32_t)std::max(1.f, rq.num("bpSeed", 7.f));
    c.floorOn = rq.num("bpFloor", 1.f) > 0.5f;
    return c;
}

// ---------------------------------------------------------------------------------------------- free fall
struct Fall {
    V3 p0, v0;
    float g;
    V3 at(float t) const { return {p0.x + v0.x * t, p0.y + v0.y * t - 0.5f * g * t * t, p0.z + v0.z * t}; }
    // When the point first comes down to height yStop (0 if it starts there or below; 1e9 if it never does).
    float hitTime(float yStop) const {
        if (p0.y <= yStop) return 0.f;
        if (g < 1e-4f) return v0.y < -1e-6f ? (yStop - p0.y) / v0.y : 1e9f;
        return (v0.y + std::sqrt(v0.y * v0.y + 2.f * g * (p0.y - yStop))) / g;
    }
};

// ---------------------------------------------------------------------------------------------- the balloon's pose
struct Pose { V3 c; float sway, scale, wob, phase; };

// Frozen at the pop: the pose the shell had in the instant it burst.
Pose poseAt(const Cfg& cf, float t) {
    float te = std::min(t, cf.popT);
    float swell = smoothstepf(cf.popT - 0.5f, cf.popT, te);
    Pose p;
    p.c = {0.012f * std::sin(2.f * kPi * 0.45f * te), 0.10f + 0.014f * std::sin(2.f * kPi * 0.7f * te + 1.f), 0.f};
    p.sway = 0.06f * std::sin(2.f * kPi * 0.55f * te);
    p.scale = (1.f + 0.012f * std::sin(2.f * kPi * 2.6f * te)) * (1.f + 0.10f * swell);
    p.wob = 0.006f + 0.016f * swell;
    p.phase = te * (6.f + 40.f * swell);
    return p;
}

V3 place(V3 local, const Pose& po) { return po.c + rotate(local * po.scale, {0, 0, 1}, po.sway); }

// A point of the balloon's egg shape: wide at the top, tapering to the neck. rx / ry are its radii, yOff moves the whole shape up or down inside the balloon.
V3 eggPoint(float u, float v, float rx, float ry, float yOff, const Pose& po) {
    float th = v * kPi, ph = u * 2.f * kPi;
    float w = 1.f - 0.5f * smoothstepf(0.6f * kPi, kPi, th);
    float tremble = 1.f + po.wob * std::sin(th) * std::sin(2.f * ph + 3.f * th + po.phase);
    V3 local{std::sin(th) * std::cos(ph) * rx * w * tremble, std::cos(th) * ry * tremble + yOff, std::sin(th) * std::sin(ph) * rx * w * tremble};
    return place(local, po);
}

float waterFactor(const Cfg& cf) { return lerpf(0.55f, 0.92f, cf.water); }

Mesh shellMesh(const Cfg& cf, const Pose& po) {
    return surface(48, 32, [&](float u, float v) { return eggPoint(u, v, cf.r, cf.r * 1.12f, 0.f, po); });
}

// The water body: the same egg, smaller, resting in the bottom of the balloon. less water = a smaller body lower down.
V3 waterLocalOffset(const Cfg& cf) { return {0, -(cf.r * 1.12f) * (1.f - waterFactor(cf)) * 0.85f, 0}; }

Mesh waterBodyMesh(const Cfg& cf, const Pose& po, float tp) {
    float fw = waterFactor(cf);
    float yOff = waterLocalOffset(cf).y;
    V3 centre = place({0, yOff, 0}, po);
    float stretchXZ = 1.f, stretchY = 1.f;
    V3 drop{};
    if (tp > 0.f) {                    // after the pop: the body falls, spreads and thins
        float k = tp;
        stretchXZ = 1.f + 1.8f * k;
        stretchY = std::max(0.3f, 1.f - 0.5f * k);
        drop = {0, -0.5f * cf.g * tp * tp, 0};
    }
    return surface(40, 28, [&](float u, float v) {
        V3 p = eggPoint(u, v, cf.r * fw, cf.r * 1.12f * fw, yOff, po);
        V3 q = p - centre;
        return centre + V3{q.x * stretchXZ, q.y * stretchY, q.z * stretchXZ} + drop;
    });
}

// The knot: a small ellipsoid at the neck.
Mesh knotMesh(const Cfg& cf, const Pose& po) {
    float rx = cf.r * 0.11f, ry = cf.r * 0.09f;
    V3 local{0, -cf.r * 1.12f - cf.r * 0.07f, 0};
    return surface(16, 10, [&](float u, float v) {
        float th = v * kPi, ph = u * 2.f * kPi;
        return place(local + V3{std::sin(th) * std::cos(ph) * rx, std::cos(th) * ry, std::sin(th) * std::sin(ph) * rx}, po);
    });
}

// ---------------------------------------------------------------------------------------------- the shell breaks
struct Shards {
    Mesh mesh;                          // every triangle on its own vertices, at the pose of the pop
    std::vector<uint32_t> shardOf;      // per vertex
    V3 c0[kShards], v0[kShards], axis[kShards];
    float omega[kShards];
    V3 centre;
};

Shards makeShards(const Cfg& cf, const Pose& popPose) {
    Shards s;
    Mesh grid = shellMesh(cf, popPose);
    s.centre = popPose.c;
    V3 seeds[kShards];
    for (int k = 0; k < kShards; ++k) {                      // roughly even directions on the sphere, shaken by the seed
        float y = 1.f - 2.f * (k + 0.5f) / kShards, rr = std::sqrt(std::max(0.f, 1.f - y * y));
        float a = k * 2.39996f + rnd(cf.seed, (uint32_t)k, 11) * 0.6f;
        seeds[k] = norm({std::cos(a) * rr, y + (rnd(cf.seed, (uint32_t)k, 12) - 0.5f) * 0.15f, std::sin(a) * rr});
    }
    V3 sum[kShards] = {};
    int count[kShards] = {};
    for (size_t t = 0; t + 2 < grid.i.size(); t += 3) {
        uint32_t a = grid.i[t], b = grid.i[t + 1], c = grid.i[t + 2];
        V3 pa = grid.pos(a), pb = grid.pos(b), pc = grid.pos(c);
        if (len(cross(pb - pa, pc - pa)) < 1e-9f) continue;  // a sliver at a pole
        V3 centroid = (pa + pb + pc) * (1.f / 3.f);
        V3 dir = norm(centroid - s.centre);
        int best = 0;
        float bestDot = -2.f;
        for (int k = 0; k < kShards; ++k) { float d = dot(dir, seeds[k]); if (d > bestDot) { bestDot = d; best = k; } }
        uint32_t base = s.mesh.vertexCount();
        for (uint32_t idx : {a, b, c}) { s.mesh.add(grid.pos(idx), grid.nrm(idx)); s.shardOf.push_back((uint32_t)best); }
        s.mesh.tri(base, base + 1, base + 2);
        sum[best] = sum[best] + centroid;
        count[best]++;
    }
    for (int k = 0; k < kShards; ++k) {
        s.c0[k] = count[k] ? sum[k] * (1.f / count[k]) : s.centre;
        V3 out = norm(s.c0[k] - s.centre + V3{0, 0.25f * cf.r, 0});
        s.v0[k] = out * ((0.25f + 0.45f * rnd(cf.seed, (uint32_t)k, 1)) * cf.size);
        s.axis[k] = randomDir(cf.seed, (uint32_t)k, 2);
        float dir = rnd(cf.seed, (uint32_t)k, 3) < 0.5f ? -1.f : 1.f;
        s.omega[k] = dir * (2.f + 7.f * rnd(cf.seed, (uint32_t)k, 4));
    }
    return s;
}

Mesh shardsAt(const Shards& s, const Cfg& cf, float tp) {
    Mesh m = s.mesh;
    float shrink = lerpf(1.f, 0.62f, smoothstepf(0.f, 0.35f, tp));
    float curlK = 0.25f * smoothstepf(0.f, 0.5f, tp);
    V3 centre[kShards];
    float ang[kShards];
    for (int k = 0; k < kShards; ++k) {
        Fall f{s.c0[k], s.v0[k], cf.g};
        float te = cf.floorOn ? std::min(tp, f.hitTime(kFloorY + 0.012f)) : tp;   // a landed shard stays where it landed
        centre[k] = f.at(te);
        ang[k] = s.omega[k] * te;
    }
    for (uint32_t k = 0; k < m.vertexCount(); ++k) {
        uint32_t sh = s.shardOf[k];
        V3 p = s.mesh.pos(k), n = s.mesh.nrm(k);
        V3 local = p - s.c0[sh];
        float d = len(local);
        local = local * shrink - n * (curlK * d * d / (0.5f * cf.r));        // latex curls toward its inside as it contracts
        V3 w = centre[sh] + rotate(local, s.axis[sh], ang[sh]);
        V3 nn = rotate(n, s.axis[sh], ang[sh]);
        float* o = &m.v[k * 8];
        o[0] = w.x; o[1] = w.y; o[2] = w.z; o[3] = nn.x; o[4] = nn.y; o[5] = nn.z;
    }
    return m;
}

// The knot is one rigid piece that falls and tumbles.
Mesh knotAt(const Cfg& cf, const Pose& popPose, float tp) {
    Mesh base = knotMesh(cf, popPose);
    V3 c0 = place({0, -cf.r * 1.12f - cf.r * 0.07f, 0}, popPose);
    V3 v0{(rnd(cf.seed, 91) - 0.5f) * 0.3f * cf.size, 0.12f * cf.size, (rnd(cf.seed, 92) - 0.5f) * 0.2f * cf.size};
    V3 axis = randomDir(cf.seed, 93);
    float omega = 6.f;
    Fall f{c0, v0, cf.g};
    float te = cf.floorOn ? std::min(tp, f.hitTime(kFloorY + 0.012f)) : tp;
    V3 centre = f.at(te);
    for (uint32_t k = 0; k < base.vertexCount(); ++k) {
        V3 w = centre + rotate(base.pos(k) - c0, axis, omega * te), n = rotate(base.nrm(k), axis, omega * te);
        float* o = &base.v[k * 8];
        o[0] = w.x; o[1] = w.y; o[2] = w.z; o[3] = n.x; o[4] = n.y; o[5] = n.z;
    }
    return base;
}

// ---------------------------------------------------------------------------------------------- the water breaks into droplets
// Returns the droplet mesh (fixed topology: a droplet that is gone is a point) and the volume of water that has reached the floor.
Mesh dropletsAt(const Cfg& cf, const Pose& popPose, float tp, float& puddleVolume) {
    puddleVolume = 0.f;
    int count = (int)(300.f + 900.f * cf.water);
    float fw = waterFactor(cf);
    V3 centre = place(waterLocalOffset(cf), popPose);
    float rx = cf.r * 0.95f * fw * 0.9f, ry = cf.r * 1.12f * fw * 0.9f;
    float appear = smoothstepf(0.f, 0.06f, tp);
    Mesh m;
    m.v.reserve((size_t)count * 24 * 8);
    m.i.reserve((size_t)count * 120);
    for (int i = 0; i < count; ++i) {
        uint32_t id = (uint32_t)i;
        V3 d = randomDir(cf.seed, id, 20);
        float s = std::cbrt(rnd(cf.seed, id, 21));
        V3 p0 = centre + V3{d.x * s * rx, d.y * s * ry, d.z * s * rx};
        V3 rel = (p0 - centre) * (1.f / cf.r);
        V3 v0 = rel * (0.85f * cf.size * (0.4f + 0.8f * rnd(cf.seed, id, 22))) + V3{0, 0.10f * cf.size * rnd(cf.seed, id, 23), 0};
        float radius = cf.r * (0.04f + 0.10f * rnd(cf.seed, id, 24) * rnd(cf.seed, id, 24));
        int detail = radius > cf.r * 0.085f ? 1 : 0;                          // the bigger droplets are rounder (42 vertices); the many small ones stay light (12)
        Fall f{p0, v0, cf.g};

        V3 pos = f.at(tp);
        float rad = radius * appear;
        if (cf.floorOn) {
            float th = f.hitTime(kFloorY + radius);
            if (tp >= th) {
                puddleVolume += 4.f / 3.f * kPi * radius * radius * radius;
                rad = 0.f;
                if (rnd(cf.seed, id, 30) < 0.55f) {                       // some droplets splash: a small one jumps up and out
                    float tau = tp - th, a = rnd(cf.seed, id, 31) * 2.f * kPi;
                    float hs = 0.08f + 0.22f * rnd(cf.seed, id, 32), vs = 0.30f + 0.45f * rnd(cf.seed, id, 33);
                    float tauEnd = cf.g > 1e-4f ? 2.f * vs / cf.g : 0.f;
                    if (tau < tauEnd) {
                        V3 hit = f.at(th);
                        pos = {hit.x + std::cos(a) * hs * tau, kFloorY + radius + vs * tau - 0.5f * cf.g * tau * tau, hit.z + std::sin(a) * hs * tau};
                        rad = radius * 0.55f * std::pow(1.f - tau / tauEnd, 0.4f);
                    }
                }
            }
        } else if (pos.y < -1.6f) {
            rad = 0.f;                                                     // far below the picture
        }
        if (rad <= 0.f) pos = {0.f, kFloorY, 0.f};                         // a hidden droplet is a point parked at a fixed place, so it never stretches the part's bounds
        addSphere(m, pos, rad, detail);
    }
    return m;
}

Mesh puddleMesh(float radius, uint32_t seed) {
    float wobbleA = rnd(seed, 40) * 6.28f;
    return surface(40, 6, [&](float u, float v) {
        float ph = u * 2.f * kPi;
        float rho = v * radius * (1.f + 0.07f * std::sin(5.f * ph + wobbleA) + 0.04f * std::sin(9.f * ph + 2.f * wobbleA));
        float h = 0.008f * std::min(1.f, radius / 0.1f) * (1.f - v * v);
        return V3{rho * std::cos(ph), kFloorY + 0.0012f + h, rho * std::sin(ph)};
    });
}

Mesh floorMesh() {
    const float R = 1.2f;
    return surface(48, 4, [&](float u, float v) {
        float ph = u * 2.f * kPi;
        return V3{v * R * std::cos(ph), kFloorY - 0.0005f, v * R * std::sin(ph)};
    });
}

// ---------------------------------------------------------------------------------------------- the world of one frame
void build(World& w, const Req& rq) {
    Cfg cf = readCfg(rq);
    float t = (float)std::max(0.0, rq.time);
    float tp = t - cf.popT;
    Pose popPose = poseAt(cf, cf.popT);

    if (cf.floorOn) w.mesh(kIdFloor, floorMesh(), {0.50f, 0.52f, 0.56f});

    if (tp < 0.f) {                                          // the balloon
        Pose po = poseAt(cf, t);
        w.mesh(kIdBody, waterBodyMesh(cf, po, 0.f), kWater, kWaterOpacity, kSeeThrough);
        w.mesh(kIdShell, shellMesh(cf, po), cf.color, kLatexOpacity, kSeeThrough);
        w.mesh(kIdKnot, knotMesh(cf, po), {cf.color.r * 0.85f, cf.color.g * 0.85f, cf.color.b * 0.85f});
        return;
    }

    // the flash: a bulb at the balloon's centre that dies in a fraction of a second
    if (tp < 0.5f) w.bulb(popPose.c, {0.85f, 0.92f, 1.0f}, 9.f * std::exp(-tp / 0.06f), 1.1f, false);

    static Shards shards;                                    // the shell's pieces depend only on the settings: build once per setting
    static uint32_t keyHash = 0;
    uint32_t key = hash32((uint32_t)(cf.popT * 1000.f)) ^ hash32((uint32_t)(cf.size * 1000.f) + 7u) ^ hash32(cf.seed + 13u);
    if (key != keyHash || shards.mesh.i.empty()) { shards = makeShards(cf, popPose); keyHash = key; }

    w.mesh(kIdShards, shardsAt(shards, cf, tp), cf.color, kLatexOpacity, kSeeThrough | kDoubleSided);
    w.mesh(kIdKnot, knotAt(cf, popPose, tp), {cf.color.r * 0.85f, cf.color.g * 0.85f, cf.color.b * 0.85f});

    if (tp < kHold) {                                        // the water still holds the balloon's shape, then lets go
        float fade = 1.f - smoothstepf(0.f, kHold, tp);
        w.mesh(kIdBody, waterBodyMesh(cf, popPose, tp), kWater, kWaterOpacity * fade, kSeeThrough);
    }

    float puddleVolume = 0.f;
    w.mesh(kIdDrops, dropletsAt(cf, popPose, tp, puddleVolume), kWater, kWaterOpacity + 0.08f, kSeeThrough);
    if (cf.floorOn && puddleVolume > 1e-7f) {
        float radius = std::min(0.55f, std::sqrt(puddleVolume / (0.05f * kPi)));
        w.mesh(kIdPuddle, puddleMesh(radius, cf.seed), kWater, kWaterOpacity + 0.05f, kSeeThrough);
    }
}

} // namespace

int main(int argc, char** argv) { return runWorld(argc, argv, build); }
