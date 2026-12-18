#!/usr/bin/env python3
"""Capture crisp 60 fps promotional UI videos of SparkyEdit.

Supports Ubuntu GNOME Wayland (via org.gnome.Shell.Screencast) and X11 (via
ffmpeg x11grab). Automatically locates the SparkyEdit window, waits for you to
arrange panels, counts down so you can press Spacebar right on cue, records the
window area, and transcodes to a sharp H.264 MP4.

Examples:
    python3 Dev/Promo/capture_promo.py devout/promo/01_3d_scene/01_3d_scene.sparky
    python3 Dev/Promo/capture_promo.py --no-launch --duration 10
    python3 Dev/Promo/capture_promo.py --fullscreen --duration 0   # Ctrl+C to stop
"""

import argparse
import datetime
import os
import re
import shutil
import signal
import subprocess
import sys
import time

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
DEFAULT_CAPTURES_DIR = os.path.join(ROOT, "devout", "promo", "captures")


def find_sparky_exe():
    for cfg in ("Release", "Debug"):
        candidate = os.path.join(ROOT, "bin", cfg, "net10.0", "SparkyEdit")
        if os.path.isfile(candidate) and os.access(candidate, os.X_OK):
            return candidate
    return None


def find_ffmpeg():
    found = shutil.which("ffmpeg")
    if found:
        return found, None
    bundled = os.path.join(ROOT, "lib", "ffmpeg-tools-linux", "ffmpeg")
    if os.path.isfile(bundled):
        env = dict(os.environ)
        libs = os.path.join(ROOT, "lib", "ffmpeg")
        env["LD_LIBRARY_PATH"] = libs + os.pathsep + env.get("LD_LIBRARY_PATH", "")
        return bundled, env
    raise SystemExit("ffmpeg not found (neither on PATH nor in lib/ffmpeg-tools-linux)")


def find_sparky_window_geometry():
    """Return (x, y, width, height) of the main SparkyEdit window via xwininfo, or None."""
    if not shutil.which("xwininfo"):
        return None
    tree = subprocess.run(
        ["xwininfo", "-root", "-tree"],
        capture_output=True,
        text=True,
        check=False,
    )
    if tree.returncode != 0:
        return None

    best = None
    best_area = 0
    for line in tree.stdout.splitlines():
        if "SparkyEdit" not in line:
            continue
        m_id = re.search(r"(0x[0-9a-fA-F]+)", line)
        if not m_id:
            continue
        wid = m_id.group(1)
        info = subprocess.run(
            ["xwininfo", "-id", wid],
            capture_output=True,
            text=True,
            check=False,
        )
        if info.returncode != 0:
            continue
        out = info.stdout
        if "Map State: IsViewable" not in out:
            continue
        mx = re.search(r"Absolute upper-left X:\s+(-?\d+)", out)
        my = re.search(r"Absolute upper-left Y:\s+(-?\d+)", out)
        mw = re.search(r"Width:\s+(\d+)", out)
        mh = re.search(r"Height:\s+(\d+)", out)
        if not (mx and my and mw and mh):
            continue
        x, y, w, h = int(mx.group(1)), int(my.group(1)), int(mw.group(1)), int(mh.group(1))
        area = w * h
        if w >= 400 and h >= 300 and area > best_area:
            best_area = area
            best = (max(0, x), max(0, y), w, h)
    return best


def wait_for_window(timeout=20.0):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        geom = find_sparky_window_geometry()
        if geom is not None:
            return geom
        time.sleep(0.4)
    return None


def gnome_screencast_available():
    if os.environ.get("XDG_SESSION_TYPE", "").lower() != "wayland":
        return False
    if not shutil.which("gdbus"):
        return False
    res = subprocess.run(
        [
            "gdbus", "call", "--session",
            "--dest", "org.gnome.Shell.Screencast",
            "--object-path", "/org/gnome/Shell/Screencast",
            "--method", "org.freedesktop.DBus.Properties.Get",
            "org.gnome.Shell.Screencast", "ScreencastSupported",
        ],
        capture_output=True,
        text=True,
        check=False,
    )
    return res.returncode == 0 and "true" in res.stdout.lower()


def parse_gdbus_screencast_reply(stdout):
    # Expected format: (true, '/path/to/file.webm')
    m = re.search(r"\((true|false),\s*'([^']*)'\)", stdout)
    if not m:
        return False, None
    return m.group(1) == "true", m.group(2)


def record_gnome_wayland(raw_template, geom, fps, draw_cursor, duration):
    cursor_lit = "true" if draw_cursor else "false"
    options = f"{{'framerate': <int32 {fps}>, 'draw-cursor': <{cursor_lit}>}}"

    if geom is None:
        cmd = [
            "gdbus", "call", "--session",
            "--dest", "org.gnome.Shell.Screencast",
            "--object-path", "/org/gnome/Shell/Screencast",
            "--method", "org.gnome.Shell.Screencast.Screencast",
            raw_template, options,
        ]
    else:
        x, y, w, h = geom
        cmd = [
            "gdbus", "call", "--session",
            "--dest", "org.gnome.Shell.Screencast",
            "--object-path", "/org/gnome/Shell/Screencast",
            "--method", "org.gnome.Shell.Screencast.ScreencastArea",
            str(x), str(y), str(w), str(h),
            raw_template, options,
        ]

    start_res = subprocess.run(cmd, capture_output=True, text=True, check=False)
    if start_res.returncode != 0:
        raise RuntimeError(f"GNOME Screencast failed: {start_res.stderr.strip()}")
    ok, raw_path = parse_gdbus_screencast_reply(start_res.stdout)
    if not ok or not raw_path:
        raise RuntimeError(f"GNOME Screencast declined to start: {start_res.stdout.strip()}")

    try:
        wait_for_recording_end(duration)
    finally:
        subprocess.run(
            [
                "gdbus", "call", "--session",
                "--dest", "org.gnome.Shell.Screencast",
                "--object-path", "/org/gnome/Shell/Screencast",
                "--method", "org.gnome.Shell.Screencast.StopScreencast",
            ],
            capture_output=True,
            text=True,
            check=False,
        )
        time.sleep(0.5)
    return raw_path


def record_x11grab(ffmpeg, env, raw_path, geom, fps, draw_cursor, duration):
    display = os.environ.get("DISPLAY", ":0")
    cmd = [ffmpeg, "-y", "-hide_banner", "-loglevel", "error", "-f", "x11grab", "-framerate", str(fps)]
    if not draw_cursor:
        cmd += ["-draw_mouse", "0"]
    if geom is not None:
        x, y, w, h = geom
        w -= w % 2
        h -= h % 2
        cmd += ["-video_size", f"{w}x{h}", "-i", f"{display}+{x},{y}"]
    else:
        cmd += ["-i", display]
    cmd += ["-c:v", "libx264", "-preset", "ultrafast", "-crf", "12", "-pix_fmt", "yuv420p", raw_path]

    proc = subprocess.Popen(cmd, env=env, stdin=subprocess.PIPE)
    try:
        wait_for_recording_end(duration)
    finally:
        if proc.poll() is None:
            proc.send_signal(signal.SIGINT)
            try:
                proc.wait(timeout=5)
            except subprocess.TimeoutExpired:
                proc.kill()
                proc.wait()
    return raw_path


def wait_for_recording_end(duration):
    if duration <= 0:
        print("Recording... press Ctrl+C to stop.", flush=True)
        try:
            while True:
                time.sleep(0.25)
        except KeyboardInterrupt:
            print("\nStopping recording...", flush=True)
        return

    print(f"Recording for {duration:.1f}s... (press Ctrl+C to stop early)", flush=True)
    end = time.monotonic() + duration
    try:
        while True:
            rem = end - time.monotonic()
            if rem <= 0:
                break
            time.sleep(min(0.25, rem))
    except KeyboardInterrupt:
        print("\nStopping recording early...", flush=True)


def transcode_to_mp4(ffmpeg, env, raw_path, out_path, fps):
    os.makedirs(os.path.dirname(out_path), exist_ok=True)
    cmd = [
        ffmpeg, "-y", "-hide_banner", "-loglevel", "error",
        "-i", raw_path,
        "-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2",
        "-c:v", "libx264", "-preset", "fast", "-crf", "16",
        "-pix_fmt", "yuv420p", "-r", str(fps),
        "-movflags", "+faststart",
        out_path,
    ]
    res = subprocess.run(cmd, env=env, capture_output=True, text=True)
    if res.returncode != 0:
        raise RuntimeError(f"ffmpeg transcode failed: {res.stderr.strip()}")


def main():
    parser = argparse.ArgumentParser(description="Capture a crisp 60 fps promo clip of SparkyEdit's UI.")
    parser.add_argument("project", nargs="?", help="Optional .sparky project file to open on launch")
    parser.add_argument("--out", help="Output .mp4 path (default: devout/promo/captures/<name>_<ts>.mp4)")
    parser.add_argument("--duration", type=float, default=12.0, help="Recording seconds (default: 12; 0 = until Ctrl+C)")
    parser.add_argument("--fps", type=int, default=60, help="Target framerate (default: 60)")
    parser.add_argument("--countdown", type=int, default=3, help="Countdown seconds before recording (default: 3)")
    parser.add_argument("--no-launch", action="store_true", help="Attach to an already-running SparkyEdit window")
    parser.add_argument("--fullscreen", action="store_true", help="Capture full screen instead of SparkyEdit window")
    parser.add_argument("--no-cursor", action="store_true", help="Hide mouse cursor in the recording")
    parser.add_argument("--auto", action="store_true", help="Skip the Enter prompt before countdown")
    parser.add_argument("--keep-raw", action="store_true", help="Keep the intermediate raw recording file")
    args = parser.parse_args()

    ffmpeg, ffmpeg_env = find_ffmpeg()

    project_path = None
    if args.project:
        project_path = os.path.abspath(args.project)
        if not os.path.isfile(project_path):
            raise SystemExit(f"Project file not found: {project_path}")

    stamp = datetime.datetime.now().strftime("%Y%m%d_%H%M%S")
    stem = os.path.splitext(os.path.basename(project_path))[0] if project_path else "sparkyedit"
    out_path = os.path.abspath(args.out) if args.out else os.path.join(DEFAULT_CAPTURES_DIR, f"{stem}_{stamp}.mp4")
    os.makedirs(os.path.dirname(out_path), exist_ok=True)

    launched = None
    if not args.no_launch:
        exe = find_sparky_exe()
        if exe is None:
            raise SystemExit("SparkyEdit binary not found in bin/Release/net10.0 or bin/Debug/net10.0. Run `python3 run.py --no-run` first.")
        launch_cmd = [exe] + ([project_path] if project_path else [])
        print(f"Launching {os.path.relpath(exe, ROOT)}...", flush=True)
        launched = subprocess.Popen(launch_cmd, cwd=ROOT)
        geom = wait_for_window(timeout=20.0)
    else:
        geom = None if args.fullscreen else find_sparky_window_geometry()

    if args.fullscreen:
        geom = None
    elif geom is None:
        print("Warning: Could not detect SparkyEdit window geometry; falling back to fullscreen.", flush=True)
    else:
        print(f"Detected SparkyEdit window: {geom[2]}x{geom[3]} at ({geom[0]}, {geom[1]})", flush=True)

    if not args.auto:
        print("\nArrange your SparkyEdit panels (e.g. 2D Viewer + 3D Scene Viewer + Timeline),")
        print("park the playhead at frame 0, then press Enter to start the countdown...")
        try:
            input()
        except EOFError:
            pass
        if not args.fullscreen:
            fresh_geom = find_sparky_window_geometry()
            if fresh_geom is not None:
                geom = fresh_geom

    for sec in range(args.countdown, 0, -1):
        print(f"Starting in {sec}...", flush=True)
        time.sleep(1.0)
    print("RECORDING! Press Spacebar in SparkyEdit now.", flush=True)

    use_gnome = gnome_screencast_available()
    raw_base = os.path.join(os.path.dirname(out_path), f"_raw_{stem}_{stamp}")
    raw_path = None
    try:
        if use_gnome:
            raw_path = record_gnome_wayland(raw_base + "_%d", geom, args.fps, not args.no_cursor, args.duration)
        else:
            raw_path = record_x11grab(ffmpeg, ffmpeg_env, raw_base + ".mp4", geom, args.fps, not args.no_cursor, args.duration)
    except Exception as ex:
        raise SystemExit(f"Capture failed: {ex}")

    if not raw_path or not os.path.isfile(raw_path):
        raise SystemExit(f"Raw recording file was not created: {raw_path}")

    print("Transcoding to MP4...", flush=True)
    transcode_to_mp4(ffmpeg, ffmpeg_env, raw_path, out_path, args.fps)

    if not args.keep_raw and os.path.isfile(raw_path):
        os.remove(raw_path)

    size_mb = os.path.getsize(out_path) / (1024 * 1024)
    print(f"\nSaved promo clip: {out_path} ({size_mb:.2f} MB)", flush=True)

    if launched is not None and launched.poll() is None:
        print("SparkyEdit is still open so you can review or take another shot with `--no-launch`.")


if __name__ == "__main__":
    main()
