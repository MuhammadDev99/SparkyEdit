#!/usr/bin/env python3
"""Generate and render the twenty-fifth 60 fps promo showcase: CORNER PIN & 3D CORNER PIN (25 s).

- Act 1  CORNER PIN      - the four pin points of a clip's Transform, pulled one corner at a time (Pin Top Left, Top Right, Bottom Right, Bottom Left)
- Act 2  PIN TO A SCREEN - the footage is pinned into a perspective screen (the pins are keyed from full frame to the screen's four corners)
- Act 3  PERSPECTIVE     - keyed pins swing the footage like a door, then flip it: real perspective, no 3D scene needed
- Act 4  3D CORNER PIN   - a 3D object has EIGHT pin points (front and back face): taper, twist and lean a cube under a sky with a camera

All text is real editor text clips (slow letter reveals, Noto Sans body, Bebas Neue titles, outline + shadow, dark panel, underline).

Usage:
    python3 Dev/Promo/make_25_corner_pin_project.py            # full run
    python3 Dev/Promo/make_25_corner_pin_project.py --preview  # populate + contact sheet, then stop
    python3 Dev/Promo/make_25_corner_pin_project.py --ui-test  # populate + short UI captures
"""

import json
import os
import re
import shutil
import subprocess
import sys
import time

from PIL import Image, ImageDraw

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import make_23_effects_project as m  # noqa: E402  (pure helpers: txt, panel_png, uline_png, make_isolated_config)
h = m.h

PROJECT_NAME = "Promo_25_Corner_Pin"
h.PROJECT_NAME = PROJECT_NAME
h.OUT_DIR = os.path.join(os.path.expanduser("~"), "Documents", "SparkyEdit", PROJECT_NAME)
h.PROJECT_PATH = os.path.join(h.OUT_DIR, f"{PROJECT_NAME}.sparky")
h.ASSET_DIR = os.path.join(h.OUT_DIR, "media")
h.PREVIEW_DIR = os.path.join(h.OUT_DIR, "preview")
h.UI_OUT = os.path.join(h.CAPTURES_DIR, f"{PROJECT_NAME}_UI_60fps.mp4")
h.VID_OUT = os.path.join(h.CAPTURES_DIR, f"{PROJECT_NAME}_VideoOnly_60fps.mp4")
h.CFG_HOME = "/tmp/sparky_promo25_cfg"
OUT_DIR, PROJECT_PATH, ASSET_DIR, PREVIEW_DIR = h.OUT_DIR, h.PROJECT_PATH, h.ASSET_DIR, h.PREVIEW_DIR
W, H = h.W, h.H
h.TRACK_COUNT = 22

SOURCE_VIDEO = "/home/muhammad/Desktop/SampleVideos/cars.mp4"
VIDEO_PATH = os.path.join(ASSET_DIR, "cars.mp4")

ACT_DURS = [6.25, 6.25, 6.25, 6.25]
STARTS = [sum(ACT_DURS[:i]) for i in range(len(ACT_DURS))]
TOTAL = sum(ACT_DURS)
SRC_OFF = [0.0, 3.0, 5.0, 1.0]

CY, AM, MG, GR = m.CY, m.AM, m.MG, m.GR
ACT_COL = [CY, AM, MG, GR]
TITLE, BODY = m.TITLE, m.BODY

ACTS = {
    1: ("CORNER PIN", "Four pin points on every flat clip", CY, 10),
    2: ("PIN TO A SCREEN", "Keyed pins lock footage into a perspective", AM, 15),
    3: ("REAL PERSPECTIVE", "Swing and flip a clip with four keyed corners", MG, 11),
    4: ("3D CORNER PIN", "Eight pin points bend any 3D object", GR, 2),
}
NAMES = {
    1: [("PIN TOP LEFT", 0.9, 1.6), ("PIN TOP RIGHT", 1.9, 1.6), ("PIN BOTTOM", 3.1, 2.4)],
    2: [("FULL FRAME", 0.5, 1.6), ("PINNED TO SCREEN", 2.6, 3.3)],
    3: [("DOOR SWING", 0.7, 2.4), ("FLIP", 3.5, 2.4)],
    4: [("TAPER", 0.7, 1.6), ("TWIST", 2.3, 1.8), ("LEAN", 4.0, 1.9)],
}

# the screen quad of Act 2 (frame pixels): top left, top right, bottom right, bottom left
QUAD = [(560, 160), (1360, 230), (1360, 620), (560, 690)]
DEF = [(0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0)]
PINS2D = ["pinTL", "pinTR", "pinBR", "pinBL"]
PINS3D = ["pinFTL", "pinFTR", "pinFBR", "pinFBL", "pinBTL", "pinBTR", "pinBBR", "pinBBL"]


def screen_png(path):
    """A full-frame PNG: a dark monitor with a transparent perspective hole where the pinned footage shows through."""
    im = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    d = ImageDraw.Draw(im)
    cx = sum(x for x, _ in QUAD) / 4.0

    def grow(k):
        out = []
        for i, (x, y) in enumerate(QUAD):
            sx = -1 if i in (0, 3) else 1
            sy = -1 if i in (0, 1) else 1
            out.append((x + sx * k, y + sy * k))
        return out

    d.polygon([(cx - 70, 700), (cx + 70, 700), (cx + 170, 800), (cx - 170, 800)], fill=(34, 36, 46, 255))
    d.polygon(grow(46), fill=(22, 24, 32, 255))
    d.polygon(grow(40), outline=(80, 220, 255, 255), fill=(22, 24, 32, 255), width=4)
    d.polygon(QUAD, fill=(0, 0, 0, 0))
    im.save(path)


def pin_keys(var, key, table):
    """Key one pin point: table = [(t, (x, y[, z])), ...] (t is clip-relative)."""
    s = f'{var}.Effect("transform")'
    for t, v in table:
        s += f'.Key("{key}", {t:.2f}, {", ".join(repr(float(x)) for x in v)})'
    return s + ";"


def act_text(n):
    s, d = STARTS[n - 1], ACT_DURS[n - 1]
    title, sub, col, mode = ACTS[n]
    out = [
        m.txt(f"t{n}a", "BEND THE FRAME", 11, s + 0.0, d, 335, 115, 66, (255, 255, 255), TITLE, anim_dur=1.4, mode=mode),
        m.txt(f"t{n}b", title, 12, s + 0.3, d - 0.3, 470, 862, 96 if len(title) < 14 else 84, (255, 255, 255), TITLE, anim_dur=min(1.9, d - 0.5), mode=mode),
        m.txt(f"t{n}c", sub, 13, s + 0.9, d - 0.9, 470, 985, 30, col, BODY, slide=True),
        f'var u{n} = Sparky.Timeline.AddClip(a_uline{n}, 14, {s + 0.6:.3f}, {d - 0.6:.3f}); Flat(u{n}); Fade(u{n}, {d - 0.6:.3f});',
    ]
    for j, (lab, rs, rd) in enumerate(NAMES[n]):
        rd = min(rd, d - rs - 0.05)
        out.append(m.txt(f"nm{n}_{j}", lab, 16 + j, s + rs, rd, 1420, 968, 52, col, TITLE, anim_dur=0.8, mode=mode))
    return out


def build_script(p):
    L = [f'var a_vid = Sparky.Assets.Import("{p["video"]}");', f'var a_screen = Sparky.Assets.Import("{p["screen"]}");']
    for i in range(1, 5):
        L.append(f'var a_panel{i} = Sparky.Assets.Import("{p[f"panel{i}"]}");')
        L.append(f'var a_uline{i} = Sparky.Assets.Import("{p[f"uline{i}"]}");')
    L.append('''
void Flat(ClipHandle c) { c.Effect("transform").Set("mode3d", false); }
void Fade(ClipHandle c, double dur, double fi = 0.4, double fo = 0.4)
{
    c.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", fi, 100.0).Key("opacity", dur - fo, 100.0).Key("opacity", dur, 0.0);
}
''')
    s, d = STARTS, ACT_DURS

    def backdrop(i, dim):
        return (f'var v{i + 1} = Sparky.Timeline.AddClip(a_vid, 1, {s[i]:.3f}, {d[i]:.3f}, {SRC_OFF[i]:.3f}); '
                f'v{i + 1}.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.3, {dim}).Key("opacity", {d[i] - 0.3:.2f}, {dim}).Key("opacity", {d[i]:.2f}, 0.0);')

    for i in range(4):
        if i < 3:
            L.append(backdrop(i, 9.0))
        L.append(f'var pn{i + 1} = Sparky.Timeline.AddClip(a_panel{i + 1}, 8, {s[i]:.3f}, {d[i]:.3f}); Flat(pn{i + 1}); Fade(pn{i + 1}, {d[i]:.3f});')

    # ---- Act 1: pull the four corners one after another
    a, dd = s[0], d[0]
    L.append(f'var c1 = Sparky.Timeline.AddClip(a_vid, 2, {a:.3f}, {dd:.3f}, {SRC_OFF[0] + 1.0:.3f}); Flat(c1);')
    L.append(f'c1.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.4, 100.0).Key("opacity", {dd - 0.4:.2f}, 100.0).Key("opacity", {dd:.2f}, 0.0);')
    tbl = {
        "pinTL": [(0.0, (0.0, 0.0)), (0.9, (0.0, 0.0)), (1.9, (0.20, 0.12)), (5.0, (0.20, 0.12)), (6.0, (0.10, 0.06))],
        "pinTR": [(0.0, (1.0, 0.0)), (1.9, (1.0, 0.0)), (2.9, (0.84, 0.08)), (5.0, (0.84, 0.08)), (6.0, (0.90, 0.06))],
        "pinBR": [(0.0, (1.0, 1.0)), (3.1, (1.0, 1.0)), (4.1, (0.86, 0.70)), (5.0, (0.86, 0.70)), (6.0, (0.90, 0.72))],
        "pinBL": [(0.0, (0.0, 1.0)), (3.5, (0.0, 1.0)), (4.5, (0.16, 0.74)), (5.0, (0.16, 0.74)), (6.0, (0.10, 0.72))],
    }
    for k in PINS2D:
        L.append(pin_keys("c1", k, tbl[k]))
    L.append('Log("A1_ID " + c1.Id);')

    # ---- Act 2: footage flies from full frame into a perspective screen, a monitor frame sits above it
    a, dd = s[1], d[1]
    L.append(f'var c2 = Sparky.Timeline.AddClip(a_vid, 3, {a:.3f}, {dd:.3f}, {SRC_OFF[1]:.3f}); Flat(c2);')
    L.append(f'c2.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.4, 100.0).Key("opacity", {dd - 0.4:.2f}, 100.0).Key("opacity", {dd:.2f}, 0.0);')
    for i, k in enumerate(PINS2D):
        qx, qy = QUAD[i][0] / W, QUAD[i][1] / H
        L.append(pin_keys("c2", k, [(0.0, DEF[i]), (0.9, DEF[i]), (2.6, (qx, qy)), (dd, (qx, qy))]))
    L.append(f'var scr = Sparky.Timeline.AddClip(a_screen, 5, {a + 2.2:.3f}, {dd - 2.2:.3f}); Flat(scr);'
             f'scr.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.5, 100.0).Key("opacity", {dd - 2.2 - 0.4:.2f}, 100.0).Key("opacity", {dd - 2.2:.2f}, 0.0);')
    L.append('Log("A2_ID " + c2.Id);')

    # ---- Act 3: the clip shrinks to a card, then swings like a door and flips, all with keyed pins
    a, dd = s[2], d[2]
    L.append(f'var c3 = Sparky.Timeline.AddClip(a_vid, 2, {a:.3f}, {dd:.3f}, {SRC_OFF[2]:.3f}); Flat(c3); c3.Effect("transform").Set("scale", 62.0).Set("position", 0.0, -8.0);')
    L.append(f'c3.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.4, 100.0).Key("opacity", {dd - 0.4:.2f}, 100.0).Key("opacity", {dd:.2f}, 0.0);')
    t3 = {
        "pinTL": [(0.0, (0.0, 0.0)), (0.8, (0.0, 0.0)), (1.8, (0.0, 0.0)), (3.0, (0.0, 0.0)), (3.6, (0.0, 0.0)), (4.4, (0.15, -0.10)), (5.2, (0.0, 0.0)), (6.0, (0.0, 0.0))],
        "pinTR": [(0.0, (1.0, 0.0)), (0.8, (1.0, 0.0)), (1.8, (0.70, 0.22)), (3.0, (1.0, 0.0)), (3.6, (1.0, 0.0)), (4.4, (0.85, -0.10)), (5.2, (1.0, 0.0)), (6.0, (1.0, 0.0))],
        "pinBR": [(0.0, (1.0, 1.0)), (0.8, (1.0, 1.0)), (1.8, (0.70, 0.78)), (3.0, (1.0, 1.0)), (3.6, (1.0, 1.0)), (4.4, (0.85, 1.10)), (5.2, (1.0, 1.0)), (6.0, (1.0, 1.0))],
        "pinBL": [(0.0, (0.0, 1.0)), (0.8, (0.0, 1.0)), (1.8, (0.0, 1.0)), (3.0, (0.0, 1.0)), (3.6, (0.0, 1.0)), (4.4, (0.15, 1.10)), (5.2, (0.0, 1.0)), (6.0, (0.0, 1.0))],
    }
    for k in PINS2D:
        L.append(pin_keys("c3", k, t3[k]))
    L.append('Log("A3_ID " + c3.Id);')

    # ---- Act 4: a 3D cube with eight pin points (front + back face) under a sky, light and camera
    a, dd = s[3], d[3]
    L.append(f'var sky4 = Sparky.Timeline.AddShape("Sky", {a:.3f}, {dd:.3f}, 2); sky4.Effect("sky").Set("timeOfDay", 17.4).Set("cloudCoverage", 35.0).Set("stars", 100.0).Set("haze", 20.0);')
    L.append(f'var cam4 = Sparky.Timeline.AddShape("Camera", {a:.3f}, {dd:.3f}, 3); cam4.Effect("transform").Set("position", 0.0, 6.0, 220.0).Set("rotation", 3.0, 0.0, 0.0); cam4.Effect("camera").Set("fov", 50.0);')
    L.append(f'var lt4 = Sparky.Timeline.AddShape("Light", {a:.3f}, {dd:.3f}, 4); lt4.Effect("transform").Set("position", -60.0, 60.0, 150.0); lt4.Effect("light").Set("intensity", 3.2);')
    L.append(f'var cube = Sparky.Timeline.AddShape("Cube", {a:.3f}, {dd:.3f}, 5); cube.Effect("transform").Set("position", 0.0, 6.0, 0.0).Set("scale", 560.0, 560.0, 560.0).Set("uniformScale", 0.0);')
    L.append(f'cube.Effect("transform").Key("rotation", 0.0, 14.0, -20.0, 0.0).Key("rotation", {dd:.2f}, 14.0, 70.0, 0.0);')
    base = [(0.0, 1.0, 1.0)]
    d3 = [(0, 0, 1), (1, 0, 1), (1, 1, 1), (0, 1, 1), (0, 0, 0), (1, 0, 0), (1, 1, 0), (0, 1, 0)]
    taper = [(0.28, 0.28, 1), (0.72, 0.28, 1), (0.72, 0.72, 1), (0.28, 0.72, 1)]
    twist = [(0.20, 0.30, 1), (0.70, 0.18, 1), (0.80, 0.70, 1), (0.30, 0.82, 1)]
    lean = [(0.55, 0.0, 1), (1.55, 0.0, 1), (1.55, 1.0, 1), (0.55, 1.0, 1)]
    for i, k in enumerate(PINS3D):
        z = d3[i]
        if i < 4:
            tb = [(0.0, z), (0.7, z), (1.9, taper[i]), (2.3, taper[i]), (3.6, twist[i]), (4.0, twist[i]), (5.2, lean[i]), (5.7, d3[i]), (dd, d3[i])]
        else:
            tb = [(0.0, z), (dd, z)]
        L.append(pin_keys("cube", k, tb))
    L.append('Log("A4_ID " + cube.Id);')

    for n in range(1, 5):
        L.extend(act_text(n))
    L.append('Log("DONE");')
    return "\n".join(L)


def write_empty_shell():
    os.makedirs(OUT_DIR, exist_ok=True)
    tracks = [{"Id": i + 1, "Index": i, "Name": f"T{i + 1}", "Kind": "Video", "Muted": False, "Solo": False, "Locked": False, "Visible": True,
               "SyncLocked": False, "Height": 44.0, "Clips": [], "Transitions": []} for i in range(h.TRACK_COUNT)]
    names = [("Corner pin", "Cyan"), ("Pin to a screen", "Amber"), ("Perspective", "Magenta"), ("3D corner pin", "Green")]
    markers = [{"Id": i + 1, "Start": int(STARTS[i] * 60), "Name": n, "Color": c} for i, (n, c) in enumerate(names)]
    project = {"Format": "sparky", "FormatVersion": 13, "WrittenBy": "make_25_corner_pin_project.py", "SavedAtUtc": "2026-12-16T00:00:00Z",
               "Project": {"Name": PROJECT_NAME, "ActiveTimelineId": 1}, "Assets": [],
               "Timelines": [{"Id": 1, "Name": PROJECT_NAME, "FrameRate": "Fps60", "Width": W, "Height": H, "SampleRate": 48000, "PlayheadPosition": 0,
                              "Zoom": 1.0, "ScrollOffsetX": 0.0, "ScrollOffsetY": 0.0, "Tracks": tracks, "Markers": markers}],
               "OpenTimelineIds": [1], "NextId": 400}
    with open(PROJECT_PATH, "w", encoding="utf-8") as f:
        json.dump(project, f, indent=2)


def capture_ui(ids, out_path, fps=60, scale_seconds=None):
    """Each shot selects the clip that carries the pins, so Effect Controls shows its Corner Pin rows and keys as the playhead moves."""
    parts = []
    S = STARTS
    segs = [(S[0], S[1], "A1_ID"), (S[1], S[2], "A2_ID"), (S[2], S[3], "A3_ID"), (S[3], TOTAL, "A4_ID")]
    for i, (s, e, key) in enumerate(segs):
        if scale_seconds:
            e = min(e, s + scale_seconds)
        proc = h.launch_app()
        try:
            h.mcp_call("export", {"action": "timeline_view", "start": 0.0, "end": TOTAL, "fit_tracks": True}, timeout=30)
            part = os.path.join(PREVIEW_DIR, f"ui_part{i}.mp4")
            args = {"action": "ui_video", "fps": fps, "start": s, "end": e, "panel": "effect_controls", "out_path": part, "collapse_sections": "opacity"}
            if ids.get(key) is not None:
                args["select_clip_id"] = ids[key]
            res = h.mcp_call("export", args, timeout=600)
            print(f"UI part {i} ({s:.2f}-{e:.2f}s):", h.tool_text(res)[:200].replace("\n", " "), flush=True)
            if h.is_error(res):
                raise RuntimeError("UI video export failed")
            parts.append(part)
        finally:
            h.stop_app(proc)
    listing = os.path.join(PREVIEW_DIR, "ui_parts.txt")
    with open(listing, "w") as f:
        for part in parts:
            f.write(f"file '{part}'\n")
    subprocess.run(["ffmpeg", "-y", "-loglevel", "error", "-f", "concat", "-safe", "0", "-i", listing, "-c:v", "libx264", "-preset", "fast", "-crf", "16",
                    "-pix_fmt", "yuv420p", "-r", str(fps), out_path], check=True)


def main():
    preview = "--preview" in sys.argv
    ui_test = "--ui-test" in sys.argv
    for dd in (h.CAPTURES_DIR, ASSET_DIR, PREVIEW_DIR):
        os.makedirs(dd, exist_ok=True)
    if not os.path.isfile(VIDEO_PATH):
        shutil.copy2(SOURCE_VIDEO, VIDEO_PATH)

    p = {"video": VIDEO_PATH, "screen": os.path.join(ASSET_DIR, "screen.png")}
    screen_png(p["screen"])
    for i, col in enumerate(ACT_COL, start=1):
        p[f"panel{i}"] = os.path.join(ASSET_DIR, f"panel{i}.png")
        p[f"uline{i}"] = os.path.join(ASSET_DIR, f"uline{i}.png")
        m.panel_png(p[f"panel{i}"], col)
        m.uline_png(p[f"uline{i}"], col)
    m.make_isolated_config()
    write_empty_shell()

    proc = h.launch_app()
    ids = {}
    try:
        print(f"=== Populating {PROJECT_NAME} ===", flush=True)
        code = build_script(p)
        with open(os.path.join(OUT_DIR, "populate.cs.txt"), "w", encoding="utf-8") as f:
            f.write(code)
        res = h.mcp_call("script", {"code": code}, timeout=900)
        out = h.tool_text(res) or json.dumps(res, indent=2)
        print(out, flush=True)
        if h.is_error(res):
            raise RuntimeError("Populate script failed")
        ids = {k: int(v) for k, v in re.findall(r"(A\d_ID) (\d+)", out)}
        print("Save:", h.tool_text(h.mcp_call("export", {"action": "save"}, timeout=30)), flush=True)
        time.sleep(1.5)

        if preview:
            h.mcp_call("export", {"action": "timeline_view", "start": 0.0, "end": TOTAL, "fit_tracks": True}, timeout=30)
            tiles = []
            for t in (1.5, 3.0, 5.0, 7.4, 9.5, 11.5, 13.5, 15.5, 17.5, 20.0, 21.8, 23.6):
                r = h.mcp_call("preview", {"kind": "timeline", "time": t, "max_width": 800}, timeout=120)
                path = os.path.join(PREVIEW_DIR, f"frame_{int(t * 10):03d}.png")
                if h.frame_from(r, path):
                    tiles.append(path)
            if tiles:
                h.make_sheet(tiles, os.path.join(PREVIEW_DIR, "preview_sheet.png"))
            return
    finally:
        h.stop_app(proc)

    if ui_test:
        capture_ui(ids, os.path.join(PREVIEW_DIR, "ui_test.mp4"), fps=10, scale_seconds=1.0)
        subprocess.run(["ffmpeg", "-y", "-loglevel", "error", "-i", os.path.join(PREVIEW_DIR, "ui_test.mp4"), "-vf",
                        "select=eq(n\\,5)+eq(n\\,15)+eq(n\\,25)+eq(n\\,35),scale=1280:-1,tile=1x4", "-frames:v", "1", os.path.join(PREVIEW_DIR, "ui_test.png")], check=False)
        print("UI test sheet:", os.path.join(PREVIEW_DIR, "ui_test.png"), flush=True)
        return

    print("=== Rendering 60fps video export ===", flush=True)
    proc = h.launch_app()
    try:
        name = f"{PROJECT_NAME}_VideoOnly_60fps.mp4"
        src = os.path.expanduser(f"~/Documents/SparkyEdit/MCP Exports/{name}")
        if os.path.isfile(src):
            os.remove(src)
        print(h.tool_text(h.mcp_call("export", {"action": "start", "filename": name, "start": 0.0, "end": round(TOTAL, 3), "codec": "h264", "quality": "high", "include_audio": False}, timeout=30)), flush=True)
        deadline = time.monotonic() + 300.0
        while time.monotonic() < deadline:
            time.sleep(1.0)
            st, _ = json.JSONDecoder().raw_decode(h.tool_text(h.mcp_call("state", {}, timeout=15)))
            if not st.get("exportRunning", True) and os.path.isfile(src) and os.path.getsize(src) > 0:
                break
        else:
            raise RuntimeError("Video export timed out after 300s")
        shutil.copy2(src, h.VID_OUT)
    finally:
        h.stop_app(proc)

    print("=== Rendering 60fps UI video ===", flush=True)
    capture_ui(ids, h.UI_OUT)
    print("Saved:", h.UI_OUT, "and", h.VID_OUT, flush=True)
    h.contact_sheet(h.VID_OUT, os.path.join(h.CAPTURES_DIR, "promo_25_video_only_60fps_sheet.png"), dur=TOTAL)
    h.contact_sheet(h.UI_OUT, os.path.join(h.CAPTURES_DIR, "promo_25_ui_60fps_sheet.png"), dur=TOTAL)


if __name__ == "__main__":
    main()
