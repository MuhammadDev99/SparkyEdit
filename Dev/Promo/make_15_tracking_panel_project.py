#!/usr/bin/env python3
"""Generate and render the fifteenth 10-second 60 fps promo showcase: the Track panel (point tracking on real footage).

Source footage: ~/Desktop/SampleVideos/Tracking.mp4 (a family on bikes, 1280x720, 29.97 fps, 5.8 s).

Showcases (4 acts of 2.5 s), every act tracks the real footage and the UI video keeps the Track tab open:
- Act 1 (0.0-2.5s): 1-point marker: a reticle + label is pinned onto the girl's helmet as she rides towards the camera
- Act 2 (2.5-5.0s): 2-point marker: two grips of the handlebar drive position + rotation + scale of a tag
- Act 3 (5.0-7.5s): several markers followed at once (three riders), one label each
- Act 4 (7.5-10.0s): one marker with a motion trail that shows how smooth the followed path is
- Both 60 fps Application UI video (Track tab open, footage clip selected) and 60 fps video-only export

Usage:
    python3 Dev/Promo/make_15_tracking_panel_project.py             # full run: populate, save, render both videos
    python3 Dev/Promo/make_15_tracking_panel_project.py --preview   # populate + screenshot contact sheet only
    python3 Dev/Promo/make_15_tracking_panel_project.py --ui-test   # populate + a 1 s UI capture to check the Track tab is on screen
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

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
EXE = os.path.join(ROOT, "bin", "Release", "net10.0", "SparkyEdit")
PROJECT_NAME = "Promo_15_Tracking_Panel"
OUT_DIR = os.path.join(os.path.expanduser("~"), "Documents", "SparkyEdit", PROJECT_NAME)
PROJECT_PATH = os.path.join(OUT_DIR, f"{PROJECT_NAME}.sparky")
ASSET_DIR = os.path.join(OUT_DIR, "media")
PREVIEW_DIR = os.path.join(OUT_DIR, "preview")
CAPTURES_DIR = os.path.join(ROOT, "devout", "promo", "captures")
UI_OUT = os.path.join(CAPTURES_DIR, f"{PROJECT_NAME}_UI_60fps.mp4")
VID_OUT = os.path.join(CAPTURES_DIR, f"{PROJECT_NAME}_VideoOnly_60fps.mp4")
SOURCE_VIDEO = os.path.expanduser("~/Desktop/SampleVideos/Tracking.mp4")
MCP_PORT = 47615
MCP_URL = f"http://127.0.0.1:{MCP_PORT}/mcp"
TRACK_COUNT = 16
W, H = 1920, 1080

FONT_DIR = os.path.join(os.path.expanduser("~"), ".local", "share", "fonts", "PromoFonts")
BEBAS = os.path.join(FONT_DIR, "BebasNeue-Regular.ttf")
ORBITRON = os.path.join(FONT_DIR, "Orbitron[wght].ttf")
FALLBACK = "/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf"

# Tracking targets in SOURCE pixels (1280x720), read from the footage at the start of each act's source range
# act 1: source 1.2 s, girl's blue helmet
A1_SRC, A1_PT = 3.2, (1061, 203)
# act 2: source 0.0 s, the boy's helmet + the woman's head (the two points of ONE marker)
A2_SRC, A2_P1, A2_P2 = 0.0, (160, 99), (656, 72)
# act 3: source 1.2 s, boy / woman / man (all three track well)
A3_SRC, A3_PTS = 1.2, [(208, 248), (808, 168), (1016, 147)]
# act 4: source 2.4 s, the girl's helmet (148 of 150 frames): the path she rode is drawn as a trail
A4_SRC, A4_PT = 2.4, (1100, 144)


def font(path, size):
    for p in (path, FALLBACK):
        if p and os.path.isfile(p):
            try:
                return ImageFont.truetype(p, size)
            except OSError:
                pass
    return ImageFont.load_default()


# ---------------------------------------------------------------------------------------------- overlay art
# Images on the timeline are fitted to the canvas, so every overlay is a full 1920x1080 picture whose CENTRE is the tracked point.
S = 2


def canvas():
    return Image.new("RGBA", (W * S, H * S), (0, 0, 0, 0))


def finish(im, path):
    im.resize((W, H), Image.LANCZOS).save(path)


def draw_reticle(d, cx, cy, r, color):
    d.ellipse([cx - r, cy - r, cx + r, cy + r], outline=color + (255,), width=6 * S)
    for dx, dy in ((1, 0), (-1, 0), (0, 1), (0, -1)):
        d.line([cx + dx * (r - 6 * S), cy + dy * (r - 6 * S), cx + dx * (r + 22 * S), cy + dy * (r + 22 * S)], fill=color + (255,), width=5 * S)
    d.ellipse([cx - 7 * S, cy - 7 * S, cx + 7 * S, cy + 7 * S], fill=color + (255,))


def label_png(path, title, sub, color, side="bl"):
    """Reticle at the centre and a label pill beside it. side: bl / br (below left / right), l / r (left / right of the ring)."""
    im = canvas()
    d = ImageDraw.Draw(im)
    cx, cy, r = W * S // 2, H * S // 2, 62 * S
    draw_reticle(d, cx, cy, r, color)
    pw, ph = 214 * S, 92 * S
    gap = 112 * S
    if side in ("r", "br"):
        px0 = cx + gap
    else:
        px0 = cx - gap - pw
    py0 = cy + 78 * S if side in ("bl", "br") else cy - ph // 2
    if side in ("bl", "br"):
        ax = cx + (int(r * 0.7) if side == "br" else -int(r * 0.7))
        d.line([ax, cy + int(r * 0.7), px0 + (0 if side == "br" else pw), py0], fill=color + (255,), width=4 * S)
    else:
        d.line([cx + (r if side == "r" else -r), cy, px0 + (0 if side == "r" else pw), cy], fill=color + (255,), width=4 * S)
    d.rounded_rectangle([px0, py0, px0 + pw, py0 + ph], radius=14 * S, fill=(8, 14, 24, 220), outline=color + (255,), width=3 * S)
    d.text((px0 + 16 * S, py0 + 6 * S), title, font=font(BEBAS, 42 * S), fill=(255, 255, 255, 255))
    d.text((px0 + 16 * S, py0 + 60 * S), sub, font=font(ORBITRON, 13 * S), fill=color + (255,))
    finish(im, path)


def ring_png(path, color=(255, 214, 64)):
    im = canvas()
    d = ImageDraw.Draw(im)
    cx, cy, r = W * S // 2, H * S // 2, 56 * S
    d.ellipse([cx - r, cy - r, cx + r, cy + r], outline=color + (255,), width=6 * S)
    d.line([cx - r - 14 * S, cy, cx + r + 14 * S, cy], fill=color + (255,), width=4 * S)
    d.line([cx, cy - r - 14 * S, cx, cy + r + 14 * S], fill=color + (255,), width=4 * S)
    d.ellipse([cx - 6 * S, cy - 6 * S, cx + 6 * S, cy + 6 * S], fill=color + (255,))
    finish(im, path)


def dot_png(path):
    im = canvas()
    d = ImageDraw.Draw(im)
    cx, cy, r = W * S // 2, H * S // 2, 16 * S
    d.ellipse([cx - r, cy - r, cx + r, cy + r], fill=(255, 255, 255, 255))
    finish(im, path)


def bar_png(path):
    """A line across the whole canvas: scaled in X to the distance between the two points of the marker."""
    im = canvas()
    d = ImageDraw.Draw(im)
    cy = H * S // 2
    d.rectangle([0, cy - 3 * S, W * S, cy + 3 * S], fill=(255, 214, 64, 255))
    finish(im, path)


def decal_png(path):
    im = canvas()
    d = ImageDraw.Draw(im)
    cx, cy = W * S // 2, H * S // 2
    w, h = 520 * S, 140 * S
    d.rounded_rectangle([cx - w // 2, cy - h // 2, cx + w // 2, cy + h // 2], radius=26 * S, fill=(255, 190, 40, 238), outline=(255, 255, 255, 255), width=5 * S)
    t = "RIDER GAP"
    f = font(BEBAS, 80 * S)
    d.text((cx - d.textlength(t, font=f) / 2, cy - h // 2 + 8 * S), t, font=f, fill=(20, 20, 28, 255))
    f2 = font(ORBITRON, 16 * S)
    t2 = "POSITION / ROTATION / SCALE"
    d.text((cx - d.textlength(t2, font=f2) / 2, cy + h // 2 - 36 * S), t2, font=f2, fill=(20, 20, 28, 255))
    finish(im, path)


def title_png(path, title, sub):
    im = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    d = ImageDraw.Draw(im)
    d.rounded_rectangle([60, 840, 1180, 1010], radius=26, fill=(6, 10, 18, 205), outline=(80, 220, 255, 255), width=3)
    d.text((96, 852), title, font=font(BEBAS, 104), fill=(255, 255, 255, 255))
    d.text((100, 960), sub, font=font(ORBITRON, 26), fill=(80, 220, 255, 255))
    im.save(path)


# ---------------------------------------------------------------------------------------------- project shell
def write_empty_shell():
    os.makedirs(OUT_DIR, exist_ok=True)
    tracks = [
        {"Id": i + 1, "Index": i, "Name": f"T{i + 1}", "Kind": "Video", "Muted": False, "Solo": False, "Locked": False, "Visible": True,
         "SyncLocked": False, "Height": 44.0, "Clips": [], "Transitions": []}
        for i in range(TRACK_COUNT)
    ]
    markers = [
        {"Id": 1, "Start": 0, "Name": "1-Point Marker", "Color": "Cyan"},
        {"Id": 2, "Start": 150, "Name": "2-Point Marker", "Color": "Amber"},
        {"Id": 3, "Start": 300, "Name": "Many Markers", "Color": "Magenta"},
        {"Id": 4, "Start": 450, "Name": "Tuned Track", "Color": "Blue"},
    ]
    project = {
        "Format": "sparky", "FormatVersion": 13, "WrittenBy": "make_15_tracking_panel_project.py", "SavedAtUtc": "2026-12-14T00:00:00Z",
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


# ---------------------------------------------------------------------------------------------- populate script (C#)
TEMPLATE = r'''
var vid = Sparky.Assets.Import("__VID__");
var imgL1 = Sparky.Assets.Import("__L1__");
var imgLA = Sparky.Assets.Import("__LA__");
var imgLB = Sparky.Assets.Import("__LB__");
var imgLC = Sparky.Assets.Import("__LC__");
var imgL4 = Sparky.Assets.Import("__L4__");
var imgRing = Sparky.Assets.Import("__RING__");
var imgBar = Sparky.Assets.Import("__BAR__");
var imgDot = Sparky.Assets.Import("__DOT__");
var imgDecal = Sparky.Assets.Import("__DECAL__");
var imgT1 = Sparky.Assets.Import("__T1__");
var imgT2 = Sparky.Assets.Import("__T2__");
var imgT3 = Sparky.Assets.Import("__T3__");
var imgT4 = Sparky.Assets.Import("__T4__");

double PX = 19.2, PY = 10.8;

void Flat(ClipHandle c) { c.Effect("transform").Set("mode3d", false); }
void Fade(ClipHandle c, double dur)
{
    c.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.25, 100.0).Key("opacity", dur - 0.25, 100.0).Key("opacity", dur, 0.0);
}
void Title(ClipHandle c) { Flat(c); Fade(c, 2.5); }

// ---------------------------------------------------------------- ACT 1 (0.0-2.5s): 1-point marker
var f1 = Sparky.Timeline.AddClip(vid, 0, 0.0, 2.5, sourceStart: __A1_SRC__);
Flat(f1);
Log("FOOT_ID " + f1.Id);
var c1 = Sparky.Timeline.AddClip(imgL1, 1, 0.0, 2.5); Flat(c1);
var s1 = f1.TrackPoint(__A1X__, __A1Y__, 0.0, pin: c1, forward: true, backward: false, patch: 32, search: 64, tolerance: 0.15);
Log("ACT1 " + s1.ToString());
Fade(c1, 2.5);
Title(Sparky.Timeline.AddClip(imgT1, 10, 0.0, 2.5));

// ---------------------------------------------------------------- ACT 2 (2.5-5.0s): 2-point marker (position + rotation + scale)
var f2 = Sparky.Timeline.AddClip(vid, 0, 2.5, 2.5, sourceStart: __A2_SRC__); Flat(f2);
var bar = Sparky.Timeline.AddClip(imgBar, 1, 2.5, 2.5); Flat(bar);
var dA = Sparky.Timeline.AddClip(imgRing, 2, 2.5, 2.5); Flat(dA);
var dB = Sparky.Timeline.AddClip(imgRing, 3, 2.5, 2.5); Flat(dB);
var decal = Sparky.Timeline.AddClip(imgDecal, 4, 2.5, 2.5); Flat(decal);
var s2a = f2.TrackPoint(__A2AX__, __A2AY__, 0.0, pin: dA, forward: true, backward: false, patch: 32, search: 64, tolerance: 0.15);
var s2b = f2.TrackPoint(__A2BX__, __A2BY__, 0.0, pin: dB, forward: true, backward: false, patch: 32, search: 64, tolerance: 0.15);
Log("ACT2 point 1: " + s2a.ToString());
Log("ACT2 point 2: " + s2b.ToString());
{
    var fa = dA.Effect("transform"); var fb = dB.Effect("transform"); var fd = decal.Effect("transform"); var fr = bar.Effect("transform");
    double refDist = __REFDIST__;
    int n = 75;
    for (int i = 0; i <= n; i++)
    {
        double t = Math.Min(i * 2.5 / n, 2.5 - 1.0 / 60.0);
        var pa = fa.Get("position", t); var pb = fb.Get("position", t);
        double ax = 960 + pa[0] * PX, ay = 540 + pa[1] * PY, bx = 960 + pb[0] * PX, by = 540 + pb[1] * PY;
        double dx = bx - ax, dy = by - ay;
        double ang = Math.Atan2(dy, dx), dist = Math.Sqrt(dx * dx + dy * dy);
        double mx = (ax + bx) / 2, my = (ay + by) / 2;
        fr.Key("position", t, (mx - 960) / PX, (my - 540) / PY);
        fr.Key("rotation", t, 0.0, 0.0, ang * 180.0 / Math.PI);
        fr.Key("scale", t, dist / 1920.0 * 100.0, 100.0, 100.0);
        double sc = Math.Max(70.0, Math.Min(130.0, dist / refDist * 100.0));
        double off = 110.0;
        double tx = mx + Math.Sin(ang) * off, ty = my - Math.Cos(ang) * off;
        fd.Key("position", t, (tx - 960) / PX, (ty - 540) / PY);
        fd.Key("rotation", t, 0.0, 0.0, ang * 180.0 / Math.PI);
        fd.Key("scale", t, sc, sc, 100.0);
    }
}
Fade(decal, 2.5); Fade(dA, 2.5); Fade(dB, 2.5); Fade(bar, 2.5);
Title(Sparky.Timeline.AddClip(imgT2, 10, 2.5, 2.5));

// ---------------------------------------------------------------- ACT 3 (5.0-7.5s): several markers followed at once
var f3 = Sparky.Timeline.AddClip(vid, 0, 5.0, 2.5, sourceStart: __A3_SRC__); Flat(f3);
var lbls = new ClipHandle[] { Sparky.Timeline.AddClip(imgLA, 1, 5.0, 2.5), Sparky.Timeline.AddClip(imgLB, 2, 5.0, 2.5), Sparky.Timeline.AddClip(imgLC, 3, 5.0, 2.5) };
var pts3 = __A3PTS__;
for (int i = 0; i < 3; i++)
{
    Flat(lbls[i]);
    var s3 = f3.TrackPoint(pts3[i][0], pts3[i][1], 0.0, pin: lbls[i], forward: true, backward: false, patch: 32, search: 64, tolerance: 0.15);
    Log("ACT3 marker " + (i + 1) + ": " + s3.ToString());
    Fade(lbls[i], 2.5);
}
Title(Sparky.Timeline.AddClip(imgT3, 10, 5.0, 2.5));

// ---------------------------------------------------------------- ACT 4 (7.5-10.0s): tuned tracking + trail
var f4 = Sparky.Timeline.AddClip(vid, 0, 7.5, 2.5, sourceStart: __A4_SRC__); Flat(f4);
var c4 = Sparky.Timeline.AddClip(imgL4, 1, 7.5, 2.5); Flat(c4);
var s4 = f4.TrackPoint(__A4X__, __A4Y__, 0.0, pin: c4, forward: true, backward: false, patch: 32, search: 64, tolerance: 0.15);
Log("ACT4 " + s4.ToString());
Fade(c4, 2.5);
{
    var tfm = c4.Effect("transform");
    for (int e = 1; e <= 8; e++)
    {
        var dot = Sparky.Timeline.AddClip(imgDot, 1 + e, 7.5, 2.5); Flat(dot);
        double op = 90.0 - e * 9.0, sc = 100.0 - e * 6.0;
        dot.Effect("transform").Set("scale", sc, sc, 100.0);
        for (int i = 0; i <= 50; i++)
        {
            double t = Math.Min(i * 0.05, 2.49);
            double ts = Math.Max(0.0, t - 0.07 * e);
            var p = tfm.Get("position", ts);
            dot.Effect("transform").Key("position", t, p[0], p[1]);
        }
        dot.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.4, op).Key("opacity", 2.2, op).Key("opacity", 2.5, 0.0);
    }
}
Title(Sparky.Timeline.AddClip(imgT4, 10, 7.5, 2.5));
Log("DONE");
'''


def cs_pts(pts):
    return "new double[][] { " + ", ".join(f"new double[] {{ {x}, {y} }}" for x, y in pts) + " }"


def build_script(p):
    q = lambda s: s.replace("\\", "\\\\").replace('"', '\\"')
    dx, dy = A2_P2[0] - A2_P1[0], A2_P2[1] - A2_P1[1]
    ref = (dx * dx + dy * dy) ** 0.5 * 1.5  # source px -> canvas px (1280 -> 1920)
    rep = {
        "__VID__": q(p["vid"]), "__L1__": q(p["l1"]), "__LA__": q(p["la"]), "__LB__": q(p["lb"]), "__LC__": q(p["lc"]), "__L4__": q(p["l4"]),
        "__RING__": q(p["ring"]), "__BAR__": q(p["bar"]), "__DOT__": q(p["dot"]), "__DECAL__": q(p["decal"]),
        "__T1__": q(p["t1"]), "__T2__": q(p["t2"]), "__T3__": q(p["t3"]), "__T4__": q(p["t4"]),
        "__A1_SRC__": str(A1_SRC), "__A1X__": str(A1_PT[0]), "__A1Y__": str(A1_PT[1]),
        "__A2_SRC__": str(A2_SRC), "__A2AX__": str(A2_P1[0]), "__A2AY__": str(A2_P1[1]), "__A2BX__": str(A2_P2[0]), "__A2BY__": str(A2_P2[1]),
        "__REFDIST__": f"{ref:.3f}",
        "__A3_SRC__": str(A3_SRC), "__A3PTS__": cs_pts(A3_PTS),
        "__A4_SRC__": str(A4_SRC), "__A4X__": str(A4_PT[0]), "__A4Y__": str(A4_PT[1]),
    }
    tpl = TEMPLATE
    for k, v in rep.items():
        tpl = tpl.replace(k, v)
    return tpl


def frame_from(res, path):
    for item in res.get("result", {}).get("content", []):
        data = item.get("data") or (item.get("source", {}) or {}).get("data")
        if data:
            with open(path, "wb") as f:
                f.write(base64.b64decode(data))
            return True
    return False


def main():
    preview = "--preview" in sys.argv
    ui_test = "--ui-test" in sys.argv
    if not os.path.isfile(SOURCE_VIDEO):
        raise SystemExit(f"Missing source video: {SOURCE_VIDEO}")
    for d in (CAPTURES_DIR, ASSET_DIR, PREVIEW_DIR):
        os.makedirs(d, exist_ok=True)

    p = {k: os.path.join(ASSET_DIR, f"{k}.png") for k in ("l1", "la", "lb", "lc", "l4", "ring", "bar", "dot", "decal", "t1", "t2", "t3", "t4")}
    p["vid"] = os.path.join(ASSET_DIR, "Tracking.mp4")
    shutil.copy2(SOURCE_VIDEO, p["vid"])
    label_png(p["l1"], "RIDER 01", "1-POINT MARKER", (80, 220, 255), "bl")
    label_png(p["la"], "RIDER A", "MARKER 1 OF 3", (80, 220, 255), "r")
    label_png(p["lb"], "RIDER B", "MARKER 2 OF 3", (255, 90, 200), "bl")
    label_png(p["lc"], "RIDER C", "MARKER 3 OF 3", (255, 200, 60), "br")
    label_png(p["l4"], "LOCKED ON", "TRACK PATH TRAIL", (120, 255, 160), "bl")
    ring_png(p["ring"])
    bar_png(p["bar"])
    dot_png(p["dot"])
    decal_png(p["decal"])
    title_png(p["t1"], "1-POINT MARKER", "CLICK THE PICTURE / PRESS TRACK")
    title_png(p["t2"], "2-POINT MARKER", "POSITION + ROTATION + SCALE")
    title_png(p["t3"], "MANY MARKERS AT ONCE", "ONE TRACK PASS FOLLOWS THEM ALL")
    title_png(p["t4"], "SMOOTH SUB-PIXEL TRACKS", "THE PATH IT FOLLOWED, DRAWN AS A TRAIL")
    write_empty_shell()

    lock = PROJECT_PATH + ".lock"
    if os.path.isfile(lock):
        os.remove(lock)

    env = dict(os.environ)
    env.setdefault("DOTNET_ROOT", os.path.expanduser("~/.dotnet"))
    env.setdefault("XDG_RUNTIME_DIR", f"/run/user/{os.getuid()}")
    env.setdefault("WAYLAND_DISPLAY", "wayland-0")
    if not env.get("DISPLAY"):
        env["DISPLAY"] = ":0"
        auth = glob.glob(f"/run/user/{os.getuid()}/.mutter-Xwaylandauth.*")
        if auth and not env.get("XAUTHORITY"):
            env["XAUTHORITY"] = auth[0]
    proc = subprocess.Popen([EXE, PROJECT_PATH, f"--mcp-port={MCP_PORT}"], cwd=ROOT, env=env, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)

    try:
        wait_ready(proc)
        time.sleep(2.0)

        print(f"=== Populating {PROJECT_NAME} ===", flush=True)
        code = build_script(p)
        with open(os.path.join(OUT_DIR, "populate.cs.txt"), "w", encoding="utf-8") as f:
            f.write(code)
        sc_res = mcp_call("script", {"code": code}, timeout=900)
        out = tool_text(sc_res) or json.dumps(sc_res, indent=2)
        print(out, flush=True)
        if sc_res.get("result", {}).get("isError"):
            raise RuntimeError("Populate script failed")
        m = re.search(r"FOOT_ID (\d+)", out)
        foot_id = int(m.group(1)) if m else None

        print("Save:", tool_text(mcp_call("export", {"action": "save"}, timeout=30)), flush=True)
        time.sleep(1.5)

        # show the whole 10 s and every used track in the timeline, and keep the Track tab open on the footage clip
        print("Timeline view:", tool_text(mcp_call("export", {"action": "timeline_view", "start": 0.0, "end": 10.0, "fit_tracks": True}, timeout=30)), flush=True)
        ui_args = {"action": "ui_video", "fps": 60, "panel": "track"}
        if foot_id is not None:
            ui_args["select_clip_id"] = foot_id

        if ui_test:
            test_mp4 = os.path.join(PREVIEW_DIR, "ui_test.mp4")
            res = mcp_call("export", dict(ui_args, start=0.0, end=1.0, fps=10, out_path=test_mp4), timeout=300)
            print(tool_text(res), flush=True)
            subprocess.run(["ffmpeg", "-y", "-loglevel", "error", "-i", test_mp4, "-vf", "select=eq(n\\,5)", "-frames:v", "1", os.path.join(PREVIEW_DIR, "ui_test.png")], check=False)
            print("UI test frame:", os.path.join(PREVIEW_DIR, "ui_test.png"), flush=True)
            return

        if preview:
            times = [0.3, 1.2, 2.3, 3.0, 3.9, 4.8, 5.6, 6.3, 7.1, 7.9, 8.7, 9.5]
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

        print("=== Rendering 60fps UI video (Track tab open) ===", flush=True)
        ui_res = mcp_call("export", dict(ui_args, start=0.0, end=10.0, out_path=UI_OUT), timeout=600)
        print(tool_text(ui_res), flush=True)
        if ui_res.get("result", {}).get("isError"):
            raise RuntimeError("UI video export failed")

        print("=== Rendering 60fps video export ===", flush=True)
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
        if proc.poll() is None:
            proc.terminate()
            try:
                proc.wait(timeout=5)
            except subprocess.TimeoutExpired:
                proc.kill()
                proc.wait()
        if os.path.isfile(lock):
            try:
                os.remove(lock)
            except OSError:
                pass

    if not preview and not ui_test:
        contact_sheet(VID_OUT, os.path.join(CAPTURES_DIR, "promo_15_video_only_60fps_sheet.png"))
        contact_sheet(UI_OUT, os.path.join(CAPTURES_DIR, "promo_15_ui_60fps_sheet.png"))


if __name__ == "__main__":
    main()
