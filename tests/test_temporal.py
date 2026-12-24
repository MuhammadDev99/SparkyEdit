"""Static checks for Stage 08 (temporal access, `sparky:time`): the layout in both heads, the helper block, the marker plumbing, the native copy path and its fences, the C# decode side, the showcase files.
A numeric emulation mirrors the pure parts: the window rules, the source time of an offset (speed 2, reverse, clamped) and the trim to the VRAM cap. Nothing is compiled or rendered here (the compile of the HLSL is
`SparkyEdit.exe --fx-compile-test`; the decoder side is `SparkyEdit.exe --fx-temporal-test motion.mp4`).
Run: python tests/test_temporal.py"""
import json, re, pathlib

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
types = rd("Native/SceneRenderer/Internal/Types.h")
tex   = rd("Native/SceneRenderer/Frame/EffectTextures.cpp")
tmp   = rd("Native/SceneRenderer/Frame/Temporal.cpp")
canv  = rd("Native/SceneRenderer/Frame/RenderCanvas.cpp")
d12   = rd("Native/SceneRenderer/Api/D3D12Api.cpp")
pe    = rd("Native/SceneRenderer/Frame/PassExecutor.cpp")
cmake = rd("Native/SceneRenderer/CMakeLists.txt")
hdr   = rd("Native/SceneRenderer/SceneRenderer.h")
lib   = rd("Features/Panels/EffectsPanel/EffectLibrary.cs")
dec   = rd("PlaybackPipeline/FrameScheduling/LayerDecoder.cs")
res   = rd("PlaybackPipeline/FrameScheduling/ClipResolver.cs")
dr    = rd("PlaybackPipeline/GpuRendering/DiligentRenderer.cs")
ipr   = rd("PlaybackPipeline/GpuRendering/IPreviewRenderer.cs")
guide = rd("Features/Mcp/Creator/CreatorGuide.cs")
prog  = rd("Program.cs")

check("g_AuxTime declared in BOTH heads", layer.count("Texture2DArray g_AuxTime;") == 2)
check("SparkyFxKeep keeps it alive in both heads", layer.count("g_AuxTime.SampleLevel(g_Sampler, float3(0, 0, 0), 0)") == 2)
check("it is a DYNAMIC variable of the layer layout", '"g_AuxTime", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC' in tex)
check("placeholder bound with the other fx textures", "BindTemporal(srb, nullptr);" in tex)
check("BindDrawAux / ClearDrawAux bind and clear the window", tex.count("BindTemporal(srb, d.TmpArr)") == 1 and tex.count("BindTemporal(srb, nullptr);") >= 2)

m = re.search(r'kPSTimeDecl = R"\((.*?)\)";', layer, re.S)
block = m.group(1) if m else ""
check("kPSTimeDecl exists", bool(block))
for fn in ("HasTemporal", "TimeWindowMin", "TimeWindowMax", "FetchAt", "FetchAtLerp"):
    check("block defines " + fn, re.search(r"\b" + fn + r"\s*\(", block) is not None)
check("FetchAt falls back to Fetch without frames", "return Fetch(uv);" in block)
check("HasTemporal needs g_TParams.w AND a real array", "g_TParams.w > 50.0 && n >= 2" in block)
check("the block has one texture fetch only", block.count("SampleLevel") == 1)
check("the aux text carries the time block", "kPSAuxDecl" in use and "kPSTimeDecl" in use)
check("the marker counts as aux (one bind path)", "SparkySourceUsesTime(source)" in use)
check("kill switch SPARKYEDIT_FX_TEMPORAL", "SPARKYEDIT_FX_TEMPORAL" in use and "SparkyTemporalEnabled" in lay)
check("cap env + default 128 MB native", "SPARKYEDIT_FX_TEMPORAL_CAP_MB" in use and "128" in use)
check("cap env + default 128 MB C#", "SPARKYEDIT_FX_TEMPORAL_CAP_MB" in dec and ": 128L" in dec)

check("g_TParams.w = 112 + first offset", "c.TParams[3] = (d.TmpArr && d.TmpCount > 0) ? 112.f + (float)d.TmpMin" in types)
check("DrawCmd carries the window", "int         TmpCount" in types and "ITexture*   TmpArr" in types and "kMaxTmp = 13" in types)
check("SR_SetLastDrawTemporal exported + declared", "SR_API int SR_SetLastDrawTemporal(" in lay and "SR_API int SR_SetLastDrawTemporal(" in hdr)
check("aux cache has room for the window pictures", "kMaxAux = 96" in lay)
check("Temporal.cpp is in the build", "Frame/Temporal.cpp" in cmake)
check("PrepareTemporal runs before the chain passes", canv.index("PrepareTemporal();") < canv.index("PrepareChainPasses();"))
check("copies are GPU copies (no readback)", "CopyTexture(ca)" in tmp and "Map(" not in tmp and "Staging" not in tmp)
check("the cap is enforced in the renderer", "SparkyTemporalCapBytes()" in tmp)
check("pictures of one window must match", "kd->Width == fd.Width" in tmp and "kd->Format == fd.Format" in tmp)
check("an array is never given to two draws of one run", "a.LastRun != TmpRun" in tmp)
check("producers are waited for (fence)", "d.TmpFence" in d12)
check("consumers get the pictures back", "d.TmpCross[k]" in d12)
check("never kept by the static result cache", "d.TmpCount > 0" in pe and "sparky:time" in pe)
check("report line T", "T draw=%d temporal=" in tmp and "d.TmpNote" in canv)

check("EffectLibrary parses the marker", "public bool NeedsTime" in lib and "ParseTimeWindow" in lib and "TimeWindow =>" in lib)
check("ResolvedLayer carries the timeline fps", "double Fps = 0.0)" in res and "parents, phase, fps)" in res)
check("pure step / seconds helpers", "TemporalStep(" in res and "TemporalSeconds(" in res)
check("LayerDecoder decodes the window and trims it", "TryDecodeTemporal(" in dec and "TrimTemporalWindow(" in dec and "Temporal: TryDecodeTemporal(" in dec)
check("each offset has a stream of its own", "0x54454D50" in dec)
check("RenderItem carries the window", "TemporalFrames? Temporal = null" in ipr and "record TemporalFrames(" in ipr)
check("P/Invoke + marking", "SR_SetLastDrawTemporal(IntPtr" in dr and "MarkTemporal(layer, effects, count);" in dr and dr.count("_auxTime = items[i].Temporal;") == 2)
check("an older DLL degrades quietly", "s_temporalEntryPoint = false;" in dr)
check("guide section 2g TIME", "2g. TIME" in guide and "NOT the result of the effects before" in guide)
check("self test is wired in Program.cs", "TemporalSelfTest.Flag" in prog)

d = ROOT / "Effects" / "Time"
ids = {"echo", "slitscan", "timedisplace", "motionsmear"}
check("the four showcase effects exist", ids.issubset({p.stem for p in d.glob("*.speffect")}))
for i in sorted(ids):
    data = json.loads((d / (i + ".speffect")).read_text(encoding="utf-8"))
    code = (d / (i + ".hlsl")).read_text(encoding="utf-8")
    floats = 0
    for p in data["params"]:
        floats = (floats + 3) // 4 * 4 + 4 if p.get("type") == "color" else floats + 1
    check(i + ": file ok, id, shader, float budget", data["id"] == i and data["shader"] == i + ".hlsl" and floats <= 15 and len(data["description"]) > 80)
    w = re.search(r"sparky:time\(\s*(-?\d+)\s*,\s*(-?\d+)\s*\)", code)
    check(i + ": window marker fits the limits", w is not None and -12 <= int(w.group(1)) <= int(w.group(2)) <= 12 and int(w.group(2)) - int(w.group(1)) <= 12)
    check(i + ": starts with the HasTemporal guard", "HasTemporal() < 0.5" in code)
    check(i + ": reads other frames through FetchAt / FetchAtLerp", re.search(r"\bFetchAt(Lerp)?\s*\(", strip(code)) is not None)
    check(i + ": description says FIRST and source", "FIRST" in data["description"] and "source" in data["description"])
    if i == "echo": check("echo: farthest ghost (6 x 2) is inside its window", int(w.group(1)) <= -12)
    if i == "motionsmear": check("motionsmear: farthest tap (8) is inside its window", int(w.group(1)) <= -8)

def window(a, b, default=(-4, 0)):
    if a is None: return default
    a = max(-12, min(12, a)); b = max(-12, min(12, b))
    if b < a: a, b = b, a
    a = min(a, 0); b = max(b, 0)
    while b - a > 12:
        if -a >= b: a += 1
        else: b -= 1
    return a, b
check("emu window: -6,0", window(-6, 0) == (-6, 0))
check("emu window: swapped", window(3, -2) == (-2, 3))
check("emu window: always has 0", window(-8, -3) == (-8, 0) and window(2, 5) == (0, 5))
check("emu window: -40..40 -> 12 wide around 0", window(-40, 40) == (-6, 6))
check("emu window: no numbers", window(None, None) == (-4, 0))

def src_frame(start, dur, sin, speed, rev, frame):
    off = max(0, min(frame - start, dur - 1))
    return sin + (dur - 1 - off) * speed if rev else sin + off * speed
def tstep(dur, sin, speed, rev, fps):
    last = sin + max(0, dur - 1) * speed
    return ((-speed if rev else speed) / fps, sin / fps, last / fps)
def tsec(now, off, step, lo, hi): return max(min(lo, hi), min(max(lo, hi), now + off * step))
fps = 30.0
st, lo, hi = tstep(90, 60, 1.0, False, fps); now = src_frame(100, 90, 60, 1.0, False, 130) / fps
check("emu speed 1: -1 is one frame earlier", abs(tsec(now, -1, st, lo, hi) - 89 / fps) < 1e-9)
check("emu speed 1: past the start = edge frame", abs(tsec(60 / fps, -5, st, lo, hi) - 60 / fps) < 1e-9)
st, lo, hi = tstep(50, 10, 2.0, False, fps); now = src_frame(0, 50, 10, 2.0, False, 20) / fps
check("emu speed 2: -1 is two source frames", abs(tsec(now, -1, st, lo, hi) - 48 / fps) < 1e-9 and abs(tsec(now, -3, st, lo, hi) - 44 / fps) < 1e-9)
st, lo, hi = tstep(50, 10, 1.0, True, fps); now = src_frame(0, 50, 10, 1.0, True, 20) / fps
check("emu reversed: -1 is a LATER source frame", abs(tsec(now, -1, st, lo, hi) - 40 / fps) < 1e-9)
check("emu reversed: +3 past the end = edge frame", abs(tsec(10 / fps, 3, st, lo, hi) - 10 / fps) < 1e-9)

def trim(a, b, w, h, cap):
    fit = min(13, cap // max(1, w * h * 4))
    if fit < 2: return None
    if b - a + 1 <= fit: return a, b
    after = min(b, (fit - 1) // 3); before = min(-a, fit - 1 - after); after = min(b, fit - 1 - before)
    return (-before, after) if after + before + 1 >= 2 else None
cap = 128 << 20
check("emu trim: 1080p keeps 13 frames", trim(-12, 0, 1920, 1080, cap) == (-12, 0))
t = trim(-12, 0, 3840, 2160, cap)
check("emu trim: 4K -> 4 frames, past only", t == (-3, 0) and (t[1] - t[0] + 1) * 3840 * 2160 * 4 <= cap)
check("emu trim: symmetric window keeps some future", trim(-6, 6, 3840, 2160, cap) == (-2, 1))
check("emu trim: huge picture = no window", trim(-12, 0, 16000, 9000, cap) is None)
check("emu memory: 1080p x 13 frames is inside the cap (108 MB)", 1920 * 1080 * 4 * 13 <= cap)

print()
print("ALL PASSED" if not fails else "%d FAILED: %s" % (len(fails), ", ".join(fails)))
raise SystemExit(1 if fails else 0)
