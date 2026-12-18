#!/usr/bin/env python3
"""Code Card - a .spcustom element: a syntax-highlighted code window that types itself.

Worker of the .spcustom protocol (docs/ai/subsystems/custom-clip-contract.md): one JSON request per line on stdin,
one frame per request on stdout (16 byte "SPCF" header, then straight BGRA8). Stateless: every frame is computed from the
request time and parameters, so scrubbing the timeline always shows the right frame.

The code lives in text files next to this worker:  snippets/1.txt ... snippets/6.txt  (choose one with the Snippet parameter).
A snippet may start with directive lines:  @title: script.cs   and   @badge: ✓  ran OK  ·  1 undo step
Everything else is the code. Colours follow a simple C# / HLSL / JSON tokenizer (comments, strings, numbers, keywords, types, calls).

Needs Python 3 and Pillow + numpy.   Self test without the editor:   python3 code_card.py --test <seconds> <out.png>
"""

import json
import math
import os
import re
import struct
import sys

import numpy as np
from PIL import Image, ImageDraw, ImageFilter, ImageFont

HERE = os.path.dirname(os.path.abspath(__file__))
SNIPPET_COUNT = 6

MONO_CANDIDATES = [
    os.path.join(HERE, "fonts", "mono.ttf"),
    "/usr/share/fonts/truetype/dejavu/DejaVuSansMono.ttf",
    "/usr/share/fonts/dejavu/DejaVuSansMono.ttf",
    "/usr/share/fonts/TTF/DejaVuSansMono.ttf",
    "C:/Windows/Fonts/consola.ttf",
    "DejaVuSansMono.ttf",
]
SANS_CANDIDATES = [
    os.path.join(HERE, "fonts", "sans.ttf"),
    "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf",
    "/usr/share/fonts/dejavu/DejaVuSans.ttf",
    "/usr/share/fonts/TTF/DejaVuSans.ttf",
    "C:/Windows/Fonts/segoeui.ttf",
    "DejaVuSans.ttf",
]
SANS_BOLD_CANDIDATES = [p.replace("DejaVuSans.ttf", "DejaVuSans-Bold.ttf").replace("segoeui.ttf", "segoeuib.ttf") for p in SANS_CANDIDATES]

_font_cache = {}


def font(candidates, px):
    key = (candidates[1], px)
    if key not in _font_cache:
        for path in candidates:
            try:
                _font_cache[key] = ImageFont.truetype(path, px)
                break
            except OSError:
                continue
        else:
            _font_cache[key] = ImageFont.load_default()
    return _font_cache[key]


# ---------------------------------------------------------------------------------------------- tokenizer
TOKEN = re.compile(r'(//[^\n]*)|("(?:[^"\\]|\\.)*")|(\b\d+(?:\.\d+)?f?\b)|([A-Za-z_][A-Za-z0-9_]*)|(\s+)|(.)')
KEYWORDS = {"var", "new", "float", "float2", "float3", "float4", "int", "for", "return", "string", "true", "false", "static",
            "const", "if", "else", "foreach", "in", "void", "bool", "double", "uint"}
COLORS = {"comment": (112, 128, 165), "string": (195, 232, 141), "key": (130, 170, 255), "number": (247, 140, 108),
          "keyword": (199, 146, 234), "type": (127, 224, 255), "func": (130, 200, 255), "ident": (214, 222, 235), "punct": (160, 190, 220)}


def tokenize(line):
    out = []
    for m in TOKEN.finditer(line):
        com, s, num, ident, ws, other = m.groups()
        if com:
            out.append(("comment", com))
        elif s:
            out.append(("key" if line[m.end():].lstrip().startswith(":") else "string", s))
        elif num:
            out.append(("number", num))
        elif ident:
            if ident in KEYWORDS:
                kind = "keyword"
            elif ident[0].isupper():
                kind = "type"
            elif line[m.end():m.end() + 1] == "(":
                kind = "func"
            else:
                kind = "ident"
            out.append((kind, ident))
        elif ws:
            out.append(("ws", ws))
        else:
            out.append(("punct", other))
    return out


# ---------------------------------------------------------------------------------------------- snippets
_snippet_cache = {}


def load_snippet(idx):
    path = os.path.join(HERE, "snippets", f"{idx + 1}.txt")
    try:
        mtime = os.path.getmtime(path)
    except OSError:
        mtime = None
    key = (idx, mtime)
    if key in _snippet_cache:
        return _snippet_cache[key]
    title, badge, body = f"snippets/{idx + 1}.txt", "", []
    if mtime is None:
        body = [f"// snippet {idx + 1} is empty", f"// put your code in snippets/{idx + 1}.txt"]
    else:
        with open(path, encoding="utf-8") as f:
            for raw in f.read().replace("\r\n", "\n").replace("\t", "    ").split("\n"):
                if not body and raw.startswith("@title:"):
                    title = raw[7:].strip()
                elif not body and raw.startswith("@badge:"):
                    badge = raw[7:].strip()
                else:
                    body.append(raw.rstrip())
        while body and not body[-1]:
            body.pop()
        if not body:
            body = ["// (empty)"]
    snip = {"title": title, "badge": badge, "lines": body, "tokens": [tokenize(l) for l in body],
            "total": sum(len(l) + 1 for l in body)}
    _snippet_cache.clear()
    _snippet_cache[key] = snip
    return snip


# ---------------------------------------------------------------------------------------------- layout (cached)
_layout_cache = {}
SS = 2  # the static card is drawn 2x and downscaled once, so its edges are smooth


def build_layout(idx, W, H, px_design):
    snip = load_snippet(idx)
    s = H / 1080.0
    px = max(8, int(round(px_design * s)))
    mono = font(MONO_CANDIDATES, px)
    cw = mono.getlength("M")
    lh = int(px * 1.55)
    pad, head = int(28 * s), int(54 * s)
    top_pad, bot_pad, badge_h = int(24 * s), int(24 * s), int(76 * s if snip["badge"] else 0)
    widest = max(len(l) for l in snip["lines"]) * cw
    card_w = int(max(widest + 2 * pad, 520 * s))
    card_h = head + top_pad + len(snip["lines"]) * lh + bot_pad + badge_h
    margin = int(64 * s)
    cw_img, ch_img = card_w + 2 * margin, card_h + 2 * margin

    big = Image.new("RGBA", (cw_img * SS, ch_img * SS), (0, 0, 0, 0))
    # soft shadow
    sh = Image.new("L", big.size, 0)
    ImageDraw.Draw(sh).rounded_rectangle((margin * SS, (margin + 14 * s) * SS, (margin + card_w) * SS, (margin + card_h + 14 * s) * SS), 20 * s * SS, fill=170)
    sh = sh.filter(ImageFilter.GaussianBlur(22 * s * SS))
    shadow = Image.new("RGBA", big.size, (0, 0, 0, 0))
    shadow.putalpha(sh)
    big = Image.alpha_composite(big, shadow)
    d = ImageDraw.Draw(big)
    x0, y0 = margin * SS, margin * SS
    x1, y1 = (margin + card_w) * SS, (margin + card_h) * SS
    d.rounded_rectangle((x0, y0, x1, y1), 18 * s * SS, fill=(11, 15, 30, 238), outline=(74, 96, 160, 255), width=int(2 * s * SS))
    d.rounded_rectangle((x0 + 2 * SS, y0 + 2 * SS, x1 - 2 * SS, y0 + head * SS), 16 * s * SS, fill=(22, 28, 52, 255))
    d.rectangle((x0 + 2 * SS, y0 + (head - 14 * s) * SS, x1 - 2 * SS, y0 + head * SS), fill=(22, 28, 52, 255))
    for i, c in enumerate([(255, 95, 86), (255, 189, 46), (39, 201, 63)]):
        cx = x0 + (24 + i * 28) * s * SS
        cy = y0 + (head / 2) * SS
        d.ellipse((cx, cy - 8 * s * SS, cx + 16 * s * SS, cy + 8 * s * SS), fill=c)
    d.text((x0 + 118 * s * SS, y0 + head / 2 * SS), snip["title"], font=font(SANS_CANDIDATES, int(20 * s * SS)), fill=(150, 168, 205, 255), anchor="lm")
    base = big.resize((cw_img, ch_img), Image.LANCZOS)

    lay = {"snip": snip, "px": px, "mono": mono, "cw": cw, "lh": lh, "pad": pad, "head": head, "top_pad": top_pad,
           "card_w": card_w, "card_h": card_h, "badge_h": badge_h, "margin": margin, "img_w": cw_img, "img_h": ch_img,
           "base_rgb": base.convert("RGB"), "base_alpha": base.getchannel("A"), "s": s}
    return lay


def get_layout(idx, W, H, px_design):
    snip = load_snippet(idx)
    key = (id(snip), W, H, px_design)
    lay = _layout_cache.get(key)
    if lay is None:
        _layout_cache.clear()
        lay = build_layout(idx, W, H, px_design)
        _layout_cache[key] = lay
    return lay


# ---------------------------------------------------------------------------------------------- one frame
def param(req, key, default):
    p = req.get("params") or {}
    v = p.get(key, default)
    return default if v is None else v


def render(req):
    W = max(16, min(3840, int(req.get("width", 1920))))
    H = max(16, min(2160, int(req.get("height", 1080))))
    t = float(req.get("time", 0.0))
    idx = max(0, min(SNIPPET_COUNT - 1, int(param(req, "ccSnippet", 0))))
    px_design = int(round(float(param(req, "ccFontSize", 28))))
    reveal = float(param(req, "ccReveal", 100.0)) / 100.0
    speed = float(param(req, "ccTypeSpeed", 0.0))
    cursor_on = bool(param(req, "ccCursor", True))
    badge_a = max(0.0, min(1.0, float(param(req, "ccBadge", 0.0)) / 100.0))
    pos_x = float(param(req, "ccX", 3.6)) / 100.0
    pos_y = float(param(req, "ccY", 19.9)) / 100.0

    lay = get_layout(idx, W, H, px_design)
    snip, mono, cw, lh = lay["snip"], lay["mono"], lay["cw"], lay["lh"]
    total = max(1, snip["total"])
    progress = min(1.0, (t * speed) / total) if speed > 0 else max(0.0, min(1.0, reveal))
    typed = int(progress * total + 1e-6)

    rgb = lay["base_rgb"].copy()
    d = ImageDraw.Draw(rgb)
    left = lay["margin"] + lay["pad"]
    top = lay["margin"] + lay["head"] + lay["top_pad"]
    remaining = typed
    cursor_xy = (left, top)
    for li, toks in enumerate(snip["tokens"]):
        if remaining <= 0:
            break
        y = top + li * lh
        col = 0
        line_len = len(snip["lines"][li])
        for kind, text in toks:
            if remaining <= 0:
                break
            part = text[:remaining] if len(text) > remaining else text
            if kind != "ws" and part:
                d.text((left + col * cw, y), part, font=mono, fill=COLORS[kind], anchor="la")
            col += len(part)
            remaining -= len(part)
        cursor_xy = (left + col * cw, y)
        if remaining >= 0 and col >= line_len:
            remaining -= 1  # the newline takes one step of the typing
            if remaining >= 0 and li + 1 < len(snip["tokens"]):
                cursor_xy = (left, top + (li + 1) * lh)

    typing = progress < 1.0
    if cursor_on and (typing or int(t * 2) % 2 == 0):
        cx, cy = cursor_xy
        d.rectangle((cx, cy + 2, cx + max(2, cw * 0.55), cy + lay["px"] * 1.2), fill=(127, 224, 255))

    if snip["badge"] and lay["badge_h"] and badge_a > 0.0:
        s = lay["s"]
        f = font(SANS_BOLD_CANDIDATES, int(24 * s))
        tw = int(f.getlength(snip["badge"])) + int(44 * s)
        bx = lay["margin"] + lay["pad"]
        by = lay["margin"] + lay["card_h"] - int(62 * s)
        box = (bx - 4, by - 4, bx + tw + 4, by + int(44 * s) + 4)
        before = rgb.crop(box)
        d.rounded_rectangle((bx, by, bx + tw, by + int(44 * s)), int(22 * s), fill=(18, 64, 42), outline=(74, 222, 128), width=max(1, int(2 * s)))
        d.text((bx + int(22 * s), by + int(22 * s)), snip["badge"], font=f, fill=(134, 239, 172), anchor="lm")
        after = rgb.crop(box)
        rgb.paste(Image.blend(before, after, badge_a), box)

    card = Image.merge("RGBA", (*rgb.split(), lay["base_alpha"]))
    frame = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    ox = int(round(pos_x * W)) - lay["margin"]
    oy = int(round(pos_y * H)) - lay["margin"]
    frame.paste(card, (ox, oy))
    arr = np.asarray(frame)
    return W, H, np.ascontiguousarray(arr[..., [2, 1, 0, 3]]).tobytes()


# ---------------------------------------------------------------------------------------------- protocol
def write_frame(out, w, h, flags, data):
    out.write(b"SPCF" + struct.pack("<iiI", w, h, flags))
    out.write(data)
    out.flush()


def main():
    if len(sys.argv) >= 4 and sys.argv[1] == "--test":
        t = float(sys.argv[2])
        w, h, data = render({"time": t, "width": 1920, "height": 1080, "params": {"ccReveal": 100.0 * min(1.0, t / 2.0), "ccBadge": 100.0 if t > 2 else 0.0}})
        arr = np.frombuffer(data, dtype=np.uint8).reshape(h, w, 4)[..., [2, 1, 0, 3]]
        bg = Image.new("RGBA", (w, h), (40, 40, 60, 255))
        Image.alpha_composite(bg, Image.fromarray(np.ascontiguousarray(arr), "RGBA")).convert("RGB").save(sys.argv[3])
        print("wrote", sys.argv[3])
        return 0
    stdin, out = sys.stdin.buffer, sys.stdout.buffer
    while True:
        line = stdin.readline()
        if not line:
            return 0
        line = line.strip()
        if not line:
            continue
        try:
            req = json.loads(line.decode("utf-8"))
            w, h, data = render(req)
            write_frame(out, w, h, 1, data)  # bit 0 = has alpha
        except Exception as ex:  # a bad frame must never kill the worker: report it with the error flag
            msg = f"code_card: {ex}".encode("utf-8")
            write_frame(out, len(msg), 1, 2, msg)


if __name__ == "__main__":
    sys.exit(main())
