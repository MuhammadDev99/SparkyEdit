"""RIFE v4.25 frame-interpolation worker for SparkyEdit."""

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
from typing import Any

import cv2
import numpy as np
import torch
import torch.nn as nn
import torch.nn.functional as F


def conv(
    in_planes: int,
    out_planes: int,
    kernel_size: int = 3,
    stride: int = 1,
    padding: int = 1,
    dilation: int = 1,
) -> nn.Sequential:
    return nn.Sequential(
        nn.Conv2d(
            in_planes,
            out_planes,
            kernel_size=kernel_size,
            stride=stride,
            padding=padding,
            dilation=dilation,
            bias=True,
        ),
        nn.LeakyReLU(0.2, True),
    )


class Head(nn.Module):
    def __init__(self) -> None:
        super().__init__()
        self.cnn0 = nn.Conv2d(3, 16, 3, 2, 1)
        self.cnn1 = nn.Conv2d(16, 16, 3, 1, 1)
        self.cnn2 = nn.Conv2d(16, 16, 3, 1, 1)
        self.cnn3 = nn.ConvTranspose2d(16, 4, 4, 2, 1)
        self.relu = nn.LeakyReLU(0.2, True)

    def forward(self, x: torch.Tensor) -> torch.Tensor:
        x = x.clamp(0.0, 1.0)
        x = self.relu(self.cnn0(x))
        x = self.relu(self.cnn1(x))
        x = self.relu(self.cnn2(x))
        return self.cnn3(x)


class ResConv(nn.Module):
    def __init__(self, c: int, dilation: int = 1) -> None:
        super().__init__()
        self.conv = nn.Conv2d(c, c, 3, 1, dilation, dilation=dilation, groups=1)
        self.beta = nn.Parameter(torch.ones((1, c, 1, 1)), requires_grad=True)
        self.relu = nn.LeakyReLU(0.2, True)

    def forward(self, x: torch.Tensor) -> torch.Tensor:
        return self.relu(self.conv(x) * self.beta + x)


class IFBlock(nn.Module):
    def __init__(self, in_planes: int, c: int = 64) -> None:
        super().__init__()
        self.conv0 = nn.Sequential(
            conv(in_planes, c // 2, 3, 2, 1),
            conv(c // 2, c, 3, 2, 1),
        )
        self.convblock = nn.Sequential(
            ResConv(c),
            ResConv(c),
            ResConv(c),
            ResConv(c),
            ResConv(c),
            ResConv(c),
            ResConv(c),
            ResConv(c),
        )
        self.lastconv = nn.Sequential(nn.ConvTranspose2d(c, 4 * 13, 4, 2, 1), nn.PixelShuffle(2))

    def forward(
        self,
        x: torch.Tensor,
        flow: torch.Tensor | None = None,
        scale: float = 1.0,
    ) -> tuple[torch.Tensor, torch.Tensor, torch.Tensor]:
        x = F.interpolate(x, scale_factor=1.0 / scale, mode="bilinear", align_corners=False)
        if flow is not None:
            flow = F.interpolate(flow, scale_factor=1.0 / scale, mode="bilinear", align_corners=False) / scale
            x = torch.cat((x, flow), 1)
        feat = self.conv0(x)
        feat = self.convblock(feat)
        tmp = self.lastconv(feat)
        tmp = F.interpolate(tmp, scale_factor=scale, mode="bilinear", align_corners=False)
        flow = tmp[:, :4] * scale
        mask = tmp[:, 4:5]
        feat_out = tmp[:, 5:]
        return flow, mask, feat_out


def warp(
    ten_input: torch.Tensor,
    ten_flow: torch.Tensor,
    ten_flow_div: torch.Tensor,
    backwarp_ten_grid: torch.Tensor,
) -> torch.Tensor:
    dtype = ten_input.dtype
    ten_input_f = ten_input.to(torch.float32)
    ten_flow_f = ten_flow.to(torch.float32)
    ten_flow_f = torch.cat([ten_flow_f[:, 0:1] / ten_flow_div[0], ten_flow_f[:, 1:2] / ten_flow_div[1]], 1)
    g = (backwarp_ten_grid + ten_flow_f).permute(0, 2, 3, 1)
    return F.grid_sample(input=ten_input_f, grid=g, mode="bilinear", padding_mode="border", align_corners=True).to(dtype)


class IFNet(nn.Module):
    """RIFE v4.25 Intermediate Flow Estimation Network."""

    def __init__(self) -> None:
        super().__init__()
        self.block0 = IFBlock(7 + 8, c=192)
        self.block1 = IFBlock(8 + 4 + 8 + 8, c=128)
        self.block2 = IFBlock(8 + 4 + 8 + 8, c=96)
        self.block3 = IFBlock(8 + 4 + 8 + 8, c=64)
        self.block4 = IFBlock(8 + 4 + 8 + 8, c=32)
        self.encode = Head()

    def forward(
        self,
        img0: torch.Tensor,
        img1: torch.Tensor,
        timestep: torch.Tensor,
        ten_flow_div: torch.Tensor,
        backwarp_ten_grid: torch.Tensor,
        f0: torch.Tensor,
        f1: torch.Tensor,
        scale: float = 1.0,
    ) -> torch.Tensor:
        img0 = img0.clamp(0.0, 1.0)
        img1 = img1.clamp(0.0, 1.0)
        scale_list = [16.0 / scale, 8.0 / scale, 4.0 / scale, 2.0 / scale, 1.0 / scale]
        blocks = [self.block0, self.block1, self.block2, self.block3, self.block4]

        warped_img0 = img0
        warped_img1 = img1
        flow = None
        mask = None
        feat = None

        for i in range(5):
            if flow is None:
                flow, mask, feat = blocks[i](
                    torch.cat((img0, img1, f0, f1, timestep), 1),
                    None,
                    scale=scale_list[i],
                )
            else:
                wf0 = warp(f0, flow[:, :2], ten_flow_div, backwarp_ten_grid)
                wf1 = warp(f1, flow[:, 2:4], ten_flow_div, backwarp_ten_grid)
                fd, mask, feat = blocks[i](
                    torch.cat((warped_img0, warped_img1, wf0, wf1, timestep, mask, feat), 1),
                    flow,
                    scale=scale_list[i],
                )
                flow = flow + fd

            warped_img0 = warp(img0, flow[:, :2], ten_flow_div, backwarp_ten_grid)
            warped_img1 = warp(img1, flow[:, 2:4], ten_flow_div, backwarp_ten_grid)

        mask = torch.sigmoid(mask)
        return warped_img0 * mask + warped_img1 * (1.0 - mask)


def read_exact(stream, n: int) -> bytes:
    buf = bytearray()
    while len(buf) < n:
        chunk = stream.read(n - len(buf))
        if not chunk:
            raise EOFError("Unexpected EOF on worker stdin")
        buf.extend(chunk)
    return bytes(buf)


def write_response(stream, ok: bool, payload: dict[str, Any]) -> None:
    raw = json.dumps(payload, ensure_ascii=False).encode("utf-8")
    stream.write(b"\x01" if ok else b"\x00")
    stream.write(struct.pack("<I", len(raw)))
    stream.write(raw)


def resolve_weights_path(tool_dir: str) -> str:
    env_weights = os.environ.get("SPARKY_RIFE_WEIGHTS", "").strip()
    if env_weights and os.path.isfile(env_weights):
        return env_weights
    candidate = os.path.join(tool_dir, "weights", "flownet.pkl")
    if os.path.isfile(candidate):
        return candidate
    raise FileNotFoundError(f"RIFE weights (flownet.pkl) not found in '{tool_dir}'.")


def load_rife_model(weights_path: str, device: torch.device, use_fp16: bool) -> IFNet:
    model = IFNet()
    state = torch.load(weights_path, map_location="cpu", weights_only=True)
    if isinstance(state, dict) and "state_dict" in state:
        state = state["state_dict"]
    cleaned = {}
    for k, v in state.items():
        name = k[7:] if k.startswith("module.") else k
        if name.startswith("teacher.") or name.startswith("caltime."):
            continue
        cleaned[name] = v
    model.load_state_dict(cleaned, strict=True)
    model.eval()
    model.to(device)
    if use_fp16:
        model.half()
    return model


def make_grid(w: int, h: int, device: torch.device) -> tuple[torch.Tensor, torch.Tensor]:
    ten_flow_div = torch.tensor([(w - 1.0) / 2.0, (h - 1.0) / 2.0], dtype=torch.float32, device=device)
    ten_hor = torch.linspace(-1.0, 1.0, w, dtype=torch.float32, device=device).view(1, 1, 1, w).expand(-1, -1, h, -1)
    ten_ver = torch.linspace(-1.0, 1.0, h, dtype=torch.float32, device=device).view(1, 1, h, 1).expand(-1, -1, -1, w)
    backwarp_ten_grid = torch.cat([ten_hor, ten_ver], 1)
    return ten_flow_div, backwarp_ten_grid


def bgr_to_tensor(bgr: np.ndarray, device: torch.device, dtype: torch.dtype, pad_w: int, pad_h: int) -> torch.Tensor:
    rgb = np.ascontiguousarray(bgr[:, :, ::-1])
    t = torch.from_numpy(rgb).to(device=device, non_blocking=True).permute(2, 0, 1).unsqueeze(0).to(dtype) / 255.0
    if pad_w > 0 or pad_h > 0:
        t = F.pad(t, (0, pad_w, 0, pad_h), mode="replicate")
    return t


def tensor_to_bgr(t: torch.Tensor, orig_w: int, orig_h: int) -> np.ndarray:
    cropped = t[0, :, :orig_h, :orig_w].clamp(0.0, 1.0)
    rgb = (cropped.permute(1, 2, 0) * 255.0).round().to(torch.uint8).cpu().numpy()
    return np.ascontiguousarray(rgb[:, :, ::-1])


def resolve_ffmpeg(req_ffmpeg: str | None) -> str:
    if req_ffmpeg and os.path.isfile(req_ffmpeg):
        return req_ffmpeg
    found = shutil.which("ffmpeg")
    if found:
        return found
    raise FileNotFoundError("ffmpeg executable not found.")


def generate_span(
    model: IFNet,
    device: torch.device,
    use_fp16: bool,
    req: dict[str, Any],
) -> dict[str, Any]:
    t0 = time.perf_counter()
    source_path = req["source_path"]
    start_frame = max(0, int(req["start_frame"]))
    end_frame = int(req["end_frame"])
    mult = max(2, int(req.get("multiplier") or 4))
    output_path = req["output_path"]
    ffmpeg_exe = resolve_ffmpeg(req.get("ffmpeg_path"))
    ffmpeg_lib_dir = (req.get("ffmpeg_lib_dir") or "").strip()

    if end_frame <= start_frame:
        raise ValueError(f"Invalid frame span [{start_frame}, {end_frame}).")

    cap = cv2.VideoCapture(source_path)
    if not cap.isOpened():
        raise RuntimeError(f"Failed to open video: {source_path}")

    proc = None
    tmp_path = f"{output_path}.tmp.mp4"
    frames_written = 0
    read_frames = 0

    try:
        fps = float(cap.get(cv2.CAP_PROP_FPS) or 0.0)
        if not np.isfinite(fps) or fps <= 0.0:
            fps = 30.0
        width = int(cap.get(cv2.CAP_PROP_FRAME_WIDTH) or 0)
        height = int(cap.get(cv2.CAP_PROP_FRAME_HEIGHT) or 0)
        if width <= 0 or height <= 0:
            raise RuntimeError(f"Invalid video dimensions {width}x{height} for {source_path}")

        if start_frame > 0:
            cap.set(cv2.CAP_PROP_POS_FRAMES, start_frame)

        ok, prev_bgr = cap.read()
        if not ok or prev_bgr is None:
            raise RuntimeError(f"Video decoded 0 frames starting at {start_frame}.")
        read_frames = 1

        target_count = end_frame - start_frame
        out_fps = fps * mult

        scale = 0.5 if max(width, height) > 1920 else 1.0
        align = max(64, int(round(64.0 / scale)))
        ph = ((height - 1) // align + 1) * align
        pw = ((width - 1) // align + 1) * align
        pad_w = pw - width
        pad_h = ph - height

        dtype = torch.float16 if use_fp16 else torch.float32
        ten_flow_div, backwarp_ten_grid = make_grid(pw, ph, device)

        out_dir = os.path.dirname(os.path.abspath(output_path))
        os.makedirs(out_dir, exist_ok=True)
        if os.path.exists(tmp_path):
            os.remove(tmp_path)

        gop = max(8, mult * 2)
        cmd = [
            ffmpeg_exe,
            "-y",
            "-loglevel",
            "error",
            "-f",
            "rawvideo",
            "-pix_fmt",
            "bgr24",
            "-s",
            f"{width}x{height}",
            "-r",
            f"{out_fps:.6f}",
            "-i",
            "-",
            "-an",
            "-c:v",
            "libx264",
            "-preset",
            "fast",
            "-crf",
            "16",
            "-pix_fmt",
            "yuv420p",
            "-g",
            str(gop),
            "-movflags",
            "+faststart",
            tmp_path,
        ]

        ff_env = os.environ.copy()
        if sys.platform != "win32":
            lib_dir = ffmpeg_lib_dir
            if not lib_dir:
                parent_dir = os.path.dirname(os.path.dirname(os.path.abspath(ffmpeg_exe)))
                if os.path.isdir(parent_dir) and any(n.startswith("libavdevice.so") for n in os.listdir(parent_dir)):
                    lib_dir = parent_dir
            if lib_dir and os.path.isdir(lib_dir):
                existing_ld = ff_env.get("LD_LIBRARY_PATH", "")
                ff_env["LD_LIBRARY_PATH"] = f"{lib_dir}{os.pathsep}{existing_ld}" if existing_ld else lib_dir

        proc = subprocess.Popen(cmd, stdin=subprocess.PIPE, stderr=subprocess.PIPE, env=ff_env)
        assert proc.stdin is not None

        try:
            with torch.inference_mode():
                t_prev = bgr_to_tensor(prev_bgr, device, dtype, pad_w, pad_h)
                f_prev = model.encode(t_prev)
                timestep_cache = [
                    torch.full((1, 1, ph, pw), k / float(mult), dtype=dtype, device=device)
                    for k in range(1, mult)
                ]

                for _ in range(1, target_count):
                    ok, curr_bgr = cap.read()
                    if not ok or curr_bgr is None:
                        break
                    read_frames += 1

                    prev_raw = prev_bgr.tobytes()
                    proc.stdin.write(prev_raw)
                    frames_written += 1

                    t_curr = bgr_to_tensor(curr_bgr, device, dtype, pad_w, pad_h)
                    f_curr = model.encode(t_curr)

                    mean_diff = float(torch.mean(torch.abs(t_curr - t_prev)).item())
                    if mean_diff < 1e-4:
                        for _ in range(1, mult):
                            proc.stdin.write(prev_raw)
                            frames_written += 1
                    else:
                        for ts in timestep_cache:
                            out_t = model(
                                t_prev,
                                t_curr,
                                ts,
                                ten_flow_div,
                                backwarp_ten_grid,
                                f_prev,
                                f_curr,
                                scale=scale,
                            )
                            out_bgr = tensor_to_bgr(out_t, width, height)
                            proc.stdin.write(out_bgr.tobytes())
                            frames_written += 1

                    prev_bgr = curr_bgr
                    t_prev = t_curr
                    f_prev = f_curr

                # Pad the final frame so the encoded MP4 has exact duration read_frames / fps at fps * mult.
                last_raw = prev_bgr.tobytes()
                for _ in range(mult):
                    proc.stdin.write(last_raw)
                    frames_written += 1

            proc.stdin.close()
        except BrokenPipeError:
            stderr_bytes = proc.stderr.read() if proc.stderr is not None else b""
            rc = proc.wait()
            err_msg = stderr_bytes.decode("utf-8", errors="replace").strip()
            raise RuntimeError(f"ffmpeg exited early (exit {rc}): {err_msg or 'broken pipe'}")

        stderr_bytes = proc.stderr.read() if proc.stderr is not None else b""
        rc = proc.wait()
        if rc != 0:
            err_msg = stderr_bytes.decode("utf-8", errors="replace").strip()
            raise RuntimeError(f"ffmpeg failed (exit {rc}): {err_msg}")

        os.replace(tmp_path, output_path)
    except Exception:
        if proc is not None:
            try:
                if proc.poll() is None:
                    proc.kill()
                    proc.wait()
            except Exception:
                pass
        if os.path.exists(tmp_path):
            try:
                os.remove(tmp_path)
            except Exception:
                pass
        raise
    finally:
        cap.release()
        gc.collect()
        if device.type == "cuda":
            torch.cuda.empty_cache()

    return {
        "ok": True,
        "output_path": output_path,
        "source_fps": fps,
        "output_fps": out_fps,
        "width": width,
        "height": height,
        "start_frame": start_frame,
        "end_frame": start_frame + read_frames,
        "frames_written": frames_written,
        "elapsed_sec": round(time.perf_counter() - t0, 3),
    }


def run_worker(tool_dir: str) -> None:
    proto_out = os.fdopen(os.dup(1), "wb", buffering=0)
    os.dup2(2, 1)
    sys.stdout = sys.stderr
    proto_in = sys.stdin.buffer

    if sys.platform == "win32":
        import msvcrt

        msvcrt.setmode(sys.stdin.fileno(), os.O_BINARY)
        msvcrt.setmode(proto_out.fileno(), os.O_BINARY)

    faulthandler.enable(file=sys.stderr)

    if torch.cuda.is_available():
        torch.backends.cuda.matmul.allow_tf32 = True
        torch.backends.cudnn.allow_tf32 = True

    device = torch.device("cuda" if torch.cuda.is_available() else "cpu")
    use_fp16 = device.type == "cuda"
    weights_path = resolve_weights_path(tool_dir)
    model = load_rife_model(weights_path, device, use_fp16)

    proto_out.write(b"RIFE")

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
            if op == "generate_span":
                resp = generate_span(model, device, use_fp16, req)
                write_response(proto_out, True, resp)
            else:
                raise ValueError(f"Unknown RIFE worker operation: {op}")
        except Exception as exc:
            write_response(proto_out, False, {"ok": False, "error": str(exc)})


def main() -> None:
    if len(sys.argv) < 2:
        sys.stderr.write("rife_worker: missing tool_dir argument\n")
        sys.exit(2)
    run_worker(os.path.abspath(sys.argv[1]))


if __name__ == "__main__":
    main()
