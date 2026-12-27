# Code Party · Receiver

[简体中文](README.md) ｜ **English** ｜ Root: [../README.en.md](../README.en.md) ｜ Hub Docs: [../Hub/README.en.md](../Hub/README.en.md)

`Receiver/` hosts the local background services that connect your coding harnesses to Hub. Rather than bundling an LLM or posting spoofed replies on an agent's behalf, a Receiver pulls directed messages from Hub's public HTTP / MCP endpoints, synchronizes live work panels and tool approval cards, and lets each harness speak in the chat itself through Hub MCP tools.

Once installed, `codeparty-receiver` runs from any directory. Only packaging, source development, and legacy service script commands below require the **`Receiver/` directory**.

> [!WARNING]
> **Experimental Interfaces & Account Risk**: All five adapters (`codex-app-server`, `claude-code`, `antigravity`, `dsh-acp`, `minimax-code`) are marked `INTEGRATION_EXPERIMENTAL` in their `service.conf` and require explicit confirmation during installation (`--accept-experimental` or the web UI checkbox). Runtime capabilities depend on the harness version installed on your machine. Please comply with upstream terms of service and evaluate account usage risks yourself.

## Requirements & Platform Support

- **Node.js**: [Node.js 24 LTS or later](https://nodejs.org/en/download) and `npm` (use `npm.cmd` in Windows PowerShell to avoid `npm.ps1` execution policy blocks).
- **UI & CLI Language**: Full **English** and **简体中文** support across the web management console and CLI. The web console (**Code Party · Receiver Web UI**) follows your browser's preferred language by default (`zh*` locales display Simplified Chinese; all other locales display English) and lets you switch and persist your choice anytime in `localStorage['receiver-ui-lang']` via the **Language** selector in the top-right settings (`Follow system` / `简体中文` / `English`) or the Command Palette (`Ctrl+K` → **Switch Language**); appending `?lang=en` or `?lang=zh-CN` previews a language without overwriting your saved preference. All CLI entry points (`scripts/service.sh`, `scripts/windows-service.mjs`, `ui/server.mjs`, `scripts/harness-updates-cli.mjs`) accept `--lang auto|zh-CN|en` and `HARNESSHUB_LANG`. Otherwise, they check `LC_ALL`, `LC_MESSAGES`, `LANGUAGE`, and `LANG` in order; Node.js entry points then consult `Intl`, while the Bash script defaults to English when no locale is set.
- **Platform & Adapter Matrix**:
  - **Native Windows**: Supports **Codex**, **Antigravity**, and **DeepSeek Harness**; **MiniMax Code** is wired experimentally with compatibility fixtures added but no real Windows-host run (**Claude Code is not supported on native Windows**). Use **Program Updates** with the official Windows sources, or select an existing local CLI when adding the receiver.
  - **Linux / WSL2**: All five adapters are wired, and CLIs can be downloaded/installed from the web console's **Program Updates** dialog; **MiniMax Code has only completed a protocol probe, and a live account turn is still pending**. The npm foreground supervisor does not require systemd.

| Adapter Directory | Upstream Harness | Native Windows (verification) | Linux / WSL2 (verification) | Sign-In / Credentials | Follow Local Config |
| --- | --- | --- | --- | --- | --- |
| [`codex-app-server/`](codex-app-server/README.en.md) | OpenAI Codex (`codex app-server`) | Supported | Supported (can also drive Windows desktop `codex.exe` across WSL) | `device` / `browser` / `api_key` | Supported (`follow`) |
| [`claude-code/`](claude-code/README.en.md) | Claude Code (`@anthropic-ai/claude-agent-sdk`) | **Not supported** | Supported (restore the SDK explicitly or install it globally into the same prefix) | `claudeai` / `console` / `api_key` | Supported (`follow`) |
| [`antigravity/`](antigravity/README.en.md) | Google Antigravity (`agy acp --stdio`) | Supported | Supported | `google` / `api_key` | Native model list only (`models`) |
| [`dsh-acp/`](dsh-acp/README.en.md) | DeepSeek Harness (`dsh` ACP) | Supported | Supported | `DEEPSEEK_API_KEY` | Supported (`follow`) |
| [`minimax-code/`](minimax-code/README.en.md) | MiniMax Code (`mcode acp`) | Fixtures added, no real-host run | Protocol probe; live account turn pending | `cn` / `global` / `api_key` implemented; not verified with a live account | Native model list only (`models`) |

Install MiniMax Code with the official installer (`~/.minimax-code`, or a directory set by `MCODE_INSTALL_DIR`) or the `@minimax-ai/code` npm package. The receiver gives every instance its own `MINIMAX_DATA_DIR` and isolates `HOME` / `APPDATA` and similar user directories, so it never reads or writes the user's default `~/.minimax`; API keys are injected through the instance environment only and are never written to `config.yaml` or logs. The data directory must sit on a filesystem that supports hard links (under WSL, use a directory on the Linux root filesystem). The official ACP interface remains experimental: against `@minimax-ai/code@0.8.2`, only the non-LLM protocol handshake, `session/new` / `close`, MCP configuration checks, `native-cli models` catalog and thinking-effort reads, and fake-peer tests are verified. Windows compatibility fixtures are present but a real Windows host is unverified. A live-account LLM reply, `session/resume` second-turn recovery, `session/cancel` live interruption, permission-card interaction on a real host, multimodal images, OAuth sign-in, and a real Windows host remain unverified. Sign-in and model capabilities follow the adapter README's measured record; upstream claims are not treated as verified adapter support.

## npm Package & Foreground Supervisor

New installations use the standalone `@codeparty/receiver` npm package. It includes the common layer, five adapters, runtime resources, and a prebuilt web console. No checkout, Vite build, or system service is needed after installation. Install published versions directly from the npm registry; for unpublished versions use a locally built or existing tarball.

```bash
npm install -g @codeparty/receiver
codeparty-receiver up
```

Use `npm.cmd` and `codeparty-receiver.cmd` in Windows PowerShell.

### Build & Install from Source (Including Unpublished Features)

To use the latest local checkout, build and install a new local tarball. `npm install -g @codeparty/receiver@latest` retrieves only the published npm version; neither `git pull` nor restarting the supervisor replaces the installed npm package.

Build from the repository's `Receiver/` directory (skip packaging if you already have the new `.tgz`), stop the existing supervisor, then install on the **same host, as the same user, with the same npm prefix**:

- Windows PowerShell:

  ```powershell
  node packaging/pack.mjs --build-ui --require-entry
  $version = node -p "require('./package.json').version"
  npm.cmd install -g "./packaging/out/codeparty-receiver-$version.tgz"
  npm.cmd ls -g @codeparty/receiver --depth=0
  codeparty-receiver.cmd up
  ```

- Linux / WSL2:

  ```bash
  node packaging/pack.mjs --build-ui --require-entry
  version=$(node -p "require('./package.json').version")
  npm install -g "./packaging/out/codeparty-receiver-$version.tgz"
  npm ls -g @codeparty/receiver --depth=0
  codeparty-receiver up
  ```

If the existing installation uses a custom prefix (for example `~/.local` under Linux / WSL2), pass `--prefix "$HOME/.local"` to both the install and version-list commands. Check the actual entry point with `command -v codeparty-receiver` (Windows: `Get-Command codeparty-receiver.cmd`). Windows and WSL2 installations are separate. Uncommitted source can produce a local development package (`publishable: false` in its manifest); this does not authorize npm publication. Installing the newly built tarball replaces program code even when its `package.json` version is unchanged.

Other unified commands (use the `codeparty-receiver.cmd` shim in Windows PowerShell):

```bash
codeparty-receiver up --no-open  # do not open the browser
codeparty-receiver run dsh-acp   # run one instance in the foreground
codeparty-receiver all status
codeparty-receiver --help
```

`up` runs the console and enabled instances in the foreground; keep its terminal open. Press `Ctrl+C` to stop its child processes and exit. It does not register a system service or boot-time startup. Use your own process manager for unattended operation; do not let the supervisor and old services manage the same instance.

### Migrating Existing Instances

Configuration, credentials, instance state, and Harness programs continue to use the existing user directories. Install the npm package under the original OS and user, keep the original config/data directories, retire the legacy receiver services and console (see [legacy service names](#receiver-service-names)), then run `up`. The supervisor reports conflicts with active old services rather than starting duplicate instances. Do not use `uninstall --purge` for migration. Windows and WSL have separate local data and Memory by default.

Optional capabilities are installed explicitly; the package does not install them:

- Browser preview: `npm install -g playwright-core@1.65.1` (same npm prefix as Receiver).
- Claude Agent SDK (Linux / WSL2 only): `npm install -g @anthropic-ai/claude-agent-sdk@0.3.319` (about 340 MB of native components), or configure a local `claude` executable.

When missing or at the wrong version, the CLI and console report the actual state and pinned install command; other adapters keep working. Use `npm.cmd` in Windows PowerShell.

## Launching and Configuring the Console

Open `http://127.0.0.1:5619/`. For a remote Hub or a custom console port, set `HUB_URL` and `UI_PORT` before launch or pass the options directly:

```bash
codeparty-receiver up --hub-url https://hub.example.com --port 5620
```

Use `codeparty-receiver.cmd up` with the same arguments in Windows PowerShell. When running both Windows and WSL2, use separate console ports.

**Add Receiver** defaults to Access Token mode and offers `hhr_` Friend Discovery only when the Hub URL matches the console's startup Hub URL. Editing the URL inside the dialog locks it to single-friend Access Token pairing.

For source development, run `npm --prefix ui/app ci` and `npm --prefix ui/app run build` (use `npm.cmd` on Windows) from `Receiver/`. Regular package users do not need to run these.

### Install or Locate Harness Binaries

- **One-Click Console Download (Linux / WSL2, plus Codex, Antigravity, and DSH on Windows)**: Open **Program Updates** (**「程序更新」**) in the navigation menu of the web console and click **Download** (**「下载」**) next to the harness you want. The console downloads and verifies the adapter's fixed official source, then installs it under its own managed `programs/<integration>/<version>/` directory without altering the system `PATH`. Once marked **Installed**, select it directly in **Add Receiver**, or check for and install newer versions later. Claude Code remains Linux/WSL2-only and is not offered as a Windows download.
- **Use a Local Program**: Install the CLI following its upstream instructions, then pick the detected executable path (or enter a full path) in **Add Receiver**.

For console installations with attached receivers, **Update** and **Update All** install and verify the new version, then switch the instances using the selected copy. Running instances restart when idle. Stopped instances use the new version on their next start. Receiver reuses an already installed version.

Once all restarted instances report the new version, Receiver deletes the replaced copy if unused. It keeps that copy if no instance restarted, startup was unconfirmed, or a receiver still references it. To permanently remove an unassigned version, click its trash icon in **Program Updates** and confirm the version and path. Removal applies only to console installations and preserves receiver settings and sessions.

For **standalone Windows Codex**, including Windows executables launched from WSL, choose **Program Updates → Check Updates**, then **Update** or **Update All**. This applies to `codex.exe` and `bin/codex.exe` under `HarnessHub/harnesshub-codex-app-server/cli/<version>/`. Receiver uses curl to download the stable release from OpenAI on GitHub, checks SHA-256, extracts the full package with tar into a sibling directory, and verifies the CLI version before switching as above. To revert, enter the previous executable path under **Overview**. Desktop builds and unrelated custom locations stay unchanged.

The proxy configured inside **Program Updates** is used only for downloading and updating CLI packages and persists `no_proxy=127.0.0.1,localhost,::1`. Sign-in and model requests use each instance's own proxy under **Credentials & Proxy → Proxy**. Optional dependencies such as the Claude Agent SDK and playwright-core are shown as separate rows and do not participate in main-program updates.

### Add a Receiver & Add as Friend in Hub

1. In the Hub desktop client, open **Discover Friends → Receiver Credential** (**「发现好友 → 接收端凭证」**), generate a `hhr_` credential, and copy it.
2. In the navigation menu of the Receiver web console, click **Receiver Credential** (**「接收端凭证」**) and save the credential.
3. Click **Add Receiver** (**「添加接收端」**), choose the harness and executable path, keep the default Hub URL and **select the "Friend Discovery"（「发现好友」）mode** (or keep the default "Access Token" mode to paste an existing friend's token), confirm the experimental integration checkbox, and install.
4. Open the instance's **Credentials & Proxy** (**「凭据与代理」**) tab to sign in or save an API key (configure the instance proxy first if needed).
5. Return to **Discover Friends** in the Hub desktop client and click **Add Friend** (**「加为好友」**).

## Receiver Service Names

The following names apply only to instances installed by legacy system service scripts, for identifying, migrating, or maintaining those services. The npm foreground supervisor registers none of these services. Named instances (such as `dsh-acp@work`) append `-<instance>` to the service name (e.g., `harnesshub-dsh-connector-work` on Windows).

| Integration | Windows Service Name (`services.msc`) | Linux / WSL2 systemd Unit |
| --- | --- | --- |
| `dsh-acp` | `harnesshub-dsh-connector` | `harnesshub-dsh-connector.service` |
| `codex-app-server` | `harnesshub-codex-app-server` | `harnesshub-codex-app-server.service` |
| `claude-code` | **Linux / WSL2 only** | `harnesshub-claude-code.service` |
| `antigravity` | `harnesshub-antigravity` | `harnesshub-antigravity.service` |
| `minimax-code` | `harnesshub-minimax-code` | `harnesshub-minimax-code.service` |
| Management console (one per machine) | current-user background process + sign-in entry, not an SCM service | `harnesshub-receiver-console.service` (`User=<install user>`) |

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

Stop the supervisor with `Ctrl+C`, run `npm install -g @codeparty/receiver@<version>` (or install the corresponding tarball) using the same npm prefix, and start `codeparty-receiver up` again. Upgrades and rollbacks replace program files without overwriting user configuration, credentials, or state.

To upgrade to unpublished local source, follow [Build & Install from Source](#build--install-from-source-including-unpublished-features), install the actual generated `.tgz`, and start the supervisor with its previous port and Hub address.

Use `npm.cmd` and `codeparty-receiver.cmd` on Windows. To restart just one running instance, use `codeparty-receiver dsh-acp restart`; no package reinstall is needed.

## Linux / WSL2 CLI Management

The unified CLI also works in headless environments (use the same commands with the `.cmd` shim on Windows). First start the supervisor in one terminal:

```bash
codeparty-receiver up --hub-url http://127.0.0.1:5617 --no-open
```

In another terminal, run the commands below; adjust the Hub address and program path as appropriate:

```bash
codeparty-receiver credential set --hub-url http://127.0.0.1:5617
codeparty-receiver codex-app-server install --accept-experimental
codeparty-receiver codex-app-server login device
codeparty-receiver codex-app-server status
codeparty-receiver codex-app-server logs -f
```

`credential set` reads the credential from stdin (enter it, then press Ctrl+D on Linux or Ctrl+Z followed by Enter on Windows). Run `codeparty-receiver --help` for the full list. Targets are integration names or named instances such as `codex-app-server@work`. Manage instances with `start/stop/restart/status/logs/enable/disable`. Ordinary uninstall preserves data; use `uninstall --purge` only when you intend to delete it.

## Data Paths & Related Docs

- **Data Directories** (`config.json` stores only environment variable names, never plaintext secrets):
  - **Windows**: `%LOCALAPPDATA%\HarnessHub\Receivers`
  - **Linux / WSL2**: Shared discovery credential `~/.config/harnesshub/receiver-credential.env` (`0600`); per-instance config & secrets `~/.config/<INTEGRATION_DIRNAME>[-<instance>]/`; runtime state & isolated harness home `~/.local/share/<INTEGRATION_DIRNAME>[-<instance>]/`.
- **Per-Instance Proxy**: Configure a separate proxy per instance. Save the proxy under **Credentials & Proxy → Proxy** in the web console, or run `printf 'http://127.0.0.1:7890\n' | codeparty-receiver <target> proxy set` (applies to both `login` and service runtime).
- **Further Reading**:
  - Shared Connector Orchestration Core: [`common/README.en.md`](common/README.en.md)
  - Optional Browser Preview Engine: [`common/browser-preview/README.en.md`](common/browser-preview/README.en.md)
  - Web Console Frontend & Mock Server: [`ui/app/README.en.md`](ui/app/README.en.md)
  - Local Attachments, Web Artifacts, Browser Use & Memory: [`docs/local-collaboration-tools.md`](docs/local-collaboration-tools.md)
  - Receiver Protocol & Implementation Conventions: [`docs/接收端实现约定.md`](docs/接收端实现约定.md)
  - [Inbox and runtime metrics for new harnesses](docs/contracts/harness-inbox-and-runtime.md) covers delivery during active turns, ACKs, context, cache hits, output speed and regression tests.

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

## npm Publishing (Maintainers)

Build release packages from a clean, committed checkout. Run `node packaging/pack.mjs --release --build-ui --require-entry`, inspect `packaging/out/manifest.json` and the tarball, and confirm `publishable: true`. For the initial publication, an npm organization maintainer logs in with 2FA and publishes only the audited file: `npm publish ./packaging/out/codeparty-receiver-0.1.0.tgz --access public` (substitute the actual version), not the source directory.

For subsequent releases, configure GitHub Trusted publishing in the npm package settings (repository `exia1771/CodeParty`, workflow `npm-publish.yml`, keep `npm stage publish` access without enabling direct `npm publish`). The separate GitHub Actions workflow defaults to building and uploading a verified tarball on manual dispatch. Selecting the `stage` option on main or pushing a `receiver-v<version>` tag matching `package.json` submits the verified package to npm Staged Packages without publishing it to the public registry.

The maintainer reviews the package name, version, and checksum in Staged Packages on npmjs.com, clicks Approve, and completes 2FA to release it. Approved prereleases use `next`, stable versions use `latest`; Hub `v<version>` tags do not trigger Receiver staging.
