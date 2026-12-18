#!/usr/bin/env python3
"""Out-of-process MatAnyone-E worker for SparkyEdit rotoscoping.

Decodes the exact native video frames covering [start, end] using PyAV (preserving
exact PTS timestamps and native FPS with zero resampling drift), takes a frame-0
segmentation mask PNG (from SAM-MT Smart Brush), propagates a soft 0..255 alpha
matte using MatAnyone-E, and encodes the matte as a fast-seek MP4 video.
"""

import argparse
import json
import os
import subprocess
import sys

import av
import numpy as np
import torch
from PIL import Image


def read_frames_pyav(video_path: str, start: float, end: float, max_size: int) -> tuple[np.ndarray, int, int, float, float, float]:
    container = av.open(video_path)
    stream = container.streams.video[0]
    stream.thread_type = "AUTO"
    native_fps = float(stream.average_rate or stream.guessed_rate or 30.0)

    # Seek slightly before `start` on keyframe, then step frame-by-frame to exact PTS
    if start > 1.0:
        seek_sec = max(0.0, start - 1.0)
        seek_ts = int(seek_sec / float(stream.time_base))
        container.seek(seek_ts, stream=stream, backward=True, any_frame=False)

    frames = []
    pts_list = []
    out_w = out_h = 0

    for frame in container.decode(stream):
        t = float(frame.time) if frame.time is not None else (len(pts_list) / native_fps)
        if t < start - 0.002:
            continue
        if t > end + 0.05:
            break

        img = frame.to_image()  # PIL RGB at decoded pixel dimensions
        if out_w == 0:
            src_w, src_h = img.size
            out_w, out_h = src_w, src_h
            if max_size > 0 and min(src_w, src_h) > max_size:
                scale = max_size / float(min(src_w, src_h))
                out_w = max(2, int(round(src_w * scale)) & ~1)
                out_h = max(2, int(round(src_h * scale)) & ~1)
        if img.size != (out_w, out_h):
            img = img.resize((out_w, out_h), Image.Resampling.BILINEAR)

        frames.append(np.asarray(img, dtype=np.uint8))
        pts_list.append(t)

    container.close()
    if not frames:
        raise RuntimeError("No frames decoded from source video segment")

    return np.stack(frames, axis=0), out_w, out_h, native_fps, pts_list[0], pts_list[-1]


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--video", required=True)
    parser.add_argument("--mask", required=True)
    parser.add_argument("--start", type=float, required=True)
    parser.add_argument("--end", type=float, required=True)
    parser.add_argument("--fps", type=float, default=30.0)
    parser.add_argument("--out", required=True)
    parser.add_argument("--checkpoint", required=True)
    parser.add_argument("--repo", default="")
    parser.add_argument("--max-size", type=int, default=1080)
    parser.add_argument("--warmup", type=int, default=10)
    parser.add_argument("--erode", type=int, default=4)
    parser.add_argument("--dilate", type=int, default=4)
    args = parser.parse_args()

    repo_dir = args.repo
    if not repo_dir:
        ckpt_parent = os.path.dirname(os.path.dirname(os.path.abspath(args.checkpoint)))
        repo_dir = os.path.join(ckpt_parent, "matanyone-e-repo")
    if os.path.isdir(repo_dir) and repo_dir not in sys.path:
        sys.path.insert(0, repo_dir)

    from matanyone_e.inference.inference_core import InferenceCore
    from matanyone_e.utils.device import get_default_device, safe_autocast_decorator
    from matanyone_e.utils.get_default_model import get_matanyone_e_model
    from matanyone_e.utils.inference_utils import gen_dilate, gen_erosion

    device = get_default_device()
    frames_np, w, h, native_fps, first_pts, last_pts = read_frames_pyav(args.video, args.start, args.end, args.max_size)

    mask_img = Image.open(args.mask).convert("L").resize((w, h), Image.Resampling.NEAREST)
    mask_np = np.array(mask_img, dtype=np.uint8)
    if args.dilate > 0:
        mask_np = gen_dilate(mask_np, args.dilate, args.dilate)
    if args.erode > 0:
        mask_np = gen_erosion(mask_np, args.erode, args.erode)

    os.makedirs(os.path.dirname(os.path.abspath(args.out)), exist_ok=True)
    enc_cmd = [
        "ffmpeg", "-y", "-v", "error",
        "-f", "rawvideo",
        "-pix_fmt", "gray",
        "-s", f"{w}x{h}",
        "-r", f"{native_fps:.6f}",
        "-i", "-",
        "-c:v", "libx264",
        "-crf", "10",
        "-preset", "fast",
        "-g", "12",
        "-pix_fmt", "yuv420p",
        "-color_range", "pc",
        "-movflags", "+faststart",
        args.out,
    ]
    enc = subprocess.Popen(enc_cmd, stdin=subprocess.PIPE)

    n_written = 0
    try:
        @torch.inference_mode()
        @safe_autocast_decorator()
        def run_inference() -> int:
            model = get_matanyone_e_model(args.checkpoint, device)
            processor = InferenceCore(model, cfg=model.cfg)
            mask_t = torch.from_numpy(mask_np).float().to(device)
            objects = [1]

            f0 = torch.from_numpy(frames_np[0]).permute(2, 0, 1).float().to(device) / 255.0
            processor.step(f0, mask_t, objects=objects)
            out_prob = processor.step(f0, first_frame_pred=True)
            for _ in range(max(0, args.warmup)):
                out_prob = processor.step(f0, first_frame_pred=True)

            alpha0 = processor.output_prob_to_mask(out_prob)
            u8 = torch.clamp(torch.round(alpha0 * 255.0), 0, 255).to(torch.uint8).cpu().numpy()
            enc.stdin.write(u8.tobytes())
            written = 1

            for idx in range(1, len(frames_np)):
                ft = torch.from_numpy(frames_np[idx]).permute(2, 0, 1).float().to(device) / 255.0
                out_prob = processor.step(ft)
                alpha_t = processor.output_prob_to_mask(out_prob)
                u8 = torch.clamp(torch.round(alpha_t * 255.0), 0, 255).to(torch.uint8).cpu().numpy()
                enc.stdin.write(u8.tobytes())
                written += 1
            return written

        n_written = run_inference()
        enc.stdin.close()
        rc = enc.wait()
        if rc != 0:
            raise RuntimeError(f"ffmpeg matte encoder exited with code {rc}")
    except Exception:
        if enc.poll() is None:
            enc.kill()
            enc.wait()
        raise

    print(json.dumps({
        "ok": True,
        "frames": n_written,
        "width": w,
        "height": h,
        "fps": native_fps,
        "start_sec": first_pts,
        "end_sec": last_pts,
        "out": args.out,
    }), flush=True)


if __name__ == "__main__":
    main()
