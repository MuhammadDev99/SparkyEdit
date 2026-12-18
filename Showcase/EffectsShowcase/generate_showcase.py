#!/usr/bin/env python3
"""
Generates media assets and EffectsShowcase.sparky demonstrating all 10 new SparkyEdit effects:
  01. Film Halation (halation)
  02. Depth Z-Slice (depthslice)
  03. Depth LiDAR Scan (depthscan)
  04. Fluted & Prism Glass (flutedglass)
  05. Long-Exposure Light Trails (lighttrails)
  06. Temporal Video Denoise (temporaldenoise)
  07. Anisotropic Kuwahara (kuwahara)
  08. Rain on Lens (rainlens)
  09. Risograph Print (risograph)
  10. Kodak Aerochrome Infrared (aerochrome)
"""

import json
import math
import os
import subprocess
import sys
from datetime import datetime, timezone

import numpy as np
from PIL import Image, ImageDraw, ImageFilter

HERE = os.path.dirname(os.path.abspath(__file__))
MEDIA_DIR = os.path.join(HERE, "media")
W, H = 1280, 720
FPS = 30


def ensure_dirs() -> None:
    os.makedirs(MEDIA_DIR, exist_ok=True)


def encode_mp4(frames_iter, out_path: str, fps: int = FPS) -> None:
    cmd = [
        "ffmpeg",
        "-y",
        "-f", "rawvideo",
        "-vcodec", "rawvideo",
        "-s", f"{W}x{H}",
        "-pix_fmt", "rgb24",
        "-r", str(fps),
        "-i", "-",
        "-an",
        "-c:v", "libx264",
        "-pix_fmt", "yuv420p",
        "-crf", "16",
        "-preset", "fast",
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


def make_neon_motion_mp4(out_path: str, n_frames: int = 180) -> None:
    yy, xx = np.mgrid[0:H, 0:W].astype(np.float32)
    nx = xx / W
    ny = yy / H

    # Static dark cityscape silhouette
    sky = np.zeros((H, W, 3), dtype=np.float32)
    sky[:, :, 0] = 0.02 + 0.04 * (1.0 - ny)
    sky[:, :, 1] = 0.03 + 0.05 * (1.0 - ny)
    sky[:, :, 2] = 0.07 + 0.12 * (1.0 - ny)

    buildings = np.zeros((H, W), dtype=np.float32)
    rng = np.random.default_rng(42)
    x = 0
    while x < W:
        bw = int(rng.integers(55, 130))
        bh = int(rng.integers(180, 420))
        buildings[H - bh :, x : min(W, x + bw)] = 1.0
        # Lit windows
        for wy in range(H - bh + 20, H - 30, 26):
            for wx in range(x + 12, min(W, x + bw) - 14, 22):
                if rng.random() < 0.38:
                    sky[wy : wy + 12, wx : wx + 10, 0] = 0.95
                    sky[wy : wy + 12, wx : wx + 10, 1] = 0.78
                    sky[wy : wy + 12, wx : wx + 10, 2] = 0.45
        x += bw - 4

    sky[buildings > 0.5] *= 0.25
    # Bright neon horizon bar
    bar = np.exp(-((ny - 0.68) ** 2) / (2 * 0.004 ** 2))
    sky[:, :, 0] += bar * 0.85
    sky[:, :, 1] += bar * 0.25
    sky[:, :, 2] += bar * 0.65

    def frames():
        for f in range(n_frames):
            t = f / FPS
            img = sky.copy()
            # 3 orbiting bright neon light orbs (great for Halation + Light Trails)
            orbs = [
                (0.5 + 0.34 * math.cos(t * 2.1), 0.42 + 0.22 * math.sin(t * 3.1), (1.0, 0.95, 0.85), 0.018),
                (0.5 + 0.30 * math.sin(t * 1.7 + 1.2), 0.48 + 0.20 * math.cos(t * 2.4), (0.2, 0.95, 1.0), 0.016),
                (0.5 + 0.38 * math.cos(t * 1.3 + 2.5), 0.35 + 0.18 * math.sin(t * 2.8 + 0.7), (1.0, 0.25, 0.65), 0.015),
            ]
            for ox, oy, col, rad in orbs:
                d2 = ((nx - ox) * (W / H)) ** 2 + (ny - oy) ** 2
                core = np.exp(-d2 / (2 * (rad * 0.45) ** 2))
                halo = np.exp(-d2 / (2 * (rad * 1.6) ** 2)) * 0.45
                for c in range(3):
                    img[:, :, c] += (core + halo) * col[c] * 1.25

            yield (np.clip(img, 0.0, 1.0) * 255.0).astype(np.uint8)

    encode_mp4(frames(), out_path)


def make_grainy_motion_mp4(out_path: str, n_frames: int = 180) -> None:
    yy, xx = np.mgrid[0:H, 0:W].astype(np.float32)
    nx = (xx - W * 0.5) / H
    ny = (yy - H * 0.5) / H

    # Static architectural studio background
    bg = np.zeros((H, W, 3), dtype=np.float32)
    bg[:, :, 0] = 0.16 + 0.12 * (1.0 - (yy / H))
    bg[:, :, 1] = 0.18 + 0.14 * (1.0 - (yy / H))
    bg[:, :, 2] = 0.24 + 0.16 * (1.0 - (yy / H))

    # Crisp static grid/stripes to show detail preservation
    stripe = ((np.abs(nx * 10.0 - np.round(nx * 10.0)) < 0.03) | (np.abs(ny * 10.0 - np.round(ny * 10.0)) < 0.03)).astype(np.float32)
    for c in range(3):
        bg[:, :, c] += stripe * 0.12

    rng = np.random.default_rng(1234)

    def frames():
        for f in range(n_frames):
            t = f / FPS
            img = bg.copy()
            # Moving bright ring
            cx = 0.35 * math.sin(t * 1.6)
            cy = 0.12 * math.cos(t * 2.2)
            r = np.sqrt((nx - cx) ** 2 + (ny - cy) ** 2)
            ring = np.exp(-((r - 0.18) ** 2) / (2 * 0.022 ** 2))
            img[:, :, 0] += ring * 0.85
            img[:, :, 1] += ring * 0.55
            img[:, :, 2] += ring * 0.20

            # Heavy ISO sensor noise (luminance + chroma)
            noise = rng.normal(0.0, 0.085, (H, W, 3)).astype(np.float32)
            noisy = np.clip(img + noise, 0.0, 1.0)
            yield (noisy * 255.0).astype(np.uint8)

    encode_mp4(frames(), out_path)


def make_landscape_png(out_path: str) -> None:
    img = Image.new("RGB", (W, H), (40, 110, 210))
    draw = ImageDraw.Draw(img)

    # Sky gradient
    for y in range(int(H * 0.6)):
        t = y / (H * 0.6)
        r = int(28 + 90 * t)
        g = int(95 + 100 * t)
        b = int(205 + 40 * t)
        draw.line([(0, y), (W, y)], fill=(r, g, b))

    # Soft clouds
    clouds = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    cd = ImageDraw.Draw(clouds)
    for cx, cy, rx, ry in [(240, 130, 110, 42), (310, 120, 90, 48), (920, 150, 130, 46), (1010, 140, 95, 42)]:
        cd.ellipse([cx - rx, cy - ry, cx + rx, cy + ry], fill=(255, 255, 255, 190))
    clouds = clouds.filter(ImageFilter.GaussianBlur(14))
    img = Image.alpha_composite(img.convert("RGBA"), clouds).convert("RGB")
    draw = ImageDraw.Draw(img)

    # Distant mountains
    draw.polygon([(0, 430), (220, 270), (470, 390), (740, 250), (1040, 380), (1280, 290), (1280, 720), (0, 720)], fill=(45, 95, 85))

    # Lush green rolling hills (great for Aerochrome)
    draw.ellipse([-120, 380, 900, 820], fill=(42, 145, 55))
    draw.ellipse([480, 400, 1420, 840], fill=(35, 128, 48))

    # Sunlit tree canopies
    for tx, ty, tr in [(210, 420, 78), (285, 405, 65), (150, 445, 58), (980, 415, 85), (1070, 440, 68)]:
        draw.rectangle([tx - 12, ty + 20, tx + 12, ty + 145], fill=(92, 62, 42))
        draw.ellipse([tx - tr, ty - tr, tx + tr, ty + tr], fill=(54, 172, 62))
        draw.ellipse([tx - int(tr * 0.65), ty - int(tr * 0.75), tx + int(tr * 0.45), ty + int(tr * 0.35)], fill=(86, 205, 76))

    # Warm foreground architectural pavilion / subject
    draw.rectangle([500, 330, 780, 610], fill=(215, 185, 145), outline=(120, 88, 60), width=4)
    draw.polygon([(475, 330), (640, 215), (805, 330)], fill=(185, 72, 54), outline=(110, 40, 30))
    draw.rectangle([590, 445, 690, 610], fill=(75, 52, 40))
    draw.ellipse([605, 360, 675, 430], fill=(250, 225, 140), outline=(130, 95, 55), width=3)

    img.save(out_path)


def make_glass_pane_png(out_path: str) -> None:
    img = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    draw = ImageDraw.Draw(img)
    pad_x, pad_y = 220, 110
    draw.rounded_rectangle([pad_x, pad_y, W - pad_x, H - pad_y], radius=38, fill=(255, 255, 255, 255))
    img.save(out_path)


def param(key: str, *vals: float) -> dict:
    return {"key": key, "value": list(vals)}


def fx(fx_id: str, *params_list: dict) -> dict:
    return {
        "id": f"fx.{fx_id}",
        "instance": 0,
        "enabled": True,
        "params": list(params_list),
    }


def transform_pos(x: float, y: float, z: float = 0.0) -> dict:
    return {
        "id": "transform",
        "instance": 0,
        "enabled": True,
        "params": [
            {"key": "position", "value": [x, y, z]},
        ],
    }


def media_source(abs_path: str) -> dict:
    rel = os.path.relpath(abs_path, HERE).replace("\\", "/")
    return {
        "absolutePath": abs_path,
        "relativePath": rel,
        "sizeBytes": os.path.getsize(abs_path),
    }


def main() -> int:
    ensure_dirs()

    neon_path = os.path.join(MEDIA_DIR, "neon_motion.mp4")
    grainy_path = os.path.join(MEDIA_DIR, "grainy_motion.mp4")
    land_path = os.path.join(MEDIA_DIR, "landscape_scene.png")
    pane_path = os.path.join(MEDIA_DIR, "glass_pane.png")

    print("Generating showcase media...")
    make_neon_motion_mp4(neon_path)
    make_grainy_motion_mp4(grainy_path)
    make_landscape_png(land_path)
    make_glass_pane_png(pane_path)

    assets = [
        {
            "id": 1,
            "kind": "Video",
            "name": "neon_motion.mp4",
            "source": media_source(neon_path),
            "video": {"filePath": neon_path, "fileName": "neon_motion.mp4", "fileSizeBytes": os.path.getsize(neon_path), "width": W, "height": H, "frameRate": FPS, "durationSeconds": 6.0},
            "inPool": True,
        },
        {
            "id": 2,
            "kind": "Video",
            "name": "grainy_motion.mp4",
            "source": media_source(grainy_path),
            "video": {"filePath": grainy_path, "fileName": "grainy_motion.mp4", "fileSizeBytes": os.path.getsize(grainy_path), "width": W, "height": H, "frameRate": FPS, "durationSeconds": 6.0},
            "inPool": True,
        },
        {
            "id": 3,
            "kind": "Image",
            "name": "landscape_scene.png",
            "source": media_source(land_path),
            "image": {"filePath": land_path, "fileName": "landscape_scene.png", "fileSizeBytes": os.path.getsize(land_path), "width": W, "height": H},
            "inPool": True,
        },
        {
            "id": 4,
            "kind": "Image",
            "name": "glass_pane.png",
            "source": media_source(pane_path),
            "image": {"filePath": pane_path, "fileName": "glass_pane.png", "fileSizeBytes": os.path.getsize(pane_path), "width": W, "height": H},
            "inPool": True,
        },
        {
            "id": 5,
            "kind": "Text",
            "name": "BEHIND SUBJECT",
            "inPool": True,
            "text": {
                "text": "BEHIND SUBJECT",
                "fontFamily": "Segoe UI",
                "fontSize": 110.0,
                "bold": True,
                "align": 1,
                "color": 0xFFFFFFFF,
                "outlineWidth": 4.0,
                "outlineColor": 0xFF000000,
                "shadow": True,
            },
        },
    ]

    sections = [
        ("01 - Film Halation",            "Video", 1, [fx("halation", param("threshold", 55), param("intensity", 125), param("spread", 140))]),
        ("02 - Depth Z-Slice (Gen Depth)", "Image", 3, []),
        ("03 - Depth LiDAR (Gen Depth)",   "Image", 3, [fx("depthscan", param("speed", 45), param("contourlines", 22), param("lineglow", 110))]),
        ("04 - Fluted & Prism Glass",      "Video", 1, []),
        ("05 - Light Trails",              "Video", 1, [fx("lighttrails", param("length", 10), param("threshold", 55), param("decay", 86), param("intensity", 120))]),
        ("06 - Temporal Denoise",          "Video", 2, [fx("temporaldenoise", param("strength", 85), param("motionthreshold", 14), param("frames", 3))]),
        ("07 - Anisotropic Kuwahara",      "Image", 3, [fx("kuwahara", param("radius", 6.0), param("anisotropy", 85), param("inkedges", 30))]),
        ("08 - Rain on Lens",              "Video", 1, [fx("rainlens", param("amount", 75), param("dropsize", 55), param("fog", 40))]),
        ("09 - Risograph Print",           "Image", 3, [fx("risograph", param("misalign", 45), param("grain", 50), param("contrast", 125))]),
        ("10 - Kodak Aerochrome",          "Image", 3, [fx("aerochrome", param("intensity", 95), param("crimsonshift", 60), param("skydepth", 70))]),
    ]

    track0_clips = []
    track1_clips = []
    track2_clips = []
    track3_clips = []
    markers = []

    next_clip_id = 1
    next_asset_id = 6
    dur = 90  # 3 seconds per section @ 30fps

    for idx, (label, clip_type, asset_id, effects_list) in enumerate(sections):
        start = idx * dur
        markers.append({"frame": start, "name": label, "color": "Cyan"})

        track0_clips.append({
            "id": next_clip_id,
            "type": clip_type,
            "assetId": asset_id,
            "start": start,
            "duration": dur,
            "sourceIn": 0,
            "effects": effects_list if effects_list else None,
        })
        next_clip_id += 1

        # Section 02: Text behind subject + Depth Z-Slice foreground on Track 2
        if idx == 1:
            track1_clips.append({
                "id": next_clip_id,
                "type": "Text",
                "assetId": 5,
                "start": start,
                "duration": dur,
                "sourceIn": 0,
                "effects": [transform_pos(0.0, -5.0, 0.0)],
            })
            next_clip_id += 1
            track2_clips.append({
                "id": next_clip_id,
                "type": "Image",
                "assetId": 3,
                "start": start,
                "duration": dur,
                "sourceIn": 0,
                "effects": [fx("depthslice", param("near", 0), param("far", 45), param("feather", 6), param("edgeglow", 30))],
            })
            next_clip_id += 1

        # Section 04: Fluted & Prism Glass pane on Track 1 over neon_motion.mp4
        if idx == 3:
            track1_clips.append({
                "id": next_clip_id,
                "type": "Image",
                "assetId": 4,
                "start": start,
                "duration": dur,
                "sourceIn": 0,
                "effects": [fx("flutedglass", param("style", 0), param("ribcount", 28), param("refraction", 65), param("dispersion", 45))],
            })
            next_clip_id += 1

        # Corner title overlay on Track 3
        title_asset_id = next_asset_id
        next_asset_id += 1
        assets.append({
            "id": title_asset_id,
            "kind": "Text",
            "name": label,
            "inPool": True,
            "text": {
                "text": label,
                "fontFamily": "Segoe UI",
                "fontSize": 36.0,
                "bold": True,
                "align": 1,
                "color": 0xFFFFFFFF,
                "outlineWidth": 3.0,
                "outlineColor": 0xFF000000,
                "shadow": True,
            },
        })
        track3_clips.append({
            "id": next_clip_id,
            "type": "Text",
            "assetId": title_asset_id,
            "start": start,
            "duration": dur,
            "sourceIn": 0,
            "effects": [transform_pos(0.0, 40.0, 0.0)],
        })
        next_clip_id += 1

    project_data = {
        "format": "sparky",
        "formatVersion": 12,
        "writtenBy": "SparkyEdit Showcase Generator",
        "savedAtUtc": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.0000000Z"),
        "project": {
            "name": "EffectsShowcase",
            "activeTimelineId": 1,
        },
        "assets": assets,
        "timelines": [
            {
                "id": 1,
                "name": "10 Effects Showcase",
                "frameRate": "Fps30",
                "width": W,
                "height": H,
                "sampleRate": 48000,
                "playheadPosition": 0,
                "tracks": [
                    {"index": 0, "isEnabled": True, "clips": track0_clips, "transitions": []},
                    {"index": 1, "isEnabled": True, "clips": track1_clips, "transitions": []},
                    {"index": 2, "isEnabled": True, "clips": track2_clips, "transitions": []},
                    {"index": 3, "isEnabled": True, "clips": track3_clips, "transitions": []},
                ],
                "markers": markers,
            }
        ],
    }

    out_proj = os.path.join(HERE, "EffectsShowcase.sparky")
    with open(out_proj, "w", encoding="utf-8") as f:
        json.dump(project_data, f, indent=2)

    print(f"Wrote {out_proj}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
