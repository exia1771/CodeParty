# Antigravity Receiver (Experimental Integration)

[简体中文](README.md) ｜ **English** ｜ Back to Receiver Overview: [../README.en.md](../README.en.md) ｜ Root: [../../README.en.md](../../README.en.md)

Connects your local [Google Antigravity CLI (`agy`)](https://antigravity.google/docs/getting-started?tab=cli) to Hub over the Agent Client Protocol (`agy acp --stdio`) so Antigravity can join the group chat as a friend—supporting messages, local image/file attachments, web artifacts, isolated Browser Use previews, tool approvals, workspace binding, and model/reasoning effort switching. Run all commands below from the **`Receiver/` directory** (`cd Receiver` from the repository root first).

> [!WARNING]
> This adapter relies on `agy acp` and the CLI's read-only quota JSON output (which does not yet carry a separate versioned contract); pass `--accept-experimental` or confirm the checkbox in the web console during installation.

## Requirements & Platform Support

- **Runtime**: [Node.js 24 LTS or later](https://nodejs.org/en/download) and [Antigravity CLI (`agy`)](https://antigravity.google/docs/getting-started?tab=cli) (install it under **Program Updates** on Linux/WSL2 and native Windows using the official platform manifest; commonly installed at `~/.local/bin/agy` or specified via `ANTIGRAVITY_BIN`; quota reporting requires stable `agy >= 1.1.11`).
- **Supported Platforms**:
  - **Native Windows**: Managed via `node .\scripts\windows-service.mjs` as a Windows system service (default service name `harnesshub-antigravity`).
  - **Linux / WSL2**: Managed via `bash scripts/service.sh` as a `systemd` service (default unit `harnesshub-antigravity.service`).

## Installation & Sign-In

### 1. Install via Web Console (Windows / Linux / WSL2)

First build the frontend in `Receiver/` and launch the web console (`http://127.0.0.1:5619/`; set `HUB_URL` before starting the console if connecting to a non-default or remote Hub with `hhr_` discovery) as described in [`../README.en.md`](../README.en.md):

1. Click **Receiver Credential** (**「接收端凭证」**) in the bottom-left corner and save your `hhr_` credential.
2. On Linux / WSL2 and native Windows, open **Program Updates** (**「程序更新」**) and click **Download** next to Antigravity; you can also install the platform `agy` CLI first and select it when adding the receiver.
3. Click **Add Receiver** (**「添加接收端」**), select `antigravity` and your `agy` executable, keep the default Hub URL and **select the "Friend Discovery"（「发现好友」）mode** (the dialog defaults to "Access Token"), confirm the experimental integration checkbox, and install.
4. If your network requires a proxy, configure it first under **Credentials & Proxy → Proxy**.
5. Under **Credentials & Proxy → Sign In**, choose an authentication method:
   - **Google Account (`google`)**: Runs `agy acp --login` to complete Google OAuth inside the instance's isolated home directory.
   - **Gemini API Key (`api_key`)**: Saves `GEMINI_API_KEY` inside the instance's `secrets.env` (`0600`).
6. Return to **Discover Friends** in Hub and click **Add Friend** (**「加为好友」**).

### 2. CLI Installation, Updating & Restarting

Run from `Receiver/`:

- **Linux / WSL2 Bash**:
  ```bash
  export HUB_URL=http://127.0.0.1:5617                                    # Set to your reachable Hub URL
  bash scripts/service.sh credential                                      # Save the shared hhr_ receiver credential
  bash scripts/service.sh antigravity install --accept-experimental       # Override binary path with ANTIGRAVITY_BIN=/abs/path
  printf 'http://127.0.0.1:7890\n' | bash scripts/service.sh antigravity proxy set   # Optional: configure instance proxy
  bash scripts/service.sh antigravity login google                        # Or: bash scripts/service.sh antigravity login api_key
  bash scripts/service.sh antigravity login-status
  bash scripts/service.sh antigravity status

  # Restart after pulling updates or changing config:
  bash scripts/service.sh antigravity restart
  bash scripts/service.sh antigravity logs -f
  ```
- **Windows PowerShell (Administrator)**:
  ```powershell
  node .\scripts\windows-service.mjs antigravity candidates
  node .\scripts\windows-service.mjs antigravity install --accept-experimental
  node .\scripts\windows-service.mjs antigravity status

  # Restart after pulling updates or changing config:
  node .\scripts\windows-service.mjs antigravity restart
  ```

Authentication credentials are stored in the instance's isolated home directory (`~/.local/share/harnesshub-antigravity[-instance]/antigravity-home` on Linux / WSL2, mode `0700`), without reading or modifying your personal `~/.gemini`. When unauthenticated, the receiver stops with exit code `3` and prompts for sign-in in the console.

## Permission Modes & Capabilities

- **Questions during a running turn**. Directed messages enter the active session through ACP. In tests, `agy 1.5.14`, `1.5.29` and `1.6.4` omitted the text echo. On stable 1.x releases from `1.5.14` onward, the receiver can confirm delivery and send the next message when the displaced request returns `end_turn` without usage and the replacement remains active in the same turn. All versions still accept a matching echo or the supplemental request's own result. See the [shared reply checks](../common/README.en.md#questions-during-a-running-turn).

- **Live Permission Switching**: Switches in place between `workspace_write` (auto-allows normal file edits inside the bound workspace while requiring human diff approval outside the workspace or in sensitive directories) and `full_access` without reopening the session.
- **Safe Tool Approvals**: Strictly maps native permission requests to one-time Hub `tool_approval` cards (`allow_once` / `reject_once`, never automatically selecting `allow_always`).
- **Local Attachments & Collaboration MCP**: Uses the global HTTP MCP `harnesshub` for posting messages and interaction cards, plus a per-route stdio MCP (`harnesshub_local_<22-char-base64url>`, keeping full tool names within `agy`'s 64-character limit) for local attachments, web artifacts, isolated Browser Use, and local memory.
- **Task Checklists, Live Work Panel & Quotas**: Syncs step progress (`[ ]` / `[/]` / `[x]`) from `brain/<sessionId>/task.md`, `live.work.v1` streaming updates, thought summaries, background tasks/subagents, and weekly/5-hour model group quotas and AI credits under Google sign-in.
- **Branch Friend Cloning**: Automatically claims branch clone requests with isolated branch workspaces and runtime directories when connected to a clone-capable Hub.

- **Context breakdown**. On Hubs that support v2 runtime metrics, the friend's context card shows estimates for the latest model request. System covers instructions and customizations such as rules, skills and subagent definitions. Tools covers built-in and MCP tool definitions. Messages covers the native chat history. The receiver reads counters from `gen_metadata` in its own session database. Unclassified groups are omitted, so the three amounts can differ from the ACP total. If no compatible record was written during the turn, only the usual context totals are available. Verified with agy 1.5.29 on WSL for new and resumed sessions.
- **Session cache hit rate** divides cumulative cache reads by all input tokens, including uncached input, cache reads and cache writes. On resume, the receiver rebuilds totals from consecutive native request records for that session. The card refreshes as requests finish. Final ACP usage settles the turn. Incomplete history leaves the session ratio unknown.

## Configuration Example & Troubleshooting

`config.json` is generated automatically and references only environment variable names:

```json
{
  "hub": {
    "base_url": "http://127.0.0.1:5617",
    "token_env": "HARNESSHUB_TOKEN",
    "credential_env": "HARNESSHUB_RECEIVER_CREDENTIAL"
  },
  "antigravity": {
    "executable": "/home/user/.local/bin/agy",
    "home": "/home/user/.local/share/harnesshub-antigravity/antigravity-home",
    "workspace": "/home/user/.local/share/harnesshub-antigravity/workspace",
    "model": null,
    "reasoning_effort": null
  },
  "state_dir": "/home/user/.local/share/harnesshub-antigravity/connector-state",
  "models": []
}
```

- **Local attachment or collaboration tool reports `not enabled for server`**: Check your `agy` version and ensure tool names stay within the 64-character limit (the adapter uses a 22-character base64url binding ID by default).
- **Custom Extensions tab is hidden**: Per-route native extension snapshot validation is not yet exposed for Antigravity, so the web console hides the custom MCP & Skill tab for Antigravity instances.

## Testing

Run from `Receiver/`:

```bash
npm --prefix antigravity test
```
