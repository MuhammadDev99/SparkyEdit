#!/usr/bin/env python3
"""Generate and render the sixteenth 10-second 60 fps promo showcase: AI Slow-Mo (RIFE) + Speed Ramp keyframes + Auto Motion Blur.

Source footage: ~/Desktop/SampleVideos/SlowMotion.mp4 (a motocross jump, 1280x720, 30 fps, 5.6 s).

Acts:
- Act 1 (0.0-3.0s): SPLIT SCREEN at 50% speed. Left = plain slow motion (the 30 fps frames are simply held), right = AI Slow-Mo (RIFE 4x, 120 fps frames, 'Smooth Frames' effect).
- Act 2 (3.0-7.0s): ONE clip, Speed Ramp keyframes (100% -> 30% at the jump -> 150% -> 300%) with AI frames. The UI video shows the Effect Controls panel on this clip,
  so the Speed keyframes are visible while they play.
- Act 3 (7.0-10.0s): SPLIT SCREEN at full speed: Auto Motion Blur off (left) vs on (right).
- UI video: act 1 has the AI Slow-Mo panel open (clip selected, '100% cached at 8x'), acts 2 and 3 have Effect Controls open on the clip that matters. Three captures are joined.

The AI Slow-Mo cache is generated with the same RIFE worker the panel uses (Dev/Promo/slowmo_cache.py), because the panel itself only runs from the UI.

Usage:
    python3 Dev/Promo/make_16_slowmo_speedramp_project.py              # full run: cache, populate, save, render both videos
    python3 Dev/Promo/make_16_slowmo_speedramp_project.py --probe      # populate only and print clip start/end times
    python3 Dev/Promo/make_16_slowmo_speedramp_project.py --preview    # populate + screenshot contact sheet only
    python3 Dev/Promo/make_16_slowmo_speedramp_project.py --ui-test    # populate + 1 s UI captures of each panel to check what is on screen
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

from PIL import Image, ImageDraw, ImageFont

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import slowmo_cache  # noqa: E402

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
EXE = os.path.join(ROOT, "bin", "Release", "net10.0", "SparkyEdit")
PROJECT_NAME = "Promo_16_SlowMo_SpeedRamp"
OUT_DIR = os.path.join(os.path.expanduser("~"), "Documents", "SparkyEdit", PROJECT_NAME)
PROJECT_PATH = os.path.join(OUT_DIR, f"{PROJECT_NAME}.sparky")
ASSET_DIR = os.path.join(OUT_DIR, "media")
PREVIEW_DIR = os.path.join(OUT_DIR, "preview")
CAPTURES_DIR = os.path.join(ROOT, "devout", "promo", "captures")
UI_OUT = os.path.join(CAPTURES_DIR, f"{PROJECT_NAME}_UI_60fps.mp4")
VID_OUT = os.path.join(CAPTURES_DIR, f"{PROJECT_NAME}_VideoOnly_60fps.mp4")
SOURCE_VIDEO = os.path.expanduser("~/Desktop/SampleVideos/SlowMotion.mp4")
MCP_PORT = 47616
MCP_URL = f"http://127.0.0.1:{MCP_PORT}/mcp"
TRACK_COUNT = 8
W, H = 1920, 1080
RIFE_MULT = 4  # the panel default (4x Smooth Slow-Mo): 30 fps source -> 120 fps cache. At 50% speed a 60 fps output frame steps exactly 1/120 s, so every output frame is a NEW interpolated frame

FONT_DIR = os.path.join(os.path.expanduser("~"), ".local", "share", "fonts", "PromoFonts")
BEBAS = os.path.join(FONT_DIR, "BebasNeue-Regular.ttf")
ORBITRON = os.path.join(FONT_DIR, "Orbitron[wght].ttf")
FALLBACK = "/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf"

# source seconds of the footage used by each act, and the act's place on the timeline (seconds)
A1_START, A1_DUR, A1_SRC, A1_SRC_LEN = 0.0, 3.0, 1.2, 1.5    # 1.5 s of footage at 50% speed = 3.0 s
A1_SPEED = 50.0
A2_START, A2_DUR, A2_SRC = 3.0, 4.0, 0.9
A3_START, A3_DUR, A3_SRC = 7.0, 3.0, 1.0
# Speed Ramp keys of act 2: (seconds into the clip, speed in %)
RAMP_KEYS = [(0.0, 100.0), (0.8, 100.0), (1.4, 30.0), (3.0, 30.0), (3.6, 150.0), (4.0, 300.0)]


def font(path, size):
    for p in (path, FALLBACK):
        if p and os.path.isfile(p):
            try:
                return ImageFont.truetype(p, size)
            except OSError:
                pass
    return ImageFont.load_default()


def ramp_source_seconds():
    """Footage seconds the ramp keys consume (trapezoid rule on the speed curve): used to check the clip stays inside the 5.6 s file."""
    total = 0.0
    for (t0, s0), (t1, s1) in zip(RAMP_KEYS, RAMP_KEYS[1:]):
        total += (t1 - t0) * (s0 + s1) / 200.0
    return total


# ---------------------------------------------------------------------------------------------- overlay art (full 1920x1080 pictures)
def pill(d, box, text, sub, color, fill=(8, 14, 24, 225)):
    x0, y0, x1, y1 = box
    d.rounded_rectangle(box, radius=16, fill=fill, outline=color + (255,), width=3)
    d.text((x0 + 20, y0 + 4), text, font=font(BEBAS, 54), fill=(255, 255, 255, 255))
    d.text((x0 + 22, y0 + 66), sub, font=font(ORBITRON, 15), fill=color + (255,))


def split_labels_png(path, left, right, lcol, rcol):
    """Two pills above the two halves (each half is a 960x540 picture centred vertically) and a divider between them."""
    im = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    d = ImageDraw.Draw(im)
    pill(d, (60, 150, 900, 250), left[0], left[1], lcol)
    pill(d, (1020, 150, 1860, 250), right[0], right[1], rcol)
    d.rectangle([958, 270, 962, 810], fill=(255, 255, 255, 235))
    d.rectangle([0, 266, 960, 270], fill=lcol + (255,))
    d.rectangle([960, 266, 1920, 270], fill=rcol + (255,))
    im.save(path)


def moving_object_png(path):
    """A bold, high-contrast badge with hard edges and stripes: the thing that flies across each half in act 3 (blur shows best on crisp detail)."""
    s = 420
    im = Image.new("RGBA", (s, s), (0, 0, 0, 0))
    d = ImageDraw.Draw(im)
    d.rounded_rectangle([10, 10, s - 10, s - 10], radius=70, fill=(255, 90, 200, 255), outline=(255, 255, 255, 255), width=10)
    for x in range(40, s - 40, 60):
        d.rectangle([x, 40, x + 24, s - 40], fill=(255, 255, 255, 70))
    d.text((s // 2, s // 2), "GO", font=font(BEBAS, 230), fill=(255, 255, 255, 255), anchor="mm")
    im.save(path)


def title_png(path, title, sub, color=(80, 220, 255)):
    im = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    d = ImageDraw.Draw(im)
    d.rounded_rectangle([60, 850, 1280, 1020], radius=26, fill=(6, 10, 18, 215), outline=color + (255,), width=3)
    d.text((96, 860), title, font=font(BEBAS, 104), fill=(255, 255, 255, 255))
    d.text((100, 968), sub, font=font(ORBITRON, 24), fill=color + (255,))
    im.save(path)


def ramp_badge_png(path):
    """Small caption in the corner of act 2: what the viewer sees in Effect Controls."""
    im = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    d = ImageDraw.Draw(im)
    d.rounded_rectangle([1260, 60, 1860, 150], radius=16, fill=(8, 14, 24, 215), outline=(255, 190, 40, 255), width=3)
    d.text((1282, 66), "SPEED KEYFRAMES", font=font(BEBAS, 48), fill=(255, 255, 255, 255))
    d.text((1284, 118), "100%  >  30%  >  150%  >  300%", font=font(ORBITRON, 15), fill=(255, 190, 40, 255))
    im.save(path)


# ---------------------------------------------------------------------------------------------- MCP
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


def wait_ready(proc):
    deadline = time.monotonic() + 60.0
    while time.monotonic() < deadline:
        if proc.poll() is not None:
            raise RuntimeError(f"SparkyEdit exited early with code {proc.returncode}")
        try:
            res = mcp_call("state", {}, timeout=3)
            st, _ = json.JSONDecoder().raw_decode(tool_text(res))
            if st.get("editorReady") and st.get("projectOpen"):
                return
        except Exception:
            pass
        time.sleep(0.5)
    raise RuntimeError("SparkyEdit did not reach editorReady/projectOpen within 60s")


def contact_sheet(video, out_png, cols=3, rows=3):
    subprocess.run(["ffmpeg", "-y", "-loglevel", "error", "-i", video, "-vf", f"fps={cols * rows}/10,scale=640:-1,tile={cols}x{rows}", "-frames:v", "1", out_png], check=False)


def frame_from(res, path):
    for item in res.get("result", {}).get("content", []):
        data = item.get("data") or (item.get("source", {}) or {}).get("data")
        if data:
            with open(path, "wb") as f:
                f.write(base64.b64decode(data))
            return True
    return False


# ---------------------------------------------------------------------------------------------- project shell
def write_empty_shell():
    os.makedirs(OUT_DIR, exist_ok=True)
    tracks = [
        {"Id": i + 1, "Index": i, "Name": f"T{i + 1}", "Kind": "Video", "Muted": False, "Solo": False, "Locked": False, "Visible": True,
         "SyncLocked": False, "Height": 44.0, "Clips": [], "Transitions": []}
        for i in range(TRACK_COUNT)
    ]
    markers = [
        {"Id": 1, "Start": 0, "Name": "AI Slow-Mo vs none", "Color": "Cyan"},
        {"Id": 2, "Start": int(A2_START * 60), "Name": "Speed Ramp keyframes", "Color": "Amber"},
        {"Id": 3, "Start": int(A3_START * 60), "Name": "Auto Motion Blur", "Color": "Magenta"},
    ]
    project = {
        "Format": "sparky", "FormatVersion": 13, "WrittenBy": "make_16_slowmo_speedramp_project.py", "SavedAtUtc": "2026-12-14T00:00:00Z",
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


# ---------------------------------------------------------------------------------------------- populate script (C#)
TEMPLATE = r'''
var vid = Sparky.Assets.Import("__VID__");
var imgS1 = Sparky.Assets.Import("__S1__");
var imgS3 = Sparky.Assets.Import("__S3__");
var imgT1 = Sparky.Assets.Import("__T1__");
var imgT2 = Sparky.Assets.Import("__T2__");
var imgT3 = Sparky.Assets.Import("__T3__");
var imgBadge = Sparky.Assets.Import("__BADGE__");
var imgObj = Sparky.Assets.Import("__OBJ__");

void Flat(ClipHandle c) { c.Effect("transform").Set("mode3d", false); }
void Fade(ClipHandle c, double dur)
{
    c.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.25, 100.0).Key("opacity", dur - 0.25, 100.0).Key("opacity", dur, 0.0);
}
// a half-size copy of the footage on the left (x = -25) or right (x = +25) of the canvas
ClipHandle Half(double start, double dur, double src, int track, double x)
{
    var c = Sparky.Timeline.AddClip(vid, track, start, dur, sourceStart: src);
    Flat(c);
    c.Effect("transform").Set("scale", 50.0, 50.0, 100.0);
    c.Effect("transform").Set("position", x, 0.0);
    return c;
}

// ---------------------------------------------------------------- ACT 1: plain slow motion (left) vs AI slow motion (right), both at 25% speed
var l1 = Half(__A1_START__, __A1_SRC_LEN__, __A1_SRC__, 0, -25.0);
var r1 = Half(__A1_START__, __A1_SRC_LEN__, __A1_SRC__, 1, 25.0);
l1.Effect("speedramp").Set("speed", __A1_SPEED__);
r1.Effect("speedramp").Set("speed", __A1_SPEED__);
r1.Effect("smoothframes").Set("useinterp", true);
Log("LEFT_ID " + l1.Id);
Log("RIGHT_ID " + r1.Id);
Log("A1 left " + l1.Start + " to " + l1.End + " | right " + r1.Start + " to " + r1.End);
var lab1 = Sparky.Timeline.AddClip(imgS1, 5, __A1_START__, __A1_DUR__); Flat(lab1); Fade(lab1, __A1_DUR__);
var tt1 = Sparky.Timeline.AddClip(imgT1, 6, __A1_START__, __A1_DUR__); Flat(tt1); Fade(tt1, __A1_DUR__);

// ---------------------------------------------------------------- ACT 2: one clip, Speed Ramp keyframes + AI frames
var ramp = Sparky.Timeline.AddClip(vid, 0, __A2_START__, __A2_DUR__, sourceStart: __A2_SRC__);
Flat(ramp);
{
    var sr = ramp.Effect("speedramp");
__RAMP_KEYS__
}
// every key re-fits the clip to its footage; trim the tail back to the act length so the later act starts on time
ramp = ramp.SetLength(__A2_DUR__);
ramp.Effect("smoothframes").Set("useinterp", true);
Log("RAMP_ID " + ramp.Id);
Log("A2 ramp " + ramp.Start + " to " + ramp.End);
double A2D = ramp.Duration;
var bd = Sparky.Timeline.AddClip(imgBadge, 5, __A2_START__, A2D); Flat(bd); Fade(bd, A2D);
var tt2 = Sparky.Timeline.AddClip(imgT2, 6, __A2_START__, A2D); Flat(tt2); Fade(tt2, A2D);
double A3S = ramp.End;
double A3D = 10.0 - A3S;

// ---------------------------------------------------------------- ACT 3: Auto Motion Blur off (left) vs on (right), full speed
var l3 = Half(A3S, A3D, __A3_SRC__, 0, -25.0);
var r3 = Half(A3S, A3D, __A3_SRC__, 1, 25.0);
// a bold object flying back and forth across each half: same Position keys on both, Auto Motion Blur only on the right one
void Fly(ClipHandle c, double bx)
{
    c.Effect("transform").Set("scale", 17.0, 17.0, 100.0);
    var tf = c.Effect("transform");
    for (int i = 0; i <= 6; i++)
        tf.Key("position", i * 0.5, bx + (i % 2 == 0 ? -19.0 : 19.0), (i % 2 == 0 ? -4.0 : 4.0));
}
var oL = Sparky.Timeline.AddClip(imgObj, 2, A3S, A3D); Flat(oL); Fly(oL, -25.0); Fade(oL, A3D);
var oR = Sparky.Timeline.AddClip(imgObj, 3, A3S, A3D); Flat(oR); Fly(oR, 25.0); Fade(oR, A3D);
{
    var amb = oR.Effect("automotionblur");   // an effect is only added once a parameter is set
    amb.Set("amount", 150.0);
    amb.Set("shutter", 180.0);
}
Log("BLUR_ID " + oR.Id);
Log("A3 left " + l3.Start + " to " + l3.End + " | right " + r3.Start + " to " + r3.End);
var lab3 = Sparky.Timeline.AddClip(imgS3, 5, A3S, A3D); Flat(lab3); Fade(lab3, A3D);
var tt3 = Sparky.Timeline.AddClip(imgT3, 6, A3S, A3D); Flat(tt3); Fade(tt3, A3D);
Log("DONE");
'''


def build_script(p):
    q = lambda s: s.replace("\\", "\\\\").replace('"', '\\"')
    keys = "\n".join(f"    sr.Key(\"speed\", {t}, {v}); Log(\"  key {t}s={v}% -> clip ends at \" + ramp.End);" for t, v in RAMP_KEYS)
    rep = {
        "__VID__": q(p["vid"]), "__S1__": q(p["s1"]), "__S3__": q(p["s3"]), "__T1__": q(p["t1"]), "__T2__": q(p["t2"]), "__T3__": q(p["t3"]), "__BADGE__": q(p["badge"]), "__OBJ__": q(p["obj"]),
        "__A1_START__": str(A1_START), "__A1_DUR__": str(A1_DUR), "__A1_SRC__": str(A1_SRC), "__A1_SRC_LEN__": str(A1_SRC_LEN), "__A1_SPEED__": str(A1_SPEED),
        "__A2_START__": str(A2_START), "__A2_DUR__": str(A2_DUR), "__A2_SRC__": str(A2_SRC), "__RAMP_KEYS__": keys,
        "__A3_START__": str(A3_START), "__A3_DUR__": str(A3_DUR), "__A3_SRC__": str(A3_SRC),
    }
    tpl = TEMPLATE
    for k, v in rep.items():
        tpl = tpl.replace(k, v)
    return tpl


# ---------------------------------------------------------------------------------------------- isolated config (wide Effect Controls)
CFG_HOME = "/tmp/sparky_promo16_cfg"


def _tabs(panels, active):
    return {"Kind": "Tabs", "Orientation": "Horizontal", "Ratio": 0.5, "Panels": panels, "ActivePanel": active, "IsSplit": False}


def _split(orientation, ratio, a, b):
    return {"Kind": "Split", "Orientation": orientation, "Ratio": ratio, "First": a, "Second": b, "Panels": [], "IsSplit": True}


def make_isolated_config():
    """A throw-away copy of the user's settings with a promo layout: Effect Controls / AI Slow-Mo wide on the left, Viewer on the right.

    The app is started with XDG_CONFIG_HOME pointing here, so the user's real settings.json (and their own panel layout) is never touched.
    """
    src = os.path.expanduser("~/.config/SparkyEdit/settings.json")
    cfg_dir = os.path.join(CFG_HOME, "SparkyEdit")
    os.makedirs(cfg_dir, exist_ok=True)
    settings = {}
    if os.path.isfile(src):
        with open(src, encoding="utf-8-sig") as f:
            settings = json.load(f)
    layout = {
        "Name": "Editing",
        "Root": _split("Vertical", 0.56,
                       _split("Horizontal", 0.47, _tabs(["effect_controls", "slow_mo", "assets", "effects_library"], "effect_controls"), _tabs(["viewer", "scene_viewer"], "viewer")),
                       _tabs(["timeline"], "timeline")),
        "Floating": [], "Closed": {},
    }
    settings["ActiveWorkspace"] = "Editing"
    settings["WorkspaceLayoutJson"] = json.dumps(layout)
    settings["ShowStartupWindow"] = False
    with open(os.path.join(cfg_dir, "settings.json"), "w", encoding="utf-8") as f:
        json.dump(settings, f, indent=2)


def launch_app():
    lock = PROJECT_PATH + ".lock"
    if os.path.isfile(lock):
        os.remove(lock)
    env = dict(os.environ)
    env.setdefault("DOTNET_ROOT", os.path.expanduser("~/.dotnet"))
    env.setdefault("XDG_RUNTIME_DIR", f"/run/user/{os.getuid()}")
    env.setdefault("WAYLAND_DISPLAY", "wayland-0")
    env["XDG_CONFIG_HOME"] = CFG_HOME
    if not env.get("DISPLAY"):
        env["DISPLAY"] = ":0"
        auth = glob.glob(f"/run/user/{os.getuid()}/.mutter-Xwaylandauth.*")
        if auth and not env.get("XAUTHORITY"):
            env["XAUTHORITY"] = auth[0]
    proc = subprocess.Popen([EXE, PROJECT_PATH, f"--mcp-port={MCP_PORT}"], cwd=ROOT, env=env, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    wait_ready(proc)
    time.sleep(2.0)
    return proc


def stop_app(proc):
    if proc is not None and proc.poll() is None:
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


# ---------------------------------------------------------------------------------------------- UI capture (three panels, joined)
def ui_segments(ids):
    """(start, end, mcp arguments) per segment. Selecting a clip ADDS to the selection, so every segment runs in a freshly started editor."""
    return [
        (A1_START, A2_START, {"panel": "slow_mo", "select_clip_id": ids.get("RIGHT_ID")}),
        (A2_START, A3_START, {"panel": "effect_controls", "select_clip_id": ids.get("RAMP_ID"), "collapse_sections": "transform,opacity"}),
        (A3_START, 10.0, {"panel": "effect_controls", "select_clip_id": ids.get("BLUR_ID"), "collapse_sections": "transform,opacity"}),
    ]


def capture_ui(ids, out_path, fps=60, scale_seconds=None):
    parts = []
    for i, (s, e, extra) in enumerate(ui_segments(ids)):
        if scale_seconds:
            e = min(e, s + scale_seconds)
        proc = launch_app()
        try:
            mcp_call("export", {"action": "timeline_view", "start": 0.0, "end": 10.0, "fit_tracks": True}, timeout=30)
            args = {"action": "ui_video", "fps": fps, "start": s, "end": e}
            args.update({k: v for k, v in extra.items() if v is not None})
            part = os.path.join(PREVIEW_DIR, f"ui_part{i}.mp4")
            args["out_path"] = part
            res = mcp_call("export", args, timeout=600)
            print(f"UI part {i} ({s}-{e}s, {extra['panel']}):", tool_text(res)[:200].replace("\n", " "), flush=True)
            if res.get("result", {}).get("isError"):
                raise RuntimeError("UI video export failed")
            parts.append(part)
        finally:
            stop_app(proc)
    listing = os.path.join(PREVIEW_DIR, "ui_parts.txt")
    with open(listing, "w") as f:
        for part in parts:
            f.write(f"file '{part}'\n")
    subprocess.run(["ffmpeg", "-y", "-loglevel", "error", "-f", "concat", "-safe", "0", "-i", listing, "-c:v", "libx264", "-preset", "fast", "-crf", "16", "-pix_fmt", "yuv420p", "-r", str(fps), out_path], check=True)


def main():
    probe = "--probe" in sys.argv
    preview = "--preview" in sys.argv
    ui_test = "--ui-test" in sys.argv
    if not os.path.isfile(SOURCE_VIDEO):
        raise SystemExit(f"Missing source video: {SOURCE_VIDEO}")
    for d in (CAPTURES_DIR, ASSET_DIR, PREVIEW_DIR):
        os.makedirs(d, exist_ok=True)
    print(f"Ramp consumes {ramp_source_seconds():.2f} s of footage starting at {A2_SRC} s (the file is 5.57 s long)", flush=True)

    p = {k: os.path.join(ASSET_DIR, f"{k}.png") for k in ("s1", "s3", "t1", "t2", "t3", "badge", "obj")}
    p["vid"] = os.path.join(ASSET_DIR, "SlowMotion.mp4")
    shutil.copy2(SOURCE_VIDEO, p["vid"])
    moving_object_png(p["obj"])
    split_labels_png(p["s1"], ("NO AI  -  50% SPEED", "30 FPS FRAMES JUST GET HELD"), ("AI SLOW-MO  -  50% SPEED", "RIFE 4X: A NEW FRAME EVERY 1/120 s"), (255, 120, 80), (80, 220, 255))
    split_labels_png(p["s3"], ("MOTION BLUR OFF", "SHARP FRAMES, FAST OBJECTS STROBE"), ("AUTO MOTION BLUR ON", "BLUR FOLLOWS THE OBJECT'S MOTION"), (255, 120, 80), (255, 90, 200))
    title_png(p["t1"], "AI SLOW-MO VS NONE", "RIFE FRAME INTERPOLATION  -  30 FPS BECOMES 120 FPS")
    title_png(p["t2"], "SPEED RAMP", "KEYFRAME THE SPEED  -  AI FRAMES KEEP IT SMOOTH", (255, 190, 40))
    title_png(p["t3"], "AUTO MOTION BLUR", "ONE EFFECT  -  NO KEYFRAMES NEEDED", (255, 90, 200))
    ramp_badge_png(p["badge"])
    write_empty_shell()
    make_isolated_config()

    # the AI Slow-Mo cache is keyed on the path of the imported file, so it is generated for the copy in the project's media folder
    print("=== AI Slow-Mo cache (RIFE) ===", flush=True)
    slowmo_cache.generate(OUT_DIR, p["vid"], RIFE_MULT)

    proc = launch_app()
    ids = {}
    try:
        print(f"=== Populating {PROJECT_NAME} ===", flush=True)
        code = build_script(p)
        with open(os.path.join(OUT_DIR, "populate.cs.txt"), "w", encoding="utf-8") as f:
            f.write(code)
        sc_res = mcp_call("script", {"code": code}, timeout=900)
        out = tool_text(sc_res) or json.dumps(sc_res, indent=2)
        print(out, flush=True)
        if sc_res.get("result", {}).get("isError"):
            raise RuntimeError("Populate script failed")
        ids = {k: int(v) for k, v in re.findall(r"(LEFT_ID|RIGHT_ID|RAMP_ID|BLUR_ID) (\d+)", out)}
        if probe:
            return

        print("Save:", tool_text(mcp_call("export", {"action": "save"}, timeout=30)), flush=True)
        time.sleep(1.5)

        if preview:
            mcp_call("export", {"action": "timeline_view", "start": 0.0, "end": 10.0, "fit_tracks": True}, timeout=30)
            times = [0.3, 1.2, 2.5, 3.2, 4.0, 4.8, 5.5, 6.3, 7.3, 8.0, 8.8, 9.6]
            tiles = []
            for t in times:
                res = mcp_call("preview", {"kind": "timeline", "time": t, "max_width": 800}, timeout=120)
                path = os.path.join(PREVIEW_DIR, f"frame_{int(t * 10):03d}.png")
                if frame_from(res, path):
                    tiles.append(path)
                else:
                    print("No image in preview result:", json.dumps(res)[:400], flush=True)
            if tiles:
                imgs = [Image.open(x) for x in tiles]
                tw, th = imgs[0].size
                cols = 3
                rows = (len(imgs) + cols - 1) // cols
                sheet = Image.new("RGB", (tw * cols, th * rows))
                for i, im in enumerate(imgs):
                    sheet.paste(im, ((i % cols) * tw, (i // cols) * th))
                sheet.save(os.path.join(PREVIEW_DIR, "preview_sheet.png"))
                print("Sheet:", os.path.join(PREVIEW_DIR, "preview_sheet.png"), flush=True)
            return
    finally:
        stop_app(proc)

    if ui_test:
        capture_ui(ids, os.path.join(PREVIEW_DIR, "ui_test.mp4"), fps=10, scale_seconds=1.0)
        subprocess.run(["ffmpeg", "-y", "-loglevel", "error", "-i", os.path.join(PREVIEW_DIR, "ui_test.mp4"), "-vf", "select=eq(n\\,5)+eq(n\\,15)+eq(n\\,25),scale=1280:-1,tile=1x3", "-frames:v", "1", os.path.join(PREVIEW_DIR, "ui_test.png")], check=False)
        print("UI test sheet:", os.path.join(PREVIEW_DIR, "ui_test.png"), flush=True)
        return

    print("=== Rendering 60fps UI video (3 captures joined) ===", flush=True)
    capture_ui(ids, UI_OUT)

    print("=== Rendering 60fps video export ===", flush=True)
    proc = launch_app()
    try:
        exported_name = f"{PROJECT_NAME}_VideoOnly_60fps.mp4"
        exported_src = os.path.expanduser(f"~/Documents/SparkyEdit/MCP Exports/{exported_name}")
        if os.path.isfile(exported_src):
            os.remove(exported_src)
        print(tool_text(mcp_call("export", {"action": "start", "filename": exported_name, "start": 0.0, "end": 10.0, "codec": "h264", "quality": "high", "include_audio": False}, timeout=30)), flush=True)
        deadline = time.monotonic() + 300.0
        while time.monotonic() < deadline:
            time.sleep(1.0)
            st_obj, _ = json.JSONDecoder().raw_decode(tool_text(mcp_call("state", {}, timeout=15)))
            if not st_obj.get("exportRunning", True) and os.path.isfile(exported_src) and os.path.getsize(exported_src) > 0:
                break
        else:
            raise RuntimeError("Video export timed out after 300s")
        shutil.copy2(exported_src, VID_OUT)
        print("Saved:", UI_OUT, "and", VID_OUT, flush=True)
    finally:
        stop_app(proc)

    contact_sheet(VID_OUT, os.path.join(CAPTURES_DIR, "promo_16_video_only_60fps_sheet.png"))
    contact_sheet(UI_OUT, os.path.join(CAPTURES_DIR, "promo_16_ui_60fps_sheet.png"))


if __name__ == "__main__":
    main()
