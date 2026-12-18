#!/usr/bin/env python3
"""Generate and render the seventh 10-second 60 fps promo showcase: Typography, 3D Text & Word-Sync Captions.

Showcases (4 acts of 2.5 s):
- Act 1 (0.0-2.5s): Per-letter animation (Elastic, Spiral, Wave) with different orderings, rich-text spans, Google Fonts
- Act 2 (2.5-5.0s): Real 3D extruded text (lit, shadowed, animated per letter) under a procedural sky
- Act 3 (5.0-7.5s): RTL / Bidi shaping: Arabic, Hebrew and mixed-script lines
- Act 4 (7.5-10.0s): Word-synced captions: Karaoke, Pop and Focus
- Both 60 fps Application UI video and 60 fps video-only export

Usage:
    python3 Dev/Promo/make_07_typography_project.py
"""

import json
import os
import shutil
import subprocess
import time
import urllib.request

from PIL import Image, ImageChops, ImageDraw, ImageFilter, ImageOps

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
EXE = os.path.join(ROOT, "bin", "Release", "net10.0", "SparkyEdit")
PROJECT_NAME = "Promo_07_Typography"
OUT_DIR = os.path.join(os.path.expanduser("~"), "Documents", "SparkyEdit", PROJECT_NAME)
PROJECT_PATH = os.path.join(OUT_DIR, f"{PROJECT_NAME}.sparky")
BG_PATH = os.path.join(OUT_DIR, "type_bg.png")
CAPTURES_DIR = os.path.join(ROOT, "devout", "promo", "captures")
UI_OUT = os.path.join(CAPTURES_DIR, "Promo_07_Typography_UI_60fps.mp4")
VID_OUT = os.path.join(CAPTURES_DIR, "Promo_07_Typography_VideoOnly_60fps.mp4")
MCP_PORT = 47610
MCP_URL = f"http://127.0.0.1:{MCP_PORT}/mcp"
TRACK_COUNT = 18

# Google Fonts installed per-user by this script (best effort; the script falls back to installed families)
GOOGLE_FONTS = {
    "Pacifico-Regular.ttf": "ofl/pacifico/Pacifico-Regular.ttf",
    "BebasNeue-Regular.ttf": "ofl/bebasneue/BebasNeue-Regular.ttf",
    "PlayfairDisplay[wght].ttf": "ofl/playfairdisplay/PlayfairDisplay%5Bwght%5D.ttf",
    "Orbitron[wght].ttf": "ofl/orbitron/Orbitron%5Bwght%5D.ttf",
}


def ensure_google_fonts():
    font_dir = os.path.join(os.path.expanduser("~"), ".local", "share", "fonts", "PromoFonts")
    os.makedirs(font_dir, exist_ok=True)
    changed = False
    for name, rel in GOOGLE_FONTS.items():
        dest = os.path.join(font_dir, name)
        if os.path.isfile(dest) and os.path.getsize(dest) > 0:
            continue
        try:
            urllib.request.urlretrieve(f"https://raw.githubusercontent.com/google/fonts/main/{rel}", dest)
            changed = True
        except Exception as exc:  # network optional
            print(f"Font download skipped ({name}): {exc}", flush=True)
    if changed:
        subprocess.run(["fc-cache", "-f"], check=False, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)


def generate_background():
    """Deep violet/teal studio backdrop with a soft spotlight and a faint typographic baseline grid."""
    os.makedirs(OUT_DIR, exist_ok=True)
    w, h = 1920, 1080
    radial = Image.radial_gradient("L").resize((w, h), Image.Resampling.BICUBIC)
    radial = ImageOps.invert(radial)  # bright centre
    radial = radial.filter(ImageFilter.GaussianBlur(40))
    bg = ImageOps.colorize(radial, black=(6, 6, 20), white=(46, 30, 92), mid=(18, 14, 52))
    bg = bg.convert("RGBA")

    # soft teal glow bottom-right and magenta glow top-left
    glow = Image.new("RGBA", (w, h), (0, 0, 0, 0))
    gd = ImageDraw.Draw(glow)
    gd.ellipse((1250, 560, 2050, 1260), fill=(20, 184, 166, 46))
    gd.ellipse((-220, -280, 560, 420), fill=(217, 70, 239, 40))
    glow = glow.filter(ImageFilter.GaussianBlur(120))
    bg = Image.alpha_composite(bg, glow)

    # typographic baseline guides
    grid = Image.new("RGBA", (w, h), (0, 0, 0, 0))
    d = ImageDraw.Draw(grid)
    for y in range(170, 930, 70):
        d.line([(0, y), (w, y)], fill=(167, 139, 250, 14), width=1)
    d.line([(w // 2, 150), (w // 2, 950)], fill=(56, 189, 248, 18), width=1)
    bg = Image.alpha_composite(bg, grid)

    # vignette top / bottom to keep header and subtitle readable
    vign = Image.new("L", (w, h), 255)
    vd = ImageDraw.Draw(vign)
    for y in range(h):
        ny = y / h
        if ny < 0.15:
            v = int(255 * (0.55 + 0.45 * ny / 0.15))
        elif ny > 0.86:
            v = int(255 * (0.55 + 0.45 * (1 - ny) / 0.14))
        else:
            v = 255
        vd.line([(0, y), (w, y)], fill=v)
    dark = Image.new("RGBA", (w, h), (0, 0, 0, 255))
    bg = Image.composite(bg, dark, vign)
    bg.convert("RGB").save(BG_PATH, "PNG")


def write_empty_shell():
    os.makedirs(OUT_DIR, exist_ok=True)
    tracks = [
        {"Id": i + 1, "Index": i, "Name": f"T{i + 1}", "Kind": "Video", "Muted": False, "Solo": False, "Locked": False, "Visible": True, "SyncLocked": False, "Height": 44.0, "Clips": [], "Transitions": []}
        for i in range(TRACK_COUNT)
    ]
    markers = [
        {"Id": 1, "Start": 0, "Name": "Per-Letter", "Color": "Blue"},
        {"Id": 2, "Start": 150, "Name": "3D Text", "Color": "Cyan"},
        {"Id": 3, "Start": 300, "Name": "RTL / Bidi", "Color": "Amber"},
        {"Id": 4, "Start": 450, "Name": "Word-Sync", "Color": "Magenta"},
    ]
    project = {
        "Format": "sparky",
        "FormatVersion": 13,
        "WrittenBy": "make_07_typography_project.py",
        "SavedAtUtc": "2026-12-14T00:00:00Z",
        "Project": {"Name": PROJECT_NAME, "ActiveTimelineId": 1},
        "Assets": [],
        "Timelines": [{
            "Id": 1,
            "Name": PROJECT_NAME,
            "FrameRate": "Fps60",
            "Width": 1920,
            "Height": 1080,
            "SampleRate": 48000,
            "PlayheadPosition": 0,
            "Zoom": 1.0,
            "ScrollOffsetX": 0.0,
            "ScrollOffsetY": 0.0,
            "Tracks": tracks,
            "Markers": markers,
        }],
        "OpenTimelineIds": [1],
        "NextId": 100,
    }
    with open(PROJECT_PATH, "w", encoding="utf-8") as f:
        json.dump(project, f, indent=2)


def mcp_call(name, arguments, timeout=180):
    req = urllib.request.Request(
        MCP_URL,
        data=json.dumps({"jsonrpc": "2.0", "id": 1, "method": "tools/call", "params": {"name": name, "arguments": arguments}}).encode("utf-8"),
        headers={"Content-Type": "application/json"},
    )
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        return json.loads(resp.read().decode("utf-8"))


def build_populate_script():
    esc_bg = BG_PATH.replace("\\", "\\\\").replace('"', '\\"')

    return f"""
// ---------------------------------------------------------------- Track 0 (T1): backdrop
var bgAsset = Sparky.Assets.Import("{esc_bg}");
// (the backdrop is split around Act 2, where the procedural 3D sky takes over)
var bgA = Sparky.Timeline.AddClip(bgAsset, 0, 0.0, 2.5);
bgA.Effect("transform").Set("mode3d", false).Set("trackOrder", true);
var bgB = Sparky.Timeline.AddClip(bgAsset, 0, 5.0, 5.0);
bgB.Effect("transform").Set("mode3d", false).Set("trackOrder", true);

// ---------------------------------------------------------------- ACT 1 (0.0-2.5s): per-letter animation, rich-text spans, Google Fonts
var a1 = Sparky.Timeline.AddText("LETTER BY LETTER", 0.0, 2.5, 4, size: 120, color: "#FFFFFF", bold: false, font: "Bebas Neue");
a1.Effect("transform").Set("mode3d", false).Set("position", 0.0, -17.0);
a1.Effect("text").Set("letterMode", 10).Set("letterOrder", 0).Set("letterOverlap", 55.0)
    .Key("letterProgress", 0.0, 0.0).Key("letterProgress", 1.1, 100.0);

var a2 = Sparky.Timeline.AddText("17 ANIMATION MODES", 0.0, 2.5, 5, size: 76, color: "#67E8F9", bold: true, font: "Orbitron");
a2.Effect("transform").Set("mode3d", false).Set("position", 0.0, 1.0);
a2.Effect("text").Set("letterMode", 15).Set("letterOrder", 2).Set("letterOverlap", 60.0)
    .Key("letterProgress", 0.2, 0.0).Key("letterProgress", 1.3, 100.0);

string richText = "Rich text spans: color, size, style";
var a3 = Sparky.Timeline.AddText(richText, 0.0, 2.5, 6, size: 66, color: "#E9D5FF", bold: false, font: "Playfair Display");
a3.Effect("transform").Set("mode3d", false).Set("position", 0.0, 20.0);
a3.StyleText(richText.IndexOf("color"), richText.IndexOf("color") + 5, color: "#F472B6", bold: true);
a3.StyleText(richText.IndexOf("size"), richText.IndexOf("size") + 4, color: "#FDE047", bold: true, size: 92);
a3.StyleText(richText.IndexOf("style"), richText.Length, color: "#34D399", bold: true);
a3.Effect("text").Set("letterMode", 11).Set("letterOrder", 5).Set("letterOverlap", 50.0)
    .Key("letterProgress", 0.4, 0.0).Key("letterProgress", 1.5, 100.0);

// ---------------------------------------------------------------- ACT 2 (2.5-5.0s): real 3D extruded text in the unified 3D scene
var sky = Sparky.Timeline.AddShape("Sky", 2.5, 2.5, 1);
sky.Effect("sky").Set("timeOfDay", 17.6).Set("cloudCoverage", 45.0).Set("stars", 100.0).Set("haze", 25.0).Set("lightScene", 1.0).Set("lightIntensity", 110.0);

var key = Sparky.Timeline.AddShape("Light", 2.5, 2.5, 2);
key.Effect("transform").Set("position", -30.0, -24.0, 38.0);
key.Effect("light").Set("intensity", 170.0).Set("range", 20.0).Set("castShadows", 1.0);

var cam = Sparky.Timeline.AddShape("Camera", 2.5, 2.5, 3);
cam.Effect("transform").Set("position", 0.0, 0.0, 0.0).Set("rotation", 0.0, 0.0, 0.0);

var d1 = Sparky.Timeline.AddText("DEPTH", 2.5, 2.5, 7, size: 250, color: "#FFFFFF", bold: true, font: "Bebas Neue");
d1.Effect("transform").Set("mode3d", true).Set("position", 0.0, -9.0, 0.0).Set("rotation", 0.0, -40.0, 0.0);
d1.Effect("transform").Key("rotation", 0.0, 0.0, -40.0, 0.0).Key("rotation", 2.5, 0.0, -12.0, 0.0);
d1.Effect("text3d").Set("depth", 150.0).Set("color", 0.16, 0.38, 0.95, 1.0);
d1.Effect("text").Set("letterMode", 5).Set("letterOrder", 2).Set("letterOverlap", 65.0)
    .Key("letterProgress", 0.0, 0.0).Key("letterProgress", 0.9, 100.0);

var d2 = Sparky.Timeline.AddText("EXTRUDED  ·  LIT  ·  SHADOWED", 2.5, 2.5, 8, size: 70, color: "#FDE68A", bold: true, font: "Orbitron");
d2.Effect("transform").Set("mode3d", true).Set("position", 0.0, 16.0, 6.0).Set("rotation", 0.0, 20.0, 0.0);
d2.Effect("transform").Key("rotation", 0.0, 0.0, 20.0, 0.0).Key("rotation", 2.5, 0.0, 6.0, 0.0);
d2.Effect("text3d").Set("depth", 40.0).Set("color", 0.95, 0.45, 0.12, 1.0);
d2.Effect("text").Set("letterMode", 2).Set("letterOrder", 0).Set("letterOverlap", 50.0)
    .Key("letterProgress", 0.5, 0.0).Key("letterProgress", 1.4, 100.0);

// ---------------------------------------------------------------- ACT 3 (5.0-7.5s): RTL / Bidi shaping
var r1 = Sparky.Timeline.AddText("مرحبا بالعالم", 5.0, 2.5, 9, size: 130, color: "#FCD34D", bold: false, font: "Noto Naskh Arabic");
r1.Effect("transform").Set("mode3d", false).Set("position", 0.0, -17.0);
r1.Effect("text").Set("letterMode", 2).Set("letterOrder", 0).Set("letterOverlap", 45.0)
    .Key("letterProgress", 0.0, 0.0).Key("letterProgress", 1.1, 100.0);

var r2 = Sparky.Timeline.AddText("שלום עולם", 5.0, 2.5, 10, size: 110, color: "#F9A8D4", bold: false, font: "Noto Rashi Hebrew");
r2.Effect("transform").Set("mode3d", false).Set("position", 0.0, 1.0);
r2.Effect("text").Set("letterMode", 8).Set("letterOrder", 0).Set("letterOverlap", 45.0)
    .Key("letterProgress", 0.25, 0.0).Key("letterProgress", 1.3, 100.0);

var r3 = Sparky.Timeline.AddText("SparkyEdit يدعم العربية and עברית", 5.0, 2.5, 11, size: 62, color: "#E0F2FE", bold: true, font: "Noto Sans");
r3.Effect("transform").Set("mode3d", false).Set("position", 0.0, 20.0);
r3.Effect("text").Set("letterMode", 3).Set("letterOrder", 5).Set("letterOverlap", 40.0)
    .Key("letterProgress", 0.5, 0.0).Key("letterProgress", 1.6, 100.0);

// ---------------------------------------------------------------- ACT 4 (7.5-10.0s): word-synced captions
var w1 = Sparky.Timeline.AddText("EVERY WORD LANDS ON THE BEAT", 7.5, 2.5, 12, size: 78, color: "#FFFFFF", bold: true, font: "Orbitron");
w1.Effect("transform").Set("mode3d", false).Set("position", 0.0, -16.0);
w1.Effect("text").Set("wordMode", 2).Set("wordColor", 0.16, 0.88, 1.0, 1.0).Set("wordStrength", 100.0);

var w2 = Sparky.Timeline.AddText("synced to your voice", 7.5, 2.5, 13, size: 100, color: "#FFFFFF", bold: false, font: "Pacifico");
w2.Effect("transform").Set("mode3d", false).Set("position", 0.0, 3.0);
w2.Effect("text").Set("wordMode", 3).Set("wordColor", 1.0, 0.89, 0.24, 1.0).Set("wordStrength", 110.0);

var w3 = Sparky.Timeline.AddText("Focus on one word at a time", 7.5, 2.5, 14, size: 60, color: "#FFFFFF", bold: true, font: "Playfair Display");
w3.Effect("transform").Set("mode3d", false).Set("position", 0.0, 21.0);
w3.Effect("text").Set("wordMode", 5).Set("wordStrength", 100.0);

// ---------------------------------------------------------------- fades per act (clip-local keys)
foreach (var c in new[] {{ a1, a2, a3, d1, d2, r1, r2, r3, w1, w2, w3 }})
    c.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.18, 100.0).Key("opacity", 2.3, 100.0).Key("opacity", 2.5, 0.0);

// ---------------------------------------------------------------- Track 15 (T16): act subtitles
string[] subs = {{
    "01 / PER-LETTER MODES  ·  RICH-TEXT SPANS  ·  GOOGLE FONTS",
    "02 / REAL 3D EXTRUDED TEXT  ·  LIT, SHADOWED & ANIMATED PER LETTER",
    "03 / RTL & BIDI SHAPING  ·  ARABIC, HEBREW & MIXED SCRIPTS",
    "04 / WORD-SYNC CAPTIONS  ·  KARAOKE  ·  POP  ·  FOCUS" }};
string[] subColors = {{ "#7FE0FF", "#FDE047", "#F9A8D4", "#86EFAC" }};
for (int i = 0; i < 4; i++)
{{
    var s = Sparky.Timeline.AddText(subs[i], i * 2.5, 2.5, 15, size: 34, color: subColors[i], bold: true, font: "Ubuntu Sans");
    s.Effect("transform").Set("mode3d", false).Set("position", 0.0, 41.0);
    s.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.2, 100.0).Key("opacity", 2.3, 100.0).Key("opacity", 2.5, 0.0);
}}

// ---------------------------------------------------------------- Track 16 (T17): header title
var title = Sparky.Timeline.AddText("TYPOGRAPHY, 3D TEXT & CAPTIONS", 0.0, 10.0, 16, size: 84, color: "#FFFFFF", bold: false, font: "Bebas Neue");
title.Effect("transform").Set("mode3d", false).Set("position", 0.0, -40.0);
title.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.35, 100.0);

// ---------------------------------------------------------------- Track 17 (T18): gentle master bloom
var glow = Sparky.Timeline.AddAdjustment(0.0, 10.0, 17);
glow.Effect("deepglow").Set("Threshold", 62.0).Set("Exposure", 32.0).Set("Radius", 70.0).Set("Chromatic", 10.0).Set("Core Weight", 35.0);
"""


def main():
    os.makedirs(CAPTURES_DIR, exist_ok=True)
    ensure_google_fonts()
    generate_background()
    write_empty_shell()

    lock = PROJECT_PATH + ".lock"
    if os.path.isfile(lock):
        os.remove(lock)

    proc = subprocess.Popen(
        [EXE, PROJECT_PATH, f"--mcp-port={MCP_PORT}"],
        cwd=ROOT,
        stdout=subprocess.DEVNULL,
        stderr=subprocess.DEVNULL,
    )

    try:
        ready = False
        deadline = time.monotonic() + 30.0
        while time.monotonic() < deadline:
            if proc.poll() is not None:
                raise RuntimeError(f"SparkyEdit exited early with code {proc.returncode}")
            try:
                res = mcp_call("state", {}, timeout=3)
                txt = res.get("result", {}).get("content", [{}])[0].get("text", "")
                st, _ = json.JSONDecoder().raw_decode(txt)
                if st.get("editorReady") and st.get("projectOpen"):
                    ready = True
                    break
            except Exception:
                pass
            time.sleep(0.5)

        if not ready:
            raise RuntimeError("SparkyEdit did not reach editorReady/projectOpen within 30s")

        time.sleep(2.0)

        print("=== Populating Promo_07_Typography ===", flush=True)
        sc_res = mcp_call("script", {"code": build_populate_script()}, timeout=60)
        print(json.dumps(sc_res, indent=2), flush=True)
        if sc_res.get("result", {}).get("isError"):
            raise RuntimeError("Populate script failed")

        save_res = mcp_call("export", {"action": "save"}, timeout=30)
        print("Save:", save_res.get("result", {}).get("content", [{}])[0].get("text", ""), flush=True)

        time.sleep(1.5)

        print("=== Rendering 60fps UI video ===", flush=True)
        ui_res = mcp_call("export", {
            "action": "ui_video",
            "start": 0.0,
            "end": 10.0,
            "fps": 60,
            "out_path": UI_OUT,
        }, timeout=240)
        print(json.dumps(ui_res, indent=2), flush=True)
        if ui_res.get("result", {}).get("isError"):
            raise RuntimeError("UI video export failed")

        print("=== Rendering 60fps video export ===", flush=True)
        vid_res = mcp_call("export", {
            "action": "start",
            "filename": "Promo_07_Typography_VideoOnly_60fps.mp4",
            "start": 0.0,
            "end": 10.0,
            "codec": "h264",
            "quality": "high",
            "include_audio": False,
        }, timeout=30)
        print(json.dumps(vid_res, indent=2), flush=True)

        exported_src = os.path.expanduser("~/Documents/SparkyEdit/MCP Exports/Promo_07_Typography_VideoOnly_60fps.mp4")
        exp_deadline = time.monotonic() + 180.0
        while time.monotonic() < exp_deadline:
            time.sleep(1.0)
            state_res = mcp_call("state", {}, timeout=15)
            state_txt = state_res.get("result", {}).get("content", [{}])[0].get("text", "")
            st_obj, _ = json.JSONDecoder().raw_decode(state_txt)
            if not st_obj.get("exportRunning", True) and os.path.isfile(exported_src) and os.path.getsize(exported_src) > 0:
                print("Export finished:", exported_src, flush=True)
                break
        else:
            raise RuntimeError("Video export timed out after 180s")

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


if __name__ == "__main__":
    main()
