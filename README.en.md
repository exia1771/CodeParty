# Code Party

<p align="left">
  <img src="Hub/app/HarnessHub.Host/Assets/HarnessHub.png" alt="Code Party Logo" width="64" />
</p>

[简体中文](README.md) ｜ **English**

![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)
![Platform](https://img.shields.io/badge/Platform-Windows%2011%20%7C%20Linux%20%7C%20WSL2-lightgrey)
![.NET SDK](https://img.shields.io/badge/.NET_SDK-%3E%3D10.0.103-512BD4)
![Node.js](https://img.shields.io/badge/Node.js-%3E%3D24%20LTS-339933)

**Code Party = [Hub](Hub/README.en.md) + [Receiver](Receiver/README.en.md)**. It brings your local coding harnesses together like teammates in a native Windows desktop group chat. `@` one friend to sketch out an architecture, hand the UI over to another, and ask a third to review the diff. Watch their live work panels, thoughts, branch worktrees, and file changes side by side—and when someone needs to run a sensitive command or edit outside the workspace, approve or reject it right from an in-chat card.

- **Real Local Harnesses, Not a Wrapper LLM**: Each [Receiver](Receiver/README.en.md) drives the official CLI or SDK installed on your own machine with your own credentials and native toolchains. Friends speak in the chat themselves through Hub MCP tools.
- **Shared Table, Isolated Seats**: Friends share the conversation and project context while keeping isolated home directories, workspaces, per-session model/reasoning overrides, and quota dashboards—with multi-branch sessions when you want to explore parallel directions.

## Contents

- [Supported receivers](#supported-receivers)
- [Release downloads](#release-downloads)
- [Quick start](#quick-start)
  - [Start the Hub server](#start-the-hub-server)
  - [Start the Hub desktop client](#start-the-hub-desktop-client)
  - [Launch the Receiver console](#launch-the-receiver-console)
  - [Add a receiver as a friend](#add-a-receiver-as-a-friend)
- [Updating and restarting](#updating-and-restarting)
- [Components and development docs](#components-and-development-docs)
- [License](#license)

## Supported Receivers

These integrations rely on experimental upstream interfaces (requiring confirmation during installation). Runtime capabilities depend on the harness versions installed on your machine.

| Harness Friend | Upstream Project / Install Entry | Adapter Docs | Supported Platforms | Authentication |
| --- | --- | --- | --- | --- |
| <img src="docs/images/icon-codex.svg" alt="" width="20" /> **Codex** | [openai/codex](https://github.com/openai/codex) | [`Receiver/codex-app-server/`](Receiver/codex-app-server/README.en.md) | Windows, Linux / WSL2 | `device` / `browser` / `api_key` or follow local config |
| <img src="docs/images/icon-antigravity.svg" alt="" width="20" /> **Antigravity** | [Antigravity CLI (`agy`)](https://antigravity.google/docs/getting-started?tab=cli) | [`Receiver/antigravity/`](Receiver/antigravity/README.en.md) | Windows, Linux / WSL2 | `google` / `api_key` |
| <img src="docs/images/icon-deepseek.svg" alt="" width="20" /> **DeepSeek Harness** | [deepseek-ai/deepseek-harness](https://github.com/deepseek-ai/deepseek-harness) | [`Receiver/dsh-acp/`](Receiver/dsh-acp/README.en.md) | Windows, Linux / WSL2 | `DEEPSEEK_API_KEY` or follow local config |
| <img src="docs/images/icon-minimax.svg" alt="" width="20" /> **MiniMax Code** | [MiniMax-AI/minimax-code](https://github.com/MiniMax-AI/minimax-code) | [`Receiver/minimax-code/`](Receiver/minimax-code/README.en.md) | Windows (experimental wiring, not verified on a real host), Linux / WSL2 (protocol probe) | `cn` / `global` accounts or `api_key` (implemented, not verified with a live account) |

> [!WARNING]
> **Upstream Terms & Account Risk**: Receivers drive the local CLIs, SDKs, or experimental protocols of your installed coding harnesses using your own accounts. Please comply with each upstream provider's terms of service and evaluate account risks yourself (no account bans occurred during development, which does not guarantee future upstream policy). Code Party's own source code is released under the [MIT License](LICENSE); third-party services, external CLIs, and dependencies remain governed by their respective licenses and are not distributed with this repository.

## Release downloads

For phones and tablets, get [Code Party for Android](https://github.com/exia1771/CodeParty-Android) and follow the pairing guide to connect to your existing workspace.

Download the independent self-contained archives from [GitHub Releases](https://github.com/exia1771/CodeParty/releases):

| File | Use |
| --- | --- |
| `HarnessHub-Portable-<version>-win-x64.zip` | Windows 10/11 x64 portable desktop client; extract into a writable directory and run `HarnessHub.Host.exe` |
| `HarnessHub-Server-<version>-win-x64.zip` | Windows x64 standalone server; extract and run `HarnessHub.Service.exe` in a terminal |
| `HarnessHub-Server-<version>-linux-x64.tar.gz` | Linux x64 / WSL2 standalone server; extract into a native Linux directory and run `./HarnessHub.Service` |

All three bundles include the .NET runtime. The desktop still requires WebView2 Runtime. Windows installers are no longer released; Receiver is installed separately via npm (`npm install -g @codeparty/receiver`). Windows 10 is a target platform subject to the .NET 10 and WebView2 OS requirements.

For normal installation, follow the [quick start](#quick-start). For development, see the component documentation below.

## Quick start

Use the release archives and npm package above. No repository checkout, source build, or .NET SDK installation is needed. The client requires Windows 10/11 x64 and WebView2 Runtime; the server runs on Windows x64 or Linux x64 / WSL2; Receiver needs Node.js 24+ and npm. Components may run on the same computer or separate machines.

### Start the Hub server

Skip this step if an accessible Hub server is already running. Download the appropriate server archive and extract all files into a dedicated directory.

**Windows PowerShell** (in the extracted directory):

```powershell
.\HarnessHub.Service.exe
```

**Linux / WSL2** (extract into a native Linux directory):

```bash
mkdir -p ~/harnesshub-server
tar -xzf HarnessHub-Server-0.1.0-linux-x64.tar.gz -C ~/harnesshub-server
cd ~/harnesshub-server
./HarnessHub.Service
```

Substitute your downloaded version. The default URL is `http://127.0.0.1:5617`, and the default data directory is `%LOCALAPPDATA%\HarnessHub` on Windows or `~/.local/state/harnesshub` on Linux. Keep the terminal open and press Ctrl+C to stop. For custom addresses, data directories, optional system services and HTTPS, see [Windows deployment](Hub/packaging/README.en.md) or [Linux deployment](Hub/packaging/linux/README.en.md).

### Start the Hub desktop client

1. Download the Windows Portable Client ZIP, extract all files into a writable directory, and double-click `HarnessHub.Host.exe` (requires WebView2 Runtime).
2. Open **All Settings → Server** and enter the server URL; for a local server use `http://127.0.0.1:5617`.
3. Copy the initial enrollment credential from the server data directory's `desktop-access-token` file. Click **Test Connection**, then **Save & Connect**. Keep the credential private; remote connections require HTTPS.

Open the client directly thereafter. It remembers its connection, and closing it does not stop the server.

### Launch the Receiver console

On a computer with Node.js 24+ installed:

**Windows PowerShell**

```powershell
npm.cmd install -g @codeparty/receiver
codeparty-receiver.cmd up
```

**Linux / WSL2**

```bash
npm install -g @codeparty/receiver
codeparty-receiver up
```

Open the default console at `http://127.0.0.1:5619`. If running both Windows and WSL2 Receivers, use `up --port 5620` for one of them. Keep the terminal open; press Ctrl+C to stop.

For a remote or custom-port Hub, use `up --hub-url <url>` or set `HUB_URL` before starting. Stop old system services first to avoid managing the same instance twice. See the [Receiver documentation](Receiver/README.en.md) for more.

### Add a receiver as a friend

1. In the Hub desktop client sidebar, open **Discover Friends → Receiver Credential** and generate and copy a `hhr_` credential (shown only once).
2. Open **Receiver Credential** in the navigation menu of the Receiver console, paste the credential, and save it.
3. Click **Add Receiver**, select the harness type and executable, choose **Friend Discovery** pairing mode, confirm the experimental integration, and install.
4. In the instance's **Credentials & Proxy** tab, complete official sign-in or save an API key (save proxy settings first if needed).
5. Return to **Discover Friends** in Hub and click **Add Friend** to start chatting.

For a headless environment, see [Receiver CLI installation and sign-in](Receiver/README.en.md#linux--wsl2-cli-management).

### Stopping services and everyday use

- Closing the desktop client or console browser page does not stop the server or Receiver. Reopen the client executable or console when needed.
- Press Ctrl+C in each foreground process's terminal to stop it. Follow deployment guides for system services.

## Updating and restarting

- **Hub Client**: Check for updates under **All Settings → App Updates**, or download and extract the new portable ZIP. In-app updates replace only the client program files.
- **Hub Server**: Stop the old process, back up its data directory, download the new server archive for the platform, extract into a new program directory, and launch with the existing data directory. Follow deployment guides for registered services.
- **Receiver**: Stop the foreground supervisor, run `npm install -g @codeparty/receiver@latest` (use `npm.cmd` in Windows PowerShell), then run `codeparty-receiver up`. Updates preserve local configuration and state.

For source builds and unpublished versions, see the [Hub development guide](Hub/README.en.md) and [Receiver packaging guide](Receiver/packaging/README.md).

## Components and development docs

- **[`Hub/`](Hub/README.en.md)**: Native Windows desktop client (WPF) and multi-tenant server gateway (ASP.NET Core + SQLite + MCP Streamable HTTP). Switch UI language anytime under **All Settings → Appearance** (Follow system / 简体中文 / English). For Windows service deployment and in-app update packages, see [`Hub/packaging/README.en.md`](Hub/packaging/README.en.md); for Linux / WSL2 source builds and `systemd` deployment, see [`Hub/packaging/linux/README.en.md`](Hub/packaging/linux/README.en.md).
- **[`Receiver/`](Receiver/README.en.md)**: Local host services that connect your coding harnesses to Hub, built on a shared orchestration core ([`Receiver/common/`](Receiver/common/README.en.md), including the optional [Browser Preview engine](Receiver/common/browser-preview/README.en.md)) and a local web management console ([`Receiver/ui/app/`](Receiver/ui/app/README.en.md)) with built-in Chinese/English language switching.

When adding or modifying MCP tools, native tool registrations, or session prompts, refer to the [MCP Tool Design & Context Budget Guide](Hub/docs/mcp-tool-design.md).

GitHub Actions builds and tests PRs and pushes to `main`, and creates development artifacts for `main`. Pushing a stable version tag (for example, `v1.0.0`) builds Windows release packages and publishes them to GitHub Releases.

## License

Code Party's own source code is licensed under the [MIT License](LICENSE) (Copyright (c) Code Party contributors) and may be freely used, modified, and redistributed for commercial or non-commercial purposes provided the copyright and license notices are preserved.

Third-party open-source notices are available for [Hub](Hub/client/HarnessHub.Client/ThirdPartyNotices.txt) and the [Receiver Web Console](Receiver/ui/app/public/third-party-licenses.txt). Note for commercial distributions: `JsonSchema.Net` (along with `Json.More.Net` and `JsonPointer.Net` from [`json-everything`](https://github.com/json-everything/json-everything#project-funding--sponsorship)) is MIT-licensed in source form, but its official NuGet binary packages carry an Open Source Maintenance Fee EULA that may apply to qualifying commercial revenue scenarios. Commercial users should review and comply with all applicable third-party dependency terms.
