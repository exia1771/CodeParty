# S2.5 Project Query Tests (`test/project-queries`)

Test suite validating read-only queries (`GetProjectsAsync`, `GetMembersAsync`, `GetBranchMembersAsync`, `GetMemberStatusAsync`, `GetTeamsAsync`, `GetArchivedProjectsAsync`) against real `WorkerStorageRuntime`, Desktop RPC/HTTP capability projections, and both un-upgraded and upgraded historical SQLite migration checkpoints.

- `helpers.mjs` — Isolated temp storage runtime & SQLite seeders (`WorkerStorageRuntime`, `applyMigrations`).
- `project-queries.test.mjs` — Read-only `withRead` enforcement, abort/lock-loss handling, principal/DM/task-conversation isolation, archive boundaries, `.NET Ordinal` sorting, `10^12` fixed-point lifetime cost arithmetic, quota projections, workspace bindings, turn-stop `can_resume`, and active run telemetry freshness.
- `desktop-rpc-and-migrations.test.mjs` — Full `createDesktopRpcDispatcher` & `createDesktopHttpAdapter` integration (CLR `CancellationToken` slot 0 binding, capability headers, 401/403/409 mapping) plus synthetic `20261021115849_InitialCreate` and `20261024053558_AddTeamRoles` un-upgraded/upgraded SQLite tests.
