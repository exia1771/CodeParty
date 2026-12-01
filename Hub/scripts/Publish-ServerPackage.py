#!/usr/bin/env python3
"""Publish a self-contained, server-only release archive on its target OS."""

import argparse
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tarfile
import uuid
import zipfile


HUB = Path(__file__).resolve().parents[1]
VERSION_PATTERN = r"(?:0|[1-9][0-9]{0,4})(?:\.(?:0|[1-9][0-9]{0,4})){2}(?:-[0-9A-Za-z][0-9A-Za-z.-]*)?"
FORBIDDEN_NAMES = {
    "desktop-access-token", "tenants.json", "server-instance.lock", "updates", "tenants",
    "update-preferences.json", "pending-install.json",
}
FORBIDDEN_SUFFIXES = (".db", ".db-shm", ".db-wal", ".sqlite", ".sqlite-shm", ".sqlite-wal", ".key", ".pem", ".pfx", ".p12", ".env")


def verify_publish(root: Path, runtime: str) -> None:
    executable = "HarnessHub.Service.exe" if runtime == "win-x64" else "HarnessHub.Service"
    required = [executable, "HarnessHub.Service.dll", "HarnessHub.Service.runtimeconfig.json",
                "HarnessHub.Service.deps.json", "ThirdPartyNotices.txt", "README.txt", "build-info.json"]
    required += (["coreclr.dll", "e_sqlite3.dll", "Install-ServerService.ps1", "Uninstall-ServerService.ps1"]
                 if runtime == "win-x64" else ["libcoreclr.so", "libe_sqlite3.so", "harnesshub-server.service"])
    for name in required:
        if not (root / name).is_file():
            raise ValueError(f"Missing server publish file: {name}")
    for path in root.rglob("*"):
        name = path.name.lower()
        if (path.is_symlink() or name in FORBIDDEN_NAMES or name.endswith(FORBIDDEN_SUFFIXES)
                or name.startswith(("harnesshub.host", "harnesshub.client"))):
            raise ValueError(f"Disallowed server package entry: {path.relative_to(root)}")
    if runtime == "linux-x64" and not os.access(root / executable, os.X_OK):
        raise ValueError("Linux apphost is not executable")


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--version", required=True)
    parser.add_argument("--runtime", choices=("win-x64", "linux-x64"), required=True)
    parser.add_argument("--output-directory", type=Path, required=True)
    args = parser.parse_args()
    if not re.fullmatch(VERSION_PATTERN, args.version) or any(int(p) > 65534 for p in args.version.split("-", 1)[0].split(".")):
        parser.error("Expected MAJOR.MINOR.PATCH[-prerelease] with numeric components <= 65534")
    if (args.runtime == "win-x64" and sys.platform != "win32") or (args.runtime == "linux-x64" and sys.platform != "linux"):
        parser.error("Publish and verify the server on its target operating system")
    output = args.output_directory.resolve()
    output.mkdir(parents=True, exist_ok=True)
    suffix = ".zip" if args.runtime == "win-x64" else ".tar.gz"
    archive = output / f"HarnessHub-Server-{args.version}-{args.runtime}{suffix}"
    if archive.exists():
        raise FileExistsError(f"Release archive already exists: {archive}")

    # Create a fresh build directory with normal inherited ACLs. In particular, Windows
    # SDK build workers must be able to write it (Python's private temp dirs use special ACLs).
    stage = output.parent / f"server-package-{uuid.uuid4().hex}"
    stage.mkdir()
    try:
        publish = stage / "publish"
        subprocess.run([
            "dotnet", "publish", str(HUB / "app/HarnessHub.Service/HarnessHub.Service.csproj"),
            "-c", "Release", "-r", args.runtime, "--self-contained", "true", "-o", str(publish),
            f"-p:Version={args.version}", f"-p:InformationalVersion={args.version}",
            "-p:IncludeSourceRevisionInInformationalVersion=false",
            f"-p:NuGetLockFilePath=obj/packages.{args.runtime}.lock.json",
            "-p:PublishSingleFile=false", "-p:PublishTrimmed=false", "-p:DebugType=None", "-p:DebugSymbols=false",
        ], cwd=HUB, check=True)
        if args.runtime == "win-x64":
            for name in ("Install-ServerService.ps1", "Uninstall-ServerService.ps1"):
                shutil.copyfile(HUB / "scripts" / name, publish / name)
            usage = r'.\HarnessHub.Service.exe --urls http://127.0.0.1:5617 --data-dir "$env:LOCALAPPDATA\HarnessHub"'
            optional_service = "Optional: Install-ServerService.ps1 (administrator PowerShell); see Hub/packaging/README.md."
        else:
            shutil.copyfile(HUB / "packaging/linux/harnesshub-server.service", publish / "harnesshub-server.service")
            usage = './HarnessHub.Service --urls http://127.0.0.1:5617 --data-dir "$HOME/.local/state/harnesshub"'
            optional_service = "Optional: review and install harnesshub-server.service; see Hub/packaging/linux/README.md."
        (publish / "README.txt").write_text(
            f"Code Party - Hub Server {args.version} ({args.runtime})\n\n"
            "Extract all files into a dedicated directory. Start in a terminal:\n\n"
            f"    {usage}\n\n"
            "Ctrl+C stops the foreground server. The client is a separate download.\n"
            "Connect using the generated desktop-access-token in the data directory; keep it private.\n"
            "Change the port and data directory for an isolated preview. Remote access requires HTTPS.\n"
            f"{optional_service}\n", encoding="utf-8")
        (publish / "build-info.json").write_text(json.dumps({
            "product": "Code Party", "version": args.version, "configuration": "Release",
            "runtime": args.runtime, "self_contained": True, "components": ["independent-server"],
        }, indent=2) + "\n", encoding="utf-8")
        verify_publish(publish, args.runtime)
        temporary_archive = stage / archive.name
        files = sorted(p for p in publish.rglob("*") if p.is_file())
        if args.runtime == "win-x64":
            with zipfile.ZipFile(temporary_archive, "w", compression=zipfile.ZIP_DEFLATED) as zipped:
                for file in files:
                    zipped.write(file, file.relative_to(publish).as_posix())
        else:
            with tarfile.open(temporary_archive, "w:gz") as zipped:
                for file in files:
                    zipped.add(file, arcname=file.relative_to(publish).as_posix(), recursive=False)
        # The destination is on the same volume as the staging directory.
        temporary_archive.replace(archive)
    finally:
        shutil.rmtree(stage)
    print(archive)


if __name__ == "__main__":
    main()
