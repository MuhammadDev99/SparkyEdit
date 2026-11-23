"""Stage 09 (pixel particles): static + emulation checks. No GPU, no .NET needed.
 - the C# PictureFront and the HLSL SpFront* have the same constants and structure
 - a Python port of the front maths passes the same checks as Dev/SelfTests/FrontSelfTest.cs (progress ends, monotonic, points on the front)
 - effect / emitter / recipes / presets / kill switch / docs are in place and agree with each other
Run: python tests/test_pixel_particles.py"""
import json, math, re, sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
def read(p): return (ROOT / p).read_text(encoding="utf-8")
FAILS = []
def check(name, ok, detail=""):
    print(("ok   " if ok else "FAIL ") + name + (f"  ({detail})" if detail else ""))
    if not ok: FAILS.append(name)

hlsl = read("Native/SceneRenderer/Shaders/SparkyStd.hlsl")
region = hlsl[hlsl.index("// @front-begin"):hlsl.index("// @front-end")]
cs = read("PlaybackPipeline/SceneComposition/PictureFront.cs")

# 1. same constants in both texts
for const in ["73856093u", "19349663u", "0x9E3779B9u", "0x7feb352du", "0x846ca68bu", "16777216.0", "17.31", "29.77", "0.65", "0.35", "2.37", "1.7", "11.3", "6.28318530717959", "0.05"]:
    check(f"constant {const} in HLSL and C#", const in region and (const in cs or const.rstrip("u") in cs or const.replace("0x7feb352du", "0x7feb352du") in cs))
for fn in ["SpFrontNoise", "SpFrontTime", "SpFrontThreshold", "SpFrontMask", "SpFrontPoint"]:
    check(f"{fn} exists (HLSL)", f"float {fn}(" in region or f"bool {fn}(" in region)
check("the front region has no Fetch / textures (self contained)", not re.search(r"\bFetch\w*\s*\(|Texture2D|SamplerState|\be\.|\bt\.", region))
gen = read("Native/SceneRenderer/Shaders/SparkyFront.gen.h")
check("SparkyFront.gen.h carries the region", "SpFrontPoint" in gen and "@front-end" not in gen)

# 2. Python port of the C# maths (same as PictureFront.cs)
M = 0xFFFFFFFF
def h2(x, y):
    h = ((x & M) * 73856093 & M) ^ ((y & M) * 19349663 & M) ^ 0x9E3779B9
    h ^= h >> 16; h = h * 0x7feb352d & M; h ^= h >> 15; h = h * 0x846ca68b & M; h ^= h >> 16
    return (h >> 8) / 16777216.0
def vnoise(px, py):
    fx, fy = math.floor(px), math.floor(py); x, y = px - fx, py - fy
    x = x * x * (3 - 2 * x); y = y * y * (3 - 2 * y); ix, iy = int(fx), int(fy)
    a, b, c, d = h2(ix, iy), h2(ix + 1, iy), h2(ix, iy + 1), h2(ix + 1, iy + 1)
    top = a + (b - a) * x; bot = c + (d - c) * x
    return top + (bot - top) * y
def noise(u, v, asp, scale, seed):
    px, py = u * asp * scale, v * scale; ox, oy = seed * 17.31, seed * 29.77
    return vnoise(px + ox, py + oy) * 0.65 + vnoise(px * 2.37 + ox * 1.7 + 11.3, py * 2.37 + oy * 1.7 + 11.3) * 0.35
sat = lambda x: min(1.0, max(0.0, x))
def base(u, v, asp, mode, ang):
    px, py = (u - 0.5) * asp, v - 0.5
    if mode == 3:
        rmax = 0.5 * math.hypot(asp, 1); r = sat(math.hypot(px, py) / rmax)
        return r if math.cos(ang) >= 0 else 1 - r
    dx, dy = math.cos(ang), math.sin(ang); h = 0.5 * (abs(dx) * asp + abs(dy))
    return sat((px * dx + py * dy + h) / (2 * h))
def ftime(u, v, asp, mode, ang, rough, scale, seed): return sat(base(u, v, asp, mode, ang) * (1 - rough) + noise(u, v, asp, scale, seed) * rough)
def thr(p, s): return sat(p) * (1 + 2 * s) - s
def ss(a, b, x): t = sat((x - a) / (b - a)); return t * t * (3 - 2 * t)
def mask(u, v, asp, mode, ang, rough, scale, seed, p, soft):
    s = max(soft, 0.001); return ss(-s, s, thr(p, s) - ftime(u, v, asp, mode, ang, rough, scale, seed))
def point(T, q, asp, mode, ang, rough, scale, seed):
    keep = max(1 - rough, 0.05); b = sat((T - 0.5 * rough) / keep)
    if mode == 3:
        rmax = 0.5 * math.hypot(asp, 1); a = q * 2 * math.pi; cx, cy = math.cos(a), math.sin(a); inw = math.cos(ang) < 0
        def uv(bb):
            rr = 1 - bb if inw else bb
            return 0.5 + cx * rr * rmax / asp, 0.5 + cy * rr * rmax
        for _ in range(4):
            u, v = uv(b); b = sat((T - noise(u, v, asp, scale, seed) * rough) / keep)
        u, v = uv(b)
    else:
        dx, dy = math.cos(ang), math.sin(ang); nx, ny = -dy, dx
        h = 0.5 * (abs(dx) * asp + abs(dy)); hn = 0.5 * (abs(nx) * asp + abs(ny)); perp = (q * 2 - 1) * hn
        def uv(bb):
            al = bb * 2 * h - h
            return (dx * al + nx * perp) / asp + 0.5, dy * al + ny * perp + 0.5
        for _ in range(4):
            u, v = uv(b); b = sat((T - noise(u, v, asp, scale, seed) * rough) / keep)
        u, v = uv(b)
    return (0 <= u <= 1 and 0 <= v <= 1), u, v

CASES = [(1, 0, 0, 5, 0, 16 / 9), (1, math.pi / 2, 0, 5, 3, 1), (2, 0.6, 0.35, 5, 12, 16 / 9), (2, 3.4, 0.85, 9, 99, 9 / 16), (3, 0, 0.2, 6, 7, 16 / 9), (3, math.pi, 0.5, 4, 40, 4 / 3)]
for mode, ang, rough, scale, seed, asp in CASES:
    tag = f"mode {mode} angle {ang:.1f} rough {rough:.2f}"
    m0 = max(mask(i / 20, j / 20, asp, mode, ang, rough, scale, seed, 0, 0.05) for i in range(21) for j in range(21))
    m1 = min(mask(i / 20, j / 20, asp, mode, ang, rough, scale, seed, 1, 0.05) for i in range(21) for j in range(21))
    check(f"{tag}: progress 0 = whole, 1 = gone", m0 < 1e-4 and m1 > 1 - 1e-4, f"{m0:.5f} {m1:.5f}")
    mono = True
    for i in range(80):
        u, v = (i * 0.173) % 1, (i * 0.311) % 1; last = 0
        for s in range(41):
            m = mask(u, v, asp, mode, ang, rough, scale, seed, s / 40, 0.08)
            if m < last - 1e-9: mono = False
            last = m
    check(f"{tag}: monotonic in progress", mono)
    worst, inside, total, errs = 0.0, 0, 0, []
    for t in range(1, 20):
        for q in range(16):
            T, qq = t / 20, (q + 0.5) / 16; total += 1
            ok, u, v = point(T, qq, asp, mode, ang, rough, scale, seed)
            if not ok: continue
            inside += 1; e = abs(ftime(u, v, asp, mode, ang, rough, scale, seed) - T); errs.append(e); worst = max(worst, e)
    errs.sort(); med = errs[len(errs) // 2] if errs else 1.0
    # a ragged front (rough > 0) is a noisy surface: 4 fixed-point steps land NEAR it (median small, worst bounded); rough 0 is exact. Points outside the picture are rejected (the emitter skips them).
    check(f"{tag}: points on the front are on it", (worst <= 1e-3 if rough <= 0 else (med <= 0.1 and worst <= 0.35)) and inside >= 10, f"median {med:.4f} worst {worst:.4f} inside {inside}/{total}")

# 3. the effect, the emitter, the recipes, the presets
eff = json.loads(read("Effects/Particles/dissolvefront.speffect"))
names = [p["name"] for p in eff["params"]]
check("dissolvefront has the parameters the recipe sets", all(n in names for n in ["Edge", "Progress", "Mode", "Direction", "Roughness", "Scale", "Seed", "Softness", "Invert"]), str(names))
src = read("Effects/Particles/dissolvefront.hlsl")
check("dissolvefront uses SpFrontMask", "SpFrontMask" in src and "SpFront" in src)
rec = read("Features/Panels/ScriptPanel/Api/RecipesApi.cs")
for key in ['.Set("mode"', '.Set("direction"', '.Set("roughness"', '.Set("scale"', '.Set("seed"', '.Set("softness"', '.Set("invert"', 'Key("progress"', "ChangeTracker.Track"]:
    check(f"recipe uses {key}", key in rec)
check("recipe: one undo scope per recipe (Disintegrate / Assemble share Build; Parallax, Stage 10, has its own)", rec.count("ChangeTracker.Track(") == 2 and rec.split("private ClipHandle Build")[1].split("EnsureCamera")[0].count("ChangeTracker.Track(") == 1)
for pid in ["dust-snap", "ember-burn", "spark-assemble"]:
    d = json.loads(read(f"Particles/Picture/{pid}.spparticle"))
    s = d["settings"]
    check(f"preset {pid}: Picture shape, dense, within the caps", s.get("shape") in ("Picture", 8) and 1000 <= s["rate"] <= 200000 and s["maxParticles"] <= 500000, f"{s.get('shape')} {s['rate']} {s['maxParticles']}")
check("kill switch documented in the renderer", "SPARKYEDIT_FX_PICTURE_PARTICLES" in read("Native/SceneRenderer/Shaders/SparkyStdUse.h"))
check("--fx-front-test wired", "FrontSelfTest" in read("Program.cs"))

print("\nALL PASSED" if not FAILS else f"\n{len(FAILS)} FAILED: {FAILS}")
sys.exit(1 if FAILS else 0)
