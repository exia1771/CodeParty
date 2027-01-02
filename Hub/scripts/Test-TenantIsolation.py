#!/usr/bin/env python3
"""Exercise the built tenant gateway using disposable data, ports and fake content.

Python 3.10+ standard library only. This script never builds or installs anything.
Only result.json is a shareable report. The adjacent runtime/ directory contains
private test credentials, databases and process logs and must not be published.
"""

from __future__ import annotations

import argparse
import base64
import ctypes
from concurrent.futures import ThreadPoolExecutor
import http.client
import hashlib
import json
import os
from pathlib import Path
import secrets
import shutil
import signal
import socket
import sqlite3
import ssl
import stat
import struct
import subprocess
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid
import zlib
from dataclasses import dataclass


VERSION_HEADER = "X-HarnessHub-Desktop-Version"
CLIENT_HEADER = "X-HarnessHub-Client-Id"
SESSION_HEADER = "X-HarnessHub-Desktop-Session"
DESKTOP = "/desktop/v1"
CANARY_A = "FIXED_SYNTHETIC_TENANT_A_PRIVATE_BODY_7595"
CANARY_B = "FIXED_SYNTHETIC_TENANT_B_PRIVATE_BODY_8626"
LEGACY_SENTINEL = b"SYNTHETIC_LEGACY_DATABASE_DO_NOT_OPEN_OR_MIGRATE_3812\n"


class TestFailure(Exception):
    """Messages are fixed descriptions and must never contain HTTP response bodies."""


def require(condition: bool, message: str) -> None:
    if not condition:
        raise TestFailure(message)


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


@dataclass
class Response:
    status: int
    body: bytes

    def json(self):
        try:
            return json.loads(self.body)
        except (ValueError, UnicodeError) as error:
            raise TestFailure("The gateway returned invalid JSON.") from error


class Api:
    def __init__(self, url: str, *, allow_private_test_certificate: bool = False):
        self.url = url
        handlers = [urllib.request.ProxyHandler({}), NoRedirect()]
        if allow_private_test_certificate:
            parsed = urllib.parse.urlparse(url)
            require(parsed.scheme == "https" and parsed.hostname in ("127.0.0.1", "localhost", "::1"),
                    "Unverified TLS is restricted to the test's private loopback worker listeners.")
            context = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
            context.check_hostname = False
            context.verify_mode = ssl.CERT_NONE
            handlers.append(urllib.request.HTTPSHandler(context=context))
        self.opener = urllib.request.build_opener(*handlers)

    def request(self, method: str, path: str, *, token: str | None = None,
                client_id: str | None = None, body=None, raw: bytes | None = None,
                content_type: str = "application/json", session_id: str | None = None,
                timeout: float = 40) -> Response:
        headers = {VERSION_HEADER: "1", "Content-Type": content_type}
        if token is not None:
            headers["Authorization"] = "Bearer " + token
        if client_id is not None:
            headers[CLIENT_HEADER] = client_id
        if session_id is not None:
            headers[SESSION_HEADER] = session_id
        data = raw if raw is not None else (json.dumps(body).encode() if body is not None else None)
        request = urllib.request.Request(self.url + path, data=data, headers=headers, method=method)
        try:
            with self.opener.open(request, timeout=timeout) as response:
                return Response(response.status, response.read(70 * 1024 * 1024))
        except urllib.error.HTTPError as error:
            return Response(error.code, error.read(1024 * 1024))
        except (urllib.error.URLError, TimeoutError, OSError) as error:
            raise TestFailure("The isolated service could not be reached.") from error


def hidden_process_options() -> dict:
    return {"creationflags": subprocess.CREATE_NO_WINDOW} if os.name == "nt" else {}


def process_identity(pid: int) -> str | None:
    """A creation identity prevents cleanup from killing a subsequently reused PID."""
    if os.name == "nt":
        from ctypes import wintypes
        kernel = ctypes.WinDLL("kernel32", use_last_error=True)
        kernel.OpenProcess.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
        kernel.OpenProcess.restype = wintypes.HANDLE
        kernel.GetExitCodeProcess.argtypes = [wintypes.HANDLE, ctypes.POINTER(wintypes.DWORD)]
        kernel.GetProcessTimes.argtypes = [wintypes.HANDLE] + [ctypes.POINTER(wintypes.FILETIME)] * 4
        kernel.CloseHandle.argtypes = [wintypes.HANDLE]
        handle = kernel.OpenProcess(0x1000, False, pid)
        if not handle:
            return None
        try:
            code = wintypes.DWORD()
            if not kernel.GetExitCodeProcess(handle, ctypes.byref(code)) or code.value != 259:
                return None
            created, exited, system, user = (wintypes.FILETIME() for _ in range(4))
            if not kernel.GetProcessTimes(handle, ctypes.byref(created), ctypes.byref(exited), ctypes.byref(system), ctypes.byref(user)):
                return None
            return str((created.dwHighDateTime << 32) | created.dwLowDateTime)
        finally:
            kernel.CloseHandle(handle)
    try:
        fields = Path(f"/proc/{pid}/stat").read_text().rsplit(")", 1)[1].split()
        return None if fields[0] == "Z" else fields[19]
    except (OSError, IndexError):
        return None


def powershell_json(script: str):
    executable = shutil.which("powershell.exe") or shutil.which("pwsh")
    if executable is None:
        raise TestFailure("PowerShell is needed to observe Windows child processes and ports.")
    result = subprocess.run([executable, "-NoProfile", "-NonInteractive", "-Command", script],
                            capture_output=True, timeout=20, **hidden_process_options())
    require(result.returncode == 0, "Windows process observation failed.")
    text = result.stdout.decode("utf-8-sig", errors="replace").strip()
    if not text:
        return []
    value = json.loads(text)
    return value if isinstance(value, list) else [value]


def descendants(root_pid: int) -> dict[int, str]:
    if os.name == "nt":
        rows = powershell_json("Get-CimInstance Win32_Process | Select-Object ProcessId,ParentProcessId | ConvertTo-Json -Compress")
        parents = {int(row["ProcessId"]): int(row["ParentProcessId"]) for row in rows}
    else:
        parents = {}
        for directory in Path("/proc").iterdir():
            if not directory.name.isdigit():
                continue
            try:
                fields = (directory / "stat").read_text().rsplit(")", 1)[1].split()
                parents[int(directory.name)] = int(fields[1])
            except (OSError, IndexError, ValueError):
                continue
    known = {root_pid}
    while True:
        found = {pid for pid, parent in parents.items() if parent in known}
        if found <= known:
            break
        known |= found
    return {pid: identity for pid in known if (identity := process_identity(pid)) is not None}


def tenant_worker_count(root_pid: int) -> int:
    """Count exact worker launch arguments, excluding Windows conhost helpers.

    Cleanup deliberately continues tracking the complete descendant process tree.
    """
    candidates = set(descendants(root_pid)) - {root_pid}
    if not candidates:
        return 0
    if os.name == "nt":
        from ctypes import wintypes
        shell = ctypes.WinDLL("shell32", use_last_error=True)
        shell.CommandLineToArgvW.argtypes = [wintypes.LPCWSTR, ctypes.POINTER(ctypes.c_int)]
        shell.CommandLineToArgvW.restype = ctypes.POINTER(wintypes.LPWSTR)
        kernel = ctypes.WinDLL("kernel32", use_last_error=True)
        kernel.LocalFree.argtypes = [ctypes.c_void_p]
        kernel.LocalFree.restype = ctypes.c_void_p
        selected = ",".join(str(pid) for pid in sorted(candidates))
        rows = powershell_json("Get-CimInstance Win32_Process | Where-Object { $_.ProcessId -in @(" + selected
                               + ") } | Select-Object ProcessId,CommandLine | ConvertTo-Json -Compress")
        count = 0
        for row in rows:
            command_line = row.get("CommandLine")
            if not command_line:
                continue
            argument_count = ctypes.c_int()
            arguments = shell.CommandLineToArgvW(command_line, ctypes.byref(argument_count))
            require(bool(arguments), "Windows worker arguments could not be inspected.")
            try:
                count += any(arguments[index] == "--tenant-worker" for index in range(argument_count.value))
            finally:
                kernel.LocalFree(ctypes.cast(arguments, ctypes.c_void_p))
        return count
    count = 0
    for pid in candidates:
        try:
            count += b"--tenant-worker" in Path(f"/proc/{pid}/cmdline").read_bytes().split(b"\0")
        except OSError:
            continue
    return count


def listening_ports(pids: set[int]) -> set[int]:
    if os.name == "nt":
        rows = powershell_json("Get-NetTCPConnection -State Listen -ErrorAction SilentlyContinue | Select-Object OwningProcess,LocalPort | ConvertTo-Json -Compress")
        return {int(row["LocalPort"]) for row in rows if int(row["OwningProcess"]) in pids}
    inodes = set()
    for pid in pids:
        try:
            descriptors = list(Path(f"/proc/{pid}/fd").iterdir())
        except OSError:
            continue
        for descriptor in descriptors:
            try:
                target = os.readlink(descriptor)
                if target.startswith("socket:["):
                    inodes.add(target[8:-1])
            except OSError:
                continue
    ports = set()
    for name in ("tcp", "tcp6"):
        for line in Path("/proc/net", name).read_text().splitlines()[1:]:
            fields = line.split()
            if len(fields) > 9 and fields[3] == "0A" and fields[9] in inodes:
                ports.add(int(fields[1].rsplit(":", 1)[1], 16))
    return ports


def port_is_open(port: int) -> bool:
    for address in ("127.0.0.1", "::1"):
        try:
            with socket.create_connection((address, port), timeout=0.15):
                return True
        except OSError:
            continue
    return False


def fresh_port() -> int:
    while True:
        with socket.socket() as listener:
            listener.bind(("127.0.0.1", 0))
            port = listener.getsockname()[1]
        if port != 5617:
            return port


class Gateway:
    def __init__(self, command: list[str], runtime: Path):
        self.command = command
        self.runtime = runtime
        self.data = runtime / "data"
        self.data.mkdir(mode=0o700)
        self.sentinel = self.data / "harnesshub.db"
        self.sentinel.write_bytes(LEGACY_SENTINEL)
        self.port = fresh_port()
        self.api = Api(f"http://127.0.0.1:{self.port}")
        self.process: subprocess.Popen | None = None
        self.log = None
        self.observed: dict[int, str] = {}
        self.observed_ports: set[int] = set()
        self.environment = os.environ.copy()
        for key in ("HARNESSHUB_DATA_DIR", "HARNESSHUB_SERVER_URL", "HARNESSHUB_DESKTOP_TOKEN_FILE",
                    "HARNESSHUB_CLIENT_DIR", "HARNESSHUB_DECISION_SECRET_KEY_FILE"):
            self.environment.pop(key, None)

    def start(self) -> None:
        require(self.process is None, "The test attempted to start a duplicate gateway.")
        self.log = (self.runtime / "service.log").open("ab")
        options = hidden_process_options()
        if os.name != "nt":
            options["start_new_session"] = True
        self.process = subprocess.Popen(self.command + ["--data-dir", str(self.data), "--urls", self.api.url],
                                        cwd=self.runtime, env=self.environment,
                                        stdin=subprocess.DEVNULL, stdout=self.log, stderr=subprocess.STDOUT, **options)
        deadline = time.monotonic() + 45
        while time.monotonic() < deadline:
            require(self.process.poll() is None, "The isolated gateway exited during startup.")
            try:
                response = self.api.request("GET", "/health/ready", timeout=2)
            except TestFailure:
                if self.process.poll() is not None:
                    raise
                time.sleep(0.2)
                continue
            if response.status == 200:
                ready = response.json()
                require(ready.get("mode") == "tenant_gateway", "The executable is not running in tenant gateway mode.")
                require(ready.get("database") == "not_applicable", "The gateway attempted to own a legacy root database.")
                require(self.sentinel.read_bytes() == LEGACY_SENTINEL, "The gateway modified the legacy root database.")
                return
            time.sleep(0.2)
        raise TestFailure("The isolated gateway did not become ready.")

    def root_token(self) -> str:
        token = (self.data / "desktop-access-token").read_text().strip()
        require(len(token) >= 32, "The gateway did not create a bootstrap credential.")
        return token

    def observe_workers(self) -> None:
        require(self.process is not None, "There is no gateway process to observe.")
        owned = descendants(self.process.pid)
        require(len(owned) >= 3, "Two isolated tenant worker processes were not observed.")
        self.observed.update(owned)
        self.observed_ports |= listening_ports(set(owned))
        require(len(self.observed_ports) >= 3, "Gateway and tenant worker listener ports were not observed.")

    def stop(self, *, verify: bool) -> None:
        if self.process is None:
            return
        process = self.process
        graceful = True
        try:
            if process.poll() is None:
                try:
                    owned = descendants(process.pid)
                    self.observed.update(owned)
                    self.observed_ports |= listening_ports(set(owned))
                except Exception:
                    # Previously captured creation identities still constrain emergency cleanup.
                    if verify:
                        raise
            if process.poll() is None:
                if os.name == "nt":
                    result = subprocess.run(self.command + ["--stop", "--data-dir", str(self.data)],
                                            cwd=self.runtime, env=self.environment, capture_output=True,
                                            timeout=15, **hidden_process_options())
                    graceful = result.returncode == 0
                else:
                    process.send_signal(signal.SIGTERM)
                try:
                    process.wait(timeout=20)
                except subprocess.TimeoutExpired:
                    graceful = False
            deadline = time.monotonic() + 8
            while time.monotonic() < deadline:
                active = [pid for pid, identity in self.observed.items() if process_identity(pid) == identity]
                if not active and not any(port_is_open(port) for port in self.observed_ports | {self.port}):
                    break
                time.sleep(0.15)
            active = [pid for pid, identity in self.observed.items() if process_identity(pid) == identity]
            ports_open = any(port_is_open(port) for port in self.observed_ports | {self.port})
            if verify:
                require(graceful and process.poll() is not None, "The gateway did not stop gracefully.")
                require(not active, "A tenant worker remained alive after gateway shutdown.")
                require(not ports_open, "A gateway or worker listener remained open after shutdown.")
        finally:
            # Emergency cleanup is restricted to creation identities captured from our process tree.
            for pid, identity in self.observed.items():
                if process_identity(pid) == identity:
                    try:
                        if os.name == "nt":
                            subprocess.run(["taskkill.exe", "/PID", str(pid), "/F"], capture_output=True,
                                           timeout=5, **hidden_process_options())
                        else:
                            os.kill(pid, signal.SIGKILL)
                    except (OSError, subprocess.SubprocessError):
                        pass
            if process.poll() is None:
                process.kill()
                process.wait(timeout=5)
            if self.log is not None:
                self.log.close()
            self.process = None
            self.log = None
            self.observed.clear()
            self.observed_ports.clear()


METHODS = {
    "teams": "GetTeamsAsync()",
    "projects": "GetProjectsAsync(System.Boolean)",
    "team_create": "CreateTeamAsync(HarnessHub.Contracts.Admin.CreateTeamCommand,HarnessHub.Contracts.Commands.CommandOptions)",
    "agent_create": "CreateAgentAsync(System.Guid,HarnessHub.Contracts.Admin.CreateAgentCommand,HarnessHub.Contracts.Commands.CommandOptions)",
    "project_create": "CreateProjectAsync(System.Guid,HarnessHub.Contracts.Admin.CreateProjectCommand,HarnessHub.Contracts.Commands.CommandOptions)",
    "message_send": "SendMessageAsync(System.Guid,HarnessHub.Contracts.Commands.SendMessageCommand,HarnessHub.Contracts.Commands.CommandOptions)",
    "message": "GetMessageAsync(System.Guid,System.Guid)",
    "snapshot": "GetSnapshotAsync(System.Guid)",
    "branches": "GetConversationBranchesAsync(System.Guid)",
    "branch_members": "GetBranchMembersAsync(System.Guid,System.Guid)",
    "members": "GetMembersAsync(System.Guid)",
    "branch_create": "CreateConversationBranchAsync(System.Guid,HarnessHub.Contracts.Branches.CreateConversationBranchCommand,HarnessHub.Contracts.Commands.CommandOptions)",
    "timeline": "GetTimelineMessagesAsync(System.Guid,System.Nullable`1[System.Guid],System.String)",
    "sessions": "GetBranchSessionsAsync(System.Guid)",
    "connector_create": "CreateConnectorAsync(System.Guid,HarnessHub.Contracts.Admin.CreateConnectorCommand,HarnessHub.Contracts.Commands.CommandOptions)",
    "token_issue": "IssueAccessTokenAsync(System.Guid,HarnessHub.Contracts.Admin.IssueAccessTokenCommand,HarnessHub.Contracts.Commands.CommandOptions)",
    "receiver_credential_issue": "IssueReceiverCredentialAsync(System.Guid,HarnessHub.Contracts.Receivers.IssueReceiverCredentialCommand,HarnessHub.Contracts.Commands.CommandOptions)",
    "discovery_accept": "AcceptDiscoveredReceiverAsync(System.Guid,HarnessHub.Contracts.Receivers.AcceptDiscoveredReceiverCommand,HarnessHub.Contracts.Commands.CommandOptions)",
    "invite": "InviteProjectMembersAsync(System.Guid,HarnessHub.Contracts.Admin.InviteProjectMembersCommand,HarnessHub.Contracts.Commands.CommandOptions)",
    "connector_revoke": "RevokeConnectorAsync(System.Guid,HarnessHub.Contracts.Commands.CommandOptions)",
    "decision_catalog": "GetDecisionProviderCatalogAsync()",
    "decision_provider": "SaveDecisionProviderAsync(HarnessHub.Contracts.Decisions.SaveDecisionProviderCommand,HarnessHub.Contracts.Commands.CommandOptions)",
    "decision_activate": "SetActiveDecisionProviderAsync(HarnessHub.Contracts.Decisions.SetActiveDecisionProviderCommand,HarnessHub.Contracts.Commands.CommandOptions)",
    "decision_proxy": "GetDecisionServerProxyAsync()",
    "decision_set_proxy": "SetDecisionServerProxyAsync(HarnessHub.Contracts.Decisions.SetDecisionServerProxyCommand,HarnessHub.Contracts.Commands.CommandOptions)",
    "decision_presets": "GetDecisionPresetsAsync(System.Guid)",
    "decision_preset": "GetDecisionPresetAsync(System.Guid,System.Guid)",
    "decision_save_preset": "SaveDecisionPresetAsync(System.Guid,HarnessHub.Contracts.Decisions.SaveDecisionPresetCommand,HarnessHub.Contracts.Commands.CommandOptions)",
    "decision_rules": "GetDecisionProjectRulesAsync(System.Guid,System.Guid)",
    "decision_import": "ImportDecisionPresetAsync(System.Guid,HarnessHub.Contracts.Decisions.ImportDecisionPresetCommand,HarnessHub.Contracts.Commands.CommandOptions)",
}


@dataclass
class Tenant:
    client_id: str
    enrollment_key: str
    name: str
    tenant_id: str = ""
    token: str = ""
    hub_id: str = ""
    team_id: str = ""
    agent_id: str = ""
    project_id: str = ""
    repository: str = ""
    message_id: str = ""
    attachment_ref: str = ""
    avatar_ref: str = ""
    native_token: str = ""
    receiver_credential: str = ""
    opaque_token: str = ""
    opaque_connector_id: str = ""
    opaque_revoked: bool = False


def enrollment(api: Api, root: str, tenant: Tenant, key: str | None = None) -> Response:
    body = {"client_id": tenant.client_id, "client_name": tenant.name}
    if key is not None:
        body["enrollment_key"] = key
    return api.request("POST", DESKTOP + "/tenants/enroll", token=root, client_id=tenant.client_id, body=body)


def desktop(api: Api, tenant: Tenant, method: str, path: str, **kwargs) -> Response:
    return api.request(method, DESKTOP + path, token=tenant.token, client_id=tenant.client_id, **kwargs)


def rpc(api: Api, tenant: Tenant, service: str, method: str, arguments: list, *, expected: int = 200):
    response = desktop(api, tenant, "POST", "/rpc/" + service,
                       body={"method": METHODS[method], "arguments": arguments})
    require(response.status == expected, "A tenant business RPC returned an unexpected status.")
    return response.json()


def options() -> dict:
    return {"idempotency_key": "tenant-test-" + uuid.uuid4().hex}


def png_bytes(red: int) -> bytes:
    def chunk(kind: bytes, payload: bytes) -> bytes:
        return struct.pack(">I", len(payload)) + kind + payload + struct.pack(">I", zlib.crc32(kind + payload))
    pixels = b"".join(b"\x00" + bytes([red, 0x61, 0xA3]) * 16 for _ in range(16))
    return (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", 16, 16, 8, 2, 0, 0, 0))
            + chunk(b"IDAT", zlib.compress(pixels)) + chunk(b"IEND", b""))


def expect_denied(response: Response) -> None:
    require(response.status in (401, 403, 404), "An unauthorized or cross-tenant request did not fail closed.")


def seed(api: Api, tenant: Tenant, label: str, body: str, image: bytes) -> None:
    tenant.team_id = rpc(api, tenant, "admin", "team_create", [{"name": label + " team"}, options()])["data"]["team_id"]
    tenant.agent_id = rpc(api, tenant, "admin", "agent_create", [tenant.team_id,
        {"name": label + " friend", "role": None, "responsibilities": "Fixed synthetic test role"}, options()])["data"]["agent_id"]
    tenant.repository = r"D:\Synthetic\Tenant-A-Workspace" if label == "A" else "/home/synthetic/tenant-b"
    project = rpc(api, tenant, "admin", "project_create", [tenant.team_id,
        {"name": label + " group", "repository": tenant.repository, "member_agent_ids": [tenant.agent_id]}, options()])["data"]
    tenant.project_id = project["project_id"]
    require(project["repository"] == tenant.repository,
            "Project creation rewrote the Windows or POSIX repository metadata.")
    sent = rpc(api, tenant, "commands", "message_send", [tenant.project_id,
        {"body": body, "client_message_id": "fixed-" + label,
         "attachments": [{"name": label + ".png", "data_base64": base64.b64encode(image).decode()}]}, options()])
    tenant.message_id = sent["data"]["message_id"]
    message = rpc(api, tenant, "queries", "message", [tenant.project_id, tenant.message_id])
    tenant.attachment_ref = message["attachments"][0]["storage_ref"]
    snapshot = rpc(api, tenant, "queries", "snapshot", [tenant.project_id])
    require(snapshot["project"]["repository"] == tenant.repository,
            "The service remapped or auto-read a foreign-machine repository path.")


def native_credential(api: Api, tenant: Tenant) -> None:
    connector = rpc(api, tenant, "admin", "connector_create", [tenant.agent_id,
        {"entry_type": "http", "capabilities": ["http"], "project_allowlist": [tenant.project_id],
         "harness_name": "fixed-tenant-test", "harness_version": "1"}, options()])["data"]["connector_id"]
    tenant.native_token = rpc(api, tenant, "admin", "token_issue", [connector, {}, options()])["data"]["token"]
    prefix, tenant_hex, secret = tenant.native_token.split(".")
    require(prefix == "hhc" and tenant_hex == uuid.UUID(tenant.tenant_id).hex and len(secret) >= 32,
            "The native credential is not bound to its issuing tenant.")


def check_native_projects(api: Api, tenant: Tenant, other: Tenant) -> None:
    response = api.request("GET", "/api/v1/projects", token=tenant.native_token)
    require(response.status == 200, "The tenant's native credential could not read its own project list.")
    ids = {project["project_id"] for project in response.json()["data"]["projects"]}
    require(tenant.project_id in ids and other.project_id not in ids, "Native project discovery crossed tenant boundaries.")
    expect_denied(api.request("GET", f"/api/v1/projects/{other.project_id}/messages/{other.message_id}", token=tenant.native_token))


def discover_opaque_connector(api: Api, tenant: Tenant, other: Tenant) -> None:
    issued = rpc(api, tenant, "admin", "receiver_credential_issue", [tenant.team_id,
                 {"label": "Fixed synthetic receiver credential"}, options()])["data"]
    tenant.receiver_credential = issued["token"]
    require(tenant.receiver_credential.startswith("hhr_"), "The receiver discovery credential lost its documented prefix.")
    tenant.opaque_token = secrets.token_urlsafe(48)
    announcement = {
        "installation_id": str(uuid.uuid4()), "proposed_token": tenant.opaque_token,
        "harness": {"name": "Synthetic discovery harness", "version": "1"},
        "receiver": {"name": "Synthetic discovery receiver", "version": "1"},
        "host": "Synthetic receiver host", "suggested_name": "Synthetic discovered friend",
        "entry_type": "http", "capabilities": ["http"]
    }
    announced = api.request("POST", "/api/v1/receivers/announce", token=tenant.receiver_credential, body=announcement)
    require(announced.status == 200 and announced.json()["data"]["status"] == "pending",
            "A tenant receiver credential could not create a pending discovery through the gateway.")
    discovery_id = announced.json()["data"]["discovery_id"]
    accepted = rpc(api, tenant, "admin", "discovery_accept", [discovery_id,
                   {"name": "Synthetic discovered friend", "role": None}, options()])["data"]
    tenant.opaque_connector_id = accepted["connector"]["connector_id"]
    rpc(api, tenant, "admin", "invite", [tenant.project_id,
        {"members": [{"agent_id": accepted["agent"]["agent_id"], "connector_id": tenant.opaque_connector_id}]}, options()])
    verify_opaque_projects(api, tenant, other)


def verify_opaque_projects(api: Api, tenant: Tenant, other: Tenant) -> None:
    response = api.request("GET", "/api/v1/projects", token=tenant.opaque_token)
    require(response.status == 200, "The accepted receiver's own opaque proposed token could not route through the gateway.")
    ids = {project["project_id"] for project in response.json()["data"]["projects"]}
    require(tenant.project_id in ids and other.project_id not in ids,
            "The accepted opaque receiver token discovered another tenant's project.")
    expect_denied(api.request("GET", f"/api/v1/projects/{other.project_id}/snapshot", token=tenant.opaque_token))


def revoke_opaque_connector(api: Api, tenant: Tenant) -> None:
    rpc(api, tenant, "admin", "connector_revoke", [tenant.opaque_connector_id, options()])
    tenant.opaque_revoked = True
    expect_denied(api.request("GET", "/api/v1/projects", token=tenant.opaque_token))


def inspect_databases(gateway: Gateway, tenants: list[Tenant]) -> None:
    for index, tenant in enumerate(tenants):
        database = gateway.data / "tenants" / uuid.UUID(tenant.tenant_id).hex / "harnesshub.db"
        require(database.is_file(), "A tenant database was not created in its isolated directory.")
        connection = sqlite3.connect(database.as_uri() + "?mode=ro", uri=True)
        try:
            messages = [row[0] for row in connection.execute("SELECT body FROM messages")]
            require((CANARY_A if index == 0 else CANARY_B) in messages, "A tenant database lost its own synthetic message.")
            require((CANARY_B if index == 0 else CANARY_A) not in messages, "A tenant database contains the other tenant's message.")
            other_canary = CANARY_B if index == 0 else CANARY_A
            require(not any(other_canary in statement for statement in connection.iterdump()),
                    "Another tenant's body leaked into a command, event, inbox or other persisted record.")
            own_project = connection.execute("SELECT count(*) FROM projects WHERE id = ?", (tenant.project_id,)).fetchone()[0]
            other_project = connection.execute("SELECT count(*) FROM projects WHERE id = ?", (tenants[1 - index].project_id,)).fetchone()[0]
            require(own_project == 1 and other_project == 0, "A tenant database contains another tenant's group configuration.")
        finally:
            connection.close()


def run_scenarios(gateway: Gateway, record, check_expiry: bool = False) -> None:
    api = gateway.api
    tenants = [Tenant(str(uuid.uuid4()), secrets.token_hex(32), "Synthetic device A"),
               Tenant(str(uuid.uuid4()), secrets.token_hex(32), "Synthetic device B")]
    a, b = tenants
    images = [png_bytes(0x35), png_bytes(0xC8)]
    root = ""

    def start_and_guard():
        nonlocal root
        gateway.start()
        root = gateway.root_token()
        for token in (None, root):
            expect_denied(api.request("GET", DESKTOP + "/connection", token=token, client_id=a.client_id))
            expect_denied(api.request("POST", DESKTOP + "/rpc/admin", token=token, client_id=a.client_id,
                                      body={"method": METHODS["teams"], "arguments": []}))
            expect_denied(api.request("GET", "/api/v1/projects", token=token))
    record("bootstrap_and_anonymous_are_not_tenant_business_credentials", start_and_guard)

    def enroll_two():
        for tenant in tenants:
            result = enrollment(api, root, tenant, tenant.enrollment_key)
            require(result.status == 200, "A synthetic device could not enroll.")
            data = result.json()
            tenant.tenant_id, tenant.token = data["tenant_id"], data["access_token"]
            require(data["client_id"] == tenant.client_id, "Enrollment returned the wrong device identity.")
            repeat = enrollment(api, root, tenant, tenant.enrollment_key)
            require(repeat.status == 200 and repeat.json()["tenant_id"] == tenant.tenant_id,
                    "Repeated enrollment did not preserve the device-to-tenant mapping.")
            require(repeat.json()["access_token"] == tenant.token,
                    "An idempotent enrollment replaced the device's original tenant credential.")
        require(a.tenant_id != b.tenant_id and a.token != b.token, "Separate devices received a shared tenant credential.")
    record("devices_enroll_into_distinct_stable_tenants", enroll_two)

    if check_expiry:
        expiring = desktop(api, b, "POST", "/devices/invitations").json()
        expiring_claim = api.request("POST", DESKTOP + "/devices/claim",
                                     token=expiring["invitation_token"], body={"name": "Expired tablet"}).json()
        expiry_deadline = time.monotonic() + 91

    def reject_impersonation():
        for key in (None, secrets.token_hex(32)):
            response = enrollment(api, root, a, key)
            require(response.status in (400, 401, 403, 422), "Enrollment without the original device proof did not fail closed.")
            require(b"access_token" not in response.body, "An impersonated enrollment returned a credential field.")
    record("public_device_id_and_bootstrap_token_cannot_recover_another_tenant", reject_impersonation)

    def bound_device_header():
        for client_id in (None, b.client_id):
            expect_denied(api.request("GET", DESKTOP + "/connection", token=a.token, client_id=client_id))
    record("desktop_credentials_require_the_bound_device_header", bound_device_header)

    def forged_desktop():
        forged = "hht." + uuid.UUID(b.tenant_id).hex + "." + a.token.split(".")[2]
        expect_denied(api.request("GET", DESKTOP + "/connection", token=forged, client_id=b.client_id))
    record("changing_only_desktop_token_tenant_prefix_does_not_grant_access", forged_desktop)

    def independent_identity():
        for tenant in tenants:
            response = desktop(api, tenant, "GET", "/connection")
            require(response.status == 200, "A valid enrolled desktop credential was rejected.")
            data = response.json()
            require(data["tenant_id"] == tenant.tenant_id, "Desktop probe returned another tenant identity.")
            tenant.hub_id = data["meta"]["hub_instance_id"]
        require(a.hub_id and b.hub_id and a.hub_id != b.hub_id, "Tenants share a Hub instance identity.")
    record("tenant_probes_report_distinct_persistent_hub_identities", independent_identity)

    record("both_tenants_commit_separate_teams_groups_messages_and_attachments",
           lambda: [seed(api, tenant, label, body, image) for tenant, label, body, image in
                    zip(tenants, ("A", "B"), (CANARY_A, CANARY_B), images)])

    paired = Tenant("", "", "Synthetic tablet")

    def link_device():
        invite = desktop(api, a, "POST", "/devices/invitations").json()
        ticket = invite["invitation_token"]
        path = "/devices/invitations/" + invite["invitation_id"]

        def claim(_):
            return api.request("POST", DESKTOP + "/devices/claim", token=ticket, body={"name": paired.name})

        with ThreadPoolExecutor(max_workers=2) as pool:
            results = list(pool.map(claim, range(2)))
        require(sorted(r.status for r in results) == [200, 404], "An invitation was not single-use.")
        result = next(r.json() for r in results if r.status == 200)
        paired.client_id, paired.token = result["client_id"], result["access_token"]
        require(paired.token != a.token and paired.client_id != a.client_id, "Device reused desktop identity.")
        expect_denied(desktop(api, paired, "GET", "/connection"))
        pending = desktop(api, a, "GET", "/devices").json()["pending"]
        require(pending["code"] == result["code"] and pending["name"] == paired.name, "Wrong pairing challenge.")
        approval = path + "/approve/" + paired.client_id
        require(desktop(api, b, "POST", approval).status == 404, "Foreign tenant approved invitation.")
        require(desktop(api, a, "POST", approval).status == 204, "Device approval failed.")
        require(desktop(api, a, "POST", approval).status == 404, "Approval replay succeeded.")
        require(desktop(api, paired, "GET", "/connection").json()["tenant_id"] == a.tenant_id,
                "Device did not connect to the original tenant.")
        listing = desktop(api, a, "GET", "/devices").json()
        require(listing["pending"] is None and [d["client_id"] for d in listing["devices"]] == [paired.client_id],
                "Approved devices did not match.")
        storage = gateway.data / "tenants" / uuid.UUID(a.tenant_id).hex / "linked-devices.json"
        require(all(secret not in storage.read_text() for secret in (ticket, paired.token, a.token)),
                "A raw credential leaked to linked device storage.")
        expect_denied(api.request("GET", DESKTOP + "/connection", token=paired.token, client_id=a.client_id))
        expect_denied(desktop(api, paired, "GET", "/devices"))
        expect_denied(desktop(api, paired, "POST", "/devices/invitations"))
        expect_denied(desktop(api, paired, "POST", "/session/renew", session_id=str(uuid.uuid4())))
        expect_denied(api.request("GET", "/api/v1/projects", token=paired.token))
        rpc(api, paired, "admin", "teams", [], expected=403)
        expect_denied(desktop(api, paired, "GET", "/files?storage_ref=unavailable"))
        expect_denied(desktop(api, paired, "DELETE", "/session", session_id=str(uuid.uuid4())))
        expect_denied(api.request("POST", "/mcp", token=paired.token, body={}))
        require([p["project_id"] for p in rpc(api, paired, "queries", "projects", [False])["projects"]] == [a.project_id],
                "Linked device could not list the original tenant's conversations.")
        rpc(api, paired, "queries", "branches", [a.project_id])
        rpc(api, paired, "commands", "message_send", [a.project_id, {"body": "blocked"}, options()], expected=403)
        rpc(api, paired, "queries", "message", [b.project_id, b.message_id], expected=404)
        require(rpc(api, paired, "queries", "message", [a.project_id, a.message_id])["body"] == CANARY_A,
                "A linked device could not read the original message.")
        require(desktop(api, b, "DELETE", "/devices/" + paired.client_id).status == 404,
                "A foreign tenant revoked another tenant's device.")
    record("one_time_pairing_requires_owner_approval_and_grants_only_chat_reads", link_device)

    permission = f"/devices/{paired.client_id}/chat-send/"
    text = {"project_id": a.project_id, "body": "Synthetic tablet text\n第二行",
            "client_message_id": str(uuid.uuid4()), "idempotency_key": str(uuid.uuid4())}
    receipt = {}
    directed = {}

    def check_permission(enabled: bool):
        legacy = desktop(api, a, "GET", "/devices").json()
        require("supports_chat_send" not in legacy and "chat_send" not in legacy["devices"][0],
                "An old desktop received unknown linked-device fields.")
        listing = desktop(api, a, "GET", "/devices?chat_send=1").json()
        require(listing.get("supports_chat_send") is True and listing["devices"][0].get("chat_send") is enabled,
                "Desktop permission listing did not reflect the linked device grant.")
        probe = desktop(api, paired, "GET", "/device-chat")
        require(probe.status == 200 and probe.json().get("chat_send") is enabled,
                "Device permission did not agree with the owner.")
        require(probe.json().get("supports_targets") is True, "Target support was not advertised.")

    def device_grant():
        check_permission(False)
        branches = rpc(api, paired, "queries", "branches", [a.project_id])
        # A desktop may be on a different branch while the tablet is composing.
        created = rpc(api, a, "admin", "branch_create", [a.project_id, {
            "expected_branch_revision": branches["branch_revision"],
            "expected_active_branch_id": branches["active_branch_id"], "create_only": True}, options()])["data"]
        text["branch_id"] = next(row["branch_id"] for row in created["branches"]
                                 if row["branch_id"] != created["active_branch_id"])
        expect_denied(desktop(api, paired, "POST", permission + "true"))
        expect_denied(desktop(api, b, "POST", permission + "true"))
        rpc(api, paired, "queries", "branch_members", [a.project_id, text["branch_id"]], expected=403)
        require(desktop(api, paired, "POST", "/device-chat", body=text).status == 403,
                "A new or self-authorized device could send.")
        require(desktop(api, a, "POST", permission + "true").status == 204, "Owner failed to grant chat send.")
        check_permission(True)
        rpc(api, paired, "commands", "message_send", [a.project_id,
            {"body": "Blocked desktop command", "client_message_id": str(uuid.uuid4())}, options()], expected=403)
        rpc(api, paired, "admin", "teams", [], expected=403)
        rpc(api, paired, "queries", "members", [a.project_id], expected=403)
        foreign = rpc(api, b, "queries", "branches", [b.project_id])["active_branch_id"]
        rpc(api, paired, "queries", "branch_members", [b.project_id, foreign], expected=404)
        rpc(api, paired, "queries", "branch_members", [a.project_id, foreign], expected=404)
        expect_denied(desktop(api, paired, "POST", "/device-chat", body={
            **text, "project_id": b.project_id, "branch_id": foreign, "idempotency_key": str(uuid.uuid4())}))
        for invalid in (dict(text, mentions=[b.agent_id]), dict(text, mentions=[str(uuid.UUID(int=0))]),
                        dict(text, attachments=[]), dict(text, start_new_branch=True),
                        dict(text, body="   "), {k: v for k, v in text.items() if k != "branch_id"}):
            invalid.update(client_message_id=str(uuid.uuid4()), idempotency_key=str(uuid.uuid4()))
            require(desktop(api, paired, "POST", "/device-chat", body=invalid).status in (400, 422),
                    "Device endpoint accepted a non-text command or an implicit destination.")
    record("only_owner_can_grant_device_text_send_without_other_rpc_or_tenant_access", device_grant)

    def verify_device_text():
        for reader in (a, paired):
            page = rpc(api, reader, "queries", "timeline", [a.project_id, text["branch_id"], None])
            rows = [row for row in page["items"] if row["body"] == text["body"]]
            original = rpc(api, reader, "queries", "message", [a.project_id, a.message_id])
            require(len(rows) == 1 and rows[0]["message_id"] == receipt["message_id"] and
                    rows[0]["branch_id"] == text["branch_id"] and not rows[0]["mentions"] and
                    not rows[0]["attachments"] and rows[0]["author_principal_id"] == original["author_principal_id"],
                    "Tablet and desktop did not see exactly one user text on the chosen branch.")
        require(rpc(api, a, "queries", "branches", [a.project_id])["active_branch_id"] != text["branch_id"],
                "Sending changed the desktop's active branch.")

    def device_text():
        sent = desktop(api, paired, "POST", "/device-chat", body=text)
        require(sent.status == 200, "An authorized device could not send text.")
        receipt.update(sent.json())
        require(receipt.get("message_id") and receipt.get("client_message_id") == text["client_message_id"],
                "Device receipt did not identify the submitted message.")
        for retry in (text, dict(text, idempotency_key=str(uuid.uuid4()))):
            replay = desktop(api, paired, "POST", "/device-chat", body=retry)
            require(replay.status == 200 and replay.json() == receipt, "Retry did not return the original receipt.")
        conflict = desktop(api, paired, "POST", "/device-chat", body=dict(text, body="Changed text"))
        require(conflict.status == 409, "Reusing the same keys for different text did not conflict.")
        verify_device_text()
    record("device_sends_one_text_to_explicit_branch_and_replays_both_receipt_keys", device_text)

    def device_targets():
        branch_id = text["branch_id"]
        roster = rpc(api, paired, "queries", "branch_members", [a.project_id, branch_id])
        require(roster == {"members": [{"agent_id": a.agent_id, "name": "A friend"}]},
                "Device roster included extra desktop data or missed a branch member.")

        def payload(body, **targets):
            return dict(text, body=body, client_message_id=str(uuid.uuid4()),
                        idempotency_key=str(uuid.uuid4()), **targets)

        def send_once(request):
            first = desktop(api, paired, "POST", "/device-chat", body=request)
            require(first.status == 200 and first.json()["client_message_id"] == request["client_message_id"],
                    "Directed message could not be sent.")
            retry = desktop(api, paired, "POST", "/device-chat", body=request)
            require(retry.status == 200 and retry.json() == first.json(),
                    "Directed retry did not return its original receipt.")
            return first.json()["message_id"]

        cross = payload("Cross-branch reply", parent_message_id=a.message_id)
        require(desktop(api, paired, "POST", "/device-chat", body=cross).status in (404, 409, 422),
                "A tablet replied to a message outside its selected branch.")
        mentioned = payload("Mention", mentions=[a.agent_id])
        root_id = send_once(mentioned)
        reply = payload("Reply", parent_message_id=root_id)
        reply_id = send_once(reply)
        directed.update(payload("Reply to reply", parent_message_id=reply_id, mentions=[a.agent_id]))
        nested_id = send_once(directed)
        for changed in (dict(directed, mentions=[]), dict(directed, parent_message_id=root_id)):
            require(desktop(api, paired, "POST", "/device-chat", body=changed).status == 409,
                    "A directed retry changed its intended recipient or reply target.")
        for reader in (a, paired):
            rows = rpc(api, reader, "queries", "timeline", [a.project_id, branch_id, None])["items"]
            require(not any(row["body"] == cross["body"] for row in rows), "Rejected reply was stored.")
            for request, identity in ((mentioned, root_id), (reply, reply_id), (directed, nested_id)):
                matches = [row for row in rows if row["body"] == request["body"]]
                require(len(matches) == 1 and matches[0]["message_id"] == identity and
                        matches[0]["branch_id"] == branch_id and matches[0]["mentions"] == request.get("mentions", []) and
                        matches[0]["reply_to_message_id"] == request.get("parent_message_id") and
                        matches[0]["parent_message_id"] == (root_id if identity != root_id else None),
                        "A device mention or reply was duplicated, lost, or linked to the wrong target.")
    record("device_sees_only_branch_names_and_ids_and_retries_mentions_and_nested_replies", device_targets)

    def isolated_lists():
        for tenant, other in ((a, b), (b, a)):
            projects = rpc(api, tenant, "queries", "projects", [False])["projects"]
            teams = rpc(api, tenant, "admin", "teams", [])["teams"]
            require({p["project_id"] for p in projects} == {tenant.project_id}, "A desktop project list crossed tenant boundaries.")
            require(projects[0]["repository"] == tenant.repository,
                    "A project projection changed its exact Windows or POSIX repository path.")
            require({team["team_id"] for team in teams} == {tenant.team_id}, "A desktop team list crossed tenant boundaries.")
            require(other.project_id not in json.dumps(projects), "Another tenant's group leaked in a list projection.")
    record("desktop_team_and_group_lists_do_not_sync_between_devices", isolated_lists)

    def guessed_ids():
        for tenant, other in ((a, b), (b, a)):
            for method, arguments in (("message", [other.project_id, other.message_id]),
                                      ("snapshot", [other.project_id]), ("branches", [other.project_id]),
                                      ("sessions", [other.project_id])):
                service = "admin" if method == "sessions" else "queries"
                response = desktop(api, tenant, "POST", "/rpc/" + service,
                                   body={"method": METHODS[method], "arguments": arguments})
                require(response.status == 404, "Guessed foreign group/message/session IDs were visible.")
            expect_denied(desktop(api, tenant, "GET", f"/projects/{other.project_id}/events?after=0"))
    record("guessed_foreign_ids_cannot_read_history_branches_sessions_or_events", guessed_ids)

    def attachment_isolation():
        for index, tenant in enumerate(tenants):
            other = tenants[1 - index]
            path = f"/projects/{tenant.project_id}/attachments?storage_ref=" + urllib.parse.quote(tenant.attachment_ref, safe="")
            own = desktop(api, tenant, "GET", path)
            require(own.status == 200 and own.body == images[index], "A tenant could not download its own exact attachment bytes.")
            foreign = "/files?storage_ref=" + urllib.parse.quote(other.attachment_ref, safe="")
            expect_denied(desktop(api, tenant, "GET", foreign))
    record("attachment_files_are_isolated_even_when_foreign_hashes_are_known", attachment_isolation)

    def avatars():
        for index, tenant in enumerate(tenants):
            tenant.avatar_ref = "avatar:" + hashlib.sha256(images[index]).hexdigest()[:32] + ".png"
            uploaded = desktop(api, tenant, "PUT", "/avatars/" + urllib.parse.quote(tenant.avatar_ref, safe=""),
                               raw=images[index], content_type="image/png")
            require(uploaded.status == 200, "A tenant could not upload a valid synthetic avatar.")
            own = desktop(api, tenant, "GET", "/files?storage_ref=" + urllib.parse.quote(tenant.avatar_ref, safe=""))
            require(own.status == 200 and own.body == images[index], "A tenant avatar roundtrip changed the bytes.")
        for tenant, other in ((a, b), (b, a)):
            expect_denied(desktop(api, tenant, "GET", "/files?storage_ref=" + urllib.parse.quote(other.avatar_ref, safe="")))
    record("avatar_files_do_not_cross_tenant_file_stores", avatars)

    def native_tokens():
        for tenant in tenants:
            native_credential(api, tenant)
        for tenant, other in ((a, b), (b, a)):
            check_native_projects(api, tenant, other)
            discover_opaque_connector(api, tenant, other)
    record("native_issued_and_discovered_opaque_credentials_discover_only_their_issuing_tenant", native_tokens)

    def forged_native_and_kinds():
        forged = "hhc." + uuid.UUID(b.tenant_id).hex + "." + a.native_token.split(".")[2]
        expect_denied(api.request("GET", "/api/v1/projects", token=forged))
        expect_denied(api.request("GET", DESKTOP + "/connection", token=a.native_token, client_id=a.client_id))
        expect_denied(api.request("GET", "/api/v1/projects", token=a.token, client_id=a.client_id))
        false_receiver = a.receiver_credential.rsplit(".", 1)[0] + "." + secrets.token_hex(32)
        expect_denied(api.request("POST", "/api/v1/receivers/announce", token=false_receiver, body={}))
        expect_denied(api.request("POST", "/api/v1/receivers/announce", token=a.native_token, body={}))
        expect_denied(api.request("POST", "/api/v1/receivers/announce", token=a.opaque_token, body={}))
        expect_denied(api.request("GET", "/api/v1/projects", token=a.receiver_credential))
        revoke_opaque_connector(api, b)
    record("forged_native_and_discovery_credentials_wrong_kinds_and_revoked_opaque_tokens_fail_closed", forged_native_and_kinds)

    def unknown_tokens():
        for token in ("hht." + uuid.uuid4().hex + "." + secrets.token_hex(32),
                      "hhc." + uuid.uuid4().hex + "." + secrets.token_hex(32), "arbitrary-invalid-credential"):
            path = "/api/v1/projects" if token.startswith("hhc.") else DESKTOP + "/connection"
            expect_denied(api.request("GET", path, token=token, client_id=a.client_id))
    record("unknown_and_fabricated_credentials_cannot_open_tenant_business", unknown_tokens)

    record("physical_sqlite_databases_contain_only_their_own_group_and_body_canaries",
           lambda: inspect_databases(gateway, tenants))

    def private_registry():
        registry = gateway.data / "tenants.json"
        require(registry.is_file(), "The gateway did not persist its device-to-tenant registry.")
        content = registry.read_text()
        data = json.loads(content)
        require(len(data["tenants"]) == 2, "The registry did not retain exactly the enrolled test devices.")
        tenant_directories = {entry.name for entry in (gateway.data / "tenants").iterdir() if entry.is_dir()}
        require(tenant_directories == {uuid.UUID(tenant.tenant_id).hex for tenant in tenants},
                "An unknown credential created an unregistered tenant data directory.")
        for secret in [root] + [value for t in tenants for value in
                               (t.token, t.native_token, t.enrollment_key, t.receiver_credential, t.opaque_token)]:
            require(secret not in content, "The registry persisted a plaintext private credential.")
        require(CANARY_A not in content and CANARY_B not in content, "Conversation bodies leaked into the gateway registry.")
        gateway.observe_workers()
        for port in gateway.observed_ports - {gateway.port}:
            internal = Api(f"https://127.0.0.1:{port}", allow_private_test_certificate=True)
            expect_denied(internal.request("GET", DESKTOP + "/connection", token=a.token, client_id=a.client_id))
    record("gateway_registry_protects_credentials_and_worker_ports_reject_direct_bypass", private_registry)

    if check_expiry:
        def expired_approval():
            time.sleep(max(0, expiry_deadline - time.monotonic()))
            path = f"/devices/invitations/{expiring['invitation_id']}/approve/{expiring_claim['client_id']}"
            require(desktop(api, b, "POST", path).status == 404, "An expired device request was approved.")
            expect_denied(api.request("GET", DESKTOP + "/connection", token=expiring_claim["access_token"],
                                      client_id=expiring_claim["client_id"]))
            require(desktop(api, b, "GET", "/devices").json()["pending"] is None,
                    "An expired request remained pending.")
        record("expired_device_claim_cannot_be_approved", expired_approval)

    record("gateway_shutdown_reaps_workers_and_releases_their_listener_ports", lambda: gateway.stop(verify=True))

    def restart_state():
        gateway.start()
        require(gateway.process is not None and tenant_worker_count(gateway.process.pid) == 0,
                "A clean gateway restart eagerly started tenant workers.")
        fake_prefixed = a.native_token.rsplit(".", 1)[0] + "." + secrets.token_hex(32)
        fake_receiver = a.receiver_credential.rsplit(".", 1)[0] + "." + secrets.token_hex(32)
        for token, path, method in ((fake_prefixed, "/api/v1/projects", "GET"),
                                    (secrets.token_urlsafe(48), "/api/v1/projects", "GET"),
                                    (b.opaque_token, "/api/v1/projects", "GET"),
                                    (fake_receiver, "/api/v1/receivers/announce", "POST")):
            expect_denied(api.request(method, path, token=token, body={} if method == "POST" else None))
        require(tenant_worker_count(gateway.process.pid) == 0,
                "A forged or revoked native credential started a tenant worker before authentication.")
        for tenant, other, canary in ((a, b, CANARY_A), (b, a, CANARY_B)):
            response = desktop(api, tenant, "GET", "/connection")
            require(response.status == 200, "A persisted desktop token failed after service restart.")
            data = response.json()
            require(data["tenant_id"] == tenant.tenant_id and data["meta"]["hub_instance_id"] == tenant.hub_id,
                    "A tenant or Hub identity changed on restart.")
            message = rpc(api, tenant, "queries", "message", [tenant.project_id, tenant.message_id])
            require(message["body"] == canary, "A tenant lost its own history during service restart.")
            check_native_projects(api, tenant, other)
            if not tenant.opaque_revoked:
                verify_opaque_projects(api, tenant, other)
        isolated_lists()
    record("restart_rejects_forged_native_tokens_before_worker_start_and_preserves_each_tenants_own_state", restart_state)

    def revoke_device_send():
        check_permission(True)
        replay = desktop(api, paired, "POST", "/device-chat", body=text)
        require(replay.status == 200 and replay.json() == receipt, "Restart lost the device send receipt.")
        require(desktop(api, a, "POST", permission + "false").status == 204, "Owner failed to revoke chat send.")
        check_permission(False)
        rpc(api, paired, "queries", "branch_members", [a.project_id, text["branch_id"]], expected=403)
        fresh = dict(text, client_message_id=str(uuid.uuid4()), idempotency_key=str(uuid.uuid4()))
        for request in (text, fresh, directed):
            require(desktop(api, paired, "POST", "/device-chat", body=request).status == 403,
                    "A revoked send permission still allowed a retry or new message.")
        verify_device_text()
    record("restart_preserves_chat_grant_and_receipt_then_revocation_keeps_device_reads", revoke_device_send)

    def device_stream():
        probe = desktop(api, paired, "GET", "/connection")
        require(probe.status == 200 and probe.json()["meta"]["hub_instance_id"] == a.hub_id,
                "Linked device identity did not survive restart.")
        cursor = rpc(api, a, "queries", "snapshot", [a.project_id])["event_cursor"]
        request = urllib.request.Request(api.url + DESKTOP + f"/projects/{a.project_id}/events?after={cursor}",
            headers={VERSION_HEADER: "1", CLIENT_HEADER: paired.client_id, "Authorization": "Bearer " + paired.token})
        with api.opener.open(request, timeout=8) as stream:
            require(stream.readline().startswith(b": connected"), "Linked stream did not open.")
            sent = rpc(api, a, "commands", "message_send",
                       [a.project_id, {"body": "Synthetic followup", "client_message_id": uuid.uuid4().hex}, options()])
            for _ in range(20):
                line = stream.readline()
                if line.startswith(b"data: "):
                    event = json.loads(line[6:])
                    if event["entity_id"] == sent["data"]["message_id"]:
                        require(event["seq"] > cursor and event["payload"] == {} and event["type"] == "message.created",
                                "Device event was not a bounded message reference.")
                        break
            else:
                raise TestFailure("Device missed a new message event.")
            require(desktop(api, a, "DELETE", "/devices/" + paired.client_id).status == 204, "Revoke failed.")
            try:
                require(not stream.read(32).strip(), "Revoked stream still delivering.")
            except (http.client.IncompleteRead, ConnectionResetError):
                pass
        expect_denied(desktop(api, paired, "GET", "/connection"))
        require(desktop(api, a, "GET", "/connection").status == 200, "Revocation disconnected the desktop.")
        invite = desktop(api, a, "POST", "/devices/invitations").json()
        require(desktop(api, a, "DELETE", "/devices/invitations/" + invite["invitation_id"]).status == 204,
                "Could not cancel invitation.")
        require(api.request("POST", DESKTOP + "/devices/claim", token=invite["invitation_token"],
                            body={"name": "cancelled"}).status == 404, "Cancelled invitation accepted.")
    record("restart_preserves_link_and_revocation_closes_active_stream_only_for_that_device", device_stream)

    def persistent_mapping_and_assets():
        require(gateway.root_token() == root, "The service unexpectedly replaced its bootstrap credential.")
        for index, tenant in enumerate(tenants):
            result = enrollment(api, root, tenant, tenant.enrollment_key)
            require(result.status == 200 and result.json()["tenant_id"] == tenant.tenant_id,
                    "Device reenrollment after restart created another tenant.")
            require(result.json()["access_token"] == tenant.token, "Device reenrollment after restart replaced its credential.")
            avatar = desktop(api, tenant, "GET", "/files?storage_ref=" + urllib.parse.quote(tenant.avatar_ref, safe=""))
            require(avatar.status == 200 and avatar.body == images[index], "A tenant lost its private avatar on restart.")
        inspect_databases(gateway, tenants)
        revoke_opaque_connector(api, a)
        check_native_projects(api, a, b)
        gateway.observe_workers()
    record("restart_preserves_device_mapping_private_assets_and_database_separation", persistent_mapping_and_assets)

    def revocation_restart():
        gateway.stop(verify=True)
        gateway.start()
        expect_denied(desktop(api, paired, "GET", "/connection"))
        require(desktop(api, a, "GET", "/devices").json()["devices"] == [],
                "Revoked device reappeared after restart.")
        require(gateway.process is not None and tenant_worker_count(gateway.process.pid) == 0,
                "A revoked device started a worker.")
    record("revoked_device_stays_revoked_after_gateway_restart", revocation_restart)

    def final_shutdown():
        gateway.stop(verify=True)
        require(gateway.sentinel.read_bytes() == LEGACY_SENTINEL, "The tenant lifecycle changed the legacy root database sentinel.")
    record("final_shutdown_leaves_no_worker_ports_and_never_modifies_legacy_root_database", final_shutdown)


def run_decision_scenarios(gateway: Gateway, record) -> None:
    """Real gateway/worker persistence, using fake credentials and no provider calls."""
    api = gateway.api
    tenants = [Tenant(str(uuid.uuid4()), secrets.token_hex(32), "Decision test A"),
               Tenant(str(uuid.uuid4()), secrets.token_hex(32), "Decision test B")]
    fake_keys = ["SYNTHETIC_DECISION_TENANT_A_KEY", "SYNTHETIC_DECISION_TENANT_B_KEY"]
    expected: list[dict] = []
    key_digests: list[bytes] = []
    gateway_key = gateway.runtime / "must-not-be-inherited.key"
    gateway.environment["HARNESSHUB_DECISION_SECRET_KEY_FILE"] = str(gateway_key)

    def read_state(tenant: Tenant, preset_id: str, branch_id: str) -> dict:
        return {
            "catalog": rpc(api, tenant, "admin", "decision_catalog", []),
            "proxy": rpc(api, tenant, "admin", "decision_proxy", []),
            "presets": rpc(api, tenant, "admin", "decision_presets", [tenant.team_id]),
            "preset": rpc(api, tenant, "admin", "decision_preset", [tenant.team_id, preset_id]),
            "rules": rpc(api, tenant, "admin", "decision_rules", [tenant.project_id, branch_id]),
        }

    def configure():
        gateway.start()
        root = gateway.root_token()
        for index, tenant in enumerate(tenants):
            label = "AB"[index]
            enrolled = enrollment(api, root, tenant, tenant.enrollment_key)
            require(enrolled.status == 200, "Decision test tenant enrollment failed.")
            tenant.tenant_id = enrolled.json()["tenant_id"]
            tenant.token = enrolled.json()["access_token"]
            probe = desktop(api, tenant, "GET", "/connection")
            require(probe.status == 200 and "decision-api/1" in probe.json()["meta"]["ui_capabilities"],
                    "The real tenant worker did not advertise Decision API.")
            seed(api, tenant, label, CANARY_A if index == 0 else CANARY_B, png_bytes(0x35 if index == 0 else 0xC8))
            catalog = rpc(api, tenant, "admin", "decision_catalog", [])
            require(catalog["version"] == 0 and not catalog["providers"],
                    "A fresh tenant inherited another tenant's Decision configuration.")
            proxy = rpc(api, tenant, "admin", "decision_proxy", [])
            require(proxy["version"] == 0 and proxy["mode"] == "direct", "A fresh tenant inherited a server proxy.")
            saved = rpc(api, tenant, "admin", "decision_provider", [{"expected_version": 0, "draft": {
                "name": "Synthetic provider " + label, "type_key": "google_decisions",
                "values": {"model": "gemini-decision-1"},
                "secrets": {"api_key": {"action": "replace", "value": fake_keys[index]}}
            }}, options()])["data"]
            provider_id = saved["providers"][0]["provider_id"]
            active = rpc(api, tenant, "admin", "decision_activate", [{"provider_id": provider_id,
                "expected_version": saved["version"]}, options()])["data"]
            require(active["active_provider_id"] == provider_id, "Decision provider activation failed.")
            # Neither address is actually contacted; this smoke never evaluates or tests a provider.
            rpc(api, tenant, "admin", "decision_set_proxy", [{"expected_version": 0,
                "mode": "http", "address": "http://127.0.0.1:" + str(4321 + index)}, options()])
            preset = rpc(api, tenant, "admin", "decision_save_preset", [tenant.team_id, {"expected_version": 0,
                "name": "Synthetic preset " + label, "rules": [{"task_text": "Synthetic work " + label,
                    "agent_id": tenant.agent_id}]}, options()])["data"]
            branch_id = rpc(api, tenant, "queries", "branches", [tenant.project_id])["active_branch_id"]
            imported = rpc(api, tenant, "admin", "decision_import", [tenant.project_id, {
                "branch_id": branch_id, "preset_id": preset["preset_id"], "expected_preset_version": preset["version"],
                "expected_version": 0, "mode": "merge"}, options()])["data"]
            require(imported["imported_count"] == 1 and imported["rules"]["rules"][0]["agent_state"] == "available",
                    "Named-preset import lost the local group rule or member eligibility.")
            expected.append(read_state(tenant, preset["preset_id"], branch_id))
        require(expected[0]["catalog"]["active_provider_id"] != expected[1]["catalog"]["active_provider_id"],
                "Tenants share a Decision provider identity.")
        gateway.observe_workers()

    record("decision_two_tenants_create_independent_catalogs_proxies_presets_and_group_rules", configure)

    def verify_storage(*, first: bool):
        require(not gateway_key.exists(), "A worker inherited the gateway-wide Decision key path.")
        key_directory = gateway.data / "tenants" / "harnesshub-decision-keys"
        files = [key_directory / (uuid.UUID(tenant.tenant_id).hex + ".key") for tenant in tenants]
        for index, (tenant, key_file) in enumerate(zip(tenants, files)):
            state = expected[index]
            require(read_state(tenant, state["preset"]["preset_id"], state["rules"]["branch_id"]) == state,
                    "A tenant's Decision state changed unexpectedly or included another tenant's configuration.")
            require(not any(key in json.dumps(state) for key in fake_keys), "A Decision API response exposed a credential.")
            require(key_file.is_file(), "The tenant-specific protected Decision key file is missing.")
            if os.name != "nt":
                require(stat.S_IMODE(key_file.stat().st_mode) == 0o600, "Decision key file is not private on Unix.")
            digest = hashlib.sha256(key_file.read_bytes()).digest()
            if first:
                key_digests.append(digest)
            else:
                require(digest == key_digests[index], "The tenant's Decision key changed on restart.")
            database = gateway.data / "tenants" / uuid.UUID(tenant.tenant_id).hex / "harnesshub.db"
            connection = sqlite3.connect(database.as_uri() + "?mode=ro", uri=True)
            try:
                rows = connection.execute("SELECT secrets_json FROM decision_providers").fetchall()
                require(len(rows) == 1 and json.loads(rows[0][0])["api_key"].startswith("v1."),
                        "The real database did not retain exactly one protected provider credential.")
                require(not any(key in statement for statement in connection.iterdump() for key in fake_keys),
                        "A synthetic Decision API key leaked into the persisted database.")
            finally:
                connection.close()
        require(key_digests[0] != key_digests[1], "The tenant workers share the same Decision protection key.")

    record("decision_credentials_are_write_only_encrypted_and_use_distinct_private_worker_keys",
           lambda: verify_storage(first=True))

    def restart():
        gateway.stop(verify=True)
        gateway.start()
        verify_storage(first=False)
        for index, tenant in enumerate(tenants):
            # Activation decrypts the existing credential, but performs no network call.
            state = expected[index]["catalog"]
            inactive = rpc(api, tenant, "admin", "decision_activate", [{"expected_version": state["version"]}, options()])["data"]
            restored = rpc(api, tenant, "admin", "decision_activate", [{"expected_version": inactive["version"],
                "provider_id": state["active_provider_id"]}, options()])["data"]
            require(restored["active_provider_id"] == state["active_provider_id"],
                    "The protected credential could not be reused after real worker restart.")
        require(api.request("GET", "/health/ready").status == 200, "Decision configuration affected gateway readiness.")
        gateway.observe_workers()

    record("decision_gateway_restart_preserves_state_and_can_reactivate_with_persisted_credentials", restart)
    record("decision_gateway_and_workers_stop_cleanly", lambda: gateway.stop(verify=True))


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--executable", required=True, type=Path, help="Built HarnessHub.Service executable or DLL")
    parser.add_argument("--dotnet", help="dotnet executable used when --executable names a DLL")
    parser.add_argument("--output-dir", type=Path, help="Parent directory for a unique private test run; default artifacts/tenant-isolation")
    parser.add_argument("--check-invite-expiry", action="store_true", help="Include the real 90-second device invitation timeout")
    parser.add_argument("--decision-only", action="store_true", help="Exercise Decision settings and credential isolation/restart without contacting a provider")
    args = parser.parse_args()
    executable = args.executable.expanduser().resolve()
    if not executable.is_file():
        parser.error("--executable must name an existing built executable or DLL")
    command = [str(executable)]
    if executable.suffix.lower() == ".dll":
        dotnet = args.dotnet or shutil.which("dotnet")
        if not dotnet:
            parser.error("dotnet was not found; provide --dotnet")
        command.insert(0, dotnet)
    output_parent = (args.output_dir or Path(__file__).resolve().parents[1] / "artifacts" / "tenant-isolation").expanduser().resolve()
    output_parent.mkdir(parents=True, exist_ok=True)
    run_directory = output_parent / (time.strftime("%Y%m%d-%H%M%S") + "-" + uuid.uuid4().hex[:10])
    run_directory.mkdir(mode=0o700)
    runtime = run_directory / "runtime"
    runtime.mkdir(mode=0o700)
    gateway = Gateway(command, runtime)
    results = []
    failed = False

    def record(name: str, action) -> None:
        started = time.monotonic()
        try:
            action()
        except Exception as error:
            message = str(error) if isinstance(error, TestFailure) else "Unexpected test infrastructure failure: " + type(error).__name__
            results.append({"name": name, "passed": False, "reason": message})
            print("FAIL " + name, flush=True)
            raise
        results.append({"name": name, "passed": True, "seconds": round(time.monotonic() - started, 3)})
        print("PASS " + name, flush=True)

    cleanup_ok = True
    try:
        if args.decision_only:
            run_decision_scenarios(gateway, record)
        else:
            run_scenarios(gateway, record, args.check_invite_expiry)
    except Exception:
        failed = True
    finally:
        try:
            gateway.stop(verify=False)
        except Exception:
            cleanup_ok = False
            failed = True
        report = {"passed": not failed, "scenario_count": len(results),
                  "passed_count": sum(item["passed"] for item in results),
                  "failed_count": sum(not item["passed"] for item in results),
                  "cleanup_completed": cleanup_ok, "scenarios": results}
        report_path = run_directory / "result.json"
        report_path.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
        print("Report: " + str(report_path), flush=True)
    return 1 if failed else 0


if __name__ == "__main__":
    raise SystemExit(main())
