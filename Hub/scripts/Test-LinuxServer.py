#!/usr/bin/env python3
"""Isolated Linux/WSL runtime verification; Python is not a service dependency."""

from __future__ import annotations

import argparse
import json
import os
from pathlib import Path
import shutil
import signal
import secrets
import socket
import stat
import subprocess
import tempfile
import time
import urllib.error
import urllib.request
import uuid


def free_port() -> int:
    with socket.socket() as listener:
        listener.bind(("127.0.0.1", 0))
        return listener.getsockname()[1]


def read_json(url: str, token: str | None = None, client_id: str | None = None, payload: dict | None = None) -> dict:
    headers = {"X-HarnessHub-Desktop-Version": "1"}
    if token is not None:
        headers["Authorization"] = "Bearer " + token
    if client_id is not None:
        headers["X-HarnessHub-Client-Id"] = client_id
    data = None if payload is None else json.dumps(payload).encode()
    if data is not None:
        headers["Content-Type"] = "application/json"
    with urllib.request.urlopen(urllib.request.Request(url, data=data, headers=headers), timeout=45) as response:
        return json.load(response)


def expect_unauthorized(url: str, token: str | None = None) -> None:
    try:
        read_json(url, token)
    except urllib.error.HTTPError as error:
        assert error.code == 401, "Unexpected authentication failure status"
        return
    raise AssertionError("An unauthenticated request was accepted")


def wait_ready(process: subprocess.Popen, url: str) -> None:
    deadline = time.monotonic() + 35
    while time.monotonic() < deadline:
        assert process.poll() is None, "Server exited before readiness"
        try:
            response = read_json(url + "/health/ready")
            if response.get("status") == "ready" and response.get("database") == "not_applicable" and response.get("mode") == "tenant_gateway":
                return
        except (urllib.error.URLError, TimeoutError, ConnectionError):
            pass
        time.sleep(0.15)
    raise AssertionError("Server readiness timed out")


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("publish_directory", type=Path)
    parser.add_argument("--windows-loopback-probe", action="store_true")
    args = parser.parse_args()
    assert os.name == "posix", "Run this test inside Linux/WSL"
    source = args.publish_directory.resolve(strict=True)
    assert (source / "HarnessHub.Service").is_file(), "Publish a Linux service package first"
    scratch = Path(tempfile.mkdtemp(prefix="harnesshub-linux-smoke-"))
    scratch.chmod(0o700)
    application = scratch / "application"
    shutil.copytree(source, application)
    executable = application / "HarnessHub.Service"
    executable.chmod(0o755)
    state = scratch / "state"
    token_path = state / "desktop-access-token"
    checks: list[str] = []
    processes: list[subprocess.Popen] = []
    logs = []

    def start(name: str, port: int, data: Path = state, url: str | None = None) -> subprocess.Popen:
        log = open(scratch / (name + ".log"), "wb")
        logs.append(log)
        process = subprocess.Popen(
            [str(executable), "--data-dir", str(data), "--urls", url or f"http://127.0.0.1:{port}"],
            stdin=subprocess.DEVNULL, stdout=log, stderr=subprocess.STDOUT,
            cwd=application, start_new_session=True,
        )
        processes.append(process)
        return process

    def stop(process: subprocess.Popen) -> None:
        assert process.poll() is None, "Server exited unexpectedly"
        process.send_signal(signal.SIGTERM)
        assert process.wait(timeout=15) == 0, "SIGTERM did not produce a clean server exit"

    stage = "startup"
    try:
        port = free_port()
        url = f"http://127.0.0.1:{port}"
        server = start("first-start", port)
        wait_ready(server, url)
        checks.append("linux-startup-and-isolated-state")
        assert stat.S_IMODE(state.stat().st_mode) == 0o700, "New state directory is not private"
        assert stat.S_IMODE(token_path.stat().st_mode) == 0o600, "Desktop token permissions are not 0600"
        token = token_path.read_text().strip()
        assert len(token) >= 64, "Desktop token entropy encoding is too short"
        checks.append("unix-state-0700-and-token-0600")

        stage = "authentication"
        expect_unauthorized(url + "/desktop/v1/connection")
        expect_unauthorized(url + "/desktop/v1/connection", "incorrect-desktop-token")
        expect_unauthorized(url + "/desktop/v1/connection", token)
        assert read_json(url + "/desktop/v1/tenants/bootstrap", token).get("valid") is True
        client_id = str(uuid.uuid4())
        enrollment = read_json(url + "/desktop/v1/tenants/enroll", token, client_id,
                               {"client_id": client_id, "client_name": "Linux runtime test", "enrollment_key": secrets.token_hex(32)})
        tenant_token = enrollment["access_token"]
        handshake = read_json(url + "/desktop/v1/connection", tenant_token, client_id)
        assert handshake.get("meta") and handshake.get("application_info"), "Desktop handshake is incomplete"
        assert handshake.get("tenant_id") == enrollment["tenant_id"], "Tenant handshake identity is wrong"
        tenant_directory = state / "tenants" / enrollment["tenant_id"].replace("-", "")
        assert stat.S_IMODE(tenant_directory.stat().st_mode) == 0o700
        assert stat.S_IMODE((tenant_directory / "desktop-access-token").stat().st_mode) == 0o600
        assert not (state / "harnesshub.db").exists(), "Gateway root unexpectedly opened a legacy database"
        checks.append("tenant-enrollment-and-private-worker-state")
        expect_unauthorized(url + "/mcp")
        checks.append("desktop-and-mcp-authentication")

        stage = "exclusive-instance-lock"
        duplicate = start("duplicate-instance", free_port())
        assert duplicate.wait(timeout=10) != 0, "A second server acquired the same state directory"
        assert read_json(url + "/health/live").get("status") == "alive"
        checks.append("exclusive-state-directory-lock")

        if args.windows_loopback_probe:
            stage = "windows-to-wsl-loopback"
            curl = Path("/mnt/c/Windows/System32/curl.exe")
            assert curl.is_file(), "Windows curl is unavailable for the explicit interop probe"
            result = subprocess.run(
                [str(curl), "--noproxy", "*", "--fail", "--silent", "--max-time", "5", url + "/health/live"],
                capture_output=True, timeout=10, check=True,
            )
            assert json.loads(result.stdout).get("status") == "alive", "Windows localhost did not reach WSL"
            checks.append("windows-to-wsl-localhost-forwarding")

        stage = "sigterm-and-restart"
        stop(server)
        with socket.socket() as listener:
            listener.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
            listener.bind(("127.0.0.1", port))
        checks.append("sigterm-clean-exit-and-port-release")
        restarted = start("restart", port)
        wait_ready(restarted, url)
        assert token_path.read_text().strip() == token, "Restart unexpectedly changed the administrator credential"
        assert read_json(url + "/desktop/v1/connection", tenant_token, client_id).get("tenant_id") == enrollment["tenant_id"]
        stop(restarted)
        checks.append("restart-lock-release-and-token-reuse")

        stage = "unsafe-token-permissions"
        token_path.chmod(0o644)
        rejected = start("unsafe-token", free_port())
        assert rejected.wait(timeout=10) != 0, "A broadly readable token file was accepted"
        token_path.chmod(0o600)
        checks.append("unsafe-token-permissions-rejected")

        stage = "insecure-remote-listener"
        rejected = start("insecure-listener", free_port(), scratch / "insecure-state", "http://0.0.0.0:5618")
        assert rejected.wait(timeout=10) != 0, "An insecure non-loopback HTTP listener was accepted"
        assert not (scratch / "insecure-state").exists(), "Invalid listener configuration wrote server state"
        checks.append("nonloopback-http-rejected-before-state-write")

        stage = "systemd-unit-syntax"
        unit = application / "harnesshub-server.service"
        if shutil.which("systemd-analyze") and unit.exists():
            verification_unit = scratch / "harnesshub-server.service"
            verification_unit.write_text(unit.read_text().replace("/opt/harnesshub-server", str(application)))
            subprocess.run(["systemd-analyze", "verify", str(verification_unit)],
                           capture_output=True, timeout=15, check=True)
            checks.append("systemd-unit-syntax-with-local-executable")

        summary = {"status": "passed", "checks": checks, "artifacts_directory": str(scratch)}
        (scratch / "result.json").write_text(json.dumps(summary, indent=2) + "\n")
        print(json.dumps(summary))
    except Exception as error:
        # The private logs are retained for inspection. Never print credentials or responses.
        print(json.dumps({"status": "failed", "stage": stage, "error_type": type(error).__name__,
                          "checks": checks, "artifacts_directory": str(scratch)}))
        raise SystemExit(1) from None
    finally:
        for process in processes:
            if process.poll() is None:
                process.send_signal(signal.SIGTERM)
                try:
                    process.wait(timeout=15)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait(timeout=5)
        for log in logs:
            log.close()


if __name__ == "__main__":
    main()
