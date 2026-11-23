"""CPU emulation of the shader WITH room around the picture (Direction mode): the same maths as motionblur.hlsl + the wrapper's uv remap.
Left: the old behaviour (clipped to the picture's rectangle). Right: the quad is made bigger by PadOf and the smear spills out."""
import numpy as np, cv2, math
H, W = 300, 400
b = np.zeros((H, W, 4), np.float32)            # a character with transparent margins that TOUCHES the left edge, over a sky
cv2.circle(b, (110, 150), 95, (0.9, 0.15, 0.1, 1), -1)      # BGR order irrelevant here
cv2.rectangle(b, (0, 40), (70, 90), (0.95, 0.9, 0.9, 1), -1)  # an arm that runs into the picture's left edge
cv2.circle(b, (140, 120), 22, (1, 0.95, 0.9, 1), -1)
cv2.circle(b, (300, 215), 45, (0.2, 0.4, 0.95, 1), -1)
b[..., :3] = np.where(b[..., 3:4] > 0, b[..., :3], 0)

def fetch(u, v):                                 # Fetch(): clamp addressing, like the renderer's sampler
    x = np.clip(u, 0, 1) * (W - 1); y = np.clip(v, 0, 1) * (H - 1)
    return cv2.remap(b, x.astype(np.float32), y.astype(np.float32), cv2.INTER_LINEAR)

def render(padx, pady, amount=14, angle=20, taps=24):
    ow, oh = int(round(W * (1 + 2 * padx))), int(round(H * (1 + 2 * pady)))
    yy, xx = np.mgrid[0:oh, 0:ow].astype(np.float32)
    qu = (xx + .5) / ow; qv = (yy + .5) / oh                              # the quad's uv
    u = (qu - .5) * (1 + 2 * padx) + .5; v = (qv - .5) * (1 + 2 * pady) + .5   # wrapper: picture uv
    here = (u >= 0) & (u <= 1) & (v >= 0) & (v <= 1)
    asp = W / H
    span = (math.cos(math.radians(angle)) * amount / 100, -math.sin(math.radians(angle)) * asp * amount / 100)
    j = ((52.9829189 * ((xx * 0.06711056 + yy * 0.00583715) % 1.0)) % 1.0).astype(np.float32)
    cs = np.zeros((oh, ow, 3)); cw = np.zeros((oh, ow)); asum = np.zeros((oh, ow)); wsum = np.zeros((oh, ow))
    for k in range(taps):
        t = (k + j) / taps - .5
        q_u = u + span[0] * t; q_v = v + span[1] * t
        on = (q_u >= 0) & (q_u <= 1) & (q_v >= 0) & (q_v <= 1)
        s = fetch(q_u, q_v); a = s[..., 3] * on
        tw = np.where(on | ~here, 1.0, 0.0)
        w = a * tw
        cs += s[..., :3] * w[..., None]; cw += w; asum += a * tw; wsum += tw
    rgb = cs / np.maximum(cw, 1e-5)[..., None]; alpha = asum / np.maximum(wsum, 1e-5)
    return rgb, alpha

def over_sky(rgb, alpha, padx, pady):
    ow, oh = alpha.shape[1], alpha.shape[0]
    sky = np.zeros((oh, ow, 3), np.float32); sky[..., 0] = np.linspace(.95, .75, oh)[:, None]; sky[..., 1] = .6; sky[..., 2] = .3
    img = rgb * alpha[..., None] + sky * (1 - alpha[..., None])
    # outline of the picture's own rectangle
    x0, y0 = int(round(padx * W)), int(round(pady * H))
    img = np.ascontiguousarray((np.clip(img, 0, 1) * 255).astype(np.uint8))
    cv2.rectangle(img, (x0, y0), (x0 + W - 1, y0 + H - 1), (255, 255, 255), 1)
    return img

import sys; sys.path.insert(0, '.')
from test_motion import pad_of
px, py = pad_of([0, 14, 20, 180, .5, .5], W / H, [0] * 6); print("room:", px, py)
a = over_sky(*render(0, 0), 0, 0)
r = over_sky(*render(px, py), px, py)
Hh = max(a.shape[0], r.shape[0]); canvas = np.full((Hh, a.shape[1] + r.shape[1] + 10, 3), 20, np.uint8)
canvas[:a.shape[0], :a.shape[1]] = a; canvas[:r.shape[0], a.shape[1] + 10:] = r
cv2.putText(canvas, "before: cut at the picture's edge", (8, 20), cv2.FONT_HERSHEY_SIMPLEX, .55, (255, 255, 255), 1)
cv2.putText(canvas, "now: spills past it (white box = the picture)", (a.shape[1] + 18, 20), cv2.FONT_HERSHEY_SIMPLEX, .55, (255, 255, 255), 1)
cv2.imwrite("motionblur_room_preview.png", canvas[..., ::-1]); print("saved", canvas.shape)
