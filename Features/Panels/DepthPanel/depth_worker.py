"""Depth Pro 2 worker and CPU-only cached depth exporter for SparkyEdit."""

from __future__ import annotations

import faulthandler
import gc
import json
import os
import shutil
import struct
import subprocess
import sys
import time
from pathlib import Path
from typing import Any

import cv2
import numpy as np
from PIL import Image


def depth_to_disparity(depth: np.ndarray, eps: float = 1e-4) -> np.ndarray:
    """Convert depth z to inverse depth (disparity) so nearer pixels have larger values."""
    arr = np.asarray(depth, dtype=np.float32)
    valid = np.isfinite(arr) & (arr > eps)
    disp = np.zeros_like(arr, dtype=np.float32)
    disp[valid] = 1.0 / arr[valid]
    return disp


def compute_disp_bounds(
    disp: np.ndarray, low_pct: float = 1.0, high_pct: float = 99.5
) -> tuple[float, float]:
    """Compute robust percentile disparity bounds for consistent normalization."""
    sample = disp[:: max(1, disp.shape[0] // 60)] if disp.ndim == 3 else disp
    h, w = sample.shape[-2], sample.shape[-1]
    if h >= 64 and w >= 64:
        # Exclude a 2% outer margin so narrow border artifacts cannot compress scene contrast.
        my = max(1, int(round(h * 0.02)))
        mx = max(1, int(round(w * 0.02)))
        sample = sample[..., my:-my, mx:-mx]
    valid = sample[np.isfinite(sample) & (sample > 0)]
    if valid.size < 16:
        return 0.0, 1.0
    p_low, p_high = np.percentile(valid, [low_pct, high_pct])
    if not np.isfinite(p_low) or not np.isfinite(p_high) or p_high <= p_low:
        base = float(valid.min())
        return base, base + 1e-6
    return float(p_low), float(p_high)


def resize_for_process_res(rgb: np.ndarray, process_res: int) -> tuple[np.ndarray, float]:
    """Downscale RGB (H, W, 3) so max(H, W) <= process_res (even dims, min 32); never upscales."""
    h, w = rgb.shape[:2]
    if process_res <= 0 or max(h, w) <= process_res:
        return rgb, 1.0
    scale = process_res / float(max(h, w))
    new_w = max(32, int(round(w * scale)) // 2 * 2)
    new_h = max(32, int(round(h * scale)) // 2 * 2)
    resized = cv2.resize(rgb, (new_w, new_h), interpolation=cv2.INTER_AREA)
    return resized, new_w / float(w)


def normalize_disp_u8(disp: np.ndarray, p_low: float, p_high: float) -> np.ndarray:
    """Map disparity to uint8 [0, 255] where 255 is nearest and 0 is farthest."""
    denom = max(p_high - p_low, 1e-6)
    norm = (disp - p_low) / denom
    return np.clip(np.round(norm * 255.0), 0, 255).astype(np.uint8)


def temporal_smooth_disp(frames: list[np.ndarray | None], center: int, disp_range: float, sigma_rel: float = 0.10) -> np.ndarray:
    """De-flickers one disparity frame: a Gaussian weighted average over the neighbouring frames, edge preserving in TIME.

    frames[center] is the frame to output; None entries (not generated / outside the source) are skipped. A neighbour pixel only counts as much as it AGREES with the centre pixel
    (weight exp(-(diff / sigma)^2), sigma = sigma_rel of the whole disparity range, ~25 of 255 levels): per frame model jitter (small differences) is averaged away, while a real
    movement (a car driving through, a cut) differs a lot, gets no weight and so leaves no ghost trail.
    """
    c = frames[center]
    assert c is not None
    radius = max(center, len(frames) - 1 - center)
    sig_t = max(radius / 2.0, 0.75)
    inv_sig2 = 1.0 / max(sigma_rel * disp_range, 1e-6) ** 2
    acc = c.copy()
    wsum = np.ones_like(c)
    for j, f in enumerate(frames):
        if f is None or j == center:
            continue
        wt = float(np.exp(-0.5 * ((j - center) / sig_t) ** 2))
        d = f - c
        w = wt * np.exp(-(d * d) * inv_sig2)
        acc += w * f
        wsum += w
    return acc / wsum


def render_depth_pair(
    disp_u8: np.ndarray, target_w: int, target_h: int, orig_bgr: np.ndarray | None
) -> tuple[np.ndarray, np.ndarray | None]:
    """Resize uint8 disparity and optionally build a side-by-side BGR Inferno visualization."""
    gray_full = cv2.resize(disp_u8, (target_w, target_h), interpolation=cv2.INTER_LINEAR)
    gray_bgr = cv2.cvtColor(gray_full, cv2.COLOR_GRAY2BGR)
    if orig_bgr is None:
        return gray_bgr, None
    color_bgr = cv2.applyColorMap(gray_full, cv2.COLORMAP_INFERNO)
    vis_bgr = np.concatenate([orig_bgr, color_bgr], axis=1)
    return gray_bgr, vis_bgr


def save_preview_png(orig_bgr: np.ndarray, disp_u8: np.ndarray, out_path: str, max_w: int = 960) -> None:
    """Write a compact side-by-side RGB + Inferno depth PNG for the UI preview card."""
    os.makedirs(os.path.dirname(os.path.abspath(out_path)), exist_ok=True)
    h, w = orig_bgr.shape[:2]
    _, vis_bgr = render_depth_pair(disp_u8, w, h, orig_bgr)
    assert vis_bgr is not None
    vw = vis_bgr.shape[1]
    if vw > max_w:
        scale = max_w / float(vw)
        vis_bgr = cv2.resize(
            vis_bgr,
            (max(2, int(round(vw * scale))), max(2, int(round(h * scale)))),
            interpolation=cv2.INTER_AREA,
        )
    cv2.imwrite(out_path, vis_bgr)


def open_video_capture(source_path: str) -> cv2.VideoCapture:
    """Open VideoCapture via CPU FFmpeg backend without hardware-decode acceleration."""
    cap = cv2.VideoCapture(source_path, cv2.CAP_FFMPEG)
    if not cap.isOpened():
        cap.release()
        cap = cv2.VideoCapture(source_path)
    if not cap.isOpened():
        raise RuntimeError(f"Failed to open video: {source_path}")
    cap.set(cv2.CAP_PROP_HW_ACCELERATION, getattr(cv2, "VIDEO_ACCELERATION_NONE", 0))
    return cap


def open_video_at_frame(source_path: str, start_frame: int) -> tuple[cv2.VideoCapture, int, int, float, int]:
    """Open VideoCapture and position reliably at `start_frame`."""
    cap = open_video_capture(source_path)

    orig_w = int(cap.get(cv2.CAP_PROP_FRAME_WIDTH))
    orig_h = int(cap.get(cv2.CAP_PROP_FRAME_HEIGHT))
    fps = float(cap.get(cv2.CAP_PROP_FPS))
    if not np.isfinite(fps) or fps <= 0.0:
        fps = 25.0
    total_frames = int(cap.get(cv2.CAP_PROP_FRAME_COUNT))

    if start_frame > 0:
        seek_ok = cap.set(cv2.CAP_PROP_POS_FRAMES, float(start_frame))
        pos = int(round(cap.get(cv2.CAP_PROP_POS_FRAMES)))
        if not seek_ok or abs(pos - start_frame) > 2:
            cap.release()
            cap = open_video_capture(source_path)
            for _ in range(start_frame):
                if not cap.grab():
                    break

    return cap, orig_w, orig_h, fps, total_frames


def start_ffmpeg_writer(
    ffmpeg_bin: str, width: int, height: int, fps: float, out_path: str
) -> subprocess.Popen[bytes]:
    os.makedirs(os.path.dirname(os.path.abspath(out_path)), exist_ok=True)
    cmd = [
        ffmpeg_bin,
        "-loglevel",
        "error",
        "-f",
        "rawvideo",
        "-pix_fmt",
        "bgr24",
        "-s",
        f"{width}x{height}",
        "-r",
        f"{fps:.6f}",
        "-i",
        "-",
        "-c:v",
        "libx264",
        "-crf",
        "18",
        "-preset",
        "fast",
        "-pix_fmt",
        "yuv420p",
        "-y",
        out_path,
    ]
    return subprocess.Popen(cmd, stdin=subprocess.PIPE, stderr=subprocess.PIPE)


PROXY_MAX_PIXELS = 1920.0 * 1080.0  # the same budget as the video proxy (Cache.Video.cs: maxPixels)
_NVENC_OK: dict[str, bool] = {}


def proxy_like_size(width: int, height: int) -> tuple[int, int]:
    """The size of the video proxy for a source of this size: at most 1920x1080 pixels, aspect kept, both sides even (Cache.Video.cs)."""
    scale = min(1.0, (PROXY_MAX_PIXELS / max(1, width * height)) ** 0.5)
    out_w = max(2, int(round(width * scale)) // 2 * 2)
    out_h = max(2, int(round(height * scale)) // 2 * 2)
    return out_w, out_h


def nvenc_works(ffmpeg_bin: str) -> bool:
    """One tiny test encode: is hevc_nvenc usable on this machine? (the proxy tries NVENC first and falls back to x264 too)"""
    if ffmpeg_bin not in _NVENC_OK:
        try:
            rc = subprocess.run(
                [ffmpeg_bin, "-loglevel", "error", "-f", "lavfi", "-i", "color=c=black:s=256x256:d=0.2:r=10", "-pix_fmt", "yuv420p",
                 "-c:v", "hevc_nvenc", "-f", "null", "-"],
                stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=30,
            ).returncode
            _NVENC_OK[ffmpeg_bin] = rc == 0
        except Exception:
            _NVENC_OK[ffmpeg_bin] = False
    return _NVENC_OK[ffmpeg_bin]


def start_proxy_like_writer(
    ffmpeg_bin: str, width: int, height: int, fps: float, out_path: str
) -> subprocess.Popen[bytes]:
    """The writer of the depth video that PLAYBACK decodes: encoded like the video proxy (intra only HEVC NVENC, x264 intra fallback) at the proxy's size, but at a much higher quality than the colour proxy (QP 14 / CRF 12: depth is a gray picture whose compression blocks show up as noise in anything that lights it), so a depth
    effect costs the hardware decoder what the footage costs, not what a 4K source costs. width / height are the size of the frames written (already proxy sized)."""
    os.makedirs(os.path.dirname(os.path.abspath(out_path)), exist_ok=True)
    head = [
        ffmpeg_bin, "-loglevel", "error", "-f", "rawvideo", "-pix_fmt", "bgr24", "-s", f"{width}x{height}", "-r", f"{fps:.6f}", "-i", "-",
    ]
    if nvenc_works(ffmpeg_bin):
        enc = [
            "-an", "-c:v", "hevc_nvenc", "-preset", "p4", "-tune", "hq", "-g", "0", "-bf", "0",
            "-rc", "constqp", "-qp", "14", "-pix_fmt", "yuv420p", "-tag:v", "hvc1", "-movflags", "+faststart",
        ]
    else:
        enc = ["-an", "-c:v", "libx264", "-preset", "ultrafast", "-crf", "12", "-g", "1", "-pix_fmt", "yuv420p", "-movflags", "+faststart"]
    return subprocess.Popen(head + enc + ["-y", out_path], stdin=subprocess.PIPE, stderr=subprocess.PIPE)


def close_ffmpeg_writer(proc: subprocess.Popen[bytes], label: str) -> None:
    if proc.stdin is not None and not proc.stdin.closed:
        proc.stdin.close()
    stderr_bytes = proc.stderr.read() if proc.stderr is not None else b""
    rc = proc.wait()
    if rc != 0:
        err = stderr_bytes.decode("utf-8", errors="replace").strip()
        raise RuntimeError(f"ffmpeg ({label}) failed with exit code {rc}: {err}")


def assemble_cached_depth(segments: list[dict[str, Any]], start_frame: int, end_frame: int) -> np.ndarray:
    """Assemble contiguous (N, H, W) float32 depth array from disjoint cached .npz segments."""
    span_len = end_frame - start_frame
    if span_len <= 0:
        raise ValueError(f"Invalid frame range [{start_frame}, {end_frame}).")

    assembled: np.ndarray | None = None
    filled = np.zeros(span_len, dtype=bool)

    for seg in sorted(segments, key=lambda s: int(s["start"])):
        seg_s = int(seg["start"])
        seg_e = int(seg["end"])
        seg_file = seg["file"]
        ov_s = max(start_frame, seg_s)
        ov_e = min(end_frame, seg_e)
        if ov_e <= ov_s:
            continue
        if not os.path.isfile(seg_file):
            raise FileNotFoundError(f"Cached depth segment missing: {seg_file}")

        with np.load(seg_file) as data:
            seg_arr = np.asarray(data["depth"], dtype=np.float32)

        if assembled is None:
            assembled = np.empty((span_len, seg_arr.shape[1], seg_arr.shape[2]), dtype=np.float32)

        src_i0 = ov_s - seg_s
        src_i1 = ov_e - seg_s
        dst_i0 = ov_s - start_frame
        dst_i1 = ov_e - start_frame
        assembled[dst_i0:dst_i1] = seg_arr[src_i0:src_i1]
        filled[dst_i0:dst_i1] = True

    if assembled is None or not bool(np.all(filled)):
        missing_idx = np.where(~filled)[0] if assembled is not None else np.arange(span_len)
        first_miss = int(start_frame + missing_idx[0])
        raise RuntimeError(
            f"Cached depth segments do not cover requested frame {first_miss} in [{start_frame}, {end_frame})."
        )

    return assembled


def run_cpu_export_source(
    source_path: str,
    segments: list[dict[str, Any]],
    start_frame: int,
    end_frame: int,
    disp_low: float,
    disp_high: float,
    export_gray_path: str,
    ffmpeg_bin: str | None,
) -> int:
    """Writes the ONE depth video of a source: the whole source length, depth where cached and black where not generated yet.

    Frames are streamed segment by segment (one .npz in memory at a time), so a long source never needs its whole depth array in RAM.
    """
    try:
        if not ffmpeg_bin:
            raise RuntimeError("ffmpeg executable not found for depth video export.")
        if not export_gray_path:
            raise RuntimeError("No output path for the depth video.")

        span_len = end_frame - start_frame
        if span_len <= 0:
            raise ValueError(f"Invalid frame range [{start_frame}, {end_frame}).")

        ordered = sorted(segments, key=lambda s: (int(s["start"]), int(s["end"])))
        owner = np.full(span_len, -1, dtype=np.int32)
        for si, seg in enumerate(ordered):
            ov_s = max(start_frame, int(seg["start"]))
            ov_e = min(end_frame, int(seg["end"]))
            if ov_e > ov_s and os.path.isfile(seg["file"]):
                owner[ov_s - start_frame : ov_e - start_frame] = si  # a later segment wins an overlap, like assemble_cached_depth
        covered = int(np.count_nonzero(owner >= 0))
        if covered == 0:
            raise RuntimeError("No cached depth frames to export.")

        cap_probe = open_video_capture(source_path)
        orig_w = int(cap_probe.get(cv2.CAP_PROP_FRAME_WIDTH))
        orig_h = int(cap_probe.get(cv2.CAP_PROP_FRAME_HEIGHT))
        fps = float(cap_probe.get(cv2.CAP_PROP_FPS))
        if not np.isfinite(fps) or fps <= 0.0:
            fps = 25.0
        cap_probe.release()

        def load_segment(si: int) -> np.ndarray:
            with np.load(ordered[si]["file"]) as data:
                return np.asarray(data["depth"], dtype=np.float32)

        if disp_high <= disp_low:
            first_si = int(owner[owner >= 0][0])
            disp_low, disp_high = compute_disp_bounds(depth_to_disparity(load_segment(first_si)))

        out_w, out_h = proxy_like_size(orig_w, orig_h)  # the depth video is proxy sized: playback decodes it
        black = np.zeros((out_h, out_w, 3), dtype=np.uint8)

        # Temporal de-flicker (frames each side; 0 = off). Softens subtle frame-to-frame depth shimmer before gradient-sensitive
        # effects like Relight. SPARKY_DEPTH_TSMOOTH overrides the default of 3 (7 frame window).
        try:
            t_radius = max(0, min(8, int(os.environ.get("SPARKY_DEPTH_TSMOOTH", "3"))))
        except ValueError:
            t_radius = 3
        seg_cache: dict[int, np.ndarray] = {}

        def get_segment(si: int) -> np.ndarray:
            if si not in seg_cache:
                if len(seg_cache) >= 2:
                    seg_cache.pop(next(iter(seg_cache)))
                seg_cache[si] = load_segment(si)
            return seg_cache[si]

        def disp_at(j: int) -> np.ndarray | None:
            """Disparity of frame j of the span (float), None where nothing is generated."""
            if j < 0 or j >= span_len:
                return None
            sj = int(owner[j])
            if sj < 0:
                return None
            arr = get_segment(sj)
            loc = min(max(start_frame + j - int(ordered[sj]["start"]), 0), arr.shape[0] - 1)
            return depth_to_disparity(arr[loc])

        disp_cache: dict[int, np.ndarray | None] = {}
        os.makedirs(os.path.dirname(os.path.abspath(export_gray_path)), exist_ok=True)
        tmp_path = export_gray_path + ".tmp.mp4"
        proc = start_proxy_like_writer(ffmpeg_bin, out_w, out_h, fps, tmp_path)
        written = 0
        try:
            for idx in range(span_len):
                si = int(owner[idx])
                if si < 0:
                    frame_bgr = black
                else:
                    if t_radius > 0:
                        for j in range(idx - t_radius, idx + t_radius + 1):
                            if j not in disp_cache:
                                disp_cache[j] = disp_at(j)
                        for j in [k for k in disp_cache if k < idx - t_radius]:
                            del disp_cache[j]
                        window = [disp_cache.get(j) for j in range(idx - t_radius, idx + t_radius + 1)]
                        disp = temporal_smooth_disp(window, t_radius, disp_high - disp_low)
                    else:
                        arr = get_segment(si)
                        local = start_frame + idx - int(ordered[si]["start"])
                        local = min(max(local, 0), arr.shape[0] - 1)
                        disp = depth_to_disparity(arr[local])
                    disp_u8 = normalize_disp_u8(disp, disp_low, disp_high)
                    frame_bgr, _ = render_depth_pair(disp_u8, out_w, out_h, None)
                if proc.stdin is not None:
                    proc.stdin.write(frame_bgr.tobytes())
                written += 1
            close_ffmpeg_writer(proc, "gray")
            proc = None
        finally:
            if proc is not None:
                if proc.stdin is not None and not proc.stdin.closed:
                    proc.stdin.close()
                proc.kill()
                proc.wait()

        os.replace(tmp_path, export_gray_path)  # the old depth video stays playable until the new one is complete

        print(
            json.dumps(
                {
                    "ok": True,
                    "frames_written": written,
                    "covered_frames": covered,
                    "width": orig_w,
                    "height": orig_h,
                    "fps": fps,
                    "export_gray_path": export_gray_path,
                    "export_vis_path": "",
                    "preview_path": "",
                }
            )
        )
        return 0
    except Exception as exc:
        print(json.dumps({"ok": False, "error": str(exc)}))
        return 1


def run_cpu_export(req_json_path: str) -> int:
    """CPU-only export mode (never imports torch): writes MP4/PNG + preview from cached .npz segments."""
    try:
        with open(req_json_path, "r", encoding="utf-8") as fh:
            req = json.load(fh)

        media_type = req.get("media_type", "video")
        source_path = req["source_path"]
        segments = req.get("segments") or []
        start_frame = int(req.get("start_frame", 0))
        end_frame = int(req.get("end_frame", 1))
        disp_low = float(req.get("disp_low", 0.0))
        disp_high = float(req.get("disp_high", 0.0))
        export_gray_path = req.get("export_gray_path") or ""
        export_vis_path = req.get("export_vis_path") or ""
        preview_path = req.get("preview_path") or ""
        ffmpeg_bin = req.get("ffmpeg_path") or shutil.which("ffmpeg")

        if media_type == "image":
            depth_arr = assemble_cached_depth(segments, 0, 1)
            rgb = np.asarray(Image.open(source_path).convert("RGB"))
            orig_h, orig_w = rgb.shape[:2]
            orig_bgr = cv2.cvtColor(rgb, cv2.COLOR_RGB2BGR)

            disp = depth_to_disparity(depth_arr[0])
            if disp_high <= disp_low:
                disp_low, disp_high = compute_disp_bounds(disp)
            disp_u8 = normalize_disp_u8(disp, disp_low, disp_high)
            gray_bgr, vis_bgr = render_depth_pair(disp_u8, orig_w, orig_h, orig_bgr)

            if export_gray_path:
                os.makedirs(os.path.dirname(os.path.abspath(export_gray_path)), exist_ok=True)
                cv2.imwrite(export_gray_path, gray_bgr[:, :, 0])
            if export_vis_path and vis_bgr is not None:
                os.makedirs(os.path.dirname(os.path.abspath(export_vis_path)), exist_ok=True)
                cv2.imwrite(export_vis_path, vis_bgr)
            if preview_path:
                save_preview_png(orig_bgr, disp_u8, preview_path)

            print(
                json.dumps(
                    {
                        "ok": True,
                        "frames_written": 1,
                        "width": orig_w,
                        "height": orig_h,
                        "fps": 0.0,
                        "export_gray_path": export_gray_path,
                        "export_vis_path": export_vis_path,
                        "preview_path": preview_path,
                    }
                )
            )
            return 0

        if bool(req.get("allow_gaps", False)):
            return run_cpu_export_source(
                source_path, segments, start_frame, end_frame, disp_low, disp_high, export_gray_path, ffmpeg_bin
            )

        if not ffmpeg_bin:
            raise RuntimeError("ffmpeg executable not found for depth video export.")

        depths = assemble_cached_depth(segments, start_frame, end_frame)
        inv_d = depth_to_disparity(depths)
        if disp_high <= disp_low:
            disp_low, disp_high = compute_disp_bounds(inv_d)

        span_len = depths.shape[0]
        mid_local = span_len // 2

        cap_probe = open_video_capture(source_path)
        orig_w = int(cap_probe.get(cv2.CAP_PROP_FRAME_WIDTH))
        orig_h = int(cap_probe.get(cv2.CAP_PROP_FRAME_HEIGHT))
        fps = float(cap_probe.get(cv2.CAP_PROP_FPS))
        if not np.isfinite(fps) or fps <= 0.0:
            fps = 25.0
        cap_probe.release()

        cap_vis: cv2.VideoCapture | None = None
        if export_vis_path:
            cap_vis, orig_w, orig_h, fps, _ = open_video_at_frame(source_path, start_frame)
        elif preview_path:
            cap_mid, _, _, _, _ = open_video_at_frame(source_path, start_frame + mid_local)
            try:
                ok_mid, mid_bgr = cap_mid.read()
                if ok_mid:
                    mid_u8 = normalize_disp_u8(inv_d[mid_local], disp_low, disp_high)
                    save_preview_png(mid_bgr, mid_u8, preview_path)
            finally:
                cap_mid.release()

        proc_gray: subprocess.Popen[bytes] | None = None
        proc_vis: subprocess.Popen[bytes] | None = None
        written = 0
        try:
            if export_gray_path:
                proc_gray = start_ffmpeg_writer(ffmpeg_bin, orig_w, orig_h, fps, export_gray_path)
            if export_vis_path:
                proc_vis = start_ffmpeg_writer(ffmpeg_bin, orig_w * 2, orig_h, fps, export_vis_path)

            for idx in range(span_len):
                disp_u8 = normalize_disp_u8(inv_d[idx], disp_low, disp_high)
                bgr_frame = None
                if cap_vis is not None:
                    ok, bgr_frame = cap_vis.read()
                    if not ok:
                        break
                    if preview_path and idx == mid_local:
                        save_preview_png(bgr_frame, disp_u8, preview_path)

                gray_bgr, vis_bgr = render_depth_pair(disp_u8, orig_w, orig_h, bgr_frame)
                if proc_gray is not None and proc_gray.stdin is not None:
                    proc_gray.stdin.write(gray_bgr.tobytes())
                if proc_vis is not None and proc_vis.stdin is not None and vis_bgr is not None:
                    proc_vis.stdin.write(vis_bgr.tobytes())
                written += 1

            if proc_gray is not None:
                close_ffmpeg_writer(proc_gray, "gray")
                proc_gray = None
            if proc_vis is not None:
                close_ffmpeg_writer(proc_vis, "vis")
                proc_vis = None
        finally:
            if cap_vis is not None:
                cap_vis.release()
            for proc in (proc_gray, proc_vis):
                if proc is not None:
                    if proc.stdin is not None and not proc.stdin.closed:
                        proc.stdin.close()
                    proc.kill()
                    proc.wait()

        print(
            json.dumps(
                {
                    "ok": True,
                    "frames_written": written,
                    "width": orig_w,
                    "height": orig_h,
                    "fps": fps,
                    "export_gray_path": export_gray_path,
                    "export_vis_path": export_vis_path,
                    "preview_path": preview_path,
                }
            )
        )
        return 0
    except Exception as exc:
        print(json.dumps({"ok": False, "error": str(exc)}))
        return 1


def read_exact(stream, n: int) -> bytes:
    buf = bytearray()
    while len(buf) < n:
        chunk = stream.read(n - len(buf))
        if not chunk:
            raise EOFError("stdin closed")
        buf.extend(chunk)
    return bytes(buf)


def write_response(stream, ok: bool, payload: dict[str, Any]) -> None:
    raw = json.dumps(payload, ensure_ascii=False).encode("utf-8")
    stream.write(b"\x01" if ok else b"\x00")
    stream.write(struct.pack("<I", len(raw)))
    stream.write(raw)


def compute_anchor_scale(anchor_depths: np.ndarray, generated_depths: np.ndarray) -> float | None:
    """Compute robust median scale ratio so generated depth matches an adjacent cached segment."""
    if anchor_depths.shape[0] != generated_depths.shape[0] or anchor_depths.shape[0] == 0:
        return None
    if anchor_depths.shape[1:] != generated_depths.shape[1:]:
        return None
    mask = (
        np.isfinite(anchor_depths)
        & np.isfinite(generated_depths)
        & (anchor_depths > 1e-4)
        & (generated_depths > 1e-4)
    )
    if not np.any(mask):
        return None
    scale = float(np.median(anchor_depths[mask] / generated_depths[mask]))
    if not np.isfinite(scale) or scale <= 0.0:
        return None
    return scale


def apply_boundary_anchors(
    span_depths: np.ndarray,
    aligned_full: np.ndarray,
    actual_left_ctx: int,
    actual_right_ctx: int,
    left_anchor: dict[str, Any] | None,
    right_anchor: dict[str, Any] | None,
) -> np.ndarray:
    """Scale-align generated span in-place to existing left and/or right cached segments."""
    s_left: float | None = None
    s_right: float | None = None

    if left_anchor and actual_left_ctx > 0 and os.path.isfile(left_anchor.get("file", "")):
        with np.load(left_anchor["file"]) as data:
            anc = data["depth"]
            if anc.shape[0] >= actual_left_ctx:
                s_left = compute_anchor_scale(
                    np.asarray(anc[-actual_left_ctx:], dtype=np.float32),
                    np.asarray(aligned_full[:actual_left_ctx], dtype=np.float32),
                )

    if right_anchor and actual_right_ctx > 0 and os.path.isfile(right_anchor.get("file", "")):
        with np.load(right_anchor["file"]) as data:
            anc = data["depth"]
            if anc.shape[0] >= actual_right_ctx:
                s_right = compute_anchor_scale(
                    np.asarray(anc[:actual_right_ctx], dtype=np.float32),
                    np.asarray(aligned_full[-actual_right_ctx:], dtype=np.float32),
                )

    if s_left is None and s_right is None:
        return span_depths

    out_dtype = span_depths.dtype
    n_frames = span_depths.shape[0]
    if s_left is not None and s_right is not None:
        scales = np.linspace(s_left, s_right, n_frames, dtype=np.float32)
        for i in range(n_frames):
            span_depths[i] = (span_depths[i].astype(np.float32) * float(scales[i])).astype(out_dtype)
    else:
        scale = float(s_left if s_left is not None else s_right)
        for i in range(n_frames):
            span_depths[i] = (span_depths[i].astype(np.float32) * scale).astype(out_dtype)
    return span_depths


def run_worker(repo_dir: str) -> None:
    # Duplicate fd 1 for binary responses and route Python stdout -> stderr so model logs never corrupt the pipe.
    proto_out = os.fdopen(os.dup(1), "wb", buffering=0)
    os.dup2(2, 1)
    sys.stdout = sys.stderr
    proto_in = sys.stdin.buffer

    if sys.platform == "win32":
        import msvcrt

        msvcrt.setmode(sys.stdin.fileno(), os.O_BINARY)
        msvcrt.setmode(proto_out.fileno(), os.O_BINARY)

    faulthandler.enable(file=sys.stderr)

    src_dir = os.path.join(repo_dir, "src")
    if os.path.isdir(src_dir) and src_dir not in sys.path:
        sys.path.insert(0, src_dir)

    import torch

    if torch.cuda.is_available():
        torch.backends.cuda.matmul.allow_tf32 = True
        torch.backends.cudnn.allow_tf32 = True

    from depth_pro_2 import PRESETS, create_model_and_transforms, load_rgb

    device = torch.device("cuda" if torch.cuda.is_available() else "cpu")
    if device.type == "cuda":
        precision = torch.bfloat16 if torch.cuda.is_bf16_supported() else torch.float16
    else:
        precision = torch.float32

    loaded_model_id: str | None = None
    model: Any = None
    transform: Any = None

    def ensure_model(model_id: str) -> tuple[Any, Any]:
        nonlocal loaded_model_id, model, transform
        if model_id not in PRESETS:
            raise ValueError(
                f"Unknown Depth Pro 2 model_id {model_id!r}; expected one of {sorted(PRESETS)}."
            )
        if model is not None and transform is not None and loaded_model_id == model_id:
            return model, transform
        if model is not None:
            del model
            model = None
            transform = None
            gc.collect()
            if device.type == "cuda":
                torch.cuda.empty_cache()
        loaded, xform = create_model_and_transforms(model_id, device=device, precision=precision)
        if device.type == "cuda":
            torch.cuda.synchronize(device)
            torch.cuda.empty_cache()
        model = loaded
        transform = xform
        loaded_model_id = model_id
        return loaded, xform

    default_model_id = os.environ.get("SPARKY_DEPTHPRO2_MODEL", "depthpro2-s")
    ensure_model(default_model_id)

    proto_out.write(b"DP2D")

    while True:
        hdr = proto_in.read(4)
        if not hdr:
            break
        if len(hdr) < 4:
            hdr += read_exact(proto_in, 4 - len(hdr))
        length = struct.unpack("<I", hdr)[0]
        req = json.loads(read_exact(proto_in, length).decode("utf-8"))

        try:
            op = req.get("op")
            model_id = req.get("model_id") or default_model_id
            active_model, active_transform = ensure_model(model_id)

            if op == "generate_image":
                t0 = time.perf_counter()
                source_path = req["source_path"]
                process_res = int(req.get("process_res") or 1280)
                cache_dir = req["cache_dir"]
                export_gray_path = req.get("export_gray_path") or ""
                export_vis_path = req.get("export_vis_path") or ""
                preview_path = req.get("preview_path") or ""

                try:
                    rgb, f_px = load_rgb(source_path)
                except Exception:
                    rgb = np.asarray(Image.open(source_path).convert("RGB"))
                    f_px = None
                orig_h, orig_w = rgb.shape[:2]
                orig_bgr = cv2.cvtColor(rgb, cv2.COLOR_RGB2BGR)

                rgb_in, scale = resize_for_process_res(rgb, process_res)
                f_px_in = None if f_px is None else float(f_px) * scale

                with torch.inference_mode():
                    pred = active_model.infer(active_transform(rgb_in), f_px=f_px_in)
                    depth_t = pred["depth"]
                    if depth_t is None:
                        raise RuntimeError("Depth Pro 2 returned empty depth tensor.")
                    depth = depth_t.float().cpu().numpy()
                if device.type == "cuda":
                    torch.cuda.synchronize(device)
                    torch.cuda.empty_cache()

                if depth.ndim == 2:
                    depth = depth[None, ...]
                depth_h, depth_w = depth.shape[1], depth.shape[2]

                seg_dir = os.path.join(cache_dir, "segments")
                os.makedirs(seg_dir, exist_ok=True)
                seg_file = os.path.join(seg_dir, "seg_000000_000001.npz")
                np.savez_compressed(
                    seg_file,
                    depth=depth[:1].astype(np.float16),
                    start_frame=np.int32(0),
                    end_frame=np.int32(1),
                )

                disp = depth_to_disparity(depth[0])
                disp_low, disp_high = compute_disp_bounds(disp)
                disp_u8 = normalize_disp_u8(disp, disp_low, disp_high)
                gray_bgr, vis_bgr = render_depth_pair(disp_u8, orig_w, orig_h, orig_bgr)

                if export_gray_path:
                    os.makedirs(os.path.dirname(os.path.abspath(export_gray_path)), exist_ok=True)
                    cv2.imwrite(export_gray_path, gray_bgr[:, :, 0])
                if export_vis_path and vis_bgr is not None:
                    os.makedirs(os.path.dirname(os.path.abspath(export_vis_path)), exist_ok=True)
                    cv2.imwrite(export_vis_path, vis_bgr)
                if preview_path:
                    save_preview_png(orig_bgr, disp_u8, preview_path)

                write_response(
                    proto_out,
                    True,
                    {
                        "ok": True,
                        "width": orig_w,
                        "height": orig_h,
                        "depth_width": depth_w,
                        "depth_height": depth_h,
                        "disp_low": disp_low,
                        "disp_high": disp_high,
                        "segment_file": seg_file,
                        "elapsed_sec": round(time.perf_counter() - t0, 3),
                    },
                )
            elif op == "generate_video_span":
                t0 = time.perf_counter()
                source_path = req["source_path"]
                process_res = int(req.get("process_res") or 1280)
                window_size = max(1, int(req.get("window_size") or 16))
                overlap = max(
                    0,
                    min(window_size - 1, int(req.get("overlap") if req.get("overlap") is not None else 4)),
                )
                start_frame = max(0, int(req["start_frame"]))
                end_frame = int(req["end_frame"])
                cache_dir = req["cache_dir"]
                left_anchor = req.get("left_anchor")
                right_anchor = req.get("right_anchor")

                cap_probe = open_video_capture(source_path)
                orig_w = int(cap_probe.get(cv2.CAP_PROP_FRAME_WIDTH))
                orig_h = int(cap_probe.get(cv2.CAP_PROP_FRAME_HEIGHT))
                fps = float(cap_probe.get(cv2.CAP_PROP_FPS))
                if not np.isfinite(fps) or fps <= 0.0:
                    fps = 25.0
                total_frames = int(cap_probe.get(cv2.CAP_PROP_FRAME_COUNT))
                cap_probe.release()

                if total_frames > 0:
                    end_frame = min(end_frame, total_frames)
                if end_frame <= start_frame:
                    raise ValueError(f"Empty video span [{start_frame}, {end_frame}).")

                left_ctx = min(overlap, start_frame) if left_anchor and overlap > 0 else 0
                right_ctx = (
                    min(overlap, max(0, total_frames - end_frame))
                    if right_anchor and overlap > 0 and total_frames > 0
                    else 0
                )

                read_start = start_frame - left_ctx
                read_end = end_frame + right_ctx
                target_decode = read_end - read_start

                candidates: list[tuple[int, int]] = [(window_size, overlap)]
                half_w = max(1, window_size // 2)
                for w_cand, ov_cand in ((min(8, half_w), min(overlap, 2)), (4, 1), (1, 0)):
                    ov_cand = max(0, min(w_cand - 1, ov_cand))
                    if w_cand < window_size and (w_cand, ov_cand) not in candidates:
                        candidates.append((w_cand, ov_cand))

                frame_depths: list[np.ndarray] | None = None
                decoded_frames = 0
                last_oom: Exception | None = None
                for win_cand, ov_cand in candidates:
                    collected: list[np.ndarray] = []
                    decoded_this = [0]

                    def iter_transformed_frames():
                        cap_stream, _, _, _, _ = open_video_at_frame(source_path, read_start)
                        try:
                            for _ in range(target_decode):
                                ok, bgr = cap_stream.read()
                                if not ok:
                                    break
                                rgb = cv2.cvtColor(bgr, cv2.COLOR_BGR2RGB)
                                rgb_in, _ = resize_for_process_res(rgb, process_res)
                                decoded_this[0] += 1
                                yield active_transform(rgb_in)
                        finally:
                            cap_stream.release()

                    try:
                        if device.type == "cuda":
                            torch.cuda.empty_cache()
                        with torch.inference_mode():
                            for pred in active_model.infer_video(
                                iter_transformed_frames(), window=win_cand, overlap=ov_cand, mode="buffered"
                            ):
                                d_t = pred["depth"]
                                if d_t is None:
                                    raise RuntimeError("Depth Pro 2 returned empty depth tensor.")
                                collected.append(d_t.to(dtype=torch.float16).cpu().numpy())
                        if device.type == "cuda":
                            torch.cuda.synchronize(device)
                        frame_depths = collected
                        decoded_frames = decoded_this[0]
                        break
                    except torch.cuda.OutOfMemoryError as exc:
                        last_oom = exc
                        collected.clear()
                        gc.collect()
                        if device.type == "cuda":
                            torch.cuda.empty_cache()

                if frame_depths is None:
                    raise RuntimeError(f"CUDA out of memory during Depth Pro 2 inference: {last_oom}")

                if decoded_frames <= left_ctx or len(frame_depths) <= left_ctx:
                    raise RuntimeError(
                        f"Video decoded only {decoded_frames} frames starting at {read_start}."
                    )

                requested_len = end_frame - start_frame
                reached_eof = decoded_frames < target_decode
                actual_span_len = min(requested_len, len(frame_depths) - left_ctx)
                actual_end = start_frame + actual_span_len
                actual_right_ctx = max(0, len(frame_depths) - (left_ctx + actual_span_len))

                aligned_full = np.stack(frame_depths, axis=0)
                del frame_depths
                span_depths = (
                    np.ascontiguousarray(aligned_full[left_ctx : left_ctx + actual_span_len])
                    if (left_ctx > 0 or actual_right_ctx > 0)
                    else aligned_full
                )
                span_depths = apply_boundary_anchors(
                    span_depths,
                    aligned_full,
                    left_ctx,
                    actual_right_ctx,
                    left_anchor,
                    right_anchor,
                )
                del aligned_full

                depth_h, depth_w = span_depths.shape[1], span_depths.shape[2]
                seg_dir = os.path.join(cache_dir, "segments")
                os.makedirs(seg_dir, exist_ok=True)
                seg_file = os.path.join(seg_dir, f"seg_{start_frame:06d}_{actual_end:06d}.npz")
                np.savez_compressed(
                    seg_file,
                    depth=span_depths,
                    start_frame=np.int32(start_frame),
                    end_frame=np.int32(actual_end),
                )

                sample_stride = max(1, span_depths.shape[0] // 60)
                disp_sample = depth_to_disparity(span_depths[::sample_stride])
                disp_low, disp_high = compute_disp_bounds(disp_sample)
                del disp_sample, span_depths
                gc.collect()
                if device.type == "cuda":
                    torch.cuda.empty_cache()

                write_response(
                    proto_out,
                    True,
                    {
                        "ok": True,
                        "width": orig_w,
                        "height": orig_h,
                        "fps": fps,
                        "total_frames": actual_end if reached_eof else (total_frames if total_frames > 0 else actual_end),
                        "depth_width": depth_w,
                        "depth_height": depth_h,
                        "start_frame": start_frame,
                        "end_frame": actual_end,
                        "segment_file": seg_file,
                        "disp_low": disp_low,
                        "disp_high": disp_high,
                        "elapsed_sec": round(time.perf_counter() - t0, 3),
                    },
                )
            else:
                raise ValueError(f"Unknown depth worker operation: {op}")
        except Exception as exc:
            write_response(proto_out, False, {"ok": False, "error": str(exc)})


def main() -> None:
    if len(sys.argv) >= 3 and sys.argv[1] == "--export":
        sys.exit(run_cpu_export(sys.argv[2]))

    if len(sys.argv) < 2:
        sys.stderr.write("depth_worker: missing repo_dir argument\n")
        sys.exit(2)

    run_worker(os.path.abspath(sys.argv[1]))


if __name__ == "__main__":
    main()
