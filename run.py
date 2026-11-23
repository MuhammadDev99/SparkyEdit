#!/usr/bin/env python3
"""
Build and start SparkyEdit.

    python run.py                 build (incremental), check, start
    python run.py --force-build   close a running SparkyEdit, delete obj\\, rebuild everything from scratch, check, start
    python run.py --no-run        only build and check
    python run.py --config Debug  another configuration (default: Release)
    python run.py --skip-native   do not check / rebuild the native DLLs (lib\\*.dll)

Before the .NET build it compares Native\\SceneRenderer and Native\\VideoDecoder with what the DLLs in lib\\ were built from (the hashes BuildDlls.py keeps) and runs
BuildDlls.py for the one that changed, so a fix in the C++ code can never be left out of the exe you start. It also checks that the DLL in lib\\ IS the one the last build
produced (content hash; if not, it rebuilds with --force), and after the .NET build it makes every DLL next to the exe identical (by content) to lib\\.

It never starts an exe that was not just built: if the build fails, it stops and shows the errors.
After the build it prints the time of SparkyEdit.dll and whether it contains the clear-matte build marker
(the string the Rotoscoping panel writes to the log at startup), so you can tell a stale exe from a fresh one.
"""

import argparse
import datetime
import os
import shutil
import subprocess
import sys
import time

ROOT = os.path.dirname(os.path.abspath(__file__))
PROJECT = os.path.join(ROOT, "SparkyEdit.csproj")
FRAMEWORK = "net10.0-windows"
EXE_NAME = "SparkyEdit.exe"
DLL_NAME = "SparkyEdit.dll"
MARKER = "clear-matte v6"  # written to the SparkyLogger by RotoPanelControl at startup


def say(msg):
    print(f"[run.py] {msg}", flush=True)


def find_output_dir(config):
    """bin\\<config>\\<framework> (the folder name is matched without regard to upper / lower case)."""
    bin_dir = os.path.join(ROOT, "bin")
    if not os.path.isdir(bin_dir):
        return None
    for cfg in os.listdir(bin_dir):
        if cfg.lower() != config.lower():
            continue
        cfg_dir = os.path.join(bin_dir, cfg)
        for fw in os.listdir(cfg_dir):
            if fw.lower() == FRAMEWORK.lower():
                return os.path.join(cfg_dir, fw)
    return None


def kill_running():
    if os.name != "nt":
        return
    result = subprocess.run(["taskkill", "/F", "/IM", EXE_NAME], capture_output=True, text=True)
    if result.returncode == 0:
        say(f"closed a running {EXE_NAME}")
        time.sleep(1.0)  # let Windows release the files


def remove_dir(path):
    if not os.path.isdir(path):
        return
    for attempt in range(5):
        try:
            shutil.rmtree(path)
            say(f"deleted {os.path.relpath(path, ROOT)}")
            return
        except OSError as ex:
            if attempt == 4:
                say(f"could not delete {path}: {ex}")
                say("Something still uses these files (is SparkyEdit or Visual Studio running it?). Close it and try again.")
                sys.exit(1)
            time.sleep(1.0)


def stale_native_targets():
    """Native DLLs (renderer, decoder) that must be rebuilt, as {key: force}. A DLL is stale when
      - it is missing from lib\\                                                   -> normal rebuild
      - a source file differs from what the last build used (content hash)         -> normal rebuild
      - the DLL in lib\\ is not the one the last build produced (its hash is not the recorded one,
        or nothing was recorded: swapped / restored / unzipped over / built by an older BuildDlls.py)
                                                                                    -> FORCED rebuild (the objects cannot be trusted either)"""
    sys.path.insert(0, ROOT)
    try:
        import BuildDlls as bd
    except Exception as ex:
        say(f"could not check the native DLLs ({ex})")
        return {}
    finally:
        sys.path.remove(ROOT)
    manifest = bd.load_manifest()
    stale = {}
    for key, dll in (("renderer", "SceneRenderer.dll"), ("decoder", "VideoDecoder.dll")):
        target = bd.TARGETS[key]
        if not os.path.isdir(os.path.join(str(bd.NATIVE), target)):
            continue
        installed = [p for p in bd.LIB.rglob("*.dll") if p.name.lower() == dll.lower()]
        changed = [k for k, h in ((bd.key_of(p), bd.file_hash(p)) for p in bd.target_sources(target)) if manifest.get(k) != h]
        if not installed:
            say(f"native {target}: {dll} is missing from lib")
            stale[key] = False
        elif changed:
            say(f"native {target}: {len(changed)} source file(s) changed since {dll} was built")
            stale[key] = False
        else:
            recorded = manifest.get("dll:" + dll)
            actual = bd.file_hash(installed[0])
            if recorded is None:
                say(f"native {target}: no record that lib\\{os.path.relpath(installed[0], bd.LIB)} was built from these sources: rebuilding it once, from scratch")
                stale[key] = True
            elif recorded != actual:
                say(f"native {target}: lib\\{os.path.relpath(installed[0], bd.LIB)} is not the DLL the last build produced (different content): rebuilding from scratch")
                stale[key] = True
            else:
                say(f"native {target}: up to date")
    return stale


def build_native(stale):
    for key, force in stale.items():
        cmd = [sys.executable, os.path.join(ROOT, "BuildDlls.py"), "--only", key] + (["--force"] if force else [])
        say("running: " + " ".join(os.path.basename(c) if i < 2 else c for i, c in enumerate(cmd)))
        result = subprocess.run(cmd, cwd=ROOT)
        if result.returncode != 0:
            say(f"BuildDlls.py --only {key} FAILED (see above). Nothing was started: an old {key} DLL would run without your C++ changes. Fix it or use --skip-native.")
            sys.exit(result.returncode)


def sync_output_dlls(out_dir):
    """The csproj copies lib\\*.dll next to the exe with PreserveNewest, which compares DATES: an older-built DLL with a newer date (or an exe folder that was copied around)
    is never replaced. So after the .NET build every DLL of lib\\ is compared BY CONTENT with the one next to the exe and copied over when it differs."""
    lib = os.path.join(ROOT, "lib")
    if not os.path.isdir(lib):
        return
    sys.path.insert(0, ROOT)
    try:
        import BuildDlls as bd
    except Exception as ex:
        say(f"could not compare lib with the output folder ({ex})")
        return
    finally:
        sys.path.remove(ROOT)
    skip = {"ffmpeg-tools"}  # lives in its own sub folder of the output
    fixed = 0
    for root, dirs, files in os.walk(lib):
        dirs[:] = [d for d in dirs if d not in skip]
        for name in files:
            if not name.lower().endswith(".dll"):
                continue
            src, dst = os.path.join(root, name), os.path.join(out_dir, name)
            if not os.path.isfile(dst):
                continue  # the build decides what goes there; only wrong content is fixed here
            if os.path.getsize(src) == os.path.getsize(dst) and bd.file_hash(src) == bd.file_hash(dst):
                continue
            try:
                shutil.copy2(src, dst)
                say(f"{name}: the copy next to the exe differed from lib (old DLL kept by the date-based copy): replaced")
                fixed += 1
            except OSError as ex:
                say(f"ERROR: could not replace {dst}: {ex}. Close SparkyEdit and run again.")
                sys.exit(1)
    if not fixed:
        say("DLLs next to the exe match lib (by content)")


# Text only a SceneRenderer.dll built AFTER the "async shader compilation on the device is opt-in" hotfix (docs/stage8-async-pipelines.md) contains.
# An older one asks the GPU device for async shader compilation at startup, which crashes (0xC0000005 in SR_CreateD3D12Shared / d3dcompiler_47, or heap corruption in SR_EndFrame).
HOTFIX_MARKER = b"the device was created without async shader compilation"


def check_native_fresh(out_dir):
    if os.environ.get("SPARKYEDIT_FX_ASYNC_DEVICE", "0") not in ("", "0"):
        say("WARNING: the environment variable SPARKYEDIT_FX_ASYNC_DEVICE is set to " + os.environ["SPARKYEDIT_FX_ASYNC_DEVICE"] + ": it switches async shader compilation ON, which is known to crash at startup. Remove it (PowerShell: Remove-Item Env:SPARKYEDIT_FX_ASYNC_DEVICE).")
    for path in (os.path.join(out_dir, "SceneRenderer.dll"), os.path.join(ROOT, "lib", "diligent", "SceneRenderer.dll")):
        if not os.path.isfile(path):
            continue
        with open(path, "rb") as f:
            fresh = HOTFIX_MARKER in f.read()
        say(f"{os.path.relpath(path, ROOT)}: {'has' if fresh else 'is MISSING'} the async-device hotfix" + ("" if fresh else "  <- STALE native DLL. Run:  python BuildDlls.py --only renderer --force   then  python run.py --force-build"))


def build(config, force):
    cmd = ["dotnet", "build", PROJECT, "-c", config, "-nologo", "-clp:ErrorsOnly;Summary"]
    if force:
        cmd.append("--no-incremental")
    say("running: " + " ".join(cmd))
    started = time.time()
    try:
        result = subprocess.run(cmd, cwd=ROOT)
    except FileNotFoundError:
        say("'dotnet' was not found. Install the .NET SDK (10) or open a terminal where 'dotnet' works.")
        sys.exit(1)
    if result.returncode != 0:
        say("BUILD FAILED (see the errors above). Nothing was started.")
        sys.exit(result.returncode)
    say(f"build finished in {time.time() - started:.1f} s")


def check_output(config, build_started):
    out_dir = find_output_dir(config)
    if out_dir is None:
        say(f"build succeeded, but bin\\{config}\\{FRAMEWORK} was not found. Look where your project writes its output.")
        sys.exit(1)

    exe = os.path.join(out_dir, EXE_NAME)
    dll = os.path.join(out_dir, DLL_NAME)
    if not os.path.isfile(exe):
        say(f"{exe} does not exist after the build.")
        sys.exit(1)

    probe = dll if os.path.isfile(dll) else exe
    stamp = datetime.datetime.fromtimestamp(os.path.getmtime(probe))
    say(f"output: {out_dir}")
    say(f"{os.path.basename(probe)} last written: {stamp:%Y-%m-%d %H:%M:%S}")
    if os.path.getmtime(probe) < build_started - 2:
        say("WARNING: that file is OLDER than this build. The compiler did not write a new one - check the build output.")

    with open(probe, "rb") as f:
        data = f.read()
    if MARKER.encode("utf-16-le") in data or MARKER.encode("utf-8") in data:
        say(f"binary contains the build marker '{MARKER}': YES")
    else:
        say(f"binary contains the build marker '{MARKER}': NO  (this build does not have the clear-matte changes)")
    return exe


def main():
    parser = argparse.ArgumentParser(description="Build and start SparkyEdit.")
    parser.add_argument("--force-build", action="store_true",
                        help="close a running SparkyEdit, delete obj, rebuild everything from scratch")
    parser.add_argument("--config", default="Release", help="build configuration (default: Release)")
    parser.add_argument("--no-run", action="store_true", help="build and check only, do not start the program")
    parser.add_argument("--skip-native", action="store_true", help="do not check / rebuild the native DLLs (SceneRenderer.dll, VideoDecoder.dll) first")
    parser.add_argument("--keep-running", action="store_true",
                        help="do not close a running SparkyEdit first (the build then usually fails on a locked exe)")
    args = parser.parse_args()

    if not os.path.isfile(PROJECT):
        say(f"{PROJECT} not found. Put run.py in the folder of SparkyEdit.csproj.")
        sys.exit(1)

    if not args.keep_running:
        kill_running()

    if args.force_build:
        # obj holds only intermediate build files. bin is left alone: it can hold files the program wrote next to the exe.
        remove_dir(os.path.join(ROOT, "obj"))

    if not args.skip_native:
        build_native(stale_native_targets())

    build_started = time.time()
    build(args.config, args.force_build)
    exe = check_output(args.config, build_started)
    if not args.skip_native:
        sync_output_dlls(os.path.dirname(exe))
    check_native_fresh(os.path.dirname(exe))

    if args.no_run:
        return
    say(f"starting {exe}")
    subprocess.Popen([exe], cwd=os.path.dirname(exe))


if __name__ == "__main__":
    main()
