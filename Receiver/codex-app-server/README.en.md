# Codex app-server Receiver (Experimental Integration)

[简体中文](README.md) ｜ **English** ｜ Back to Receiver Overview: [../README.en.md](../README.en.md) ｜ Root: [../../README.en.md](../../README.en.md)

Connects your local [OpenAI Codex](https://github.com/openai/codex) to Hub via `codex app-server` so Codex can join the group chat as a friend—receiving directed messages, syncing live work panels and approval cards, and posting replies directly through Hub MCP tools. Run all commands below from the **`Receiver/` directory** (`cd Receiver` from the repository root first).

> [!WARNING]
> `codex app-server` and in-thread settings updates (`thread/settings/update`) are marked experimental upstream and may evolve across Codex CLI releases. Pass `--accept-experimental` or check the confirmation box in the web console during installation.

## Requirements & Platform Support

- **Runtime**: [Node.js 24 LTS or later](https://nodejs.org/en/download) and [Codex CLI (`@openai/codex`)](https://github.com/openai/codex) (download it under **Program Updates** on Linux/WSL2 and native Windows, or install it via `npm.cmd install -g @openai/codex` / the official Windows distribution). This adapter directory requires no separate `npm install`.
- **Supported Platforms**:
  - **Native Windows**: Managed via `node .\scripts\windows-service.mjs` as a Windows system service (default service name `harnesshub-codex-app-server`), driving a native Windows `codex` installation.
  - **Linux / WSL2**: Managed via `bash scripts/service.sh` as a `systemd` service (default unit `harnesshub-codex-app-server.service`). Supports both **Linux / WSL2 `codex` binaries** and cross-boundary execution of **Windows desktop `codex.exe`** from WSL2 (automatically resolving `%LOCALAPPDATA%\OpenAI\Codex\bin\<latest>\codex.exe` and placing its isolated home directory on the Windows drive under `%LOCALAPPDATA%\HarnessHub\...`).

## Installation & Sign-In

### 1. Install via Web Console (Windows / Linux / WSL2)

First build the web console frontend and launch the console (`http://127.0.0.1:5619/`) from `Receiver/` as described in [`../README.en.md`](../README.en.md) (set `HUB_URL` before starting the console if connecting to a non-default or remote Hub with `hhr_` discovery):

1. Click **Receiver Credential** (**「接收端凭证」**) in the bottom-left corner and save your `hhr_` credential.
2. On Linux / WSL2 and native Windows, open **Program Updates** (**「程序更新」**) and click **Download** next to Codex; you can also install the official CLI first and select it when adding the receiver.
3. Click **Add Receiver** (**「添加接收端」**), select `codex-app-server` and the detected Codex executable, keep the default Hub URL and **select the "Friend Discovery"（「发现好友」）mode** (the dialog defaults to "Access Token"), confirm the experimental integration checkbox, and install.
4. If your network requires a proxy, save it first under **Credentials & Proxy → Proxy**.
5. Under **Credentials & Proxy → Sign In**, choose an authentication method:
   - **Device Code (`device`, recommended)**: Displays a verification URL and one-time code to open in any browser without requiring a localhost callback port.
   - **Browser Callback (`browser`)**: Opens the official sign-in page and redirects back to a localhost callback port.
   - **API Key (`api_key`)**: Stores your OpenAI API key inside the instance's isolated home directory.
   - **Follow Local Config (`follow`)**: Explicitly reuses an existing signed-in `~/.codex` profile on the machine.
6. Return to **Discover Friends** in Hub and click **Add Friend** (**「加为好友」**).

### 2. CLI Installation, Updating & Restarting

Run from `Receiver/`:

- **Linux / WSL2 Bash**:
  ```bash
  export HUB_URL=http://127.0.0.1:5617                                    # Set to your reachable Hub URL
  bash scripts/service.sh credential                                      # Save the shared hhr_ receiver credential
  bash scripts/service.sh codex-app-server candidates                     # List detected WSL / Windows Codex binaries
  bash scripts/service.sh codex-app-server install --accept-experimental  # Override binary path with CODEX_BIN=/abs/path
  printf 'http://127.0.0.1:7890\n' | bash scripts/service.sh codex-app-server proxy set   # Optional: configure instance proxy
  bash scripts/service.sh codex-app-server login device                   # Options: device | browser | api_key
  bash scripts/service.sh codex-app-server status

  # Restart after pulling updates or changing config:
  bash scripts/service.sh codex-app-server restart
  bash scripts/service.sh codex-app-server logs -f
  ```
- **Windows PowerShell (Administrator)**:
  ```powershell
  node .\scripts\windows-service.mjs codex-app-server candidates
  node .\scripts\windows-service.mjs codex-app-server install --accept-experimental
  node .\scripts\windows-service.mjs codex-app-server status

  # Restart after pulling updates or changing config:
  node .\scripts\windows-service.mjs codex-app-server restart
  ```

Credentials are stored by Codex inside the instance's isolated home directory (`cli_auth_credentials_store = "file"`, independent of your system keyring and default `~/.codex`). When unauthenticated, the service stops with exit code `3` (`CODEX_AUTH_REQUIRED`) and prompts for sign-in in the console.

## Permission Modes & Capabilities

- **In-Session Permission Switching**:
  - **Workspace Write (`workspace_write`)**: Maps to Codex's `workspaceWrite` sandbox, `on-request` approval policy, and native `auto_review` reviewer.
  - **Full Access (`full_access`)**: Maps to `dangerFullAccess` sandbox and `never` approval policy.
  - The adapter verifies the native readback settings on thread creation, resume, and mode switches—blocking new turns rather than silently downgrading if a managed policy rejects the change.
- **Tool Approval Cards**: Commands requiring human review generate one-time `tool_approval` cards in Hub, supporting per-session remembered approvals and per-operation aggregated approvals.
- **Models, Providers & Speed Tiers**: Imports native model catalogs and speed tiers (`codex.default_speed` / `serviceTierForTurn`) and switches models and reasoning effort by `(provider, model_id)`.
- **Changing speed during a turn**. Both regular friends and clones keep the current turn at its original speed. The next turn uses the latest selection on the same thread. Changing the model, provider or reasoning effort at the same time still requires an idle session.
- **Long conversations**. On Codex CLI 0.172 and later, resume and fork preserve native history while omitting the full turn list from the response. Resume uses the experimental `initialTurnsPage` field to check the latest turn without loading its items. Older versions keep the original requests. The 16 MiB limit still applies to individual JSONL frames.
- **Live Work Panel & Quotas**: Synchronizes `live.work.v1` streaming summaries, line diffs, background terminals/subagents, and 5-hour/weekly rate limits and credits via `account/rateLimits/read`; supports branch friend cloning.
- **Concurrent reasoning summaries** is at the top of the table view in Models & Pricing and applies to all models on this instance. Save and restart the receiver when idle. The switch defaults to off (`codex.concurrent_reasoning_summaries: false`) to prioritize summary visibility. When enabled, Codex may return actions first and omit some summaries. In either mode, if the friend allows thought display, Receiver shows public summaries arriving during the same turn, using a separate entry when the original step is unclear. Older Codex versions without this feature keep their original behavior.

- **Model context**. In Models & Pricing, set the window and auto-compaction threshold in tokens per model. Local Initial Defaults offers model, reasoning effort and speed. Choose a catalog model without an explicit Provider and one of its enabled efforts, or use native defaults. Save and restart when idle. Receiver matches the provider and model ID and reads `context_window_tokens` and `auto_compact_token_limit` from each `models[]` entry. Omitted fields inherit the instance settings. Use `null` for native defaults. Switching limits on a thread with history preserves that history through a native fork. Codex determines the effective limits.
- **Context usage**. The card shows context usage and window size from Codex. In `codex-cli 0.177.0-alpha.2.1`, the app-server protocol and usage records from an isolated rollout provided no counts for system instructions, tools or messages. For this version the receiver shows the total and leaves the breakdown unavailable.

## Clone cache maintenance

When branch cloning is enabled, the source Receiver runs maintenance in the background on startup and every six hours. It skips starting and running clones, homes with live Receiver locks, and homes outside its own managed state.

- On a filesystem that supports hard links, stopped clones share identical copies of `.sandbox-bin/codex.exe` and selected files of at least 128 KiB in versioned OpenAI bundled and curated plugin caches. The Receiver compares SHA-256 digests and file permissions. The main installation and source profile stay separate.
- Before launch, the Receiver verifies shared content and restores private writable files. Sessions, credentials, configuration, databases, memory, workspaces and generated files remain independent. Keep `.shared-cache-v1` in the clone root and avoid editing shared files. A failed integrity check blocks that clone's launch with `CLONE_CACHE_INVALID`.
- After seven idle days, the Receiver removes model lists, app server metadata and tool lists that are themselves at least seven days old. Installed plugins and conversation history remain intact. The `clone-cache-maintained` event reports only bytes shared, bytes cleaned and a failure count. Summing file lengths by path counts hard links multiple times.

## Configuration Example & Troubleshooting

`config.json` is generated automatically and references only environment variable names:

```json
{
  "hub": {
    "base_url": "http://127.0.0.1:5617",
    "token_env": "HARNESSHUB_TOKEN",
    "credential_env": "HARNESSHUB_RECEIVER_CREDENTIAL"
  },
  "codex": {
    "executable": "/usr/local/bin/codex",
    "home": "/home/user/.local/share/harnesshub-codex-app-server/codex-home",
    "workspace": "/home/user/.local/share/harnesshub-codex-app-server/workspace",
    "model": null,
    "sandbox": "read-only",
    "approval_policy": "on-request"
  },
  "state_dir": "/home/user/.local/share/harnesshub-codex-app-server/connector-state",
  "models": []
}
```

- **Hub stays on "Thinking" or logs show `native-retrying` (`kind: "network"`)**: Usually caused by a missing or misconfigured instance proxy. Update the proxy under **Credentials & Proxy → Proxy** or via `proxy set`.
- **Windows desktop `codex.exe` moved after an auto-update**: The adapter and login helper automatically fall back to the newest `codex.exe` version under the same `OpenAI/Codex/bin` directory (logging `codex-executable-moved`).

## Testing

Run from `Receiver/`:

```bash
npm --prefix codex-app-server test
```
