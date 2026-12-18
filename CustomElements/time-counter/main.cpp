// Time Counter: a glowing seven-segment clock. Counts down from a start value or up from zero, with a progress bar.
#include "../common/element.h"
using namespace el;

namespace {

constexpr uint8_t kDigits[10] = {0x3F, 0x06, 0x5B, 0x4F, 0x66, 0x6D, 0x7D, 0x07, 0x7F, 0x6F};

struct Style {
    Col color;
    float glow;
    float thick;
};

void segment(Canvas& c, int s, float x, float y, float W, float H, float g, const Style& st, bool lit) {
    float ax, ay, bx, by;
    switch (s) {
        case 0: ax = x + g;     ay = y;         bx = x + W - g; by = y; break;             // a top
        case 1: ax = x + W;     ay = y + g;     bx = x + W;     by = y + H / 2 - g; break; // b top right
        case 2: ax = x + W;     ay = y + H / 2 + g; bx = x + W; by = y + H - g; break;     // c bottom right
        case 3: ax = x + g;     ay = y + H;     bx = x + W - g; by = y + H; break;         // d bottom
        case 4: ax = x;         ay = y + H / 2 + g; bx = x;     by = y + H - g; break;     // e bottom left
        case 5: ax = x;         ay = y + g;     bx = x;         by = y + H / 2 - g; break; // f top left
        default: ax = x + g;    ay = y + H / 2; bx = x + W - g; by = y + H / 2; break;     // g middle
    }
    float r = st.thick * 0.5f;
    if (lit) {
        if (st.glow > 0.f) c.capsule(ax, ay, r * 2.4f, bx, by, r * 2.4f, st.color, 0.13f * st.glow, true);
        c.capsule(ax, ay, r, bx, by, r, st.color, 1.f);
        c.capsule(ax, ay, r * 0.45f, bx, by, r * 0.45f, {1, 1, 1}, 0.35f); // hot core
    } else {
        c.capsule(ax, ay, r, bx, by, r, st.color, 0.07f); // unlit segment, like a real display
    }
}

void digit(Canvas& c, int d, float x, float y, float W, float H, const Style& st) {
    float g = st.thick * 0.85f;
    for (int s = 0; s < 7; ++s) segment(c, s, x, y, W, H, g, st, (kDigits[d] >> s) & 1);
}

void dot(Canvas& c, float x, float y, float r, const Style& st) {
    if (st.glow > 0.f) c.glow(x, y, r * 4.f, st.color, 0.35f * st.glow);
    c.disc(x, y, r, st.color, 1.f);
}

void render(Canvas& c, const Req& rq) {
    const float S = rq.scale();
    const bool countdown = rq.num("tcCountdown", 1) >= 0.5f;
    const float start = std::max(1.f, rq.num("tcStartSec", 10));
    const bool hundredths = rq.num("tcHundredths", 1) >= 0.5f;
    const bool bar = rq.num("tcBar", 1) >= 0.5f;
    const float size = rq.num("tcSize", 1.f);

    Style st;
    st.color = rq.col("tcColor", {0.25f, 0.95f, 1.0f});
    st.glow = rq.num("tcGlow", 0.7f);

    float t = (float)std::max(0.0, rq.time);
    float value = countdown ? std::max(0.f, start - t) : t;
    // time is shown as MM:SS.cc, the cc being hundredths of a second
    int total = (int)(value * 100.f + 1e-3f);
    int cs = total % 100, secs = (total / 100) % 60, mins = std::min(99, total / 6000);

    // layout
    float W = 62.f * S * size, H = 120.f * S * size;
    st.thick = 11.f * S * size;
    float gap = 22.f * S * size, colonW = 34.f * S * size;
    int digitsN = hundredths ? 6 : 4;
    float total_w = digitsN * W + (digitsN - 2) * gap + colonW + (hundredths ? colonW * 0.7f : 0.f);
    float x = (c.w - total_w) * 0.5f, y = c.h * 0.5f - H * 0.5f - (bar ? 18.f * S * size : 0.f);

    auto put = [&](int d) { digit(c, d, x, y, W, H, st); x += W + gap; };
    put(mins / 10); put(mins % 10);
    dot(c, x - gap * 0.5f + 2 * S, y + H * 0.33f, st.thick * 0.6f, st);
    dot(c, x - gap * 0.5f + 2 * S, y + H * 0.67f, st.thick * 0.6f, st);
    x += colonW - gap * 0.5f;
    put(secs / 10); put(secs % 10);
    if (hundredths) {
        dot(c, x - gap * 0.5f + 2 * S, y + H, st.thick * 0.6f, st);
        x += colonW * 0.7f - gap * 0.5f;
        put(cs / 10); put(cs % 10);
    }

    if (bar) {
        float progress = countdown ? value / start : std::fmod(t, start) / start;
        float bw = total_w, bh = 8.f * S * size, bx = (c.w - bw) * 0.5f, by = y + H + 44.f * S * size;
        c.capsule(bx, by, bh * 0.5f, bx + bw, by, bh * 0.5f, st.color, 0.12f);
        if (progress > 0.002f) {
            float ex = bx + bw * clamp01(progress);
            c.capsule(bx, by, bh * 0.5f, ex, by, bh * 0.5f, st.color, 1.f);
            if (st.glow > 0.f) c.glow(ex, by, bh * 5.f, st.color, 0.5f * st.glow);
        }
    }
}

} // namespace

int main(int argc, char** argv) { return run(argc, argv, render); }
