#!/usr/bin/env python3
"""Master SparkyEdit promo orchestrator.

Cuts one stretch from each finished promo (Promo 01..26 video-only exports),
normalises every cut to 1920x1080 @ 60 fps, adds an intro and an outro title
card, joins everything with short crossfades (video and audio) and writes
one master MP4.

    python3 Dev/Promo/make_00_master_promo.py --preview   # contact sheet of the cut list only
    python3 Dev/Promo/make_00_master_promo.py             # full render
    python3 Dev/Promo/make_00_master_promo.py --music song.wav   # optional music bed

Edit CUTS below to change what appears and for how long. Each entry is
(promo file stem, start seconds, duration seconds, label). Keep cuts clear of
act boundaries, because most promos dip through black between acts.
"""
import argparse
import os
import shutil
import subprocess
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.abspath(os.path.join(HERE, "..", ".."))
CAP = os.path.join(REPO, "devout", "promo", "captures")
WORK = "/tmp/sparky_master_promo"
OUT = os.path.join(CAP, "SparkyEdit_Master_Promo_60fps.mp4")
OUT_UI = os.path.join(CAP, "SparkyEdit_Master_Promo_WithUI_60fps.mp4")
UI_OFFSET, UI_DUR = 0.5, 1.7   # UI shot = same promo, this far after the cut start, this long
SHEET = os.path.join(CAP, "promo_00_master_cutlist_sheet.png")

W, H, FPS = 1920, 1080, 60
XFADE = 0.35            # crossfade length between cuts
INTRO_S, OUTRO_S = 3.0, 3.5
TITLE = "SPARKYEDIT"
INTRO_SUB = "2D  ·  3D  ·  AI"
OUTRO_SUB = "ONE EDITOR"

# (file stem, start, duration, label)  -- stems are the *_VideoOnly_60fps.mp4 files
CUTS = [
    ("Promo_01_3D_Scene",          2.6, 2.3, "Unified 2D + 3D scene"),
    ("Promo_02_Particles",         2.6, 2.3, "GPU particles"),
    ("Promo_03_Physics",           2.6, 2.3, "Rigid-body physics"),
    ("Promo_04_3D_Transitions",    5.1, 2.3, "3D transitions"),
    ("Promo_05_Shader_FX",         5.1, 2.3, "Shader FX and masks"),
    ("Promo_06_Audio_Reactive",    5.1, 2.3, "Audio-reactive links"),
    ("Promo_07_Typography",        2.6, 2.3, "3D text and captions"),
    ("Promo_08_Tracking_Paths",    0.2, 2.3, "Point tracking"),
    ("Promo_09_Depth",             2.6, 2.3, "AI depth"),
    ("Promo_10_Rotoscoping",       0.2, 2.3, "AI rotoscoping"),
    ("Promo_11_Chroma_Key",        0.2, 2.3, "Chroma key"),
    ("Promo_12_Audio_Spatial",     0.2, 2.3, "3D spatial audio"),
    ("Promo_13_Custom_Worlds",     5.1, 2.3, ".spcustom live worlds"),
    ("Promo_14_CoPilot",           2.6, 2.3, "MCP co-pilot"),
    ("Promo_15_Tracking_Panel",    0.2, 2.3, "Track panel"),
    ("Promo_16_SlowMo_SpeedRamp",  0.2, 2.6, "AI slow-mo"),
    ("Promo_17_Voice_Studio",      0.3, 3.4, "Voice studio"),
    ("Promo_18_Image_Gen",         0.3, 2.5, "AI image generation"),
    ("Promo_19_Models_Rigging",    5.7, 2.2, "Models and rigging"),
    ("Promo_20_Sky_Weather",       8.1, 1.8, "Sky and weather"),
    ("Promo_21_Particles",         0.2, 2.3, "Particle library"),
    ("Promo_22_Keyframing",        4.3, 3.4, "Keyframing and easing"),
    ("Promo_23_Effects",           0.8, 3.4, "Effects"),
    ("Promo_24_Nesting",           6.6, 3.4, "Nesting and shared transforms"),
    ("Promo_25_Corner_Pin",        6.6, 3.4, "Corner pin"),
    ("Promo_26_Audio_Effects",     0.3, 3.4, "Audio effects"),
]


def run(cmd, check=True):
    r = subprocess.run(cmd, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
    if check and r.returncode != 0:
        print("COMMAND FAILED:", " ".join(cmd))
        print(r.stdout[-3000:])
        sys.exit(1)
    return r.stdout


def find_font():
    for pat in ("Bebas Neue", "Noto Sans:bold", "DejaVu Sans:bold"):
        r = subprocess.run(["fc-match", "-f", "%{file}", pat], stdout=subprocess.PIPE, text=True)
        if r.returncode == 0 and r.stdout and os.path.exists(r.stdout):
            return r.stdout
    return ""


def has_audio(path):
    out = run(["ffprobe", "-v", "error", "-select_streams", "a", "-show_entries",
               "stream=codec_type", "-of", "csv=p=0", path], check=False)
    return "audio" in out


def src(stem, kind="VideoOnly"):
    return os.path.join(CAP, f"{stem}_{kind}_60fps.mp4")


def check_inputs():
    missing = [s for s, *_ in CUTS if not os.path.exists(src(s))]
    if missing:
        print("Missing exports:", ", ".join(missing))
        sys.exit(1)
    for stem, start, dur, _ in CUTS:
        total = float(run(["ffprobe", "-v", "error", "-show_entries", "format=duration",
                           "-of", "csv=p=0", src(stem)]).strip())
        if start + dur > total + 0.02:
            print(f"{stem}: cut {start}+{dur} runs past the end ({total:.2f}s)")
            sys.exit(1)


def make_cut(i, stem, start, dur, kind="VideoOnly"):
    tag = "" if kind == "VideoOnly" else "ui"
    out = os.path.join(WORK, f"seg_{i:02d}{tag}.mp4")
    vf = (f"scale={W}:{H}:flags=lanczos:force_original_aspect_ratio=decrease,"
          f"pad={W}:{H}:(ow-iw)/2:(oh-ih)/2:color=0x080b14,setsar=1,fps={FPS},format=yuv420p")
    a_src = has_audio(src(stem, kind)) and kind == "VideoOnly"   # UI shots stay silent
    cmd = ["ffmpeg", "-y", "-v", "error", "-ss", f"{start}", "-t", f"{dur}", "-i", src(stem, kind)]
    if not a_src:
        cmd += ["-f", "lavfi", "-t", f"{dur}", "-i", "anullsrc=r=48000:cl=stereo"]
        amap = "1:a"
        af = "aresample=48000"
    else:
        amap = "0:a"
        af = (f"aresample=48000,aformat=channel_layouts=stereo,"
              f"afade=t=in:d=0.05,afade=t=out:st={max(dur-0.2,0):.3f}:d=0.2")
    cmd += ["-map", "0:v", "-map", amap, "-vf", vf, "-af", af, "-r", str(FPS),
            "-c:v", "libx264", "-preset", "medium", "-crf", "14", "-pix_fmt", "yuv420p",
            "-c:a", "aac", "-b:a", "256k", "-ar", "48000", "-ac", "2", "-shortest", out]
    run(cmd)
    return out


def make_title(name, dur, sub, font):
    out = os.path.join(WORK, f"{name}.mp4")
    ff = f":fontfile='{font}'" if font else ""
    fade = f"if(lt(t,0.6),t/0.6,if(gt(t,{dur-0.7:.2f}),({dur}-t)/0.7,1))"
    vf = (f"vignette=PI/3.2,"
          f"drawtext=text='{TITLE}'{ff}:fontcolor=white:fontsize=200:x=(w-text_w)/2:y='(h-text_h)/2-50+18*(1-min(t/1.4,1))':"
          f"alpha='{fade}':borderw=2:bordercolor=0x00d5ff@0.8,"
          f"drawtext=text='{sub}'{ff}:fontcolor=0x00d5ff:fontsize=54:x=(w-text_w)/2:y=(h/2)+110:"
          f"alpha='if(lt(t,0.9),0,min((t-0.9)/0.6,1))*{fade}'")
    run(["ffmpeg", "-y", "-v", "error",
         "-f", "lavfi", "-t", f"{dur}", "-i", f"color=c=0x080b14:s={W}x{H}:r={FPS}",
         "-f", "lavfi", "-t", f"{dur}", "-i", "anullsrc=r=48000:cl=stereo",
         "-vf", vf + ",format=yuv420p", "-r", str(FPS),
         "-c:v", "libx264", "-preset", "medium", "-crf", "14", "-pix_fmt", "yuv420p",
         "-c:a", "aac", "-b:a", "256k", "-shortest", out])
    return out


def join(segments, durations, out, music=None):
    n = len(segments)
    inputs = []
    for s in segments:
        inputs += ["-i", s]
    fc = []
    vlast, alast = "[0:v]", "[0:a]"
    elapsed = durations[0]
    for i in range(1, n):
        off = elapsed - XFADE
        fc.append(f"{vlast}[{i}:v]xfade=transition=fade:duration={XFADE}:offset={off:.3f}[v{i}]")
        fc.append(f"{alast}[{i}:a]acrossfade=d={XFADE}:c1=tri:c2=tri[a{i}]")
        vlast, alast = f"[v{i}]", f"[a{i}]"
        elapsed += durations[i] - XFADE
    maps = ["-map", vlast, "-map", alast]
    if music:
        inputs += ["-i", music]
        total = elapsed
        fc.append(f"[{n}:a]aresample=48000,aformat=channel_layouts=stereo,volume=0.55,"
                  f"afade=t=in:d=1.5,afade=t=out:st={total-2.5:.2f}:d=2.5,atrim=0:{total:.2f}[bed]")
        fc.append(f"{alast}[bed]amix=inputs=2:duration=first:dropout_transition=0:normalize=0[amix]")
        maps = ["-map", vlast, "-map", "[amix]"]
    cmd = (["ffmpeg", "-y", "-v", "error"] + inputs +
           ["-filter_complex", ";".join(fc)] + maps +
           ["-r", str(FPS), "-c:v", "libx264", "-preset", "slow", "-crf", "15",
            "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "256k", "-movflags", "+faststart", out])
    run(cmd)
    return elapsed


def contact_sheet():
    """One tile per cut (middle frame), 6 columns, labelled with the promo number."""
    os.makedirs(WORK, exist_ok=True)
    tiles = []
    for i, (stem, start, dur, label) in enumerate(CUTS, 1):
        t = os.path.join(WORK, f"tile_{i:02d}.png")
        run(["ffmpeg", "-y", "-v", "error", "-ss", f"{start + dur/2:.2f}", "-i", src(stem),
             "-frames:v", "1", "-vf", "scale=480:-1", t])
        tiles.append(t)
    cols = 6
    rows = (len(tiles) + cols - 1) // cols
    inp = []
    for t in tiles:
        inp += ["-i", t]
    layout = "|".join(f"{(k % cols) * 480}_{(k // cols) * 270}" for k in range(len(tiles)))
    run(["ffmpeg", "-y", "-v", "error"] + inp +
        ["-filter_complex", f"xstack=inputs={len(tiles)}:layout={layout}:fill=black",
         "-frames:v", "1", SHEET])
    print("Cut-list sheet:", SHEET)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--preview", action="store_true", help="only write the cut-list contact sheet")
    ap.add_argument("--music", help="optional audio file for a music bed under the whole video")
    ap.add_argument("--ui", action="store_true", help="follow each cut with a short UI-panel shot")
    ap.add_argument("--keep", action="store_true", help="keep the intermediate cuts in /tmp")
    a = ap.parse_args()

    for tool in ("ffmpeg", "ffprobe"):
        if not shutil.which(tool):
            print(f"{tool} not found"); sys.exit(1)
    check_inputs()
    for stem, start, dur, _ in CUTS:
        if not os.path.exists(src(stem, "UI")):
            print("Missing UI export:", stem); sys.exit(1)
    if os.path.isdir(WORK):
        shutil.rmtree(WORK)
    os.makedirs(WORK)

    if a.preview:
        contact_sheet()
        return

    font = find_font()
    print("Font:", font or "(ffmpeg default)")
    segs = [make_title("intro", INTRO_S, INTRO_SUB, font)]
    durs = [INTRO_S]
    for i, (stem, start, dur, label) in enumerate(CUTS, 1):
        print(f"[{i:02d}/{len(CUTS)}] {stem}  {start:.1f}s +{dur:.1f}s  {label}")
        segs.append(make_cut(i, stem, start, dur))
        durs.append(dur)
        if a.ui:
            ud = min(UI_DUR, dur)
            segs.append(make_cut(i, stem, start + UI_OFFSET, ud, kind="UI"))
            durs.append(ud)
    segs.append(make_title("outro", OUTRO_S, OUTRO_SUB, font))
    durs.append(OUTRO_S)

    out_path = OUT_UI if a.ui else OUT
    total = join(segs, durs, out_path, a.music)
    print(f"Master written: {out_path}  (~{total:.1f}s)")
    contact_sheet()
    if not a.keep:
        shutil.rmtree(WORK, ignore_errors=True)


if __name__ == "__main__":
    main()
