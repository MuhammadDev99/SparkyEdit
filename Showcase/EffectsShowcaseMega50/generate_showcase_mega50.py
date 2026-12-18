#!/usr/bin/env python3
"""
Generates media assets and EffectsShowcaseMega50.sparky directly in
/home/muhammad/Documents/SparkyEdit/EffectsShowcaseMega50/ (and Showcase/EffectsShowcaseMega50/).
Showcases all 50 effects of the Mega-Batch (Suites A-E).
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
DOC_DIR = "/home/muhammad/Documents/SparkyEdit/EffectsShowcaseMega50"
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


def make_mega50_reel_mp4(out_path: str, n_frames: int = 180) -> None:
    yy, xx = np.mgrid[0:H, 0:W].astype(np.float32)
    nx = (xx - W * 0.5) / H
    ny = (yy - H * 0.5) / H

    # Sky, green foliage meadow, warm architectural tower, and specular points
    bg = np.zeros((H, W, 3), dtype=np.float32)
    sky = (ny < 0.05).astype(np.float32)
    bg[:, :, 0] = sky * (0.20 + 0.35 * (ny + 0.5)) + (1.0 - sky) * 0.16
    bg[:, :, 1] = sky * (0.48 + 0.25 * (ny + 0.5)) + (1.0 - sky) * 0.54
    bg[:, :, 2] = sky * (0.88 + 0.08 * (ny + 0.5)) + (1.0 - sky) * 0.20

    tower = (np.abs(nx) < 0.14) & (ny > -0.28) & (ny < 0.36)
    bg[tower, 0] = 0.90
    bg[tower, 1] = 0.76
    bg[tower, 2] = 0.62

    def frames():
        for f in range(n_frames):
            t = f / FPS
            img = bg.copy()
            cx = 0.44 * math.sin(t * 2.0)
            cy = -0.06 + 0.16 * math.cos(t * 2.4)
            r = np.sqrt((nx - cx) ** 2 + (ny - cy) ** 2)
            ring = np.exp(-((r - 0.15) ** 2) / (2 * 0.022 ** 2))
            core = (r < 0.08).astype(np.float32)
            img[:, :, 0] += ring * 1.0 + core * 0.95
            img[:, :, 1] += ring * 0.35 + core * 0.85
            img[:, :, 2] += ring * 0.75 + core * 0.75
            yield (np.clip(img, 0.0, 1.0) * 255.0).astype(np.uint8)

    encode_mp4(frames(), out_path)


def fx(fx_id: str) -> dict:
    return {"id": f"fx.{fx_id}", "instance": 0, "enabled": True, "params": []}


def transform_pos(x: float, y: float, z: float = 0.0) -> dict:
    return {"id": "transform", "instance": 0, "enabled": True, "params": [{"key": "position", "value": [x, y, z]}]}


def media_source(abs_path: str, base_dir: str) -> dict:
    rel = os.path.relpath(abs_path, base_dir).replace("\\", "/")
    return {"absolutePath": abs_path, "relativePath": rel, "sizeBytes": os.path.getsize(abs_path)}


ITEMS = [
    ("01 - Split Diopter Lens",        "diopter"),
    ("02 - Anamorphic Oval Bokeh",     "anamorphicblur"),
    ("03 - Velvet Glamour Soften",     "velvetglow"),
    ("04 - Sunlit Pool Caustics",      "causticlight"),
    ("05 - Stage Spotlight Cone",      "spotlight"),
    ("06 - Bi-Color Studio Gels",      "neonwash"),
    ("07 - Radial Edge Softener",      "vignetteblur"),
    ("08 - Diagonal Prism Streak",     "flarestreak"),
    ("09 - Volumetric Moonbeams",      "moonbeams"),
    ("10 - Warm Candle Flicker",       "candlelight"),
    ("11 - 3-Strip Technicolor",       "technicolor"),
    ("12 - Kodachrome 64 Slide",       "kodachrome"),
    ("13 - Pastel Film Portrait",      "portra"),
    ("14 - Tungsten Night Film",       "cinestill"),
    ("15 - Blockbuster Teal & Orange", "tealorange"),
    ("16 - Noir & Gold Duotone",       "noirgold"),
    ("17 - Lomo Toy Camera",           "lomography"),
    ("18 - Matte Indie Film",          "fadedmatte"),
    ("19 - Infrared Wood Effect B&W",  "infraredbw"),
    ("20 - Neon Cyber Grade",          "cybergrade"),
    ("21 - Soft Pastel Drawing",       "pastelchalk"),
    ("22 - Byzantine Tile Mosaic",     "mosaicglass"),
    ("23 - CAD Technical Blueprint",   "blueprintgrid"),
    ("24 - Pen & Ink Stippling",       "stippleink"),
    ("25 - Warhol Pop Silkscreen",     "silkscreen"),
    ("26 - Stamped Wax Relief",        "embossgold"),
    ("27 - Woven Tapestry",            "fabricweave"),
    ("28 - Sumi-e Ink Wash",           "stainedink"),
    ("29 - Etched Scratchboard",       "scratchboard"),
    ("30 - Fluorescent Blacklight",    "thermalink"),
    ("31 - Tiny Planet Projection",    "tinyplanet"),
    ("32 - Disco Mirror Ball",         "mirrorball"),
    ("33 - Concentric Water Ripples",  "ripplepond"),
    ("34 - Elastic Slit Stretch",      "slitstretch"),
    ("35 - Multi-Lens Video Wall",     "barrelsplit"),
    ("36 - Double Vortex Pinch",       "twirlvortex"),
    ("37 - Triangular Zig-Zag Warp",   "zigzagwave"),
    ("38 - 3D Cylinder Roll",          "cylinderscroll"),
    ("39 - Wavy Shower Glass",         "glassripple"),
    ("40 - Hyperbolic Lens Pinch",     "lenspinch"),
    ("41 - Pocket Camera Dither",      "gameboycam"),
    ("42 - Betamax Tape Tracking",     "tapejitter"),
    ("43 - Biometric Scan Beam",       "scifiscanner"),
    ("44 - Binary Code Cascade",       "digitalrain"),
    ("45 - Hex Energy Forcefield",     "holoshield"),
    ("46 - Club Strobe & Invert",      "strobeflash"),
    ("47 - Negative Motion Ghost",     "timeghost"),
    ("48 - Slow-Shutter Cinema Drag",  "frametrail"),
    ("49 - Motion Velocity Heatmap",   "motionheat"),
    ("50 - 35mm Filmstrip Sprockets",  "filmstrip"),
]


def build_project(target_dir: str) -> str:
    media_dir = os.path.join(target_dir, "media")
    os.makedirs(media_dir, exist_ok=True)
    reel_path = os.path.join(media_dir, "mega50_reel.mp4")

    assets = [
        {
            "id": 1, "kind": "Video", "name": "mega50_reel.mp4",
            "source": media_source(reel_path, target_dir),
            "video": {"filePath": reel_path, "fileName": "mega50_reel.mp4", "fileSizeBytes": os.path.getsize(reel_path), "width": W, "height": H, "frameRate": FPS, "durationSeconds": 6.0},
            "inPool": True,
        },
    ]

    track0_clips, track1_clips, markers = [], [], []
    next_clip_id = 1
    next_asset_id = 2
    dur = 60  # 2 seconds per effect @ 30fps

    for idx, (label, fid) in enumerate(ITEMS):
        start = idx * dur
        markers.append({"frame": start, "name": label, "color": "Cyan"})
        track0_clips.append({
            "id": next_clip_id, "type": "Video", "assetId": 1,
            "start": start, "duration": dur, "sourceIn": 0, "effects": [fx(fid)],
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
        "writtenBy": "SparkyEdit Mega-50 Showcase Generator",
        "savedAtUtc": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.0000000Z"),
        "project": {"name": "EffectsShowcaseMega50", "activeTimelineId": 1},
        "assets": assets,
        "timelines": [{
            "id": 1,
            "name": "Mega-50 Effects Showcase",
            "frameRate": "Fps30",
            "width": W, "height": H, "sampleRate": 48000, "playheadPosition": 0,
            "tracks": [
                {"index": 0, "isEnabled": True, "clips": track0_clips, "transitions": []},
                {"index": 1, "isEnabled": True, "clips": track1_clips, "transitions": []},
            ],
            "markers": markers,
        }],
    }

    out_proj = os.path.join(target_dir, "EffectsShowcaseMega50.sparky")
    with open(out_proj, "w", encoding="utf-8") as f:
        json.dump(project_data, f, indent=2)
    return out_proj


def main() -> int:
    here_media = os.path.join(HERE, "media")
    os.makedirs(here_media, exist_ok=True)
    print("Generating Mega-50 showcase media...")
    make_mega50_reel_mp4(os.path.join(here_media, "mega50_reel.mp4"))

    p1 = build_project(HERE)
    print(f"Wrote {p1}")

    doc_media = os.path.join(DOC_DIR, "media")
    os.makedirs(doc_media, exist_ok=True)
    shutil.copy2(os.path.join(here_media, "mega50_reel.mp4"), os.path.join(doc_media, "mega50_reel.mp4"))
    p2 = build_project(DOC_DIR)
    print(f"Wrote {p2}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
