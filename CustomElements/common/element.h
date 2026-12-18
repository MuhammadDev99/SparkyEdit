// Shared code of the Custom Elements: a tiny anti-aliased 2D canvas with transparency and the worker loop of the .spcustom protocol.
// An element is a function  void render(Canvas&, const Req&)  and a main() that calls el::run(argc, argv, render).
// Elements are stateless: everything is computed from Req::time, so scrubbing the timeline always shows the right frame.
#pragma once
#include "json.h"
#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <string>
#include <vector>

namespace el {

constexpr float kPi = 3.14159265358979f;

struct Col { float r = 1, g = 1, b = 1; };

inline float clampf(float v, float lo, float hi) { return v < lo ? lo : (v > hi ? hi : v); }
inline float clamp01(float v) { return clampf(v, 0.f, 1.f); }
inline float lerpf(float a, float b, float t) { return a + (b - a) * t; }
inline Col mix(Col a, Col b, float t) { return {lerpf(a.r, b.r, t), lerpf(a.g, b.g, t), lerpf(a.b, b.b, t)}; }

inline uint32_t hash32(uint32_t x) {
    x ^= x >> 16; x *= 0x7feb352dU;
    x ^= x >> 15; x *= 0x846ca68bU;
    x ^= x >> 16;
    return x;
}
// Deterministic random number 0..1 from up to three integers.
inline float rnd(uint32_t a, uint32_t b = 0, uint32_t c = 0) {
    uint32_t h = hash32(a * 0x9E3779B1U + 0x7F4A7C15U);
    h = hash32(h ^ (b * 0x85EBCA6BU + 0x165667B1U));
    h = hash32(h ^ (c * 0xC2B2AE35U + 0x27D4EB2FU));
    return (h >> 8) * (1.0f / 16777216.0f);
}

inline Col hsv(float h, float s, float v) {
    h = h - std::floor(h);
    float x = h * 6.f;
    int i = (int)x;
    float f = x - (float)i, p = v * (1 - s), q = v * (1 - s * f), t = v * (1 - s * (1 - f));
    switch (i % 6) {
        case 0: return {v, t, p};
        case 1: return {q, v, p};
        case 2: return {p, v, t};
        case 3: return {p, q, v};
        case 4: return {t, p, v};
        default: return {v, p, q};
    }
}

// One request from the editor (one frame).
struct Req {
    double time = 0;
    int frame = 0, fps = 30, width = 1280, height = 720;
    JVal root;
    // A slider / bool / choice parameter, or its default when the editor did not send it.
    float num(const char* key, float def) const {
        const JVal* p = root.get("params");
        const JVal* v = p ? p->get(key) : nullptr;
        return v ? (float)v->num(def) : def;
    }
    // A colour parameter is sent as [r,g,b,a] in 0..1.
    Col col(const char* key, Col def) const {
        const JVal* p = root.get("params");
        const JVal* v = p ? p->get(key) : nullptr;
        if (!v || v->t != JVal::Arr) return def;
        return {(float)v->at(0, def.r), (float)v->at(1, def.g), (float)v->at(2, def.b)};
    }
    // Pixels per "design pixel": elements are designed for a 720 px tall canvas and scale with the real height.
    float scale() const { return (float)height / 720.f; }
};

// Premultiplied float RGBA canvas. Everything is drawn with anti-aliased edges.
struct Canvas {
    int w = 0, h = 0;
    std::vector<float> px;

    void init(int W, int H) { w = W; h = H; px.assign((size_t)W * H * 4, 0.f); }

    inline void blend(int x, int y, const Col& c, float a, bool additive) {
        float* p = &px[((size_t)y * w + x) * 4];
        if (additive) {
            p[0] += c.r * a; p[1] += c.g * a; p[2] += c.b * a;
            p[3] = std::min(1.f, p[3] + a);
        } else {
            float ia = 1.f - a;
            p[0] = c.r * a + p[0] * ia; p[1] = c.g * a + p[1] * ia; p[2] = c.b * a + p[2] * ia;
            p[3] = a + p[3] * ia;
        }
    }

    // A filled circle with a one pixel soft edge.
    void disc(float cx, float cy, float r, Col c, float a = 1.f, bool additive = false) {
        int x0 = std::max(0, (int)std::floor(cx - r - 1)), x1 = std::min(w - 1, (int)std::ceil(cx + r + 1));
        int y0 = std::max(0, (int)std::floor(cy - r - 1)), y1 = std::min(h - 1, (int)std::ceil(cy + r + 1));
        for (int y = y0; y <= y1; ++y)
            for (int x = x0; x <= x1; ++x) {
                float dx = x + 0.5f - cx, dy = y + 0.5f - cy;
                float cov = clamp01(0.5f - (std::sqrt(dx * dx + dy * dy) - r));
                if (cov > 0.f) blend(x, y, c, a * cov, additive);
            }
    }

    // A soft light: strongest in the middle, nothing at radius r. Always additive.
    void glow(float cx, float cy, float r, Col c, float a) {
        int x0 = std::max(0, (int)std::floor(cx - r)), x1 = std::min(w - 1, (int)std::ceil(cx + r));
        int y0 = std::max(0, (int)std::floor(cy - r)), y1 = std::min(h - 1, (int)std::ceil(cy + r));
        for (int y = y0; y <= y1; ++y)
            for (int x = x0; x <= x1; ++x) {
                float dx = x + 0.5f - cx, dy = y + 0.5f - cy;
                float t = 1.f - std::sqrt(dx * dx + dy * dy) / r;
                if (t > 0.f) blend(x, y, c, a * t * t, true);
            }
    }

    // A rounded line from (ax,ay) with radius ar to (bx,by) with radius br (a tapered capsule).
    void capsule(float ax, float ay, float ar, float bx, float by, float br, Col c, float a = 1.f, bool additive = false) {
        float rmax = std::max(ar, br);
        int x0 = std::max(0, (int)std::floor(std::min(ax, bx) - rmax - 1)), x1 = std::min(w - 1, (int)std::ceil(std::max(ax, bx) + rmax + 1));
        int y0 = std::max(0, (int)std::floor(std::min(ay, by) - rmax - 1)), y1 = std::min(h - 1, (int)std::ceil(std::max(ay, by) + rmax + 1));
        float vx = bx - ax, vy = by - ay, len2 = vx * vx + vy * vy;
        for (int y = y0; y <= y1; ++y)
            for (int x = x0; x <= x1; ++x) {
                float px_ = x + 0.5f - ax, py_ = y + 0.5f - ay;
                float t = len2 > 1e-6f ? clamp01((px_ * vx + py_ * vy) / len2) : 0.f;
                float dx = px_ - vx * t, dy = py_ - vy * t;
                float d = std::sqrt(dx * dx + dy * dy) - lerpf(ar, br, t);
                float cov = clamp01(0.5f - d);
                if (cov > 0.f) blend(x, y, c, a * cov, additive);
            }
    }

    // Straight (not premultiplied) BGRA8, which is what the editor expects with the "has alpha" flag.
    void toBGRA(std::vector<uint8_t>& out) const {
        out.resize((size_t)w * h * 4);
        for (size_t i = 0, n = (size_t)w * h; i < n; ++i) {
            const float* p = &px[i * 4];
            float a = clamp01(p[3]);
            float r = 0, g = 0, b = 0;
            if (a > 1e-5f) { r = p[0] / a; g = p[1] / a; b = p[2] / a; }
            uint8_t* o = &out[i * 4];
            o[0] = (uint8_t)(clamp01(b) * 255.f + 0.5f);
            o[1] = (uint8_t)(clamp01(g) * 255.f + 0.5f);
            o[2] = (uint8_t)(clamp01(r) * 255.f + 0.5f);
            o[3] = (uint8_t)(a * 255.f + 0.5f);
        }
    }
};

using RenderFn = void (*)(Canvas&, const Req&);

inline Req parseRequest(const std::string& line) {
    Req r;
    JsonParser parser(line);
    r.root = parser.parse();
    if (const JVal* v = r.root.get("time")) r.time = v->num(0);
    if (const JVal* v = r.root.get("frame")) r.frame = (int)v->num(0);
    if (const JVal* v = r.root.get("fps")) r.fps = std::max(1, (int)v->num(30));
    if (const JVal* v = r.root.get("width")) r.width = std::min(3840, std::max(16, (int)v->num(1280)));
    if (const JVal* v = r.root.get("height")) r.height = std::min(2160, std::max(16, (int)v->num(720)));
    return r;
}

inline void writeFrame(uint32_t w, uint32_t h, uint32_t flags, const void* data, size_t bytes) {
    uint8_t header[16] = {'S', 'P', 'C', 'F'};
    std::memcpy(header + 4, &w, 4);
    std::memcpy(header + 8, &h, 4);
    std::memcpy(header + 12, &flags, 4);
    std::fwrite(header, 1, 16, stdout);
    std::fwrite(data, 1, bytes, stdout);
    std::fflush(stdout);
}

// Self test without the editor:  worker --test <seconds> <out.ppm>   (the frame is shown over a checkerboard)
inline int selfTest(int argc, char** argv, RenderFn fn) {
    Req r;
    r.time = argc > 2 ? std::atof(argv[2]) : 1.0;
    const char* path = argc > 3 ? argv[3] : "test.ppm";
    Canvas c;
    c.init(r.width, r.height);
    fn(c, r);
    FILE* f = std::fopen(path, "wb");
    if (!f) { std::fprintf(stderr, "cannot write %s\n", path); return 1; }
    std::fprintf(f, "P6\n%d %d\n255\n", c.w, c.h);
    for (int y = 0; y < c.h; ++y)
        for (int x = 0; x < c.w; ++x) {
            const float* p = &c.px[((size_t)y * c.w + x) * 4];
            float bg = (((x / 32) + (y / 32)) & 1) ? 0.16f : 0.22f;
            float ia = 1.f - clamp01(p[3]);
            uint8_t rgb[3] = {(uint8_t)(clamp01(p[0] + bg * ia) * 255.f), (uint8_t)(clamp01(p[1] + bg * ia) * 255.f), (uint8_t)(clamp01(p[2] + bg * ia) * 255.f)};
            std::fwrite(rgb, 1, 3, f);
        }
    std::fclose(f);
    std::printf("wrote %s (t=%.2f)\n", path, r.time);
    return 0;
}

// The worker loop: one JSON request per line on stdin, one frame per request on stdout.
inline int run(int argc, char** argv, RenderFn fn) {
    if (argc > 1 && std::strcmp(argv[1], "--test") == 0) return selfTest(argc, argv, fn);
    Canvas canvas;
    std::vector<uint8_t> bgra;
    std::string line;
    char buf[65536];
    while (std::fgets(buf, sizeof buf, stdin) != nullptr) {
        line.assign(buf);
        while (!line.empty() && line.back() != '\n' && std::fgets(buf, sizeof buf, stdin)) line += buf;
        if (line.find('{') == std::string::npos) continue;
        try {
            Req r = parseRequest(line);
            canvas.init(r.width, r.height);
            fn(canvas, r);
            canvas.toBGRA(bgra);
            writeFrame((uint32_t)r.width, (uint32_t)r.height, 1u, bgra.data(), bgra.size());
        } catch (const std::exception& e) {
            std::string msg = e.what();
            writeFrame((uint32_t)msg.size(), 1u, 2u, msg.data(), msg.size());
        }
    }
    return 0;
}

} // namespace el
