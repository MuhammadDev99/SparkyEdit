#!/usr/bin/env python3
"""Generate and render the tenth 10-second 60 fps promo showcase: AI Rotoscoping.

One running clip (rotoscope.mp4), one AI matte, four ways to use it (4 acts of 2.5 s, one continuous 10 s stretch of the clip):
- Act 1 (0.0-2.5s): Text behind the subject: giant lettering sits between the footage and a cut-out copy of the runner
- Act 2 (2.5-5.0s): Colour pop: the world goes black-and-white with speed lines while the cut-out stays in colour, edges traced by an energy outline
- Act 3 (5.0-7.5s): Background replacement: a generated sunset world with drifting stars and light wrap on the cut-out
- Act 4 (7.5-10.0s): 3D behind the subject: extruded 3D lettering under a procedural sky with a camera orbit, the runner in front
- Both 60 fps Application UI video and 60 fps video-only export

The matte is made with the editor's own `roto` MCP tool (SAM-MT / Smart Brush): one click-style prompt on frame 0, then the
matte is propagated through the whole 10 s and saved as a RotoAsset + a native Rotoscope (fx.__roto) on the clip.

Usage:
    python3 Dev/Promo/make_10_rotoscoping_project.py            # full run: populate, roto, save, render both videos
    python3 Dev/Promo/make_10_rotoscoping_project.py --preview  # populate, roto + contact sheet of timeline frames only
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

from PIL import Image, ImageDraw, ImageFilter

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
EXE = os.path.join(ROOT, "bin", "Release", "net10.0", "SparkyEdit")
PROJECT_NAME = "Promo_10_Rotoscoping"
OUT_DIR = os.path.join(os.path.expanduser("~"), "Documents", "SparkyEdit", PROJECT_NAME)
PROJECT_PATH = os.path.join(OUT_DIR, f"{PROJECT_NAME}.sparky")
ASSET_DIR = os.path.join(OUT_DIR, "media")
PREVIEW_DIR = os.path.join(OUT_DIR, "preview")
CAPTURES_DIR = os.path.join(ROOT, "devout", "promo", "captures")
UI_OUT = os.path.join(CAPTURES_DIR, f"{PROJECT_NAME}_UI_60fps.mp4")
VID_OUT = os.path.join(CAPTURES_DIR, f"{PROJECT_NAME}_VideoOnly_60fps.mp4")
MCP_PORT = 47612
MCP_URL = f"http://127.0.0.1:{MCP_PORT}/mcp"
TRACK_COUNT = 14
W, H = 1920, 1080

SOURCE_VIDEO = "/home/muhammad/Desktop/SampleVideos/rotoscope.mp4"
VIDEO_PATH = os.path.join(ASSET_DIR, "rotoscope.mp4")
BACKDROP_PATH = os.path.join(ASSET_DIR, "sunset_world.png")
SRC_START = 17.9  # the runner grows toward the camera over the last third of the clip: 17.9s -> 27.9s

# Normalized 0..1 UV prompts for the runner on the first frame of the stretch (top-left origin, y down)
FG_POINTS = [[0.465, 0.36], [0.47, 0.42], [0.47, 0.51], [0.47, 0.59], [0.48, 0.68]]
BG_POINTS = [[0.15, 0.15], [0.85, 0.15], [0.20, 0.90], [0.80, 0.90]]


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


def wait_ready(proc, state_tool="state"):
    deadline = time.monotonic() + 45.0
    while time.monotonic() < deadline:
        if proc.poll() is not None:
            raise RuntimeError(f"SparkyEdit exited early with code {proc.returncode}")
        try:
            res = mcp_call(state_tool, {}, timeout=3)
            st, _ = json.JSONDecoder().raw_decode(tool_text(res))
            if st.get("editorReady") and st.get("projectOpen"):
                return
        except Exception:
            pass
        time.sleep(0.5)
    raise RuntimeError("SparkyEdit did not reach editorReady/projectOpen within 45s")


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


def write_empty_shell():
    os.makedirs(OUT_DIR, exist_ok=True)
    tracks = [
        {"Id": i + 1, "Index": i, "Name": f"T{i + 1}", "Kind": "Video", "Muted": False, "Solo": False, "Locked": False, "Visible": True,
         "SyncLocked": False, "Height": 44.0, "Clips": [], "Transitions": []}
        for i in range(TRACK_COUNT)
    ]
    markers = [
        {"Id": 1, "Start": 0, "Name": "Text Behind", "Color": "Cyan"},
        {"Id": 2, "Start": 150, "Name": "Colour Pop", "Color": "Amber"},
        {"Id": 3, "Start": 300, "Name": "New Background", "Color": "Magenta"},
        {"Id": 4, "Start": 450, "Name": "3D Behind", "Color": "Blue"},
    ]
    project = {
        "Format": "sparky", "FormatVersion": 13, "WrittenBy": "make_10_rotoscoping_project.py", "SavedAtUtc": "2026-12-14T00:00:00Z",
        "Project": {"Name": PROJECT_NAME, "ActiveTimelineId": 1},
        "Assets": [],
        "Timelines": [{
            "Id": 1, "Name": PROJECT_NAME, "FrameRate": "Fps60", "Width": W, "Height": H, "SampleRate": 48000, "PlayheadPosition": 0,
            "Zoom": 1.0, "ScrollOffsetX": 0.0, "ScrollOffsetY": 0.0, "Tracks": tracks, "Markers": markers,
        }],
        "OpenTimelineIds": [1], "NextId": 200,
    }
    with open(PROJECT_PATH, "w", encoding="utf-8") as f:
        json.dump(project, f, indent=2)


def launch_app():
    lock = PROJECT_PATH + ".lock"
    if os.path.isfile(lock):
        os.remove(lock)
    proc = subprocess.Popen([EXE, PROJECT_PATH, f"--mcp-port={MCP_PORT}"], cwd=ROOT, env=app_env(), stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    wait_ready(proc, "state")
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


# ---------------------------------------------------------------------------------------------- generated backdrop (Act 3)
def make_backdrop(path):
    """Synthwave sunset world: gradient sky, banded sun behind the runner, perspective neon floor grid."""
    w, h = W, H
    horizon = 640
    img = Image.new("RGB", (w, h))
    px = img.load()
    stops = [(0.0, (14, 8, 52)), (0.45, (92, 24, 128)), (0.8, (232, 62, 120)), (1.0, (255, 150, 90))]
    for y in range(horizon):
        t = y / horizon
        for i in range(len(stops) - 1):
            if stops[i][0] <= t <= stops[i + 1][0]:
                a, b = stops[i], stops[i + 1]
                u = (t - a[0]) / (b[0] - a[0])
                col = tuple(int(a[1][k] + (b[1][k] - a[1][k]) * u) for k in range(3))
                break
        for x in range(w):
            px[x, y] = col
    d = ImageDraw.Draw(img)
    # sun with horizontal slice bars cut out of its lower half
    cx, cy, r = 1010, 500, 250
    sun = Image.new("RGBA", (w, h), (0, 0, 0, 0))
    sd = ImageDraw.Draw(sun)
    for k in range(r * 2):
        yy = cy - r + k
        if yy >= horizon:
            break
        half = (r * r - (yy - cy) ** 2) ** 0.5 if abs(yy - cy) < r else 0
        t = k / (r * 2)
        col = (255, int(235 - 120 * t), int(120 - 40 * t), 255)
        sd.line([(cx - half, yy), (cx + half, yy)], fill=col)
    for i in range(7):  # slices
        y0 = cy + 40 + i * 28
        sd.rectangle([cx - r, y0, cx + r, y0 + 3 + i * 2], fill=(0, 0, 0, 0))
    img.paste(sun, (0, 0), sun)
    # floor
    d.rectangle([0, horizon, w, h], fill=(18, 6, 40))
    for i in range(1, 14):  # horizontal lines, spaced by perspective
        y = horizon + int((i / 13.0) ** 2.2 * (h - horizon))
        d.line([(0, y), (w, y)], fill=(255, 60, 200), width=2)
    for i in range(-14, 15):  # converging lines
        d.line([(w / 2 + i * 38, horizon), (w / 2 + i * 340, h)], fill=(70, 220, 255), width=2)
    glow = img.filter(ImageFilter.GaussianBlur(9))
    img = Image.blend(img, Image.composite(glow, img, Image.new("L", (w, h), 255)), 0.45)
    img.save(path)


def prepare_media(regen):
    os.makedirs(ASSET_DIR, exist_ok=True)
    write_empty_shell()
    if regen or not os.path.isfile(VIDEO_PATH):
        shutil.copy2(SOURCE_VIDEO, VIDEO_PATH)
    if regen or not os.path.isfile(BACKDROP_PATH):
        make_backdrop(BACKDROP_PATH)


# ---------------------------------------------------------------------------------------------- populate scripts (C#)
# Stage 1 runs BEFORE run_roto so fg is 100% opaque, unmasked, and free of downstream effects when SAM-MT captures frames.
POPULATE_STAGE1_CS = """
var video = Sparky.Assets.Import("__VIDEO__");
double S0 = __SRC0__;

// Track 8 (T9): the subject, continuous 10s stretch at full opacity for clean AI rotoscoping
var fg = Sparky.Timeline.AddClip(video, 8, 0.0, 10.0, S0);
fg.Effect("transform").Set("mode3d", false).Set("trackOrder", true);

Log("FGID=" + fg.Id);
"""

# Stage 2 runs AFTER run_roto so fx.__roto is already the FIRST effect on fg before energyoutline/lightwrap and opacity dips.
POPULATE_STAGE2_CS = """
var fg = Sparky.Timeline.Clip(__FGID__) ?? throw new Exception("Missing fg clip");
var video = Sparky.Assets.All.First(a => a.Id == fg.AssetId);
var world = Sparky.Assets.Import("__BACKDROP__");
double S0 = __SRC0__;

// ---------------------------------------------------------------- Track 0 (T1): the footage / background of each act (one continuous stretch of the clip)
var b1 = Sparky.Timeline.AddClip(video, 0, 0.0, 2.5, S0 + 0.0);
var b2 = Sparky.Timeline.AddClip(video, 0, 2.5, 2.5, S0 + 2.5);
var bk = Sparky.Timeline.AddClip(world, 0, 5.0, 2.5);
foreach (var c in new[] { b1, b2, fg })
    c.Effect("transform").Set("mode3d", false).Set("trackOrder", true).Set("scale", 107.0, 107.0);
bk.Effect("transform").Set("mode3d", false).Set("trackOrder", true);

// ---------------------------------------------------------------- ACT 1 (0.0-2.5s): text behind the subject
b1.Effect("tealorange").Set("Intensity", 55.0).Set("Teal Depth", 50.0).Set("Orange Pop", 45.0).Set("Contrast", 108.0);
var t1 = Sparky.Timeline.AddText("UNSTOPPABLE", 0.0, 2.5, 4, size: 300, color: "#FFFFFF", bold: false, font: "Bebas Neue");
t1.Effect("transform").Set("mode3d", false).Set("position", 0.0, -3.0);
t1.Effect("text").Set("letterMode", 5).Set("letterOrder", 2).Set("letterOverlap", 60.0)
    .Key("letterProgress", 0.0, 0.0).Key("letterProgress", 1.0, 100.0);

// ---------------------------------------------------------------- ACT 2 (2.5-5.0s): colour pop, the grade only touches the world behind the cut-out
b2.Effect("blackandwhite").Set("Amount", 100.0);
b2.Effect("brightnesscontrast").Set("Brightness", -14.0).Set("Contrast", 28.0);
b2.Effect("vignetteblur").Set("Blur", 60.0).Set("Radius", 40.0);
var speed = Sparky.Timeline.AddAdjustment(2.5, 2.5, 2);
speed.Effect("speedlines").Set("Color", 1.0, 1.0, 1.0, 1.0).Set("Style", 1.0).Set("Density", 70.0).Set("Speed", 160.0).Set("Opacity", 60.0);
fg.Effect("energyoutline").Set("Glow Radius", 3.5).Set("Thickness", 1.6).Set("Hue", 190.0).Set("Turbulence", 40.0)
    .Key("Intensity", 0.0, 0.0).Key("Intensity", 2.4, 0.0).Key("Intensity", 2.8, 130.0).Key("Intensity", 4.7, 130.0).Key("Intensity", 5.0, 0.0);

// ---------------------------------------------------------------- ACT 3 (5.0-7.5s): background replaced by a generated world, light wrap sits the subject in it
var stars = Sparky.Timeline.AddAdjustment(5.0, 2.5, 2);
stars.Effect("starfield").Set("Color", 1.0, 0.85, 0.95, 1.0).Set("Speed", 70.0).Set("Density", 45.0).Set("Warp Streaks", 30.0).Set("Background", 0.0);
fg.Effect("lightwrap").Set("Width", 2.2).Set("Softness", 6.0)
    .Key("Intensity", 0.0, 0.0).Key("Intensity", 4.9, 0.0).Key("Intensity", 5.3, 130.0).Key("Intensity", 7.3, 130.0).Key("Intensity", 7.5, 0.0);

// ---------------------------------------------------------------- ACT 4 (7.5-10.0s): real 3D lettering behind the subject, under a procedural sky
var sky = Sparky.Timeline.AddShape("Sky", 7.5, 2.5, 1);
sky.Effect("sky").Set("timeOfDay", 17.7).Set("cloudCoverage", 40.0).Set("stars", 80.0).Set("haze", 25.0).Set("lightScene", 1.0).Set("lightIntensity", 110.0);
var key = Sparky.Timeline.AddShape("Light", 7.5, 2.5, 2);
key.Effect("transform").Set("position", -30.0, -24.0, 38.0);
key.Effect("light").Set("intensity", 170.0).Set("range", 20.0).Set("castShadows", 1.0);
var cam = Sparky.Timeline.AddShape("Camera", 7.5, 2.5, 3);
cam.Effect("transform").Set("position", 0.0, 0.0, 0.0).Key("rotation", 0.0, 0.0, 6.0, 0.0).Key("rotation", 2.5, 0.0, -6.0, 0.0);
var d3 = Sparky.Timeline.AddText("BEHIND", 7.5, 2.5, 4, size: 330, color: "#FFFFFF", bold: true, font: "Bebas Neue");
d3.Effect("transform").Set("mode3d", true).Set("position", 0.0, -6.0, 0.0)
    .Key("rotation", 0.0, 0.0, -34.0, 0.0).Key("rotation", 2.5, 0.0, -8.0, 0.0);
d3.Effect("text3d").Set("depth", 150.0).Set("color", 0.16, 0.38, 0.95, 1.0);
d3.Effect("text").Set("letterMode", 5).Set("letterOrder", 2).Set("letterOverlap", 65.0)
    .Key("letterProgress", 0.0, 0.0).Key("letterProgress", 1.0, 100.0);

// ---------------------------------------------------------------- fades: every act dips through black at its edges, the subject dips with them
foreach (var c in new[] { b1, b2, bk, t1, speed, stars, d3 })
    c.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.18, 100.0).Key("opacity", 2.32, 100.0).Key("opacity", 2.5, 0.0);
fg.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.18, 100.0)
    .Key("opacity", 2.32, 100.0).Key("opacity", 2.5, 0.0).Key("opacity", 2.68, 100.0)
    .Key("opacity", 4.82, 100.0).Key("opacity", 5.0, 0.0).Key("opacity", 5.18, 100.0)
    .Key("opacity", 7.32, 100.0).Key("opacity", 7.5, 0.0).Key("opacity", 7.68, 100.0)
    .Key("opacity", 9.82, 100.0).Key("opacity", 10.0, 0.0);

// ---------------------------------------------------------------- Track 10 (T11): act subtitles
string[] subs = {
    "01 / TEXT BEHIND THE SUBJECT  -  AI MATTE, FOLLOWED FRAME BY FRAME",
    "02 / COLOUR POP  -  GRADE THE WORLD, NOT THE SUBJECT",
    "03 / REPLACE THE BACKGROUND  -  CLEAN EDGES, LIGHT WRAPPED IN",
    "04 / 3D BEHIND THE SUBJECT  -  LIT SCENE, REAL CAMERA ORBIT" };
string[] subColors = { "#7FE0FF", "#FDE047", "#F9A8D4", "#86EFAC" };
for (int i = 0; i < 4; i++)
{
    var s = Sparky.Timeline.AddText(subs[i], i * 2.5, 2.5, 10, size: 34, color: subColors[i], bold: true, font: "Ubuntu Sans");
    s.Effect("transform").Set("mode3d", false).Set("position", 0.0, 41.0);
    s.Effect("dropshadow").Set("Color", 0.0, 0.0, 0.0, 0.85).Set("Distance", 0.4).Set("Softness", 1.2);
    s.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.2, 100.0).Key("opacity", 2.3, 100.0).Key("opacity", 2.5, 0.0);
}

// ---------------------------------------------------------------- Track 11 (T12): header title
var title = Sparky.Timeline.AddText("AI ROTOSCOPING", 0.0, 10.0, 11, size: 84, color: "#FFFFFF", bold: false, font: "Bebas Neue");
title.Effect("transform").Set("mode3d", false).Set("position", 0.0, -40.0);
title.Effect("dropshadow").Set("Color", 0.0, 0.0, 0.0, 0.85).Set("Distance", 0.4).Set("Softness", 1.2);
title.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.35, 100.0);

// ---------------------------------------------------------------- Track 12 (T13): gentle master bloom
var glow = Sparky.Timeline.AddAdjustment(0.0, 10.0, 12);
glow.Effect("deepglow").Set("Threshold", 75.0).Set("Exposure", 16.0).Set("Radius", 50.0).Set("Chromatic", 4.0).Set("Core Weight", 25.0);
"""


def build_stage1_script():
    return POPULATE_STAGE1_CS.replace("__VIDEO__", VIDEO_PATH).replace("__SRC0__", f"{SRC_START}")


def build_stage2_script(fg_id):
    return (POPULATE_STAGE2_CS
            .replace("__FGID__", str(fg_id))
            .replace("__BACKDROP__", BACKDROP_PATH)
            .replace("__SRC0__", f"{SRC_START}"))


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


def run_roto(clip_id):
    """The editor's native AI rotoscoping on the subject clip: prompt points on frame 0, then matte propagation through the stretch."""
    print(f"=== AI rotoscoping clip #{clip_id} (SAM-MT / Smart Brush) ===", flush=True)
    t0 = time.time()
    res = mcp_call("roto", {
        "clip_id": clip_id, "fg_points": FG_POINTS, "bg_points": BG_POINTS,
        "fps": 30, "feather": 0.5, "expansion": 0.0, "smooth": True, "invert": False, "name": "Runner Matte",
    }, timeout=2400)
    txt = tool_text(res)
    print(f"roto finished in {time.time() - t0:.0f}s:\n{txt}", flush=True)
    if res.get("result", {}).get("isError"):
        raise RuntimeError("roto failed")
    try:
        info, _ = json.JSONDecoder().raw_decode(txt)
        covered, total = info.get("coveredFrames", 0), info.get("totalFrames", 0)
        if total and covered < total:
            print(f"WARNING: the matte only covers {covered}/{total} frames (propagation stopped early)", flush=True)
    except Exception:
        pass
    return txt


# ---------------------------------------------------------------------------------------------- main
def contact_sheet(video, out_png, cols=3, rows=3):
    subprocess.run(["ffmpeg", "-y", "-loglevel", "error", "-i", video, "-vf", f"fps={cols * rows}/10,scale=640:-1,tile={cols}x{rows}", "-frames:v", "1", out_png], check=False)


def main():
    preview = "--preview" in sys.argv
    regen = "--regen" in sys.argv
    os.makedirs(CAPTURES_DIR, exist_ok=True)
    os.makedirs(PREVIEW_DIR, exist_ok=True)
    prepare_media(regen)
    if "--media-only" in sys.argv:
        return

    write_empty_shell()
    proc = launch_app()
    try:
        print(f"=== Stage 1: Adding subject clip for {PROJECT_NAME} ===", flush=True)
        code1 = build_stage1_script()
        sc1_res = mcp_call("script", {"code": code1}, timeout=600)
        sc1_txt = tool_text(sc1_res) or json.dumps(sc1_res, indent=2)
        print(sc1_txt, flush=True)
        if sc1_res.get("result", {}).get("isError"):
            raise RuntimeError("Stage 1 script failed")
        m = re.search(r"FGID=(\d+)", sc1_txt)
        if not m:
            raise RuntimeError("Stage 1 script did not report the subject clip id")
        fg_id = int(m.group(1))

        run_roto(fg_id)

        print(f"=== Stage 2: Populating 4 acts for {PROJECT_NAME} ===", flush=True)
        code2 = build_stage2_script(fg_id)
        with open(os.path.join(OUT_DIR, "populate.cs.txt"), "w", encoding="utf-8") as f:
            f.write(code1 + "\n\n// --- STAGE 2 ---\n" + code2)
        sc2_res = mcp_call("script", {"code": code2}, timeout=600)
        sc2_txt = tool_text(sc2_res) or json.dumps(sc2_res, indent=2)
        print(sc2_txt, flush=True)
        if sc2_res.get("result", {}).get("isError"):
            raise RuntimeError("Stage 2 script failed")

        save_res = mcp_call("export", {"action": "save"}, timeout=30)
        print("Save:", tool_text(save_res), flush=True)
        time.sleep(1.5)

        if preview:
            sheet = preview_sheet([0.4, 1.2, 2.2, 3.0, 3.8, 4.6, 5.4, 6.4, 7.2, 8.0, 8.9, 9.7])
            print("Sheet:", sheet, flush=True)
            return

        print("=== Rendering 60fps UI video ===", flush=True)
        ui_res = mcp_call("export", {"action": "ui_video", "start": 0.0, "end": 10.0, "fps": 60, "panel": "effect_controls", "select_clip_id": fg_id, "out_path": UI_OUT}, timeout=300)
        print(tool_text(ui_res), flush=True)
        if ui_res.get("result", {}).get("isError"):
            raise RuntimeError("UI video export failed")

        print("=== Rendering 60fps video export ===", flush=True)
        exported_name = f"{PROJECT_NAME}_VideoOnly_60fps.mp4"
        exported_src = os.path.expanduser(f"~/Documents/SparkyEdit/MCP Exports/{exported_name}")
        if os.path.isfile(exported_src):
            os.remove(exported_src)
        vid_res = mcp_call("export", {"action": "start", "filename": exported_name, "start": 0.0, "end": 10.0, "codec": "h264", "quality": "high", "include_audio": False}, timeout=30)
        print(tool_text(vid_res), flush=True)

        exp_deadline = time.monotonic() + 240.0
        while time.monotonic() < exp_deadline:
            time.sleep(1.0)
            st_obj, _ = json.JSONDecoder().raw_decode(tool_text(mcp_call("state", {}, timeout=15)))
            if not st_obj.get("exportRunning", True) and os.path.isfile(exported_src) and os.path.getsize(exported_src) > 0:
                print("Export finished:", exported_src, flush=True)
                break
        else:
            raise RuntimeError("Video export timed out after 240s")

        shutil.copy2(exported_src, VID_OUT)
        print("Saved:", UI_OUT, "and", VID_OUT, flush=True)
    finally:
        stop_app(proc)

    contact_sheet(VID_OUT, os.path.join(CAPTURES_DIR, "promo_10_video_only_60fps_sheet.png"))
    contact_sheet(UI_OUT, os.path.join(CAPTURES_DIR, "promo_10_ui_60fps_sheet.png"))


if __name__ == "__main__":
    main()
