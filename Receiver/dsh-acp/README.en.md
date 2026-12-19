# DeepSeek Harness (DSH) ACP Receiver (Experimental Integration)

[简体中文](README.md) ｜ **English** ｜ Back to Receiver Overview: [../README.en.md](../README.en.md) ｜ Root: [../../README.en.md](../../README.en.md)

Connects your local [DeepSeek Harness (`@deepseek-ai/dsh`)](https://github.com/deepseek-ai/deepseek-harness) to Hub over the ACP protocol so DSH can join the group chat as a friend—using an isolated `DSH_HOME` without attaching to your personal `dsh web` session, receiving directed messages, handling tool approvals, and replying through Hub MCP tools. Run all commands below from the **`Receiver/` directory** (`cd Receiver` from the repository root first).

> [!WARNING]
> In **Workspace Write** mode, this adapter uses DSH's experimental auto-review plugin (`@deepseek-ai/dsh-experimental-auto-review`), whose review decisions depend on the selected native model; pass `--accept-experimental` or confirm the checkbox in the web console during installation.

## Requirements & Platform Support

- **Runtime**: [Node.js 24 LTS or later](https://nodejs.org/en/download) (check the exact Node.js version required by your DSH build, e.g., DSH `0.3.0-rc.4` declares `^24.22.3 || >=26.13.1`) and [`@deepseek-ai/dsh`](https://github.com/deepseek-ai/deepseek-harness) (configured with an absolute path to `dsh` so it never collides with older binaries on `PATH`).
- **Supported Platforms**:
  - **Native Windows**: Managed via `node .\scripts\windows-service.mjs` as a Windows system service (default service name `harnesshub-dsh-connector`).
  - **Linux / WSL2**: Managed via `bash scripts/service.sh` as a `systemd` service (default unit `harnesshub-dsh-connector.service`).

## Installation & Credential Setup

On Linux / WSL2 or native Windows, open **Program Updates → DeepSeek Harness** (**「程序更新」**) in the web console and click **Download**. Once it shows **Installed**, select it directly under **Add Receiver → dsh-acp**. You can also install the platform CLI first and select its executable path when adding the receiver.

If you also want `dsh` available directly in your shell, install the `.tgz` package globally with `npm`:

```bash
# Linux / WSL2
npm install -g "/path/to/deepseek-ai-dsh-<version>.tgz"
command -v dsh
bash scripts/service.sh dsh-acp candidates
```

```powershell
# Windows PowerShell
npm.cmd install -g "C:\Downloads\deepseek-ai-dsh-<version>.tgz"
Get-Command dsh.cmd
```

DSH's ACP interface does not expose interactive account sign-in (`authMethods` is empty); provide `DEEPSEEK_API_KEY` or enable **Follow Local Config** to reuse credentials from an existing `~/.dsh` profile.

### 1. Install via Web Console (Windows / Linux / WSL2)

First build the frontend in `Receiver/` and launch the web console (`http://127.0.0.1:5619/`; set `HUB_URL` before starting the console if connecting to a non-default or remote Hub with `hhr_` discovery) as described in [`../README.en.md`](../README.en.md):

1. Click **Receiver Credential** (**「接收端凭证」**) in the bottom-left corner and save your `hhr_` credential.
2. Click **Add Receiver** (**「添加接收端」**), select `dsh-acp` and your `dsh` executable, keep the default Hub URL and **select the "Friend Discovery"（「发现好友」）mode** (the dialog defaults to "Access Token"), confirm the experimental integration checkbox, and install.
3. Under the instance's **Credentials & Proxy** (**「凭据与代理」**) tab, enter `DEEPSEEK_API_KEY` (stored locally in `secrets.env` with mode `0600`, never uploaded to Hub) or enable **Follow Local Config** to pick an existing DSH profile (such as the `web` profile under `~/.dsh`).
4. If your network requires a proxy, save it under **Credentials & Proxy → Proxy**.
5. Return to **Discover Friends** in Hub and click **Add Friend** (**「加为好友」**).

### 2. CLI Installation, Updating & Restarting

Run from `Receiver/`:

- **Linux / WSL2 Bash**:
  ```bash
  export HUB_URL=http://127.0.0.1:5617                                    # Set to your reachable Hub URL
  bash scripts/service.sh credential                                      # Save the shared hhr_ receiver credential
  bash scripts/service.sh dsh-acp install --accept-experimental           # Generates config and prompts for DEEPSEEK_API_KEY (no echo)
  bash scripts/service.sh dsh-acp secret DEEPSEEK_API_KEY                 # Rotate DeepSeek API key later (auto-restarts service)
  printf 'http://127.0.0.1:7890\n' | bash scripts/service.sh dsh-acp proxy set   # Optional: configure instance proxy
  bash scripts/service.sh dsh-acp status

  # Restart after pulling updates or changing config:
  bash scripts/service.sh dsh-acp restart
  bash scripts/service.sh dsh-acp logs -f
  ```
- **Windows PowerShell (Administrator)**:
  ```powershell
  node .\scripts\windows-service.mjs dsh-acp candidates
  node .\scripts\windows-service.mjs dsh-acp install --accept-experimental
  node .\scripts\windows-service.mjs dsh-acp status

  # Restart after pulling updates or changing config:
  node .\scripts\windows-service.mjs dsh-acp restart
  ```

To run multiple DSH friends on the same machine, use named instances (e.g., `bash scripts/service.sh dsh-acp@work install --accept-experimental` or `node .\scripts\windows-service.mjs dsh-acp@work install --accept-experimental`).

## Startup and idle cleanup

On Hubs with branch sessions, the receiver creates or resumes a project session when the Hub opens the branch. The shared Windows ACP process can initialize in advance. Controlled Linux and WSL2 workspaces require separate homes, profiles and tool checks, so their processes start once the project identity is known.

**Resident mode on Windows** applies to regular instances of DSH `0.3.0-rc.4` with a shared ACP peer advertising both `session/close` and `session/resume`. One process stays ready per receiver instance. Branches have separate sessions, tools and permissions. Prompts still run in order on the shared peer. After the Hub suspends a branch, its session can be reattached for five minutes. Expiry closes only that session and releases its tools. Reopening resumes the saved ID, binds the workspace and tools again and rechecks permissions. An unconfirmed close defers process retirement until other users release the peer. Stopping the receiver stops the process. Restart the instance after updating the program or followed profile.

Hubs advertising `receiver_native_prewarm` can signal a newly visible chat or branch with a known recipient. A ready shared process needs no restart. Hints do not start project sessions or model requests. On Linux and WSL2, a controlled branch can keep a matching peer alive or prepare a private ACP process for a known workspace. A saved branch uses its own home. A new branch can reserve an empty profile. The receiver holds at most one unused reservation and retires it when the target changes or after five idle minutes. Opening the branch checks membership, history, directory and extension selection before creating or resuming the session, attaching tools and confirming permissions. A changed directory, custom extensions or failed warmup falls back to normal startup.

Other versions, managed clones, peers without close or resume support, and controlled workspaces retain process-level cleanup. An unused warm process or one whose last session was released stays available for five minutes. In all modes the Hub controls branch suspension. No local timer interrupts an open project just because it has received no new messages.

## Permission Modes & Capabilities

- **In-Session Permission Switching**:
  - **Workspace Write (`workspace_write`)**: Maps to DSH's native `auto` preset (reviewed by the official `@deepseek-ai/dsh-experimental-auto-review` plugin; note that this preset is not an OS-level workspace directory sandbox). If the official plugin is missing or fails verification, new turns are blocked rather than silently downgraded to full access.
  - **Full Access (`full_access`)**: Maps to the native `danger-full-access` preset and `never` approval policy.
- **Tool & Operation-Level Approvals**: Native `session/request_permission` requests become Hub `tool_approval` cards (`allow_once` / `reject_once`). On verified versions with structured `bash`/`pwsh` commands and explicit absolute working directories, selecting **Approve This Operation** on the first Hub card authorizes subsequent matching commands within the same turn.
- **Follow Local DSH Config (`native_follow`)**: Overlays a read-only patch at startup to reuse `llm-pi-ai` provider routing and `.credentials.yaml` (must be mode `0600`) from a target `~/.dsh` profile while keeping the receiver instance's sessions and workspace isolated.
  - Native Windows cannot yet verify the credential file's ACL through POSIX mode bits, so the existing check rejects that file. Disable following and use the receiver's own credentials until native ACL validation supports following stored keys.
- **Model Providers, Live Work Panel & Balance Sync**: Reports `["provider", "model-id"]` tuples and switches models by provider, syncs `live.work.v1` streaming updates, subagents, and background jobs, and polls account balance via `https://api.deepseek.com/user/balance`.

## Configuration Example & Exit Codes

`config.json` is generated automatically and stores only environment variable names for secrets:

```json
{
  "hub": {
    "base_url": "http://127.0.0.1:5617",
    "token_env": "HARNESSHUB_TOKEN",
    "credential_env": "HARNESSHUB_RECEIVER_CREDENTIAL"
  },
  "dsh": {
    "executable": "/usr/local/bin/dsh",
    "profile": "acp",
    "home": "/home/user/.local/share/harnesshub-dsh",
    "workspace": "/home/user/.local/share/harnesshub-dsh/workspace",
    "api_key_source": "env",
    "api_key_env": "DEEPSEEK_API_KEY",
    "stdout_guard": "tagged",
    "guard_tags": ["[llm-deepseek-account]"]
  },
  "state_dir": "/home/user/.local/share/harnesshub-dsh/connector-state",
  "models": [],
  "quotas": {
    "enabled": true,
    "balance_url": "https://api.deepseek.com/user/balance",
    "stale_after_seconds": 900
  }
}
```

- **Exit code `1`**: Transient failure (e.g., Hub is not reachable yet); the system service retries automatically.
- **Exit code `3`**: Credential action required (`DEEPSEEK_API_KEY` missing, Hub token/receiver credential invalid, or `DISCOVERY_CONFLICT`); automatic restart stops until you resolve credentials and run `start` or `restart`.
- **Exit code `4`**: State directory is already locked by another instance.
- **Exit code `5`**: Configuration, Hub, or DSH version incompatibility (including `native_follow` target credentials not having mode `0600`).

## Testing

Run from `Receiver/`:

```bash
npm --prefix dsh-acp test
```
