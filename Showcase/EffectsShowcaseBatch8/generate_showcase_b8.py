#!/usr/bin/env python3
"""
Generates media assets and EffectsShowcaseBatch8.sparky directly in
/home/muhammad/Documents/SparkyEdit/EffectsShowcaseBatch8/ (and Showcase/EffectsShowcaseBatch8/).
All 10 Batch-8 jaw-dropper effects work immediately out of the box.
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
DOC_DIR = "/home/muhammad/Documents/SparkyEdit/EffectsShowcaseBatch8"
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


def make_epic_cinema_mp4(out_path: str, n_frames: int = 180) -> None:
    yy, xx = np.mgrid[0:H, 0:W].astype(np.float32)
    nx = (xx - W * 0.5) / H
    ny = (yy - H * 0.5) / H

    sky = np.zeros((H, W, 3), dtype=np.float32)
    sky[:, :, 0] = 0.03 + 0.06 * (1.0 - yy / H)
    sky[:, :, 1] = 0.05 + 0.09 * (1.0 - yy / H)
    sky[:, :, 2] = 0.12 + 0.22 * (1.0 - yy / H)

    # Cyber skyline towers + neon windows
    rng = np.random.default_rng(8080)
    x = 0
    while x < W:
        bw = int(rng.integers(60, 140))
        bh = int(rng.integers(200, 440))
        sky[H - bh :, x : min(W, x + bw), :] *= 0.25
        for wy in range(H - bh + 20, H - 180, 26):
            for wx in range(x + 12, min(W, x + bw) - 14, 22):
                if rng.random() < 0.42:
                    c = rng.choice([[0.15, 0.95, 1.0], [1.0, 0.25, 0.72], [1.0, 0.75, 0.30]])
                    sky[wy : wy + 12, wx : wx + 10, 0] = c[0]
                    sky[wy : wy + 12, wx : wx + 10, 1] = c[1]
                    sky[wy : wy + 12, wx : wx + 10, 2] = c[2]
        x += bw - 4

    def frames():
        for f in range(n_frames):
            t = f / FPS
            img = sky.copy()
            # Glowing central energy core + orbiting ring
            cx = 0.28 * math.sin(t * 1.5)
            cy = -0.06 + 0.10 * math.cos(t * 2.1)
            r = np.sqrt((nx - cx) ** 2 + (ny - cy) ** 2)
            core = np.exp(-(r ** 2) / (2 * 0.065 ** 2))
            ring = np.exp(-((r - 0.19) ** 2) / (2 * 0.018 ** 2))
            img[:, :, 0] += core * 1.15 + ring * 0.35
            img[:, :, 1] += core * 0.75 + ring * 0.95
            img[:, :, 2] += core * 0.35 + ring * 1.15
            yield (np.clip(img, 0.0, 1.0) * 255.0).astype(np.uint8)

    encode_mp4(frames(), out_path)


def make_hero_crest_png(out_path: str) -> None:
    img = Image.new("RGB", (W, H), (22, 28, 48))
    draw = ImageDraw.Draw(img)
    for y in range(H):
        t = y / H
        draw.line([(0, y), (W, y)], fill=(int(245 - 155 * t), int(95 + 105 * (1 - t)), int(185 - 85 * t)))

    draw.ellipse([W // 2 - 220, H // 2 - 220, W // 2 + 220, H // 2 + 220], fill=(235, 65, 85), outline=(15, 18, 28), width=10)
    draw.ellipse([W // 2 - 145, H // 2 - 145, W // 2 + 145, H // 2 + 145], fill=(45, 195, 220), outline=(255, 255, 255), width=7)
    draw.polygon([(W // 2, 175), (W // 2 + 125, 465), (W // 2 - 125, 465)], fill=(255, 215, 65), outline=(15, 18, 28))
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
    epi_path = os.path.join(media_dir, "epic_cinema.mp4")
    her_path = os.path.join(media_dir, "hero_crest.png")

    assets = [
        {
            "id": 1, "kind": "Video", "name": "epic_cinema.mp4",
            "source": media_source(epi_path, target_dir),
            "video": {"filePath": epi_path, "fileName": "epic_cinema.mp4", "fileSizeBytes": os.path.getsize(epi_path), "width": W, "height": H, "frameRate": FPS, "durationSeconds": 6.0},
            "inPool": True,
        },
        {
            "id": 2, "kind": "Image", "name": "hero_crest.png",
            "source": media_source(her_path, target_dir),
            "image": {"filePath": her_path, "fileName": "hero_crest.png", "fileSizeBytes": os.path.getsize(her_path), "width": W, "height": H},
            "inPool": True,
        },
    ]

    sections = [
        ("01 - Dimensional Sling Portal",  "Video", 1, [fx("slingportal", param("radius", 30), param("intensity", 145), param("spinspeed", 140))]),
        ("02 - Matrix Digital Rain",       "Video", 1, [fx("matrixrain", param("columns", 52), param("speed", 115), param("glow", 110))]),
        ("03 - Bioluminescent Glow",       "Video", 1, [fx("biolum", param("intensity", 130), param("twilight", 65), param("spores", 80))]),
        ("04 - Hyper-Speed Warp Drive",    "Video", 1, [fx("warpdrive", param("warpamount", 85), param("starstreaks", 115), param("speed", 140))]),
        ("05 - Molten Magma Veins",        "Video", 1, [fx("magma", param("veinscale", 7.0), param("heat", 130), param("glow", 110))]),
        ("06 - Crystalline Ice Freeze",    "Image", 2, [fx("icefreeze", param("freeze", 70), param("crystalscale", 10.0), param("sparkle", 100))]),
        ("07 - Tesla Electro-Arcs",        "Video", 1, [fx("teslaarcs", param("bolts", 5), param("intensity", 145), param("speed", 140))]),
        ("08 - Spider-Verse Pop Print",    "Image", 2, [fx("spiderverse", param("dotscale", 55), param("hatchstrength", 70), param("cmyksplit", 55))]),
        ("09 - Cyberpunk Wet Street",      "Video", 1, [fx("cyberrain", param("horizon", 62), param("reflectstrength", 90), param("rainstreaks", 80))]),
        ("10 - Prismatic Supernova Rays",  "Video", 1, [fx("supernova", param("threshold", 50), param("raylength", 90), param("intensity", 140), param("rainbow", 85))]),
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
        "writtenBy": "SparkyEdit Batch 8 Jaw-Dropper Showcase Generator",
        "savedAtUtc": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.0000000Z"),
        "project": {"name": "EffectsShowcaseBatch8", "activeTimelineId": 1},
        "assets": assets,
        "timelines": [{
            "id": 1,
            "name": "Batch 8 Jaw-Dropper Showcase",
            "frameRate": "Fps30",
            "width": W, "height": H, "sampleRate": 48000, "playheadPosition": 0,
            "tracks": [
                {"index": 0, "isEnabled": True, "clips": track0_clips, "transitions": []},
                {"index": 1, "isEnabled": True, "clips": track1_clips, "transitions": []},
            ],
            "markers": markers,
        }],
    }

    out_proj = os.path.join(target_dir, "EffectsShowcaseBatch8.sparky")
    with open(out_proj, "w", encoding="utf-8") as f:
        json.dump(project_data, f, indent=2)
    return out_proj


def main() -> int:
    here_media = os.path.join(HERE, "media")
    os.makedirs(here_media, exist_ok=True)
    print("Generating Batch 8 showcase media...")
    make_epic_cinema_mp4(os.path.join(here_media, "epic_cinema.mp4"))
    make_hero_crest_png(os.path.join(here_media, "hero_crest.png"))

    p1 = build_project(HERE)
    print(f"Wrote {p1}")

    doc_media = os.path.join(DOC_DIR, "media")
    os.makedirs(doc_media, exist_ok=True)
    for fn in ("epic_cinema.mp4", "hero_crest.png"):
        shutil.copy2(os.path.join(here_media, fn), os.path.join(doc_media, fn))
    p2 = build_project(DOC_DIR)
    print(f"Wrote {p2}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
