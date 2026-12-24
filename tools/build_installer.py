#!/usr/bin/env python3
"""
build_installer.py - Publish SparkyEdit as a self-contained win-x64 GUI app and build the Inno Setup installer.

Usage:
    python tools/build_installer.py [--version 1.0.0] [--skip-native] [--skip-vcredist] [--no-compile]
"""

from __future__ import annotations

import argparse
import hashlib
import os
import re
import shutil
import struct
import subprocess
import sys
import urllib.request
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
CSPROJ = ROOT / "SparkyEdit.csproj"
ISS_PATH = ROOT / "installer" / "SparkyEdit.iss"
DIST_DIR = ROOT / "dist"
PUBLISH_DIR = DIST_DIR / "publish"
REDIST_DIR = ROOT / "installer" / "redist"
VCREDIST_PATH = REDIST_DIR / "vc_redist.x64.exe"
VCREDIST_URL = "https://aka.ms/vs/17/release/vc_redist.x64.exe"

REQUIRED_FILES = [
    "SparkyEdit.exe",
    "VideoDecoder.dll",
    "SceneRenderer.dll",
    "GraphicsEngineD3D11_64r.dll",
    "GraphicsEngineD3D12_64r.dll",
    "dxcompiler.dll",
    "dxil.dll",
    "avcodec-63.dll",
    "avformat-63.dll",
    "avutil-61.dll",
    "ffmpeg-tools/ffmpeg.exe",
    "ffmpeg-tools/ffprobe.exe",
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

REQUIRED_NONEMPTY_DIRS = [
    "Effects",
    "Transitions",
    "Particles",
    "Resources/EffectTextures",
]


def say(msg: str) -> None:
    print(f"[build_installer] {msg}", flush=True)


def fail(msg: str) -> None:
    print(f"\nERROR: {msg}", file=sys.stderr, flush=True)
    sys.exit(1)


def read_csproj_version() -> str:
    text = CSPROJ.read_text(encoding="utf-8")
    m = re.search(r"<Version[^>]*>([^<]+)</Version>", text)
    return m.group(1).strip() if m else "1.0.0"


def run(cmd: list[str], cwd: Path = ROOT) -> None:
    say(f"> {' '.join(cmd)}")
    result = subprocess.run(cmd, cwd=str(cwd))
    if result.returncode != 0:
        fail(f"Command failed with exit code {result.returncode}: {' '.join(cmd)}")


def check_pe_gui_subsystem(exe_path: Path) -> None:
    with open(exe_path, "rb") as f:
        dos_header = f.read(64)
        if len(dos_header) < 64 or dos_header[:2] != b"MZ":
            fail(f"{exe_path} is not a valid PE executable.")
        e_lfanew = struct.unpack_from("<I", dos_header, 60)[0]
        f.seek(e_lfanew)
        pe_sig = f.read(4)
        if pe_sig != b"PE\x00\x00":
            fail(f"{exe_path} missing PE signature.")
        f.read(20)  # COFF header
        opt_header = f.read(96)
        magic = struct.unpack_from("<H", opt_header, 0)[0]
        if magic not in (0x10B, 0x20B):
            fail(f"{exe_path} unexpected PE optional header magic: 0x{magic:X}")
        subsystem = struct.unpack_from("<H", opt_header, 68)[0]
        if subsystem != 2:
            fail(f"{exe_path} PE Subsystem is {subsystem} (expected 2 = IMAGE_SUBSYSTEM_WINDOWS_GUI).")


def validate_publish(publish_dir: Path) -> None:
    missing = [rel for rel in REQUIRED_FILES if not (publish_dir / rel).is_file()]
    if missing:
        fail(f"Missing required files in {publish_dir}:\n  - " + "\n  - ".join(missing))

    for rel in REQUIRED_NONEMPTY_DIRS:
        d = publish_dir / rel
        if not d.is_dir() or not any(d.rglob("*")):
            fail(f"Required content directory is missing or empty: {d}")

    pdbs = list(publish_dir.rglob("*.pdb"))
    if pdbs:
        fail(f"Unexpected .pdb files found in publish output (e.g. {pdbs[0]}).")

    check_pe_gui_subsystem(publish_dir / "SparkyEdit.exe")
    say("Publish validation passed (GUI subsystem verified, all native DLLs, content, and workers present, 0 PDBs).")


def ensure_vcredist() -> None:
    if VCREDIST_PATH.is_file() and VCREDIST_PATH.stat().st_size > 10 * 1024 * 1024:
        say(f"Using cached VC++ Redistributable: {VCREDIST_PATH}")
        return
    REDIST_DIR.mkdir(parents=True, exist_ok=True)
    tmp_path = VCREDIST_PATH.with_suffix(".exe.tmp")
    say(f"Downloading VC++ Redistributable from {VCREDIST_URL} ...")
    req = urllib.request.Request(VCREDIST_URL, headers={"User-Agent": "SparkyEdit-Installer-Builder/1.0"})
    try:
        with urllib.request.urlopen(req, timeout=120) as resp, open(tmp_path, "wb") as out:
            shutil.copyfileobj(resp, out)
    except Exception as ex:
        if tmp_path.exists():
            tmp_path.unlink()
        fail(f"Failed to download vc_redist.x64.exe: {ex}")
    if tmp_path.stat().st_size <= 10 * 1024 * 1024:
        tmp_path.unlink()
        fail("Downloaded vc_redist.x64.exe is unexpectedly small (< 10 MB).")
    tmp_path.replace(VCREDIST_PATH)
    say(f"Saved {VCREDIST_PATH} ({VCREDIST_PATH.stat().st_size / (1024 * 1024):.1f} MB)")


def find_iscc() -> Path | None:
    which = shutil.which("ISCC.exe") or shutil.which("iscc")
    if which:
        return Path(which)
    candidates = [
        Path(os.environ.get("ProgramFiles(x86)", r"C:\Program Files (x86)")) / "Inno Setup 6" / "ISCC.exe",
        Path(os.environ.get("ProgramFiles", r"C:\Program Files")) / "Inno Setup 6" / "ISCC.exe",
        Path(os.environ.get("LOCALAPPDATA", "")) / "Programs" / "Inno Setup 6" / "ISCC.exe",
    ]
    for c in candidates:
        if c.is_file():
            return c
    return None


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def main() -> None:
    parser = argparse.ArgumentParser(description="Build SparkyEdit Windows installer.")
    parser.add_argument("--version", help="Installer/assembly version (defaults to <Version> in SparkyEdit.csproj).")
    parser.add_argument("--skip-native", action="store_true", help="Skip running BuildDlls.py.")
    parser.add_argument("--skip-vcredist", action="store_true", help="Skip downloading vc_redist.x64.exe (must already exist if compiling).")
    parser.add_argument("--no-compile", action="store_true", help="Publish and validate staging only; skip ISCC.exe.")
    args = parser.parse_args()

    version = args.version or read_csproj_version()
    say(f"Building SparkyEdit installer v{version}")

    if not args.skip_native:
        run([sys.executable, str(ROOT / "BuildDlls.py"), "--config", "Release"])

    if PUBLISH_DIR.exists():
        say(f"Cleaning {PUBLISH_DIR} ...")
        shutil.rmtree(PUBLISH_DIR)

    run([
        "dotnet", "publish", str(CSPROJ),
        "-c", "Release",
        "-r", "win-x64",
        "--self-contained", "true",
        "-p:SparkyWinExe=true",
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
        say(f"Stripped {stripped_pdbs} third-party .pdb file(s) from {PUBLISH_DIR}")

    validate_publish(PUBLISH_DIR)

    if not args.skip_vcredist:
        ensure_vcredist()

    if args.no_compile:
        say("--no-compile specified; skipping Inno Setup compilation.")
        return

    if not VCREDIST_PATH.is_file():
        fail(f"Missing {VCREDIST_PATH}. Re-run without --skip-vcredist.")

    iscc = find_iscc()
    if not iscc:
        fail("Inno Setup 6 (ISCC.exe) not found. Install it (e.g. `winget install JRSoftware.InnoSetup`) and retry.")

    run([
        str(iscc),
        f"/DAppVersion={version}",
        f"/DPublishDir={PUBLISH_DIR}",
        f"/DOutputDir={DIST_DIR}",
        f"/DRedistDir={REDIST_DIR}",
        f"/DRepoRoot={ROOT}",
        str(ISS_PATH),
    ])

    installer_exe = DIST_DIR / f"SparkyEdit-{version}-Setup-x64.exe"
    if not installer_exe.is_file():
        fail(f"Expected installer not found at {installer_exe}")

    size_mb = installer_exe.stat().st_size / (1024 * 1024)
    digest = sha256_file(installer_exe)
    say(f"Installer built: {installer_exe} ({size_mb:.1f} MB)")
    say(f"SHA-256: {digest}")


if __name__ == "__main__":
    main()
