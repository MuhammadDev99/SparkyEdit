"""Makes the image frames of the Paper effect: literal frames of a video of crumpled paper, in colour, untouched.

    python tools/make_paper_frames.py <paper_video.mp4> [out_folder] [count]

    out_folder  default Resources/EffectTextures/paper  (the folder paper.speffect names in its "textures"; the build copies it next to the exe)
    count       default 24  (how many unrelated frames to keep)

The Paper effect lays one of these frames over the picture exactly like the video with the Linear Burn blend mode (picture + frame - 1), so the frames are the video's own pixels:
no flat-fielding, no contrast change, no denoising, no grey conversion. The only choice made here is WHICH frames: the `count` that are least alike (greedy farthest point on the soft crumple
shapes of the frame), so swapping them reads as another sheet of paper and not as slow drift. Needs ffmpeg on PATH, numpy, opencv-python. Saved as lossless PNG (never JPEG).
"""
import os
import subprocess
import sys

import cv2
import numpy as np

FPS = 4              # candidate frames per second of video
FLAT_SIGMA = 100.0   # px: only used to compare frames (never saved)
CRUMPLE_SIGMA = 4.0


def probe(video):
    cap = cv2.VideoCapture(video)
    w, h = int(cap.get(cv2.CAP_PROP_FRAME_WIDTH)), int(cap.get(cv2.CAP_PROP_FRAME_HEIGHT))
    cap.release()
    if w <= 0 or h <= 0:
        raise SystemExit("could not read the size of " + video)
    return w, h


def decode(video, w, h):
    raw = subprocess.run(["ffmpeg", "-v", "error", "-i", video, "-vf", f"fps={FPS}", "-f", "rawvideo", "-pix_fmt", "bgr24", "-"], capture_output=True, check=True).stdout
    return np.frombuffer(raw, np.uint8).reshape(-1, h, w, 3)


def shape(frame_bgr, h):
    """The soft crumple shapes of a frame, small and zero mean: what 'alike' is measured on (the frame itself is not changed)."""
    g = cv2.cvtColor(frame_bgr, cv2.COLOR_BGR2GRAY).astype(np.float32) / 255
    s = g / np.maximum(cv2.GaussianBlur(g, (0, 0), FLAT_SIGMA), 1e-4) - 1.0
    b = cv2.GaussianBlur(s, (0, 0), CRUMPLE_SIGMA * h / 720.0)
    small = cv2.resize(b, (64, 36), interpolation=cv2.INTER_AREA).reshape(-1)
    small = small - small.mean()
    return small / max(float(np.linalg.norm(small)), 1e-6)


def pick(shapes, n):
    shapes = np.asarray(shapes)
    n = min(n, len(shapes))
    chosen = [int(np.argmin(shapes @ shapes.mean(axis=0)))]
    nearest = 1.0 - shapes @ shapes[chosen[0]]
    while len(chosen) < n:
        nxt = int(np.argmax(nearest))
        chosen.append(nxt)
        nearest = np.minimum(nearest, 1.0 - shapes @ shapes[nxt])
    return sorted(chosen)


def main():
    if len(sys.argv) < 2:
        raise SystemExit(__doc__)
    video = sys.argv[1]
    out = sys.argv[2] if len(sys.argv) > 2 else os.path.join("Resources", "EffectTextures", "paper")
    count = int(sys.argv[3]) if len(sys.argv) > 3 else 24

    w, h = probe(video)
    frames = decode(video, w, h)
    if len(frames) < 2:
        raise SystemExit("the video has too few frames")
    print(f"{len(frames)} candidate frames, {w}x{h}")
    chosen = pick([shape(f, h) for f in frames], count)

    os.makedirs(out, exist_ok=True)
    for old in os.listdir(out):
        if old.lower().startswith("flat_") and old.lower().endswith(".png"):
            os.remove(os.path.join(out, old))
    for i, idx in enumerate(chosen, 1):
        path = os.path.join(out, f"flat_{i:02d}.png")
        cv2.imwrite(path, frames[idx], [cv2.IMWRITE_PNG_COMPRESSION, 6])
        print(f"{path}   (video time {idx / FPS:.2f} s)")
    print(f"done: {len(chosen)} frames in {out}")


if __name__ == "__main__":
    main()
