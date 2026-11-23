"""Static checks for Stage 07 (backdrop access): the layout in both heads, the helper block, the marker plumbing, the capture wiring in the canvas pass, the C# flag, the four showcase effects and the kill switch.
A numeric emulation checks the picture -> canvas mapping (Jacobian) and the rectangle grouping rules. Nothing is compiled or rendered here (DXC, the compiler and the app are Windows side, see docs/vfx-unlock/reports/stage-07.md).
Run: python tests/test_backdrop.py"""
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
pipe  = rd("Native/SceneRenderer/Pipelines/EffectPipeline.cpp")
lay   = rd("Native/SceneRenderer/Api/Layers.cpp")
types = rd("Native/SceneRenderer/Internal/Types.h")
ctx   = rd("Native/SceneRenderer/Internal/RendererContext.h")
tex   = rd("Native/SceneRenderer/Frame/EffectTextures.cpp")
bd    = rd("Native/SceneRenderer/Frame/Backdrop.cpp")
canv  = rd("Native/SceneRenderer/Frame/RenderCanvas.cpp")
cmake = rd("Native/SceneRenderer/CMakeLists.txt")
lib   = rd("Features/Panels/EffectsPanel/EffectLibrary.cs")

# ---- layout
check("g_AuxBackdrop declared in BOTH heads", layer.count("Texture2D g_AuxBackdrop;") == 2)
check("SparkyFxKeep keeps it alive in both heads", layer.count("g_AuxBackdrop.SampleLevel(g_Sampler, float2(0, 0), 0)") == 2)
check("it is a DYNAMIC variable of the layer layout", '"g_AuxBackdrop", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC' in tex)
check("every binding starts with the placeholder", "BindBackdrop(srb, nullptr)" in tex)
check("BindBackdrop declared + defined", "void BindBackdrop(" in ctx and "void SRRenderer::BindBackdrop(" in tex)
check("no other shader family declares its own copy", all("g_AuxBackdrop" not in rd("Native/SceneRenderer/Shaders/" + f) for f in ["BlurShaders.h", "MultiPassShaders.h"]))

# ---- helper block
block = layer[layer.index("kPSBackdropDecl"):]
block = block[:block.index(')";')]
check("kPSBackdropDecl has the API", all(re.search(r"\b" + f + r"\s*\(", block) for f in ["HasBackdrop", "FetchBackdrop", "FetchBackdropBlur", "PictureToCanvas", "SparkyBackdropInit", "SparkyBackdropAt"]))
check("derivatives only in SparkyBackdropInit (uniform control flow at the top of main)", block.count("ddx(") == 1 and block.count("ddy(") == 1)
check("every lookup is gated by HasBackdrop (g_TParams.z)", block.count("g_TParams.z > 0.5") >= 3)
check("the block is added only for the marker, in every preamble", "SparkySourceUsesBackdrop" in pipe and pipe.count("backdrop ? SparkyBackdropText()") == 2 and "bd ? SparkyBackdropText()" in pipe)
check("the init call is generated for the solo build and the chain build", pipe.count("SparkyBackdropInitCall(mpSpace)") == 2)
check("layer / pair transitions never get it", "SparkyBackdrop" not in rd("Native/SceneRenderer/Pipelines/TransitionPipeline.cpp"))
check("kill switch SPARKYEDIT_FX_BACKDROP", "SPARKYEDIT_FX_BACKDROP" in use and "SparkyBackdropEnabled()" in canv)
check("marker + reach parsed at registration", "UsesBackdrop" in types and "SparkyBackdropReachOf(source)" in lay and "fx.UsesBackdrop" in lay)

# ---- host
check("Backdrop.cpp is in CMake", "Frame/Backdrop.cpp" in cmake)
for fn in ["DrawWantsBackdrop", "BackdropReachOf", "BackdropRectOf", "BackdropGroupable", "PlanBackdropGroup", "EnsureBackdropTex", "CaptureBackdrop"]:
    check(f"{fn} declared and defined", fn + "(" in ctx and "SRRenderer::" + fn + "(" in bd)
check("the texture has a full mip chain and the flags GenerateMips needs", "td.MipLevels = 0" in bd and "BIND_RENDER_TARGET" in bd and "MISC_TEXTURE_FLAG_GENERATE_MIPS" in bd and "GenerateMips(" in bd)
check("the capture resolves MSAA first and copies a box", "ResolveTextureSubresource(CanvasMS, CanvasRT" in bd and "pSrcBox" in bd)
check("the canvas pass captures before the pipeline is set and binds the canvas again", canv.index("CaptureBackdrop(uni)") < canv.index("Ctx->SetPipelineState(want);", canv.index("CaptureBackdrop(uni)")) and "the canvas again (CaptureBackdrop unbound it" in canv)
check("binds before Commit and clears after Draw", canv.index("BindBackdrop(srb, bdTex)") < canv.index("Ctx->CommitShaderResources(srb, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);\n        DrawAttribs da;\n        da.NumVertices = 6;\n        Ctx->Draw(da);\n        if (!transOn && fxKept.any())\n            ClearDrawAux") and "BindBackdrop(srb, nullptr)" in canv)
check("constants: TIn rect, Trans.zw canvas size, TParams.z = 1", all(t in canv for t in ["cb->TIn[0]    = (float)bdRect.X0", "cb->Trans[2]  = (float)RtW", "cb->TParams[2] = 1.f"]))
for why in ["inside a transition", "the layer has a blend mode", "a picture of the 3D scene / the scene view", "a clip of a pair transition", "the backdrop effect is not in the layer's last pass", "SPARKYEDIT_FX_BACKDROP=off"]:
    check(f"the report says why: {why}", why in canv)
check("report line B", '"B draw=%d backdrop=%s' in canv)
check("frame counters reset", "BackdropCopies = BackdropShared = BackdropPixels = 0;" in canv)
check("braces balance in the touched files", all(rd(f).count("{") == rd(f).count("}") for f in ["Native/SceneRenderer/Frame/Backdrop.cpp", "Native/SceneRenderer/Frame/RenderCanvas.cpp", "Native/SceneRenderer/Frame/EffectTextures.cpp"]))

# ---- C#
check("EffectLibrary: BackdropMarker + NeedsBackdrop", "BackdropMarker" in lib and "NeedsBackdrop" in lib)
check("Effect Controls badge", "uses backdrop" in rd("Features/Panels/EffectControlsPanel/View/EffectSectionView.cs"))
check("preview rig for backdrop effects", "TryRenderBackdrop" in rd("Features/Panels/EffectsPanel/EffectPreviewRenderer.cs") and "BackdropPanel" in rd("Features/Mcp/Creator/PreviewPictures.cs"))
check("guide section 2f", "2f. BACKDROP" in rd("Features/Mcp/Creator/CreatorGuide.cs"))

# ---- showcase effects
d = ROOT / "Effects" / "Backdrop"
effects = sorted(d.glob("*.speffect"))
check("four showcase effects", [f.stem for f in effects] == ["glasscard", "heathaze", "lightwrap", "refracttitle"])
for f in effects:
    j = json.loads(f.read_text(encoding="utf-8"))
    src = (d / j["shader"]).read_text(encoding="utf-8")
    code = strip(src)
    floats, aligned = 0, True
    for p in j["params"]:
        t = p.get("type", "number")
        w = {"number": 1, "color": 4, "point": 2}[t]
        if t == "color" and floats % 4 != 0: aligned = False
        floats += w
    check(f"{f.stem}: {floats} floats (+ strength) fit in 15, colours aligned", floats <= 15 and aligned)
    check(f"{f.stem}: has Effect(EffectInput e)", "float4 Effect(EffectInput e)" in code)
    check(f"{f.stem}: marker + degrades without a backdrop", "sparky:backdrop" in src and re.search(r"HasBackdrop\(\)\s*<\s*0\.5\)\s*return e\.color", code) is not None)
    check(f"{f.stem}: reach declared", re.search(r"sparky:backdrop-reach \d+", src) is not None)
    check(f"{f.stem}: reads the backdrop", "FetchBackdrop" in code)
    check(f"{f.stem}: loops have constant bounds", all(re.search(r"<\s*\d+\s*;", m) for m in re.findall(r"for\s*\([^)]*\)", code)))
    check(f"{f.stem}: description names the placement", "LAST" in j["description"])
other = [p for p in (ROOT / "Effects").rglob("*.hlsl") if "Backdrop" not in p.parts]
check("no other effect carries the marker (zero change for old content)", all("sparky:backdrop" not in p.read_text(encoding="utf-8") for p in other))

# ---- mapping emulation: the Jacobian of picture uv -> canvas pixels
def jac(uv_of_px, px):
    e = 1.0
    a = [uv_of_px((px[0]+e, px[1]))[i] - uv_of_px(px)[i] for i in range(2)]
    b = [uv_of_px((px[0], px[1]+e))[i] - uv_of_px(px)[i] for i in range(2)]
    det = a[0]*b[1] - b[0]*a[1]; k = 1/det
    return (b[1]*k, -b[0]*k, -a[1]*k, a[0]*k)
def to_canvas(uv_of_px, px, uv):
    J = jac(uv_of_px, px); u0 = uv_of_px(px); d = (uv[0]-u0[0], uv[1]-u0[1])
    return (px[0] + J[0]*d[0] + J[1]*d[1], px[1] + J[2]*d[0] + J[3]*d[1])
ang = 0.5; s = 300.0; c0 = (640.0, 360.0)
def uv_of_px(p):  # a layer scaled by 300 px and rotated: uv = R^-1 (p - c) / s + 0.5
    x, y = p[0]-c0[0], p[1]-c0[1]
    return ((math.cos(ang)*x + math.sin(ang)*y)/s + 0.5, (-math.sin(ang)*x + math.cos(ang)*y)/s + 0.5)
def px_of_uv(u):
    x, y = (u[0]-0.5)*s, (u[1]-0.5)*s
    return (c0[0] + math.cos(ang)*x - math.sin(ang)*y, c0[1] + math.sin(ang)*x + math.cos(ang)*y)
got = to_canvas(uv_of_px, (700.0, 400.0), (0.2, 0.9)); want = px_of_uv((0.2, 0.9))
check("rotated + scaled layer: PictureToCanvas is exact (affine)", abs(got[0]-want[0]) < 1e-6 and abs(got[1]-want[1]) < 1e-6)
same = to_canvas(uv_of_px, (700.0, 400.0), uv_of_px((700.0, 400.0)))
check("the shaded pixel maps to itself", abs(same[0]-700) < 1e-9 and abs(same[1]-400) < 1e-9)

# ---- grouping rule emulation (the same rules as PlanBackdropGroup)
def group(rects):
    u = rects[0]; chosen = [rects[0]]; total = (u[2]-u[0])*(u[3]-u[1])
    for r in rects[1:]:
        if any(r[0] < c[2] and c[0] < r[2] and r[1] < c[3] and c[1] < r[3] for c in chosen): break
        nu = (min(u[0], r[0]), min(u[1], r[1]), max(u[2], r[2]), max(u[3], r[3]))
        t2 = total + (r[2]-r[0])*(r[3]-r[1])
        if (nu[2]-nu[0])*(nu[3]-nu[1])*2 > t2*3: break
        chosen.append(r); total = t2; u = nu
    return len(chosen)
check("two panels side by side share one copy", group([(0, 0, 400, 300), (420, 0, 820, 300)]) == 2)
check("overlapping panels do not", group([(0, 0, 400, 300), (300, 100, 700, 400)]) == 1)
check("far apart panels (loose union) do not", group([(0, 0, 200, 200), (1700, 900, 1900, 1080)]) == 1)

print("\nall passed" if not fails else f"\n{len(fails)} FAILED")
raise SystemExit(1 if fails else 0)
