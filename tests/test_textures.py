"""Static checks for Stage 04 (textures everywhere): the built-in pack, the showcase content, the generated texture helpers, the MCP / guide wiring and the kill switch.
Run: python tests/test_textures.py   (Pillow is used when it is installed, to look at bit depths and sizes; otherwise the PNG headers are read by hand.)
The C# side (path rules, the "textures" argument, copying, .cube LUTs against reference transforms) is `SparkyEdit.exe --tex-test`; compiling the HLSL is `--fx-compile-test` (Stage 00)."""
import json, re, struct, sys, pathlib, subprocess

ROOT = pathlib.Path(__file__).resolve().parent.parent
fails = []
def check(name, ok):
    print(("ok   " if ok else "FAIL ") + name)
    if not ok:
        fails.append(name)

def strip_comments(s):
    return re.sub(r"//[^\r\n]*", "", s)

def png_header(path):
    b = path.read_bytes()[:26]
    return struct.unpack(">IIBB", b[16:26]) if b[:8] == b"\x89PNG\r\n\x1a\n" else None   # width, height, bit depth, colour type

# ------------------------------------------------------------------ the pack
pack = ROOT / "Resources" / "EffectTextures"
expected = {  # folder: (count, width, height, bit depth)
    "bluenoise": (4, 128, 128, 8), "noise": (4, 512, 512, 8), "grain": (8, 1024, 1024, 8), "dust": (6, 1024, 1024, 8),
    "leaks": (6, 512, 288, 16), "burns": (4, 512, 288, 16), "lensdirt": (3, 1024, 576, 8), "bokeh": (6, 128, 128, 8),
}
for folder, (count, w, h, depth) in expected.items():
    files = sorted((pack / folder).glob("*.png"))
    check(f"pack/{folder}: {count} images", len(files) == count)
    heads = [png_header(f) for f in files]
    check(f"pack/{folder}: all {w}x{h}, {depth} bit", all(x and x[:3] == (w, h, depth) for x in heads))
luts = sorted((pack / "luts").glob("*.cube"))
check("pack/luts: six 33 grid looks", [f.stem for f in luts] == ["bleachbypass", "coldnight", "fadedprint", "monocontrast", "tealorange", "warmfilm"]
      and all(re.search(r"^LUT_3D_SIZE 33$", f.read_text(), re.M) for f in luts))
for f in luts:
    rows = [l.split() for l in f.read_text().splitlines() if l and (l[0].isdigit() or l[0] == "-")]
    check(f"pack/luts/{f.stem}: 33^3 entries in 0..1", len(rows) == 33 ** 3 and all(0.0 <= float(v) <= 1.0 for r in rows[::97] for v in r))
check("pack: LICENSES.md names every folder", all(f"`{n}`" in (pack / "LICENSES.md").read_text() for n in list(expected) + ["luts"]))
check("pack: the csproj copies png, cube and md", "EffectTextures\\**\\*.cube" in (ROOT / "SparkyEdit.csproj").read_text() and "EffectTextures\\**\\*.md" in (ROOT / "SparkyEdit.csproj").read_text())
check("csproj copies SparkyStdTex.hlsl for the guide", "Resources\\Shaders\\SparkyStdTex.hlsl" in (ROOT / "SparkyEdit.csproj").read_text())

# ------------------------------------------------------------------ the texture helpers
tex = (ROOT / "Native/SceneRenderer/Shaders/SparkyStdTex.hlsl").read_text(encoding="utf-8")
layer = (ROOT / "Native/SceneRenderer/Shaders/LayerShaders.h").read_text(encoding="utf-8")
std = (ROOT / "Native/SceneRenderer/Shaders/SparkyStd.hlsl").read_text(encoding="utf-8")
tex_funcs = set(re.findall(r"^\s*(?:float\d?|int)\s+(Sp\w+)\s*\(", tex, re.M))
std_funcs = set(re.findall(r"^\s*(?:float\d?x?\d?|int|void)\s+(Sp\w+)\s*\(", std, re.M))
fx_funcs = {"FxTexLod", "FxTexAutoLod", "FxTexSize", "FxTexLayers", "FxMirror", "FxMirror2"}
check("texture helpers exist", {"SpLutAt", "SpLutSize", "SpLut", "SpBlueNoise", "SpTexWrap", "SpTexSlices"} <= tex_funcs)
check("every Fx texture function is in the layer shader text", all(re.search(r"\b" + f + r"\s*\(", layer) for f in fx_funcs))
check("every helper has an @api line", len(re.findall(r"^// @api ", tex, re.M)) == len(tex_funcs))
check("the helper file does not call Fetch", not re.search(r"(?<![A-Za-z])Fetch\s*\(", strip_comments(tex)))
gen = subprocess.run([sys.executable, str(ROOT / "tools/gen_sparky_std.py"), "--check"], capture_output=True, text=True)
check("generated headers are up to date (tools/gen_sparky_std.py --check)", gen.returncode == 0)

# ------------------------------------------------------------------ showcase content
sets_in_pack = set(expected) | {"luts"}
macros_ok = tex_funcs | std_funcs | fx_funcs
showcase = [
    ("Effects/Stylize/lightleak.speffect", "effect"), ("Effects/Stylize/lensdirt.speffect", "effect"), ("Effects/Stylize/filmlook.speffect", "effect"),
    ("Transitions/Pair/filmburn.sptrans", "pair"), ("Transitions/Pair/leakflash.sptrans", "pair"),
]
for rel, kind in showcase:
    f = ROOT / rel
    o = json.loads(f.read_text(encoding="utf-8"))
    name = o["id"]
    hlsl = (f.parent / o["shader"]).read_text(encoding="utf-8")
    code = strip_comments(hlsl)
    check(f"{name}: id matches the file, description is real", name == f.stem and len(o["description"]) > 150)
    texs = o.get("textures", [])
    check(f"{name}: 1 to 4 textures, named folders exist in the pack", 1 <= len(texs) <= 4 and all(t["folder"] in sets_in_pack for t in texs))
    for t in texs:
        macro = "SPARKY_TEX_" + t["name"].upper()
        check(f"{name}: reads {macro}", macro in code)
        kinds = t.get("kind", "images")
        folder_depth = expected.get(t["folder"], (0, 0, 0, 8))[3]
        check(f"{name}/{t['name']}: kind {kinds} fits the files ({folder_depth} bit)", (kinds == "hdr") == (folder_depth == 16) or kinds == "lut")
        if kinds == "hdr" and t["folder"] == "leaks":
            check(f"{name}/{t['name']}: leaks carry gain 4", t.get("gain") == 4)
    used_macros = set(re.findall(r"SPARKY_TEX_([A-Z0-9_]+)", code))
    check(f"{name}: every macro it reads is declared", used_macros <= {t["name"].upper() for t in texs})
    used = set(re.findall(r"\b(Sp[A-Z]\w*)\s*\(", code))
    check(f"{name}: library calls exist ({', '.join(sorted(used - macros_ok)) or 'all'})", used <= macros_ok)
    check(f"{name}: braces balance, does not define Sp names", code.count("{") == code.count("}") and not re.search(r"\b(?:float\d?|int)\s+Sp\w+\s*\(", code))
    if kind == "pair":
        check(f"{name}: mode pair, defines Transition(PairInput)", o.get("mode") == "pair" and re.search(r"\bfloat4\s+Transition\s*\(\s*PairInput\s+\w+\s*\)", code) is not None)
        n = len(o.get("params", []))
        reads = set(re.findall(r"t\.(values\d?)\.(\w)", code))
        check(f"{name}: reads only declared parameters", all({"values": 0, "values2": 4, "values3": 8, "values4": 12}[v] + "xyzw".index(c) < n for v, c in reads))
    else:
        check(f"{name}: defines Effect(EffectInput)", re.search(r"\bfloat4\s+Effect\s*\(\s*EffectInput\s+\w+\s*\)", code) is not None)
        floats = 0
        for p in o["params"]:
            floats = (floats + 3) // 4 * 4 + 4 if p.get("type") == "color" else floats + 1
        check(f"{name}: fits the 15 float budget ({floats})", floats <= 15)
        # every parameter the shader reads is a real one: floats are handed out in order, a colour starts on a float4
        slot, offsets = 0, []
        for p in o["params"]:
            if p.get("type") == "color":
                slot = (slot + 3) // 4 * 4
                offsets.append((slot, 4)); slot += 4
            else:
                offsets.append((slot, 1)); slot += 1
        reads = set(re.findall(r"e\.(values\d?)\.(\w+)", code))
        base = {"values": 0, "values2": 4, "values3": 8, "values4": 12}
        def declared(v, c):
            i = base[v] + ("xyzw".index(c[0]) if c[0] in "xyzw" else "rgba".index(c[0]))
            return any(s <= i < s + n for s, n in offsets)
        check(f"{name}: reads only declared parameters", all(declared(v, c) for v, c in reads))
    # dropdown choices == the lut files (filmlook)
    for p in o.get("params", []):
        if p.get("type") == "dropdown":
            check(f"{name}/{p['name']}: default inside the choices", 0 <= p["default"] < len(p["choices"]))
filmlook = json.loads((ROOT / "Effects/Stylize/filmlook.speffect").read_text())
look = next(p for p in filmlook["params"] if p["name"] == "Look")
check("filmlook: the Look choices are the six LUTs in file order", [c.lower().replace(" ", "") for c in look["choices"]] == [f.stem for f in luts])
check("pre-existing paper effect still uses the plain folder form", json.loads((ROOT / "Effects/Stylize/paper.speffect").read_text()).get("textures", [{}])[0].get("folder") == "paper")

# ------------------------------------------------------------------ host wiring (static: nothing was compiled)
mcp = (ROOT / "Features/Mcp/McpCreate.cs").read_text(encoding="utf-8")
check("MCP: both schemas take textures", mcp.count('"textures": { "type": "array"') == 2)
check("MCP: create / preview materialize the textures and give them back", mcp.count("EffectTextureSources.MaterializeAsync") == 2 and mcp.count("FinishTextures(made") == 2)
check("MCP: list_effect_textures is registered read only", 'tools.AddExternal("list_effect_textures"' in mcp and "readOnly: true" in mcp.split('"list_effect_textures"', 1)[1][:2200])
src = (ROOT / "Features/Mcp/Creator/EffectTextureSources.cs").read_text(encoding="utf-8")
check("sources: every source kind is handled", all(k in src for k in ("SourceKind.Builtin", "SourceKind.BuiltinFile", "SourceKind.Asset", "SourceKind.Image", "SourceKind.File", "SourceKind.Folder")))
check("sources: a copy never leaves the effects folder", "IsInside(runtimeRoot, dir)" in src and "ResolveFolder" in src)
guide = (ROOT / "Features/Mcp/Creator/CreatorGuide.cs").read_text(encoding="utf-8")
base = guide.split('private const string Base = """', 1)[1].rsplit('""";', 1)[0]
check("guide: no 'No textures of your own' any more", "No textures of your own" not in guide)
check("guide: section 2c teaches textures and the helper list marker is filled", "2c. TEXTURES" in base and base.count("@@SPARKY_TEX_API@@") == 1 and "SparkyStdApi.TexGuideSection()" in guide)
check("guide: names every built-in set", all(n in base for n in list(expected) + ["luts", "paper"]) and "list_effect_textures" in base)
check("guide: still a valid raw string", '"""' not in base)
check("self test registered", "TextureSelfTest.Flag" in (ROOT / "Program.cs").read_text(encoding="utf-8") and (ROOT / "Dev/SelfTests/TextureSelfTest.cs").is_file())
sets = (ROOT / "Features/Panels/EffectsPanel/EffectImageSets.cs").read_text(encoding="utf-8")
check("kill switch SPARKYEDIT_FX_TEX read and used by the renderer", "SPARKYEDIT_FX_TEX" in sets and "IsHeldBackBySwitch" in (ROOT / "PlaybackPipeline/GpuRendering/DiligentRenderer.cs").read_text(encoding="utf-8"))
check("transitions upload their image sets", "foreach (EffectImageSet set in def.ImageSets)" in (ROOT / "PlaybackPipeline/GpuRendering/DiligentRenderer.cs").read_text(encoding="utf-8").split("private void RegisterTransition", 1)[1][:600])

print("\n%d failed" % len(fails) if fails else "\nall passed")
sys.exit(1 if fails else 0)
