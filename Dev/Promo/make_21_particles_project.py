#!/usr/bin/env python3
"""Generate and render the twenty-first 60 fps promo showcase: the Particles panel.

Promo 02 showed Assemble / Disintegrate. This one covers the rest of the Particles tab:
- Act 1  LIBRARY        - built-in templates (Fire, Magic, Steam, Sparks) side by side; the Fire Controls sliders (Flame Size, Heat, Wind) are keyframed
- Act 2  EMITTER SHAPES - Ring, Sphere and Cone emitters with Launch: Outward, repeating bursts; Blast Controls keyframed
- Act 3  SPRITES        - a sprite sheet (4x2 pictures, Random mode) used as the particle, falling confetti bursts, wind keyframed
- Act 4  REAL 3D        - fireworks as real 3D particles under a night sky with a camera orbit

The sprite sheet is generated here (Pillow) and wrapped in a user preset written to the throw-away config folder, so nothing in your real install changes.
All text is real editor text clips (slow letter reveals, Noto Sans body, Bebas Neue titles, outline + shadow, dark panel, underline).

Usage:
    python3 Dev/Promo/make_21_particles_project.py            # full run
    python3 Dev/Promo/make_21_particles_project.py --preview  # populate + contact sheet, then stop
    python3 Dev/Promo/make_21_particles_project.py --ui-test  # populate + short UI captures of each act
"""

import json
import math
import os
import re
import shutil
import subprocess
import sys
import time

import numpy as np
from PIL import Image, ImageDraw

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import make_17_voice_studio_project as h  # noqa: E402  (reuse the app launch / MCP / capture helpers)

PROJECT_NAME = "Promo_21_Particles"
h.PROJECT_NAME = PROJECT_NAME
h.OUT_DIR = os.path.join(os.path.expanduser("~"), "Documents", "SparkyEdit", PROJECT_NAME)
h.PROJECT_PATH = os.path.join(h.OUT_DIR, f"{PROJECT_NAME}.sparky")
h.ASSET_DIR = os.path.join(h.OUT_DIR, "media")
h.PREVIEW_DIR = os.path.join(h.OUT_DIR, "preview")
h.UI_OUT = os.path.join(h.CAPTURES_DIR, f"{PROJECT_NAME}_UI_60fps.mp4")
h.VID_OUT = os.path.join(h.CAPTURES_DIR, f"{PROJECT_NAME}_VideoOnly_60fps.mp4")
h.CFG_HOME = "/tmp/sparky_promo21_cfg"
OUT_DIR, PROJECT_PATH, ASSET_DIR, PREVIEW_DIR = h.OUT_DIR, h.PROJECT_PATH, h.ASSET_DIR, h.PREVIEW_DIR
W, H = h.W, h.H
h.TRACK_COUNT = 18

ACT_DURS = [2.5, 2.5, 2.5, 2.5]
STARTS = [sum(ACT_DURS[:i]) for i in range(4)]
TOTAL = sum(ACT_DURS)

CY, AM, MG, GR = (80, 220, 255), (255, 190, 40), (255, 90, 200), (120, 255, 150)
SHEET_NAME = "confetti_4x2.png"
SPRITE_ID = "promo-confetti"


# ---------------------------------------------------------------------------------------------- isolated config + user preset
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
    # a user particle preset that points at the generated sprite sheet (found by id from AddParticle)
    pdir = os.path.join(cfg_dir, "Particles")
    os.makedirs(pdir, exist_ok=True)
    preset = {
        "id": SPRITE_ID, "name": "Promo Confetti", "category": "Custom", "description": "Sprite-sheet confetti (promo 21).",
        "settings": {
            "shape": "Line", "emitX": 0.76, "emitY": 0.04, "emitWidth": 0.5, "launch": "Fixed", "direction": 180, "spread": 38,
            "continuous": False, "burstCount": 45, "burstTime": 0.0, "burstInterval": 0.7, "burstRepeats": 3, "prewarm": 0,
            "lifetime": 2.4, "lifetimeVariation": 0.25, "speed": 0.35, "speedVariation": 0.5, "buoyancy": -0.3, "drag": 0.6,
            "turbulence": 0.05, "wind": 0.0, "sizeStart": 0.05, "sizeEnd": 0.05, "sizeVariation": 0.35, "sizeCurve": "Pop",
            "opacity": 1.0, "fadeIn": 0.05, "fadeOut": 0.25, "colorStart": "#FFFFFF", "colorEnd": "#FFFFFF", "softness": 0, "wispiness": 0,
            "additive": False, "spin": 220, "startRotationVariation": 360, "maxParticles": 600,
            "texture": os.path.join(ASSET_DIR, SHEET_NAME), "sheetColumns": 4, "sheetRows": 2, "sheetMode": "Random",
        },
    }
    with open(os.path.join(pdir, f"{SPRITE_ID}.spparticle"), "w", encoding="utf-8") as f:
        json.dump(preset, f, indent=2)


# ---------------------------------------------------------------------------------------------- art
def backdrop_png(path):
    """Dark indigo radial studio backdrop (smooth, dithered)."""
    ys, xs = np.mgrid[0:540, 0:960].astype(np.float32)
    dx, dy = (xs - 960 * 0.62) / (960 * 0.6), (ys - 540 * 0.5) / (540 * 0.7)
    v = np.exp(-(dx * dx + dy * dy) * 1.3)
    img = np.stack([4 + v * 14, 6 + v * 20, 14 + v * 44], axis=-1)
    img += np.random.default_rng(3).random(img.shape) * 1.2 - 0.6
    Image.fromarray(np.clip(img, 0, 255).astype(np.uint8)).resize((W, H), Image.Resampling.BICUBIC).save(path)


def sprite_sheet_png(path):
    """4 x 2 sheet of bright confetti shapes (white-free, own colours), 256 px cells."""
    c = 256
    im = Image.new("RGBA", (c * 4, c * 2), (0, 0, 0, 0))
    d = ImageDraw.Draw(im)
    cols = [(255, 90, 120), (255, 200, 50), (80, 220, 255), (140, 255, 140), (190, 120, 255), (255, 140, 50), (90, 160, 255), (255, 120, 220)]

    def cell(i):
        return (i % 4) * c, (i // 4) * c

    def star(cx, cy, r, col):
        pts = []
        for k in range(10):
            a = -math.pi / 2 + k * math.pi / 5
            rr = r if k % 2 == 0 else r * 0.42
            pts.append((cx + rr * math.cos(a), cy + rr * math.sin(a)))
        d.polygon(pts, fill=col + (255,))

    for i in range(8):
        ox, oy = cell(i)
        cx, cy = ox + c / 2, oy + c / 2
        col = cols[i]
        if i == 0:
            star(cx, cy, 100, col)
        elif i == 1:
            d.rounded_rectangle([cx - 100, cy - 36, cx + 100, cy + 36], radius=14, fill=col + (255,))
        elif i == 2:
            d.ellipse([cx - 80, cy - 80, cx + 80, cy + 80], fill=col + (255,))
        elif i == 3:
            d.polygon([(cx, cy - 100), (cx + 80, cy), (cx, cy + 100), (cx - 80, cy)], fill=col + (255,))
        elif i == 4:
            d.polygon([(cx, cy - 95), (cx + 95, cy + 70), (cx - 95, cy + 70)], fill=col + (255,))
        elif i == 5:
            d.ellipse([cx - 85, cy - 85, cx + 85, cy + 85], outline=col + (255,), width=26)
        elif i == 6:
            d.rounded_rectangle([cx - 28, cy - 100, cx + 28, cy + 100], radius=14, fill=col + (255,))
        else:
            star(cx, cy, 92, col)
    im.save(path)


def panel_png(path, boxes):
    im = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    d = ImageDraw.Draw(im)
    for x0, y0, x1, y1, col in boxes:
        d.rounded_rectangle([x0, y0, x1, y1], radius=22, fill=(8, 14, 24, 215), outline=col + (255,), width=3)
    im.save(path)


def uline_png(path, col):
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
    1: ("PARTICLE LIBRARY", "28 built-in templates, one click each", CY, 10),
    2: ("EMITTER SHAPES", "Ring, sphere and cone, launched outward", AM, 15),
    3: ("SPRITES AND SHEETS", "Any picture becomes the particle", MG, 11),
    4: ("REAL 3D PARTICLES", "Depth-tested, under a live camera orbit", GR, 2),
}

# (label, x pixel) for the small tags under each emitter
LABELS = {1: [("FIRE", 1190), ("MAGIC", 1500), ("STEAM", 1690), ("SPARKS", 1830)],
          2: [("RING", 1190), ("SPHERE", 1500), ("CONE", 1760)],
          3: [("4 x 2 SPRITE SHEET", 1440)], 4: []}


def act_text(n):
    s, d = STARTS[n - 1], ACT_DURS[n - 1]
    title, sub, col, mode = ACTS[n]
    out = []
    out.append(txt(f"t{n}a", "PARTICLES", 6, s + 0.0, d, 470, 120, 80, (255, 255, 255), TITLE, anim_dur=1.4, mode=mode))
    out.append(txt(f"t{n}b", title, 7, s + 0.3, d - 0.3, 470, 800, 100, (255, 255, 255), TITLE, anim_dur=min(1.9, d - 0.5), mode=mode))
    out.append(txt(f"t{n}c", sub, 8, s + 0.9, d - 0.9, 470, 930, 30, col, BODY, slide=True))
    out.append(f'var u{n} = Sparky.Timeline.AddClip(a_uline{n}, 9, {s + 0.6:.3f}, {d - 0.6:.3f}); Flat(u{n}); Fade(u{n}, {d - 0.6:.3f});')
    for j, (lab, px) in enumerate(LABELS[n]):
        out.append(txt(f"l{n}_{j}", lab, 11 + j, s + 0.5 + 0.2 * j, d - 0.7 - 0.2 * j, px, 1010, 46, col, TITLE, anim_dur=0.8, mode=mode))
    return out


def particle(var, preset, start, dur, track, x=None, y=None, sets=None, mode3d=False):
    code = f'var {var} = Sparky.Timeline.AddParticle("{preset}", {start:.3f}, {dur:.3f}, {track}); '
    if mode3d:
        code += f'{var}.Effect("transform").Set("mode3d", true); '
    sets = dict(sets or {})
    if x is not None:
        sets["emitX"] = x
    if y is not None:
        sets["emitY"] = y
    for k, v in sets.items():
        code += f'{var}.Effect("particles").Set("{k}", {v}); '
    return code


def keys(var, effect, param, pts):
    return f'{var}.Effect("{effect}")' + "".join(f'.Key("{param}", {t:.2f}, {v:.3f})' for t, v in pts) + ";"


def build_script(p):
    L = [f'var a_bg = Sparky.Assets.Import("{p["bg"]}");', f'var a_panel = Sparky.Assets.Import("{p["panel"]}");']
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
    L.append(f'var bg = Sparky.Timeline.AddClip(a_bg, 1, 0.0, {s[3]:.3f}); Flat(bg);')
    L.append(f'var pn = Sparky.Timeline.AddClip(a_panel, 2, 0.0, {TOTAL:.3f}); Flat(pn); Fade(pn, {TOTAL:.3f});')

    # ---- Act 1: library
    a = s[0]
    L.append(particle("fire1", "fire", a, d[0], 3, 0.60, 0.88, {"scale": 0.55}))
    L.append(particle("magic1", "magic", a, d[0], 4, 0.76, 0.70))
    L.append(particle("steam1", "steam", a, d[0], 5, 0.88, 0.88, {"scale": 0.6}))
    L.append(particle("sparks1", "sparks", a, d[0], 6, 0.955, 0.85))
    L.append(keys("fire1", "tpl_fire", "size", [(0.0, 1.0), (1.2, 1.9), (2.5, 1.3)]))
    L.append(keys("fire1", "tpl_fire", "heat", [(0.0, 0.0), (1.2, 0.0), (2.4, 0.9)]))
    L.append(keys("fire1", "tpl_fire", "wind", [(0.0, 0.0), (1.2, 0.15), (2.5, -0.1)]))
    L.append('Log("A1_ID " + fire1.Id);')

    # ---- Act 2: shapes (bursts repeat so the shape keeps drawing itself)
    a = s[1]
    burst = {"burstRepeats": 4, "burstInterval": 0.6, "prewarm": 0}
    L.append(particle("ring2", "ring-blast", a, d[1], 3, 0.60, 0.50, burst))
    L.append(particle("sph2", "sphere-burst", a, d[1], 4, 0.77, 0.50, burst))
    L.append(particle("cone2", "torch", a, d[1], 5, 0.94, 0.92, {"scale": 0.5}))
    L.append(keys("ring2", "tpl_blast", "hue", [(0.0, 0.0), (2.5, 140.0)]))
    L.append(keys("ring2", "tpl_blast", "power", [(0.0, 0.8), (1.2, 1.4), (2.5, 1.0)]))
    L.append('Log("A2_ID " + ring2.Id);')

    # ---- Act 3: sprite sheet confetti
    a = s[2]
    L.append(particle("conf3", SPRITE_ID, a, d[2], 3))
    L.append(keys("conf3", "particles", "wind", [(0.0, 0.0), (1.2, 0.25), (2.5, -0.25)]))
    L.append('Log("A3_ID " + conf3.Id);')

    # ---- Act 4: real 3D fireworks under a night sky, camera orbit
    a = s[3]
    L.append(f'var sky = Sparky.Timeline.AddShape("Sky", {a:.3f}, {d[3]:.3f}, 3);'
             ' sky.Effect("sky").Set("timeOfDay", 18.9).Set("stars", 100.0).Set("moon", 0.0).Set("haze", 25.0).Set("lightScene", 1.0).Set("lightIntensity", 120.0);')
    L.append(f'var cam = Sparky.Timeline.AddShape("Camera", {a:.3f}, {d[3]:.3f}, 4);'
             ' cam.Effect("transform").Key("rotation", 0.0, 0.0, -10.0, 0.0).Key("rotation", 2.5, 0.0, 10.0, 0.0);')
    L.append(particle("fw4", "fireworks", a, d[3], 5, None, None, {"scale": 1.0, "prewarm": 0, "burstTime": 0.3, "burstInterval": 0.9, "burstRepeats": 3, "sizeStart": 0.005, "sizeEnd": 0.003, "colorStart": "\"#FFD36A\""}, mode3d=True))
    L.append(particle("fw4b", "fireworks", a, d[3], 6, None, None, {"seed": 7, "prewarm": 0, "burstTime": 0.75, "burstInterval": 0.9, "burstRepeats": 3, "sizeStart": 0.005, "sizeEnd": 0.003, "colorStart": "\"#FF9ACB\""}, mode3d=True))
    L.append(keys("fw4", "tpl_fireworks", "hue", [(0.0, 0.0), (2.5, 160.0)]))
    L.append(keys("fw4", "tpl_fireworks", "power", [(0.0, 0.8), (1.2, 1.3), (2.5, 1.0)]))
    L.append('Log("A4_ID " + fw4.Id);')

    for n in range(1, 5):
        L.extend(act_text(n))

    L.append(f'var glow = Sparky.Timeline.AddAdjustment(0.0, {TOTAL:.3f}, 17); glow.Effect("deepglow").Set("Threshold", 75.0).Set("Exposure", 18.0).Set("Radius", 70.0).Set("Chromatic", 8.0).Set("Core Weight", 35.0);')
    L.append('Log("DONE");')
    return "\n".join(L)


def write_empty_shell():
    os.makedirs(OUT_DIR, exist_ok=True)
    tracks = [{"Id": i + 1, "Index": i, "Name": f"T{i + 1}", "Kind": "Video", "Muted": False, "Solo": False, "Locked": False, "Visible": True,
               "SyncLocked": False, "Height": 44.0, "Clips": [], "Transitions": []} for i in range(h.TRACK_COUNT)]
    names = [("Library", "Cyan"), ("Emitter shapes", "Amber"), ("Sprites and sheets", "Magenta"), ("Real 3D", "Green")]
    markers = [{"Id": i + 1, "Start": int(STARTS[i] * 60), "Name": n, "Color": c} for i, (n, c) in enumerate(names)]
    project = {"Format": "sparky", "FormatVersion": 13, "WrittenBy": "make_21_particles_project.py", "SavedAtUtc": "2026-12-16T00:00:00Z",
               "Project": {"Name": PROJECT_NAME, "ActiveTimelineId": 1}, "Assets": [],
               "Timelines": [{"Id": 1, "Name": PROJECT_NAME, "FrameRate": "Fps60", "Width": W, "Height": H, "SampleRate": 48000, "PlayheadPosition": 0,
                              "Zoom": 1.0, "ScrollOffsetX": 0.0, "ScrollOffsetY": 0.0, "Tracks": tracks, "Markers": markers}],
               "OpenTimelineIds": [1], "NextId": 200}
    with open(PROJECT_PATH, "w", encoding="utf-8") as f:
        json.dump(project, f, indent=2)


# ---------------------------------------------------------------------------------------------- UI capture
def capture_ui(ids, out_path, fps=60, scale_seconds=None):
    # Each act selects its own particle clip, so Effect Controls shows that template's section (Fire Controls, Blast Controls ...) with its keys moving.
    segs = [("effect_controls", f"A{i}_ID", "transform,opacity,particles") for i in (1, 2, 3, 4)]
    parts = []
    for i, (panel, key, collapse) in enumerate(segs):
        s, e = STARTS[i], STARTS[i] + ACT_DURS[i]
        if scale_seconds:
            e = min(e, s + scale_seconds)
        if i == 2:
            collapse = "transform,opacity"  # act 3 shows the Particles list: the sprite sheet settings and the wind key live there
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

    p = {"bg": os.path.join(ASSET_DIR, "backdrop.png"), "panel": os.path.join(ASSET_DIR, "panel.png")}
    backdrop_png(p["bg"])
    sprite_sheet_png(os.path.join(ASSET_DIR, SHEET_NAME))
    panel_png(p["panel"], [(30, 40, 910, 300, CY), (30, 700, 910, 1000, AM)])
    for i, c in enumerate((CY, AM, MG, GR), start=1):
        p[f"uline{i}"] = os.path.join(ASSET_DIR, f"uline{i}.png")
        uline_png(p[f"uline{i}"], c)
    make_isolated_config()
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
            for t in (1.2, 2.2, 3.2, 4.2, 5.4, 6.4, 7.2, 8.4, 9.4):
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
    h.contact_sheet(h.VID_OUT, os.path.join(h.CAPTURES_DIR, "promo_21_video_only_60fps_sheet.png"), dur=TOTAL)
    h.contact_sheet(h.UI_OUT, os.path.join(h.CAPTURES_DIR, "promo_21_ui_60fps_sheet.png"), dur=TOTAL)


if __name__ == "__main__":
    main()
