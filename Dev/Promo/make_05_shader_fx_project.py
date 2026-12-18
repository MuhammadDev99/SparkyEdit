#!/usr/bin/env python3
"""Generate and render the fifth 10-second 60 fps promo showcase: GPU Shader FX & Masking.

Showcases:
- Act 1 (0.0-2.5s): Multi-pass HDR Bloom (Deep Glow) + Cyber Grade with animated Rectangle Wipe Mask
- Act 2 (2.5-5.0s): Multi-pass Vintage Prism Bokeh with animated Inverted Ellipse Spotlight Mask
- Act 3 (5.0-7.5s): Thermal / FLIR Vision scanner mask + Hyper Glitch Engine pulse
- Act 4 (7.5-10.0s): Diamond Crystal Prism with expanding Iris Ellipse Mask + HDR Bloom
- Both 60 fps Application UI video and 60 fps Video-only export

Usage:
    python3 Dev/Promo/make_05_shader_fx_project.py
"""

import json
import math
import os
import random
import shutil
import subprocess
import time
import urllib.request

from PIL import Image, ImageDraw, ImageFilter

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
EXE = os.path.join(ROOT, "bin", "Release", "net10.0", "SparkyEdit")
PROJECT_NAME = "Promo_05_Shader_FX"
OUT_DIR = os.path.join(os.path.expanduser("~"), "Documents", "SparkyEdit", PROJECT_NAME)
PROJECT_PATH = os.path.join(OUT_DIR, f"{PROJECT_NAME}.sparky")
SCENE_PATH = os.path.join(OUT_DIR, "studio_scene.png")
CAPTURES_DIR = os.path.join(ROOT, "devout", "promo", "captures")
UI_OUT = os.path.join(CAPTURES_DIR, "Promo_05_Shader_FX_UI_60fps.mp4")
VID_OUT = os.path.join(CAPTURES_DIR, "Promo_05_Shader_FX_VideoOnly_60fps.mp4")
MCP_PORT = 47609
MCP_URL = f"http://127.0.0.1:{MCP_PORT}/mcp"


def generate_studio_scene_png(path, width=1920, height=1080):
    """Render a high-contrast futuristic architectural & neon geometric studio scene."""
    os.makedirs(os.path.dirname(path), exist_ok=True)
    rng = random.Random(105)

    # Base vertical/radial midnight-indigo gradient with cyan/magenta horizon glow
    rw, rh = 960, 540
    buf = bytearray(rw * rh * 3)
    cx, cy = rw * 0.5, rh * 0.56
    for y in range(rh):
        ny = y / rh
        dy = (y - cy) / (rh * 0.42)
        horizon = math.exp(-((y - rh * 0.61) / (rh * 0.14)) ** 2)
        row_off = y * rw * 3
        for x in range(rw):
            nx = x / rw
            dx = (x - cx) / (rw * 0.55)
            rad = math.exp(-(dx * dx + dy * dy) * 1.15)
            # Keep top (y < 0.16) and bottom (y > 0.80) darker for text legibility
            vignette = 1.0
            if ny < 0.18:
                vignette = 0.35 + 0.65 * (ny / 0.18)
            elif ny > 0.80:
                vignette = 0.35 + 0.65 * ((1.0 - ny) / 0.20)
            dither = (rng.random() - 0.5) * 1.2
            r = (6.0 + rad * 18.0 + horizon * (14.0 + 36.0 * (1.0 - abs(nx - 0.5) * 1.4))) * vignette + dither
            g = (10.0 + rad * 32.0 + horizon * 34.0) * vignette + dither
            b = (22.0 + rad * 64.0 + horizon * 66.0) * vignette + dither
            idx = row_off + x * 3
            buf[idx] = max(0, min(255, int(r)))
            buf[idx + 1] = max(0, min(255, int(g)))
            buf[idx + 2] = max(0, min(255, int(b)))

    base = Image.frombytes("RGB", (rw, rh), bytes(buf)).resize((width, height), Image.Resampling.BICUBIC).convert("RGBA")

    # Layer 1: Atmospheric bokeh orbs & neon light bars (soft glow + bright cores)
    glow_layer = Image.new("RGBA", (width, height), (0, 0, 0, 0))
    gdraw = ImageDraw.Draw(glow_layer)

    orb_specs = [
        # (x, y, radius, rgb)
        (260, 340, 46, (56, 189, 248)),
        (430, 500, 32, (244, 114, 182)),
        (610, 290, 26, (251, 191, 36)),
        (780, 440, 52, (34, 211, 238)),
        (1140, 430, 50, (244, 114, 182)),
        (1320, 280, 30, (56, 189, 248)),
        (1490, 510, 38, (251, 191, 36)),
        (1660, 330, 48, (34, 211, 238)),
        (960, 260, 28, (251, 191, 36)),
        (520, 610, 24, (56, 189, 248)),
        (1400, 600, 24, (244, 114, 182)),
    ]
    for ox, oy, orad, (cr, cg, cb) in orb_specs:
        gdraw.ellipse((ox - orad * 2.2, oy - orad * 2.2, ox + orad * 2.2, oy + orad * 2.2), fill=(cr, cg, cb, 75))
        gdraw.ellipse((ox - orad, oy - orad, ox + orad, oy + orad), fill=(cr, cg, cb, 165))

    # Vertical neon light pillars behind monoliths
    for lx, lcol in [(390, (34, 211, 238)), (960, (251, 191, 36)), (1530, (244, 114, 182))]:
        gdraw.rectangle((lx - 18, 220, lx + 18, 665), fill=(lcol[0], lcol[1], lcol[2], 140))

    glow_layer = glow_layer.filter(ImageFilter.GaussianBlur(radius=28))
    base = Image.alpha_composite(base, glow_layer)

    # Crisp white-hot cores for HDR bloom & prism bokeh
    core_layer = Image.new("RGBA", (width, height), (0, 0, 0, 0))
    cdraw = ImageDraw.Draw(core_layer)
    for ox, oy, orad, (cr, cg, cb) in orb_specs:
        r_core = max(6, int(orad * 0.34))
        cdraw.ellipse((ox - r_core, oy - r_core, ox + r_core, oy + r_core), fill=(255, 255, 255, 230))
    for lx in (390, 960, 1530):
        cdraw.rectangle((lx - 4, 235, lx + 4, 660), fill=(255, 255, 255, 210))
    core_layer = core_layer.filter(ImageFilter.GaussianBlur(radius=3))
    base = Image.alpha_composite(base, core_layer)

    # Layer 2: Crisp 3D-perspective floor grid (y = 660..1080)
    grid_layer = Image.new("RGBA", (width, height), (0, 0, 0, 0))
    grid_draw = ImageDraw.Draw(grid_layer)
    horizon_y = 660
    vp_x = width // 2
    # Perspective rays
    for i in range(-18, 19):
        bx = vp_x + i * 145
        alpha = max(35, 145 - abs(i) * 5)
        grid_draw.line([(vp_x + i * 16, horizon_y), (bx, height)], fill=(34, 211, 238, alpha), width=2)
    # Horizontal perspective lines
    for k in range(1, 16):
        t = (k / 15.0) ** 1.85
        yy = int(horizon_y + t * (height - horizon_y))
        alpha = int(45 + 110 * (1.0 - t * 0.55))
        grid_draw.line([(0, yy), (width, yy)], fill=(34, 211, 238, alpha), width=2)
    # Horizon beam
    grid_draw.line([(0, horizon_y), (width, horizon_y)], fill=(125, 240, 255, 220), width=3)
    base = Image.alpha_composite(base, grid_layer)

    # Layer 3: Three sculpted architectural monoliths & glowing geometric rings
    fg = Image.new("RGBA", (width, height), (0, 0, 0, 0))
    fdraw = ImageDraw.Draw(fg)

    # Center glowing ring halo
    fdraw.ellipse((745, 265, 1175, 695), outline=(56, 189, 248, 220), width=6)
    fdraw.ellipse((765, 285, 1155, 675), outline=(255, 255, 255, 235), width=2)
    fdraw.ellipse((715, 235, 1205, 725), outline=(244, 114, 182, 130), width=3)

    # Left monolith (faceted cyan prism slab)
    left_face = [(290, 280), (430, 250), (430, 720), (290, 690)]
    left_side = [(430, 250), (495, 285), (495, 695), (430, 720)]
    fdraw.polygon(left_face, fill=(22, 42, 82, 235), outline=(56, 189, 248, 245))
    fdraw.polygon(left_side, fill=(14, 26, 56, 240), outline=(125, 240, 255, 210))
    fdraw.line([(312, 310), (408, 286)], fill=(255, 255, 255, 220), width=3)
    fdraw.line([(312, 330), (382, 313)], fill=(56, 189, 248, 220), width=2)

    # Center monolith (tall obsidian & gold-trimmed core)
    ctr_face = [(875, 235), (960, 215), (960, 740), (875, 710)]
    ctr_side = [(960, 215), (1045, 235), (1045, 710), (960, 740)]
    fdraw.polygon(ctr_face, fill=(28, 34, 68, 240), outline=(251, 191, 36, 250))
    fdraw.polygon(ctr_side, fill=(15, 20, 44, 242), outline=(255, 240, 190, 230))
    # Bright specular center spine
    fdraw.line([(960, 218), (960, 738)], fill=(255, 250, 220, 255), width=4)
    # Horizontal precision HUD ticks on center monolith
    for ty in range(280, 680, 44):
        fdraw.line([(892, ty), (944, ty - 6)], fill=(251, 191, 36, 210), width=2)
        fdraw.line([(976, ty - 6), (1028, ty)], fill=(56, 189, 248, 210), width=2)

    # Right monolith (faceted magenta/violet slab)
    right_face = [(1425, 285), (1490, 250), (1490, 720), (1425, 695)]
    right_side = [(1490, 250), (1630, 280), (1630, 690), (1490, 720)]
    fdraw.polygon(right_face, fill=(38, 24, 72, 240), outline=(244, 114, 182, 245))
    fdraw.polygon(right_side, fill=(22, 16, 48, 238), outline=(249, 168, 212, 220))
    fdraw.line([(1512, 286), (1608, 310)], fill=(255, 255, 255, 220), width=3)
    fdraw.line([(1538, 313), (1608, 330)], fill=(244, 114, 182, 220), width=2)

    # Crisp geometric HUD reticle & corner brackets
    fdraw.line([(140, 210), (210, 210), (210, 210)], fill=(56, 189, 248, 190), width=3)
    fdraw.line([(140, 210), (140, 275)], fill=(56, 189, 248, 190), width=3)
    fdraw.line([(1780, 210), (1710, 210)], fill=(244, 114, 182, 190), width=3)
    fdraw.line([(1780, 210), (1780, 275)], fill=(244, 114, 182, 190), width=3)

    base = Image.alpha_composite(base, fg)

    # Subtle dark band at very top & bottom so titles are super crisp
    bands = Image.new("RGBA", (width, height), (0, 0, 0, 0))
    bdraw = ImageDraw.Draw(bands)
    for y in range(0, 165):
        a = int(155 * (1.0 - y / 165.0))
        bdraw.line([(0, y), (width, y)], fill=(4, 6, 14, a))
    for y in range(880, height):
        a = int(165 * ((y - 880) / (height - 880)))
        bdraw.line([(0, y), (width, y)], fill=(4, 6, 14, a))
    base = Image.alpha_composite(base, bands)

    base.convert("RGB").save(path, "PNG")


def write_empty_shell():
    os.makedirs(OUT_DIR, exist_ok=True)
    tracks = [
        {"Id": i + 1, "Index": i, "Name": f"T{i + 1}", "Kind": "Video", "Muted": False, "Solo": False, "Locked": False, "Visible": True, "SyncLocked": False, "Height": 44.0, "Clips": [], "Transitions": []}
        for i in range(8)
    ]
    markers = [
        {"Id": 1, "Start": 0, "Name": "01 Bloom & Wipe Mask", "Color": "Blue"},
        {"Id": 2, "Start": 150, "Name": "02 Prism Bokeh Mask", "Color": "Cyan"},
        {"Id": 3, "Start": 300, "Name": "03 Glitch & Thermal Mask", "Color": "Amber"},
        {"Id": 4, "Start": 450, "Name": "04 Diamond Prism Iris", "Color": "Magenta"},
    ]
    project = {
        "Format": "sparky",
        "FormatVersion": 13,
        "WrittenBy": "make_05_shader_fx_project.py",
        "SavedAtUtc": "2026-12-13T00:00:00Z",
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


def build_populate_script(scene_path):
    escaped = scene_path.replace("\\", "\\\\").replace('"', '\\"')
    return f"""
// Track 0 (T1): Base Studio Scene with gentle Ken Burns motion
var sceneAsset = Sparky.Assets.Import("{escaped}");
var bg = Sparky.Timeline.AddClip(sceneAsset, 0, 0.0, 10.0);
bg.Effect("transform")
    .Set("mode3d", false)
    .Set("trackOrder", true)
    .Key("scale", 0.0, 100.0, 100.0)
    .Key("scale", 10.0, 108.0, 108.0);

// Track 1 (T2): Act 1 (0.0-2.5s) Multi-Pass HDR Bloom + Cyber Grade with Animated Rectangle Wipe Mask
var act1 = Sparky.Timeline.AddAdjustment(0.0, 2.5, 1);
act1.Effect("cybergrade")
    .Set("Intensity", 85.0)
    .Set("Contrast", 130.0)
    .Set("Neon Pop", 90.0)
    .Set("mask.mode", 1)
    .Set("mask.size", 1.0, 1.15)
    .Set("mask.feather", 2.0)
    .Key("mask.center", 0.1, -0.48, 0.5)
    .Key("mask.center", 1.8, 0.50, 0.5);
act1.Effect("deepglow")
    .Set("Threshold", 38.0)
    .Set("Exposure", 110.0)
    .Set("Radius", 155.0)
    .Set("Chromatic", 35.0)
    .Set("Core Weight", 40.0)
    .Set("mask.mode", 1)
    .Set("mask.size", 1.0, 1.15)
    .Set("mask.feather", 2.0)
    .Key("mask.center", 0.1, -0.48, 0.5)
    .Key("mask.center", 1.8, 0.50, 0.5);

// Track 2 (T3): Act 2 (2.5-5.0s) Multi-Pass Vintage Prism Bokeh with Animated Inverted Ellipse Spotlight Mask
var act2 = Sparky.Timeline.AddAdjustment(2.5, 2.5, 2);
act2.Effect("prismbokeh")
    .Set("Radius", 22.0)
    .Set("Highlight Boost", 145.0)
    .Set("Chroma Ring", 80.0)
    .Set("Center Sharp", 0.0)
    .Set("Mix", 100.0)
    .Set("mask.mode", 2)
    .Set("mask.invert", true)
    .Set("mask.size", 0.36, 0.52)
    .Set("mask.feather", 12.0)
    .Key("mask.center", 0.0, 0.24, 0.52)
    .Key("mask.center", 1.25, 0.76, 0.48)
    .Key("mask.center", 2.4, 0.50, 0.50);

// Track 3 (T4): Act 3 (5.0-7.5s) Thermal FLIR Scanner Mask
var act3Thermal = Sparky.Timeline.AddAdjustment(5.0, 2.5, 3);
act3Thermal.Effect("thermal")
    .Set("Palette", 0)
    .Set("Contrast", 140.0)
    .Set("Heat Shift", 5.0)
    .Set("Noise", 14.0)
    .Set("Mix", 100.0)
    .Set("mask.mode", 1)
    .Set("mask.round", 18.0)
    .Set("mask.feather", 2.5)
    .Set("mask.size", 0.46, 0.70)
    .Key("mask.center", 0.0, 0.22, 0.50)
    .Key("mask.center", 2.4, 0.78, 0.50)
    .Key("mask.rotation", 0.0, -7.0)
    .Key("mask.rotation", 2.4, 7.0);

// Track 4 (T5): Act 3 (5.0-7.5s) Hyper Glitch Engine Pulse
var act3Glitch = Sparky.Timeline.AddAdjustment(5.0, 2.5, 4);
act3Glitch.Effect("hyperglitch")
    .Set("Block Shift", 55.0)
    .Set("Slice Tear", 60.0)
    .Set("RGB Split", 65.0)
    .Set("Speed", 120.0)
    .Set("Invert Flicker", 12.0)
    .Key("Intensity", 0.0, 0.0)
    .Key("Intensity", 0.45, 70.0)
    .Key("Intensity", 1.1, 20.0)
    .Key("Intensity", 1.75, 75.0)
    .Key("Intensity", 2.45, 0.0);

// Track 5 (T6): Act 4 (7.5-10.0s) Diamond Crystal Prism with Expanding Iris Ellipse Mask + HDR Bloom
var act4 = Sparky.Timeline.AddAdjustment(7.5, 2.5, 5);
act4.Effect("diamondprism")
    .Set("Facet Count", 16.0)
    .Set("Refraction", 65.0)
    .Set("Dispersion", 85.0)
    .Set("Sparkle", 45.0)
    .Set("Speed", 50.0)
    .Set("Mix", 82.0)
    .Set("mask.mode", 2)
    .Set("mask.center", 0.5, 0.5)
    .Set("mask.feather", 8.0)
    .Key("mask.size", 0.0, 0.16, 0.24)
    .Key("mask.size", 1.9, 0.86, 0.72);
act4.Effect("deepglow")
    .Set("Threshold", 48.0)
    .Set("Exposure", 75.0)
    .Set("Radius", 115.0)
    .Set("Chromatic", 25.0)
    .Set("Core Weight", 50.0);

// Track 6 (T7): Persistent Header Title (0.0-10.0s)
var title = Sparky.Timeline.AddText("GPU SHADER FX & MASKING", 0.0, 10.0, 6, size: 78, color: "#FFFFFF", bold: true, font: "Ubuntu Sans");
title.Effect("transform").Set("mode3d", false).Set("position", 0.0, -40.0);
title.Effect("opacity")
    .Key("opacity", 0.0, 0.0)
    .Key("opacity", 0.35, 100.0);

// Track 7 (T8): 4 Sequential Act Subtitles
var sub1 = Sparky.Timeline.AddText("01 / MULTI-PASS HDR BLOOM  ·  ANIMATED WIPE MASK", 0.0, 2.5, 7, size: 36, color: "#7FE0FF", bold: true, font: "Ubuntu Sans");
sub1.Effect("transform").Set("mode3d", false).Set("position", 0.0, 41.0);
sub1.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.2, 100.0).Key("opacity", 2.3, 100.0).Key("opacity", 2.5, 0.0);

var sub2 = Sparky.Timeline.AddText("02 / VINTAGE PRISM BOKEH  ·  INVERTED ELLIPSE MASK", 2.5, 2.5, 7, size: 36, color: "#FDE047", bold: true, font: "Ubuntu Sans");
sub2.Effect("transform").Set("mode3d", false).Set("position", 0.0, 41.0);
sub2.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.2, 100.0).Key("opacity", 2.3, 100.0).Key("opacity", 2.5, 0.0);

var sub3 = Sparky.Timeline.AddText("03 / THERMAL FLIR & HYPER GLITCH  ·  SCANNER MASK", 5.0, 2.5, 7, size: 36, color: "#FB923C", bold: true, font: "Ubuntu Sans");
sub3.Effect("transform").Set("mode3d", false).Set("position", 0.0, 41.0);
sub3.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.2, 100.0).Key("opacity", 2.3, 100.0).Key("opacity", 2.5, 0.0);

var sub4 = Sparky.Timeline.AddText("04 / DIAMOND CRYSTAL PRISM  ·  360+ GPU SHADERS", 7.5, 2.5, 7, size: 36, color: "#E879F9", bold: true, font: "Ubuntu Sans");
sub4.Effect("transform").Set("mode3d", false).Set("position", 0.0, 41.0);
sub4.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.2, 100.0).Key("opacity", 2.3, 100.0).Key("opacity", 2.5, 0.0);
"""


def main():
    os.makedirs(CAPTURES_DIR, exist_ok=True)
    generate_studio_scene_png(SCENE_PATH)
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

        print("=== Populating Promo_05_Shader_FX ===", flush=True)
        sc_res = mcp_call("script", {"code": build_populate_script(SCENE_PATH)}, timeout=60)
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

        print("=== Rendering 60fps video-only export ===", flush=True)
        vid_res = mcp_call("export", {
            "action": "start",
            "filename": "Promo_05_Shader_FX_VideoOnly_60fps.mp4",
            "start": 0.0,
            "end": 10.0,
            "codec": "h264",
            "quality": "high",
            "include_audio": False,
        }, timeout=30)
        print(json.dumps(vid_res, indent=2), flush=True)

        exported_src = os.path.expanduser("~/Documents/SparkyEdit/MCP Exports/Promo_05_Shader_FX_VideoOnly_60fps.mp4")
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
            raise RuntimeError("Video-only export timed out after 180s")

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
