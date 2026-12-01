# `test/team-agents/`

Isolated unit, Desktop RPC/HTTP, historical migration, and live C# parity tests for `src/queries/team-agents/` (`admin/GetTeamAgentsAsync(System.Guid)`):

- `team-agents.test.mjs`: Synthetic SQLite fixtures verifying desktop admin auth (`401`/`403`), missing/empty/invalid team GUID handling (`404`/`422`), `friend_clones` exclusion, ordinal name sort, `team_roles` display names, non-revoked connector presence (`+08:00` UTC normalization), `10^12` lifetime cost aggregation and `is_frozen` archived state, `quota.sources` ordering and live lease boundary, `X-HarnessHub-Receiver-Display-Metadata` header gating, `TenantRuntimeError` `409` mapping, and `001_InitialCreate` un-upgraded/upgraded SQLite compatibility.
- `csharp-parity.test.mjs`: Compiles a temporary C# harness into `os.tmpdir()` (`--artifacts-path` isolated from repo `bin`/`obj`), runs real `IStorageInitializer` + `IAdminService` + Kestrel `/desktop/v1/rpc/admin`, and asserts strict JSON & HTTP status parity against Node on the same SQLite database.
