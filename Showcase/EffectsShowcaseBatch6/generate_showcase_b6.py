#!/usr/bin/env python3
"""
Generates media assets and EffectsShowcaseBatch6.sparky directly in
/home/muhammad/Documents/SparkyEdit/EffectsShowcaseBatch6/ (and Showcase/EffectsShowcaseBatch6/).
All 10 Batch-6 effects work immediately out of the box.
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
DOC_DIR = "/home/muhammad/Documents/SparkyEdit/EffectsShowcaseBatch6"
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


def make_cosmic_stage_mp4(out_path: str, n_frames: int = 180) -> None:
    yy, xx = np.mgrid[0:H, 0:W].astype(np.float32)
    nx = (xx - W * 0.5) / H
    ny = (yy - H * 0.5) / H

    bg = np.zeros((H, W, 3), dtype=np.float32)
    bg[:, :, 0] = 0.04 + 0.06 * (1.0 - yy / H)
    bg[:, :, 1] = 0.05 + 0.10 * (1.0 - yy / H)
    bg[:, :, 2] = 0.12 + 0.18 * (1.0 - yy / H)

    # Starfield + crisp geometric horizon
    rng = np.random.default_rng(999)
    for _ in range(80):
        sx = int(rng.integers(10, W - 10))
        sy = int(rng.integers(10, H - 10))
        bg[sy - 2 : sy + 2, sx - 2 : sx + 2, :] = 0.95

    def frames():
        for f in range(n_frames):
            t = f / FPS
            img = bg.copy()
            cx = 0.42 * math.cos(t * 1.6)
            cy = 0.14 * math.sin(t * 2.2)
            r = np.sqrt((nx - cx) ** 2 + (ny - cy) ** 2)
            ring = np.exp(-((r - 0.18) ** 2) / (2 * 0.025 ** 2))
            img[:, :, 0] += ring * 0.95
            img[:, :, 1] += ring * 0.45
            img[:, :, 2] += ring * 0.85
            yield (np.clip(img, 0.0, 1.0) * 255.0).astype(np.uint8)

    encode_mp4(frames(), out_path)


def make_ceramic_art_png(out_path: str) -> None:
    img = Image.new("RGB", (W, H), (24, 34, 58))
    draw = ImageDraw.Draw(img)
    for y in range(H):
        t = y / H
        draw.line([(0, y), (W, y)], fill=(int(38 + 165 * (1 - t)), int(95 + 95 * t), int(175 - 55 * t)))

    draw.ellipse([W // 2 - 210, H // 2 - 210, W // 2 + 210, H // 2 + 210], fill=(220, 82, 68), outline=(255, 235, 195), width=8)
    draw.ellipse([W // 2 - 135, H // 2 - 135, W // 2 + 135, H // 2 + 135], fill=(42, 168, 178), outline=(255, 255, 255), width=6)
    draw.polygon([(W // 2, 190), (W // 2 + 115, 455), (W // 2 - 115, 455)], fill=(250, 205, 72), outline=(28, 32, 48))

    for i in range(4):
        draw.rectangle([120 + i * 44, 210, 150 + i * 44, 510], fill=(245, 240, 230), outline=(25, 30, 45), width=3)
        draw.ellipse([960 + i * 48, 250, 995 + i * 48, 285], fill=(255, 195, 75), outline=(25, 30, 45), width=3)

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
    cos_path = os.path.join(media_dir, "cosmic_stage.mp4")
    cer_path = os.path.join(media_dir, "ceramic_art.png")

    assets = [
        {
            "id": 1, "kind": "Video", "name": "cosmic_stage.mp4",
            "source": media_source(cos_path, target_dir),
            "video": {"filePath": cos_path, "fileName": "cosmic_stage.mp4", "fileSizeBytes": os.path.getsize(cos_path), "width": W, "height": H, "frameRate": FPS, "durationSeconds": 6.0},
            "inPool": True,
        },
        {
            "id": 2, "kind": "Image", "name": "ceramic_art.png",
            "source": media_source(cer_path, target_dir),
            "image": {"filePath": cer_path, "fileName": "ceramic_art.png", "fileSizeBytes": os.path.getsize(cer_path), "width": W, "height": H},
            "inPool": True,
        },
    ]

    sections = [
        ("01 - Kintsugi Gold Cracks",    "Image", 2, [fx("kintsugi", param("crackscale", 5.5), param("crackwidth", 40), param("glint", 95))]),
        ("02 - Cross-Stitch Embroidery", "Image", 2, [fx("crossstitch", param("stitchsize", 38), param("threadwidth", 60), param("sheen", 65))]),
        ("03 - LED Jumbotron Wall",      "Video", 1, [fx("ledwall", param("gridsize", 56), param("dotsize", 75), param("brightness", 145))]),
        ("04 - Topographic Contour Map", "Image", 2, [fx("topomap", param("style", 1), param("levels", 16), param("relief", 65))]),
        ("05 - Aurora Borealis",         "Video", 1, [fx("aurora", param("intensity", 95), param("speed", 75), param("scale", 3.5))]),
        ("06 - Impact Glass Fracture",   "Video", 1, [fx("glasscrack", param("spokes", 14), param("rings", 6), param("refraction", 65))]),
        ("07 - Cyanotype Blueprint",     "Image", 2, [fx("cyanotype", param("intensity", 95), param("grid", 45), param("brushedge", 50))]),
        ("08 - Black Hole Lens",         "Video", 1, [fx("blackhole", param("mass", 65), param("horizon", 14), param("haloglow", 115))]),
        ("09 - Studded Brick Mosaic",    "Image", 2, [fx("brickmosaic", param("brickcount", 34), param("studheight", 75), param("gloss", 85))]),
        ("10 - Melting Paint Drip",      "Video", 1, [fx("meltdrip", param("amount", 65), param("dripscale", 10.0), param("speed", 75))]),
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
        "writtenBy": "SparkyEdit Batch 6 Showcase Generator",
        "savedAtUtc": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.0000000Z"),
        "project": {"name": "EffectsShowcaseBatch6", "activeTimelineId": 1},
        "assets": assets,
        "timelines": [{
            "id": 1,
            "name": "Batch 6 Effects Showcase",
            "frameRate": "Fps30",
            "width": W, "height": H, "sampleRate": 48000, "playheadPosition": 0,
            "tracks": [
                {"index": 0, "isEnabled": True, "clips": track0_clips, "transitions": []},
                {"index": 1, "isEnabled": True, "clips": track1_clips, "transitions": []},
            ],
            "markers": markers,
        }],
    }

    out_proj = os.path.join(target_dir, "EffectsShowcaseBatch6.sparky")
    with open(out_proj, "w", encoding="utf-8") as f:
        json.dump(project_data, f, indent=2)
    return out_proj


def main() -> int:
    here_media = os.path.join(HERE, "media")
    os.makedirs(here_media, exist_ok=True)
    print("Generating Batch 6 showcase media...")
    make_cosmic_stage_mp4(os.path.join(here_media, "cosmic_stage.mp4"))
    make_ceramic_art_png(os.path.join(here_media, "ceramic_art.png"))

    p1 = build_project(HERE)
    print(f"Wrote {p1}")

    doc_media = os.path.join(DOC_DIR, "media")
    os.makedirs(doc_media, exist_ok=True)
    for fn in ("cosmic_stage.mp4", "ceramic_art.png"):
        shutil.copy2(os.path.join(here_media, fn), os.path.join(doc_media, fn))
    p2 = build_project(DOC_DIR)
    print(f"Wrote {p2}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
