#!/usr/bin/env python3
"""
BuildDlls.py - builds SparkyEdit's native DLLs from Native\\ and copies them into lib\\.

    Native\\VideoDecoder\\   -> VideoDecoder.dll   -> lib\\
    Native\\SceneRenderer\\  -> SceneRenderer.dll  -> lib\\diligent\\  (with the Diligent engine DLLs and the shader compiler DLLs)
    Native\\AudioRT\\        -> AudioRT.dll        -> lib\\   (only when the CUDA toolkit is installed; without it the 3D speaker plays a simple fallback)
    FFmpeg DLLs (from Native\\ThirdParties\\ffmpeg-*)                  -> lib\\ffmpeg\\  (only the ones that are missing or older)

Put this file in the SparkyEdit project folder (next to SparkyEdit.csproj) and run:

    python BuildDlls.py                  build and install both
    python BuildDlls.py --only decoder   just VideoDecoder.dll (seconds)
    python BuildDlls.py --only renderer  just SceneRenderer.dll
    python BuildDlls.py --only audio     just AudioRT.dll (ray traced 3D speaker audio on the GPU; needs the CUDA toolkit, nvcc)
    python BuildDlls.py --reconfigure    run the CMake configure step again (after editing a CMakeLists.txt)
    python BuildDlls.py --config Debug   another configuration (default: Release)
    python BuildDlls.py --force          throw away the compiled objects of the DLLs being built and recompile them

Source changes are detected by CONTENT (hash), not by file date, so files copied or unzipped over the project (which keep their old dates) are always recompiled. Installed DLLs are compared by content too.

Everything it needs lives inside the project: Native\\ThirdParties\\DiligentEngine and Native\\ThirdParties\\ffmpeg-*-shared.
The build tree is Native\\build (safe to delete; the first build of Diligent takes a while, later ones are fast).
Close SparkyEdit first: Windows will not let a running program's DLL be overwritten.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
import time
from pathlib import Path

ROOT = Path(os.path.abspath(__file__)).parent
NATIVE = ROOT / "Native"
THIRD_PARTIES = NATIVE / "ThirdParties"
IS_WIN = sys.platform == "win32"


def _is_virtiofs() -> bool:
    if not IS_WIN:
        return False
    # VirtIO-FS/WinFsp fails GetFinalPathNameByHandleW (WinError 1005) and breaks cl.exe / MSBuild / git-submodule.
    try:
        import nt
        nt._getfinalpathname(os.path.abspath(__file__))
        return False
    except OSError:
        return True


IS_VIRTIOFS = _is_virtiofs()
CMAKE_SRC = Path(r"C:\SparkyEdit_native_src") if IS_VIRTIOFS else NATIVE
BUILD_DIR = Path(r"C:\SparkyEdit_build") if IS_VIRTIOFS else (NATIVE / ("build" if IS_WIN else "build-linux"))
LIB = ROOT / "lib"


def sync_native_src() -> None:
    """Mirror Native/ to local NTFS when running over VirtIO-FS so MSVC/CMake/git-submodule work normally."""
    if not IS_VIRTIOFS:
        return
    print(f"\nSyncing Native\\ -> {CMAKE_SRC} (local NTFS)...")
    started = time.time()
    result = subprocess.run([
        "robocopy", str(NATIVE), str(CMAKE_SRC),
        "/MIR", "/R:3", "/W:2", "/XD", str(NATIVE / "build"), str(NATIVE / "build-linux"), ".git",
        "/NFL", "/NDL", "/NJH", "/NJS", "/NP",
    ])
    if result.returncode >= 8:
        fail(f"robocopy to {CMAKE_SRC} failed with exit code {result.returncode}.")
    print(f"  done in {time.time() - started:.1f} s")

TARGETS = {"decoder": "VideoDecoder", "renderer": "SceneRenderer", "audio": "AudioRT", "audioio": "AudioIO"}

# Installed next to SceneRenderer in lib/diligent
ENGINE_DLLS = ["GraphicsEngineD3D11_64r.dll", "GraphicsEngineD3D12_64r.dll"] if IS_WIN else []
SHADER_COMPILER_DLLS = ["dxcompiler.dll", "dxil.dll"] if IS_WIN else []  # only needed for D3D12

# What VideoDecoder.dll imports at run time (copied from the FFmpeg bin folder into lib\ffmpeg)
FFMPEG_DLL_PATTERNS = ["avcodec-*.dll", "avformat-*.dll", "avutil-*.dll", "swresample-*.dll", "swscale-*.dll"]

# Left over from before the rename: removed so it is not copied next to the exe for nothing
STALE_FILES = [LIB / "diligent" / "SparkyRender.dll"]


def cmake_exe() -> str:
    return shutil.which("cmake") or (str(Path.home() / ".local" / "bin" / "cmake") if (Path.home() / ".local" / "bin" / "cmake").is_file() else "cmake")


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


def find_linux_ffmpeg_dir() -> Path | None:
    if not THIRD_PARTIES.is_dir():
        return None
    candidates = sorted(
        (
            p for p in THIRD_PARTIES.glob("ffmpeg-*linux*")
            if (p / "include" / "libavcodec" / "avcodec.h").is_file()
            and (p / "lib" / "libavcodec.so").exists()
        ),
        reverse=True,
    )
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


def file_hash(path: Path) -> str:
    h = hashlib.sha1()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def copy_if_changed(src: Path, dst_dir: Path) -> str:
    dst = dst_dir / src.name
    if dst.is_file() and dst.stat().st_size == src.stat().st_size and file_hash(dst) == file_hash(src):
        return "unchanged"
    try:
        shutil.copy2(src, dst)
    except PermissionError:
        fail(f"Cannot overwrite {dst}. Close SparkyEdit (it has the DLL loaded) and run the script again.")
    return "copied"


# ---- change detection: by content, so old file dates (unzipped / copied files) can never make MSBuild skip a file
SOURCE_SUFFIXES = {".cpp", ".c", ".cc", ".h", ".hpp", ".inl", ".txt", ".cmake", ".cu", ".cuh"}
MANIFEST = BUILD_DIR / "sparky_source_hashes.json"


def target_sources(target: str) -> list[Path]:
    folder = NATIVE / target
    return sorted(p for p in folder.rglob("*") if p.is_file() and p.suffix.lower() in SOURCE_SUFFIXES and "build" not in p.relative_to(folder).parts)


def load_manifest() -> dict[str, str]:
    try:
        return json.loads(MANIFEST.read_text())
    except Exception:
        return {}


def save_manifest(data: dict[str, str]) -> None:
    BUILD_DIR.mkdir(parents=True, exist_ok=True)
    MANIFEST.write_text(json.dumps(data, indent=1))


def key_of(path: Path) -> str:
    return str(path.relative_to(NATIVE)).replace("\\", "/")


def prepare_target(target: str, manifest: dict[str, str], force: bool) -> tuple[bool, dict[str, str]]:
    """Hash the target's sources. If any changed (or --force), stamp every source file of the target with the current time
    so the build recompiles them whatever dates the files arrived with. Returns (changed, new hashes)."""
    sources = target_sources(target)
    hashes = {key_of(p): file_hash(p) for p in sources}
    changed_files = [k for k, h in hashes.items() if manifest.get(k) != h]
    changed = bool(changed_files) or force
    if changed:
        why = "forced" if force and not changed_files else f"{len(changed_files)} source file(s) changed since the last build"
        print(f"\n{target}: {why}: recompiling")
        for k in changed_files[:12]:
            print(f"    {k}")
        now = time.time()
        for p in sources:
            try:
                os.utime(p, (now, now))
            except OSError as e:
                print(f"    could not touch {p.name}: {e}")
        obj_dir = BUILD_DIR / target
        if force and obj_dir.is_dir():
            shutil.rmtree(obj_dir, ignore_errors=True)
    else:
        print(f"\n{target}: sources unchanged since the last build")
    return changed, hashes


def check_inputs() -> None:
    # CMake configures both DLLs in one go, so both sets of inputs must exist whatever --only says
    if not (NATIVE / "CMakeLists.txt").is_file():
        fail(f"{NATIVE}\\CMakeLists.txt is missing. Run this script from the SparkyEdit folder.")
    if not (THIRD_PARTIES / "DiligentEngine" / "DiligentCore" / "CMakeLists.txt").is_file():
        fail(f"DiligentCore not found in {THIRD_PARTIES}\\DiligentEngine. Put the Diligent checkout there.")
    if IS_WIN and find_ffmpeg_dir() is None:
        fail(f"No FFmpeg shared build in {THIRD_PARTIES} (a folder like ffmpeg-9.0.2-full_build-shared with include\\libavcodec\\avcodec.h).")
    # SceneRenderer is split over subfolders (Api, Frame, Pipelines, ...), so there is no single <Name>.cpp to look for:
    # check that the target's CMakeLists.txt and at least one .cpp exist
    for name in ("VideoDecoder", "SceneRenderer"):
        folder = NATIVE / name
        if not (folder / "CMakeLists.txt").is_file():
            fail(f"{folder}\\CMakeLists.txt is missing.")
        if not any(folder.rglob("*.cpp")):
            fail(f"No .cpp files found under {folder}.")


def configure(force: bool, config: str) -> None:
    cache = BUILD_DIR / "CMakeCache.txt"
    if cache.is_file():
        # a build tree made for another location (the project folder was moved) cannot be reused
        for line in cache.read_text(errors="ignore").splitlines():
            if line.startswith("CMAKE_HOME_DIRECTORY:"):
                home = Path(line.split("=", 1)[1].strip())
                if os.path.normcase(os.path.abspath(home)) != os.path.normcase(os.path.abspath(CMAKE_SRC)):
                    fail(f"{BUILD_DIR} was configured for {home}, not {CMAKE_SRC}. Delete the folder {BUILD_DIR} and run again.")
                break
    if force or not cache.is_file():
        cmd = [cmake_exe(), "-S", str(CMAKE_SRC), "-B", str(BUILD_DIR)]
        if not IS_WIN:
            if shutil.which("ninja"):
                cmd.extend(["-G", "Ninja"])
            cmd.append(f"-DCMAKE_BUILD_TYPE={config}")
        run(cmd, ROOT)


def build(target: str, config: str, sources_changed: bool) -> Path:
    if IS_WIN:
        dll = BUILD_DIR / target / config / f"{target}.dll"
    else:
        dll = BUILD_DIR / target / f"lib{target}.so"
    before = dll.stat().st_mtime if dll.is_file() else 0.0
    cmd = [cmake_exe(), "--build", str(BUILD_DIR), "--target", target]
    if IS_WIN:
        cmd.extend(["--config", config])
    run(cmd, ROOT)
    if not dll.is_file():
        fail(f"The build finished but {dll} does not exist.")
    if sources_changed and dll.stat().st_mtime <= before:
        fail(f"{target} sources changed but {dll.name} was not rebuilt. Run:  python BuildDlls.py --only "
             f"{ {'VideoDecoder': 'decoder', 'SceneRenderer': 'renderer', 'AudioRT': 'audio'}[target] } --force --reconfigure")
    return dll


def install_decoder(dll: Path) -> None:
    LIB.mkdir(parents=True, exist_ok=True)
    print("\nInstalling into lib:")
    print(f"  {dll.name:<34} {copy_if_changed(dll, LIB)}")

    if not IS_WIN:
        linux_ff = find_linux_ffmpeg_dir()
        if linux_ff is None:
            print("  portable Linux FFmpeg not found in Native/ThirdParties; using system FFmpeg")
            return

        out = LIB / "ffmpeg"
        out.mkdir(parents=True, exist_ok=True)
        soname_re = re.compile(r"^lib(avcodec|avformat|avutil|swscale|swresample|avfilter|avdevice)\.so\.\d+$")
        desired_names: set[str] = set()
        ff_lib_dir = linux_ff / "lib"
        for entry in sorted(ff_lib_dir.iterdir()):
            if not soname_re.match(entry.name):
                continue
            real_src = entry.resolve()
            if not real_src.is_file():
                continue
            desired_names.add(entry.name)
            dst = out / entry.name
            if dst.is_file() and dst.stat().st_size == real_src.stat().st_size and file_hash(dst) == file_hash(real_src):
                status = "unchanged"
            else:
                shutil.copy2(real_src, dst)
                status = "copied"
            print(f"  ffmpeg {entry.name:<27} {status}")

        for stale in list(out.glob("*.so*")):
            if stale.name not in desired_names:
                stale.unlink()

        tools_out = LIB / "ffmpeg-tools-linux"
        tools_out.mkdir(parents=True, exist_ok=True)
        for tool in ("ffmpeg", "ffprobe"):
            src_tool = linux_ff / "bin" / tool
            if src_tool.is_file():
                status = copy_if_changed(src_tool, tools_out)
                (tools_out / tool).chmod(0o755)
                print(f"  tool   {tool:<27} {status}")
        return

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

    print("\nInstalling into lib/diligent:")
    print(f"  {dll.name:<34} {copy_if_changed(dll, out)}")

    if IS_WIN:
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
    else:
        for so in sorted((BUILD_DIR / "DiligentCore").rglob("libGraphicsEngineVk*.so*")):
            if so.is_file() and not so.is_symlink():
                print(f"  {so.name:<34} {copy_if_changed(so, out)}")
            elif so.is_symlink():
                dst = out / so.name
                if dst.exists() or dst.is_symlink():
                    dst.unlink()
                dst.symlink_to(os.readlink(so))
                print(f"  {so.name:<34} symlinked")


def cuda_available() -> bool:
    """nvcc on the PATH, or the CUDA toolkit's CUDA_PATH (the CUDA installer sets it)."""
    if shutil.which("nvcc"):
        return True
    cuda_path = os.environ.get("CUDA_PATH")
    return bool(cuda_path) and (Path(cuda_path) / "bin" / "nvcc.exe").is_file()


def install_audio(dll: Path) -> None:
    LIB.mkdir(parents=True, exist_ok=True)
    print("\nInstalling into lib:")
    print(f"  {dll.name:<34} {copy_if_changed(dll, LIB)}")


def remove_stale() -> None:
    for path in STALE_FILES:
        if path.is_file():
            try:
                path.unlink()
                print(f"  removed old {path.relative_to(ROOT)}")
            except PermissionError:
                print(f"  could not remove old {path.relative_to(ROOT)} (SparkyEdit is running?)")


def generate_sparky_std() -> None:
    """Stage 01 of the VFX unlock plan: Native/SceneRenderer/Shaders/SparkyStd.gen.h is generated from SparkyStd.hlsl. Regenerated before the renderer's sources are hashed,
    so an edit of the .hlsl always reaches the DLL (the header is committed too, so a build without this step still works)."""
    script = ROOT / "tools" / "gen_sparky_std.py"
    if script.is_file():
        run([sys.executable, str(script)], ROOT)


def main() -> None:
    parser = argparse.ArgumentParser(description="Build SparkyEdit's native DLLs from Native\\ and install them into lib\\.")
    parser.add_argument("--only", choices=["decoder", "renderer", "audio", "audioio", "all"], default="all")
    parser.add_argument("--reconfigure", action="store_true")
    parser.add_argument("--config", default="Release")
    parser.add_argument("--force", action="store_true", help="delete the compiled objects of the DLLs being built and recompile them")
    args = parser.parse_args()

    wanted = ["decoder", "renderer"] if args.only == "all" else [args.only]
    if args.only == "all" and not IS_WIN:
        wanted.append("audioio")
    if args.only == "all":
        if cuda_available():
            wanted.append("audio")
        else:
            print("\nCUDA toolkit (nvcc) not found: AudioRT.dll (ray traced 3D audio) is skipped. Install the CUDA toolkit and run  python BuildDlls.py --only audio")
    if "audio" in wanted:
        if not cuda_available():
            fail("AudioRT.dll needs the NVIDIA CUDA toolkit (nvcc). Install it from developer.nvidia.com/cuda-downloads, open a new prompt and run this again.")
        if not any((NATIVE / "AudioRT").rglob("*.cu")):
            fail(f"{NATIVE}\\AudioRT\\AudioRT.cu is missing.")

    print(f"SparkyEdit : {ROOT}")
    print(f"Native     : {NATIVE}")
    print(f"Output     : {LIB}")

    if "renderer" in wanted:
        generate_sparky_std()
    check_inputs()
    sync_native_src()
    # a build tree made before AudioRT existed does not know the target: configure again so CMake finds the CUDA compiler
    configure(args.reconfigure or ("audio" in wanted and not (BUILD_DIR / "AudioRT").is_dir()), args.config)

    # Build everything first, install afterwards: a compile error must not leave lib\ half updated
    manifest = load_manifest()
    new_manifest = dict(manifest)
    built: dict[str, Path] = {}
    for key in wanted:
        target = TARGETS[key]
        changed, hashes = prepare_target(target, manifest, args.force)
        built[key] = build(target, args.config, changed)
        new_manifest.update(hashes)  # remembered only after the build succeeded
        save_manifest(new_manifest)

    if "decoder" in built:
        install_decoder(built["decoder"])
    if "renderer" in built:
        install_renderer(built["renderer"], args.config)
    if "audio" in built:
        install_audio(built["audio"])
    if "audioio" in built:
        install_audio(built["audioio"])
    remove_stale()

    # Remember WHICH DLL these sources produced (its content hash). run.py compares it with the DLL that is in lib\ later: a DLL that was swapped, restored or never
    # installed no longer matches, and run.py then rebuilds it, even though the source hashes above still say "unchanged".
    renderer_lib = LIB / "diligent" / ("SceneRenderer.dll" if IS_WIN else "libSceneRenderer.so")
    decoder_lib = LIB / ("VideoDecoder.dll" if IS_WIN else "libVideoDecoder.so")
    audioio_lib = LIB / "libAudioIO.so"
    for key, path in (("renderer", renderer_lib), ("decoder", decoder_lib), ("audioio", audioio_lib)):
        if key in built and path.is_file():
            new_manifest["dll:" + path.name] = file_hash(path)
    save_manifest(new_manifest)

    print("\nDone. Rebuild / start SparkyEdit.")


if __name__ == "__main__":
    main()