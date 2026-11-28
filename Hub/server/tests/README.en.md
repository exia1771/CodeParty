# Server Tests

[简体中文](README.md) ｜ **English** ｜ Back to Hub Docs: [../../README.en.md](../../README.en.md)

Integration test suite for `HarnessHub.Service` and server layers, running against real SQLite database files and ASP.NET Core `TestServer` instances (never EF Core InMemory).

## Coverage

- Contract deserialization rejects unknown fields, missing required properties, and numeric strings.
- Runtime report examples pass Draft 2020-12 JSON Schema validation; mismatched versions and illegal nulls are rejected.
- Bearer authentication, revoked Connectors, `Host` / `Origin` checks, cross-project `404` isolation, and forged external administrator operations are rejected.
- Idempotency key replay returns the original result; reusing the same key with a different request payload returns `409`; each key writes at most one event.
- Concurrent claims produce at most one active Run.
- Ordinary chat messages do not mutate task state or version; parent cancellation and concurrent delegation leave no uncancelled descendant runs.
- Full lifecycle tests (`claim → started → finish → artifact → review → complete`) and rejection paths for stale reviews or missing check evidence.
- Snapshot cursors, durable event replay, and external SSE `Last-Event-ID` resumption.
- `usage-scenarios.json` boundary verification, report deduplication / conflict / regression / correction, usage groups, span depth limits, context `over_limit`, and `429` rate limiting.
- Official MCP client initialization, fixed 25-tool surface, identical service mapping between MCP and HTTP, structured business error codes, and unauthenticated rejection.
- Project (group) membership: friend selection on group creation and legacy backfill, idempotent invite/remove with events, allowlist authorization, non-member read/write rejection, in-flight Run settlement, mention / handoff target validation, archived members, and `UpdateProject`.

## Running

```powershell
dotnet test server/tests/HarnessHub.Server.Tests/HarnessHub.Server.Tests.csproj
```

Test databases are created under the OS temporary directory and deleted on completion; no test database files are written to the repository. New test projects are added to the solution by the integration owner.
