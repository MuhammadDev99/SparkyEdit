#!/usr/bin/env python3
"""Master SparkyEdit promo v3: chapters, picture-in-picture editor inset, rapid-fire montage, feature mosaic.

    python3 Dev/Promo/make_00_master_promo_v3.py               # full render
    python3 Dev/Promo/make_00_master_promo_v3.py --audio-only  # just the score wav
    python3 Dev/Promo/make_00_master_promo_v3.py --music my.wav

Built on make_00_master_promo_v2.py (same 120 BPM grid, synthesized score, ffmpeg xfade chain).
New in v3:
  * 5 chapters, each with an animated title card
  * every feature cut gets a rounded editor (UI) window sliding in, taken from the same promo's UI export
  * RGB-split glitch pulse on every cut, grain, and a progress bar along the bottom
  * a 16-clip rapid-fire montage with a riser and drop
  * a closing mosaic of all 26 features popping in on a rising arpeggio, then the title
"""
import argparse
import os
import shutil
import subprocess
import sys

import numpy as np

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import make_00_master_promo_v2 as v2
from make_00_master_promo_v2 import (W, H, FPS, SR, BEAT, CAP, run, find_font, src, probe_dur, textfile,
                                     X264, add, clap, hat, pluck, impact, riser)

WORK = "/tmp/sparky_master_v3"
OUT = os.path.join(CAP, "SparkyEdit_Master_Promo_v3_60fps.mp4")
SCORE = os.path.join(CAP, "SparkyEdit_Master_Promo_v3_score.wav")
SHEET = os.path.join(CAP, "promo_00_master_v3_sheet.png")
TITLE = "SPARKYEDIT"

CUTINFO = {stem: (st, e, label) for stem, st, e, label in v2.CUTS}

CHAPTERS = [
    ("CREATE IN 3D", ["Promo_01_3D_Scene", "Promo_03_Physics", "Promo_19_Models_Rigging",
                      "Promo_20_Sky_Weather", "Promo_13_Custom_Worlds", "Promo_04_3D_Transitions"]),
    ("MOTION & CONTROL", ["Promo_22_Keyframing", "Promo_06_Audio_Reactive", "Promo_08_Tracking_Paths",
                          "Promo_15_Tracking_Panel", "Promo_25_Corner_Pin", "Promo_24_Nesting"]),
    ("LOOKS & EFFECTS", ["Promo_05_Shader_FX", "Promo_23_Effects", "Promo_07_Typography",
                         "Promo_02_Particles", "Promo_21_Particles", "Promo_11_Chroma_Key"]),
    ("AI BUILT IN", ["Promo_09_Depth", "Promo_10_Rotoscoping", "Promo_18_Image_Gen",
                     "Promo_16_SlowMo_SpeedRamp", "Promo_14_CoPilot"]),
    ("SOUND", ["Promo_17_Voice_Studio", "Promo_12_Audio_Spatial", "Promo_26_Audio_Effects"]),
]
CH_TRANS = [("fadeblack", .5), ("circleopen", .5), ("wipetl", .5), ("zoomin", .5), ("radial", .5)]
ROMAN = ["I", "II", "III", "IV", "V"]
ALL_STEMS = [s for _, ss in CHAPTERS for s in ss]
RAPID = ["Promo_02_Particles", "Promo_05_Shader_FX", "Promo_09_Depth", "Promo_10_Rotoscoping",
         "Promo_11_Chroma_Key", "Promo_13_Custom_Worlds", "Promo_19_Models_Rigging", "Promo_20_Sky_Weather",
         "Promo_21_Particles", "Promo_23_Effects", "Promo_24_Nesting", "Promo_25_Corner_Pin",
         "Promo_06_Audio_Reactive", "Promo_14_CoPilot", "Promo_18_Image_Gen", "Promo_22_Keyframing"]
OUTRO_LEN = 8.0
TILE_W, TILE_H = 308, 173
INSET_W, INSET_H = 600, 310


def build():
    segs = [dict(kind="hookmontage", stem="", e=len(v2.HOOK) * BEAT, tin=None, label=None),
            dict(kind="title", stem="", e=4.0, tin=("fadewhite", 0.5), label=None)]
    ti = n = 0
    for ci, (cname, stems) in enumerate(CHAPTERS, 1):
        segs.append(dict(kind="chapter", stem="", e=2.0, tin=CH_TRANS[ci - 1], label=None,
                         cname=cname, ci=ci, count=len(stems)))
        for j, stem in enumerate(stems):
            n += 1
            st, e, label = CUTINFO[stem]
            tr = ("slideleft", 0.4) if j == 0 else v2.TRANS[ti % len(v2.TRANS)]
            if j > 0:
                ti += 1
            segs.append(dict(kind="cut", stem=stem, start=st, e=e, label=f"{n:02d}  {label.upper()}", tin=tr))
    segs.append(dict(kind="rapid", stem="", e=len(RAPID) * BEAT, tin=("zoomin", 0.4), label=None))
    segs.append(dict(kind="outro", stem="", e=OUTRO_LEN, tin=("fadewhite", 0.4), label=None))
    t = 0.0
    for s in segs:
        s["S"] = t
        t += s["e"]
    for i, s in enumerate(segs):
        s["head"] = (s["tin"][1] / 2) if s["tin"] else 0.0
        s["tail"] = (segs[i + 1]["tin"][1] / 2) if i + 1 < len(segs) else 0.0
        s["d"] = s["e"] + s["head"] + s["tail"]
    return segs, t


# ------------------------------------------------------------------ audio extras on top of the v2 score
_orig_score = v2.build_score


def build_score_v3(segs, total):
    s2 = [dict(s, kind="cut") if s["kind"] in ("chapter", "rapid") else dict(s) for s in segs]
    music, bus, sfx = _orig_score(s2, total)
    c, h = clap(), hat()
    R = next(s for s in segs if s["kind"] == "rapid")
    O = next(s for s in segs if s["kind"] == "outro")
    add(sfx, riser(2.0), R["S"] - 2.0, 0.9)
    add(music, impact(1.4), R["S"], 0.9)
    for b in range(int(R["e"] / BEAT)):
        add(music, c, R["S"] + b * BEAT, 0.45)
        for q in range(4):
            add(music, h, R["S"] + b * BEAT + q * BEAT / 4, 0.55 if q % 2 else 0.8)
    for s in segs:
        if s["kind"] == "chapter":
            add(music, impact(1.0), s["S"], 0.55)
    rng = np.random.default_rng(5)
    order = rng.permutation(26)
    pent = [220.0, 261.63, 329.63, 392.0, 440.0]
    t0 = O["S"] - O["head"]
    for rank, k in enumerate(order):
        f = pent[rank % 5] * (2 if rank >= 10 else 1) * (2 if rank >= 20 else 1)
        add(bus, pluck(f), t0 + 0.15 + rank * 0.07 + 0.0, 2.0, pan=(-0.5 if rank % 2 else 0.5))
    add(music, impact(2.0), t0 + 4.4, 0.9)
    return music, bus, sfx


# ------------------------------------------------------------------ helpers
def bright(stem, t):
    from PIL import Image
    p = os.path.join(WORK, "probe.png")
    run(["ffmpeg", "-y", "-v", "error", "-ss", f"{t:.2f}", "-i", src(stem), "-frames:v", "1",
         "-vf", "scale=96:-1", p])
    return float(np.asarray(Image.open(p).convert("L")).mean())


def pick_start(stem, fracs, need):
    dur = probe_dur(src(stem))
    for fr in fracs:
        t = min(fr * dur, dur - need - 0.1)
        if bright(stem, t + 0.25) > 30:
            return t
    return min(fracs[0] * dur, dur - need - 0.1)


def make_inset_assets():
    from PIL import Image, ImageDraw, ImageFilter
    iw, ih, m = INSET_W, INSET_H, 40
    fw, fh = iw + 2 * m, ih + 2 * m
    mask = Image.new("L", (iw, ih), 0)
    ImageDraw.Draw(mask).rounded_rectangle((0, 0, iw - 1, ih - 1), radius=20, fill=255)
    mask_p = os.path.join(WORK, "inset_mask.png"); mask.save(mask_p)
    sh = Image.new("RGBA", (fw, fh), (0, 0, 0, 0))
    ImageDraw.Draw(sh).rounded_rectangle((m, m + 14, m + iw, m + ih + 14), radius=22, fill=(0, 0, 0, 200))
    sh = sh.filter(ImageFilter.GaussianBlur(16))
    sh_p = os.path.join(WORK, "inset_shadow.png"); sh.save(sh_p)
    glow = Image.new("RGBA", (fw, fh), (0, 0, 0, 0))
    ImageDraw.Draw(glow).rounded_rectangle((m - 2, m - 2, m + iw + 2, m + ih + 2), radius=22,
                                           outline=(0, 213, 255, 170), width=9)
    glow = glow.filter(ImageFilter.GaussianBlur(9))
    line = Image.new("RGBA", (fw, fh), (0, 0, 0, 0))
    ImageDraw.Draw(line).rounded_rectangle((m - 1, m - 1, m + iw, m + ih), radius=21,
                                           outline=(0, 213, 255, 255), width=3)
    fr = Image.alpha_composite(glow, line)
    inner = Image.new("L", (fw, fh), 255)
    ImageDraw.Draw(inner).rounded_rectangle((m, m, m + iw - 1, m + ih - 1), radius=20, fill=0)
    a = np.minimum(np.asarray(fr.split()[3]), np.asarray(inner))
    fr.putalpha(Image.fromarray(a.astype("uint8")))
    fr_p = os.path.join(WORK, "inset_frame.png"); fr.save(fr_p)
    return dict(mask=mask_p, shadow=sh_p, frame=fr_p)


# ------------------------------------------------------------------ segment makers
def make_montage(name, i0, s, clips, font, totals):
    """clips: list of (stem, start). Hard cuts every beat; first/last clips carry the transition overlap."""
    files = []
    for j, (stem, st) in enumerate(clips):
        head = s["head"] if j == 0 else 0.0
        tail = s["tail"] if j == len(clips) - 1 else 0.0
        seg = dict(kind="hook", stem=stem, start=st, e=BEAT, label=None, head=head, tail=tail,
                   d=BEAT + head + tail)
        files.append(v2.make_cut(i0 + j, seg, font, totals))
    lst = os.path.join(WORK, f"{name}_list.txt")
    with open(lst, "w") as f:
        for p in files:
            f.write(f"file '{p}'\n")
    out = os.path.join(WORK, f"{name}.mp4")
    run(["ffmpeg", "-y", "-v", "error", "-f", "concat", "-safe", "0", "-i", lst, "-c", "copy", out])
    return out


def make_chapter(i, s, font, cname, ci, count):
    d, h = s["d"], s["head"]
    out = os.path.join(WORK, f"chapter_{ci}.mp4")
    ff = f":fontfile='{font}'" if font else ""
    t_tag = textfile(f"ch{ci}_t", f"CHAPTER {ROMAN[ci - 1]}")
    t_nm = textfile(f"ch{ci}_n", cname)
    t_ct = textfile(f"ch{ci}_c", f"{count} FEATURES")

    def ease(a, dur):
        return f"(1-pow(1-min(max((t-{h + a:.3f})/{dur},0),1),3))"

    def fade(a, dur=0.25):
        return f"min(max((t-{h + a:.3f})/{dur},0),1)"
    zoom = f"(1+0.06*t/{d:.3f})"
    fc = (f"color=c=0x070a14:s={W}x{H}:r={FPS},noise=alls=5:allf=t,format=yuv420p,"
          f"drawtext=textfile='{t_tag}'{ff}:fontcolor=0x00d5ff:fontsize=56:x=(w-text_w)/2:y=h/2-215:"
          f"alpha='{fade(0.0)}',"
          f"drawtext=textfile='{t_nm}'{ff}:fontcolor=white:fontsize=190:borderw=3:bordercolor=0x00d5ff@0.9:"
          f"x='(w-text_w)/2-280*(1-{ease(0.05, 0.55)})':y=(h-text_h)/2-30:alpha='{fade(0.05, 0.2)}',"
          f"drawtext=textfile='{t_ct}'{ff}:fontcolor=0xa9b8d6:fontsize=58:x=(w-text_w)/2:y=h/2+135:"
          f"alpha='{fade(0.45, 0.3)}'[t0];"
          f"color=c=0x00d5ff:s=1000x8:r={FPS},format=yuv420p[bar];"
          f"[t0][bar]overlay=x='-1000+((W-1000)/2+1000)*{ease(0.2, 0.5)}':y=618[t1];"
          f"[t1]split[a][b];[b]gblur=sigma=26[g];[a][g]blend=all_mode=screen:all_opacity=0.7,"
          f"scale=w='trunc({W}*{zoom}/2)*2':h='trunc({H}*{zoom}/2)*2':eval=frame,crop={W}:{H},"
          f"vignette=PI/3.5,format=yuv420p[v]")
    run(["ffmpeg", "-y", "-v", "error", "-t", f"{d:.3f}", "-filter_complex", fc, "-map", "[v]",
         "-r", str(FPS)] + X264 + [out])
    return out


def make_cut_pip(i, s, font, totals, assets):
    d, h, tl = s["d"], s["head"], s["tail"]
    out = os.path.join(WORK, f"seg_{i:02d}.mp4")
    vp, up = src(s["stem"]), src(s["stem"], "UI")
    totals.setdefault((s["stem"], "V"), probe_dur(vp))
    totals.setdefault((s["stem"], "UI"), probe_dur(up))
    st = max(s["start"] - h, 0.0)
    stv = max(min(st, totals[(s["stem"], "V")] - d - 0.03), 0.0)
    stu = max(min(st, totals[(s["stem"], "UI")] - d - 0.03), 0.0)
    amt = 0.06
    f = f"(1+{amt}*t/{d:.3f})" if i % 2 == 0 else f"({1 + amt}-{amt}*t/{d:.3f})"
    a0, a1 = h + 0.2, d - tl - 0.3
    lf = textfile(f"lbl_{i:02d}", s["label"])
    ff = f":fontfile='{font}'" if font else ""
    ease_l = f"(1-pow(1-min(max((t-{a0:.3f})/0.4,0),1),3))"
    main = (f"[0:v]scale={W}:{H}:flags=lanczos:force_original_aspect_ratio=decrease,"
            f"pad={W}:{H}:(ow-iw)/2:(oh-ih)/2:color=0x080b14,setsar=1,fps={FPS},"
            f"scale=w='trunc({W}*{f}/2)*2':h='trunc({H}*{f}/2)*2':eval=frame:flags=bilinear,crop={W}:{H},"
            f"eq=contrast=1.06:saturation=1.12,"
            f"rgbashift=rh=-9:bh=9:enable='between(t,{max(h - 0.07, 0):.3f},{h + 0.13:.3f})',"
            f"drawtext=textfile='{lf}'{ff}:fontcolor=0x00d5ff:fontsize=34:borderw=0:box=1:"
            f"boxcolor=0x070a14@0.7:boxborderw=14:y=44:x='w-(text_w+62)*{ease_l}':"
            f"alpha='if(lt(t,{a0:.3f}),0,if(gt(t,{a1:.3f}),max(0,1-(t-{a1:.3f})/0.2),1))'[m]")
    p0, p1 = h + 0.6, d - tl - 0.4
    ein = f"(1-pow(1-min(max((t-{p0:.3f})/0.45,0),1),3))"
    eout = f"pow(min(max((t-{p1:.3f})/0.35,0),1),3)"
    xf = W - INSET_W - 60
    X = f"({xf}+({W}-{xf}+60)*((1-{ein})+{eout}))"
    Y = H - INSET_H - 70
    fc = (main + ";"
          f"[1:v]scale={INSET_W}:{INSET_H}:flags=lanczos,setsar=1,fps={FPS},format=rgba[u0];"
          f"[2:v]format=gray[mk];[u0][mk]alphamerge[u];"
          f"[m][3:v]overlay=x='{X}-40':y={Y - 40}[o0];"
          f"[o0][u]overlay=x='{X}':y={Y}[o1];"
          f"[o1][4:v]overlay=x='{X}-40':y={Y - 40},format=yuv420p[v]")
    cmd = ["ffmpeg", "-y", "-v", "error",
           "-ss", f"{stv:.3f}", "-t", f"{d:.3f}", "-i", vp,
           "-ss", f"{stu:.3f}", "-t", f"{d:.3f}", "-i", up]
    for key in ("mask", "shadow", "frame"):
        cmd += ["-loop", "1", "-framerate", str(FPS), "-t", f"{d:.3f}", "-i", assets[key]]
    cmd += ["-filter_complex", fc, "-map", "[v]", "-r", str(FPS)] + X264 + [out]
    run(cmd)
    return out


def make_outro(i, s, font, tiles):
    d, h = s["d"], s["head"]
    out = os.path.join(WORK, "outro.mp4")
    ff = f":fontfile='{font}'" if font else ""
    mt = textfile("o_main", TITLE)
    sb = textfile("o_sub", "ONE EDITOR.  EVERYTHING.")
    rng = np.random.default_rng(5)
    order = rng.permutation(26)
    rank = {int(k): r for r, k in enumerate(order)}
    cmd = ["ffmpeg", "-y", "-v", "error"]
    parts = [f"color=c=0x070a14:s={W}x{H}:r={FPS},noise=alls=4:allf=t,format=yuv420p[b0]"]
    for k, (stem, t0) in enumerate(tiles):
        cmd += ["-ss", f"{t0:.3f}", "-t", "2.6", "-i", src(stem)]
        tp = h + 0.15 + rank[k] * 0.07
        if k < 24:
            x, y = (k % 6) * 320 + 6, 90 + (k // 6) * 180 + 3
        else:
            x, y = 640 + (k - 24) * 320 + 6, 90 + 4 * 180 + 3
        parts.append(f"[{k}:v]fps={FPS},scale={TILE_W}:{TILE_H}:flags=bilinear,setpts=PTS-STARTPTS,"
                     f"trim=end_frame=140,setpts=PTS-STARTPTS,loop=loop=-1:size=140:start=0,"
                     f"setpts=N/({FPS}*TB),format=rgba,fade=t=in:st={tp:.3f}:d=0.14:alpha=1[t{k}]")
        parts.append(f"[b{k}][t{k}]overlay=x={x}:y={y}:format=auto[b{k + 1}]")
    T1 = h + 4.4
    zoom = f"(1+0.05*t/{d:.3f})"
    parts.append(
        f"[b26]split[a][bb];[bb]gblur=sigma=22[g];[a][g]blend=all_mode=screen:all_opacity=0.35,"
        f"eq=brightness='-0.58*min(max((t-{T1:.2f})/0.6,0),1)':eval=frame,"
        f"drawtext=textfile='{mt}'{ff}:fontcolor=white:fontsize=250:borderw=3:bordercolor=0x00d5ff@0.9:"
        f"x=(w-text_w)/2:y=(h-text_h)/2-50:alpha='min(max((t-{T1 + 0.1:.2f})/0.15,0),1)',"
        f"drawtext=textfile='{sb}'{ff}:fontcolor=0x00d5ff:fontsize=64:x=(w-text_w)/2:y=h/2+130:"
        f"alpha='min(max((t-{T1 + 0.6:.2f})/0.5,0),1)',"
        f"scale=w='trunc({W}*{zoom}/2)*2':h='trunc({H}*{zoom}/2)*2':eval=frame,crop={W}:{H},"
        f"vignette=PI/3.5,format=yuv420p[v]")
    cmd += ["-filter_complex", ";".join(parts), "-map", "[v]", "-t", f"{d:.3f}", "-r", str(FPS)] + X264 + [out]
    run(cmd)
    return out


def join_video(segs, files, total, out):
    inputs = []
    for fp in files:
        inputs += ["-i", fp]
    fc, last = [], "[0:v]"
    for i in range(1, len(files)):
        name, T = segs[i]["tin"]
        off = segs[i]["S"] - T / 2
        fc.append(f"{last}[{i}:v]xfade=transition={name}:duration={T}:offset={off:.3f}[v{i}]")
        last = f"[v{i}]"
    chap0 = next(s["S"] for s in segs if s["kind"] == "chapter")
    outro = next(s["S"] for s in segs if s["kind"] == "outro")
    fc.append(f"{last}eq=brightness='0.045*exp(-9*mod(t,{BEAT}))':eval=frame,format=yuv420p[g]")
    fc.append(f"color=c=0x00d5ff:s={W}x6:r={FPS},format=yuv420p[bar]")
    fc.append(f"[g][bar]overlay=x='-w+w*t/{total:.3f}':y='H-h':shortest=1:enable='between(t,{chap0:.2f},{outro:.2f})'[o]")
    fc.append(f"[o]fade=t=in:st=0:d=0.3,fade=t=out:st={total - 1.6:.2f}:d=1.6,format=yuv420p[vout]")
    run(["ffmpeg", "-y", "-v", "error", "-nostats", "-progress", "/tmp/master_v3.progress"] + inputs +
        ["-filter_complex", ";".join(fc), "-map", "[vout]", "-r", str(FPS), "-t", f"{total:.3f}",
         "-c:v", "libx264", "-preset", "medium", "-crf", "15", "-pix_fmt", "yuv420p", "-an", out])


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--audio-only", action="store_true")
    ap.add_argument("--music")
    ap.add_argument("--resume", action="store_true", help="reuse rendered segments in the work dir, redo the join")
    a = ap.parse_args()
    for tool in ("ffmpeg", "ffprobe"):
        if not shutil.which(tool):
            print(f"{tool} not found"); sys.exit(1)
    need = set(ALL_STEMS) | set(RAPID) | {s for s, _ in v2.HOOK}
    missing = [s for s in need if not os.path.exists(src(s))] + \
              [s for s in ALL_STEMS if not os.path.exists(src(s, "UI"))]
    if missing:
        print("Missing exports:", ", ".join(sorted(set(missing)))); sys.exit(1)
    if os.path.isdir(WORK) and not a.resume:
        shutil.rmtree(WORK)
    os.makedirs(WORK, exist_ok=True)
    v2.WORK = WORK
    segs, total = build()
    print(f"{len(segs)} segments, {total:.1f}s")
    v2.build_score = build_score_v3
    print("Synthesizing score + SFX ...")
    audio = v2.mix_audio(segs, total, False, a.music)
    v2.write_wav(SCORE, audio)
    print("Score:", SCORE)
    if a.audio_only:
        return
    font = find_font()
    assets = make_inset_assets()
    totals, files = {}, []
    for i, s in enumerate(segs):
        k = s["kind"]
        if a.resume:
            fn = {"hookmontage": "hookm.mp4", "title": "title.mp4", "rapid": "rapidm.mp4", "outro": "outro.mp4",
                  "chapter": f"chapter_{s.get('ci', 0)}.mp4", "cut": f"seg_{i:02d}.mp4"}[k]
            files.append(os.path.join(WORK, fn))
            continue
        print(f"[{i:02d}] {k:11s} {s.get('stem', '')} {s['e']:.1f}s", flush=True)
        if k == "hookmontage":
            files.append(make_montage("hookm", 200, s, v2.HOOK, font, totals))
        elif k == "title":
            files.append(v2.make_title("title", s, font, TITLE, "26 FEATURES  ·  ONE EDITOR", True))
        elif k == "chapter":
            files.append(make_chapter(i, s, font, s["cname"], s["ci"], s["count"]))
        elif k == "cut":
            files.append(make_cut_pip(i, s, font, totals, assets))
        elif k == "rapid":
            clips = [(stem, pick_start(stem, (0.7, 0.6, 0.85, 0.45, 0.3), s["d"])) for stem in RAPID]
            files.append(make_montage("rapidm", 300, s, clips, font, totals))
        elif k == "outro":
            tiles = [(stem, pick_start(stem, (0.62 - 0.03 * (n % 5), 0.45, 0.8, 0.3), 2.7))
                     for n, stem in enumerate(ALL_STEMS)]
            files.append(make_outro(i, s, font, tiles))
    print("Joining with transitions ...", flush=True)
    vtmp = os.path.join(WORK, "video_only.mp4")
    join_video(segs, files, total, vtmp)
    run(["ffmpeg", "-y", "-v", "error", "-i", vtmp, "-i", SCORE, "-map", "0:v", "-map", "1:a",
         "-c:v", "copy", "-af", "loudnorm=I=-14:TP=-1.5:LRA=9,alimiter=limit=0.84:level=disabled",
         "-c:a", "aac", "-b:a", "256k", "-ar", "48000", "-movflags", "+faststart",
         "-t", f"{total:.3f}", OUT])
    print("Master written:", OUT)
    v2.contact_sheet(OUT, total, SHEET)


if __name__ == "__main__":
    main()
