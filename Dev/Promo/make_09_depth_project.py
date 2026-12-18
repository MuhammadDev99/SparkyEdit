#!/usr/bin/env python3
"""Generate and render the ninth 10-second 60 fps promo showcase: AI Depth, Relight & 3D Depth Mesh.

One traffic clip (cars.mp4), four things the editor can do with its monocular video depth (4 acts of 2.5 s, consecutive stretches of the clip):
- Act 1 (0.0-2.5s): Depth Scan: a LiDAR-style pulse + elevation contours sweep from near to far through the scene depth
- Act 2 (2.5-5.0s): Rack-focus Lens Blur: bokeh grows away from a Focus Depth that is keyed from the foreground to the horizon
- Act 3 (5.0-7.5s): Depth Fog + 2.5D Relight: haze sinks into the distance while a warm light travels across the picture
- Act 4 (7.5-10.0s): 3D Depth Mesh: the photo is pushed out by its depth and a camera orbit shows real parallax
- Both 60 fps Application UI video and 60 fps video-only export

Depth is produced with the local Depth Pro 2 worker (the same one the Depth panel uses) and stored in the project's
Depth/ folder in the Depth panel's own cache format, so the timeline effects find it exactly as if it had been
generated from the panel.

Usage:
    python3 Dev/Promo/make_09_depth_project.py            # full run: depth, populate, save, render both videos
    python3 Dev/Promo/make_09_depth_project.py --preview  # depth, populate + contact sheet of timeline frames only
    python3 Dev/Promo/make_09_depth_project.py --regen    # also regenerate the depth (otherwise reused)
"""

import base64
import glob
import hashlib
import json
import os
import shutil
import struct
import subprocess
import sys
import time
import urllib.request
from datetime import datetime, timezone

from PIL import Image

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
EXE = os.path.join(ROOT, "bin", "Release", "net10.0", "SparkyEdit")
PROJECT_NAME = "Promo_09_Depth"
OUT_DIR = os.path.join(os.path.expanduser("~"), "Documents", "SparkyEdit", PROJECT_NAME)
PROJECT_PATH = os.path.join(OUT_DIR, f"{PROJECT_NAME}.sparky")
ASSET_DIR = os.path.join(OUT_DIR, "media")
DEPTH_ROOT = os.path.join(OUT_DIR, "Depth")
PREVIEW_DIR = os.path.join(OUT_DIR, "preview")
CAPTURES_DIR = os.path.join(ROOT, "devout", "promo", "captures")
UI_OUT = os.path.join(CAPTURES_DIR, f"{PROJECT_NAME}_UI_60fps.mp4")
VID_OUT = os.path.join(CAPTURES_DIR, f"{PROJECT_NAME}_VideoOnly_60fps.mp4")
MCP_PORT = 47612
MCP_URL = f"http://127.0.0.1:{MCP_PORT}/mcp"
TRACK_COUNT = 14
W, H = 1920, 1080

SOURCE_VIDEO = "/home/muhammad/Desktop/SampleVideos/cars.mp4"
VIDEO_PATH = os.path.join(ASSET_DIR, "cars.mp4")
DEPTH_MODEL = "depthpro2-s"
DEPTH_RES = 1280
SEG_FRAMES = 180  # the Depth panel's own maximum span per segment

# ---------------------------------------------------------------------------------------------- MCP / app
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


def wait_ready(proc, state_tool="state"):
    deadline = time.monotonic() + 45.0
    while time.monotonic() < deadline:
        if proc.poll() is not None:
            raise RuntimeError(f"SparkyEdit exited early with code {proc.returncode}")
        try:
            res = mcp_call(state_tool, {}, timeout=3)
            st, _ = json.JSONDecoder().raw_decode(tool_text(res))
            if st.get("editorReady") and st.get("projectOpen"):
                return
        except Exception:
            pass
        time.sleep(0.5)
    raise RuntimeError("SparkyEdit did not reach editorReady/projectOpen within 45s")


def app_env():
    env = dict(os.environ)
    env.setdefault("DOTNET_ROOT", os.path.expanduser("~/.dotnet"))
    env.setdefault("XDG_RUNTIME_DIR", f"/run/user/{os.getuid()}")
    env.setdefault("WAYLAND_DISPLAY", "wayland-0")
    if not env.get("DISPLAY"):
        env["DISPLAY"] = ":0"
        auth = glob.glob(f"/run/user/{os.getuid()}/.mutter-Xwaylandauth.*")
        if auth and not env.get("XAUTHORITY"):
            env["XAUTHORITY"] = auth[0]
    return env


def write_empty_shell():
    os.makedirs(OUT_DIR, exist_ok=True)
    tracks = [
        {"Id": i + 1, "Index": i, "Name": f"T{i + 1}", "Kind": "Video", "Muted": False, "Solo": False, "Locked": False, "Visible": True,
         "SyncLocked": False, "Height": 44.0, "Clips": [], "Transitions": []}
        for i in range(TRACK_COUNT)
    ]
    markers = [
        {"Id": 1, "Start": 0, "Name": "Depth Scan", "Color": "Cyan"},
        {"Id": 2, "Start": 150, "Name": "Rack Focus", "Color": "Amber"},
        {"Id": 3, "Start": 300, "Name": "Fog + Relight", "Color": "Magenta"},
        {"Id": 4, "Start": 450, "Name": "3D Depth Mesh", "Color": "Blue"},
    ]
    project = {
        "Format": "sparky", "FormatVersion": 13, "WrittenBy": "make_09_depth_project.py", "SavedAtUtc": "2026-12-14T00:00:00Z",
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


def launch_app(full=False):
    lock = PROJECT_PATH + ".lock"
    if os.path.isfile(lock):
        os.remove(lock)
    extra = ["--mcp-mode=full"] if full else []
    proc = subprocess.Popen([EXE, PROJECT_PATH, f"--mcp-port={MCP_PORT}", *extra], cwd=ROOT, env=app_env(), stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    wait_ready(proc, "get_state" if full else "state")  # the full tool set names it get_state
    time.sleep(2.0)
    return proc


def stop_app(proc):
    if proc.poll() is None:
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


# ---------------------------------------------------------------------------------------------- depth
def iso_utc(ts):
    return datetime.fromtimestamp(ts, tz=timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.%f") + "0Z"


def sanitize_stem(name):
    return os.path.splitext(name)[0]


def depth_cache_dir(source_path):
    normalized = f"{source_path.strip().replace(chr(92), '/').lower()}|{DEPTH_MODEL}|{DEPTH_RES}"
    hex8 = hashlib.sha1(normalized.encode("utf-8")).hexdigest()[:8]
    return os.path.join(DEPTH_ROOT, f"source_{sanitize_stem(os.path.basename(source_path))}_{hex8}")


def depth_python():
    base = os.path.expanduser("~/.local/share/SparkyEdit/AI/tools/depth")
    for rel in ("bin/python", "bin/python3"):
        p = os.path.join(base, ".venv", rel)
        if os.path.isfile(p):
            return base, p
    raise RuntimeError("Depth Pro 2 venv python not found (install it from the Depth panel first)")


def worker_call(proc, payload):
    req = json.dumps(payload).encode("utf-8")
    proc.stdin.write(struct.pack("<I", len(req)) + req)
    proc.stdin.flush()
    ok = proc.stdout.read(1)
    (n,) = struct.unpack("<I", proc.stdout.read(4))
    resp = json.loads(proc.stdout.read(n).decode("utf-8"))
    if ok != b"\x01" or not resp.get("ok"):
        raise RuntimeError(f"depth worker failed: {resp}")
    return resp


def generate_depth(source_path):
    """Runs the shipped depth worker on the video in the Depth panel's segments (<= 180 frames, the second anchored to the first),
    writes the one full-length depth video of the source and the Depth panel's depth.meta.json. Returns the depth video path."""
    base, py = depth_python()
    repo = os.path.join(base, "repo")
    worker = os.path.join(ROOT, "Features", "Panels", "DepthPanel", "depth_worker.py")
    cache_dir = depth_cache_dir(source_path)
    shutil.rmtree(cache_dir, ignore_errors=True)
    os.makedirs(os.path.join(cache_dir, "exports"), exist_ok=True)
    name = os.path.basename(source_path)

    probe = json.loads(subprocess.run(
        ["ffprobe", "-v", "error", "-count_frames", "-select_streams", "v:0",
         "-show_entries", "stream=width,height,r_frame_rate,nb_read_frames", "-of", "json", source_path],
        capture_output=True, text=True, check=True).stdout)["streams"][0]
    total = int(probe["nb_read_frames"])
    num, den = probe["r_frame_rate"].split("/")
    fps = float(num) / float(den)
    src_w, src_h = int(probe["width"]), int(probe["height"])

    print(f"=== Generating video depth (Depth Pro 2): {total} frames ===", flush=True)
    env = dict(os.environ)
    env["SPARKY_DEPTHPRO2_MODEL"] = DEPTH_MODEL
    proc = subprocess.Popen([py, worker, repo], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE, env=env)
    segs = []
    try:
        magic = proc.stdout.read(4)
        if magic != b"DP2D":
            err = proc.stderr.read().decode("utf-8", "replace")[-1500:]
            raise RuntimeError(f"depth worker did not start (got {magic!r}): {err}")
        start = 0
        while start < total:
            end = min(total, start + SEG_FRAMES)
            if total - end < 32:  # the panel's MinTailFrames: no tiny tail segment
                end = total
            payload = {
                "op": "generate_video_span", "source_path": source_path, "model_id": DEPTH_MODEL, "process_res": DEPTH_RES,
                "window_size": 16, "overlap": 4, "start_frame": start, "end_frame": end, "cache_dir": cache_dir,
            }
            if segs:
                prev = segs[-1]
                payload["left_anchor"] = {"file": prev["file"], "start": prev["start"], "end": prev["end"]}
            t0 = time.time()
            r = worker_call(proc, payload)
            print(f"  frames {start}-{end}: {time.time() - t0:.1f} s", flush=True)
            segs.append({"start": r["start_frame"], "end": r["end_frame"], "file": r["segment_file"], "disp_low": r["disp_low"], "disp_high": r["disp_high"],
                         "dw": r["depth_width"], "dh": r["depth_height"]})
            start = r["end_frame"]
    finally:
        try:
            proc.stdin.close()
        except Exception:
            pass
        try:
            proc.wait(timeout=30)
        except subprocess.TimeoutExpired:
            proc.kill()

    g_low = min(x["disp_low"] for x in segs)
    g_high = max(x["disp_high"] for x in segs)
    stem = sanitize_stem(name)
    media = os.path.join(cache_dir, "exports", f"{stem}_depth_{int(time.time() * 1e7):x}.mp4")
    req_path = os.path.join(cache_dir, "export_request.json")
    with open(req_path, "w", encoding="utf-8") as f:
        json.dump({
            "media_type": "video", "source_path": source_path,
            "segments": [{"start": x["start"], "end": x["end"], "file": x["file"]} for x in segs],
            "start_frame": 0, "end_frame": total, "disp_low": g_low, "disp_high": g_high,
            "export_gray_path": media, "export_vis_path": "", "preview_path": "",
            "ffmpeg_path": shutil.which("ffmpeg"), "allow_gaps": True,
        }, f)
    print("=== Writing the depth video ===", flush=True)
    out = subprocess.run([py, worker, "--export", req_path], capture_output=True, text=True, env=env)
    print(out.stdout.strip()[-400:], flush=True)
    if out.returncode != 0 or not os.path.isfile(media):
        raise RuntimeError("depth video export failed: " + out.stderr[-800:])

    st = os.stat(source_path)
    now = iso_utc(time.time())
    covered = [{"start": 0, "end": segs[-1]["end"]}]
    meta = {
        "version": 1, "source_path": source_path, "source_name": name, "decode_path": source_path, "used_proxy": False,
        "media_type": "video", "source_size_bytes": st.st_size, "source_mtime_utc": iso_utc(st.st_mtime),
        "source_width": src_w, "source_height": src_h, "source_fps": fps, "source_frame_count": total,
        "model_id": DEPTH_MODEL, "process_res": DEPTH_RES, "depth_width": segs[0]["dw"], "depth_height": segs[0]["dh"],
        "global_disp_low": g_low, "global_disp_high": g_high, "updated_at_utc": now, "covered": covered,
        "segments": [{k: x[k] for k in ("start", "end", "file", "disp_low", "disp_high")} for x in segs],
        "exports": [{"key": "source", "gray_path": media, "vis_path": "", "preview_path": "", "meta_updated_utc": now, "covered": covered}],
    }
    with open(os.path.join(cache_dir, "depth.meta.json"), "w", encoding="utf-8") as f:
        json.dump(meta, f, indent=2, ensure_ascii=False)
    return media


def depth_media_path(source_path):
    with open(os.path.join(depth_cache_dir(source_path), "depth.meta.json"), encoding="utf-8") as f:
        meta = json.load(f)
    return next(e["gray_path"] for e in meta["exports"] if e["key"] == "source")


# ---------------------------------------------------------------------------------------------- populate script (C#)
POPULATE_CS = """
var video = Sparky.Assets.Import("__VIDEO__");
var depthVideo = Sparky.Assets.Import("__DEPTHVIDEO__");

// ---------------------------------------------------------------- Track 0 (T1): the clip, one stretch of it per act (the video keeps playing across the acts)
var c1 = Sparky.Timeline.AddClip(video, 0, 0.0, 2.5, 0.0);
var c2 = Sparky.Timeline.AddClip(video, 0, 2.5, 2.5, 2.5);
var c3 = Sparky.Timeline.AddClip(video, 0, 5.0, 2.5, 5.0);
var c4 = Sparky.Timeline.AddClip(video, 0, 7.5, 2.5, 7.5);
foreach (var c in new[] { c1, c2, c3 })
    c.Effect("transform").Set("mode3d", false).Set("trackOrder", true);

// ---------------------------------------------------------------- ACT 1 (0.0-2.5s): Depth Scan, a LiDAR pulse travelling near -> far through the AI depth
c1.Effect("depthscan").Set("Scan Color", 0.1, 0.92, 1.0, 1.0).Set("Speed", 0.0).Set("Pulse Width", 12.0).Set("Contour Lines", 22.0)
    .Set("Line Glow", 100.0).Set("Trail Fade", 70.0).Set("Darken Scene", 55.0).Set("Grid Overlay", 40.0)
    .Key("Scan Depth", 0.0, 0.0).Key("Scan Depth", 2.2, 100.0);

// the depth video the model made, playing in sync as a small inset
var inset = Sparky.Timeline.AddClip(depthVideo, 4, 0.0, 2.5, 0.0);
inset.Effect("transform").Set("mode3d", false).Set("position", 35.0, -22.0).Set("scale", 26.0, 26.0, 100.0);
inset.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.35, 100.0).Key("opacity", 2.2, 100.0).Key("opacity", 2.5, 0.0);
var insetLabel = Sparky.Timeline.AddText("DEPTH PRO 2 MAP", 0.0, 2.5, 5, size: 30, color: "#7FE0FF", bold: true, font: "Ubuntu Sans");
insetLabel.Effect("transform").Set("mode3d", false).Set("position", 35.0, 1.5);
insetLabel.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.35, 100.0).Key("opacity", 2.2, 100.0).Key("opacity", 2.5, 0.0);

// ---------------------------------------------------------------- ACT 2 (2.5-5.0s): rack focus with Lens Blur, Focus Depth keyed foreground -> background
c2.Effect("lensblur").Set("Radius", 2.4).Set("Highlight Boost", 55.0).Set("Focus Range", 22.0)
    .Key("Focus Depth", 0.0, 6.0).Key("Focus Depth", 0.6, 6.0).Key("Focus Depth", 1.7, 38.0).Key("Focus Depth", 2.4, 75.0);

// ---------------------------------------------------------------- ACT 3 (5.0-7.5s): Depth Fog + 2.5D Relight
c3.Effect("relight").Set("Light Colour", 1.0, 0.82, 0.58, 1.0).Set("Intensity", 140.0).Set("Ambient", 72.0).Set("Relief", 28.0)
    .Set("Height", 38.0).Set("Wrap", 30.0).Set("Smooth", 6.0)
    .Key("Light", 0.0, 0.08, 0.35).Key("Light", 2.4, 0.92, 0.35);
c3.Effect("depthfog").Set("Fog Colour", 0.85, 0.66, 0.5, 1.0).Set("Start", 30.0).Set("End", 100.0).Set("Height", 10.0)
    .Key("Density", 0.0, 0.0).Key("Density", 1.8, 30.0).Key("Density", 2.4, 36.0);

// ---------------------------------------------------------------- ACT 4 (7.5-10.0s): 3D depth mesh + a camera orbit
c4.SetDepthMesh(__STRENGTH__);
c4.Effect("transform").Set("position", 0.0, 0.0, 0.0);
var sky = Sparky.Timeline.AddShape("Sky", 7.5, 2.5, 1);
sky.Effect("sky").Set("timeOfDay", 17.4).Set("cloudCoverage", 35.0).Set("stars", 40.0).Set("haze", 30.0).Set("lightScene", 1.0).Set("lightIntensity", 115.0);
var key = Sparky.Timeline.AddShape("Light", 7.5, 2.5, 2);
key.Effect("transform").Set("position", -30.0, -24.0, 60.0);
key.Effect("light").Set("intensity", 120.0).Set("range", 400.0);
var cam = Sparky.Timeline.AddShape("Camera", 7.5, 2.5, 3);
cam.Effect("transform").Key("rotation", 0.0, 0.0, -10.0, 0.0).Key("rotation", 2.5, 0.0, 10.0, 0.0)
    .Key("position", 0.0, -6.0, 0.0, 0.0).Key("position", 2.5, 6.0, 0.0, 0.0);

// ---------------------------------------------------------------- Track 6 (T7): act subtitles
string[] subs = {
    "01 / AI DEPTH  -  A LIDAR-STYLE SCAN THROUGH LIVE FOOTAGE",
    "02 / RACK FOCUS  -  LENS BLUR DRIVEN BY DEPTH, NOT MASKS",
    "03 / DEPTH FOG  +  2.5D RELIGHT FROM THE DEPTH NORMALS",
    "04 / 3D DEPTH MESH  -  REAL PARALLAX FROM FLAT VIDEO" };
string[] subColors = { "#7FE0FF", "#FDE047", "#F9A8D4", "#86EFAC" };
for (int i = 0; i < 4; i++)
{
    var s = Sparky.Timeline.AddText(subs[i], i * 2.5, 2.5, 6, size: 34, color: subColors[i], bold: true, font: "Ubuntu Sans");
    s.Effect("transform").Set("mode3d", false).Set("position", 0.0, 41.0);
    s.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.2, 100.0).Key("opacity", 2.3, 100.0).Key("opacity", 2.5, 0.0);
}

// ---------------------------------------------------------------- Track 7 (T8): header title
var title = Sparky.Timeline.AddText("AI DEPTH, RELIGHT & 3D MESH", 0.0, 10.0, 7, size: 84, color: "#FFFFFF", bold: false, font: "Bebas Neue");
title.Effect("transform").Set("mode3d", false).Set("position", 0.0, -40.0);
title.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.35, 100.0);

// ---------------------------------------------------------------- Track 8 (T9): gentle master bloom
var glow = Sparky.Timeline.AddAdjustment(0.0, 10.0, 8);
glow.Effect("deepglow").Set("Threshold", 70.0).Set("Exposure", 22.0).Set("Radius", 60.0).Set("Chromatic", 6.0).Set("Core Weight", 30.0);
"""


def build_populate_script(depth_video):
    code = POPULATE_CS.replace("__VIDEO__", VIDEO_PATH).replace("__DEPTHVIDEO__", depth_video)
    code = code.replace("__MOVE__", "orbit").replace("__STRENGTH__", "0.35")
    return code


def capture_tool_images(res, prefix):
    out = []
    for i, item in enumerate(res.get("result", {}).get("content", [])):
        data = item.get("data") or (item.get("source", {}) or {}).get("data")
        if data:
            p = os.path.join(PREVIEW_DIR, f"{prefix}_{i}.png")
            with open(p, "wb") as f:
                f.write(base64.b64decode(data))
            out.append(p)
    return out


def preview_sheet(times):
    tiles = []
    for t in times:
        res = mcp_call("preview", {"kind": "timeline", "time": t, "max_width": 800}, timeout=120)
        got = capture_tool_images(res, f"frame_{int(t * 10):03d}")
        if got:
            tiles.append(got[0])
        else:
            print("No image in preview result:", json.dumps(res)[:400], flush=True)
    if not tiles:
        return None
    imgs = [Image.open(p) for p in tiles]
    tw, th = imgs[0].size
    cols = 3
    rows = (len(imgs) + cols - 1) // cols
    sheet = Image.new("RGB", (tw * cols, th * rows))
    for i, im in enumerate(imgs):
        sheet.paste(im, ((i % cols) * tw, (i // cols) * th))
    out = os.path.join(PREVIEW_DIR, "preview_sheet.png")
    sheet.save(out)
    return out

# ---------------------------------------------------------------------------------------------- main
def contact_sheet(video, out_png, cols=3, rows=3):
    subprocess.run(["ffmpeg", "-y", "-loglevel", "error", "-i", video, "-vf", f"fps={cols * rows}/10,scale=640:-1,tile={cols}x{rows}", "-frames:v", "1", out_png], check=False)


def prepare_media(regen):
    """Copy of the clip + its depth, reusing earlier output unless --regen. Returns the depth video path."""
    os.makedirs(ASSET_DIR, exist_ok=True)
    write_empty_shell()
    if regen or not os.path.isfile(VIDEO_PATH):
        shutil.copy2(SOURCE_VIDEO, VIDEO_PATH)
    meta = os.path.join(depth_cache_dir(VIDEO_PATH), "depth.meta.json")
    if regen or not os.path.isfile(meta):
        return generate_depth(VIDEO_PATH)
    return depth_media_path(VIDEO_PATH)


def main():
    preview = "--preview" in sys.argv
    regen = "--regen" in sys.argv
    os.makedirs(CAPTURES_DIR, exist_ok=True)
    os.makedirs(PREVIEW_DIR, exist_ok=True)
    depth_video = prepare_media(regen)
    print("Depth video:", depth_video, flush=True)
    if "--media-only" in sys.argv:
        return

    write_empty_shell()
    proc = launch_app()
    try:
        print(f"=== Populating {PROJECT_NAME} ===", flush=True)
        code = build_populate_script(depth_video)
        with open(os.path.join(OUT_DIR, "populate.cs.txt"), "w", encoding="utf-8") as f:
            f.write(code)
        sc_res = mcp_call("script", {"code": code}, timeout=600)
        print(tool_text(sc_res) or json.dumps(sc_res, indent=2), flush=True)
        if sc_res.get("result", {}).get("isError"):
            raise RuntimeError("Populate script failed")

        save_res = mcp_call("export", {"action": "save"}, timeout=30)
        print("Save:", tool_text(save_res), flush=True)
        time.sleep(1.5)

        if preview:
            sheet = preview_sheet([0.3, 1.0, 2.2, 3.0, 3.6, 4.5, 5.3, 6.3, 7.2, 7.9, 8.8, 9.7])
            print("Sheet:", sheet, flush=True)
            return

        print("=== Rendering 60fps UI video ===", flush=True)
        ui_res = mcp_call("export", {"action": "ui_video", "start": 0.0, "end": 10.0, "fps": 60, "out_path": UI_OUT}, timeout=300)
        print(tool_text(ui_res), flush=True)
        if ui_res.get("result", {}).get("isError"):
            raise RuntimeError("UI video export failed")

        print("=== Rendering 60fps video export ===", flush=True)
        exported_name = f"{PROJECT_NAME}_VideoOnly_60fps.mp4"
        exported_src = os.path.expanduser(f"~/Documents/SparkyEdit/MCP Exports/{exported_name}")
        if os.path.isfile(exported_src):
            os.remove(exported_src)
        vid_res = mcp_call("export", {"action": "start", "filename": exported_name, "start": 0.0, "end": 10.0, "codec": "h264", "quality": "high", "include_audio": False}, timeout=30)
        print(tool_text(vid_res), flush=True)

        exp_deadline = time.monotonic() + 240.0
        while time.monotonic() < exp_deadline:
            time.sleep(1.0)
            st_obj, _ = json.JSONDecoder().raw_decode(tool_text(mcp_call("state", {}, timeout=15)))
            if not st_obj.get("exportRunning", True) and os.path.isfile(exported_src) and os.path.getsize(exported_src) > 0:
                print("Export finished:", exported_src, flush=True)
                break
        else:
            raise RuntimeError("Video export timed out after 240s")

        shutil.copy2(exported_src, VID_OUT)
        print("Saved:", UI_OUT, "and", VID_OUT, flush=True)
    finally:
        stop_app(proc)

    contact_sheet(VID_OUT, os.path.join(CAPTURES_DIR, "promo_09_video_only_60fps_sheet.png"))
    contact_sheet(UI_OUT, os.path.join(CAPTURES_DIR, "promo_09_ui_60fps_sheet.png"))


if __name__ == "__main__":
    main()
