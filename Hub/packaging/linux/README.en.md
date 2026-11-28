# Linux and WSL2 Standalone Server

[简体中文](README.md) ｜ **English** ｜ Back to Hub Docs: [../../README.en.md](../../README.en.md) ｜ Windows Delivery & Updates: [../README.en.md](../README.en.md)

Only `HarnessHub.Service` runs on Linux and WSL2. It acts as a multi-tenant gateway to isolated per-computer tenants: each enrolled desktop client receives durable friend configurations, chats, groups, and sessions in a private directory and an independent worker process. The native WPF desktop client remains a Windows application and connects through **All Settings → Server** (**「全部设置 → 连接服务」**). No cross-tenant synchronization is implemented.

## Option 1: Build and Run Directly from Source on Linux / WSL2

If .NET SDK 10.0.103+ is installed inside your Linux or WSL2 environment, run the built-in script from `Hub/` to build and launch the server in the foreground (or hot-restart an existing dev server using the same data directory):

```bash
cd Hub
bash scripts/update-server.sh
```

By default, it uses `~/.local/state/harnesshub` as the data directory and listens on `http://127.0.0.1:5617` (override with `HARNESSHUB_DATA_DIR` and `HARNESSHUB_SERVER_URL`). Press `Ctrl+C` or send `SIGTERM` to gracefully stop the gateway and its owned tenant workers.

## Option 2: Cross-Publish a Self-Contained Linux Bundle from Windows

From `Hub/` in Windows PowerShell:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/Publish-LinuxServer.ps1
```

The script uses the Windows .NET SDK to publish only `app/HarnessHub.Service/HarnessHub.Service.csproj` for `linux-x64`. Its default output is `artifacts/publish/linux-x64-service-self-contained`, including the Linux apphost, managed/native dependencies, and the `systemd` unit example. It does not build WPF or require a Linux SDK. Pass `-FrameworkDependent` for a smaller bundle when the .NET 10 ASP.NET Core runtime is already installed on the target Linux host. Other CPU architectures and musl-based distributions are not covered by this package.

Copy the complete directory to a **Linux-native filesystem** (never a Windows-mounted `/mnt/c` or `/mnt/d` path), then make the apphost executable:

```sh
chmod 0755 /path/to/server/HarnessHub.Service
umask 077
/path/to/server/HarnessHub.Service --data-dir "$HOME/.local/state/harnesshub" --urls http://127.0.0.1:5617
```

- **Permissions & Locking**: Newly created state directories use mode `0700`; the generated `desktop-access-token` uses mode `0600` (existing token files readable or writable by other users are rejected). An exclusive instance lock prevents two gateway processes from owning the same state directory.
- **Tenant Isolation & Ephemeral Certificates**: The root stores only its private enrollment credential and tenant registry. All business data lives under `tenants/<tenant-id>/`; the gateway never opens or auto-migrates a legacy `harnesshub.db` in its root. Internal workers use ephemeral self-signed HTTPS certificates whose exact fingerprints are pinned by the gateway, and private keys travel only through the inherited process environment without being persisted to disk.

## Optional systemd Deployment

`harnesshub-server.service` is an example unit, not an automatically installed service. Its name deliberately differs from the `HarnessHub.Service` apphost so Windows publication does not overwrite it on a case-insensitive filesystem. Review paths and network configuration before installing it as an administrator. Place the published application in `/opt/harnesshub-server`, with files readable and the apphost executable by the service identity, then install and enable the service:

```sh
sudo install -m 0644 harnesshub-server.service /etc/systemd/system/harnesshub-server.service
sudo systemctl daemon-reload
sudo systemctl enable --now harnesshub-server.service
sudo systemctl status harnesshub-server.service
```

The unit uses `Type=simple`, a dynamic unprivileged user (`DynamicUser=yes`), a systemd-owned private state directory (`StateDirectory=harnesshub`, managing `/var/lib/harnesshub`), a restrictive umask, and restart-on-failure. `systemd` sends `SIGTERM` and waits up to 30 seconds during a stop. Use `sudo systemctl stop harnesshub-server` and `sudo systemctl restart harnesshub-server` to control the service; closing the Windows desktop client never stops the server.

To publish the current source tree and restart an already installed `harnesshub-server.service` in one step:

```bash
# Run from Hub/; prompts for sudo authorization
bash scripts/update-server.sh --system-service
```

The `desktop-access-token` remains private to the service identity and administrators. Provide it securely to an authorized desktop client; never place credentials in unit files, environment files, command lines, logs, or shared chat. Non-loopback connections require HTTPS and a certificate via standard Kestrel configuration (non-loopback plain HTTP is refused).

## WSL2 & Remote Connectivity Notes

- **Cloudflare Tunnel Access**: For remote access over a fixed Cloudflare Tunnel domain (e.g., connecting from an office Windows PC to a home WSL2 Hub) with the Windows client's app-only HTTP proxy setting, see [CLOUDFLARE.md](CLOUDFLARE.md) and [cloudflared.example.yml](cloudflared.example.yml).
- **WSL2 Native Paths & Lifecycle**: Run the Linux apphost inside your WSL distribution using native paths such as `/home/<user>/.local/state/harnesshub`. When WSL localhost forwarding is active, the same-machine Windows client can connect via `http://127.0.0.1:5617`. Note that WSL instances stop when WSL or the Windows host shuts down or sleeps.

## Runtime Validation

`scripts/Test-LinuxServer.py <publish-directory>` runs an isolated Linux test with a temporary native state directory and a dynamically selected loopback port (never touching port 5617 or an existing user state directory). `--windows-loopback-probe` additionally checks Windows-to-WSL localhost forwarding.

`scripts/Test-TenantIsolation.py --executable /native/path/HarnessHub.Service --output-dir /private/test-results` runs the complete two-tenant isolation and persistence suite on Linux. Keep its private runtime directories out of shared artifacts; publish only `result.json`.

References: [.NET publishing](https://learn.microsoft.com/en-us/dotnet/core/deploying/), [systemd state directories and dynamic users](https://www.freedesktop.org/software/systemd/man/latest/systemd.exec.html).
