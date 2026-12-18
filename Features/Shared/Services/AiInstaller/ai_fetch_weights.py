"""Weight downloader (resumable HF + HTTP) and post-install smoke tester for SparkyEdit AI packages."""

from __future__ import annotations

import inspect
import json
import os
import re
import shutil
import sys
import threading
import time
import traceback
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
        self.bars: dict[str, tuple[int, int]] = {}
        self.active_ids: dict[int, str] = {}
        self.last_emit = 0.0

    def reset(self) -> None:
        with self.lock:
            self.bars.clear()
            self.active_ids.clear()
            self.last_emit = 0.0

    def update_bar(self, bar_id: int, done: int, total: int, label: str, force: bool = False) -> None:
        now = time.monotonic()
        with self.lock:
            key = label or str(bar_id)
            d = max(0, int(done))
            t = max(d, int(total))
            self.active_ids[bar_id] = key
            self.bars[key] = (d, t)
            if not force and (now - self.last_emit) < 0.15:
                return
            self.last_emit = now
            self._emit_locked(label)

    def finish_bar(self, bar_id: int, done: int, total: int, label: str) -> None:
        with self.lock:
            self.active_ids.pop(bar_id, None)
            key = label or str(bar_id)
            d = max(0, int(done))
            if d <= 0:
                self.bars.pop(key, None)
            else:
                self.bars[key] = (d, max(d, int(total)))
            self.last_emit = time.monotonic()
            self._emit_locked(label)

    def _emit_locked(self, label: str) -> None:
        done = sum(v[0] for v in self.bars.values())
        total = sum(v[1] for v in self.bars.values())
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
            bar_name = kwargs.get("name")
            super().__init__(*args, **kwargs)
            self._bar_id = id(self)
            self._closed = False
            self._transfer_n = 0
            self._label = (getattr(self, "desc", None) or default_label).strip()
            is_transfer = (isinstance(bar_name, str) and bar_name.endswith(".transfer")) or self._label == "Downloading bytes"
            self._is_byte_bar = (not is_transfer) and (
                getattr(self, "unit", None) == "B" or (getattr(self, "total", None) or 0) > 10000
            )
            if self._is_byte_bar:
                tracker.update_bar(self._bar_id, self.n or 0, self.total or 0, self._label, force=True)

        def _current_done(self) -> int:
            return max(int(self.n or 0), self._transfer_n)

        def update(self, n=1):
            res = super().update(n)
            if self._is_byte_bar and not self._closed:
                tracker.update_bar(self._bar_id, self._current_done(), self.total or 0, self._label)
            return res

        def update_transfer(self, n=1):
            inc = int(n or 0)
            self._transfer_n = max(0, self._transfer_n + inc)
            if (self.total or 0) > 0:
                self._transfer_n = min(self._transfer_n, int(self.total))
            if self._is_byte_bar and not self._closed:
                tracker.update_bar(self._bar_id, self._current_done(), self.total or 0, self._label)

        def set_transfer_postfix_str(self, s="", refresh=True):
            pass

        def reset(self, total=None):
            self._transfer_n = 0
            res = super().reset(total=total)
            if self._is_byte_bar and not self._closed:
                tracker.update_bar(self._bar_id, self._current_done(), self.total or 0, self._label, force=True)
            return res

        def close(self):
            if self._is_byte_bar and not self._closed:
                self._closed = True
                tracker.finish_bar(self._bar_id, self._current_done(), self.total or 0, self._label)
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


_RETRY_DELAYS = (2, 5, 10, 20)


def _ensure_hf_token() -> None:
    if os.environ.get("HF_TOKEN") or os.environ.get("HF_TOKEN_PATH"):
        return
    hf_home = os.environ.get("HF_HOME", "")
    if hf_home and os.path.isfile(os.path.join(hf_home, "token")):
        return
    for candidate in (
        os.path.expanduser("~/.cache/huggingface/token"),
        os.path.expanduser("~/.huggingface/token"),
    ):
        if os.path.isfile(candidate):
            os.environ["HF_TOKEN_PATH"] = candidate
            return


def _format_error(exc: BaseException) -> str:
    msg = str(exc).strip() or type(exc).__name__

    try:
        from huggingface_hub import utils as hf_utils
        gated_cls = getattr(hf_utils, "GatedRepoError", None)
    except ImportError:
        gated_cls = None

    if gated_cls is not None and isinstance(exc, gated_cls):
        m = re.search(r"huggingface\.co/([^/\s]+/[^/\s]+)", msg) or re.search(r"Access to model\s+([^\s.]+)", msg)
        if m:
            repo_id = m.group(1)
            return (
                f"Gated Hugging Face model ({repo_id}): click Retry to accept the license "
                f"and sign in with your Hugging Face token."
            )
        return "Gated Hugging Face model: click Retry to accept the license and sign in with your Hugging Face token."

    cause = exc.__cause__
    if cause is not None:
        cause_msg = str(cause).strip()
        if cause_msg and cause_msg not in msg:
            msg = f"{msg} (cause: {type(cause).__name__}: {cause_msg})"
    return msg


def _is_retryable_error(exc: BaseException, _seen: set[int] | None = None) -> bool:
    if _seen is None:
        _seen = set()
    if id(exc) in _seen:
        return False
    _seen.add(id(exc))

    hf_utils = None
    try:
        from huggingface_hub import utils as hf_utils
    except ImportError:
        pass

    if hf_utils is not None:
        # Check LocalEntryNotFoundError first: it inherits from EntryNotFoundError,
        # HfHubHTTPError, FileNotFoundError, and ValueError.
        local_entry_err = getattr(hf_utils, "LocalEntryNotFoundError", None)
        if local_entry_err is not None and isinstance(exc, local_entry_err):
            offline_cls = getattr(hf_utils, "OfflineModeIsEnabled", None)
            if os.environ.get("HF_HUB_OFFLINE") in ("1", "true", "True"):
                return False
            if offline_cls is not None and isinstance(exc.__cause__, offline_cls):
                return False
            return True

        non_retryable_hf = tuple(
            cls
            for cls in (
                getattr(hf_utils, "RepositoryNotFoundError", None),
                getattr(hf_utils, "GatedRepoError", None),
                getattr(hf_utils, "RevisionNotFoundError", None),
                getattr(hf_utils, "EntryNotFoundError", None),
                getattr(hf_utils, "OfflineModeIsEnabled", None),
            )
            if cls is not None
        )
        if non_retryable_hf and isinstance(exc, non_retryable_hf):
            return False

        hf_http_err = getattr(hf_utils, "HfHubHTTPError", None)
        if hf_http_err is not None and isinstance(exc, hf_http_err):
            code = getattr(getattr(exc, "response", None), "status_code", None)
            if code is not None:
                return code in (408, 429) or code >= 500

    if isinstance(exc, urllib.error.HTTPError):
        return exc.code in (408, 429) or exc.code >= 500

    if isinstance(exc, (ValueError, FileNotFoundError, PermissionError)):
        return False

    if isinstance(exc, (TimeoutError, ConnectionError, urllib.error.URLError, OSError)):
        return True

    req_mod = sys.modules.get("requests")
    if req_mod is not None:
        req_exc = getattr(getattr(req_mod, "exceptions", None), "RequestException", None)
        if req_exc is not None and isinstance(exc, req_exc):
            return True

    if exc.__cause__ is not None:
        return _is_retryable_error(exc.__cause__, _seen)

    return False


def _run_with_retry(label: str, fn, max_attempts: int = 5, on_retry=None):
    for attempt in range(1, max_attempts + 1):
        try:
            return fn()
        except Exception as exc:
            if attempt >= max_attempts or not _is_retryable_error(exc):
                raise
            delay = _RETRY_DELAYS[min(attempt - 1, len(_RETRY_DELAYS) - 1)]
            sys.stderr.write(
                f"[ai_fetch_weights] Retry {attempt}/{max_attempts - 1} for {label} in {delay}s: {_format_error(exc)}\n"
            )
            sys.stderr.flush()
            if on_retry is not None:
                on_retry()
            time.sleep(delay)


def fetch_targets(manifest_path: str) -> int:
    _ensure_hf_token()
    with open(manifest_path, "r", encoding="utf-8-sig") as f:
        manifest = json.load(f)

    targets = manifest.get("targets") or []
    count = max(1, len(targets))

    for idx, target in enumerate(targets):
        kind = target["kind"]
        tracker = _ProgressTracker(idx, count)
        label = target.get("filename") or target.get("repo_id") or os.path.basename(target.get("dest_path") or "") or "model"

        sys.stderr.write(f"[ai_fetch_weights] [{idx + 1}/{count}] Fetching {kind}: {label}\n")
        sys.stderr.flush()

        if kind == "http_file":
            _run_with_retry(label, lambda: download_http_file(target["url"], target["dest_path"], tracker), on_retry=tracker.reset)
        elif kind in ("hf_snapshot", "hf_file"):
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
                _run_with_retry(label, lambda: hf.snapshot_download(**kwargs), on_retry=tracker.reset)
            else:
                repo_id = target["repo_id"]
                filename = target["filename"]
                local_dir = target.get("local_dir")
                dest_path = target.get("dest_path")

                if dest_path and os.path.isfile(dest_path) and os.path.getsize(dest_path) > 0:
                    sz = os.path.getsize(dest_path)
                    tracker.finish_bar(id(dest_path), sz, sz, os.path.basename(dest_path))
                else:
                    sig = inspect.signature(hf.hf_hub_download).parameters
                    if "tqdm_class" in sig:
                        dl_kwargs = {"repo_id": repo_id, "filename": filename, "tqdm_class": tqdm_cls}
                        if local_dir:
                            os.makedirs(local_dir, exist_ok=True)
                            dl_kwargs["local_dir"] = local_dir
                        downloaded = _run_with_retry(label, lambda: hf.hf_hub_download(**dl_kwargs), on_retry=tracker.reset)
                    else:
                        snap_kwargs = {"repo_id": repo_id, "allow_patterns": [filename], "tqdm_class": tqdm_cls}
                        if local_dir:
                            os.makedirs(local_dir, exist_ok=True)
                            snap_kwargs["local_dir"] = local_dir
                        snap_dir = _run_with_retry(label, lambda: hf.snapshot_download(**snap_kwargs), on_retry=tracker.reset)
                        downloaded = os.path.join(snap_dir, *filename.split("/"))

                    if dest_path:
                        os.makedirs(os.path.dirname(os.path.abspath(dest_path)), exist_ok=True)
                        if os.path.abspath(downloaded) != os.path.abspath(dest_path):
                            shutil.copy2(downloaded, dest_path)
        else:
            raise ValueError(f"Unknown fetch target kind: {kind!r}")

        sys.stderr.write(f"[ai_fetch_weights] [{idx + 1}/{count}] Done: {label}\n")
        sys.stderr.flush()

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

    setup_code = spec.get("setup_code") or ""
    if setup_code:
        exec(compile(setup_code, "<post_install>", "exec"), {})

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
        err_msg = _format_error(exc)
        emit({"type": err_type, "ok": False, "error": err_msg})
        sys.stderr.write(f"[ai_fetch_weights] {err_msg}\n")
        sys.stderr.write(traceback.format_exc())
        sys.stderr.flush()
        return 1


if __name__ == "__main__":
    sys.exit(main())
