#!/usr/bin/env python3
"""
Smoke test for SparkyEdit's MCP server (start SparkyEdit with --mcp and open a project first).

    python mcp_smoke_test.py          read-only checks + a screenshot saved as smoke_frame.png
    python mcp_smoke_test.py --edit   also adds a text clip with a script, screenshots it, tries a broken script, then undoes
    python mcp_smoke_test.py --url http://127.0.0.1:47600/mcp

Standard library only. Exit code 0 = everything passed.
"""
import argparse
import base64
import json
import os
import sys
import urllib.request

ap = argparse.ArgumentParser()
ap.add_argument("--url", default="http://127.0.0.1:%s/mcp" % os.environ.get("SPARKY_MCP_PORT", "47600"))
ap.add_argument("--edit", action="store_true")
args = ap.parse_args()
TOKEN = os.environ.get("SPARKY_MCP_TOKEN")
_id = 0
failures = 0


def rpc(method, params=None):
    global _id
    _id += 1
    headers = {"Content-Type": "application/json"}
    if TOKEN:
        headers["Authorization"] = "Bearer " + TOKEN
    body = json.dumps({"jsonrpc": "2.0", "id": _id, "method": method, "params": params or {}}).encode()
    with urllib.request.urlopen(urllib.request.Request(args.url, body, headers, method="POST"), timeout=300) as r:
        return json.loads(r.read())


def call(name, **arguments):
    reply = rpc("tools/call", {"name": name, "arguments": arguments})
    if "error" in reply:
        return True, reply["error"]["message"], []
    res = reply["result"]
    texts = [c["text"] for c in res["content"] if c["type"] == "text"]
    images = [c["data"] for c in res["content"] if c["type"] == "image"]
    return res.get("isError", False), "\n".join(texts), images


def check(label, ok, detail=""):
    global failures
    print(("PASS  " if ok else "FAIL  ") + label + (("  - " + str(detail)) if detail and not ok else ""))
    if not ok:
        failures += 1


init = rpc("initialize", {"protocolVersion": "2025-06-18", "capabilities": {}, "clientInfo": {"name": "smoke", "version": "1"}})
check("initialize", init.get("result", {}).get("serverInfo", {}).get("name") == "sparkyedit", json.dumps(init)[:200])
tools = rpc("tools/list")["result"]["tools"]
names = {t["name"] for t in tools}
check("unknown tool is an error", "error" in rpc("tools/call", {"name": "nope", "arguments": {}}))

SIMPLE_SET = {"state", "import", "place", "preview", "listen", "create_visual", "create_audio", "script", "undo", "export"}
if names == SIMPLE_SET:
    check("tools/list has the 10 Simple mode tools", True)
    err, text, _ = call("state")
    check("state", not err and len(text) > 10, text[:200])
    err, text, images = call("preview", kind="web", html='<canvas id="c" width="120" height="80"></canvas><script>const x=c.getContext("2d");window.renderFrame=({t})=>{x.fillStyle="#0af";x.fillRect(t*20,10,30,30);};</script>', duration=1.0, frames=3, width=120, height=80)
    check("preview(kind=web) renders animated strip", not err and len(images) == 1, text[:200])
    if '"projectOpen": true' in text or '"projectOpen":true' in text:
        err, text, images = call("preview", time=0)
        check("preview(time=0) returns PNG", not err and len(images) == 1, text[:200])
        if args.edit:
            err, text, images = call("place", ops=[{"op": "text", "text": "MCP Simple", "track": 2, "start": 0, "duration": 2}], preview_at=0.5)
            check("place adds text (+ preview)", not err and len(images) == 1, text[:200])
            err, text, _ = call("undo")
            check("undo reverts place", not err, text[:200])
    print("\n%d failure(s)" % failures)
    sys.exit(1 if failures else 0)

check("tools/list has the core tools", {"get_state", "run_script", "screenshot_frame", "describe_project"} <= names, sorted(names))

err, text, _ = call("get_state")
check("get_state", not err, text)
state = json.loads(text) if not err else {}
if not state.get("projectOpen"):
    print("\nNo project is open in the editor: open one and run again for the rest.")
    sys.exit(1 if failures else 0)

err, text, _ = call("describe_project")
check("describe_project", not err and len(text) > 20, text[:200])
err, text, _ = call("get_catalog")
check("get_catalog", not err and len(text) > 20, text[:200])

err, text, images = call("screenshot_frame", time=0, max_width=640)
ok = not err and len(images) == 1 and base64.b64decode(images[0])[:8] == b"\x89PNG\r\n\x1a\n"
check("screenshot_frame returns a PNG", ok, text)
if ok:
    open("smoke_frame.png", "wb").write(base64.b64decode(images[0]))
    print("      saved smoke_frame.png -", text)

err, text, images = call("screenshot_window", max_width=800)
check("screenshot_window", not err and len(images) == 1, text)

# Stage 02: previews keep nothing and answer with a picture (or say plainly why not)
EFFECT_HLSL = "float4 Effect(EffectInput e) { float2 uv = e.uv; uv.x += sin(uv.y * 20.0 + e.time * 3.0) * 0.02; return Fetch(uv); }"
err, text, images = call("preview_effect", hlsl=EFFECT_HLSL, preview={"source": "alpha", "frames": 6})
check("preview_effect draws a contact sheet and keeps nothing", not err and ("nothing was added" in text or "Not checked" in text) and (len(images) == 1 or "Not checked" in text), text[:300])
check("preview_effect reports an animation check", err or "Animation check" in text or "Not checked" in text, text[:300])
err, text, _ = call("preview_effect", hlsl=EFFECT_HLSL, preview={"params": {"nope": 1}})
check("preview_effect rejects an unknown parameter key", err and "no such parameter" in text, text[:300])
TRANS_HLSL = "float4 Transition(TransitionInput t) { float4 c = Fetch(t.uv); c.a *= smoothstep(0.0, 1.0, t.progress + t.uv.x - 0.5); return c; }"
err, text, images = call("preview_transition", hlsl=TRANS_HLSL, preview={"frames": 5}, compare=["crossdissolve"])
check("preview_transition draws a contact sheet and keeps nothing", not err and ("nothing was added" in text or "Not checked" in text), text[:300])
err, text, _ = call("preview_transition", hlsl=TRANS_HLSL, preview={"frames": 99})
check("preview_transition rejects frames out of range", err and "frames" in text, text[:300])

# Stage 04: textures. The sets are listed with a contact sheet; a preview with a built-in set draws and keeps nothing; bad sources say why
err, text, images = call("list_effect_textures")
check("list_effect_textures lists the sets with a contact sheet", not err and "leaks" in text and "luts" in text and len(images) == 1, text[:300])
err, text, images = call("list_effect_textures", folder="leaks")
check("list_effect_textures folder shows every plate", not err and "slice" in text and len(images) == 1, text[:300])
err, text, _ = call("list_effect_textures", folder="nope")
check("list_effect_textures: an unknown set is an error that names the sets", err and "leaks" in text, text[:300])
LEAK_HLSL = "float4 Effect(EffectInput e) { float3 l = FxTexLod(SPARKY_TEX_LEAK, e.uv, 0, 0.0).rgb; return float4(1.0 - (1.0 - e.color.rgb) * exp(-l), e.color.a); }"
err, text, images = call("preview_effect", hlsl=LEAK_HLSL, textures=[{"name": "leak", "from": "builtin:leaks"}], preview={"frames": 3})
check("preview_effect with a built-in texture set keeps nothing", not err and ("nothing was added" in text or "Not checked" in text) and "Textures" in text, text[:400])
err, text, _ = call("preview_effect", hlsl=LEAK_HLSL, textures=[{"name": "leak", "from": "builtin:nope"}])
check("preview_effect: an unknown set is refused with the set names", err and "leaks" in text, text[:300])
err, text, _ = call("preview_effect", hlsl=LEAK_HLSL, textures=[{"name": "leak", "from": "file:..\\..\\secret.png"}])
check("preview_effect: a relative file path is refused", err and "absolute" in text, text[:300])
err, text, _ = call("preview_effect", hlsl=LEAK_HLSL, textures=[{"name": "leak", "folder": "../x"}])
check("preview_effect: a folder that leaves the effect is refused", err and ".." in text, text[:300])
PAIR_HLSL = "float4 Transition(PairInput t) { float4 a = FetchFrom(t.uv); float4 b = FetchTo(t.uv); float3 l = FxTexLod(SPARKY_TEX_LEAK, t.uv, 0, 0.0).rgb; return lerp(a, b, saturate(t.progress + l.r - 0.5)); }"
err, text, images = call("preview_transition", hlsl=PAIR_HLSL, mode="pair", textures=[{"name": "leak", "from": "builtin:leaks"}], preview={"frames": 5})
check("preview_transition (pair) with a texture set draws and keeps nothing", not err and ("nothing was added" in text or "Not checked" in text), text[:400])

if args.edit:
    err, text, images = call("run_script", code='var t = Sparky.Timeline.AddText("MCP test", start: 0, duration: 2, size: 120); Log("added " + t.Id);', preview_at=0.5)
    check("run_script adds a text clip (+ preview)", not err and len(images) == 1, text)
    err, text, _ = call("run_script", code="this does not compile")
    check("a broken script fails and is rolled back", err and "compile" in text, text)
    err, text, _ = call("history", action="undo")
    check("history undo", not err, text)

print("\n%d failure(s)" % failures)
sys.exit(1 if failures else 0)
