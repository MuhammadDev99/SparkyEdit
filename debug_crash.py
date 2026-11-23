#!/usr/bin/env python3
"""
debug_crash.py - run SparkyEdit under cdb with full page heap and report the crash.

Put this file in the SparkyEdit project folder and run it from a normal prompt:

    python debug_crash.py
    python debug_crash.py --project "C:\\Users\\PC\\Documents\\SparkyEdit\\test2\\test2.sparky"

Then, in the app that opens, do the repro (add an effect to an image or a video).
When the app crashes (or you close it), the script prints the crash stack it found.

Everything it writes goes to a new folder  debug_runs\\<timestamp>\\  (log, script, summary).
Page heap is switched on from inside the debugger, so nothing system-wide is changed and
no administrator rights are needed. The app runs MUCH slower and uses a lot more memory.
"""
import argparse
import datetime
import os
import re
import shutil
import subprocess
import sys
import time

DEFAULT_CDB = r"C:\Program Files (x86)\Windows Kits\10\Debuggers\x64\cdb.exe"
DEFAULT_EXE = os.path.join("bin", "release", "net10.0-windows", "SparkyEdit.exe")
SYMBOL_CACHE = r"C:\symbols"

# cdb script. Notes:
#  - ed @$peb+bc ...      NtGlobalFlag: heap tail / free / parameter checking + page heap
#  - the ld:verifier.dll  hook then sets the page heap mode to 3 (full page heap)
#  - sxe ... c0000374     heap corruption detected by the heap manager: print everything, then quit
#  - sxe ... av           access violation: first chance = log a short stack and continue
#                         (.NET raises harmless ones), second chance (-c2) = the fatal one: print everything, quit
SCRIPT = r"""
ed @$peb+bc 0x02000070
sxe -c "ed verifier!AVrfDphGlobalFlags 3; g" ld:verifier.dll
sxd ibp
sxi e0434352
sxi e06d7363
.sympath srv*{symcache}*https://msdl.microsoft.com/download/symbols
.sympath+ {bindir}
sxe -c ".echo === HEAP_CORRUPTION ===; .exr -1; .ecxr; kv 40; ~*kb 25; !analyze -v; .echo === END_REPORT ===; q" c0000374
sxe -c ".echo === AV_FIRST_CHANCE ===; .exr -1; kv 20; .echo === END_AV ===; g" -c2 ".echo === AV_FATAL ===; .exr -1; .ecxr; kv 40; ~*kb 25; !analyze -v; .echo === END_REPORT ===; q" av
sxe -c ".if (@$ip >= verifier) {.if (@$ip < verifier+0x80000) {.echo === VERIFIER_STOP ===; .exr -1; kv 40; ~*kb 30; !avrf; .echo === END_REPORT ===; q} .else {g}} .else {g}" bpe
sxe -c ".echo === PROCESS_EXIT ===; .lastevent; .echo === END_EXIT ===; q" epr
g
"""

MARKERS = ("=== HEAP_CORRUPTION ===", "=== AV_FATAL ===", "=== AV_FIRST_CHANCE ===")


def find_cdb(explicit):
    if explicit:
        return explicit if os.path.isfile(explicit) else None
    found = shutil.which("cdb")
    if found:
        return found
    return DEFAULT_CDB if os.path.isfile(DEFAULT_CDB) else None


def read_text(path):
    with open(path, "rb") as f:
        data = f.read()
    return data.decode("utf-8", errors="replace").replace("\r\n", "\n").replace("\r", "\n")


def extract_blocks(text):
    """Returns (kind, block) for every report that cdb really PRINTED. The marker must be a whole line:
    cdb also echoes the command text itself (0:000> sxe -c ".echo === ..."), which must not count."""
    blocks = []
    for m in re.finditer(r"^=== (HEAP_CORRUPTION|AV_FATAL|AV_FIRST_CHANCE|VERIFIER_STOP) ===[ \t]*$", text, re.M):
        end = re.search(r"^=== END_REPORT ===[ \t]*$", text[m.end():], re.M)
        end_av = re.search(r"^=== END_AV ===[ \t]*$", text[m.end():], re.M)
        candidates = [x.start() + m.end() for x in (end, end_av) if x]
        stop = min(candidates) if candidates else min(len(text), m.end() + 12000)
        blocks.append((m.group(1), text[m.start():stop]))
    return blocks


def summarize(text):
    out = []
    pageheap = re.search(r"Page heap: pid .*", text)
    out.append(pageheap.group(0).strip() if pageheap else "Page heap: NOT CONFIRMED in the log (the run is not trustworthy)")
    blocks = extract_blocks(text)
    fatal = [b for b in blocks if b[0] in ("HEAP_CORRUPTION", "AV_FATAL", "VERIFIER_STOP")]
    first = [b for b in blocks if b[0] == "AV_FIRST_CHANCE"]
    out.append("First-chance access violations logged: %d, fatal / heap-corruption reports: %d" % (len(first), len(fatal)))
    vs = re.search(r"^VERIFIER STOP [^\n]*\n(.*?)^={10,}", text, re.M | re.S)
    if vs:
        out.append("")
        out.append("!!!! APPLICATION VERIFIER STOP (the app froze here) !!!!")
        out.append(("VERIFIER STOP " + vs.group(0)[len("VERIFIER STOP "):]).strip().rstrip("=").strip())
        if not any(b[0] == "VERIFIER_STOP" for b in blocks):
            out.append("(no stack was captured for it: cdb was left at its prompt)")
        out.append("")
    ex = re.search(r"^=== PROCESS_EXIT ===[ \t]*\n(.*?)^=== END_EXIT ===", text, re.M | re.S)
    out.append("SceneRenderer.DLL loaded: %s | d3dcompiler_47.dll loaded: %s" % (
        "yes" if re.search(r"^ModLoad:.*SceneRenderer\.DLL", text, re.M | re.I) else "NO (the renderer never started)",
        "yes" if re.search(r"^ModLoad:.*d3dcompiler_47", text, re.M | re.I) else "no"))
    if ex:
        out.append("How the process ended (from cdb):")
        out.append("  " + ex.group(1).strip().replace("\n", "\n  "))
    elif not fatal:
        out.append("The log has no process-exit record, so the debugger itself may have been stopped.")
    if not fatal:
        out.append("")
        out.append("NO CRASH WAS CAPTURED. Either the app was closed normally, or it ended on its own (see above).")
        out.append("Repeat the repro (add an effect to an image / video) and keep the app open until it dies.")
        if first:
            out.append("")
            out.append("The first-chance access violations that WERE logged (the last 3; most are harmless .NET ones):")
            for _, b in first[-3:]:
                out.append(b.strip())
        return "\n".join(out)
    kind, block = fatal[0]
    out.append("")
    out.append("######## %s ########" % kind)
    keys = ("ExceptionAddress", "ExceptionCode", "FAULTING_IP", "FAILURE_BUCKET_ID", "SYMBOL_NAME", "MODULE_NAME",
            "IMAGE_NAME", "STACK_COMMAND", "FAULTING_THREAD", "PROCESS_NAME")
    seen = set()
    for line in block.split("\n"):
        s = line.strip()
        if any(s.startswith(k) for k in keys) and s not in seen:
            seen.add(s)
            out.append("  " + s)
    out.append("")
    out.append("---- full report (also in the log file) ----")
    out.append(block.strip())
    # The writer is the first frame outside ntdll / verifier in the faulting thread's stack.
    frames = re.findall(r"^[0-9a-f`]+ [0-9a-f`]+ [0-9a-f`]+ .*?([A-Za-z0-9_.]+![^\s]+|[A-Za-z0-9_.]+\+0x[0-9a-f]+)", block, re.M)
    interesting = [f for f in frames if not re.match(r"(ntdll|verifier|KERNELBASE|vrfcore)", f, re.I)]
    if interesting:
        out.append("")
        out.append("First frames that are NOT ntdll / verifier (likely the code that wrote out of bounds):")
        for f in interesting[:6]:
            out.append("  " + f)
    return "\n".join(out)


def main():
    ap = argparse.ArgumentParser(description="Run SparkyEdit under cdb + page heap and report the crash.")
    ap.add_argument("--exe", default=None, help="path to SparkyEdit.exe (default: bin\\release\\net10.0-windows\\SparkyEdit.exe next to this script)")
    ap.add_argument("--project", default=None, help="optional .sparky project file to open")
    ap.add_argument("--cdb", default=None, help="path to cdb.exe (default: PATH, then the Windows SDK folder)")
    ap.add_argument("--no-pageheap", action="store_true", help="do not enable page heap (only catch crashes with symbols)")
    ap.add_argument("--timeout", type=int, default=0, help="stop the debugger after this many seconds (0 = wait until the app exits)")
    ap.add_argument("--no-build", action="store_true", help="do not run run.py --no-run first (it rebuilds stale native DLLs / the app, so the exe under the debugger is never an old build)")
    ap.add_argument("--summarize-only", metavar="LOGFILE", help="do not run anything; just summarize an existing cdb log")
    args = ap.parse_args()

    if args.summarize_only:
        print(summarize(read_text(args.summarize_only)))
        return 0

    here = os.path.dirname(os.path.abspath(__file__))
    if not args.no_build and not args.summarize_only:
        # The debugger starts the exe that is already on disk. Make sure it (and the native DLLs next to it) is current first.
        print("Checking / rebuilding with run.py --no-run (use --no-build to skip) ...")
        rc = subprocess.call([sys.executable, os.path.join(here, "run.py"), "--no-run"], cwd=here)
        if rc != 0:
            print("run.py failed (see above): not starting the debugger on a stale build.")
            return rc
    exe = os.path.abspath(args.exe or os.path.join(here, DEFAULT_EXE))
    if not os.path.isfile(exe):
        print("SparkyEdit.exe not found at:\n  %s\nBuild it first (dotnet build -c release) or pass --exe." % exe)
        return 2
    cdb = find_cdb(args.cdb)
    if not cdb:
        print("cdb.exe not found. Install 'Debugging Tools for Windows' (Windows SDK) or pass --cdb.")
        return 2

    run_dir = os.path.join(here, "debug_runs", datetime.datetime.now().strftime("%Y%m%d-%H%M%S"))
    os.makedirs(run_dir, exist_ok=True)
    os.makedirs(SYMBOL_CACHE, exist_ok=True)
    log_path = os.path.join(run_dir, "crash.txt")
    script_path = os.path.join(run_dir, "heap.txt")

    script = SCRIPT.replace("{symcache}", SYMBOL_CACHE).replace("{bindir}", os.path.dirname(exe))
    if args.no_pageheap:
        script = "\n".join(l for l in script.split("\n") if not l.startswith("ed @$peb") and "AVrfDphGlobalFlags" not in l)
    # ASCII, no BOM: a BOM makes cdb reject the first line.
    with open(script_path, "w", encoding="ascii", newline="\r\n") as f:
        f.write(script.strip() + "\n")

    cmd = [cdb, "-xe", "cpr", "-cf", script_path, "-logo", log_path, exe]
    if args.project:
        cmd.append(os.path.abspath(args.project))

    print("Run folder : %s" % run_dir)
    print("Debugger   : %s" % cdb)
    print("Starting SparkyEdit under cdb with full page heap. It will be slow; the first run also downloads symbols.")
    print("Do the repro now (add an effect to an image / video). Close the app or wait for the crash.\n")

    started = time.time()
    last_beat = started
    # The app's own working directory = the project folder, so SceneRenderer_crash.log lands where you expect.
    proc = subprocess.Popen(cmd, cwd=here, stdin=subprocess.PIPE)
    stop_seen = None
    try:
        while proc.poll() is None:
            time.sleep(1.0)
            now = time.time()
            if args.timeout and now - started > args.timeout:
                print("Timeout reached, stopping the debugger.")
                proc.kill()
                break
            t = read_text(log_path) if os.path.isfile(log_path) else ""
            # cdb quits itself after a report ('q'); this is only a safety net if it stays at its prompt.
            # Anchored: cdb also ECHOES the setup commands, and those contain the marker text.
            if re.search(r"^=== (END_REPORT|END_EXIT) ===[ \t]*$", t, re.M):
                time.sleep(3)
                if proc.poll() is None:
                    proc.kill()
                break
            # Fallback: a verifier stop left cdb at its prompt (the in-script handler did not run) -> type the report commands.
            if re.search(r"^VERIFIER STOP ", t, re.M) and not re.search(r"^=== VERIFIER_STOP ===[ \t]*$", t, re.M):
                stop_seen = stop_seen or now
                if now - stop_seen > 5 and proc.stdin:
                    print("  Application Verifier stopped the app; asking cdb for the stacks...")
                    try:
                        proc.stdin.write(b".echo === VERIFIER_STOP ===\r\n.exr -1\r\nkv 40\r\n~*kb 30\r\n!avrf\r\n.echo === END_REPORT ===\r\nq\r\n")
                        proc.stdin.flush()
                    except OSError:
                        pass
                    stop_seen = now + 10**6
            if now - last_beat >= 15:
                last_beat = now
                mods = re.findall(r"^ModLoad:.*[\\/]([^\\/\s]+)\s*$", t, re.M)
                print("  [%3ds] still running (page heap makes startup slow) | last module loaded: %s | first-chance AVs so far: %d" % (
                    now - started, mods[-1] if mods else "-", len(re.findall(r"^=== AV_FIRST_CHANCE ===[ \t]*$", t, re.M))))
    except KeyboardInterrupt:
        print("Interrupted, stopping the debugger.")
        proc.kill()

    time.sleep(1.0)
    if not os.path.isfile(log_path):
        print("No log was written. cdb may have failed to start (check the paths).")
        return 1
    summary = summarize(read_text(log_path))
    with open(os.path.join(run_dir, "summary.txt"), "w", encoding="utf-8") as f:
        f.write(summary + "\n")
    print("\n" + "=" * 70)
    print(summary)
    print("=" * 70)
    print("\nFull log : %s" % log_path)
    print("Summary  : %s" % os.path.join(run_dir, "summary.txt"))
    crash_log = os.path.join(here, "SceneRenderer_crash.log")
    if os.path.isfile(crash_log):
        shutil.copy2(crash_log, os.path.join(run_dir, "SceneRenderer_crash.log"))
        print("Also copied SceneRenderer_crash.log into the run folder.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
