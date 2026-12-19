# MiniMax Code Receiver (Experimental Integration)

[简体中文](README.md) ｜ **English** ｜ Back to Receiver Overview: [../README.en.md](../README.en.md) ｜ Root: [../../README.en.md](../../README.en.md)

Connect a local [MiniMax Code](https://github.com/MiniMax-AI/minimax-code) installation to Hub as a friend through the Agent Client Protocol (`mcode acp`). The receiver owns sessions, workspaces, MCP, permission approvals, and usage reporting; model calls still run through the local `mcode` with the user's own MiniMax account or API key.

> [!WARNING]
> This receiver uses an experimental ACP interface. Install with `--accept-experimental` or confirm the experimental notice in the web console. Windows checks with `mcode` 0.8.2 and 0.8.8 and a local mock model covered workspace writes, permission changes and session resume. Live accounts and desktop approval cards remain unverified.

## Requirements & Platform Support

- **Runtime**: [Node.js 24 LTS or later](https://nodejs.org/en/download); install `mcode` with the official installer or npm. Upstream `@minimax-ai/code` supports Node.js `22.19+` (22.x), `24.2+` (24.x), 25, and 26; its installer prepares a compatible runtime when needed.
- **Measured version**: `@minimax-ai/code@0.8.2` (`mcode 0.8.2`). Other versions may change the ACP handshake, configuration, or permission behavior; treat them as experimental until verified.
- **Platforms**:
  - **Linux / WSL2**: ACP handshake, `session/new` / `close`, MCP configuration checks, model-catalog reads, and fake-peer tests are complete. A live-account turn is not verified.
  - **Native Windows** checks used the npm package’s JS entry point. The official launcher, installation, sign-in, cleanup and file permissions remain unverified.
- **Filesystem**: `minimax.home` (the instance `MINIMAX_DATA_DIR`) must be on a filesystem that supports hard links. Under WSL, use a directory on the Linux root filesystem, not `/mnt/c` or another location that may not support hard links. A startup probe reports `HOME_HARDLINK_UNSUPPORTED` on failure.

## Installation & Sign-In

### 1. Web Console

1. Save the **Receiver Credential** (`hhr_`) at the bottom-left of the Receiver console, or prepare an access token.
2. Open **Program Updates** and download/select `mcode`. The official installer layout (default `~/.minimax-code`, overridable with `MCODE_INSTALL_DIR`) and the global npm package `@minimax-ai/code` are supported. You may also skip the download and select a local `mcode` when adding the receiver.
3. Click **Add Receiver**, choose **MiniMax Code**, confirm the experimental notice, and install. On Linux / WSL2 the default service is `harnesshub-minimax-code`; named instances append `-<instance>`.
4. Configure a proxy if needed under **Credentials & Proxy**, then choose `cn`, `global`, or `api_key`.
5. After sign-in, add the instance as a friend under Hub's **Discover Friends**.

### 2. CLI

Use the npm supervisor by default after installing `@codeparty/receiver` (use `codeparty-receiver.cmd` in Windows PowerShell):

```bash
codeparty-receiver minimax-code install --accept-experimental
codeparty-receiver minimax-code login cn          # China account
codeparty-receiver minimax-code login global      # Global account
codeparty-receiver minimax-code login api_key     # read the key from stdin
codeparty-receiver minimax-code login-status
codeparty-receiver minimax-code status
```

`codeparty-receiver up` is the default foreground supervisor. The old `scripts/service.sh` / `windows-service.mjs` commands are only for maintaining legacy system-service installs, not for new installs:

```bash
# Legacy Linux / WSL2 service entry (maintenance only)
bash scripts/service.sh minimax-code install --accept-experimental
bash scripts/service.sh minimax-code login cn
bash scripts/service.sh minimax-code status

# Legacy Windows service entry (maintenance only; not verified on a real host)
node .\scripts\windows-service.mjs minimax-code install --accept-experimental
node .\scripts\windows-service.mjs minimax-code status
```

Set `MCODE_BIN=/absolute/path/mcode` to choose the program; otherwise PATH, the official installer, and common npm global locations are searched.

### 3. Sign-In Methods & State

- `cn`: runs `mcode login --region cn` inside the isolated home; `global` uses `--region global`. Both use the official browser authorization and have **not** been verified with a live account.
- `api_key`: reads the key from stdin, stores it in the instance's controlled environment (default `MINIMAX_API_KEY`), and writes only a `${MINIMAX_API_KEY}` reference into the isolated `config.yaml`. The plaintext key is not written to `config.yaml`, `config.json`, logs, or the page.
- `login-status` reads the isolated home: it recognizes China / Global OAuth state and whether an API key is present. Missing authorization stops the receiver with exit code `3`; exit code `3` means authorization is unconfirmed, and exit code `4` means authorization was confirmed but switching the active account configuration failed. The console reports both as failures.

Signing out clears the isolated home's OAuth state and the API-key reference in `config.yaml`; it does not touch the user's default `~/.minimax`.

## Isolation & Credentials

- Every instance gets its own `MINIMAX_DATA_DIR`, with `HOME`, `USERPROFILE`, `XDG_DATA_HOME`, `XDG_CONFIG_HOME`, `APPDATA`, and `LOCALAPPDATA` isolated alongside it. Inherited `MAVIS_DATA_DIR` and `MCODE_PROVIDER_API_KEY` are cleared, `HARNESSHUB_*` and Hub token/credential environment variables are scrubbed, only the configured `api_key_env` is forwarded, and `MCODE_DISABLE_TELEMETRY=1` / `DO_NOT_TRACK=1` are set.
- `minimax.home` may not equal the user home, point at `~/.minimax`, `~/.minimax-*`, `~/.mavis`, or `~/.mavis-*`, or overlap inherited `MINIMAX_DATA_DIR` / `MAVIS_DATA_DIR`. Both lexical paths and `realpath` are checked, so symlink escapes are rejected during configuration loading.
- API keys are injected through the instance environment only. ACP `authenticate` writes the plaintext key into the native `config.yaml`, so this receiver does not call it; it writes an environment reference instead.
- Windows file permissions cannot be judged by POSIX `0600` alone; private directory and log permissions on a real Windows host are unverified.

## Startup and idle cleanup

The receiver warms one ACP process at startup. A temporary session without project MCPs loads dependencies, reads the model catalog and verifies permissions. The project workspace and tools are bound when the Hub opens a branch. Each open session has a dedicated process because permission modes apply to the whole process.

On Hubs advertising `receiver_native_prewarm`, opening a chat or switching to a branch with a known recipient can warm an unopened target. A regular instance keeps at most one clean spare alongside active sessions. A real open can join an in-progress start. Only older Hubs with branch sessions trigger a refill after the last suspension.

Maintenance and managed clones skip speculative starts. A spare expires after five minutes. Returning to an unopened target refreshes this window. Heartbeats and repeated snapshots do not refresh or restart a spare. The Hub controls project sessions and the timer never interrupts an open session.

## Capabilities & Boundaries

| Capability | Status | Notes |
| --- | --- | --- |
| ACP handshake / `session/new` / `close` | Verified (fake peer) | `protocolVersion: 1`; a mismatch reports `PROTOCOL_MISMATCH` |
| `session/resume` second turn | Verified with a local mock model | A resumed session can continue writing to its workspace. Missing sessions fall back to a new session. |
| `session/cancel` | Unverified | Stop sends `session/cancel`; live interruption is unverified |
| Hub HTTP MCP + local stdio MCP | Verified (fake peer) | HTTP `headers` use `{name,value}[]`; stdio `env` is an array; `harnesshub_local_<22 chars>` maps to `mcp__<server>__<tool>` |
| Model catalog & thinking effort | Verified against the real CLI catalog | `native-cli.mjs models` reads `model` and `thinkingEffort`; `session/set_config_option` switches them |
| Context, cache hit rate and usage | Verified with 0.8.2 and 0.8.8 and a local mock model | On resume and during a turn, the receiver reads context and cumulative token counts for the current session from the instance’s `runtime-state.sqlite` in read-only mode. The cache hit rate becomes available once the first model call records usage. At turn end, the receiver uses ACP `session/prompt` usage when available and falls back to local counts. Costs use local `prices`. Actual billing is unverified. |
| Output speed | Verified with 0.8.8 local counters and a mock Hub | When Hub supports per-call speed, it displays tok/s for the most recent completed model call using that call’s output tokens and native decode duration. Calls without valid timing have no decode rate. At turn end the display switches to the average for the whole turn, including tools and waits. |
| Permission modes / approvals | Verified with 0.8.2 and 0.8.8 and a local mock model | Each open session owns one `mcode acp` process. Workspace write uses native `default` and full access uses `bypassPermissions`. The receiver sets and checks `permissionMode` via `session/set_config_option` without reopening the session. Older peers missing this option do not advertise support. Native policy determines which actions need approval and provides no OS sandbox. Apart from channel MCP calls, native requests still require user approval. MiniMax may remember file decisions by directory within the session. |
| Tasks / plan | Verified with a fake peer | Parses `todowrite` and ACP `plan` into the work panel |
| Local memory | Verified with 0.8.2 and a local mock model | A valid session binding with an enabled memory scope exposes five tools on `harnesshub_local` to save, list, search, read and delete notes. The first model request included all five even when `tool_search("memory")` returned zero hits. Call `mcp__harnesshub_local__memory_list` directly to check. |
| Background commands and subagents | Verified with 0.8.2 and a local mock model | The Hub Background Tasks panel shows background `bash` commands and `task` subagents for the current conversation and branch. It includes exit codes, results, helper operations and file targets. MiniMax can also query tasks with `task_query` and retrieve results with `task_output`. |
| Native extension catalog | Not supported | `extensionsSupported() = false`; no extension store or global catalog. Shared MCP bindings are not the native extension catalog |
| Standalone quota query | PAYG balance and subscription quota | API-key mode queries the regional wallet balance. Official account sign-in uses the instance's regional OAuth authorization to query the remaining 5-hour and weekly general-model quota. The subscription path has fixture coverage and still needs a live account check in Code Party. |
| `structured_question` | Not supported | Not declared |
| Directed input during a turn | Text verified | When the Hub enables `turn_steering` and the native CLI advertises `mcode/session/steer`, the receiver sends text into the active turn. Verified with 0.8.2 and 0.8.5 against a local mock model. Attachments use the existing read tools. Versions without the method use the normal queue |
| Images / multimodal | Unverified | The protocol advertises `image: true`; no live image turn has run |
| Following local `~/.minimax` | Not supported | The native user configuration is never read or reused; there is no `follow` entry |

### Background task status

When the Hub advertises background tasks, the Receiver tracks ACP tool receipts and reads the instance's `v2/sqlite/runtime-state.sqlite` in read-only mode. Commands appear once they enter the background. Subagent progress is visible while the parent waits. On success the Receiver reads a bounded result from the task's `summary.txt`. Native storage formats may change across versions. The panel shows an unconfirmed status when completion cannot be verified.

## Configuration

The installer generates the `minimax` section in `config.json`. Common fields:

| Field | Meaning |
| --- | --- |
| `executable` | `mcode` command name or absolute path; `MCODE_BIN` also works |
| `home` | Instance `MINIMAX_DATA_DIR`; must be an isolated directory that supports hard links |
| `workspace` | Instance workspace, defaults below the data directory |
| `region` | `cn`, `en` / `global`, or `null`; persisted by the management flow after sign-in and not overridden when omitted |
| `api_key_env` | Environment variable that holds the key; defaults to `MINIMAX_API_KEY` |
| `model` / `reasoning_effort` | Initial model and thinking effort; `null` lets the catalog/Hub choose |
| `context_window_tokens` | Set 1M, 400K or Native per row in Models & Pricing. In Local Initial Defaults, choose a catalog model and one of its enabled efforts, or use native defaults. Restart when idle. MiniMax Code 0.8.5 and later apply only advertised windows after selecting a model. Missing `models[].context_window_tokens` inherits the instance value (default `1000000`). Use `null` to leave the session setting unchanged. |
| `models` / `prices` | Optional model catalog and unit prices for Hub sync and cost estimates |
| `state_dir` | Connector state directory, defaults below the instance data directory |

`hub.token_env` and `hub.credential_env` store environment variable names only, never token or credential values.

## Tests & Unverified Items

From `Receiver/`:

```bash
npm --prefix minimax-code test
```

The final combined tree passes **32/32** adapter/program-management tests (A core 27 + B program-management 5), covering configuration isolation and real-path checks, environment-variable scrubbing, auth gating, `service.conf` metadata, native models, ACP handshake and noise, timeout tombstones, MCP header/environment formats, honest permission-failure reporting and stale-approval fencing, approval accept/decline, cancellation, and usage/thought projection.

Still unverified on a real host:

- Live MiniMax account LLM replies, token counts, and billing;
- Live-account `session/resume` second turn and `session/cancel` interruption.
- Permission-card accept/decline inside a real model turn;
- Multimodal image input;
- `cn` / `global` OAuth browser sign-in and a real `MINIMAX_API_KEY` turn;
- Windows installation, official launcher, sign-in, cleanup and file permissions.
- The final merged tree's real provider display, add/install, credentials, model import, and shared-MCP interaction (the fixed-tree smoke does not replace final acceptance).

Unverified capabilities are not reported as `supported` in the console or documentation. If the ACP protocol changes, re-test against a pinned version and update this page.
