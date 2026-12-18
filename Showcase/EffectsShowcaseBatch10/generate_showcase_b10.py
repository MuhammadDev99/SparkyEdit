#!/usr/bin/env python3
"""
Generates media assets and EffectsShowcaseBatch10.sparky directly in
/home/muhammad/Documents/SparkyEdit/EffectsShowcaseBatch10/ (and Showcase/EffectsShowcaseBatch10/).
All 10 Batch-10 Century-Finale effects work immediately out of the box.
"""

import json
import math
import os
import shutil
import subprocess
import sys
from datetime import datetime, timezone

import numpy as np

HERE = os.path.dirname(os.path.abspath(__file__))
DOC_DIR = "/home/muhammad/Documents/SparkyEdit/EffectsShowcaseBatch10"
W, H = 1280, 720
FPS = 30


def encode_mp4(frames_iter, out_path: str, fps: int = FPS) -> None:
    cmd = [
        "ffmpeg", "-y", "-f", "rawvideo", "-vcodec", "rawvideo",
        "-s", f"{W}x{H}", "-pix_fmt", "rgb24", "-r", str(fps), "-i", "-",
        "-an", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-crf", "16", "-preset", "fast",
        out_path,
    ]
    proc = subprocess.Popen(cmd, stdin=subprocess.PIPE, stdout=subprocess.DEVNULL, stderr=subprocess.PIPE)
    assert proc.stdin is not None
    for frame in frames_iter:
        proc.stdin.write(frame.tobytes())
    proc.stdin.close()
    rc = proc.wait()
    if rc != 0:
        err = proc.stderr.read().decode("utf-8", errors="replace") if proc.stderr else ""
        raise RuntimeError(f"ffmpeg failed ({rc}): {err}")


def make_century_finale_mp4(out_path: str, n_frames: int = 180) -> None:
    yy, xx = np.mgrid[0:H, 0:W].astype(np.float32)
    nx = (xx - W * 0.5) / H
    ny = (yy - H * 0.5) / H

    bg = np.zeros((H, W, 3), dtype=np.float32)
    bg[:, :, 0] = 0.08 + 0.14 * (1.0 - yy / H)
    bg[:, :, 1] = 0.10 + 0.14 * (1.0 - yy / H)
    bg[:, :, 2] = 0.18 + 0.22 * (1.0 - yy / H)

    # Architectural vertical pillars
    pillars = (np.abs(nx * 6.0 - np.round(nx * 6.0)) < 0.06).astype(np.float32)
    for c in range(3):
        bg[:, :, c] += pillars * 0.14

    def frames():
        for f in range(n_frames):
            t = f / FPS
            img = bg.copy()
            # Vivid crimson hero ring + bright core moving across the frame (great for sinnoir & rgbtime)
            cx = 0.44 * math.sin(t * 2.0)
            cy = 0.15 * math.cos(t * 2.5)
            r = np.sqrt((nx - cx) ** 2 + (ny - cy) ** 2)
            crimson_ring = np.exp(-((r - 0.16) ** 2) / (2 * 0.024 ** 2))
            white_core = (r < 0.08).astype(np.float32)
            img[:, :, 0] += crimson_ring * 1.05 + white_core * 0.90
            img[:, :, 1] += crimson_ring * 0.08 + white_core * 0.85
            img[:, :, 2] += crimson_ring * 0.12 + white_core * 0.80
            yield (np.clip(img, 0.0, 1.0) * 255.0).astype(np.uint8)

    encode_mp4(frames(), out_path)


def param(key: str, *vals: float) -> dict:
    return {"key": key, "value": list(vals)}


def fx(fx_id: str, *params_list: dict) -> dict:
    return {"id": f"fx.{fx_id}", "instance": 0, "enabled": True, "params": list(params_list)}


def transform_pos(x: float, y: float, z: float = 0.0) -> dict:
    return {"id": "transform", "instance": 0, "enabled": True, "params": [{"key": "position", "value": [x, y, z]}]}


def media_source(abs_path: str, base_dir: str) -> dict:
    rel = os.path.relpath(abs_path, base_dir).replace("\\", "/")
    return {"absolutePath": abs_path, "relativePath": rel, "sizeBytes": os.path.getsize(abs_path)}


def build_project(target_dir: str) -> str:
    media_dir = os.path.join(target_dir, "media")
    os.makedirs(media_dir, exist_ok=True)
    fin_path = os.path.join(media_dir, "century_finale.mp4")

    assets = [
        {
            "id": 1, "kind": "Video", "name": "century_finale.mp4",
            "source": media_source(fin_path, target_dir),
            "video": {"filePath": fin_path, "fileName": "century_finale.mp4", "fileSizeBytes": os.path.getsize(fin_path), "width": W, "height": H, "frameRate": FPS, "durationSeconds": 6.0},
            "inPool": True,
        },
    ]

    sections = [
        ("01 - Cyberpunk HUD Visor",       "Video", 1, [fx("cyberhud", param("scale", 105), param("intensity", 110), param("speed", 75))]),
        ("02 - Liquid Chrome Morph",       "Video", 1, [fx("chromemorph", param("blobscale", 5.0), param("warp", 60), param("chromemix", 70))]),
        ("03 - Synthwave Horizon",         "Video", 1, [fx("synthhorizon", param("horizon", 56), param("speed", 90), param("intensity", 95))]),
        ("04 - Anime Power Aura",          "Video", 1, [fx("animeaura", param("intensity", 140), param("flamescale", 6.0), param("speed", 150))]),
        ("05 - Vintage Super-8 Film Gate", "Video", 1, [fx("super8", param("gateborder", 85), param("warmth", 70), param("grain", 55))]),
        ("06 - Architectural Glass Blocks","Video", 1, [fx("glassblocks", param("blocks", 10), param("refraction", 75), param("dispersion", 45))]),
        ("07 - Prismatic Rainbow Veil",    "Video", 1, [fx("rainbowveil", param("intensity", 85), param("scale", 2.6), param("speed", 55))]),
        ("08 - Sin City Accent Noir",      "Video", 1, [fx("sinnoir", param("accenthue", 0), param("contrast", 170), param("accentboost", 150))]),
        ("09 - Temporal RGB Phase Delay",  "Video", 1, [fx("rgbtime", param("stride", 3), param("intensity", 100), param("saturation", 130))]),
        ("10 - CinemaScope Letterbox",     "Video", 1, [fx("cinemascope", param("aspect", 0), param("baropacity", 100), param("vignette", 45))]),
    ]

    track0_clips, track1_clips, markers = [], [], []
    next_clip_id = 1
    next_asset_id = 2
    dur = 90

    for idx, (label, clip_type, asset_id, effects_list) in enumerate(sections):
        start = idx * dur
        markers.append({"frame": start, "name": label, "color": "Cyan"})
        track0_clips.append({
            "id": next_clip_id, "type": clip_type, "assetId": asset_id,
            "start": start, "duration": dur, "sourceIn": 0, "effects": effects_list,
        })
        next_clip_id += 1

        title_id = next_asset_id
        next_asset_id += 1
        assets.append({
            "id": title_id, "kind": "Text", "name": label, "inPool": True,
            "text": {
                "text": label, "fontFamily": "Segoe UI", "fontSize": 36.0, "bold": True,
                "align": 1, "color": 0xFFFFFFFF, "outlineWidth": 3.0, "outlineColor": 0xFF000000, "shadow": True,
            },
        })
        track1_clips.append({
            "id": next_clip_id, "type": "Text", "assetId": title_id,
            "start": start, "duration": dur, "sourceIn": 0,
            "effects": [transform_pos(0.0, 40.0, 0.0)],
        })
        next_clip_id += 1

    project_data = {
        "format": "sparky",
        "formatVersion": 12,
        "writtenBy": "SparkyEdit Batch 10 Century Finale Showcase Generator",
        "savedAtUtc": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.0000000Z"),
        "project": {"name": "EffectsShowcaseBatch10", "activeTimelineId": 1},
        "assets": assets,
        "timelines": [{
            "id": 1,
            "name": "Batch 10 Century Finale",
            "frameRate": "Fps30",
            "width": W, "height": H, "sampleRate": 48000, "playheadPosition": 0,
            "tracks": [
                {"index": 0, "isEnabled": True, "clips": track0_clips, "transitions": []},
                {"index": 1, "isEnabled": True, "clips": track1_clips, "transitions": []},
            ],
            "markers": markers,
        }],
    }

    out_proj = os.path.join(target_dir, "EffectsShowcaseBatch10.sparky")
    with open(out_proj, "w", encoding="utf-8") as f:
        json.dump(project_data, f, indent=2)
    return out_proj


def main() -> int:
    here_media = os.path.join(HERE, "media")
    os.makedirs(here_media, exist_ok=True)
    print("Generating Batch 10 showcase media...")
    make_century_finale_mp4(os.path.join(here_media, "century_finale.mp4"))

    p1 = build_project(HERE)
    print(f"Wrote {p1}")

    doc_media = os.path.join(DOC_DIR, "media")
    os.makedirs(doc_media, exist_ok=True)
    shutil.copy2(os.path.join(here_media, "century_finale.mp4"), os.path.join(doc_media, "century_finale.mp4"))
    p2 = build_project(DOC_DIR)
    print(f"Wrote {p2}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
