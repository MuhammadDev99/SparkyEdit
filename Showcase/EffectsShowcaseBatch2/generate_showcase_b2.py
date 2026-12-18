#!/usr/bin/env python3
"""
Generates media assets and EffectsShowcaseBatch2.sparky directly in
/home/muhammad/Documents/SparkyEdit/EffectsShowcaseBatch2/ (and copies to Showcase/EffectsShowcaseBatch2/).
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
DOC_DIR = "/home/muhammad/Documents/SparkyEdit/EffectsShowcaseBatch2"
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


def make_sparkle_motion_mp4(out_path: str, n_frames: int = 180) -> None:
    yy, xx = np.mgrid[0:H, 0:W].astype(np.float32)
    nx = (xx - W * 0.5) / H
    ny = (yy - H * 0.5) / H

    bg = np.zeros((H, W, 3), dtype=np.float32)
    bg[:, :, 0] = 0.03 + 0.04 * (1.0 - yy / H)
    bg[:, :, 1] = 0.04 + 0.06 * (1.0 - yy / H)
    bg[:, :, 2] = 0.09 + 0.12 * (1.0 - yy / H)

    # Pinpoint city/stage lights for Starburst & Black Pro-Mist
    rng = np.random.default_rng(77)
    for _ in range(36):
        lx = rng.uniform(-0.8, 0.8)
        ly = rng.uniform(-0.42, 0.42)
        col = rng.choice([[1.0, 0.95, 0.85], [0.4, 0.9, 1.0], [1.0, 0.45, 0.75]])
        d2 = (nx - lx) ** 2 + (ny - ly) ** 2
        pt = np.exp(-d2 / (2 * 0.0045 ** 2)) * 1.4
        for c in range(3):
            bg[:, :, c] += pt * col[c]

    def frames():
        for f in range(n_frames):
            t = f / FPS
            img = bg.copy()
            # Moving geometric silhouette/orb for Motion-Diff Neon Trails & Hologram & Thermal
            cx = 0.42 * math.sin(t * 2.0)
            cy = 0.15 * math.cos(t * 1.5)
            r = np.sqrt((nx - cx) ** 2 + (ny - cy) ** 2)
            body = np.exp(-((r - 0.14) ** 2) / (2 * 0.025 ** 2))
            core = (r < 0.09).astype(np.float32)
            img[:, :, 0] += body * 0.95 + core * 0.65
            img[:, :, 1] += body * 0.55 + core * 0.25
            img[:, :, 2] += body * 0.25 + core * 0.15
            yield (np.clip(img, 0.0, 1.0) * 255.0).astype(np.uint8)

    encode_mp4(frames(), out_path)


def make_art_scene_png(out_path: str) -> None:
    img = Image.new("RGB", (W, H), (22, 28, 48))
    draw = ImageDraw.Draw(img)

    # Rich gradient backdrop
    for y in range(H):
        t = y / H
        draw.line([(0, y), (W, y)], fill=(int(24 + 140 * t), int(38 + 80 * (1 - t)), int(90 + 110 * (1 - t))))

    # Geometric rings & architectural shapes (great for Droste, Stained Glass, Retro 1-Bit, Loupe, Depth Rim)
    draw.ellipse([W // 2 - 250, H // 2 - 250, W // 2 + 250, H // 2 + 250], fill=(235, 110, 65), outline=(255, 220, 140), width=8)
    draw.ellipse([W // 2 - 170, H // 2 - 170, W // 2 + 170, H // 2 + 170], fill=(45, 175, 195), outline=(255, 255, 255), width=6)
    draw.polygon([(W // 2, 170), (W // 2 + 140, 490), (W // 2 - 140, 490)], fill=(250, 210, 80), outline=(40, 25, 60))

    # Crisp fine grid/details on left & right to show Loupe magnification clearly
    for i in range(6):
        x0 = 100 + i * 32
        draw.rectangle([x0, 240, x0 + 18, 480], fill=(240, 245, 255))
        draw.ellipse([960 + i * 32, 260, 982 + i * 32, 282], fill=(255, 190, 90))
        draw.ellipse([960 + i * 32, 320, 982 + i * 32, 342], fill=(110, 235, 255))

    img.save(out_path)


def make_loupe_circle_png(out_path: str) -> None:
    img = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    draw = ImageDraw.Draw(img)
    r = 210
    draw.ellipse([W // 2 - r, H // 2 - r, W // 2 + r, H // 2 + r], fill=(255, 255, 255, 255))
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

    sparkle_path = os.path.join(media_dir, "sparkle_motion.mp4")
    art_path = os.path.join(media_dir, "art_scene.png")
    loupe_path = os.path.join(media_dir, "loupe_circle.png")

    assets = [
        {
            "id": 1, "kind": "Video", "name": "sparkle_motion.mp4",
            "source": media_source(sparkle_path, target_dir),
            "video": {"filePath": sparkle_path, "fileName": "sparkle_motion.mp4", "fileSizeBytes": os.path.getsize(sparkle_path), "width": W, "height": H, "frameRate": FPS, "durationSeconds": 6.0},
            "inPool": True,
        },
        {
            "id": 2, "kind": "Image", "name": "art_scene.png",
            "source": media_source(art_path, target_dir),
            "image": {"filePath": art_path, "fileName": "art_scene.png", "fileSizeBytes": os.path.getsize(art_path), "width": W, "height": H},
            "inPool": True,
        },
        {
            "id": 3, "kind": "Image", "name": "loupe_circle.png",
            "source": media_source(loupe_path, target_dir),
            "image": {"filePath": loupe_path, "fileName": "loupe_circle.png", "fileSizeBytes": os.path.getsize(loupe_path), "width": W, "height": H},
            "inPool": True,
        },
    ]

    sections = [
        ("01 - Optical Starburst",        "Video", 1, [fx("starburst", param("points", 1), param("threshold", 65), param("length", 80), param("intensity", 125))]),
        ("02 - Black Pro-Mist",           "Video", 1, [fx("dreammist", param("strength", 70), param("highlightbloom", 95), param("shadowlift", 25))]),
        ("03 - Depth Rim Light (Gen Depth)", "Image", 2, [fx("depthrim", param("intensity", 140), param("width", 50))]),
        ("04 - Magnifying Glass Loupe",   "Image", 2, []),
        ("05 - Motion-Diff Neon Trails",  "Video", 1, [fx("motionoutline", param("sensitivity", 60), param("glow", 140), param("background", 20))]),
        ("06 - Droste Infinite Spiral",   "Image", 2, [fx("droste", param("innerscale", 45), param("branches", 1), param("twist", 100), param("zoomspeed", 45))]),
        ("07 - Stained Glass Mosaic",     "Image", 2, [fx("stainedglass", param("cellsize", 28), param("borderwidth", 16), param("bevel", 55))]),
        ("08 - Sci-Fi Hologram",          "Video", 1, [fx("hologram", param("scanlines", 75), param("edgeglow", 110), param("glitch", 35))]),
        ("09 - Retro 1-Bit / Bayer",      "Image", 2, [fx("retrobit", param("palette", 1), param("pixelsize", 4), param("dither", 90))]),
        ("10 - Thermal / FLIR Vision",    "Video", 1, [fx("thermal", param("palette", 0), param("contrast", 130))]),
    ]

    track0_clips, track1_clips, track2_clips, markers = [], [], [], []
    next_clip_id = 1
    next_asset_id = 4
    dur = 90

    for idx, (label, clip_type, asset_id, effects_list) in enumerate(sections):
        start = idx * dur
        markers.append({"frame": start, "name": label, "color": "Cyan"})
        track0_clips.append({
            "id": next_clip_id, "type": clip_type, "assetId": asset_id,
            "start": start, "duration": dur, "sourceIn": 0,
            "effects": effects_list if effects_list else None,
        })
        next_clip_id += 1

        if idx == 3:  # Loupe lens on Track 1 over art_scene.png
            track1_clips.append({
                "id": next_clip_id, "type": "Image", "assetId": 3,
                "start": start, "duration": dur, "sourceIn": 0,
                "effects": [fx("loupe", param("magnification", 2.1), param("curvature", 60), param("chroma", 40))],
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
        track2_clips.append({
            "id": next_clip_id, "type": "Text", "assetId": title_id,
            "start": start, "duration": dur, "sourceIn": 0,
            "effects": [transform_pos(0.0, 40.0, 0.0)],
        })
        next_clip_id += 1

    project_data = {
        "format": "sparky",
        "formatVersion": 12,
        "writtenBy": "SparkyEdit Batch 2 Showcase Generator",
        "savedAtUtc": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.0000000Z"),
        "project": {"name": "EffectsShowcaseBatch2", "activeTimelineId": 1},
        "assets": assets,
        "timelines": [{
            "id": 1,
            "name": "Batch 2 Effects Showcase",
            "frameRate": "Fps30",
            "width": W, "height": H, "sampleRate": 48000, "playheadPosition": 0,
            "tracks": [
                {"index": 0, "isEnabled": True, "clips": track0_clips, "transitions": []},
                {"index": 1, "isEnabled": True, "clips": track1_clips, "transitions": []},
                {"index": 2, "isEnabled": True, "clips": track2_clips, "transitions": []},
            ],
            "markers": markers,
        }],
    }

    out_proj = os.path.join(target_dir, "EffectsShowcaseBatch2.sparky")
    with open(out_proj, "w", encoding="utf-8") as f:
        json.dump(project_data, f, indent=2)
    return out_proj


def main() -> int:
    here_media = os.path.join(HERE, "media")
    os.makedirs(here_media, exist_ok=True)
    print("Generating Batch 2 showcase media...")
    make_sparkle_motion_mp4(os.path.join(here_media, "sparkle_motion.mp4"))
    make_art_scene_png(os.path.join(here_media, "art_scene.png"))
    make_loupe_circle_png(os.path.join(here_media, "loupe_circle.png"))

    p1 = build_project(HERE)
    print(f"Wrote {p1}")

    doc_media = os.path.join(DOC_DIR, "media")
    os.makedirs(doc_media, exist_ok=True)
    for fn in ("sparkle_motion.mp4", "art_scene.png", "loupe_circle.png"):
        shutil.copy2(os.path.join(here_media, fn), os.path.join(doc_media, fn))
    p2 = build_project(DOC_DIR)
    print(f"Wrote {p2}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
