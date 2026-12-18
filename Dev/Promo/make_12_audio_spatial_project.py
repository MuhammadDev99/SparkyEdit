#!/usr/bin/env python3
"""Generate and render the twelfth 10-second 60 fps promo showcase: Audio Suite & 3D Spatial Audio.

Showcases:
- Act 1 (0.0-2.5s): 17 Built-In Audio FX (Filter sweep, Ping-Pong Echo, Reverb, Bitcrusher) + Mirror Bars Audio Spectrum
- Act 2 (2.5-5.0s): Procedural Transition SFX (Whoosh, Riser, Impact, Zap) synthesized on picture transitions + Glow Wave Spectrum
- Act 3 (5.0-7.5s): Beat & Tempo Detector (Sparky.Audio.Beats -> timeline beat markers + Circular Ring Spectrum + beat-synced motion)
- Act 4 (7.5-10.0s): CUDA 3D Raytraced Spatial Audio (libAudioRT.so on RTX 3090: orbiting 3D speaker inside a 3D room with reflections, reverb, and Doppler)
- Both 60 fps Application UI video and 60 fps Video+Audio export

Usage:
    python3 Dev/Promo/make_12_audio_spatial_project.py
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
PROJECT_NAME = "Promo_12_Audio_Spatial"
OUT_DIR = os.path.join(os.path.expanduser("~"), "Documents", "SparkyEdit", PROJECT_NAME)
PROJECT_PATH = os.path.join(OUT_DIR, f"{PROJECT_NAME}.sparky")
MEDIA_DIR = os.path.join(OUT_DIR, "media")
BG_PATH = os.path.join(MEDIA_DIR, "bg_studio.png")
CARDS = [os.path.join(MEDIA_DIR, f"card_t{i}.png") for i in range(1, 5)]
WAV_ACT1 = os.path.join(MEDIA_DIR, "act1_synth_fx.wav")
WAV_ACT3 = os.path.join(MEDIA_DIR, "act3_beat_128bpm.wav")
WAV_ACT4 = os.path.join(MEDIA_DIR, "act4_spatial_source.wav")
CAPTURES_DIR = os.path.join(ROOT, "devout", "promo", "captures")
UI_OUT = os.path.join(CAPTURES_DIR, f"{PROJECT_NAME}_UI_60fps.mp4")
VID_OUT = os.path.join(CAPTURES_DIR, f"{PROJECT_NAME}_VideoOnly_60fps.mp4")
MCP_PORT = 47614
MCP_URL = f"http://127.0.0.1:{MCP_PORT}/mcp"


def write_wav_stereo(path, samples_l, samples_r, sr=48000):
    os.makedirs(os.path.dirname(path), exist_ok=True)
    peak = max(max(abs(x) for x in samples_l), max(abs(x) for x in samples_r), 1e-6)
    scale = 0.85 / peak
    n = len(samples_l)
    pcm = bytearray(n * 4)
    for i in range(n):
        lv = max(-32767, min(32767, int(samples_l[i] * scale * 32767.0)))
        rv = max(-32767, min(32767, int(samples_r[i] * scale * 32767.0)))
        struct.pack_into("<hh", pcm, i * 4, lv, rv)
    with wave.open(path, "wb") as wf:
        wf.setnchannels(2)
        wf.setsampwidth(2)
        wf.setframerate(sr)
        wf.writeframes(bytes(pcm))


def generate_audio_assets(sr=48000):
    """Synthesize distinct, clean test audio for Acts 1, 3, and 4."""
    # Act 1 (2.5s): Evolving rich harmonic synth arpeggio + pad (great for filter/echo/reverb/bitcrusher)
    n1 = int(2.5 * sr)
    arp_notes = [220.0, 277.18, 329.63, 440.0, 554.37, 659.25, 554.37, 440.0, 329.63, 277.18]
    l1, r1 = [0.0] * n1, [0.0] * n1
    step_dur = 0.25
    for i in range(n1):
        t = i / sr
        idx = min(len(arp_notes) - 1, int(t / step_dur))
        nt = t - idx * step_dur
        f = arp_notes[idx]
        env = math.exp(-nt * 6.0) * min(1.0, nt / 0.008)
        lead = (math.sin(2.0 * math.pi * f * t) + 0.55 * math.sin(4.0 * math.pi * f * t) + 0.3 * math.sin(6.0 * math.pi * f * t)) * env
        pad = (math.sin(2.0 * math.pi * 110.0 * t) + 0.5 * math.sin(2.0 * math.pi * 164.81 * t)) * 0.35
        pan = 0.25 * math.sin(2.0 * math.pi * 0.8 * t)
        l1[i] = lead * (1.0 - pan) + pad
        r1[i] = lead * (1.0 + pan) + pad
    write_wav_stereo(WAV_ACT1, l1, r1, sr)

    # Act 3 (5.0s so BeatAnalysis has 10+ beats; trimmed to 2.5s after analysis): Punchy 128 BPM kick + snare + bassline
    n3 = int(5.0 * sr)
    beat_len = 60.0 / 128.0
    rng = random.Random(1203)
    l3, r3 = [0.0] * n3, [0.0] * n3
    for i in range(n3):
        t = i / sr
        b_idx = int(t / beat_len)
        bt = t - b_idx * beat_len
        kick = math.sin(2.0 * math.pi * (46.0 * bt + (120.0 / 30.0) * (1.0 - math.exp(-bt * 30.0)))) * math.exp(-bt * 12.0) * 0.85
        snare = ((rng.random() * 2.0 - 1.0) * math.exp(-bt * 19.0) * 0.35) if (b_idx % 2 == 1) else 0.0
        bass = math.sin(2.0 * math.pi * 92.5 * t) * (0.25 + 0.25 * math.exp(-bt * 5.0))
        sig = kick + snare + bass
        l3[i] = sig
        r3[i] = sig
    write_wav_stereo(WAV_ACT3, l3, r3, sr)

    # Act 4 (2.5s): Crisp dry mono rhythmic pluck + transient click (ideal for 3D raytraced room reflections & Doppler)
    n4 = int(2.5 * sr)
    l4, r4 = [0.0] * n4, [0.0] * n4
    pulse_dur = 0.25
    freqs4 = [330.0, 440.0, 493.88, 659.25, 587.33, 440.0, 392.0, 440.0, 523.25, 659.25]
    for i in range(n4):
        t = i / sr
        idx = min(len(freqs4) - 1, int(t / pulse_dur))
        pt = t - idx * pulse_dur
        f = freqs4[idx]
        pluck = (math.sin(2.0 * math.pi * f * pt) + 0.6 * math.sin(4.0 * math.pi * f * pt) + 0.35 * math.sin(6.0 * math.pi * f * pt)) * math.exp(-pt * 14.0) * min(1.0, pt / 0.003)
        click = math.sin(2.0 * math.pi * 1800.0 * pt) * math.exp(-pt * 90.0) * 0.35
        sig = pluck + click
        l4[i] = sig
        r4[i] = sig
    write_wav_stereo(WAV_ACT4, l4, r4, sr)


def generate_visual_assets():
    os.makedirs(MEDIA_DIR, exist_ok=True)
    w, h = 1920, 1080
    rw, rh = 960, 540
    rng = random.Random(1212)

    # 1. Studio backdrop for Acts 1 & 3
    buf = bytearray(rw * rh * 3)
    cx, cy = rw * 0.5, rh * 0.52
    for y in range(rh):
        ny = y / rh
        dy = (y - cy) / (rh * 0.55)
        row_off = y * rw * 3
        for x in range(rw):
            dx = (x - cx) / (rw * 0.58)
            rad = math.exp(-(dx * dx + dy * dy) * 1.35)
            vig = 0.4 + 0.6 * (ny / 0.16) if ny < 0.16 else (0.4 + 0.6 * ((1.0 - ny) / 0.18) if ny > 0.82 else 1.0)
            d = (rng.random() - 0.5) * 1.2
            idx = row_off + x * 3
            buf[idx] = max(0, min(255, int((5.0 + rad * 14.0) * vig + d)))
            buf[idx + 1] = max(0, min(255, int((10.0 + rad * 32.0) * vig + d)))
            buf[idx + 2] = max(0, min(255, int((20.0 + rad * 58.0) * vig + d)))
    bg = Image.frombytes("RGB", (rw, rh), bytes(buf)).resize((w, h), Image.Resampling.BICUBIC).convert("RGBA")
    grid = Image.new("RGBA", (w, h), (0, 0, 0, 0))
    gd = ImageDraw.Draw(grid)
    for y in range(180, 920, 48):
        gd.line([(0, y), (w, y)], fill=(56, 189, 248, 18), width=1)
    for x in range(0, w, 96):
        gd.line([(x, 160), (x, 920)], fill=(56, 189, 248, 14), width=1)
    Image.alpha_composite(bg, grid).convert("RGB").save(BG_PATH, "PNG")

    # 2. Four Act 2 Transition SFX Cards
    palettes = [
        ((14, 165, 233), (56, 189, 248)),   # Whoosh (Cyan)
        ((168, 85, 247), (244, 114, 182)),  # Riser (Violet/Pink)
        ((245, 158, 11), (253, 224, 71)),   # Impact (Amber/Gold)
        ((16, 185, 129), (110, 231, 183)),  # Zap (Emerald)
    ]
    for idx, (c1, c2) in enumerate(palettes):
        im = Image.new("RGB", (w, h), (7, 10, 22))
        d = ImageDraw.Draw(im)
        # Glowing diagonal neon frame & center waveform motif
        d.rectangle([160, 190, w - 160, h - 190], outline=c1, width=4)
        d.rectangle([176, 206, w - 176, h - 206], outline=c2, width=2)
        for k in range(28):
            bx = 320 + k * 46
            amp = int(50 + 160 * abs(math.sin((k + idx * 1.7) * 0.48)))
            d.rectangle([bx, h // 2 - amp, bx + 20, h // 2 + amp], fill=c1 if k % 2 == 0 else c2)
        glow = im.filter(ImageFilter.GaussianBlur(14))
        im = Image.blend(im, glow, 0.35)
        im.save(CARDS[idx], "PNG")


def write_empty_shell():
    os.makedirs(OUT_DIR, exist_ok=True)
    tracks = [
        {"Id": i + 1, "Index": i, "Name": f"T{i + 1}", "Kind": "Video", "Muted": False, "Solo": False, "Locked": False, "Visible": True, "SyncLocked": False, "Height": 44.0, "Clips": [], "Transitions": []}
        for i in range(11)
    ]
    markers = [
        {"Id": 1, "Start": 0,   "Name": "01 Audio FX", "Color": "Blue"},
        {"Id": 2, "Start": 150, "Name": "02 Transition SFX", "Color": "Magenta"},
        {"Id": 3, "Start": 300, "Name": "03 Beat Detector", "Color": "Amber"},
        {"Id": 4, "Start": 450, "Name": "04 CUDA 3D Spatial", "Color": "Cyan"},
    ]
    assets = [
        {
            "Id": 10, "Kind": "Material", "Name": "Room Floor", "InPool": True,
            "Material": {"BaseColor": 0xFF3A4D6E, "Metallic": 0.15, "Roughness": 0.35, "EmissiveColor": 0xFF000000, "EmissiveStrength": 0.0},
        },
        {
            "Id": 11, "Kind": "Material", "Name": "Acoustic Wall", "InPool": True,
            "Material": {"BaseColor": 0xFF426296, "Metallic": 0.1, "Roughness": 0.5, "EmissiveColor": 0xFF000000, "EmissiveStrength": 0.0},
        },
        {
            "Id": 12, "Kind": "Material", "Name": "Speaker Orb", "InPool": True,
            "Material": {"BaseColor": 0xFF38D9FF, "Metallic": 0.2, "Roughness": 0.15, "EmissiveColor": 0xFF38D9FF, "EmissiveStrength": 4.0},
        },
    ]
    project = {
        "Format": "sparky", "FormatVersion": 13, "WrittenBy": "make_12_audio_spatial_project.py", "SavedAtUtc": "2026-12-14T00:00:00Z",
        "Project": {"Name": PROJECT_NAME, "ActiveTimelineId": 1},
        "Assets": assets,
        "Timelines": [{
            "Id": 1, "Name": PROJECT_NAME, "FrameRate": "Fps60", "Width": 1920, "Height": 1080, "SampleRate": 48000,
            "PlayheadPosition": 0, "Zoom": 1.0, "ScrollOffsetX": 0.0, "ScrollOffsetY": 0.0, "Tracks": tracks, "Markers": markers,
        }],
        "OpenTimelineIds": [1], "NextId": 200,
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


def tool_text(res):
    return "".join(c.get("text", "") for c in res.get("result", {}).get("content", []) if c.get("type") == "text")


def build_populate_script():
    def esc(p):
        return p.replace("\\", "\\\\").replace('"', '\\"')

    return f"""
// Import Assets
var bgAsset = Sparky.Assets.Import("{esc(BG_PATH)}");
var c1Asset = Sparky.Assets.Import("{esc(CARDS[0])}");
var c2Asset = Sparky.Assets.Import("{esc(CARDS[1])}");
var c3Asset = Sparky.Assets.Import("{esc(CARDS[2])}");
var c4Asset = Sparky.Assets.Import("{esc(CARDS[3])}");
var wav1 = Sparky.Assets.Import("{esc(WAV_ACT1)}");
var wav3 = Sparky.Assets.Import("{esc(WAV_ACT3)}");
var wav4 = Sparky.Assets.Import("{esc(WAV_ACT4)}");

// ---------------------------------------------------------------- ACT 1 (0.0-2.5s): 17 Built-In Audio FX + Mirror Bars Spectrum
var bg1 = Sparky.Timeline.AddClip(bgAsset, 1, 0.0, 2.5);
bg1.Effect("transform").Set("mode3d", false).Set("trackOrder", true);

var a1 = Sparky.Timeline.AddClip(wav1, 0, 0.0, 2.5);
a1.Effect("audio-filter").Set("type", 0).Set("q", 4.5).Key("frequency", 0.0, 320.0).Key("frequency", 1.25, 6500.0).Key("frequency", 2.5, 900.0);
a1.Effect("audio-echo").Set("time", 220.0).Set("feedback", 55.0).Set("mix", 45.0).Set("mode", 1);
a1.Effect("audio-reverb").Set("room", 75.0).Set("damping", 35.0).Set("mix", 38.0);
a1.Effect("audio-bitcrusher").Set("bits", 6.0).Set("rate", 10000.0).Key("mix", 0.0, 0.0).Key("mix", 1.4, 0.0).Key("mix", 1.8, 70.0).Key("mix", 2.4, 0.0);

var spec1 = Sparky.Timeline.AddAdjustment(0.0, 2.5, 2);
spec1.Effect("audiospectrum").Set("Style", 1).Set("Sensitivity", 95.0).Set("Bar Count", 48.0).Set("Glow", 90.0).Set("Hue", 190.0).Set("Hue Spread", 110.0).Set("Mix", 100.0);

// ---------------------------------------------------------------- ACT 2 (2.5-5.0s): Procedural Transition SFX on 4 Cuts
var p1 = Sparky.Timeline.AddClip(c1Asset, 1, 2.5, 0.625);
var p2 = Sparky.Timeline.AddClip(c2Asset, 1, 3.125, 0.625);
var p3 = Sparky.Timeline.AddClip(c3Asset, 1, 3.75, 0.625);
var p4 = Sparky.Timeline.AddClip(c4Asset, 1, 4.375, 0.625);
foreach (var p in new[] {{ p1, p2, p3, p4 }})
    p.Effect("transform").Set("mode3d", false).Set("trackOrder", true);

Sparky.Transitions.In(p1, "slide", 0.25).SetSound("whoosh", 120.0);
Sparky.Transitions.Between(p1, p2, "zoom", 0.28).SetSound("riser", 120.0);
Sparky.Transitions.Between(p2, p3, "glitch", 0.28).SetSound("impact", 130.0);
Sparky.Transitions.Between(p3, p4, "crossdissolve", 0.28).SetSound("zap", 120.0);

string[] sfxLabels = {{ "WHOOSH", "RISER", "IMPACT", "ZAP" }};
string[] sfxColors = {{ "#38BDF8", "#F472B6", "#FBBF24", "#34D399" }};
for (int i = 0; i < 4; i++)
{{
    var lbl = Sparky.Timeline.AddText(sfxLabels[i], 2.5 + i * 0.625, 0.625, 3, size: 110, color: sfxColors[i], bold: true, font: "Bebas Neue");
    lbl.Effect("transform").Set("mode3d", false).Set("position", 0.0, -14.0);
}}

var spec2 = Sparky.Timeline.AddAdjustment(2.5, 2.5, 2);
spec2.Effect("audiospectrum").Set("Style", 3).Set("Sensitivity", 180.0).Set("Bar Count", 56.0).Set("Glow", 130.0).Set("Hue", 280.0).Set("Hue Spread", 140.0).Set("Mix", 100.0);

// ---------------------------------------------------------------- ACT 3 (5.0-7.5s): Beat & Tempo Detector + Auto Markers
var bg3 = Sparky.Timeline.AddClip(bgAsset, 1, 5.0, 2.5);
bg3.Effect("transform").Set("mode3d", false).Set("trackOrder", true);
var a3 = Sparky.Timeline.AddClip(wav3, 0, 5.0, 5.0);

var beats = Sparky.Audio.Beats(start: 5.0, end: 10.0, minBpm: 110.0, maxBpm: 145.0);
a3.SetLength(2.5);
double[] act3Beats = beats.Times.Where(t => t <= 7.5).ToArray();
foreach (double bt in act3Beats)
    Sparky.Markers.Add(bt, "Beat", "Amber");
Sparky.Motion.ShakeOnBeats(bg3, act3Beats, amount: 2.0, duration: 0.18, rotate: 1.2);
Log($"BEATS={{beats.Times.Length}} ACT3={{act3Beats.Length}} BPM={{beats.Bpm:F1}} NOTE={{beats.Note}}");

var spec3 = Sparky.Timeline.AddAdjustment(5.0, 2.5, 2);
spec3.Effect("audiospectrum").Set("Style", 2).Set("Sensitivity", 105.0).Set("Bar Count", 48.0).Set("Glow", 100.0).Set("Hue", 35.0).Set("Hue Spread", 120.0).Set("Mix", 100.0);

// ---------------------------------------------------------------- ACT 4 (7.5-10.0s): CUDA 3D Raytraced Spatial Audio Room
var sky = Sparky.Timeline.AddShape("Sky", 7.5, 2.5, 1);
sky.Effect("sky").Set("timeOfDay", 17.5).Set("cloudCoverage", 35.0).Set("stars", 60.0).Set("lightScene", 1.0).Set("lightIntensity", 130.0);

var light = Sparky.Timeline.AddShape("Light", 7.5, 2.5, 2);
light.Effect("transform").Set("position", 0.0, -14.0, 20.0);
light.Effect("light").Set("intensity", 260.0).Set("range", 80.0);

var cam = Sparky.Timeline.AddShape("Camera", 7.5, 2.5, 3);
cam.Effect("transform").Set("position", 0.0, -4.0, 0.0).Set("rotation", 6.0, 0.0, 0.0);

// Acoustic Room Geometry (Floor + Left/Right/Back Walls) for CUDA raytraced reflections
// Note: SparkyEdit 3D primitive Transform scale is in percent (100% = base unit).
var floor = Sparky.Timeline.AddShape("Cube", 7.5, 2.5, 4);
floor.Effect("transform").Set("position", 0.0, 260.0, -350.0).Set("scale", 2200.0, 40.0, 2200.0);
floor.Effect("material").Set("materialAsset", 10.0);

var wallL = Sparky.Timeline.AddShape("Cube", 7.5, 2.5, 5);
wallL.Effect("transform").Set("position", -850.0, -20.0, -350.0).Set("scale", 40.0, 750.0, 2200.0);
wallL.Effect("material").Set("materialAsset", 11.0);

var wallR = Sparky.Timeline.AddShape("Cube", 7.5, 2.5, 6);
wallR.Effect("transform").Set("position", 850.0, -20.0, -350.0).Set("scale", 40.0, 750.0, 2200.0);
wallR.Effect("material").Set("materialAsset", 11.0);

var wallB = Sparky.Timeline.AddShape("Cube", 7.5, 2.5, 7);
wallB.Effect("transform").Set("position", 0.0, -20.0, -1050.0).Set("scale", 2200.0, 750.0, 40.0);
wallB.Effect("material").Set("materialAsset", 11.0);

// Orbiting 3D Speaker Orb + Spatial Audio Clip sharing the exact 3D orbit
var speakerOrb = Sparky.Timeline.AddShape("Sphere", 7.5, 2.5, 8);
speakerOrb.Effect("transform").Set("scale", 180.0, 180.0, 180.0)
    .Key("position", 0.0,   -420.0, -10.0, -350.0)
    .Key("position", 0.625,    0.0, -10.0, -680.0)
    .Key("position", 1.25,   420.0, -10.0, -350.0)
    .Key("position", 1.875,    0.0, -10.0, -180.0)
    .Key("position", 2.5,   -420.0, -10.0, -350.0);
speakerOrb.Effect("material").Set("materialAsset", 12.0);

var a4 = Sparky.Timeline.AddClip(wav4, 0, 7.5, 2.5);
a4.Effect("transform").Set("mode3d", true)
    .Key("position", 0.0,   -420.0, -10.0, -350.0)
    .Key("position", 0.625,    0.0, -10.0, -680.0)
    .Key("position", 1.25,   420.0, -10.0, -350.0)
    .Key("position", 1.875,    0.0, -10.0, -180.0)
    .Key("position", 2.5,   -420.0, -10.0, -350.0);
a4.Effect("audio-spatial").Set("directivity", 50.0).Set("gain", 6.0).Set("raytrace", true).Set("absorption", 80.0).Set("quality", 2).Set("sync", true);

// ---------------------------------------------------------------- Track 9 (T10): Act Subtitles
string[] subs = {{
    "01 / 17 BUILT-IN AUDIO FX  ·  FILTER, ECHO, REVERB & BITCRUSHER",
    "02 / PROCEDURAL TRANSITION SFX  ·  SYNTHESIZED ON EVERY CUT",
    "03 / BEAT & TEMPO DETECTOR  ·  AUTO BEAT MARKERS & SYNC",
    "04 / CUDA 3D SPATIAL AUDIO  ·  RAYTRACED ROOM REFLECTIONS & DOPPLER"
}};
string[] subCols = {{ "#7FE0FF", "#F472B6", "#FDE047", "#67E8F9" }};
for (int i = 0; i < 4; i++)
{{
    var s = Sparky.Timeline.AddText(subs[i], i * 2.5, 2.5, 9, size: 32, color: subCols[i], bold: true, font: "Ubuntu Sans");
    s.Effect("transform").Set("mode3d", false).Set("position", 0.0, 41.0);
    s.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.2, 100.0).Key("opacity", 2.3, 100.0).Key("opacity", 2.5, 0.0);
}}

// ---------------------------------------------------------------- Track 10 (T11): Header Title
var title = Sparky.Timeline.AddText("AUDIO SUITE & 3D SPATIAL AUDIO", 0.0, 10.0, 10, size: 72, color: "#FFFFFF", bold: true, font: "Ubuntu Sans");
title.Effect("transform").Set("mode3d", false).Set("position", 0.0, -40.0);
title.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.35, 100.0);
"""


def main():
    os.makedirs(CAPTURES_DIR, exist_ok=True)
    generate_audio_assets()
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
        deadline = time.monotonic() + 35.0
        while time.monotonic() < deadline:
            if proc.poll() is not None:
                raise RuntimeError(f"SparkyEdit exited early with code {proc.returncode}")
            try:
                res = mcp_call("state", {}, timeout=3)
                st, _ = json.JSONDecoder().raw_decode(tool_text(res))
                if st.get("editorReady") and st.get("projectOpen"):
                    break
            except Exception:
                pass
            time.sleep(0.5)
        else:
            raise RuntimeError("SparkyEdit did not reach editorReady/projectOpen within 35s")

        time.sleep(2.0)

        print("=== Populating Promo_12_Audio_Spatial ===", flush=True)
        sc_res = mcp_call("script", {"code": build_populate_script()}, timeout=120)
        sc_txt = tool_text(sc_res) or json.dumps(sc_res, indent=2)
        print(sc_txt, flush=True)
        if sc_res.get("result", {}).get("isError"):
            raise RuntimeError("Populate script failed")

        save_res = mcp_call("export", {"action": "save"}, timeout=30)
        print("Save:", tool_text(save_res), flush=True)
        time.sleep(1.5)

        print("=== Rendering 60fps UI video ===", flush=True)
        ui_res = mcp_call("export", {
            "action": "ui_video",
            "start": 0.0,
            "end": 10.0,
            "fps": 60,
            "out_path": UI_OUT,
        }, timeout=300)
        print(tool_text(ui_res), flush=True)
        if ui_res.get("result", {}).get("isError"):
            raise RuntimeError("UI video export failed")

        print("=== Rendering 60fps video+audio export ===", flush=True)
        exp_name = f"{PROJECT_NAME}_VideoOnly_60fps.mp4"
        exp_src = os.path.expanduser(f"~/Documents/SparkyEdit/MCP Exports/{exp_name}")
        if os.path.isfile(exp_src):
            os.remove(exp_src)
        vid_res = mcp_call("export", {
            "action": "start",
            "filename": exp_name,
            "start": 0.0,
            "end": 10.0,
            "codec": "h264",
            "quality": "high",
            "include_audio": True,
        }, timeout=30)
        print(tool_text(vid_res), flush=True)

        exp_deadline = time.monotonic() + 240.0
        while time.monotonic() < exp_deadline:
            time.sleep(1.0)
            st_obj, _ = json.JSONDecoder().raw_decode(tool_text(mcp_call("state", {}, timeout=15)))
            if not st_obj.get("exportRunning", True) and os.path.isfile(exp_src) and os.path.getsize(exp_src) > 0:
                print("Export finished:", exp_src, flush=True)
                break
        else:
            raise RuntimeError("Video+audio export timed out after 240s")

        shutil.copy2(exp_src, VID_OUT)
        print("Saved:", UI_OUT, "and", VID_OUT, flush=True)
    finally:
        if proc.poll() is None:
            proc.terminate()
            try:
                proc.wait(timeout=8)
            except subprocess.TimeoutExpired:
                proc.kill()
                proc.wait()
        if os.path.isfile(lock):
            try:
                os.remove(lock)
            except OSError:
                pass

    for mp4, png in [(VID_OUT, "promo_12_video_only_60fps_sheet.png"), (UI_OUT, "promo_12_ui_60fps_sheet.png")]:
        subprocess.run([
            "ffmpeg", "-y", "-loglevel", "error", "-i", mp4,
            "-vf", "fps=0.9,scale=640:-1,tile=3x3", "-frames:v", "1",
            os.path.join(CAPTURES_DIR, png)
        ], check=True)
        print("Sheet:", os.path.join(CAPTURES_DIR, png), flush=True)


if __name__ == "__main__":
    main()
