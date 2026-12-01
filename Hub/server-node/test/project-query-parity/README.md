# C# ↔ Node Project Query Parity Suite

Live cross-runtime parity suite comparing real C# Hub query services (`HarnessHub.Application` + `HarnessHub.Infrastructure` + `HarnessHub.Transports` on .NET 10) and Node `src/queries/projects` (plus `WorkerStorageRuntime` and Desktop RPC HTTP/dispatcher) against identical SQLite databases, clocks, principals, and Desktop capability headers.

## How to Run

From `Hub/server-node/` (requires .NET 10 SDK `dotnet` and Node.js >= 24):

```bash
node --test "test/project-query-parity/*.test.mjs"
```

Isolated temporary directories (`os.tmpdir()`) are created per scenario and cleaned up automatically.

## Failure Diagnosis Hygiene

- `runCsharpBatch` (`parity-harness.mjs` + `csharp-runner/Program.cs`) distinguishes SDK/dependency errors (`CSHARP_SDK_UNAVAILABLE`, `CSHARP_DEPENDENCY_RESTORE_FAILED`, `CSHARP_RUNNER_BUILD_FAILED`, `CSHARP_HOST_SPAWN_FAILED`) from C# execution / output parse failures (`CSHARP_RUNNER_EXEC_FAILED`, `CSHARP_OUTPUT_PARSE_FAILED`) and parity mismatches (`assertParityCallMatch`).
- Failures report only safe metadata (stage, scenario ID, call ID, exit code, MSBuild/diagnostic codes, exception type, JSON field path, and shape/type summaries), never dumping full `stdout`/`stderr`, query results, message bodies, credentials, or prompts.

## Scenarios Covered

1. `scenario-core` (`GetTeamsAsync`, `GetArchivedProjectsAsync`, `GetProjectsAsync`):
   - `teams`: `created_at ASC` ordering regardless of insert order, `user_call_name`, Desktop admin-only 403 boundary for connector and `receiver_credential`.
   - `archived`: `archived_at DESC` ordering across multiple teams, empty/missing team 404, connector 403.
   - `projects`: `includeTaskConversations` false vs true, `created_at DESC`, active `branch` ordinal + `message_count` across branches, active task conversation count + visibility filters, orphan task whose parent group is archived (visible to admin, hidden to connector), archived-agent project exclusion, `receivers_locked` flag hidden in legacy Desktop RPC header projection, `api_http` inner payload parity.
2. `scenario-members` (`GetMembersAsync`, `GetBranchMembersAsync`, `GetMemberStatusAsync`):
   - `members`: `StringComparer.Ordinal` ordering (`'A' < 'Zed' < '_under' < 'a' < 'alice' < 'zeta-clone'`), foreign-team exclusion, role display lookup + null fallback, latest non-revoked `participation_receipts`, active connector count / `connector_last_seen_at`, multi-scope decimal lifetime cost accumulation (`10^12` precision beyond `Number.MAX_SAFE_INTEGER` + Ordinal currency sort `'10' < '2' < 'CNY' < 'USD'`), archived-agent frozen unknown cost & empty quota, multi-source quota (`received_at DESC`, non-revoked only), `workspace` view (`permission_change` applied vs pending, `definition_versions`, `worktree`, `history_after_event_seq`), `historical_runtime`, clone metadata, Desktop RPC capability header gating (`receiver_group_workflows`, `conversation_features`, `receiver_display_metadata`), connector self-only full vs foreign minimal `receiver`, 404 boundaries.
   - `branch_members`: main vs alt clone filtering and deleted-branch 404.
   - `status`: `GetMemberStatusAsync` active run filtering/ordering, exact `30s` / `90s` freshness boundary thresholds, `Root` vs `SubAgent`-only span handling, fallback when `telemetry_reports` row is missing, `over_limit` with `window_tokens = 0` vs `>=` vs `>`, and 404 boundaries.
3. `scenario-edge-cases`:
   - `can_resume` negative branches: existing `resume-stop:` desktop-authored message (`resume_message_id`), `state_json.workspace` generation/request mismatch vs matching `workspace_receipt_json`, newer `inbox` `message.created` delivery, newer `last_outcome` (`+08:00`), and `Canceled` terminal task.
   - Partial/corrupt `state_json`: both `{corrupt-json` and an incomplete legacy `state_json` shape missing required `ReceiverReportCommand` properties (`membership_id`, `installation_id`, `receiver_instance_id`, `instance_started_at`, `seq`, `ttl_seconds`, `receiver`, `capabilities`), verifying both C# and Node fall back to minimal `ReceiverStatusView` while preserving `turn_stop` (`can_resume = false`, `steered_input` omitted, `active_turn = null`) for authorized callers and hiding `turn_stop` from foreign connectors.
   - `workspace.requested_path`: `receivers_locked = 1` with `session_workspace_override` vs `initial_receiver_workspace`, and unlocked URL `repository` yielding `null`.
   - Non-UTC `+08:00` timestamps in JSON payloads (`state_json.last_outcome.at`, `receiver_quota_states.snapshot_json`, `receiver_runtime_snapshots.runtime_json`, `receiver_reports.runtime_json` `turn.started_at`/`turn.ended_at`/`tools.active.since`, and `telemetry_reports.report_json` `observed_at` + `extensions` map + `Root` & `SubAgent` spans).
   - Empty archived project list.
4. `scenario-legacy-rows`:
   - `extension_selection_json` with legacy extra `revision: 4` or `updated_at`: verifies both C# and Node return HTTP `422 VALIDATION_ERROR` on Desktop RPC (`GetMembersAsync`, `GetBranchMembersAsync`), allow foreign connectors (`canSeeWorkspace = false`) with HTTP `200`, and fail closed on direct service calls (C# throws `JsonException`, Node throws `BusinessError` `422 VALIDATION_ERROR`).
   - `state_json` missing only `installation_id` alongside complete `definition_versions`: verifies both C# and Node return minimal `ReceiverStatusView` (`installation_id: null`, `queue: null`, `session: 'ready'`) while preserving `turn_stop` (`can_resume = false`).
5. `scenario-csharp-init` & `scenario-hist-upgraded`:
   - C# `StorageInitializer`-created DB queried by Node, and checkpoint `011_AddTeamRoles` DB upgraded via Node `WorkerStorageRuntime` and queried identically by C#.
6. Un-upgraded `001_InitialCreate` and `011_AddTeamRoles` check (Node-only):
   - Verifies Node graceful column/table fallback on un-upgraded historical schemas before EF Core migration.

## Fixes Applied to `src/queries/projects/` (plus Legacy Fixture Evidence in `test/project-queries/`)

- `src/queries/projects/views.mjs`:
  - `normalizeExtensionSelection`: enforce strict `ReceiverExtensionSelection` contract validation (`{ definition_versions?, catalog_version, extension_ids }` only; unmapped keys such as legacy `revision`/`updated_at`, invalid JSON, or wrong field types throw `Fail.validation` -> Desktop RPC `422 VALIDATION_ERROR`, matching C# `ReceiverModelSettingsRules.Read` + `ApiResults.RunAsync`).
  - `normalizeExtensionReport`, `normalizePermissionChange`, pending `permission_change`: emit nullable `error_code` / `permission_mode` as `null` matching `HarnessJson` (`DefaultIgnoreCondition.Never`).
  - `isValidReceiverReportState`: enforce all 12 `required` properties of C# `ReceiverReportCommand` (matching `JsonSerializer.Deserialize<ReceiverReportCommand>(report.StateJson, StoredStateOptions)`) across `toReceiverStatusView`, `resolveActiveTurn`, and `canResumeInterruptedTurn`; preserve `turn_stop` on minimal fallback for authorized callers matching C# `AttachReceivers`.
  - `toReceiverStatusView`: normalize `ReceiverIdentity`, `ReceiverCapability`, `waiting_interaction_ids` default `[]`, `last_outcome.action_id` (`null`), and `queue` counts.
  - `parseReceiverRuntime` and `toMemberStatusView`: normalize `+08:00` / non-UTC timestamps and GUID casing.
- `src/queries/projects/service.mjs`:
  - `canResumeInterruptedTurn`: enforce `isValidReceiverReportState(state)` + `BranchSessionProjections.Read` checks against `state_json.workspace` and guard `proposal.decided` / `execution_approval.decided` inbox blockage with `branch_id === null`.
- `test/project-queries/project-queries.test.mjs` (minimal wrong-assumption fixture fixes verified against live C# `ParityRunner`):
  - Replaced synthetic `{ revision: 4, ..., updated_at }` on `extension_selection_json` (throws `System.Text.Json.JsonException` in C#) with valid `ReceiverExtensionSelection` + `definition_versions`.
  - Added required `ReceiverReportCommand` envelope properties to partial `state_json` fixtures (`taskScope` active turn and `alice` report) where C# `ReceiverTurnControls.Active`, `ToReceiverView`, and `BranchSessionProjections.Read` previously caught `JsonException` and dropped `active_turn`/`steered_input`/`can_resume`.

## Known Remaining Differences

- **`/api/v1/*` HTTP envelope**: Node `src/queries/projects/` covers query service + Desktop RPC handlers; `api_http` parity compares C# `/api/v1/*` `data` inner payload against Node `service_call`.
- **404 `error.message` wording**: C# `ServerText.NotFound` returns `"<Entity> does not exist in this project."` while Node `Fail.NotFound` returns `"<Entity> was not found."`; HTTP status (`404`), `error.code` (`not_found`), and `retryable` (`false`) match.
- **`helpers.mjs` default `active_branch_id = ''`**: When callers of `seedProject` rely on `''` instead of `EMPTY_GUID` or a branch GUID (such as `dm` / `archived` rows if `EMPTY_GUID` is not passed), C# EF Core `GuidToStringConverter` rejects `''` whereas Node treats `''` as `null`.
- **Un-upgraded pre-migration SQLite**: Node degrades gracefully on un-upgraded `001` / `011` schemas; C# EF Core requires running `MigrateAsync()` first.
- **SQL timestamp column encoding**: C# EF Core `UtcTimestampConverter.Parse` requires canonical UTC `'...Z'` text on SQLite timestamp columns, whereas JSON payload fields (`runtime_json`, `snapshot_json`, `state_json`, `report_json`) accept `+08:00` offsets via `HarnessJson` and both C# and Node normalize them to UTC `'...Z'`.
- **Direct `service_call` error type on corrupt/extra `extension_selection_json`**: C# `IQueryService` lets `System.Text.Json.JsonException` escape unhandled before `ApiResults.RunAsync` maps it to Desktop RPC `422 VALIDATION_ERROR`; Node throws `BusinessError` (`422 VALIDATION_ERROR`) directly in `normalizeExtensionSelection`, yielding identical `422 VALIDATION_ERROR` on Desktop RPC while also failing closed in direct service calls.
