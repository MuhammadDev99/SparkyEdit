#!/usr/bin/env python3
"""Generate and render the sixth 10-second 60 fps promo showcase: Parameter Linking & Audio-Reactive Motion.

Showcases:
- Synthesized 120 BPM punchy electronic beat (sub-bass kick, mid snare/chord stabs, crisp 16th hi-hats)
- Live Audio Spectrum: Circular Ring (0.0-5.0s) and Mirror Bars (5.0-10.0s)
- No-code Parameter Linking (link.speffect) without keyframes:
  - Audio Bass driving Left Dial position Y & Master HDR Deep Glow Exposure
  - Cross-Clip Delayed Parameter Link driving Follower Satellite behind Left Dial (0.18s lag)
  - Audio Mid driving Right Dial rotation Z
  - Timeline Marker Pulse driving Expanding Beat Rings intensity (5.0-10.0s)
- Both 60 fps Application UI video (showing audio waveform + all tracks) and 60 fps Video+Audio export

Usage:
    python3 Dev/Promo/make_06_audio_reactive_project.py
"""

import json
import math
import os
import random
import shutil
import struct
import subprocess
import time
import urllib.request
import wave

from PIL import Image, ImageDraw, ImageFilter

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
EXE = os.path.join(ROOT, "bin", "Release", "net10.0", "SparkyEdit")
PROJECT_NAME = "Promo_06_Audio_Reactive"
OUT_DIR = os.path.join(os.path.expanduser("~"), "Documents", "SparkyEdit", PROJECT_NAME)
PROJECT_PATH = os.path.join(OUT_DIR, f"{PROJECT_NAME}.sparky")
BG_PATH = os.path.join(OUT_DIR, "studio_bg.png")
ORB_L_PATH = os.path.join(OUT_DIR, "badge_bass.png")
ORB_R_PATH = os.path.join(OUT_DIR, "badge_high.png")
FOLLOW_PATH = os.path.join(OUT_DIR, "badge_follow.png")
WAV_PATH = os.path.join(OUT_DIR, "synth_beat_120bpm.wav")
CAPTURES_DIR = os.path.join(ROOT, "devout", "promo", "captures")
UI_OUT = os.path.join(CAPTURES_DIR, "Promo_06_Audio_Reactive_UI_60fps.mp4")
VID_OUT = os.path.join(CAPTURES_DIR, "Promo_06_Audio_Reactive_VideoOnly_60fps.mp4")
MCP_PORT = 47609
MCP_URL = f"http://127.0.0.1:{MCP_PORT}/mcp"


def link_code(def_id: str, key: str, component: int = 0) -> int:
    """Exact match for SparkyEdit's LinkResolver.CodeOf(EffectRef, key, component)."""
    h = 2166136261
    for ch in f"{def_id}/{key}":
        h = ((h ^ ord(ch)) * 16777619) & 0xFFFFFFFF
    b = h & 0x0FFFFFFF
    if b == 0:
        b = 1
    return (b << 2) | (component & 3)


CODE_POS_Y = link_code("transform", "position", 1)
CODE_ROT_Z = link_code("transform", "rotation", 2)
CODE_GLOW_EXPOSURE = link_code("fx.deepglow", "exposure", 0)
CODE_BEATRINGS_INTENSITY = link_code("fx.beatrings", "intensity", 0)


def generate_beat_wav(path, duration=10.0, sr=48000):
    """Synthesize a punchy 120 BPM electronic beat with distinct bass, mid, and high energy."""
    os.makedirs(os.path.dirname(path), exist_ok=True)
    n_samples = int(duration * sr)
    rng = random.Random(2026)

    # Pre-build stereo float buffer
    left = [0.0] * n_samples
    right = [0.0] * n_samples

    beat_len = 0.5  # 120 BPM
    sixteenth = 0.125
    chord_freqs = [220.0, 261.63, 329.63, 392.0]  # Am7
    arp_freqs = [523.25, 659.25, 783.99, 1046.50, 783.99, 659.25, 880.0, 1174.66]

    for i in range(n_samples):
        t = i / sr
        beat_idx = int(t / beat_len)
        bt = t - beat_idx * beat_len  # time inside current 0.5s beat
        st_idx = int(t / sixteenth)
        st = t - st_idx * sixteenth  # time inside 16th note

        # 1. Sub-bass kick on every beat (0.0, 0.5, 1.0, ...)
        kick_env = math.exp(-bt * 11.5)
        kick_freq = 44.0 + 115.0 * math.exp(-bt * 28.0)
        # Integrate approximate phase cleanly via decaying sweep
        kick = math.sin(2.0 * math.pi * (44.0 * bt + (115.0 / 28.0) * (1.0 - math.exp(-bt * 28.0)))) * kick_env * 0.72

        # 2. Snare + Am7 chord stab on beats 2 & 4 (beat_idx % 2 == 1)
        mid_sig = 0.0
        if beat_idx % 2 == 1:
            stab_env = math.exp(-bt * 7.5)
            chord = 0.0
            for cf in chord_freqs:
                # Band-rich soft sawtooth approximation
                chord += (math.sin(2.0 * math.pi * cf * bt) + 0.45 * math.sin(4.0 * math.pi * cf * bt) + 0.2 * math.sin(6.0 * math.pi * cf * bt))
            chord *= 0.11 * stab_env
            snare = (rng.random() * 2.0 - 1.0) * math.exp(-bt * 18.0) * 0.25
            mid_sig = chord + snare

        # 3. Crisp 16th-note hi-hats + sparkling arpeggio
        hat_amp = 0.14 if (st_idx % 2 == 1) else 0.06
        hat = (rng.random() * 2.0 - 1.0) * math.exp(-st * 48.0) * hat_amp
        af = arp_freqs[st_idx % len(arp_freqs)]
        arp = math.sin(2.0 * math.pi * af * st) * math.exp(-st * 14.0) * 0.12

        # Subtle stereo width on arp & chord
        pan = 0.22 * math.sin(t * 2.5)
        l_val = kick + mid_sig * (1.0 - pan) + hat * 0.9 + arp * (1.0 + pan)
        r_val = kick + mid_sig * (1.0 + pan) + hat * 1.1 + arp * (1.0 - pan)
        left[i] = l_val
        right[i] = r_val

    peak = max(max(abs(x) for x in left), max(abs(x) for x in right), 1e-6)
    scale = 0.85 / peak
    pcm = bytearray(n_samples * 4)
    for i in range(n_samples):
        lv = max(-32767, min(32767, int(left[i] * scale * 32767.0)))
        rv = max(-32767, min(32767, int(right[i] * scale * 32767.0)))
        struct.pack_into("<hh", pcm, i * 4, lv, rv)

    with wave.open(path, "wb") as wf:
        wf.setnchannels(2)
        wf.setsampwidth(2)
        wf.setframerate(sr)
        wf.writeframes(bytes(pcm))


def generate_visual_assets():
    """Generate studio_bg.png and 3 glowing neon dial/satellite badges with alpha transparency."""
    os.makedirs(OUT_DIR, exist_ok=True)
    rng = random.Random(606)

    # 1. studio_bg.png (1920x1080)
    w, h = 1920, 1080
    rw, rh = 960, 540
    buf = bytearray(rw * rh * 3)
    cx, cy = rw * 0.5, rh * 0.50
    for y in range(rh):
        ny = y / rh
        dy = (y - cy) / (rh * 0.55)
        row_off = y * rw * 3
        for x in range(rw):
            dx = (x - cx) / (rw * 0.58)
            rad = math.exp(-(dx * dx + dy * dy) * 1.35)
            vignette = 1.0
            if ny < 0.17:
                vignette = 0.35 + 0.65 * (ny / 0.17)
            elif ny > 0.82:
                vignette = 0.35 + 0.65 * ((1.0 - ny) / 0.18)
            dither = (rng.random() - 0.5) * 1.2
            idx = row_off + x * 3
            buf[idx] = max(0, min(255, int((5.0 + rad * 18.0) * vignette + dither)))
            buf[idx + 1] = max(0, min(255, int((7.0 + rad * 22.0) * vignette + dither)))
            buf[idx + 2] = max(0, min(255, int((18.0 + rad * 52.0) * vignette + dither)))

    bg = Image.frombytes("RGB", (rw, rh), bytes(buf)).resize((w, h), Image.Resampling.BICUBIC).convert("RGBA")
    grid = Image.new("RGBA", (w, h), (0, 0, 0, 0))
    gdraw = ImageDraw.Draw(grid)
    for y in range(180, 920, 46):
        gdraw.line([(0, y), (w, y)], fill=(56, 189, 248, 16), width=1)
    for x in range(0, w, 96):
        gdraw.line([(x, 160), (x, 920)], fill=(129, 140, 248, 14), width=1)
    bg = Image.alpha_composite(bg, grid)
    bg.convert("RGB").save(BG_PATH, "PNG")

    # Helper to draw glowing geometric ring dial
    def save_dial(path, size, primary_rgb, accent_rgb, ticks=12, inner_diamond=False):
        im = Image.new("RGBA", (size, size), (0, 0, 0, 0))
        glow = Image.new("RGBA", (size, size), (0, 0, 0, 0))
        gd = ImageDraw.Draw(glow)
        c = size // 2
        r_outer = int(size * 0.36)
        r_inner = int(size * 0.22)
        gd.ellipse((c - r_outer, c - r_outer, c + r_outer, c + r_outer), outline=(*primary_rgb, 210), width=max(6, size // 22))
        gd.ellipse((c - r_inner, c - r_inner, c + r_inner, c + r_inner), fill=(*accent_rgb, 140))
        glow = glow.filter(ImageFilter.GaussianBlur(radius=max(6, size // 22)))
        im = Image.alpha_composite(im, glow)

        d = ImageDraw.Draw(im)
        d.ellipse((c - r_outer, c - r_outer, c + r_outer, c + r_outer), outline=(*primary_rgb, 255), width=max(4, size // 36))
        d.ellipse((c - r_inner, c - r_inner, c + r_inner, c + r_inner), outline=(255, 255, 255, 235), width=max(2, size // 64))
        for k in range(ticks):
            ang = 2.0 * math.pi * k / ticks
            x1 = c + math.cos(ang) * (r_inner + size * 0.03)
            y1 = c + math.sin(ang) * (r_inner + size * 0.03)
            x2 = c + math.cos(ang) * (r_outer - size * 0.03)
            y2 = c + math.sin(ang) * (r_outer - size * 0.03)
            d.line([(x1, y1), (x2, y2)], fill=(255, 255, 255, 210), width=max(2, size // 80))
        if inner_diamond:
            r_d = int(size * 0.13)
            d.polygon([(c, c - r_d), (c + r_d, c), (c, c + r_d), (c - r_d, c)], fill=(255, 255, 255, 235), outline=(*primary_rgb, 255))
        else:
            r_c = int(size * 0.07)
            d.ellipse((c - r_c, c - r_c, c + r_c, c + r_c), fill=(255, 255, 255, 245))
        im.save(path, "PNG")

    save_dial(ORB_L_PATH, 320, (34, 211, 238), (56, 189, 248), ticks=16, inner_diamond=False)
    save_dial(ORB_R_PATH, 320, (244, 114, 182), (251, 191, 36), ticks=12, inner_diamond=True)
    save_dial(FOLLOW_PATH, 180, (251, 191, 36), (253, 224, 71), ticks=8, inner_diamond=True)


def write_empty_shell():
    os.makedirs(OUT_DIR, exist_ok=True)
    tracks = [
        {"Id": i + 1, "Index": i, "Name": f"T{i + 1}", "Kind": "Video", "Muted": False, "Solo": False, "Locked": False, "Visible": True, "SyncLocked": False, "Height": 44.0, "Clips": [], "Transitions": []}
        for i in range(10)
    ]
    markers = [
        {"Id": 1, "Start": 0,   "Name": "Beat Pulse 1", "Color": "Blue"},
        {"Id": 2, "Start": 120, "Name": "Beat Pulse 2", "Color": "Cyan"},
        {"Id": 3, "Start": 240, "Name": "Beat Pulse 3", "Color": "Amber"},
        {"Id": 4, "Start": 360, "Name": "Beat Pulse 4", "Color": "Magenta"},
        {"Id": 5, "Start": 480, "Name": "Beat Pulse 5", "Color": "Green"},
    ]
    project = {
        "Format": "sparky",
        "FormatVersion": 13,
        "WrittenBy": "make_06_audio_reactive_project.py",
        "SavedAtUtc": "2026-12-13T00:00:00Z",
        "Project": {"Name": PROJECT_NAME, "ActiveTimelineId": 1},
        "Assets": [],
        "Timelines": [{
            "Id": 1,
            "Name": PROJECT_NAME,
            "FrameRate": "Fps60",
            "Width": 1920,
            "Height": 1080,
            "SampleRate": 48000,
            "PlayheadPosition": 0,
            "Zoom": 1.0,
            "ScrollOffsetX": 0.0,
            "ScrollOffsetY": 0.0,
            "Tracks": tracks,
            "Markers": markers,
        }],
        "OpenTimelineIds": [1],
        "NextId": 100,
    }
    with open(PROJECT_PATH, "w", encoding="utf-8") as f:
        json.dump(project, f, indent=2)


def mcp_call(name, arguments, timeout=180):
    req = urllib.request.Request(
        MCP_URL,
        data=json.dumps({"jsonrpc": "2.0", "id": 1, "method": "tools/call", "params": {"name": name, "arguments": arguments}}).encode("utf-8"),
        headers={"Content-Type": "application/json"},
    )
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        return json.loads(resp.read().decode("utf-8"))


def build_populate_script():
    esc_wav = WAV_PATH.replace("\\", "\\\\").replace('"', '\\"')
    esc_bg = BG_PATH.replace("\\", "\\\\").replace('"', '\\"')
    esc_l = ORB_L_PATH.replace("\\", "\\\\").replace('"', '\\"')
    esc_r = ORB_R_PATH.replace("\\", "\\\\").replace('"', '\\"')
    esc_f = FOLLOW_PATH.replace("\\", "\\\\").replace('"', '\\"')

    return f"""
// Track 0 (T1): 120 BPM Synthesized Beat Audio
var wavAsset = Sparky.Assets.Import("{esc_wav}");
var audio = Sparky.Timeline.AddClip(wavAsset, 0, 0.0, 10.0);

// Track 1 (T2): Studio Backdrop
var bgAsset = Sparky.Assets.Import("{esc_bg}");
var bg = Sparky.Timeline.AddClip(bgAsset, 1, 0.0, 10.0);
bg.Effect("transform").Set("mode3d", false).Set("trackOrder", true);

// Track 2 (T3): Live Audio Spectrum (Act 1: Circular Ring 0-5s, Act 2: Mirror Bars 5-10s)
var spec1 = Sparky.Timeline.AddAdjustment(0.0, 5.0, 2);
spec1.Effect("audiospectrum")
    .Set("Style", 2)
    .Set("Sensitivity", 125.0)
    .Set("Bar Count", 48.0)
    .Set("Glow", 75.0)
    .Set("Hue", 195.0)
    .Set("Hue Spread", 110.0)
    .Set("Mix", 100.0);

var spec2 = Sparky.Timeline.AddAdjustment(5.0, 5.0, 2);
spec2.Effect("audiospectrum")
    .Set("Style", 1)
    .Set("Sensitivity", 125.0)
    .Set("Bar Count", 44.0)
    .Set("Glow", 75.0)
    .Set("Hue", 290.0)
    .Set("Hue Spread", 120.0)
    .Set("Mix", 100.0);

// Track 3 (T4): Expanding Beat Rings (5-10s) driven by Timeline Marker Pulse Link
var ringsAdj = Sparky.Timeline.AddAdjustment(5.0, 5.0, 3);
ringsAdj.Effect("beatrings")
    .Set("Frequency", 5.0)
    .Set("Speed", 95.0)
    .Set("Wave Kick", 35.0)
    .Set("Thickness", 24.0)
    .Set("Intensity", 65.0);
ringsAdj.Effect("link")
    .Set("target", {CODE_BEATRINGS_INTENSITY})
    .Set("sourcekind", 4)
    .Set("markerdecay", 0.40)
    .Set("outmin", 35.0)
    .Set("outmax", 115.0);

// Track 4 (T5): Left Dial driven by Audio Bass -> Position Y (no keyframes)
var orbLAsset = Sparky.Assets.Import("{esc_l}");
var leftDial = Sparky.Timeline.AddClip(orbLAsset, 4, 0.0, 10.0);
leftDial.Effect("transform").Set("mode3d", false).Set("position", -37.0, 2.0).Set("scale", 50.0, 50.0);
leftDial.Effect("link")
    .Set("target", {CODE_POS_Y})
    .Set("sourcekind", 2)
    .Set("sourceclip", audio.Id)
    .Set("source", 5)
    .Set("attack", 0.02)
    .Set("release", 0.14)
    .Set("outmin", 8.0)
    .Set("outmax", -14.0);

// Track 5 (T6): Follower Satellite driven by Cross-Clip Delayed Link reading Left Dial Position Y (0.18s lag)
var followAsset = Sparky.Assets.Import("{esc_f}");
var follower = Sparky.Timeline.AddClip(followAsset, 5, 0.0, 10.0);
follower.Effect("transform").Set("mode3d", false).Set("position", -26.5, 2.0).Set("scale", 42.0, 42.0);
follower.Effect("link")
    .Set("target", {CODE_POS_Y})
    .Set("sourcekind", 0)
    .Set("sourceclip", leftDial.Id)
    .Set("source", {CODE_POS_Y})
    .Set("delay", 0.18)
    .Set("smooth", 0.08)
    .Set("inmin", -14.0)
    .Set("inmax", 8.0)
    .Set("outmin", -14.0)
    .Set("outmax", 8.0);

// Track 6 (T7): Right Dial driven by Audio Mid -> Rotation Z (no keyframes)
var orbRAsset = Sparky.Assets.Import("{esc_r}");
var rightDial = Sparky.Timeline.AddClip(orbRAsset, 6, 0.0, 10.0);
rightDial.Effect("transform").Set("mode3d", false).Set("position", 37.0, 2.0).Set("scale", 50.0, 50.0);
rightDial.Effect("link")
    .Set("target", {CODE_ROT_Z})
    .Set("sourcekind", 2)
    .Set("sourceclip", audio.Id)
    .Set("source", 6)
    .Set("attack", 0.03)
    .Set("release", 0.16)
    .Set("outmin", -25.0)
    .Set("outmax", 95.0);

// Track 7 (T8): Master HDR Bloom driven by Audio Bass -> Deep Glow Exposure
var glowAdj = Sparky.Timeline.AddAdjustment(0.0, 10.0, 7);
glowAdj.Effect("deepglow")
    .Set("Threshold", 48.0)
    .Set("Exposure", 70.0)
    .Set("Radius", 115.0)
    .Set("Chromatic", 25.0)
    .Set("Core Weight", 45.0);
glowAdj.Effect("link")
    .Set("target", {CODE_GLOW_EXPOSURE})
    .Set("sourcekind", 2)
    .Set("sourceclip", audio.Id)
    .Set("source", 5)
    .Set("attack", 0.02)
    .Set("release", 0.15)
    .Set("outmin", 45.0)
    .Set("outmax", 115.0);

// Track 8 (T9): Act Subtitles
var sub1 = Sparky.Timeline.AddText("01 / LIVE AUDIO SPECTRUM  ·  BASS, MID & HIGH LINKING", 0.0, 5.0, 8, size: 36, color: "#7FE0FF", bold: true, font: "Ubuntu Sans");
sub1.Effect("transform").Set("mode3d", false).Set("position", 0.0, 41.0);
sub1.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.25, 100.0).Key("opacity", 4.75, 100.0).Key("opacity", 5.0, 0.0);

var sub2 = Sparky.Timeline.AddText("02 / MIRROR EQUALIZER  ·  MARKER PULSES & DELAYED FOLLOW LINK", 5.0, 5.0, 8, size: 36, color: "#FDE047", bold: true, font: "Ubuntu Sans");
sub2.Effect("transform").Set("mode3d", false).Set("position", 0.0, 41.0);
sub2.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.25, 100.0).Key("opacity", 4.75, 100.0).Key("opacity", 5.0, 0.0);

// Track 9 (T10): Header Title (0.0-10.0s)
var title = Sparky.Timeline.AddText("AUDIO-REACTIVE & PARAMETER LINKING", 0.0, 10.0, 9, size: 70, color: "#FFFFFF", bold: true, font: "Ubuntu Sans");
title.Effect("transform").Set("mode3d", false).Set("position", 0.0, -40.0);
title.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.35, 100.0);
"""


def main():
    os.makedirs(CAPTURES_DIR, exist_ok=True)
    generate_beat_wav(WAV_PATH)
    generate_visual_assets()
    write_empty_shell()

    lock = PROJECT_PATH + ".lock"
    if os.path.isfile(lock):
        os.remove(lock)

    proc = subprocess.Popen(
        [EXE, PROJECT_PATH, f"--mcp-port={MCP_PORT}"],
        cwd=ROOT,
        stdout=subprocess.DEVNULL,
        stderr=subprocess.DEVNULL,
    )

    try:
        ready = False
        deadline = time.monotonic() + 30.0
        while time.monotonic() < deadline:
            if proc.poll() is not None:
                raise RuntimeError(f"SparkyEdit exited early with code {proc.returncode}")
            try:
                res = mcp_call("state", {}, timeout=3)
                txt = res.get("result", {}).get("content", [{}])[0].get("text", "")
                st, _ = json.JSONDecoder().raw_decode(txt)
                if st.get("editorReady") and st.get("projectOpen"):
                    ready = True
                    break
            except Exception:
                pass
            time.sleep(0.5)

        if not ready:
            raise RuntimeError("SparkyEdit did not reach editorReady/projectOpen within 30s")

        time.sleep(2.0)

        print("=== Populating Promo_06_Audio_Reactive ===", flush=True)
        sc_res = mcp_call("script", {"code": build_populate_script()}, timeout=60)
        print(json.dumps(sc_res, indent=2), flush=True)
        if sc_res.get("result", {}).get("isError"):
            raise RuntimeError("Populate script failed")

        save_res = mcp_call("export", {"action": "save"}, timeout=30)
        print("Save:", save_res.get("result", {}).get("content", [{}])[0].get("text", ""), flush=True)

        time.sleep(1.5)

        print("=== Rendering 60fps UI video ===", flush=True)
        ui_res = mcp_call("export", {
            "action": "ui_video",
            "start": 0.0,
            "end": 10.0,
            "fps": 60,
            "out_path": UI_OUT,
        }, timeout=240)
        print(json.dumps(ui_res, indent=2), flush=True)
        if ui_res.get("result", {}).get("isError"):
            raise RuntimeError("UI video export failed")

        print("=== Rendering 60fps video+audio export ===", flush=True)
        vid_res = mcp_call("export", {
            "action": "start",
            "filename": "Promo_06_Audio_Reactive_VideoOnly_60fps.mp4",
            "start": 0.0,
            "end": 10.0,
            "codec": "h264",
            "quality": "high",
            "include_audio": True,
        }, timeout=30)
        print(json.dumps(vid_res, indent=2), flush=True)

        exported_src = os.path.expanduser("~/Documents/SparkyEdit/MCP Exports/Promo_06_Audio_Reactive_VideoOnly_60fps.mp4")
        exp_deadline = time.monotonic() + 180.0
        while time.monotonic() < exp_deadline:
            time.sleep(1.0)
            state_res = mcp_call("state", {}, timeout=15)
            state_txt = state_res.get("result", {}).get("content", [{}])[0].get("text", "")
            st_obj, _ = json.JSONDecoder().raw_decode(state_txt)
            if not st_obj.get("exportRunning", True) and os.path.isfile(exported_src) and os.path.getsize(exported_src) > 0:
                print("Export finished:", exported_src, flush=True)
                break
        else:
            raise RuntimeError("Video export timed out after 180s")

        shutil.copy2(exported_src, VID_OUT)
        print("Saved:", UI_OUT, "and", VID_OUT, flush=True)
    finally:
        if proc.poll() is None:
            proc.terminate()
            try:
                proc.wait(timeout=5)
            except subprocess.TimeoutExpired:
                proc.kill()
                proc.wait()
        if os.path.isfile(lock):
            try:
                os.remove(lock)
            except OSError:
                pass


if __name__ == "__main__":
    main()
