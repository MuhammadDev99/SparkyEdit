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
import re
import shutil
import subprocess
import sys
import time

IS_WIN = sys.platform == "win32"
ROOT = os.path.dirname(os.path.abspath(__file__))
_REDIRECTED_FROM = None


def _resolve_drive_root(root):
    """Redirect a Windows drive root (e.g. Z:\\) to C:\\SparkyEdit if it is a symlink to the same directory."""
    global _REDIRECTED_FROM
    if not IS_WIN or os.path.splitdrive(root)[1] not in ("\\", "/"):
        return root
    alt = r"C:\SparkyEdit"
    if not os.path.isfile(os.path.join(alt, "SparkyEdit.csproj")):
        return root
    same = False
    try:
        same = os.path.samefile(root, alt)
    except OSError:
        if os.path.islink(alt):
            try:
                target = os.readlink(alt)
                if target.startswith("\\\\?\\"):
                    target = target[4:]
                same = os.path.normcase(os.path.abspath(target)) == os.path.normcase(os.path.abspath(root))
            except OSError:
                same = False
    if same:
        _REDIRECTED_FROM = root
        return alt
    return root


ROOT = _resolve_drive_root(ROOT)
PROJECT = os.path.join(ROOT, "SparkyEdit.csproj")
FRAMEWORK = "net10.0-windows" if IS_WIN else "net10.0"
EXE_NAME = "SparkyEdit.exe" if IS_WIN else "SparkyEdit"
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
    pairs = [("renderer", "SceneRenderer.dll"), ("decoder", "VideoDecoder.dll")] if IS_WIN else [
        ("renderer", "libSceneRenderer.so"), ("decoder", "libVideoDecoder.so"), ("audioio", "libAudioIO.so")
    ]
    lib_ext = ".dll" if IS_WIN else ".so"
    for key, dll in pairs:
        target = bd.TARGETS[key]
        if not os.path.isdir(os.path.join(str(bd.NATIVE), target)):
            continue
        installed = [p for p in bd.LIB.rglob(f"*{lib_ext}") if p.name.lower() == dll.lower()]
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
            low = name.lower()
            if IS_WIN and not low.endswith(".dll"):
                continue
            if not IS_WIN and ".so" not in low:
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
    renderer_name = "SceneRenderer.dll" if IS_WIN else "libSceneRenderer.so"
    for path in (os.path.join(out_dir, renderer_name), os.path.join(ROOT, "lib", "diligent", renderer_name)):
        if not os.path.isfile(path):
            continue
        with open(path, "rb") as f:
            fresh = HOTFIX_MARKER in f.read()
        say(f"{os.path.relpath(path, ROOT)}: {'has' if fresh else 'is MISSING'} the async-device hotfix" + ("" if fresh else "  <- STALE native DLL. Run:  python BuildDlls.py --only renderer --force   then  python run.py --force-build"))


_TRANSIENT_IO_RE = re.compile(r"error CS1504: Source file '([^']+)' could not be opened -- Error performing inpage operation", re.IGNORECASE)
MAX_IO_RETRIES = 3


def _run_dotnet_build(cmd):
    """Run the build, echo its output live, and return (exit code, whole output)."""
    proc = subprocess.Popen(cmd, cwd=ROOT, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, errors="replace")
    lines = []
    for line in proc.stdout:
        sys.stdout.write(line)
        sys.stdout.flush()
        lines.append(line)
    proc.wait()
    return proc.returncode, "".join(lines)


def _recover_from_io_error(files):
    """csc memory-maps its sources. Over a VirtIO-FS share (Z:\\) that sometimes fails with STATUS_IN_PAGE_ERROR ("Error performing inpage operation")
    although the file is fine. Stop the long-lived compiler servers (they can keep a broken mapping) and read the files once with normal I/O to warm the share."""
    subprocess.run(["dotnet", "build-server", "shutdown"], cwd=ROOT, capture_output=True, text=True)
    for path in files:
        try:
            with open(path, "rb") as f:
                size = len(f.read())
            say(f"re-read {os.path.relpath(path, ROOT)} normally ({size} bytes): readable")
        except OSError as ex:
            say(f"ERROR: {path} cannot be read even with normal I/O ({ex}). This is not transient: check the file and the share on the host.")
            sys.exit(1)
    time.sleep(1.0)


def build(config, force):
    cmd = ["dotnet", "build", PROJECT, "-c", config, "-nologo", "-clp:ErrorsOnly;Summary"]
    if force:
        cmd.append("--no-incremental")
    say("running: " + " ".join(cmd))
    started = time.time()
    for attempt in range(MAX_IO_RETRIES + 1):
        try:
            code, output = _run_dotnet_build(cmd)
        except FileNotFoundError:
            say("'dotnet' was not found. Install the .NET SDK (10) or open a terminal where 'dotnet' works.")
            sys.exit(1)
        if code == 0:
            break
        files = sorted({m.group(1) for m in _TRANSIENT_IO_RE.finditer(output)})
        only_io_errors = bool(files) and not re.search(r"error (?!CS1504)\w+:", output)
        if only_io_errors and attempt < MAX_IO_RETRIES:
            say(f"the only error is a transient I/O failure reading {len(files)} source file(s) over the shared drive: retrying ({attempt + 1}/{MAX_IO_RETRIES})")
            _recover_from_io_error(files)
            continue
        say("BUILD FAILED (see the errors above). Nothing was started.")
        if files:
            say("The failure is an I/O error on the shared drive, not a code error. If it keeps happening, build from a local copy of the project (as BuildDlls.py does for Native\\).")
        sys.exit(code)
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


def _guess_gui_env(env):
    """Started from a shell without a desktop session (an AI agent, ssh): point at the running Linux desktop so the window opens there."""
    if IS_WIN or env.get("DISPLAY") or env.get("WAYLAND_DISPLAY"):
        return env
    env = dict(env)
    uid = os.getuid()
    env.setdefault("XDG_RUNTIME_DIR", f"/run/user/{uid}")
    env["DISPLAY"] = ":0"
    try:
        ps = subprocess.run(["ps", "-eo", "args"], capture_output=True, text=True).stdout
        for line in ps.splitlines():
            if "Xwayland" in line and "-auth" in line:
                parts = line.split()
                env["XAUTHORITY"] = parts[parts.index("-auth") + 1]
                break
    except (OSError, ValueError, IndexError):
        pass
    if os.path.exists(f"/run/user/{uid}/wayland-0"):
        env["WAYLAND_DISPLAY"] = "wayland-0"
    return env


def gpu_shim_env(env):
    """Linux: libnvcuvid (driver 570+) fails EVERY NVDEC call with CUDA_ERROR_NO_DEVICE when another NVIDIA card is attached that this user cannot open (e.g. a second GPU
    reserved for VFIO / AI work with /dev/nvidiaN restricted to a group): the editor then silently decodes on the CPU. tools/only_gpu/only_gpu.c is an LD_PRELOAD shim that hides
    such cards from the NVIDIA user-space stack. It is only applied when a card like that exists, so other machines are untouched."""
    if IS_WIN or not sys.platform.startswith("linux"):
        return env
    import glob
    nodes = [n for n in glob.glob("/dev/nvidia[0-9]*")]
    if all(os.access(n, os.R_OK | os.W_OK) for n in nodes):
        return env
    src = os.path.join(ROOT, "tools", "only_gpu", "only_gpu.c")
    out = os.path.join(ROOT, "lib", "only_gpu.so")
    if not os.path.isfile(src):
        return env
    if not os.path.isfile(out) or os.path.getmtime(out) < os.path.getmtime(src):
        gcc = shutil.which("gcc") or shutil.which("cc")
        if not gcc:
            say("an NVIDIA card this user cannot open is attached and no C compiler was found to build tools/only_gpu: NVDEC will probably fail")
            return env
        r = subprocess.run([gcc, "-O2", "-shared", "-fPIC", src, "-o", out, "-ldl"], capture_output=True, text=True)
        if r.returncode != 0:
            say("building tools/only_gpu failed: " + r.stderr.strip())
            return env
    env = dict(env)
    env["LD_PRELOAD"] = out + (":" + env["LD_PRELOAD"] if env.get("LD_PRELOAD") else "")
    say("an NVIDIA card this user cannot open is attached: preloading lib/only_gpu.so so NVDEC works")
    return env


def run_autotest(exe, args):
    """Start the editor on a project with the dev harness switched on and wait for it to write its report and exit."""
    if args.project is None:
        # The default is a project made just for this test, so every run measures the same thing:
        #   resize: one still picture, nothing playing (tools/make_resize_project.py)
        #   scrub:  one synthetic 1080p60 H.264 video, made with ffmpeg (tools/make_scrub_project.py)
        sys.path.insert(0, os.path.join(ROOT, "tools"))
        if args.autotest == "scrub":
            import make_scrub_project
            args.project = make_scrub_project.make_project(os.path.join(ROOT, "devout", "_scrub_project"))
        else:
            import make_resize_project
            args.project = make_resize_project.make_project(os.path.join(ROOT, "devout", "_project"))
    if not os.path.isfile(args.project):
        say(f"project not found: {args.project} (use --project)")
        return 1
    key = args.autotest
    env = gpu_shim_env(_guess_gui_env({**os.environ, "SPARKYEDIT_DEV": "1", "SPARKYEDIT_DEV_AUTORUN": key, "SPARKYEDIT_DEV_AUTORUN_DELAY": str(args.autotest_delay)}))
    if not env.get("DOTNET_ROOT"):
        dotnet = shutil.which("dotnet")
        if dotnet:
            env["DOTNET_ROOT"] = os.path.dirname(os.path.realpath(dotnet))
    out = os.path.join(ROOT, "devout", key)
    say(f"autotest '{key}' on {args.project} (DISPLAY={env.get('DISPLAY')}) ...")
    started = time.time()
    try:
        result = subprocess.run([exe, args.project], cwd=os.path.dirname(exe), env=env, timeout=240)
    except subprocess.TimeoutExpired:
        say("the autotest did not finish within 240 s")
        return 1
    report = os.path.join(out, "report.txt")
    # The editor ends itself right after writing the report (the exit code means nothing), so a report newer than the start is the success signal
    if not os.path.isfile(report) or os.path.getmtime(report) < started:
        say(f"autotest FAILED (exit code {result.returncode}); no fresh report in {out}")
        return 1
    say(f"autotest done, files in {out}")
    with open(report, encoding="utf-8") as f:
        print(f.read())
    return 0


def main():
    parser = argparse.ArgumentParser(description="Build and start SparkyEdit.")
    parser.add_argument("--force-build", action="store_true",
                        help="close a running SparkyEdit, delete obj, rebuild everything from scratch")
    parser.add_argument("--config", default="Release", help="build configuration (default: Release)")
    parser.add_argument("--no-run", action="store_true", help="build and check only, do not start the program")
    parser.add_argument("--skip-native", action="store_true", help="do not check / rebuild the native DLLs (SceneRenderer.dll, VideoDecoder.dll) first")
    parser.add_argument("--keep-running", action="store_true",
                        help="do not close a running SparkyEdit first (the build then usually fails on a locked exe)")
    parser.add_argument("--autotest", metavar="KEY", default=None,
                        help="dev harness: start on a project, run the dev benchmark KEY (e.g. resize) by itself, write devout/KEY/ (report.txt, chart.png, recording_N.jpg), exit")
    parser.add_argument("--project", default=None,
                        help="project the --autotest run opens (default: devout/_project/resize-test.sparky made by tools/make_resize_project.py, or for --autotest scrub devout/_scrub_project/scrub-test.sparky made by tools/make_scrub_project.py)")
    parser.add_argument("--autotest-delay", default="8", help="seconds the --autotest run waits for the project and the viewer before it starts (default 8)")
    args = parser.parse_args()

    if _REDIRECTED_FROM:
        say(f"using {ROOT} instead of drive root {_REDIRECTED_FROM} (MSBuild globbing fails at a VirtIO-FS drive root)")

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
    if args.autotest:
        sys.exit(run_autotest(exe, args))
    say(f"starting {exe}")
    # SPARKYEDIT_DEV=1 shows the dev panel (Dev/DevPanel) in the top bar. The shipped binary is started without it.
    subprocess.Popen([exe], cwd=os.path.dirname(exe), env=gpu_shim_env({**os.environ, "SPARKYEDIT_DEV": "1"}))


if __name__ == "__main__":
    main()
