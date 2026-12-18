#!/usr/bin/env python3
"""Generate the 50-effect Mega-Batch 2 Showcase project (Suites F-J) in both
Showcase/EffectsShowcaseMega50B/ and ~/Documents/SparkyEdit/EffectsShowcaseMega50B/.
"""

import json
import math
import shutil
import subprocess
from datetime import datetime, timezone
from pathlib import Path

from PIL import Image, ImageDraw

REPO_DIR = Path("/home/muhammad/Desktop/SparkyEdit")
OUT_SHOWCASE = REPO_DIR / "Showcase" / "EffectsShowcaseMega50B"
OUT_DOCS = Path.home() / "Documents" / "SparkyEdit" / "EffectsShowcaseMega50B"

WIDTH, HEIGHT = 1280, 720
FPS = 30
CLIP_FRAMES = 60  # 2.0 seconds per effect -> 100s total showcase
REEL_SECONDS = 6

EFFECTS = [
    # Suite F: Atmospheric & Optical Light
    ("goldenhour", "F01 Golden Hour"),
    ("prismedge", "F02 Prism Edge"),
    ("softfocus", "F03 Soft Focus (Multipass)"),
    ("neonhalo", "F04 Neon Halo (Multipass)"),
    ("rainbowspray", "F05 Rainbow Spray"),
    ("fireembers", "F06 Fire Embers"),
    ("snowfall", "F07 Snowfall"),
    ("lasergrid", "F08 Laser Grid"),
    ("starlight", "F09 Starlight Glint"),
    ("sunflare", "F10 Sun Flare"),
    # Suite G: Film & Color Grades
    ("velvia", "G01 Velvia Slide"),
    ("ektar", "G02 Ektar Print"),
    ("ilford", "G03 Ilford Silver"),
    ("ambernoir", "G04 Amber Noir"),
    ("matrixgreen", "G05 Cyber Emerald"),
    ("pastelpop", "G06 Pastel Pop"),
    ("arcticblue", "G07 Arctic Frost"),
    ("desertheat", "G08 Desert Ochre"),
    ("vintage70s", "G09 Vintage 70s"),
    ("duotonepop", "G10 Duotone Pop"),
    # Suite H: Tactile Print, Surface & Craft
    ("linocut", "H01 Linocut Print"),
    ("blueprintink", "H02 Blueprint Ink"),
    ("asciiart", "H03 ASCII Matrix"),
    ("denimweave", "H04 Denim Weave"),
    ("dotmatrix", "H05 Dot Matrix LED"),
    ("beadart", "H06 Bead Mosaic"),
    ("stainedwood", "H07 Woodburn Relief"),
    ("marblecarve", "H08 Marble Relief"),
    ("chalkboard", "H09 Chalkboard Sketch"),
    ("neonposter", "H10 Neon Posterize"),
    # Suite I: Kinetic Lens & Geometric Distortions
    ("hexkaleido", "I01 Hex Kaleidoscope"),
    ("wavegrid", "I02 Wave Mesh"),
    ("fisheyedome", "I03 Fisheye Dome"),
    ("sliceshift", "I04 Slice Shift"),
    ("spiralzoom", "I05 Spiral Vortex"),
    ("pixelshift", "I06 Pixel Sort Drift"),
    ("heatripple", "I07 Heat Mirage"),
    ("radialmirror", "I08 Quad Mirror"),
    ("wobblelens", "I09 Jelly Wobble"),
    ("prismspin", "I10 Prism Spin"),
    # Suite J: Broadcast, Glitch, Time & Framing
    ("palscan", "J01 PAL Broadcast"),
    ("datastream", "J02 Data Stream"),
    ("targetlock", "J03 Target Reticle"),
    ("vhsstatic", "J04 VHS Tracking"),
    ("glitchbars", "J05 Glitch Bars"),
    ("flickerbulb", "J06 Flicker Bulb"),
    ("timeblur", "J07 Temporal Echo Blur"),
    ("framediff", "J08 Motion Glow Diff"),
    ("stutterframe", "J09 Frame Stutter"),
    ("letterboxtilt", "J10 Dutch Letterbox"),
]


def render_reel_mp4(mp4_path: Path) -> None:
    mp4_path.parent.mkdir(parents=True, exist_ok=True)
    frames_dir = mp4_path.parent / "_tmp_frames"
    if frames_dir.exists():
        shutil.rmtree(frames_dir)
    frames_dir.mkdir(parents=True, exist_ok=True)

    total_frames = FPS * REEL_SECONDS
    for f in range(total_frames):
        t = f / float(FPS)
        img = Image.new("RGB", (WIDTH, HEIGHT))
        draw = ImageDraw.Draw(img)

        # Rich gradient background for grading/stylizing/distortions
        for y in range(0, HEIGHT, 4):
            ky = y / float(HEIGHT)
            r = int(28 + 145 * (1.0 - ky) + 35 * math.sin(t * 1.3 + ky * 3.0))
            g = int(32 + 90 * math.sin(ky * math.pi) + 25 * math.cos(t * 1.1))
            b = int(68 + 140 * ky + 30 * math.sin(t * 0.9 + ky * 2.0))
            r = max(0, min(255, r))
            g = max(0, min(255, g))
            b = max(0, min(255, b))
            draw.rectangle([0, y, WIDTH, y + 4], fill=(r, g, b))

        # High-contrast specular orb + motion rings
        cx = int(WIDTH * (0.5 + 0.24 * math.sin(t * 1.6)))
        cy = int(HEIGHT * (0.46 + 0.14 * math.cos(t * 2.1)))
        for rad, col in [
            (150, (255, 190, 90)),
            (95, (255, 240, 210)),
            (46, (255, 255, 255)),
        ]:
            draw.ellipse([cx - rad, cy - rad, cx + rad, cy + rad], fill=col)

        # Crisp geometric bars and fine diagonal grid for edge/distortion tests
        for i in range(-4, 12):
            x0 = int((i * 140 + t * 180) % (WIDTH + 200)) - 100
            draw.polygon(
                [(x0, HEIGHT), (x0 + 48, HEIGHT), (x0 + 188, 220), (x0 + 140, 220)],
                fill=(35, 215, 235) if i % 2 == 0 else (245, 75, 145),
            )

        # Silhouette mountain/horizon bands for contrast
        pts = [(0, HEIGHT)]
        for x in range(0, WIDTH + 40, 40):
            hy = int(HEIGHT * 0.72 + 45 * math.sin(x * 0.008 + t * 0.5) + 22 * math.cos(x * 0.02))
            pts.append((x, hy))
        pts.append((WIDTH, HEIGHT))
        draw.polygon(pts, fill=(18, 22, 34))

        img.save(frames_dir / f"frame_{f:04d}.png")

    cmd = [
        "ffmpeg",
        "-y",
        "-framerate", str(FPS),
        "-i", str(frames_dir / "frame_%04d.png"),
        "-c:v", "libx264",
        "-pix_fmt", "yuv420p",
        "-crf", "18",
        str(mp4_path),
    ]
    subprocess.run(cmd, check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    shutil.rmtree(frames_dir)


def build_project_json(mp4_path: Path) -> dict:
    size_bytes = mp4_path.stat().st_size
    assets = [
        {
            "id": 1,
            "kind": "Video",
            "name": "mega50b_reel.mp4",
            "source": {
                "absolutePath": str(mp4_path),
                "relativePath": "media/mega50b_reel.mp4",
                "sizeBytes": size_bytes,
            },
            "video": {
                "filePath": str(mp4_path),
                "fileName": "mega50b_reel.mp4",
                "fileSizeBytes": size_bytes,
                "width": WIDTH,
                "height": HEIGHT,
                "frameRate": FPS,
                "durationSeconds": float(REEL_SECONDS),
            },
            "inPool": True,
        }
    ]

    video_clips = []
    title_clips = []
    markers = []
    next_asset_id = 2
    next_clip_id = 1

    for idx, (fid, label) in enumerate(EFFECTS):
        start = idx * CLIP_FRAMES
        markers.append({"frame": start, "name": label, "color": "Cyan"})
        video_clips.append(
            {
                "id": next_clip_id,
                "type": "Video",
                "assetId": 1,
                "start": start,
                "duration": CLIP_FRAMES,
                "sourceIn": 0,
                "effects": [
                    {
                        "id": f"fx.{fid}",
                        "instance": 0,
                        "enabled": True,
                        "params": [],
                    }
                ],
            }
        )
        next_clip_id += 1

        text_asset_id = next_asset_id
        next_asset_id += 1
        assets.append(
            {
                "id": text_asset_id,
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
            }
        )

        title_clips.append(
            {
                "id": next_clip_id,
                "type": "Text",
                "assetId": text_asset_id,
                "start": start,
                "duration": CLIP_FRAMES,
                "sourceIn": 0,
                "effects": [
                    {
                        "id": "transform",
                        "instance": 0,
                        "enabled": True,
                        "params": [{"key": "position", "value": [0.0, 40.0, 0.0]}],
                    }
                ],
            }
        )
        next_clip_id += 1

    return {
        "format": "sparky",
        "formatVersion": 12,
        "writtenBy": "SparkyEdit Mega-50B Showcase Generator",
        "savedAtUtc": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.0000000Z"),
        "project": {"name": "EffectsShowcaseMega50B", "activeTimelineId": 1},
        "assets": assets,
        "timelines": [
            {
                "id": 1,
                "name": "Mega-50B Effects Showcase",
                "frameRate": "Fps30",
                "width": WIDTH,
                "height": HEIGHT,
                "sampleRate": 48000,
                "playheadPosition": 0,
                "tracks": [
                    {"index": 0, "isEnabled": True, "clips": video_clips, "transitions": []},
                    {"index": 1, "isEnabled": True, "clips": title_clips, "transitions": []},
                ],
                "markers": markers,
            }
        ],
    }


def main() -> None:
    OUT_SHOWCASE.mkdir(parents=True, exist_ok=True)
    OUT_DOCS.mkdir(parents=True, exist_ok=True)

    mp4_docs = OUT_DOCS / "media" / "mega50b_reel.mp4"
    render_reel_mp4(mp4_docs)

    mp4_showcase = OUT_SHOWCASE / "media" / "mega50b_reel.mp4"
    mp4_showcase.parent.mkdir(parents=True, exist_ok=True)
    shutil.copy2(mp4_docs, mp4_showcase)

    proj_docs = build_project_json(mp4_docs)
    (OUT_DOCS / "EffectsShowcaseMega50B.sparky").write_text(
        json.dumps(proj_docs, indent=2) + "\n", encoding="utf-8"
    )

    proj_showcase = build_project_json(mp4_showcase)
    (OUT_SHOWCASE / "EffectsShowcaseMega50B.sparky").write_text(
        json.dumps(proj_showcase, indent=2) + "\n", encoding="utf-8"
    )

    print(f"Generated {len(EFFECTS)}-clip showcase in {OUT_SHOWCASE} and {OUT_DOCS}")


if __name__ == "__main__":
    main()
