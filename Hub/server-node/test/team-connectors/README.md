# `test/team-connectors/`

Isolated unit, Desktop RPC/HTTP, historical migration, and live C# parity tests for `src/queries/team-connectors/` (`admin/GetTeamConnectorsAsync(System.Guid)`):

- `team-connectors.test.mjs`: Synthetic SQLite fixtures verifying desktop admin auth (`401`/`403`), missing/empty/invalid team GUID handling (`404`/`422`), `friend_clones` exclusion, SQLite `BINARY` (UTF-8) sort on `(agent.name, connector.entry_type)` including `Ａ-test` (`U+FF21`) vs `😀-test` (`U+1F600`), active `access_tokens` counting, `receiver_leases` & `receiver_endpoints` pairing rules, 90-second `last_seen_at` legacy `can_invite` fallback, `X-HarnessHub-Receiver-Group-Workflows` field trimming, `TenantRuntimeError` `409` mapping, and `20261021115849_InitialCreate` un-upgraded/upgraded SQLite compatibility.
- `csharp-parity.test.mjs`: Compiles an isolated temporary C# runner into `os.tmpdir()` (`--artifacts-path`, `-m:1`, `--disable-build-servers`, zero repo `bin`/`obj`), runs real C# `IStorageInitializer` + `IAdminService` + Kestrel `/desktop/v1/rpc/admin` with sanitized startup/exit diagnostics, and asserts strict JSON & HTTP status parity against Node on the same SQLite database.
