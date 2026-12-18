#!/usr/bin/env python3
"""
Generates media assets and EffectsShowcaseBatch3.sparky directly in
/home/muhammad/Documents/SparkyEdit/EffectsShowcaseBatch3/ (and Showcase/EffectsShowcaseBatch3/).
All 10 Batch-3 effects work immediately out of the box with no extra setup.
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
DOC_DIR = "/home/muhammad/Documents/SparkyEdit/EffectsShowcaseBatch3"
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


def make_cyber_drive_mp4(out_path: str, n_frames: int = 180) -> None:
    yy, xx = np.mgrid[0:H, 0:W].astype(np.float32)
    nx = (xx - W * 0.5) / H
    ny = (yy - H * 0.5) / H

    # Synthwave sunset sky + horizon
    sky = np.zeros((H, W, 3), dtype=np.float32)
    sky[:, :, 0] = 0.08 + 0.35 * np.clip(1.0 - np.abs(ny) * 2.0, 0.0, 1.0)
    sky[:, :, 1] = 0.03 + 0.12 * np.clip(1.0 - np.abs(ny + 0.1) * 2.0, 0.0, 1.0)
    sky[:, :, 2] = 0.18 + 0.32 * np.clip(0.5 - ny, 0.0, 1.0)

    sun_r = np.sqrt(nx ** 2 + (ny + 0.08) ** 2)
    sun = (sun_r < 0.22).astype(np.float32)
    sun_stripe = ((np.sin(ny * 120.0) > -0.3) | (ny < -0.08)).astype(np.float32)
    sky[:, :, 0] += sun * sun_stripe * 0.95
    sky[:, :, 1] += sun * sun_stripe * (0.45 - ny * 1.2)
    sky[:, :, 2] += sun * sun_stripe * 0.25

    def frames():
        for f in range(n_frames):
            t = f / FPS
            img = sky.copy()
            # Moving geometric diamond & orbiting beacons
            cx = 0.38 * math.sin(t * 1.7)
            cy = 0.12 * math.cos(t * 2.3)
            d = np.abs(nx - cx) + np.abs(ny - cy)
            diamond = np.exp(-((d - 0.16) ** 2) / (2 * 0.018 ** 2))
            img[:, :, 0] += diamond * 0.2
            img[:, :, 1] += diamond * 0.95
            img[:, :, 2] += diamond * 1.0
            yield (np.clip(img, 0.0, 1.0) * 255.0).astype(np.uint8)

    encode_mp4(frames(), out_path)


def make_botanical_studio_png(out_path: str) -> None:
    img = Image.new("RGB", (W, H), (28, 36, 52))
    draw = ImageDraw.Draw(img)

    for y in range(H):
        t = y / H
        draw.line([(0, y), (W, y)], fill=(int(240 - 110 * t), int(215 - 95 * t), int(185 - 70 * t)))

    # Warm tabletop + dramatic vase & botanical leaves for Sketch, Watercolor, Iridescent, Cross-Process
    draw.rectangle([0, 490, W, H], fill=(120, 82, 58))
    draw.ellipse([470, 290, 810, 580], fill=(42, 130, 148), outline=(22, 65, 78), width=5)
    draw.rectangle([575, 220, 705, 320], fill=(55, 150, 168), outline=(22, 65, 78), width=4)

    # Stylized leaves & blossoms
    leaves = [
        [(620, 225), (440, 110), (520, 210)],
        [(650, 225), (840, 115), (760, 215)],
        [(640, 220), (640, 65), (690, 150)],
    ]
    for poly in leaves:
        draw.polygon(poly, fill=(58, 152, 72), outline=(28, 82, 38))
    for bx, by, col in [(495, 145, (235, 75, 95)), (780, 155, (250, 195, 55)), (640, 105, (245, 120, 65))]:
        draw.ellipse([bx - 36, by - 36, bx + 36, by + 36], fill=col, outline=(255, 245, 220), width=3)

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
    cyber_path = os.path.join(media_dir, "cyber_drive.mp4")
    bot_path = os.path.join(media_dir, "botanical_studio.png")

    assets = [
        {
            "id": 1, "kind": "Video", "name": "cyber_drive.mp4",
            "source": media_source(cyber_path, target_dir),
            "video": {"filePath": cyber_path, "fileName": "cyber_drive.mp4", "fileSizeBytes": os.path.getsize(cyber_path), "width": W, "height": H, "frameRate": FPS, "durationSeconds": 6.0},
            "inPool": True,
        },
        {
            "id": 2, "kind": "Image", "name": "botanical_studio.png",
            "source": media_source(bot_path, target_dir),
            "image": {"filePath": bot_path, "fileName": "botanical_studio.png", "fileSizeBytes": os.path.getsize(bot_path), "width": W, "height": H},
            "inPool": True,
        },
    ]

    sections = [
        ("01 - Pencil / Graphite Sketch",  "Image", 2, [fx("sketch", param("edgestrength", 110), param("hatchdensity", 70), param("colormix", 20))]),
        ("02 - 3D Anaglyph Stereoscopic",  "Video", 1, [fx("anaglyph", param("mode", 0), param("separation", 2.0), param("desaturate", 30))]),
        ("03 - Neon Wireframe Relief",     "Video", 1, [fx("wireframe", param("linecount", 44), param("height", 65), param("glow", 100))]),
        ("04 - Iridescent Oil Slick",      "Image", 2, [fx("iridescent", param("intensity", 80), param("frequency", 2.6), param("metallic", 55))]),
        ("05 - 3D Hyper-Tunnel",           "Video", 1, [fx("tunnel", param("speed", 75), param("twist", 50), param("repeat", 2))]),
        ("06 - Cross-Process Film",        "Image", 2, [fx("crossprocess", param("intensity", 90), param("contrast", 130), param("cyanshadows", 70))]),
        ("07 - Silent Film Projector",     "Video", 1, [fx("oldprojector", param("scratches", 75), param("dust", 55), param("sepia", 80))]),
        ("08 - Prism Clone Filter",        "Video", 1, [fx("prismclone", param("clones", 4), param("spread", 14), param("spinspeed", 35))]),
        ("09 - Arcade Phosphor Mask",      "Video", 1, [fx("phosphor", param("cellscale", 5.0), param("maskstrength", 85), param("bloomboost", 150))]),
        ("10 - Wet Watercolor",            "Image", 2, [fx("watercolor", param("bleed", 65), param("edgedarken", 80), param("papergrain", 45))]),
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
        "writtenBy": "SparkyEdit Batch 3 Showcase Generator",
        "savedAtUtc": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.0000000Z"),
        "project": {"name": "EffectsShowcaseBatch3", "activeTimelineId": 1},
        "assets": assets,
        "timelines": [{
            "id": 1,
            "name": "Batch 3 Effects Showcase",
            "frameRate": "Fps30",
            "width": W, "height": H, "sampleRate": 48000, "playheadPosition": 0,
            "tracks": [
                {"index": 0, "isEnabled": True, "clips": track0_clips, "transitions": []},
                {"index": 1, "isEnabled": True, "clips": track1_clips, "transitions": []},
            ],
            "markers": markers,
        }],
    }

    out_proj = os.path.join(target_dir, "EffectsShowcaseBatch3.sparky")
    with open(out_proj, "w", encoding="utf-8") as f:
        json.dump(project_data, f, indent=2)
    return out_proj


def main() -> int:
    here_media = os.path.join(HERE, "media")
    os.makedirs(here_media, exist_ok=True)
    print("Generating Batch 3 showcase media...")
    make_cyber_drive_mp4(os.path.join(here_media, "cyber_drive.mp4"))
    make_botanical_studio_png(os.path.join(here_media, "botanical_studio.png"))

    p1 = build_project(HERE)
    print(f"Wrote {p1}")

    doc_media = os.path.join(DOC_DIR, "media")
    os.makedirs(doc_media, exist_ok=True)
    for fn in ("cyber_drive.mp4", "botanical_studio.png"):
        shutil.copy2(os.path.join(here_media, fn), os.path.join(doc_media, fn))
    p2 = build_project(DOC_DIR)
    print(f"Wrote {p2}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
