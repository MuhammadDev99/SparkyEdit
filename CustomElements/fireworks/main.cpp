// Fireworks: rockets rise and burst into glowing sparks that fall and fade. Stateless: every spark is computed from the clip time.
#include "../common/element.h"
using namespace el;

namespace {

constexpr float kRise = 0.95f;   // seconds a rocket flies up
constexpr float kLife = 2.1f;    // seconds a burst lives

struct Cfg {
    float S, rate, size, gravity, sparks;
    uint32_t seed;
};

void shell(Canvas& c, const Cfg& cf, int i, float t) {
    uint32_t id = (uint32_t)i;
    float launch = ((float)i + rnd(cf.seed, id, 1) * 0.7f) / cf.rate - 0.55f;   // when the rocket leaves the ground
    float age = t - launch;
    if (age < 0.f || age > kRise + kLife) return;

    float x = c.w * (0.14f + 0.72f * rnd(cf.seed, id, 2));
    float apex = c.h * (0.16f + 0.26f * rnd(cf.seed, id, 3));
    float ground = c.h * 1.02f;
    float hue = rnd(cf.seed, id, 4);
    Col main = hsv(hue, 0.75f, 1.f);
    Col second = hsv(hue + 0.33f + rnd(cf.seed, id, 5) * 0.2f, 0.6f, 1.f);
    Col white = {1.f, 0.96f, 0.85f};

    if (age < kRise) {
        // the rocket: eases out as it climbs, with a glowing tail of embers behind it
        auto pos = [&](float a) { float u = clamp01(a / kRise); float e = 1.f - (1.f - u) * (1.f - u); return ground + (apex - ground) * e; };
        float y = pos(age);
        for (int k = 0; k < 30; ++k) {
            float a2 = age - k * 0.0105f;
            if (a2 < 0.f) break;
            float f = 1.f - k / 30.f;
            float wob = (rnd(cf.seed, id, 100 + k) - 0.5f) * 3.f * cf.S;
            c.glow(x + wob, pos(a2), (6.f + 4.f * f) * cf.S, {1.f, 0.7f, 0.3f}, 0.32f * f);
        }
        c.disc(x, y, 2.4f * cf.S, white, 1.f, true);
        return;
    }

    float a = age - kRise;                 // seconds since the burst
    float life = a / kLife;
    // flash at the moment of the burst
    if (a < 0.25f) c.glow(x, apex, 170.f * cf.S * cf.size, white, 0.55f * (1.f - a / 0.25f));

    int n = (int)cf.sparks;
    float speed = c.h * 0.58f * cf.size * (0.8f + 0.4f * rnd(cf.seed, id, 6));
    float g = c.h * 0.30f * cf.gravity;
    float drag = 1.9f;
    bool ring = rnd(cf.seed, id, 7) > 0.55f;     // some shells burst as a ring instead of a ball
    bool twoColor = rnd(cf.seed, id, 8) > 0.5f;
    for (int s = 0; s < n; ++s) {
        float ang = (s + rnd(cf.seed, id, 200 + s) * 0.8f) / (float)n * 2.f * kPi;
        float v = ring ? speed : speed * (0.25f + 0.75f * std::sqrt(rnd(cf.seed, id, 300 + s)));
        Col col = (twoColor && (s & 1)) ? second : main;
        auto at = [&](float aa, float& px, float& py) {
            float d = (1.f - std::exp(-drag * aa)) / drag;      // distance travelled with air drag
            px = x + std::cos(ang) * v * d;
            py = apex + std::sin(ang) * v * d + 0.5f * g * aa * aa;
        };
        float fade = std::pow(clamp01(1.5f * (1.f - life)), 1.1f);
        float twinkle = life > 0.55f ? 0.55f + 0.45f * std::sin(a * 40.f + (float)s * 1.7f) : 1.f;
        float alpha = fade * twinkle;
        if (alpha < 0.01f) continue;
        for (int k = 0; k < 14; ++k) {                           // short trail
            float a2 = a - k * 0.0125f;
            if (a2 < 0.f) break;
            float px, py;
            at(a2, px, py);
            float f = 1.f - k / 14.f;
            c.disc(px, py, (2.8f * f + 0.5f) * cf.S, col, alpha * f, true);
            if (k == 0) c.glow(px, py, 9.f * cf.S, col, 0.55f * alpha);
        }
    }
}

void render(Canvas& c, const Req& rq) {
    Cfg cf;
    cf.S = rq.scale();
    cf.rate = std::max(0.2f, rq.num("fwRate", 1.3f));
    cf.size = rq.num("fwSize", 1.f);
    cf.gravity = rq.num("fwGravity", 1.f);
    cf.sparks = clampf(rq.num("fwSparks", 90), 20, 220);
    cf.seed = (uint32_t)std::max(1.f, rq.num("fwSeed", 3));
    float t = (float)std::max(0.0, rq.time);

    int last = (int)std::floor(t * cf.rate) + 1;
    int first = std::max(0, (int)std::floor((t - (kRise + kLife)) * cf.rate) - 1);
    for (int i = first; i <= last; ++i) shell(c, cf, i, t);
}

} // namespace

int main(int argc, char** argv) { return run(argc, argv, render); }
