# Shared Connector Core (`Receiver/common`)

[简体中文](README.md) ｜ **English** ｜ Back to Receiver Overview: [../README.en.md](../README.en.md) ｜ Root: [../../README.en.md](../../README.en.md)

All five receiver adapters (Codex app-server, Claude Code, Antigravity, DeepSeek Harness ACP, and MiniMax Code ACP) share the Hub orchestration core in [`connector.mjs`](connector.mjs) (`createConnector` / `Connector`). Run all commands below from the **`Receiver/` directory** (`cd Receiver` from the repository root first).

The shared layer owns:

- Discovery announcements (`discovery.mjs`), ownership probing, lease acquisition, and periodic lease renewal
- Inbox event polling, idempotent deduplication, durable cursors, and `inbox.ack`
- Per-route (and per-branch-session) input queues, `active_turn` tracking, stop controls, and identity/workspace/model fences
- Action output settlement (`act:<action_id>:<n>`), silent-turn reminders, and same-session continuation after plan or background task completion
- Tool approval card lifecycle and per-operation aggregated approvals (`operation-approval.mjs`)
- Live work panel, streaming activity, token usage ledger, cost estimation, and account quota synchronization

### Questions during a running turn

When both the Hub and the native session support steering, all five receivers share a [reply check](steering-replies.mjs). A native receipt confirms delivery only. For user text inserted during a turn, the receiver checks public outputs after two tool completions (excluding recognized Hub tools) or 30 seconds, once tools and approvals are idle. Each question can trigger one live reminder. A normally completed turn can also get one combined review of unanswered messages. Reminders reference message IDs without replaying text or attachments. The receiver never posts on the friend's behalf.

Threaded replies match the specific reply target. A newer top-level post on the same action serves as evidence for earlier top-level questions because those posts have no explicit reply target. A newer public interaction card also suppresses reminders. These signals cannot verify the substance of an answer. Attachment-only input, peer messages and unconfirmed deliveries do not trigger checks.

Native protocol differences live strictly inside each adapter's `src/native/runtime.mjs` and harness descriptor—the shared core never branches on hardcoded harness names:

| Receiver | CLI Entry | Native Adapter | Descriptor |
| --- | --- | --- | --- |
| Codex app-server | `codex-app-server/src/connector-cli.mjs` | `codex-app-server/src/native/runtime.mjs` | `codex-app-server/src/connector.mjs` (`CODEX_HARNESS`) |
| Claude Code | `claude-code/src/connector-cli.mjs` | `claude-code/src/native/runtime.mjs` | `claude-code/src/harness.mjs` (`CLAUDE_HARNESS`) |
| Antigravity | `antigravity/src/connector-cli.mjs` | `antigravity/src/native/runtime.mjs` | `antigravity/src/harness.mjs` (`ANTIGRAVITY_HARNESS`) |
| DeepSeek Harness | `dsh-acp/src/connector-cli.mjs` | `dsh-acp/src/native/runtime.mjs` | `dsh-acp/src/harness.mjs` (`DSH_HARNESS`) |

## Core Modules

| File | Responsibility |
| --- | --- |
| `connector.mjs` | Main connector loop, route scheduling, turn lifecycle, and capability negotiation. |
| `discovery.mjs` | Shared `hhr_` receiver credential announcement and self-generated Access Token (`<state_dir>/access-token`, mode `0600`) management. |
| `hub/http.mjs`, `hub/messages.mjs` | Protocol-agnostic Hub HTTP client, idempotent command submission, and message/action output queries. |
| `store.mjs` | Atomic local persistent state (cursors, event state machines, route and branch session mappings). |
| `prompts.mjs` | Assembles Hub messages, proposal decisions, interaction card answers, and branch context into native session prompts. |
| `work-log.mjs`, `live-activity.mjs` | Session work panel (file line diffs, latest plan, redacted tool activity, background tasks) and [`live.work.v1`](../docs/contracts/live-activity.md) streaming activity. |
| `operation-approval.mjs` | Per-turn "Approve This Operation" serial queue, fingerprint verification, step-by-step Hub `Use` authorization, and `Finish` settlement. |
| `model-settings-control.mjs`, `runtime-settings.mjs` | Model allowlist catalog (with optional `provider`), friend-level and route-level model/reasoning overrides, and unit pricing configuration. |
| `usage-ledger.mjs`, `quota-sync.mjs` | Durable token/cost ledger sync for completed turns and periodic upstream account quota synchronization. |
| `branch-sessions.mjs`, `workspace-intents.mjs` | Native session mappings for isolated branch sessions (`branch_id`), resume receipts (`resumed` / `not_resumed`), and workspace intent verification. |
| `endpoint-profile.mjs` | Receiver endpoint profile and read-only browsing sync for authorized workspace roots. |
| `secret-redaction.mjs` | Collects Hub tokens, harness keys, and sensitive environment variables for unified redaction across work panels and command reviews. |
| `clone-supervisor.mjs`, `clone-supervisor-bin.mjs` | Automatic claiming of branch friend clones and isolated child process/home directory launcher. |
| [`browser-preview/`](browser-preview/README.en.md) | Optional isolated browser preview engine for local HTML projects (powered by Playwright Core). |

## Turn Latency Diagnostic Logs

In the web console's **Logs** tab or via `scripts/service.sh <target> logs -f`, track a message's processing stages by `eventId` (logs record only event IDs, fixed categories, status codes, and elapsed milliseconds—never message bodies or model outputs):

| Log Event | Meaning |
| --- | --- |
| `prompt-preparing`, `prompt-session-opening`, `prompt-start` | Preparing the prompt, opening or resuming the native session on demand, and submitting input to the native runtime. |
| `native-prompt-accepted` | Native runtime acknowledged the turn input (or the first input-attributed start signal arrived). |
| `native-prompt-waiting` | Logged once if no progress arrives within 15 seconds after submission; `stage` distinguishes waiting for start acknowledgement (`turn_start_ack`) vs. first observable progress (`first_progress`). |
| `native-prompt-first-progress` | First observable reply, thought, tool call, plan update, or usage signal arrived. |
| `native-prompt-ended`, `turn-done` | Native turn completed and Hub public output settlement finished. |

## Branch Friend Clone Supervisor

Clone-capable receivers (such as Codex and Antigravity) holding an active lease can automatically claim branch clone requests and launch clone processes with isolated connector identities, state directories, and native home directories.

The original receiver launches each clone, including clones made from other clones. Each child binds to the membership ID returned by its claim. Reusing a deleted clone’s name starts a separate session. Older Hubs that omit the ID continue to use member discovery.

To run the clone supervisor standalone from `Receiver/`:

```bash
node common/clone-supervisor-bin.mjs --config /path/to/clone-supervisor.json
```

On Linux / WSL2, the supervisor creates state and clone home directories with mode `0700` and writes clone configurations and required auth file copies with mode `0600` (copying only auth and baseline config files, never native session history; config files record only environment variable names).

## Testing

Run the shared core unit tests from `Receiver/`:

```bash
node --test common/test/*.test.mjs
```
