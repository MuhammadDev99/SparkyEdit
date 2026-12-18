#!/usr/bin/env python3
"""
Generates media assets and EffectsShowcaseBatch9.sparky directly in
/home/muhammad/Documents/SparkyEdit/EffectsShowcaseBatch9/ (and Showcase/EffectsShowcaseBatch9/).
All 10 Batch-9 AE-killer effects work immediately out of the box.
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
DOC_DIR = "/home/muhammad/Documents/SparkyEdit/EffectsShowcaseBatch9"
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


def make_ae_killer_reel_mp4(out_path: str, n_frames: int = 180) -> None:
    yy, xx = np.mgrid[0:H, 0:W].astype(np.float32)
    nx = (xx - W * 0.5) / H
    ny = (yy - H * 0.5) / H

    bg = np.zeros((H, W, 3), dtype=np.float32)
    bg[:, :, 0] = 0.04 + 0.07 * (1.0 - yy / H)
    bg[:, :, 1] = 0.05 + 0.09 * (1.0 - yy / H)
    bg[:, :, 2] = 0.12 + 0.20 * (1.0 - yy / H)

    # Architectural grid + bright specular beacons
    grid = ((np.abs(nx * 8.0 - np.round(nx * 8.0)) < 0.02) | (np.abs(ny * 8.0 - np.round(ny * 8.0)) < 0.02)).astype(np.float32)
    for c in range(3):
        bg[:, :, c] += grid * 0.08

    rng = np.random.default_rng(9090)
    for _ in range(18):
        bx = rng.uniform(-0.78, 0.78)
        by = rng.uniform(-0.38, 0.38)
        d2 = (nx - bx) ** 2 + (ny - by) ** 2
        pt = np.exp(-d2 / (2 * 0.008 ** 2)) * 1.15
        col = rng.choice([[0.25, 0.90, 1.0], [1.0, 0.45, 0.75], [1.0, 0.92, 0.75]])
        for c in range(3):
            bg[:, :, c] += pt * col[c]

    def frames():
        for f in range(n_frames):
            t = f / FPS
            img = bg.copy()
            cx = 0.40 * math.sin(t * 2.1)
            cy = 0.16 * math.cos(t * 1.8)
            r = np.sqrt((nx - cx) ** 2 + (ny - cy) ** 2)
            ring = np.exp(-((r - 0.16) ** 2) / (2 * 0.022 ** 2))
            core = np.exp(-(r ** 2) / (2 * 0.05 ** 2))
            img[:, :, 0] += core * 1.1 + ring * 0.3
            img[:, :, 1] += core * 0.8 + ring * 0.95
            img[:, :, 2] += core * 0.5 + ring * 1.1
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
    reel_path = os.path.join(media_dir, "ae_killer_reel.mp4")

    assets = [
        {
            "id": 1, "kind": "Video", "name": "ae_killer_reel.mp4",
            "source": media_source(reel_path, target_dir),
            "video": {"filePath": reel_path, "fileName": "ae_killer_reel.mp4", "fileSizeBytes": os.path.getsize(reel_path), "width": W, "height": H, "frameRate": FPS, "durationSeconds": 6.0},
            "inPool": True,
        },
    ]

    sections = [
        ("01 - Deep Exponential Glow",       "Video", 1, [fx("deepglow", param("threshold", 45), param("exposure", 145), param("radius", 140))]),
        ("02 - Saber Energy Beam",           "Video", 1, [fx("saberbeam", param("thickness", 45), param("glow", 140), param("turbulence", 65))]),
        ("03 - 3D Cyber Plexus Web",         "Video", 1, [fx("plexusweb", param("density", 8), param("intensity", 130), param("background", 75))]),
        ("04 - Trinitron CRT Glass",         "Video", 1, [fx("trinitron", param("curvature", 30), param("grille", 70), param("phosphorglow", 95))]),
        ("05 - Sapphire Impact Flash",       "Video", 1, [fx("impactflash", param("amount", 85), param("pulserate", 1.5), param("zoompunch", 60))]),
        ("06 - Live Optical Anamorphic",     "Video", 1, [fx("cineflare", param("threshold", 55), param("streaklength", 125), param("ghostintensity", 95))]),
        ("07 - Liquid Ink Smoke",            "Video", 1, [fx("inksmoke", param("progress", 42), param("turbulence", 80), param("edgeglow", 95))]),
        ("08 - Hyper Glitch Engine",         "Video", 1, [fx("hyperglitch", param("intensity", 80), param("blockshift", 70), param("rgbsplit", 75))]),
        ("09 - Holographic Foil Sticker",    "Video", 1, [fx("holofoil", param("intensity", 90), param("gratingscale", 35), param("sparkles", 100))]),
        ("10 - Liquid Motion Trail",         "Video", 1, [fx("liquidtrail", param("length", 7), param("warp", 65), param("intensity", 125))]),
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
        "writtenBy": "SparkyEdit Batch 9 AE-Killer Showcase Generator",
        "savedAtUtc": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.0000000Z"),
        "project": {"name": "EffectsShowcaseBatch9", "activeTimelineId": 1},
        "assets": assets,
        "timelines": [{
            "id": 1,
            "name": "Batch 9 AE-Killer Showcase",
            "frameRate": "Fps30",
            "width": W, "height": H, "sampleRate": 48000, "playheadPosition": 0,
            "tracks": [
                {"index": 0, "isEnabled": True, "clips": track0_clips, "transitions": []},
                {"index": 1, "isEnabled": True, "clips": track1_clips, "transitions": []},
            ],
            "markers": markers,
        }],
    }

    out_proj = os.path.join(target_dir, "EffectsShowcaseBatch9.sparky")
    with open(out_proj, "w", encoding="utf-8") as f:
        json.dump(project_data, f, indent=2)
    return out_proj


def main() -> int:
    here_media = os.path.join(HERE, "media")
    os.makedirs(here_media, exist_ok=True)
    print("Generating Batch 9 showcase media...")
    make_ae_killer_reel_mp4(os.path.join(here_media, "ae_killer_reel.mp4"))

    p1 = build_project(HERE)
    print(f"Wrote {p1}")

    doc_media = os.path.join(DOC_DIR, "media")
    os.makedirs(doc_media, exist_ok=True)
    shutil.copy2(os.path.join(here_media, "ae_killer_reel.mp4"), os.path.join(doc_media, "ae_killer_reel.mp4"))
    p2 = build_project(DOC_DIR)
    print(f"Wrote {p2}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
