#!/usr/bin/env python3
"""Fill the AI Slow-Mo (RIFE) cache of a SparkyEdit project from a script, exactly the way the AI Slow-Mo panel does.

The panel only runs from the UI, so promo scripts call the same out-of-process RIFE worker (Features/Panels/SlowMoPanel/rife_worker.py)
and write the same cache layout that SlowMoStore.cs reads:

    <project folder>/SlowMo/<stem>_<sha256(lowercased full path)[:16]>/slowmo.meta.json
    <project folder>/SlowMo/<stem>_<hash>/span_<start:06>_<end:06>_x<mult>.mp4

After this, a clip with the 'Smooth Frames' effect samples those interpolated frames in preview and export, and the AI Slow-Mo panel
reports the source as "100% cached at <mult>x".

Usage (stand-alone):
    python3 Dev/Promo/slowmo_cache.py <project_dir> <video_path> <multiplier>
"""

import datetime
import hashlib
import json
import os
import re
import shutil
import struct
import subprocess
import sys

TOOL_DIR = os.path.expanduser("~/.local/share/SparkyEdit/AI/tools/slow-mo")
PYTHON = os.path.join(TOOL_DIR, ".venv", "bin", "python")
ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
WORKER = os.path.join(ROOT, "Features", "Panels", "SlowMoPanel", "rife_worker.py")


def sanitize(name):
    if not name.strip():
        return "media"
    s = "".join(c if (c.isalnum() or c in "-_") else "_" for c in name).strip("_")
    s = s[:32]
    return s or "media"


def cache_dir(project_dir, source_path):
    norm = os.path.abspath(source_path.strip()).replace("\\", "/").lower()
    h = hashlib.sha256(norm.encode("utf-8")).hexdigest()[:16]
    stem = sanitize(os.path.splitext(os.path.basename(source_path))[0])
    return os.path.join(project_dir, "SlowMo", f"{stem}_{h}")


def dotnet_mtime(path):
    """DateTime.ToString("O") of FileInfo.LastWriteTimeUtc: 7 fractional digits (100 ns ticks) and a trailing Z."""
    ns = os.stat(path).st_mtime_ns
    secs, rem = divmod(ns, 1_000_000_000)
    dt = datetime.datetime.fromtimestamp(secs, datetime.timezone.utc)
    return dt.strftime("%Y-%m-%dT%H:%M:%S") + f".{rem // 100:07d}Z"


def probe(path):
    out = subprocess.run(["ffprobe", "-v", "error", "-select_streams", "v:0", "-count_frames", "-show_entries", "stream=width,height,r_frame_rate,nb_read_frames", "-of", "json", path],
                         capture_output=True, text=True, check=True).stdout
    s = json.loads(out)["streams"][0]
    num, den = s["r_frame_rate"].split("/")
    return int(s["width"]), int(s["height"]), float(num) / float(den), int(s["nb_read_frames"])


def _read_exact(stream, n):
    buf = b""
    while len(buf) < n:
        chunk = stream.read(n - len(buf))
        if not chunk:
            raise EOFError("RIFE worker closed its pipe")
        buf += chunk
    return buf


def generate(project_dir, source_path, multiplier, start_frame=0, end_frame=None, force=False):
    """Generate (or reuse) one interpolated span. Returns the cache directory."""
    source_path = os.path.abspath(source_path)
    w, h, fps, frames = probe(source_path)
    end_frame = frames if end_frame is None else min(frames, end_frame)
    cdir = cache_dir(project_dir, source_path)
    os.makedirs(cdir, exist_ok=True)
    span_name = f"span_{start_frame:06d}_{end_frame:06d}_x{multiplier}.mp4"
    span_path = os.path.join(cdir, span_name)
    meta_path = os.path.join(cdir, "slowmo.meta.json")

    if os.path.isfile(span_path) and os.path.isfile(meta_path) and not force:
        print(f"[slowmo_cache] reusing {span_path}", flush=True)
        return cdir

    ffmpeg = shutil.which("ffmpeg")
    env = dict(os.environ)
    env["CUDA_MODULE_LOADING"] = "LAZY"
    env["OPENCV_FFMPEG_CAPTURE_OPTIONS"] = "hwaccel;none"
    env["SPARKY_RIFE_WEIGHTS"] = os.path.join(TOOL_DIR, "weights", "flownet.pkl")
    proc = subprocess.Popen([PYTHON, WORKER, TOOL_DIR], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, env=env)
    try:
        hello = _read_exact(proc.stdout, 4)
        if hello != b"RIFE":
            raise RuntimeError(f"Unexpected worker handshake {hello!r}")
        req = {"op": "generate_span", "source_path": source_path, "start_frame": start_frame, "end_frame": end_frame, "multiplier": multiplier,
               "output_path": span_path, "ffmpeg_path": ffmpeg, "ffmpeg_lib_dir": None, "ensemble": False}
        raw = json.dumps(req).encode("utf-8")
        proc.stdin.write(struct.pack("<I", len(raw)) + raw)
        proc.stdin.flush()
        ok = _read_exact(proc.stdout, 1)[0] == 1
        (n,) = struct.unpack("<I", _read_exact(proc.stdout, 4))
        resp = json.loads(_read_exact(proc.stdout, n).decode("utf-8"))
    finally:
        try:
            proc.stdin.close()
        except Exception:
            pass
        proc.terminate()
        try:
            proc.wait(timeout=10)
        except subprocess.TimeoutExpired:
            proc.kill()
    if not ok or not resp.get("ok"):
        raise RuntimeError("RIFE failed: " + str(resp.get("error", resp)))
    print(f"[slowmo_cache] wrote {resp['frames_written']} frames at {resp['output_fps']:.1f} fps in {resp['elapsed_sec']} s", flush=True)

    meta = {}
    if os.path.isfile(meta_path):
        try:
            with open(meta_path, encoding="utf-8") as f:
                meta = json.load(f)
        except Exception:
            meta = {}
    spans = [s for s in meta.get("spans", []) if not (s["start_frame"] == start_frame and s["end_frame"] == end_frame and s["multiplier"] == multiplier)]
    spans.append({"start_frame": start_frame, "end_frame": resp["end_frame"], "start_sec": start_frame / fps, "end_sec": resp["end_frame"] / fps,
                  "multiplier": multiplier, "output_fps": resp["output_fps"], "file": span_name})
    spans.sort(key=lambda s: (s["start_frame"], s["multiplier"]))
    meta = {
        "version": 1, "source_path": source_path, "source_name": os.path.basename(source_path), "source_size_bytes": os.path.getsize(source_path),
        "source_mtime_utc": dotnet_mtime(source_path), "source_width": w, "source_height": h, "source_fps": fps, "source_frame_count": frames,
        "updated_at_utc": datetime.datetime.now(datetime.timezone.utc).isoformat(), "spans": spans,
    }
    with open(meta_path, "w", encoding="utf-8") as f:
        json.dump(meta, f, indent=2)
    return cdir


if __name__ == "__main__":
    if len(sys.argv) < 4:
        raise SystemExit(__doc__)
    print(generate(sys.argv[1], sys.argv[2], int(sys.argv[3])))
