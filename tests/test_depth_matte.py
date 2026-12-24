"""Static checks for Stage 05 (depth and matte inputs): the layout in every head, the helper block, the marker plumbing, the C API and its P/Invoke, the showcase effects, the kill switch,
and a numeric check of the DepthNormal sign convention (emulated in Python, the HLSL is the same arithmetic).
Run: python tests/test_depth_matte.py    (nothing is compiled or rendered here: DXC and the app are Windows side, see docs/vfx-unlock/reports/stage-05.md)"""
import json, re, pathlib, math

ROOT = pathlib.Path(__file__).resolve().parent.parent
fails = []
def check(name, ok):
    print(("ok   " if ok else "FAIL ") + name)
    if not ok:
        fails.append(name)
def rd(p): return (ROOT / p).read_text(encoding="utf-8")
def strip(s): return re.sub(r"//[^\r\n]*", "", s)

layer = rd("Native/SceneRenderer/Shaders/LayerShaders.h")
use   = rd("Native/SceneRenderer/Shaders/SparkyStdUse.h")
lay   = rd("Native/SceneRenderer/Api/Layers.cpp")
hdr   = rd("Native/SceneRenderer/SceneRenderer.h")
types = rd("Native/SceneRenderer/Internal/Types.h")
tex   = rd("Native/SceneRenderer/Frame/EffectTextures.cpp")
dil   = rd("PlaybackPipeline/GpuRendering/DiligentRenderer.cs")

# ---- the layout: both heads that share it, kept alive, dynamic
check("g_AuxDepth + g_AuxMatte declared in BOTH heads", layer.count("Texture2D g_AuxDepth;") == 2 and layer.count("Texture2D g_AuxMatte;") == 2)
check("SparkyFxKeep keeps them alive in both heads", layer.count("g_AuxDepth.SampleLevel(g_Sampler, float2(0, 0), 0)") == 2 and layer.count("g_AuxMatte.SampleLevel(g_Sampler, float2(0, 0), 0)") == 2)
check("both are DYNAMIC variables of the layer layout", '"g_AuxDepth", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC' in tex and '"g_AuxMatte", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC' in tex)
check("every binding starts with placeholders (BindFxTextures -> BindAux)", "BindAux(srb, nullptr, nullptr)" in tex)
check("no other shader family declares its own copy (blur/dof/sky use the head)", all("g_AuxDepth" not in rd("Native/SceneRenderer/Shaders/" + f) for f in ["BlurShaders.h", "DofShaders.h", "SkyShaders.h"]))

# ---- the helper block is added only on a marker
check("kPSAuxDecl has the five functions", all(re.search(r"\b" + f + r"\s*\(", layer) for f in ["HasDepth", "HasMatte", "FetchDepth", "FetchMatte", "DepthNormal"]))
check("DepthNormal has both overloads", "float3 DepthNormal(float2 uv, float relief)" in layer and "float3 DepthNormal(float2 uv) {" in layer)
check("the block is built only for a marker (SparkySourceUsesAux)", "SparkySourceUsesAux" in rd("Native/SceneRenderer/Pipelines/EffectPipeline.cpp") and "chainAux" in rd("Native/SceneRenderer/Pipelines/EffectPipeline.cpp"))
check("pair / layer transitions never get it (contract frozen)", "SparkyAuxText" not in rd("Native/SceneRenderer/Pipelines/TransitionPipeline.cpp"))
check("kill switch SPARKYEDIT_FX_AUX", "SPARKYEDIT_FX_AUX" in use and "SparkyAuxEnabled()" in lay and "SparkyAuxEnabled()" in tex)
check("FetchMatte makes an effect a sampling effect (planner)", "FetchMatte" in rd("Native/SceneRenderer/Frame/ChainPlanner.cpp"))

# ---- C API, P/Invoke
sig = re.search(r"SR_API int SR_SetLastDrawAux\(([^)]*)\)", hdr)
check("SR_SetLastDrawAux declared in SceneRenderer.h and defined in Layers.cpp", bool(sig) and "SR_API int SR_SetLastDrawAux(" in lay)
n_native = len(sig.group(1).split(",")) if sig else -1
imp = re.search(r"private static extern int SR_SetLastDrawAux\(([^)]*)\)", dil)
check("the [DllImport] has the same number of arguments", bool(imp) and len(imp.group(1).split(",")) == n_native)
check("the D3D12 wait and hand back include the aux pictures", "d.AuxFence" in rd("Native/SceneRenderer/Api/D3D12Api.cpp") and "AuxCrossDepth" in rd("Native/SceneRenderer/Api/D3D12Api.cpp"))
check("the pass executor and the canvas pass bind + clear per draw", all(rd(f).count("BindDrawAux") == 1 and rd(f).count("ClearDrawAux") == 1 for f in ["Native/SceneRenderer/Frame/PassExecutor.cpp", "Native/SceneRenderer/Frame/RenderCanvas.cpp"]))
check("g_TParams.xy are written for effect passes (FillAuxConsts)", "FillAuxConsts" in types and "FillAuxConsts(" in rd("Native/SceneRenderer/Frame/PassExecutor.cpp") and "FillAuxConsts(" in rd("Native/SceneRenderer/Frame/RenderCanvas.cpp"))
check("the static result cache keys on the aux pictures", "d.AuxSrcId" in rd("Native/SceneRenderer/Frame/PassExecutor.cpp"))

# ---- C# side
check("effect definition knows its markers", "NeedsDepth" in rd("Features/Panels/EffectsPanel/EffectLibrary.cs") and "NeedsMatte" in rd("Features/Panels/EffectsPanel/EffectLibrary.cs"))
check("LayerDecoder decodes depth at the colour's source seconds on its own owner id", "TryDecodeDepth" in rd("PlaybackPipeline/FrameScheduling/LayerDecoder.cs") and "0x44455054" in rd("PlaybackPipeline/FrameScheduling/LayerDecoder.cs"))
check("the depth lookup ignores the depth view switch (effects use cached depth only)", "TryGetDepthMedia" in rd("Features/Panels/DepthPanel/DepthView.cs"))
check("the renderer hands the picture over per draw", "MarkAux(effects, count)" in dil and dil.count("_auxDepth = items[i].Depth;") == 2)
check("Effect Controls shows the 'uses depth' badge", "uses \" + what" in rd("Features/Panels/EffectControlsPanel/View/EffectSectionView.cs"))

# ---- showcase effects
d = ROOT / "Effects" / "Depth"
effects = sorted(d.glob("*.speffect"))
check("four showcase effects", {"depthfog", "depthglitch", "relight", "subjectglow"}.issubset({f.stem for f in effects}))
for f in effects:
    j = json.loads(f.read_text(encoding="utf-8"))
    src = (d / j["shader"]).read_text(encoding="utf-8")
    code = strip(src)
    floats, aligned = 0, True
    for p in j["params"]:
        t = p.get("type", "number")
        w = {"number": 1, "color": 4, "point": 2, "dropdown": 1, "checkbox": 1}[t]
        if t == "color" and floats % 4 != 0: aligned = False
        if t == "point" and floats % 4 == 3: aligned = False
        floats += w
    check(f"{f.stem}: {floats} floats fit in 16, colours / points not straddling", floats <= 16 and aligned)
    check(f"{f.stem}: has Effect(EffectInput e)", "float4 Effect(EffectInput e)" in code)
    check(f"{f.stem}: marker present", ("sparky:depth" in src) != ("sparky:matte" in src))
    check(f"{f.stem}: degrades without depth / matte", re.search(r"Has(Depth|Matte)\(\)\s*<\s*0\.5\)\s*return e\.color", code) is not None)
    check(f"{f.stem}: description says what it needs", "depth" in j["description"].lower() or "alpha" in j["description"].lower())
other = [p for p in (ROOT / "Effects").rglob("*.hlsl") if "Depth" not in p.parts and p.stem != "lensblur"]  # Stage 06: lensblur optionally reads depth (rack focus)
check("no pre-existing effect carries a depth / matte marker (zero change for old content)", all("sparky:depth" not in p.read_text(encoding="utf-8") and "sparky:matte" not in p.read_text(encoding="utf-8") for p in other))

# ---- DepthNormal sign convention (the same arithmetic as the HLSL, on a synthetic depth picture)
def depth_normal(fd, uv, relief, aspect=16/9):
    h = 1/480; sx = (h/aspect, 0); sy = (0, h)
    def f(dx, dy): return fd((uv[0]+dx, uv[1]+dy))
    l = .5*(f(-sx[0],0)+f(-2*sx[0],0)); r = .5*(f(sx[0],0)+f(2*sx[0],0))
    u = .5*(f(0,-sy[1])+f(0,-2*sy[1])); dn = .5*(f(0,sy[1])+f(0,2*sy[1]))
    k = relief/(3*h); n = ((r-l)*k, -(dn-u)*k, 1.0); m = math.sqrt(sum(c*c for c in n)); return tuple(c/m for c in n)
flat = depth_normal(lambda p: 0.5, (.5,.5), .15)
check("flat depth -> the normal faces the viewer (0, 0, 1)", abs(flat[0]) < 1e-6 and abs(flat[1]) < 1e-6 and abs(flat[2]-1) < 1e-6)
right = depth_normal(lambda p: p[0], (.5,.5), .15)     # far grows to the right: the surface recedes to the right, its normal tilts right
check("far on the right -> normal.x > 0", right[0] > 0.01 and abs(right[1]) < 1e-6)
down = depth_normal(lambda p: p[1], (.5,.5), .15)      # far grows downward (uv y down): the normal tilts DOWN (y is up: negative)
check("far toward the bottom -> normal.y < 0", down[1] < -0.01 and abs(down[0]) < 1e-6)
a = depth_normal(lambda p: p[0], (.5,.5), .15, 16/9); b = depth_normal(lambda p: p[0], (.5,.5), .15, 1.0)
check("a wider picture slopes the same way, the tilt is per picture width (aspect keeps the step square)", a[0] > 0 and b[0] > 0)

print("\nall passed" if not fails else f"\n{len(fails)} FAILED")
raise SystemExit(1 if fails else 0)
