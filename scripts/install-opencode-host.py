#!/usr/bin/env python3
"""Detect, optionally install, and configure native OpenCode for homeLinks."""

import argparse
import getpass
import hashlib
import os
import platform
from pathlib import Path
import shutil
import subprocess
import sys
import tarfile
import tempfile
import time
import urllib.request
import zipfile

ROOT = Path(__file__).resolve().parents[1]
WINDOWS = platform.system() == "Windows"
VERSION = "2.4.5"
SERVICE = "homelynx-summary-host"
SERVER = ROOT / "native/summarizer/homelynx_summary_host.py"
CLIENT = SERVER.with_name("homelynx_summarize.py")
EXECUTABLE = "opencode.exe" if WINDOWS else "opencode"
ASSETS = {
    "opencode-linux-x64.tar.gz": "51a439e5522d4dd05c2ac8e97cf3cfddeffdc3d4116f644acb901741d940fdff",
    "opencode-linux-arm64.tar.gz": "d9728b00903624972871c9c19d5c66a1851f8499d532c93666acf5a465454a5e",
    "opencode-windows-x64.zip": "81c16317fe4edc8cdc550219b059cf57baa585bbf63c0233700add9eefe04c20",
    "opencode-windows-arm64.zip": "17c6f93af9dd402948c441166b5232798a647de3790594bb918ce1ee889de04f",
}


def managed_binary():
    if WINDOWS:
        base = Path(os.environ.get("LOCALAPPDATA", Path.home() / "AppData/Local")) / "Homelynx/OpenCode"
    else:
        base = Path(os.environ.get("XDG_DATA_HOME", Path.home() / ".local/share")) / "homelynx/opencode"
    return base / VERSION / EXECUTABLE


def inspect(binary):
    try:
        version = subprocess.run([str(binary), "--version"], capture_output=True, text=True, timeout=10, check=True).stdout.strip()
        help_text = subprocess.run([str(binary), "run", "--help"], capture_output=True, text=True, timeout=10, check=True).stdout
        compatible = all(flag in help_text for flag in ("--standalone", "--archived", "--agent"))
        print(f"OpenCode: {version} ({binary})" + ("" if compatible else " – incompatible CLI"))
        return compatible
    except (OSError, subprocess.SubprocessError):
        print(f"OpenCode unavailable: {binary}")
        return False


def discover():
    candidates = [os.environ.get("HOMELYNX_HOST_OPENCODE"), Path.home() / ".opencode/bin" / EXECUTABLE,
                  shutil.which(EXECUTABLE), managed_binary()]
    seen = set()
    for candidate in candidates:
        if not candidate:
            continue
        binary = Path(candidate).expanduser().resolve()
        if binary not in seen and binary.is_file() and (not WINDOWS or binary.suffix.lower() == ".exe") and inspect(binary):
            return binary
        seen.add(binary)
    return None


def download():
    machine = platform.machine().lower()
    architecture = {"x86_64": "x64", "amd64": "x64", "aarch64": "arm64", "arm64": "arm64"}.get(machine)
    if architecture is None:
        raise RuntimeError(f"Unsupported host architecture: {machine}")
    asset = f"opencode-windows-{architecture}.zip" if WINDOWS else f"opencode-linux-{architecture}.tar.gz"
    url = f"https://github.com/anomalyco/opencode/releases/download/v{VERSION}/{asset}"
    target = managed_binary()
    target.parent.mkdir(parents=True, exist_ok=True)
    print(f"Downloading OpenCode {VERSION} ({asset})…", flush=True)
    with tempfile.TemporaryDirectory(dir=target.parent) as temp:
        archive = Path(temp) / asset
        with urllib.request.urlopen(url, timeout=60) as response, archive.open("wb") as handle:
            shutil.copyfileobj(response, handle)
        with archive.open("rb") as handle:
            digest = hashlib.sha256()
            for block in iter(lambda: handle.read(1024 * 1024), b""):
                digest.update(block)
        if digest.hexdigest() != ASSETS[asset]:
            raise RuntimeError("OpenCode download checksum mismatch")
        extracted = Path(temp) / EXECUTABLE
        if WINDOWS:
            with zipfile.ZipFile(archive) as package, package.open(EXECUTABLE) as source, extracted.open("wb") as output:
                shutil.copyfileobj(source, output)
        else:
            with tarfile.open(archive, "r:gz") as package, package.extractfile("opencode") as source, extracted.open("wb") as output:
                shutil.copyfileobj(source, output)
            extracted.chmod(0o755)
        if not inspect(extracted):
            raise RuntimeError("Downloaded OpenCode is incompatible")
        os.replace(extracted, target)
    return target


def linux_service(binary):
    unit = Path.home() / ".config/systemd/user" / f"{SERVICE}.service"
    unit.parent.mkdir(parents=True, exist_ok=True)
    socket_path = ROOT / "data/opencode-host.sock"

    def quote(value):
        return '"' + str(value).replace('\\', '\\\\').replace('"', '\\"').replace('%', '%%').replace('$', '$$') + '"'

    command = " ".join(map(quote, [sys.executable, SERVER, "--socket", socket_path, "--opencode", binary]))
    unit.write_text("[Unit]\nDescription=homeLinks native OpenCode summary service\n\n"
                    "[Service]\nType=simple\nExecStart=" + command + "\n"
                    "Restart=on-failure\nRestartSec=2\n\n[Install]\nWantedBy=default.target\n", encoding="utf-8")
    subprocess.run(["systemctl", "--user", "daemon-reload"], check=True)
    subprocess.run(["systemctl", "--user", "enable", SERVICE], check=True)
    subprocess.run(["systemctl", "--user", "restart", SERVICE], check=True)
    if subprocess.run(["loginctl", "enable-linger", getpass.getuser()], check=False).returncode:
        print("Could not enable user service at boot; run loginctl enable-linger for this user.", file=sys.stderr)
    return "--host-socket", socket_path


def windows_service(binary):
    queue = ROOT / "data/opencode-host-queue"
    queue.mkdir(parents=True, exist_ok=True)
    command = subprocess.list2cmdline([str(SERVER), "--queue", str(queue), "--opencode", str(binary)])
    env = dict(os.environ, HOMELYNX_PYTHON=sys.executable, HOMELYNX_ARGUMENTS=command,
               HOMELYNX_DIRECTORY=str(ROOT), HOMELYNX_STATUS=str(queue / "status.json"))
    script = r"""
$ErrorActionPreference = 'Stop'
$user = [System.Security.Principal.WindowsIdentity]::GetCurrent().Name
$name = 'homelynx-summary-host'
if (Get-ScheduledTask -TaskName $name -ErrorAction SilentlyContinue) {
    Stop-ScheduledTask -TaskName $name -ErrorAction SilentlyContinue
}
Remove-Item -LiteralPath $env:HOMELYNX_STATUS -ErrorAction SilentlyContinue
$action = New-ScheduledTaskAction -Execute $env:HOMELYNX_PYTHON -Argument $env:HOMELYNX_ARGUMENTS -WorkingDirectory $env:HOMELYNX_DIRECTORY
$trigger = New-ScheduledTaskTrigger -AtLogOn -User $user
$principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Limited
$settings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
Register-ScheduledTask -TaskName $name -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Force | Out-Null
Start-ScheduledTask -TaskName $name
"""
    subprocess.run(["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", script], env=env, check=True)
    return "--host-queue", queue


def verify(flag, path):
    for _ in range(20):
        result = subprocess.run([sys.executable, str(CLIENT), "--check-host", flag, str(path)],
                                env=dict(os.environ, PYTHONIOENCODING="utf-8"),
                                capture_output=True, encoding="utf-8", timeout=10)
        if result.returncode == 0:
            print("Host service ready: " + result.stdout.strip())
            return
        time.sleep(0.5)
    raise RuntimeError("Host service did not become ready: " + result.stderr.strip())


def configure_env(native):
    path = ROOT / ".env"
    original = path.read_text(encoding="utf-8-sig") if path.exists() else (ROOT / ".env.example").read_text(encoding="utf-8")
    settings = {
        "MEDIA_SUMMARY_HOST_SOCKET": "/data/opencode-host.sock" if native and not WINDOWS else "",
        "MEDIA_SUMMARY_HOST_QUEUE": "/data/opencode-host-queue" if native and WINDOWS else "",
    }
    if WINDOWS and not path.exists():
        settings.update(MEDIA_LIBRARY_PATH="./media", HOST_DOWNLOAD_PATH="./downloads")
    lines = [line for line in original.splitlines() if line.split("=", 1)[0] not in settings]
    lines.extend(f"{key}={value}" for key, value in settings.items())
    path.write_text("\n".join(lines) + "\n", encoding="utf-8")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--yes", action="store_true", help="download missing compatible OpenCode without prompting")
    mode.add_argument("--no-download", action="store_true", help="only use an existing compatible installation")
    mode.add_argument("--check", action="store_true", help="detect OpenCode without installing or configuring it")
    mode.add_argument("--container", action="store_true", help="select the bundled OpenCode")
    parser.add_argument("--no-config", action="store_true", help="leave .env configuration to the main installer")
    args = parser.parse_args()
    if platform.system() not in ("Linux", "Windows"):
        raise RuntimeError("Supported hosts: Linux and Windows")
    if args.container:
        if not args.no_config:
            configure_env(False)
        print("OpenCode backend: container")
        return 0
    binary = discover()
    if args.check:
        if binary is None:
            print("Compatible host OpenCode was not found.")
        return 0 if binary else 2
    if binary is None:
        print("Compatible host OpenCode was not found.")
        approved = args.yes
        if not args.no_download and not args.yes and sys.stdin.isatty():
            approved = input(f"Download OpenCode {VERSION} for the host? [Y/n] ").strip().lower() in ("", "y", "yes", "t", "tak")
        if not approved:
            print("OpenCode backend: container")
            if not args.no_config:
                configure_env(False)
            return 2
        binary = download()
    (ROOT / "data").mkdir(exist_ok=True)
    flag, path = windows_service(binary) if WINDOWS else linux_service(binary)
    verify(flag, path)
    if not args.no_config:
        configure_env(True)
        print("Recreate the bot to apply the configuration: docker compose up -d --build --no-deps homelynx-bot")
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except (OSError, RuntimeError, subprocess.SubprocessError, EOFError) as error:
        print(f"OpenCode setup failed: {error}", file=sys.stderr)
        sys.exit(1)
