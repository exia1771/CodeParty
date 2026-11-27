# Linux and WSL server

Only `HarnessHub.Service` runs on Linux. It is a gateway to isolated per-computer tenants; each tenant has durable friend configuration, chats, groups and sessions in a private directory and independent worker process. The WPF client remains a Windows application and connects through its server configuration. No cross-tenant synchronization is implemented.

## Build on Windows

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/Publish-LinuxServer.ps1
```

The script uses the repository's Windows .NET SDK and publishes only `app/HarnessHub.Service/HarnessHub.Service.csproj` for `linux-x64`. Its default output is `artifacts/publish/linux-x64-service-self-contained`, including the Linux apphost, managed/native dependencies and the systemd example. It does not build WPF or require a Linux SDK. `-FrameworkDependent` produces a smaller package requiring the .NET 10 ASP.NET Core runtime on Linux. Other CPU architectures and musl-based distributions are not covered by this package.

Copy the complete directory to a Linux-native filesystem, then make the apphost executable:

```sh
chmod 0755 /path/to/server/HarnessHub.Service
umask 077
/path/to/server/HarnessHub.Service --data-dir "$HOME/.local/state/harnesshub" --urls http://127.0.0.1:5617
```

Keep state on the Linux filesystem, not a Windows-mounted `/mnt/c` or `/mnt/d` directory. Newly created state directories use mode `0700`; the generated desktop administrator token uses mode `0600`. Existing token files readable or writable by other users are rejected. The server uses an exclusive instance lock to prevent two new server processes from owning one state directory. Paths are Linux paths and case-sensitive.

The gateway handles SIGTERM through the .NET host lifetime and gracefully terminates its owned tenant workers. An inherited stdin pipe also stops workers after an abrupt gateway death. Stop an interactive gateway with Ctrl+C, or send SIGTERM to that exact process. The `--stop` named-event helper is Windows-only. Neither closing the Windows client nor closing a separate configuration window controls the service lifecycle.

The root stores only its private enrollment credential and tenant registry. Each client enrolls with a stable installation ID plus a private proof and receives a dedicated tenant credential. All business data lives under `tenants/<tenant-id>/`; the gateway never opens a legacy `harnesshub.db` in its root. Do not move an old database into the root expecting automatic enrollment or migration. Existing-data migration is not implemented and must be an explicit future operation.

Internal workers use ephemeral self-signed HTTPS certificates whose exact fingerprints are pinned by the gateway, including during readiness checks. Private keys travel only through the inherited process environment and are consumed before configuration snapshots; they are not persisted. Native connector/discovery credentials are checked by full-token digest against already-existing tenant databases read-only before a worker starts, including opaque receiver-proposed tokens. The worker revalidates all normal credential and business permissions.

## Optional systemd deployment

`harnesshub-server.service` is an example, not an automatically installed service. Its name deliberately differs from the `HarnessHub.Service` apphost so Windows publication does not overwrite it on a case-insensitive filesystem. Review paths and network configuration before deliberately installing it as an administrator. Place the published application in `/opt/harnesshub-server`, with files readable and the apphost executable by the service identity. Then an operator may install and enable the example:

```sh
sudo install -m 0644 harnesshub-server.service /etc/systemd/system/harnesshub-server.service
sudo systemctl daemon-reload
sudo systemctl enable --now harnesshub-server.service
sudo systemctl status harnesshub-server.service
```

The unit uses `Type=simple`, a dynamic unprivileged user, a systemd-owned private state directory, a restrictive umask, and restart-on-failure. No application-specific systemd notification package is required. systemd sends SIGTERM and waits up to 30 seconds during a stop. `sudo systemctl stop harnesshub-server` and `sudo systemctl restart harnesshub-server` deliberately control the service; the desktop does not.

```bash
# From the Hub source directory, publish the current source and restart the installed unit.
bash scripts/update-server.sh --system-service
```

`StateDirectory=harnesshub` manages `/var/lib/harnesshub` (backed by systemd's private state directory when `DynamicUser=yes`). The desktop credential remains private to the service identity and administrators. An administrator must securely provide it to an authorized client. Do not put credentials in the unit, environment files, command line, logs or shared chat.

For remote connections, configure HTTPS and a certificate using standard Kestrel configuration. Non-loopback HTTP is refused. The default loopback listener opens no external firewall access.

## WSL

For public access through a fixed Cloudflare Tunnel domain and the Windows client's application-only HTTP proxy setting, see [CLOUDFLARE.md](CLOUDFLARE.md) and [cloudflared.example.yml](cloudflared.example.yml).

Run the Linux apphost inside the intended distribution, using a native directory such as `/home/<user>/apps/harnesshub-server` and native state such as `/home/<user>/.local/state/harnesshub`. WSL's default localhost forwarding may allow the Windows client to use the Linux loopback address; confirm connectivity in the actual WSL networking mode. Other machines require an explicitly configured secure network route and HTTPS.

Use the distribution's own systemd only when it is already enabled. Enabling systemd, editing WSL configuration, shutting down a distribution, installing a system service or changing firewall rules are separate administrator operations. These scripts do none of them automatically. WSL instances stop when WSL/the machine shuts down; systemd inside WSL does not keep the Windows host awake.

## Runtime validation

`scripts/Test-LinuxServer.py <publish-directory>` runs an isolated Linux test with a temporary native state directory and a dynamically selected loopback port. It verifies startup/readiness, desktop authentication, token/state permissions, instance-lock exclusivity, restart using the same token, and graceful SIGTERM shutdown. It never uses port 5617 or an existing user state directory. `--windows-loopback-probe` additionally checks Windows-to-WSL localhost forwarding through the existing Windows curl executable. Python is a test tool only and is not needed to run the service.

`scripts/Test-TenantIsolation.py --executable /native/path/HarnessHub.Service --output-dir /private/test-results` also runs the complete two-tenant isolation and persistence suite on Linux. Keep its private runtime directories out of shared artifacts; publish only `result.json`.

The systemd unit is supplied for review. Syntax checks and interactive-process smoke tests do not establish successful installation, boot activation or recovery of a real systemd service.

References: [.NET publishing](https://learn.microsoft.com/en-us/dotnet/core/deploying/), [systemd state directories and dynamic users](https://www.freedesktop.org/software/systemd/man/latest/systemd.exec.html).
