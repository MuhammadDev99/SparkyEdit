#!/usr/bin/env python3
"""
build_linux_appimage.py - Publish SparkyEdit as a self-contained linux-x64 app and package an x86_64 AppImage.

Usage:
    python3 tools/build_linux_appimage.py [--version 1.0.0] [--skip-native] [--skip-ffmpeg-download] [--no-appimage]
"""

from __future__ import annotations

import argparse
import hashlib
import os
import re
import shutil
import subprocess
import sys
import tarfile
import urllib.request
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
CSPROJ = ROOT / "SparkyEdit.csproj"
THIRD_PARTIES = ROOT / "Native" / "ThirdParties"
DIST_DIR = ROOT / "dist"
PUBLISH_DIR = DIST_DIR / "publish-linux"
APPDIR = DIST_DIR / "SparkyEdit.AppDir"
REDIST_DIR = ROOT / "installer" / "redist"
APPIMAGETOOL_PATH = REDIST_DIR / "appimagetool-x86_64.AppImage"
APPIMAGETOOL_URL = "https://github.com/AppImage/appimagetool/releases/download/continuous/appimagetool-x86_64.AppImage"
FFMPEG_LINUX_URL = "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-linux64-gpl-shared.tar.xz"
FFMPEG_LINUX_DIR = THIRD_PARTIES / "ffmpeg-master-latest-linux64-gpl-shared"

REQUIRED_FILES = [
    "SparkyEdit",
    "libVideoDecoder.so",
    "libSceneRenderer.so",
    "libGraphicsEngineVk.so",
    "libAudioIO.so",
    "VkLayer_Sparky_device_select.json",
    "ffmpeg-tools/ffmpeg",
    "ffmpeg-tools/ffprobe",
    "Resources/Shaders/SparkyStd.hlsl",
    "Features/Panels/RotoPanel/sam_mt_worker.py",
    "Features/Panels/TtsPanel/tts_worker.py",
    "Features/Panels/TranscribePanel/transcribe_worker.py",
    "Features/Panels/TranscribePanel/crisper_worker.py",
    "Features/Panels/ImageGenPanel/image_gen_worker.py",
    "Features/Panels/DepthPanel/depth_worker.py",
    "Features/Panels/SlowMoPanel/rife_worker.py",
    "Features/Panels/VocalIsolatorPanel/vocal_isolator_worker.py",
    "Features/Shared/Services/AiInstaller/ai_fetch_weights.py",
]

REQUIRED_FFMPEG_PREFIXES = [
    "libavcodec.so.",
    "libavformat.so.",
    "libavutil.so.",
    "libswscale.so.",
]

REQUIRED_NONEMPTY_DIRS = [
    "Effects",
    "Transitions",
    "Particles",
    "Resources/EffectTextures",
]


def say(msg: str) -> None:
    print(f"[build_linux_appimage] {msg}", flush=True)


def fail(msg: str) -> None:
    print(f"\nERROR: {msg}", file=sys.stderr, flush=True)
    sys.exit(1)


def read_csproj_version() -> str:
    text = CSPROJ.read_text(encoding="utf-8")
    m = re.search(r"<Version[^>]*>([^<]+)</Version>", text)
    return m.group(1).strip() if m else "1.0.0"


def run(cmd: list[str], cwd: Path = ROOT, env: dict[str, str] | None = None) -> None:
    say(f"> {' '.join(cmd)}")
    result = subprocess.run(cmd, cwd=str(cwd), env=env)
    if result.returncode != 0:
        fail(f"Command failed with exit code {result.returncode}: {' '.join(cmd)}")


def download_file(url: str, dest: Path, label: str) -> None:
    dest.parent.mkdir(parents=True, exist_ok=True)
    tmp_path = dest.with_suffix(dest.suffix + ".tmp")
    say(f"Downloading {label} from {url} ...")
    req = urllib.request.Request(url, headers={"User-Agent": "SparkyEdit-Linux-Builder/1.0"})
    try:
        with urllib.request.urlopen(req, timeout=300) as resp, open(tmp_path, "wb") as out:
            shutil.copyfileobj(resp, out)
    except Exception as ex:
        if tmp_path.exists():
            tmp_path.unlink()
        fail(f"Failed to download {label}: {ex}")
    tmp_path.replace(dest)
    say(f"Saved {dest} ({dest.stat().st_size / (1024 * 1024):.1f} MB)")


def ensure_portable_ffmpeg() -> None:
    candidates = sorted(
        (
            p for p in THIRD_PARTIES.glob("ffmpeg-*linux*")
            if (p / "include" / "libavcodec" / "avcodec.h").is_file()
            and (p / "lib" / "libavcodec.so").exists()
        ),
        reverse=True,
    )
    if candidates:
        say(f"Using portable Linux FFmpeg: {candidates[0]}")
        return

    archive_path = THIRD_PARTIES / "ffmpeg-master-latest-linux64-gpl-shared.tar.xz"
    download_file(FFMPEG_LINUX_URL, archive_path, "portable Linux FFmpeg")
    say(f"Extracting {archive_path.name} into {THIRD_PARTIES} ...")
    try:
        with tarfile.open(archive_path, "r:xz") as tf:
            tf.extractall(THIRD_PARTIES)
    finally:
        if archive_path.exists():
            archive_path.unlink()

    if not (FFMPEG_LINUX_DIR / "include" / "libavcodec" / "avcodec.h").is_file():
        fail(f"Extracted FFmpeg missing headers under {FFMPEG_LINUX_DIR}")


def ensure_appimagetool() -> Path:
    if APPIMAGETOOL_PATH.is_file() and APPIMAGETOOL_PATH.stat().st_size > 5 * 1024 * 1024:
        APPIMAGETOOL_PATH.chmod(0o755)
        say(f"Using cached appimagetool: {APPIMAGETOOL_PATH}")
        return APPIMAGETOOL_PATH

    download_file(APPIMAGETOOL_URL, APPIMAGETOOL_PATH, "appimagetool")
    APPIMAGETOOL_PATH.chmod(0o755)
    return APPIMAGETOOL_PATH


def validate_publish(publish_dir: Path) -> None:
    missing = [rel for rel in REQUIRED_FILES if not (publish_dir / rel).is_file()]
    if missing:
        fail(f"Missing required files in {publish_dir}:\n  - " + "\n  - ".join(missing))

    for prefix in REQUIRED_FFMPEG_PREFIXES:
        if not any(p.name.startswith(prefix) for p in publish_dir.iterdir() if p.is_file()):
            fail(f"Missing bundled FFmpeg shared library matching {prefix}* in {publish_dir}")

    for rel in REQUIRED_NONEMPTY_DIRS:
        d = publish_dir / rel
        if not d.is_dir() or not any(d.rglob("*")):
            fail(f"Required content directory is missing or empty: {d}")

    pdbs = list(publish_dir.rglob("*.pdb"))
    if pdbs:
        fail(f"Unexpected .pdb files found in publish output (e.g. {pdbs[0]}).")

    for so_name in ("libSceneRenderer.so", "libVideoDecoder.so"):
        res = subprocess.run(["readelf", "-d", str(publish_dir / so_name)], capture_output=True, text=True, check=True)
        for line in res.stdout.splitlines():
            if "RPATH" in line or "RUNPATH" in line:
                if "/home/" in line or re.search(r"\[/", line):
                    fail(f"{so_name} contains non-portable RPATH/RUNPATH: {line.strip()}")

    env = os.environ.copy()
    env["LD_LIBRARY_PATH"] = str(publish_dir) + (f":{env['LD_LIBRARY_PATH']}" if env.get("LD_LIBRARY_PATH") else "")
    for target in (
        "libVideoDecoder.so",
        "libSceneRenderer.so",
        "libGraphicsEngineVk.so",
        "libAudioIO.so",
        "ffmpeg-tools/ffmpeg",
        "ffmpeg-tools/ffprobe",
    ):
        res = subprocess.run(["ldd", str(publish_dir / target)], env=env, capture_output=True, text=True, check=True)
        missing_deps = [line.strip() for line in res.stdout.splitlines() if "not found" in line]
        if missing_deps:
            fail(f"Unresolved shared library dependencies in {target}:\n  - " + "\n  - ".join(missing_deps))

    say("Publish validation passed (clean $ORIGIN RPATH, all dependencies resolved, FFmpeg & workers bundled, 0 PDBs).")


def build_appdir(publish_dir: Path, appdir: Path) -> None:
    if appdir.exists():
        shutil.rmtree(appdir)

    usr_bin = appdir / "usr" / "bin"
    usr_apps = appdir / "usr" / "share" / "applications"
    usr_icons = appdir / "usr" / "share" / "icons" / "hicolor" / "1024x1024" / "apps"

    usr_bin.parent.mkdir(parents=True, exist_ok=True)
    usr_apps.mkdir(parents=True, exist_ok=True)
    usr_icons.mkdir(parents=True, exist_ok=True)

    shutil.copytree(publish_dir, usr_bin, symlinks=True)

    desktop_src = ROOT / "installer" / "SparkyEdit.desktop"
    shutil.copy2(desktop_src, appdir / "SparkyEdit.desktop")
    shutil.copy2(desktop_src, usr_apps / "SparkyEdit.desktop")

    icon_src = ROOT / "Assets" / "SparkyEdit_icon_1024.png"
    shutil.copy2(icon_src, appdir / "SparkyEdit.png")
    shutil.copy2(icon_src, appdir / ".DirIcon")
    shutil.copy2(icon_src, usr_icons / "SparkyEdit.png")

    apprun = appdir / "AppRun"
    apprun.write_text(
        "#!/usr/bin/env sh\n"
        "HERE=\"$(dirname \"$(readlink -f \"$0\")\")\"\n"
        "export LD_LIBRARY_PATH=\"$HERE/usr/bin${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}\"\n"
        "export VK_ADD_LAYER_PATH=\"$HERE/usr/bin${VK_ADD_LAYER_PATH:+:$VK_ADD_LAYER_PATH}\"\n"
        "exec \"$HERE/usr/bin/SparkyEdit\" \"$@\"\n",
        encoding="utf-8",
    )
    apprun.chmod(0o755)
    subprocess.run(["chmod", "-R", "a+rX", str(appdir)], check=True)


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def main() -> None:
    if sys.platform == "win32":
        fail("tools/build_linux_appimage.py must be run on Linux.")

    parser = argparse.ArgumentParser(description="Build SparkyEdit Linux AppImage.")
    parser.add_argument("--version", help="App version (defaults to <Version> in SparkyEdit.csproj).")
    parser.add_argument("--skip-native", action="store_true", help="Skip running BuildDlls.py.")
    parser.add_argument("--skip-ffmpeg-download", action="store_true", help="Skip downloading portable Linux FFmpeg.")
    parser.add_argument("--no-appimage", action="store_true", help="Publish and validate staging only; skip AppImage.")
    args = parser.parse_args()

    version = args.version or read_csproj_version()
    say(f"Building SparkyEdit Linux AppImage v{version}")

    if not args.skip_ffmpeg_download:
        ensure_portable_ffmpeg()

    if not args.skip_native:
        run([sys.executable, str(ROOT / "BuildDlls.py"), "--config", "Release", "--reconfigure"])

    if PUBLISH_DIR.exists():
        say(f"Cleaning {PUBLISH_DIR} ...")
        shutil.rmtree(PUBLISH_DIR)

    run([
        "dotnet", "publish", str(CSPROJ),
        "-c", "Release",
        "-r", "linux-x64",
        "--self-contained", "true",
        f"-p:Version={version}",
        "-p:DebugType=none",
        "-p:DebugSymbols=false",
        "-o", str(PUBLISH_DIR),
    ])

    stripped_pdbs = 0
    for pdb in PUBLISH_DIR.rglob("*.pdb"):
        pdb.unlink()
        stripped_pdbs += 1
    if stripped_pdbs:
        say(f"Stripped {stripped_pdbs} .pdb file(s) from {PUBLISH_DIR}")

    for exe in (PUBLISH_DIR / "SparkyEdit", PUBLISH_DIR / "ffmpeg-tools" / "ffmpeg", PUBLISH_DIR / "ffmpeg-tools" / "ffprobe"):
        if exe.is_file():
            exe.chmod(0o755)

    validate_publish(PUBLISH_DIR)

    if args.no_appimage:
        say("--no-appimage specified; skipping AppImage packaging.")
        return

    build_appdir(PUBLISH_DIR, APPDIR)
    appimagetool = ensure_appimagetool()

    appimage_out = DIST_DIR / f"SparkyEdit-{version}-x86_64.AppImage"
    if appimage_out.exists():
        appimage_out.unlink()

    env = os.environ.copy()
    env["ARCH"] = "x86_64"
    env["APPIMAGE_EXTRACT_AND_RUN"] = "1"
    run([str(appimagetool), str(APPDIR), str(appimage_out)], env=env)

    if not appimage_out.is_file():
        fail(f"Expected AppImage not found at {appimage_out}")

    appimage_out.chmod(0o755)
    size_mb = appimage_out.stat().st_size / (1024 * 1024)
    digest = sha256_file(appimage_out)
    say(f"AppImage built: {appimage_out} ({size_mb:.1f} MB)")
    say(f"SHA-256: {digest}")


if __name__ == "__main__":
    main()
