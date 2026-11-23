"""ContentMotion port checked against synthetic footage with a known answer (a big textured picture warped by a known field). Run: python3 tests/test_contentmotion.py"""
import numpy as np
from scipy.ndimage import gaussian_filter, map_coordinates
import contentmotion_ref as cm

rng = np.random.default_rng(7)
BIG = gaussian_filter(rng.random((1400, 2000)), 3) ; BIG = 255 * (BIG - BIG.min()) / (BIG.max() - BIG.min())
BIG += 40 * np.sin(np.arange(2000) / 90.0)[None, :]; BIG = np.clip(BIG, 0, 255)
W, H = 1024, 576   # a picture of this size is cut out of BIG

def frame(tu=0, tv=0, a=(0, 0, 0, 0), subject=None):
    """Picture at 'frame 1' given that frame 0 is the plain cut-out: content at x of prev sits at x + d(x) in cur, d/w = tu + a00 U + a01 V ..."""
    ys, xs = np.mgrid[0:H, 0:W].astype(np.float64)
    U = (xs + .5) / W - .5; V = (ys + .5) / H - .5
    # forward field d(x) -> cur(y) = prev(x) with y = x + d(x); invert by fixed point: x = y - d(x)
    sx, sy = xs.copy(), ys.copy()
    for _ in range(8):
        Ux = (sx + .5) / W - .5; Vx = (sy + .5) / H - .5
        sx = xs - W * (tu + a[0]*Ux + a[1]*Vx); sy = ys - H * (tv + a[2]*Ux + a[3]*Vx)
    img = map_coordinates(BIG, [sy + 300, sx + 400], order=3, mode='nearest')
    if subject: img[200:330, 300:450] = np.clip(img[200:330, 300:450][::-1] + 60, 0, 255)   # something moving on its own (different in both frames)
    return img.astype(np.float32)

prev = frame()
cases = {
    "pan right 3px/frame": dict(tu=3/256),
    "pan down-left":       dict(tu=-.012, tv=.007),
    "whip pan 5%":         dict(tu=.05),
    "zoom in 1.5%":        dict(a=(.015, 0, 0, .015)),
    "roll 1 deg":          dict(a=(0, -.0175*576/1024, .0175*1024/576, 0)),
}
bad = 0
for name, p in cases.items():
    cur = frame(**p)
    want = np.array([p.get('tu', 0), p.get('tv', 0), *p.get('a', (0, 0, 0, 0))])
    got, ok = cm.estimate(cm.shrink(prev), cm.shrink(cur))
    err = np.abs(got - want).max(); tol = max(3e-4, .06 * np.abs(want).max())
    good = ok and err < tol; bad += not good
    print(("ok  " if good else "FAIL"), f"{name:22s} want {np.round(want,4)} got {np.round(got,4)}")

# a subject moving on its own must not drag the answer away from the background
cur = frame(tu=3/256, subject=True); pv = prev.copy(); pv[200:330, 300:450] = np.clip(pv[200:330, 300:450] - 40, 0, 255)
got, ok = cm.estimate(cm.shrink(pv), cm.shrink(cur)); good = ok and abs(got[0] - 3/256) < 6e-4 and abs(got[1]) < 6e-4; bad += not good
print(("ok  " if good else "FAIL"), "pan + independent subject", np.round(got, 4))

# a cut (two unrelated pictures), a flash, a frozen picture, a flat picture
other = np.roll(BIG[::-1, ::-1], 123, 1)[300:300+H, 400:400+W].astype(np.float32)
for name, a, b, want_ok in [("cut", prev, other, False), ("flash", prev, np.clip(prev + 120, 0, 255), False), ("frozen", prev, prev, True), ("flat", np.full((H, W), 90, np.float32), np.full((H, W), 90, np.float32), True)]:
    got, ok = cm.estimate(cm.shrink(a), cm.shrink(b)); good = (ok == want_ok) and not np.any(got); bad += not good
    print(("ok  " if good else "FAIL"), f"{name:22s} ok={ok} zeros={not np.any(got)}")
print("\nall passed" if not bad else f"\n{bad} FAILED")
