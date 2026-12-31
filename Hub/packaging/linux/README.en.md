# Linux and WSL2 Standalone Server

[简体中文](README.md) ｜ **English** ｜ Back to Hub Docs: [../../README.en.md](../../README.en.md) ｜ Windows Delivery & Updates: [../README.en.md](../README.en.md)

Only `HarnessHub.Service` runs on Linux and WSL2. It acts as a multi-tenant gateway to isolated per-computer tenants: each enrolled desktop client receives durable friend configurations, chats, groups, and sessions in a private directory and an independent worker process. The native WPF desktop client remains a Windows application and connects through **All Settings → Server** (**「全部设置 → 连接服务」**). No cross-tenant synchronization is implemented.

## Run the Linux release archive

Download `HarnessHub-Server-<version>-linux-x64.tar.gz` from [GitHub Releases](https://github.com/exia1771/CodeParty/releases) and extract it into a native Linux directory. The archive includes its .NET runtime; no SDK installation is needed (Linux system libraries are still required).

```bash
mkdir -p ~/harnesshub-server
tar -xzf HarnessHub-Server-1.0.3-linux-x64.tar.gz -C ~/harnesshub-server
cd ~/harnesshub-server
./HarnessHub.Service --urls http://127.0.0.1:5617 --data-dir "$HOME/.local/state/harnesshub"
```

Run in the foreground and stop with Ctrl+C. The archive includes an optional systemd unit; see below. Developers can still build and update from source.

To build a versioned release archive from `Hub/` on Linux / WSL2 (requires Python 3 and .NET SDK):

```bash
python3 scripts/Publish-ServerPackage.py --version 1.0.3 --runtime linux-x64 --output-directory artifacts/release/1.0.3
```

## Build and Run Directly from Source on Linux / WSL2

Use [.NET SDK 10.0.103+](https://dotnet.microsoft.com/download/dotnet/10.0) from `Hub/` to build and start the server in the foreground or update a development server using the same data directory:

```bash
cd Hub
bash scripts/update-server.sh
```

The script prefers Linux `dotnet`. If WSL2 only has access to Windows `dotnet.exe`, the script uses it to publish a self-contained `linux-x64` build that runs in WSL. The `--system-service` update also supports this setup.

By default, it uses `~/.local/state/harnesshub` as the data directory and listens on `http://127.0.0.1:5617` (override with `HARNESSHUB_DATA_DIR` and `HARNESSHUB_SERVER_URL`). Press `Ctrl+C` or send `SIGTERM` to gracefully stop the gateway and its owned tenant workers.

- **Permissions & Locking**: Newly created state directories use mode `0700`; the generated `desktop-access-token` uses mode `0600` (existing token files readable or writable by other users are rejected). An exclusive instance lock prevents two gateway processes from owning the same state directory.
- **Tenant Isolation & Ephemeral Certificates**: The root stores only its private enrollment credential and tenant registry. All business data lives under `tenants/<tenant-id>/`; the gateway never opens or auto-migrates a legacy `harnesshub.db` in its root. Internal workers use ephemeral self-signed HTTPS certificates whose exact fingerprints are pinned by the gateway, and private keys travel only through the inherited process environment without being persisted to disk.

## Optional systemd Deployment

`harnesshub-server.service` is an example unit, not an automatically installed service. Its name deliberately differs from the `HarnessHub.Service` apphost so Windows builds do not overwrite it on a case-insensitive filesystem. Review paths and network configuration before installing it as an administrator. From `Hub/` on Linux / WSL2, publish from source to a Linux-native directory such as `/opt/harnesshub-server`, then install and enable the service:

```sh
cd Hub
dotnet publish app/HarnessHub.Service/HarnessHub.Service.csproj \
  -c Release -r linux-x64 --self-contained true \
  -o /tmp/harnesshub-server-publish \
  -p:PublishSingleFile=false -p:PublishTrimmed=false -p:DebugType=None -p:DebugSymbols=false \
  -p:NuGetLockFilePath=obj/packages.linux-x64.lock.json
sudo install -d -m 0755 /opt/harnesshub-server
sudo cp -R --remove-destination /tmp/harnesshub-server-publish/. /opt/harnesshub-server/
sudo chmod 0755 /opt/harnesshub-server/HarnessHub.Service
sudo install -m 0644 packaging/linux/harnesshub-server.service /etc/systemd/system/harnesshub-server.service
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

After building from source on Linux / WSL2, run the isolated verification scripts with temporary native state directories and dynamic loopback ports (never touching port 5617 or an existing user state directory):

```bash
cd Hub
dotnet publish app/HarnessHub.Service/HarnessHub.Service.csproj \
  -c Release -r linux-x64 --self-contained true \
  -o /tmp/hub-linux-test -p:NuGetLockFilePath=obj/packages.linux-x64.lock.json
cp packaging/linux/harnesshub-server.service /tmp/hub-linux-test/
python3 scripts/Test-LinuxServer.py /tmp/hub-linux-test
python3 scripts/Test-TenantIsolation.py --executable /tmp/hub-linux-test/HarnessHub.Service --output-dir /tmp/hub-isolation-test
```

You can also run the platform-neutral server and ACP test suites directly from source:

```bash
cd Hub
dotnet test server/tests/HarnessHub.Server.Tests/HarnessHub.Server.Tests.csproj -c Release
dotnet test connectors/acp/tests/HarnessHub.Acp.Tests/HarnessHub.Acp.Tests.csproj -c Release
```

References: [.NET publishing](https://learn.microsoft.com/en-us/dotnet/core/deploying/), [systemd state directories and dynamic users](https://www.freedesktop.org/software/systemd/man/latest/systemd.exec.html).
