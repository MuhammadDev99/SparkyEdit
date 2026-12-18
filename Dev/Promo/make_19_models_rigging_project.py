#!/usr/bin/env python3
"""Generate and render the nineteenth 60 fps promo showcase: 3D Models, Materials, Rigging (bone posing) and ray-traced lighting.

The model is "Droid_06 - Rigged" by Ben_L (Sketchfab, CC Attribution), downloaded with the editor's own Sketchfab tool
(Dev/Promo/sketchfab_get.py). The credit is shown on screen in the last act.
- Act 1  SKETCHFAB > TIMELINE - the downloaded model dropped on the timeline, slow turn
- Act 2  MATERIALS            - the same model in five looks (own textures, chrome, matte clay, glass, neon emissive)
- Act 3  RIGGING / POSE       - Pose keyframes on named bones (Effect Controls shows the Pose rows)
- Act 4  RAY-TRACED LIGHT     - a shadow-casting light sweeping across the model under a procedural sky, plus the credit

All text is real editor text clips: slow letter reveals, Noto Sans Bold for body copy, Bebas Neue for titles, outline + shadow,
a dark panel behind each block, a drawing underline and a gentle master bloom.

Usage:
    python3 Dev/Promo/make_19_models_rigging_project.py            # full run
    python3 Dev/Promo/make_19_models_rigging_project.py --preview  # populate + contact sheet, then stop
    python3 Dev/Promo/make_19_models_rigging_project.py --ui-test  # populate + short UI captures of each act
"""

import json
import os
import re
import shutil
import subprocess
import sys
import textwrap
import time

from PIL import Image, ImageDraw

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import make_17_voice_studio_project as h  # noqa: E402  (reuse the app launch / MCP / capture helpers)

PROJECT_NAME = "Promo_19_Models_Rigging"
h.PROJECT_NAME = PROJECT_NAME
h.OUT_DIR = os.path.join(os.path.expanduser("~"), "Documents", "SparkyEdit", PROJECT_NAME)
h.PROJECT_PATH = os.path.join(h.OUT_DIR, f"{PROJECT_NAME}.sparky")
h.ASSET_DIR = os.path.join(h.OUT_DIR, "media")
h.PREVIEW_DIR = os.path.join(h.OUT_DIR, "preview")
h.UI_OUT = os.path.join(h.CAPTURES_DIR, f"{PROJECT_NAME}_UI_60fps.mp4")
h.VID_OUT = os.path.join(h.CAPTURES_DIR, f"{PROJECT_NAME}_VideoOnly_60fps.mp4")
h.CFG_HOME = "/tmp/sparky_promo19_cfg"
OUT_DIR, PROJECT_PATH, ASSET_DIR, PREVIEW_DIR = h.OUT_DIR, h.PROJECT_PATH, h.ASSET_DIR, h.PREVIEW_DIR
W, H = h.W, h.H
h.TRACK_COUNT = 18

DROID_ZIP = os.path.expanduser("~/Documents/SparkyEdit/Sketchfab Models/Droid_06 - Rigged [d9da5e8a].zip")
CREDIT = '"Droid_06 - Rigged" by Ben_L  -  CC Attribution  -  sketchfab.com/3d-models/droid-06-rigged-d9da5e8a491a417a88b0571aaa18b20e'

ACT_DURS = [2.5, 3.0, 2.5, 2.0]
STARTS = [sum(ACT_DURS[:i]) for i in range(4)]
TOTAL = sum(ACT_DURS)

# Tuning knobs (model units are not metres: adjust after --preview)
DROID_POS = (24.0, -6.0, 0.0)      # transform position in mode3d
DROID_SCALE = 150.0
DROID_ROT_Y = (-30.0, 30.0)        # slow turn across an act

CY, AM, MG, GR = (80, 220, 255), (255, 190, 40), (255, 90, 200), (120, 255, 150)

# Material assets written into the project file (ids 150..153); the model's own textures are used for the first look
MATERIALS = [
    (150, "Chrome", dict(BaseColor=0xFFE8EAF0, Metallic=1.0, Roughness=0.12)),
    (151, "Matte Clay", dict(BaseColor=0xFFC96A4A, Metallic=0.0, Roughness=0.9)),
    (152, "Glass", dict(BaseColor=0xFF9FD8FF, Metallic=0.0, Roughness=0.05, Opacity=0.35)),
    (153, "Neon", dict(BaseColor=0xFF101018, Metallic=0.2, Roughness=0.35, EmissiveColor=0xFF22D3EE, EmissiveStrength=4.0)),
]
LOOKS = [("ORIGINAL TEXTURES", None, CY), ("CHROME", 150, AM), ("MATTE CLAY", 151, MG), ("GLASS", 152, GR), ("NEON EMISSIVE", 153, CY)]

# Pose keys on named bones (degrees, bone's own rest axes): bone, [(time_in_act, (x, y, z)), ...]. Tune with preview_pose.
POSE = [
    ("Upperarm_R_38", [(0.0, (0, 0, 0)), (0.7, (0, 0, -75)), (1.2, (0, 0, -55)), (1.7, (0, 0, -75)), (2.5, (0, 0, 0))]),
    ("LowerArm_R_37", [(0.0, (0, 0, 0)), (0.7, (0, 0, 0)), (1.0, (0, 0, 35)), (1.4, (0, 0, -35)), (1.8, (0, 0, 35)), (2.5, (0, 0, 0))]),
    ("Head_24", [(0.0, (0, 0, 0)), (0.9, (0, 35, 0)), (1.8, (0, -35, 0)), (2.5, (0, 0, 0))]),
    ("Torso_41", [(0.0, (0, 0, 0)), (1.2, (0, 18, 0)), (2.5, (0, 0, 0))]),
    ("Upperarm_L_20", [(0.0, (0, 0, 0)), (1.0, (0, 0, 60)), (2.5, (0, 0, 0))]),
]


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
                         h._split("Horizontal", 0.40, h._tabs(["effect_controls", "materials", "assets"], "effect_controls"), h._tabs(["viewer", "scene_viewer"], "viewer")),
                         h._tabs(["timeline"], "timeline")),
        "Floating": [], "Closed": {},
    }
    settings["ActiveWorkspace"] = "Editing"
    settings["WorkspaceLayoutJson"] = json.dumps(layout)
    settings["ShowStartupWindow"] = False
    with open(os.path.join(cfg_dir, "settings.json"), "w", encoding="utf-8") as f:
        json.dump(settings, f, indent=2)


# ---------------------------------------------------------------------------------------------- overlay art
def bg_png(path):
    im = Image.new("RGB", (W, H))
    px = im.load()
    for y in range(H):
        t = y / H
        c = (int(10 + 14 * (1 - t)), int(14 + 20 * (1 - t)), int(30 + 40 * (1 - t)))
        for x in range(W):
            px[x, y] = c
    im.save(path)


def panel_png(path, boxes):
    """Dark rounded panels behind the text blocks (plain shapes, no text). boxes: list of (x0, y0, x1, y1, colour)."""
    im = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    d = ImageDraw.Draw(im)
    for x0, y0, x1, y1, col in boxes:
        d.rounded_rectangle([x0, y0, x1, y1], radius=22, fill=(8, 14, 24, 215), outline=col + (255,), width=3)
    im.save(path)


def uline_png(path, col):
    # Full-frame transparent PNG (the editor fits images to the frame, so a small bar image gets stretched past the panel).
    # The bar sits inside the lower panel (x 30..910, y 700..1000), centred on x=470.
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
    1: ("SKETCHFAB TO TIMELINE", "Search, download and drop a 3D model", CY, 10),
    2: ("PBR MATERIALS", "Swap the look without touching the model", AM, 15),
    3: ("BONE POSING", "50 bones, keyed by name in Effect Controls", MG, 11),
    4: ("RAY-TRACED LIGHT", "A shadow-casting light sweeps the model", GR, 2),
}


def act_text(n):
    s, d = STARTS[n - 1], ACT_DURS[n - 1]
    title, sub, col, mode = ACTS[n]
    out = []
    out.append(txt(f"t{n}a", "3D MODELS", 6, s + 0.0, d, 470, 120, 80, (255, 255, 255), TITLE, anim_dur=1.4, mode=mode))
    out.append(txt(f"t{n}b", title, 7, s + 0.3, d - 0.3, 470, 800, 100, (255, 255, 255), TITLE, anim_dur=1.9, mode=mode))
    out.append(txt(f"t{n}c", sub, 8, s + 0.9, d - 0.9, 470, 930, 30, col, BODY, slide=True))
    out.append(f'var u{n} = Sparky.Timeline.AddClip(a_uline{n}, 9, {s + 0.6:.3f}, {d - 0.6:.3f}); Flat(u{n}); Fade(u{n}, {d - 0.6:.3f});')
    return out


def build_script(p):
    L = [f'var a_droid = Sparky.Assets.Import(@"{DROID_ZIP}");',
         f'var a_bg = Sparky.Assets.Import("{p["bg"]}"); var a_panel = Sparky.Assets.Import("{p["panel"]}");']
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
    # 2D backdrop + panel for acts 1-3 (act 4 has the procedural sky)
    L.append(f'var pn = Sparky.Timeline.AddClip(a_panel, 1, 0.0, {TOTAL:.3f}); Flat(pn); Fade(pn, {TOTAL:.3f});')

    def droid(var, track, start, dur, material=None, rot=DROID_ROT_Y):
        t = [f'var {var} = Sparky.Timeline.AddClip(a_droid, {track}, {start:.3f}, {dur:.3f});',
             f'{var}.Effect("transform").Set("position", {DROID_POS[0]}, {DROID_POS[1]}, {DROID_POS[2]}).Set("scale", {DROID_SCALE}, {DROID_SCALE}, {DROID_SCALE});',
             f'{var}.Effect("transform").Key("rotation", 0.0, 0.0, {rot[0]}, 0.0).Key("rotation", {dur:.3f}, 0.0, {rot[1]}, 0.0);']
        if material is not None:
            t.append(f'{var}.Effect("material").Set("materialAsset", {material});')
        return " ".join(t)

    # Shared 3D environment for the whole video (sky only in act 4)
    L.append(f'var cam = Sparky.Timeline.AddShape("Camera", 0.0, {TOTAL:.3f}, 3); cam.Effect("transform").Set("position", 0.0, 0.0, 0.0).Set("rotation", 0.0, 0.0, 0.0);')
    L.append(f'var key0 = Sparky.Timeline.AddShape("Light", 0.0, {s[3]:.3f}, 4); key0.Effect("transform").Set("position", -20.0, -20.0, 30.0);'
             f' key0.Effect("light").Set("intensity", 150.0).Set("range", 40.0).Set("castShadows", 1.0);')

    # Dusk sky for acts 1-3 so the model is lit (act 4 has its own brighter sky)
    L.append(f'var sky0 = Sparky.Timeline.AddShape("Sky", 0.0, {s[3]:.3f}, 2); sky0.Effect("sky").Set("timeOfDay", 18.6).Set("cloudCoverage", 25.0).Set("stars", 100.0).Set("haze", 20.0).Set("lightScene", 1.0).Set("lightIntensity", 90.0);')

    # ACT 1: Sketchfab -> timeline
    L.append(droid("d1", 10, s[0], d[0]))
    L.append('Log("A1_ID " + d1.Id);')
    L.extend(act_text(1))
    L.append(f'var cr = Sparky.Timeline.AddText("Model from Sketchfab  -  credit shown at the end", {s[0] + 0.5:.3f}, {d[0] - 0.5:.3f}, 12, size: 30, color: "#FFFFFF", bold: true, align: "Center", font: "{BODY}", outlineWidth: 4, outlineColor: "#000000", shadow: true);'
             f' cr.Effect("transform").Set("mode3d", false).Set("position", {pct_x(470):.2f}, {pct_y(250):.2f}); Fade(cr, {d[0] - 0.5:.3f});')

    # ACT 2: five looks of the same model, 0.6 s each
    seg = d[1] / len(LOOKS)
    for i, (name, mat, col) in enumerate(LOOKS):
        L.append(droid(f"m{i}", 10 + i, s[1] + i * seg, seg, material=mat))
        L.append(txt(f"lk{i}", name, 13, s[1] + i * seg + 0.05, seg - 0.05, 470, 215, 72, col, TITLE, anim_dur=min(0.5, seg - 0.1), mode=15))
    L.append('Log("A2_ID " + m1.Id);')
    L.extend(act_text(2))

    # ACT 3: pose keyframes on named bones
    L.append(droid("p3", 10, s[2], d[2], rot=(-15.0, 15.0)))
    L.append('var pose3 = p3.Pose();')
    for bone, keys in POSE:
        for tt, (x, y, z) in keys:
            L.append(f'pose3.Key("{bone}", {tt:.2f}, {x}, {y}, {z});')
    L.append('Log("A3_ID " + p3.Id);')
    L.extend(act_text(3))

    # ACT 4: sky + sweeping shadow-casting light, then the credit
    L.append(f'var sky = Sparky.Timeline.AddShape("Sky", {s[3]:.3f}, {d[3]:.3f}, 2); sky.Effect("sky").Set("timeOfDay", 17.4).Set("cloudCoverage", 40.0).Set("stars", 100.0).Set("haze", 25.0).Set("lightScene", 1.0).Set("lightIntensity", 90.0);')
    L.append(f'var sweep = Sparky.Timeline.AddShape("Light", {s[3]:.3f}, {d[3]:.3f}, 5); sweep.Effect("light").Set("intensity", 260.0).Set("range", 40.0).Set("castShadows", 1.0);'
             f' sweep.Effect("transform").Key("position", 0.0, -40.0, -10.0, 20.0).Key("position", {d[3]:.3f}, 70.0, -10.0, 20.0);')
    L.append(droid("d4", 10, s[3], d[3], rot=(-35.0, 25.0)))
    L.append('Log("A4_ID " + sweep.Id);')
    L.extend(act_text(4))
    L.append(f'var cr4 = Sparky.Timeline.AddText({json.dumps(CREDIT)}, {s[3] + 0.6:.3f}, {d[3] - 0.6:.3f}, 12, size: 26, color: "#FFFFFF", bold: true, align: "Center", font: "{BODY}", outlineWidth: 4, outlineColor: "#000000", shadow: true);'
             f' cr4.Effect("transform").Set("mode3d", false).Set("position", 0.0, {pct_y(1050):.2f}); Fade(cr4, {d[3] - 0.6:.3f});')

    # Master bloom
    L.append(f'var glow = Sparky.Timeline.AddAdjustment(0.0, {TOTAL:.3f}, 17); glow.Effect("deepglow").Set("Threshold", 70.0).Set("Exposure", 26.0).Set("Radius", 60.0).Set("Chromatic", 6.0).Set("Core Weight", 30.0);')
    L.append('Log("DONE");')
    return "\n".join(L)


def write_empty_shell():
    os.makedirs(OUT_DIR, exist_ok=True)
    tracks = [{"Id": i + 1, "Index": i, "Name": f"T{i + 1}", "Kind": "Video", "Muted": False, "Solo": False, "Locked": False, "Visible": True,
               "SyncLocked": False, "Height": 44.0, "Clips": [], "Transitions": []} for i in range(h.TRACK_COUNT)]
    names = [("Sketchfab", "Cyan"), ("Materials", "Amber"), ("Pose", "Magenta"), ("Ray-traced light", "Green")]
    markers = [{"Id": i + 1, "Start": int(STARTS[i] * 60), "Name": n, "Color": c} for i, (n, c) in enumerate(names)]
    assets = [{"Id": mid, "Kind": "Material", "Name": name, "InPool": True, "Material": mat} for mid, name, mat in MATERIALS]
    project = {"Format": "sparky", "FormatVersion": 13, "WrittenBy": "make_19_models_rigging_project.py", "SavedAtUtc": "2026-12-16T00:00:00Z",
               "Project": {"Name": PROJECT_NAME, "ActiveTimelineId": 1}, "Assets": assets,
               "Timelines": [{"Id": 1, "Name": PROJECT_NAME, "FrameRate": "Fps60", "Width": W, "Height": H, "SampleRate": 48000, "PlayheadPosition": 0,
                              "Zoom": 1.0, "ScrollOffsetX": 0.0, "ScrollOffsetY": 0.0, "Tracks": tracks, "Markers": markers}],
               "OpenTimelineIds": [1], "NextId": 200}
    with open(PROJECT_PATH, "w", encoding="utf-8") as f:
        json.dump(project, f, indent=2)


# ---------------------------------------------------------------------------------------------- UI capture
def capture_ui(ids, out_path, fps=60, scale_seconds=None):
    segs = [("assets", "A1_ID", ""), ("materials", "A2_ID", ""), ("effect_controls", "A3_ID", "transform,opacity,material"), ("effect_controls", "A4_ID", "transform,opacity")]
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

    p = {"bg": os.path.join(ASSET_DIR, "bg.png"), "panel": os.path.join(ASSET_DIR, "panel.png")}
    bg_png(p["bg"])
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
            for t in (0.8, 2.2, 3.0, 3.9, 4.8, 6.2, 7.2, 8.6, 9.6):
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
    h.contact_sheet(h.VID_OUT, os.path.join(h.CAPTURES_DIR, "promo_19_video_only_60fps_sheet.png"), dur=TOTAL)
    h.contact_sheet(h.UI_OUT, os.path.join(h.CAPTURES_DIR, "promo_19_ui_60fps_sheet.png"), dur=TOTAL)


if __name__ == "__main__":
    main()
