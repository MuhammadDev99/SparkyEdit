#!/usr/bin/env python3
"""
publish_release.py - Human-in-the-loop release pipeline for SparkyEdit.

Automates the repetitive release work (AI index regen, git commit/push, Linux AppImage
build, Windows win11 VM installer build, VPS upload + SHA-256 verification + Postgres
update + live HTTPS check, GitHub Release creation + asset upload, and Discord
#changelog post) while requiring explicit version and human-written release notes.

Examples:
    # Preview a full release without changing anything
    python3 tools/publish_release.py --version 1.2.1 --changelog "- Fixed ..." --dry-run

    # Full release (Linux + Windows + GitHub + sparkyedit.com + Discord)
    python3 tools/publish_release.py --version 1.2.1 --notes-file notes.md

    # Push code changes only (no release binaries)
    python3 tools/publish_release.py --repo-only --commit-message "Improve shader cache"

    # Build binaries only without pushing or publishing
    python3 tools/publish_release.py --version 1.2.1 --build-only

    # Reuse already-built binaries in dist/
    python3 tools/publish_release.py --version 1.2.1 --changelog "- Fixed ..." --skip-build
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import shlex
import subprocess
import sys
import time
import urllib.error
import urllib.request
from dataclasses import dataclass
from pathlib import Path
from typing import Dict, List, Optional

ROOT = Path(__file__).resolve().parent.parent
DIST_DIR = ROOT / "dist"
DEFAULT_SSH_HOST = "SparkyEditVPS"
DEFAULT_WIN_HOST = "win11"
DEFAULT_VM_NAME = "win11"
DEFAULT_GITHUB_REPO = "MuhammadDev99/SparkyEdit"
DEFAULT_WEBSITE_URL = "https://sparkyedit.com"
DEFAULT_YOUTUBE_URL = "https://www.youtube.com/@SparkyEditOfficial"
DEFAULT_DISCORD_INVITE = "https://discord.gg/TdQW9dKHaT"
DEFAULT_DISCORD_CHANGELOG_CHANNEL = "1582768389573705883"

SEMVER_RE = re.compile(r"^\d+\.\d+\.\d+(-[A-Za-z0-9.-]+)?$")
PLACEHOLDER_RE = re.compile(r"^(todo|tbd|wip|placeholder|\.\.\.|-)$", re.IGNORECASE)


@dataclass
class Artifact:
    platform: str
    path: Path
    size: int
    sha256: str

    @property
    def file_name(self) -> str:
        return self.path.name

    @property
    def download_url(self) -> str:
        return f"{DEFAULT_WEBSITE_URL}/downloads/{self.file_name}"


def log(section: str, msg: str) -> None:
    print(f"[{section}] {msg}", flush=True)


def run(cmd: List[str], *, cwd: Optional[Path] = None, env: Optional[Dict[str, str]] = None, check: bool = True, capture: bool = False) -> subprocess.CompletedProcess:
    full_env = os.environ.copy()
    if env:
        full_env.update(env)
    return subprocess.run(
        cmd,
        cwd=str(cwd) if cwd else None,
        env=full_env,
        check=check,
        text=True,
        stdout=subprocess.PIPE if capture else None,
        stderr=subprocess.PIPE if capture else None,
    )


def compute_sha256(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        for chunk in iter(lambda: f.read(1024 * 1024), b""):
            h.update(chunk)
    return h.hexdigest()


def load_env_file(path: Path) -> Dict[str, str]:
    values: Dict[str, str] = {}
    if not path.is_file():
        return values
    for line in path.read_text(encoding="utf-8").splitlines():
        line = line.strip()
        if not line or line.startswith("#") or "=" not in line:
            continue
        k, v = line.split("=", 1)
        values[k.strip()] = v.strip()
    return values


def get_secret(env_var: str, file_path: Path) -> Optional[str]:
    val = os.environ.get(env_var, "").strip()
    if val:
        return val
    return load_env_file(file_path).get(env_var)


def sql_escape(value: str) -> str:
    return value.replace("'", "''")


def artifact_for(platform: str, version: str) -> Path:
    if platform == "linux-x64":
        return DIST_DIR / f"SparkyEdit-{version}-x86_64.AppImage"
    if platform == "windows-x64":
        return DIST_DIR / f"SparkyEdit-{version}-Setup-x64.exe"
    raise ValueError(f"Unknown platform: {platform}")


def inspect_artifact(platform: str, path: Path) -> Artifact:
    if not path.is_file():
        raise FileNotFoundError(f"Expected artifact not found: {path}")
    size = path.stat().st_size
    sha = compute_sha256(path)
    return Artifact(platform=platform, path=path, size=size, sha256=sha)


def load_changelog(args: argparse.Namespace) -> Optional[str]:
    text: Optional[str] = None
    if args.notes_file:
        notes_path = Path(args.notes_file).expanduser()
        if not notes_path.is_file():
            raise SystemExit(f"ERROR: Notes file not found: {notes_path}")
        text = notes_path.read_text(encoding="utf-8")
    elif args.changelog is not None:
        text = args.changelog.replace("\\n", "\n")

    if text is None:
        return None

    cleaned = text.strip()
    if not cleaned or PLACEHOLDER_RE.match(cleaned):
        raise SystemExit(
            "ERROR: Release notes cannot be empty or a placeholder. "
            "Provide meaningful notes with --changelog or --notes-file."
        )
    return cleaned


def step_git_push(args: argparse.Namespace, version: Optional[str]) -> None:
    if args.dry_run:
        log("git", "[dry-run] Would regenerate AI index" if not args.skip_index else "[dry-run] Skipping AI index regen")
        st = run(["git", "status", "--porcelain"], cwd=ROOT, capture=True).stdout.splitlines()
        ahead = run(["git", "rev-list", "--count", "origin/main..HEAD"], cwd=ROOT, capture=True, check=False).stdout.strip()
        log("git", f"[dry-run] Working tree changes: {len(st)}, local commits ahead of origin/main: {ahead or '0'}")
        return

    if not args.skip_index:
        log("git", "Regenerating AI symbol index...")
        run([sys.executable, str(ROOT / "tools" / "gen_ai_index.py")], cwd=ROOT)

    status = run(["git", "status", "--porcelain"], cwd=ROOT, capture=True).stdout.strip()
    ahead_out = run(["git", "rev-list", "--count", "origin/main..HEAD"], cwd=ROOT, capture=True, check=False).stdout.strip()
    ahead = int(ahead_out) if ahead_out.isdigit() else 0

    if status:
        if args.repo_only and not args.commit_message:
            raise SystemExit("ERROR: --commit-message is required when using --repo-only with uncommitted changes.")
        commit_msg = args.commit_message or (f"Release v{version}" if version else "Update SparkyEdit")
        changed_count = len(status.splitlines())
        log("git", f"Committing {changed_count} changed path(s): {commit_msg}")
        run(["git", "add", "-A"], cwd=ROOT)
        run(["git", "commit", "-m", commit_msg], cwd=ROOT)
        ahead += 1

    if ahead > 0:
        log("git", f"Pushing {ahead} commit(s) to origin/main...")
        run(["git", "push", "origin", "main"], cwd=ROOT, env={"GIT_TERMINAL_PROMPT": "0"})
        log("git", "Push complete.")
    else:
        log("git", "Repository is already up to date with origin/main.")


def step_build_linux(args: argparse.Namespace, version: str) -> Artifact:
    out_path = artifact_for("linux-x64", version)
    if args.dry_run:
        log("linux", f"[dry-run] Would run tools/build_linux_appimage.py --version {version}" + (" --skip-native" if args.skip_native else ""))
        if out_path.is_file():
            return inspect_artifact("linux-x64", out_path)
        return Artifact("linux-x64", out_path, 0, "<pending-build>")

    if args.skip_build:
        log("linux", f"Reusing existing artifact: {out_path}")
        return inspect_artifact("linux-x64", out_path)

    cmd = [sys.executable, str(ROOT / "tools" / "build_linux_appimage.py"), "--version", version]
    if args.skip_native:
        cmd.append("--skip-native")
    log("linux", f"Building Linux AppImage v{version}...")
    run(cmd, cwd=ROOT)
    art = inspect_artifact("linux-x64", out_path)
    log("linux", f"Built {art.file_name} ({art.size:,} bytes, SHA-256 {art.sha256})")
    return art


def vm_domstate(vm_name: str) -> str:
    res = run(["virsh", "--connect", "qemu:///system", "domstate", vm_name], capture=True, check=False)
    return res.stdout.strip().lower()


def wait_for_win_ssh(win_host: str, timeout_sec: int = 120) -> None:
    deadline = time.time() + timeout_sec
    while time.time() < deadline:
        res = run(
            ["ssh", "-o", "BatchMode=yes", "-o", "ConnectTimeout=5", win_host, "echo READY"],
            capture=True,
            check=False,
        )
        if res.returncode == 0 and "READY" in res.stdout:
            return
        time.sleep(5)
    raise RuntimeError(f"Timed out waiting for SSH on '{win_host}' after {timeout_sec}s.")


def step_build_windows(args: argparse.Namespace, version: str) -> Artifact:
    out_path = artifact_for("windows-x64", version)
    if args.dry_run:
        log("windows", f"[dry-run] Would ensure VM '{args.vm_name}' is running, sync to C:\\SparkyEditLocal, run build_installer.py --version {version}, and copy back {out_path.name}.")
        if out_path.is_file():
            return inspect_artifact("windows-x64", out_path)
        return Artifact("windows-x64", out_path, 0, "<pending-build>")

    if args.skip_build:
        log("windows", f"Reusing existing artifact: {out_path}")
        return inspect_artifact("windows-x64", out_path)

    started_vm = False
    state = vm_domstate(args.vm_name)
    if state != "running":
        log("windows", f"Starting VM '{args.vm_name}' (current state: {state or 'unknown'})...")
        run(["virsh", "--connect", "qemu:///system", "start", args.vm_name])
        started_vm = True

    try:
        log("windows", f"Waiting for SSH on '{args.win_host}'...")
        wait_for_win_ssh(args.win_host, timeout_sec=240)

        if not args.skip_native:
            log("windows", "Building native Windows DLLs via BuildDlls.py...")
            run(["ssh", "-o", "BatchMode=yes", args.win_host, r"cd /d C:\SparkyEdit && python BuildDlls.py --config Release"])

        log("windows", r"Syncing C:\SparkyEdit -> C:\SparkyEditLocal via robocopy...")
        robo_cmd = (
            r"robocopy C:\SparkyEdit C:\SparkyEditLocal /MIR "
            r"/XD bin obj dist devout .git .vs Native\build Native\build-linux Native\ThirdParties __pycache__ "
            r"/NFL /NDL /NJH /NJS"
        )
        robo = run(["ssh", "-o", "BatchMode=yes", args.win_host, robo_cmd], check=False)
        if robo.returncode >= 8:
            raise RuntimeError(f"robocopy failed with exit code {robo.returncode}")

        log("windows", f"Building Windows installer v{version} on '{args.win_host}'...")
        build_cmd = (
            rf"cd /d C:\SparkyEditLocal && "
            rf"python tools\build_installer.py --version {version} --skip-native && "
            rf"copy /Y C:\SparkyEditLocal\dist\{out_path.name} C:\SparkyEdit\dist\{out_path.name}"
        )
        run(["ssh", "-o", "BatchMode=yes", args.win_host, build_cmd])
    finally:
        if started_vm and not args.keep_vm_running:
            log("windows", f"Shutting down VM '{args.vm_name}'...")
            run(["virsh", "--connect", "qemu:///system", "shutdown", args.vm_name], check=False)

    art = inspect_artifact("windows-x64", out_path)
    log("windows", f"Built {art.file_name} ({art.size:,} bytes, SHA-256 {art.sha256})")
    return art


def http_json(method: str, url: str, *, headers: Optional[Dict[str, str]] = None, payload: Optional[dict] = None, allow_status: tuple[int, ...] = ()) -> tuple[int, Optional[dict]]:
    data = json.dumps(payload).encode("utf-8") if payload is not None else None
    req_headers = {"User-Agent": "SparkyEdit-ReleaseTool/1.0"}
    if headers:
        req_headers.update(headers)
    if data is not None:
        req_headers.setdefault("Content-Type", "application/json")
    req = urllib.request.Request(url, data=data, headers=req_headers, method=method)
    try:
        with urllib.request.urlopen(req, timeout=30) as resp:
            raw = resp.read().decode("utf-8")
            return resp.status, json.loads(raw) if raw else None
    except urllib.error.HTTPError as e:
        raw = e.read().decode("utf-8", errors="replace")
        if e.code in allow_status:
            return e.code, None
        raise RuntimeError(f"HTTP {e.code} on {method} {url}: {raw}")


def step_publish_vps(args: argparse.Namespace, version: str, title: str, changelog: str, artifacts: List[Artifact]) -> None:
    if args.dry_run:
        for art in artifacts:
            log("vps", f"[dry-run] Would SCP {art.file_name} ({art.size:,} bytes) -> {args.ssh_host}:/tmp/ and copy into /app/storage/releases/")
        log("vps", f"[dry-run] Would update Postgres releases table for v{version} and verify live HTTPS.")
        return

    log("vps", f"Uploading {len(artifacts)} binary(ies) to {args.ssh_host}:/tmp/...")
    for art in artifacts:
        run(["scp", "-o", "BatchMode=yes", str(art.path), f"{args.ssh_host}:/tmp/{art.file_name}"])

    remote_lines = ["set -euo pipefail"]
    for art in artifacts:
        fn = shlex.quote(art.file_name)
        remote_lines.extend([
            f"REMOTE_SHA=$(sha256sum /tmp/{fn} | awk '{{print $1}}')",
            f"if [ \"$REMOTE_SHA\" != \"{art.sha256}\" ]; then echo 'SHA-256 mismatch for {art.file_name}: expected {art.sha256}, got '\"$REMOTE_SHA\" >&2; exit 1; fi",
            "docker exec -u root sparkyedit-web-web-1 mkdir -p /app/storage/releases",
            f"docker cp /tmp/{fn} sparkyedit-web-web-1:/app/storage/releases/{fn}",
            f"docker exec -u root sparkyedit-web-web-1 chmod 644 /app/storage/releases/{fn}",
            f"rm -f /tmp/{fn}",
        ])

    slug_ver = re.sub(r"[^a-zA-Z0-9]+", "-", version).strip("-")
    sql_lines = ["BEGIN;"]
    for art in artifacts:
        sql_lines.append(f"UPDATE releases SET is_latest = false WHERE platform = '{sql_escape(art.platform)}' AND is_latest = true;")
    for art in artifacts:
        rel_id = f"release-{slug_ver}-{art.platform}"
        sql_lines.append(
            "INSERT INTO releases (id, version, title, changelog, platform, file_name, file_size_bytes, sha256, external_url, is_latest, published_at) "
            f"VALUES ('{sql_escape(rel_id)}', '{sql_escape(version)}', '{sql_escape(title)}', '{sql_escape(changelog)}', "
            f"'{sql_escape(art.platform)}', '{sql_escape(art.file_name)}', {art.size}, '{sql_escape(art.sha256)}', "
            f"'{sql_escape(art.download_url)}', true, NOW()) "
            "ON CONFLICT (version, platform) DO UPDATE SET "
            "title = EXCLUDED.title, changelog = EXCLUDED.changelog, file_name = EXCLUDED.file_name, "
            "file_size_bytes = EXCLUDED.file_size_bytes, sha256 = EXCLUDED.sha256, "
            "external_url = EXCLUDED.external_url, is_latest = true, published_at = NOW();"
        )
    sql_lines.append("COMMIT;")

    remote_lines.append("docker exec -i sparkyedit-web-postgres-1 psql -U sparky -d sparkyedit <<'SQL'")
    remote_lines.extend(sql_lines)
    remote_lines.append("SQL")

    remote_script = "\n".join(remote_lines) + "\n"
    log("vps", "Verifying remote checksums, installing into storage volume, and updating Postgres...")
    subprocess.run(["ssh", "-o", "BatchMode=yes", args.ssh_host, "bash -s"], input=remote_script, text=True, check=True)

    log("vps", "Verifying live HTTPS endpoints...")
    for art in artifacts:
        api_url = f"{DEFAULT_WEBSITE_URL}/api/releases/latest?platform={art.platform}"
        _, data = http_json("GET", api_url)
        if not data or data.get("version") != version or data.get("sha256") != art.sha256:
            raise RuntimeError(f"Live API mismatch for {art.platform}: {data}")
        head_req = urllib.request.Request(art.download_url, method="HEAD", headers={"User-Agent": "SparkyEdit-ReleaseTool/1.0"})
        with urllib.request.urlopen(head_req, timeout=20) as resp:
            cl = int(resp.headers.get("Content-Length", "0"))
            if resp.status != 200 or cl != art.size:
                raise RuntimeError(f"Live download mismatch for {art.download_url}: HTTP {resp.status}, Content-Length={cl} (expected {art.size})")
        log("vps", f"Verified {art.platform}: v{version} ({art.size:,} bytes) live at {art.download_url}")


def build_github_body(version: str, changelog: str, artifacts: List[Artifact]) -> str:
    lines = [
        "Native, GPU-accelerated 2D & 3D video editor for **Windows (x64)** and **Linux (x86_64 AppImage)**.",
        "",
        f"### What's New in v{version}",
        changelog,
        "",
        "### Downloads",
        f"- **Website:** {DEFAULT_WEBSITE_URL}/download",
    ]
    for art in artifacts:
        label = "Windows (x64 Installer)" if art.platform == "windows-x64" else "Linux (x86_64 AppImage)"
        lines.append(f"- **{label}:** `{art.file_name}` (`{art.size:,}` bytes)")
        lines.append(f"  - SHA-256: `{art.sha256}`")
    lines.extend([
        "",
        "### Community",
        f"- **Website:** {DEFAULT_WEBSITE_URL}",
        f"- **YouTube:** {DEFAULT_YOUTUBE_URL}",
        f"- **Discord:** {DEFAULT_DISCORD_INVITE}",
        "",
    ])
    return "\n".join(lines)


def step_publish_github(args: argparse.Namespace, version: str, title: str, changelog: str, artifacts: List[Artifact]) -> str:
    tag = f"v{version}"
    release_url = f"https://github.com/{args.github_repo}/releases/tag/{tag}"
    if args.dry_run:
        log("github", f"[dry-run] Would create/update GitHub Release {tag} on {args.github_repo} with {len(artifacts)} asset(s).")
        return release_url

    token = get_secret("GITHUB_TOKEN", Path.home() / ".config" / "sparkyedit-github.env")
    if not token:
        raise RuntimeError("Missing GITHUB_TOKEN (set env var or ~/.config/sparkyedit-github.env).")

    headers = {
        "Authorization": f"Bearer {token}",
        "Accept": "application/vnd.github+json",
    }
    body = build_github_body(version, changelog, artifacts)
    base_api = f"https://api.github.com/repos/{args.github_repo}"

    status, existing = http_json("GET", f"{base_api}/releases/tags/{tag}", headers=headers, allow_status=(404,))
    if status == 200 and existing:
        rel_id = existing["id"]
        log("github", f"Updating existing release {tag} (id={rel_id})...")
        _, rel = http_json(
            "PATCH",
            f"{base_api}/releases/{rel_id}",
            headers=headers,
            payload={"name": title, "body": body, "draft": False, "prerelease": False, "make_latest": "true"},
        )
    else:
        log("github", f"Creating new release {tag}...")
        _, rel = http_json(
            "POST",
            f"{base_api}/releases",
            headers=headers,
            payload={
                "tag_name": tag,
                "target_commitish": "main",
                "name": title,
                "body": body,
                "draft": False,
                "prerelease": False,
                "make_latest": "true",
            },
        )

    assert rel is not None
    rel_id = rel["id"]
    upload_base = rel["upload_url"].split("{", 1)[0]
    existing_assets = {a["name"]: a["id"] for a in rel.get("assets", [])}

    for art in artifacts:
        if art.file_name in existing_assets:
            log("github", f"Replacing existing asset {art.file_name}...")
            http_json("DELETE", f"{base_api}/releases/assets/{existing_assets[art.file_name]}", headers=headers)
        log("github", f"Uploading asset {art.file_name} ({art.size:,} bytes)...")
        curl_res = subprocess.run(
            [
                "curl", "--fail-with-body", "-sS", "-X", "POST",
                "-H", f"Authorization: Bearer {token}",
                "-H", "Accept: application/vnd.github+json",
                "-H", "Content-Type: application/octet-stream",
                "--data-binary", f"@{art.path}",
                f"{upload_base}?name={art.file_name}",
            ],
            text=True,
            capture_output=True,
        )
        if curl_res.returncode != 0:
            raise RuntimeError(f"Failed uploading GitHub asset {art.file_name}: {curl_res.stderr or curl_res.stdout}")
        asset_info = json.loads(curl_res.stdout)
        log("github", f"Uploaded {asset_info.get('name')} ({asset_info.get('state')})")

    return rel.get("html_url", release_url)


def step_publish_discord(args: argparse.Namespace, version: str, title: str, changelog: str, github_url: str) -> None:
    if args.dry_run:
        log("discord", f"[dry-run] Would post release embed for v{version} to channel {args.discord_channel}.")
        return

    token = get_secret("DISCORD_BOT_TOKEN", Path.home() / ".config" / "sparkyedit-discord.env")
    if not token:
        raise RuntimeError("Missing DISCORD_BOT_TOKEN (set env var or ~/.config/sparkyedit-discord.env).")

    description = (
        f"**{title}** is now available for **Windows (x64)** and **Linux (x86_64 AppImage)**!\n\n"
        f"**What's New:**\n{changelog}\n\n"
        f"Download: {DEFAULT_WEBSITE_URL}/download\n"
        f"Release Notes & Source: {github_url}"
    )
    if len(description) > 4000:
        description = description[:3997] + "..."

    embed = {
        "title": f"SparkyEdit v{version} Released!",
        "description": description,
        "color": 0x22C55E,
        "footer": {"text": f"SparkyEdit v{version} • Windows & Linux"},
    }
    _, msg = http_json(
        "POST",
        f"https://discord.com/api/v10/channels/{args.discord_channel}/messages",
        headers={"Authorization": f"Bot {token}", "User-Agent": "DiscordBot (SparkyEdit, 1.0)"},
        payload={"embeds": [embed]},
    )
    log("discord", f"Posted to #{args.discord_channel} (message id={msg.get('id') if msg else 'unknown'})")


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="SparkyEdit human-in-the-loop release publisher.")
    parser.add_argument("--version", help="Release version (X.Y.Z). Required unless --repo-only.")
    parser.add_argument("--changelog", help="Human-written release notes (supports \\n newlines).")
    parser.add_argument("--notes-file", help="Path to a Markdown/text file containing human-written release notes.")
    parser.add_argument("--title", help="Release title (default: 'SparkyEdit <version>').")
    parser.add_argument("--commit-message", help="Git commit message if working tree has changes.")

    parser.add_argument("--repo-only", action="store_true", help="Only regen AI index, commit, and push origin/main.")
    parser.add_argument("--build-only", action="store_true", help="Build Linux/Windows binaries into dist/ only.")
    parser.add_argument("--dry-run", action="store_true", help="Preview all steps without modifying anything.")

    parser.add_argument("--skip-git", action="store_true", help="Skip AI index regen, commit, and push.")
    parser.add_argument("--skip-index", action="store_true", help="Skip running tools/gen_ai_index.py.")
    parser.add_argument("--skip-build", action="store_true", help="Reuse existing binaries in dist/.")
    parser.add_argument("--skip-linux", action="store_true", help="Skip Linux AppImage build/publish.")
    parser.add_argument("--skip-windows", action="store_true", help="Skip Windows installer build/publish.")
    parser.add_argument("--skip-native", action="store_true", help="Skip C++ native library rebuilds.")
    parser.add_argument("--skip-vps", action="store_true", help="Skip uploading binaries to SparkyEditVPS.")
    parser.add_argument("--skip-github", action="store_true", help="Skip creating/updating GitHub Release.")
    parser.add_argument("--skip-discord", action="store_true", help="Skip posting release notes to Discord.")
    parser.add_argument("--keep-vm-running", action="store_true", help="Leave win11 VM running after Windows build.")

    parser.add_argument("--ssh-host", default=DEFAULT_SSH_HOST)
    parser.add_argument("--win-host", default=DEFAULT_WIN_HOST)
    parser.add_argument("--vm-name", default=DEFAULT_VM_NAME)
    parser.add_argument("--github-repo", default=DEFAULT_GITHUB_REPO)
    parser.add_argument("--discord-channel", default=os.environ.get("DISCORD_CHANGELOG_CHANNEL_ID", DEFAULT_DISCORD_CHANGELOG_CHANNEL))
    return parser.parse_args()


def main() -> int:
    args = parse_args()

    if args.repo_only and args.build_only:
        raise SystemExit("ERROR: Cannot specify both --repo-only and --build-only.")

    version = args.version.strip().lstrip("vV") if args.version else None
    if not args.repo_only:
        if not version:
            raise SystemExit("ERROR: --version X.Y.Z is required unless --repo-only is specified.")
        if not SEMVER_RE.match(version):
            raise SystemExit(f"ERROR: Invalid --version '{version}'. Expected format X.Y.Z (e.g. 1.2.1).")

    if args.repo_only:
        step_git_push(args, version)
        log("done", "Repo update complete.")
        return 0

    assert version is not None
    title = args.title or f"SparkyEdit {version}"
    changelog = load_changelog(args)

    publishing = not args.build_only and not (args.skip_vps and args.skip_github and args.skip_discord)
    if publishing and changelog is None:
        raise SystemExit(
            "ERROR: Human-written release notes are required when publishing. "
            "Pass --changelog \"- ...\" or --notes-file path/to/notes.md."
        )

    if args.skip_linux and args.skip_windows:
        raise SystemExit("ERROR: Cannot specify both --skip-linux and --skip-windows.")

    if not args.skip_git and not args.build_only:
        step_git_push(args, version)

    artifacts: List[Artifact] = []
    if not args.skip_linux:
        artifacts.append(step_build_linux(args, version))
    if not args.skip_windows:
        artifacts.append(step_build_windows(args, version))

    if args.build_only:
        log("done", "Build-only complete.")
        return 0

    assert changelog is not None
    if not args.skip_vps:
        step_publish_vps(args, version, title, changelog, artifacts)

    github_url = f"https://github.com/{args.github_repo}/releases/tag/v{version}"
    if not args.skip_github:
        github_url = step_publish_github(args, version, title, changelog, artifacts)

    if not args.skip_discord:
        step_publish_discord(args, version, title, changelog, github_url)

    print("\n=== RELEASE SUMMARY ===")
    print(f"Version : {version}")
    print(f"Title   : {title}")
    print(f"Notes   :\n{changelog}")
    print("Artifacts:")
    for art in artifacts:
        print(f"  - {art.platform}: {art.file_name} ({art.size:,} bytes, sha256={art.sha256})")
    if not args.skip_vps:
        print(f"Website : {DEFAULT_WEBSITE_URL}/download")
    if not args.skip_github:
        print(f"GitHub  : {github_url}")
    if not args.skip_discord:
        print(f"Discord : channel {args.discord_channel}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
