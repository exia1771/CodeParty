# Code Party · Hub

[简体中文](README.md) ｜ **English** ｜ Root: [../README.en.md](../README.en.md) ｜ Receiver Docs: [../Receiver/README.en.md](../Receiver/README.en.md)

`Hub/` is the home base of Code Party and consists of two independent applications:

- **`HarnessHub.Host` (Native Windows WPF Desktop Client)**: Hosts group and direct chats, branch sessions, live work panels, tool approval cards, web artifact previews, and settings. Closing the desktop window never stops the server.
- **`HarnessHub.Service` (Standalone Multi-Tenant Server Gateway)**: Built on ASP.NET Core, SQLite, and MCP Streamable HTTP. Each enrolled computer gets an isolated tenant database (`tenants/<tenant-id>/`) and a dedicated internal worker process.

For normal use, download the self-contained Windows portable client and Windows/Linux server archives from [GitHub Releases](https://github.com/exia1771/CodeParty/releases). Extract them separately and run `HarnessHub.Host.exe`, `HarnessHub.Service.exe`, or `./HarnessHub.Service` as appropriate; no .NET SDK is needed. See the [release quick start](../README.en.md#quick-start).

The rest of this guide covers development from source. Unless noted otherwise, run its commands from the **`Hub/` directory** (`cd Hub` from the repository root first).

## Requirements

- **Operating System**:
  - **Windows 11 x64**: Runs both the WPF desktop client and the server gateway (foreground dev server, background dev server, or Windows system service).
  - **Linux x64 / WSL2**: Runs the standalone server gateway `HarnessHub.Service` only (no WPF dependency; connect to it from the Windows desktop client).
- **.NET SDK**: Use the highest installed stable .NET 10 SDK, version `10.0.103` or later. Framework-dependent builds require the .NET 10 ASP.NET Core runtime, and the Windows client also requires the .NET 10 Desktop runtime (both are included in the Windows .NET 10 SDK). [Download .NET 10](https://dotnet.microsoft.com/download/dotnet/10.0)
- **WebView2 Runtime**: Microsoft Edge WebView2 Runtime is required on Windows for rendering web artifacts and HTML previews inside the client.
- **UI Language**: Full **English** and **简体中文** support. Under **All Settings → Appearance** (**「全部设置 → 外观」**), choose **Follow system**, **简体中文**, or **English** under **Language**. When set to Follow system, Chinese OS locales (`zh`) display Simplified Chinese and all other OS locales display English.

## Launching & Connecting

### 1. One-Command Windows Build & Launch

From a regular Windows PowerShell in `Hub/`, run:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\Start-Dev.ps1
```

- Builds `Release` by default, starts the local server gateway in the background (listening on `http://127.0.0.1:5617`), and passes the server URL and local bootstrap token file path to the desktop client for automatic enrollment.
- Closing the client window or console leaves the background server running. To stop a same-session background dev server:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\Stop-Server.ps1
```

### 2. Foreground Dev Server & Separate Startup

If you prefer running the server directly in your current terminal with live console output and `Ctrl+C` shutdown:

```powershell
# Runs HarnessHub.Service in the foreground as a standard user (no administrator elevation required)
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\Start-DevServer.ps1

# Optional flags let you skip rebuilding or pick a custom URL and data directory:
# powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\Start-DevServer.ps1 -NoBuild -ServerUrl http://127.0.0.1:5627 -DataDirectory D:\Temp\HubDev
```

You can also start the background dev server and desktop client separately:

```powershell
# Start only the background dev server (standard user PowerShell, no admin elevation required)
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\Start-Server.ps1

# Start only the desktop client (builds the client on first run; add -NoBuild later to skip rebuilding)
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\Start-Client.ps1
```

> [!NOTE]
> - **Enrolling a Separately Launched Client**: `Start-DevServer.ps1` and `Start-Server.ps1` build and start only the server project and do not automatically pass the bootstrap token to the client the way `Start-Dev.ps1` does. On first start, `Start-Server.ps1` prints the actual `desktop-access-token` file path (path only, never the token). On your first standalone `Start-Client.ps1` launch, open **All Settings → Server** as shown in Step 3 below and paste the contents of that file.
> - **Privilege Boundary**: `Start-Dev.ps1`, `Start-DevServer.ps1`, `Start-Server.ps1`, `Stop-Server.ps1`, and `Update-Server.ps1` (without `-SystemService`) run as a standard user without administrator elevation; installing, starting/stopping, or updating the `HarnessHub` Windows system service (`Install-ServerService.ps1`, `Update-Server.ps1 -SystemService`) still requires an Administrator PowerShell.

### 3. Connecting to a Remote or Linux / WSL2 Server

In `Hub/` on Linux x64 or WSL2, build and launch the foreground server directly with Bash (default data directory `~/.local/state/harnesshub`, stop with `Ctrl+C`, no `sudo` needed):

```bash
bash scripts/update-server.sh
```

When `HarnessHub.Service` is running on Linux / WSL2, another machine, or as a Windows service:

1. Launch the desktop client on Windows from `Hub/`: `powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\Start-Client.ps1`
2. Open **All Settings → Server** (**「全部设置 → 连接服务」**).
3. Enter the server URL (HTTPS is required for non-loopback addresses) and the contents of the `desktop-access-token` file generated inside the server's data root directory. Click **Test Connection**, then **Save & Connect**.
   - Keep `desktop-access-token` private: it authorizes initial tenant enrollment. Each enrolled computer receives its own isolated `tenants/<tenant-id>/` database and worker process; chat history is not synchronized across computers.

In **All Settings → Server → Linked devices**, add a read-only device to the existing space using a reachable HTTPS address. For a loopback Hub, enable Wi-Fi on a trusted LAN and keep the desktop app running. See the [pairing contract](docs/contracts/linked-devices.md). This change covers the Hub side only.

### 4. Data Directories & Deployment Guides

- **Server Data Root**: Controlled by `--data-dir` or `HARNESSHUB_DATA_DIR` (defaults to `%LOCALAPPDATA%\HarnessHub` for interactive Windows runs and `~/.local/state/harnesshub` on Linux / WSL2). Per-tenant data lives under `tenants/<tenant-id>/`.
- **Client Cache Directory**: Controlled by `HARNESSHUB_CLIENT_DIR` (defaults to `%LOCALAPPDATA%\HarnessHub\Client`).
- **Windows Standalone Server, Portable Client & In-App Updates**: See [`packaging/README.en.md`](packaging/README.en.md).
- **Linux / WSL2 Server Release Archive, Source Build & systemd Deployment**: See [`packaging/linux/README.en.md`](packaging/linux/README.en.md) (and [`packaging/linux/CLOUDFLARE.md`](packaging/linux/CLOUDFLARE.md) for Cloudflare Tunnel setup).

## Updating & Restarting the Server

After pulling the latest source code, run the command matching your deployment from `Hub/`:

```powershell
# Windows background dev server (run as a standard user, no admin elevation needed; supports -DataDirectory, -ServerUrl, -TokenFile)
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\Update-Server.ps1

# Windows foreground dev server (press Ctrl+C in its terminal and re-run as a standard user)
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\Start-DevServer.ps1
```

```powershell
# Windows system service 'HarnessHub' (system service operations require an Administrator PowerShell)
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\Update-Server.ps1 -SystemService
```

```bash
# Linux / WSL2 foreground server (stops any matching dev server for the same data directory, rebuilds, and relaunches without sudo; set HARNESSHUB_DATA_DIR if using a custom path)
bash scripts/update-server.sh
```

```bash
# Linux / WSL2 systemd service 'harnesshub-server.service' (prompts for sudo authorization)
bash scripts/update-server.sh --system-service
```

## Build & Verification

Run from `Hub/` in Windows PowerShell:

```powershell
dotnet restore HarnessHub.slnx --locked-mode
dotnet build HarnessHub.slnx -c Release --no-restore
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\Test-Architecture.ps1
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\Test-Smoke.ps1
dotnet test server/tests/HarnessHub.Server.Tests/HarnessHub.Server.Tests.csproj -c Release
```

For test suite details and protocol contracts, see [Client Checks](client/tests/README.en.md), [Server Tests](server/tests/README.en.md), [Shared Contract Tests](shared/tests/README.en.md), [ACP Conformance Kit](connectors/acp/README.en.md), and the [Hub Contracts Index](docs/contracts/README.en.md).

## Directory Layout

```text
app/
  HarnessHub.Host/            Native Windows WPF desktop client host
  HarnessHub.Service/         Multi-tenant server gateway, DB migrations, HTTP/MCP, and internal tenant worker
client/
  HarnessHub.Client/          WPF Views, ViewModels, bilingual resources, themes, and ThirdPartyNotices.txt
  tests/                      Desktop UI & interaction check suites (.Checks)
server/
  HarnessHub.Domain/          Domain model
  HarnessHub.Application/     Application services and orchestration
  HarnessHub.Infrastructure/  SQLite / EF Core persistence
  HarnessHub.Transports/      HTTP API, SSE, and MCP Streamable HTTP transport layer
  tests/                      Server integration tests
shared/
  HarnessHub.Contracts/       Shared DTOs and MCP data contracts
  HarnessHub.Remote/          Desktop client remote protocol proxy
  tests/                      Contract and serialization tests
connectors/
  acp/                        ACP protocol conformance kit (HarnessHub.Acp / Kit)
docs/                         Architecture, MCP tool design guide, and protocol contract specs
packaging/                    Standalone Windows/Linux server and portable client deployment guides
scripts/                      Launch, foreground dev server, update/restart, publish, architecture, and smoke scripts
HarnessHub.slnx               Solution file
```
