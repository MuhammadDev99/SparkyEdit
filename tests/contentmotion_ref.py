"""Line-for-line numpy port of PlaybackPipeline/SceneComposition/ContentMotion.cs (keep the two, and the constants, in step)."""
import numpy as np

ANALYSIS_WIDTH = 256; MIN_COARSE_WIDTH = 24; MAX_LEVELS = 5; SEARCH_RADIUS = 6
CUT_ERROR = 18.0; GAIN_NEEDED = 0.92; FLOOR = 0.0004; MAX_T = 0.5; MAX_A = 1.0

def iterations_for(level):
    return 2 if level == 0 else 3 if level == 1 else 6

def shrink(luma, width=ANALYSIS_WIDTH):
    h, w = luma.shape
    f = max(1, int(round(w / width)))
    sw, sh = max(1, w // f), max(1, h // f)
    return luma[:sh*f, :sw*f].astype(np.float32).reshape(sh, f, sw, f).mean(axis=(1, 3))

def pyramid(img):
    lv = [img]
    while len(lv) < MAX_LEVELS:
        t = lv[-1]; h, w = t.shape
        if w // 2 < MIN_COARSE_WIDTH or h // 2 < 8: break
        t = t[:h//2*2, :w//2*2]
        lv.append(0.25 * (t[0::2, 0::2] + t[0::2, 1::2] + t[1::2, 0::2] + t[1::2, 1::2]))
    return lv

def warp_coords(h, w, p):
    ys, xs = np.mgrid[0:h, 0:w].astype(np.float32)
    U = (xs + .5) / w - .5; V = (ys + .5) / h - .5
    return xs + w * (p[0] + p[2]*U + p[3]*V), ys + h * (p[1] + p[4]*U + p[5]*V), U, V

def sample(img, x, y):
    h, w = img.shape
    ok = (x >= 0) & (x <= w - 1) & (y >= 0) & (y <= h - 1)
    xc = np.minimum(np.where(ok, x, 0), w - 1.0001); yc = np.minimum(np.where(ok, y, 0), h - 1.0001)
    x0 = xc.astype(int); y0 = yc.astype(int); fx = xc - x0; fy = yc - y0
    v = (img[y0, x0]*(1-fx)*(1-fy) + img[y0, x0+1]*fx*(1-fy) + img[y0+1, x0]*(1-fx)*fy + img[y0+1, x0+1]*fx*fy)
    return v, ok

def gradients(img):
    gx = np.empty_like(img); gy = np.empty_like(img)
    gx[:, 1:-1] = .5*(img[:, 2:] - img[:, :-2]); gx[:, 0] = img[:, 1] - img[:, 0]; gx[:, -1] = img[:, -1] - img[:, -2]
    gy[1:-1] = .5*(img[2:] - img[:-2]); gy[0] = img[1] - img[0]; gy[-1] = img[-1] - img[-2]
    return gx, gy

def mean_abs_error(prev, cur, p, margin):
    h, w = prev.shape
    wx, wy, _, _ = warp_coords(h, w, p)
    s, ok = sample(cur, wx, wy)
    if margin > 0:
        m = np.zeros_like(ok); m[margin:h-margin, margin:w-margin] = True; ok = ok & m
    if ok.sum() < .25 * w * h: return np.inf
    return float(np.abs(s - prev)[ok].mean())

def search_slide(prev, cur):
    h, w = prev.shape; best = np.inf; bx = by = 0
    for sy in range(-SEARCH_RADIUS, SEARCH_RADIUS+1):
        for sx in range(-SEARCH_RADIUS, SEARCH_RADIUS+1):
            x0, x1 = max(0, -sx), min(w, w - sx); y0, y1 = max(0, -sy), min(h, h - sy)
            if x1 - x0 < w//2 or y1 - y0 < h//2: continue
            e = np.abs(prev[y0:y1, x0:x1] - cur[y0+sy:y1+sy, x0+sx:x1+sx]).mean() + 1e-4*(abs(sx)+abs(sy))
            if e < best: best, bx, by = e, sx, sy
    return bx / w, by / h

def refine_level(prev, cur, p, iterations):
    h, w = prev.shape; gx, gy = gradients(cur)
    for _ in range(iterations):
        wx, wy, U, V = warp_coords(h, w, p)
        s, ok1 = sample(cur, wx, wy); a, ok2 = sample(gx, wx, wy); b, ok3 = sample(gy, wx, wy)
        ok = ok1 & ok2 & ok3
        if ok.sum() < .25 * w * h: break
        r = (s - prev)[ok]; a = a[ok]; b = b[ok]; u = U[ok]; v = V[ok]
        sigma = max(1.4826 * np.median(np.abs(r)), 1.5); c = 4.685 * sigma
        keep = np.abs(r) < c
        t = r[keep] / c; wt = (1 - t*t)**2
        J = np.stack([a*w, b*h, a*w*u, a*w*v, b*h*u, b*h*v], 1)[keep].astype(np.float64)
        H = (J * wt[:, None]).T @ J; g = (J * wt[:, None]).T @ r[keep]
        H += np.eye(6) * 1e-6 * max(1.0, np.trace(H)/6)
        try: dp = np.linalg.solve(H, -g)
        except np.linalg.LinAlgError: break
        if not np.all(np.isfinite(dp)): break
        p += dp
        if max(abs(dp[:2])) < 2e-5 and max(abs(dp[2:])) < 2e-5: break

def estimate(prev, cur):
    h, w = prev.shape; out = np.zeros(6)
    if w < 16 or h < 16: return out, False
    pp, pc = pyramid(prev), pyramid(cur); n = min(len(pp), len(pc)); zero = np.zeros(6)
    e0 = mean_abs_error(pp[0], pc[0], zero, 0)
    if not np.isfinite(e0): return out, False
    if e0 < .6: return out, True
    p = np.zeros(6); p[0], p[1] = search_slide(pp[n-1], pc[n-1])
    for lv in range(n-1, -1, -1): refine_level(pp[lv], pc[lv], p, iterations_for(lv))
    e1 = mean_abs_error(pp[0], pc[0], p, 2); e0m = mean_abs_error(pp[0], pc[0], zero, 2)
    if not np.all(np.isfinite(p)) or not np.isfinite(e1) or not np.isfinite(e0m): return out, False
    if e1 > CUT_ERROR or e1 > GAIN_NEEDED * e0m: return out, False
    if abs(p[0]) > MAX_T or abs(p[1]) > MAX_T or np.abs(p[2:]).max() > MAX_A: return out, False
    if np.abs(p).max() < FLOOR: return out, True
    return p.astype(np.float32), True
