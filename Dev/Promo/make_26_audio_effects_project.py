#!/usr/bin/env python3
"""Generate and render the twenty-sixth 60 fps promo showcase: AUDIO EFFECTS (30 s).

One continuous stretch of narration from the Prelinger film "Mode-Art Can 2771" (95.5-125.5 s), cut into six 5 s acts. Every act starts with the
ORIGINAL audio, then its effects fade in with keyed parameters, so you hear the same voice dry and wet. All effects sit on the clip's linked audio.

- Act 1  TONE          - Filter (low-pass sweep) and Equalizer (telephone voice)
- Act 2  SPACE         - Echo (ping-pong) and Reverb (big room)
- Act 3  MODULATION    - Chorus, Flanger and Phaser
- Act 4  MOTION        - Auto-Wah, Tremolo, Pan & Width (stereo sweep)
- Act 5  VOICE & FUN   - Voice Changer (giant to chipmunk), Robot Voice, Lo-Fi bitcrusher
- Act 6  PUNCH & STACK - Distortion, Compressor, then Echo + Reverb + Chorus stacked on one clip

(Speaker Acoustics needs a 3D clip, and Promo 12 already covers it.)
Both exports carry the audio. An audio check compares the exported sound with the source, window by window, to prove the effects were applied.
All text is real editor text clips (slow letter reveals, Noto Sans body, Bebas Neue titles, outline + shadow, dark panel, underline).

Usage:
    python3 Dev/Promo/make_26_audio_effects_project.py                 # full run
    python3 Dev/Promo/make_26_audio_effects_project.py --preview       # populate + contact sheet, then stop
    python3 Dev/Promo/make_26_audio_effects_project.py --ui-test       # populate + short UI captures
    python3 Dev/Promo/make_26_audio_effects_project.py --check         # only run the audio check on the existing video export
"""

import json
import os
import re
import shutil
import subprocess
import sys
import time
import wave

import numpy as np
from PIL import Image, ImageDraw

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import make_23_effects_project as m  # noqa: E402  (pure helpers: txt, make_isolated_config, colours, fonts)
h = m.h

PROJECT_NAME = "Promo_26_Audio_Effects"
h.PROJECT_NAME = PROJECT_NAME
h.OUT_DIR = os.path.join(os.path.expanduser("~"), "Documents", "SparkyEdit", PROJECT_NAME)
h.PROJECT_PATH = os.path.join(h.OUT_DIR, f"{PROJECT_NAME}.sparky")
h.ASSET_DIR = os.path.join(h.OUT_DIR, "media")
h.PREVIEW_DIR = os.path.join(h.OUT_DIR, "preview")
h.UI_OUT = os.path.join(h.CAPTURES_DIR, f"{PROJECT_NAME}_UI_60fps.mp4")
h.VID_OUT = os.path.join(h.CAPTURES_DIR, f"{PROJECT_NAME}_VideoOnly_60fps.mp4")
h.CFG_HOME = "/tmp/sparky_promo26_cfg"
OUT_DIR, PROJECT_PATH, ASSET_DIR, PREVIEW_DIR = h.OUT_DIR, h.PROJECT_PATH, h.ASSET_DIR, h.PREVIEW_DIR
W, H = h.W, h.H
h.TRACK_COUNT = 22

SOURCE_VIDEO = "/home/muhammad/Desktop/SampleVideos/Mode-Art Can 2771 (Sound) - Prelinger Archives Official (480p, h264).mp4"
VIDEO_PATH = os.path.join(ASSET_DIR, "reactor_film.mp4")

# narration is almost unbroken from 95.8 s to 125.45 s (no music bed: the silence map shows true silence at the gaps)
SRC_START = 95.5
ACT_DURS = [5.0] * 6
STARTS = [sum(ACT_DURS[:i]) for i in range(len(ACT_DURS))]
TOTAL = sum(ACT_DURS)
SRC_OFF = [SRC_START + s for s in STARTS]  # contiguous, so the voice runs on from one act to the next

CY, AM, MG, GR = m.CY, m.AM, m.MG, m.GR
RD = m.RD
GREY = (205, 210, 220)
ACT_COL = [CY, AM, MG, GR, RD, CY]
TITLE, BODY = m.TITLE, m.BODY

# footage (4:3, 640x480) sits inside the frame at 66 % so the panels stay clear of it
VID_SCALE, VID_POS = 66.0, (7.3, -11.1)
_fit = min(W / 640.0, H / 480.0)
VW, VH = 640 * _fit * VID_SCALE / 100.0, 480 * _fit * VID_SCALE / 100.0
VCX, VCY = W / 2 + VID_POS[0] / 100.0 * W, H / 2 + VID_POS[1] / 100.0 * H
VRECT = (VCX - VW / 2, VCY - VH / 2, VCX + VW / 2, VCY + VH / 2)

ACTS = {
    1: ("TONE", "Filter and EQ shape the sound", CY, 10),  # (title, subtitle, colour, letter mode)
    2: ("SPACE", "Echo and reverb build a room", AM, 15),
    3: ("MODULATION", "Chorus, flanger and phaser move it", MG, 11),
    4: ("MOTION", "Auto-wah, tremolo and pan in stereo", GR, 2),
    5: ("VOICE & FUN", "Change the voice, crush the sound", RD, 15),
    6: ("PUNCH & STACK", "Drive it, squeeze it, stack it", CY, 11),
}
# right-hand labels: (text, act-relative start, duration). The first one is always the dry original.
NAMES = {
    1: [("ORIGINAL", 0.1, 0.7), ("LOW-PASS SWEEP", 0.9, 1.9), ("EQ: TELEPHONE VOICE", 3.0, 1.8)],
    2: [("ORIGINAL", 0.1, 0.7), ("PING-PONG ECHO", 0.9, 1.9), ("REVERB: BIG ROOM", 2.9, 1.9)],
    3: [("ORIGINAL", 0.1, 0.6), ("CHORUS", 0.8, 1.3), ("FLANGER", 2.1, 1.35), ("PHASER", 3.5, 1.3)],
    4: [("ORIGINAL", 0.1, 0.6), ("AUTO-WAH", 0.8, 1.4), ("TREMOLO", 2.3, 1.1), ("PAN & WIDTH", 3.5, 1.3)],
    5: [("ORIGINAL", 0.1, 0.6), ("VOICE CHANGER", 0.8, 1.6), ("ROBOT VOICE", 2.4, 1.2), ("LO-FI BITCRUSHER", 3.7, 1.2)],
    6: [("ORIGINAL", 0.1, 0.6), ("DISTORTION", 0.8, 1.1), ("COMPRESSOR", 2.0, 1.2), ("ECHO + REVERB + CHORUS", 3.3, 1.65)],
}


def pulse(neutral, active, t0, t1, ramp=0.3):
    """Keys for one parameter: neutral until t0, ramp to active, hold, ramp back to neutral at t1 (clip-relative seconds)."""
    return [(0.0, neutral), (t0, neutral), (t0 + ramp, active), (t1 - ramp, active), (t1, neutral)]


def hold_on(neutral, active, t0, ramp=0.3):
    """Neutral until t0, then ramp to active and stay there (the stacked effects of the last act)."""
    return [(0.0, neutral), (t0, neutral), (t0 + ramp, active)]


# Audio effects per act on the linked audio clip: (effect id, fixed values, keyed values).
# Dropdowns take ints, sliders take floats. Every effect is back to neutral well before the act ends, so each act boundary is clean.
EFFECTS = {
    1: [
        ("audio-filter", {"type": 0, "slope": 1, "q": 2.5}, {"frequency": pulse(20000.0, 380.0, 0.9, 2.9, 0.7)}),
        ("audio-equalizer", {"lowfreq": 300.0, "midfreq": 1500.0, "midq": 1.2, "highfreq": 3400.0},
         {"low": pulse(0.0, -24.0, 3.0, 4.8, 0.4), "mid": pulse(0.0, 10.0, 3.0, 4.8, 0.4), "high": pulse(0.0, -24.0, 3.0, 4.8, 0.4)}),
    ],
    2: [
        ("audio-echo", {"time": 320.0, "feedback": 55.0, "mode": 1}, {"mix": pulse(0.0, 55.0, 0.9, 2.8, 0.3)}),
        ("audio-reverb", {"room": 90.0, "damping": 35.0, "width": 100.0}, {"mix": pulse(0.0, 65.0, 2.9, 4.8, 0.4)}),
    ],
    3: [
        ("audio-chorus", {"rate": 0.9, "depth": 75.0, "voices": 4.0}, {"mix": pulse(0.0, 80.0, 0.8, 2.1, 0.3)}),
        ("audio-flanger", {"rate": 0.35, "depth": 85.0, "delay": 3.0, "feedback": 70.0}, {"mix": pulse(0.0, 85.0, 2.1, 3.45, 0.3)}),
        ("audio-phaser", {"rate": 0.6, "depth": 90.0, "stages": 2, "feedback": 60.0, "centre": 900.0}, {"mix": pulse(0.0, 85.0, 3.5, 4.8, 0.3)}),
    ],
    4: [
        ("audio-autowah", {"mode": 0, "rate": 2.2, "depth": 85.0, "frequency": 900.0, "q": 8.0}, {"mix": pulse(0.0, 90.0, 0.8, 2.2, 0.3)}),
        ("audio-tremolo", {"rate": 7.0, "shape": 0, "mode": 0}, {"depth": pulse(0.0, 90.0, 2.3, 3.4, 0.2)}),
        ("audio-pan", {}, {"pan": [(0.0, 0.0), (3.5, 0.0), (3.9, -100.0), (4.4, 100.0), (4.8, 0.0)],
                           "width": [(0.0, 100.0), (3.5, 100.0), (3.8, 160.0), (4.8, 160.0), (5.0, 100.0)]}),
    ],
    5: [
        ("audio-pitch", {"fine": 0.0, "grain": 60.0, "mix": 100.0},
         {"pitch": [(0.0, 0.0), (0.8, 0.0), (1.0, -7.0), (1.6, -7.0), (1.8, 8.0), (2.2, 8.0), (2.4, 0.0)]}),
        ("audio-robot", {"frequency": 70.0, "wobble": 25.0, "wave": 1}, {"mix": pulse(0.0, 100.0, 2.4, 3.6, 0.15)}),
        ("audio-bitcrusher", {"bits": 5.0, "rate": 6000.0}, {"mix": pulse(0.0, 100.0, 3.7, 4.9, 0.15)}),
    ],
    6: [
        ("audio-distortion", {"type": 0, "tone": 5000.0},
         {"drive": pulse(0.0, 30.0, 0.8, 1.9, 0.25), "output": pulse(0.0, -8.0, 0.8, 1.9, 0.25), "mix": pulse(0.0, 100.0, 0.8, 1.9, 0.2)}),
        ("audio-compressor", {"ratio": 8.0, "attack": 5.0, "release": 200.0},
         {"threshold": pulse(0.0, -42.0, 2.0, 3.2, 0.3), "makeup": pulse(0.0, 8.0, 2.0, 3.2, 0.3)}),
        ("audio-chorus", {"rate": 0.8, "depth": 60.0, "voices": 3.0}, {"mix": hold_on(0.0, 40.0, 3.3)}),
        ("audio-echo", {"time": 260.0, "feedback": 35.0, "mode": 1}, {"mix": hold_on(0.0, 30.0, 3.3)}),
        ("audio-reverb", {"room": 70.0, "damping": 45.0, "width": 100.0}, {"mix": hold_on(0.0, 38.0, 3.3)}),
    ],
}


# ---------------------------------------------------------------------------------------------- art
def bg_png(path):
    """A dark studio backdrop (soft radial glow + faint grid), full frame so the editor keeps it 1:1."""
    yy, xx = np.mgrid[0:H, 0:W].astype(np.float32)
    rad = np.exp(-(((xx - W * 0.56) / (W * 0.55)) ** 2 + ((yy - H * 0.45) / (H * 0.6)) ** 2) * 1.3)
    img = np.zeros((H, W, 3), np.float32)
    img[..., 0] = 6 + rad * 16
    img[..., 1] = 10 + rad * 30
    img[..., 2] = 22 + rad * 56
    img[::54, :, :] += np.array([4, 18, 28], np.float32)
    img[:, ::108, :] += np.array([3, 14, 22], np.float32)
    Image.fromarray(np.clip(img, 0, 255).astype(np.uint8), "RGB").save(path)


def panel_png(path, col):
    """The three dark panels of the earlier promos, plus a coloured frame around the footage."""
    im = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    d = ImageDraw.Draw(im)
    for x0, y0, x1, y1 in [(30, 40, 590, 190), (30, 790, 910, 1030), (950, 905, 1890, 1030)]:
        d.rounded_rectangle([x0, y0, x1, y1], radius=22, fill=(8, 14, 24, 222), outline=col + (255,), width=3)
    x0, y0, x1, y1 = VRECT
    d.rounded_rectangle([x0 - 10, y0 - 10, x1 + 10, y1 + 10], radius=10, outline=col + (255,), width=4)
    im.save(path)


def uline_png(path, col):
    im = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    ImageDraw.Draw(im).rounded_rectangle([170, 922, 770, 932], radius=5, fill=col + (255,))
    im.save(path)


# ---------------------------------------------------------------------------------------------- populate script
def cs(v):
    """A C# literal: bool -> true/false, int -> int (dropdowns), float -> double (sliders)."""
    if isinstance(v, bool):
        return "true" if v else "false"
    if isinstance(v, int):
        return str(v)
    return repr(float(v))


def afx(var, eid, sets, keys):
    """C# for one audio effect on a clip: fixed values with .Set(), keyed ones with .Key() (times are clip-relative)."""
    s = f'{var}.Effect("{eid}")'
    for k, v in (sets or {}).items():
        s += f'.Set("{k}", {cs(v)})'
    for k, kl in (keys or {}).items():
        for t, v in kl:
            s += f'.Key("{k}", {t:.2f}, {cs(float(v))})'
    return s + ";"


def act_text(n):
    s, d = STARTS[n - 1], ACT_DURS[n - 1]
    title, sub, col, mode = ACTS[n]
    out = [
        m.txt(f"t{n}a", "AUDIO EFFECTS", 11, s + 0.0, d, 310, 115, 72, (255, 255, 255), TITLE, anim_dur=1.4, mode=mode),
        m.txt(f"t{n}b", title, 12, s + 0.3, d - 0.3, 470, 862, 96 if len(title) < 14 else 84, (255, 255, 255), TITLE, anim_dur=min(1.9, d - 0.5), mode=mode),
        m.txt(f"t{n}c", sub, 13, s + 0.9, d - 0.9, 470, 985, 30, col, BODY, slide=True),
        f'var u{n} = Sparky.Timeline.AddClip(a_uline{n}, 14, {s + 0.6:.3f}, {d - 0.6:.3f}); Flat(u{n}); Fade(u{n}, {d - 0.6:.3f});',
    ]
    for j, (lab, rs, rd) in enumerate(NAMES[n]):
        rd = min(rd, d - rs - 0.05)
        c = GREY if lab == "ORIGINAL" else col
        out.append(m.txt(f"nm{n}_{j}", lab, 16 + j, s + rs, rd, 1420, 968, 58 if len(lab) < 20 else 50, c, TITLE, anim_dur=min(0.8, rd * 0.7), mode=mode))
    return out


def build_script(p):
    L = [f'var a_vid = Sparky.Assets.Import("{p["video"]}");', f'var a_aud = Sparky.Assets.Import("{p["audio"]}");', f'var a_bg = Sparky.Assets.Import("{p["bg"]}");']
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
    # backdrop (track 1) and the live audio spectrum (adjustment layer, track 2) sit UNDER the footage, so the bars frame the picture
    L.append(f'var bg = Sparky.Timeline.AddClip(a_bg, 1, 0.0, {TOTAL:.3f}); Flat(bg);')
    L.append(f'var spec = Sparky.Timeline.AddAdjustment(0.0, {TOTAL:.3f}, 2); '
             'spec.Effect("audiospectrum").Set("Style", 1).Set("Sensitivity", 120.0).Set("Bar Count", 64.0).Set("Glow", 90.0).Set("Hue", 190.0).Set("Hue Spread", 140.0).Set("Mix", 100.0);')

    for i in range(6):
        n, s, d = i + 1, STARTS[i], ACT_DURS[i]
        # The video goes on track 4. Selecting a linked clip always selects its whole block (video + audio), so Effect Controls could never show the audio
        # effects alone. So the video's own linked audio is dropped and the same narration (cut losslessly to a WAV) goes on track 3 as a standalone clip.
        L.append(f'var v{n} = Sparky.Timeline.AddClip(a_vid, 4, {s:.3f}, {d:.3f}, {SRC_OFF[i]:.3f}); Flat(v{n}); '
                 f'v{n}.Effect("transform").Set("scale", {VID_SCALE}).Set("position", {VID_POS[0]}, {VID_POS[1]}); '
                 f'v{n}.Linked[0].Delete(ripple: false, withLinked: false);')
        L.append(f'var au{n} = Sparky.Timeline.AddClip(a_aud, 3, {s:.3f}, {d:.3f}, {s:.3f}); Log("AUDIO{n} " + au{n});')
        for eid, sets, keys in EFFECTS[n]:
            L.append(afx(f"au{n}", eid, sets, keys))
        L.append(f'Log("A{n}_ID " + au{n}.Id);')
        L.append(f'var pn{n} = Sparky.Timeline.AddClip(a_panel{n}, 8, {s:.3f}, {d:.3f}); Flat(pn{n}); Fade(pn{n}, {d:.3f});')

    for n in range(1, 7):
        L.extend(act_text(n))
    L.append('Log("DONE");')
    return "\n".join(L)


def write_empty_shell():
    os.makedirs(OUT_DIR, exist_ok=True)
    tracks = [{"Id": i + 1, "Index": i, "Name": f"T{i + 1}", "Kind": "Video", "Muted": False, "Solo": False, "Locked": False, "Visible": True,
               "SyncLocked": False, "Height": 44.0, "Clips": [], "Transitions": []} for i in range(h.TRACK_COUNT)]
    names = [("Tone", "Cyan"), ("Space", "Amber"), ("Modulation", "Magenta"), ("Motion", "Green"), ("Voice and fun", "Blue"), ("Punch and stack", "Cyan")]
    markers = [{"Id": i + 1, "Start": int(STARTS[i] * 60), "Name": n, "Color": c} for i, (n, c) in enumerate(names)]
    project = {"Format": "sparky", "FormatVersion": 13, "WrittenBy": "make_26_audio_effects_project.py", "SavedAtUtc": "2026-12-16T00:00:00Z",
               "Project": {"Name": PROJECT_NAME, "ActiveTimelineId": 1}, "Assets": [],
               "Timelines": [{"Id": 1, "Name": PROJECT_NAME, "FrameRate": "Fps60", "Width": W, "Height": H, "SampleRate": 48000, "PlayheadPosition": 0,
                              "Zoom": 1.0, "ScrollOffsetX": 0.0, "ScrollOffsetY": 0.0, "Tracks": tracks, "Markers": markers}],
               "OpenTimelineIds": [1], "NextId": 400}
    with open(PROJECT_PATH, "w", encoding="utf-8") as f:
        json.dump(project, f, indent=2)


# ---------------------------------------------------------------------------------------------- UI capture
# One Effect Controls shot per effect window: (act, start in act, end in act, audio effects left open). The shots cover each act end to end.
UI_SHOTS = [
    (1, 0.0, 2.9, ["audio-filter"]), (1, 2.9, 5.0, ["audio-equalizer"]),
    (2, 0.0, 2.8, ["audio-echo"]), (2, 2.8, 5.0, ["audio-reverb"]),
    (3, 0.0, 2.1, ["audio-chorus"]), (3, 2.1, 3.45, ["audio-flanger"]), (3, 3.45, 5.0, ["audio-phaser"]),
    (4, 0.0, 2.25, ["audio-autowah"]), (4, 2.25, 3.45, ["audio-tremolo"]), (4, 3.45, 5.0, ["audio-pan"]),
    (5, 0.0, 2.4, ["audio-pitch"]), (5, 2.4, 3.65, ["audio-robot"]), (5, 3.65, 5.0, ["audio-bitcrusher"]),
    (6, 0.0, 1.95, ["audio-distortion"]), (6, 1.95, 3.25, ["audio-compressor"]), (6, 3.25, 5.0, ["audio-chorus", "audio-echo", "audio-reverb"]),
]


def capture_ui(ids, out_path, fps=60, scale_seconds=None):
    """Each shot selects the audio clip of one act, so Effect Controls shows that act's audio effects and their keys as the playhead moves."""
    parts = []
    segs = []
    for act, a0, a1, keep in UI_SHOTS:
        # Transform and Volume are always collapsed, and so is every audio effect of the act that this shot is not about, so the active effect fills the panel
        # (Effect Controls sections are keyed by the effect's project id: the built-in ones are plain "transform"/"volume", manifest effects are "fx.<id>")
        collapse = ["transform", "volume"] + ["fx." + eid for eid, _, _ in EFFECTS[act] if eid not in keep]
        segs.append((STARTS[act - 1] + a0, STARTS[act - 1] + a1, f"A{act}_ID", ",".join(collapse)))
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


# ---------------------------------------------------------------------------------------------- audio check
def _read_wav(path):
    with wave.open(path) as w:
        sr, ch, n = w.getframerate(), w.getnchannels(), w.getnframes()
        raw = np.frombuffer(w.readframes(n), dtype="<i2").astype(np.float32) / 32768.0
    return raw.reshape(-1, ch), sr


def check_audio(video_export):
    """Compare the exported sound with the untouched source, window by window.
    Dry windows (the start of every act) must match the source; effect windows must differ. Also reports peak level and the L/R balance of the pan sweep."""
    os.makedirs(PREVIEW_DIR, exist_ok=True)
    src_wav, out_wav = os.path.join(PREVIEW_DIR, "check_src.wav"), os.path.join(PREVIEW_DIR, "check_out.wav")
    subprocess.run(["ffmpeg", "-y", "-loglevel", "error", "-ss", str(SRC_START), "-t", str(TOTAL), "-i", SOURCE_VIDEO, "-vn", "-ac", "2", "-ar", "16000", src_wav], check=True)
    subprocess.run(["ffmpeg", "-y", "-loglevel", "error", "-i", video_export, "-vn", "-ac", "2", "-ar", "16000", out_wav], check=True)
    a2, sr = _read_wav(src_wav)
    b2, _ = _read_wav(out_wav)
    a, b = a2.mean(axis=1), b2.mean(axis=1)
    n = min(len(a), len(b), 4 * sr)
    cc = np.fft.irfft(np.fft.rfft(b[:n], 2 * n) * np.conj(np.fft.rfft(a[:n], 2 * n)))
    maxlag = int(0.25 * sr)
    cand = np.concatenate([cc[:maxlag], cc[-maxlag:]])
    idx = int(np.argmax(cand))
    lag = idx if idx < maxlag else idx - 2 * maxlag
    if abs(lag) < int(0.005 * sr):  # a few samples of "lag" is noise from the effect windows, not a real offset
        lag = 0
    if lag > 0:
        b, b2 = b[lag:], b2[lag:]
    elif lag < 0:
        a, a2 = a[-lag:], a2[-lag:]
    print(f"audio check: export is {len(b) / sr:.2f} s, source {len(a) / sr:.2f} s, alignment lag {lag / sr * 1000:.1f} ms", flush=True)

    def win(t0, t1):
        i0, i1 = int(t0 * sr), int(t1 * sr)
        x, y = a[i0:i1], b[i0:i1]
        if len(x) < 100 or len(y) < 100:
            return None
        k = min(len(x), len(y))
        x, y = x[:k], y[:k]
        corr = float(np.dot(x, y) / (np.sqrt(np.dot(x, x) * np.dot(y, y)) + 1e-12))
        db = 20 * np.log10((np.sqrt(np.mean(y * y)) + 1e-9) / (np.sqrt(np.mean(x * x)) + 1e-9))
        return corr, float(db)

    rows, bad = [], 0
    print(f"{'act':>3} {'window':<24} {'span (s)':<13} {'corr':>6} {'level':>8}  verdict", flush=True)
    for n_act in range(1, 7):
        s0 = STARTS[n_act - 1]
        for lab, rs, rd in NAMES[n_act]:
            t0, t1 = s0 + rs + (0.0 if lab == "ORIGINAL" else 0.3), s0 + rs + rd - (0.0 if lab == "ORIGINAL" else 0.2)
            r = win(t0, t1)
            if r is None:
                continue
            corr, db = r
            if lab == "ORIGINAL":
                # a neutral effect can still add a little latency (the pitch shifter's grains do), so allow up to 50 ms of shift before calling it altered
                best, best_lag = corr, 0
                for sh in range(-int(0.05 * sr), int(0.05 * sr) + 1, 4):
                    i0, i1 = int(t0 * sr), int(t1 * sr)
                    if i0 + sh < 0 or i1 + sh > len(b):
                        continue
                    x, y = a[i0:i1], b[i0 + sh:i1 + sh]
                    c = float(np.dot(x, y) / (np.sqrt(np.dot(x, x) * np.dot(y, y)) + 1e-12))
                    if c > best:
                        best, best_lag = c, sh
                corr = best
                ok = corr > 0.95
                verdict = "dry matches source" if best_lag == 0 else f"dry matches source (shifted {best_lag / sr * 1000:.0f} ms)"
                if not ok:
                    verdict = "DRY WINDOW DIFFERS"
            else:
                ok = corr < 0.97 or abs(db) > 1.5
                verdict = "effect audible" if ok else "NO CHANGE DETECTED"
            bad += 0 if ok else 1
            rows.append({"act": n_act, "window": lab, "t0": round(t0, 2), "t1": round(t1, 2), "corr": round(corr, 3), "level_db": round(db, 1), "ok": ok})
            print(f"{n_act:>3} {lab:<24} {t0:5.2f}-{t1:5.2f}   {corr:6.3f} {db:+7.1f} dB  {verdict}", flush=True)
    # pan sweep: left vs right level while the voice moves from hard left to hard right (Act 4, 3.9-4.4 s)
    p0 = STARTS[3] + 3.95
    i0, i1 = int(p0 * sr), int((p0 + 0.2) * sr)
    j0, j1 = int((STARTS[3] + 4.3) * sr), int((STARTS[3] + 4.5) * sr)
    lr = lambda lo, hi: 20 * np.log10((np.sqrt(np.mean(b2[lo:hi, 0] ** 2)) + 1e-9) / (np.sqrt(np.mean(b2[lo:hi, 1] ** 2)) + 1e-9))
    print(f"pan sweep: L-R balance {lr(i0, i1):+.1f} dB near 3.95 s, {lr(j0, j1):+.1f} dB near 4.3 s (should swing from positive to negative)", flush=True)
    peak = float(np.max(np.abs(b2)))
    print(f"peak level {20 * np.log10(peak + 1e-9):.1f} dBFS ({'OK' if peak < 0.99 else 'CLIPPING'}); {bad} window(s) flagged", flush=True)
    with open(os.path.join(PREVIEW_DIR, "audio_check.json"), "w") as f:
        json.dump({"lag_ms": lag / sr * 1000, "peak": peak, "flagged": bad, "rows": rows}, f, indent=2)
    return bad


# ---------------------------------------------------------------------------------------------- main
def main():
    preview = "--preview" in sys.argv
    ui_test = "--ui-test" in sys.argv
    for dd in (h.CAPTURES_DIR, ASSET_DIR, PREVIEW_DIR):
        os.makedirs(dd, exist_ok=True)
    if "--check" in sys.argv:
        check_audio(h.VID_OUT)
        return
    if not os.path.isfile(VIDEO_PATH):
        shutil.copy2(SOURCE_VIDEO, VIDEO_PATH)

    p = {"video": VIDEO_PATH, "bg": os.path.join(ASSET_DIR, "bg.png"), "audio": os.path.join(ASSET_DIR, "narration_95s_125s.wav")}
    if not os.path.isfile(p["audio"]):  # the same 30 s of narration as the footage, cut losslessly (48 kHz stereo PCM)
        subprocess.run(["ffmpeg", "-y", "-loglevel", "error", "-ss", str(SRC_START), "-t", str(TOTAL), "-i", SOURCE_VIDEO, "-vn", "-ac", "2", "-ar", "48000",
                        "-c:a", "pcm_s16le", p["audio"]], check=True)
    bg_png(p["bg"])
    for i, col in enumerate(ACT_COL, start=1):
        p[f"panel{i}"] = os.path.join(ASSET_DIR, f"panel{i}.png")
        p[f"uline{i}"] = os.path.join(ASSET_DIR, f"uline{i}.png")
        panel_png(p[f"panel{i}"], col)
        uline_png(p[f"uline{i}"], col)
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
        ids = {k: int(v) for k, v in re.findall(r"(A\d_ID) (\d+)", out)}
        print("Save:", h.tool_text(h.mcp_call("export", {"action": "save"}, timeout=30)), flush=True)
        time.sleep(1.5)

        if preview:
            h.mcp_call("export", {"action": "timeline_view", "start": 0.0, "end": TOTAL, "fit_tracks": True}, timeout=30)
            tiles = []
            for t in (0.5, 1.9, 3.7, 5.6, 7.4, 9.2, 10.6, 12.0, 14.0, 16.0, 17.4, 18.2, 20.5, 22.6, 25.6, 26.9, 28.0, 29.0):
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
                        "select=eq(mod(n\\,10)\\,5),scale=640:-1,tile=4x4", "-frames:v", "1",
                        os.path.join(PREVIEW_DIR, "ui_test.png")], check=False)
        print("UI test sheet:", os.path.join(PREVIEW_DIR, "ui_test.png"), flush=True)
        return

    print("=== Rendering 60fps video export (with the audio) ===", flush=True)
    proc = h.launch_app()
    try:
        name = f"{PROJECT_NAME}_VideoOnly_60fps.mp4"
        src = os.path.expanduser(f"~/Documents/SparkyEdit/MCP Exports/{name}")
        if os.path.isfile(src):
            os.remove(src)
        print(h.tool_text(h.mcp_call("export", {"action": "start", "filename": name, "start": 0.0, "end": round(TOTAL, 3), "codec": "h264", "quality": "high", "include_audio": True}, timeout=30)), flush=True)
        deadline = time.monotonic() + 420.0
        while time.monotonic() < deadline:
            time.sleep(1.0)
            st, _ = json.JSONDecoder().raw_decode(h.tool_text(h.mcp_call("state", {}, timeout=15)))
            if not st.get("exportRunning", True) and os.path.isfile(src) and os.path.getsize(src) > 0:
                break
        else:
            raise RuntimeError("Video export timed out after 420s")
        shutil.copy2(src, h.VID_OUT)
    finally:
        h.stop_app(proc)

    print("=== Rendering 60fps UI video (6 captures joined, audio muxed from the export) ===", flush=True)
    ui_silent = os.path.join(PREVIEW_DIR, "ui_silent.mp4")
    capture_ui(ids, ui_silent)
    subprocess.run(["ffmpeg", "-y", "-loglevel", "error", "-i", ui_silent, "-i", h.VID_OUT, "-map", "0:v", "-map", "1:a", "-c:v", "copy", "-c:a", "aac", "-b:a", "192k",
                    "-shortest", h.UI_OUT], check=True)
    print("Saved:", h.UI_OUT, "and", h.VID_OUT, flush=True)
    h.contact_sheet(h.VID_OUT, os.path.join(h.CAPTURES_DIR, "promo_26_video_only_60fps_sheet.png"), dur=TOTAL)
    h.contact_sheet(h.UI_OUT, os.path.join(h.CAPTURES_DIR, "promo_26_ui_60fps_sheet.png"), dur=TOTAL)
    check_audio(h.VID_OUT)


if __name__ == "__main__":
    main()
