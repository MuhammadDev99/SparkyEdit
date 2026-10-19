#!/usr/bin/env python3
"""
BuildDlls.py - builds SparkyEdit's native DLLs from Native\\ and copies them into lib\\.

    Native\\VideoDecoder\\   -> VideoDecoder.dll   -> lib\\
    Native\\SceneRenderer\\  -> SceneRenderer.dll  -> lib\\diligent\\  (with the Diligent engine DLLs and the shader compiler DLLs)
    FFmpeg DLLs (from Native\\ThirdParties\\ffmpeg-*)                  -> lib\\ffmpeg\\  (only the ones that are missing or older)

Put this file in the SparkyEdit project folder (next to SparkyEdit.csproj) and run:

    python BuildDlls.py                  build and install both
    python BuildDlls.py --only decoder   just VideoDecoder.dll (seconds)
    python BuildDlls.py --only renderer  just SceneRenderer.dll
    python BuildDlls.py --reconfigure    run the CMake configure step again (after editing a CMakeLists.txt)
    python BuildDlls.py --config Debug   another configuration (default: Release)

Everything it needs lives inside the project: Native\\ThirdParties\\DiligentEngine and Native\\ThirdParties\\ffmpeg-*-shared.
The build tree is Native\\build (safe to delete; the first build of Diligent takes a while, later ones are fast).
Close SparkyEdit first: Windows will not let a running program's DLL be overwritten.
"""

from __future__ import annotations

import argparse
import os
import shutil
import subprocess
import sys
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parent
NATIVE = ROOT / "Native"
THIRD_PARTIES = NATIVE / "ThirdParties"
BUILD_DIR = NATIVE / "build"
LIB = ROOT / "lib"

TARGETS = {"decoder": "VideoDecoder", "renderer": "SceneRenderer"}

# Installed next to SceneRenderer.dll in lib\diligent
ENGINE_DLLS = ["GraphicsEngineD3D11_64r.dll", "GraphicsEngineD3D12_64r.dll"]
SHADER_COMPILER_DLLS = ["dxcompiler.dll", "dxil.dll"]  # only needed for D3D12

# What VideoDecoder.dll imports at run time (copied from the FFmpeg bin folder into lib\ffmpeg)
FFMPEG_DLL_PATTERNS = ["avcodec-*.dll", "avformat-*.dll", "avutil-*.dll", "swresample-*.dll", "swscale-*.dll"]

# Left over from before the rename: removed so it is not copied next to the exe for nothing
STALE_FILES = [LIB / "diligent" / "SparkyRender.dll"]


def fail(message: str) -> None:
    print(f"\nERROR: {message}", file=sys.stderr)
    sys.exit(1)


def run(cmd: list[str], cwd: Path) -> None:
    print(f"\n> {' '.join(cmd)}")
    started = time.time()
    try:
        result = subprocess.run(cmd, cwd=str(cwd))
    except FileNotFoundError:
        fail(f"'{cmd[0]}' was not found. Run this from a prompt where cmake works (e.g. the Developer Command Prompt for VS).")
    if result.returncode != 0:
        fail(f"'{' '.join(cmd[:2])}' failed with exit code {result.returncode}. The compiler output is above.")
    print(f"  done in {time.time() - started:.1f} s")


def find_ffmpeg_dir() -> Path | None:
    """Newest Native\\ThirdParties\\ffmpeg-* that has headers (the same rule CMake uses)."""
    if not THIRD_PARTIES.is_dir():
        return None
    candidates = sorted((p for p in THIRD_PARTIES.glob("ffmpeg-*") if (p / "include" / "libavcodec" / "avcodec.h").is_file()), reverse=True)
    return candidates[0] if candidates else None


def find_file(name: str, search_roots: list[Path]) -> Path | None:
    """Newest file called `name` under the given folders (direct children first, then recursive)."""
    for root in search_roots:
        direct = root / name
        if direct.is_file():
            return direct
    candidates: list[Path] = []
    for root in search_roots:
        if root.is_dir():
            candidates.extend(p for p in root.rglob(name) if p.is_file())
    return max(candidates, key=lambda p: p.stat().st_mtime) if candidates else None


def find_in_windows_sdk(name: str) -> Path | None:
    """dxcompiler.dll / dxil.dll from the newest Windows SDK (x64)."""
    kits = Path(os.environ.get("ProgramFiles(x86)", r"C:\Program Files (x86)")) / "Windows Kits" / "10" / "bin"
    if not kits.is_dir():
        return None
    versions = sorted((p for p in kits.iterdir() if p.is_dir()), key=lambda p: p.name, reverse=True)
    for version in versions:
        candidate = version / "x64" / name
        if candidate.is_file():
            return candidate
    return None


def copy_if_changed(src: Path, dst_dir: Path) -> str:
    dst = dst_dir / src.name
    if dst.is_file() and dst.stat().st_size == src.stat().st_size and int(dst.stat().st_mtime) >= int(src.stat().st_mtime):
        return "unchanged"
    try:
        shutil.copy2(src, dst)
    except PermissionError:
        fail(f"Cannot overwrite {dst}. Close SparkyEdit (it has the DLL loaded) and run the script again.")
    return "copied"


def check_inputs() -> None:
    # CMake configures both DLLs in one go, so both sets of inputs must exist whatever --only says
    if not (NATIVE / "CMakeLists.txt").is_file():
        fail(f"{NATIVE}\\CMakeLists.txt is missing. Run this script from the SparkyEdit folder.")
    if not (THIRD_PARTIES / "DiligentEngine" / "DiligentCore" / "CMakeLists.txt").is_file():
        fail(f"DiligentCore not found in {THIRD_PARTIES}\\DiligentEngine. Put the Diligent checkout there.")
    if find_ffmpeg_dir() is None:
        fail(f"No FFmpeg shared build in {THIRD_PARTIES} (a folder like ffmpeg-9.0.2-full_build-shared with include\\libavcodec\\avcodec.h).")
    for name in ("VideoDecoder", "SceneRenderer"):
        source = NATIVE / name / f"{name}.cpp"
        if not source.is_file():
            fail(f"{source} is missing.")


def configure(force: bool) -> None:
    cache = BUILD_DIR / "CMakeCache.txt"
    if cache.is_file():
        # a build tree made for another location (the project folder was moved) cannot be reused
        for line in cache.read_text(errors="ignore").splitlines():
            if line.startswith("CMAKE_HOME_DIRECTORY:"):
                home = Path(line.split("=", 1)[1].strip())
                if home.resolve() != NATIVE.resolve():
                    fail(f"{BUILD_DIR} was configured for {home}, not {NATIVE}. Delete the folder {BUILD_DIR} and run again.")
                break
    if force or not cache.is_file():
        run(["cmake", "-S", str(NATIVE), "-B", str(BUILD_DIR)], ROOT)


def build(target: str, config: str) -> Path:
    run(["cmake", "--build", str(BUILD_DIR), "--config", config, "--target", target], ROOT)
    dll = BUILD_DIR / target / config / f"{target}.dll"
    if not dll.is_file():
        fail(f"The build finished but {dll} does not exist.")
    return dll


def install_decoder(dll: Path) -> None:
    LIB.mkdir(parents=True, exist_ok=True)
    print("\nInstalling into lib:")
    print(f"  {dll.name:<34} {copy_if_changed(dll, LIB)}")

    ffmpeg_dir = find_ffmpeg_dir()
    ffmpeg_bin = ffmpeg_dir / "bin" if ffmpeg_dir else None
    out = LIB / "ffmpeg"
    out.mkdir(parents=True, exist_ok=True)
    for pattern in FFMPEG_DLL_PATTERNS:
        matches = sorted(ffmpeg_bin.glob(pattern)) if ffmpeg_bin and ffmpeg_bin.is_dir() else []
        if not matches:
            have = any(out.glob(pattern))
            print(f"  ffmpeg {pattern:<27} {'already there' if have else 'NOT FOUND (VideoDecoder.dll will not load)'}")
            continue
        print(f"  ffmpeg {matches[-1].name:<27} {copy_if_changed(matches[-1], out)}")


def install_renderer(dll: Path, config: str) -> None:
    out = LIB / "diligent"
    out.mkdir(parents=True, exist_ok=True)
    dll_dir = dll.parent
    engine_roots = [dll_dir, BUILD_DIR / "DiligentCore"]

    print("\nInstalling into lib\\diligent:")
    print(f"  {dll.name:<34} {copy_if_changed(dll, out)}")

    for name in ENGINE_DLLS:
        src = find_file(name, engine_roots)
        if src is None:
            print(f"  {name:<34} NOT FOUND (skipped)")
            continue
        print(f"  {name:<34} {copy_if_changed(src, out)}")

    for name in SHADER_COMPILER_DLLS:
        src = find_file(name, [dll_dir]) or find_in_windows_sdk(name)
        if src is None:
            note = "already there" if (out / name).is_file() else "NOT FOUND (D3D12 will not start; D3D11 does not need it)"
            print(f"  {name:<34} {note}")
            continue
        print(f"  {name:<34} {copy_if_changed(src, out)}")


def remove_stale() -> None:
    for path in STALE_FILES:
        if path.is_file():
            try:
                path.unlink()
                print(f"  removed old {path.relative_to(ROOT)}")
            except PermissionError:
                print(f"  could not remove old {path.relative_to(ROOT)} (SparkyEdit is running?)")


def main() -> None:
    parser = argparse.ArgumentParser(description="Build SparkyEdit's native DLLs from Native\\ and install them into lib\\.")
    parser.add_argument("--only", choices=["decoder", "renderer", "all"], default="all")
    parser.add_argument("--reconfigure", action="store_true")
    parser.add_argument("--config", default="Release")
    args = parser.parse_args()

    wanted = ["decoder", "renderer"] if args.only == "all" else [args.only]

    print(f"SparkyEdit : {ROOT}")
    print(f"Native     : {NATIVE}")
    print(f"Output     : {LIB}")

    check_inputs()
    configure(args.reconfigure)

    # Build everything first, install afterwards: a compile error must not leave lib\ half updated
    built: dict[str, Path] = {}
    for key in wanted:
        built[key] = build(TARGETS[key], args.config)

    if "decoder" in built:
        install_decoder(built["decoder"])
    if "renderer" in built:
        install_renderer(built["renderer"], args.config)
    remove_stale()

    print("\nDone. Rebuild / start SparkyEdit.")


if __name__ == "__main__":
    main()
