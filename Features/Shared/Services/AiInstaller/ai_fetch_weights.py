"""Weight downloader (resumable HF + HTTP) and post-install smoke tester for SparkyEdit AI packages."""

from __future__ import annotations

import inspect
import json
import os
import shutil
import sys
import threading
import time
import urllib.error
import urllib.request


# Keep original fd 1 exclusively for structured SPARKY_JSON lines; route library stdout -> stderr.
_PROTO_OUT = os.fdopen(os.dup(1), "w", encoding="utf-8", buffering=1)
os.dup2(2, 1)
sys.stdout = sys.stderr

_EMIT_LOCK = threading.Lock()


class _NullStream:
    def write(self, _s: str) -> int:
        return len(_s)

    def flush(self) -> None:
        pass


_DEVNULL = _NullStream()


def emit(payload: dict) -> None:
    line = "SPARKY_JSON:" + json.dumps(payload, ensure_ascii=False) + "\n"
    with _EMIT_LOCK:
        _PROTO_OUT.write(line)
        _PROTO_OUT.flush()


class _ProgressTracker:
    def __init__(self, target_index: int, target_count: int) -> None:
        self.target_index = target_index
        self.target_count = target_count
        self.lock = threading.Lock()
        self.finished_done = 0
        self.finished_total = 0
        self.active: dict[int, tuple[int, int, str]] = {}
        self.last_emit = 0.0

    def update_bar(self, bar_id: int, done: int, total: int, label: str, force: bool = False) -> None:
        now = time.monotonic()
        with self.lock:
            self.active[bar_id] = (max(0, int(done)), max(0, int(total)), label)
            if not force and (now - self.last_emit) < 0.15:
                return
            self.last_emit = now
            self._emit_locked(label)

    def finish_bar(self, bar_id: int, done: int, total: int, label: str) -> None:
        with self.lock:
            self.active.pop(bar_id, None)
            d = max(0, int(done))
            t = max(d, int(total))
            self.finished_done += d
            self.finished_total += t
            self.last_emit = time.monotonic()
            self._emit_locked(label)

    def _emit_locked(self, label: str) -> None:
        done = self.finished_done + sum(v[0] for v in self.active.values())
        total = self.finished_total + sum(v[1] for v in self.active.values())
        emit(
            {
                "type": "progress",
                "target_index": self.target_index,
                "target_count": self.target_count,
                "done": done,
                "total": total,
                "file": label,
            }
        )


def make_hf_tqdm_class(tracker: _ProgressTracker, default_label: str):
    from huggingface_hub.utils import tqdm as hf_tqdm

    class SparkyTqdm(hf_tqdm):
        def __init__(self, *args, **kwargs):
            kwargs["disable"] = False
            kwargs["file"] = _DEVNULL
            kwargs.pop("mininterval", None)
            super().__init__(*args, **kwargs)
            self._bar_id = id(self)
            self._closed = False
            self._is_byte_bar = getattr(self, "unit", None) == "B" or (getattr(self, "total", None) or 0) > 10000
            self._label = (getattr(self, "desc", None) or default_label).strip()
            if self._is_byte_bar:
                tracker.update_bar(self._bar_id, self.n or 0, self.total or 0, self._label, force=True)

        def update(self, n=1):
            res = super().update(n)
            if self._is_byte_bar and not self._closed:
                tracker.update_bar(self._bar_id, self.n or 0, self.total or 0, self._label)
            return res

        def reset(self, total=None):
            res = super().reset(total=total)
            if self._is_byte_bar and not self._closed:
                tracker.update_bar(self._bar_id, self.n or 0, self.total or 0, self._label, force=True)
            return res

        def close(self):
            if self._is_byte_bar and not self._closed:
                self._closed = True
                tracker.finish_bar(self._bar_id, self.n or 0, self.total or 0, self._label)
            return super().close()

    return SparkyTqdm


def download_http_file(url: str, dest_path: str, tracker: _ProgressTracker) -> None:
    os.makedirs(os.path.dirname(os.path.abspath(dest_path)), exist_ok=True)
    if os.path.isfile(dest_path) and os.path.getsize(dest_path) > 0:
        size = os.path.getsize(dest_path)
        tracker.finish_bar(id(dest_path), size, size, os.path.basename(dest_path))
        return

    part_path = dest_path + ".part"
    existing = os.path.getsize(part_path) if os.path.isfile(part_path) else 0
    label = os.path.basename(dest_path)

    headers = {"User-Agent": "SparkyEdit-AiInstaller/1.0"}
    if existing > 0:
        headers["Range"] = f"bytes={existing}-"

    req = urllib.request.Request(url, headers=headers)
    try:
        resp = urllib.request.urlopen(req, timeout=60)
    except urllib.error.HTTPError as err:
        if err.code == 416 and existing > 0:
            # Partial file may already hold the full payload; restart cleanly if size mismatch.
            os.unlink(part_path)
            existing = 0
            resp = urllib.request.urlopen(urllib.request.Request(url, headers={"User-Agent": "SparkyEdit-AiInstaller/1.0"}), timeout=60)
        else:
            raise

    with resp:
        status = getattr(resp, "status", 200)
        mode = "ab" if (status == 206 and existing > 0) else "wb"
        start_pos = existing if mode == "ab" else 0
        content_len = resp.headers.get("Content-Length")
        total = (start_pos + int(content_len)) if content_len and content_len.isdigit() else 0

        done = start_pos
        bar_id = id(part_path)
        tracker.update_bar(bar_id, done, total, label, force=True)

        with open(part_path, mode) as out_f:
            while True:
                chunk = resp.read(256 * 1024)
                if not chunk:
                    break
                out_f.write(chunk)
                done += len(chunk)
                tracker.update_bar(bar_id, done, total, label)

        tracker.finish_bar(bar_id, done, max(done, total), label)

    if not os.path.isfile(part_path) or os.path.getsize(part_path) == 0:
        raise RuntimeError(f"Downloaded file is empty: {url}")
    os.replace(part_path, dest_path)


def fetch_targets(manifest_path: str) -> int:
    with open(manifest_path, "r", encoding="utf-8-sig") as f:
        manifest = json.load(f)

    targets = manifest.get("targets") or []
    count = max(1, len(targets))

    for idx, target in enumerate(targets):
        kind = target["kind"]
        tracker = _ProgressTracker(idx, count)
        label = target.get("filename") or target.get("repo_id") or os.path.basename(target.get("dest_path") or "") or "model"

        if kind == "http_file":
            download_http_file(target["url"], target["dest_path"], tracker)
            continue

        import huggingface_hub as hf

        tqdm_cls = make_hf_tqdm_class(tracker, label)

        if kind == "hf_snapshot":
            kwargs = {
                "repo_id": target["repo_id"],
                "tqdm_class": tqdm_cls,
            }
            if target.get("local_dir"):
                os.makedirs(target["local_dir"], exist_ok=True)
                kwargs["local_dir"] = target["local_dir"]
            if target.get("ignore_patterns"):
                kwargs["ignore_patterns"] = target["ignore_patterns"]
            if target.get("allow_patterns"):
                kwargs["allow_patterns"] = target["allow_patterns"]
            hf.snapshot_download(**kwargs)

        elif kind == "hf_file":
            repo_id = target["repo_id"]
            filename = target["filename"]
            local_dir = target.get("local_dir")
            dest_path = target.get("dest_path")

            if dest_path and os.path.isfile(dest_path) and os.path.getsize(dest_path) > 0:
                sz = os.path.getsize(dest_path)
                tracker.finish_bar(id(dest_path), sz, sz, os.path.basename(dest_path))
                continue

            sig = inspect.signature(hf.hf_hub_download).parameters
            if "tqdm_class" in sig:
                dl_kwargs = {"repo_id": repo_id, "filename": filename, "tqdm_class": tqdm_cls}
                if local_dir:
                    os.makedirs(local_dir, exist_ok=True)
                    dl_kwargs["local_dir"] = local_dir
                downloaded = hf.hf_hub_download(**dl_kwargs)
            else:
                snap_kwargs = {"repo_id": repo_id, "allow_patterns": [filename], "tqdm_class": tqdm_cls}
                if local_dir:
                    os.makedirs(local_dir, exist_ok=True)
                    snap_kwargs["local_dir"] = local_dir
                snap_dir = hf.snapshot_download(**snap_kwargs)
                downloaded = os.path.join(snap_dir, *filename.split("/"))

            if dest_path:
                os.makedirs(os.path.dirname(os.path.abspath(dest_path)), exist_ok=True)
                if os.path.abspath(downloaded) != os.path.abspath(dest_path):
                    shutil.copy2(downloaded, dest_path)
        else:
            raise ValueError(f"Unknown fetch target kind: {kind!r}")

    emit({"type": "done", "ok": True})
    return 0


def run_smoke_test(manifest_path: str) -> int:
    with open(manifest_path, "r", encoding="utf-8-sig") as f:
        spec = json.load(f)

    repo_dir = spec.get("repo_dir")
    if repo_dir:
        os.chdir(repo_dir)

    for p in reversed(spec.get("sys_paths") or []):
        if p and os.path.isdir(p) and p not in sys.path:
            sys.path.insert(0, p)

    for req_file in spec.get("required_files") or []:
        if not os.path.isfile(req_file) or os.path.getsize(req_file) == 0:
            raise FileNotFoundError(f"Missing or empty required model file: {req_file}")

    code = spec.get("code") or ""
    if code:
        exec(compile(code, "<smoke_test>", "exec"), {})

    import torch

    has_cuda = bool(torch.cuda.is_available())
    device_name = torch.cuda.get_device_name(0) if has_cuda else "CPU"
    if spec.get("expect_cuda") and not has_cuda:
        raise RuntimeError(
            "CUDA GPU initialization failed in PyTorch (torch.cuda.is_available() == False). "
            "Update your NVIDIA driver or use Repair."
        )

    emit({"type": "smoke", "ok": True, "cuda": has_cuda, "device": device_name})
    return 0


def main() -> int:
    if len(sys.argv) < 3:
        emit({"type": "done", "ok": False, "error": "Usage: ai_fetch_weights.py <--fetch|--smoke-test> <manifest.json>"})
        return 2

    mode = sys.argv[1]
    manifest_path = sys.argv[2]

    try:
        if mode == "--fetch":
            return fetch_targets(manifest_path)
        if mode == "--smoke-test":
            return run_smoke_test(manifest_path)
        raise ValueError(f"Unknown mode: {mode!r}")
    except Exception as exc:
        err_type = "smoke" if mode == "--smoke-test" else "done"
        emit({"type": err_type, "ok": False, "error": str(exc)})
        sys.stderr.write(f"[ai_fetch_weights] {exc}\n")
        return 1


if __name__ == "__main__":
    sys.exit(main())
