#!/usr/bin/env python3
"""Generate and render the twenty-third 60 fps promo showcase: EFFECTS (25 s).

One traffic clip (cars.mp4), six acts of effects on adjustment layers. Each effect starts about 0.9 s into its act, so the clean footage shows first.

- Act 1  COLOR GRADING   - Teal & Orange fades in, then Cinegrade's Hue Shift and Saturation are keyed
- Act 2  LIGHT & BLUR    - Tilt Shift (focus pulls across the frame), Light Sweep and HDR Bloom
- Act 3  DISTORT         - Shockwave twice, RGB Split and Swirl, all keyed
- Act 4  STYLIZE         - Oil Paint, then Halftone, then Neon Edges (three effects, three shots)
- Act 5  RETRO & GLITCH  - VHS Tape, CRT, then Datamosh with film grain
- Act 6  STACK & MASK    - five effects on ONE adjustment layer, revealed by an animated rectangle wipe mask

All text is real editor text clips (slow letter reveals, Noto Sans body, Bebas Neue titles, outline + shadow, dark panel, underline).

Usage:
    python3 Dev/Promo/make_23_effects_project.py            # full run
    python3 Dev/Promo/make_23_effects_project.py --preview  # populate + contact sheet, then stop
    python3 Dev/Promo/make_23_effects_project.py --ui-test  # populate + short UI captures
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

PROJECT_NAME = "Promo_23_Effects"
h.PROJECT_NAME = PROJECT_NAME
h.OUT_DIR = os.path.join(os.path.expanduser("~"), "Documents", "SparkyEdit", PROJECT_NAME)
h.PROJECT_PATH = os.path.join(h.OUT_DIR, f"{PROJECT_NAME}.sparky")
h.ASSET_DIR = os.path.join(h.OUT_DIR, "media")
h.PREVIEW_DIR = os.path.join(h.OUT_DIR, "preview")
h.UI_OUT = os.path.join(h.CAPTURES_DIR, f"{PROJECT_NAME}_UI_60fps.mp4")
h.VID_OUT = os.path.join(h.CAPTURES_DIR, f"{PROJECT_NAME}_VideoOnly_60fps.mp4")
h.CFG_HOME = "/tmp/sparky_promo23_cfg"
OUT_DIR, PROJECT_PATH, ASSET_DIR, PREVIEW_DIR = h.OUT_DIR, h.PROJECT_PATH, h.ASSET_DIR, h.PREVIEW_DIR
W, H = h.W, h.H
h.TRACK_COUNT = 22

SOURCE_VIDEO = "/home/muhammad/Desktop/SampleVideos/cars.mp4"
VIDEO_PATH = os.path.join(ASSET_DIR, "cars.mp4")

ACT_DURS = [4.0, 4.0, 4.0, 4.5, 4.5, 4.0]
STARTS = [sum(ACT_DURS[:i]) for i in range(len(ACT_DURS))]
TOTAL = sum(ACT_DURS)
SRC_OFF = [0.0, 2.0, 4.0, 1.0, 3.0, 5.0]  # each act plays a different stretch of the 12 s clip
LEAD = 0.9  # clean footage before the effect starts

CY, AM, MG, GR = (80, 220, 255), (255, 190, 40), (255, 90, 200), (120, 255, 150)
RD = (255, 110, 110)
ACT_COL = [CY, AM, MG, GR, RD, CY]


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


# ---------------------------------------------------------------------------------------------- art (full-frame PNGs so the editor's fit-to-frame keeps them 1:1)
def panel_png(path, col):
    """Three dark panels: top-left (promo name), bottom-left (act title block), bottom-right (effect names)."""
    im = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    d = ImageDraw.Draw(im)
    for x0, y0, x1, y1 in [(30, 40, 640, 190), (30, 790, 910, 1030), (950, 905, 1890, 1030)]:
        d.rounded_rectangle([x0, y0, x1, y1], radius=22, fill=(8, 14, 24, 222), outline=col + (255,), width=3)
    im.save(path)


def uline_png(path, col):
    im = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    ImageDraw.Draw(im).rounded_rectangle([170, 922, 770, 932], radius=5, fill=col + (255,))
    im.save(path)


# ---------------------------------------------------------------------------------------------- populate script
def hexc(c):
    return "#%02X%02X%02X" % tuple(c)


def pct_x(px):
    return (px - W / 2) / W * 100.0


def pct_y(py):
    return (py - H / 2) / H * 100.0


def fmt(v):
    if isinstance(v, bool):
        return "true" if v else "false"
    if isinstance(v, (list, tuple)):
        return ", ".join(fmt(x) for x in v)
    if isinstance(v, str):
        return '"' + v + '"'
    return repr(float(v))


def fx(var, name, sets=None, keys=None):
    """C# for one effect on a clip: .Set() for fixed values and .Key() for keyframed ones (times are clip-relative)."""
    s = f'{var}.Effect("{name}")'
    for p, v in (sets or {}).items():
        s += f'.Set("{p}", {fmt(v)})'
    for p, kl in (keys or {}).items():
        for t, v in kl:
            s += f'.Key("{p}", {t:.2f}, {fmt(v)})'
    return s + ";"


def txt(var, text, track, start, dur, x, y, size, color, font, anim_dur=1.6, mode=10, slide=False, bold=True):
    t = text.replace("\\", "\\\\").replace('"', '\\"').replace("\n", "\\n")
    anim_dur = max(0.2, min(anim_dur, dur - 0.1))
    px, py = pct_x(x), pct_y(y)
    code = (f'var {var} = Sparky.Timeline.AddText("{t}", {start:.3f}, {dur:.3f}, {track}, size: {size}, color: "{hexc(color)}", bold: {str(bold).lower()}, '
            f'align: "Center", font: "{font}", outlineWidth: 5, outlineColor: "#000000", shadow: true); '
            f'{var}.Effect("transform").Set("mode3d", false).Set("position", {px:.2f}, {py:.2f}); Fade({var}, {dur:.3f});')
    if slide:
        sd = min(0.9, max(0.1, dur - 0.05))  # slide-in must end inside the clip
        code += f' {var}.Effect("transform").Animate("position", 0, new[] {{ {px - 2.0:.2f}, {py:.2f} }}, {sd:.2f}, new[] {{ {px:.2f}, {py:.2f} }}, "outCubic");'
    else:
        code += (f' {var}.Effect("text").Set("letterMode", {mode}).Set("letterOrder", 0).Set("letterOverlap", 60.0)'
                 f'.Key("letterProgress", 0.0, 0.0).Key("letterProgress", {anim_dur:.2f}, 100.0);')
    return code


TITLE, BODY = "Bebas Neue", "Noto Sans"
ACTS = {
    1: ("COLOR GRADING", "Looks and grades, keyed over time", CY, 10),  # (title, subtitle, colour, letter mode)
    2: ("LIGHT & BLUR", "Tilt-shift, light sweeps and HDR bloom", AM, 15),
    3: ("DISTORT", "Shockwaves, RGB split and swirl", MG, 11),
    4: ("STYLIZE", "Oil paint, halftone, neon edges", GR, 2),
    5: ("RETRO & GLITCH", "VHS, CRT and data-moshing", RD, 15),
    6: ("STACK & MASK", "Stack effects, reveal them with a mask", CY, 11),
}
# right-hand effect-name labels: (text, act-relative start, duration)
NAMES = {
    1: [("TEAL & ORANGE", 0.9, 1.6), ("CINEGRADE: HUE SHIFT", 2.6, 1.3)],
    2: [("TILT SHIFT", 0.9, 1.6), ("LIGHT SWEEP + HDR BLOOM", 2.6, 1.3)],
    3: [("SHOCKWAVE", 0.9, 1.6), ("RGB SPLIT + SWIRL", 2.6, 1.3)],
    4: [("OIL PAINT", 0.8, 1.4), ("HALFTONE", 2.2, 1.2), ("NEON EDGES", 3.4, 1.0)],
    5: [("VHS TAPE", 0.8, 1.4), ("CRT", 2.2, 1.2), ("DATAMOSH", 3.4, 1.0)],
    6: [("5 EFFECTS, 1 LAYER", 0.7, 1.9), ("ANIMATED MASK", 2.7, 1.2)],
}


def act_text(n):
    s, d = STARTS[n - 1], ACT_DURS[n - 1]
    title, sub, col, mode = ACTS[n]
    out = []
    out.append(txt(f"t{n}a", "EFFECTS", 11, s + 0.0, d, 335, 115, 80, (255, 255, 255), TITLE, anim_dur=1.4, mode=mode))
    out.append(txt(f"t{n}b", title, 12, s + 0.3, d - 0.3, 470, 862, 96, (255, 255, 255), TITLE, anim_dur=min(1.9, d - 0.5), mode=mode))
    out.append(txt(f"t{n}c", sub, 13, s + 0.9, d - 0.9, 470, 985, 30, col, BODY, slide=True))
    out.append(f'var u{n} = Sparky.Timeline.AddClip(a_uline{n}, 14, {s + 0.6:.3f}, {d - 0.6:.3f}); Flat(u{n}); Fade(u{n}, {d - 0.6:.3f});')
    for j, (lab, rs, rd) in enumerate(NAMES[n]):
        rd = min(rd, d - rs - 0.05)
        out.append(txt(f"nm{n}_{j}", lab, 16 + j, s + rs, rd, 1420, 968, 58, col, TITLE, anim_dur=0.8, mode=mode))
    return out


def build_script(p):
    L = [f'var a_vid = Sparky.Assets.Import("{p["video"]}");']
    for i in range(1, 7):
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
    # footage: one clip per act (a different stretch of the traffic clip each time), short fade at the act edges
    for i in range(6):
        L.append(f'var v{i + 1} = Sparky.Timeline.AddClip(a_vid, 1, {s[i]:.3f}, {d[i]:.3f}, {SRC_OFF[i]:.3f}); '
                 f'v{i + 1}.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.25, 100.0).Key("opacity", {d[i] - 0.25:.2f}, 100.0).Key("opacity", {d[i]:.2f}, 0.0);')
        L.append(f'var pn{i + 1} = Sparky.Timeline.AddClip(a_panel{i + 1}, 8, {s[i]:.3f}, {d[i]:.3f}); Flat(pn{i + 1}); Fade(pn{i + 1}, {d[i]:.3f});')

    def adj(var, act, rel, dur, track):
        return f'var {var} = Sparky.Timeline.AddAdjustment({s[act - 1] + rel:.3f}, {dur:.3f}, {track});'

    # ---- Act 1: color grading
    dur = d[0] - LEAD
    L.append(adj("c1", 1, LEAD, dur, 3))
    L.append(fx("c1", "tealorange", {"Teal Depth": 90.0, "Orange Pop": 90.0, "Contrast": 125.0}, {"Intensity": [(0.0, 0.0), (1.0, 100.0), (1.4, 100.0), (1.8, 0.0)]}))
    L.append(fx("c1", "cinegrade", {"Contrast": 118.0, "Tonemap": 100.0},
                {"Hue Shift": [(1.5, 0.0), (3.0, 150.0)], "Saturation": [(1.5, 100.0), (2.4, 190.0), (3.0, 150.0)]}))
    L.append('Log("A1_ID " + c1.Id);')

    # ---- Act 2: light & blur
    dur = d[1] - LEAD
    L.append(adj("c2", 2, LEAD, dur, 3))
    L.append(fx("c2", "tiltshift", {"Focus Band": 10.0, "Falloff": 40.0, "Saturation Pop": 45.0},
                {"Blur Amount": [(0.0, 0.0), (0.8, 100.0)], "Focus Position": [(0.0, 25.0), (2.9, 75.0)]}))
    L.append(fx("c2", "lightsweep", {"Angle": 25.0, "Width": 22.0, "Intensity": 190.0, "Softness": 60.0}, {"Position": [(1.4, -20.0), (3.0, 120.0)]}))
    L.append(fx("c2", "bloomhdr", {"Threshold": 55.0, "Spread": 140.0}, {"Intensity": [(1.2, 0.0), (2.2, 130.0)]}))
    L.append('Log("A2_ID " + c2.Id);')

    # ---- Act 3: distort
    dur = d[2] - LEAD
    L.append(adj("c3", 3, LEAD, dur, 3))
    L.append(fx("c3", "shockwave", {"Strength": 60.0, "Ring Width": 14.0, "Chromatic": 60.0, "Glow": 50.0, "Ripples": 3.0},
                {"Progress": [(0.0, 0.0), (1.5, 100.0), (1.52, 0.0)]}))
    L.append(fx("c3", "rgbsplit", {"Angle": 20.0}, {"Amount": [(1.5, 0.0), (2.2, 6.0), (3.0, 1.0)]}))
    L.append(fx("c3", "swirl", {"Radius": 70.0}, {"Angle": [(1.6, 0.0), (2.4, 240.0), (3.1, 0.0)]}))
    L.append('Log("A3_ID " + c3.Id);')

    # ---- Act 4: stylize (three effects, three shots, each its own adjustment clip)
    a4 = [(0.8, 1.4, "oilpaint"), (2.2, 1.2, "halftone"), (3.4, 1.1, "neonedges")]
    for k, (rel, dd, _) in enumerate(a4):
        L.append(adj(f"c4{k}", 4, rel, dd, 3))
    L.append(fx("c40", "oilpaint", {"Sharpness": 35.0, "Canvas Texture": 45.0}, {"Brush Radius": [(0.0, 1.0), (1.2, 7.0)]}))
    L.append(fx("c41", "halftone", {"Softness": 25.0}, {"Dot size": [(0.0, 34.0), (1.0, 9.0)], "Angle": [(0.0, 0.0), (1.1, 60.0)]}))
    L.append(fx("c42", "neonedges", {"Threshold": 18.0, "Glow": 100.0, "Background": 15.0}, {"Intensity": [(0.0, 50.0), (0.9, 190.0)], "Hue Cycle": [(0.0, 0.0), (1.0, 150.0)]}))
    L.append('Log("A4_ID " + c40.Id); Log("A4B_ID " + c41.Id); Log("A4C_ID " + c42.Id);')

    # ---- Act 5: retro & glitch
    a5 = [(0.8, 1.4), (2.2, 1.2), (3.4, 1.1)]
    for k, (rel, dd) in enumerate(a5):
        L.append(adj(f"c5{k}", 5, rel, dd, 3))
    L.append(fx("c50", "vhstape", {"Scanlines": 35.0, "Tape Wear": 45.0}, {"Chroma Bleed": [(0.0, 0.0), (1.0, 150.0)], "Tracking Noise": [(0.0, 10.0), (1.2, 85.0)]}))
    L.append(fx("c51", "crt", {"Mask": 40.0, "Flicker": 18.0}, {"Curvature": [(0.0, 0.0), (1.0, 60.0)], "Scanlines": [(0.0, 20.0), (1.0, 85.0)]}))
    L.append(fx("c52", "datamosh", {"Block Size": 32.0, "Chroma Glitch": 55.0}, {"Intensity": [(0.0, 0.0), (0.8, 90.0)], "Smear": [(0.0, 20.0), (1.0, 100.0)]}))
    L.append(fx("c52", "filmgrain", {"Amount": 30.0, "Size": 2.0}))
    L.append('Log("A5_ID " + c50.Id); Log("A5B_ID " + c51.Id); Log("A5C_ID " + c52.Id);')

    # ---- Act 6: five effects on ONE adjustment layer, revealed by an animated wipe mask
    L.append(adj("c6", 6, 0.5, d[5] - 0.5, 3))
    wipe = {"mask.mode": 1, "mask.size": [1.0, 1.15], "mask.feather": 2.0}
    wk = {"mask.center": [(0.1, [-0.48, 0.5]), (2.2, [0.50, 0.5])]}
    L.append(fx("c6", "tealorange", {"Intensity": 90.0, **wipe}, wk))
    L.append(fx("c6", "bloomhdr", {"Threshold": 60.0, "Intensity": 90.0, "Spread": 110.0, **wipe}, wk))
    L.append(fx("c6", "anamorphic", {"Threshold": 60.0, "Streak Length": 55.0, "Intensity": 120.0, **wipe}, wk))
    L.append(fx("c6", "lightsweep", {"Angle": 25.0, "Width": 20.0, "Intensity": 170.0, **wipe}, {**wk, "Position": [(0.0, -20.0), (3.4, 120.0)]}))
    L.append(fx("c6", "filmgrain", {"Amount": 25.0, **wipe}, wk))
    L.append('Log("A6_ID " + c6.Id);')

    for n in range(1, 7):
        L.extend(act_text(n))
    L.append('Log("DONE");')
    return "\n".join(L)


def write_empty_shell():
    os.makedirs(OUT_DIR, exist_ok=True)
    tracks = [{"Id": i + 1, "Index": i, "Name": f"T{i + 1}", "Kind": "Video", "Muted": False, "Solo": False, "Locked": False, "Visible": True,
               "SyncLocked": False, "Height": 44.0, "Clips": [], "Transitions": []} for i in range(h.TRACK_COUNT)]
    names = [("Color grading", "Cyan"), ("Light and blur", "Amber"), ("Distort", "Magenta"), ("Stylize", "Green"), ("Retro and glitch", "Red"), ("Stack and mask", "Cyan")]
    markers = [{"Id": i + 1, "Start": int(STARTS[i] * 60), "Name": n, "Color": c} for i, (n, c) in enumerate(names)]
    project = {"Format": "sparky", "FormatVersion": 13, "WrittenBy": "make_23_effects_project.py", "SavedAtUtc": "2026-12-16T00:00:00Z",
               "Project": {"Name": PROJECT_NAME, "ActiveTimelineId": 1}, "Assets": [],
               "Timelines": [{"Id": 1, "Name": PROJECT_NAME, "FrameRate": "Fps60", "Width": W, "Height": H, "SampleRate": 48000, "PlayheadPosition": 0,
                              "Zoom": 1.0, "ScrollOffsetX": 0.0, "ScrollOffsetY": 0.0, "Tracks": tracks, "Markers": markers}],
               "OpenTimelineIds": [1], "NextId": 400}
    with open(PROJECT_PATH, "w", encoding="utf-8") as f:
        json.dump(project, f, indent=2)


# ---------------------------------------------------------------------------------------------- UI capture
def capture_ui(ids, out_path, fps=60, scale_seconds=None):
    # Each shot selects the adjustment clip that carries the effect, so Effect Controls shows its keyframes as the playhead moves.
    parts = []
    S = STARTS
    segs = [(S[0], S[1], "A1_ID"), (S[1], S[2], "A2_ID"), (S[2], S[3], "A3_ID"),
            (S[3], S[3] + 2.2, "A4_ID"), (S[3] + 2.2, S[3] + 3.4, "A4B_ID"), (S[3] + 3.4, S[4], "A4C_ID"),
            (S[4], S[4] + 2.2, "A5_ID"), (S[4] + 2.2, S[4] + 3.4, "A5B_ID"), (S[4] + 3.4, S[5], "A5C_ID"),
            (S[5], TOTAL, "A6_ID")]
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

    p = {"video": VIDEO_PATH}
    for i, col in enumerate(ACT_COL, start=1):
        p[f"panel{i}"] = os.path.join(ASSET_DIR, f"panel{i}.png")
        p[f"uline{i}"] = os.path.join(ASSET_DIR, f"uline{i}.png")
        panel_png(p[f"panel{i}"], col)
        uline_png(p[f"uline{i}"], col)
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
        ids = {k: int(v) for k, v in re.findall(r"(A\d[A-C]?_ID) (\d+)", out)}
        print("Save:", h.tool_text(h.mcp_call("export", {"action": "save"}, timeout=30)), flush=True)
        time.sleep(1.5)

        if preview:
            h.mcp_call("export", {"action": "timeline_view", "start": 0.0, "end": TOTAL, "fit_tracks": True}, timeout=30)
            tiles = []
            for t in (1.8, 3.6, 5.7, 7.1, 9.7, 11.3, 14.0, 15.1, 18.3, 19.7, 20.7, 22.8):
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
    h.contact_sheet(h.VID_OUT, os.path.join(h.CAPTURES_DIR, "promo_23_video_only_60fps_sheet.png"), dur=TOTAL)
    h.contact_sheet(h.UI_OUT, os.path.join(h.CAPTURES_DIR, "promo_23_ui_60fps_sheet.png"), dur=TOTAL)


if __name__ == "__main__":
    main()
