"""Static checks for Stage 06 (multi pass effects): the planner node, the C API vs the P/Invoke layout, the pass table rules (a Python mirror of EffectPasses.Parse), the generated sub-pass shader pieces,
the showcase effects (every pass table is valid, every entry exists, no Effect function, markers) and the plumbing (kill switch, report fields, CMake).
Run: python tests/test_multipass.py   (nothing is compiled or rendered here: DXC and the app are Windows side, see docs/vfx-unlock/reports/stage-06.md)"""
import json, re, pathlib

ROOT = pathlib.Path(__file__).resolve().parent.parent
fails = []
def check(name, ok):
    print(("ok   " if ok else "FAIL ") + name)
    if not ok:
        fails.append(name)
def rd(p): return (ROOT / p).read_text(encoding="utf-8")
def strip(s): return re.sub(r"//[^\r\n]*", "", re.sub(r"/\*.*?\*/", " ", s, flags=re.S))

hdr   = rd("Native/SceneRenderer/SceneRenderer.h")
lay   = rd("Native/SceneRenderer/Api/Layers.cpp")
types = rd("Native/SceneRenderer/Internal/Types.h")
ctx   = rd("Native/SceneRenderer/Internal/RendererContext.h")
pipe  = rd("Native/SceneRenderer/Pipelines/EffectPipeline.cpp")
mpcpp = rd("Native/SceneRenderer/Frame/MultiPass.cpp")
mph   = rd("Native/SceneRenderer/Shaders/MultiPassShaders.h")
pexec = rd("Native/SceneRenderer/Frame/PassExecutor.cpp")
inl   = rd("Native/SceneRenderer/Frame/InlinePasses.cpp")
canv  = rd("Native/SceneRenderer/Frame/RenderCanvas.cpp")
plan  = rd("Native/SceneRenderer/Frame/ChainPlanner.cpp")
cmake = rd("Native/SceneRenderer/CMakeLists.txt")
dil   = rd("PlaybackPipeline/GpuRendering/DiligentRenderer.cs")
lib   = rd("Features/Panels/EffectsPanel/EffectLibrary.cs")
cs    = rd("Features/Panels/EffectsPanel/EffectPasses.cs")
mcp   = rd("Features/Mcp/McpCreate.cs")
guide = rd("Features/Mcp/Creator/CreatorGuide.cs")

# ---- native plumbing
check("planner: multi pass node", "c.SubPasses > 0" in plan and "IsMulti" in plan and "IsMulti)" in plan)
check("SR_RegisterEffectPasses declared + defined", "SR_API int  SR_RegisterEffectPasses" in hdr and "SR_API int SR_RegisterEffectPasses(" in lay)
st = re.search(r"struct SRPassDesc\s*\{(.*?)\};", hdr, re.S).group(1)
fields = re.findall(r"(const char\*|float|int)\s+(\w+)(\[\d\])?;", st)
check("SRPassDesc layout = Name, Entry, Scale, Input, ExtraCount, Extra[3], Format", [(t, n, a) for t, n, a in fields] == [("const char*", "Name", ""), ("const char*", "Entry", ""), ("float", "Scale", ""), ("int", "Input", ""), ("int", "ExtraCount", ""), ("int", "Extra", "[3]"), ("int", "Format", "")])
nat = re.search(r"struct NativePassDesc\s*\{(.*?)\}", dil, re.S).group(1)
check("C# NativePassDesc mirrors it (IntPtr, IntPtr, float, int, int, int x3, int)", re.findall(r"public (\w+) (.*?);", nat) == [("IntPtr", "Name"), ("IntPtr", "Entry"), ("float", "Scale"), ("int", "Input"), ("int", "ExtraCount"), ("int", "Extra0, Extra1, Extra2"), ("int", "Format")])
check("P/Invoke SR_RegisterEffectPasses + entry point fallback", "static extern int SR_RegisterEffectPasses(IntPtr renderer, int effect, [In] NativePassDesc[] passes, int count)" in dil and "s_multiPassEntryPoint" in dil)
check("registered right after the source", dil.index("SR_RegisterEffectShader(_handle") < dil.index("RegisterEffectPasses(def)"))
check("marker -> failed until the table arrives", "fx.Failed = true; // until a valid pass table arrives" in lay)
check("no warm up build for a multi pass effect", "!fx.GpuGaussian && !fx.MultiPass" in lay)
check("SubPass / MultiWork / MultiPassResult in Types.h", all(x in types for x in ["struct SubPass", "struct MultiWork", "struct MultiPassResult", "std::vector<SubPass>  Passes;"]))
check("kMax 8 matches C# MaxPasses", "kMax = 8" in types and "MaxPasses = 8" in cs)
check("context declares the node API", all(x in ctx for x in ["RunMultiPassNode", "GetSubPassPso", "TrimMultiWorks", "MultiWorkBytes", "MultiNodeEstimate", "FormatPlanNamed", "TEXTURE_FORMAT offscreenFormat"]))
check("CMake builds MultiPass.cpp + header", "Frame/MultiPass.cpp" in cmake and "Shaders/MultiPassShaders.h" in cmake)
check("kill switch SPARKYEDIT_FX_MULTIPASS_EFFECTS", "SPARKYEDIT_FX_MULTIPASS_EFFECTS" in pipe and "MultiPassEffectsEnabled()" in mpcpp)
check("last sub-pass: strength + mask, RGBA16F; earlier may be R11G11B10F", "SparkyMaskCoverage(e)" in pipe and "TEX_FORMAT_R11G11B10_FLOAT" in pipe and "sp.Format == 1 && !last" in pipe)
check("HDR fetch always on for sub-passes", "const bool linear = true" in pipe)
check("every pass cached under mp:<effect>#<pass>", '"mp:" + std::to_string(effect)' in pipe)
check("sub-pass macros: SPARKY_PASS_<NAME> for all, SPARKY_EXTRA0..2", "SPARKY_PASS_" in pipe and "SPARKY_EXTRA" in pipe and "SPARKY_EXTRA0" in mph and "SPARKY_EXTRA2" in mph)
check("extras travel as g_TexB, g_TexC, g_AuxMatte", "g_TexB.SampleLevel" in mph and "g_TexC.SampleLevel" in mph and "g_AuxMatte.SampleLevel" in mph)
check("executor + inline path run nodes", "RunMultiPassNode" in pexec and "RunMultiPassNode" in inl and "TrimMultiWorks()" in pexec)
check("nodes are not pool passes", "IsHost || Plan.Passes[i].IsMulti" in pexec)
check("report: plan names + M line fields", "FormatPlanNamed" in canv and "FormatPlanNamed" in inl and "multi=%d multiSub=%d" in canv and "multi=%d multiSub=%d" in inl)
check("report buffers grown (480)", "ml[480]" in canv and "ml[480]" in inl)
check("pool KB counts the nodes", "MultiWorkBytes()" in pexec)
check("static cache skips layers with a node (host flag)", "pass.IsHost || pass.IsMulti" in pexec)

# ---- C# rules (EffectPasses.Parse mirrored)
def parse(passes, src):
    errs = []
    if len(passes) > 8: return ["too many"]
    if "sparky:pad" in src: return ["pad"]
    maxx = 2 if "sparky:matte" in src else 3
    code = strip(src)
    seen = {}
    for i, p in enumerate(passes):
        n, e = p.get("name", ""), p.get("entry", "")
        if not re.fullmatch(r"[A-Za-z][A-Za-z0-9_]*", n or ""): errs.append(f"{i}: name"); continue
        if n.lower() in seen: errs.append(f"{i}: dup"); continue
        if not re.search(r"\bfloat4\s+" + re.escape(e) + r"\s*\(", code): errs.append(f"{i}: entry {e}"); continue
        sc = p.get("scale", 1.0)
        if not (0.0625 <= sc <= 1.0): errs.append(f"{i}: scale")
        inp = p.get("input", "source")
        if inp.lower() != "source" and inp.lower() not in seen: errs.append(f"{i}: input")
        ex = p.get("extra", [])
        if len(ex) > maxx or any(x.lower() not in seen for x in ex) or len(set(ex)) != len(ex): errs.append(f"{i}: extra")
        seen[n.lower()] = i
    return errs
check("rules: good table", parse([{"name": "a", "entry": "A"}, {"name": "b", "entry": "B", "input": "a", "extra": ["a"]}], "float4 A(EffectInput e){return e.color;} float4 B(EffectInput e){return e.color;}") == [])
src2 = "float4 A(EffectInput e){return e.color;}"
check("rules: forward input refused", parse([{"name": "a", "entry": "A", "input": "b"}], src2) != [])
check("rules: missing entry refused", parse([{"name": "a", "entry": "Nope"}], src2) != [])
check("rules: scale out of range refused", parse([{"name": "a", "entry": "A", "scale": 2}], src2) != [] and parse([{"name": "a", "entry": "A", "scale": 0.01}], src2) != [])
check("rules: 4 extras refused", parse([{"name": f"p{i}", "entry": "A"} for i in range(4)] + [{"name": "z", "entry": "A", "extra": ["p0", "p1", "p2", "p3"]}], src2) != [])
check("rules: entry in a comment does not count", parse([{"name": "a", "entry": "B"}], "// float4 B(EffectInput e)\n" + src2) != [])
check("rules: 9 passes refused, sparky:pad refused", parse([{"name": f"p{i}", "entry": "A"} for i in range(9)], src2) != [] and parse([{"name": "a", "entry": "A"}], "// sparky:pad\n" + src2) != [])
check("C# mirrors the same errors (named pass, earlier-only, scale, extras, pad)", all(x in cs for x in ["must be \\\"source\\\" or an EARLIER pass", "\\\"scale\\\" must be between", "at most {maxExtras}", "cannot carry sparky:pad", "the shader does not define float4"]))
check("EffectLibrary: parse, marker, no strength wrapper, project JSON", all(x in lib for x in ["EffectPasses.Parse(o[\"passes\"], source)", "EffectPasses.Marker", "!IsMultiPass ? WithStrength(Shader, HasMask)", "EffectPasses.ToJson(Passes)"]))
check("MCP: passes in the schema and accepted without Effect()", '"passes": { "type": "array"' in mcp and 'def["passes"] == null && !Regex.IsMatch' in mcp)
check("guide has the MULTI PASS section", "2e. MULTI PASS EFFECTS" in guide and "FetchPass(SPARKY_PASS_" in guide)

# ---- showcase
d = ROOT / "Effects" / "Multipass"
effects = sorted(d.glob("*.speffect"))
check("four showcase effects", [f.stem for f in effects] == ["anamorphic", "bloomhdr", "frostedglass", "lensblur"])
for f in effects:
    j = json.loads(f.read_text(encoding="utf-8"))
    src = (d / j["shader"]).read_text(encoding="utf-8")
    code = strip(src)
    p = j["passes"]
    check(f"{f.stem}: valid pass table", parse(p, src) == [])
    check(f"{f.stem}: no Effect function, last pass reads source, description + category", not re.search(r"\bfloat4\s+Effect\s*\(", code) and p[-1].get("input", "source") == "source" and len(j["description"]) > 80 and j["category"])
    check(f"{f.stem}: last pass is rgba16f", p[-1].get("format", "rgba16f") == "rgba16f")
    check(f"{f.stem}: loops are unrolled or absent", all("[unroll]" in l for l in code.splitlines() if re.search(r"\bfor\s*\(", l)) )
    used = set(re.findall(r"SPARKY_PASS_([A-Z0-9_]+)", code))
    check(f"{f.stem}: every SPARKY_PASS_ it names is a pass", used <= {x["name"].upper() for x in p})
    used_params = len(j["params"])
    check(f"{f.stem}: params fit", used_params <= 15)
    # every extra of a pass is read by the entry it runs (or the pass is named in the file)
    check(f"{f.stem}: markers (sparky:multipass)", "sparky:multipass" in src)

print("\n%d check(s) failed" % len(fails) if fails else "\nall passed")
raise SystemExit(1 if fails else 0)
