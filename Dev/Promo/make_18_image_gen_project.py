#!/usr/bin/env python3
"""Generate and render the eighteenth 60 fps promo showcase: AI Image Generation (the Image Gen panel, local Krea-2-Turbo).

Every picture in the video is real output of the editor's own image generator (the MCP tool generate_ai_image drives the same
Krea-2-Turbo worker as the panel), imported into the project and placed as an ordinary clip:
- Act 1  PROMPT > IMAGE   - one prompt becomes a 1344x768 picture; the badge shows the real model, size, steps and generation time
- Act 2  ANY ASPECT       - the same prompt and seed at 9:16, 1:1 and 16:9
- Act 3  SEEDS            - the same prompt with four different seeds
- Act 4  A BACKDROP       - a generated picture used as a full-frame backdrop on the timeline (UI video shows it landing in Assets)

A script cannot type in the panel or press Generate, so the UI video shows the panel and the timeline, not a live click.

Usage:
    python3 Dev/Promo/make_18_image_gen_project.py            # full run (reuses generated images from earlier runs)
    python3 Dev/Promo/make_18_image_gen_project.py --regen    # regenerate every image
    python3 Dev/Promo/make_18_image_gen_project.py --images   # only generate the images, then stop
    python3 Dev/Promo/make_18_image_gen_project.py --preview  # populate + contact sheet of timeline frames, then stop
    python3 Dev/Promo/make_18_image_gen_project.py --ui-test  # populate + 1 s UI captures of each act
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

PROJECT_NAME = "Promo_18_Image_Gen"
h.PROJECT_NAME = PROJECT_NAME
h.OUT_DIR = os.path.join(os.path.expanduser("~"), "Documents", "SparkyEdit", PROJECT_NAME)
h.PROJECT_PATH = os.path.join(h.OUT_DIR, f"{PROJECT_NAME}.sparky")
h.ASSET_DIR = os.path.join(h.OUT_DIR, "media")
h.PREVIEW_DIR = os.path.join(h.OUT_DIR, "preview")
h.UI_OUT = os.path.join(h.CAPTURES_DIR, f"{PROJECT_NAME}_UI_60fps.mp4")
h.VID_OUT = os.path.join(h.CAPTURES_DIR, f"{PROJECT_NAME}_VideoOnly_60fps.mp4")
h.CFG_HOME = "/tmp/sparky_promo18_cfg"
OUT_DIR, PROJECT_PATH, ASSET_DIR, PREVIEW_DIR = h.OUT_DIR, h.PROJECT_PATH, h.ASSET_DIR, h.PREVIEW_DIR
MANIFEST = os.path.join(ASSET_DIR, "images_manifest.json")
W, H = h.W, h.H
h.TRACK_COUNT = 13

ACT_DURS = [3.0, 2.5, 2.5, 2.0]
STARTS = [sum(ACT_DURS[:i]) for i in range(4)]
TOTAL = sum(ACT_DURS)

P_HERO = "A cozy wooden cabin beside a calm alpine lake at golden hour, snow-capped peaks, soft mist over the water, cinematic photograph"
P_LIGHT = "A white lighthouse on a rocky cliff at sunset, dramatic clouds, crashing waves, photograph"
P_FOX = "A red fox standing in a snowy pine forest, soft morning light, shallow depth of field, photograph"
P_SKY = "A vast starry night sky with the Milky Way above rolling desert dunes, long exposure photograph"

GENS = [
    ("warm", dict(prompt="A red apple on a wooden table, photograph", width=768, height=768, steps=2, seed=1)),  # warm-up so the hero timing is not a cold start
    ("hero", dict(prompt=P_HERO, width=1344, height=768, steps=6, seed=18)),
    ("ar_p", dict(prompt=P_LIGHT, width=768, height=1344, steps=4, seed=5)),
    ("ar_s", dict(prompt=P_LIGHT, width=1024, height=1024, steps=4, seed=5)),
    ("ar_l", dict(prompt=P_LIGHT, width=1344, height=768, steps=4, seed=5)),
    ("sd1", dict(prompt=P_FOX, width=768, height=768, steps=4, seed=101)),
    ("sd2", dict(prompt=P_FOX, width=768, height=768, steps=4, seed=102)),
    ("sd3", dict(prompt=P_FOX, width=768, height=768, steps=4, seed=103)),
    ("sd4", dict(prompt=P_FOX, width=768, height=768, steps=4, seed=104)),
    ("bd", dict(prompt=P_SKY, width=1344, height=768, steps=6, seed=7)),
]
SHOWN = [k for k, _ in GENS if k != "warm"]
CY, AM, MG, GR = (80, 220, 255), (255, 190, 40), (255, 90, 200), (120, 255, 150)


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
                         h._split("Horizontal", 0.40, h._tabs(["image_gen", "assets", "effect_controls"], "image_gen"), h._tabs(["viewer", "scene_viewer"], "viewer")),
                         h._tabs(["timeline"], "timeline")),
        "Floating": [], "Closed": {},
    }
    settings["ActiveWorkspace"] = "Editing"
    settings["WorkspaceLayoutJson"] = json.dumps(layout)
    settings["ShowStartupWindow"] = False
    with open(os.path.join(cfg_dir, "settings.json"), "w", encoding="utf-8") as f:
        json.dump(settings, f, indent=2)


# ---------------------------------------------------------------------------------------------- image generation
def generate_images(regen):
    if not regen and os.path.isfile(MANIFEST):
        with open(MANIFEST) as f:
            man = json.load(f)
        if all(k in man and os.path.isfile(man[k]["path"]) for k in SHOWN):
            print("Reusing generated images from", MANIFEST, flush=True)
            return man
    print("=== Krea-2-Turbo images (MCP full mode) ===", flush=True)
    proc = h.launch_app(full=True)
    man = {}
    try:
        for key, args in GENS:
            t0 = time.monotonic()
            r = h.mcp_json(h.mcp_call("generate_ai_image", dict(args, name=f"promo18_{key}"), timeout=900), f"generate_ai_image {key}")
            dst = os.path.join(ASSET_DIR, f"{key}.png")
            shutil.copy2(r["path"], dst)
            man[key] = {"path": dst, "width": int(r["width"]), "height": int(r["height"]), "steps": int(r["steps"]), "seed": int(r["seed"]),
                        "elapsed": float(r["elapsedSeconds"]), "prompt": args["prompt"]}
            print(f"  {key}: {man[key]['width']}x{man[key]['height']} {man[key]['steps']} steps, {man[key]['elapsed']:.2f}s (wall {time.monotonic() - t0:.1f}s)", flush=True)
    finally:
        h.stop_app(proc)
    with open(MANIFEST, "w") as f:
        json.dump(man, f, indent=2)
    return man


# ---------------------------------------------------------------------------------------------- overlay art
def wrap(d, text, fnt, width):
    lines, cur = [], ""
    for word in text.split():
        t = (cur + " " + word).strip()
        if d.textlength(t, font=fnt) <= width:
            cur = t
        else:
            lines.append(cur)
            cur = word
    if cur:
        lines.append(cur)
    return lines


def prompt_card_png(path, man):
    m = man["hero"]
    im = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    d = ImageDraw.Draw(im)
    f = h.font(h.ORBITRON, 26)
    lines = wrap(d, m["prompt"], f, 700)
    box_h = 70 + len(lines) * 38 + 70
    d.rounded_rectangle([60, 200, 800, 200 + box_h], radius=18, fill=(8, 14, 24, 225), outline=CY + (255,), width=3)
    d.text((86, 210), "PROMPT", font=h.font(h.BEBAS, 52), fill=(255, 255, 255, 255))
    for i, ln in enumerate(lines):
        d.text((88, 276 + i * 38), ln, font=f, fill=(210, 235, 255, 255))
    y = 276 + len(lines) * 38 + 14
    d.text((88, y), f"KREA-2-TURBO  {m['width']}x{m['height']}  {m['steps']} STEPS  {m['elapsed']:.1f} S", font=h.font(h.ORBITRON, 20), fill=AM + (255,))
    im.save(path)


def chips_png(path, items):
    """items: (center_x, top_y, text, colour) -> small badges under pictures."""
    im = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    d = ImageDraw.Draw(im)
    f = h.font(h.BEBAS, 44)
    for cx, y, text, col in items:
        tw = int(d.textlength(text, font=f)) + 44
        d.rounded_rectangle([cx - tw // 2, y, cx + tw // 2, y + 64], radius=14, fill=(8, 14, 24, 230), outline=col + (255,), width=3)
        d.text((cx, y + 33), text, font=f, fill=(255, 255, 255, 255), anchor="mm")
    im.save(path)


def recap_png(path):
    im = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    d = ImageDraw.Draw(im)
    for i, (txt, col) in enumerate([("LOCAL GPU", CY), ("NO CLOUD", AM), ("ANY ASPECT", MG), ("SEED CONTROL", GR)]):
        y = 240 + i * 96
        d.rounded_rectangle([1260, y, 1860, y + 80], radius=14, fill=(8, 14, 24, 225), outline=col + (255,), width=3)
        d.text((1286, y + 6), txt, font=h.font(h.BEBAS, 62), fill=(255, 255, 255, 255))
    im.save(path)


def pbox_png(path):
    """A plain dark rounded panel (no text) behind the Act 1 prompt block so the real text clips stay readable on the bright photo."""
    im = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    d = ImageDraw.Draw(im)
    d.rounded_rectangle([30, 50, 790, 505], radius=22, fill=(8, 14, 24, 215), outline=CY + (255,), width=3)
    im.save(path)


def bg_png(path):
    im = Image.new("RGB", (W, H))
    px = im.load()
    for y in range(H):
        t = y / H
        c = (int(8 + 10 * (1 - t)), int(12 + 16 * (1 - t)), int(24 + 26 * (1 - t)))
        for x in range(0, W, 1):
            px[x, y] = c
    im.save(path)


# ---------------------------------------------------------------------------------------------- populate script
def fit_scale(m, disp_h):
    fit = min(W / m["width"], H / m["height"])
    return disp_h / (m["height"] * fit) * 100.0


def cover_scale(m, zoom=1.0):
    fit = min(W / m["width"], H / m["height"])
    return max(W / m["width"], H / m["height"]) / fit * 100.0 * zoom


def pct_x(px):
    return (px - W / 2) / W * 100.0


def pct_y(py):
    return (py - H / 2) / H * 100.0


def hexc(c):
    return "#%02X%02X%02X" % tuple(c)


def txt(var, text, track, start, dur, x, y, size, color, font, bold=False, anim=None, mode=10, anim_dur=0.9):
    """A real editor text clip (centred on pixel x, y of the 1920x1080 canvas) with outline + shadow and the standard fade.
    anim="letters": per-letter reveal (Text effect letterMode/letterProgress, as in Promo 07).
    anim="slide":   eased slide-in from the left (Transform position Animate, as in Promo 14)."""
    t = text.replace("\\", "\\\\").replace('"', '\\"').replace("\n", "\\n")
    px, py = pct_x(x), pct_y(y)
    code = (f'var {var} = Sparky.Timeline.AddText("{t}", {start:.3f}, {dur:.3f}, {track}, size: {size}, color: "{hexc(color)}", bold: {str(bold).lower()}, '
            f'align: "Center", font: "{font}", outlineWidth: 3, outlineColor: "#000000", shadow: true); '
            f'{var}.Effect("transform").Set("mode3d", false).Set("position", {px:.2f}, {py:.2f}); Fade({var}, {dur:.3f});')
    if anim == "letters":
        code += (f' {var}.Effect("text").Set("letterMode", {mode}).Set("letterOrder", 0).Set("letterOverlap", 55.0)'
                 f'.Key("letterProgress", 0.0, 0.0).Key("letterProgress", {anim_dur:.2f}, 100.0);')
    elif anim == "slide":
        code += (f' {var}.Effect("transform").Animate("position", 0, new[] {{ {px - 6.0:.2f}, {py:.2f} }}, 0.45, new[] {{ {px:.2f}, {py:.2f} }}, "outCubic");')
    return code


ACT_SUB = {1: ("TYPE A PROMPT, GET A PICTURE", CY), 2: ("PICK ANY RESOLUTION / ASPECT", AM), 3: ("SEED: SAME PROMPT, NEW TAKE", MG), 4: ("ADD TO TIMELINE OR ASSETS", GR)}
ACT_TITLE = {1: ("AI IMAGE GENERATION", "KREA-2-TURBO  -  RUNS LOCALLY ON YOUR GPU"), 2: ("ANY ASPECT RATIO", "SAME PROMPT, SAME SEED  -  PORTRAIT, SQUARE, WIDE"),
             3: ("FOUR SEEDS", "ONE PROMPT  -  PICK THE TAKE YOU LIKE"), 4: ("STRAIGHT TO THE TIMELINE", "A GENERATED BACKDROP IS JUST A CLIP")}


def act_text(n, man):
    import textwrap
    s, d = STARTS[n - 1], ACT_DURS[n - 1]
    col = ACT_SUB[n][1]
    BEBAS, ORB = "Bebas Neue", "Orbitron"
    out = []
    tr = [5]

    def add(*a, **k):
        # a = (text, x, y, size, colour, font). Bebas Neue lines reveal per letter (a different mode each act), Orbitron lines slide in.
        idx = len(out)
        if "delay" not in k:
            k["delay"] = min(0.12 * idx, 0.6)  # stagger the text in order
            k.setdefault("delay_cut", k["delay"])
        delay = k.pop("delay", 0.0)
        cut = k.pop("delay_cut", 0.0)
        if "anim" not in k:
            if a[5] == BEBAS:
                k["anim"], k["mode"], k["anim_dur"] = "letters", {1: 10, 2: 15, 3: 11, 4: 2}[n], (0.9 if a[3] >= 70 else 0.6)
            else:
                k["anim"] = "slide"
        out.append(txt(f"x{n}_{tr[0]}", a[0], tr[0], s + delay, d - cut, *a[1:], **k))
        tr[0] += 1

    add("IMAGE GEN", 340, 95, 72, (255, 255, 255), BEBAS)
    add("PANEL  -  " + ACT_SUB[n][0], 380, 150, 22, col, ORB)
    if n == 1:
        m = man["hero"]
        add("PROMPT", 340, 240, 52, (255, 255, 255), BEBAS)
        add("\n".join(textwrap.wrap(m["prompt"], 36)), 400, 345, 24, (220, 238, 255), ORB)
        add(f"KREA-2-TURBO  {m['width']}x{m['height']}  {m['steps']} STEPS  {m['elapsed']:.1f} S", 400, 455, 20, AM, ORB)
    elif n == 2:
        for cx, label, c in ((264, "9:16", CY), (758, "1:1", AM), (1453, "16:9", MG)):
            add(label, cx, 815, 56, c, BEBAS, delay=0.3, delay_cut=0.3)
    elif n == 3:
        for i, c in enumerate((CY, AM, MG, GR)):
            add(f"SEED {man[f'sd{i + 1}']['seed']}", 324 + 424 * i, 632, 52, c, BEBAS, delay=0.3, delay_cut=0.3)
    else:
        for i, (label, c) in enumerate((("LOCAL GPU", CY), ("NO CLOUD", AM), ("ANY ASPECT", MG), ("SEED CONTROL", GR))):
            add(label, 1560, 270 + 90 * i, 70, c, BEBAS)
    add(ACT_TITLE[n][0], 440, 930, 104, (255, 255, 255), BEBAS)
    add(ACT_TITLE[n][1], 440, 1010, 24, col, ORB)
    return out


def build_script(p, man):
    L = []
    for k in SHOWN:
        L.append(f'var a_{k} = Sparky.Assets.Import("{p[k]}");')
    L.append(f'var a_bg = Sparky.Assets.Import("{p["bg"]}"); var a_pbox = Sparky.Assets.Import("{p["pbox"]}");')
    L.append('''
void Flat(ClipHandle c) { c.Effect("transform").Set("mode3d", false); }
void Fade(ClipHandle c, double dur, double fi = 0.25, double fo = 0.25)
{
    c.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", fi, 100.0).Key("opacity", dur - fo, 100.0).Key("opacity", dur, 0.0);
}
''')
    L.append(f'var bgc = Sparky.Timeline.AddClip(a_bg, 0, 0.0, {TOTAL:.3f}); Flat(bgc);')

    def pic(var, asset, track, start, dur, x, y, s, zoom_to=None, pop=False):
        t = [f'var {var} = Sparky.Timeline.AddClip({asset}, {track}, {start:.3f}, {dur:.3f}); Flat({var});',
             f'{var}.Effect("transform").Set("position", {x:.2f}, {y:.2f});']
        if zoom_to:
            t.append(f'{var}.Effect("transform").Key("scale", 0.0, {s:.2f}, {s:.2f}, 100.0).Key("scale", {dur:.3f}, {zoom_to:.2f}, {zoom_to:.2f}, 100.0);')
        elif pop:
            t.append(f'{var}.Effect("transform").Key("scale", 0.0, {s * 0.82:.2f}, {s * 0.82:.2f}, 100.0).Key("scale", 0.35, {s:.2f}, {s:.2f}, 100.0);')
        else:
            t.append(f'{var}.Effect("transform").Set("scale", {s:.2f}, {s:.2f}, 100.0);')
        t.append(f'Fade({var}, {dur:.3f});')
        return " ".join(t)

    def ovl(var, asset, track, start, dur):
        return f'var {var} = Sparky.Timeline.AddClip({asset}, {track}, {start:.3f}, {dur:.3f}); Flat({var}); Fade({var}, {dur:.3f});'

    s, d = STARTS, ACT_DURS
    # ACT 1: prompt > image
    m = man["hero"]
    L.append(pic("h1", "a_hero", 1, s[0], d[0], 0.0, 0.0, cover_scale(m, 1.04), zoom_to=cover_scale(m, 1.14)))
    L.append('Log("A1_ID " + h1.Id);')
    L.append(ovl("pb1", "a_pbox", 2, s[0], d[0]))
    L.extend(act_text(1, man))
    # ACT 2: any aspect
    disp = {"ar_p": 590, "ar_s": 590}
    cx = {"ar_p": 264.5, "ar_s": 758.0, "ar_l": 1453.0}
    for i, k in enumerate(("ar_p", "ar_s", "ar_l")):
        mk = man[k]
        sc = fit_scale(mk, disp[k]) if k in disp else fit_scale(mk, 740 * mk["height"] / mk["width"])
        L.append(pic(f"i2{i}", f"a_{k}", 1 + i, s[1] + i * 0.12, d[1] - i * 0.12, pct_x(cx[k]), pct_y(490), sc, pop=True))
    L.append('Log("A2_ID " + i20.Id);')
    L.extend(act_text(2, man))
    # ACT 3: seeds
    for i, k in enumerate(("sd1", "sd2", "sd3", "sd4")):
        L.append(pic(f"i3{i}", f"a_{k}", 1 + i, s[2] + i * 0.12, d[2] - i * 0.12, pct_x([324, 748, 1172, 1596][i]), pct_y(400), fit_scale(man[k], 400), pop=True))
    L.append('Log("A3_ID " + i30.Id);')
    L.extend(act_text(3, man))
    # ACT 4: backdrop
    m = man["bd"]
    L.append(pic("b4", "a_bd", 1, s[3], d[3], 0.0, 0.0, cover_scale(m, 1.04), zoom_to=cover_scale(m, 1.12)))
    L.append('Log("A4_ID " + b4.Id);')
    L.extend(act_text(4, man))
    L.append('Log("DONE");')
    return "\n".join(L)


def write_empty_shell():
    os.makedirs(OUT_DIR, exist_ok=True)
    tracks = [{"Id": i + 1, "Index": i, "Name": f"T{i + 1}", "Kind": "Video", "Muted": False, "Solo": False, "Locked": False, "Visible": True,
               "SyncLocked": False, "Height": 44.0, "Clips": [], "Transitions": []} for i in range(h.TRACK_COUNT)]
    names = [("Prompt to Image", "Cyan"), ("Any Aspect", "Amber"), ("Seeds", "Magenta"), ("Backdrop", "Green")]
    markers = [{"Id": i + 1, "Start": int(STARTS[i] * 60), "Name": n, "Color": c} for i, (n, c) in enumerate(names)]
    project = {"Format": "sparky", "FormatVersion": 13, "WrittenBy": "make_18_image_gen_project.py", "SavedAtUtc": "2026-12-16T00:00:00Z",
               "Project": {"Name": PROJECT_NAME, "ActiveTimelineId": 1}, "Assets": [],
               "Timelines": [{"Id": 1, "Name": PROJECT_NAME, "FrameRate": "Fps60", "Width": W, "Height": H, "SampleRate": 48000, "PlayheadPosition": 0,
                              "Zoom": 1.0, "ScrollOffsetX": 0.0, "ScrollOffsetY": 0.0, "Tracks": tracks, "Markers": markers}],
               "OpenTimelineIds": [1], "NextId": 200}
    with open(PROJECT_PATH, "w", encoding="utf-8") as f:
        json.dump(project, f, indent=2)


# ---------------------------------------------------------------------------------------------- UI capture
def capture_ui(ids, out_path, fps=60, scale_seconds=None):
    segs = [("image_gen", "A1_ID"), ("image_gen", "A2_ID"), ("image_gen", "A3_ID"), ("assets", "A4_ID")]
    parts = []
    for i, (panel, key) in enumerate(segs):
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
    regen = "--regen" in sys.argv
    preview = "--preview" in sys.argv
    ui_test = "--ui-test" in sys.argv
    for dd in (h.CAPTURES_DIR, ASSET_DIR, PREVIEW_DIR):
        os.makedirs(dd, exist_ok=True)
    write_empty_shell() if not os.path.isfile(PROJECT_PATH) else None
    make_isolated_config()

    man = generate_images(regen)
    if "--images" in sys.argv:
        return

    p = {k: man[k]["path"] for k in SHOWN}
    p["bg"] = os.path.join(ASSET_DIR, "bg.png")
    bg_png(p["bg"])
    p["pbox"] = os.path.join(ASSET_DIR, "pbox.png")
    pbox_png(p["pbox"])
    write_empty_shell()

    proc = h.launch_app()
    ids = {}
    try:
        print(f"=== Populating {PROJECT_NAME} ===", flush=True)
        code = build_script(p, man)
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
            for t in (0.5, 2.0, 3.4, 4.4, 5.9, 6.8, 8.1, 8.9, 9.6):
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
    h.contact_sheet(h.VID_OUT, os.path.join(h.CAPTURES_DIR, "promo_18_video_only_60fps_sheet.png"), dur=TOTAL)
    h.contact_sheet(h.UI_OUT, os.path.join(h.CAPTURES_DIR, "promo_18_ui_60fps_sheet.png"), dur=TOTAL)


if __name__ == "__main__":
    main()
