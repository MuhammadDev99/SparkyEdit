#!/usr/bin/env python3
"""Generate and render the twenty-fourth 60 fps promo showcase: NESTING, ADJUSTMENT LAYERS & SHARED TRANSFORMS (25 s).

- Act 1  NESTING             - three separate clips become ONE sequence clip (Nest), then move, scale, turn and glow as a single clip
- Act 2  ADJUSTMENT LAYERS   - one adjustment layer grades every clip beneath it; the text above it stays clean
- Act 3  SHARED TRANSFORMS   - four clips share ONE movement (position, rotation, scale) yet keep their own layer and animation
- Act 4  PIVOT MODES         - Median pivot (turn as one) next to Individual origins (each clip turns about itself)

All text is real editor text clips (slow letter reveals, Noto Sans body, Bebas Neue titles, outline + shadow, dark panel, underline).

Usage:
    python3 Dev/Promo/make_24_nesting_project.py            # full run
    python3 Dev/Promo/make_24_nesting_project.py --preview  # populate + contact sheet, then stop
    python3 Dev/Promo/make_24_nesting_project.py --ui-test  # populate + short UI captures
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
import make_23_effects_project as m  # noqa: E402  (pure helpers: txt, fx, panel_png, uline_png, make_isolated_config)
h = m.h

PROJECT_NAME = "Promo_24_Nesting"
h.PROJECT_NAME = PROJECT_NAME
h.OUT_DIR = os.path.join(os.path.expanduser("~"), "Documents", "SparkyEdit", PROJECT_NAME)
h.PROJECT_PATH = os.path.join(h.OUT_DIR, f"{PROJECT_NAME}.sparky")
h.ASSET_DIR = os.path.join(h.OUT_DIR, "media")
h.PREVIEW_DIR = os.path.join(h.OUT_DIR, "preview")
h.UI_OUT = os.path.join(h.CAPTURES_DIR, f"{PROJECT_NAME}_UI_60fps.mp4")
h.VID_OUT = os.path.join(h.CAPTURES_DIR, f"{PROJECT_NAME}_VideoOnly_60fps.mp4")
h.CFG_HOME = "/tmp/sparky_promo24_cfg"
OUT_DIR, PROJECT_PATH, ASSET_DIR, PREVIEW_DIR = h.OUT_DIR, h.PROJECT_PATH, h.ASSET_DIR, h.PREVIEW_DIR
W, H = h.W, h.H
h.TRACK_COUNT = 22

SOURCE_VIDEO = "/home/muhammad/Desktop/SampleVideos/cars.mp4"
VIDEO_PATH = os.path.join(ASSET_DIR, "cars.mp4")

ACT_DURS = [6.25, 6.25, 6.25, 6.25]
STARTS = [sum(ACT_DURS[:i]) for i in range(len(ACT_DURS))]
TOTAL = sum(ACT_DURS)
SRC_OFF = [0.0, 2.0, 4.0, 1.0]

CY, AM, MG, GR = m.CY, m.AM, m.MG, m.GR
ACT_COL = [CY, AM, MG, GR]
TILE_COLS = [CY, AM, MG, GR]
TITLE, BODY = m.TITLE, m.BODY

ACTS = {
    1: ("NESTING", "Many clips become one sequence clip", CY, 10),
    2: ("ADJUSTMENT LAYERS", "One layer grades everything beneath it", AM, 15),
    3: ("SHARED TRANSFORMS", "One movement, shared by every member", MG, 11),
    4: ("PIVOT MODES", "Median pivot vs individual origins", GR, 2),
}
NAMES = {
    1: [("3 CLIPS", 0.7, 1.7), ("NEST = 1 CLIP", 2.8, 3.2)],
    2: [("ADJUSTMENT LAYER", 0.7, 2.2), ("EVERYTHING BELOW", 3.2, 2.8)],
    3: [("ONE GROUP", 0.7, 2.2), ("OWN ANIMATION KEPT", 3.2, 2.8)],
    4: [("MEDIAN PIVOT", 0.7, 2.6), ("INDIVIDUAL ORIGINS", 3.6, 2.4)],
}


def tile_png(path, col):
    """A full-frame transparent PNG with one rounded tile in the centre, so the editor's fit-to-frame keeps it 1:1."""
    im = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    d = ImageDraw.Draw(im)
    cx, cy, r = W // 2, H // 2, 130
    d.rounded_rectangle([cx - r, cy - r, cx + r, cy + r], radius=44, fill=col + (235,), outline=(255, 255, 255, 255), width=8)
    d.rounded_rectangle([cx - r + 34, cy - r + 34, cx + r - 34, cy + r - 34], radius=26, outline=(0, 0, 0, 120), width=6)
    d.ellipse([cx - 28, cy - 28, cx + 28, cy + 28], fill=(255, 255, 255, 230))
    im.save(path)


def act_text(n):
    s, d = STARTS[n - 1], ACT_DURS[n - 1]
    title, sub, col, mode = ACTS[n]
    out = [
        m.txt(f"t{n}a", "KEEP IT ORGANISED", 11, s + 0.0, d, 335, 115, 66, (255, 255, 255), TITLE, anim_dur=1.4, mode=mode),
        m.txt(f"t{n}b", title, 12, s + 0.3, d - 0.3, 470, 862, 96 if len(title) < 14 else 84, (255, 255, 255), TITLE, anim_dur=min(1.9, d - 0.5), mode=mode),
        m.txt(f"t{n}c", sub, 13, s + 0.9, d - 0.9, 470, 985, 30, col, BODY, slide=True),
        f'var u{n} = Sparky.Timeline.AddClip(a_uline{n}, 14, {s + 0.6:.3f}, {d - 0.6:.3f}); Flat(u{n}); Fade(u{n}, {d - 0.6:.3f});',
    ]
    for j, (lab, rs, rd) in enumerate(NAMES[n]):
        rd = min(rd, d - rs - 0.05)
        out.append(m.txt(f"nm{n}_{j}", lab, 16 + j, s + rs, rd, 1420, 968, 52, col, TITLE, anim_dur=0.8, mode=mode))
    return out


def build_script(p):
    L = [f'var a_vid = Sparky.Assets.Import("{p["video"]}");']
    for i in range(1, 5):
        L.append(f'var a_panel{i} = Sparky.Assets.Import("{p[f"panel{i}"]}");')
        L.append(f'var a_uline{i} = Sparky.Assets.Import("{p[f"uline{i}"]}");')
        L.append(f'var a_tile{i} = Sparky.Assets.Import("{p[f"tile{i}"]}");')
    L.append('''
void Flat(ClipHandle c) { c.Effect("transform").Set("mode3d", false); }
void Fade(ClipHandle c, double dur, double fi = 0.4, double fo = 0.4)
{
    c.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", fi, 100.0).Key("opacity", dur - fo, 100.0).Key("opacity", dur, 0.0);
}
ClipHandle Tile(int asset, int track, double start, double dur, double x, double y, double sc = 100.0)
{
    ClipHandle c = Sparky.Timeline.AddClip(asset == 1 ? a_tile1 : asset == 2 ? a_tile2 : asset == 3 ? a_tile3 : a_tile4, track, start, dur);
    c.Effect("transform").Set("mode3d", false).Set("position", x, y).Set("scale", sc);
    return c;
}
''')
    s, d = STARTS, ACT_DURS

    def backdrop(i, dim):
        return (f'var v{i + 1} = Sparky.Timeline.AddClip(a_vid, 1, {s[i]:.3f}, {d[i]:.3f}, {SRC_OFF[i]:.3f}); '
                f'v{i + 1}.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.3, {dim}).Key("opacity", {d[i] - 0.3:.2f}, {dim}).Key("opacity", {d[i]:.2f}, 0.0);')

    for i in range(4):
        L.append(backdrop(i, 100.0 if i == 1 else 38.0))
        L.append(f'var pn{i + 1} = Sparky.Timeline.AddClip(a_panel{i + 1}, 8, {s[i]:.3f}, {d[i]:.3f}); Flat(pn{i + 1}); Fade(pn{i + 1}, {d[i]:.3f});')

    # ---- Act 1: three separate clips (first 2.4 s) -> Nest -> one sequence clip that moves, scales, turns and glows as one
    a = s[0]
    split = 2.4
    for k, x in enumerate((-22.0, 0.0, 22.0)):
        L.append(f'var sep{k} = Tile({k + 1}, {4 + k}, {a + 0.3:.3f}, {split - 0.3:.3f}, {x}, {-4.0 + 4.0 * k}); '
                 f'sep{k}.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.4, 100.0).Key("opacity", {split - 0.5:.2f}, 100.0).Key("opacity", {split - 0.3:.2f}, 100.0);')
        L.append(f'sep{k}.Effect("transform").Key("position", 0.0, {x}, {-4.0 + 4.0 * k}).Key("position", {split - 0.3:.2f}, {x}, {4.0 - 4.0 * k});')
    for k, x in enumerate((-22.0, 0.0, 22.0)):
        L.append(f'var nm{k} = Tile({k + 1}, {4 + k}, {a + split:.3f}, {d[0] - split:.3f}, {x}, {4.0 - 4.0 * k});')
    L.append('var nest1 = Sparky.Timeline.Nest(new[] { nm0, nm1, nm2 }); Flat(nest1); nest1.SetBlendMode("Screen");')
    nd = d[0] - split
    L.append(f'nest1.Effect("transform").Key("scale", 0.0, 100.0).Key("scale", 1.2, 135.0).Key("scale", 2.4, 100.0).Key("scale", {nd:.2f}, 120.0)'
             f'.Key("rotation", 0.0, 0.0).Key("rotation", 1.4, 0.0).Key("rotation", {nd - 0.2:.2f}, 360.0)'
             f'.Key("position", 0.0, 0.0, 0.0).Key("position", 1.2, 14.0, -6.0).Key("position", 2.8, -14.0, 6.0).Key("position", {nd:.2f}, 0.0, 0.0);')
    # glow lives on an adjustment layer above the nest (effects on the nest itself composite it onto black)
    L.append(f'var glow1 = Sparky.Timeline.AddAdjustment({a + split:.3f}, {nd:.3f}, 9); glow1.Effect("deepglow").Set("Threshold", 70.0).Set("Radius", 55.0).Key("Exposure", 0.0, 0.0).Key("Exposure", 1.2, 14.0).Key("Exposure", {nd:.2f}, 6.0);')
    L.append('Log("A1_ID " + nest1.Id);')

    # ---- Act 2: two clips side by side + ONE adjustment layer above them (text sits on a higher track, so it stays clean)
    a = s[1]
    for k, (x, off) in enumerate(((-24.0, 0.0), (24.0, 3.0))):
        L.append(f'var h{k} = Sparky.Timeline.AddClip(a_vid, {2 + k}, {a:.3f}, {d[1]:.3f}, {SRC_OFF[1] + off:.3f}); h{k}.Effect("transform").Set("scale", 47.0).Set("position", {x}, -8.0);')
        L.append(f'h{k}.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.3, 100.0).Key("opacity", {d[1] - 0.3:.2f}, 100.0).Key("opacity", {d[1]:.2f}, 0.0);')
    L.append(f'var adj2 = Sparky.Timeline.AddAdjustment({a + 1.0:.3f}, {d[1] - 1.0:.3f}, 7);')
    L.append(m.fx("adj2", "tealorange", {"Teal Depth": 90.0, "Orange Pop": 90.0, "Contrast": 125.0}, {"Intensity": [(0.0, 0.0), (1.0, 100.0)]}))
    L.append(m.fx("adj2", "cinegrade", {"Contrast": 115.0, "Tonemap": 100.0}, {"Saturation": [(1.5, 100.0), (3.0, 180.0), (4.5, 120.0)], "Hue Shift": [(2.0, 0.0), (4.8, 90.0)]}))
    L.append('Log("A2_ID " + adj2.Id);')

    # ---- Act 3: four tiles share ONE movement but keep their own animation
    a = s[2]
    pos = [(-20.0, -14.0), (20.0, -14.0), (-20.0, 10.0), (20.0, 10.0)]
    for k, (x, y) in enumerate(pos):
        L.append(f'var g{k} = Tile({k + 1}, {4 + k}, {a + 0.2:.3f}, {d[2] - 0.2:.3f}, {x}, {y}, 80.0); '
                 f'g{k}.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.4, 100.0);')
        # each member keeps its OWN animation (a pulse with a different rhythm), independent of the group
        L.append(f'g{k}.Effect("transform").Key("scale", 0.0, 80.0).Key("scale", {1.0 + 0.4 * k:.2f}, 105.0).Key("scale", {2.4 + 0.4 * k:.2f}, 80.0).Key("scale", {4.0 + 0.2 * k:.2f}, 100.0).Key("scale", {d[2] - 0.2:.2f}, 80.0);')
    L.append('var grp = Sparky.SharedTransforms.Create("Frame group").Add(g0, g1, g2, g3);')
    t0 = a + 0.6
    L.append('grp.Animate("position"); grp.Animate("rotation"); grp.Animate("scale");')
    for dt, (px, py), rot, sc in ((0.0, (0.0, 0.0), 0.0, 100.0), (1.4, (12.0, -6.0), 20.0, 125.0), (2.8, (-12.0, 6.0), -15.0, 90.0), (4.4, (0.0, 0.0), 0.0, 100.0)):
        L.append(f'grp.SetPosition({px}, {py}, {t0 + dt:.3f}); grp.SetRotation({rot}, {t0 + dt:.3f}); grp.SetUniformScale({sc}, {t0 + dt:.3f});')
    L.append('Log("A3_ID " + g0.Id);')

    # ---- Act 4: median pivot (left group turns as one) vs individual origins (right group, each tile turns about itself)
    a = s[3]
    left = [(-34.0, -10.0), (-18.0, -10.0), (-26.0, 8.0)]
    right = [(18.0, -10.0), (34.0, -10.0), (26.0, 8.0)]
    for k, (x, y) in enumerate(left):
        L.append(f'var ml{k} = Tile({k + 1}, {4 + k}, {a + 0.2:.3f}, {d[3] - 0.2:.3f}, {x}, {y}, 65.0); ml{k}.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.4, 100.0);')
    for k, (x, y) in enumerate(right):
        L.append(f'var ir{k} = Tile({k + 2}, {(7, 9, 10)[k]}, {a + 0.2:.3f}, {d[3] - 0.2:.3f}, {x}, {y}, 65.0); ir{k}.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.4, 100.0);')
    L.append('var gm = Sparky.SharedTransforms.Create("Median group").Add(ml0, ml1, ml2); gm.SetPivotMode("median"); gm.SetPivot(-26.0, -4.0);')
    L.append('var gi = Sparky.SharedTransforms.Create("Individual group").Add(ir0, ir1, ir2); gi.SetPivotMode("individual");')
    t0 = a + 0.9
    for g in ("gm", "gi"):
        L.append(f'{g}.Animate("rotation");')
        for dt, rot in ((0.0, 0.0), (1.8, 180.0), (3.6, 360.0)):
            L.append(f'{g}.SetRotation({rot}, {t0 + dt:.3f});')
    L.append('Log("A4_ID " + ml0.Id); Log("A4B_ID " + ir0.Id);')

    for n in range(1, 5):
        L.extend(act_text(n))
    L.append('Log("DONE");')
    return "\n".join(L)


def write_empty_shell():
    os.makedirs(OUT_DIR, exist_ok=True)
    tracks = [{"Id": i + 1, "Index": i, "Name": f"T{i + 1}", "Kind": "Video", "Muted": False, "Solo": False, "Locked": False, "Visible": True,
               "SyncLocked": False, "Height": 44.0, "Clips": [], "Transitions": []} for i in range(h.TRACK_COUNT)]
    names = [("Nesting", "Cyan"), ("Adjustment layers", "Amber"), ("Shared transforms", "Magenta"), ("Pivot modes", "Green")]
    markers = [{"Id": i + 1, "Start": int(STARTS[i] * 60), "Name": n, "Color": c} for i, (n, c) in enumerate(names)]
    project = {"Format": "sparky", "FormatVersion": 13, "WrittenBy": "make_24_nesting_project.py", "SavedAtUtc": "2026-12-16T00:00:00Z",
               "Project": {"Name": PROJECT_NAME, "ActiveTimelineId": 1}, "Assets": [],
               "Timelines": [{"Id": 1, "Name": PROJECT_NAME, "FrameRate": "Fps60", "Width": W, "Height": H, "SampleRate": 48000, "PlayheadPosition": 0,
                              "Zoom": 1.0, "ScrollOffsetX": 0.0, "ScrollOffsetY": 0.0, "Tracks": tracks, "Markers": markers}],
               "OpenTimelineIds": [1], "NextId": 400}
    with open(PROJECT_PATH, "w", encoding="utf-8") as f:
        json.dump(project, f, indent=2)


def capture_ui(ids, out_path, fps=60, scale_seconds=None):
    """Each shot selects a clip that carries the feature, so Effect Controls shows the nest / adjustment / shared-transform card as the playhead moves."""
    parts = []
    S = STARTS
    segs = [(S[0], S[1], "A1_ID"), (S[1], S[2], "A2_ID"), (S[2], S[3], "A3_ID"),
            (S[3], S[3] + 3.1, "A4_ID"), (S[3] + 3.1, TOTAL, "A4B_ID")]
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
        p[f"tile{i}"] = os.path.join(ASSET_DIR, f"tile{i}.png")
        m.panel_png(p[f"panel{i}"], col)
        m.uline_png(p[f"uline{i}"], col)
        tile_png(p[f"tile{i}"], TILE_COLS[i - 1])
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
        ids = {k: int(v) for k, v in re.findall(r"(A\d[A-C]?_ID) (\d+)", out)}
        print("Save:", h.tool_text(h.mcp_call("export", {"action": "save"}, timeout=30)), flush=True)
        time.sleep(1.5)

        if preview:
            h.mcp_call("export", {"action": "timeline_view", "start": 0.0, "end": TOTAL, "fit_tracks": True}, timeout=30)
            tiles = []
            for t in (1.5, 3.4, 5.6, 7.6, 9.5, 12.0, 14.0, 16.0, 18.4, 20.4, 22.4, 24.2):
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
    h.contact_sheet(h.VID_OUT, os.path.join(h.CAPTURES_DIR, "promo_24_video_only_60fps_sheet.png"), dur=TOTAL)
    h.contact_sheet(h.UI_OUT, os.path.join(h.CAPTURES_DIR, "promo_24_ui_60fps_sheet.png"), dur=TOTAL)


if __name__ == "__main__":
    main()
