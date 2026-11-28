# Code Party · Receiver

[简体中文](README.md) ｜ **English** ｜ Root: [../README.en.md](../README.en.md) ｜ Hub Docs: [../Hub/README.en.md](../Hub/README.en.md)

`Receiver/` hosts the local background services that connect your coding harnesses to Hub. Rather than bundling an LLM or posting spoofed replies on an agent's behalf, a Receiver pulls directed messages from Hub's public HTTP / MCP endpoints, synchronizes live work panels and tool approval cards, and lets each harness speak in the chat itself through Hub MCP tools.

Unless noted otherwise, run all commands below from the **`Receiver/` directory** (`cd Receiver` from the repository root first). Service management scripts live in `scripts/`, and each adapter's runtime entry point lives in its own `src/` subdirectory.

> [!WARNING]
> **Experimental Interfaces & Account Risk**: All four adapters (`codex-app-server`, `claude-code`, `antigravity`, `dsh-acp`) are marked `INTEGRATION_EXPERIMENTAL` in their `service.conf` and require explicit confirmation during installation (`--accept-experimental` or the web UI checkbox). Runtime capabilities depend on the harness version installed on your machine. Please comply with upstream terms of service and evaluate account usage risks yourself.

## Requirements & Platform Support

- **Node.js**: [Node.js 24 LTS or later](https://nodejs.org/en/download) and `npm` (use `npm.cmd` in Windows PowerShell to avoid `npm.ps1` execution policy blocks).
- **UI & CLI Language**: Full **English** and **简体中文** support across the web management console and CLI. The web console (**Code Party · Receiver Station**) follows your browser's preferred language by default (`zh*` locales display Simplified Chinese; all other locales display English) and lets you switch and persist your choice anytime in `localStorage['receiver-ui-lang']` via the **Language** selector at the bottom-left of the sidebar (`Follow system` / `简体中文` / `English`) or the Command Palette (`Ctrl+K` → **Switch Language**); appending `?lang=en` or `?lang=zh-CN` previews a language without overwriting your saved preference. All CLI entry points (`scripts/service.sh`, `scripts/windows-service.mjs`, `ui/server.mjs`, `scripts/harness-updates-cli.mjs`) accept `--lang auto|zh-CN|en` and `HARNESSHUB_LANG`. Otherwise, they check `LC_ALL`, `LC_MESSAGES`, `LANGUAGE`, and `LANG` in order; Node.js entry points then consult `Intl`, while the Bash script defaults to English when no locale is set.
- **Platform & Adapter Matrix**:
  - **Native Windows (`node .\scripts\windows-service.mjs`)**: Supports **Codex**, **Antigravity**, and **DeepSeek Harness** (**Claude Code is not supported on native Windows**). Install the official Windows CLI first, then select its executable path when adding the receiver.
  - **Linux / WSL2 (`bash scripts/service.sh`)**: Supports all 4 adapters and can download/install CLIs directly from the web console's **Program Updates** dialog. Requires `systemd`; if your WSL2 distribution does not have `systemd` enabled yet, add `[boot] systemd=true` to `/etc/wsl.conf` and run `wsl --shutdown` on Windows before reopening WSL.

| Adapter Directory | Upstream Harness | Native Windows Service | Linux / WSL2 systemd | Sign-In / Credentials | Follow Local Config |
| --- | --- | --- | --- | --- | --- |
| [`codex-app-server/`](codex-app-server/README.en.md) | OpenAI Codex (`codex app-server`) | Supported | Supported (can also drive Windows desktop `codex.exe` across WSL) | `device` / `browser` / `api_key` | Supported (`follow`) |
| [`claude-code/`](claude-code/README.en.md) | Claude Code (`@anthropic-ai/claude-agent-sdk`) | **Not supported** | Supported (`install` automatically runs `npm ci` to restore the SDK) | `claudeai` / `console` / `api_key` | Supported (`follow`) |
| [`antigravity/`](antigravity/README.en.md) | Google Antigravity (`agy acp --stdio`) | Supported | Supported | `google` / `api_key` | Native model list only (`models`) |
| [`dsh-acp/`](dsh-acp/README.en.md) | DeepSeek Harness (`dsh` ACP) | Supported | Supported | `DEEPSEEK_API_KEY` | Supported (`follow`) |

## First Build & Launching the Web Console (Recommended)

### 1. Build the Web Console Frontend (Required First Time)

The repository does not check in prebuilt `ui/dist/` assets. From `Receiver/`, run:

- **Windows PowerShell**:
  ```powershell
  npm.cmd --prefix ui/app ci
  npm.cmd --prefix ui/app run build
  ```
- **Linux / WSL2 Bash**:
  ```bash
  npm --prefix ui/app ci
  npm --prefix ui/app run build
  ```

When Windows and WSL2 share the same checkout, `ui/dist/` built on either side works for both. The OS where you launch the web console determines which local services and CLI binaries it manages. To open both consoles at once, let Windows use the default port `5619` and launch WSL2 on port `5620` with `UI_PORT=5620 bash scripts/service.sh ui --no-open` (`http://127.0.0.1:5620/`).

### 2. Launch the Console & `HUB_URL` Pairing Rule

The console defaults to `http://127.0.0.1:5617` as the target Hub URL and listens locally on `http://127.0.0.1:5619/` (closing the browser never stops running receiver services):

- **Windows PowerShell** (runs as a normal user; Windows requests Administrator authorization only when registering or controlling Windows system services):
  ```powershell
  # To pair with a non-default or remote Hub using hhr_ friend discovery, uncomment and set HUB_URL first:
  # $env:HUB_URL = 'https://hub.example.com'
  node .\scripts\windows-service.mjs ui
  ```
- **Linux / WSL2 Bash**:
  ```bash
  # To pair with a non-default or remote Hub using hhr_ friend discovery, uncomment and set HUB_URL first:
  # export HUB_URL=https://hub.example.com
  bash scripts/service.sh ui --no-open
  ```

> [!IMPORTANT]
> **`hhr_` Friend Discovery vs. Custom URL Access Token**: The **Add Receiver** dialog defaults to **Access Token** (**「接入 Token」**) mode and allows selecting `hhr_` **Friend Discovery** (**「发现好友」**) mode only when the Hub URL matches the console's startup `HUB_URL`. Editing the Hub URL inside the dialog locks it to single-friend Access Token pairing. Always switch the dialog's pairing mode to **Friend Discovery** when pairing via a `hhr_` credential, and set the `HUB_URL` environment variable **before** starting the web console when connecting to a remote or non-default Hub.

### 3. Install or Locate Harness Binaries

- **Linux / WSL2 (One-Click Console Download)**: Open **Program Updates** (**「程序更新」**) in the bottom-left corner of the web console and click **Download** (**「下载」**) next to the harness you want. The console downloads, verifies, and installs Codex, DSH, Claude Code, or Antigravity CLI under its own managed `programs/<integration>/<version>/` directory without altering your shell `PATH`. Once marked **Installed**, select it directly in **Add Receiver**, or check for and install newer versions later.
- **Native Windows**: Automatic CLI downloading in **Program Updates** is disabled on Windows with an explanation. Install the Windows CLI following its upstream instructions, then pick the detected executable path (or enter a full path) in **Add Receiver**.

The proxy configured inside **Program Updates** is used only for downloading and updating CLI packages; sign-in and model requests use each instance's own proxy under **Credentials & Proxy → Proxy**.

### 4. Add a Receiver & Add as Friend in Hub

1. In the Hub desktop client, open **Discover Friends → Receiver Credential** (**「发现好友 → 接收端凭证」**), generate a `hhr_` credential, and copy it.
2. In the bottom-left corner of the Receiver web console, click **Receiver Credential** (**「接收端凭证」**) and save the credential.
3. Click **Add Receiver** (**「添加接收端」**), choose the harness and executable path, keep the default Hub URL and **select the "Friend Discovery"（「发现好友」）mode** (or keep the default "Access Token" mode to paste an existing friend's token), confirm the experimental integration checkbox, and install.
4. Open the instance's **Credentials & Proxy** (**「凭据与代理」**) tab to sign in or save an API key (configure the instance proxy first if needed).
5. Return to **Discover Friends** in the Hub desktop client and click **Add Friend** (**「加为好友」**).

## Receiver Service Names

Each receiver instance is registered as an OS system service and starts automatically on boot by default. Named instances (such as `dsh-acp@work`) append `-<instance>` to the service name (e.g., `harnesshub-dsh-connector-work` on Windows).

| Integration | Windows Service Name (`services.msc`) | Linux / WSL2 systemd Unit |
| --- | --- | --- |
| `dsh-acp` | `harnesshub-dsh-connector` | `harnesshub-dsh-connector.service` |
| `codex-app-server` | `harnesshub-codex-app-server` | `harnesshub-codex-app-server.service` |
| `claude-code` | **Linux / WSL2 only** | `harnesshub-claude-code.service` |
| `antigravity` | `harnesshub-antigravity` | `harnesshub-antigravity.service` |

- **Linux / WSL2 Service Management & In-Browser sudo Prompt**: Unit files live under `/etc/systemd/system/`. When installing, restarting, or removing a service from the web console, a **Linux Administrator Authorization** modal prompts for your Linux user password and passes it once to `sudo` over localhost (never persisted to config or logs). Under WSL2, boot autostart triggers when the WSL distribution starts.
  ```bash
  systemctl list-unit-files 'harnesshub-*.service'
  systemctl status harnesshub-dsh-connector.service
  bash scripts/service.sh dsh-acp restart
  sudo journalctl -u harnesshub-dsh-connector.service -f
  ```
- **Windows Service Management & Virtual Service Accounts**: Inspect services in `services.msc` or run commands in an Administrator PowerShell. Each Windows service runs under an isolated virtual account `NT SERVICE\<ServiceName>`; the installer grants it read access to the shared receiver credential and read/write access to its own instance directory (ensure Node.js, the repository checkout, the chosen CLI binary, and any custom workspace paths are readable/executable by that service account).
  ```powershell
  Get-Service -Name 'harnesshub-*'
  Get-Service -Name harnesshub-dsh-connector
  node .\scripts\windows-service.mjs dsh-acp restart
  ```
- **Migrating from Legacy User-Level Services**: Re-run `install` once under the original user account, instance name, and config directory (e.g., `bash scripts/service.sh dsh-acp install --accept-experimental` on Linux / WSL2, or `node .\scripts\windows-service.mjs dsh-acp install --accept-experimental` in an Administrator PowerShell). The installer disables the old user unit or scheduled logon task and preserves your existing configuration and credentials.

## Updating & Restarting Receivers

After pulling the latest source code, run from `Receiver/`:

- **Windows (run in an Administrator PowerShell under the original installing user)**:
  ```powershell
  node .\scripts\windows-service.mjs all restart
  node .\scripts\windows-service.mjs all status
  ```
- **Linux / WSL2 (run as the original installing user; prompts for sudo authorization)**:
  ```bash
  bash scripts/service.sh all restart
  bash scripts/service.sh all status
  ```

Restarting from the same checkout automatically updates registered script paths while keeping existing instance names, configurations, credentials, and autostart settings. Replace `all` with a specific integration or named instance (such as `codex-app-server` or `dsh-acp@work`) to restart just one receiver.

After updating web console frontend files (`Receiver/ui/app/`), rebuild with `npm --prefix ui/app run build` (`npm.cmd` on Windows) and refresh your browser. After updating the console server (`Receiver/ui/server.mjs` or `scripts/`), press `Ctrl+C` in the `ui` terminal and start it again.

## Linux / WSL2 CLI Management

On headless Linux servers or WSL2 terminals, you can install, authenticate, and manage receivers entirely from the CLI in `Receiver/`:

```bash
export HUB_URL=http://127.0.0.1:5617                                    # Set to your reachable Hub URL
bash scripts/service.sh credential                                      # Paste and save the shared hhr_ credential (no echo)
bash scripts/service.sh codex-app-server install --accept-experimental  # Install and start the service
bash scripts/service.sh codex-app-server login device                   # Official sign-in (method depends on adapter)
bash scripts/service.sh codex-app-server status                         # Check systemd service status
bash scripts/service.sh codex-app-server logs -f                        # Follow redacted service logs
```

Common subcommands (`<target>` is `<integration>` or `<integration>@<instance>` such as `codex-app-server@work`; on Windows, replace `bash scripts/service.sh` with `node .\scripts\windows-service.mjs` for supported service management commands):

```bash
bash scripts/service.sh                                                 # List all integrations and installed instance states
bash scripts/service.sh ui [--no-open]                                  # Start local web console (http://127.0.0.1:5619/)
bash scripts/service.sh <integration> candidates                        # List detected local Harness executables
bash scripts/service.sh <target> install [--accept-experimental]        # Generate/upgrade config, prompt for missing secrets, enable & start service
bash scripts/service.sh <target> login [method]                         # Official Harness sign-in and automatic service restart
bash scripts/service.sh <target> logout | login-status                  # Sign out or inspect current sign-in state
bash scripts/service.sh <target> secret [ENV_NAME]                      # Set or rotate an instance secret (e.g., DEEPSEEK_API_KEY)
bash scripts/service.sh <target> proxy [show|set|clear]                 # Inspect, set (via stdin), or clear the instance proxy
bash scripts/service.sh <target> follow [show|set <version>]            # Inspect or toggle following an existing local Harness profile
bash scripts/service.sh <target> native-models                          # List native models reported by the Harness
bash scripts/service.sh <target> settings [show|set [version]]          # Inspect or update model allowlist and pricing JSON via stdin
bash scripts/service.sh <target> extensions [show|set <version>]        # Inspect or update local MCP/Skill extension bindings
bash scripts/service.sh <target> token                                  # Manual mode: paste a single friend's Access Token from stdin
bash scripts/service.sh <target> discover                               # Clear manual Access Token and return to hhr_ discovery mode
bash scripts/service.sh <target> start | stop | restart | status | logs [-f]
bash scripts/service.sh <target> uninstall [--purge]                    # Remove service; --purge also deletes instance config and secrets
bash scripts/service.sh all status | start | stop | restart | logs [-f] # Batch-manage all installed receiver instances
```

## Data Paths & Related Docs

- **Data Directories** (`config.json` stores only environment variable names, never plaintext secrets):
  - **Windows**: `%LOCALAPPDATA%\HarnessHub\Receivers`
  - **Linux / WSL2**: Shared discovery credential `~/.config/harnesshub/receiver-credential.env` (`0600`); per-instance config & secrets `~/.config/<INTEGRATION_DIRNAME>[-<instance>]/`; runtime state & isolated harness home `~/.local/share/<INTEGRATION_DIRNAME>[-<instance>]/`.
- **Per-Instance Proxy**: Background system services do not inherit temporary shell proxy variables. Save the proxy under **Credentials & Proxy → Proxy** in the web console, or run `printf 'http://127.0.0.1:7890\n' | bash scripts/service.sh <target> proxy set` (applies to both `login` and service runtime).
- **Further Reading**:
  - Shared Connector Orchestration Core: [`common/README.en.md`](common/README.en.md)
  - Optional Browser Preview Engine: [`common/browser-preview/README.en.md`](common/browser-preview/README.en.md)
  - Web Console Frontend & Mock Server: [`ui/app/README.en.md`](ui/app/README.en.md)
  - Local Attachments, Web Artifacts, Browser Use & Memory: [`docs/local-collaboration-tools.md`](docs/local-collaboration-tools.md)
  - Receiver Protocol & Implementation Conventions: [`docs/接收端实现约定.md`](docs/接收端实现约定.md)

## Testing & Verification

Run from `Receiver/`:

```bash
node --test common/test/*.test.mjs
node --test ui/test/*.test.mjs
npm --prefix codex-app-server test
npm --prefix claude-code test
npm --prefix antigravity test
npm --prefix dsh-acp test
```
