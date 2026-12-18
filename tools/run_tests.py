#!/usr/bin/env python3
"""
Unified test runner for SparkyEdit.

    python tools/run_tests.py                 run --fast tier (build + headless C# self-tests + Python tests + content/index checks)
    python tools/run_tests.py --fast          headless C# self-tests, Python tests, content sweep, and AI index check
    python tools/run_tests.py --media         generate synthetic fixtures via ffmpeg and run media/decoder self-tests
    python tools/run_tests.py --e2e           run live-app MCP end-to-end harness (tools/e2e_harness.py)
    python tools/run_tests.py --all           run --fast, --media, and --e2e
    python tools/run_tests.py --no-build      skip building before running tests
    python tools/run_tests.py --filter scene  run only tests matching substring
    python tools/run_tests.py -v              print full output even for passing tests

Standard library only. Exit code 0 = zero failures.
"""
import argparse
import glob
import os
import re
import shutil
import subprocess
import sys
import tempfile
import time

IS_WIN = sys.platform == "win32"
ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))

HEADLESS_SELF_TESTS = [
    ("scene-test", "--scene-test"),
    ("easing-test", "--easing-test"),
    ("sky-test", "--sky-test"),
    ("audio-tone-test", "--audio-tone-test"),
    ("motion-test", "--motion-test"),
    ("beat-test", "--beat-test"),
    ("recipes-test", "--recipes-test"),
    ("sfx-test", "--sfx-test"),
    ("tex-test", "--tex-test"),
    ("fx-front-test", "--fx-front-test"),
    ("fx-scene-trans-test", "--fx-scene-trans-test"),
    ("timeline-fuzz-test", "--timeline-fuzz-test"),
    ("phase1-test", "--phase1-test"),
    ("phase2-test", "--phase2-test"),
    ("phase3-test", "--phase3-test"),
    ("phase4-test", "--phase4-test"),
    ("phase5-test", "--phase5-test"),
    ("phase6-test", "--phase6-test"),
    ("crash-report-test", "--crash-report-test"),
    ("mcp-simple-test", "--mcp-simple-test"),
    ("custom-clip-test", "--custom-clip-test"),
    ("shared-transform-test", "--shared-transform-test"),
    ("link-test", "--link-test"),
    ("clip-mask-test", "--clip-mask-test"),
    ("color-controls-test", "--color-controls-test"),
]


def find_exe(config: str) -> str | None:
    framework = "net10.0-windows" if IS_WIN else "net10.0"
    exe_name = "SparkyEdit.exe" if IS_WIN else "SparkyEdit"
    bin_dir = os.path.join(ROOT, "bin")
    if not os.path.isdir(bin_dir):
        return None
    for cfg in os.listdir(bin_dir):
        if cfg.lower() != config.lower():
            continue
        cfg_dir = os.path.join(bin_dir, cfg)
        if not os.path.isdir(cfg_dir):
            continue
        for fw in os.listdir(cfg_dir):
            if fw.lower() == framework.lower():
                candidate = os.path.join(cfg_dir, fw, exe_name)
                if os.path.isfile(candidate):
                    return candidate
    return None


def run_cmd(cmd: list[str], timeout: int = 120) -> tuple[int, str, float]:
    t0 = time.monotonic()
    try:
        proc = subprocess.run(
            cmd,
            cwd=ROOT,
            stdout=subprocess.PIPE,
            stderr=subprocess.STDOUT,
            text=True,
            errors="replace",
            timeout=timeout,
        )
        return proc.returncode, proc.stdout, time.monotonic() - t0
    except subprocess.TimeoutExpired as ex:
        out = (ex.stdout or "") if isinstance(ex.stdout, str) else (ex.stdout or b"").decode("utf-8", "replace")
        return 124, out + f"\n[run_tests.py] TIMED OUT after {timeout}s", time.monotonic() - t0


def build_project(config: str, with_native: bool) -> bool:
    cmd = [sys.executable, os.path.join(ROOT, "run.py"), "--no-run", "--config", config]
    if not with_native:
        cmd.append("--skip-native")
    print(f"[build] {' '.join(cmd)}", flush=True)
    proc = subprocess.run(cmd, cwd=ROOT)
    return proc.returncode == 0


def generate_media_fixtures(tmp_dir: str) -> tuple[str, str, str] | None:
    ffmpeg = shutil.which("ffmpeg")
    if not ffmpeg:
        return None
    mp4 = os.path.join(tmp_dir, "test_2s.mp4")
    png = os.path.join(tmp_dir, "test.png")
    wav = os.path.join(tmp_dir, "test_1s.wav")

    cmds = [
        [
            ffmpeg, "-y", "-hide_banner", "-loglevel", "error",
            "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=30:duration=2",
            "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=2",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest", mp4,
        ],
        [
            ffmpeg, "-y", "-hide_banner", "-loglevel", "error",
            "-f", "lavfi", "-i", "color=c=blue:size=320x180:d=1",
            "-frames:v", "1", png,
        ],
        [
            ffmpeg, "-y", "-hide_banner", "-loglevel", "error",
            "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=1",
            wav,
        ],
    ]
    for c in cmds:
        rc, out, _ = run_cmd(c, timeout=60)
        if rc != 0:
            print(f"[media] ffmpeg fixture generation failed: {out}", flush=True)
            return None
    return mp4, png, wav


def main() -> int:
    ap = argparse.ArgumentParser(description="Unified test runner for SparkyEdit.")
    ap.add_argument("--fast", action="store_true", help="Run headless C# self-tests, Python tests, content sweep, and AI index check.")
    ap.add_argument("--media", action="store_true", help="Generate synthetic media fixtures and run decoder/media tests.")
    ap.add_argument("--e2e", action="store_true", help="Run live-app MCP end-to-end harness.")
    ap.add_argument("--all", action="store_true", help="Run --fast, --media, and --e2e.")
    ap.add_argument("--config", default="Release", choices=["Release", "Debug"], help="Build configuration (default: Release).")
    ap.add_argument("--no-build", action="store_true", help="Skip building before running tests.")
    ap.add_argument("--with-native", action="store_true", help="Also check/rebuild native DLLs during build step.")
    ap.add_argument("--filter", default="", help="Only run tests whose name contains this substring (case-insensitive).")
    ap.add_argument("-v", "--verbose", action="store_true", help="Print full output even for passing tests.")
    args = ap.parse_args()

    run_fast = args.fast or args.all or (not args.media and not args.e2e)
    run_media = args.media or args.all
    run_e2e = args.e2e or args.all

    if not args.no_build:
        if not build_project(args.config, args.with_native):
            print("[run_tests.py] Build failed; aborting tests.", file=sys.stderr)
            return 1

    exe = find_exe(args.config)
    if not exe:
        print(f"[run_tests.py] Could not locate built SparkyEdit executable for config '{args.config}'.", file=sys.stderr)
        return 1

    results: list[tuple[str, str, float, str]] = []  # (name, status, secs, detail)
    flt = args.filter.lower()

    def matches(name: str) -> bool:
        return not flt or flt in name.lower()

    def record(name: str, status: str, secs: float, output: str = "", detail: str = "") -> None:
        results.append((name, status, secs, detail))
        tag = {"PASS": "PASS", "FAIL": "FAIL", "SKIP": "SKIP"}[status]
        extra = f" ({detail})" if detail else ""
        print(f"{tag:4s}  {name:<36s} {secs:6.2f}s{extra}", flush=True)
        if status == "FAIL" or (args.verbose and output.strip()):
            for line in output.rstrip().splitlines():
                print(f"      {line}", flush=True)

    if run_fast:
        for name, flag in HEADLESS_SELF_TESTS:
            if not matches(name):
                continue
            rc, out, secs = run_cmd([exe, flag], timeout=120)
            record(name, "PASS" if rc == 0 else "FAIL", secs, out)

        py_tests = sorted(glob.glob(os.path.join(ROOT, "tests", "test_*.py"))) + sorted(
            glob.glob(os.path.join(ROOT, "Dev", "Reference", "test_*.py"))
        )
        for path in py_tests:
            rel = os.path.relpath(path, ROOT).replace("\\", "/")
            if not matches(rel):
                continue
            rc, out, secs = run_cmd([sys.executable, path], timeout=120)
            if rc != 0:
                m = re.search(r"ModuleNotFoundError: No module named '([^']+)'", out)
                if m:
                    record(rel, "SKIP", secs, out, f"missing module '{m.group(1)}'")
                    continue
            record(rel, "PASS" if rc == 0 else "FAIL", secs, out)

        if matches("content_sweep"):
            rc, out, secs = run_cmd([sys.executable, os.path.join(ROOT, "tools", "content_sweep.py")], timeout=60)
            record("content_sweep", "PASS" if rc == 0 else "FAIL", secs, out)

        if matches("gen_ai_index"):
            rc, out, secs = run_cmd([sys.executable, os.path.join(ROOT, "tools", "gen_ai_index.py"), "--check"], timeout=60)
            record("gen_ai_index --check", "PASS" if rc == 0 else "FAIL", secs, out)

    if run_media:
        with tempfile.TemporaryDirectory(prefix="sparky_test_media_") as tmp_dir:
            fixtures = generate_media_fixtures(tmp_dir)
            if fixtures is None:
                for name in ("decoder-test", "preview-test", "fx-temporal-test"):
                    if matches(name):
                        record(name, "SKIP", 0.0, detail="ffmpeg not available or failed")
            else:
                mp4, _, _ = fixtures
                if matches("decoder-test"):
                    rc, out, secs = run_cmd([exe, "--decoder-test", mp4, "1"], timeout=120)
                    record("decoder-test", "PASS" if rc == 0 else "FAIL", secs, out)
                for name, flag in [("preview-test", "--preview-test"), ("fx-temporal-test", "--fx-temporal-test")]:
                    if not matches(name):
                        continue
                    if not IS_WIN:
                        record(name, "SKIP", 0.0, detail="Windows-only")
                        continue
                    rc, out, secs = run_cmd([exe, flag, mp4], timeout=120)
                    record(name, "PASS" if rc == 0 else "FAIL", secs, out)

    if run_e2e and matches("e2e_harness"):
        rc, out, secs = run_cmd([sys.executable, os.path.join(ROOT, "tools", "e2e_harness.py"), "--exe", exe], timeout=180)
        if rc == 2:
            record("e2e_harness", "SKIP", secs, out, "no display")
        else:
            record("e2e_harness", "PASS" if rc == 0 else "FAIL", secs, out)

    passed = sum(1 for _, st, _, _ in results if st == "PASS")
    failed = sum(1 for _, st, _, _ in results if st == "FAIL")
    skipped = sum(1 for _, st, _, _ in results if st == "SKIP")
    total_secs = sum(s for _, _, s, _ in results)

    print("-" * 64)
    print(f"Summary: {passed} passed, {failed} failed, {skipped} skipped in {total_secs:.2f}s")
    return 0 if failed == 0 else 1


if __name__ == "__main__":
    sys.exit(main())
