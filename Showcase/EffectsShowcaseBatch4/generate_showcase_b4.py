#!/usr/bin/env python3
"""
Generates media assets and EffectsShowcaseBatch4.sparky directly in
/home/muhammad/Documents/SparkyEdit/EffectsShowcaseBatch4/ (and Showcase/EffectsShowcaseBatch4/).
All 10 Batch-4 effects work immediately out of the box.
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
DOC_DIR = "/home/muhammad/Documents/SparkyEdit/EffectsShowcaseBatch4"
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


def make_urban_pulse_mp4(out_path: str, n_frames: int = 180) -> None:
    yy, xx = np.mgrid[0:H, 0:W].astype(np.float32)
    nx = (xx - W * 0.5) / H
    ny = (yy - H * 0.5) / H

    bg = np.zeros((H, W, 3), dtype=np.float32)
    bg[:, :, 0] = 0.05 + 0.08 * (1.0 - yy / H)
    bg[:, :, 1] = 0.07 + 0.10 * (1.0 - yy / H)
    bg[:, :, 2] = 0.14 + 0.16 * (1.0 - yy / H)

    # Architectural pillars & bright bokeh spheres
    rng = np.random.default_rng(2026)
    for _ in range(28):
        bx = rng.uniform(-0.82, 0.82)
        by = rng.uniform(-0.42, 0.42)
        br = rng.uniform(0.015, 0.04)
        col = rng.choice([[1.0, 0.85, 0.55], [0.35, 0.85, 1.0], [1.0, 0.35, 0.55]])
        d = np.sqrt((nx - bx) ** 2 + (ny - by) ** 2)
        sph = (d < br).astype(np.float32) * 0.9 + np.exp(-(d ** 2) / (2 * (br * 0.8) ** 2)) * 0.4
        for c in range(3):
            bg[:, :, c] += sph * col[c]

    def frames():
        for f in range(n_frames):
            t = f / FPS
            img = bg.copy()
            cx = 0.45 * math.sin(t * 1.8)
            cy = 0.14 * math.sin(t * 2.6)
            r = np.sqrt((nx - cx) ** 2 + (ny - cy) ** 2)
            ring = np.exp(-((r - 0.13) ** 2) / (2 * 0.02 ** 2))
            img[:, :, 0] += ring * 0.95
            img[:, :, 1] += ring * 0.78
            img[:, :, 2] += ring * 0.35
            yield (np.clip(img, 0.0, 1.0) * 255.0).astype(np.uint8)

    encode_mp4(frames(), out_path)


def make_pop_hero_png(out_path: str) -> None:
    img = Image.new("RGB", (W, H), (28, 36, 68))
    draw = ImageDraw.Draw(img)
    for y in range(H):
        t = y / H
        draw.line([(0, y), (W, y)], fill=(int(35 + 185 * t), int(85 + 75 * (1 - t)), int(165 - 60 * t)))

    # Bold graphic pop-art shapes & contrasting bands
    draw.ellipse([W // 2 - 220, H // 2 - 220, W // 2 + 220, H // 2 + 220], fill=(245, 75, 65), outline=(15, 15, 20), width=10)
    draw.ellipse([W // 2 - 140, H // 2 - 140, W // 2 + 140, H // 2 + 140], fill=(250, 215, 65), outline=(15, 15, 20), width=8)
    draw.polygon([(W // 2, 190), (W // 2 + 120, 460), (W // 2 - 120, 460)], fill=(55, 195, 225), outline=(15, 15, 20))

    for i in range(5):
        draw.rectangle([90 + i * 38, 180, 114 + i * 38, 540], fill=(245, 245, 240), outline=(20, 20, 25), width=3)
        draw.ellipse([980 + i * 42, 220, 1012 + i * 42, 252], fill=(255, 185, 55), outline=(20, 20, 25), width=3)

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
    urban_path = os.path.join(media_dir, "urban_pulse.mp4")
    pop_path = os.path.join(media_dir, "pop_hero.png")

    assets = [
        {
            "id": 1, "kind": "Video", "name": "urban_pulse.mp4",
            "source": media_source(urban_path, target_dir),
            "video": {"filePath": urban_path, "fileName": "urban_pulse.mp4", "fileSizeBytes": os.path.getsize(urban_path), "width": W, "height": H, "frameRate": FPS, "durationSeconds": 6.0},
            "inPool": True,
        },
        {
            "id": 2, "kind": "Image", "name": "pop_hero.png",
            "source": media_source(pop_path, target_dir),
            "image": {"filePath": pop_path, "fileName": "pop_hero.png", "fileSizeBytes": os.path.getsize(pop_path), "width": W, "height": H},
            "inPool": True,
        },
    ]

    sections = [
        ("01 - Comic Book Pop-Art",   "Image", 2, [fx("comicbook", param("colorlevels", 5), param("dotstrength", 70), param("outline", 100))]),
        ("02 - Night Vision Goggles", "Video", 1, [fx("nightvision", param("phosphor", 0), param("gain", 160), param("vignette", 80))]),
        ("03 - Fluid Curl Warp",      "Video", 1, [fx("fluidwarp", param("amount", 55), param("scale", 4.5), param("speed", 70))]),
        ("04 - Golden Sunburst",      "Video", 1, [fx("sunburst", param("intensity", 95), param("rays", 16), param("spread", 75))]),
        ("05 - Metallic Gold Foil",   "Image", 2, [fx("goldfoil", param("metal", 0), param("relief", 80), param("shine", 110))]),
        ("06 - CCTV Security Cam",    "Video", 1, [fx("cctv", param("compression", 45), param("scanlines", 60), param("fisheye", 20))]),
        ("07 - X-Ray Radiograph",     "Image", 2, [fx("xray", param("intensity", 100), param("contrast", 140), param("glow", 65))]),
        ("08 - Hexagon Mosaic",       "Image", 2, [fx("hexmosaic", param("cellsize", 26), param("borderwidth", 14), param("bevel", 45))]),
        ("09 - Double Exposure",      "Video", 1, [fx("doubleexposure", param("frameoffset", 6), param("opacity", 75), param("zoom", 110))]),
        ("10 - Vintage Prism Bokeh",  "Video", 1, [fx("prismbokeh", param("radius", 14.0), param("highlightboost", 100), param("chromaring", 65))]),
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
        "writtenBy": "SparkyEdit Batch 4 Showcase Generator",
        "savedAtUtc": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.0000000Z"),
        "project": {"name": "EffectsShowcaseBatch4", "activeTimelineId": 1},
        "assets": assets,
        "timelines": [{
            "id": 1,
            "name": "Batch 4 Effects Showcase",
            "frameRate": "Fps30",
            "width": W, "height": H, "sampleRate": 48000, "playheadPosition": 0,
            "tracks": [
                {"index": 0, "isEnabled": True, "clips": track0_clips, "transitions": []},
                {"index": 1, "isEnabled": True, "clips": track1_clips, "transitions": []},
            ],
            "markers": markers,
        }],
    }

    out_proj = os.path.join(target_dir, "EffectsShowcaseBatch4.sparky")
    with open(out_proj, "w", encoding="utf-8") as f:
        json.dump(project_data, f, indent=2)
    return out_proj


def main() -> int:
    here_media = os.path.join(HERE, "media")
    os.makedirs(here_media, exist_ok=True)
    print("Generating Batch 4 showcase media...")
    make_urban_pulse_mp4(os.path.join(here_media, "urban_pulse.mp4"))
    make_pop_hero_png(os.path.join(here_media, "pop_hero.png"))

    p1 = build_project(HERE)
    print(f"Wrote {p1}")

    doc_media = os.path.join(DOC_DIR, "media")
    os.makedirs(doc_media, exist_ok=True)
    for fn in ("urban_pulse.mp4", "pop_hero.png"):
        shutil.copy2(os.path.join(here_media, fn), os.path.join(doc_media, fn))
    p2 = build_project(DOC_DIR)
    print(f"Wrote {p2}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
