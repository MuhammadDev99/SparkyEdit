#!/usr/bin/env python3
"""
Generates media assets and EffectsShowcaseBatch11.sparky directly in
/home/muhammad/Documents/SparkyEdit/EffectsShowcaseBatch11/ (and Showcase/EffectsShowcaseBatch11/).
All 10 Batch-11 effects work immediately out of the box.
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
DOC_DIR = "/home/muhammad/Documents/SparkyEdit/EffectsShowcaseBatch11"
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


def make_daylight_motion_mp4(out_path: str, n_frames: int = 180) -> None:
    yy, xx = np.mgrid[0:H, 0:W].astype(np.float32)
    nx = (xx - W * 0.5) / H
    ny = (yy - H * 0.5) / H

    # Bright sunlit sky + green meadow horizon
    bg = np.zeros((H, W, 3), dtype=np.float32)
    sky_mask = (ny < 0.08).astype(np.float32)
    bg[:, :, 0] = sky_mask * (0.28 + 0.35 * (ny + 0.5)) + (1.0 - sky_mask) * 0.18
    bg[:, :, 1] = sky_mask * (0.58 + 0.28 * (ny + 0.5)) + (1.0 - sky_mask) * 0.52
    bg[:, :, 2] = sky_mask * (0.92 + 0.06 * (ny + 0.5)) + (1.0 - sky_mask) * 0.22

    # Crisp architectural monument in center
    tower = (np.abs(nx) < 0.12) & (ny > -0.25) & (ny < 0.35)
    bg[tower, 0] = 0.88
    bg[tower, 1] = 0.78
    bg[tower, 2] = 0.65

    def frames():
        for f in range(n_frames):
            t = f / FPS
            img = bg.copy()
            cx = 0.42 * math.sin(t * 1.8)
            cy = -0.10 + 0.14 * math.cos(t * 2.2)
            r = np.sqrt((nx - cx) ** 2 + (ny - cy) ** 2)
            orb = (r < 0.10).astype(np.float32)
            glow = np.exp(-(r ** 2) / (2 * 0.08 ** 2)) * 0.45
            img[:, :, 0] += orb * 0.95 + glow * 0.95
            img[:, :, 1] += orb * 0.55 + glow * 0.75
            img[:, :, 2] += orb * 0.20 + glow * 0.40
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
    day_path = os.path.join(media_dir, "daylight_motion.mp4")

    assets = [
        {
            "id": 1, "kind": "Video", "name": "daylight_motion.mp4",
            "source": media_source(day_path, target_dir),
            "video": {"filePath": day_path, "fileName": "daylight_motion.mp4", "fileSizeBytes": os.path.getsize(day_path), "width": W, "height": H, "frameRate": FPS, "durationSeconds": 6.0},
            "inPool": True,
        },
    ]

    sections = [
        ("01 - Vaporwave Dream",         "Video", 1, [fx("vaporwave", param("intensity", 90), param("cyanboost", 65), param("haze", 40))]),
        ("02 - Polaroid Instant Frame",  "Video", 1, [fx("polaroid", param("bordersize", 13), param("vintagegrade", 65), param("tilt", -3))]),
        ("03 - Tactical Radar Sweep",    "Video", 1, [fx("radarsweep", param("speed", 75), param("intensity", 115), param("blips", 85))]),
        ("04 - Digital Pixel Melt",      "Video", 1, [fx("pixelmelt", param("amount", 65), param("columnscale", 95), param("speed", 60))]),
        ("05 - Petzval Swirly Bokeh",    "Video", 1, [fx("petzval", param("swirlamount", 85), param("centersharp", 30), param("highlightboost", 95))]),
        ("06 - Expanding Beat Rings",    "Video", 1, [fx("beatrings", param("frequency", 5), param("speed", 95), param("intensity", 130))]),
        ("07 - Aged Parchment Map",      "Video", 1, [fx("parchment", param("age", 85), param("burnedges", 75), param("stains", 55))]),
        ("08 - Voronoi Crystal Prism",   "Video", 1, [fx("voronoiprism", param("scale", 12), param("refraction", 75), param("dispersion", 70))]),
        ("09 - Kinetic Op-Art Illusion", "Video", 1, [fx("opart", param("frequency", 38), param("warp", 85), param("speed", 55))]),
        ("10 - Hollywood Day-for-Night", "Video", 1, [fx("dayfornight", param("intensity", 90), param("darkness", 60), param("moonlightblue", 80))]),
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
        "writtenBy": "SparkyEdit Batch 11 Showcase Generator",
        "savedAtUtc": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.0000000Z"),
        "project": {"name": "EffectsShowcaseBatch11", "activeTimelineId": 1},
        "assets": assets,
        "timelines": [{
            "id": 1,
            "name": "Batch 11 Effects Showcase",
            "frameRate": "Fps30",
            "width": W, "height": H, "sampleRate": 48000, "playheadPosition": 0,
            "tracks": [
                {"index": 0, "isEnabled": True, "clips": track0_clips, "transitions": []},
                {"index": 1, "isEnabled": True, "clips": track1_clips, "transitions": []},
            ],
            "markers": markers,
        }],
    }

    out_proj = os.path.join(target_dir, "EffectsShowcaseBatch11.sparky")
    with open(out_proj, "w", encoding="utf-8") as f:
        json.dump(project_data, f, indent=2)
    return out_proj


def main() -> int:
    here_media = os.path.join(HERE, "media")
    os.makedirs(here_media, exist_ok=True)
    print("Generating Batch 11 showcase media...")
    make_daylight_motion_mp4(os.path.join(here_media, "daylight_motion.mp4"))

    p1 = build_project(HERE)
    print(f"Wrote {p1}")

    doc_media = os.path.join(DOC_DIR, "media")
    os.makedirs(doc_media, exist_ok=True)
    shutil.copy2(os.path.join(here_media, "daylight_motion.mp4"), os.path.join(doc_media, "daylight_motion.mp4"))
    p2 = build_project(DOC_DIR)
    print(f"Wrote {p2}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
