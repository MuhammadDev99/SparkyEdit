"""Static checks for Stage 03 (pair transitions): the content files, the HLSL contract, the native/C# wiring. Run: python tests/test_pair_transitions.py
Compiling the HLSL needs the engine's shader compiler (SparkyEdit.exe --fx-compile-test); this catches the mistakes that do not."""
import json, re, sys, pathlib

ROOT = pathlib.Path(__file__).resolve().parent.parent
fails = []
def check(name, ok):
    print(("ok   " if ok else "FAIL ") + name)
    if not ok:
        fails.append(name)

def strip_comments(s):
    return re.sub(r"//[^\r\n]*", "", s)

pair_dir = ROOT / "Transitions" / "Pair"
files = sorted(pair_dir.glob("*.sptrans"))
check("six showcase pair transitions (4 of Stage 03, filmburn and leakflash of Stage 04)", len(files) == 6)
ids = set()
std = (ROOT / "Native/SceneRenderer/Shaders/SparkyStd.hlsl").read_text(encoding="utf-8") + (ROOT / "Native/SceneRenderer/Shaders/SparkyStdTex.hlsl").read_text(encoding="utf-8")
std_funcs = set(re.findall(r"^\s*(?:float\d?x?\d?|int|void)\s+(Sp\w+)\s*\(", std, re.M))
for f in files:
    o = json.loads(f.read_text(encoding="utf-8"))
    name = o["id"]
    ids.add(name)
    check(f"{name}: mode pair", o.get("mode") == "pair")
    check(f"{name}: description present", len(o.get("description", "")) > 40)
    check(f"{name}: at most 15 params", len(o.get("params", [])) <= 15)
    for p in o.get("params", []):
        if p.get("type") == "dropdown":
            check(f"{name}/{p['name']}: dropdown has >= 2 choices and a default in range", len(p["choices"]) >= 2 and 0 <= p.get("default", 0) < len(p["choices"]))
        else:
            check(f"{name}/{p['name']}: default inside min..max", p["min"] <= p["default"] <= p["max"])
    hlsl = (f.parent / o["shader"]).read_text(encoding="utf-8")
    code = strip_comments(hlsl)
    check(f"{name}: defines Transition(PairInput t)", re.search(r"\bfloat4\s+Transition\s*\(\s*PairInput\s+\w+\s*\)", code) is not None)
    check(f"{name}: does not use TransitionInput / Fetch(", "TransitionInput" not in code and not re.search(r"(?<![A-Za-z])Fetch\s*\(", code))
    check(f"{name}: braces balance", code.count("{") == code.count("}") and code.count("(") == code.count(")"))
    used = set(re.findall(r"\b(Sp[A-Z]\w*)\s*\(", code))
    check(f"{name}: library calls exist ({', '.join(sorted(used - std_funcs)) or 'all'})", used <= std_funcs)
    check(f"{name}: does not redefine Sp names", not re.search(r"\b(?:float\d?|int)\s+Sp\w+\s*\(", code))
    # parameters read by the shader must exist
    reads = set(re.findall(r"t\.(values\d?)\.(\w)", code))
    n = len(o.get("params", []))
    for v, c in reads:
        idx = {"values": 0, "values2": 4, "values3": 8, "values4": 12}[v] + "xyzw".index(c)
        check(f"{name}: reads {v}.{c} which is a declared parameter", idx < n)
check("showcase ids are unique and not existing ids", len(ids) == 6 and not (ids & {"crossdissolve", "wipe", "glitch"}))

ls = (ROOT / "Native/SceneRenderer/Shaders/LayerShaders.h").read_text(encoding="utf-8")
for sym in ("struct PairInput", "float4 FetchFrom(", "float4 FetchTo(", "PairInput MakePairInput(", "kPSPairDecl", "kPSPairMain", "kPSPairFallbackSource"):
    check(f"LayerShaders.h has {sym}", sym in ls)
check("pair decl uses SampleLevel (no derivative inside a branch)", "g_TexA.SampleLevel" in ls and "g_TexB.SampleLevel" in ls)
check("pair fallback defines Transition(PairInput", re.search(r"kPSPairFallbackSource[^;]*Transition\(PairInput", ls, re.S) is not None)

nat = {p: (ROOT / "Native/SceneRenderer" / p).read_text(encoding="utf-8") for p in (
    "SceneRenderer.h", "Api/Layers.cpp", "Frame/RenderCanvas.cpp", "Frame/PairComposite.cpp", "Frame/Canvas.cpp", "Pipelines/TransitionPipeline.cpp", "CMakeLists.txt", "Internal/Types.h", "Internal/RendererContext.h")}
check("export declared and defined", "SR_SetLastDrawPairTransition" in nat["SceneRenderer.h"] and "SR_API void SR_SetLastDrawPairTransition" in nat["Api/Layers.cpp"])
check("composite file in CMake", "Frame/PairComposite.cpp" in nat["CMakeLists.txt"])
check("kill switch read", "SPARKYEDIT_FX_PAIR" in nat["Frame/RenderCanvas.cpp"])
check("finishPair called at loop top and at frame end", nat["Frame/RenderCanvas.cpp"].count("finishPair()") >= 2)
check("pair pso + EnsurePair + CompositePair declared", all(s in nat["Internal/RendererContext.h"] for s in ("GetTransitionPairPso", "EnsurePair", "CompositePair")))
check("TransitionEffect keeps PsoPair and it is reset on re-register", "PsoPair" in nat["Internal/Types.h"] and "PsoPair.Release" in nat["Api/Layers.cpp"])
check("all pair texts under the MSVC 16 KB string literal limit", all(len(s) < 15000 for s in re.findall(r'R"\((.*?)\)";', ls, re.S)))

cs = (ROOT / "PlaybackPipeline/GpuRendering/DiligentRenderer.cs").read_text(encoding="utf-8")
check("DllImport matches the native signature (12 args)", re.search(r"SR_SetLastDrawPairTransition\(IntPtr renderer, int effect, int role, int pairId, float progress, float seed, float time, float duration, float aspect, int hasFrom, int hasTo, float\* params16\)", cs) is not None)
check("renderer queues pairs adjacent", "PairDrawOrder(items)" in cs)
check("pair entry point fails soft", "s_pairEntryPoint = false" in cs)
guide = (ROOT / "Features/Mcp/Creator/CreatorGuide.cs").read_text(encoding="utf-8")
check("creator guide teaches pair mode", "PAIR TRANSITIONS" in guide and "FetchFrom" in guide and '"""' not in guide.split('private const string Base = """', 1)[1].rsplit('""";', 1)[0])
mcp = (ROOT / "Features/Mcp/McpCreate.cs").read_text(encoding="utf-8")
check("create_transition schema accepts mode", '"mode": { "type": "string", "enum": ["layer", "pair"]' in mcp)

print("\n%d failed" % len(fails) if fails else "\nall passed")
sys.exit(1 if fails else 0)
