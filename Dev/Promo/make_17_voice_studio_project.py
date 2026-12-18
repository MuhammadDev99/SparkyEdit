#!/usr/bin/env python3
"""Generate and render the seventeenth 60 fps promo showcase: the Local AI Voice Studio (Text to Speech, Vocal Isolator, Captions, Record panels).

Everything you hear is real output from the app's own models, nothing is pre-recorded:
- Act 1  TEXT TO SPEECH   - design_voice invents a narrator, generate_speech (IndexTTS-2.5) speaks line 1 with the 'Calm Narrator' emotion preset
- Act 2  VOCAL ISOLATOR   - line 2 is mixed with street noise + hum + a music bed, then the Vocal Isolator worker (the panel's own) pulls the voice out. Noisy first, then isolated.
- Act 3  CAPTIONS         - transcribe_audio (Qwen3-ASR + ForcedAligner) transcribes line 3 and creates real word-timed caption clips on the timeline
- Act 4  RECORD           - the Record panel is shown beside line 4 (a script cannot press the mic button, so the panel is on screen but nothing is recorded live)

The UI video shows the matching panel in each act. Act lengths follow the measured length of each spoken line, so the total is ~10 s (printed at start).
The video export includes the audio track (the voice is the point of this promo); the UI video gets the same audio muxed in.

Usage:
    python3 Dev/Promo/make_17_voice_studio_project.py            # full run (reuses generated audio from earlier runs)
    python3 Dev/Promo/make_17_voice_studio_project.py --regen    # also regenerate the voice, speech, noisy mix, isolation and captions
    python3 Dev/Promo/make_17_voice_studio_project.py --audio    # only generate + check the audio assets, then stop
    python3 Dev/Promo/make_17_voice_studio_project.py --preview  # populate + contact sheet of timeline frames, then stop
    python3 Dev/Promo/make_17_voice_studio_project.py --ui-test  # populate + 1 s UI captures of each panel
"""

import base64
import glob
import json
import os
import re
import shutil
import struct
import subprocess
import sys
import time
import urllib.request
import wave

import numpy as np
from PIL import Image, ImageDraw, ImageFont

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
EXE = os.path.join(ROOT, "bin", "Release", "net10.0", "SparkyEdit")
PROJECT_NAME = "Promo_17_Voice_Studio"
OUT_DIR = os.path.join(os.path.expanduser("~"), "Documents", "SparkyEdit", PROJECT_NAME)
PROJECT_PATH = os.path.join(OUT_DIR, f"{PROJECT_NAME}.sparky")
ASSET_DIR = os.path.join(OUT_DIR, "media")
PREVIEW_DIR = os.path.join(OUT_DIR, "preview")
MANIFEST = os.path.join(ASSET_DIR, "audio_manifest.json")
CAPTURES_DIR = os.path.join(ROOT, "devout", "promo", "captures")
UI_OUT = os.path.join(CAPTURES_DIR, f"{PROJECT_NAME}_UI_60fps.mp4")
VID_OUT = os.path.join(CAPTURES_DIR, f"{PROJECT_NAME}_VideoOnly_60fps.mp4")
SOURCE_VIDEO = os.path.expanduser("~/Desktop/SampleVideos/cars.mp4")
MCP_PORT = 47617
MCP_URL = f"http://127.0.0.1:{MCP_PORT}/mcp"
TRACK_COUNT = 9
W, H = 1920, 1080

TOOLS = os.path.expanduser("~/.local/share/SparkyEdit/AI/tools")
ISO_PY = os.path.join(TOOLS, "vocal-isolator", ".venv", "bin", "python")
ISO_REPO = os.path.join(TOOLS, "vocal-isolator", "repo")
ISO_WORKER = os.path.join(ROOT, "Features", "Panels", "VocalIsolatorPanel", "vocal_isolator_worker.py")

FONT_DIR = os.path.join(os.path.expanduser("~"), ".local", "share", "fonts", "PromoFonts")
BEBAS = os.path.join(FONT_DIR, "BebasNeue-Regular.ttf")
ORBITRON = os.path.join(FONT_DIR, "Orbitron[wght].ttf")
FALLBACK = "/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf"

VOICE_INSTRUCT = "A warm, confident adult male narrator with a smooth mid-low pitch, clear studio diction and a friendly, unhurried pace."
VOICE_SAMPLE = "Welcome to the studio. This is the voice we are going to use today."
# the four spoken lines (one per act)
LINES = [
    ("l1", "Type a line. Pick a voice. Add emotion."),
    ("l2", "Noise? One click isolates the voice."),
    ("l3", "Then every word is captioned."),
    ("l4", "All local. All on your GPU."),
]
EMO_PRESET = "Calm Narrator"
GAP = 0.35  # silence at the start of each act before its line


def font(path, size):
    for p in (path, FALLBACK):
        if p and os.path.isfile(p):
            try:
                return ImageFont.truetype(p, size)
            except OSError:
                pass
    return ImageFont.load_default()


# ---------------------------------------------------------------------------------------------- MCP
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


def is_error(res):
    return bool(res.get("error")) or bool(res.get("result", {}).get("isError"))


def wait_ready(proc):
    deadline = time.monotonic() + 60.0
    while time.monotonic() < deadline:
        if proc.poll() is not None:
            raise RuntimeError(f"SparkyEdit exited early with code {proc.returncode}")
        for tool in ("state", "get_state"):  # default mode names it "state", full mode "get_state"
            try:
                st, _ = json.JSONDecoder().raw_decode(tool_text(mcp_call(tool, {}, timeout=3)))
                if st.get("editorReady") and st.get("projectOpen"):
                    return
            except Exception:
                pass
        time.sleep(0.5)
    raise RuntimeError("SparkyEdit did not reach editorReady/projectOpen within 60s")


def contact_sheet(video, out_png, cols=3, rows=3, dur=10.0):
    subprocess.run(["ffmpeg", "-y", "-loglevel", "error", "-i", video, "-vf", f"fps={cols * rows}/{dur},scale=640:-1,tile={cols}x{rows}", "-frames:v", "1", out_png], check=False)


def frame_from(res, path):
    for item in res.get("result", {}).get("content", []):
        data = item.get("data") or (item.get("source", {}) or {}).get("data")
        if data:
            with open(path, "wb") as f:
                f.write(base64.b64decode(data))
            return True
    return False


# ---------------------------------------------------------------------------------------------- app launch (isolated config with a wide panel column)
CFG_HOME = "/tmp/sparky_promo17_cfg"


def _tabs(panels, active):
    return {"Kind": "Tabs", "Orientation": "Horizontal", "Ratio": 0.5, "Panels": panels, "ActivePanel": active, "IsSplit": False}


def _split(orientation, ratio, a, b):
    return {"Kind": "Split", "Orientation": orientation, "Ratio": ratio, "First": a, "Second": b, "Panels": [], "IsSplit": True}


def make_isolated_config():
    """A throw-away copy of the user's settings with a promo layout (voice panels wide on the left, viewer on the right).

    The app is started with XDG_CONFIG_HOME pointing here, so the user's real settings.json and layout are never touched.
    """
    src = os.path.expanduser("~/.config/SparkyEdit/settings.json")
    cfg_dir = os.path.join(CFG_HOME, "SparkyEdit")
    os.makedirs(cfg_dir, exist_ok=True)
    settings = {}
    if os.path.isfile(src):
        with open(src, encoding="utf-8-sig") as f:
            settings = json.load(f)
    layout = {
        "Name": "Editing",
        "Root": _split("Vertical", 0.56,
                       _split("Horizontal", 0.47, _tabs(["tts", "vocal_isolator", "transcribe", "record", "assets", "effect_controls"], "tts"), _tabs(["viewer", "scene_viewer"], "viewer")),
                       _tabs(["timeline"], "timeline")),
        "Floating": [], "Closed": {},
    }
    settings["ActiveWorkspace"] = "Editing"
    settings["WorkspaceLayoutJson"] = json.dumps(layout)
    settings["ShowStartupWindow"] = False
    with open(os.path.join(cfg_dir, "settings.json"), "w", encoding="utf-8") as f:
        json.dump(settings, f, indent=2)


def launch_app(full=False):
    lock = PROJECT_PATH + ".lock"
    if os.path.isfile(lock):
        os.remove(lock)
    env = dict(os.environ)
    env.setdefault("DOTNET_ROOT", os.path.expanduser("~/.dotnet"))
    env.setdefault("XDG_RUNTIME_DIR", f"/run/user/{os.getuid()}")
    env.setdefault("WAYLAND_DISPLAY", "wayland-0")
    env["XDG_CONFIG_HOME"] = CFG_HOME
    if not env.get("DISPLAY"):
        env["DISPLAY"] = ":0"
        auth = glob.glob(f"/run/user/{os.getuid()}/.mutter-Xwaylandauth.*")
        if auth and not env.get("XAUTHORITY"):
            env["XAUTHORITY"] = auth[0]
    extra = ["--mcp-mode=full"] if full else []
    proc = subprocess.Popen([EXE, PROJECT_PATH, f"--mcp-port={MCP_PORT}", *extra], cwd=ROOT, env=env, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    wait_ready(proc)
    time.sleep(2.0)
    return proc


def stop_app(proc):
    if proc is not None and proc.poll() is None:
        proc.terminate()
        try:
            proc.wait(timeout=8)
        except subprocess.TimeoutExpired:
            proc.kill()
            proc.wait()
    lock = PROJECT_PATH + ".lock"
    if os.path.isfile(lock):
        try:
            os.remove(lock)
        except OSError:
            pass


# ---------------------------------------------------------------------------------------------- audio assets
def wav_read_mono(path):
    with wave.open(path, "rb") as wf:
        sr, ch, n, sw = wf.getframerate(), wf.getnchannels(), wf.getnframes(), wf.getsampwidth()
        raw = wf.readframes(n)
    data = np.frombuffer(raw, dtype={1: np.uint8, 2: np.int16, 4: np.int32}[sw]).astype(np.float64)
    if sw == 1:
        data = (data - 128.0) / 128.0
    else:
        data /= float(1 << (8 * sw - 1))
    if ch > 1:
        data = data.reshape(-1, ch).mean(axis=1)
    return data, sr


def wav_write_mono(path, data, sr):
    pcm = (np.clip(data, -1.0, 1.0) * 32767.0).astype("<i2")
    with wave.open(path, "wb") as wf:
        wf.setnchannels(1)
        wf.setsampwidth(2)
        wf.setframerate(sr)
        wf.writeframes(pcm.tobytes())


def make_noisy_mix(clean_path, out_path):
    """Voice + street-like pink noise + 100 Hz mains hum + a thumping bed, at roughly 0 dB voice-to-noise."""
    voice, sr = wav_read_mono(clean_path)
    n = len(voice)
    rng = np.random.default_rng(17)
    spec = np.fft.rfft(rng.standard_normal(n))
    f = np.maximum(np.arange(len(spec)), 1)
    pink = np.fft.irfft(spec / np.sqrt(f), n)
    pink /= np.max(np.abs(pink)) + 1e-9
    t = np.arange(n) / sr
    hum = 0.35 * np.sin(2 * np.pi * 100 * t) + 0.18 * np.sin(2 * np.pi * 200 * t)
    beat = np.zeros(n)
    for k in range(int(t[-1] * 2.2) + 1):          # kick-like thumps
        s = int(k / 2.2 * sr)
        m = min(n - s, int(0.18 * sr))
        if m > 0:
            tt = np.arange(m) / sr
            beat[s:s + m] += np.sin(2 * np.pi * (140 * np.exp(-tt * 18) + 45) * tt) * np.exp(-tt * 14)
    chords = sum(np.sin(2 * np.pi * fr * t) for fr in (220.0, 277.2, 329.6, 440.0)) * 0.12 * (0.7 + 0.3 * np.sin(2 * np.pi * 0.8 * t))
    bed = 0.55 * pink * 0.5 + hum * 0.6 + beat * 0.5 + chords
    vr = np.sqrt(np.mean(voice ** 2)) + 1e-9
    br = np.sqrt(np.mean(bed ** 2)) + 1e-9
    bed *= (vr / br) * 1.1  # noise slightly louder than the voice
    mix = voice * 0.8 + bed
    mix /= max(1.0, np.max(np.abs(mix)) / 0.95)
    wav_write_mono(out_path, mix, sr)


def _read_exact(stream, n):
    buf = bytearray()
    while len(buf) < n:
        chunk = stream.read(n - len(buf))
        if not chunk:
            raise EOFError("worker closed its pipe")
        buf.extend(chunk)
    return bytes(buf)


def isolate(audio, vocals, noise):
    """Run the Vocal Isolator panel's own worker (vocal_isolator_worker.py) on a file."""
    env = dict(os.environ)
    env["HF_HUB_DISABLE_SYMLINKS_WARNING"] = "1"
    env["CUDA_MODULE_LOADING"] = "LAZY"
    proc = subprocess.Popen([ISO_PY, ISO_WORKER, ISO_REPO], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, env=env, cwd=ISO_REPO)
    try:
        hello = _read_exact(proc.stdout, 4)
        if hello != b"VISO":
            raise RuntimeError(f"Unexpected isolator handshake {hello!r}")
        raw = json.dumps({"audio_path": audio, "vocals_path": vocals, "noise_path": noise, "source_start_sec": 0.0, "duration_sec": 0.0,
                          "chunk_seconds": 8.0, "overlap_seconds": 2.0, "ffmpeg_path": shutil.which("ffmpeg")}).encode("utf-8")
        proc.stdin.write(struct.pack("<I", len(raw)) + raw)
        proc.stdin.flush()
        ok = _read_exact(proc.stdout, 1)[0] == 1
        (n,) = struct.unpack("<I", _read_exact(proc.stdout, 4))
        resp = json.loads(_read_exact(proc.stdout, n).decode("utf-8"))
        if not ok or not resp.get("ok"):
            raise RuntimeError("Vocal isolation failed: " + str(resp.get("error", resp)))
        return resp
    finally:
        try:
            proc.stdin.close()
        except Exception:
            pass
        try:
            proc.wait(timeout=10)
        except subprocess.TimeoutExpired:
            proc.kill()


def mcp_json(res, what):
    if is_error(res):
        raise RuntimeError(f"{what} failed: {tool_text(res)[:600] or json.dumps(res)[:600]}")
    txt = tool_text(res)
    print(f"{what}: {txt[:300]}".replace("\n", " "), flush=True)
    obj, _ = json.JSONDecoder().raw_decode(txt[txt.index("{"):])
    return obj


def find_voice_ref():
    """The speaker reference IndexTTS clones. Pass --voice=PATH, or drop a short clean speech clip (5-15 s) at
    ~/Desktop/SampleVideos/voice.(wav|mp3|m4a|mp4). Anything that is not a wav is converted to mono 24 kHz wav."""
    cand = [a.split("=", 1)[1] for a in sys.argv if a.startswith("--voice=")]
    base = os.path.expanduser("~/Desktop/SampleVideos/voice")
    cand += [base + ext for ext in (".wav", ".mp3", ".m4a", ".mp4", ".flac", ".ogg")]
    src = next((os.path.expanduser(c) for c in cand if os.path.isfile(os.path.expanduser(c))), None)
    if not src:
        raise SystemExit("No voice reference clip. Put a 5-15 s clean speech clip at ~/Desktop/SampleVideos/voice.wav (or pass --voice=PATH).")
    dst = os.path.join(ASSET_DIR, "voice_ref.wav")
    subprocess.run(["ffmpeg", "-y", "-loglevel", "error", "-i", src, "-vn", "-ac", "1", "-ar", "24000", "-c:a", "pcm_s16le", "-map_metadata", "-1", "-fflags", "+bitexact", "-flags:a", "+bitexact", "-t", "20", dst], check=True)
    return dst


def generate_audio():
    """generate_speech x4 through the editor's own MCP tools (full mode), then the noisy mix and the isolation."""
    print("=== Voice Studio audio (MCP full mode) ===", flush=True)
    voice_path = find_voice_ref()
    proc = launch_app(full=True)
    man = {}
    try:
        man["voice"] = voice_path
        for key, text in LINES:
            r = mcp_json(mcp_call("generate_speech", {"text": text, "name": f"promo17_{key}", "voice": voice_path, "emo_preset": EMO_PRESET}, timeout=600), f"generate_speech {key}")
            dst = os.path.join(ASSET_DIR, f"{key}_clean.wav")
            shutil.copy2(r["path"], dst)
            man[key] = {"path": dst, "dur": float(r["durationSeconds"]), "text": text}
    finally:
        stop_app(proc)
    noisy = os.path.join(ASSET_DIR, "l2_noisy.wav")
    make_noisy_mix(man["l2"]["path"], noisy)
    print("=== Vocal Isolator worker ===", flush=True)
    voc = os.path.join(ASSET_DIR, "l2_vocals.wav")
    noi = os.path.join(ASSET_DIR, "l2_noise.wav")
    resp = isolate(noisy, voc, noi)
    print("isolated:", {k: resp.get(k) for k in ("duration_sec", "elapsed_sec", "peak_vram_mb")}, flush=True)
    man["l2_noisy"] = noisy
    man["l2_vocals"] = voc
    man["l2_noise"] = noi
    with open(MANIFEST, "w") as f:
        json.dump(man, f, indent=2)
    return man


def load_audio(regen):
    if not regen and os.path.isfile(MANIFEST):
        with open(MANIFEST) as f:
            man = json.load(f)
        if all(os.path.isfile(man[k]["path"]) for k, _ in LINES) and all(os.path.isfile(man[k]) for k in ("l2_noisy", "l2_vocals")):
            print("Reusing generated audio from", MANIFEST, flush=True)
            return man
    return generate_audio()


def plan_timeline(man):
    """Act starts/lengths from the measured length of each line."""
    d = {k: man[k]["dur"] for k, _ in LINES}
    d_noisy = d["l2"]
    a1 = max(2.4, GAP + d["l1"] + 0.35)
    a2 = GAP + d_noisy + 0.2 + d["l2"] + 0.45
    a3 = max(2.2, GAP + d["l3"] + 0.4)
    a4 = max(2.2, GAP + d["l4"] + 0.5)
    s = [0.0, a1, a1 + a2, a1 + a2 + a3]
    return {"starts": s, "durs": [a1, a2, a3, a4], "total": a1 + a2 + a3 + a4,
            "l1_at": s[0] + GAP, "noisy_at": s[1] + GAP, "iso_at": s[1] + GAP + d_noisy + 0.2, "l3_at": s[2] + GAP, "l4_at": s[3] + GAP}


# ---------------------------------------------------------------------------------------------- overlay art (full 1920x1080 pictures)
def panel_pill_png(path, panel, sub, color):
    """Top-left label saying which panel the viewer is looking at."""
    im = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    d = ImageDraw.Draw(im)
    d.rounded_rectangle([60, 56, 760, 170], radius=18, fill=(8, 14, 24, 225), outline=color + (255,), width=3)
    d.text((86, 60), panel, font=font(BEBAS, 72), fill=(255, 255, 255, 255))
    d.text((90, 136), sub, font=font(ORBITRON, 15), fill=color + (255,))
    im.save(path)


def title_png(path, title, sub, color=(80, 220, 255), quote=None):
    im = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    d = ImageDraw.Draw(im)
    top = 800 if quote else 850
    d.rounded_rectangle([60, top, 1500, 1020], radius=26, fill=(6, 10, 18, 220), outline=color + (255,), width=3)
    if quote:
        d.text((96, top + 14), quote, font=font(ORBITRON, 30), fill=(255, 255, 255, 255))
        top += 46
    d.text((96, top + 10), title, font=font(BEBAS, 104), fill=(255, 255, 255, 255))
    d.text((100, top + 118), sub, font=font(ORBITRON, 24), fill=color + (255,))
    im.save(path)


def tag_png(path, text, color):
    """A big badge in the middle-top of the frame (NOISY MIX / ISOLATED VOICE)."""
    im = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    d = ImageDraw.Draw(im)
    tw = int(d.textlength(text, font=font(BEBAS, 96))) + 80
    x0 = (W - tw) // 2
    d.rounded_rectangle([x0, 300, x0 + tw, 430], radius=22, fill=(8, 14, 24, 230), outline=color + (255,), width=4)
    d.text((W // 2, 366), text, font=font(BEBAS, 96), fill=color + (255,), anchor="mm")
    im.save(path)


def emotion_chips_png(path):
    """Act 1: the voice persona + emotion the line was spoken with (what generate_speech was given)."""
    im = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    d = ImageDraw.Draw(im)
    rows = [("VOICE", "cloned from a short reference clip", (80, 220, 255)), ("EMOTION", EMO_PRESET.upper(), (255, 190, 40)), ("MODEL", "IndexTTS-2.5 on your GPU", (255, 90, 200))]
    for i, (k, v, col) in enumerate(rows):
        y = 300 + i * 120
        d.rounded_rectangle([1240, y, 1860, y + 100], radius=16, fill=(8, 14, 24, 225), outline=col + (255,), width=3)
        d.text((1264, y + 6), k, font=font(BEBAS, 46), fill=(255, 255, 255, 255))
        d.text((1266, y + 62), v, font=font(ORBITRON, 20), fill=col + (255,))
    im.save(path)


def local_png(path):
    """Act 4: closing card."""
    im = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    d = ImageDraw.Draw(im)
    for i, (txt, col) in enumerate([("TEXT TO SPEECH", (80, 220, 255)), ("VOCAL ISOLATOR", (255, 190, 40)), ("CAPTIONS", (255, 90, 200)), ("RECORD", (120, 255, 150))]):
        y = 240 + i * 96
        d.rounded_rectangle([1260, y, 1860, y + 80], radius=14, fill=(8, 14, 24, 225), outline=col + (255,), width=3)
        d.text((1286, y + 6), txt, font=font(BEBAS, 62), fill=(255, 255, 255, 255))
    im.save(path)


# ---------------------------------------------------------------------------------------------- project shell
def write_empty_shell(plan):
    os.makedirs(OUT_DIR, exist_ok=True)
    tracks = [
        {"Id": i + 1, "Index": i, "Name": f"T{i + 1}", "Kind": "Video", "Muted": False, "Solo": False, "Locked": False, "Visible": True,
         "SyncLocked": False, "Height": 44.0, "Clips": [], "Transitions": []}
        for i in range(TRACK_COUNT)
    ]
    s = plan["starts"]
    markers = [
        {"Id": 1, "Start": int(s[0] * 60), "Name": "Text to Speech", "Color": "Cyan"},
        {"Id": 2, "Start": int(s[1] * 60), "Name": "Vocal Isolator", "Color": "Amber"},
        {"Id": 3, "Start": int(s[2] * 60), "Name": "Captions", "Color": "Magenta"},
        {"Id": 4, "Start": int(s[3] * 60), "Name": "Record", "Color": "Green"},
    ]
    project = {
        "Format": "sparky", "FormatVersion": 13, "WrittenBy": "make_17_voice_studio_project.py", "SavedAtUtc": "2026-12-14T00:00:00Z",
        "Project": {"Name": PROJECT_NAME, "ActiveTimelineId": 1},
        "Assets": [],
        "Timelines": [{
            "Id": 1, "Name": PROJECT_NAME, "FrameRate": "Fps60", "Width": W, "Height": H, "SampleRate": 48000, "PlayheadPosition": 0,
            "Zoom": 1.0, "ScrollOffsetX": 0.0, "ScrollOffsetY": 0.0, "Tracks": tracks, "Markers": markers,
        }],
        "OpenTimelineIds": [1], "NextId": 200,
    }
    with open(PROJECT_PATH, "w", encoding="utf-8") as f:
        json.dump(project, f, indent=2)


# ---------------------------------------------------------------------------------------------- populate script (C#)
TEMPLATE = r'''
var vid = Sparky.Assets.Import("__VID__");
var aL1 = Sparky.Assets.Import("__L1__");
var aNoisy = Sparky.Assets.Import("__NOISY__");
var aVocals = Sparky.Assets.Import("__VOCALS__");
var aL3 = Sparky.Assets.Import("__L3__");
var aL4 = Sparky.Assets.Import("__L4__");
__IMPORT_IMAGES__

void Flat(ClipHandle c) { c.Effect("transform").Set("mode3d", false); }
void Fade(ClipHandle c, double dur)
{
    c.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.2, 100.0).Key("opacity", dur - 0.2, 100.0).Key("opacity", dur, 0.0);
}
// dimmed street footage behind everything, the whole length
var bg = Sparky.Timeline.AddClip(vid, 0, 0.0, 10.5, sourceStart: 0.5);
Flat(bg);
bg.Effect("opacity").Set("opacity", 42.0);
// the street clip is ~12 s, so a second pass of it carries the rest of the promo
var bg2 = Sparky.Timeline.AddClip(vid, 0, 10.5, __TOTAL__ - 10.5, sourceStart: 0.5);
Flat(bg2);
bg2.Effect("opacity").Set("opacity", 42.0);

// ---------------------------------------------------------------- ACT 1: Text to Speech
var s1 = Sparky.Timeline.AddClip(aL1, 1, __L1_AT__, __L1_DUR__);
Log("L1_ID " + s1.Id);
Card("p1", 5, __A1_START__, __A1_DUR__); Card("chips", 5, __A1_START__, __A1_DUR__);
Card("t1", 6, __A1_START__, __A1_DUR__);

// ---------------------------------------------------------------- ACT 2: Vocal Isolator (noisy mix, then the isolated voice)
var s2n = Sparky.Timeline.AddClip(aNoisy, 1, __NOISY_AT__, __NOISY_DUR__);
var s2v = Sparky.Timeline.AddClip(aVocals, 2, __ISO_AT__, __ISO_DUR__);
Log("NOISY_ID " + s2n.Id);
Log("VOCALS_ID " + s2v.Id);
Card("p2", 5, __A2_START__, __A2_DUR__);
Card("tagnoisy", 5, __NOISY_AT__, __NOISY_DUR__ + 0.1);
Card("tagvocals", 5, __ISO_AT__, __ISO_DUR__ + 0.2);
Card("t2", 6, __A2_START__, __A2_DUR__);

// ---------------------------------------------------------------- ACT 3: Captions (the caption clips are created afterwards by transcribe_audio)
var s3 = Sparky.Timeline.AddClip(aL3, 1, __L3_AT__, __L3_DUR__);
Log("L3_ID " + s3.Id);
Card("p3", 5, __A3_START__, __A3_DUR__);
Card("t3", 6, __A3_START__, __A3_DUR__);

// ---------------------------------------------------------------- ACT 4: Record panel + recap
var s4 = Sparky.Timeline.AddClip(aL4, 1, __L4_AT__, __L4_DUR__);
Log("L4_ID " + s4.Id);
Card("p4", 5, __A4_START__, __A4_DUR__); Card("local", 5, __A4_START__, __A4_DUR__);
Card("t4", 6, __A4_START__, __A4_DUR__);
Log("DONE");
'''


def build_script(p, man, plan):
    q = lambda s: s.replace("\\", "\\\\").replace('"', '\\"')
    keys = ["p1", "chips", "t1", "p2", "tagnoisy", "tagvocals", "t2", "p3", "t3", "p4", "local", "t4"]
    imports = "\n".join(f'var img_{k} = Sparky.Assets.Import("{q(p[k])}");' for k in keys)
    tpl = TEMPLATE.replace("__IMPORT_IMAGES__", imports)
    s, dur = plan["starts"], plan["durs"]
    rep = {
        "__VID__": q(p["vid"]), "__L1__": q(man["l1"]["path"]), "__NOISY__": q(man["l2_noisy"]), "__VOCALS__": q(man["l2_vocals"]),
        "__L3__": q(man["l3"]["path"]), "__L4__": q(man["l4"]["path"]),
        "__TOTAL__": f"{plan['total']:.3f}",
        "__A1_START__": f"{s[0]:.3f}", "__A1_DUR__": f"{dur[0]:.3f}", "__A2_START__": f"{s[1]:.3f}", "__A2_DUR__": f"{dur[1]:.3f}",
        "__A3_START__": f"{s[2]:.3f}", "__A3_DUR__": f"{dur[2]:.3f}", "__A4_START__": f"{s[3]:.3f}", "__A4_DUR__": f"{dur[3]:.3f}",
        "__L1_AT__": f"{plan['l1_at']:.3f}", "__L1_DUR__": f"{man['l1']['dur']:.3f}",
        "__NOISY_AT__": f"{plan['noisy_at']:.3f}", "__NOISY_DUR__": f"{man['l2']['dur']:.3f}",
        "__ISO_AT__": f"{plan['iso_at']:.3f}", "__ISO_DUR__": f"{man['l2']['dur']:.3f}",
        "__L3_AT__": f"{plan['l3_at']:.3f}", "__L3_DUR__": f"{man['l3']['dur']:.3f}",
        "__L4_AT__": f"{plan['l4_at']:.3f}", "__L4_DUR__": f"{man['l4']['dur']:.3f}",
    }
    for k, v in rep.items():
        tpl = tpl.replace(k, v)
    # Card("key", track, start, dur);  ->  an overlay clip with the standard fade
    tpl = re.sub(r'Card\("(\w+)", (\d+), ([^,]+), ([^;]+?)\);',
                 lambda m: f'{{ var c_ = Sparky.Timeline.AddClip(img_{m.group(1)}, {m.group(2)}, {m.group(3)}, {m.group(4)}); Flat(c_); Fade(c_, {m.group(4)}); }}', tpl)
    return tpl


# ---------------------------------------------------------------------------------------------- UI capture (one panel per act, joined)
def ui_segments(ids, plan):
    """(start, end, mcp arguments) per segment. Selecting a clip ADDS to the selection, so every segment runs in a freshly started editor."""
    s, e = plan["starts"], plan["starts"][1:] + [plan["total"]]
    return [
        (s[0], e[0], {"panel": "tts", "select_clip_id": ids.get("L1_ID")}),
        (s[1], e[1], {"panel": "vocal_isolator", "select_clip_id": ids.get("NOISY_ID")}),
        (s[2], e[2], {"panel": "transcribe", "select_clip_id": ids.get("L3_ID")}),
        (s[3], e[3], {"panel": "record", "select_clip_id": ids.get("L4_ID")}),
    ]


def capture_ui(ids, plan, out_path, fps=60, scale_seconds=None):
    parts = []
    for i, (s, e, extra) in enumerate(ui_segments(ids, plan)):
        if scale_seconds:
            e = min(e, s + scale_seconds)
        proc = launch_app()
        try:
            mcp_call("export", {"action": "timeline_view", "start": 0.0, "end": plan["total"], "fit_tracks": True}, timeout=30)
            args = {"action": "ui_video", "fps": fps, "start": s, "end": e}
            args.update({k: v for k, v in extra.items() if v is not None})
            part = os.path.join(PREVIEW_DIR, f"ui_part{i}.mp4")
            args["out_path"] = part
            res = mcp_call("export", args, timeout=600)
            print(f"UI part {i} ({s:.2f}-{e:.2f}s, {extra['panel']}):", tool_text(res)[:200].replace("\n", " "), flush=True)
            if is_error(res):
                raise RuntimeError("UI video export failed")
            parts.append(part)
        finally:
            stop_app(proc)
    listing = os.path.join(PREVIEW_DIR, "ui_parts.txt")
    with open(listing, "w") as f:
        for part in parts:
            f.write(f"file '{part}'\n")
    subprocess.run(["ffmpeg", "-y", "-loglevel", "error", "-f", "concat", "-safe", "0", "-i", listing, "-c:v", "libx264", "-preset", "fast", "-crf", "16", "-pix_fmt", "yuv420p", "-r", str(fps), out_path], check=True)


def make_sheet(tiles, out):
    imgs = [Image.open(x) for x in tiles]
    tw, th = imgs[0].size
    cols = 3
    rows = (len(imgs) + cols - 1) // cols
    sheet = Image.new("RGB", (tw * cols, th * rows))
    for i, im in enumerate(imgs):
        sheet.paste(im, ((i % cols) * tw, (i // cols) * th))
    sheet.save(out)
    print("Sheet:", out, flush=True)


def main():
    regen = "--regen" in sys.argv
    audio_only = "--audio" in sys.argv
    preview = "--preview" in sys.argv
    ui_test = "--ui-test" in sys.argv
    if not os.path.isfile(SOURCE_VIDEO):
        raise SystemExit(f"Missing source video: {SOURCE_VIDEO}")
    for d in (CAPTURES_DIR, ASSET_DIR, PREVIEW_DIR):
        os.makedirs(d, exist_ok=True)
    if not os.path.isfile(PROJECT_PATH):
        write_empty_shell({"starts": [0, 2.5, 5, 7.5]})
    make_isolated_config()

    man = load_audio(regen)
    for k, _ in LINES:
        print(f"{k}: {man[k]['dur']:.2f} s  '{man[k]['text']}'", flush=True)
    if audio_only:
        return
    plan = plan_timeline(man)
    print("Plan:", {k: ([round(x, 2) for x in v] if isinstance(v, list) else round(v, 2)) for k, v in plan.items()}, flush=True)

    p = {k: os.path.join(ASSET_DIR, f"{k}.png") for k in ("p1", "chips", "t1", "p2", "tagnoisy", "tagvocals", "t2", "p3", "t3", "p4", "local", "t4")}
    p["vid"] = os.path.join(ASSET_DIR, "cars.mp4")
    shutil.copy2(SOURCE_VIDEO, p["vid"])
    cy, am, mg, gr = (80, 220, 255), (255, 190, 40), (255, 90, 200), (120, 255, 150)
    panel_pill_png(p["p1"], "TEXT TO SPEECH", "PANEL  -  TYPE, PICK A VOICE, SET THE EMOTION", cy)
    emotion_chips_png(p["chips"])
    title_png(p["t1"], "TEXT TO SPEECH", "A VOICE CLONED FROM A SHORT CLIP  -  SPOKEN LOCALLY", cy, quote='"' + LINES[0][1] + '"')
    panel_pill_png(p["p2"], "VOCAL ISOLATOR", "PANEL  -  ONE CLICK SEPARATES VOICE FROM NOISE", am)
    tag_png(p["tagnoisy"], "NOISY MIX", (255, 110, 80))
    tag_png(p["tagvocals"], "ISOLATED VOICE", am)
    title_png(p["t2"], "VOCAL ISOLATOR", "STREET NOISE + HUM + MUSIC BED  >  JUST THE VOICE", am)
    panel_pill_png(p["p3"], "CAPTIONS", "PANEL  -  TRANSCRIBE WITH WORD-LEVEL TIMING", mg)
    title_png(p["t3"], "CAPTIONS", "QWEN3-ASR + FORCED ALIGNER  -  REAL WORD TIMES", mg)
    panel_pill_png(p["p4"], "RECORD", "PANEL  -  RECORD A TAKE STRAIGHT ONTO THE TIMELINE", gr)
    local_png(p["local"])
    title_png(p["t4"], "ALL LOCAL", "NO CLOUD, NO UPLOAD  -  YOUR GPU, YOUR VOICE", gr)
    write_empty_shell(plan)

    proc = launch_app()
    ids = {}
    try:
        print(f"=== Populating {PROJECT_NAME} ===", flush=True)
        code = build_script(p, man, plan)
        with open(os.path.join(OUT_DIR, "populate.cs.txt"), "w", encoding="utf-8") as f:
            f.write(code)
        sc_res = mcp_call("script", {"code": code}, timeout=900)
        out = tool_text(sc_res) or json.dumps(sc_res, indent=2)
        print(out, flush=True)
        if is_error(sc_res):
            raise RuntimeError("Populate script failed")
        ids = {k: int(v) for k, v in re.findall(r"(L1_ID|NOISY_ID|VOCALS_ID|L3_ID|L4_ID) (\d+)", out)}

        print("Save:", tool_text(mcp_call("export", {"action": "save"}, timeout=30)), flush=True)
        time.sleep(1.5)
        stop_app(proc)

        # real captions: transcribe_audio only exists in the app's full MCP mode, so reopen the saved project in that mode.
        # It creates word-timed caption clips for line 3 (Qwen3-ASR + ForcedAligner).
        proc = launch_app(full=True)
        print("=== transcribe_audio (Qwen3-ASR + ForcedAligner) ===", flush=True)
        tr = mcp_call("transcribe_audio", {"source": "clip", "clip_id": ids["L3_ID"], "language": "English", "grouping": "word",
                                            "create_text_clips": True, "font_size": 110, "pos_y": -4}, timeout=900)
        print(tool_text(tr)[:900], flush=True)
        if is_error(tr):
            raise RuntimeError("transcribe_audio failed")
        print("Save:", tool_text(mcp_call("save_project", {}, timeout=60)), flush=True)
        time.sleep(1.5)
        stop_app(proc)
        proc = launch_app()

        if preview:
            mcp_call("export", {"action": "timeline_view", "start": 0.0, "end": plan["total"], "fit_tracks": True}, timeout=30)
            s, d = plan["starts"], plan["durs"]
            times = [s[0] + 0.8, s[0] + 1.8, s[1] + 0.8, plan["iso_at"] + 0.6, s[2] + 0.7, s[2] + 1.3, s[2] + 1.8, s[3] + 0.5, s[3] + 1.4]
            tiles = []
            for t in times:
                res = mcp_call("preview", {"kind": "timeline", "time": round(t, 2), "max_width": 800}, timeout=120)
                path = os.path.join(PREVIEW_DIR, f"frame_{int(t * 10):03d}.png")
                if frame_from(res, path):
                    tiles.append(path)
                else:
                    print("No image in preview result:", json.dumps(res)[:400], flush=True)
            if tiles:
                make_sheet(tiles, os.path.join(PREVIEW_DIR, "preview_sheet.png"))
            return
    finally:
        stop_app(proc)

    if ui_test:
        capture_ui(ids, plan, os.path.join(PREVIEW_DIR, "ui_test.mp4"), fps=10, scale_seconds=1.0)
        subprocess.run(["ffmpeg", "-y", "-loglevel", "error", "-i", os.path.join(PREVIEW_DIR, "ui_test.mp4"), "-vf", "select=eq(n\\,5)+eq(n\\,15)+eq(n\\,25)+eq(n\\,35),scale=1280:-1,tile=1x4", "-frames:v", "1", os.path.join(PREVIEW_DIR, "ui_test.png")], check=False)
        print("UI test sheet:", os.path.join(PREVIEW_DIR, "ui_test.png"), flush=True)
        return

    print("=== Rendering 60fps video export (with the voice audio) ===", flush=True)
    proc = launch_app()
    try:
        exported_name = f"{PROJECT_NAME}_VideoOnly_60fps.mp4"
        exported_src = os.path.expanduser(f"~/Documents/SparkyEdit/MCP Exports/{exported_name}")
        if os.path.isfile(exported_src):
            os.remove(exported_src)
        print(tool_text(mcp_call("export", {"action": "start", "filename": exported_name, "start": 0.0, "end": round(plan["total"], 3), "codec": "h264", "quality": "high", "include_audio": True}, timeout=30)), flush=True)
        deadline = time.monotonic() + 300.0
        while time.monotonic() < deadline:
            time.sleep(1.0)
            st_obj, _ = json.JSONDecoder().raw_decode(tool_text(mcp_call("state", {}, timeout=15)))
            if not st_obj.get("exportRunning", True) and os.path.isfile(exported_src) and os.path.getsize(exported_src) > 0:
                break
        else:
            raise RuntimeError("Video export timed out after 300s")
        shutil.copy2(exported_src, VID_OUT)
    finally:
        stop_app(proc)

    print("=== Rendering 60fps UI video (4 captures joined, audio muxed from the export) ===", flush=True)
    ui_silent = os.path.join(PREVIEW_DIR, "ui_silent.mp4")
    capture_ui(ids, plan, ui_silent)
    subprocess.run(["ffmpeg", "-y", "-loglevel", "error", "-i", ui_silent, "-i", VID_OUT, "-map", "0:v", "-map", "1:a", "-c:v", "copy", "-c:a", "aac", "-b:a", "192k", "-shortest", UI_OUT], check=True)
    print("Saved:", UI_OUT, "and", VID_OUT, flush=True)

    contact_sheet(VID_OUT, os.path.join(CAPTURES_DIR, "promo_17_video_only_60fps_sheet.png"), dur=plan["total"])
    contact_sheet(UI_OUT, os.path.join(CAPTURES_DIR, "promo_17_ui_60fps_sheet.png"), dur=plan["total"])


if __name__ == "__main__":
    main()
