# Contract Specifications

[简体中文](README.md) ｜ **English** ｜ Back to Hub Docs: [../../README.en.md](../../README.en.md)

This directory contains the authoritative protocol and data contracts for Code Party—covering runtime report schemas, direct chats, interaction cards, automated receiver participation, and collaboration permissions.

When adding or modifying MCP tools, read the [MCP Tool Design & Context Budget Guide](../mcp-tool-design.md) first; the `tool_help` protocol is listed in the table below.

| File | Purpose |
| --- | --- |
| [linked-devices.md](linked-devices.md) | Linked devices, one-time pairing, read-only chat access and revocation |
| [friend-usage-dashboard.md](friend-usage-dashboard.md) | Completed-turn ledger and independent, partial-coverage request usage |
| [receiver-memory-management.md](receiver-memory-management.md) | Receiver-owned Memory master/scope switches, settings sync, retirement of directory/body reads, and old-version downgrade |
| [decision-api.md](decision-api.md) | Hub Decision API v1: single-active tenant Provider, named presets, group rules and standalone proxy, desktop admin/RPC, MCP closed evaluation, and compatibility/error semantics |
| [mcp-tool-help.md](mcp-tool-help.md) | Hub MCP read-only `tool_help(topic)` and `meta.entries.tool_help` (`X-HarnessHub-Tool-Help: 1` opt-in), 12 static topic formats, and structural compatibility across the 25 tools |
| [runtime-report.schema.json](runtime-report.schema.json) | Draft 2020-12 JSON Schema for full node runtime report snapshots, types, and nullability constraints |
| [runtime-report.example.json](runtime-report.example.json) | Complete example with model, reasoning effort, context window, cumulative usage, and estimated cost |
| [runtime-report.unknown.example.json](runtime-report.unknown.example.json) | Valid representation when an adapter lacks certain metrics (must never be zero-filled) |
| [usage-scenarios.json](usage-scenarios.json) | Shared frontend/backend metering boundary test vectors with expected outputs |
| [direct-conversations.md](direct-conversations.md) | Direct chats reusing Project types / pinned friend, opening and endpoint selection, directed routing, access isolation, and backward compatibility |
| [harness-interactions.md](harness-interactions.md) | Harness-initiated question / choice / confirm / one-time tool approval cards, state machine, response delivery, and application receipts |
| [acp-participation.md](acp-participation.md) | Finalized automated receiver delivery boundary (C0), receiver reports and leases, `MemberView.receiver` projection, message read-by-ID, action output correlation, and Hub instance identity |
| [receiver-discovery.md](receiver-discovery.md) | Receiver discovery and credentials (RD-C1): team `hhr_` receiver credential, `POST /api/v1/receivers/announce`, one-click "Add Friend" binding receiver-proposed tokens, and `DISCOVERY_CONFLICT` |
| [conversation-receivers.md](conversation-receivers.md) | Friend receivers and conversation routing: pairing & endpoint profiles, group creation selection & directory browsing (`X-HarnessHub-Receiver-Directory-V2: 1`), per-route switching & branch workspaces (`X-HarnessHub-Conversation-Receiver-Workspaces: 1`), friend `default_connector_id` (`X-HarnessHub-Friend-Default-Connector: 1`), and legacy compatibility |
| [conversation-archive.md](conversation-archive.md) | Deleting group chats / hiding conversations / pinning (CA-C1): `archived_at` / `pinned_at` / `hidden_at`, desktop RPCs, cascading direct-chat archive on friend deletion, and post-archive `404` |
| [team-roles.md](team-roles.md) | Team roles (TR-C1): `team_roles` table and built-in seeds, four permission presets, desktop role management RPCs, `ROLE_IN_USE`, and `role` prompt ordering in participation context |
| [connector-secrets.md](connector-secrets.md) | **Retired (2026-10-24)**, retained for historical context only. Previously described Hub-hosted DPAPI connector secrets (`GET /api/v1/connector/secrets/{name}`) |
| [non-executing-collaboration.md](non-executing-collaboration.md) | Minimum permissions, owner/target eligibility, error matrix, idempotent replay, and in-flight settlement for non-executing collaboration |
| [conversation-branches.md](conversation-branches.md) | Conversation branches (CB-C1): project-level active branch, message attribution, branch creation/switching, native session resume receipts, `@branch` context reading, and `BRANCH_CONFLICT` |
| [branch-sessions.md](branch-sessions.md) | Multi-branch concurrent sessions (CB-C2): independent native sessions per branch, main branch, activate-on-send, branch-scoped inbox filtering, `branch_id` across context/reports/sync, idle close, and 10-minute background approval timeout |
| [session-tasks.md](session-tasks.md) | Session tasks: active task and history per `(conversation × friend × branch)`, HTTP/MCP `session_tasks.set`, inferred plan fallback from `receivers.work`, and `meta.entries.session_tasks` |
| [receiver-background-tasks.md](receiver-background-tasks.md) | Background tasks: optional `background_tasks` in `receivers.work` snapshots (subagents and background shell tasks), `meta.entries.receiver_background_tasks`, and branch-scoped history |
| [receiver-route-model-settings.md](receiver-route-model-settings.md) | Per-route model and reasoning effort overrides (RC4, with optional `provider`): `(Project, membership)` overrides, `route_overrides` / `route_receipts`, and desktop selector integration |
| [receiver-quotas.md](receiver-quotas.md) | Friend remaining quotas (RQ-C1): per-Connector account quota snapshots via `POST /api/v1/receiver-quotas/sync` (balance, 5-hour, weekly, credits) and desktop UI slots |
| [receiver-runtime-metrics.md](receiver-runtime-metrics.md) | Runtime metrics v0.2 draft: Phase 1 (`session_usage`, cache hits, exact context) and Phase 2 batch 1 (`context.breakdown` / `turn.outcome` / `tools`) implemented in Hub and DSH |
| [receiver-output-throughput.md](receiver-output-throughput.md) | Output throughput samples (OT-C1): `runtime.output_throughput` sample block, `turn_wall` / `turn_elapsed` / `api_elapsed` / `decode` timing and token semantics, Hub validation, and client-derived `tok/s` |

## Schema & Validation Rules

- `seq` represents the snapshot sequence number within the same span—not a cumulative metric or SSE sequence ID. Validators must enable `format` checks and strict type checking so strings or booleans are never coerced into numbers.
- JSON Schema validation alone does not prove authorization, parent-child ownership, monotonic cumulative counters, metering deduplication, or task completion; implementations must enforce the business rules in the server specification and test against real SQLite transactions.
- The reviewed JSON Schemas in this directory serve as cross-transport structural contracts. Both in-process desktop calls and HTTP / MCP transports share the same C# DTOs (`System.Text.Json`), Draft 2020-12 schema validator, and application-layer checks.
- Contract changes must update the specification, example payloads, C# DTOs, and UI projections together. Technical stack updates do not bump the business `contract_version=1.0`.
- Model names, providers, and costs in example files are synthetic test values and must not be used as model recommendations or real pricing tables.
