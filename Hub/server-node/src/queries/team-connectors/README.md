# `src/queries/team-connectors/` — `admin/GetTeamConnectorsAsync(System.Guid)`

Read-only SQLite query slice implementing C# `AdminService.GetTeamConnectorsAsync(Guid)`:

- Enforces local desktop admin principal (`401 UNAUTHENTICATED` / `403 FORBIDDEN`).
- Verifies team existence (`404 NOT_FOUND` on missing team or empty/invalid GUID).
- Excludes connectors whose owning agent is registered in `friend_clones` for the target team.
- Joins `connectors` and `agents`, sorting by `(agent.name, connector.entry_type)` under SQLite `COLLATE BINARY` / UTF-8 byte order.
- Computes `active_token_count` across `access_tokens` (`revoked_at IS NULL` and `expires_at IS NULL OR expires_at > now`), online state from `receiver_leases` (`lease_expires_at > now`) and `receiver_endpoints` (`installation_id` + `receiver_instance_id` match + active lease), and `can_invite` including the 90-second legacy `last_seen_at` fallback.
- Suppresses the six `ReceiverGroupWorkflows` fields (`receiver_pending`, `can_invite`, `receiver_default_workspace`, `receiver_path_kind`, `receiver_browse_roots`, `receiver_device_fingerprint`) unless `X-HarnessHub-Receiver-Group-Workflows: 1` is negotiated.
