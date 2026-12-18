#!/usr/bin/env python3
"""Generate and render the second 10-second 60 fps promo showcase: GPU Particles & Picture Dissolve.

Showcases:
- Obsidian-indigo studio backdrop + Deep Exponential Glow multi-pass HDR bloom
- Act 1: Picture-to-Particle Spark Assemble ("GPU PARTICLES") + Shockwave ring-blast
- Act 2: Picture-to-Particle Ember Burn Disintegrate ("DISSOLVE") + ambient embers
- Subtle 3D camera parallax across both acts
- Both 60 fps Application UI video and 60 fps Video-only export

Usage:
    python3 Dev/Promo/make_02_particles_project.py
"""

import json
import math
import os
import random
import shutil
import struct
import subprocess
import time
import urllib.request
import zlib

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
EXE = os.path.join(ROOT, "bin", "Release", "net10.0", "SparkyEdit")
PROJECT_NAME = "Promo_02_Particles"
OUT_DIR = os.path.join(os.path.expanduser("~"), "Documents", "SparkyEdit", PROJECT_NAME)
PROJECT_PATH = os.path.join(OUT_DIR, f"{PROJECT_NAME}.sparky")
BACKDROP_PATH = os.path.join(OUT_DIR, "backdrop.png")
CAPTURES_DIR = os.path.join(ROOT, "devout", "promo", "captures")
UI_OUT = os.path.join(CAPTURES_DIR, "Promo_02_Particles_UI_60fps.mp4")
VID_OUT = os.path.join(CAPTURES_DIR, "Promo_02_Particles_VideoOnly_60fps.mp4")
MCP_PORT = 47609
MCP_URL = f"http://127.0.0.1:{MCP_PORT}/mcp"


def generate_backdrop_png(path, width=1920, height=1080):
    """Generate a smooth dithered obsidian-indigo radial studio backdrop with subtle lower warm-gold glow."""
    os.makedirs(os.path.dirname(path), exist_ok=True)
    try:
        from PIL import Image
        use_pil = True
    except ImportError:
        use_pil = False

    rng = random.Random(42)
    # Render at 960x540 and upscale smoothly or compute directly if PIL is available
    rw, rh = (960, 540) if use_pil else (width, height)
    buf = bytearray(rw * rh * 3)
    cx, cy = rw * 0.5, rh * 0.46
    gx, gy = rw * 0.5, rh * 0.92
    for y in range(rh):
        dy = (y - cy) / (rh * 0.65)
        dy_g = (y - gy) / (rh * 0.55)
        row_off = y * rw * 3
        for x in range(rw):
            dx = (x - cx) / (rw * 0.58)
            r2 = dx * dx + dy * dy
            v = math.exp(-r2 * 1.35)

            dx_g = (x - gx) / (rw * 0.65)
            g2 = dx_g * dx_g + dy_g * dy_g
            warm = math.exp(-g2 * 2.2) * 0.22

            # #04060D (4, 6, 13) -> #111B36 (17, 27, 54) + subtle warm gold (#3D2812) at lower horizon
            dither = (rng.random() - 0.5) * 1.4
            rr = max(0, min(255, int(4.0 + v * 13.0 + warm * 46.0 + dither)))
            gg = max(0, min(255, int(6.0 + v * 21.0 + warm * 24.0 + dither)))
            bb = max(0, min(255, int(13.0 + v * 41.0 + warm * 6.0 + dither)))
            idx = row_off + x * 3
            buf[idx] = rr
            buf[idx + 1] = gg
            buf[idx + 2] = bb

    if use_pil:
        im = Image.frombytes("RGB", (rw, rh), bytes(buf))
        im = im.resize((width, height), Image.Resampling.BICUBIC)
        im.save(path, "PNG")
    else:
        def chunk(tag, data):
            return struct.pack(">I", len(data)) + tag + data + struct.pack(">I", zlib.crc32(tag + data) & 0xFFFFFFFF)
        raw = bytearray()
        stride = width * 3
        for y in range(height):
            raw.append(0)
            raw.extend(buf[y * stride:(y + 1) * stride])
        ihdr = struct.pack(">IIBBBBB", width, height, 8, 2, 0, 0, 0)
        png = b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", ihdr) + chunk(b"IDAT", zlib.compress(bytes(raw), 6)) + chunk(b"IEND", b"")
        with open(path, "wb") as f:
            f.write(png)


def write_empty_shell():
    os.makedirs(OUT_DIR, exist_ok=True)
    tracks = [
        {"Id": i + 1, "Index": i, "Name": f"T{i + 1}", "Kind": "Video", "Muted": False, "Solo": False, "Locked": False, "Visible": True, "SyncLocked": False, "Height": 44.0, "Clips": [], "Transitions": []}
        for i in range(12)
    ]
    markers = [
        {"Id": 1, "Start": 0, "Name": "Spark Assemble", "Color": "Blue"},
        {"Id": 2, "Start": 123, "Name": "Shockwave Impact", "Color": "Amber"},
        {"Id": 3, "Start": 354, "Name": "Ember Burn Dissolve", "Color": "Magenta"},
    ]
    project = {
        "Format": "sparky",
        "FormatVersion": 13,
        "WrittenBy": "make_02_particles_project.py",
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
            "View": {"Zoom": 1.6, "ScrollX": 0.0, "ScrollY": 0.0, "TrackHeights": [44.0] * 12},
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


def build_populate_script(backdrop_path):
    escaped = backdrop_path.replace("\\", "\\\\").replace('"', '\\"')
    return f"""
var bgAsset = Sparky.Assets.Import("{escaped}");
var bg = Sparky.Timeline.AddClip(bgAsset, 0, 0.0, 10.0);
bg.Effect("transform").Set("mode3d", false).Set("trackOrder", true);

var cam = Sparky.Timeline.AddShape("Camera", 0.0, 10.0, 11);
cam.Effect("transform")
    .Key("rotation", 0.0, 0.0, -4.0, 0.0)
    .Key("rotation", 5.0, 0.0,  0.0, 0.0)
    .Key("rotation", 10.0, 0.0, 4.0, 0.0);

var embers = Sparky.Timeline.AddParticle("embers", 0.0, 10.0, 1);
embers.Effect("transform").Set("mode3d", true);
embers.Effect("opacity").Set("opacity", 40.0);

var hero1 = Sparky.Timeline.AddText("GPU PARTICLES", 0.0, 4.8, 2, size: 185, color: "#FFFFFF", bold: true, font: "Ubuntu Sans");
hero1.Effect("transform").Set("position", 0.0, -5.0);
Sparky.Recipes.Assemble(hero1, 0.25, 1.85, "sparks");

var blast = Sparky.Timeline.AddParticle("ring-blast", 2.05, 2.45, 4);
blast.Effect("transform").Set("mode3d", true);

var sub1 = Sparky.Timeline.AddText("100,000 REAL-TIME PARTICLES  ·  DETERMINISTIC", 1.95, 2.8, 5, size: 36, color: "#7FE0FF", bold: true, font: "Ubuntu Sans");
sub1.Effect("transform").Set("mode3d", true).Set("position", 0.0, 15.0);
sub1.Effect("opacity")
    .Key("opacity", 0.0, 0.0)
    .Key("opacity", 0.35, 100.0)
    .Key("opacity", 2.35, 100.0)
    .Key("opacity", 2.80, 0.0);

var hero2 = Sparky.Timeline.AddText("DISSOLVE", 4.8, 5.2, 6, size: 215, color: "#FFF1D6", bold: true, font: "Ubuntu Sans");
hero2.Effect("transform").Set("position", 0.0, -5.0);
Sparky.Recipes.Disintegrate(hero2, 5.9, 2.9, "embers");

var sub2 = Sparky.Timeline.AddText("PICTURE-TO-PARTICLE  ·  GPU MULTI-PASS BLOOM", 4.9, 3.4, 8, size: 36, color: "#FFB86C", bold: true, font: "Ubuntu Sans");
sub2.Effect("transform").Set("mode3d", true).Set("position", 0.0, 15.0);
sub2.Effect("opacity")
    .Key("opacity", 0.0, 0.0)
    .Key("opacity", 0.35, 100.0)
    .Key("opacity", 2.85, 100.0)
    .Key("opacity", 3.40, 0.0);

var adj = Sparky.Timeline.AddAdjustment(0.0, 10.0, 10);
adj.Effect("deepglow")
    .Set("Threshold", 42.0)
    .Set("Exposure", 95.0)
    .Set("Radius", 145.0)
    .Set("Chromatic", 28.0)
    .Set("Core Weight", 45.0);
"""


def main():
    os.makedirs(CAPTURES_DIR, exist_ok=True)
    generate_backdrop_png(BACKDROP_PATH)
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

        print("=== Populating Promo_02_Particles ===", flush=True)
        sc_res = mcp_call("script", {"code": build_populate_script(BACKDROP_PATH)}, timeout=60)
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
            "filename": "Promo_02_Particles_VideoOnly_60fps.mp4",
            "start": 0.0,
            "end": 10.0,
            "codec": "h264",
            "quality": "high",
            "include_audio": False,
        }, timeout=30)
        print(json.dumps(vid_res, indent=2), flush=True)

        exported_src = os.path.expanduser("~/Documents/SparkyEdit/MCP Exports/Promo_02_Particles_VideoOnly_60fps.mp4")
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
