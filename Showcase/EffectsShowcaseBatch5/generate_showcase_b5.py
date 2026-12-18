#!/usr/bin/env python3
"""
Generates media assets and EffectsShowcaseBatch5.sparky directly in
/home/muhammad/Documents/SparkyEdit/EffectsShowcaseBatch5/ (and Showcase/EffectsShowcaseBatch5/).
All 10 Batch-5 effects work immediately out of the box.
"""

import json
import math
import os
import shutil
import subprocess
import sys
from datetime import datetime, timezone

import numpy as np
from PIL import Image, ImageDraw

HERE = os.path.dirname(os.path.abspath(__file__))
DOC_DIR = "/home/muhammad/Documents/SparkyEdit/EffectsShowcaseBatch5"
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


def make_kinetic_neon_mp4(out_path: str, n_frames: int = 180) -> None:
    yy, xx = np.mgrid[0:H, 0:W].astype(np.float32)
    nx = (xx - W * 0.5) / H
    ny = (yy - H * 0.5) / H

    bg = np.zeros((H, W, 3), dtype=np.float32)
    bg[:, :, 0] = 0.06 + 0.14 * (1.0 - yy / H)
    bg[:, :, 1] = 0.08 + 0.10 * (xx / W)
    bg[:, :, 2] = 0.18 + 0.18 * (yy / H)

    # Crisp diagonal light bars
    bar = np.exp(-((nx * 0.7 + ny * 0.7) ** 2) / (2 * 0.015 ** 2)) * 0.45
    bg[:, :, 0] += bar * 0.9
    bg[:, :, 1] += bar * 0.4
    bg[:, :, 2] += bar * 0.8

    def frames():
        for f in range(n_frames):
            t = f / FPS
            img = bg.copy()
            cx = 0.42 * math.cos(t * 2.0)
            cy = 0.18 * math.sin(t * 2.5)
            r = np.sqrt((nx - cx) ** 2 + (ny - cy) ** 2)
            ring = np.exp(-((r - 0.15) ** 2) / (2 * 0.022 ** 2))
            core = (r < 0.08).astype(np.float32)
            img[:, :, 0] += ring * 0.25 + core * 0.95
            img[:, :, 1] += ring * 0.95 + core * 0.55
            img[:, :, 2] += ring * 1.00 + core * 0.20
            yield (np.clip(img, 0.0, 1.0) * 255.0).astype(np.uint8)

    encode_mp4(frames(), out_path)


def make_gallery_portrait_png(out_path: str) -> None:
    img = Image.new("RGB", (W, H), (30, 35, 50))
    draw = ImageDraw.Draw(img)
    for y in range(H):
        t = y / H
        draw.line([(0, y), (W, y)], fill=(int(235 - 120 * t), int(200 - 80 * t), int(165 - 45 * t)))

    draw.ellipse([W // 2 - 210, H // 2 - 210, W // 2 + 210, H // 2 + 210], fill=(225, 85, 70), outline=(25, 20, 25), width=8)
    draw.ellipse([W // 2 - 130, H // 2 - 130, W // 2 + 130, H // 2 + 130], fill=(245, 205, 80), outline=(25, 20, 25), width=6)
    draw.rectangle([200, 180, 380, 540], fill=(55, 145, 165), outline=(20, 30, 40), width=5)
    draw.polygon([(920, 520), (1040, 200), (1140, 520)], fill=(70, 165, 90), outline=(20, 35, 25))
    img.save(out_path)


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
    kin_path = os.path.join(media_dir, "kinetic_neon.mp4")
    gal_path = os.path.join(media_dir, "gallery_portrait.png")

    assets = [
        {
            "id": 1, "kind": "Video", "name": "kinetic_neon.mp4",
            "source": media_source(kin_path, target_dir),
            "video": {"filePath": kin_path, "fileName": "kinetic_neon.mp4", "fileSizeBytes": os.path.getsize(kin_path), "width": W, "height": H, "frameRate": FPS, "durationSeconds": 6.0},
            "inPool": True,
        },
        {
            "id": 2, "kind": "Image", "name": "gallery_portrait.png",
            "source": media_source(gal_path, target_dir),
            "image": {"filePath": gal_path, "fileName": "gallery_portrait.png", "fileSizeBytes": os.path.getsize(gal_path), "width": W, "height": H},
            "inPool": True,
        },
    ]

    sections = [
        ("01 - Woodcut Engraving",      "Image", 2, [fx("woodcut", param("linecount", 72), param("wave", 40), param("contrast", 130))]),
        ("02 - Neon Laser Scan",        "Video", 1, [fx("laserscan", param("beams", 5), param("speed", 75), param("intensity", 130))]),
        ("03 - Underwater Abyss",       "Video", 1, [fx("underwater", param("depthtint", 65), param("caustics", 75), param("bubbles", 50))]),
        ("04 - Door Peephole Fisheye",  "Video", 1, [fx("peephole", param("strength", 85), param("radius", 46), param("chroma", 55))]),
        ("05 - Neon Edge Glow",         "Video", 1, [fx("neonedges", param("threshold", 18), param("intensity", 140), param("glow", 95))]),
        ("06 - Analog Chroma Bleed",    "Video", 1, [fx("chromableed", param("smear", 85), param("phaseshift", 45), param("saturation", 135))]),
        ("07 - Mirror Wall Grid",       "Video", 1, [fx("mirrorgrid", param("columns", 6), param("offset", 50), param("bevel", 60))]),
        ("08 - Darkroom Solarize",      "Image", 2, [fx("solarize", param("threshold", 50), param("intensity", 95), param("colormode", 0))]),
        ("09 - Pointillism Painting",   "Image", 2, [fx("pointillism", param("dotsize", 42), param("jitter", 80), param("colorshift", 40))]),
        ("10 - Step-Print Strobe Echo", "Video", 1, [fx("strobeecho", param("stride", 3), param("intensity", 100), param("decay", 80))]),
    ]

    track0_clips, track1_clips, markers = [], [], []
    next_clip_id = 1
    next_asset_id = 3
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
        "writtenBy": "SparkyEdit Batch 5 Showcase Generator",
        "savedAtUtc": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.0000000Z"),
        "project": {"name": "EffectsShowcaseBatch5", "activeTimelineId": 1},
        "assets": assets,
        "timelines": [{
            "id": 1,
            "name": "Batch 5 Effects Showcase",
            "frameRate": "Fps30",
            "width": W, "height": H, "sampleRate": 48000, "playheadPosition": 0,
            "tracks": [
                {"index": 0, "isEnabled": True, "clips": track0_clips, "transitions": []},
                {"index": 1, "isEnabled": True, "clips": track1_clips, "transitions": []},
            ],
            "markers": markers,
        }],
    }

    out_proj = os.path.join(target_dir, "EffectsShowcaseBatch5.sparky")
    with open(out_proj, "w", encoding="utf-8") as f:
        json.dump(project_data, f, indent=2)
    return out_proj


def main() -> int:
    here_media = os.path.join(HERE, "media")
    os.makedirs(here_media, exist_ok=True)
    print("Generating Batch 5 showcase media...")
    make_kinetic_neon_mp4(os.path.join(here_media, "kinetic_neon.mp4"))
    make_gallery_portrait_png(os.path.join(here_media, "gallery_portrait.png"))

    p1 = build_project(HERE)
    print(f"Wrote {p1}")

    doc_media = os.path.join(DOC_DIR, "media")
    os.makedirs(doc_media, exist_ok=True)
    for fn in ("kinetic_neon.mp4", "gallery_portrait.png"):
        shutil.copy2(os.path.join(here_media, fn), os.path.join(doc_media, fn))
    p2 = build_project(DOC_DIR)
    print(f"Wrote {p2}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
