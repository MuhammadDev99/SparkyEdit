#!/usr/bin/env python3
"""Generate and render the eleventh 10-second 60 fps promo showcase: Chroma Key (Painted Key).

One green-screen clip (green_screen.mp4, a pigeon), four ways to key it (4 acts of 2.5 s, one continuous 10 s stretch of the clip):
- Act 1 (0.0-2.5s): Split screen: a bad key on the left (see-through body, green noise) vs the dialed-in key on the right, night city behind
- Act 2 (2.5-5.0s): Show Matte: the black/white matte first, then the keyed bird over a studio backdrop
- Act 3 (5.0-7.5s): Spill suppression + edge shrink/feather against a warm sunset, so the edges sit naturally in it
- Act 4 (7.5-10.0s): Painted key: the colour model learned from brush strokes on the screen and on the subject, with 3D lettering behind the bird
- Both 60 fps Application UI video and 60 fps video-only export

The painted model is learned with a numpy port of PaintedKeyTrainer.cs from pixels sampled where a person would brush (screen = background, bird = subject).

Usage:
    python3 Dev/Promo/make_11_chroma_key_project.py            # full run
    python3 Dev/Promo/make_11_chroma_key_project.py --preview  # populate + contact sheet only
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
PROJECT_NAME = "Promo_11_Chroma_Key"
OUT_DIR = os.path.join(os.path.expanduser("~"), "Documents", "SparkyEdit", PROJECT_NAME)
PROJECT_PATH = os.path.join(OUT_DIR, f"{PROJECT_NAME}.sparky")
ASSET_DIR = os.path.join(OUT_DIR, "media")
PREVIEW_DIR = os.path.join(OUT_DIR, "preview")
CAPTURES_DIR = os.path.join(ROOT, "devout", "promo", "captures")
UI_OUT = os.path.join(CAPTURES_DIR, f"{PROJECT_NAME}_UI_60fps.mp4")
VID_OUT = os.path.join(CAPTURES_DIR, f"{PROJECT_NAME}_VideoOnly_60fps.mp4")
MCP_PORT = 47613
MCP_URL = f"http://127.0.0.1:{MCP_PORT}/mcp"
TRACK_COUNT = 14
W, H = 1920, 1080

SOURCE_VIDEO = "/home/muhammad/Desktop/SampleVideos/green_screen.mp4"
VIDEO_PATH = os.path.join(ASSET_DIR, "green_screen.mp4")
BG_CITY = os.path.join(ASSET_DIR, "bg_city.png")
BG_STUDIO = os.path.join(ASSET_DIR, "bg_studio.png")
BG_SUNSET = os.path.join(ASSET_DIR, "bg_sunset.png")
SRC_START = 3.0  # source seconds: 3.0 -> 13.0
SAMPLE_FRAME = os.path.join(ASSET_DIR, "sample_frame.png")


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
        {"Id": 1, "Start": 0, "Name": "One-Click Key", "Color": "Cyan"},
        {"Id": 2, "Start": 150, "Name": "Show Matte", "Color": "Amber"},
        {"Id": 3, "Start": 300, "Name": "Spill + Edges", "Color": "Magenta"},
        {"Id": 4, "Start": 450, "Name": "Painted Key", "Color": "Blue"},
    ]
    project = {
        "Format": "sparky", "FormatVersion": 13, "WrittenBy": "make_11_chroma_key_project.py", "SavedAtUtc": "2026-12-14T00:00:00Z",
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


# ---------------------------------------------------------------------------------------------- generated backdrops
def _grad(stops, w, h):
    import numpy as np
    ys = np.linspace(0.0, 1.0, h)[:, None]
    out = np.zeros((h, w, 3), dtype=np.float32)
    for k in range(3):
        out[:, :, k] = np.interp(ys, [s[0] for s in stops], [s[1][k] for s in stops])
    return out


def make_city(path):
    """Night city: deep blue-violet sky, skyline with lit windows, soft bokeh."""
    import random
    import numpy as np
    rnd = random.Random(11)
    arr = _grad([(0.0, (10, 12, 44)), (0.55, (44, 40, 110)), (0.85, (150, 70, 140)), (1.0, (240, 130, 110))], W, H)
    img = Image.fromarray(arr.astype("uint8"))
    d = ImageDraw.Draw(img)
    x = 0
    while x < W:
        bw = rnd.randint(70, 170)
        bh = rnd.randint(230, 560)
        shade = rnd.randint(12, 26)
        d.rectangle([x, H - bh, x + bw, H], fill=(shade, shade, shade + 20))
        for wy in range(H - bh + 18, H - 10, 26):
            for wx in range(x + 10, x + bw - 14, 22):
                if rnd.random() < 0.38:
                    d.rectangle([wx, wy, wx + 9, wy + 13], fill=(255, rnd.randint(190, 235), rnd.randint(110, 160)))
        x += bw + rnd.randint(0, 6)
    bokeh = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    bd = ImageDraw.Draw(bokeh)
    for _ in range(26):
        cx, cy, r = rnd.randint(0, W), rnd.randint(380, 900), rnd.randint(18, 60)
        col = rnd.choice([(255, 170, 90), (120, 200, 255), (255, 110, 200)])
        bd.ellipse([cx - r, cy - r, cx + r, cy + r], fill=col + (42,))
    bokeh = bokeh.filter(ImageFilter.GaussianBlur(5))
    img = img.convert("RGBA")
    img.alpha_composite(bokeh)
    img.convert("RGB").filter(ImageFilter.GaussianBlur(2)).save(path)


def make_studio(path):
    """Clean teal studio: radial light behind the subject on a dark teal wall, subtle floor."""
    import numpy as np
    yy, xx = np.mgrid[0:H, 0:W].astype("float32")
    r = np.sqrt(((xx - W * 0.5) / (W * 0.6)) ** 2 + ((yy - H * 0.42) / (H * 0.7)) ** 2)
    t = np.clip(1.0 - r, 0.0, 1.0) ** 1.4
    base = np.array([10, 38, 52], dtype="float32")
    glow = np.array([60, 190, 190], dtype="float32")
    arr = base[None, None, :] * (1 - t[..., None]) + glow[None, None, :] * t[..., None]
    arr[int(H * 0.82):, :, :] *= 0.55
    Image.fromarray(np.clip(arr, 0, 255).astype("uint8")).save(path)


def make_sunset(path):
    """Warm orange/magenta sunset with a big sun: strong warm colour so green spill would show on the edges."""
    arr = _grad([(0.0, (70, 24, 96)), (0.45, (220, 70, 100)), (0.8, (255, 150, 70)), (1.0, (255, 200, 120))], W, H)
    img = Image.fromarray(arr.astype("uint8")).convert("RGBA")
    sun = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    sd = ImageDraw.Draw(sun)
    cx, cy, r = 1440, 430, 210
    sd.ellipse([cx - r, cy - r, cx + r, cy + r], fill=(255, 236, 160, 255))
    sun = sun.filter(ImageFilter.GaussianBlur(3))
    img.alpha_composite(sun)
    img.convert("RGB").save(path)


def extract_sample_frame():
    subprocess.run(["ffmpeg", "-y", "-loglevel", "error", "-ss", f"{SRC_START + 1.0}", "-i", SOURCE_VIDEO, "-frames:v", "1", SAMPLE_FRAME], check=True)


# ---------------------------------------------------------------------------------------------- painted key model (port of PaintedKeyTrainer.cs)
def _luma(c):
    return c[..., 0] * 0.299 + c[..., 1] * 0.587 + c[..., 2] * 0.114


def _vivid(c):
    import numpy as np
    cb = c[..., 0] * -0.168736 + c[..., 1] * -0.331264 + c[..., 2] * 0.5
    cr = c[..., 0] * 0.5 + c[..., 1] * -0.418688 + c[..., 2] * -0.081312
    k = c.max(axis=-1) + 0.04
    return np.stack([cb / k, cr / k], -1)


def train_painted(bg, fg):
    """bg / fg: (N,3) float arrays of display colours 0..1 (what the two brushes cover). Returns the effect parameters."""
    import numpy as np
    mean = bg.mean(0)
    ky, kc = _luma(mean), _vivid(mean)
    sy = max(float(np.sqrt(np.mean((_luma(bg) - ky) ** 2))), 0.008)
    sc = max(float(np.sqrt(np.mean(np.sum((_vivid(bg) - kc) ** 2, -1)))), 0.008)

    def dist(c):
        dy = (_luma(c) - ky) / sy
        dc = np.linalg.norm(_vivid(c) - kc, axis=-1) / sc
        return np.sqrt(dy * dy + dc * dc)

    bgd = float(np.percentile(dist(bg), 99.0))
    ds = np.sort(dist(fg))
    se = float(np.percentile(ds, 2.0))
    gap = se - bgd
    if gap > 0.6:
        tol, soft = bgd + 0.1 * gap, 0.75 * gap
    elif gap > 0.0:
        tol, soft = bgd + 0.05, max(0.3, gap * 0.9)
    else:
        tol, soft = max(0.5, (bgd + max(se, 0.5)) * 0.5), 0.6
    tol = float(np.clip(tol, 0.5, 5.7))
    soft = float(np.clip(soft, 0.3, 6.0 - tol))
    lost = float(np.mean(ds < tol + soft * 0.5))
    lin = lambda s: float(s / 12.92 if s <= 0.04045 else ((s + 0.055) / 1.055) ** 2.4)
    return {
        "key": [lin(float(mean[0])), lin(float(mean[1])), lin(float(mean[2]))],
        "similarity": tol / 6.0 * 100.0, "smoothness": soft / 6.0 * 100.0,
        "paintluma": min(sy, 1.0), "paintchroma": min(sc, 1.0), "lost": lost,
    }


def learn_model():
    """Sample where a person would brush: the screen (background) and the bird's body and head (subject)."""
    import numpy as np
    im = np.asarray(Image.open(SAMPLE_FRAME).convert("RGB")).astype("float32") / 255.0
    h, w, _ = im.shape
    r, g, b = im[..., 0], im[..., 1], im[..., 2]
    greenness = g - np.maximum(r, b)
    ys, xs = np.mgrid[0:h, 0:w]
    screen = (greenness > 0.30)
    # brush strokes: bands across the screen's corners and sides, and a stroke through the middle of the bird
    bg_mask = screen & (((xs < w * 0.18) | (xs > w * 0.82)) | (ys < h * 0.10) | (ys > h * 0.88))
    fg_mask = (greenness < 0.05) & (xs > w * 0.30) & (xs < w * 0.70) & (ys > h * 0.25)
    rng = np.random.default_rng(5)
    bg_px = im[bg_mask]
    fg_px = im[fg_mask]
    bg_px = bg_px[rng.choice(len(bg_px), min(4000, len(bg_px)), replace=False)]
    fg_px = fg_px[rng.choice(len(fg_px), min(2500, len(fg_px)), replace=False)]
    model = train_painted(bg_px, fg_px)
    print("Painted model:", json.dumps({k: (round(v, 5) if isinstance(v, float) else [round(x, 5) for x in v]) for k, v in model.items()}), flush=True)
    return model


def prepare_media(regen):
    os.makedirs(ASSET_DIR, exist_ok=True)
    write_empty_shell()
    if regen or not os.path.isfile(VIDEO_PATH):
        shutil.copy2(SOURCE_VIDEO, VIDEO_PATH)
    if regen or not os.path.isfile(BG_CITY):
        make_city(BG_CITY)
    if regen or not os.path.isfile(BG_STUDIO):
        make_studio(BG_STUDIO)
    if regen or not os.path.isfile(BG_SUNSET):
        make_sunset(BG_SUNSET)
    if regen or not os.path.isfile(SAMPLE_FRAME):
        extract_sample_frame()


# ---------------------------------------------------------------------------------------------- populate script (C#)
POPULATE_CS = """
var video = Sparky.Assets.Import("__VIDEO__");
var city = Sparky.Assets.Import("__CITY__");
var studio = Sparky.Assets.Import("__STUDIO__");
var sunset = Sparky.Assets.Import("__SUNSET__");
double S0 = __SRC0__;

// ---------------------------------------------------------------- Track 0 (T1): the world behind the bird in each act
var bk1 = Sparky.Timeline.AddClip(city, 0, 0.0, 2.5);
var bk2 = Sparky.Timeline.AddClip(studio, 0, 2.5, 2.5);
var bk3 = Sparky.Timeline.AddClip(sunset, 0, 5.0, 2.5);
foreach (var c in new[] { bk1, bk2, bk3 })
    c.Effect("transform").Set("mode3d", false).Set("trackOrder", true);

// ---------------------------------------------------------------- Track 8 (T9): the green-screen clip, ONE continuous 10s clip, keyed in every act
var fg = Sparky.Timeline.AddClip(video, 8, 0.0, 10.0, S0);
fg.Effect("transform").Set("mode3d", false).Set("scale", 107.0, 107.0)
    .Key("trackOrder", 0.0, 1.0).Key("trackOrder", 7.49, 1.0).Key("trackOrder", 7.5, 0.0);
var ck = fg.Effect("chromakey");
ck.Set("keycolor", __KEYR__, __KEYG__, __KEYB__).Set("Smoothness", 20.0).Set("Spill Suppression", 50.0).Set("Edge Shrink", 0.0).Set("Edge Feather", 0.0);

// ACT 1 (0.0-2.5s): split screen. The good key owns the RIGHT half (crop the left half away); the bad key sits on the left (below)
ck.Key("Similarity", 0.0, 42.0).Key("Similarity", 7.3, 42.0);
fg.Effect("crop").Key("Left", 0.0, 50.0).Key("Left", 2.49, 50.0).Key("Left", 2.5, 0.0);

var badBg = Sparky.Timeline.AddClip(city, 5, 0.0, 2.5);
badBg.Effect("transform").Set("mode3d", false).Set("trackOrder", true);
badBg.Effect("crop").Set("Right", 50.0);
var bad = Sparky.Timeline.AddClip(video, 6, 0.0, 2.5, S0);
bad.Effect("transform").Set("mode3d", false).Set("trackOrder", true).Set("scale", 107.0, 107.0);
bad.Effect("crop").Set("Right", 50.0);
bad.Effect("chromakey").Set("keycolor", 0.0, 1.0, 0.0).Set("Similarity", 20.0).Set("Smoothness", 50.0).Set("Spill Suppression", 0.0);
foreach (var c in new[] { badBg, bad })
    c.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.18, 100.0).Key("opacity", 2.32, 100.0).Key("opacity", 2.5, 0.0);
var lblBad = Sparky.Timeline.AddText("BAD KEY", 0.0, 2.5, 10, size: 64, color: "#FF6B6B", bold: true, font: "Bebas Neue");
lblBad.Effect("transform").Set("mode3d", false).Set("position", -25.0, -24.0);
var lblGood = Sparky.Timeline.AddText("CLEAN KEY", 0.0, 2.5, 11, size: 64, color: "#86EFAC", bold: true, font: "Bebas Neue");
lblGood.Effect("transform").Set("mode3d", false).Set("position", 25.0, -24.0);
foreach (var c in new[] { lblBad, lblGood })
{
    c.Effect("dropshadow").Set("Color", 0.0, 0.0, 0.0, 0.85).Set("Distance", 0.4).Set("Softness", 1.2);
    c.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.3, 100.0).Key("opacity", 2.3, 100.0).Key("opacity", 2.5, 0.0);
}
// ACT 3 (5.0-7.5s): spill suppression 0 -> 100 and the edge cleaned up (shrink + feather)
ck.Key("Spill Suppression", 0.0, 50.0).Key("Spill Suppression", 5.0, 0.0).Key("Spill Suppression", 6.4, 100.0).Key("Spill Suppression", 7.45, 100.0).Key("Spill Suppression", 7.5, 50.0);
ck.Key("Edge Shrink", 0.0, 0.0).Key("Edge Shrink", 5.6, 0.0).Key("Edge Shrink", 6.6, 0.5).Key("Edge Shrink", 7.4, 0.5).Key("Edge Shrink", 7.5, 0.0);
ck.Key("Edge Feather", 0.0, 0.0).Key("Edge Feather", 5.6, 0.0).Key("Edge Feather", 6.6, 0.8).Key("Edge Feather", 7.4, 0.8).Key("Edge Feather", 7.5, 0.0);
// ACT 4 (7.5-10.0s): painted key, the model learned from brush strokes on the screen and the subject
ck.Key("Similarity", 7.45, 42.0).Key("Similarity", 7.5, __PSIM__);
ck.Key("Smoothness", 0.0, 20.0).Key("Smoothness", 7.45, 20.0).Key("Smoothness", 7.5, __PSMO__);
ck.Key("paintluma", 0.0, 0.0).Key("paintluma", 7.45, 0.0).Key("paintluma", 7.5, __PLUMA__);
ck.Key("paintchroma", 0.0, 0.0).Key("paintchroma", 7.45, 0.0).Key("paintchroma", 7.5, __PCHROMA__);

// ---------------------------------------------------------------- Track 9 (T10): ACT 2 first half: the matte itself (a second copy of the clip with Show Matte on)
var matte = Sparky.Timeline.AddClip(video, 9, 2.5, 1.25, S0 + 2.5);
matte.Effect("transform").Set("mode3d", false).Set("trackOrder", true).Set("scale", 107.0, 107.0);
matte.Effect("chromakey").Set("keycolor", __KEYR__, __KEYG__, __KEYB__).Set("Similarity", 42.0).Set("Smoothness", 20.0).Set("Show Matte", 1.0);
matte.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.18, 100.0).Key("opacity", 1.25, 100.0);

// ---------------------------------------------------------------- ACT 4: 3D lettering behind the keyed bird under a procedural sky
var sky = Sparky.Timeline.AddShape("Sky", 7.5, 2.5, 1);
sky.Effect("sky").Set("timeOfDay", 17.4).Set("cloudCoverage", 45.0).Set("stars", 70.0).Set("haze", 25.0).Set("lightScene", 1.0).Set("lightIntensity", 110.0);
var key = Sparky.Timeline.AddShape("Light", 7.5, 2.5, 2);
key.Effect("transform").Set("position", -30.0, -24.0, 38.0);
key.Effect("light").Set("intensity", 170.0).Set("range", 20.0).Set("castShadows", 1.0);
var cam = Sparky.Timeline.AddShape("Camera", 7.5, 2.5, 3);
cam.Effect("transform").Set("position", 0.0, 0.0, 0.0).Key("rotation", 0.0, 0.0, 6.0, 0.0).Key("rotation", 2.5, 0.0, -6.0, 0.0);
var d3 = Sparky.Timeline.AddText("KEYED", 7.5, 2.5, 4, size: 220, color: "#FFFFFF", bold: true, font: "Bebas Neue");
d3.Effect("transform").Set("mode3d", true).Set("position", 0.0, -6.0, 60.0)
    .Key("rotation", 0.0, 0.0, -34.0, 0.0).Key("rotation", 2.5, 0.0, -8.0, 0.0);
d3.Effect("text3d").Set("depth", 150.0).Set("color", 0.95, 0.42, 0.12, 1.0);
d3.Effect("text").Set("letterMode", 5).Set("letterOrder", 2).Set("letterOverlap", 65.0)
    .Key("letterProgress", 0.0, 0.0).Key("letterProgress", 1.0, 100.0);

// ---------------------------------------------------------------- fades: every act dips through black at its edges
foreach (var c in new[] { bk1, bk2, bk3, d3 })
    c.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.18, 100.0).Key("opacity", 2.32, 100.0).Key("opacity", 2.5, 0.0);
fg.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.18, 100.0)
    .Key("opacity", 2.32, 100.0).Key("opacity", 2.5, 0.0).Key("opacity", 2.68, 100.0)
    .Key("opacity", 4.82, 100.0).Key("opacity", 5.0, 0.0).Key("opacity", 5.18, 100.0)
    .Key("opacity", 7.32, 100.0).Key("opacity", 7.5, 0.0).Key("opacity", 7.68, 100.0)
    .Key("opacity", 9.82, 100.0).Key("opacity", 10.0, 0.0);

// ---------------------------------------------------------------- Track 10 (T11): act subtitles
string[] subs = {
    "01 / BAD KEY vs CLEAN KEY  -  DIAL IN THE KEY, KEEP THE SUBJECT",
    "02 / SHOW MATTE  -  SEE EXACTLY WHAT IS KEPT AND REMOVED",
    "03 / SPILL SUPPRESSION + EDGE SHRINK & FEATHER  -  CLEAN EDGES",
    "04 / PAINTED KEY  -  BRUSH THE SCREEN, BRUSH THE SUBJECT" };
string[] subColors = { "#86EFAC", "#FFFFFF", "#FDE047", "#7FE0FF" };
for (int i = 0; i < 4; i++)
{
    var s = Sparky.Timeline.AddText(subs[i], i * 2.5, 2.5, 12, size: 34, color: subColors[i], bold: true, font: "Ubuntu Sans");
    s.Effect("transform").Set("mode3d", false).Set("position", 0.0, 41.0);
    s.Effect("dropshadow").Set("Color", 0.0, 0.0, 0.0, 0.85).Set("Distance", 0.4).Set("Softness", 1.2);
    s.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.2, 100.0).Key("opacity", 2.3, 100.0).Key("opacity", 2.5, 0.0);
}

// ---------------------------------------------------------------- Track 11 (T12): header title
var title = Sparky.Timeline.AddText("CHROMA KEY", 0.0, 10.0, 13, size: 84, color: "#FFFFFF", bold: false, font: "Bebas Neue");
title.Effect("transform").Set("mode3d", false).Set("position", 0.0, -40.0);
title.Effect("dropshadow").Set("Color", 0.0, 0.0, 0.0, 0.85).Set("Distance", 0.4).Set("Softness", 1.2);
title.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.35, 100.0);

Log("FGID=" + fg.Id);
"""


def build_populate_script(m):
    return (POPULATE_CS
            .replace("__VIDEO__", VIDEO_PATH).replace("__CITY__", BG_CITY).replace("__STUDIO__", BG_STUDIO).replace("__SUNSET__", BG_SUNSET)
            .replace("__SRC0__", f"{SRC_START}")
            .replace("__KEYR__", f"{m['key'][0]:.5f}").replace("__KEYG__", f"{m['key'][1]:.5f}").replace("__KEYB__", f"{m['key'][2]:.5f}")
            .replace("__PSIM__", f"{m['similarity']:.3f}").replace("__PSMO__", f"{m['smoothness']:.3f}")
            .replace("__PLUMA__", f"{m['paintluma']:.5f}").replace("__PCHROMA__", f"{m['paintchroma']:.5f}"))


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




# ---------------------------------------------------------------------------------------------- main
def contact_sheet(video, out_png, cols=3, rows=3):
    subprocess.run(["ffmpeg", "-y", "-loglevel", "error", "-i", video, "-vf", f"fps={cols * rows}/10,scale=640:-1,tile={cols}x{rows}", "-frames:v", "1", out_png], check=False)


def main():
    preview = "--preview" in sys.argv
    regen = "--regen" in sys.argv
    os.makedirs(CAPTURES_DIR, exist_ok=True)
    os.makedirs(PREVIEW_DIR, exist_ok=True)
    render_only = "--render-only" in sys.argv  # open the project as saved (e.g. hand-fixed in the editor) and only render it: nothing is regenerated or saved
    if not render_only:
        prepare_media(regen)
        if "--media-only" in sys.argv:
            return
        write_empty_shell()
    proc = launch_app()
    try:
        if render_only:
            chk = tool_text(mcp_call("script", {"code": 'var c = Sparky.Timeline.Clip(6); Log("FGID=" + (c != null ? c.Id.ToString() : "none"));'}, timeout=60))
            m = re.search(r"FGID=(\d+)", chk)
            if not m:
                raise RuntimeError("Render-only: clip #6 (the keyed green-screen clip) was not found in the saved project: " + chk)
            fg_id = int(m.group(1))
            print(f"=== Render-only: using the saved project as is (keyed clip #{fg_id}) ===", flush=True)
        else:
            print(f"=== Populating 4 acts for {PROJECT_NAME} ===", flush=True)
            model = learn_model()
            code = build_populate_script(model)
            with open(os.path.join(OUT_DIR, "populate.cs.txt"), "w", encoding="utf-8") as f:
                f.write(code)
            sc_res = mcp_call("script", {"code": code}, timeout=600)
            sc_txt = tool_text(sc_res) or json.dumps(sc_res, indent=2)
            print(sc_txt, flush=True)
            if sc_res.get("result", {}).get("isError"):
                raise RuntimeError("Populate script failed")
            m = re.search(r"FGID=(\d+)", sc_txt)
            if not m:
                raise RuntimeError("Populate script did not report the keyed clip id")
            fg_id = int(m.group(1))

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

    contact_sheet(VID_OUT, os.path.join(CAPTURES_DIR, "promo_11_video_only_60fps_sheet.png"))
    contact_sheet(UI_OUT, os.path.join(CAPTURES_DIR, "promo_11_ui_60fps_sheet.png"))


if __name__ == "__main__":
    main()
