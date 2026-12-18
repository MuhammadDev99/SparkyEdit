#!/usr/bin/env python3
"""The master SparkyEdit promo as a real, editable SparkyEdit project (SparkyEdit_Master_Promo.sparky).

Same edit as the ffmpeg master v3 (same 90 s timeline, same segments, same score), but built on the editor's own timeline:
  track 1  score (the v3 mix: synthesized music + SFX + the narration of Promos 17 and 26)
  track 2  every cut, the hook montage, title, chapter cards, rapid-fire montage and outro, joined by real editor transitions
  track 3  editor-window inset (the same promo's UI export), track 4 its frame, tracks 5-7 text, tracks 8-33 the closing mosaic
All text is real editor text clips.

    python3 Dev/Promo/make_00_master_promo_project.py --preview   # populate + contact sheet, then stop
    python3 Dev/Promo/make_00_master_promo_project.py            # populate + render the 60 fps export
"""
import json
import os
import re
import shutil
import subprocess
import sys
import time

import numpy as np
from PIL import Image, ImageDraw, ImageFilter

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import make_23_effects_project as m  # noqa: E402  (txt helper, colours, isolated config)
import make_00_master_promo_v2 as v2  # noqa: E402
import make_00_master_promo_v3 as v3  # noqa: E402
h = m.h

PROJECT_NAME = "SparkyEdit_Master_Promo"
h.PROJECT_NAME = PROJECT_NAME
h.OUT_DIR = os.path.join(os.path.expanduser("~"), "Documents", "SparkyEdit", PROJECT_NAME)
h.PROJECT_PATH = os.path.join(h.OUT_DIR, f"{PROJECT_NAME}.sparky")
h.ASSET_DIR = os.path.join(h.OUT_DIR, "media")
h.PREVIEW_DIR = os.path.join(h.OUT_DIR, "preview")
h.VID_OUT = os.path.join(h.CAPTURES_DIR, "SparkyEdit_Master_Promo_Project_60fps.mp4")
h.CFG_HOME = "/tmp/sparky_master_project_cfg"
OUT_DIR, PROJECT_PATH, ASSET_DIR, PREVIEW_DIR = h.OUT_DIR, h.PROJECT_PATH, h.ASSET_DIR, h.PREVIEW_DIR
W, H = h.W, h.H
h.TRACK_COUNT = 40

CY, AM, MG, GR, RD = m.CY, m.AM, m.MG, m.GR, m.RD
CH_COL = [CY, AM, MG, GR, RD]
CH_NAME = ["Cyan", "Amber", "Magenta", "Green", "Cyan"]
TITLE, BODY = m.TITLE, m.BODY

# ffmpeg xfade look (used by the v3 render) -> the closest editor transition
XMAP = {"smoothleft": "slide", "circleopen": "iris", "zoomin": "zoom", "fadewhite": "diptowhite", "slideup": "slide",
        "radial": "radialwipe", "pixelize": "pixeldissolve", "hlwind": "whippan", "diagtl": "wipe", "squeezeh": "pixelate",
        "rectcrop": "barndoors", "hblur": "whippan", "vdslice": "glitch", "wipebr": "wipe", "smoothup": "slide",
        "circleclose": "iris", "distance": "refract", "coverleft": "slide", "revealright": "wipe", "dissolve": "organicdissolve",
        "fadeblack": "diptoblack", "wipetl": "wipe"}

# editor-window inset: top right, with the cut's name tag underneath
INSET_SCALE = 31.0
INSET_CX, INSET_CY = 1572.5, 204.0
TAG_Y = 398
TILE_SCALE = 308.0 / 1920.0 * 100.0


def vsrc(stem):
    return v2.src(stem)


def usrc(stem):
    return v2.src(stem, "UI")


# ---------------------------------------------------------------------------------------------- art
def bg_png(path, col, seed):
    rng = np.random.default_rng(seed)
    yy, xx = np.mgrid[0:H, 0:W]
    r = np.hypot((xx - W * 0.5) / W, (yy - H * 0.5) / H)
    glow = np.clip(1.0 - r * 1.5, 0, 1) ** 2
    c = np.array(col, float)
    img = np.array([7, 10, 20], float)[None, None, :] + glow[..., None] * (c * 0.30)
    grid = (((xx % 80) < 2) | ((yy % 80) < 2)).astype(float) * 0.05
    img += grid[..., None] * c * 0.4
    img += rng.normal(0, 2, (H, W, 1))
    Image.fromarray(np.clip(img, 0, 255).astype("uint8")).save(path)


def solid_png(path, rgba):
    Image.new("RGBA", (W, H), rgba).save(path)


def frame_png(path):
    """Rounded cyan frame + soft shadow exactly around the inset's final rectangle (595 x 308)."""
    iw, ih = round(1920 * INSET_SCALE / 100.0), round(994 * INSET_SCALE / 100.0)
    x0, y0 = round(INSET_CX - iw / 2), round(INSET_CY - ih / 2)
    sh = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    ImageDraw.Draw(sh).rounded_rectangle((x0, y0 + 12, x0 + iw, y0 + ih + 12), radius=16, fill=(0, 0, 0, 190))
    sh = sh.filter(ImageFilter.GaussianBlur(14))
    glow = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    ImageDraw.Draw(glow).rounded_rectangle((x0 - 2, y0 - 2, x0 + iw + 2, y0 + ih + 2), radius=16, outline=(0, 213, 255, 150), width=8)
    glow = glow.filter(ImageFilter.GaussianBlur(8))
    line = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    ImageDraw.Draw(line).rounded_rectangle((x0 - 1, y0 - 1, x0 + iw + 1, y0 + ih + 1), radius=16, outline=(0, 213, 255, 255), width=3)
    fr = Image.alpha_composite(Image.alpha_composite(sh, glow), line)
    hole = Image.new("L", (W, H), 255)
    ImageDraw.Draw(hole).rounded_rectangle((x0, y0, x0 + iw, y0 + ih), radius=15, fill=0)
    a = np.minimum(np.asarray(fr.split()[3]), np.asarray(hole))
    fr.putalpha(Image.fromarray(a.astype("uint8")))
    fr.save(path)


def prep_media(stems):
    p = {"v": {}, "ui": {}, "tile": {}}
    for k, stem in enumerate(stems):
        for kind, key, sp in (("VideoOnly", "v", vsrc(stem)), ("UI", "ui", usrc(stem))):
            dst = os.path.join(ASSET_DIR, f"{stem}_{kind}.mp4")
            if not os.path.isfile(dst):   # silent copies: the narration already lives in the score
                subprocess.run(["ffmpeg", "-y", "-loglevel", "error", "-i", sp, "-an", "-c:v", "copy", dst], check=True)
            p[key][stem] = dst
        st, e, _ = v3.CUTINFO[stem]
        t = min(st + e * 0.5, v2.probe_dur(vsrc(stem)) - 0.2)
        tile = os.path.join(ASSET_DIR, f"tile_{k:02d}.jpg")
        if not os.path.isfile(tile):
            subprocess.run(["ffmpeg", "-y", "-loglevel", "error", "-ss", f"{t:.2f}", "-i", vsrc(stem), "-frames:v", "1",
                            "-vf", f"scale={W}:{H}", "-q:v", "3", tile], check=True)
        p["tile"][stem] = tile
    score = os.path.join(ASSET_DIR, "master_score.wav")
    subprocess.run(["ffmpeg", "-y", "-loglevel", "error", "-i", v3.SCORE, "-af", "loudnorm=I=-14:TP=-1.5:LRA=9,alimiter=limit=0.84:level=disabled",
                    "-ar", "48000", score], check=True)
    p["score"] = score
    for name, col, seed in [("title", CY, 1), ("outro", CY, 9)] + [(f"ch{c + 1}", CH_COL[c], 20 + c) for c in range(5)]:
        p[name] = os.path.join(ASSET_DIR, f"bg_{name}.png")
        bg_png(p[name], col, seed)
    p["dim"], p["black"], p["frame"] = (os.path.join(ASSET_DIR, n) for n in ("dim.png", "black.png", "frame.png"))
    solid_png(p["dim"], (0, 0, 0, 148))
    solid_png(p["black"], (0, 0, 0, 255))
    frame_png(p["frame"])
    return p


# ---------------------------------------------------------------------------------------------- populate script
def build_script(p, segs, total):
    idx = {s: i for i, s in enumerate(v3.ALL_STEMS)}
    L = []
    for stem, i in idx.items():
        L += [f'var av{i} = Sparky.Assets.Import("{p["v"][stem]}");', f'var au{i} = Sparky.Assets.Import("{p["ui"][stem]}");',
              f'var at{i} = Sparky.Assets.Import("{p["tile"][stem]}");']
    for name in ["title", "outro", "dim", "black", "frame", "score"] + [f"ch{c}" for c in range(1, 6)]:
        L.append(f'var a_{name} = Sparky.Assets.Import("{p[name]}");')
    L.append('''
void Fade(ClipHandle c, double dur, double fi = 0.3, double fo = 0.3)
{
    c.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", fi, 100.0).Key("opacity", dur - fo, 100.0).Key("opacity", dur, 0.0);
}
void Tr(ClipHandle a, ClipHandle b, string name, double s)
{
    try { Sparky.Transitions.Between(a, b, name, s); }
    catch (System.Exception ex)
    {
        Log("TRFAIL " + name + ": " + ex.Message);
        try { Sparky.Transitions.Between(a, b, "crossdissolve", s); } catch (System.Exception ex2) { Log("TRFAIL2 " + ex2.Message); }
    }
}
''')
    cur_ci, n_main, tiles_seen = 0, 0, 0

    def new_main():
        nonlocal n_main
        n_main += 1
        return f"mc{n_main}"

    for i, s in enumerate(segs):
        k, S, e = s["kind"], s["S"], s["e"]
        if k == "hookmontage":
            for j, (stem, st) in enumerate(v2.HOOK):
                var = new_main()
                L.append(f'var {var} = Sparky.Timeline.AddClip(av{idx[stem]}, 2, {S + j * v2.BEAT:.3f}, {v2.BEAT:.3f}, {st:.3f}); '
                         f'{var}.Effect("transform").Key("scale", 0.0, 100.0).Key("scale", {v2.BEAT:.2f}, 112.0);')
                s.setdefault("first", var)
                s["last"] = var
        elif k == "title":
            var = new_main()
            L.append(f'var {var} = Sparky.Timeline.AddClip(a_title, 2, {S:.3f}, {e:.3f});')
            L.append(m.txt("tt1", "SPARKYEDIT", 5, S + 0.35, e - 0.5, 960, 470, 280, (255, 255, 255), TITLE, anim_dur=1.4, mode=10))
            L.append(m.txt("tt2", "26 FEATURES  ·  ONE EDITOR", 6, S + 1.2, e - 1.4, 960, 700, 56, CY, BODY, slide=True))
            s["first"] = s["last"] = var
        elif k == "chapter":
            cur_ci = s["ci"]
            col = CH_COL[cur_ci - 1]
            var = new_main()
            L.append(f'var {var} = Sparky.Timeline.AddClip(a_ch{cur_ci}, 2, {S:.3f}, {e:.3f});')
            L.append(m.txt(f"c{cur_ci}a", f"CHAPTER {v3.ROMAN[cur_ci - 1]}", 5, S + 0.2, e - 0.4, 960, 370, 54, col, BODY, slide=True))
            L.append(m.txt(f"c{cur_ci}b", s["cname"], 6, S + 0.3, e - 0.5, 960, 540, 190, (255, 255, 255), TITLE, anim_dur=0.9, mode=10))
            L.append(m.txt(f"c{cur_ci}c", f'{s["count"]} FEATURES', 7, S + 0.7, e - 0.8, 960, 710, 46, (225, 235, 245), BODY, slide=True))
            s["first"] = s["last"] = var
        elif k == "cut":
            stem, st = s["stem"], s["start"]
            col = CH_COL[cur_ci - 1]
            var = new_main()
            a, b = (100.0, 106.0) if i % 2 == 0 else (106.0, 100.0)
            L.append(f'var {var} = Sparky.Timeline.AddClip(av{idx[stem]}, 2, {S:.3f}, {e:.3f}, {st:.3f}); '
                     f'{var}.Effect("transform").Key("scale", 0.0, {a}).Key("scale", {e:.2f}, {b});')
            if e >= 1.4:
                di = max(e - 0.7, 0.6)
                ix, iy = m.pct_x(INSET_CX), m.pct_y(INSET_CY)
                L.append(f'var in{i} = Sparky.Timeline.AddClip(au{idx[stem]}, 3, {S + 0.35:.3f}, {di:.3f}, {st + 0.35:.3f}); '
                         f'in{i}.Effect("transform").Set("position", {ix:.2f}, {iy:.2f}).Key("scale", 0.0, 24.0).Key("scale", 0.35, {INSET_SCALE}); Fade(in{i}, {di:.3f}, 0.25, 0.25);')
                L.append(f'var fr{i} = Sparky.Timeline.AddClip(a_frame, 4, {S + 0.55:.3f}, {max(di - 0.4, 0.4):.3f}); Fade(fr{i}, {max(di - 0.4, 0.4):.3f}, 0.2, 0.2);')
                L.append(m.txt(f"tg{i}", s["label"], 5, S + 0.45, max(e - 0.9, 0.5), 1572, TAG_Y, 28, col, BODY, slide=True))
            s["first"] = s["last"] = var
        elif k == "rapid":
            for j, stem in enumerate(v3.RAPID):
                var = new_main()
                st = min(v3.CUTINFO[stem][0] + 0.4, v2.probe_dur(vsrc(stem)) - 0.6)
                L.append(f'var {var} = Sparky.Timeline.AddClip(av{idx[stem]}, 2, {S + j * v2.BEAT:.3f}, {v2.BEAT:.3f}, {st:.3f}); '
                         f'{var}.Effect("transform").Key("scale", 0.0, 100.0).Key("scale", {v2.BEAT:.2f}, 108.0);')
                s.setdefault("first", var)
                s["last"] = var
        elif k == "outro":
            var = new_main()
            L.append(f'var {var} = Sparky.Timeline.AddClip(a_outro, 2, {S:.3f}, {e:.3f});')
            rng = np.random.default_rng(5)
            rank = {int(q): r for r, q in enumerate(rng.permutation(26))}
            for q, stem in enumerate(v3.ALL_STEMS):
                if q < 24:
                    x, y = (q % 6) * 320 + 6, 90 + (q // 6) * 180 + 3
                else:
                    x, y = 640 + (q - 24) * 320 + 6, 90 + 4 * 180 + 3
                t0 = 0.15 + rank[q] * 0.07
                dur = e - t0
                L.append(f'var tl{q} = Sparky.Timeline.AddClip(at{idx[stem]}, {8 + q}, {S + t0:.3f}, {dur:.3f}); '
                         f'tl{q}.Effect("transform").Set("position", {m.pct_x(x + 154):.2f}, {m.pct_y(y + 86.5):.2f})'
                         f'.Key("scale", 0.0, 0.0).Key("scale", 0.14, {TILE_SCALE * 1.15:.2f}).Key("scale", 0.26, {TILE_SCALE:.2f}).Key("scale", {dur:.2f}, {TILE_SCALE * 1.08:.2f}); '
                         f'tl{q}.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.12, 100.0);')
            L.append(f'var dim = Sparky.Timeline.AddClip(a_dim, 34, {S + 4.4:.3f}, {e - 4.4:.3f}); '
                     f'dim.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.6, 100.0);')
            L.append(m.txt("ot1", "SPARKYEDIT", 36, S + 4.5, e - 4.5, 960, 470, 260, (255, 255, 255), TITLE, anim_dur=1.0, mode=11))
            L.append(m.txt("ot2", "ONE EDITOR.  EVERYTHING.", 37, S + 5.2, e - 5.2, 960, 680, 64, CY, BODY, slide=True))
            s["first"] = s["last"] = var
    # transitions between the first/last main clips of neighbouring segments
    for i in range(1, len(segs)):
        name, T = segs[i]["tin"]
        L.append(f'Tr({segs[i - 1]["last"]}, {segs[i]["first"]}, "{XMAP.get(name, "crossdissolve")}", {T});')
    # score, fade in from black at the start, fade out to black at the end
    L.append(f'var sc = Sparky.Timeline.AddClip(a_score, 1, 0.0, {total:.3f}); Log("SCORE_OK");')
    L.append('var bk0 = Sparky.Timeline.AddClip(a_black, 35, 0.0, 0.4); bk0.Effect("opacity").Key("opacity", 0.0, 100.0).Key("opacity", 0.4, 0.0);')
    L.append(f'var bk1 = Sparky.Timeline.AddClip(a_black, 35, {total - 1.6:.3f}, 1.6); bk1.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 1.6, 100.0);')
    L.append('Log("DONE");')
    return "\n".join(L)


def write_empty_shell(segs):
    os.makedirs(OUT_DIR, exist_ok=True)
    tracks = [{"Id": i + 1, "Index": i, "Name": f"T{i + 1}", "Kind": "Video", "Muted": False, "Solo": False, "Locked": False, "Visible": True,
               "SyncLocked": False, "Height": 32.0, "Clips": [], "Transitions": []} for i in range(h.TRACK_COUNT)]
    markers, mid = [], 1
    for s in segs:
        if s["kind"] in ("title", "chapter", "rapid", "outro"):
            name = {"title": "Title", "rapid": "Montage", "outro": "Finale"}.get(s["kind"]) or s.get("cname", "").title()
            col = CH_NAME[s["ci"] - 1] if s["kind"] == "chapter" else "Cyan"
            markers.append({"Id": mid, "Start": int(round(s["S"] * 60)), "Name": name, "Color": col})
            mid += 1
    project = {"Format": "sparky", "FormatVersion": 13, "WrittenBy": "make_00_master_promo_project.py", "SavedAtUtc": "2026-12-18T00:00:00Z",
               "Project": {"Name": PROJECT_NAME, "ActiveTimelineId": 1}, "Assets": [],
               "Timelines": [{"Id": 1, "Name": PROJECT_NAME, "FrameRate": "Fps60", "Width": W, "Height": H, "SampleRate": 48000, "PlayheadPosition": 0,
                              "Zoom": 1.0, "ScrollOffsetX": 0.0, "ScrollOffsetY": 0.0, "Tracks": tracks, "Markers": markers}],
               "OpenTimelineIds": [1], "NextId": 2000}
    with open(PROJECT_PATH, "w", encoding="utf-8") as f:
        json.dump(project, f, indent=2)


def main():
    preview = "--preview" in sys.argv
    for dd in (h.CAPTURES_DIR, ASSET_DIR, PREVIEW_DIR):
        os.makedirs(dd, exist_ok=True)
    if not os.path.isfile(v3.SCORE):
        raise SystemExit("Score missing: run make_00_master_promo_v3.py --audio-only first")
    segs, total = v3.build()
    print(f"{len(segs)} segments, {total:.1f}s", flush=True)
    p = prep_media(v3.ALL_STEMS)
    m.make_isolated_config()
    write_empty_shell(segs)
    code = build_script(p, segs, total)
    with open(os.path.join(OUT_DIR, "populate.cs.txt"), "w", encoding="utf-8") as f:
        f.write(code)

    proc = h.launch_app()
    try:
        print(f"=== Populating {PROJECT_NAME} ({len(code.splitlines())} lines) ===", flush=True)
        res = h.mcp_call("script", {"code": code}, timeout=1500)
        out = h.tool_text(res) or json.dumps(res, indent=2)
        print(out[-3000:], flush=True)
        if h.is_error(res):
            raise RuntimeError("Populate script failed")
        print("Save:", h.tool_text(h.mcp_call("export", {"action": "save"}, timeout=60)), flush=True)
        time.sleep(1.5)
        if preview:
            h.mcp_call("export", {"action": "timeline_view", "start": 0.0, "end": total, "fit_tracks": True}, timeout=30)
            tiles = []
            for t in (1.0, 3.5, 5.5, 8.5, 20.0, 38.0, 52.0, 66.0, 73.5, 78.0, 83.0, 87.5):
                r = h.mcp_call("preview", {"kind": "timeline", "time": t, "max_width": 800}, timeout=180)
                path = os.path.join(PREVIEW_DIR, f"frame_{int(t * 10):04d}.png")
                if h.frame_from(r, path):
                    tiles.append(path)
            if tiles:
                h.make_sheet(tiles, os.path.join(PREVIEW_DIR, "preview_sheet.png"))
            return
    finally:
        h.stop_app(proc)

    print("=== Rendering 60 fps export (with the score) ===", flush=True)
    proc = h.launch_app()
    try:
        name = f"{PROJECT_NAME}_60fps.mp4"
        src = os.path.expanduser(f"~/Documents/SparkyEdit/MCP Exports/{name}")
        if os.path.isfile(src):
            os.remove(src)
        print(h.tool_text(h.mcp_call("export", {"action": "start", "filename": name, "start": 0.0, "end": round(total, 3), "codec": "h264",
                                                "quality": "high", "include_audio": True}, timeout=60)), flush=True)
        deadline = time.monotonic() + 3000.0
        while time.monotonic() < deadline:
            time.sleep(2.0)
            st, _ = json.JSONDecoder().raw_decode(h.tool_text(h.mcp_call("state", {}, timeout=30)))
            if not st.get("exportRunning", True) and os.path.isfile(src) and os.path.getsize(src) > 0:
                break
        else:
            raise RuntimeError("Export timed out")
        shutil.copy2(src, h.VID_OUT)
    finally:
        h.stop_app(proc)
    print("Saved:", h.VID_OUT, flush=True)
    h.contact_sheet(h.VID_OUT, os.path.join(h.CAPTURES_DIR, "promo_00_master_project_sheet.png"), cols=4, rows=3, dur=total)


if __name__ == "__main__":
    main()
