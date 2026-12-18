#!/usr/bin/env python3
"""
vm_debug.py - Host-side SSH/SCP helper to deploy, test, and debug SparkyEdit inside a Windows 11 VM.

Usage:
    python tools/vm/vm_debug.py init --host <ip> --user <username>
    python tools/vm/vm_debug.py ping
    python tools/vm/vm_debug.py deploy [--installer dist/SparkyEdit-...-Setup-x64.exe] [--media sample.mp4 ...]
    python tools/vm/vm_debug.py install [--silent] [--per-user]
    python tools/vm/vm_debug.py selftest [--media C:\\SparkyTest\\sample.mp4]
    python tools/vm/vm_debug.py collect
    python tools/vm/vm_debug.py run "Get-Process SparkyEdit"
"""

from __future__ import annotations

import argparse
import base64
import json
import shutil
import subprocess
import sys
from datetime import datetime
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent.parent
VM_DIR = Path(__file__).resolve().parent
CONFIG_PATH = VM_DIR / "vm_config.local.json"
COLLECTED_DIR = VM_DIR / "collected"
DIST_DIR = ROOT / "dist"

DEFAULT_INSTALL_DIR = r"C:\Program Files\SparkyEdit"
GUEST_STAGE_DIR = r"C:\SparkyTest"


def say(msg: str) -> None:
    print(f"[vm_debug] {msg}", flush=True)


def fail(msg: str, code: int = 1) -> None:
    print(f"ERROR: {msg}", file=sys.stderr, flush=True)
    sys.exit(code)


def ensure_ssh_tools() -> None:
    for tool in ("ssh", "scp"):
        if not shutil.which(tool):
            fail(f"'{tool}' not found in PATH. Enable Windows OpenSSH Client or install OpenSSH.")


def load_config(args: argparse.Namespace) -> dict:
    cfg = {
        "host": None,
        "user": None,
        "port": 22,
        "install_dir": DEFAULT_INSTALL_DIR,
    }
    if CONFIG_PATH.is_file():
        try:
            saved = json.loads(CONFIG_PATH.read_text(encoding="utf-8-sig"))
            cfg.update({k: v for k, v in saved.items() if v is not None})
        except Exception as ex:
            fail(f"Failed to parse {CONFIG_PATH}: {ex}")

    if getattr(args, "host", None):
        cfg["host"] = args.host
    if getattr(args, "user", None):
        cfg["user"] = args.user
    if getattr(args, "port", None):
        cfg["port"] = args.port

    if not cfg.get("host") or not cfg.get("user"):
        fail(
            f"VM host/user not configured. Run:\n"
            f"  python tools/vm/vm_debug.py init --host <VM_IP> --user <VM_USER>\n"
            f"(or pass --host and --user)."
        )
    return cfg


def encode_ps(script: str) -> str:
    return base64.b64encode(script.encode("utf-16le")).decode("ascii")


def ssh_ps(cfg: dict, ps_script: str, check: bool = True, capture: bool = False) -> subprocess.CompletedProcess:
    ensure_ssh_tools()
    encoded = encode_ps(ps_script)
    cmd = [
        "ssh",
        "-p", str(cfg.get("port", 22)),
        "-o", "ConnectTimeout=10",
        "-o", "StrictHostKeyChecking=accept-new",
        f"{cfg['user']}@{cfg['host']}",
        "powershell", "-NoProfile", "-NonInteractive", "-EncodedCommand", encoded,
    ]
    res = subprocess.run(cmd, text=True, capture_output=capture)
    if check and res.returncode != 0:
        if capture and res.stderr:
            print(res.stderr, file=sys.stderr)
        fail(f"SSH command failed with exit code {res.returncode}", res.returncode)
    return res


def scp_to_guest(cfg: dict, local_path: Path, remote_path: str) -> None:
    ensure_ssh_tools()
    cmd = [
        "scp",
        "-P", str(cfg.get("port", 22)),
        "-o", "ConnectTimeout=10",
        "-o", "StrictHostKeyChecking=accept-new",
        str(local_path),
        f"{cfg['user']}@{cfg['host']}:{remote_path}",
    ]
    res = subprocess.run(cmd)
    if res.returncode != 0:
        fail(f"scp upload failed for {local_path} -> {remote_path}", res.returncode)


def scp_from_guest(cfg: dict, remote_path: str, local_path: Path, recursive: bool = False) -> bool:
    ensure_ssh_tools()
    cmd = [
        "scp",
        "-P", str(cfg.get("port", 22)),
        "-o", "ConnectTimeout=10",
        "-o", "StrictHostKeyChecking=accept-new",
    ]
    if recursive:
        cmd.append("-r")
    cmd.extend([f"{cfg['user']}@{cfg['host']}:{remote_path}", str(local_path)])
    res = subprocess.run(cmd, capture_output=True, text=True)
    return res.returncode == 0


def cmd_init(args: argparse.Namespace) -> None:
    cfg = {
        "host": args.host,
        "user": args.user,
        "port": args.port or 22,
        "install_dir": args.install_dir or DEFAULT_INSTALL_DIR,
    }
    CONFIG_PATH.write_text(json.dumps(cfg, indent=2) + "\n", encoding="utf-8")
    say(f"Saved VM config to {CONFIG_PATH}")

    if args.no_key:
        return

    ssh_dir = Path.home() / ".ssh"
    pub_key = None
    for name in ("id_ed25519.pub", "id_rsa.pub"):
        candidate = ssh_dir / name
        if candidate.is_file():
            pub_key = candidate.read_text(encoding="utf-8").strip()
            break

    if not pub_key:
        say("No host SSH public key found (~/.ssh/id_ed25519.pub or id_rsa.pub); skipping passwordless key install.")
        return

    say("Installing host SSH public key into guest for passwordless access (you may be prompted for VM password once)...")
    escaped_key = pub_key.replace("'", "''")
    ps = f"""
$key = '{escaped_key}'
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if ($isAdmin) {{
    $authFile = 'C:\\ProgramData\\ssh\\administrators_authorized_keys'
    New-Item -ItemType Directory -Path (Split-Path $authFile) -Force | Out-Null
    $existing = if (Test-Path $authFile) {{ Get-Content $authFile -Raw }} else {{ '' }}
    if ($existing -notlike "*$key*") {{
        Add-Content -Path $authFile -Value $key -Encoding utf8
    }}
    icacls $authFile /inheritance:r /grant "Administrators:F" /grant "SYSTEM:F" | Out-Null
}} else {{
    $sshUserDir = Join-Path $env:USERPROFILE '.ssh'
    New-Item -ItemType Directory -Path $sshUserDir -Force | Out-Null
    $authFile = Join-Path $sshUserDir 'authorized_keys'
    $existing = if (Test-Path $authFile) {{ Get-Content $authFile -Raw }} else {{ '' }}
    if ($existing -notlike "*$key*") {{
        Add-Content -Path $authFile -Value $key -Encoding utf8
    }}
}}
Write-Output "SSH key installed to $authFile"
"""
    ssh_ps(cfg, ps)


def cmd_ping(args: argparse.Namespace) -> None:
    cfg = load_config(args)
    install_dir = cfg.get("install_dir", DEFAULT_INSTALL_DIR).replace("'", "''")
    ps = f"""
$os = Get-CimInstance Win32_OperatingSystem
$gpus = (Get-CimInstance Win32_VideoController | Select-Object -ExpandProperty Name) -join ', '
$vcInstalled = Get-ItemProperty -Path 'HKLM:\\SOFTWARE\\Microsoft\\VisualStudio\\14.0\\VC\\Runtimes\\x64' -ErrorAction SilentlyContinue
$vcText = if ($vcInstalled) {{ "Installed=$($vcInstalled.Installed) Bld=$($vcInstalled.Bld) Version=$($vcInstalled.Version)" }} else {{ "Not installed" }}
$exe = Join-Path '{install_dir}' 'SparkyEdit.exe'
$exeText = if (Test-Path $exe) {{ (Get-Item $exe).VersionInfo.FileVersion }} else {{ "Not installed" }}
Write-Output "OS          : $($os.Caption) ($($os.Version))"
Write-Output "GPUs        : $gpus"
Write-Output "VC++ x64    : $vcText"
Write-Output "SparkyEdit  : $exeText ($exe)"
"""
    ssh_ps(cfg, ps)


def find_latest_installer() -> Path:
    if not DIST_DIR.is_dir():
        fail(f"No dist/ directory at {DIST_DIR}. Build the installer first with: python tools/build_installer.py")
    candidates = sorted(DIST_DIR.glob("SparkyEdit-*-Setup-x64.exe"), key=lambda p: p.stat().st_mtime, reverse=True)
    if not candidates:
        fail(f"No SparkyEdit-*-Setup-x64.exe found in {DIST_DIR}. Run: python tools/build_installer.py")
    return candidates[0]


def cmd_deploy(args: argparse.Namespace) -> None:
    cfg = load_config(args)
    installer = Path(args.installer).resolve() if args.installer else find_latest_installer()
    if not installer.is_file():
        fail(f"Installer not found: {installer}")

    ssh_ps(cfg, f"New-Item -ItemType Directory -Path '{GUEST_STAGE_DIR}' -Force | Out-Null")
    remote_installer = f"{GUEST_STAGE_DIR}/{installer.name}".replace("\\", "/")
    say(f"Uploading {installer.name} ({installer.stat().st_size / (1024 * 1024):.1f} MB) -> {GUEST_STAGE_DIR}\\{installer.name}")
    scp_to_guest(cfg, installer, remote_installer)

    for media in args.media or []:
        mp = Path(media).resolve()
        if not mp.is_file():
            fail(f"Media file not found: {mp}")
        say(f"Uploading {mp.name} -> {GUEST_STAGE_DIR}\\{mp.name}")
        scp_to_guest(cfg, mp, f"{GUEST_STAGE_DIR}/{mp.name}".replace("\\", "/"))

    say("Deploy complete.")


def cmd_install(args: argparse.Namespace) -> None:
    cfg = load_config(args)
    name_filter = args.installer_name or "SparkyEdit-*-Setup-x64.exe"
    flags = ["/NORESTART", f"/LOG={GUEST_STAGE_DIR}\\install.log"]
    if args.silent:
        flags.extend(["/VERYSILENT", "/SUPPRESSMSGBOXES"])
    if args.per_user:
        flags.append("/CURRENTUSER")
    flags_str = " ".join(flags)

    ps = f"""
$installer = Get-ChildItem -Path '{GUEST_STAGE_DIR}' -Filter '{name_filter}' | Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (-not $installer) {{
    Write-Error "No matching installer found in {GUEST_STAGE_DIR} ({name_filter})"
    exit 1
}}
Write-Output "Running: $($installer.FullName) {flags_str}"
$p = Start-Process -FilePath $installer.FullName -ArgumentList '{flags_str}' -Wait -PassThru
Write-Output "Installer exited with code: $($p.ExitCode)"
exit $p.ExitCode
"""
    ssh_ps(cfg, ps)


def cmd_selftest(args: argparse.Namespace) -> None:
    cfg = load_config(args)
    install_dir = cfg.get("install_dir", DEFAULT_INSTALL_DIR).replace("'", "''")
    tests = [
        "--scene-test",
        "--easing-test",
        "--motion-test",
        "--beat-test",
        "--recipes-test",
        "--sfx-test",
    ]
    media_arg = ""
    if args.media:
        media_escaped = args.media.replace("'", "''")
        media_arg = f"$media = '{media_escaped}'"
        tests.extend(["--decoder-test", "--preview-test"])
    else:
        media_arg = "$media = $null"

    tests_ps = ", ".join(f"'{t}'" for t in tests)
    ps = f"""
$exe = Join-Path '{install_dir}' 'SparkyEdit.exe'
if (-not (Test-Path $exe)) {{
    Write-Error "SparkyEdit.exe not found at $exe"
    exit 1
}}
{media_arg}
$failed = 0
foreach ($flag in @({tests_ps})) {{
    $argList = if ($flag -in @('--decoder-test', '--preview-test') -and $media) {{ @($flag, $media) }} else {{ @($flag) }}
    Write-Host "=== Running $flag ==="
    & $exe @argList
    $rc = $LASTEXITCODE
    if ($rc -eq 0) {{
        Write-Host "PASS: $flag (exit 0)" -ForegroundColor Green
    }} else {{
        Write-Host "FAIL: $flag (exit $rc)" -ForegroundColor Red
        $failed++
    }}
}}
exit $failed
"""
    ssh_ps(cfg, ps)


def cmd_collect(args: argparse.Namespace) -> None:
    cfg = load_config(args)
    install_dir = cfg.get("install_dir", DEFAULT_INSTALL_DIR).replace("'", "''")
    stamp = datetime.now().strftime("%Y%m%d_%H%M%S")
    out_dir = Path(args.out).resolve() if args.out else (COLLECTED_DIR / stamp)
    out_dir.mkdir(parents=True, exist_ok=True)
    dumps_dir = out_dir / "dumps"
    logs_dir = out_dir / "appdata_logs"
    dumps_dir.mkdir(exist_ok=True)
    logs_dir.mkdir(exist_ok=True)

    say(f"Collecting diagnostics into {out_dir} ...")

    diag_ps = f"""
$os = Get-CimInstance Win32_OperatingSystem
$gpus = Get-CimInstance Win32_VideoController | Select-Object Name, DriverVersion, Status
$vc = Get-ItemProperty -Path 'HKLM:\\SOFTWARE\\Microsoft\\VisualStudio\\14.0\\VC\\Runtimes\\x64' -ErrorAction SilentlyContinue
Write-Output "=== OS ==="
Write-Output "$($os.Caption) $($os.Version) Build $($os.BuildNumber)"
Write-Output "`n=== GPUs ==="
$gpus | Format-Table -AutoSize | Out-String
Write-Output "=== VC++ x64 Runtime ==="
if ($vc) {{ $vc | Select-Object Installed, Bld, Version | Format-List | Out-String }} else {{ "Not installed`n" }}
Write-Output "=== Install Directory ({install_dir}) ==="
if (Test-Path '{install_dir}') {{
    Get-ChildItem '{install_dir}' -Depth 1 | Select-Object Name, Length, LastWriteTime | Format-Table -AutoSize | Out-String
}} else {{
    "Not found`n"
}}
"""
    diag_res = ssh_ps(cfg, diag_ps, check=False, capture=True)
    (out_dir / "diagnostics.txt").write_text((diag_res.stdout or "") + (diag_res.stderr or ""), encoding="utf-8")

    ev_ps = """
Get-WinEvent -FilterHashtable @{LogName='Application'; Level=1,2,3} -MaxEvents 40 -ErrorAction SilentlyContinue |
    Select-Object TimeCreated, Id, LevelDisplayName, ProviderName, Message |
    Format-List | Out-String -Width 240
"""
    ev_res = ssh_ps(cfg, ev_ps, check=False, capture=True)
    (out_dir / "eventlog.txt").write_text((ev_res.stdout or "") + (ev_res.stderr or ""), encoding="utf-8")

    # Stage SparkyEdit logs (excluding large model/cache dirs) on guest and copy via scp
    stage_ps = f"""
$stage = '{GUEST_STAGE_DIR}\\collected_stage'
if (Test-Path $stage) {{ Remove-Item $stage -Recurse -Force }}
New-Item -ItemType Directory -Path $stage -Force | Out-Null
$localSparky = Join-Path $env:LOCALAPPDATA 'SparkyEdit'
if (Test-Path $localSparky) {{
    Get-ChildItem -Path $localSparky -Recurse -File -Include *.log,*.txt,*.json -ErrorAction SilentlyContinue |
        Where-Object {{ $_.FullName -notmatch '\\\\(models|cache|weights|python|venv)\\\\' -and $_.Length -lt 20MB }} |
        ForEach-Object {{
            $rel = $_.FullName.Substring($localSparky.Length).TrimStart('\\')
            $dest = Join-Path $stage $rel
            New-Item -ItemType Directory -Path (Split-Path $dest) -Force | Out-Null
            Copy-Item $_.FullName $dest -Force
        }}
}}
if (Test-Path '{GUEST_STAGE_DIR}\\install.log') {{
    Copy-Item '{GUEST_STAGE_DIR}\\install.log' (Join-Path $stage 'install.log') -Force
}}
$dmpCount = (Get-ChildItem 'C:\\CrashDumps\\*.dmp' -ErrorAction SilentlyContinue | Measure-Object).Count
Write-Output "Staged logs; CrashDumps=$dmpCount"
"""
    ssh_ps(cfg, stage_ps, check=False)
    scp_from_guest(cfg, f"{GUEST_STAGE_DIR}/collected_stage/*", logs_dir, recursive=True)
    scp_from_guest(cfg, "C:/CrashDumps/*.dmp", dumps_dir, recursive=False)

    dmp_files = list(dumps_dir.glob("*.dmp"))
    log_files = [p for p in logs_dir.rglob("*") if p.is_file()]
    say(f"Done! Saved diagnostics.txt, eventlog.txt, {len(log_files)} log/config file(s), and {len(dmp_files)} crash dump(s) in:\n  {out_dir}")


def cmd_run(args: argparse.Namespace) -> None:
    cfg = load_config(args)
    command = " ".join(args.command)
    ssh_ps(cfg, command, check=False)


def build_parser() -> argparse.ArgumentParser:
    p = argparse.ArgumentParser(description="SparkyEdit Windows 11 VM debug helper (SSH/SCP).")
    p.add_argument("--host", help="Override VM IP/hostname")
    p.add_argument("--user", help="Override VM username")
    p.add_argument("--port", type=int, help="Override SSH port (default 22)")

    sub = p.add_subparsers(dest="subcommand", required=True)

    p_init = sub.add_parser("init", help="Save VM connection settings and optionally install SSH public key.")
    p_init.add_argument("--host", required=True, help="VM IP address or hostname")
    p_init.add_argument("--user", required=True, help="VM Windows username")
    p_init.add_argument("--port", type=int, default=22, help="SSH port (default 22)")
    p_init.add_argument("--install-dir", help=f"Installed SparkyEdit folder (default: {DEFAULT_INSTALL_DIR})")
    p_init.add_argument("--no-key", action="store_true", help="Skip installing host SSH public key")
    p_init.set_defaults(func=cmd_init)

    p_ping = sub.add_parser("ping", help="Verify SSH connectivity and print guest OS, GPU, VC++ runtime, and SparkyEdit version.")
    p_ping.set_defaults(func=cmd_ping)

    p_deploy = sub.add_parser("deploy", help="Upload installer (and optional test media) to C:\\SparkyTest\\ in the VM.")
    p_deploy.add_argument("--installer", help="Path to SparkyEdit-*-Setup-x64.exe (defaults to newest in dist/)")
    p_deploy.add_argument("--media", nargs="*", help="Optional test media files to copy into C:\\SparkyTest\\")
    p_deploy.set_defaults(func=cmd_deploy)

    p_install = sub.add_parser("install", help="Run the deployed installer inside the VM.")
    p_install.add_argument("--installer-name", help="Installer filename pattern in C:\\SparkyTest\\")
    p_install.add_argument("--silent", action="store_true", help="Run Inno Setup with /VERYSILENT /SUPPRESSMSGBOXES")
    p_install.add_argument("--per-user", action="store_true", help="Pass /CURRENTUSER to installer")
    p_install.set_defaults(func=cmd_install)

    p_selftest = sub.add_parser("selftest", help="Run SparkyEdit.exe built-in self-tests inside the VM.")
    p_selftest.add_argument("--media", help="Guest path to a sample video file for --decoder-test and --preview-test")
    p_selftest.set_defaults(func=cmd_selftest)

    p_collect = sub.add_parser("collect", help="Pull logs, Event Viewer errors, and crash dumps from the VM.")
    p_collect.add_argument("--out", help="Output directory (defaults to tools/vm/collected/<timestamp>)")
    p_collect.set_defaults(func=cmd_collect)

    p_run = sub.add_parser("run", help="Run an arbitrary PowerShell command inside the VM.")
    p_run.add_argument("command", nargs="+", help="PowerShell command to run")
    p_run.set_defaults(func=cmd_run)

    return p


def main() -> None:
    parser = build_parser()
    args = parser.parse_args()
    args.func(args)


if __name__ == "__main__":
    main()
