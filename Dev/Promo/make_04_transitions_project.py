#!/usr/bin/env python3
"""Generate and render the fourth 10-second 60 fps promo showcase: 3D Scene Transitions.

Showcases all 5 zero-readback GPU 3D scene transitions back-to-back:
- cube3d (3D Cube)
- fold3d (3D Fold)
- pagecurl3d (3D Page Curl)
- flythrough3d (3D Fly-Through)
- shatter3d (3D Shatter)

Usage:
    python3 Dev/Promo/make_04_transitions_project.py
"""

import json
import math
import os
import random
import shutil
import subprocess
import time
import urllib.request

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
EXE = os.path.join(ROOT, "bin", "Release", "net10.0", "SparkyEdit")
PROJECT_NAME = "Promo_04_3D_Transitions"
OUT_DIR = os.path.join(os.path.expanduser("~"), "Documents", "SparkyEdit", PROJECT_NAME)
PROJECT_PATH = os.path.join(OUT_DIR, f"{PROJECT_NAME}.sparky")
PLATES_DIR = os.path.join(OUT_DIR, "plates")
CAPTURES_DIR = os.path.join(ROOT, "devout", "promo", "captures")
UI_OUT = os.path.join(CAPTURES_DIR, "Promo_04_3D_Transitions_UI_60fps.mp4")
VID_OUT = os.path.join(CAPTURES_DIR, "Promo_04_3D_Transitions_VideoOnly_60fps.mp4")
MCP_PORT = 47609
MCP_URL = f"http://127.0.0.1:{MCP_PORT}/mcp"

PLATES = [
    ("01_cobalt.png",   (8, 18, 42),   (28, 86, 200),  (96, 195, 255),  "3D TRANSITIONS",  "TRUE PERSPECTIVE · STUDIO LIGHTING"),
    ("02_gold.png",     (32, 20, 6),   (185, 118, 22), (255, 218, 108), "3D CUBE",         "90° PERSPECTIVE ROTATION"),
    ("03_emerald.png",  (6, 28, 24),   (16, 145, 115), (105, 245, 210), "3D FOLD",         "HINGED ORIGAMI ACCORDION"),
    ("04_violet.png",   (22, 10, 42),  (125, 48, 205), (210, 148, 255), "3D PAGE CURL",    "CYLINDRICAL SHADED MESH"),
    ("05_crimson.png",  (38, 10, 16),  (195, 45, 65),  (255, 145, 128), "3D FLY-THROUGH",  "SPATIAL CAMERA PARALLAX"),
    ("06_obsidian.png", (10, 13, 20),  (58, 72, 102),  (168, 215, 255), "3D SHATTER",      "VORONOI GLASS + RIGID PHYSICS"),
]


def _find_font(size, bold=True):
    from PIL import ImageFont
    candidates = [
        "/usr/share/fonts/truetype/ubuntu/UbuntuSans[wdth,wght].ttf",
        "/usr/share/fonts/truetype/ubuntu/Ubuntu-B.ttf" if bold else "/usr/share/fonts/truetype/ubuntu/Ubuntu-R.ttf",
        "/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf" if bold else "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf",
    ]
    for path in candidates:
        if os.path.isfile(path):
            try:
                return ImageFont.truetype(path, size)
            except Exception:
                pass
    return ImageFont.load_default()


def generate_plates():
    from PIL import Image, ImageDraw
    os.makedirs(PLATES_DIR, exist_ok=True)
    rng = random.Random(101)
    paths = []

    font_tag = _find_font(28, bold=True)
    font_title = _find_font(124, bold=True)
    font_sub = _find_font(38, bold=True)

    for idx, (fname, c_dark, c_mid, c_accent, title, subtitle) in enumerate(PLATES, start=1):
        out_p = os.path.join(PLATES_DIR, fname)
        rw, rh = 960, 540
        buf = bytearray(rw * rh * 3)
        cx, cy = rw * 0.5, rh * 0.45
        for y in range(rh):
            dy = (y - cy) / (rh * 0.62)
            row_off = y * rw * 3
            for x in range(rw):
                dx = (x - cx) / (rw * 0.56)
                v = math.exp(-(dx * dx + dy * dy) * 1.25)
                d = (rng.random() - 0.5) * 1.5
                rr = max(0, min(255, int(c_dark[0] + (c_mid[0] - c_dark[0]) * v + d)))
                gg = max(0, min(255, int(c_dark[1] + (c_mid[1] - c_dark[1]) * v + d)))
                bb = max(0, min(255, int(c_dark[2] + (c_mid[2] - c_dark[2]) * v + d)))
                i = row_off + x * 3
                buf[i] = rr
                buf[i + 1] = gg
                buf[i + 2] = bb

        im = Image.frombytes("RGB", (rw, rh), bytes(buf)).resize((1920, 1080), Image.Resampling.BICUBIC)
        draw = ImageDraw.Draw(im, "RGBA")

        # Subtle architectural grid
        grid_col = (c_accent[0], c_accent[1], c_accent[2], 22)
        for gx in range(0, 1920, 120):
            draw.line([(gx, 0), (gx, 1080)], fill=grid_col, width=1)
        for gy in range(0, 1080, 120):
            draw.line([(0, gy), (1920, gy)], fill=grid_col, width=1)

        # Glowing concentric rings
        draw.ellipse([560, 140, 1360, 940], outline=(c_accent[0], c_accent[1], c_accent[2], 55), width=3)
        draw.ellipse([640, 220, 1280, 860], outline=(255, 255, 255, 35), width=2)

        # Clean studio frame border
        draw.rectangle([48, 48, 1872, 1032], outline=(255, 255, 255, 48), width=2)

        # Badge
        tag = f"SCENE {idx:02d}  /  06"
        tb = draw.textbbox((0, 0), tag, font=font_tag)
        tw = tb[2] - tb[0]
        draw.rounded_rectangle([960 - tw // 2 - 24, 340, 960 + tw // 2 + 24, 392], radius=20, fill=(0, 0, 0, 110), outline=(c_accent[0], c_accent[1], c_accent[2], 160), width=2)
        draw.text((960, 366), tag, font=font_tag, fill=(c_accent[0], c_accent[1], c_accent[2], 255), anchor="mm")

        # Hero title + drop shadow
        draw.text((960, 524), title, font=font_title, fill=(0, 0, 0, 130), anchor="mm")
        draw.text((960, 518), title, font=font_title, fill=(255, 255, 255, 255), anchor="mm")

        # Subtitle
        draw.text((960, 628), subtitle, font=font_sub, fill=(c_accent[0], c_accent[1], c_accent[2], 245), anchor="mm")

        im.save(out_p, "PNG")
        paths.append(out_p)
    return paths


def write_empty_shell():
    os.makedirs(OUT_DIR, exist_ok=True)
    tracks = [
        {"Id": i + 1, "Index": i, "Name": f"T{i + 1}", "Kind": "Video", "Muted": False, "Solo": False, "Locked": False, "Visible": True, "SyncLocked": False, "Height": 64.0, "Clips": [], "Transitions": []}
        for i in range(4)
    ]
    markers = [
        {"Id": 1, "Start": 102, "Name": "3D Cube", "Color": "Blue"},
        {"Id": 2, "Start": 204, "Name": "3D Fold", "Color": "Emerald"},
        {"Id": 3, "Start": 306, "Name": "3D Page Curl", "Color": "Purple"},
        {"Id": 4, "Start": 408, "Name": "3D Fly-Through", "Color": "Amber"},
        {"Id": 5, "Start": 504, "Name": "3D Shatter", "Color": "Red"},
    ]
    project = {
        "Format": "sparky",
        "FormatVersion": 13,
        "WrittenBy": "make_04_transitions_project.py",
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
            "WorkAreaIn": 0,
            "WorkAreaOut": 600,
            "Tracks": tracks,
            "Markers": markers,
            "View": {"Zoom": 1.6, "ScrollX": 0.0, "ScrollY": 0.0, "TrackHeights": [64.0] * 4},
        }],
        "TrackAssets": [],
        "RotoAssets": [],
        "AssetFolders": [],
        "CustomEffects": [],
        "CustomTransitions": [],
    }
    with open(PROJECT_PATH, "w", encoding="utf-8") as f:
        json.dump(project, f, indent=2)


def mcp_call(name, arguments, timeout=240):
    req = urllib.request.Request(
        MCP_URL,
        data=json.dumps({"jsonrpc": "2.0", "id": 1, "method": "tools/call", "params": {"name": name, "arguments": arguments}}).encode("utf-8"),
        headers={"Content-Type": "application/json"},
    )
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        return json.loads(resp.read().decode("utf-8"))


def build_populate_script(plate_paths):
    lines = []
    timings = [(0.0, 1.7), (1.7, 1.7), (3.4, 1.7), (5.1, 1.7), (6.8, 1.6), (8.4, 1.6)]
    for i, (p, (st, dur)) in enumerate(zip(plate_paths, timings), start=1):
        esc = p.replace("\\", "\\\\").replace('"', '\\"')
        lines.append(f'var a{i} = Sparky.Assets.Import("{esc}");')
        lines.append(f'var c{i} = Sparky.Timeline.AddClip(a{i}, 0, {st}, {dur});')
    lines.extend([
        'Sparky.Transitions.Between(c1, c2, "cube3d", 0.95);',
        'Sparky.Transitions.Between(c2, c3, "fold3d", 0.95);',
        'Sparky.Transitions.Between(c3, c4, "pagecurl3d", 0.95);',
        'Sparky.Transitions.Between(c4, c5, "flythrough3d", 0.95);',
        'Sparky.Transitions.Between(c5, c6, "shatter3d", 1.05);',
    ])
    return "\n".join(lines)


def main():
    os.makedirs(CAPTURES_DIR, exist_ok=True)
    plate_paths = generate_plates()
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
                st = json.loads(txt.split("\n\nTIMELINE")[0])
                if st.get("editorReady") and st.get("projectOpen"):
                    ready = True
                    break
            except Exception:
                pass
            time.sleep(0.5)

        if not ready:
            raise RuntimeError("SparkyEdit did not reach editorReady/projectOpen within 30s")

        time.sleep(2.0)

        print("=== Populating Promo_04_3D_Transitions ===", flush=True)
        sc_res = mcp_call("script", {"code": build_populate_script(plate_paths)}, timeout=60)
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
            "filename": "Promo_04_3D_Transitions_VideoOnly_60fps.mp4",
            "start": 0.0,
            "end": 10.0,
            "codec": "h264",
            "quality": "high",
            "include_audio": False,
        }, timeout=30)
        print(json.dumps(vid_res, indent=2), flush=True)

        exported_src = os.path.expanduser("~/Documents/SparkyEdit/MCP Exports/Promo_04_3D_Transitions_VideoOnly_60fps.mp4")
        exp_deadline = time.monotonic() + 180.0
        while time.monotonic() < exp_deadline:
            time.sleep(1.0)
            state_res = mcp_call("state", {}, timeout=15)
            state_txt = state_res.get("result", {}).get("content", [{}])[0].get("text", "")
            st_obj = json.loads(state_txt.split("\n\nTIMELINE")[0])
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
