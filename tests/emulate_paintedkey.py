"""Numpy copy of the PAINTED mode of chromakey.hlsl and of PaintedKeyTrainer.cs, on a synthetic olive-wall shot
(wall and jumpsuit have the SAME hue; they differ in brightness). Prints the checks; exits 1 when one fails.
Usage: python3 emulate_paintedkey.py [vignette strength, default 0.10]"""
import numpy as np, sys
rng = np.random.default_rng(3)
W, H = 320, 180

def luma(c): return c[..., 0]*0.299 + c[..., 1]*0.587 + c[..., 2]*0.114
def vivid(c):
    cb = c[..., 0]*-0.168736 + c[..., 1]*-0.331264 + c[..., 2]*0.5
    cr = c[..., 0]*0.5 + c[..., 1]*-0.418688 + c[..., 2]*-0.081312
    k = c.max(axis=-1) + 0.04
    return np.stack([cb/k, cr/k], -1)

def train(remove, keep):
    mean = remove.mean(0); ky = luma(mean); kc = vivid(mean)
    sy = max(np.sqrt(np.mean((luma(remove)-ky)**2)), 0.008)
    sc = max(np.sqrt(np.mean(np.sum((vivid(remove)-kc)**2, -1))), 0.008)
    dist = lambda c: np.sqrt(((luma(c)-ky)/sy)**2 + (np.linalg.norm(vivid(c)-kc, axis=-1)/sc)**2)
    dr = np.sort(dist(remove)); bg = np.percentile(dr, 99)
    if len(keep) >= 8:
        dk = np.sort(dist(keep)); se = np.percentile(dk, 2); gap = se-bg
        if gap > 0.6: tol, soft = bg+0.1*gap, 0.75*gap
        elif gap > 0: tol, soft = bg+0.05, max(0.3, gap*0.9)
        else: tol, soft = max(0.5, (bg+max(se, 0.5))*0.5), 0.6
    else:
        dk = np.array([]); tol = bg+0.35; soft = max(0.8, tol*0.5)
    tol = np.clip(tol, 0.5, 5.7); soft = np.clip(soft, 0.3, 6-tol)
    lost = float(np.mean(dk < tol+soft*0.5)) if len(dk) else 0.0
    return dict(mean=mean, ky=ky, kc=kc, sy=sy, sc=sc, tol=tol/6, soft=soft/6, lost=lost, bg=bg)

def matte(c, m):
    dy = (luma(c)-m['ky'])/m['sy']; dc = np.linalg.norm(vivid(c)-m['kc'], axis=-1)/max(m['sc'], 0.005)
    d = np.sqrt(dy*dy+dc*dc); lo, hi = m['tol']*6, (m['tol']+m['soft'])*6
    t = np.clip((d-lo)/(hi-lo), 0, 1); return t*t*(3-2*t)

VIG = float(sys.argv[1]) if len(sys.argv) > 1 else 0.10   # 0.10 = a lit wall, 0.45 = corners as dark as the subject
yy, xx = np.mgrid[0:H, 0:W]
vign = 1.0 - VIG*(((xx-W/2)/(W/2))**2 + ((yy-H/2)/(H/2))**2)
wall = np.array([0.50, 0.57, 0.40])
img = vign[..., None]*wall[None, None, :]
suit = (xx > 180) & (xx < 280) & (yy > 80); skin = (xx > 215) & (xx < 245) & (yy > 30) & (yy <= 80); hair = (xx > 208) & (xx < 252) & (yy > 15) & (yy <= 30)
truth = suit | skin | hair
img[suit] = np.array([0.24, 0.29, 0.18])*(0.85+0.3*rng.random(suit.sum()))[:, None]
img[skin] = np.array([0.80, 0.60, 0.50])
img[hair] = np.array([0.75, 0.62, 0.38])
img = np.clip(img + rng.normal(0, 0.012, img.shape), 0, 1)

bg_paint = ((xx < 150) & (yy < 60)) | ((xx < 60) & (yy > 100)) | ((xx > 290) & (yy < 70))
fg_paint = (suit & (xx > 195) & (xx < 265) & (yy > 100)) | (skin & (xx > 222) & (xx < 238)) | (hair & (xx > 215) & (xx < 245))
m = train(img[bg_paint], img[fg_paint])
a = matte(img, m)
fails = []
def check(name, ok, info=""):
    print(("ok   " if ok else "FAIL ") + name + (" - "+info if info else ""))
    if not ok: fails.append(name)
bg_all = ~truth
if VIG <= 0.2:
    check("background cleared (mean alpha < 0.03)", a[bg_all].mean() < 0.03, f"{a[bg_all].mean():.4f}")
    check("subject kept (mean alpha > 0.97)", a[truth].mean() > 0.97, f"{a[truth].mean():.4f}")
    check("same-hue jumpsuit kept", a[suit].mean() > 0.97, f"{a[suit].mean():.4f}")
    check("trainer: subject pixels lost < 2 %", m['lost'] < 0.02, f"{m['lost']:.4f}")
else:
    # a wall whose dark corners are as dark as the subject: colour alone cannot split them, and the trainer must SAY so
    check("overlap is reported to the user (lost > 0.15)", m['lost'] > 0.15, f"{m['lost']:.4f}")
check("similarity / smoothness inside 0..1", 0 < m['tol'] < 1 and 0 < m['soft'] <= 1, f"{m['tol']:.3f} {m['soft']:.3f}")

vk = vivid(m['mean']); d_classic = np.linalg.norm(vivid(img)-vk, axis=-1)/np.linalg.norm(vk)
check("classic chroma distance cannot split suit from wall (shows why luma is needed)", d_classic[suit].mean() < 0.35, f"suit {d_classic[suit].mean():.3f}")

m2 = train(img[bg_paint], np.zeros((0, 3))); a2 = matte(img, m2)
if VIG <= 0.2:
    check("background-only training still clears the wall", a2[bg_all].mean() < 0.03, f"{a2[bg_all].mean():.4f}")
m3 = train(img[bg_paint], img[bg_paint][:200]); check("hard overlap is reported (lost > 0.3)", m3['lost'] > 0.3, f"{m3['lost']:.3f}")
print("RESULT", "FAIL" if fails else "PASS"); sys.exit(1 if fails else 0)
