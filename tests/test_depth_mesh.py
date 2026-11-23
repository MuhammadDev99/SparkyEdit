"""Stage 10 static + numeric checks (no GPU, no compiler): python tests/test_depth_mesh.py"""
import re, pathlib, sys
R = pathlib.Path(__file__).resolve().parent.parent
def rd(p): return (R / p).read_text(encoding="utf-8")
ok = 0
def check(c, m):
    global ok
    if not c: print("FAIL:", m); sys.exit(1)
    ok += 1

# exports <-> DllImport
h = rd("Native/SceneRenderer/SceneRenderer.h"); cs = rd("PlaybackPipeline/GpuRendering/DiligentRenderer.cs"); lay = rd("Native/SceneRenderer/Api/Layers.cpp")
for fn, n in (("SR_DepthGridSupported", 1), ("SR_SetLastDrawDepthGrid", 7)):
    check(fn in h and fn in lay, fn + " declared and defined")
    m = re.search(r"extern int " + fn + r"\(([^)]*)\)", cs); check(m is not None, fn + " DllImport")
    check(len(m.group(1).split(",")) == n, fn + " arity")
# kill switch default agrees
check("SPARKYEDIT_FX_DEPTHMESH" in rd("Native/SceneRenderer/Shaders/DepthMeshUse.h") and "SPARKYEDIT_FX_DEPTHMESH" in rd("PlaybackPipeline/SceneComposition/DepthMeshBuilder.cs"), "kill switch in both")
check("Frame/DepthGrid.cpp" in rd("Native/SceneRenderer/CMakeLists.txt"), "cmake")
# transform params
fx = rd("Features/Panels/TimelinePanel/Core/Blueprint/Effects.cs"); sb = rd("PlaybackPipeline/SceneComposition/SceneBuilder.cs")
for k in ("depthMesh", "depthStrength", "depthFocus", "meshResolution", "edgeFill", "edgeCut", "depthSmoothing"):
    check(f'"{k}"' in fx and f'"{k}"' in sb, k + " declared and read")
# grid vertex shader matches the quad's cbuffer
vs = rd("Native/SceneRenderer/Shaders/LayerShaders.h")
a = re.search(r'kVS = R"\((.*?)\)";', vs, re.S).group(1); b = re.search(r'kVSDepthGrid = R"\((.*?)\)";', vs, re.S).group(1)
cb = lambda t: [re.sub(r"//.*", "", l).split() for l in re.search(r"cbuffer Constants\s*\{(.*?)\};", t, re.S).group(1).strip().split("\n")]
check(cb(a) == cb(b), "grid VS cbuffer layout == quad VS")

# numeric port of DepthMeshBuilder.FromDepth cut
def build(d, cols, rows, lh, strength, focus, cut, limit):
    vw = cols + 1
    z = [strength * lh * (v - focus) for v in d]
    idx = []
    if cut:
        for y in range(rows):
            for x in range(cols):
                a_, b_, c_, e_ = y*vw+x, y*vw+x+1, (y+1)*vw+x, (y+1)*vw+x+1
                v = [d[a_], d[b_], d[c_], d[e_]]
                if max(v) - min(v) > limit: continue
                idx += [a_, b_, e_, a_, e_, c_] if (x+y) % 2 == 0 else [a_, b_, c_, b_, e_, c_]
    return z, idx
cols = rows = 4; d = [0.0]*25
for y in range(5):
    for x in range(5): d[y*5+x] = 1.0 if x >= 3 else 0.0   # a step: near on the right
z, idx = build(d, cols, rows, 1.0, 0.3, 0.5, True, 0.08)
check(abs(z[0] + 0.15) < 1e-9 and abs(z[4] - 0.15) < 1e-9, "z mapping (far -0.15, near +0.15)")
check(len(idx) == (16 - 4) * 6, "the 4 cells over the step are cut")
check(all(i < 25 for i in idx), "indices in range")
z, idx = build(d, cols, rows, 1.0, 0.3, 0.5, False, 0.08); check(idx == [], "stretch mode: no list (all cells)")
print("all passed:", ok)
