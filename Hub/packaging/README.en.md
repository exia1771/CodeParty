# Windows Standalone Archives and In-App Updates

[简体中文](README.md) · **English** · Back to Hub Docs: [../README.en.md](../README.en.md) · Linux / WSL2: [linux/README.en.md](linux/README.en.md)

Two independent self-contained Windows x64 ZIPs can be extracted and run without administrator elevation:

- `HarnessHub-Portable-<version>-win-x64.zip`: desktop only. Run `HarnessHub.Host.exe` and connect to a server.
- `HarnessHub-Server-<version>-win-x64.zip`: server only. Run `HarnessHub.Service.exe` in a terminal with live logs; press Ctrl+C to stop. Windows service registration remains optional.
- Windows installers are not distributed for now, and no code-signing step is configured. Windows may show an unknown-publisher warning. Historical installer and update compatibility is retained.

Build the Windows assets from `Hub/` (requires the .NET SDK and Python 3):

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/Publish-ReleaseAssets.ps1 -Version 1.0.3
```

Stable builds produce both ZIPs, `portable-latest.json`, and `SHA256SUMS.txt`. Prereleases produce both ZIPs without a stable update manifest. The Linux release job builds the Linux server archive separately; the Release workflow combines all three archives and checksums. Receiver is distributed via its separate npm workflow.

## In-App Updates

The portable client checks official GitHub Releases for `portable-latest.json` by default. Switch to the connected Hub under **All Settings → App Updates** if desired. GitHub requests never send Hub credentials; downloads are verified by size and SHA-256.

To host a portable update on Hub:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/Publish-PortableUpdate.ps1 -Version 1.0.3
```

Deploy `packages/` and `portable/latest.json` from `artifacts/updates/stable` to the `updates/` folder beside the server executable. Legacy installed clients still have the `/updates/latest.json` contract, but new releases no longer generate an installer or that manifest. Existing installed clients can manually download the portable client. Portable updates replace only client files and retain server and user data.

See [the update contract](../docs/contracts/app-updates.md) for the manifest schema.
## Local Development

- `scripts/Start-Dev.ps1` builds the solution, starts or authenticates an existing independent local server, and opens the client. The two processes have independent lifetimes.
- `scripts/Start-DevServer.ps1` runs `HarnessHub.Service` directly in the foreground of your current PowerShell terminal with live console logs (`Ctrl+C` to stop); it runs as a standard user without requiring administrator elevation (system service operations still require an administrator).
- `scripts/Start-Server.ps1` starts the background development server and `scripts/Stop-Server.ps1` gracefully stops a same-session development server. Console closure does not stop either application.

Normal startup never creates demonstration friends or issues Connector tokens. The old root-level `-BootstrapDemo` option is rejected with an explanation: test data must be created within an explicitly enrolled test tenant.

## Windows Service

Run the following in an elevated Windows PowerShell after publishing to a stable directory accessible to `LocalService`:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Install-ServerService.ps1 `
  -ExecutablePath 'C:\Program Files\HarnessHubServer\HarnessHub.Service.exe' `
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
.\HarnessHub.Service.exe --urls http://127.0.0.1:5617 --data-dir 'D:\Private\HarnessHub'
```

`HARNESSHUB_SERVER_URL`, `HARNESSHUB_DATA_DIR`, `HARNESSHUB_DESKTOP_TOKEN_FILE`, and `HARNESSHUB_LANG` supply defaults for `--urls`, `--data-dir`, `--desktop-token-file`, and `--lang auto|zh-CN|en` (CLI output language). `HARNESSHUB_ALLOWED_HOSTS` / `--allowed-hosts` accepts a semicolon-separated Host allowlist. The default listener is loopback only. A non-loopback listener requires HTTPS and a configured server certificate through standard Kestrel configuration in `appsettings.json` or `Kestrel__Certificates__Default__*` environment settings. No firewall rule is opened automatically.

Read-only SQLite backup is an explicit maintenance command. Select an actual tenant directory, or an old legacy directory when deliberately backing up legacy data:

```powershell
.\HarnessHub.Service.exe --data-dir 'D:\Private\HarnessHub\tenants\<tenant-id>' --backup-database 'D:\Backups\tenant.db'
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
