# `src/queries/team-agents/` — `admin/GetTeamAgentsAsync(System.Guid)`

Read-only SQLite query slice implementing C# `AdminService.GetTeamAgentsAsync(Guid)`:

- Enforces local desktop admin principal (`401 UNAUTHENTICATED` / `403 FORBIDDEN`).
- Verifies team existence (`404 NOT_FOUND` on missing team or empty/invalid GUID).
- Excludes branch clones registered in `friend_clones` for the target team.
- Sorts agents by `name` (SQLite `COLLATE BINARY` / UTF-8 byte order matching C# EF Core SQLite `OrderBy(agent => agent.Name)`).
- Loads non-revoked connector presence (`active_connector_count`, `connector_last_seen_at`), `team_roles` (`role_display_name`), `receiver_cost_scopes` (`lifetime_cost` with exact `10^12` fixed-point arithmetic and `is_frozen: archived`), and `receiver_quota_states` + `receiver_leases` (`quota.sources`, newest first; empty `{ sources: [] }` for archived friends).
- Projects `label_key` / `label_subject` out of `quota.sources[].snapshot.meters[]` unless `X-HarnessHub-Receiver-Display-Metadata: 1` is negotiated.

Exports `createTeamAgentsQueryService`, `createTeamAgentsDesktopHandler`, `createTeamAgentsDesktopHandlers`, `toAgentAdminView`, and `projectDesktopAgentsResult` for standalone worker registration without editing shared worker wiring in this slice.
