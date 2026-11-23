"""Mirror of MotionBlurMotion.Measure (same formulas) checked against closed-form answers. Row-vector matrices, like System.Numerics."""
import numpy as np

def model(w, h, pos=(0,0,0), rot=0.0, scale=1.0, persp=None):
    S = np.diag([w*scale, h*scale, 1, 1]).astype(float)
    c, s = np.cos(rot), np.sin(rot)
    R = np.array([[c, s, 0, 0], [-s, c, 0, 0], [0, 0, 1, 0], [0, 0, 0, 1]])   # CreateRotationZ, row-vector
    T = np.eye(4); T[3, :3] = pos
    M = S @ R @ T
    if persp:
        P = np.eye(4); P[2, 3] = -1.0 / persp
        M = M @ P
    return M

def H3(m):
    return np.array([[m[0,0], -m[1,0], -.5*m[0,0] + .5*m[1,0] + m[3,0]],
                     [m[0,1], -m[1,1], -.5*m[0,1] + .5*m[1,1] + m[3,1]],
                     [m[0,3], -m[1,3], -.5*m[0,3] + .5*m[1,3] + m[3,3]]])
def ap(h, u, v):
    p = h @ np.array([u, v, 1.0]); return p[:2] / p[2]

def measure(prev, now, nxt, span):
    hN, ip, inn = H3(now), np.linalg.inv(H3(prev)), np.linalg.inv(H3(nxt))
    def vel(u, v):
        s = ap(hN, u, v); return (ap(ip, *s) - ap(inn, *s)) / span
    d = .25; c = vel(.5, .5)
    xp, xm, yp, ym = vel(.5+d, .5), vel(.5-d, .5), vel(.5, .5+d), vel(.5, .5-d)
    return np.array([c[0], c[1], (xp[0]-xm[0])/(2*d), (yp[0]-ym[0])/(2*d), (xp[1]-xm[1])/(2*d), (yp[1]-ym[1])/(2*d)])

W, Hh = 17.78, 10.0
# 1. still: no blur
m = model(W, Hh); assert np.allclose(measure(m, m, m, 2), 0)
# 2. slides right 0.5 world/frame: the pixel showed a point further RIGHT on the layer a frame ago => V.x = +0.5/W (toward the previous frame), V.y = 0, A = 0
f = lambda t: model(W, Hh, pos=(0.5*t, 0, 0))
r = measure(f(-1), f(0), f(1), 2); print("slide", r)
assert np.allclose(r, [0.5/W, 0, 0, 0, 0, 0], atol=1e-9)
# 3. slide up (+Y world = up on screen = smaller v): a frame ago the pixel showed a point higher on the layer (smaller v) => V.y = -0.5/Hh
g = lambda t: model(W, Hh, pos=(0, 0.5*t, 0)); r = measure(g(-1), g(0), g(1), 2); print("up", r)
assert np.allclose(r[:2], [0, -0.5/Hh], atol=1e-9)
# 4. spin about centre, 3 deg/frame: V = A (uv-.5), |A| ~ angle (rad) in uv, with aspect factor
th = np.radians(3)
s = lambda t: model(W, Hh, rot=th*t); r = measure(s(-1), s(0), s(1), 2); print("spin", r)
assert abs(r[0]) < 1e-9 and abs(r[1]) < 1e-9 and r[2] == r[2]
# a point at the right edge (u=1): moves along screen perpendicular, magnitude = th*0.5*W world => v-step = th*0.5*W/Hh
exp_vy = th * 0.5 * W / Hh
approx = r[4] * 0.5   # a10 * (u-0.5)
print("   right-edge dV/dv expected ~", exp_vy, "got", approx); assert abs(abs(approx) - exp_vy) < 1e-3
# 5. zoom: scale 1 -> 1.02/frame: a frame ago the pixel showed a point further from the centre => V = +0.02*(uv-.5) at first order
z = lambda t: model(W, Hh, scale=1 + 0.02*t); r = measure(z(-1), z(0), z(1), 2); print("zoom", r)
assert np.allclose(r[[2, 5]], 0.02, atol=1e-3) and abs(r[0]) < 1e-9
# 6. perspective (camera distance 12), object coming toward the camera 0.5/frame: finite, zoom-like
p = lambda t: model(W, Hh, pos=(0, 0, 0.5*t), persp=12.0); r = measure(p(-1), p(0), p(1), 2); print("dolly", r)
assert np.all(np.isfinite(r)) and r[2] > 0 and r[5] > 0
# 7. one sided difference at the clip start (prev == now): still sensible
r1 = measure(f(0), f(0), f(1), 1); assert np.allclose(r1[0], 0.5/W, atol=1e-9)
# 8. degenerate matrix is survived
bad = np.zeros((4, 4)); 
try:
    measure(bad, bad, bad, 2); raise SystemExit("should have failed")
except np.linalg.LinAlgError: print("degenerate -> singular (C# returns zeros)")
print("ALL OK")

# ---------------------------------------------------------------- PadOf (room the smear needs outside the picture), mirror of MotionBlurMotion.PadOf
import math
def pad_of(v, aspect, m):
    mode = int(v[0] + .5); amount = v[1]; angle = math.radians(v[2]); shutter = max(v[3], 0) / 360; cx, cy = v[4], v[5]
    minx, maxx, miny, maxy = 0, 1, 0, 1; anyp = False
    for i in range(32):
        f = (i % 8) / 8
        qx, qy = [(f, 0), (1, f), (1 - f, 1), (0, 1 - f)][i // 8]
        for k in range(-2, 3):
            t = k * .25
            if mode == 0:
                x = qx - math.cos(angle) * amount / 100 * t; y = qy + math.sin(angle) * aspect * amount / 100 * t
            elif mode == 1:
                kk = shutter * t; a, b, c, d = 1 + kk*m[2], kk*m[3], kk*m[4], 1 + kk*m[5]; det = a*d - b*c
                if abs(det) < 1e-6: continue
                rx, ry = qx - .5 - kk*m[0], qy - .5 - kk*m[1]
                x = .5 + (d*rx - b*ry)/det; y = .5 + (-c*rx + a*ry)/det
            elif mode == 2:
                sc = 1 + amount/100*t
                if sc < .2: continue
                x = cx + (qx - cx)/sc; y = cy + (qy - cy)/sc
            else:
                ang = math.radians(amount)*t; px, py = (qx-cx)*aspect, qy-cy
                x = cx + (px*math.cos(ang) + py*math.sin(ang))/aspect; y = cy + (-px*math.sin(ang) + py*math.cos(ang))
            anyp = True; minx, maxx, miny, maxy = min(minx, x), max(maxx, x), min(miny, y), max(maxy, y)
    if not anyp: return 0, 0
    px2, py2 = max(-minx, maxx - 1), max(-miny, maxy - 1)
    f2 = lambda p: 0 if p < .002 else min(p + .01, .75)
    return f2(px2), f2(py2)

asp = 16 / 9; z6 = [0] * 6
px, py = pad_of([0, 10, 0, 180, .5, .5], asp, z6);   print("direction 10% 0deg", px, py)
assert abs(px - (0.05 + .01)) < 1e-9 and py == 0
px, py = pad_of([0, 10, 90, 180, .5, .5], asp, z6);  print("direction 10% 90deg", px, py)
assert px == 0 and abs(py - (asp*0.05 + .01)) < 1e-9
px, py = pad_of([2, 20, 0, 180, .5, .5], asp, z6);   print("zoom 20%", px, py)
assert abs(px - ((0.5/0.9 - 0.5) + .01)) < 1e-9
px, py = pad_of([3, 10, 0, 180, .5, .5], asp, z6);   print("spin 10deg", px, py); assert px > 0 and py > 0
px, py = pad_of([1, 0, 0, 180, .5, .5], asp, [0.05, 0, 0, 0, 0, 0]); print("follow 0.05/frame", px, py)
assert abs(px - (0.05*0.25 + .01)) < 1e-9 and py == 0
px, py = pad_of([1, 0, 0, 180, .5, .5], asp, z6);    print("follow, still", px, py); assert (px, py) == (0, 0)
px, py = pad_of([0, 100, 0, 180, .5, .5], asp, z6);  print("direction 100%", px, py); assert abs(px - .51) < 1e-9
print("PAD OK")
