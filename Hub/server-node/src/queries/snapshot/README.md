# Snapshot Read Slice (`src/queries/snapshot`)

Implements `IQueryService.GetSnapshotAsync(Guid)` on top of `WorkerStorageRuntime.withRead`, returning `ProjectSnapshotView` from one SQLite read transaction.

## Files

- `schema.mjs`: Single-transaction SQLite schema inspection across both current (`Migration 055+`) and historical (`001_InitialCreate` / `011_AddTeamRoles`) tables (`inspectSnapshotSchema`), plus exact `Int64` and message/task normalization helpers.
- `views.mjs`: `TaskSummaryView`, `ProjectSnapshotView`, `createEmptyUsageSummary`, and `projectDesktopSnapshotResult` aligned with `DesktopEndpointExtensions` (`ReceiverGroupWorkflows`, `UnifiedExtensions`, `ConversationFeatures`, `ReceiverDisplayMetadata`; `MessageReceipts` does not wrap snapshots).
- `service.mjs`: `createSnapshotQueryService` reusing `loadProjectRow`, `loadVisibleTaskProjects`, `countActiveTaskConversations`, and `buildMembersForProject` from `../projects/index.mjs` on the single `withRead` transaction, loading `tasks`, active-branch `recent_messages` (top 50 roots reversed to ascending, branch deletion & cleared-history visibility), `event_cursor`, fixed-clock `generated_at`, and awaiting `buildSnapshotRuntime(db, { project, nowMs, principal, telemetry, env })` from `./runtime/index.mjs` (failing explicitly when the runtime module is missing, fails to load, or returns invalid structure).
- `desktop-handlers.mjs`: Registers `queries/GetSnapshotAsync(System.Guid)` for `createDesktopRpcDispatcher`.
- `index.mjs`: Public entry exports.

## Runtime Wiring Baseline

- Default production runtime resolution loads `./runtime/index.mjs` (`buildSnapshotRuntime(db, { project, nowMs, principal, telemetry, env })`) pinned to verified baseline commit **`843f60a`** (`codex/snapshot-runtime`, which supports both `staleSeconds`/`unavailableSeconds` and `telemetryStaleSeconds`/`telemetryUnavailableSeconds`).
- Calls run inside the same opened `withRead(async (db) => ...)` transaction; missing or broken runtime modules fail explicitly without silent empty fallbacks.
