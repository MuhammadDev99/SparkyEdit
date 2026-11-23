"""CPU emulation of Effects/Stylize/cartoon.hlsl on a test picture (crop a frame, run, look at the sheet).
usage: python tests/emulate_cartoon.py frame.png [out.png]"""
import sys, numpy as np, cv2

def smoothstep(a, b, x):
    t = np.clip((x - a) / (b - a), 0, 1); return t * t * (3 - 2 * t)

def lum(c): return c @ np.array([0.2126, 0.7152, 0.0722], np.float32)

def cartoon(img, levels=7, softness=30, flatten=1.5, sat=120, ink=(0, 0, 0, 1), width=1.5, detail=65, outline=True, darkest=10, keep=40):
    """img: HxWx4 float32 straight alpha. Sizes are 'px at 1080p', so they scale with the picture height like the shader."""
    H, W = img.shape[:2]; asp = W / H
    v, u = np.mgrid[0:H, 0:W].astype(np.float32); u = (u + .5) / W; v = (v + .5) / H
    def fetch(qu, qv):
        x = np.clip(qu, 0, 1) * (W - 1); y = np.clip(qv, 0, 1) * (H - 1)
        return cv2.remap(img, x.astype(np.float32), y.astype(np.float32), cv2.INTER_LINEAR)
    c = img
    soft = np.clip(softness / 100, 0, 1) * .5
    flatR = max(flatten, 0) / 1080
    acc = c[..., :3] * c[..., 3:4]; wsum = c[..., 3].copy()
    for k in range(12):
        ang = k * 2.39996323; rad = flatR * np.sqrt((k + .5) / 12)
        s = fetch(u + np.cos(ang) / asp * rad, v + np.sin(ang) * rad)
        dc = s[..., :3] - c[..., :3]; w = s[..., 3] * np.exp(-(dc * dc).sum(-1) / 0.02)
        acc += s[..., :3] * w[..., None]; wsum += w
    sm = acc / np.maximum(wsum, 1e-4)[..., None]
    L = lum(sm); x = L * levels
    fw = np.maximum(np.abs(np.gradient(x, axis=1)) + np.abs(np.gradient(x, axis=0)), 1e-4)  # fwidth
    sw = np.minimum(np.maximum(soft, fw * .75), .5)
    q = (np.floor(x) + smoothstep(.5 - sw, .5 + sw, x - np.floor(x))) / levels
    q = darkest / 100 + (1 - darkest / 100) * q
    rgb = np.clip(q[..., None] + (sm - L[..., None]) * (sat / 100) + (lum(c[..., :3]) - L)[..., None] * (keep / 100), 0, 1)

    lw = max(width, 0) / 1080; d = max(lw * .5, .5 / 1080); ox, oy = d / asp, d
    t = lambda dx, dy: fetch(u + dx * ox, v + dy * oy)
    tl, tt, tr, ll, rr, bl, bb, br = t(-1,-1), t(0,-1), t(1,-1), t(-1,0), t(1,0), t(-1,1), t(0,1), t(1,1)
    nb = lambda s: np.where(s[..., 3] > .05, lum(s[..., :3]), L)
    gx = -nb(tl) - 2*nb(ll) - nb(bl) + nb(tr) + 2*nb(rr) + nb(br)
    gy = -nb(tl) - 2*nb(tt) - nb(tr) + nb(bl) + 2*nb(bb) + nb(br)
    g = np.hypot(gx, gy) * .25
    th = (1 - detail / 100) * .30 + detail / 100 * .04
    inner = smoothstep(th, th * 1.5 + .01, g) * (detail > 0) * c[..., 3]
    ax = -tl[..., 3] - 2*ll[..., 3] - bl[..., 3] + tr[..., 3] + 2*rr[..., 3] + br[..., 3]
    ay = -tl[..., 3] - 2*tt[..., 3] - tr[..., 3] + bl[..., 3] + 2*bb[..., 3] + br[..., 3]
    sil = smoothstep(.08, .45, np.hypot(ax, ay) * .25) * (1.0 if outline else 0.0)
    k = np.clip(np.maximum(inner, sil), 0, 1) * np.clip(ink[3], 0, 1) * (lw > 1e-5)
    # straight alpha "over": ink on top of the body
    ba = c[..., 3]; a = k + ba * (1 - k)
    col = (np.array(ink[:3], np.float32) * k[..., None] + rgb * (ba * (1 - k))[..., None]) / np.maximum(a, 1e-5)[..., None]
    return np.dstack([np.where(a[..., None] > 1e-5, col, 0), a]).astype(np.float32)

if __name__ == "__main__":
    src = cv2.imread(sys.argv[1])[..., ::-1].astype(np.float32) / 255
    img = np.dstack([src, np.ones(src.shape[:2], np.float32)])
    out = cartoon(img)
    cv2.imwrite(sys.argv[2] if len(sys.argv) > 2 else "cartoon_preview.png", (out[..., :3] * 255).astype(np.uint8)[..., ::-1])
