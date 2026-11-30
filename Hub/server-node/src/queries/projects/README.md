# S2.5 Project, Member & Team Queries (`src/queries/projects`)

Read-only SQLite query slice aligned with C# `QueryService` (`GetProjectsAsync`, `GetMembersAsync`, `GetBranchMembersAsync`, `GetMemberStatusAsync`) and `AdminService` (`GetTeamsAsync`, `GetArchivedProjectsAsync`), plus `createDesktopRpcDispatcher`-compatible desktop handler registrations.

## Files

- `schema.mjs` — SQLite schema/column inspection (`sqlite_master` + allowlisted `PRAGMA table_info`) for current and un-upgraded historical databases, `Guid`/UTC timestamp normalization, `.NET Ordinal` comparisons, and exact `10^12` fixed-point lifetime-cost math.
- `views.mjs` — Exact `TeamView`, `ProjectView`, `MemberView`, `WorkspaceView`, `ReceiverStatusView`, `ReceiverTurnStopView`, `AgentLifetimeCostView`, `AgentQuotaView`, `ReceiverHistoricalRuntime`, `MemberStatusView` builders matching `HarnessJson` null/default omission rules and desktop capability projections (`receiver_group_workflows`, `conversation_features`, `receiver_display_metadata`).
- `service.mjs` — `createProjectQueryService({ storage, clock, options, principalAccessor })` executing strictly inside `storage.withRead(fn, { signal })` with fail-closed principal validation, connector allowlist/DM/task-conversation isolation, and 404/403/401 boundaries.
- `desktop-handlers.mjs` — `createProjectQueryDesktopHandlers(...)` producing desktop RPC descriptors for `queries/GetProjectsAsync(System.Boolean)`, `queries/GetMembersAsync(System.Guid)`, `queries/GetMemberStatusAsync(System.Guid,System.Guid)`, `admin/GetTeamsAsync()`, and `admin/GetArchivedProjectsAsync(System.Guid)` (plus opt-in `createBranchMembersDesktopHandler`).

## Security & Compatibility Guarantees

- Reads execute strictly inside `WorkerStorageRuntime.withRead` (or any `withRead` session); `TenantRuntimeError` lock-loss (`409`) and unavailable (`503`) propagate through desktop RPC without masking as `500`, while `AbortError` propagates for cancellation.
- Missing/invalid principals fail closed with `401 UNAUTHENTICATED`; `GetTeamsAsync` and `GetArchivedProjectsAsync` require `principal.isAdmin` (`403 FORBIDDEN`); unreachable/archived projects return `404 NOT_FOUND`.
- Historical SQLite schemas (before later migrations) degrade cleanly without missing-column errors using C#-compatible legacy defaults.
