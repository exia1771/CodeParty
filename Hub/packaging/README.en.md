# Windows Delivery, Service & In-App Updates

[简体中文](README.md) ｜ **English** ｜ Back to Hub Docs: [../README.en.md](../README.en.md) ｜ Linux / WSL2 Server Deployment: [linux/README.en.md](linux/README.en.md)

The Windows distribution contains two independent applications (run all scripts below from the `Hub/` directory):

- `HarnessHub.Host.exe`: the native WPF desktop client. Closing it never stops the server.
- `service/HarnessHub.Service.exe`: the multi-tenant server gateway (no WPF dependency). Each enrolled computer receives an independent durable database and a separate internal worker process for HTTP/MCP, administration, and background maintenance.

Publish with `powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/Publish-Package.ps1`. Add `-SelfContained` for an offline runtime bundle. `Build-Installer.ps1` requires Inno Setup 6 (`ISCC.exe`) and includes both components. The installer does not silently register or start a Windows service: service installation is an explicit administrator operation below. A desktop client can also connect to an existing remote server.

## In-App Updates

By default, the desktop client checks and downloads self-contained installer or portable ZIP releases from official GitHub Releases (`exia1771/CodeParty`), or can be switched under **All Settings → App Updates** to check the **Connected Hub** server (`/updates/...`). A safe browser jump to the official GitHub Releases page is always available as a fallback. GitHub requests never carry Hub credentials and enforce a strict official host/path redirect allowlist alongside size, SHA-256, and package validation.

When hosting updates on a Hub server, the installed desktop checks `GET /updates/latest.json` and the portable desktop checks `GET /updates/portable/latest.json`. Both download their versioned package from `/updates/packages/...`. The service and gateway serve these files from an `updates/` directory beside their deployed executable. Update checks never start a tenant worker or require a credential.

Generate the complete flat set of self-contained GitHub Release assets (installer, portable ZIP, `latest.json`, `portable-latest.json`, and `SHA256SUMS.txt`) with:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/Publish-ReleaseAssets.ps1 -Version 1.0.3
```

Build a complete Hub-hosted update source with one command:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/Publish-Update.ps1 `
  -Version 1.0.1 `
  -ReleaseNotesFile docs/releases/1.0.1.md `
  -MinimumSupportedVersion 1.0.0
```

The script publishes the desktop and service with the same `-Version`, compiles the installer, writes the versioned package first, and atomically replaces `latest.json` in `artifacts/updates/<channel>` (outside the publish directory). Copy that whole directory beside the deployed `HarnessHub.Service.exe` (the installer layout is `<app>\service\updates`) when deploying. Re-running with the same version is idempotent only when the package bytes match; a different SHA-256 is rejected so an in-progress resumable download cannot attach to different bytes. `-MinimumSupportedVersion` is optional; omit it for a normal, non-forced update.

Use `scripts/Publish-PortableUpdate.ps1 -Version 1.0.2 -ReleaseNotesFile docs/releases/1.0.2.md` to publish the self-contained x64 desktop ZIP. Deploy `packages/HarnessHub-Portable-1.0.2-win-x64.zip` and then `portable/latest.json` under the same Hub update directory. Extract the ZIP into a folder writable by the current Windows user for the initial setup. Subsequent in-app ZIP updates replace the desktop files in that folder and restart the desktop under the current user. The service directory and application data are retained.

The manifest schema and compatibility rules are in [../docs/contracts/app-updates.md](../docs/contracts/app-updates.md).

## Local Development

- `scripts/Start-Dev.ps1` builds the solution, starts or authenticates an existing independent local server, and opens the client. The two processes have independent lifetimes.
- `scripts/Start-DevServer.ps1` runs `HarnessHub.Service` directly in the foreground of your current PowerShell terminal with live console logs (`Ctrl+C` to stop); it runs as a standard user without requiring administrator elevation (system service operations still require an administrator).
- `scripts/Start-Server.ps1` starts the background development server and `scripts/Stop-Server.ps1` gracefully stops a same-session development server. Console closure does not stop either application.

Normal startup never creates demonstration friends or issues Connector tokens. The old root-level `-BootstrapDemo` option is rejected with an explanation: test data must be created within an explicitly enrolled test tenant.

## Windows Service

Run the following in an elevated Windows PowerShell after publishing to a stable directory accessible to `LocalService`:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\service\Install-ServerService.ps1 `
  -ExecutablePath 'C:\Program Files\HarnessHub\service\HarnessHub.Service.exe' `
  -DataDirectory 'C:\ProgramData\HarnessHub' -Start
Get-Service HarnessHub
```

The service registration uses `LocalService`, delayed automatic start, and restart recovery actions. The script grants its account access to the selected data directory. It protects a new directory and rejects an existing directory readable or writable by `Everyone`, `Authenticated Users`, or the built-in `Users` group. It never moves an existing database. SCM stop (`Stop-Service HarnessHub`) requests graceful shutdown; `Start-Service HarnessHub` starts it again. Removing the registration with `Uninstall-ServerService.ps1` retains all data, credentials, and program files.

The interactive default root directory remains `%LOCALAPPDATA%\HarnessHub`. Installed service mode requires an explicit root directory. The root contains a private `tenants.json` registry; each tenant has its own `tenants/<tenant-id>/` state, database, attachments, avatars, and management credential. No friend configuration, conversations, or sessions are shared between tenants, and cross-tenant synchronization is not implemented. An exclusive `server-instance.lock` prevents two gateways from owning the same root, even on different ports.

An old monolithic `harnesshub.db` in the root is preserved unopened. Do not copy an old database into the gateway root expecting it to attach to a client. Existing-data migration requires a separately designed, explicit migration process and is not performed by these scripts. First stop and back up an old app before any deliberate migration; never run two versions against the same database.

The gateway generates a 256-bit enrollment credential in `<server-root>\desktop-access-token`, created with access for the service identity, `SYSTEM`, and `Administrators` only. It authorizes enrollment and bootstrap validation, never tenant business/history access. Configure the desktop under **All Settings → Server** (**「全部设置 → 连接服务」**) using the gateway address and enrollment credential. The client sends its stable installation ID and privately stored enrollment proof, then saves its returned `hht.<tenant-id>.<secret>` credential and discards the root credential. Recovery of an existing public client ID requires the same private proof. Connector and receiver tokens use `hhc.<tenant-id>.<secret>` and remain subject to the worker's normal credential validation and business permissions. Development startup passes the root credential file path rather than putting secrets on a command line.

Receiver discovery credentials retain their existing `hhr_` wrapper, and accepted receivers may retain their own opaque proposed access token. The gateway resolves full original credential digests against existing tenant databases read-only before starting a worker; an ambiguous opaque credential is rejected. Revoked, expired, or archived connector credentials cannot trigger a cold worker startup. Each worker uses a newly generated private HTTPS certificate; the gateway pins its exact certificate fingerprint before transmitting worker or business credentials. The application never writes an exported PFX to disk. Linux uses an entirely ephemeral private key; Windows Schannel requires an OS-managed temporary user key container, removed when the certificate is normally disposed.

## Server Configuration & Backup

```powershell
.\service\HarnessHub.Service.exe --urls http://127.0.0.1:5617 --data-dir 'D:\Private\HarnessHub'
```

`HARNESSHUB_SERVER_URL`, `HARNESSHUB_DATA_DIR`, `HARNESSHUB_DESKTOP_TOKEN_FILE`, and `HARNESSHUB_LANG` supply defaults for `--urls`, `--data-dir`, `--desktop-token-file`, and `--lang auto|zh-CN|en` (CLI output language). `HARNESSHUB_ALLOWED_HOSTS` / `--allowed-hosts` accepts a semicolon-separated Host allowlist. The default listener is loopback only. A non-loopback listener requires HTTPS and a configured server certificate through standard Kestrel configuration in `appsettings.json` or `Kestrel__Certificates__Default__*` environment settings. No firewall rule is opened automatically.

Read-only SQLite backup is an explicit maintenance command. Select an actual tenant directory, or an old legacy directory when deliberately backing up legacy data:

```powershell
.\service\HarnessHub.Service.exe --data-dir 'D:\Private\HarnessHub\tenants\<tenant-id>' --backup-database 'D:\Backups\tenant.db'
```

The backup command uses the SQLite Backup API and starts neither a listener nor a desktop window. Root-level demo bootstrap is not supported by the multi-tenant gateway.

## Upgrades & Verification

```powershell
# From the Hub source directory in an Administrator PowerShell (updates the installed Windows system service):
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\Update-Server.ps1 -SystemService

# For a same-session background development server in a regular user PowerShell (no UAC):
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\Update-Server.ps1
```

Stop an installed service before manually replacing its program files. Back up its registry and each actual tenant directory, then restart after the upgrade. Tenant workers terminate with the gateway and are recreated on demand. The desktop installer backs up the legacy per-user database when it exists; it cannot infer a separately configured gateway root. Installing does not delete or migrate either store.

`scripts/Test-Smoke.ps1` uses a temporary root and an ephemeral loopback port, validates bootstrap credentials, enrolls a disposable client, checks tenant desktop/MCP authentication, then requests graceful gateway stop and verifies port release. `-WithClient` additionally opens/closes a client and verifies the gateway keeps responding; close existing desktop instances first. `scripts/Test-TenantIsolation.py` exercises two real tenants and physical databases, malicious cross-tenant requests, native credentials, private worker guards, restart persistence, and worker cleanup. Test runtime directories contain private credentials and must not be published; only their result reports are shareable.

Windows service integration follows [Microsoft's ASP.NET Core service guidance](https://learn.microsoft.com/en-us/aspnet/core/host-and-deploy/windows-service?view=aspnetcore-10.0) and locks [Microsoft.Extensions.Hosting.WindowsServices 10.0.13](https://www.nuget.org/packages/Microsoft.Extensions.Hosting.WindowsServices/10.0.13).
