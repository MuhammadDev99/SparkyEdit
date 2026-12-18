// Procedural Tree: a tree that grows branch by branch from a seed, then sways in the wind. Same seed = same tree.
#include "../common/element.h"
using namespace el;

namespace {

struct Leaf { float x, y, r; float tone; };

struct Ctx {
    Canvas* c;
    float S;
    uint32_t seed;
    float growth;      // 0..depth+1 levels grown so far
    int depth;
    float spread;      // radians
    float wind;
    float t;
    float trunkRad;
    Col bark;
    std::vector<Leaf> leaves;
};

// One branch and, recursively, its children. 'id' makes every branch unique so the random choices are stable.
void branch(Ctx& cx, float x, float y, float angle, float len, float rad, int level, uint32_t id) {
    float g = clamp01(cx.growth - (float)level);
    if (g <= 0.f) return;

    // wind: higher branches sway more, every branch with its own phase
    float phase = rnd(cx.seed, id, 7) * 6.28f;
    float sway = cx.wind * std::sin(cx.t * 1.6f + phase + level * 0.5f) * 0.035f * (float)(level + 1) / (float)cx.depth * 2.2f;
    float a = angle + sway;

    float ex = x + std::sin(a) * len * g, ey = y - std::cos(a) * len * g;
    float endRad = rad * 0.74f;
    float r1 = lerpf(rad, endRad, g);
    cx.c->capsule(x, y, rad, ex, ey, r1, cx.bark, 1.f);
    // a dark edge on one side gives the trunk some volume
    if (rad > 2.f * cx.S)
        cx.c->capsule(x + rad * 0.35f, y, rad * 0.45f, ex + r1 * 0.35f, ey, r1 * 0.45f, {cx.bark.r * 0.62f, cx.bark.g * 0.58f, cx.bark.b * 0.55f}, 0.55f);

    bool tip = level >= cx.depth - 1;
    if (level >= cx.depth - 3 && g > 0.05f) {
        int n = tip ? 3 : 1;
        for (int i = 0; i < n; ++i) {
            float ox = (rnd(cx.seed, id, 20 + i) - 0.5f) * 26.f * cx.S, oy = (rnd(cx.seed, id, 30 + i) - 0.5f) * 22.f * cx.S;
            Leaf lf;
            lf.x = ex + ox; lf.y = ey + oy;
            lf.r = (6.f + rnd(cx.seed, id, 40 + i) * 7.f) * cx.S * clamp01(cx.growth - (float)(cx.depth - 3)) * g;
            lf.tone = rnd(cx.seed, id, 50 + i);
            cx.leaves.push_back(lf);
        }
    }
    if (level >= cx.depth) return;
    if (g < 1.f) return; // children only start when this branch is fully grown

    // children: two, sometimes three. Each leans away from the parent by a random fraction of the spread.
    int kids = (level % 3 == 1 && level + 1 < cx.depth) ? 3 : 2;
    for (int k = 0; k < kids; ++k) {
        float side = kids == 3 ? (k - 1.f) : (k == 0 ? -1.f : 1.f);
        float jitter = 0.65f + rnd(cx.seed, id, 60 + k) * 0.7f;
        float ca = a + side * cx.spread * jitter + (rnd(cx.seed, id, 70 + k) - 0.5f) * 0.15f;
        float cl = len * (0.72f + rnd(cx.seed, id, 80 + k) * 0.14f);
        branch(cx, ex, ey, ca, cl, endRad, level + 1, id * 3u + (uint32_t)k + 1u);
    }
}

Col hue(float h, float s, float v) { return hsv(h, s, v); }

void render(Canvas& c, const Req& rq) {
    const float S = rq.scale();
    Ctx cx;
    cx.c = &c;
    cx.S = S;
    cx.seed = (uint32_t)std::max(1.f, rq.num("trSeed", 5));
    cx.depth = (int)clampf(rq.num("trDepth", 9), 3, 11);
    float growTime = std::max(0.1f, rq.num("trGrowTime", 5));
    cx.growth = clamp01((float)rq.time / growTime) * (float)(cx.depth + 2);
    cx.spread = clampf(rq.num("trSpread", 26), 8, 60) * kPi / 180.f;
    cx.wind = rq.num("trWind", 0.6f);
    cx.t = (float)rq.time;
    cx.trunkRad = 11.f * S * rq.num("trTrunk", 1.f);
    cx.bark = rq.col("trBark", {0.36f, 0.24f, 0.14f});
    float leafHue = rq.num("trLeafHue", 0.30f);
    float leafAmount = clamp01(rq.num("trLeaves", 1.f));
    float size = rq.num("trSize", 1.f);

    float groundY = c.h * 0.93f;
    float trunkLen = c.h * 0.135f * size;
    float cxm = c.w * 0.5f;

    // ground: a soft mound and a few blades of grass
    c.capsule(cxm - 260 * S * size, groundY + 6 * S, 5 * S, cxm + 260 * S * size, groundY + 6 * S, 5 * S, {0.20f, 0.36f, 0.16f}, 0.9f);
    c.capsule(cxm - 200 * S * size, groundY + 14 * S, 4 * S, cxm + 200 * S * size, groundY + 14 * S, 4 * S, {0.14f, 0.26f, 0.12f}, 0.6f);

    branch(cx, cxm, groundY, 0.f, trunkLen, cx.trunkRad * size, 0, 1);

    // leaves on top of the branches, with a lighter highlight on each so the crown has depth
    for (const Leaf& lf : cx.leaves) {
        if (rnd(cx.seed, (uint32_t)(lf.x * 7), (uint32_t)(lf.y * 13)) > leafAmount) continue;
        float h = leafHue + (lf.tone - 0.5f) * 0.06f;
        Col base = hue(h, 0.62f, 0.45f + lf.tone * 0.25f);
        c.disc(lf.x, lf.y, lf.r, base, 0.88f);
        c.disc(lf.x - lf.r * 0.25f, lf.y - lf.r * 0.3f, lf.r * 0.5f, hue(h, 0.45f, 0.85f), 0.28f);
    }
}

} // namespace

int main(int argc, char** argv) { return run(argc, argv, render); }
