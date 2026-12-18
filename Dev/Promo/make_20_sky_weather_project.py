#!/usr/bin/env python3
"""Generate and render the twentieth 60 fps promo showcase: Sky and Weather.

One Sky clip runs the whole video; every weather parameter is keyframed, so Effect Controls shows the keys moving.
The subject is "Droid_06 - Rigged" by Ben_L (Sketchfab, CC Attribution), credited on screen in the last act.
- Act 1  TIME OF DAY      - dawn to night: sun, moon and stars follow the clock, then a fast time-lapse into the next day
- Act 2  CLOUDS AND FOG   - cloud coverage, density and speed, and fog rolling in over the 3D scene
- Act 3  RAIN AND SNOW    - rain, then snow, with wind
- Act 4  STORM            - heavy rain, wind and lightning that lights the whole scene

All text is real editor text clips (slow letter reveals, Noto Sans body, Bebas Neue titles, outline + shadow, dark panel, underline).

Usage:
    python3 Dev/Promo/make_20_sky_weather_project.py            # full run
    python3 Dev/Promo/make_20_sky_weather_project.py --preview  # populate + contact sheet, then stop
    python3 Dev/Promo/make_20_sky_weather_project.py --ui-test  # populate + short UI captures of each act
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
import make_17_voice_studio_project as h  # noqa: E402  (reuse the app launch / MCP / capture helpers)

PROJECT_NAME = "Promo_20_Sky_Weather"
h.PROJECT_NAME = PROJECT_NAME
h.OUT_DIR = os.path.join(os.path.expanduser("~"), "Documents", "SparkyEdit", PROJECT_NAME)
h.PROJECT_PATH = os.path.join(h.OUT_DIR, f"{PROJECT_NAME}.sparky")
h.ASSET_DIR = os.path.join(h.OUT_DIR, "media")
h.PREVIEW_DIR = os.path.join(h.OUT_DIR, "preview")
h.UI_OUT = os.path.join(h.CAPTURES_DIR, f"{PROJECT_NAME}_UI_60fps.mp4")
h.VID_OUT = os.path.join(h.CAPTURES_DIR, f"{PROJECT_NAME}_VideoOnly_60fps.mp4")
h.CFG_HOME = "/tmp/sparky_promo20_cfg"
OUT_DIR, PROJECT_PATH, ASSET_DIR, PREVIEW_DIR = h.OUT_DIR, h.PROJECT_PATH, h.ASSET_DIR, h.PREVIEW_DIR
W, H = h.W, h.H
h.TRACK_COUNT = 18

DROID_ZIP = os.path.expanduser("~/Documents/SparkyEdit/Sketchfab Models/Droid_06 - Rigged [d9da5e8a].zip")
CREDIT = '"Droid_06 - Rigged" by Ben_L  -  CC Attribution  -  sketchfab.com/3d-models/droid-06-rigged-d9da5e8a491a417a88b0571aaa18b20e'

ACT_DURS = [2.5, 2.5, 3.0, 2.0]
STARTS = [sum(ACT_DURS[:i]) for i in range(4)]
TOTAL = sum(ACT_DURS)

DROID_POS = (24.0, -6.0, 0.0)
DROID_SCALE = 150.0
DROID_ROT_Y = (-30.0, 30.0)

CY, AM, MG, GR = (80, 220, 255), (255, 190, 40), (255, 90, 200), (120, 255, 150)

# Sky keyframes (absolute seconds on the timeline): param -> [(time, value), ...]
# Time of Day runs past 24 h on purpose: 38 = 14:00 of the next day, so Act 1 ends in a night time-lapse into day.
SKY_KEYS = {
    "timeOfDay": [(0.0, 5.0), (2.5, 18.0), (3.4, 38.0), (5.0, 40.0), (8.0, 42.5), (10.0, 44.8)],
    "cloudCoverage": [(0.0, 12.0), (2.5, 20.0), (3.4, 30.0), (5.0, 90.0), (8.0, 95.0), (8.6, 100.0)],
    "cloudDensity": [(0.0, 50.0), (3.4, 55.0), (5.0, 85.0), (8.6, 100.0)],
    "cloudSpeed": [(0.0, 100.0), (2.5, 100.0), (3.4, 300.0), (5.0, 300.0), (8.6, 450.0)],
    "fogDensity": [(0.0, 0.0), (3.4, 0.0), (4.6, 55.0), (5.4, 20.0), (8.0, 20.0), (9.0, 35.0)],
    "rain": [(0.0, 0.0), (5.0, 0.0), (5.7, 100.0), (6.4, 100.0), (6.7, 0.0), (8.0, 0.0), (8.6, 90.0)],
    "snow": [(0.0, 0.0), (6.4, 0.0), (7.0, 100.0), (7.9, 100.0), (8.3, 0.0)],
    "wind": [(0.0, 0.0), (5.0, 0.0), (5.7, 50.0), (7.0, -40.0), (8.0, -40.0), (8.6, 90.0)],
    "lightning": [(0.0, 0.0), (8.3, 0.0), (8.6, 80.0)],
}


# ---------------------------------------------------------------------------------------------- isolated config
def make_isolated_config():
    src = os.path.expanduser("~/.config/SparkyEdit/settings.json")
    cfg_dir = os.path.join(h.CFG_HOME, "SparkyEdit")
    os.makedirs(cfg_dir, exist_ok=True)
    settings = {}
    if os.path.isfile(src):
        with open(src, encoding="utf-8-sig") as f:
            settings = json.load(f)
    layout = {
        "Name": "Editing",
        "Root": h._split("Vertical", 0.56,
                         h._split("Horizontal", 0.40, h._tabs(["effect_controls", "assets"], "effect_controls"), h._tabs(["viewer", "scene_viewer"], "viewer")),
                         h._tabs(["timeline"], "timeline")),
        "Floating": [], "Closed": {},
    }
    settings["ActiveWorkspace"] = "Editing"
    settings["WorkspaceLayoutJson"] = json.dumps(layout)
    settings["ShowStartupWindow"] = False
    with open(os.path.join(cfg_dir, "settings.json"), "w", encoding="utf-8") as f:
        json.dump(settings, f, indent=2)


# ---------------------------------------------------------------------------------------------- overlay art
def panel_png(path, boxes):
    """Dark rounded panels behind the text blocks (plain shapes, no text)."""
    im = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    d = ImageDraw.Draw(im)
    for x0, y0, x1, y1, col in boxes:
        d.rounded_rectangle([x0, y0, x1, y1], radius=22, fill=(8, 14, 24, 215), outline=col + (255,), width=3)
    im.save(path)


def uline_png(path, col):
    # Full-frame transparent PNG with the bar drawn inside the lower panel (the editor fits images to the frame).
    im = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    ImageDraw.Draw(im).rounded_rectangle([170, 862, 770, 874], radius=6, fill=col + (255,))
    im.save(path)


# ---------------------------------------------------------------------------------------------- populate script
def hexc(c):
    return "#%02X%02X%02X" % tuple(c)


def pct_x(px):
    return (px - W / 2) / W * 100.0


def pct_y(py):
    return (py - H / 2) / H * 100.0


def txt(var, text, track, start, dur, x, y, size, color, font, anim_dur=1.6, mode=10, slide=False, bold=True):
    """Real text clip centred on pixel (x, y); slow per-letter reveal (or a slow eased slide), heavy outline + shadow."""
    t = text.replace("\\", "\\\\").replace('"', '\\"').replace("\n", "\\n")
    anim_dur = max(0.2, min(anim_dur, dur - 0.1))
    px, py = pct_x(x), pct_y(y)
    code = (f'var {var} = Sparky.Timeline.AddText("{t}", {start:.3f}, {dur:.3f}, {track}, size: {size}, color: "{hexc(color)}", bold: {str(bold).lower()}, '
            f'align: "Center", font: "{font}", outlineWidth: 5, outlineColor: "#000000", shadow: true); '
            f'{var}.Effect("transform").Set("mode3d", false).Set("position", {px:.2f}, {py:.2f}); Fade({var}, {dur:.3f});')
    if slide:
        code += f' {var}.Effect("transform").Animate("position", 0, new[] {{ {px - 2.0:.2f}, {py:.2f} }}, 0.9, new[] {{ {px:.2f}, {py:.2f} }}, "outCubic");'
    else:
        code += (f' {var}.Effect("text").Set("letterMode", {mode}).Set("letterOrder", 0).Set("letterOverlap", 60.0)'
                 f'.Key("letterProgress", 0.0, 0.0).Key("letterProgress", {anim_dur:.2f}, 100.0);')
    return code


TITLE, BODY = "Bebas Neue", "Noto Sans"
ACTS = {
    1: ("TIME OF DAY", "Sun, moon and stars follow the clock", CY, 10),
    2: ("CLOUDS AND FOG", "Coverage, density and fog roll in", AM, 15),
    3: ("RAIN AND SNOW", "Precipitation and wind, all keyframed", MG, 11),
    4: ("LIGHTNING STORM", "Every flash lights the whole scene", GR, 2),
}


def act_text(n):
    s, d = STARTS[n - 1], ACT_DURS[n - 1]
    title, sub, col, mode = ACTS[n]
    out = []
    out.append(txt(f"t{n}a", "SKY AND WEATHER", 6, s + 0.0, d, 470, 120, 80, (255, 255, 255), TITLE, anim_dur=1.4, mode=mode))
    out.append(txt(f"t{n}b", title, 7, s + 0.3, d - 0.3, 470, 800, 100, (255, 255, 255), TITLE, anim_dur=min(1.9, d - 0.5), mode=mode))
    out.append(txt(f"t{n}c", sub, 8, s + 0.9, d - 0.9, 470, 930, 30, col, BODY, slide=True))
    out.append(f'var u{n} = Sparky.Timeline.AddClip(a_uline{n}, 9, {s + 0.6:.3f}, {d - 0.6:.3f}); Flat(u{n}); Fade(u{n}, {d - 0.6:.3f});')
    return out


def sky_keys_code(var):
    parts = []
    for param, keys in SKY_KEYS.items():
        chain = "".join(f'.Key("{param}", {t:.2f}, {v:.2f})' for t, v in keys)
        parts.append(f'{var}.Effect("sky"){chain};')
    return " ".join(parts)


def build_script(p):
    L = [f'var a_droid = Sparky.Assets.Import(@"{DROID_ZIP}");',
         f'var a_panel = Sparky.Assets.Import("{p["panel"]}");']
    for i in range(1, 5):
        L.append(f'var a_uline{i} = Sparky.Assets.Import("{p[f"uline{i}"]}");')
    L.append('''
void Flat(ClipHandle c) { c.Effect("transform").Set("mode3d", false); }
void Fade(ClipHandle c, double dur, double fi = 0.4, double fo = 0.4)
{
    c.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", fi, 100.0).Key("opacity", dur - fo, 100.0).Key("opacity", dur, 0.0);
}
''')
    s, d = STARTS, ACT_DURS
    L.append(f'var pn = Sparky.Timeline.AddClip(a_panel, 1, 0.0, {TOTAL:.3f}); Flat(pn); Fade(pn, {TOTAL:.3f});')

    # One Sky clip for the whole video; all weather is keyframed on it
    L.append(f'var sky = Sparky.Timeline.AddShape("Sky", 0.0, {TOTAL:.3f}, 2);')
    L.append('sky.Effect("sky").Set("stars", 100.0).Set("moon", 1.0).Set("moonPhase", 55.0).Set("haze", 20.0).Set("lightScene", 1.0).Set("lightIntensity", 120.0);')
    L.append(sky_keys_code("sky"))
    L.append('Log("A1_ID " + sky.Id);')

    # Camera, a gentle fill light, and the droid as the subject
    L.append(f'var cam = Sparky.Timeline.AddShape("Camera", 0.0, {TOTAL:.3f}, 3); cam.Effect("transform").Set("position", 0.0, 0.0, 0.0).Set("rotation", 0.0, 0.0, 0.0);')
    L.append(f'var key0 = Sparky.Timeline.AddShape("Light", 0.0, {TOTAL:.3f}, 4); key0.Effect("transform").Set("position", -20.0, -20.0, 30.0);'
             f' key0.Effect("light").Set("intensity", 110.0).Set("range", 40.0).Set("castShadows", 1.0);')
    L.append(f'var d1 = Sparky.Timeline.AddClip(a_droid, 10, 0.0, {TOTAL:.3f});'
             f' d1.Effect("transform").Set("position", {DROID_POS[0]}, {DROID_POS[1]}, {DROID_POS[2]}).Set("scale", {DROID_SCALE}, {DROID_SCALE}, {DROID_SCALE});'
             f' d1.Effect("transform").Key("rotation", 0.0, 0.0, {DROID_ROT_Y[0]}, 0.0).Key("rotation", {TOTAL:.3f}, 0.0, {DROID_ROT_Y[1]}, 0.0);')

    for n in range(1, 5):
        L.extend(act_text(n))

    L.append(f'var cr = Sparky.Timeline.AddText({json.dumps(CREDIT)}, {s[3] + 0.6:.3f}, {d[3] - 0.6:.3f}, 12, size: 26, color: "#FFFFFF", bold: true, align: "Center", font: "{BODY}", outlineWidth: 4, outlineColor: "#000000", shadow: true);'
             f' cr.Effect("transform").Set("mode3d", false).Set("position", 0.0, {pct_y(1050):.2f}); Fade(cr, {d[3] - 0.6:.3f});')

    L.append(f'var glow = Sparky.Timeline.AddAdjustment(0.0, {TOTAL:.3f}, 17); glow.Effect("deepglow").Set("Threshold", 70.0).Set("Exposure", 26.0).Set("Radius", 60.0).Set("Chromatic", 6.0).Set("Core Weight", 30.0);')
    L.append('Log("DONE");')
    return "\n".join(L)


def write_empty_shell():
    os.makedirs(OUT_DIR, exist_ok=True)
    tracks = [{"Id": i + 1, "Index": i, "Name": f"T{i + 1}", "Kind": "Video", "Muted": False, "Solo": False, "Locked": False, "Visible": True,
               "SyncLocked": False, "Height": 44.0, "Clips": [], "Transitions": []} for i in range(h.TRACK_COUNT)]
    names = [("Time of day", "Cyan"), ("Clouds and fog", "Amber"), ("Rain and snow", "Magenta"), ("Lightning storm", "Green")]
    markers = [{"Id": i + 1, "Start": int(STARTS[i] * 60), "Name": n, "Color": c} for i, (n, c) in enumerate(names)]
    project = {"Format": "sparky", "FormatVersion": 13, "WrittenBy": "make_20_sky_weather_project.py", "SavedAtUtc": "2026-12-16T00:00:00Z",
               "Project": {"Name": PROJECT_NAME, "ActiveTimelineId": 1}, "Assets": [],
               "Timelines": [{"Id": 1, "Name": PROJECT_NAME, "FrameRate": "Fps60", "Width": W, "Height": H, "SampleRate": 48000, "PlayheadPosition": 0,
                              "Zoom": 1.0, "ScrollOffsetX": 0.0, "ScrollOffsetY": 0.0, "Tracks": tracks, "Markers": markers}],
               "OpenTimelineIds": [1], "NextId": 200}
    with open(PROJECT_PATH, "w", encoding="utf-8") as f:
        json.dump(project, f, indent=2)


# ---------------------------------------------------------------------------------------------- UI capture
def capture_ui(ids, out_path, fps=60, scale_seconds=None):
    # The Sky clip is selected for every act, so Effect Controls shows its weather keyframes moving; Transform and Opacity are collapsed.
    segs = [("effect_controls", "A1_ID", "transform,opacity")] * 4
    parts = []
    for i, (panel, key, collapse) in enumerate(segs):
        s, e = STARTS[i], STARTS[i] + ACT_DURS[i]
        if scale_seconds:
            e = min(e, s + scale_seconds)
        proc = h.launch_app()
        try:
            h.mcp_call("export", {"action": "timeline_view", "start": 0.0, "end": TOTAL, "fit_tracks": True}, timeout=30)
            part = os.path.join(PREVIEW_DIR, f"ui_part{i}.mp4")
            args = {"action": "ui_video", "fps": fps, "start": s, "end": e, "panel": panel, "out_path": part}
            if ids.get(key) is not None:
                args["select_clip_id"] = ids[key]
            if collapse:
                args["collapse_sections"] = collapse
            res = h.mcp_call("export", args, timeout=600)
            print(f"UI part {i} ({s:.2f}-{e:.2f}s, {panel}):", h.tool_text(res)[:200].replace("\n", " "), flush=True)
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
    if not os.path.isfile(DROID_ZIP):
        sys.exit(f"Missing model: {DROID_ZIP} (run Dev/Promo/sketchfab_get.py d9da5e8a491a417a88b0571aaa18b20e)")
    make_isolated_config()

    p = {"panel": os.path.join(ASSET_DIR, "panel.png")}
    panel_png(p["panel"], [(30, 40, 910, 300, CY), (30, 700, 910, 1000, AM)])
    for i, c in enumerate((CY, AM, MG, GR), start=1):
        p[f"uline{i}"] = os.path.join(ASSET_DIR, f"uline{i}.png")
        uline_png(p[f"uline{i}"], c)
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
            for t in (1.2, 1.7, 2.0, 2.2, 2.35, 2.45, 2.6, 2.8, 3.0):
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
    h.contact_sheet(h.VID_OUT, os.path.join(h.CAPTURES_DIR, "promo_20_video_only_60fps_sheet.png"), dur=TOTAL)
    h.contact_sheet(h.UI_OUT, os.path.join(h.CAPTURES_DIR, "promo_20_ui_60fps_sheet.png"), dur=TOTAL)


if __name__ == "__main__":
    main()
