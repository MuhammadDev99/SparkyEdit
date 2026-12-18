#!/usr/bin/env python3
"""Makes the project the resize benchmark runs on, so every run measures the same thing.

Nothing in it moves or depends on the machine: one still test picture (no video decoder, no audio, no live custom clips), clips on four tracks, the
playhead parked at a fixed frame, nothing playing. The picture has no black pixels at all (a bright frame, a grid, numbered colour blocks), so the
harness can tell a black bar or a black panel caused by a resize from the picture itself, and an edge that is cut off or stretched is easy to see.

    python tools/make_resize_project.py [OUT_DIR]      (default: devout/_project)

Writes OUT_DIR/resize-test.sparky (always, so edits made by the editor never leak into the next run) and OUT_DIR/media/resize_pattern.png (only if missing,
so the editor keeps the caches it made for it). Prints the path of the project file. Pure standard library + Pillow.
"""
import json
import os
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
WIDTH, HEIGHT = 1920, 1080
FPS_NAME = "Fps60"
PLAYHEAD = 300  # frame 300 = 5 s at 60 fps, inside every clip


def make_picture(path):
    from PIL import Image, ImageDraw, ImageFont

    img = Image.new("RGB", (WIDTH, HEIGHT))
    px = img.load()
    # Diagonal gradient, never darker than 48 per channel
    for y in range(HEIGHT):
        for x in range(WIDTH):
            px[x, y] = (48 + (x * 150) // WIDTH, 60 + (y * 140) // HEIGHT, 150 - (x * 60) // WIDTH + (y * 40) // HEIGHT)
    d = ImageDraw.Draw(img)
    for x in range(0, WIDTH, 120):
        d.line([(x, 0), (x, HEIGHT)], fill=(235, 235, 235), width=2)
    for y in range(0, HEIGHT, 120):
        d.line([(0, y), (WIDTH, y)], fill=(235, 235, 235), width=2)
    palette = [(255, 99, 71), (255, 200, 40), (110, 220, 90), (60, 200, 230), (120, 120, 255), (230, 110, 230)]
    try:
        font = ImageFont.truetype("DejaVuSans-Bold.ttf", 72)
    except OSError:
        font = ImageFont.load_default()
    n = 0
    for gy in range(120, HEIGHT - 120, 240):
        for gx in range(120, WIDTH - 120, 240):
            d.rectangle([gx + 8, gy + 8, gx + 232, gy + 232], fill=palette[n % len(palette)], outline=(20, 20, 20), width=6)
            d.text((gx + 120, gy + 120), str(n + 1), fill=(20, 20, 20), font=font, anchor="mm")
            n += 1
    # A thick bright frame on the very edge: a cut-off, stretched or black edge shows at once
    d.rectangle([0, 0, WIDTH - 1, HEIGHT - 1], outline=(255, 240, 60), width=14)
    d.rectangle([14, 14, WIDTH - 15, HEIGHT - 15], outline=(60, 240, 255), width=6)
    img.save(path, optimize=False)


def clip(cid, asset, start, duration, color):
    return {"Id": cid, "Type": "Image", "AssetId": asset, "Start": start, "Duration": duration, "SourceIn": 0, "Speed": 1.0,
            "IsReversed": False, "IsEnabled": True, "IsViewLocked": False, "FxEnabled": True, "Color": color, "LinkId": None, "GroupId": None}


def make_project(out_dir):
    media_dir = os.path.join(out_dir, "media")
    os.makedirs(media_dir, exist_ok=True)
    picture = os.path.join(media_dir, "resize_pattern.png")
    if not os.path.isfile(picture):
        make_picture(picture)
    size = os.path.getsize(picture)

    meta = {"MediaType": "Image", "Width": WIDTH, "Height": HEIGHT, "Format": "Png", "HasAlpha": False, "BitDepth": 8,
            "FilePath": picture, "FileName": "resize_pattern.png", "FileSizeBytes": size}
    asset = {"Id": 1, "Kind": "Image", "Name": "resize_pattern.png",
             "Source": {"AbsolutePath": picture, "RelativePath": "media/resize_pattern.png", "SizeBytes": size},
             "Image": meta, "InPool": True, "EmbeddedAudioAssetIds": []}

    # Four tracks, several clips each, so the timeline has stable content in every lane. Track 3 is the top layer (what the viewer shows).
    colors = ["Red", "Orange", "Amber", "Yellow", "Lime", "Teal", "Blue", "Purple"]
    tracks = []
    cid = 10
    for index in range(4):
        clips = []
        start = index * 90
        for k in range(5):
            duration = 400 + 70 * ((index + k) % 3)
            clips.append(clip(cid, 1, start, duration, colors[(index * 2 + k) % len(colors)]))
            cid += 1
            start += duration + 60
        tracks.append({"Index": index, "IsEnabled": True, "IsLocked": False, "IsTargeted": True, "IsSyncLocked": True, "Clips": clips, "Transitions": []})
    # The top track holds one long clip over the playhead, so the viewer always shows the picture
    tracks[3]["Clips"].insert(0, clip(cid, 1, 0, 2400, "Red"))
    tracks[3]["Clips"] = [tracks[3]["Clips"][0]]

    timeline = {"Id": 1, "Name": "resize-test", "FrameRate": FPS_NAME, "Width": WIDTH, "Height": HEIGHT, "SampleRate": 48000,
                "PlayheadPosition": PLAYHEAD, "WorkAreaIn": None, "WorkAreaOut": None, "Tracks": tracks, "Markers": [],
                "View": {"Zoom": 0.2, "ScrollX": 0.0, "ScrollY": 0.0, "TrackHeights": [50.0, 50.0, 50.0, 50.0]}}

    project = {"Format": "sparky", "FormatVersion": 11, "WrittenBy": "make_resize_project.py", "SavedAtUtc": "2026-01-01T00:00:00Z",
               "Project": {"Name": "resize-test", "ActiveTimelineId": 1}, "Assets": [asset], "Timelines": [timeline],
               "TrackAssets": [], "RotoAssets": [], "AssetFolders": [], "CustomEffects": [], "CustomTransitions": []}
    path = os.path.join(out_dir, "resize-test.sparky")
    with open(path, "w", encoding="utf-8") as f:
        json.dump(project, f, indent=2)
    return path


if __name__ == "__main__":
    target = sys.argv[1] if len(sys.argv) > 1 else os.path.join(ROOT, "devout", "_project")
    print(make_project(os.path.abspath(target)))
