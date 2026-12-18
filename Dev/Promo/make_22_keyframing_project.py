#!/usr/bin/env python3
"""Generate and render the twenty-second 60 fps promo showcase: KEYFRAMING.

- Act 1  KEYFRAMES        - one ball, four position keys with straight (linear) travel; the four keys are marked on its path. Effect Controls shows the key diamonds.
- Act 2  EASING           - five balls run the same distance with different eases (linear, inOutCubic, outBack, outElastic, outBounce)
- Act 3  EVERY PARAMETER  - one card: position, rotation, scale and a glow effect's Exposure, each keyed on its own timing
- Act 4  OFFSET KEYS      - eight tiles with the same keys, each one started a little later, so the timeline shows a staircase of keys
- Act 5  SEGMENT EASES    - four position keys, a different ease on each segment (Key + Ease)
- Act 6  COLOUR KEYS      - the glow's Tint keyed between four colours

All text is real editor text clips (slow letter reveals, Noto Sans body, Bebas Neue titles, outline + shadow, dark panel, underline).

Usage:
    python3 Dev/Promo/make_22_keyframing_project.py            # full run
    python3 Dev/Promo/make_22_keyframing_project.py --preview  # populate + contact sheet, then stop
    python3 Dev/Promo/make_22_keyframing_project.py --ui-test  # populate + short UI captures of each act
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
from PIL import Image, ImageDraw, ImageFilter

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import make_17_voice_studio_project as h  # noqa: E402  (reuse the app launch / MCP / capture helpers)

PROJECT_NAME = "Promo_22_Keyframing"
h.PROJECT_NAME = PROJECT_NAME
h.OUT_DIR = os.path.join(os.path.expanduser("~"), "Documents", "SparkyEdit", PROJECT_NAME)
h.PROJECT_PATH = os.path.join(h.OUT_DIR, f"{PROJECT_NAME}.sparky")
h.ASSET_DIR = os.path.join(h.OUT_DIR, "media")
h.PREVIEW_DIR = os.path.join(h.OUT_DIR, "preview")
h.UI_OUT = os.path.join(h.CAPTURES_DIR, f"{PROJECT_NAME}_UI_60fps.mp4")
h.VID_OUT = os.path.join(h.CAPTURES_DIR, f"{PROJECT_NAME}_VideoOnly_60fps.mp4")
h.CFG_HOME = "/tmp/sparky_promo22_cfg"
OUT_DIR, PROJECT_PATH, ASSET_DIR, PREVIEW_DIR = h.OUT_DIR, h.PROJECT_PATH, h.ASSET_DIR, h.PREVIEW_DIR
W, H = h.W, h.H
h.TRACK_COUNT = 22

ACT_DURS = [4.0, 4.0, 4.0, 4.0, 4.5, 4.5]
STARTS = [sum(ACT_DURS[:i]) for i in range(len(ACT_DURS))]
TOTAL = sum(ACT_DURS)

CY, AM, MG, GR = (80, 220, 255), (255, 190, 40), (255, 90, 200), (120, 255, 150)
RD = (255, 110, 110)

# Act 1: the four key points (pixels)
KEY_PTS = [(1060, 760), (1320, 330), (1580, 760), (1820, 330)]
KEY_T = [0.6, 1.6, 2.6, 3.6]
KEY_T5 = [0.6, 1.7, 2.8, 3.9]
COL6 = [("CYAN", 0.4, "#50DCFF", CY), ("MAGENTA", 1.5, "#FF5AC8", MG), ("AMBER", 2.6, "#FFBE28", AM), ("GREEN", 3.7, "#78FF96", GR)]
# Act 2: lanes
LANE_X0, LANE_X1 = 1040, 1560
LANES = [(220, "LINEAR", "linear", CY), (400, "IN-OUT CUBIC", "inOutCubic", GR), (580, "OUT BACK", "outBack", AM),
         (760, "OUT ELASTIC", "outElastic", MG), (940, "OUT BOUNCE", "outBounce", RD)]
# Act 4: tile grid
TILE_X = [1070, 1300, 1530, 1760]
TILE_Y = [400, 680]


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
        "Root": h._split("Vertical", 0.76,
                         h._split("Horizontal", 0.40, h._tabs(["effect_controls", "assets"], "effect_controls"), h._tabs(["viewer", "scene_viewer"], "viewer")),
                         h._tabs(["timeline"], "timeline")),
        "Floating": [], "Closed": {},
    }
    settings["ActiveWorkspace"] = "Editing"
    settings["WorkspaceLayoutJson"] = json.dumps(layout)
    settings["ShowStartupWindow"] = False
    with open(os.path.join(cfg_dir, "settings.json"), "w", encoding="utf-8") as f:
        json.dump(settings, f, indent=2)


# ---------------------------------------------------------------------------------------------- art (all full-frame PNGs, so the editor's fit-to-frame keeps them 1:1)
def backdrop_png(path):
    ys, xs = np.mgrid[0:540, 0:960].astype(np.float32)
    dx, dy = (xs - 960 * 0.62) / (960 * 0.6), (ys - 540 * 0.5) / (540 * 0.7)
    v = np.exp(-(dx * dx + dy * dy) * 1.3)
    img = np.stack([4 + v * 14, 6 + v * 20, 14 + v * 44], axis=-1)
    img += np.random.default_rng(3).random(img.shape) * 1.2 - 0.6
    Image.fromarray(np.clip(img, 0, 255).astype(np.uint8)).resize((W, H), Image.Resampling.BICUBIC).save(path)


def ball_png(path, col, r=34):
    """A glowing ball at the exact centre of a full-frame PNG: the clip's position then moves it."""
    glow = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    ImageDraw.Draw(glow).ellipse([W / 2 - r * 1.5, H / 2 - r * 1.5, W / 2 + r * 1.5, H / 2 + r * 1.5], fill=col + (150,))
    glow = glow.filter(ImageFilter.GaussianBlur(14))
    d = ImageDraw.Draw(glow)
    d.ellipse([W / 2 - r, H / 2 - r, W / 2 + r, H / 2 + r], fill=col + (255,), outline=(255, 255, 255, 255), width=4)
    d.ellipse([W / 2 - r * 0.45, H / 2 - r * 0.6, W / 2 - r * 0.05, H / 2 - r * 0.2], fill=(255, 255, 255, 170))
    glow.save(path)


def tile_png(path, col, s=62):
    im = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    d = ImageDraw.Draw(im)
    d.rounded_rectangle([W / 2 - s, H / 2 - s, W / 2 + s, H / 2 + s], radius=24, fill=col + (255,), outline=(255, 255, 255, 255), width=4)
    d.rounded_rectangle([W / 2 - s + 18, H / 2 - s + 18, W / 2 + s - 18, H / 2 - s + 36], radius=9, fill=(255, 255, 255, 120))
    im.save(path)


def card_png(path, col):
    im = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    d = ImageDraw.Draw(im)
    s = 150
    d.rounded_rectangle([W / 2 - s, H / 2 - s, W / 2 + s, H / 2 + s], radius=38, fill=(14, 20, 34, 255), outline=col + (255,), width=8)
    pts = []
    for k in range(10):
        a = -math.pi / 2 + k * math.pi / 5
        rr = 92 if k % 2 == 0 else 40
        pts.append((W / 2 + rr * math.cos(a), H / 2 + rr * math.sin(a)))
    d.polygon(pts, fill=col + (255,))
    im.save(path)


def path_png(path, col=AM):
    """Dashed zig-zag through the four key points, with a diamond on each key."""
    im = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    d = ImageDraw.Draw(im)
    for (x0, y0), (x1, y1) in zip(KEY_PTS[:-1], KEY_PTS[1:]):
        n = 22
        for k in range(n):
            if k % 2 == 0:
                a, b = k / n, (k + 1) / n
                d.line([(x0 + (x1 - x0) * a, y0 + (y1 - y0) * a), (x0 + (x1 - x0) * b, y0 + (y1 - y0) * b)], fill=(255, 255, 255, 120), width=3)
    for x, y in KEY_PTS:
        r = 24
        d.polygon([(x, y - r), (x + r, y), (x, y + r), (x - r, y)], fill=col + (255,), outline=(255, 255, 255, 255))
    im.save(path)


def lanes_png(path):
    im = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    d = ImageDraw.Draw(im)
    for y, _, _, col in LANES:
        d.line([(LANE_X0, y), (LANE_X1, y)], fill=col + (110,), width=3)
        d.line([(LANE_X0, y - 18), (LANE_X0, y + 18)], fill=col + (200,), width=4)
    d.line([(LANE_X1, LANES[0][0] - 50), (LANE_X1, LANES[-1][0] + 50)], fill=(255, 255, 255, 190), width=4)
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
    1: ("KEYFRAMES", "Set a value, move on, set the next", CY, 10),
    2: ("EASING", "Linear, cubic, back, elastic, bounce", AM, 15),
    3: ("EVERY PARAMETER", "Position, rotation, scale, glow: all keyed", MG, 11),
    4: ("OFFSET KEYS", "Start the same keys later to stagger a row", GR, 2),
    5: ("SEGMENT EASES", "Each segment gets its own ease", RD, 15),
    6: ("COLOUR KEYS", "Colours animate between keys too", CY, 11),
}


def labels_for(n):
    if n == 1:
        out = []
        for i, (x, y) in enumerate(KEY_PTS):
            out.append((f"KEY {i + 1}", x, y - 75 if y < 500 else y + 75))
        return out
    if n == 2:
        return [(name, (LANE_X0 + LANE_X1) // 2, y - 62) for y, name, _, _ in LANES]
    if n == 5:
        names = ["IN EXPO", "OUT CUBIC", "IN-OUT QUINT", "ARRIVE"]
        return [(nm, x, y - 75 if y < 500 else y + 75) for nm, (x, y) in zip(names, KEY_PTS)]
    return []


def act_text(n):
    s, d = STARTS[n - 1], ACT_DURS[n - 1]
    title, sub, col, mode = ACTS[n]
    out = []
    out.append(txt(f"t{n}a", "KEYFRAMING", 11, s + 0.0, d, 470, 120, 80, (255, 255, 255), TITLE, anim_dur=1.4, mode=mode))
    out.append(txt(f"t{n}b", title, 12, s + 0.3, d - 0.3, 470, 800, 100, (255, 255, 255), TITLE, anim_dur=min(1.9, d - 0.5), mode=mode))
    out.append(txt(f"t{n}c", sub, 13, s + 0.9, d - 0.9, 470, 930, 30, col, BODY, slide=True))
    out.append(f'var u{n} = Sparky.Timeline.AddClip(a_uline{n}, 14, {s + 0.6:.3f}, {d - 0.6:.3f}); Flat(u{n}); Fade(u{n}, {d - 0.6:.3f});')
    for j, (lab, px, py) in enumerate(labels_for(n)):
        out.append(txt(f"l{n}_{j}", lab, 15 + j, s + 0.5 + 0.15 * j, d - 0.7 - 0.15 * j, px, py, 40, col, TITLE, anim_dur=0.7, mode=mode))
    if n == 6:  # the colour names change with the keys: one label per key, each until the next key
        for j, (nm, t, _, c) in enumerate(COL6):
            nxt = COL6[j + 1][1] if j + 1 < len(COL6) else d - 0.1
            out.append(txt(f"l6c{j}", nm, 15, s + t, nxt - t, 1430, 800, 56, c, TITLE, anim_dur=min(0.7, nxt - t - 0.1), mode=mode))
    return out


def build_script(p):
    L = [f'var a_bg = Sparky.Assets.Import("{p["bg"]}");', f'var a_panel = Sparky.Assets.Import("{p["panel"]}");',
         f'var a_path = Sparky.Assets.Import("{p["path"]}");', f'var a_path5 = Sparky.Assets.Import("{p["path5"]}");', f'var a_lanes = Sparky.Assets.Import("{p["lanes"]}");',
         f'var a_card = Sparky.Assets.Import("{p["card"]}");', f'var a_card6 = Sparky.Assets.Import("{p["card6"]}");', f'var a_tile0 = Sparky.Assets.Import("{p["tile0"]}");',
         f'var a_tile1 = Sparky.Assets.Import("{p["tile1"]}");', f'var a_ball1 = Sparky.Assets.Import("{p["ball1"]}");', f'var a_ball5 = Sparky.Assets.Import("{p["ball5"]}");']
    for i in range(5):
        L.append(f'var a_lane{i} = Sparky.Assets.Import("{p[f"lane{i}"]}");')
    for i in range(1, 7):
        L.append(f'var a_uline{i} = Sparky.Assets.Import("{p[f"uline{i}"]}");')
    L.append('''
void Flat(ClipHandle c) { c.Effect("transform").Set("mode3d", false); }
void Fade(ClipHandle c, double dur, double fi = 0.4, double fo = 0.4)
{
    c.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", fi, 100.0).Key("opacity", dur - fo, 100.0).Key("opacity", dur, 0.0);
}
''')
    s, d = STARTS, ACT_DURS
    L.append(f'var bg = Sparky.Timeline.AddClip(a_bg, 1, 0.0, {TOTAL:.3f}); Flat(bg);')
    L.append(f'var pn = Sparky.Timeline.AddClip(a_panel, 2, 0.0, {TOTAL:.3f}); Flat(pn); Fade(pn, {TOTAL:.3f});')

    def ballfade(var, dur):
        return f'{var}.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.3, 100.0).Key("opacity", {dur - 0.4:.2f}, 100.0).Key("opacity", {dur:.2f}, 0.0);'

    # ---- Act 1: one ball, four linear position keys, the four keys marked on the path
    a = s[0]
    L.append(f'var path1 = Sparky.Timeline.AddClip(a_path, 3, {a:.3f}, {d[0]:.3f}); Flat(path1); Fade(path1, {d[0]:.3f});')
    L.append(f'var ball1 = Sparky.Timeline.AddClip(a_ball1, 4, {a:.3f}, {d[0]:.3f}); Flat(ball1);')
    pk = "".join(f'.Key("position", {t:.2f}, {pct_x(x):.2f}, {pct_y(y):.2f})' for t, (x, y) in zip(KEY_T, KEY_PTS))
    L.append(f'ball1.Effect("transform"){pk};')
    L.append(ballfade("ball1", d[0]))
    L.append('Log("A1_ID " + ball1.Id);')

    # ---- Act 2: five balls, one distance, five eases
    a = s[1]
    L.append(f'var lanes2 = Sparky.Timeline.AddClip(a_lanes, 3, {a:.3f}, {d[1]:.3f}); Flat(lanes2); Fade(lanes2, {d[1]:.3f});')
    for i, (y, _, ease, _) in enumerate(LANES):
        L.append(f'var b2_{i} = Sparky.Timeline.AddClip(a_lane{i}, {4 + i}, {a:.3f}, {d[1]:.3f}); Flat(b2_{i});')
        L.append(f'b2_{i}.Effect("transform").Animate("position", 0.7, new[] {{ {pct_x(LANE_X0):.2f}, {pct_y(y):.2f} }}, 2.9, new[] {{ {pct_x(LANE_X1):.2f}, {pct_y(y):.2f} }}, "{ease}");')
        L.append(ballfade(f"b2_{i}", d[1]))
    L.append('Log("A2_ID " + b2_2.Id);')

    # ---- Act 3: one card, every kind of parameter keyed on its own timing
    a = s[2]
    cx, cy = 1430, 540
    L.append(f'var card3 = Sparky.Timeline.AddClip(a_card, 3, {a:.3f}, {d[2]:.3f}); Flat(card3);')
    L.append(f'card3.Effect("transform").Animate("position", 0.3, new[] {{ {pct_x(cx):.2f}, {pct_y(cy + 330):.2f} }}, 1.7, new[] {{ {pct_x(cx):.2f}, {pct_y(cy):.2f} }}, "outBack");')
    L.append('card3.Effect("transform").Animate("rotation", 0.9, new[] { -180.0 }, 3.0, new[] { 0.0 }, "outCubic");')
    L.append('card3.Effect("transform").Animate("scale", 0.3, new[] { 35.0 }, 2.2, new[] { 100.0 }, "outElastic");')
    L.append('card3.Effect("deepglow").Set("Threshold", 60.0).Set("Radius", 60.0).Key("Exposure", 0.6, 0.0).Key("Exposure", 2.4, 70.0).Key("Exposure", 3.6, 15.0);')
    L.append(ballfade("card3", d[2]))
    L.append('Log("A3_ID " + card3.Id);')

    # ---- Act 4: eight tiles with identical keys, each started 0.15 s later
    a = s[3]
    k = 0
    for r, ty in enumerate(TILE_Y):
        for c, tx in enumerate(TILE_X):
            t0 = 0.4 + 0.15 * k
            L.append(f'var tile{k} = Sparky.Timeline.AddClip(a_tile{r}, {3 + k}, {a:.3f}, {d[3]:.3f}); Flat(tile{k});')
            L.append(f'tile{k}.Effect("transform").Animate("position", {t0:.2f}, new[] {{ {pct_x(tx):.2f}, {pct_y(ty + 150):.2f} }}, {t0 + 1.1:.2f}, new[] {{ {pct_x(tx):.2f}, {pct_y(ty):.2f} }}, "outBack");')
            L.append(f'tile{k}.Effect("transform").Animate("scale", {t0:.2f}, new[] {{ 30.0 }}, {t0 + 0.9:.2f}, new[] {{ 100.0 }}, "outBack");')
            L.append(f'tile{k}.Effect("opacity").Key("opacity", {max(0.0, t0 - 0.01):.2f}, 0.0).Key("opacity", {t0 + 0.3:.2f}, 100.0).Key("opacity", {d[3] - 0.4:.2f}, 100.0).Key("opacity", {d[3]:.2f}, 0.0);')
            k += 1
    L.append('Log("A4_ID " + tile0.Id);')

    # ---- Act 5: four position keys, a different ease on each segment (Key + Ease)
    a = s[4]
    L.append(f'var path5 = Sparky.Timeline.AddClip(a_path5, 3, {a:.3f}, {d[4]:.3f}); Flat(path5); Fade(path5, {d[4]:.3f});')
    L.append(f'var ball5 = Sparky.Timeline.AddClip(a_ball5, 4, {a:.3f}, {d[4]:.3f}); Flat(ball5);')
    pk = "".join(f'.Key("position", {t:.2f}, {pct_x(x):.2f}, {pct_y(y):.2f})' for t, (x, y) in zip(KEY_T5, KEY_PTS))
    L.append(f'ball5.Effect("transform"){pk};')
    for t, e in zip(KEY_T5[:3], ("inExpo", "outCubic", "inOutQuint")):
        L.append(f'ball5.Effect("transform").Ease("position", {t:.2f}, "{e}");')
    L.append(ballfade("ball5", d[4]))
    L.append('Log("A5_ID " + ball5.Id);')

    # ---- Act 6: the glow's Tint keyed between four colours
    a = s[5]
    L.append(f'var card6 = Sparky.Timeline.AddClip(a_card6, 3, {a:.3f}, {d[5]:.3f}); Flat(card6);')
    L.append('card6.Effect("transform").Set("position", %.2f, %.2f);' % (pct_x(1430), pct_y(540)))
    tk = "".join(f'.Key("Tint", {t:.2f}, "{hx}")' for _, t, hx, _ in COL6)
    L.append(f'card6.Effect("deepglow").Set("Threshold", 40.0).Set("Radius", 110.0).Set("Exposure", 140.0){tk};')
    L.append(ballfade("card6", d[5]))
    L.append('Log("A6_ID " + card6.Id);')

    for n in range(1, 7):
        L.extend(act_text(n))

    L.append(f'var glow = Sparky.Timeline.AddAdjustment(0.0, {TOTAL:.3f}, 20); glow.Effect("deepglow").Set("Threshold", 75.0).Set("Exposure", 12.0).Set("Radius", 60.0).Set("Chromatic", 6.0).Set("Core Weight", 35.0);')
    L.append('Log("DONE");')
    return "\n".join(L)


def write_empty_shell():
    os.makedirs(OUT_DIR, exist_ok=True)
    tracks = [{"Id": i + 1, "Index": i, "Name": f"T{i + 1}", "Kind": "Video", "Muted": False, "Solo": False, "Locked": False, "Visible": True,
               "SyncLocked": False, "Height": 44.0, "Clips": [], "Transitions": []} for i in range(h.TRACK_COUNT)]
    names = [("Keyframes", "Cyan"), ("Easing", "Amber"), ("Every parameter", "Magenta"), ("Offset keys", "Green"), ("Segment eases", "Red"), ("Colour keys", "Cyan")]
    markers = [{"Id": i + 1, "Start": int(STARTS[i] * 60), "Name": n, "Color": c} for i, (n, c) in enumerate(names)]
    project = {"Format": "sparky", "FormatVersion": 13, "WrittenBy": "make_22_keyframing_project.py", "SavedAtUtc": "2026-12-16T00:00:00Z",
               "Project": {"Name": PROJECT_NAME, "ActiveTimelineId": 1}, "Assets": [],
               "Timelines": [{"Id": 1, "Name": PROJECT_NAME, "FrameRate": "Fps60", "Width": W, "Height": H, "SampleRate": 48000, "PlayheadPosition": 0,
                              "Zoom": 1.0, "ScrollOffsetX": 0.0, "ScrollOffsetY": 0.0, "Tracks": tracks, "Markers": markers}],
               "OpenTimelineIds": [1], "NextId": 400}
    with open(PROJECT_PATH, "w", encoding="utf-8") as f:
        json.dump(project, f, indent=2)


# ---------------------------------------------------------------------------------------------- UI capture
def capture_ui(ids, out_path, fps=60, scale_seconds=None):
    # Each act selects the clip that carries its keys, so Effect Controls shows the key diamonds in their lanes as the playhead moves.
    parts = []
    # (start, end, clip key, sections to collapse). Act 3 is two shots: Transform keys first, then the glow's Exposure keys with Transform collapsed.
    segs = [(STARTS[0], STARTS[1], "A1_ID", "opacity"), (STARTS[1], STARTS[2], "A2_ID", "opacity"),
            (STARTS[2], STARTS[2] + 2.2, "A3_ID", "opacity"), (STARTS[2] + 2.2, STARTS[3], "A3_ID", "transform,opacity"),
            (STARTS[3], STARTS[4], "A4_ID", "opacity"), (STARTS[4], STARTS[5], "A5_ID", "opacity"),
            (STARTS[5], TOTAL, "A6_ID", "transform,opacity")]
    for i, (s, e, key, collapse) in enumerate(segs):
        if scale_seconds:
            e = min(e, s + scale_seconds)
        proc = h.launch_app()
        try:
            h.mcp_call("export", {"action": "timeline_view", "start": 0.0, "end": TOTAL, "fit_tracks": True}, timeout=30)
            part = os.path.join(PREVIEW_DIR, f"ui_part{i}.mp4")
            args = {"action": "ui_video", "fps": fps, "start": s, "end": e, "panel": "effect_controls", "out_path": part, "collapse_sections": collapse}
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

    p = {k: os.path.join(ASSET_DIR, f"{k}.png") for k in ("bg", "panel", "path", "path5", "lanes", "card", "card6", "tile0", "tile1", "ball1", "ball5")}
    backdrop_png(p["bg"])
    panel_png(p["panel"], [(30, 40, 910, 300, CY), (30, 700, 910, 1000, AM)])
    path_png(p["path"])
    path_png(p["path5"], RD)
    lanes_png(p["lanes"])
    card_png(p["card"], MG)
    card_png(p["card6"], (235, 235, 245))
    tile_png(p["tile0"], CY)
    tile_png(p["tile1"], GR)
    ball_png(p["ball1"], CY)
    ball_png(p["ball5"], RD)
    for i, (_, _, _, col) in enumerate(LANES):
        p[f"lane{i}"] = os.path.join(ASSET_DIR, f"lane{i}.png")
        ball_png(p[f"lane{i}"], col)
    for i, c in enumerate((CY, AM, MG, GR, RD, CY), start=1):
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
            for t in (2.0, 4.8, 7.0, 9.6, 11.4, 14.0, 18.5, 22.0, 24.0):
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
    h.contact_sheet(h.VID_OUT, os.path.join(h.CAPTURES_DIR, "promo_22_video_only_60fps_sheet.png"), dur=TOTAL)
    h.contact_sheet(h.UI_OUT, os.path.join(h.CAPTURES_DIR, "promo_22_ui_60fps_sheet.png"), dur=TOTAL)


if __name__ == "__main__":
    main()
