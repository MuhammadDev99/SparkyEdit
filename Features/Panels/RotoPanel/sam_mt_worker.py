import contextlib
import os
import struct
import sys
from collections import OrderedDict


def main() -> None:
    if len(sys.argv) < 2:
        sys.stderr.write("sam_mt_worker: missing repo_dir argument\n")
        sys.exit(2)

    repo_dir = os.path.abspath(sys.argv[1])

    # Duplicate fd 1 for raw binary responses and redirect Python stdout -> stderr
    # before importing torch / sam2 so library prints never corrupt the binary pipe.
    proto_out = os.fdopen(os.dup(1), "wb", buffering=0)
    os.dup2(2, 1)
    sys.stdout = sys.stderr
    proto_in = sys.stdin.buffer

    if sys.platform == "win32":
        import msvcrt
        msvcrt.setmode(sys.stdin.fileno(), os.O_BINARY)
        msvcrt.setmode(proto_out.fileno(), os.O_BINARY)

    os.chdir(repo_dir)
    if repo_dir not in sys.path:
        sys.path.insert(0, repo_dir)

    import numpy as np
    import torch
    import torch._dynamo
    import torch.nn.functional as F

    torch._dynamo.config.disable = True
    if torch.cuda.is_available():
        torch.backends.cuda.matmul.allow_tf32 = True
        torch.backends.cudnn.allow_tf32 = True
        device = torch.device("cuda")
    else:
        device = torch.device("cpu")

    from sam2.build_sam import build_sam2_video_predictor

    ckpt_path = os.path.join(repo_dir, "checkpoints", "sam-mt.pt")
    predictor = build_sam2_video_predictor(
        "configs/sam2.1/sam2.1_hiera_b+.yaml",
        ckpt_path,
        device=device,
        hydra_overrides_extra=[
            "++model.non_overlap_masks=false",
            "++model.compile_image_encoder=false",
        ],
    )

    image_size = int(predictor.image_size)
    img_mean = torch.tensor([0.485, 0.456, 0.406], dtype=torch.float32, device=device).view(1, 3, 1, 1)
    img_std = torch.tensor([0.229, 0.224, 0.225], dtype=torch.float32, device=device).view(1, 3, 1, 1)

    def read_exact(n: int) -> bytes:
        buf = bytearray()
        while len(buf) < n:
            chunk = proto_in.read(n - len(buf))
            if not chunk:
                raise EOFError("stdin closed")
            buf.extend(chunk)
        return bytes(buf)

    def rgb_bytes_to_tensor(rgb_bytes: bytes, w: int, h: int) -> torch.Tensor:
        arr = np.frombuffer(rgb_bytes, dtype=np.uint8).reshape(h, w, 3).copy()
        t = torch.from_numpy(arr).to(device=device, dtype=torch.float32).permute(2, 0, 1).unsqueeze(0) / 255.0
        if h != image_size or w != image_size:
            t = F.interpolate(t, size=(image_size, image_size), mode="bilinear", align_corners=False)
        t = (t - img_mean) / img_std
        return t.squeeze(0)

    def create_state(frame0_tensor: torch.Tensor, w: int, h: int, cached_feat=None) -> dict:
        state = {
            "images": [frame0_tensor],
            "num_frames": 1,
            "offload_video_to_cpu": False,
            "offload_state_to_cpu": False,
            "video_height": h,
            "video_width": w,
            "device": device,
            "storage_device": device,
            "point_inputs_per_obj": {},
            "mask_inputs_per_obj": {},
            "cached_features": {} if cached_feat is None else {0: cached_feat},
            "constants": {},
            "obj_id_to_idx": OrderedDict(),
            "obj_idx_to_id": OrderedDict(),
            "obj_ids": [],
            "output_dict_per_obj": {},
            "temp_output_dict_per_obj": {},
            "frames_tracked_per_obj": {},
        }
        if 0 not in state["cached_features"]:
            predictor._get_image_feature(state, frame_idx=0, batch_size=1)
        return state

    def sample_points_from_mask(mask_u8: np.ndarray, max_pts: int = 6, exclude_pts=None) -> list:
        valid = mask_u8 > 0
        if not np.any(valid):
            return []

        h, w = valid.shape
        work = valid
        if exclude_pts:
            ys_grid, xs_grid = np.ogrid[:h, :w]
            keep = valid.copy()
            r2 = 14.0 * 14.0
            for ex, ey in exclude_pts:
                keep &= ((xs_grid - ex) ** 2 + (ys_grid - ey) ** 2) > r2
            if np.any(keep):
                work = keep

        # Iterative 3x3 morphological erosion in PyTorch computes interior depth without extra deps.
        m = torch.from_numpy(work.astype(np.float32)).unsqueeze(0).unsqueeze(0)
        depth = m.clone()
        cur = m
        for _ in range(12):
            nxt = -F.max_pool2d(-cur, kernel_size=3, stride=1, padding=1)
            # Clear border since padding=0 only zeros values >=0; negative max_pool with padding=1 doesn't pad edges with 0.
            nxt[:, :, 0, :] = 0.0
            nxt[:, :, -1, :] = 0.0
            nxt[:, :, :, 0] = 0.0
            nxt[:, :, :, -1] = 0.0
            if float(nxt.sum().item()) <= 0.0:
                break
            depth += nxt
            cur = nxt

        depth_np = depth[0, 0].numpy()
        max_d = float(depth_np.max())
        min_d = min(4.0, max_d * 0.6) if max_d >= 2.0 else 1.0
        coords = np.argwhere(depth_np >= min_d)
        if len(coords) == 0:
            coords = np.argwhere(work)
        if len(coords) == 0:
            return []

        # Downsample candidates before greedy farthest-point selection.
        if len(coords) > 512:
            sel = np.linspace(0, len(coords) - 1, 512, dtype=np.int32)
            coords = coords[sel]

        depths = depth_np[coords[:, 0], coords[:, 1]]
        first_idx = int(np.argmax(depths))
        chosen = [first_idx]
        min_d2 = np.sum((coords.astype(np.float32) - coords[first_idx].astype(np.float32)) ** 2, axis=1)

        target_count = min(max_pts, len(coords))
        while len(chosen) < target_count:
            next_idx = int(np.argmax(min_d2))
            if min_d2[next_idx] < 16.0:
                break
            chosen.append(next_idx)
            d2 = np.sum((coords.astype(np.float32) - coords[next_idx].astype(np.float32)) ** 2, axis=1)
            min_d2 = np.minimum(min_d2, d2)

        return [(float(coords[i, 1]) + 0.5, float(coords[i, 0]) + 0.5) for i in chosen]

    def sparse_to_fg_mask(sparse_masks: torch.Tensor, h: int, w: int) -> np.ndarray:
        if sparse_masks.shape[-2:] != (h, w):
            sparse_masks = F.interpolate(
                sparse_masks.float(),
                size=(h, w),
                mode="bilinear",
                align_corners=False,
            )
        s = sparse_masks[:, 0]
        if s.shape[0] == 1:
            fg = s[0] > 0.0
        else:
            bg_max = torch.max(s[1:], dim=0).values
            fg = (s[0] > 0.0) & (s[0] > bg_max)
        return fg.to(dtype=torch.uint8, device="cpu").contiguous().numpy()

    def init_cond_session(rgb_bytes: bytes, w: int, h: int, fg_pts: list, bg_groups: list, use_cache: bool):
        cached_feat = cached_frame0_features if (use_cache and cached_frame0_bytes == rgb_bytes) else None
        img0 = rgb_bytes_to_tensor(rgb_bytes, w, h)
        state = create_state(img0, w, h, cached_feat=cached_feat)

        groups = [fg_pts] + [g for g in bg_groups if len(g) > 0]
        all_pts = [pt for g in groups for pt in g]
        points_per_obj = [len(g) for g in groups]

        pts_np = np.array(all_pts, dtype=np.float32)
        labels_np = np.ones((len(all_pts),), dtype=np.int32)

        predictor.add_new_points_or_box(
            inference_state=state,
            frame_idx=0,
            obj_id=0,
            points=pts_np,
            labels=labels_np,
            points_per_object=points_per_obj,
        )
        predictor.propagate_in_video_preflight(state)

        sparse = state["output_dict_per_obj"][0]["cond_frame_outputs"][0]["pred_masks_sparse"]
        mask = sparse_to_fg_mask(sparse, h, w)
        feat0 = state["cached_features"].get(0)
        return state, points_per_obj, mask, feat0

    cached_frame0_bytes = None
    cached_frame0_features = None
    active_state = None
    active_step_idx = 0
    active_last_rgb = None
    active_last_mask = None
    active_points_per_obj = None

    autocast_ctx = torch.autocast(device_type="cuda", dtype=torch.bfloat16) if device.type == "cuda" else contextlib.nullcontext()

    proto_out.write(b"SAMT")

    with torch.inference_mode(), autocast_ctx:
        while True:
            cmd_b = proto_in.read(1)
            if not cmd_b:
                break
            cmd = cmd_b[0]

            if cmd == 1:
                # SOLVE
                w, h = struct.unpack("<ii", read_exact(8))
                rgb_len = w * h * 3
                rgb_bytes = read_exact(rgb_len)
                has_prior = read_exact(1)[0]
                prior_bytes = read_exact(w * h) if has_prior != 0 else None

                num_fg_pts = struct.unpack("<i", read_exact(4))[0]
                fg_pts = []
                if num_fg_pts > 0:
                    raw_fg = np.frombuffer(read_exact(num_fg_pts * 8), dtype="<f4").reshape(num_fg_pts, 2)
                    fg_pts = [(float(x), float(y)) for x, y in raw_fg]

                num_bg_groups = struct.unpack("<i", read_exact(4))[0]
                bg_groups = []
                flat_bg_pts = []
                for _ in range(num_bg_groups):
                    cnt = struct.unpack("<i", read_exact(4))[0]
                    if cnt > 0:
                        raw_bg = np.frombuffer(read_exact(cnt * 8), dtype="<f4").reshape(cnt, 2)
                        grp = [(float(x), float(y)) for x, y in raw_bg]
                        bg_groups.append(grp)
                        flat_bg_pts.extend(grp)

                if prior_bytes is not None:
                    prior_u8 = np.frombuffer(prior_bytes, dtype=np.uint8).reshape(h, w)
                    if len(fg_pts) == 0:
                        fg_pts = sample_points_from_mask(prior_u8, max_pts=6, exclude_pts=flat_bg_pts)
                    else:
                        in_prior = sum(
                            1
                            for px, py in fg_pts
                            if prior_u8[min(max(int(round(py)), 0), h - 1), min(max(int(round(px)), 0), w - 1)] > 0
                        )
                        if in_prior == 0:
                            fg_pts.extend(sample_points_from_mask(prior_u8, max_pts=4, exclude_pts=flat_bg_pts))

                if len(fg_pts) == 0:
                    proto_out.write(b"\x01")
                    proto_out.write(bytes(w * h))
                    continue

                state, points_per_obj, mask, feat0 = init_cond_session(
                    rgb_bytes, w, h, fg_pts, bg_groups, use_cache=True
                )
                cached_frame0_bytes = rgb_bytes
                if feat0 is not None:
                    cached_frame0_features = feat0

                active_state = state
                active_step_idx = 0
                active_last_rgb = rgb_bytes
                active_last_mask = mask
                active_points_per_obj = points_per_obj

                proto_out.write(b"\x01")
                proto_out.write(mask.tobytes())

            elif cmd == 2:
                # STEP
                w, h = struct.unpack("<ii", read_exact(8))
                rgb_len = w * h * 3
                has_prev = read_exact(1)[0]
                if has_prev != 0:
                    prev_rgb = read_exact(rgb_len)
                    prev_mask_bytes = read_exact(w * h)
                else:
                    prev_rgb = None
                    prev_mask_bytes = None
                next_rgb = read_exact(rgb_len)

                can_continue = (
                    active_state is not None
                    and active_state["video_height"] == h
                    and active_state["video_width"] == w
                    and has_prev != 2  # 2 = a correction was made: start again from the mask given, never carry on from the remembered one
                    and (has_prev == 0 or active_last_rgb == prev_rgb)
                )

                if not can_continue:
                    if prev_rgb is None or prev_mask_bytes is None:
                        proto_out.write(b"\x01")
                        proto_out.write(bytes(w * h))
                        continue
                    prev_mask_u8 = np.frombuffer(prev_mask_bytes, dtype=np.uint8).reshape(h, w)
                    fg_pts = sample_points_from_mask(prev_mask_u8, max_pts=6)
                    if len(fg_pts) == 0:
                        proto_out.write(b"\x01")
                        proto_out.write(bytes(w * h))
                        continue
                    active_state, active_points_per_obj, _, _ = init_cond_session(
                        prev_rgb, w, h, fg_pts, [], use_cache=False
                    )
                    active_step_idx = 0

                fid = active_step_idx + 1
                next_tensor = rgb_bytes_to_tensor(next_rgb, w, h)
                active_state["images"].append(next_tensor)
                active_state["num_frames"] = len(active_state["images"])

                obj_output_dict = active_state["output_dict_per_obj"][0]
                prev_key = "cond_frame_outputs" if fid == 1 else "non_cond_frame_outputs"
                prev_out = obj_output_dict[prev_key][fid - 1]
                object_mem = prev_out["mean_sparse_tokens_out"]

                current_out, _, pred_masks_sparse = predictor._run_single_frame_inference(
                    inference_state=active_state,
                    output_dict=obj_output_dict,
                    frame_idx=fid,
                    batch_size=1,
                    is_init_cond_frame=False,
                    point_inputs=None,
                    mask_inputs=None,
                    reverse=False,
                    run_mem_encoder=True,
                    points_per_object=active_points_per_obj,
                    object_mem=object_mem,
                )
                obj_output_dict["non_cond_frame_outputs"][fid] = current_out
                active_state["frames_tracked_per_obj"][0][fid] = {"reverse": False}

                # Release old image tensors and prune old non-conditioning outputs beyond SAM-MT's 16-frame window.
                active_state["images"][fid - 1] = None
                if fid > 24:
                    obj_output_dict["non_cond_frame_outputs"].pop(fid - 24, None)

                mask = sparse_to_fg_mask(pred_masks_sparse, h, w)
                active_step_idx = fid
                active_last_rgb = next_rgb
                active_last_mask = mask

                proto_out.write(b"\x01")
                proto_out.write(mask.tobytes())

            else:
                raise RuntimeError(f"Unknown command byte: {cmd}")


if __name__ == "__main__":
    main()
