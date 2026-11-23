#!/usr/bin/env python3
"""Checks the blend mode functions of Native/SceneRenderer/Shaders/BlendShaders.h.

The HLSL between "BEGIN BLEND FUNCTIONS" and "END BLEND FUNCTIONS" is extracted, compiled as C++ with a tiny float3 shim (g++), and compared with an independent numpy implementation of the
W3C compositing spec on random and edge-case colours for every mode. Run:  python Dev/blend_test.py   (needs g++ and numpy).
"""
import os, re, subprocess, sys, tempfile
import numpy as np

HERE = os.path.dirname(os.path.abspath(__file__))
HEADER = os.path.join(HERE, "..", "Native", "SceneRenderer", "Shaders", "BlendShaders.h")
NAMES = ["Normal", "Darken", "Multiply", "Color Burn", "Linear Burn", "Lighten", "Screen", "Color Dodge", "Add",
         "Overlay", "Soft Light", "Hard Light", "Linear Light", "Vivid Light", "Pin Light",
         "Difference", "Exclusion", "Subtract", "Divide", "Hue", "Saturation", "Color", "Luminosity"]

SHIM = r"""
#include <cmath>
#include <cstdio>
#include <algorithm>
using std::min; using std::max; using std::sqrt;
static float abs(float x) { return std::fabs(x); }
struct float3 { float r, g, b; float3() : r(0), g(0), b(0) {} float3(float x, float y, float z) : r(x), g(y), b(z) {} };
static float3 operator+(float3 a, float3 c) { return {a.r + c.r, a.g + c.g, a.b + c.b}; }
static float3 operator-(float3 a, float3 c) { return {a.r - c.r, a.g - c.g, a.b - c.b}; }
static float3 operator*(float3 a, float3 c) { return {a.r * c.r, a.g * c.g, a.b * c.b}; }
static float3 operator+(float s, float3 a) { return {s + a.r, s + a.g, s + a.b}; }
static float3 operator+(float3 a, float s) { return {a.r + s, a.g + s, a.b + s}; }
static float3 operator-(float3 a, float s) { return {a.r - s, a.g - s, a.b - s}; }
static float3 operator*(float3 a, float s) { return {a.r * s, a.g * s, a.b * s}; }
static float3 operator/(float3 a, float s) { return {a.r / s, a.g / s, a.b / s}; }
static float dot(float3 a, float3 c) { return a.r * c.r + a.g * c.g + a.b * c.b; }
static float clamp(float x, float lo, float hi) { return std::min(std::max(x, lo), hi); }
"""

MAIN = r"""
int main()
{
    int mode; float br, bg, bb, sr, sg, sb;
    while (std::scanf("%d %f %f %f %f %f %f", &mode, &br, &bg, &bb, &sr, &sg, &sb) == 7)
    {
        float3 o = SparkyBlend(mode, float3(br, bg, bb), float3(sr, sg, sb));
        std::printf("%.9g %.9g %.9g\n", o.r, o.g, o.b);
    }
    return 0;
}
"""

def extract():
    text = open(HEADER).read()
    m = re.search(r"// BEGIN BLEND FUNCTIONS\n(.*?)// END BLEND FUNCTIONS", text, re.S)
    assert m, "markers not found in BlendShaders.h"
    code = m.group(1)
    code = re.sub(r"\bfloat3\(0\.0, 0\.0, 0\.0\)", "float3(0.0f, 0.0f, 0.0f)", code)
    code = re.sub(r"(?<![\w.])(\d+\.\d+)(?![\w.f])", r"\1f", code)   # HLSL float literals -> C++ floats
    return code

# ---------------- independent reference (W3C Compositing and Blending Level 1, straight from the spec's formulas)
def lum(c): return 0.3 * c[0] + 0.59 * c[1] + 0.11 * c[2]
def clip_color(c):
    l = lum(c); n = min(c); x = max(c); c = list(c)
    if n < 0: c = [l + (v - l) * l / (l - n) for v in c]
    if x > 1: c = [l + (v - l) * (1 - l) / (x - l) for v in c]
    return c
def set_lum(c, l):
    d = l - lum(c); return clip_color([v + d for v in c])
def sat(c): return max(c) - min(c)
def set_sat(c, s):
    idx = sorted(range(3), key=lambda i: c[i])           # min, mid, max by sorting (the spec's way)
    out = [0.0, 0.0, 0.0]
    mn, md, mx = c[idx[0]], c[idx[1]], c[idx[2]]
    if mx > mn:
        out[idx[1]] = (md - mn) * s / (mx - mn)
        out[idx[2]] = s
    return out

def burn(b, s):
    if b >= 1: return 1.0
    if s <= 0: return 0.0
    return 1 - min(1, (1 - b) / s)
def dodge(b, s):
    if b <= 0: return 0.0
    if s >= 1: return 1.0
    return min(1, b / (1 - s))
def hard(b, s): return b * 2 * s if s <= .5 else b + (2 * s - 1) - b * (2 * s - 1)   # multiply(b, 2s) / screen(b, 2s-1)
def soft(b, s):
    if s <= .5: return b - (1 - 2 * s) * b * (1 - b)
    d = ((16 * b - 12) * b + 4) * b if b <= .25 else b ** .5
    return b + (2 * s - 1) * (d - b)

SEP = {
    0: lambda b, s: s,
    1: min, 2: lambda b, s: b * s, 3: burn, 4: lambda b, s: max(b + s - 1, 0), 5: max,
    6: lambda b, s: b + s - b * s, 7: dodge, 8: lambda b, s: min(b + s, 1),
    9: lambda b, s: hard(s, b), 10: soft, 11: hard,
    12: lambda b, s: min(max(b + 2 * s - 1, 0), 1),
    13: lambda b, s: burn(b, 2 * s) if s <= .5 else dodge(b, 2 * s - 1),
    14: lambda b, s: min(b, 2 * s) if s <= .5 else max(b, 2 * s - 1),
    15: lambda b, s: abs(b - s), 16: lambda b, s: b + s - 2 * b * s, 17: lambda b, s: max(b - s, 0),
    18: lambda b, s: 1.0 if s <= 0 else min(1, b / s),
}
def ref(mode, b, s):
    if mode == 19: return set_lum(set_sat(s, sat(b)), lum(b))
    if mode == 20: return set_lum(set_sat(b, sat(s)), lum(b))
    if mode == 21: return set_lum(s, lum(b))
    if mode == 22: return set_lum(b, lum(s))
    return [SEP[mode](b[i], s[i]) for i in range(3)]

def check_names():
    cs = open(os.path.join(HERE, "..", "PlaybackPipeline", "SceneComposition", "BlendModes.cs")).read()
    found = re.findall(r'"([A-Za-z ]+)"', cs[cs.index("Names ="):cs.index("];")])
    if found != NAMES:
        print("BlendModes.cs names differ from the shader's mode order:", found); return False
    return True

def main():
    if not check_names():
        return 1
    code = SHIM + extract() + MAIN
    with tempfile.TemporaryDirectory() as d:
        src = os.path.join(d, "blend.cpp"); exe = os.path.join(d, "blend")
        open(src, "w").write(code)
        r = subprocess.run(["g++", "-std=c++17", "-O1", "-Wall", "-Wno-unused-function", "-o", exe, src], capture_output=True, text=True)
        if r.returncode:
            print(r.stderr); print("blend-test: COMPILE FAILED"); return 1

        rng = np.random.default_rng(7)
        edge = [0.0, 0.25, 0.5, 0.75, 1.0]
        cases = []
        for mode in range(23):
            for _ in range(400):
                cases.append((mode, rng.random(3).tolist(), rng.random(3).tolist()))
            for b in edge:
                for s in edge:
                    cases.append((mode, [b, edge[(int(b * 4) + 1) % 5], 1 - b], [s, 1 - s, edge[(int(s * 4) + 2) % 5]]))
        inp = "\n".join(f"{m} {b[0]} {b[1]} {b[2]} {s[0]} {s[1]} {s[2]}" for m, b, s in cases)
        out = subprocess.run([exe], input=inp, capture_output=True, text=True).stdout.split("\n")
        worst = 0.0; bad = 0
        for (m, b, s), line in zip(cases, out):
            got = [float(x) for x in line.split()]
            want = ref(m, b, s)
            err = max(abs(g - w) for g, w in zip(got, want))
            worst = max(worst, err)
            if err > 2e-4 or any(not np.isfinite(g) for g in got):
                bad += 1
                if bad <= 8: print("MISMATCH", NAMES[m], b, s, got, want)
        # known values
        known = [(2, [.5, .5, .5], [.5, .5, .5], [.25] * 3), (6, [.5] * 3, [.5] * 3, [.75] * 3), (15, [.8, .2, .5], [.3, .6, .5], [.5, .4, 0]),
                 (8, [.7] * 3, [.7] * 3, [1] * 3), (0, [.1, .2, .3], [.9, .8, .7], [.9, .8, .7]), (17, [.2] * 3, [.5] * 3, [0] * 3)]
        for m, b, s, want in known:
            got = ref(m, b, s)
            if max(abs(g - w) for g, w in zip(got, want)) > 1e-9:
                bad += 1; print("KNOWN VALUE WRONG", NAMES[m], got, want)
        # luminosity of grey source onto grey backdrop = the source grey; Color keeps the backdrop's luminance
        g = ref(22, [.2, .4, .6], [.5, .5, .5])
        if abs(lum(g) - .5) > 1e-9: bad += 1; print("Luminosity wrong", g)
        c = ref(21, [.2, .4, .6], [.9, .1, .1])
        if abs(lum(c) - lum([.2, .4, .6])) > 1e-9: bad += 1; print("Color wrong", c)
        print(f"blend-test: {len(cases)} cases, 23 modes, worst error {worst:.2e}")
        print("blend-test: all passed" if bad == 0 else f"blend-test: {bad} FAILED")
        return 1 if bad else 0

if __name__ == "__main__":
    sys.exit(main())
