#!/usr/bin/env python3
"""Generates the built-in utility texture pack Resources/EffectTextures/ (Stage 04 of the VFX unlock plan).

    python tools/gen_effect_textures.py                 write every folder
    python tools/gen_effect_textures.py bluenoise luts  write only these folders
    python tools/gen_effect_textures.py --list          print the folders, sizes and the GPU memory of each

Needs numpy and Pillow. Everything is procedural and seeded (numpy RandomState, no clock, no OS entropy), so the same numpy gives the same files; the output is committed.
Nothing here is copied from anywhere: the pack is generated, so it has no third party licence (see Resources/EffectTextures/LICENSES.md).

Folder          content                                                          format
bluenoise       4 slices 128x128 void-and-cluster blue noise                     8 bit gray
noise           4 slices 512x512 tileable: perlin, worley, fbm, curl (RG)        8 bit RGBA (curl: R,G = vector, B = length)
grain           8 slices 1024x1024 film grain (tileable, centred on 0.5)         8 bit gray
dust            6 slices 1024x1024 specks, hairs, scratches (bright on black)    8 bit gray
leaks           6 slices 512x288 light leak plates                               16 bit RGBA, kind "hdr", gain 4 (a file's 1.0 is 4 times white)
burns           4 slices 512x288 film burn plates                                16 bit RGBA, kind "hdr": R = burn time 0..1, G = fine detail, B = char
lensdirt        3 slices 1024x576 smudges, specks, fingerprint                   8 bit gray
bokeh           6 slices 128x128 aperture shapes                                 8 bit gray
luts            6 .cube grids of 33 (see LOOKS; slices in file name order)       text

The 16 bit PNGs are written here with zlib (Pillow cannot write 16 bit RGB), and read by SparkyEdit's own PngDecoder (Features/Panels/EffectsPanel/PngDecoder.cs).
"""
import struct
import sys
import zlib
from pathlib import Path

import numpy as np
from PIL import Image, ImageDraw, ImageFilter

ROOT = Path(__file__).resolve().parent.parent
OUT = ROOT / "Resources" / "EffectTextures"

TAU = 2.0 * np.pi


# ---------------------------------------------------------------------------------------------- writing

def write_gray8(path, a):
    """a: float 0..1 (H, W) -> 8 bit gray PNG"""
    img = Image.fromarray(np.clip(np.rint(a * 255.0), 0, 255).astype(np.uint8), "L")
    path.parent.mkdir(parents=True, exist_ok=True)
    img.save(path, optimize=True)


def write_rgba8(path, a):
    """a: float 0..1 (H, W, 4)"""
    img = Image.fromarray(np.clip(np.rint(a * 255.0), 0, 255).astype(np.uint8), "RGBA")
    path.parent.mkdir(parents=True, exist_ok=True)
    img.save(path, optimize=True)


def _chunk(kind, data):
    body = kind + data
    return struct.pack(">I", len(data)) + body + struct.pack(">I", zlib.crc32(body) & 0xFFFFFFFF)


def write_png16(path, a):
    """a: float 0..1 (H, W, 4) -> 16 bit RGBA PNG (filter 1 = Sub on every row)."""
    h, w, c = a.shape
    assert c == 4
    v = np.clip(np.rint(a * 65535.0), 0, 65535).astype(np.uint16)
    raw = v.astype(">u2").view(np.uint8).reshape(h, w * c * 2)
    bpp = c * 2
    filt = raw.copy()
    filt[:, bpp:] = (raw[:, bpp:].astype(np.int16) - raw[:, :-bpp].astype(np.int16)) & 0xFF
    rows = np.concatenate([np.ones((h, 1), np.uint8), filt], axis=1).tobytes()
    ihdr = struct.pack(">IIBBBBB", w, h, 16, 6, 0, 0, 0)
    data = b"\x89PNG\r\n\x1a\n" + _chunk(b"IHDR", ihdr) + _chunk(b"IDAT", zlib.compress(rows, 9)) + _chunk(b"IEND", b"")
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(data)


# ---------------------------------------------------------------------------------------------- noise helpers

def fade(t):
    return t * t * t * (t * (t * 6 - 15) + 10)


def perlin(h, w, cells_y, cells_x, rs, tile=True):
    """Gradient noise over a (h, w) image with cells_y x cells_x lattice cells. tile: the lattice wraps, so the image repeats without a seam."""
    gy = cells_y + (0 if tile else 1)
    gx = cells_x + (0 if tile else 1)
    ang = rs.rand(gy, gx) * TAU
    gxv, gyv = np.cos(ang), np.sin(ang)
    ys = (np.arange(h) + 0.5) / h * cells_y
    xs = (np.arange(w) + 0.5) / w * cells_x
    y0 = np.floor(ys).astype(int)
    x0 = np.floor(xs).astype(int)
    fy = (ys - y0)[:, None]
    fx = (xs - x0)[None, :]
    y1, x1 = y0 + 1, x0 + 1
    if tile:
        y0m, y1m, x0m, x1m = y0 % gy, y1 % gy, x0 % gx, x1 % gx
    else:
        y0m, y1m, x0m, x1m = y0, y1, x0, x1

    def corner(yi, xi, dy, dx):
        return gxv[yi[:, None], xi[None, :]] * dx + gyv[yi[:, None], xi[None, :]] * dy

    n00 = corner(y0m, x0m, fy, fx)
    n10 = corner(y0m, x1m, fy, fx - 1)
    n01 = corner(y1m, x0m, fy - 1, fx)
    n11 = corner(y1m, x1m, fy - 1, fx - 1)
    u, v = fade(fx), fade(fy)
    return (n00 * (1 - u) + n10 * u) * (1 - v) + (n01 * (1 - u) + n11 * u) * v


def fbm(h, w, base, octaves, rs, tile=True, gain=0.5):
    total = np.zeros((h, w))
    amp = 1.0
    cells = base
    for _ in range(octaves):
        total += amp * perlin(h, w, cells, cells, rs, tile)
        amp *= gain
        cells *= 2
    return total


def normalize01(a, lo=0.5, hi=99.5):
    l, u = np.percentile(a, [lo, hi])
    return np.clip((a - l) / max(u - l, 1e-9), 0.0, 1.0)


def rank_uniform(a):
    """Histogram equalisation: the values become uniform in 0..1 (rank / count), so 'burn progress p' burns exactly the fraction p of the picture."""
    order = np.argsort(a.reshape(-1), kind="stable")
    r = np.empty(order.size)
    r[order] = (np.arange(order.size) + 0.5) / order.size
    return r.reshape(a.shape)


def worley(size, cells, rs):
    pts = rs.rand(cells, cells, 2)
    ys, xs = np.mgrid[0:size, 0:size]
    py = (ys + 0.5) / size * cells
    px = (xs + 0.5) / size * cells
    cy = np.floor(py).astype(int)
    cx = np.floor(px).astype(int)
    best = np.full((size, size), 1e9)
    for dy in (-1, 0, 1):
        for dx in (-1, 0, 1):
            ny, nx = cy + dy, cx + dx
            p = pts[ny % cells, nx % cells]
            d = np.hypot(ny + p[..., 0] - py, nx + p[..., 1] - px)
            best = np.minimum(best, d)
    return best


def lowpass_periodic(white, sigma_px):
    """Gaussian blur by FFT: the result tiles."""
    h, w = white.shape
    fy = np.fft.fftfreq(h)[:, None]
    fx = np.fft.fftfreq(w)[None, :]
    k = np.exp(-2.0 * (np.pi * sigma_px) ** 2 * (fx * fx + fy * fy))
    return np.real(np.fft.ifft2(np.fft.fft2(white) * k))


# ---------------------------------------------------------------------------------------------- bluenoise

def blue_noise(n, seed, sigma=1.5, initial=0.1):
    """Void-and-cluster (Ulichney). Returns ranks 0..n*n-1 as an (n, n) array; rank / (n*n) is blue noise with a flat histogram. Wraps around."""
    rs = np.random.RandomState(seed)
    total = n * n
    ys, xs = np.mgrid[0:n, 0:n]
    dy = np.minimum(ys, n - ys)
    dx = np.minimum(xs, n - xs)
    kernel = np.exp(-(dx * dx + dy * dy) / (2.0 * sigma * sigma))  # centred on (0, 0), wraps

    def energy_of(binary):
        return np.real(np.fft.ifft2(np.fft.fft2(binary.astype(float)) * np.fft.fft2(kernel)))

    count = int(total * initial)
    binary = np.zeros(total, bool)
    binary[rs.permutation(total)[:count]] = True
    binary = binary.reshape(n, n)
    energy = energy_of(binary)

    def put(y, x, sign):
        nonlocal energy
        energy += sign * np.roll(kernel, (y, x), (0, 1))

    def tightest():
        e = np.where(binary, energy, -np.inf)
        i = int(np.argmax(e))
        return divmod(i, n)

    def largest_void():
        e = np.where(binary, np.inf, energy)
        i = int(np.argmin(e))
        return divmod(i, n)

    # relax the random start: move the tightest cluster point into the largest void until they coincide
    for _ in range(total):
        cy, cx = tightest()
        binary[cy, cx] = False
        put(cy, cx, -1.0)
        vy, vx = largest_void()
        if (vy, vx) == (cy, cx):
            binary[cy, cx] = True
            put(cy, cx, 1.0)
            break
        binary[vy, vx] = True
        put(vy, vx, 1.0)

    rank = np.zeros((n, n), np.int64)
    work = binary.copy()
    # phase 1: remove the tightest cluster points one by one: they get ranks count-1 .. 0
    keep_energy = energy.copy()
    keep_binary = binary.copy()
    for r in range(count - 1, -1, -1):
        cy, cx = tightest()
        rank[cy, cx] = r
        binary[cy, cx] = False
        put(cy, cx, -1.0)
    # phase 2 + 3: starting again from the relaxed pattern, add the largest void until every pixel is set: ranks count .. total-1
    binary = keep_binary
    energy = keep_energy
    for r in range(count, total):
        vy, vx = largest_void()
        rank[vy, vx] = r
        binary[vy, vx] = True
        put(vy, vx, 1.0)
    del work
    return rank


def gen_bluenoise():
    for i in range(4):
        rank = blue_noise(128, 1000 + i)
        write_gray8(OUT / "bluenoise" / ("%02d.png" % i), (rank + 0.5) / rank.size)


# ---------------------------------------------------------------------------------------------- noise

def gen_noise():
    size = 512
    rs = np.random.RandomState(2024)
    perl = normalize01(perlin(size, size, 8, 8, rs))
    wor = 1.0 - np.clip(worley(size, 10, rs) / 0.9, 0, 1)
    fb = normalize01(fbm(size, size, 4, 6, rs))
    psi = fbm(size, size, 3, 5, np.random.RandomState(77))
    dpsi_dy = (np.roll(psi, -1, 0) - np.roll(psi, 1, 0)) * 0.5
    dpsi_dx = (np.roll(psi, -1, 1) - np.roll(psi, 1, 1)) * 0.5
    cu, cv = dpsi_dy, -dpsi_dx
    m = max(np.abs(cu).max(), np.abs(cv).max())
    length = np.hypot(cu, cv) / (np.hypot(cu, cv).max())

    def gray(v):
        return np.stack([v, v, v, np.ones_like(v)], axis=-1)

    names = ["00_perlin", "01_worley", "02_fbm", "03_curl"]
    slices = [gray(perl), gray(wor), gray(fb), np.stack([0.5 + 0.5 * cu / m, 0.5 + 0.5 * cv / m, length, np.ones_like(length)], axis=-1)]
    for n, s in zip(names, slices):
        write_rgba8(OUT / "noise" / (n + ".png"), s)


# ---------------------------------------------------------------------------------------------- grain

def gen_grain():
    size = 1024
    for i in range(8):
        rs = np.random.RandomState(300 + i)
        white = rs.randn(size, size)
        fine = lowpass_periodic(white, 0.65)
        clump = lowpass_periodic(rs.randn(size, size), 1.7)
        g = 0.62 * fine / fine.std() + 0.38 * clump / clump.std()
        g /= g.std()
        write_gray8(OUT / "grain" / ("%02d.png" % i), np.clip(0.5 + 0.125 * g, 0, 1))


# ---------------------------------------------------------------------------------------------- dust

def gen_dust():
    size = 1024
    ss = 2
    S = size * ss
    for i in range(6):
        rs = np.random.RandomState(500 + i)
        img = Image.new("L", (S, S), 0)
        d = ImageDraw.Draw(img)
        for _ in range(180 + 40 * (i % 3)):  # specks
            x, y = rs.rand(2) * S
            r = float(np.clip(np.exp(rs.randn() * 0.55) * 1.6, 0.8, 9.0)) * ss * 0.5
            b = int(rs.randint(110, 256))
            d.ellipse([x - r, y - r * (0.6 + 0.4 * rs.rand()), x + r, y + r], fill=b)
        for _ in range(3 + (i % 3)):  # hairs: a curved thin line
            p0 = rs.rand(2) * S
            ang = rs.rand() * TAU
            length = (60 + rs.rand() * 260) * ss
            p3 = p0 + length * np.array([np.cos(ang), np.sin(ang)])
            bend = (rs.rand(2) - 0.5) * length * 0.7
            p1 = p0 + (p3 - p0) * 0.33 + bend
            p2 = p0 + (p3 - p0) * 0.66 - bend * 0.6
            t = np.linspace(0, 1, 120)[:, None]
            pts = (1 - t) ** 3 * p0 + 3 * (1 - t) ** 2 * t * p1 + 3 * (1 - t) * t ** 2 * p2 + t ** 3 * p3
            d.line([tuple(p) for p in pts], fill=int(rs.randint(170, 240)), width=int(1 + rs.randint(0, 2)) * ss // 2 + 1)
        for _ in range(2 + (i % 4)):  # scratches: long, nearly vertical
            x = rs.rand() * S
            y0 = rs.rand() * S * 0.7
            length = (180 + rs.rand() * 700) * ss
            pts, xx = [], x
            for y in np.linspace(y0, min(S, y0 + length), 40):
                xx += (rs.rand() - 0.5) * 1.6
                pts.append((xx, y))
            d.line(pts, fill=int(rs.randint(80, 200)), width=ss // 2 + 1)
        img = img.filter(ImageFilter.GaussianBlur(0.6 * ss)).resize((size, size), Image.LANCZOS)
        write_gray8(OUT / "dust" / ("%02d.png" % i), np.asarray(img, np.float64) / 255.0)


# ---------------------------------------------------------------------------------------------- leaks (HDR)

LEAK_GAIN = 4.0
LEAK_COLORS = [(1.0, 0.32, 0.04), (1.0, 0.10, 0.16), (1.0, 0.62, 0.08), (0.92, 0.08, 0.48), (1.0, 0.78, 0.30), (0.95, 0.30, 0.02)]


def gen_leaks():
    w, h = 512, 288
    yy, xx = np.mgrid[0:h, 0:w]
    u = (xx + 0.5) / w
    v = (yy + 0.5) / h
    aspect = w / h
    for i in range(6):
        rs = np.random.RandomState(700 + i)
        warp_x = perlin(h, w, 3, 3, rs, tile=False) * 0.06
        warp_y = perlin(h, w, 3, 3, rs, tile=False) * 0.06
        uu = u + warp_x
        vv = v + warp_y
        light = np.zeros((h, w, 3))
        for k in range(4 + (i % 3)):
            # centres sit near or beyond an edge: a leak comes IN from the side of the frame
            side = rs.randint(0, 4)
            cx = [-0.05, 1.05, rs.rand(), rs.rand()][side] + (rs.rand() - 0.5) * 0.2
            cy = [rs.rand(), rs.rand(), -0.05, 1.05][side] + (rs.rand() - 0.5) * 0.2
            rx = 0.20 + rs.rand() * 0.35
            ry = 0.20 + rs.rand() * 0.45
            th = rs.rand() * np.pi
            dx = (uu - cx) * aspect
            dy = vv - cy
            ca, sa = np.cos(th), np.sin(th)
            qx = (dx * ca + dy * sa) / (rx * aspect * 0.8)
            qy = (-dx * sa + dy * ca) / ry
            q = qx * qx + qy * qy
            col = np.array(LEAK_COLORS[rs.randint(0, len(LEAK_COLORS))])
            amp = 0.9 + rs.rand() * 1.3
            light += amp * np.exp(-q)[..., None] * col
            light += (0.9 + rs.rand() * 0.9) * np.exp(-q * 6.0)[..., None] * np.array([1.0, 0.85, 0.6])  # hot core
        light += 0.12 * np.exp(-((vv - rs.rand()) * 7.0) ** 2)[..., None] * np.array([1.0, 0.4, 0.15])  # a faint horizontal streak
        plate = np.clip(light / LEAK_GAIN, 0.0, 1.0)  # the host multiplies the file by gain 4 on load
        write_png16(OUT / "leaks" / ("%02d.png" % i), np.concatenate([plate, np.ones((h, w, 1))], axis=-1))


# ---------------------------------------------------------------------------------------------- burns (HDR)

def gen_burns():
    w, h = 512, 288
    yy, xx = np.mgrid[0:h, 0:w]
    u = (xx + 0.5) / w
    v = (yy + 0.5) / h
    for i in range(4):
        rs = np.random.RandomState(900 + i)
        low = fbm(h, w, 3, 5, rs, tile=False)
        warp = perlin(h, w, 2, 3, rs, tile=False)
        # a burn starts at a few points near the edge and spreads: distance to the nearest start, bent by noise
        starts = [(rs.rand(), rs.choice([-0.02, 1.02])) for _ in range(2 + i % 2)]
        dist = np.full((h, w), 9.0)
        for sy, sx in starts:
            dist = np.minimum(dist, np.hypot((u - sx) * (w / h), v - sy))
        field = 0.55 * normalize01(low) + 0.45 * normalize01(dist + 0.25 * warp)
        t = rank_uniform(field)  # 0 = burns first, 1 = last, uniform
        detail = normalize01(fbm(h, w, 12, 4, np.random.RandomState(950 + i), tile=False))
        char = normalize01(fbm(h, w, 5, 4, np.random.RandomState(980 + i), tile=False))
        plate = np.stack([t, detail, char, np.ones_like(t)], axis=-1)
        write_png16(OUT / "burns" / ("%02d.png" % i), plate)


# ---------------------------------------------------------------------------------------------- lens dirt

def gen_lensdirt():
    w, h = 1024, 576
    yy, xx = np.mgrid[0:h, 0:w]
    # 0: smudges
    rs = np.random.RandomState(1100)
    sm = np.zeros((h, w))
    for _ in range(26):
        cx, cy = rs.rand() * w, rs.rand() * h
        rx, ry = 40 + rs.rand() * 130, 25 + rs.rand() * 90
        th = rs.rand() * np.pi
        dx, dy = xx - cx, yy - cy
        qx = (dx * np.cos(th) + dy * np.sin(th)) / rx
        qy = (-dx * np.sin(th) + dy * np.cos(th)) / ry
        sm += (0.15 + rs.rand() * 0.5) * np.exp(-(qx * qx + qy * qy) * 1.6)
    sm *= 0.55 + 0.45 * normalize01(fbm(h, w, 6, 4, rs, tile=False))
    sm = sm / sm.max() * 0.9
    write_gray8(OUT / "lensdirt" / "00_smudges.png", sm)
    # 1: specks with a faint halo
    rs = np.random.RandomState(1101)
    sp = np.zeros((h, w))
    for _ in range(420):
        cx, cy = rs.rand() * w, rs.rand() * h
        r = float(np.clip(np.exp(rs.randn() * 0.6) * 2.2, 0.8, 11.0))
        d2 = ((xx - cx) ** 2 + (yy - cy) ** 2) / (r * r)
        sp += (0.35 + rs.rand() * 0.65) * (np.exp(-d2 * 2.0) + 0.12 * np.exp(-d2 * 0.25))
    for _ in range(5):  # a few fibres
        x0, y0 = rs.rand() * w, rs.rand() * h
        ang = rs.rand() * TAU
        for t in np.linspace(0, 1, 160):
            px = x0 + np.cos(ang) * t * 120 + np.sin(t * 6 + _) * 6
            py = y0 + np.sin(ang) * t * 120
            sp += 0.5 * np.exp(-((xx - px) ** 2 + (yy - py) ** 2) / 1.6)
    sp = np.clip(sp, 0, 1) * 0.95
    write_gray8(OUT / "lensdirt" / "01_specks.png", sp)
    # 2: a fingerprint
    rs = np.random.RandomState(1102)
    cx, cy = 640.0, 330.0
    dx, dy = (xx - cx) / 1.0, (yy - cy) / 1.35
    r = np.hypot(dx, dy)
    warp = 14.0 * normalize01(fbm(h, w, 3, 3, rs, tile=False)) + 0.04 * r * np.sin(np.arctan2(dy, dx) * 3)
    ridges = 0.5 + 0.5 * np.cos((r + warp) * 0.62)
    mask = np.exp(-(r / 150.0) ** 2.2)
    fp = ridges * mask * (0.55 + 0.45 * normalize01(fbm(h, w, 10, 3, rs, tile=False)))
    smear = np.asarray(Image.fromarray(np.clip(mask * 255, 0, 255).astype(np.uint8)).filter(ImageFilter.GaussianBlur(18)), np.float64) / 255.0
    write_gray8(OUT / "lensdirt" / "02_fingerprint.png", np.clip(0.8 * fp + 0.25 * smear, 0, 1) * 0.9)


# ---------------------------------------------------------------------------------------------- bokeh

def polygon_sdf(x, y, sides, apothem):
    ang = np.arctan2(y, x)
    sector = TAU / sides
    local = np.mod(ang + sector / 2.0, sector) - sector / 2.0
    return np.hypot(x, y) * np.cos(local) - apothem


def gen_bokeh():
    n = 128
    ss = 4
    N = n * ss
    c = (np.arange(N) + 0.5) / N * 2.0 - 1.0
    x, y = np.meshgrid(c, c)
    shapes = {}
    shapes["00_circle"] = np.hypot(x, y) - 0.88
    shapes["01_hexagon"] = polygon_sdf(x, y, 6, 0.80)
    r = 0.07
    shapes["02_octagon"] = polygon_sdf(x, y, 8, 0.86 - r) - r
    shapes["03_cateye"] = np.maximum(np.hypot(x - 0.42, y * 0.8) - 0.80, np.hypot(x + 0.42, y * 0.8) - 0.80) - 0.0
    ang = np.arctan2(y, x)
    star_r = 0.38 + 0.50 * (0.5 + 0.5 * np.cos(5 * ang)) ** 1.6
    shapes["04_star"] = np.hypot(x, y) - star_r
    shapes["05_oval"] = np.hypot(x / 0.92, y / 0.46) - 0.95 * 0.92 / 0.92 * 0.95
    for name, sd in shapes.items():
        edge = 1.6 / N * 2.0 * ss  # soft edge about one output pixel wide
        inside = np.clip(0.5 - sd / edge, 0.0, 1.0)
        rim = np.clip(1.0 - (-sd) / 0.16, 0.0, 1.0) * inside  # a brighter rim, like a real aperture
        v = inside * (0.62 + 0.38 * rim)
        small = v.reshape(n, ss, n, ss).mean(axis=(1, 3))
        write_gray8(OUT / "bokeh" / (name + ".png"), small)


# ---------------------------------------------------------------------------------------------- LUT looks

def _luma(c):
    return 0.2126 * c[..., 0] + 0.7152 * c[..., 1] + 0.0722 * c[..., 2]


def _smooth_curve(x, amount):
    """x + amount * (smoothstep(x) - x): an S curve, 0 -> 0, 1 -> 1, no kinks. amount 0 = identity."""
    s = x * x * (3.0 - 2.0 * x)
    return x + amount * (s - x)


def _sat(c, s):
    """s in 0..1 only: mixing towards the luma never leaves 0..1, so there is no clipping kink inside the cube."""
    l = _luma(c)[..., None]
    return l + (c - l) * s


def _tint(c, shadow_exp, high_exp):
    """Per channel exponents (below 1 = brighter, above 1 = darker) blended by luma: 0 and 1 stay put, the curve is smooth."""
    l = _luma(c)[..., None]
    ws = (1.0 - l) ** 2
    wh = l ** 2
    e = 1.0 + ws * (np.array(shadow_exp) - 1.0) + wh * (np.array(high_exp) - 1.0)
    return np.power(np.maximum(c, 0.0), e)


def _lift(c, lo, hi):
    return lo + c * (hi - lo)


LOOKS = {
    # name: function of display RGB (..., 3) in 0..1 -> display RGB in 0..1. Smooth everywhere (no clamps inside the cube), so 33 grid points reproduce them within 1/255.
    "bleachbypass": lambda c: _sat(_smooth_curve(c, 0.85), 0.55),
    "coldnight": lambda c: _lift(_sat(_tint(np.power(c, 1.12), (1.15, 1.0, 0.86), (1.05, 1.0, 0.92)), 0.85), 0.01, 1.0),
    "fadedprint": lambda c: _tint(_sat(_lift(_smooth_curve(c, 0.15), 0.08, 0.93), 0.82), (0.97, 1.0, 1.03), (0.97, 1.0, 1.04)),
    "monocontrast": lambda c: np.repeat(_smooth_curve(_luma(c), 0.95)[..., None], 3, axis=-1),
    "tealorange": lambda c: _sat(_tint(_smooth_curve(c, 0.45), (1.22, 0.96, 0.82), (0.84, 1.0, 1.28)), 0.95),
    "warmfilm": lambda c: _lift(_tint(_sat(_smooth_curve(c, 0.35), 0.92), (1.04, 0.98, 1.0), (0.93, 0.99, 1.16)), 0.02, 0.985),
}

LUT_GRID = 33


def lut_table(name, n=LUT_GRID):
    """The LUT as an (n, n, n, 3) array indexed [b][g][r]."""
    g = np.linspace(0.0, 1.0, n)
    b, gg, r = np.meshgrid(g, g, g, indexing="ij")
    rgb = np.stack([r, gg, b], axis=-1)
    return np.clip(LOOKS[name](rgb), 0.0, 1.0)


def write_cube(path, name, n=LUT_GRID):
    t = lut_table(name, n)
    lines = ["# Sparky built-in look '%s': generated by tools/gen_effect_textures.py from an analytic transform (CC0)" % name,
             'TITLE "%s"' % name, "LUT_3D_SIZE %d" % n, "DOMAIN_MIN 0.0 0.0 0.0", "DOMAIN_MAX 1.0 1.0 1.0"]
    for b in range(n):
        for g in range(n):
            for r in range(n):  # red runs fastest
                v = t[b, g, r]
                lines.append("%.6f %.6f %.6f" % (v[0], v[1], v[2]))
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text("\n".join(lines) + "\n", encoding="ascii", newline="\n")


def gen_luts():
    for name in LOOKS:
        write_cube(OUT / "luts" / (name + ".cube"), name)


# ---------------------------------------------------------------------------------------------- licences

LICENSES = """# Licences of Resources/EffectTextures

Every folder below is GENERATED by `tools/gen_effect_textures.py` (numpy + Pillow, fixed seeds) from procedural noise, geometry and analytic colour transforms. No photograph, footage, scan or
third party image was used, so there is nothing to attribute: the generated files are released under CC0 1.0 (public domain dedication, https://creativecommons.org/publicdomain/zero/1.0/).

| Folder | Content |
|---|---|
| `bluenoise` | void-and-cluster blue noise (Ulichney 1993, an algorithm, not an image) |
| `noise` | tileable Perlin, Worley, fBm and curl noise |
| `grain` | filtered gaussian noise tiles |
| `dust` | drawn specks, hairs and scratches |
| `leaks` | procedural light leak plates (16 bit linear light, a file's 1.0 means 4 times white: use `"gain": 4`) |
| `burns` | procedural film burn plates (16 bit: R = burn time, G = fine detail, B = char) |
| `lensdirt` | procedural smudges, specks and a fingerprint |
| `bokeh` | aperture shapes from distance functions |
| `luts` | `.cube` looks computed from analytic transforms |

`paper` (the crumpled paper plates of the Paper effect) is NOT part of this generated pack: it is the footage described in `tools/make_paper_frames.py` and keeps its own terms.
"""


def write_licenses():
    OUT.mkdir(parents=True, exist_ok=True)
    (OUT / "LICENSES.md").write_text(LICENSES, encoding="utf-8", newline="\n")


STEPS = {
    "bluenoise": gen_bluenoise,
    "noise": gen_noise,
    "grain": gen_grain,
    "dust": gen_dust,
    "leaks": gen_leaks,
    "burns": gen_burns,
    "lensdirt": gen_lensdirt,
    "bokeh": gen_bokeh,
    "luts": gen_luts,
}

# slices, width, height, channels, bytes per value (16 bit float sets are stored as halves), mip chain (4/3)
GPU_LAYOUT = {
    "bluenoise": (4, 128, 128, 1, 1, True),
    "noise": (4, 512, 512, 4, 1, True),
    "grain": (8, 1024, 1024, 1, 1, True),
    "dust": (6, 1024, 1024, 1, 1, True),
    "leaks": (6, 512, 288, 4, 2, True),
    "burns": (4, 512, 288, 4, 2, True),
    "lensdirt": (3, 1024, 576, 1, 1, True),
    "bokeh": (6, 128, 128, 1, 1, True),
    "luts": (6, LUT_GRID * LUT_GRID, LUT_GRID, 4, 2, False),
}


def gpu_bytes(folder):
    s, w, h, c, b, mips = GPU_LAYOUT[folder]
    return int(s * w * h * c * b * (4.0 / 3.0 if mips else 1.0))


def main(argv):
    if "--list" in argv:
        total = 0
        for k in STEPS:
            total += gpu_bytes(k)
            print("%-9s %7.2f MB GPU" % (k, gpu_bytes(k) / 1048576.0))
        print("%-9s %7.2f MB GPU (all loaded at once)" % ("total", total / 1048576.0))
        return 0
    wanted = [a for a in argv if not a.startswith("-")] or list(STEPS)
    for name in wanted:
        if name not in STEPS:
            print("unknown folder", name, "(one of: %s)" % ", ".join(STEPS))
            return 2
        STEPS[name]()
        print("wrote", name)
    write_licenses()
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
