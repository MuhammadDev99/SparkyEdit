#!/usr/bin/env python3
"""Generate and render the thirteenth 10-second 60 fps promo showcase: .spcustom Live 3D Worlds.

Showcases the four bundled out-of-process worlds (CustomElements/*), each driven live by keyframed custom parameters:
- Act 1 (0.0-2.5s): Fireworks       - launch rate, burst size and gravity keyframed
- Act 2 (2.5-5.0s): Procedural Tree - grows branch by branch; wind, branch angle and leaf hue keyframed
- Act 3 (5.0-7.5s): Balloon Pop     - real 3D geometry (meshes + lights) lit under a sky, orbited by a camera
- Act 4 (7.5-10.0s): Time Counter   - glowing seven-segment countdown; glow and size keyframed
- Both 60 fps Application UI video and 60 fps video-only export

Usage:
    python3 Dev/Promo/make_13_custom_worlds_project.py            # full render
    python3 Dev/Promo/make_13_custom_worlds_project.py --preview  # populate + preview sheet only
"""

import base64
import glob
import json
import os
import shutil
import subprocess
import sys
import time
import urllib.request

import numpy as np
from PIL import Image

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
EXE = os.path.join(ROOT, "bin", "Release", "net10.0", "SparkyEdit")
PROJECT_NAME = "Promo_13_Custom_Worlds"
OUT_DIR = os.path.join(os.path.expanduser("~"), "Documents", "SparkyEdit", PROJECT_NAME)
PROJECT_PATH = os.path.join(OUT_DIR, f"{PROJECT_NAME}.sparky")
MEDIA_DIR = os.path.join(OUT_DIR, "media")
PREVIEW_DIR = os.path.join(OUT_DIR, "preview")
CAPTURES_DIR = os.path.join(ROOT, "devout", "promo", "captures")
UI_OUT = os.path.join(CAPTURES_DIR, f"{PROJECT_NAME}_UI_60fps.mp4")
VID_OUT = os.path.join(CAPTURES_DIR, f"{PROJECT_NAME}_VideoOnly_60fps.mp4")
MCP_PORT = 47615
MCP_URL = f"http://127.0.0.1:{MCP_PORT}/mcp"
TRACK_COUNT = 11
W, H = 1920, 1080

ELEMENTS = os.path.join(ROOT, "CustomElements")
FIREWORKS = os.path.join(ELEMENTS, "fireworks", "clip.spcustom")
TREE = os.path.join(ELEMENTS, "procedural-tree", "clip.spcustom")
BALLOON = os.path.join(ELEMENTS, "balloon-pop", "clip.spcustom")
COUNTER = os.path.join(ELEMENTS, "time-counter", "clip.spcustom")
BG_NIGHT = os.path.join(MEDIA_DIR, "bg_night.png")
BG_DUSK = os.path.join(MEDIA_DIR, "bg_dusk.png")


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


def wait_ready(proc):
    deadline = time.monotonic() + 45.0
    while time.monotonic() < deadline:
        if proc.poll() is not None:
            raise RuntimeError(f"SparkyEdit exited early with code {proc.returncode}")
        try:
            st, _ = json.JSONDecoder().raw_decode(tool_text(mcp_call("state", {}, timeout=3)))
            if st.get("editorReady") and st.get("projectOpen"):
                return
        except Exception:
            pass
        time.sleep(0.5)
    raise RuntimeError("SparkyEdit did not reach editorReady/projectOpen within 45s")


def launch_app():
    lock = PROJECT_PATH + ".lock"
    if os.path.isfile(lock):
        os.remove(lock)
    proc = subprocess.Popen([EXE, PROJECT_PATH, f"--mcp-port={MCP_PORT}"], cwd=ROOT, env=app_env(), stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    wait_ready(proc)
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


# ---------------------------------------------------------------------------------------------- assets
def make_backdrop(path, top, mid, bottom, glow_rgb, seed):
    """Vertical gradient with a soft central glow and fine grain (numpy, 1920x1080)."""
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


def generate_assets():
    os.makedirs(MEDIA_DIR, exist_ok=True)
    make_backdrop(BG_NIGHT, (3, 5, 14), (8, 12, 30), (4, 6, 16), (10, 16, 40), 1301)
    make_backdrop(BG_DUSK, (16, 24, 52), (58, 54, 86), (24, 20, 34), (60, 40, 34), 1302)


def write_empty_shell():
    os.makedirs(OUT_DIR, exist_ok=True)
    tracks = [
        {"Id": i + 1, "Index": i, "Name": f"T{i + 1}", "Kind": "Video", "Muted": False, "Solo": False, "Locked": False, "Visible": True,
         "SyncLocked": False, "Height": 44.0, "Clips": [], "Transitions": []}
        for i in range(TRACK_COUNT)
    ]
    markers = [
        {"Id": 1, "Start": 0, "Name": "01 Fireworks", "Color": "Amber"},
        {"Id": 2, "Start": 150, "Name": "02 Procedural Tree", "Color": "Green"},
        {"Id": 3, "Start": 300, "Name": "03 Balloon Pop 3D", "Color": "Magenta"},
        {"Id": 4, "Start": 450, "Name": "04 Time Counter", "Color": "Cyan"},
    ]
    project = {
        "Format": "sparky", "FormatVersion": 13, "WrittenBy": "make_13_custom_worlds_project.py", "SavedAtUtc": "2026-12-14T00:00:00Z",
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


# ---------------------------------------------------------------------------------------------- populate script
def build_populate_script():
    def esc(p):
        return p.replace("\\", "\\\\").replace('"', '\\"')

    return f"""
var bgNight = Sparky.Assets.Import("{esc(BG_NIGHT)}");
var bgDusk  = Sparky.Assets.Import("{esc(BG_DUSK)}");
var fwAsset = Sparky.Assets.Import("{esc(FIREWORKS)}");
var trAsset = Sparky.Assets.Import("{esc(TREE)}");
var bpAsset = Sparky.Assets.Import("{esc(BALLOON)}");
var tcAsset = Sparky.Assets.Import("{esc(COUNTER)}");

// ---------------------------------------------------------------- ACT 1 (0.0-2.5s): Fireworks, parameters keyframed live
var bg1 = Sparky.Timeline.AddClip(bgNight, 1, 0.0, 2.5);
bg1.Effect("transform").Set("mode3d", false).Set("trackOrder", true);

var fw = Sparky.Timeline.AddClip(fwAsset, 2, 0.0, 2.5);
fw.Effect("transform").Set("mode3d", false).Set("trackOrder", true).Set("scale", 150.0, 150.0);
fw.Effect("custom").Set("fwSparks", 150.0).Set("fwSeed", 11.0)
    .Key("fwRate", 0.0, 1.0).Key("fwRate", 1.25, 3.6).Key("fwRate", 2.5, 2.0)
    .Key("fwSize", 0.0, 0.8).Key("fwSize", 1.25, 1.5).Key("fwSize", 2.5, 1.2)
    .Key("fwGravity", 0.0, 0.6).Key("fwGravity", 2.5, 1.5);

// ---------------------------------------------------------------- ACT 2 (2.5-5.0s): Procedural Tree grows; wind, angle, leaf hue keyframed
var bg2 = Sparky.Timeline.AddClip(bgDusk, 1, 2.5, 2.5);
bg2.Effect("transform").Set("mode3d", false).Set("trackOrder", true);

var tree = Sparky.Timeline.AddClip(trAsset, 2, 2.5, 2.5);
tree.Effect("transform").Set("mode3d", false).Set("trackOrder", true).Set("scale", 150.0, 150.0);
tree.Effect("custom").Set("trSeed", 8.0).Set("trGrowTime", 1.8).Set("trDepth", 10.0).Set("trLeaves", 1.0)
    .Key("trWind", 0.0, 0.2).Key("trWind", 2.5, 1.8)
    .Key("trSpread", 0.0, 20.0).Key("trSpread", 2.5, 38.0)
    .Key("trLeafHue", 0.0, 0.30).Key("trLeafHue", 1.6, 0.30).Key("trLeafHue", 2.5, 0.06);

// ---------------------------------------------------------------- ACT 3 (5.0-7.5s): Balloon Pop, real 3D geometry under a sky, orbit camera
var sky = Sparky.Timeline.AddShape("Sky", 5.0, 2.5, 1);
sky.Effect("sky").Set("timeOfDay", 17.0).Set("cloudCoverage", 40.0).Set("stars", 30.0).Set("lightScene", 1.0).Set("lightIntensity", 130.0);

var light = Sparky.Timeline.AddShape("Light", 5.0, 2.5, 3);
light.Effect("transform").Set("position", 200.0, -300.0, 300.0);
light.Effect("light").Set("intensity", 240.0).Set("range", 2000.0);

var cam = Sparky.Timeline.AddShape("Camera", 5.0, 2.5, 4);
cam.Effect("transform").Set("position", 0.0, 0.0, 0.0)
    .Key("rotation", 0.0, 0.0, -18.0, 0.0).Key("rotation", 2.5, 0.0, 18.0, 0.0);

var bp = Sparky.Timeline.AddClip(bpAsset, 2, 5.0, 2.5);
bp.Effect("transform").Set("mode3d", true).Set("position", 0.0, 0.0, -600.0).Set("scale", 380.0, 380.0, 380.0);
bp.Effect("custom").Set("bpPop", 1.0).Set("bpSize", 1.0).Set("bpWater", 1.0).Set("bpFloor", true).Set("bpSeed", 7.0);

// ---------------------------------------------------------------- ACT 4 (7.5-10.0s): Time Counter, glow and size keyframed
var bg4 = Sparky.Timeline.AddClip(bgNight, 1, 7.5, 2.5);
bg4.Effect("transform").Set("mode3d", false).Set("trackOrder", true);

var tc = Sparky.Timeline.AddClip(tcAsset, 2, 7.5, 2.5);
tc.Effect("transform").Set("mode3d", false).Set("trackOrder", true).Set("scale", 150.0, 150.0);
tc.Effect("custom").Set("tcCountdown", true).Set("tcStartSec", 2.5).Set("tcHundredths", true).Set("tcBar", true)
    .Key("tcGlow", 0.0, 0.4).Key("tcGlow", 2.5, 1.4)
    .Key("tcSize", 0.0, 0.8).Key("tcSize", 2.5, 1.2);

// ---------------------------------------------------------------- Track 9 (T10): Act Subtitles
string[] subs = {{
    "01 / FIREWORKS  ·  LAUNCH RATE, BURST SIZE & GRAVITY KEYFRAMED LIVE",
    "02 / PROCEDURAL TREE  ·  GROWS BRANCH BY BRANCH, WIND & LEAF HUE KEYFRAMED",
    "03 / BALLOON POP  ·  REAL 3D GEOMETRY, LIT, SHADOWED & ORBITABLE",
    "04 / TIME COUNTER  ·  GLOWING SEVEN-SEGMENT COUNTDOWN, FULLY KEYFRAMABLE"
}};
string[] subCols = {{ "#FDE047", "#86EFAC", "#F9A8D4", "#7FE0FF" }};
for (int i = 0; i < 4; i++)
{{
    var s = Sparky.Timeline.AddText(subs[i], i * 2.5, 2.5, 9, size: 30, color: subCols[i], bold: true, font: "Ubuntu Sans");
    s.Effect("transform").Set("mode3d", false).Set("position", 0.0, 41.0);
    s.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.2, 100.0).Key("opacity", 2.3, 100.0).Key("opacity", 2.5, 0.0);
}}

// ---------------------------------------------------------------- Track 10 (T11): Header Title
var title = Sparky.Timeline.AddText(".SPCUSTOM LIVE 3D WORLDS", 0.0, 10.0, 10, size: 72, color: "#FFFFFF", bold: true, font: "Ubuntu Sans");
title.Effect("transform").Set("mode3d", false).Set("position", 0.0, -40.0);
title.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.35, 100.0);
"""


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


def preview_sheet(times):
    tiles = []
    for t in times:
        res = mcp_call("preview", {"kind": "timeline", "time": t, "max_width": 800}, timeout=120)
        got = capture_tool_images(res, f"frame_{int(t * 10):03d}")
        if got:
            tiles.append(got[0])
        else:
            print("No image in preview result:", json.dumps(res)[:400], flush=True)
    if not tiles:
        return None
    imgs = [Image.open(p) for p in tiles]
    tw, th = imgs[0].size
    cols = 3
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
    generate_assets()
    write_empty_shell()

    proc = launch_app()
    try:
        print(f"=== Populating {PROJECT_NAME} ===", flush=True)
        code = build_populate_script()
        with open(os.path.join(OUT_DIR, "populate.cs.txt"), "w", encoding="utf-8") as f:
            f.write(code)
        sc_res = mcp_call("script", {"code": code}, timeout=300)
        print(tool_text(sc_res) or json.dumps(sc_res, indent=2), flush=True)
        if sc_res.get("result", {}).get("isError"):
            raise RuntimeError("Populate script failed")

        print("Save:", tool_text(mcp_call("export", {"action": "save"}, timeout=30)), flush=True)
        time.sleep(1.5)

        if preview:
            print("Sheet:", preview_sheet([0.4, 1.2, 2.2, 3.0, 3.8, 4.8, 5.4, 6.0, 7.0, 7.9, 8.8, 9.7]), flush=True)
            return

        print("=== Rendering 60fps UI video ===", flush=True)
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

    contact_sheet(VID_OUT, os.path.join(CAPTURES_DIR, "promo_13_video_only_60fps_sheet.png"))
    contact_sheet(UI_OUT, os.path.join(CAPTURES_DIR, "promo_13_ui_60fps_sheet.png"))


if __name__ == "__main__":
    main()
