#!/usr/bin/env python3
"""Master SparkyEdit promo v2: beat-synced edit, fancy transitions, synthesized score + SFX.

    python3 Dev/Promo/make_00_master_promo_v2.py              # full render
    python3 Dev/Promo/make_00_master_promo_v2.py --ui         # also intercut editor (UI) shots
    python3 Dev/Promo/make_00_master_promo_v2.py --audio-only # just write the score wav
    python3 Dev/Promo/make_00_master_promo_v2.py --music my.wav   # use your own track instead of the synth score

Everything sits on a 120 BPM grid (one beat = 0.5 s). Every cut lands on a beat, every
transition is centred on one, and the score is generated on the same grid, so picture and
sound stay locked. No third-party audio is used: the music is synthesized in numpy.
"""
import argparse
import os
import shutil
import subprocess
import sys
import wave

import numpy as np

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
REPO = os.path.abspath(os.path.join(HERE, "..", ".."))
CAP = os.path.join(REPO, "devout", "promo", "captures")
WORK = "/tmp/sparky_master_v2"
OUT = os.path.join(CAP, "SparkyEdit_Master_Promo_v2_60fps.mp4")
OUT_UI = os.path.join(CAP, "SparkyEdit_Master_Promo_v2_WithUI_60fps.mp4")
SCORE = os.path.join(CAP, "SparkyEdit_Master_Promo_v2_score.wav")

W, H, FPS, SR = 1920, 1080, 60, 48000
BPM = 120
BEAT = 60.0 / BPM          # 0.5 s
TITLE = "SPARKYEDIT"

# (file stem, start second of the best moment, beat-aligned length in seconds, label)
CUTS = [
    ("Promo_01_3D_Scene",          2.6, 2.0, "Unified 2D + 3D scene"),
    ("Promo_02_Particles",         2.6, 2.0, "GPU particles"),
    ("Promo_03_Physics",           2.6, 2.0, "Rigid-body physics"),
    ("Promo_04_3D_Transitions",    5.1, 2.0, "3D transitions"),
    ("Promo_05_Shader_FX",         5.1, 2.0, "Shader FX and masks"),
    ("Promo_06_Audio_Reactive",    5.1, 2.0, "Audio-reactive links"),
    ("Promo_07_Typography",        2.6, 2.0, "3D text and captions"),
    ("Promo_08_Tracking_Paths",    0.2, 2.0, "Point tracking"),
    ("Promo_09_Depth",             2.6, 2.0, "AI depth"),
    ("Promo_10_Rotoscoping",       0.2, 2.0, "AI rotoscoping"),
    ("Promo_11_Chroma_Key",        0.2, 2.0, "Chroma key"),
    ("Promo_12_Audio_Spatial",     0.2, 2.0, "3D spatial audio"),
    ("Promo_13_Custom_Worlds",     5.1, 2.0, ".spcustom live worlds"),
    ("Promo_14_CoPilot",           2.6, 2.0, "MCP co-pilot"),
    ("Promo_15_Tracking_Panel",    0.2, 2.0, "Track panel"),
    ("Promo_16_SlowMo_SpeedRamp",  0.2, 2.5, "AI slow-mo"),
    ("Promo_17_Voice_Studio",      0.3, 3.0, "Voice studio"),
    ("Promo_18_Image_Gen",         0.3, 2.0, "AI image generation"),
    ("Promo_19_Models_Rigging",    5.7, 2.0, "Models and rigging"),
    ("Promo_20_Sky_Weather",       8.1, 1.5, "Sky and weather"),
    ("Promo_21_Particles",         0.2, 2.0, "Particle library"),
    ("Promo_22_Keyframing",        4.3, 2.5, "Keyframing and easing"),
    ("Promo_23_Effects",           0.8, 2.5, "Effects"),
    ("Promo_24_Nesting",           6.6, 2.5, "Nesting and shared transforms"),
    ("Promo_25_Corner_Pin",        6.6, 2.5, "Corner pin"),
    ("Promo_26_Audio_Effects",     0.3, 3.0, "Audio effects"),
]
# 0.5 s flash cuts for the opening hook (stem, start second)
HOOK = [("Promo_05_Shader_FX", 6.0), ("Promo_09_Depth", 3.4), ("Promo_10_Rotoscoping", 1.2),
        ("Promo_11_Chroma_Key", 3.0), ("Promo_13_Custom_Worlds", 6.0), ("Promo_19_Models_Rigging", 6.5),
        ("Promo_20_Sky_Weather", 8.6), ("Promo_25_Corner_Pin", 8.0)]
SRC_AUDIO = {"Promo_17_Voice_Studio", "Promo_26_Audio_Effects"}   # narration kept, music ducks under it

# (ffmpeg xfade name, seconds) cycled through the body of the edit
TRANS = [("smoothleft", .5), ("circleopen", .5), ("zoomin", .5), ("fadewhite", .35), ("slideup", .4),
         ("radial", .5), ("pixelize", .4), ("hlwind", .5), ("diagtl", .5), ("squeezeh", .4),
         ("rectcrop", .5), ("hblur", .5), ("vdslice", .5), ("wipebr", .4), ("smoothup", .5),
         ("circleclose", .5), ("distance", .5), ("coverleft", .4), ("revealright", .4), ("dissolve", .4)]


def run(cmd, check=True, binary=False):
    r = subprocess.run(cmd, stdout=subprocess.PIPE, stderr=subprocess.STDOUT if not binary else subprocess.DEVNULL,
                       text=not binary)
    if check and r.returncode != 0:
        print("COMMAND FAILED:", " ".join(cmd))
        print((r.stdout if not binary else b"")[-3000:])
        sys.exit(1)
    return r.stdout


def find_font():
    for pat in ("Bebas Neue", "Noto Sans:bold", "DejaVu Sans:bold"):
        r = subprocess.run(["fc-match", "-f", "%{file}", pat], stdout=subprocess.PIPE, text=True)
        if r.returncode == 0 and r.stdout and os.path.exists(r.stdout):
            return r.stdout
    return ""


def src(stem, kind="VideoOnly"):
    return os.path.join(CAP, f"{stem}_{kind}_60fps.mp4")


def probe_dur(path):
    return float(run(["ffprobe", "-v", "error", "-show_entries", "format=duration",
                      "-of", "csv=p=0", path]).strip())


def has_audio(path):
    out = run(["ffprobe", "-v", "error", "-select_streams", "a", "-show_entries",
               "stream=codec_type", "-of", "csv=p=0", path], check=False)
    return "audio" in out


# ---------------------------------------------------------------- timeline
def build_timeline(use_ui):
    """Return list of segment dicts with beat-aligned start S, length e, incoming transition."""
    segs = []
    for i, (stem, st) in enumerate(HOOK):
        segs.append(dict(kind="hook", stem=stem, start=st, e=BEAT, label=None, tin=("fadefast", 0.1)))
    segs[0]["tin"] = None
    segs.append(dict(kind="title", e=4.0, tin=("fadewhite", 0.5), label=None))
    ti = 0
    for n, (stem, st, e, label) in enumerate(CUTS, 1):
        tr = ("fadeblack", 0.5) if n == 1 else TRANS[ti % len(TRANS)]
        if n != 1:
            ti += 1
        segs.append(dict(kind="cut", stem=stem, start=st, e=e, label=f"{n:02d}  {label.upper()}", tin=tr))
        if use_ui:
            ui_e = 1.5
            segs.append(dict(kind="ui", stem=stem, start=st + 0.6, e=ui_e, label=None,
                             tin=("slideleft", 0.3)))
    segs.append(dict(kind="outro", e=6.0, tin=("fadeblack", 0.8), label=None))
    t = 0.0
    for i, s in enumerate(segs):
        s["S"] = t
        t += s["e"]
    for i, s in enumerate(segs):
        head = (s["tin"][1] / 2) if s["tin"] else 0.0
        tail = (segs[i + 1]["tin"][1] / 2) if i + 1 < len(segs) else 0.0
        s["head"], s["tail"] = head, tail
        s["d"] = s["e"] + head + tail
    return segs, t


# ---------------------------------------------------------------- synth helpers
RNG = np.random.default_rng(7)


def tt(sec):
    return np.arange(int(sec * SR)) / SR


def lp(x, w):
    """Boxcar low-pass of width w samples (same length)."""
    w = max(int(w), 1)
    c = np.cumsum(x)
    y = c.copy()
    y[w:] = c[w:] - c[:-w]
    return y / w


def swept_noise(sec, w0, w1):
    """White noise through a boxcar whose width glides w0 -> w1 (big w = dark, small w = bright)."""
    n = int(sec * SR)
    x = RNG.standard_normal(n)
    c = np.cumsum(x)
    w = np.clip(np.linspace(w0, w1, n).astype(int), 1, None)
    idx = np.arange(n)
    j = idx - w
    cj = np.where(j >= 0, c[np.clip(j, 0, None)], 0.0)
    y = (c - cj) / w
    return y / (np.max(np.abs(y)) + 1e-9)


def kick():
    t = tt(0.42)
    f = 46 + 110 * np.exp(-t * 32)
    ph = 2 * np.pi * np.cumsum(f) / SR
    y = np.sin(ph) * np.exp(-t * 8.5)
    y += 0.35 * RNG.standard_normal(len(t)) * np.exp(-t * 180)
    return np.tanh(y * 1.6) * 0.95


def clap():
    t = tt(0.3)
    n = RNG.standard_normal(len(t))
    n = n - lp(n, 10)
    env = np.exp(-t * 18) * (0.55 + 0.45 * (np.sin(2 * np.pi * 95 * t) > 0))
    return n * env * 0.55


def hat(open_=False):
    t = tt(0.25 if open_ else 0.08)
    n = RNG.standard_normal(len(t))
    n = n - lp(n, 5)
    return n * np.exp(-t * (16 if open_ else 70)) * 0.28


def saw(freq, t, k=7):
    y = np.zeros_like(t)
    for h in range(1, k + 1):
        y += np.sin(2 * np.pi * freq * h * t) / h
    return y


def bass_note(freq, sec=0.24):
    t = tt(sec)
    env = np.minimum(t / 0.004, 1) * np.exp(-t * 7)
    y = np.sin(2 * np.pi * freq * t) + 0.45 * np.sin(2 * np.pi * freq * 2 * t) + 0.12 * saw(freq, t, 5)
    return np.tanh(y * 1.4) * env * 0.6


def pad_chord(freqs, sec):
    t = tt(sec)
    env = np.minimum(t / 0.5, 1) * np.minimum((sec - t) / 0.4, 1).clip(0, 1)
    y = np.zeros_like(t)
    for f in freqs:
        for det in (-0.12, 0.0, 0.12):
            y += saw(f * (1 + det / 100), t, 5) * 0.12
    y = lp(y, 5)
    return y * env * 0.55


def pluck(freq):
    t = tt(0.28)
    env = np.exp(-t * 13) * np.minimum(t / 0.002, 1)
    y = saw(freq, t, 6)
    return y * env * 0.2


def whoosh(sec):
    a = swept_noise(sec, 260, 3)
    b = swept_noise(sec, 260, 3)
    t = tt(sec)
    env = np.sin(np.pi * 0.5 * t / sec) ** 2.2
    env *= np.minimum((sec - t) / 0.03, 1).clip(0, 1)
    return np.stack([a * env, b * env]) * 0.55


def impact(sec=1.9):
    t = tt(sec)
    f = 62 * np.exp(-t * 0.9) + 22
    boom = np.sin(2 * np.pi * np.cumsum(f) / SR) * np.exp(-t * 2.4)
    crash = RNG.standard_normal(len(t))
    crash = (crash - lp(crash, 4)) * np.exp(-t * 3.2) * 0.35
    thump = np.tanh(boom * 2.2) * 0.9
    return thump + crash


def riser(sec):
    t = tt(sec)
    n = swept_noise(sec, 320, 2)
    f = 180 * (2 ** (t / sec * 3.2))
    tone = np.sin(2 * np.pi * np.cumsum(f) / SR) * 0.25
    env = (t / sec) ** 1.8
    return (n * 0.7 + tone) * env * 0.6


def add(buf, sig, t0, gain=1.0, pan=0.0):
    """Mix mono sig (or stereo 2xN) into stereo buf at t0 seconds."""
    i = int(round(t0 * SR))
    if i >= buf.shape[1] or i + sig.shape[-1] <= 0:
        return
    if sig.ndim == 1:
        l = gain * (1 - max(pan, 0)); r = gain * (1 + min(pan, 0))
        sig = np.stack([sig * l, sig * r])
    else:
        sig = sig * gain
    s0 = max(0, -i)
    n = min(sig.shape[1] - s0, buf.shape[1] - max(i, 0))
    if n > 0:
        buf[:, max(i, 0):max(i, 0) + n] += sig[:, s0:s0 + n]


CHORDS = [  # Am, F, C, G  (bass root, chord tones)
    (110.00, [220.00, 261.63, 329.63]),
    (87.31, [174.61, 220.00, 261.63]),
    (130.81, [261.63, 329.63, 392.00]),
    (98.00, [196.00, 246.94, 293.66]),
]


def build_score(segs, total):
    """Synthesize the score + SFX on the beat grid. Returns (stereo float array, duck array)."""
    n = int((total + 1.5) * SR)
    music = np.zeros((2, n))          # drums / impacts (not sidechained)
    bus = np.zeros((2, n))            # bass, pad, arp (sidechained to the kick)
    sfx = np.zeros((2, n))
    title_s = next(s["S"] for s in segs if s["kind"] == "title")
    body_s = next(s["S"] for s in segs if s["kind"] == "cut")
    outro_s = next(s["S"] for s in segs if s["kind"] == "outro")

    # --- hook: riser, ticking kicks, snare roll into the title slam
    add(sfx, riser(title_s), 0.0, 0.9)
    k, c, h = kick(), clap(), hat()
    for b in range(int(title_s / BEAT)):
        t = b * BEAT
        add(music, k, t, 0.55 + 0.25 * (t / title_s))
    for j in range(16):                                   # 16th-note roll over the last bar
        t = title_s - 2 * BEAT + j * (BEAT / 4) * 1.0
        if t >= title_s - 2 * BEAT and t < title_s:
            add(music, c, t, 0.25 + 0.6 * (j / 16))

    # --- title slam
    add(music, impact(), title_s, 1.0)
    add(music, k, title_s, 1.0)
    add(sfx, swept_noise(0.9, 4, 300) * np.exp(-tt(0.9) * 3.0), title_s, 0.5)   # reverse-ish shimmer tail

    # --- body: four-on-the-floor, clap on 2&4, hats, bass, pad, arps, in rising layers
    t = title_s
    chord_i = 0
    bar = 2.0
    while t < outro_s - 1e-6:
        bi = int((t - title_s) / bar)
        root, tones = CHORDS[bi % 4]
        bar_t = t
        in_title = bar_t < body_s
        # pad all the way through
        add(bus, pad_chord(tones + [x * 2 for x in tones[:1]], min(bar * 1.15, outro_s - bar_t + 0.5)),
            bar_t, 0.9 if not in_title else 0.7)
        if not in_title:
            for b in range(4):
                bt = bar_t + b * BEAT
                add(music, k, bt, 0.9)
                if b in (1, 3):
                    add(music, c, bt, 0.55)
                if bar_t >= body_s + 2.0:
                    add(music, h, bt + BEAT / 2, 0.8)
                    if bar_t >= body_s + 6.0:
                        add(music, h, bt + BEAT / 4, 0.35)
                        add(music, h, bt + BEAT * 0.75, 0.35)
                add(bus, bass_note(root), bt + BEAT / 2, 0.95)
            if bar_t >= body_s + 8.0:                                   # arp joins on bar 5
                pat = [0, 1, 2, 1, 2, 1, 0, 2]
                for s16 in range(16):
                    note = tones[pat[s16 % 8] % 3] * 2
                    add(bus, pluck(note), bar_t + s16 * BEAT / 4, 0.8, pan=(-0.4 if s16 % 2 else 0.4))
            if (bi % 4) == 3 and bar_t >= body_s + 4.0:                 # fill every 4 bars
                for q in range(4):
                    add(music, c, bar_t + 1.5 + q * (BEAT / 4), 0.35 + 0.1 * q)
        t += bar

    # --- outro: final hit, kicks stop, pad rings
    add(music, impact(2.6), outro_s, 1.0)
    add(music, k, outro_s, 1.0)
    add(bus, pad_chord([220.0, 261.63, 329.63, 440.0], 6.4), outro_s, 1.0)

    # --- sidechain pump (bus ducks on every beat), bass/pad/arp
    tt_all = np.arange(n) / SR
    pump = 1 - 0.62 * np.exp(-9.0 * np.mod(tt_all, BEAT))
    bus *= pump
    bus[:, int(outro_s * SR):] /= pump[int(outro_s * SR):]           # outro pad unpumped

    # --- transition whooshes + impacts, landing on the beat they are centred on
    for i, s in enumerate(segs):
        if not s["tin"] or s["kind"] == "hook":
            if s["kind"] == "hook" and s["tin"]:
                add(sfx, hat(True), s["S"], 0.5)
            continue
        T = s["tin"][1]
        wl = T + 0.45
        add(sfx, whoosh(wl), s["S"] - wl + T / 2 + 0.04, 0.9)
        name = s["tin"][0]
        if name in ("fadewhite", "zoomin", "radial", "pixelize") or i % 4 == 0:
            add(sfx, impact(0.9) * 0.55, s["S"], 0.5)
    return music, bus, sfx


def mix_audio(segs, total, use_ui, user_music=None):
    music, bus, sfx = build_score(segs, total)
    n = music.shape[1]
    score = music * 0.9 + bus * 0.8
    duck = np.ones(n)
    # narration kept from selected promos; the score ducks beneath it
    voice = np.zeros((2, n))
    for s in segs:
        if s["kind"] != "cut" or s["stem"] not in SRC_AUDIO or not has_audio(src(s["stem"])):
            continue
        st = max(s["start"] - s["head"], 0)
        raw = run(["ffmpeg", "-v", "error", "-ss", f"{st}", "-t", f"{s['d']}", "-i", src(s["stem"]),
                   "-vn", "-f", "f32le", "-ac", "2", "-ar", str(SR), "-"], binary=True)
        a = np.frombuffer(raw, dtype=np.float32).reshape(-1, 2).T.astype(np.float64)
        m = a.shape[1]
        fade = int(0.1 * SR)
        a[:, :fade] *= np.linspace(0, 1, fade)
        a[:, -fade:] *= np.linspace(1, 0, fade)
        t0 = int((s["S"] - s["head"]) * SR)
        e = min(t0 + m, n)
        voice[:, t0:e] += a[:, :e - t0] * 1.3
        duck[t0:e] = 0.3
    duck = lp(duck, int(0.2 * SR))
    mixed = (score * duck + sfx * (0.55 + 0.45 * duck)) + voice
    if user_music:
        raw = run(["ffmpeg", "-v", "error", "-i", user_music, "-t", f"{total}", "-f", "f32le", "-ac", "2",
                   "-ar", str(SR), "-"], binary=True)
        u = np.frombuffer(raw, dtype=np.float32).reshape(-1, 2).T.astype(np.float64)
        mixed = (sfx * 0.7) + voice
        m = min(u.shape[1], n)
        mixed[:, :m] += u[:, :m] * 0.5 * duck[:m]
    # master: gentle soft clip, fade out, normalise
    mixed = np.tanh(mixed * 1.05)
    f = int(2.2 * SR)
    end = int(total * SR)
    mixed[:, end - f:end] *= np.linspace(1, 0, f)
    mixed[:, end:] = 0
    peak = np.max(np.abs(mixed)) + 1e-9
    mixed = mixed / peak * 0.89
    return mixed[:, :end]


def write_wav(path, stereo):
    pcm = (np.clip(stereo.T, -1, 1) * 32767).astype("<i2")
    with wave.open(path, "wb") as w:
        w.setnchannels(2); w.setsampwidth(2); w.setframerate(SR)
        w.writeframes(pcm.tobytes())


# ---------------------------------------------------------------- video segments
def textfile(name, text):
    p = os.path.join(WORK, f"{name}.txt")
    with open(p, "w", encoding="utf-8") as f:
        f.write(text)
    return p


X264 = ["-c:v", "libx264", "-preset", "medium", "-crf", "14", "-pix_fmt", "yuv420p", "-an"]


def make_cut(i, s, font, totals):
    kind = s["kind"]
    d = s["d"]
    tag = "ui" if kind == "ui" else ("hk" if kind == "hook" else "")
    out = os.path.join(WORK, f"seg_{i:02d}{tag}.mp4")
    path = src(s["stem"], "UI" if kind == "ui" else "VideoOnly")
    key = (s["stem"], "UI" if kind == "ui" else "V")
    if key not in totals:
        totals[key] = probe_dur(path)
    st = max(s["start"] - s["head"], 0.0)
    st = max(min(st, totals[key] - d - 0.03), 0.0)
    amt = 0.14 if kind == "hook" else 0.06
    f = f"(1+{amt}*t/{d:.3f})" if i % 2 == 0 else f"({1 + amt}-{amt}*t/{d:.3f})"
    vf = (f"scale={W}:{H}:flags=lanczos:force_original_aspect_ratio=decrease,"
          f"pad={W}:{H}:(ow-iw)/2:(oh-ih)/2:color=0x080b14,setsar=1,fps={FPS},"
          f"scale=w='trunc({W}*{f}/2)*2':h='trunc({H}*{f}/2)*2':eval=frame:flags=bilinear,crop={W}:{H},"
          f"eq=contrast=1.06:saturation=1.12")
    if kind == "hook":
        vf += ",vignette=PI/4"
    if s.get("label"):
        a0 = s["head"] + 0.2
        a1 = d - s["tail"] - 0.3
        lf = textfile(f"lbl_{i:02d}", s["label"])
        ff = f":fontfile='{font}'" if font else ""
        ease = f"(1-pow(1-min(max((t-{a0:.3f})/0.4,0),1),3))"
        vf += (f",drawtext=textfile='{lf}'{ff}:fontcolor=0x00d5ff:fontsize=34:borderw=0:box=1:"
               f"boxcolor=0x070a14@0.7:boxborderw=14:y=44:"
               f"x='w-(text_w+62)*{ease}':"
               f"alpha='if(lt(t,{a0:.3f}),0,if(gt(t,{a1:.3f}),max(0,1-(t-{a1:.3f})/0.2),1))'")
    vf += ",format=yuv420p"
    cmd = ["ffmpeg", "-y", "-v", "error", "-ss", f"{st:.3f}", "-t", f"{d:.3f}", "-i", path,
           "-vf", vf, "-r", str(FPS)] + X264 + [out]
    run(cmd)
    return out


def make_title(name, s, font, main, sub, slam):
    d, h = s["d"], s["head"]
    out = os.path.join(WORK, f"{name}.mp4")
    ff = f":fontfile='{font}'" if font else ""
    mt, st_ = textfile(f"{name}_main", main), textfile(f"{name}_sub", sub)
    zoom = f"(1+0.3*exp(-7*max(t-{h:.3f},0)))" if slam else f"(1+0.05*t/{d:.3f})"
    fc = (f"color=c=0x070a14:s={W}x{H}:r={FPS},noise=alls=5:allf=t,format=yuv420p,"
          f"drawtext=textfile='{mt}'{ff}:fontcolor=white:fontsize=230:borderw=3:bordercolor=0x00d5ff@0.9:"
          f"x=(w-text_w)/2:y=(h-text_h)/2-60:alpha='min(max((t-{h:.3f})/0.12,0),1)',"
          f"drawtext=textfile='{st_}'{ff}:fontcolor=0x00d5ff:fontsize=60:x=(w-text_w)/2:y=(h/2)+120:"
          f"alpha='min(max((t-{h:.3f}-0.5)/0.5,0),1)'[t];"
          f"[t]split[a][b];[b]gblur=sigma=28[g];[a][g]blend=all_mode=screen:all_opacity=0.8,"
          f"scale=w='trunc({W}*{zoom}/2)*2':h='trunc({H}*{zoom}/2)*2':eval=frame,crop={W}:{H},"
          f"vignette=PI/3.5,format=yuv420p[v]")
    run(["ffmpeg", "-y", "-v", "error", "-t", f"{d:.3f}", "-filter_complex", fc, "-map", "[v]",
         "-r", str(FPS)] + X264 + [out])
    return out


def join_video(segs, files, total, out):
    inputs = []
    for fpath in files:
        inputs += ["-i", fpath]
    fc, last = [], "[0:v]"
    for i in range(1, len(files)):
        name, T = segs[i]["tin"]
        off = segs[i]["S"] - T / 2
        fc.append(f"{last}[{i}:v]xfade=transition={name}:duration={T}:offset={off:.3f}[v{i}]")
        last = f"[v{i}]"
    fc.append(f"{last}eq=brightness='0.045*exp(-9*mod(t,{BEAT}))':eval=frame,"
              f"fade=t=in:st=0:d=0.3,fade=t=out:st={total - 1.6:.2f}:d=1.6,format=yuv420p[vout]")
    run(["ffmpeg", "-y", "-v", "error"] + inputs +
        ["-filter_complex", ";".join(fc), "-map", "[vout]", "-r", str(FPS),
         "-c:v", "libx264", "-preset", "medium", "-crf", "15", "-pix_fmt", "yuv420p", "-an", out])


def contact_sheet(video, total, path):
    tiles = []
    for k in range(12):
        t = 1.0 + (total - 2.5) * k / 11
        p = os.path.join(WORK, f"chk_{k:02d}.png")
        run(["ffmpeg", "-y", "-v", "error", "-ss", f"{t:.2f}", "-i", video, "-frames:v", "1",
             "-vf", "scale=480:-1", p])
        tiles.append(p)
    inp = []
    for p in tiles:
        inp += ["-i", p]
    layout = "|".join(f"{(k % 4) * 480}_{(k // 4) * 270}" for k in range(12))
    run(["ffmpeg", "-y", "-v", "error"] + inp +
        ["-filter_complex", f"xstack=inputs=12:layout={layout}:fill=black", "-frames:v", "1", path])
    print("Sheet:", path)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--ui", action="store_true", help="intercut editor (UI) shots after each feature")
    ap.add_argument("--audio-only", action="store_true", help="write only the score wav")
    ap.add_argument("--music", help="your own track instead of the synthesized score")
    ap.add_argument("--keep", action="store_true")
    a = ap.parse_args()
    for tool in ("ffmpeg", "ffprobe"):
        if not shutil.which(tool):
            print(f"{tool} not found"); sys.exit(1)
    missing = [s for s, *_ in CUTS if not os.path.exists(src(s))] + \
              [s for s, _ in HOOK if not os.path.exists(src(s))]
    if a.ui:
        missing += [s for s, *_ in CUTS if not os.path.exists(src(s, "UI"))]
    if missing:
        print("Missing exports:", ", ".join(sorted(set(missing)))); sys.exit(1)

    if os.path.isdir(WORK):
        shutil.rmtree(WORK)
    os.makedirs(WORK)
    segs, total = build_timeline(a.ui)
    print(f"{len(segs)} segments, {total:.1f}s on a {BPM} BPM grid")

    print("Synthesizing score + SFX ...")
    audio = mix_audio(segs, total, a.ui, a.music)
    wav = SCORE
    write_wav(wav, audio)
    print("Score:", wav, f"peak {np.max(np.abs(audio)):.2f}")
    if a.audio_only:
        return

    font = find_font()
    print("Font:", font or "(ffmpeg default)")
    files, totals = [], {}
    for i, s in enumerate(segs):
        if s["kind"] == "title":
            print(f"[{i:02d}] title slam")
            files.append(make_title("title", s, font, TITLE, "2D  ·  3D  ·  AI", True))
        elif s["kind"] == "outro":
            print(f"[{i:02d}] outro")
            files.append(make_title("outro", s, font, TITLE, "ONE EDITOR.  EVERYTHING.", False))
        else:
            print(f"[{i:02d}] {s['kind']:4s} {s['stem']}  {s['e']:.1f}s")
            files.append(make_cut(i, s, font, totals))

    print("Joining with transitions ...")
    vtmp = os.path.join(WORK, "video_only.mp4")
    join_video(segs, files, total, vtmp)
    out = OUT_UI if a.ui else OUT
    run(["ffmpeg", "-y", "-v", "error", "-i", vtmp, "-i", wav, "-map", "0:v", "-map", "1:a",
         "-c:v", "copy", "-af", "loudnorm=I=-14:TP=-1.5:LRA=9,alimiter=limit=0.84:level=disabled",
         "-c:a", "aac", "-b:a", "256k", "-ar", "48000", "-movflags", "+faststart",
         "-t", f"{total:.3f}", out])
    print("Master written:", out)
    sheet = os.path.join(CAP, "promo_00_master_v2_sheet.png")
    contact_sheet(out, total, sheet)
    if not a.keep:
        for fn in os.listdir(WORK):
            if fn.startswith(("seg_", "chk_", "title", "outro")) and not fn.endswith(".txt"):
                os.remove(os.path.join(WORK, fn))


if __name__ == "__main__":
    main()
