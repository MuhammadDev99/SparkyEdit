"""CPU emulation of Effects/Blur/motionblur.hlsl (Follow Motion + Zoom + Spin) on a test picture, to look at the result."""
import numpy as np, cv2
H, W = 270, 480
b = np.full((H, W, 3), 38, np.uint8)
cv2.rectangle(b, (60, 60), (200, 210), (230, 80, 50), -1)
cv2.circle(b, (330, 135), 60, (50, 180, 240), -1)
cv2.putText(b, "SPARKY", (150, 250), cv2.FONT_HERSHEY_SIMPLEX, 1.2, (255, 255, 255), 3)
img = np.dstack([b.astype(np.float32) / 255, np.ones((H, W), np.float32)])

def fetch(u, v):
    x = np.clip(u, 0, 1) * (W - 1); y = np.clip(v, 0, 1) * (H - 1)
    return cv2.remap(img, x.astype(np.float32), y.astype(np.float32), cv2.INTER_LINEAR)

def blur(mode, shutter=180, amount=5, angle=0, quality=24, T=(0, 0), A=(0, 0, 0, 0), centre=(.5, .5)):
    v, u = np.mgrid[0:H, 0:W].astype(np.float32); u = (u + .5) / W; v = (v + .5) / H
    asp = W / H; j = ((52.9829189 * ((np.arange(W)[None,:]*0.06711056 + np.arange(H)[:,None]*0.00583715) % 1.0)) % 1.0).astype(np.float32)  # interleaved gradient noise
    acc = np.zeros((H, W, 3)); cw = np.zeros((H, W)); n = quality
    for k in range(n):
        t = (k + j) / n - .5
        if mode == 1:
            vx = T[0] + A[0]*(u-.5) + A[1]*(v-.5); vy = T[1] + A[2]*(u-.5) + A[3]*(v-.5)
            qu = u + vx*shutter/360*t; qv = v + vy*shutter/360*t
        elif mode == 0:
            qu = u + np.cos(np.radians(angle))*amount/100*t; qv = v - np.sin(np.radians(angle))*asp*amount/100*t
        elif mode == 2:
            qu = centre[0] + (u-centre[0])*(1+amount/100*t); qv = centre[1] + (v-centre[1])*(1+amount/100*t)
        else:
            a = np.radians(amount)*t; px = (u-centre[0])*asp; py = v-centre[1]
            qu = centre[0] + (px*np.cos(a)-py*np.sin(a))/asp; qv = centre[1] + (px*np.sin(a)+py*np.cos(a))
        s = fetch(qu, qv); acc += s[..., :3]; cw += 1
    return acc / cw[..., None]

outs = [("sharp", img[..., :3]),
        ("DEFAULT: Direction 6%, 0deg", blur(0, amount=6)),
        ("Direction 12%, 30deg", blur(0, amount=12, angle=30)),
        ("Follow Motion: slide 40px/frame", blur(1, T=(40/W, 0))),
        ("Follow Motion: spin", blur(1, A=(0, -0.1*(W/H), 0.1/(W/H), 0))),
        ("zoom 12%", blur(2, amount=12)),
        ("spin 10deg", blur(3, amount=10))]
tiles = []
for name, im in outs:
    t = (np.clip(im, 0, 1)*255).astype(np.uint8).copy()
    cv2.putText(t, name, (8, 22), cv2.FONT_HERSHEY_SIMPLEX, .6, (255, 255, 255), 2); tiles.append(t)
tiles.append(np.zeros_like(tiles[0]))
sheet = np.vstack([np.hstack(tiles[0:2]), np.hstack(tiles[2:4]), np.hstack(tiles[4:6]), np.hstack(tiles[6:8])]) if len(tiles)==8 else None
cv2.imwrite("motionblur_preview.png", sheet[..., ::-1]); print("saved", sheet.shape)
