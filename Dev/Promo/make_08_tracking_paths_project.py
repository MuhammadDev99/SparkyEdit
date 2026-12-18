#!/usr/bin/env python3
"""Generate and render the eighth 10-second 60 fps promo showcase: 2D Point Tracking & Motion Paths.

Showcases (4 acts of 2.5 s):
- Act 1 (0.0-2.5s): 1-point tracking: a reticle + label callout is pinned onto a drone flying through night-city footage
- Act 2 (2.5-5.0s): 2-point tracking: two tracked points drive position + rotation + scale of a decal on a tilting, zooming sign
- Act 3 (5.0-7.5s): 2D cubic Bezier motion path with auto-orientation to the tangent and a motion-trail of echoes
- Act 4 (7.5-10.0s): 3D Bezier motion path through a lit scene with auto-orientation (yaw + pitch)
- Both 60 fps Application UI video and 60 fps video-only export

The tracked footage is synthesised here (drone + sign with high-contrast target markers) so the tracker has a known
ground truth: the populate script logs the pixel error between the tracked points and the real marker positions.
Act 2 has no dedicated 2-point API in the scripting layer, so the two points are two 1-point tracks and the decal's
position / rotation / scale are derived from the pair, the same maths the 2-point tracker applies.

Usage:
    python3 Dev/Promo/make_08_tracking_paths_project.py            # full run: populate, save, render both videos
    python3 Dev/Promo/make_08_tracking_paths_project.py --preview  # populate + screenshot_frame contact sheet only
"""

import base64
import json
import math
import os
import shutil
import subprocess
import sys
import time
import urllib.request

import numpy as np
from PIL import Image, ImageDraw, ImageFilter, ImageFont

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
EXE = os.path.join(ROOT, "bin", "Release", "net10.0", "SparkyEdit")
PROJECT_NAME = "Promo_08_Tracking_Paths"
OUT_DIR = os.path.join(os.path.expanduser("~"), "Documents", "SparkyEdit", PROJECT_NAME)
PROJECT_PATH = os.path.join(OUT_DIR, f"{PROJECT_NAME}.sparky")
ASSET_DIR = os.path.join(OUT_DIR, "media")
CAPTURES_DIR = os.path.join(ROOT, "devout", "promo", "captures")
UI_OUT = os.path.join(CAPTURES_DIR, f"{PROJECT_NAME}_UI_60fps.mp4")
VID_OUT = os.path.join(CAPTURES_DIR, f"{PROJECT_NAME}_VideoOnly_60fps.mp4")
PREVIEW_DIR = os.path.join(OUT_DIR, "preview")
MCP_PORT = 47611
MCP_URL = f"http://127.0.0.1:{MCP_PORT}/mcp"
TRACK_COUNT = 34

W, H, FPS = 1920, 1080, 60
ACT = 2.5
NFRAMES = int(ACT * FPS)  # 150

FONT_DIR = os.path.join(os.path.expanduser("~"), ".local", "share", "fonts", "PromoFonts")
ORBITRON = os.path.join(FONT_DIR, "Orbitron[wght].ttf")
BEBAS = os.path.join(FONT_DIR, "BebasNeue-Regular.ttf")


def font(path, size, bold=False):
    f = ImageFont.truetype(path, size)
    if bold:
        try:
            f.set_variation_by_axes([800])
        except Exception:
            pass
    return f


def smoothstep(x):
    x = min(1.0, max(0.0, x))
    return x * x * (3 - 2 * x)


def ease_in_out_sine(x):
    x = min(1.0, max(0.0, x))
    return -(math.cos(math.pi * x) - 1) / 2


# ---------------------------------------------------------------------------------------------- footage (tracking subjects)
def city_background(seed, w=2200, h=1240):
    """Night city: indigo-to-magenta sky, two building layers with lit windows, a few antenna lights."""
    rng = np.random.default_rng(seed)
    ys = np.linspace(0, 1, h)[:, None]
    top = np.array([10, 10, 34], float)
    mid = np.array([58, 24, 92], float)
    low = np.array([196, 74, 120], float)
    t = ys ** 1.6
    col = np.where(t < 0.55, top + (mid - top) * (t / 0.55), mid + (low - mid) * ((t - 0.55) / 0.45))
    arr = np.repeat(col[:, None, :].reshape(h, 1, 3), w, axis=1)
    img = Image.fromarray(arr.astype(np.uint8), "RGB").convert("RGBA")
    d = ImageDraw.Draw(img)
    for base, shade, wmin, wmax, hmin, hmax, lit in [
        (h - 120, (24, 18, 54), 90, 190, 260, 560, 0.18),
        (h - 20, (12, 10, 30), 110, 240, 160, 480, 0.30),
    ]:
        x = -40
        while x < w:
            bw = int(rng.integers(wmin, wmax))
            bh = int(rng.integers(hmin, hmax))
            d.rectangle((x, base - bh, x + bw, h), fill=shade + (255,))
            for wy in range(base - bh + 22, base - 14, 34):
                for wx in range(x + 14, x + bw - 18, 28):
                    if rng.random() < lit:
                        c = [(255, 214, 120), (120, 220, 255), (255, 150, 200)][int(rng.integers(0, 3))]
                        d.rectangle((wx, wy, wx + 12, wy + 16), fill=c + (int(rng.integers(120, 230)),))
            if rng.random() < 0.25:
                d.line((x + bw // 2, base - bh, x + bw // 2, base - bh - 70), fill=(60, 60, 90, 255), width=3)
                d.ellipse((x + bw // 2 - 5, base - bh - 78, x + bw // 2 + 5, base - bh - 68), fill=(255, 60, 60, 255))
            x += bw + int(rng.integers(0, 14))
    bg = np.asarray(img.convert("RGB"), np.float32)
    grain = rng.normal(0, 2.2, bg.shape).astype(np.float32)
    return Image.fromarray(np.clip(bg + grain, 0, 255).astype(np.uint8), "RGB")


def checker_marker(d, cx, cy, r, ring=(255, 255, 255)):
    """Circular 2x2 checker target; the junction of the four quadrants is the exact point to track (cx, cy)."""
    d.ellipse((cx - r - 6, cy - r - 6, cx + r + 6, cy + r + 6), fill=(8, 8, 14, 255))
    d.pieslice((cx - r, cy - r, cx + r, cy + r), 180, 270, fill=(255, 255, 255, 255))
    d.pieslice((cx - r, cy - r, cx + r, cy + r), 270, 360, fill=(0, 0, 0, 255))
    d.pieslice((cx - r, cy - r, cx + r, cy + r), 0, 90, fill=(255, 255, 255, 255))
    d.pieslice((cx - r, cy - r, cx + r, cy + r), 90, 180, fill=(0, 0, 0, 255))
    d.ellipse((cx - r, cy - r, cx + r, cy + r), outline=ring + (255,), width=4)


def drone_sprite(scale, fx, fy):
    """Quadcopter on a 2x supersampled canvas; returns an RGBA image whose centre is the tracked junction (+ sub-pixel fraction)."""
    S = 2
    half = 230
    size = half * 2
    img = Image.new("RGBA", (size * S, size * S), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    cx = (half + fx) * S
    cy = (half + fy) * S
    k = scale * S * 1.25
    for sx in (-1, 1):
        for sy in (-1, 1):
            rx, ry = cx + sx * 86 * k, cy + sy * 62 * k
            d.line((cx, cy, rx, ry), fill=(40, 44, 58, 255), width=int(9 * k))
            d.ellipse((rx - 44 * k, ry - 44 * k, rx + 44 * k, ry + 44 * k), fill=(190, 220, 255, 70), outline=(210, 235, 255, 170), width=max(1, int(3 * k)))
            d.ellipse((rx - 6 * k, ry - 6 * k, rx + 6 * k, ry + 6 * k), fill=(20, 22, 30, 255))
    d.rounded_rectangle((cx - 52 * k, cy - 34 * k, cx + 52 * k, cy + 34 * k), radius=int(16 * k), fill=(30, 34, 46, 255), outline=(120, 140, 180, 255), width=max(1, int(3 * k)))
    d.rectangle((cx - 40 * k, cy - 30 * k, cx + 40 * k, cy - 24 * k), fill=(40, 220, 255, 255))
    q = 22 * k
    d.rectangle((cx - q, cy - q, cx, cy), fill=(255, 255, 255, 255))
    d.rectangle((cx, cy - q, cx + q, cy), fill=(0, 0, 0, 255))
    d.rectangle((cx - q, cy, cx, cy + q), fill=(0, 0, 0, 255))
    d.rectangle((cx, cy, cx + q, cy + q), fill=(255, 255, 255, 255))
    return img.resize((size, size), Image.Resampling.LANCZOS)


def drone_state(f):
    """Ground truth: drone centre (px) and scale at frame f. A swooping weave across the frame."""
    u = f / (NFRAMES - 1)
    x = 330 + 1260 * smoothstep(u * 0.98 + 0.01)
    y = 660 + 105 * math.sin(u * math.pi * 2.0) - 40 * u
    s = 0.85 + 0.3 * u
    return x, y, s


def sign_panel(size=(960, 360)):
    """The tilting sign: dark holo-panel with checker markers at both ends (local x = +/-330 from its centre) and placeholder copy."""
    S = 2
    pw, ph = size[0] * S, size[1] * S
    img = Image.new("RGBA", (pw, ph), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    cx, cy = pw // 2, ph // 2
    d.rounded_rectangle((cx - 430 * S, cy - 140 * S, cx + 430 * S, cy + 140 * S), radius=26 * S, fill=(18, 22, 36, 255), outline=(110, 130, 190, 255), width=5 * S)
    d.rounded_rectangle((cx - 400 * S, cy - 108 * S, cx + 400 * S, cy + 108 * S), radius=16 * S, fill=(30, 36, 58, 255))
    f = font(ORBITRON, 46 * S, True)
    d.text((cx, cy - 22 * S), "YOUR AD HERE", font=f, fill=(120, 132, 168, 255), anchor="mm")
    f2 = font(ORBITRON, 24 * S)
    d.text((cx, cy + 50 * S), "PLACEHOLDER  |  REPLACE ME", font=f2, fill=(90, 100, 135, 255), anchor="mm")
    for sx in (-1, 1):
        checker_marker(d, cx + sx * 330 * S, cy, 34 * S)
    return img.resize(size, Image.Resampling.LANCZOS)


def sign_state(f):
    """Ground truth: sign centre, scale, visual-CCW rotation, and the two marker positions (px)."""
    u = f / (NFRAMES - 1)
    e = smoothstep(u)
    cx = 960 + 70 * math.sin(u * math.pi)
    cy = 500 + 40 * math.sin(u * math.pi * 1.5)
    ang = -20 + 40 * e
    sc = 0.85 + 0.3 * e
    th = math.radians(ang)
    a = (cx - sc * 330 * math.cos(th), cy + sc * 330 * math.sin(th))
    b = (cx + sc * 330 * math.cos(th), cy - sc * 330 * math.sin(th))
    return cx, cy, sc, ang, a, b


def encode(frames_iter, out_path):
    cmd = ["ffmpeg", "-y", "-loglevel", "error", "-f", "rawvideo", "-pix_fmt", "rgb24", "-s", f"{W}x{H}", "-r", str(FPS), "-i", "-",
           "-c:v", "libx264", "-preset", "slow", "-crf", "12", "-pix_fmt", "yuv420p", "-movflags", "+faststart", out_path]
    p = subprocess.Popen(cmd, stdin=subprocess.PIPE)
    for fr in frames_iter:
        p.stdin.write(fr.tobytes())
    p.stdin.close()
    p.wait()


def make_footage():
    os.makedirs(ASSET_DIR, exist_ok=True)
    a_path = os.path.join(ASSET_DIR, "track_drone_footage.mp4")
    b_path = os.path.join(ASSET_DIR, "track_sign_footage.mp4")
    truth = {"a": [], "b": []}

    bgA = city_background(11)

    def gen_a():
        for f in range(NFRAMES):
            u = f / (NFRAMES - 1)
            ox = int(110 - 90 * u)
            oy = int(60 - 20 * u)
            frame = bgA.crop((ox, oy, ox + W, oy + H)).convert("RGBA")
            x, y, s = drone_state(f)
            ix, iy = int(math.floor(x)), int(math.floor(y))
            spr = drone_sprite(s, x - ix, y - iy)
            frame.alpha_composite(spr, (ix - 230, iy - 230))
            truth["a"].append((x, y))
            yield frame.convert("RGB")

    encode(gen_a(), a_path)

    bgB = city_background(23)
    panel = sign_panel()

    def gen_b():
        for f in range(NFRAMES):
            u = f / (NFRAMES - 1)
            ox = int(80 + 12 * math.sin(u * 5.0))
            oy = int(50 + 8 * math.cos(u * 4.0))
            frame = bgB.crop((ox, oy, ox + W, oy + H)).convert("RGBA")
            cx, cy, sc, ang, a, b = sign_state(f)
            pw, ph = panel.size
            sized = panel.resize((int(pw * sc), int(ph * sc)), Image.Resampling.LANCZOS)
            rot = sized.rotate(ang, resample=Image.Resampling.BICUBIC, expand=True)
            frame.alpha_composite(rot, (int(round(cx - rot.width / 2)), int(round(cy - rot.height / 2))))
            truth["b"].append((a[0], a[1], b[0], b[1]))
            yield frame.convert("RGB")

    encode(gen_b(), b_path)
    return a_path, b_path, truth


# ---------------------------------------------------------------------------------------------- overlay art
def callout_png(path):
    """Full-canvas overlay (images are fitted to the canvas, so this keeps 1:1 pixels). Reticle centre = canvas centre, so pinning the clip pins the reticle."""
    S = 2
    img = Image.new("RGBA", (W * S, H * S), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    cx, cy = W * S // 2, H * S // 2
    cyan = (64, 232, 255, 255)
    r = 165 * S
    L = 46 * S
    for sx in (-1, 1):
        for sy in (-1, 1):
            x0, y0 = cx + sx * r, cy + sy * r
            d.line((x0, y0, x0 - sx * L, y0), fill=cyan, width=7 * S)
            d.line((x0, y0, x0, y0 - sy * L), fill=cyan, width=7 * S)
    d.ellipse((cx - 9 * S, cy - 9 * S, cx + 9 * S, cy + 9 * S), outline=cyan, width=3 * S)
    for a, b, c2, e in [(-28, 0, -13, 0), (13, 0, 28, 0), (0, -28, 0, -13), (0, 13, 0, 28)]:
        d.line((cx + a * S, cy + b * S, cx + c2 * S, cy + e * S), fill=cyan, width=3 * S)
    lab_cy = cy - r - 80 * S
    d.line((cx, lab_cy + 42 * S, cx, cy - r), fill=cyan, width=4 * S)
    d.rounded_rectangle((cx - 180 * S, lab_cy - 42 * S, cx + 180 * S, lab_cy + 42 * S), radius=10 * S, fill=(6, 16, 30, 230), outline=cyan, width=4 * S)
    d.text((cx, lab_cy - 12 * S), "DRONE-01", font=font(ORBITRON, 32 * S, True), fill=(255, 255, 255, 255), anchor="mm")
    d.text((cx, lab_cy + 22 * S), "TRACK LOCKED  |  99%", font=font(ORBITRON, 19 * S), fill=cyan, anchor="mm")
    img.resize((W, H), Image.Resampling.LANCZOS).save(path)


def ring_png(path, color=(255, 214, 64, 255)):
    S = 3
    img = Image.new("RGBA", (W * S, H * S), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    cx, cy = W * S // 2, H * S // 2
    d.ellipse((cx - 46 * S, cy - 46 * S, cx + 46 * S, cy + 46 * S), outline=color, width=6 * S)
    d.line((cx - 62 * S, cy, cx - 26 * S, cy), fill=color, width=5 * S)
    d.line((cx + 26 * S, cy, cx + 62 * S, cy), fill=color, width=5 * S)
    d.line((cx, cy - 62 * S, cx, cy - 26 * S), fill=color, width=5 * S)
    d.line((cx, cy + 26 * S, cx, cy + 62 * S), fill=color, width=5 * S)
    img.resize((W, H), Image.Resampling.LANCZOS).save(path)


def decal_png(path):
    """Replacement graphic, centred on a full-canvas transparent image. 560 px wide at 100 % = just inside the markers 660 px apart."""
    S = 3
    w, h = 560, 220
    card = Image.new("RGBA", (w * S, h * S), (0, 0, 0, 0))
    grad = Image.new("RGBA", (w * S, h * S))
    gd = ImageDraw.Draw(grad)
    for x in range(w * S):
        t = x / (w * S)
        gd.line((x, 0, x, h * S), fill=(int(255 * (0.22 + 0.7 * t)), int(70 + 60 * (1 - t)), int(255 * (0.9 - 0.5 * t)), 255))
    mask = Image.new("L", (w * S, h * S), 0)
    ImageDraw.Draw(mask).rounded_rectangle((0, 0, w * S - 1, h * S - 1), radius=22 * S, fill=255)
    card.paste(grad, (0, 0), mask)
    d = ImageDraw.Draw(card)
    d.rounded_rectangle((8 * S, 8 * S, w * S - 8 * S, h * S - 8 * S), radius=16 * S, outline=(255, 255, 255, 200), width=3 * S)
    d.text((w * S // 2, 84 * S), "SparkyEdit", font=font(BEBAS, 118 * S), fill=(255, 255, 255, 255), anchor="mm")
    d.text((w * S // 2, 168 * S), "2-POINT TRACKED  |  POS + ROT + SCALE", font=font(ORBITRON, 21 * S, True), fill=(255, 255, 255, 235), anchor="mm")
    card = card.resize((w, h), Image.Resampling.LANCZOS)
    out = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    out.alpha_composite(card, ((W - w) // 2, (H - h) // 2))
    out.save(path)


def blueprint_bg(path):
    img = Image.new("RGB", (W, H), (7, 12, 30))
    d = ImageDraw.Draw(img, "RGBA")
    for x in range(0, W, 60):
        d.line((x, 0, x, H), fill=(70, 120, 200, 30 if x % 300 else 70), width=1)
    for y in range(0, H, 60):
        d.line((0, y, W, y), fill=(70, 120, 200, 30 if y % 300 else 70), width=1)
    glow = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    gd = ImageDraw.Draw(glow)
    gd.ellipse((-300, 500, 900, 1500), fill=(30, 120, 255, 46))
    gd.ellipse((1100, -400, 2300, 500), fill=(217, 70, 239, 38))
    glow = glow.filter(ImageFilter.GaussianBlur(140))
    out = Image.alpha_composite(img.convert("RGBA"), glow).convert("RGB")
    out.save(path)


def grid_tile_png(path, n=512):
    img = Image.new("RGB", (n, n), (26, 34, 56))
    d = ImageDraw.Draw(img)
    d.rectangle((0, 0, n - 1, n - 1), outline=(70, 110, 190), width=4)
    d.line((n // 2, 0, n // 2, n), fill=(44, 64, 110), width=2)
    d.line((0, n // 2, n, n // 2), fill=(44, 64, 110), width=2)
    img.save(path)


def scrim_png(path):
    arr = np.zeros((H, W, 4), np.uint8)
    for y in range(H):
        ny = y / H
        a = 0.0
        if ny < 0.17:
            a = 0.62 * (1 - ny / 0.17)
        elif ny > 0.82:
            a = 0.70 * ((ny - 0.82) / 0.18)
        arr[y, :, 3] = int(255 * min(1.0, a))
    Image.fromarray(arr, "RGBA").save(path)


def ship_png(path):
    """Dart pointing right (+X), centred on a full-canvas transparent image so the clip pivots about its body."""
    S = 4
    w, h = 260, 130
    card = Image.new("RGBA", (w * S, h * S), (0, 0, 0, 0))
    d = ImageDraw.Draw(card)
    pts = [(238, 65), (36, 12), (78, 65), (36, 118)]
    d.polygon([(x * S, y * S) for x, y in pts], fill=(236, 250, 255, 255), outline=(64, 232, 255, 255))
    d.polygon([(x * S, y * S) for x, y in [(238, 65), (36, 12), (78, 65)]], fill=(120, 214, 255, 255))
    d.polygon([(x * S, y * S) for x, y in [(238, 65), (36, 118), (78, 65)]], fill=(70, 150, 255, 255))
    d.polygon([(x * S, y * S) for x, y in [(78, 65), (14, 52), (4, 65), (14, 78)]], fill=(255, 170, 40, 255))
    card = card.resize((w, h), Image.Resampling.LANCZOS)
    out = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    out.alpha_composite(card, ((W - w) // 2, (H - h) // 2))
    out.save(path)


def bez(seg, t):
    """Cubic Bezier point for any dimensionality; seg = (p0, c0, c1, p1)."""
    p0, c0, c1, p1 = seg
    u = 1.0 - t
    return tuple(
        u * u * u * p0[j] + 3 * u * u * t * c0[j] + 3 * u * t * t * c1[j] + t * t * t * p1[j]
        for j in range(len(p0))
    )


def arclen_table(segs, per=400):
    pts = []
    for seg in segs:
        for i in range(per):
            pts.append(bez(seg, i / per))
    pts.append(bez(segs[-1], 1.0))
    cum = [0.0]
    for i in range(1, len(pts)):
        cum.append(cum[-1] + math.dist(pts[i], pts[i - 1]))
    return pts, cum


def at_fraction(pts, cum, frac):
    target = max(0.0, min(1.0, frac)) * cum[-1]
    lo, hi = 0, len(cum) - 1
    while lo < hi:
        mid = (lo + hi) // 2
        if cum[mid] < target:
            lo = mid + 1
        else:
            hi = mid
    i = max(1, lo)
    seg = cum[i] - cum[i - 1]
    k = 0.0 if seg == 0 else (target - cum[i - 1]) / seg
    p = tuple(pts[i - 1][j] + (pts[i][j] - pts[i - 1][j]) * k for j in range(len(pts[0])))
    ahead = pts[min(len(pts) - 1, i + 3)]
    behind = pts[max(0, i - 4)]
    tangent = tuple(ahead[j] - behind[j] for j in range(len(pts[0])))
    return p, tangent


PATH2D = [
    ((240, 800), (300, 420), (560, 180), (860, 300)),
    ((860, 300), (1160, 420), (1000, 840), (1240, 780)),
    ((1240, 780), (1480, 720), (1480, 230), (1700, 290)),
]

PATH3D = [
    ((-62, 24, -90), (-40, 10, -75), (-34, -22, -50), (-8, -18, -30)),
    ((-8, -18, -30), (18, -14, -10), (36, 10, 10), (52, 16, -20)),
    ((52, 16, -20), (68, 22, -50), (60, -8, -80), (20, -24, -98)),
]

MOVE_START, MOVE_DUR = 0.15, 2.1
SAMPLES = 36
# Flip one of these if a calibration render shows the 3D heading mirrored (Euler sign / axis conventions of the 3D transform)
YAW_SIGN = -1.0
MODEL_FORWARD_YAW = 0.0


def unwrap(prev, a):
    while a - prev > 180:
        a -= 360
    while a - prev < -180:
        a += 360
    return a


def sample_path2d(delay=0.0):
    pts, cum = arclen_table(PATH2D)
    times, xs, ys, rots = [], [], [], []
    prev = None
    for i in range(SAMPLES + 1):
        t = MOVE_START + MOVE_DUR * i / SAMPLES
        frac = ease_in_out_sine((t - delay - MOVE_START) / MOVE_DUR)
        (x, y), (tx, ty) = at_fraction(pts, cum, frac)
        ang = math.degrees(math.atan2(ty, tx))
        if prev is not None:
            ang = unwrap(prev, ang)
        prev = ang
        times.append(t)
        xs.append((x - 960) / 19.2)
        ys.append((y - 540) / 10.8)
        rots.append(ang)
    times = [0.0] + times + [ACT - 1 / FPS]
    xs = [xs[0]] + xs + [xs[-1]]
    ys = [ys[0]] + ys + [ys[-1]]
    rots = [rots[0]] + rots + [rots[-1]]
    return times, xs, ys, rots


def sample_path3d(delay=0.0):
    pts, cum = arclen_table(PATH3D)
    times, xs, ys, zs, yaws, pitches = [], [], [], [], [], []
    prev_yaw = None
    for i in range(SAMPLES + 1):
        t = MOVE_START + MOVE_DUR * i / SAMPLES
        frac = ease_in_out_sine((t - delay - MOVE_START) / MOVE_DUR)
        (x, y, z), (tx, ty, tz) = at_fraction(pts, cum, frac)
        yaw = YAW_SIGN * math.degrees(math.atan2(tz, tx)) + MODEL_FORWARD_YAW
        pitch = math.degrees(math.atan2(ty, math.hypot(tx, tz)))
        if prev_yaw is not None:
            yaw = unwrap(prev_yaw, yaw)
        prev_yaw = yaw
        times.append(t)
        xs.append(x)
        ys.append(y)
        zs.append(z)
        yaws.append(yaw)
        pitches.append(pitch)
    times = [0.0] + times + [ACT - 1 / FPS]
    for arr in (xs, ys, zs, yaws, pitches):
        arr.insert(0, arr[0])
        arr.append(arr[-1])
    return times, xs, ys, zs, yaws, pitches


def path2d_overlay_png(path):
    img = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    glow = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    gd = ImageDraw.Draw(glow)
    pts, _ = arclen_table(PATH2D, 160)
    gd.line(pts, fill=(64, 232, 255, 200), width=14, joint="curve")
    glow = glow.filter(ImageFilter.GaussianBlur(10))
    img = Image.alpha_composite(img, glow)
    d = ImageDraw.Draw(img)
    run, gap, acc, draw = 22, 12, 0.0, True
    for i in range(1, len(pts)):
        seg = math.dist(pts[i], pts[i - 1])
        acc += seg
        if draw:
            d.line((pts[i - 1], pts[i]), fill=(225, 250, 255, 255), width=4)
        if acc >= (run if draw else gap):
            acc = 0.0
            draw = not draw
    f = font(ORBITRON, 24, True)
    amber = (255, 196, 64, 255)
    for seg in PATH2D:
        p0, c1, c2, p1 = seg
        d.line((p0, c1), fill=amber[:3] + (170,), width=2)
        d.line((p1, c2), fill=amber[:3] + (170,), width=2)
        for c in (c1, c2):
            d.ellipse((c[0] - 8, c[1] - 8, c[0] + 8, c[1] + 8), outline=amber, width=3)
    knots = [PATH2D[0][0]] + [s[3] for s in PATH2D]
    for i, k in enumerate(knots):
        d.rectangle((k[0] - 11, k[1] - 11, k[0] + 11, k[1] + 11), fill=(255, 255, 255, 255), outline=(64, 232, 255, 255), width=3)
        d.text((k[0] + 20, k[1] + 24), f"P{i}", font=f, fill=(190, 235, 255, 255))
    img.save(path)


# ---------------------------------------------------------------------------------------------- project shell
def material(aid, name, base, metallic, rough, emissive=0xFF000000, emissive_strength=0.0, albedo=None, tiling=1.0):
    return {
        "Id": aid, "Kind": "Material", "Name": name, "InPool": True, "EmbeddedAudioAssetIds": [],
        "Material": {
            "BaseColor": base, "Metallic": float(metallic), "Roughness": float(rough), "Opacity": 1.0,
            "NormalStrength": 1.0, "AoStrength": 1.0, "EmissiveColor": emissive, "EmissiveStrength": float(emissive_strength),
            "UvTiling": float(tiling), "AlbedoMapPath": albedo, "MetallicMapPath": None, "RoughnessMapPath": None,
            "OpacityMapPath": None, "NormalMapPath": None, "AoMapPath": None, "EmissiveMapPath": None,
        },
    }


MAT_FLOOR, MAT_GOLD, MAT_MAGENTA, MAT_SHIP, MAT_ECHO = 1, 2, 3, 4, 5


def write_empty_shell(floor_tile):
    os.makedirs(OUT_DIR, exist_ok=True)
    tracks = [
        {"Id": i + 1, "Index": i, "Name": f"T{i + 1}", "Kind": "Video", "Muted": False, "Solo": False, "Locked": False, "Visible": True,
         "SyncLocked": False, "Height": 44.0, "Clips": [], "Transitions": []}
        for i in range(TRACK_COUNT)
    ]
    markers = [
        {"Id": 1, "Start": 0, "Name": "1-Point Track", "Color": "Cyan"},
        {"Id": 2, "Start": 150, "Name": "2-Point Track", "Color": "Amber"},
        {"Id": 3, "Start": 300, "Name": "2D Bezier Path", "Color": "Magenta"},
        {"Id": 4, "Start": 450, "Name": "3D Bezier Path", "Color": "Blue"},
    ]
    assets = [
        material(MAT_FLOOR, "Grid Floor", 0xFFFFFFFF, 0.1, 0.45, albedo=floor_tile, tiling=14.0),
        material(MAT_GOLD, "Path Gold", 0xFFFFC040, 0.2, 0.3, emissive=0xFFFFB020, emissive_strength=2.5),
        material(MAT_MAGENTA, "Knot Magenta", 0xFFFF40C8, 0.2, 0.3, emissive=0xFFFF30C0, emissive_strength=2.8),
        material(MAT_SHIP, "Ship Chrome", 0xFFE8F4FF, 0.95, 0.12),
        material(MAT_ECHO, "Echo Cyan", 0xFF40E8FF, 0.2, 0.3, emissive=0xFF30D0FF, emissive_strength=1.6),
    ]
    project = {
        "Format": "sparky", "FormatVersion": 13, "WrittenBy": "make_08_tracking_paths_project.py", "SavedAtUtc": "2026-12-14T00:00:00Z",
        "Project": {"Name": PROJECT_NAME, "ActiveTimelineId": 1},
        "Assets": assets,
        "Timelines": [{
            "Id": 1, "Name": PROJECT_NAME, "FrameRate": "Fps60", "Width": W, "Height": H, "SampleRate": 48000, "PlayheadPosition": 0,
            "Zoom": 1.0, "ScrollOffsetX": 0.0, "ScrollOffsetY": 0.0, "Tracks": tracks, "Markers": markers,
        }],
        "OpenTimelineIds": [1], "NextId": 200,
    }
    with open(PROJECT_PATH, "w", encoding="utf-8") as f:
        json.dump(project, f, indent=2)


# ---------------------------------------------------------------------------------------------- MCP
def mcp_call(name, arguments, timeout=180):
    req = urllib.request.Request(
        MCP_URL,
        data=json.dumps({"jsonrpc": "2.0", "id": 1, "method": "tools/call", "params": {"name": name, "arguments": arguments}}).encode("utf-8"),
        headers={"Content-Type": "application/json"},
    )
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        return json.loads(resp.read().decode("utf-8"))


def cs_array(vals):
    return "new double[] { " + ", ".join(f"{v:.5f}" for v in vals) + " }"


def build_populate_script(assets, truth):
    q = lambda p: p.replace("\\", "\\\\").replace('"', '\\"')
    a0x, a0y = truth["a"][0]
    ta = truth["b"][0]
    n2 = 75
    tr_ax, tr_ay, tr_bx, tr_by = [], [], [], []
    for i in range(n2 + 1):
        f = min(NFRAMES - 1, int(round(i * (NFRAMES - 1) / n2)))
        row = truth["b"][f]
        tr_ax.append(row[0])
        tr_ay.append(row[1])
        tr_bx.append(row[2])
        tr_by.append(row[3])

    gt1x = [truth["a"][f][0] for f in range(0, NFRAMES, 15)]
    gt1y = [truth["a"][f][1] for f in range(0, NFRAMES, 15)]

    t2, x2, y2, r2 = sample_path2d(0.0)
    echo2 = [sample_path2d(d) for d in [0.055, 0.11, 0.165, 0.22, 0.275]]

    t3, x3, y3, z3, yaw3, pit3 = sample_path3d(0.0)
    echo3 = [sample_path3d(d) for d in [0.07, 0.14, 0.21, 0.28]]

    pts3, cum3 = arclen_table(PATH3D)
    crumbs = [at_fraction(pts3, cum3, (i + 0.5) / 10)[0] for i in range(10)]
    knots3 = [PATH3D[0][0]] + [s[3] for s in PATH3D]

    def js_echo2():
        out = [f"new double[][] {{ {cs_array(t)}, {cs_array(x)}, {cs_array(y)}, {cs_array(r)} }}" for (t, x, y, r) in echo2]
        return "new double[][][] { " + ", ".join(out) + " }"

    def js_echo3():
        out = [f"new double[][] {{ {cs_array(t)}, {cs_array(x)}, {cs_array(y)}, {cs_array(z)}, {cs_array(yw)}, {cs_array(pt)} }}" for (t, x, y, z, yw, pt) in echo3]
        return "new double[][][] { " + ", ".join(out) + " }"

    def js_pts(pts):
        return "new double[][] { " + ", ".join(cs_array(p) for p in pts) + " }"

    tpl = r'''
// ---------------------------------------------------------------- assets
var vidA = Sparky.Assets.Import("__VID_A__");
var vidB = Sparky.Assets.Import("__VID_B__");
var imgBlue = Sparky.Assets.Import("__BLUEPRINT__");
var imgCallout = Sparky.Assets.Import("__CALLOUT__");
var imgRing = Sparky.Assets.Import("__RING__");
var imgDecal = Sparky.Assets.Import("__DECAL__");
var imgPath = Sparky.Assets.Import("__PATH2D__");
var imgShip = Sparky.Assets.Import("__SHIP__");
var imgScrim = Sparky.Assets.Import("__SCRIM__");

double PX = 19.2, PY = 10.8;

// ---------------------------------------------------------------- ACT 1 (0.0-2.5s): 1-point tracking
var footA = Sparky.Timeline.AddClip(vidA, 0, 0.0, 2.5);
footA.Effect("transform").Set("mode3d", false);
var callout = Sparky.Timeline.AddClip(imgCallout, 1, 0.0, 2.5);
callout.Effect("transform").Set("mode3d", false);
var sumA = footA.TrackPoint(__A0X__, __A0Y__, 0.0, pin: callout, forward: true, backward: false, patch: 32, search: 64, tolerance: 0.15);
Log("ACT1 track: " + sumA.ToString());
{
    var gx = __GT1X__; var gy = __GT1Y__;
    double worst = 0, sum = 0;
    for (int i = 0; i < gx.Length; i++)
    {
        var p = callout.Effect("transform").Get("position", i * 0.25);
        double ex = 960 + p[0] * PX - gx[i], ey = 540 + p[1] * PY - gy[i];
        double er = Math.Sqrt(ex * ex + ey * ey);
        worst = Math.Max(worst, er); sum += er;
    }
    Log("ACT1 pixel error vs truth: mean " + (sum / gx.Length).ToString("0.00") + " px, worst " + worst.ToString("0.00") + " px");
}
callout.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.2, 100.0);

// ---------------------------------------------------------------- ACT 2 (2.5-5.0s): 2-point tracking (two points -> position, rotation, scale)
var footB = Sparky.Timeline.AddClip(vidB, 0, 2.5, 2.5);
footB.Effect("transform").Set("mode3d", false);
var dotA = Sparky.Timeline.AddClip(imgRing, 1, 2.5, 2.5);
var dotB = Sparky.Timeline.AddClip(imgRing, 2, 2.5, 2.5);
var decal = Sparky.Timeline.AddClip(imgDecal, 3, 2.5, 2.5);
dotA.Effect("transform").Set("mode3d", false);
dotB.Effect("transform").Set("mode3d", false);
decal.Effect("transform").Set("mode3d", false);
var sumP1 = footB.TrackPoint(__B0AX__, __B0AY__, 0.0, pin: dotA, forward: true, backward: false, patch: 32, search: 64, tolerance: 0.15);
var sumP2 = footB.TrackPoint(__B0BX__, __B0BY__, 0.0, pin: dotB, forward: true, backward: false, patch: 32, search: 64, tolerance: 0.15);
Log("ACT2 point 1: " + sumP1.ToString());
Log("ACT2 point 2: " + sumP2.ToString());
{
    var tax = __TAX__; var tay = __TAY__; var tbx = __TBX__; var tby = __TBY__;
    var fa = dotA.Effect("transform"); var fb = dotB.Effect("transform");
    var fd = decal.Effect("transform");
    double refDist = 660.0, worst = 0;
    int n = tax.Length - 1;
    for (int i = 0; i <= n; i++)
    {
        double t = Math.Min(i * 2.5 / n, 2.5 - 1.0 / 60.0);
        var pa = fa.Get("position", t); var pb = fb.Get("position", t);
        double ax = 960 + pa[0] * PX, ay = 540 + pa[1] * PY, bx = 960 + pb[0] * PX, by = 540 + pb[1] * PY;
        worst = Math.Max(worst, Math.Max(Math.Sqrt((ax - tax[i]) * (ax - tax[i]) + (ay - tay[i]) * (ay - tay[i])), Math.Sqrt((bx - tbx[i]) * (bx - tbx[i]) + (by - tby[i]) * (by - tby[i]))));
        double mx = (ax + bx) / 2, my = (ay + by) / 2, dx = bx - ax, dy = by - ay;
        double ang = Math.Atan2(dy, dx) * 180.0 / Math.PI;
        double sc = Math.Sqrt(dx * dx + dy * dy) / refDist * 100.0;
        fd.Key("position", t, (mx - 960) / PX, (my - 540) / PY);
        fd.Key("rotation", t, 0.0, 0.0, ang);
        fd.Key("scale", t, sc, sc, 100.0);
    }
    Log("ACT2 worst pixel error vs truth (either point): " + worst.ToString("0.00") + " px");
}
decal.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.25, 100.0);
dotA.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.2, 100.0);
dotB.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.2, 100.0);

// ---------------------------------------------------------------- ACT 3 (5.0-7.5s): 2D bezier motion path + auto-orient
var bg3 = Sparky.Timeline.AddClip(imgBlue, 0, 5.0, 2.5);
bg3.Effect("transform").Set("mode3d", false);
var pathOv = Sparky.Timeline.AddClip(imgPath, 1, 5.0, 2.5);
pathOv.Effect("transform").Set("mode3d", false);
pathOv.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.4, 100.0);

void KeyShip2D(ClipHandle clip, double[] t, double[] x, double[] y, double[] r)
{
    var tf = clip.Effect("transform");
    tf.Set("mode3d", false);
    for (int i = 0; i < t.Length; i++)
    {
        tf.Key("position", t[i], x[i], y[i]);
        tf.Key("rotation", t[i], 0.0, 0.0, r[i]);
    }
}
var echoes2 = __ECHO2__;
double[] echoOp = new double[] { 55, 42, 30, 20, 12 };
double[] echoSc = new double[] { 92, 84, 76, 68, 60 };
for (int e = 0; e < echoes2.Length; e++)
{
    var ec = Sparky.Timeline.AddClip(imgShip, 2 + e, 5.0, 2.5);
    KeyShip2D(ec, echoes2[e][0], echoes2[e][1], echoes2[e][2], echoes2[e][3]);
    ec.Effect("transform").Set("scale", echoSc[e], echoSc[e], 100.0);
    ec.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.3, echoOp[e]);
}
var ship2 = Sparky.Timeline.AddClip(imgShip, 7, 5.0, 2.5);
KeyShip2D(ship2, __T2__, __X2__, __Y2__, __R2__);
ship2.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.2, 100.0);

// ---------------------------------------------------------------- ACT 4 (7.5-10.0s): 3D bezier motion path + auto-orient
var sky = Sparky.Timeline.AddShape("Sky", 7.5, 2.5, 0);
sky.Effect("sky").Set("timeOfDay", 17.6).Set("cloudCoverage", 40.0).Set("cloudDensity", 55.0).Set("haze", 22.0).Set("stars", 80.0).Set("lightScene", 1.0).Set("lightIntensity", 115.0);

var key = Sparky.Timeline.AddShape("Light", 7.5, 2.5, 1);
key.Effect("transform").Set("position", -90.0, -75.0, 150.0);
key.Effect("light").Set("intensity", 3.2);

var cam = Sparky.Timeline.AddShape("Camera", 7.5, 2.5, 2);
cam.Effect("transform").Set("position", 0.0, 6.0, 120.0).Set("rotation", 4.0, 0.0, 0.0);
cam.Effect("transform").Key("position", 0.0, -6.0, 6.0, 120.0).Key("position", 2.4, 6.0, 6.0, 116.0);
cam.Effect("camera").Set("fov", 50.0);

var floor = Sparky.Timeline.AddShape("Cube", 7.5, 2.5, 3);
floor.Effect("transform").Set("position", 0.0, 44.0, -25.0).Set("scale", 2600.0, 14.0, 1800.0).Set("uniformScale", 0.0);
floor.Effect("material").Set("materialAsset", __MAT_FLOOR__);

var crumbs = __CRUMBS__;
for (int i = 0; i < crumbs.Length; i++)
{
    var cb = Sparky.Timeline.AddShape("Sphere", 7.5, 2.5, 4 + i);
    cb.Effect("transform").Set("position", crumbs[i][0], crumbs[i][1], crumbs[i][2]).Set("scale", 55.0, 55.0, 55.0);
    cb.Effect("material").Set("materialAsset", __MAT_GOLD__);
    cb.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.12 + 0.04 * i, 100.0);
}
var knots = __KNOTS__;
for (int i = 0; i < knots.Length; i++)
{
    var kn = Sparky.Timeline.AddShape("Sphere", 7.5, 2.5, 14 + i);
    kn.Effect("transform").Set("position", knots[i][0], knots[i][1], knots[i][2]).Set("scale", 110.0, 110.0, 110.0);
    kn.Effect("material").Set("materialAsset", __MAT_MAGENTA__);
}

void KeyShip3D(ClipHandle clip, double[] t, double[] x, double[] y, double[] z, double[] yaw, double[] pitch)
{
    var tf = clip.Effect("transform");
    for (int i = 0; i < t.Length; i++)
    {
        tf.Key("position", t[i], x[i], y[i], z[i]);
        tf.Key("rotation", t[i], 0.0, yaw[i], pitch[i]);
    }
}
ClipHandle MakeShip(int track, double sizeScale, double mat)
{
    var sh = Sparky.Timeline.AddShape("Cube", 7.5, 2.5, track);
    sh.Effect("transform").Set("scale", 560.0 * sizeScale, 150.0 * sizeScale, 210.0 * sizeScale).Set("uniformScale", 0.0);
    sh.Effect("material").Set("materialAsset", mat);
    return sh;
}
var echoes3 = __ECHO3__;
double[] echo3Sc = new double[] { 0.63, 0.56, 0.49, 0.42 };
for (int e = 0; e < echoes3.Length; e++)
{
    var ec = MakeShip(18 + e, echo3Sc[e], __MAT_ECHO__);
    KeyShip3D(ec, echoes3[e][0], echoes3[e][1], echoes3[e][2], echoes3[e][3], echoes3[e][4], echoes3[e][5]);
    ec.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.3, 60.0 - 12.0 * e);
}
var ship3 = MakeShip(22, 0.7, __MAT_SHIP__);
KeyShip3D(ship3, __T3__, __X3__, __Y3__, __Z3__, __YAW3__, __PIT3__);

// ---------------------------------------------------------------- fades (act ends)
foreach (var fc in new[] { footA, footB, callout, dotA, dotB, decal, bg3, pathOv, ship2 })
    fc.Effect("opacity").Key("opacity", 2.35, 100.0).Key("opacity", 2.49, 0.0);

// ---------------------------------------------------------------- subtitles + title + scrim + bloom
var scrim = Sparky.Timeline.AddClip(imgScrim, 26, 0.0, 10.0);
scrim.Effect("transform").Set("mode3d", false);
string[] subs = {
    "01 / 1-POINT TRACKING  ·  CALLOUT PINNED TO MOVING FOOTAGE",
    "02 / 2-POINT TRACKING  ·  POSITION + ROTATION + SCALE LOCKED TO THE SIGN",
    "03 / 2D BEZIER MOTION PATH  ·  AUTO-ORIENT TO THE TANGENT",
    "04 / 3D BEZIER MOTION PATH  ·  FLY-THROUGH WITH AUTO-ORIENTATION" };
string[] subColors = { "#7FE0FF", "#FDE047", "#F9A8D4", "#86EFAC" };
for (int i = 0; i < 4; i++)
{
    var sub = Sparky.Timeline.AddText(subs[i], i * 2.5, 2.5, 27, size: 34, color: subColors[i], bold: true, font: "Ubuntu Sans");
    sub.Effect("transform").Set("mode3d", false).Set("position", 0.0, 43.0);
    sub.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.2, 100.0).Key("opacity", 2.3, 100.0).Key("opacity", 2.5, 0.0);
}
var title = Sparky.Timeline.AddText("2D TRACKING & MOTION PATHS", 0.0, 10.0, 28, size: 84, color: "#FFFFFF", bold: false, font: "Bebas Neue");
title.Effect("transform").Set("mode3d", false).Set("position", 0.0, -42.0);
title.Effect("opacity").Key("opacity", 0.0, 0.0).Key("opacity", 0.35, 100.0);

var glow = Sparky.Timeline.AddAdjustment(0.0, 10.0, 29);
glow.Effect("deepglow").Set("Threshold", 66.0).Set("Exposure", 24.0).Set("Radius", 60.0).Set("Chromatic", 8.0).Set("Core Weight", 30.0);
Log("populate done");
'''

    rep = {
        "__VID_A__": q(assets["vid_a"]), "__VID_B__": q(assets["vid_b"]), "__BLUEPRINT__": q(assets["blueprint"]),
        "__CALLOUT__": q(assets["callout"]), "__RING__": q(assets["ring"]), "__DECAL__": q(assets["decal"]),
        "__PATH2D__": q(assets["path2d"]), "__SHIP__": q(assets["ship"]), "__SCRIM__": q(assets["scrim"]),
        "__A0X__": f"{a0x:.3f}", "__A0Y__": f"{a0y:.3f}",
        "__GT1X__": cs_array(gt1x), "__GT1Y__": cs_array(gt1y),
        "__B0AX__": f"{ta[0]:.3f}", "__B0AY__": f"{ta[1]:.3f}", "__B0BX__": f"{ta[2]:.3f}", "__B0BY__": f"{ta[3]:.3f}",
        "__TAX__": cs_array(tr_ax), "__TAY__": cs_array(tr_ay), "__TBX__": cs_array(tr_bx), "__TBY__": cs_array(tr_by),
        "__ECHO2__": js_echo2(), "__T2__": cs_array(t2), "__X2__": cs_array(x2), "__Y2__": cs_array(y2), "__R2__": cs_array(r2),
        "__CRUMBS__": js_pts(crumbs), "__KNOTS__": js_pts(knots3), "__ECHO3__": js_echo3(),
        "__T3__": cs_array(t3), "__X3__": cs_array(x3), "__Y3__": cs_array(y3), "__Z3__": cs_array(z3),
        "__YAW3__": cs_array(yaw3), "__PIT3__": cs_array(pit3),
        "__MAT_FLOOR__": f"{float(MAT_FLOOR)}", "__MAT_GOLD__": f"{float(MAT_GOLD)}", "__MAT_MAGENTA__": f"{float(MAT_MAGENTA)}",
        "__MAT_SHIP__": f"{float(MAT_SHIP)}", "__MAT_ECHO__": f"{float(MAT_ECHO)}",
    }
    for k, v in rep.items():
        tpl = tpl.replace(k, v)
    return tpl


def tool_text(res):
    return "".join(c.get("text", "") for c in res.get("result", {}).get("content", []) if c.get("type") == "text")


def wait_ready(proc):
    deadline = time.monotonic() + 45.0
    while time.monotonic() < deadline:
        if proc.poll() is not None:
            raise RuntimeError(f"SparkyEdit exited early with code {proc.returncode}")
        try:
            res = mcp_call("state", {}, timeout=3)
            st, _ = json.JSONDecoder().raw_decode(tool_text(res))
            if st.get("editorReady") and st.get("projectOpen"):
                return
        except Exception:
            pass
        time.sleep(0.5)
    raise RuntimeError("SparkyEdit did not reach editorReady/projectOpen within 45s")


def contact_sheet(video, out_png, cols=3, rows=3):
    subprocess.run(["ffmpeg", "-y", "-loglevel", "error", "-i", video, "-vf", f"fps={cols * rows}/10,scale=640:-1,tile={cols}x{rows}", "-frames:v", "1", out_png], check=False)


def main():
    preview = "--preview" in sys.argv
    os.makedirs(CAPTURES_DIR, exist_ok=True)
    os.makedirs(ASSET_DIR, exist_ok=True)
    os.makedirs(PREVIEW_DIR, exist_ok=True)

    paths = {
        "blueprint": os.path.join(ASSET_DIR, "blueprint_bg.png"),
        "callout": os.path.join(ASSET_DIR, "callout.png"),
        "ring": os.path.join(ASSET_DIR, "track_point_ring.png"),
        "decal": os.path.join(ASSET_DIR, "decal.png"),
        "path2d": os.path.join(ASSET_DIR, "path2d_overlay.png"),
        "ship": os.path.join(ASSET_DIR, "ship.png"),
        "scrim": os.path.join(ASSET_DIR, "scrim.png"),
        "floor_tile": os.path.join(ASSET_DIR, "floor_tile.png"),
        "vid_a": os.path.join(ASSET_DIR, "track_drone_footage.mp4"),
        "vid_b": os.path.join(ASSET_DIR, "track_sign_footage.mp4"),
    }
    truth_cache = os.path.join(ASSET_DIR, "truth.json")
    if os.path.isfile(paths["vid_a"]) and os.path.isfile(paths["vid_b"]) and os.path.isfile(truth_cache) and "--regen" not in sys.argv:
        with open(truth_cache) as f:
            truth = json.load(f)
        print("Reusing synthetic footage", flush=True)
    else:
        print("=== Synthesising tracking footage ===", flush=True)
        _, _, truth = make_footage()
        with open(truth_cache, "w") as f:
            json.dump(truth, f)
    callout_png(paths["callout"])
    ring_png(paths["ring"])
    decal_png(paths["decal"])
    blueprint_bg(paths["blueprint"])
    path2d_overlay_png(paths["path2d"])
    ship_png(paths["ship"])
    scrim_png(paths["scrim"])
    grid_tile_png(paths["floor_tile"])
    write_empty_shell(paths["floor_tile"])

    lock = PROJECT_PATH + ".lock"
    if os.path.isfile(lock):
        os.remove(lock)

    env = dict(os.environ)
    env.setdefault("DOTNET_ROOT", os.path.expanduser("~/.dotnet"))
    env.setdefault("XDG_RUNTIME_DIR", f"/run/user/{os.getuid()}")
    env.setdefault("WAYLAND_DISPLAY", "wayland-0")
    if not env.get("DISPLAY"):
        import glob
        env["DISPLAY"] = ":0"
        auth = glob.glob(f"/run/user/{os.getuid()}/.mutter-Xwaylandauth.*")
        if auth and not env.get("XAUTHORITY"):
            env["XAUTHORITY"] = auth[0]
    proc = subprocess.Popen([EXE, PROJECT_PATH, f"--mcp-port={MCP_PORT}"], cwd=ROOT, env=env, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)

    try:
        wait_ready(proc)
        time.sleep(2.0)

        print(f"=== Populating {PROJECT_NAME} ===", flush=True)
        code = build_populate_script(paths, truth)
        with open(os.path.join(OUT_DIR, "populate.cs.txt"), "w", encoding="utf-8") as f:
            f.write(code)
        sc_res = mcp_call("script", {"code": code}, timeout=600)
        print(tool_text(sc_res) or json.dumps(sc_res, indent=2), flush=True)
        if sc_res.get("result", {}).get("isError"):
            raise RuntimeError("Populate script failed")

        save_res = mcp_call("export", {"action": "save"}, timeout=30)
        print("Save:", tool_text(save_res), flush=True)
        time.sleep(1.5)

        if preview:
            times = [0.3, 1.2, 2.3, 3.0, 3.9, 4.8, 5.6, 6.3, 7.1, 7.9, 8.7, 9.5]
            tiles = []
            for t in times:
                res = mcp_call("preview", {"kind": "timeline", "time": t, "max_width": 800}, timeout=120)
                got = False
                for item in res.get("result", {}).get("content", []):
                    data = item.get("data") or (item.get("source", {}) or {}).get("data")
                    if data:
                        p = os.path.join(PREVIEW_DIR, f"frame_{int(t * 10):03d}.png")
                        with open(p, "wb") as f:
                            f.write(base64.b64decode(data))
                        tiles.append(p)
                        got = True
                        break
                if not got:
                    print("No image in preview result:", json.dumps(res)[:400], flush=True)
            print("Preview frames:", len(tiles), flush=True)
            if tiles:
                imgs = [Image.open(p) for p in tiles]
                tw, th = imgs[0].size
                cols = 3
                rows = (len(imgs) + cols - 1) // cols
                sheet = Image.new("RGB", (tw * cols, th * rows))
                for i, im in enumerate(imgs):
                    sheet.paste(im, ((i % cols) * tw, (i // cols) * th))
                sheet.save(os.path.join(PREVIEW_DIR, "preview_sheet.png"))
                print("Sheet:", os.path.join(PREVIEW_DIR, "preview_sheet.png"), flush=True)
            return

        print("=== Rendering 60fps UI video ===", flush=True)
        ui_res = mcp_call("export", {"action": "ui_video", "start": 0.0, "end": 10.0, "fps": 60, "out_path": UI_OUT}, timeout=300)
        print(tool_text(ui_res), flush=True)
        if ui_res.get("result", {}).get("isError"):
            raise RuntimeError("UI video export failed")

        print("=== Rendering 60fps video export ===", flush=True)
        exported_name = f"{PROJECT_NAME}_VideoOnly_60fps.mp4"
        exported_src = os.path.expanduser(f"~/Documents/SparkyEdit/MCP Exports/{exported_name}")
        if os.path.isfile(exported_src):
            os.remove(exported_src)
        vid_res = mcp_call("export", {"action": "start", "filename": exported_name, "start": 0.0, "end": 10.0, "codec": "h264", "quality": "high", "include_audio": False}, timeout=30)
        print(tool_text(vid_res), flush=True)

        exp_deadline = time.monotonic() + 240.0
        while time.monotonic() < exp_deadline:
            time.sleep(1.0)
            st_obj, _ = json.JSONDecoder().raw_decode(tool_text(mcp_call("state", {}, timeout=15)))
            if not st_obj.get("exportRunning", True) and os.path.isfile(exported_src) and os.path.getsize(exported_src) > 0:
                print("Export finished:", exported_src, flush=True)
                break
        else:
            raise RuntimeError("Video export timed out after 240s")

        shutil.copy2(exported_src, VID_OUT)
        print("Saved:", UI_OUT, "and", VID_OUT, flush=True)
    finally:
        if proc.poll() is None:
            proc.terminate()
            try:
                proc.wait(timeout=5)
            except subprocess.TimeoutExpired:
                proc.kill()
                proc.wait()
        if os.path.isfile(lock):
            try:
                os.remove(lock)
            except OSError:
                pass

    if not preview:
        contact_sheet(VID_OUT, os.path.join(CAPTURES_DIR, "promo_08_video_only_60fps_sheet.png"))
        contact_sheet(UI_OUT, os.path.join(CAPTURES_DIR, "promo_08_ui_60fps_sheet.png"))


if __name__ == "__main__":
    main()
