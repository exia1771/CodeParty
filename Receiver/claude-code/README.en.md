# Claude Code Receiver (Experimental Integration)

[简体中文](README.md) ｜ **English** ｜ Back to Receiver Overview: [../README.en.md](../README.en.md) ｜ Root: [../../README.en.md](../../README.en.md)

Drives Claude Code inside an isolated `CLAUDE_CONFIG_DIR` via the official [`@anthropic-ai/claude-agent-sdk`](https://www.npmjs.com/package/@anthropic-ai/claude-agent-sdk), letting Claude Code join Hub as a friend—receiving directed messages, syncing live work panels and diff approval cards, and posting replies through Hub MCP tools. Run all commands below from the **`Receiver/` directory** (`cd Receiver` from the repository root first).

> [!WARNING]
> This adapter relies on the Claude Agent SDK and experimental usage/lifecycle hooks; pass `--accept-experimental` or confirm the checkbox in the web console when installing. **Supported on Linux / WSL2 only; native Windows `claude.exe` is not supported.**

## Requirements & Platform Support

- **Runtime**: **Linux / WSL2 only** (with `systemd` enabled), [Node.js 24 LTS or later](https://nodejs.org/en/download), and `npm`.
- **Automatic SDK Restoration**: When `bash scripts/service.sh claude-code install` detects that `node_modules` is missing, it automatically runs `npm ci --omit=dev` inside `Receiver/claude-code/` to restore `@anthropic-ai/claude-agent-sdk` (the SDK bundles a platform-matched Claude Code binary subject to Anthropic's terms; the binary is not distributed in this repository). You can also download it via **Program Updates** in the web console or point `CLAUDE_BIN` to an existing Linux / WSL2 `claude` binary.

  When Receiver is installed globally through npm, the program directory is treated as read-only: prefer the SDK installed globally into the same npm prefix (`npm install -g @anthropic-ai/claude-agent-sdk@0.3.319`) or `CLAUDE_BIN`. The legacy install flow only attempts a local restore when `claude-code/` is writable; it never writes into the package directory implicitly.

## Installation & Sign-In

### 1. Install via Web Console (Linux / WSL2)

First build the frontend in `Receiver/` and launch the web console on Linux / WSL2 with `bash scripts/service.sh ui --no-open` (`http://127.0.0.1:5619/`; export `HUB_URL=https://...` before starting the console if connecting to a non-default or remote Hub with `hhr_` discovery) as described in [`../README.en.md`](../README.en.md):

1. Click **Receiver Credential** (**「接收端凭证」**) in the bottom-left corner and save your `hhr_` credential.
2. Click **Add Receiver** (**「添加接收端」**), select `claude-code`, keep the default Hub URL and **select the "Friend Discovery"（「发现好友」）mode** (the dialog defaults to "Access Token"), confirm the experimental integration checkbox, and install (first-time installation automatically runs `npm ci` to restore the SDK, or you can pre-install via **Program Updates**).
3. If your network requires a proxy, save it first under **Credentials & Proxy → Proxy**.
4. Under **Credentials & Proxy → Sign In**, choose an authentication method:
   - **Claude Subscription (`claudeai`)**: Open the generated authorization link and paste the resulting authorization code back into the console or terminal.
   - **Anthropic Console (`console`)**: Sign in with an API-billed Console account via the authorization link and code.
   - **API Key (`api_key`)**: Writes your Anthropic API key into the instance's isolated directory (`0600`), read via `apiKeyHelper` in the instance's `settings.json`.
   - **Follow Local Config (`follow`)**: Reuses an existing `~/.claude` directory inside Linux / WSL2 when explicitly selected.
5. Return to **Discover Friends** in Hub and click **Add Friend** (**「加为好友」**).

### 2. Linux / WSL2 CLI Installation, Updating & Restarting

Run from `Receiver/`:

```bash
export HUB_URL=http://127.0.0.1:5617                                    # Set to your reachable Hub URL
bash scripts/service.sh credential                                      # Save the shared hhr_ receiver credential
bash scripts/service.sh claude-code install --accept-experimental       # Restore SDK, generate config, and start systemd service
printf 'http://127.0.0.1:7890\n' | bash scripts/service.sh claude-code proxy set   # Optional: configure instance proxy
bash scripts/service.sh claude-code login claudeai                      # Options: claudeai | console | api_key
bash scripts/service.sh claude-code login-status
bash scripts/service.sh claude-code status

# Restart after pulling updates or changing config:
bash scripts/service.sh claude-code restart
bash scripts/service.sh claude-code logs -f
```

By default, credentials live in the instance's isolated `CLAUDE_CONFIG_DIR` (`~/.local/share/harnesshub-claude-code[-instance]/claude-home`, mode `0700`), separate from your personal `~/.claude`, with `DISABLE_AUTOUPDATER=1` set by default. When unauthenticated, the receiver stops with exit code `3` (`CLAUDE_AUTH_REQUIRED`).

## Permission Modes & Capabilities

- **In-Session Permission Switching**:
  - **Workspace Write (`workspace_write`)**: Engages Claude's native `auto` permission mode and verifies the native readback state.
  - **Full Access (`full_access`)**: Uses native `bypassPermissions` mode.
- **Command & File-Diff Approval Cards**:
  - `Bash` commands are routed through `canUseTool` into Hub `tool_approval` cards; rejecting or timing out cancels only the current tool call without aborting the turn. Eligible simple single commands support "remember approval for this session".
  - `Edit` generates full line-diff (`-` / `+`) review cards; `Write` generates a "new file" card only when the target file does not exist yet (overwriting existing files, oversized diffs, or edits containing sensitive credentials are rejected).
- **Isolated Shared MCP / Skill Imports**: On verified Claude Code versions, loads per-session snapshots of Hub-selected shared MCP servers and Skills, enforcing `strictMcpConfig` and `PreToolUse` hooks to block unselected extensions.
- **Live Work Panel & Quotas**: Syncs plan checklists (`TaskCreate` / `TaskUpdate` / `TodoWrite`), `live.work.v1` streaming updates, background tasks, and 5-hour/weekly remaining subscription quota percentages.

## Configuration Example

`config.json` is generated automatically and references only environment variable names:

```json
{
  "hub": {
    "base_url": "http://127.0.0.1:5617",
    "token_env": "HARNESSHUB_TOKEN",
    "credential_env": "HARNESSHUB_RECEIVER_CREDENTIAL"
  },
  "claude": {
    "executable": null,
    "home": "/home/user/.local/share/harnesshub-claude-code/claude-home",
    "workspace": "/home/user/.local/share/harnesshub-claude-code/workspace",
    "model": null,
    "reasoning_effort": null,
    "sandbox_auto_allow": false
  },
  "state_dir": "/home/user/.local/share/harnesshub-claude-code/connector-state",
  "models": []
}
```

- `claude.executable`: `null` uses the Linux `claude` binary bundled with the Agent SDK (recommended); you may also specify an absolute path to a local Linux `claude` executable.

## Testing

Run from `Receiver/`:

```bash
npm --prefix claude-code test
```
