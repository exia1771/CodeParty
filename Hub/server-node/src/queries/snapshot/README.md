# Snapshot Read Slice (`src/queries/snapshot`)

Implements `IQueryService.GetSnapshotAsync(Guid)` on top of `WorkerStorageRuntime.withRead`, returning `ProjectSnapshotView` from one SQLite read transaction.

## Files

- `schema.mjs`: Single-transaction SQLite schema inspection across both current (`Migration 055+`) and historical (`001_InitialCreate` / `011_AddTeamRoles`) tables, plus clock, principal, GUID, and exact `Int64` helpers.
- `members.mjs`: Project authorization (`loadProjectRow` / `loadVisibleTaskProjects`), `active_task_conversation_count`, and full `MemberView` construction delegating view formatting to `../projects/views.mjs`.
- `views.mjs`: `TaskSummaryView`, `ProjectSnapshotView`, empty fallback `UsageSummaryView`, and `projectDesktopSnapshotResult` aligned with `DesktopEndpointExtensions` (`ReceiverGroupWorkflows`, `UnifiedExtensions`, `ConversationFeatures`, `ReceiverDisplayMetadata`; `MessageReceipts` does not wrap snapshots).
- `service.mjs`: `createSnapshotQueryService` loading `project`, `members`, `tasks`, active-branch `recent_messages` (top-level roots, latest 50 reversed to ascending, branch deletion & cleared-history visibility), `event_cursor`, fixed-clock `generated_at`, and delegating `active_runs` / `usage` / `active_receiver_turns` to `./runtime/index.mjs` (`buildSnapshotRuntime(db, { project, nowMs, principal, telemetry, env })`) or an injected `runtimeBuilder`.
- `desktop-handlers.mjs`: Registers `queries/GetSnapshotAsync(System.Guid)` for `createDesktopRpcDispatcher`.
- `index.mjs`: Public entry exports.
