#!/usr/bin/env python3
"""Generate and render the fourteenth 10-second 60 fps promo showcase: AI / MCP Co-Pilot & C# Scripting.

Every code card on screen is the REAL code that builds the thing next to it (the C# of Act 1 is pasted into the populate script,
the HLSL of Act 2 and the JSON of Act 3 are sent to the editor's own create_effect / create_model MCP tools):
- Act 1 (0.0-2.5s): C# scripting   - a Sparky script adds three text clips and pops them in with Sparky.Motion
- Act 2 (2.5-5.0s): MCP shader     - create_effect compiles the HLSL shown; the effect then runs on a clip with keyframed parameters
- Act 3 (5.0-7.5s): MCP 3D model   - create_model bakes the JSON shown into a real 3D model, lit under a sky and orbited by a camera
- Act 4 (7.5-10.0s): MCP server    - the 11 tools of the default MCP mode; every script run is one undo step
- Both 60 fps Application UI video and 60 fps video-only export

Usage:
    python3 Dev/Promo/make_14_copilot_project.py            # full run
    python3 Dev/Promo/make_14_copilot_project.py --preview  # create effect/model, populate, preview sheet only

Note: create_effect adds the "copilot-aurora" effect to the editor's Effects panel (kept for next time).
"""

import base64
import glob
import json
import os
import re
import shutil
import subprocess
import sys
import time
import urllib.request

import numpy as np
from PIL import Image, ImageDraw, ImageFilter, ImageFont

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
EXE = os.path.join(ROOT, "bin", "Release", "net10.0", "SparkyEdit")
PROJECT_NAME = "Promo_14_CoPilot"
OUT_DIR = os.path.join(os.path.expanduser("~"), "Documents", "SparkyEdit", PROJECT_NAME)
PROJECT_PATH = os.path.join(OUT_DIR, f"{PROJECT_NAME}.sparky")
MEDIA_DIR = os.path.join(OUT_DIR, "media")
PREVIEW_DIR = os.path.join(OUT_DIR, "preview")
CAPTURES_DIR = os.path.join(ROOT, "devout", "promo", "captures")
UI_OUT = os.path.join(CAPTURES_DIR, f"{PROJECT_NAME}_UI_60fps.mp4")
VID_OUT = os.path.join(CAPTURES_DIR, f"{PROJECT_NAME}_VideoOnly_60fps.mp4")
ELEMENT_DIR = os.path.join(ROOT, "CustomElements", "code-card")
CODE_CARD = os.path.join(ELEMENT_DIR, "clip.spcustom")
MCP_PORT = 47616
MCP_URL = f"http://127.0.0.1:{MCP_PORT}/mcp"
W, H = 1920, 1080

# track layout (0-based; T1 = index 0)
TRACK_COUNT = 20
T_BG, T_PANEL, T_LINE0, T_BADGE, T_RES0, T_SUB, T_TITLE = 1, 2, 3, 14, 15, 18, 19

FONT_DIR = "/usr/share/fonts/truetype/dejavu"
F_MONO = os.path.join(FONT_DIR, "DejaVuSansMono.ttf")
F_MONO_B = os.path.join(FONT_DIR, "DejaVuSansMono-Bold.ttf")
F_SANS = os.path.join(FONT_DIR, "DejaVuSans.ttf")
F_SANS_B = os.path.join(FONT_DIR, "DejaVuSans-Bold.ttf")

# ---------------------------------------------------------------------------------------------- the real content
ACT1_CODE = [
    'var words = new[] { "CUT", "KEY", "SHADE" };',
    "var clips = words.Select((w, i) =>",
    "    Sparky.Timeline.AddText(w, 0.0, 2.5, 15 + i,",
    "        size: 100, bold: true)).ToList();",
    "Sparky.Motion.Stagger(clips, 1.2, 0.15,",
    "    (c, t) => Sparky.Motion.PopIn(c, t, 0.4));",
]

ACT2_HLSL = [
    "float4 Effect(EffectInput e) {",
    "    float2 p = (e.uv - 0.5) * float2(e.aspect, 1.0);",
    "    float t = e.time * e.values.y, a = saturate(e.values.x / 100.0);",
    "    float3 A = float3(0.1, 0.9, 0.6), B = float3(0.7, 0.3, 1.0), glow = 0;",
    "    for (int i = 0; i < 4; i++) {",
    "        float f = i, w = sin(p.x * (2.0 + f) + t + f * 1.7) * 0.18;",
    "        float band = exp(-abs(p.y + 0.15 - f * 0.08 - w) * 18.0);",
    "        glow += lerp(A, B, f / 3.0 + e.values.z) * band * 0.55;",
    "    }",
    "    return float4(e.color.rgb + glow * a, e.color.a);",
    "}",
]
ACT2_PARAMS = [
    {"name": "Amount", "type": "slider", "default": 100, "min": 0, "max": 150, "unit": "%", "step": 1},
    {"name": "Speed", "type": "slider", "default": 1, "min": 0, "max": 4, "step": 0.05},
    {"name": "Hue Shift", "type": "slider", "default": 0, "min": 0, "max": 1, "step": 0.01},
]
EFFECT_ID = "copilot-aurora"

ROCKET_PARTS = [
    {"type": "cylinder", "size": [1.6, 4, 1.6], "position": [0, 3, 0], "color": "#e8ecf5"},
    {"type": "cone", "size": [1.6, 1.8, 1.6], "position": [0, 5.9, 0], "color": "#e4572e"},
    {"type": "torus", "radius": 0.82, "tube": 0.09, "position": [0, 2.2, 0], "color": "#e4572e"},
    {"type": "sphere", "size": 0.8, "position": [0, 3.8, 0.7], "color": "#5ad1ff", "unlit": True},
    {"type": "box", "size": [0.2, 1.6, 1.1], "position": [1, 1.6, 0], "color": "#e4572e", "mirror": "x"},
    {"type": "sphere", "size": [0.8, 1.6, 0.8], "position": [0, 0.5, 0], "color": "#ffb02e", "unlit": True},
]
ROCKET_SPEC = {"name": "Rocket", "parts": ROCKET_PARTS}


def rocket_json_lines():
    lines = ['{"name":"Rocket","parts":[']
    for i, p in enumerate(ROCKET_PARTS):
        lines.append("  " + json.dumps(p, separators=(",", ":")) + ("," if i < len(ROCKET_PARTS) - 1 else ""))
    lines.append("]}")
    return lines


MCP_TOOLS = [  # the 11 tools of the default (simple) MCP mode: Features/Mcp/Simple/SimpleMcpTools.cs
    ("state", "project state", "#7FE0FF"), ("import", "bring in media", "#86EFAC"), ("place", "timeline JSON", "#86EFAC"),
    ("create_visual", "web | shader | 3D", "#FDE047"), ("create_audio", "dsp | speech", "#FDE047"), ("preview", "see frames", "#7FE0FF"),
    ("listen", "hear the mix", "#7FE0FF"), ("script", "edit with C#", "#86EFAC"), ("roto", "AI roto", "#F9A8D4"),
    ("undo", "undo / redo", "#FCA5A5"), ("export", "save | render", "#FCA5A5"),
]

SUBS = [
    ("01 / C# SCRIPTING  ·  ONE SCRIPT ADDS, STYLES AND ANIMATES THE TIMELINE", "#FDE047"),
    ("02 / MCP SHADER CO-PILOT  ·  AI WRITES HLSL, IT BECOMES A REAL EFFECT", "#86EFAC"),
    ("03 / MCP 3D MODELER  ·  A JSON DESCRIPTION BAKES INTO A REAL 3D MODEL", "#F9A8D4"),
    ("04 / ONE MCP SERVER  ·  11 TOOLS  ·  EVERY SCRIPT RUN IS ONE UNDO STEP", "#7FE0FF"),
]


# ---------------------------------------------------------------------------------------------- MCP / app
def mcp_call(name, arguments, timeout=180):
    req = urllib.request.Request(
        MCP_URL,
        data=json.dumps({"jsonrpc": "2.0", "id": 1, "method": "tools/call", "params": {"name": name, "arguments": arguments}}).encode("utf-8"),
        headers={"Content-Type": "application/json"},
    )
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        return json.loads(resp.read().decode("utf-8"))


def tool_text(res):
    return "".join(c.get("text", "") for c in res.get("result", {}).get("content", []) if c.get("type") == "text")


def app_env():
    env = dict(os.environ)
    env.setdefault("DOTNET_ROOT", os.path.expanduser("~/.dotnet"))
    env.setdefault("XDG_RUNTIME_DIR", f"/run/user/{os.getuid()}")
    env.setdefault("WAYLAND_DISPLAY", "wayland-0")
    if not env.get("DISPLAY"):
        env["DISPLAY"] = ":0"
        auth = glob.glob(f"/run/user/{os.getuid()}/.mutter-Xwaylandauth.*")
        if auth and not env.get("XAUTHORITY"):
            env["XAUTHORITY"] = auth[0]
    return env


def wait_ready(proc, state_tool):
    deadline = time.monotonic() + 45.0
    while time.monotonic() < deadline:
        if proc.poll() is not None:
            raise RuntimeError(f"SparkyEdit exited early with code {proc.returncode}")
        try:
            st, _ = json.JSONDecoder().raw_decode(tool_text(mcp_call(state_tool, {}, timeout=3)))
            if st.get("editorReady") and st.get("projectOpen"):
                return
        except Exception:
            pass
        time.sleep(0.5)
    raise RuntimeError("SparkyEdit did not reach editorReady/projectOpen within 45s")


def launch_app(full=False):
    lock = PROJECT_PATH + ".lock"
    if os.path.isfile(lock):
        os.remove(lock)
    extra = ["--mcp-mode=full"] if full else []
    proc = subprocess.Popen([EXE, PROJECT_PATH, f"--mcp-port={MCP_PORT}", *extra], cwd=ROOT, env=app_env(), stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    wait_ready(proc, "get_state" if full else "state")  # the full tool set names it get_state
    time.sleep(2.0)
    return proc


def stop_app(proc):
    if proc.poll() is None:
        proc.terminate()
        try:
            proc.wait(timeout=8)
        except subprocess.TimeoutExpired:
            proc.kill()
            proc.wait()
    lock = PROJECT_PATH + ".lock"
    if os.path.isfile(lock):
        try:
            os.remove(lock)
        except OSError:
            pass


# ---------------------------------------------------------------------------------------------- image helpers
def font(path, px):
    try:
        return ImageFont.truetype(path, px)
    except OSError:
        return ImageFont.load_default()


def make_backdrop(path, top, mid, bottom, glow_rgb, seed):
    """Vertical gradient with a soft glow and fine grain (numpy, 1920x1080)."""
    rng = np.random.default_rng(seed)
    ys = np.linspace(0.0, 1.0, H, dtype=np.float32)[:, None]
    xs = np.linspace(-1.0, 1.0, W, dtype=np.float32)[None, :]
    top, mid, bottom, glow = (np.array(c, dtype=np.float32) for c in (top, mid, bottom, glow_rgb))
    t = ys[..., None]
    base = np.where(t < 0.55, top + (mid - top) * (t / 0.55), mid + (bottom - mid) * ((t - 0.55) / 0.45))
    base = np.broadcast_to(base, (H, W, 3)).copy()
    rad = np.exp(-((xs * 0.9) ** 2 + ((ys - 0.62) * 1.6) ** 2) * 2.2)[..., None]
    img = base + glow * rad
    img += rng.normal(0.0, 0.9, size=(H, W, 1))
    Image.fromarray(np.clip(img, 0, 255).astype(np.uint8), "RGB").save(path, "PNG")


def rounded(draw, box, r, fill, outline=None, width=1):
    draw.rounded_rectangle(box, radius=r, fill=fill, outline=outline, width=width)


def write_snippets():
    """The code shown on the cards lives in CustomElements/code-card/snippets/N.txt (the element reads these). Same text that is sent to the app."""
    d = os.path.join(ELEMENT_DIR, "snippets")
    os.makedirs(d, exist_ok=True)
    cards = [
        ("script.cs", "✓  ran OK  ·  1 undo step", ACT1_CODE),
        ("copilot-aurora.hlsl", "✓  create_effect  →  Effects panel", ACT2_HLSL),
        ("rocket.json", "✓  create_model  →  Assets panel", rocket_json_lines()),
    ]
    for i, (title, badge, lines) in enumerate(cards):
        with open(os.path.join(d, f"{i + 1}.txt"), "w", encoding="utf-8") as f:
            f.write(f"@title: {title}\n@badge: {badge}\n" + "\n".join(lines) + "\n")


def render_chip(i, name, role, color, x, y, w=420, h=100):
    im = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    d = ImageDraw.Draw(im)
    rgb = tuple(int(color[j:j + 2], 16) for j in (1, 3, 5))
    rounded(d, (x, y, x + w, y + h), 18, (13, 18, 36, 240), (*rgb, 255), 2)
    d.rounded_rectangle((x + 2, y + 2, x + 14, y + h - 2), 8, fill=(*rgb, 255))
    d.text((x + 34, y + 36), name, font=font(F_MONO_B, 33), fill=(*rgb, 255), anchor="lm")
    d.text((x + 34, y + 73), role, font=font(F_SANS, 22), fill=(170, 184, 215), anchor="lm")
    p = os.path.join(MEDIA_DIR, f"act4_chip{i}.png")
    im.save(p)
    return p


def render_pill(path, text, cy, color, fill, px=28, mono=False):
    im = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    d = ImageDraw.Draw(im)
    f = font(F_MONO_B if mono else F_SANS_B, px)
    tw = int(f.getlength(text)) + 64
    x = (W - tw) // 2
    rgb = tuple(int(color[j:j + 2], 16) for j in (1, 3, 5))
    rounded(d, (x, cy - 31, x + tw, cy + 31), 31, fill, (*rgb, 255), 2)
    d.text((W // 2, cy), text, font=f, fill=(*rgb, 255), anchor="mm")
    im.save(path)
    return path


def generate_assets():
    os.makedirs(MEDIA_DIR, exist_ok=True)
    write_snippets()
    make_backdrop(os.path.join(MEDIA_DIR, "bg_indigo.png"), (6, 8, 24), (22, 18, 54), (8, 8, 22), (34, 22, 80), 1401)
    make_backdrop(os.path.join(MEDIA_DIR, "bg_black.png"), (3, 4, 9), (5, 7, 14), (3, 4, 9), (4, 6, 12), 1402)
    assets = {}
    # act 4: 11 tool chips in a 4/4/3 grid, header and footer pills
    cw, chh, gx, gy = 420, 100, 30, 28
    chips = []
    rows = [MCP_TOOLS[0:4], MCP_TOOLS[4:8], MCP_TOOLS[8:11]]
    y = 320
    idx = 0
    for row in rows:
        rw = len(row) * cw + (len(row) - 1) * gx
        x = (W - rw) // 2
        for name, role, color in row:
            chips.append(render_chip(idx, name, role, color, x, y, cw, chh))
            x += cw + gx
            idx += 1
        y += chh + gy
    assets["act4"] = {
        "header": render_pill(os.path.join(MEDIA_DIR, "act4_header.png"), "MCP SERVER  ·  127.0.0.1  ·  loopback only", 235, "#7FE0FF", (10, 30, 52, 240), 32, True),
        "chips": chips,
        "footer": render_pill(os.path.join(MEDIA_DIR, "act4_footer.png"), "✓   every script run = ONE undo step   ·   an error rolls everything back", 780, "#86EFAC", (18, 64, 42, 240), 28),
    }
    return assets


def write_empty_shell():
    os.makedirs(OUT_DIR, exist_ok=True)
    tracks = [
        {"Id": i + 1, "Index": i, "Name": f"T{i + 1}", "Kind": "Video", "Muted": False, "Solo": False, "Locked": False, "Visible": True,
         "SyncLocked": False, "Height": 30.0, "Clips": [], "Transitions": []}
        for i in range(TRACK_COUNT)
    ]
    markers = [
        {"Id": 1, "Start": 0, "Name": "01 C# Scripting", "Color": "Amber"},
        {"Id": 2, "Start": 150, "Name": "02 MCP Shader", "Color": "Green"},
        {"Id": 3, "Start": 300, "Name": "03 MCP 3D Model", "Color": "Magenta"},
        {"Id": 4, "Start": 450, "Name": "04 MCP Server", "Color": "Cyan"},
    ]
    project = {
        "Format": "sparky", "FormatVersion": 13, "WrittenBy": "make_14_copilot_project.py", "SavedAtUtc": "2026-12-14T00:00:00Z",
        "Project": {"Name": PROJECT_NAME, "ActiveTimelineId": 1},
        "Assets": [],
        "Timelines": [{
            "Id": 1, "Name": PROJECT_NAME, "FrameRate": "Fps60", "Width": W, "Height": H, "SampleRate": 48000,
            "PlayheadPosition": 0, "Zoom": 1.0, "ScrollOffsetX": 0.0, "ScrollOffsetY": 0.0, "Tracks": tracks, "Markers": markers,
        }],
        "OpenTimelineIds": [1], "NextId": 200,
    }
    with open(PROJECT_PATH, "w", encoding="utf-8") as f:
        json.dump(project, f, indent=2)


# ---------------------------------------------------------------------------------------------- phase A: the AI creates things
def phase_a_create():
    """Launch in MCP full mode and call the editor's own create_effect / create_model tools with exactly the content shown on screen."""
    proc = launch_app(full=True)
    try:
        res = mcp_call("create_effect", {
            "id": EFFECT_ID, "name": "Co-Pilot Aurora", "category": "Custom",
            "description": "Animated aurora ribbons added over the picture. Amount = glow strength, Speed = drift speed, Hue Shift = colour blend between green and violet.",
            "hlsl": "\n".join(ACT2_HLSL), "params": ACT2_PARAMS,
        }, timeout=240)
        print("create_effect:", tool_text(res)[:600], flush=True)
        if res.get("result", {}).get("isError"):
            raise RuntimeError("create_effect failed")
        res = mcp_call("create_model", {"spec": ROCKET_SPEC}, timeout=240)
        print("create_model:", tool_text(res)[:600], flush=True)
        if res.get("result", {}).get("isError"):
            raise RuntimeError("create_model failed")
        print("save:", tool_text(mcp_call("save_project", {}, timeout=30)), flush=True)
        time.sleep(1.0)
    finally:
        stop_app(proc)


# ---------------------------------------------------------------------------------------------- populate script
def esc(p):
    return p.replace("\\", "\\\\").replace('"', '\\"')


def img_clip(var, path, track, start, dur, appear=None):
    """An image clip; appear = (dx, dy) in percent slides it in while fading up."""
    s = f'var {var} = Sparky.Timeline.AddClip(Sparky.Assets.Import("{esc(path)}"), {track}, {start:.3f}, {dur:.3f});\n'
    s += f'{var}.Effect("transform").Set("mode3d", false).Set("trackOrder", true);\n'
    if appear is not None:
        s += f'{var}.Effect("opacity").Animate("opacity", 0, 0, 0.18, 100, "outQuad");\n'
        s += f'{var}.Effect("transform").Animate("position", 0, new[] {{ {appear[0]:.2f}, {appear[1]:.2f} }}, 0.3, new[] {{ 0.0, 0.0 }}, "outCubic");\n'
    return s


def code_card(var, snippet, font_px, n_lines, act_start, act_end, step, badge_at):
    """ONE Code Card custom clip: the code types itself (Typed % keyframed), then the result badge fades in."""
    dur = act_end - act_start
    t_type0, t_type1 = 0.3, 0.3 + n_lines * step + 0.2
    s = f'var {var} = Sparky.Timeline.AddClip(ccAsset, {T_PANEL}, {act_start:.3f}, {dur:.3f});\n'
    s += f'{var}.Effect("transform").Set("mode3d", false).Set("trackOrder", true);\n'
    s += f'{var}.Effect("custom").Set("ccSnippet", {snippet}).Set("ccFontSize", {font_px}.0)\n'
    s += f'    .Key("ccReveal", 0.0, 0.0).Key("ccReveal", {t_type0:.3f}, 0.0).Key("ccReveal", {t_type1:.3f}, 100.0)\n'
    s += f'    .Key("ccBadge", 0.0, 0.0).Key("ccBadge", {badge_at:.3f}, 0.0).Key("ccBadge", {badge_at + 0.25:.3f}, 100.0);\n'
    s += f'{var}.Effect("opacity").Animate("opacity", 0, 0, 0.18, 100, "outQuad");\n'
    s += f'{var}.Effect("transform").Animate("position", 0, new[] {{ -2.0, 0.0 }}, 0.3, new[] {{ 0.0, 0.0 }}, "outCubic");\n'
    return s


def build_populate_script(assets):
    s = f'var ccAsset = Sparky.Assets.Import("{esc(CODE_CARD)}");\n'
    bg_indigo = os.path.join(MEDIA_DIR, "bg_indigo.png")
    bg_black = os.path.join(MEDIA_DIR, "bg_black.png")

    # ---- ACT 1 (0.0-2.5s): C# scripting. The code on the card is pasted in verbatim below.
    s += img_clip("bg1", bg_indigo, T_BG, 0.0, 2.5)
    s += code_card("a1", 0, 32, len(ACT1_CODE), 0.0, 2.5, 0.17, 1.95)
    s += "\n// ---- the script shown on the card (verbatim) ----\n"
    s += "\n".join(ACT1_CODE) + "\n"
    s += "// ---- styling the three words (not on the card) ----\n"
    s += 'string[] wordColors = { "#FDE047", "#86EFAC", "#7FE0FF" };\n'
    s += "for (int i = 0; i < 3; i++)\n{\n"
    s += '    clips[i].Effect("text").Set("color", wordColors[i]);\n'
    s += '    clips[i].Effect("transform").Set("mode3d", false).Set("position", 27.0, -15.0 + 15.0 * i);\n}\n\n'

    # ---- ACT 2 (2.5-5.0s): the shader the AI wrote runs on a clip, parameters keyframed
    s += img_clip("bg2", bg_black, T_BG, 2.5, 2.5)
    s += f'var aurora = bg2.Effect("{EFFECT_ID}");\n'
    s += 'aurora.Key("amount", 0.0, 0.0).Key("amount", 1.0, 100.0).Key("amount", 2.5, 140.0);\n'
    s += 'aurora.Key("speed", 0.0, 0.8).Key("speed", 2.5, 1.6);\n'
    s += 'aurora.Key("hueshift", 0.0, 0.0).Key("hueshift", 2.5, 0.7);\n'
    s += code_card("a2", 1, 26, len(ACT2_HLSL), 2.5, 5.0, 0.11, 1.95)

    # ---- ACT 3 (5.0-7.5s): the model the AI described, lit under a sky and orbited by a camera
    s += 'var sky = Sparky.Timeline.AddShape("Sky", 5.0, 2.5, 1);\n'
    s += 'sky.Effect("sky").Set("timeOfDay", 21.5).Set("cloudCoverage", 25.0).Set("stars", 70.0).Set("lightScene", 1.0).Set("lightIntensity", 90.0);\n'
    s += 'var light = Sparky.Timeline.AddShape("Light", 5.0, 2.5, 13);\n'
    s += 'light.Effect("transform").Set("position", 300.0, -300.0, 300.0);\n'
    s += 'light.Effect("light").Set("intensity", 260.0).Set("range", 2500.0);\n'
    s += 'var cam = Sparky.Timeline.AddShape("Camera", 5.0, 2.5, 14);\n'
    s += 'cam.Effect("transform").Set("position", 0.0, 0.0, 0.0);\n'
    s += 'var rocket = Sparky.Timeline.AddClip(Sparky.Assets.Find("Rocket"), 12, 5.0, 2.5);\n'
    s += 'rocket.Effect("transform").Set("position", 230.0, 0.0, -650.0).Set("scale", 300.0, 300.0, 300.0)\n'
    s += '    .Key("rotation", 0.0, 8.0, 0.0, 0.0).Key("rotation", 2.5, 8.0, 220.0, 0.0);\n'
    s += code_card("a3", 2, 20, len(rocket_json_lines()), 5.0, 7.5, 0.1, 1.95)

    # ---- ACT 4 (7.5-10.0s): the MCP server
    s += img_clip("bg4", bg_indigo, T_BG, 7.5, 2.5)
    s += img_clip("a4_header", assets["act4"]["header"], T_PANEL, 7.5 + 0.15, 2.5 - 0.15, appear=(0.0, -2.0))
    for i, cp in enumerate(assets["act4"]["chips"]):
        t = 7.5 + 0.3 + i * 0.09
        s += img_clip(f"a4_c{i}", cp, T_LINE0 + i, t, 10.0 - t, appear=(0.0, 3.0))
    s += img_clip("a4_footer", assets["act4"]["footer"], T_BADGE, 7.5 + 1.75, 10.0 - 9.25, appear=(0.0, 2.0))

    # ---- subtitles + header title
    subs = ",\n".join(f'    "{t}"' for t, _ in SUBS)
    cols = ", ".join(f'"{c}"' for _, c in SUBS)
    s += f"""
string[] subs = {{
{subs}
}};
string[] subCols = {{ {cols} }};
for (int i = 0; i < 4; i++)
{{
    var sub = Sparky.Timeline.AddText(subs[i], i * 2.5, 2.5, {T_SUB}, size: 30, color: subCols[i], bold: true, font: "Ubuntu Sans");
    sub.Effect("transform").Set("mode3d", false).Set("position", 0.0, 41.0);
    sub.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.2, 100.0).Key("opacity", 2.3, 100.0).Key("opacity", 2.5, 0.0);
}}
var title = Sparky.Timeline.AddText("AI CO-PILOT & C# SCRIPTING", 0.0, 10.0, {T_TITLE}, size: 72, color: "#FFFFFF", bold: true, font: "Ubuntu Sans");
title.Effect("transform").Set("mode3d", false).Set("position", 0.0, -40.0);
title.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.35, 100.0);
"""
    return s


# ---------------------------------------------------------------------------------------------- previews / sheets
def capture_tool_images(res, prefix):
    out = []
    for i, item in enumerate(res.get("result", {}).get("content", [])):
        data = item.get("data") or (item.get("source", {}) or {}).get("data")
        if data:
            p = os.path.join(PREVIEW_DIR, f"{prefix}_{i}.png")
            with open(p, "wb") as f:
                f.write(base64.b64decode(data))
            out.append(p)
    return out


def preview_sheet(times, cols=4):
    tiles = []
    for t in times:
        res = mcp_call("preview", {"kind": "timeline", "time": t, "max_width": 640}, timeout=120)
        got = capture_tool_images(res, f"frame_{int(t * 10):03d}")
        if got:
            tiles.append(got[0])
        else:
            print("No image in preview result:", json.dumps(res)[:400], flush=True)
    if not tiles:
        return None
    imgs = [Image.open(p) for p in tiles]
    tw, th = imgs[0].size
    rows = (len(imgs) + cols - 1) // cols
    sheet = Image.new("RGB", (tw * cols, th * rows))
    for i, im in enumerate(imgs):
        sheet.paste(im, ((i % cols) * tw, (i // cols) * th))
    out = os.path.join(PREVIEW_DIR, "preview_sheet.png")
    sheet.save(out)
    return out


def contact_sheet(video, out_png, cols=3, rows=3):
    subprocess.run(["ffmpeg", "-y", "-loglevel", "error", "-i", video, "-vf", f"fps={cols * rows}/10,scale=640:-1,tile={cols}x{rows}", "-frames:v", "1", out_png], check=False)


# ---------------------------------------------------------------------------------------------- main
def main():
    preview = "--preview" in sys.argv
    os.makedirs(CAPTURES_DIR, exist_ok=True)
    os.makedirs(PREVIEW_DIR, exist_ok=True)
    assets = generate_assets()
    write_empty_shell()

    print("=== Phase A: create_effect + create_model through the MCP full mode ===", flush=True)
    phase_a_create()

    proc = launch_app()
    try:
        print(f"=== Populating {PROJECT_NAME} ===", flush=True)
        code = build_populate_script(assets)
        with open(os.path.join(OUT_DIR, "populate.cs.txt"), "w", encoding="utf-8") as f:
            f.write(code)
        sc_res = mcp_call("script", {"code": code}, timeout=300)
        print(tool_text(sc_res) or json.dumps(sc_res, indent=2), flush=True)
        if sc_res.get("result", {}).get("isError"):
            raise RuntimeError("Populate script failed")

        print("Save:", tool_text(mcp_call("export", {"action": "save"}, timeout=30)), flush=True)
        time.sleep(1.5)

        if preview:
            times = [0.3, 0.8, 1.4, 2.3, 2.8, 3.3, 4.1, 4.9, 5.3, 5.9, 6.6, 7.4, 7.8, 8.3, 9.0, 9.8]
            print("Sheet:", preview_sheet(times), flush=True)
            return

        print("=== Rendering 60fps UI video ===", flush=True)
        try:
            print(tool_text(mcp_call("export", {"action": "timeline_view", "start": 0.0, "end": 10.0, "fit_tracks": True}, timeout=30)), flush=True)
        except Exception as ex:  # cosmetic only
            print("timeline_view skipped:", ex, flush=True)
        ui_res = mcp_call("export", {"action": "ui_video", "start": 0.0, "end": 10.0, "fps": 60, "out_path": UI_OUT}, timeout=300)
        print(tool_text(ui_res), flush=True)
        if ui_res.get("result", {}).get("isError"):
            raise RuntimeError("UI video export failed")

        print("=== Rendering 60fps video export ===", flush=True)
        name = f"{PROJECT_NAME}_VideoOnly_60fps.mp4"
        src = os.path.expanduser(f"~/Documents/SparkyEdit/MCP Exports/{name}")
        if os.path.isfile(src):
            os.remove(src)
        print(tool_text(mcp_call("export", {"action": "start", "filename": name, "start": 0.0, "end": 10.0, "codec": "h264", "quality": "high", "include_audio": False}, timeout=30)), flush=True)

        deadline = time.monotonic() + 240.0
        while time.monotonic() < deadline:
            time.sleep(1.0)
            st, _ = json.JSONDecoder().raw_decode(tool_text(mcp_call("state", {}, timeout=15)))
            if not st.get("exportRunning", True) and os.path.isfile(src) and os.path.getsize(src) > 0:
                print("Export finished:", src, flush=True)
                break
        else:
            raise RuntimeError("Video export timed out after 240s")
        shutil.copy2(src, VID_OUT)
        print("Saved:", UI_OUT, "and", VID_OUT, flush=True)
    finally:
        stop_app(proc)

    contact_sheet(VID_OUT, os.path.join(CAPTURES_DIR, "promo_14_video_only_60fps_sheet.png"))
    contact_sheet(UI_OUT, os.path.join(CAPTURES_DIR, "promo_14_ui_60fps_sheet.png"))


if __name__ == "__main__":
    main()
