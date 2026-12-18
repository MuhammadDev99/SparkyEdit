#!/usr/bin/env python3
"""
End-to-end live-app harness for SparkyEdit via MCP.

Launches SparkyEdit on an isolated temp .sparky project and ephemeral MCP port,
runs scripted edit + preview + undo/redo + save + export + ffprobe checks,
and verifies clean shutdown without crashes or unhandled exceptions.

    python tools/e2e_harness.py
    python tools/e2e_harness.py --skip-export
    python tools/e2e_harness.py --shader-sweep -v

Exit codes:
    0 = all passed
    1 = test failure or crash
    2 = skipped (no display available on Linux)
"""
import argparse
import base64
import json
import os
import re
import secrets
import shutil
import socket
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.request

IS_WIN = sys.platform == "win32"
ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
PNG_MAGIC = b"\x89PNG\r\n\x1a\n"


def find_exe(config: str = "Release") -> str | None:
    framework = "net10.0-windows" if IS_WIN else "net10.0"
    exe_name = "SparkyEdit.exe" if IS_WIN else "SparkyEdit"
    candidate = os.path.join(ROOT, "bin", config, framework, exe_name)
    return candidate if os.path.isfile(candidate) else None


def pick_free_port() -> int:
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


class McpClient:
    def __init__(self, url: str, token: str):
        self.url = url
        self.token = token
        self._id = 0

    def rpc(self, method: str, params: dict | None = None, timeout: float = 30.0) -> dict:
        self._id += 1
        headers = {
            "Content-Type": "application/json",
            "Authorization": f"Bearer {self.token}",
        }
        body = json.dumps({"jsonrpc": "2.0", "id": self._id, "method": method, "params": params or {}}).encode("utf-8")
        req = urllib.request.Request(self.url, body, headers, method="POST")
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            return json.loads(resp.read().decode("utf-8"))

    def call(self, name: str, timeout: float = 60.0, **arguments) -> tuple[bool, str, list[bytes]]:
        reply = self.rpc("tools/call", {"name": name, "arguments": arguments}, timeout=timeout)
        if "error" in reply:
            return True, reply["error"].get("message", str(reply["error"])), []
        res = reply["result"]
        texts = [c["text"] for c in res.get("content", []) if c.get("type") == "text"]
        images = [base64.b64decode(c["data"]) for c in res.get("content", []) if c.get("type") == "image"]
        return bool(res.get("isError", False)), "\n".join(texts), images


def write_minimal_project(path: str) -> None:
    doc = {
        "Format": "sparky",
        "FormatVersion": 11,
        "WrittenBy": "e2e_harness",
        "SavedAtUtc": "2026-01-01T00:00:00.0000000Z",
        "Project": {"Name": "E2EHarness", "ActiveTimelineId": 1},
        "Assets": [],
        "Timelines": [
            {
                "Id": 1,
                "Name": "Main",
                "FrameRate": "Fps30",
                "Width": 640,
                "Height": 360,
                "SampleRate": 48000,
                "PlayheadPosition": 0,
                "Tracks": [],
                "Markers": [],
            }
        ],
    }
    with open(path, "w", encoding="utf-8") as f:
        json.dump(doc, f, indent=2)


def cleanup_recent_projects(sparky_path: str) -> None:
    if IS_WIN:
        app_data = os.environ.get("APPDATA", "")
    else:
        app_data = os.environ.get("XDG_CONFIG_HOME") or os.path.expanduser("~/.config")
    if not app_data:
        return
    recent_path = os.path.join(app_data, "SparkyEdit", "recent.json")
    if not os.path.isfile(recent_path):
        return
    try:
        with open(recent_path, "r", encoding="utf-8") as f:
            data = json.load(f)
        if not isinstance(data, dict):
            return
        key = "Items" if "Items" in data else ("items" if "items" in data else None)
        if not key or not isinstance(data[key], list):
            return
        norm_target = os.path.normcase(os.path.abspath(sparky_path))
        kept = []
        removed = 0
        for item in data[key]:
            if isinstance(item, dict):
                p = item.get("Path") or item.get("path") or ""
                if os.path.normcase(os.path.abspath(p)) == norm_target or "sparky_e2e_" in p:
                    removed += 1
                    continue
            kept.append(item)
        if removed == 0:
            return
        data[key] = kept
        tmp_path = recent_path + ".tmp"
        with open(tmp_path, "w", encoding="utf-8") as f:
            json.dump(data, f, indent=2)
        os.replace(tmp_path, recent_path)
    except Exception:
        pass


def main() -> int:
    ap = argparse.ArgumentParser(description="Live-app E2E MCP harness for SparkyEdit.")
    ap.add_argument("--exe", default="", help="Path to SparkyEdit executable.")
    ap.add_argument("--timeout", type=float, default=45.0, help="Startup/RPC timeout in seconds.")
    ap.add_argument("--skip-export", action="store_true", help="Skip export_video + ffprobe verification.")
    ap.add_argument("--shader-sweep", action="store_true", help="Run sample preview_effect/preview_transition checks.")
    ap.add_argument("-v", "--verbose", action="store_true", help="Verbose output.")
    args = ap.parse_args()

    if not IS_WIN and not os.environ.get("DISPLAY") and not os.environ.get("WAYLAND_DISPLAY"):
        print("SKIP  e2e_harness: no DISPLAY or WAYLAND_DISPLAY set")
        return 2

    exe = args.exe or find_exe()
    if not exe or not os.path.isfile(exe):
        print(f"FAIL  e2e_harness: SparkyEdit executable not found ({exe})", file=sys.stderr)
        return 1

    port = pick_free_port()
    token = secrets.token_hex(16)
    failures = 0

    def check(label: str, ok: bool, detail: str = "") -> bool:
        nonlocal failures
        status = "PASS" if ok else "FAIL"
        suffix = f"  - {detail}" if (detail and (not ok or args.verbose)) else ""
        print(f"{status}  {label}{suffix}", flush=True)
        if not ok:
            failures += 1
        return ok

    def skip(label: str, reason: str) -> None:
        print(f"SKIP  {label}  - {reason}", flush=True)

    exported_path: str | None = None

    with tempfile.TemporaryDirectory(prefix="sparky_e2e_") as tmp_dir:
        sparky_path = os.path.join(tmp_dir, "e2e_project.sparky")
        log_path = os.path.join(tmp_dir, "sparky_e2e.log")
        write_minimal_project(sparky_path)

        env = os.environ.copy()
        env["SPARKY_MCP_TOKEN"] = token

        cmd = [exe, sparky_path, f"--mcp-port={port}", "--no-mcp-input"]
        if args.verbose:
            print(f"[e2e] launching: {' '.join(cmd)}", flush=True)

        log_f = open(log_path, "w+", encoding="utf-8", errors="replace")
        proc = subprocess.Popen(cmd, cwd=ROOT, env=env, stdout=log_f, stderr=subprocess.STDOUT)

        try:
            client = McpClient(f"http://127.0.0.1:{port}/mcp", token)
            deadline = time.monotonic() + args.timeout
            ready = False
            last_err = ""

            while time.monotonic() < deadline:
                if proc.poll() is not None:
                    last_err = f"process exited early with code {proc.returncode}"
                    break
                try:
                    init = client.rpc(
                        "initialize",
                        {"protocolVersion": "2025-06-18", "capabilities": {}, "clientInfo": {"name": "e2e", "version": "1"}},
                        timeout=3.0,
                    )
                    if init.get("result", {}).get("serverInfo", {}).get("name") == "sparkyedit":
                        err, text, _ = client.call("get_state", timeout=5.0)
                        if not err:
                            st = json.loads(text)
                            if st.get("projectOpen"):
                                ready = True
                                break
                except Exception as ex:
                    last_err = str(ex)
                time.sleep(0.3)

            if not check("startup + MCP initialize + projectOpen", ready, last_err):
                log_f.flush()
                log_f.seek(0)
                print("--- process log ---")
                print(log_f.read()[-4000:])
                return 1

            # 1. tools/list
            tools = client.rpc("tools/list")["result"]["tools"]
            tool_names = {t["name"] for t in tools}
            check(
                "tools/list has core E2E tools",
                {"get_state", "run_script", "screenshot_frame", "save_project", "export_video", "history"} <= tool_names,
            )

            # 2. describe_project & get_catalog
            err, text, _ = client.call("describe_project")
            check("describe_project", not err and len(text) > 10, text[:200])
            err, text, _ = client.call("get_catalog")
            check("get_catalog", not err and len(text) > 20, text[:200])

            # 3. run_script: add text clip + preview_at
            err, text, imgs = client.call(
                "run_script",
                code='var t = Sparky.Timeline.AddText("E2E TEST", start: 0, duration: 2.0, size: 72); Log("added:" + t.Id);',
                preview_at=0.5,
            )
            check("run_script AddText succeeds", not err and "added:" in text, text[:250])
            if not IS_WIN and not imgs and "only available on Windows" in text:
                skip("run_script AddText preview PNG", "Windows-only frame capture")
            else:
                check(
                    "run_script AddText preview PNG",
                    len(imgs) == 1 and imgs[0].startswith(PNG_MAGIC) and len(imgs[0]) > 200,
                    text[:250],
                )

            # 4. screenshot_frame
            err, text, imgs = client.call("screenshot_frame", time=0.5, max_width=640)
            if not IS_WIN and err and "only available on Windows" in text:
                skip("screenshot_frame", "Windows-only frame capture")
            else:
                check(
                    "screenshot_frame returns valid PNG",
                    not err and len(imgs) == 1 and imgs[0].startswith(PNG_MAGIC) and len(imgs[0]) > 200,
                    text[:250],
                )

            # 5. invalid script fails cleanly without breaking project
            err, text, _ = client.call("run_script", code="this does not compile;")
            check("invalid run_script returns error", err, text[:200])

            # 6. undo / redo
            err, text, _ = client.call("history", action="undo")
            check("history undo", not err, text[:200])
            err, text, _ = client.call("history", action="redo")
            check("history redo", not err, text[:200])

            # 7. save_project & verify .sparky on disk
            err, text, _ = client.call("save_project")
            saved_ok = False
            if not err and os.path.isfile(sparky_path):
                with open(sparky_path, "r", encoding="utf-8") as sf:
                    saved_doc = json.load(sf)
                saved_ok = len(saved_doc.get("assets", saved_doc.get("Assets", []))) >= 1
            check("save_project persists text clip to .sparky", saved_ok, text[:200])

            # 8. export_video + ffprobe
            if not args.skip_export:
                export_name = f"e2e_smoke_{secrets.token_hex(4)}"
                err, text, _ = client.call(
                    "export_video",
                    action="start",
                    filename=export_name,
                    codec="h264",
                    quality="low",
                    start=0,
                    end=1.0,
                    include_audio=False,
                )
                if check("export_video start", not err, text[:250]):
                    exp_deadline = time.monotonic() + 90.0
                    exp_done = False
                    exp_detail = ""
                    while time.monotonic() < exp_deadline:
                        e_err, e_txt, _ = client.call("export_video", action="status")
                        exp_detail = e_txt
                        if e_err or e_txt.startswith("Failed:") or e_txt.startswith("Cancelled:"):
                            break
                        if e_txt.startswith("Done:"):
                            exp_done = True
                            m = re.search(r"^File:\s*(.+)$", e_txt, re.MULTILINE)
                            if m:
                                exported_path = m.group(1).strip()
                            break
                        time.sleep(0.5)

                    if check("export_video completes", exp_done and bool(exported_path) and os.path.isfile(exported_path or ""), exp_detail[:250]):
                        ffprobe = shutil.which("ffprobe")
                        if ffprobe and exported_path:
                            pr = subprocess.run(
                                [ffprobe, "-v", "error", "-show_entries", "format=duration:stream=codec_type", "-of", "json", exported_path],
                                capture_output=True,
                                text=True,
                                timeout=20,
                            )
                            probe_ok = False
                            if pr.returncode == 0:
                                info = json.loads(pr.stdout)
                                dur = float(info.get("format", {}).get("duration", 0) or 0)
                                has_video = any(s.get("codec_type") == "video" for s in info.get("streams", []))
                                probe_ok = has_video and dur > 0.5
                            check("ffprobe verifies exported video stream", probe_ok, pr.stderr[:200])

            # 9. optional shader sweep
            if args.shader_sweep:
                fx_hlsl = "float4 Effect(EffectInput e) { return float4(e.uv.x, e.uv.y, 0.5, 1.0); }"
                err, text, imgs = client.call("preview_effect", hlsl=fx_hlsl, preview={"frames": 3})
                if not IS_WIN and "need Windows" in text:
                    skip("preview_effect compiles and renders", "Windows-only effect preview")
                else:
                    check("preview_effect compiles and renders", not err and len(imgs) == 1, text[:250])

                tr_hlsl = "float4 Transition(TransitionInput t) { float4 c = Fetch(t.uv); c.a *= t.progress; return c; }"
                err, text, imgs = client.call("preview_transition", hlsl=tr_hlsl, preview={"frames": 3})
                if not IS_WIN and "need Windows" in text:
                    skip("preview_transition compiles and renders", "Windows-only transition preview")
                else:
                    check("preview_transition compiles and renders", not err and len(imgs) == 1, text[:250])

        finally:
            if exported_path and os.path.isfile(exported_path):
                try:
                    os.remove(exported_path)
                except OSError:
                    pass

            if proc.poll() is None:
                proc.terminate()
                try:
                    proc.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    proc.kill()
                    proc.wait(timeout=5)

            cleanup_recent_projects(sparky_path)

            log_f.flush()
            log_f.seek(0)
            log_text = log_f.read()
            log_f.close()

            fatal = any(tok in log_text for tok in ("Unhandled exception", "Segmentation fault", "Fatal error"))
            check("no fatal crashes in process log", not fatal)
            if fatal or (failures > 0 and args.verbose):
                print("--- process log (tail) ---")
                print(log_text[-4000:])

    print("-" * 64)
    print(f"e2e_harness: {'all passed' if failures == 0 else f'{failures} FAILED'}")
    return 0 if failures == 0 else 1


if __name__ == "__main__":
    sys.exit(main())
