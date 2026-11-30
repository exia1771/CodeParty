/**
 * Isolated synthetic SQLite fixture helpers for S2.5 project/member/team query tests.
 * Exercises real `WorkerStorageRuntime`, real SQLite schemas (current and historical),
 * and zero shared test harness mutations elsewhere in the repo.
 */
import crypto from 'node:crypto';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { DatabaseSync } from 'node:sqlite';

import { EMPTY_GUID, applyMigrations } from '../../src/storage/migrations/index.mjs';
import { WorkerStorageRuntime } from '../../src/storage/runtime/index.mjs';
import { resolveSecurityBackend } from '../../src/tenant/index.mjs';

const hostSecuritySupported = Boolean(resolveSecurityBackend()?.supported);

export function createTestStorageOptions(extra = {}) {
  const securityOverrides = hostSecuritySupported
    ? {}
    : { windowsBackendAvailable: false };
  return {
    acquireLock: hostSecuritySupported,
    ...securityOverrides,
    ...extra,
  };
}

export async function withStorageRuntime(fn, runtimeOptions = {}) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'hub-proj-queries-'));
  const runtime = new WorkerStorageRuntime({
    dataDir: dir,
    tenantId: crypto.randomUUID(),
    ...createTestStorageOptions(runtimeOptions),
  });
  try {
    await runtime.start();
    return await fn({ dir, runtime });
  } finally {
    await runtime.close();
    fs.rmSync(dir, { recursive: true, force: true });
  }
}

export async function withHistoricalStorageRuntime(targetMigrationId, seedFn, fn) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'hub-hist-queries-'));
  const dbPath = path.join(dir, 'harnesshub.db');

  // Populate database strictly at the historical migration checkpoint before any runtime upgrade.
  const rawDb = new DatabaseSync(dbPath);
  try {
    rawDb.exec('PRAGMA foreign_keys = ON;');
    applyMigrations(rawDb, { targetMigrationId });
    seedFn(rawDb);
  } finally {
    rawDb.close();
  }

  // Provide an un-upgraded read-only `withRead` adapter directly against that historical SQLite file
  // alongside an upgradeable `WorkerStorageRuntime` factory for upgraded-schema parity assertions.
  async function withUnupgradedRead(readFn) {
    const db = new DatabaseSync(dbPath, { readOnly: true });
    try {
      return await readFn(db, { signal: new AbortController().signal, assertReadable() {} });
    } finally {
      db.close();
    }
  }

  try {
    return await fn({
      dir,
      dbPath,
      unupgradedStorage: { withRead: withUnupgradedRead },
      async openUpgradedRuntime() {
        const runtime = new WorkerStorageRuntime({
          dataDir: dir,
          tenantId: crypto.randomUUID(),
          ...createTestStorageOptions({ backupBeforeUpgrade: false }),
        });
        await runtime.start();
        return runtime;
      },
    });
  } finally {
    fs.rmSync(dir, { recursive: true, force: true });
  }
}

export function seedTeam(db, {
  id = crypto.randomUUID(),
  name = 'Synthetic Team',
  created_at = '2026-01-01T00:00:00.000Z',
  user_call_name = null,
} = {}) {
  db.prepare('INSERT INTO teams (id, name, created_at, user_call_name) VALUES (?, ?, ?, ?)').run(
    id,
    name,
    created_at,
    user_call_name,
  );
  return id;
}

export function seedTeamRole(db, {
  team_id,
  role_key = 'engineer',
  display_name = 'Engineer',
  prompt = 'Build cleanly.',
  permissions = 'messages.send',
  version = 1,
  created_at = '2026-01-01T00:00:00.000Z',
  updated_at = '2026-01-01T00:00:00.000Z',
} = {}) {
  db.prepare(
    'INSERT INTO team_roles (team_id, role_key, created_at, display_name, permissions, prompt, updated_at, version) '
    + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?)',
  ).run(team_id, role_key, created_at, display_name, permissions, prompt, updated_at, version);
}

export function seedProject(db, {
  id = crypto.randomUUID(),
  team_id,
  name = 'Group Chat',
  repository = null,
  default_branch = 'main',
  dispatch_paused = 0,
  version = 1,
  created_at = '2026-01-01T00:00:00.000Z',
  conversation_kind = 'group',
  direct_agent_id = null,
  execution_approval = 'not_required',
  review_policy = 'flexible',
  archived_at = null,
  hidden_at = null,
  pinned_at = null,
  notify_unmentioned_members = 0,
  group_project_id = null,
  root_task_id = null,
  task_archived_at = null,
  task_description = null,
  task_directory_unavailable = 0,
  task_history = null,
  allow_harness_acceptance_requests = 1,
  active_branch_id = '',
  branch_revision = 0,
  switch_harness_on_branch_view = 0,
  idle_close_minutes = 30,
  avatar_ref = null,
  receivers_locked = 0,
} = {}) {
  db.prepare(
    'INSERT INTO projects ('
    + 'id, team_id, name, repository, default_branch, dispatch_paused, version, created_at, '
    + 'conversation_kind, direct_agent_id, execution_approval, review_policy, archived_at, hidden_at, pinned_at, '
    + 'notify_unmentioned_members, group_project_id, root_task_id, task_archived_at, task_description, '
    + 'task_directory_unavailable, task_history, allow_harness_acceptance_requests, active_branch_id, '
    + 'branch_revision, switch_harness_on_branch_view, idle_close_minutes, avatar_ref, receivers_locked'
    + ') VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
  ).run(
    id,
    team_id,
    name,
    repository,
    default_branch,
    dispatch_paused,
    version,
    created_at,
    conversation_kind,
    direct_agent_id,
    execution_approval,
    review_policy,
    archived_at,
    hidden_at,
    pinned_at,
    notify_unmentioned_members,
    group_project_id,
    root_task_id,
    task_archived_at,
    task_description,
    task_directory_unavailable,
    task_history,
    allow_harness_acceptance_requests,
    active_branch_id,
    branch_revision,
    switch_harness_on_branch_view,
    idle_close_minutes,
    avatar_ref,
    receivers_locked,
  );
  return id;
}

export function seedConversationBranch(db, {
  branch_id = crypto.randomUUID(),
  project_id,
  ordinal = 1,
  auto_title = null,
  custom_title = null,
  deleted_at = null,
  created_at = '2026-01-01T00:00:00.000Z',
  activated_at = '2026-01-01T00:00:00.000Z',
  last_message_at = null,
  message_count = 0,
  history_cleared_after_seq = 0,
  notify_unmentioned_members = 0,
  version = 1,
  default_permission_mode = null,
  permission_settings_version = 0,
  workspace_path = null,
} = {}) {
  db.prepare(
    'INSERT INTO conversation_branches ('
    + 'branch_id, activated_at, auto_title, created_at, created_by_principal_id, custom_title, deleted_at, '
    + 'history_cleared_after_seq, last_message_at, message_count, notify_unmentioned_members, ordinal, project_id, '
    + 'version, default_permission_mode, permission_settings_version, workspace_path'
    + ') VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
  ).run(
    branch_id,
    activated_at,
    auto_title,
    created_at,
    'local-user',
    custom_title,
    deleted_at,
    history_cleared_after_seq,
    last_message_at,
    message_count,
    notify_unmentioned_members,
    ordinal,
    project_id,
    version,
    default_permission_mode,
    permission_settings_version,
    workspace_path,
  );
  return branch_id;
}

export function seedAgent(db, {
  id = crypto.randomUUID(),
  team_id,
  name = 'Alice',
  role = '',
  responsibilities = 'Ship reliably',
  avatar_ref = null,
  permissions = ['messages.send'],
  archived = 0,
  version = 1,
  show_thoughts = 1,
} = {}) {
  db.prepare(
    'INSERT INTO agents (id, team_id, name, role, responsibilities, avatar_ref, permissions_json, archived, version, show_thoughts) '
    + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
  ).run(id, team_id, name, role, responsibilities, avatar_ref, JSON.stringify(permissions), archived, version, show_thoughts);
  return id;
}

export function seedConnector(db, {
  id = crypto.randomUUID(),
  agent_id,
  project_allowlist = [],
  entry_type = 'cli',
  capabilities = ['chat'],
  harness_name = 'codex',
  harness_version = '1.0.0',
  last_seen_at = null,
  revoked_at = null,
  display_name = null,
  local_workspace_root = null,
} = {}) {
  db.prepare(
    'INSERT INTO connectors ('
    + 'id, agent_id, project_allowlist_json, entry_type, capabilities_json, harness_name, harness_version, '
    + 'last_seen_at, revoked_at, display_name, local_workspace_root'
    + ') VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
  ).run(
    id,
    agent_id,
    JSON.stringify(project_allowlist),
    entry_type,
    JSON.stringify(capabilities),
    harness_name,
    harness_version,
    last_seen_at,
    revoked_at,
    display_name,
    local_workspace_root,
  );
  return id;
}

export function seedProjectMember(db, {
  project_id,
  agent_id,
  joined_at = '2026-01-01T00:00:00.000Z',
  added_by_principal_id = 'local-user',
  membership_id = crypto.randomUUID(),
  participation_connector_id = null,
  history_after_event_seq = 0,
  requested_workspace = null,
  initial_receiver_workspace = null,
  session_workspace_override = null,
  session_generation = 0,
  session_request_id = null,
  workspace_receipt_json = null,
  extension_selection_json = null,
  model_override_json = null,
  model_route_receipt_json = null,
  model_route_revision = 0,
  session_branch_id = null,
  session_mode = null,
  session_activity_at = null,
  session_close_reason = null,
  session_closed_at = null,
  permission_mode = null,
  permission_revision = 0,
  scope_branch_id = null,
  receiver_routing_automatic = 0,
  receiver_routing_revision = 0,
} = {}) {
  db.prepare(
    'INSERT INTO project_members ('
    + 'project_id, agent_id, joined_at, added_by_principal_id, membership_id, participation_connector_id, '
    + 'history_after_event_seq, requested_workspace, initial_receiver_workspace, session_workspace_override, '
    + 'session_generation, session_request_id, workspace_receipt_json, extension_selection_json, '
    + 'model_override_json, model_route_receipt_json, model_route_revision, session_branch_id, session_mode, '
    + 'session_activity_at, session_close_reason, session_closed_at, permission_mode, permission_revision, '
    + 'scope_branch_id, receiver_routing_automatic, receiver_routing_revision'
    + ') VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
  ).run(
    project_id,
    agent_id,
    joined_at,
    added_by_principal_id,
    membership_id,
    participation_connector_id,
    history_after_event_seq,
    requested_workspace,
    initial_receiver_workspace,
    session_workspace_override,
    session_generation,
    session_request_id,
    workspace_receipt_json,
    extension_selection_json,
    model_override_json,
    model_route_receipt_json,
    model_route_revision,
    session_branch_id,
    session_mode,
    session_activity_at,
    session_close_reason,
    session_closed_at,
    permission_mode,
    permission_revision,
    scope_branch_id,
    receiver_routing_automatic,
    receiver_routing_revision,
  );
  return membership_id;
}

export function seedMessage(db, {
  id = crypto.randomUUID(),
  project_id,
  branch_id,
  parent_message_id = null,
  reply_to_message_id = null,
  task_id = null,
  author_principal_id = 'local-user',
  author_agent_id = null,
  kind = 'text',
  body = 'Hello',
  mentions_json = '[]',
  created_at = '2026-01-01T00:01:00.000Z',
  client_message_id = crypto.randomUUID(),
} = {}) {
  db.prepare(
    'INSERT INTO messages ('
    + 'id, project_id, branch_id, parent_message_id, reply_to_message_id, task_id, '
    + 'author_principal_id, author_agent_id, kind, body, mentions_json, created_at, client_message_id'
    + ') VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
  ).run(
    id,
    project_id,
    branch_id,
    parent_message_id,
    reply_to_message_id,
    task_id,
    author_principal_id,
    author_agent_id,
    kind,
    body,
    mentions_json,
    created_at,
    client_message_id,
  );
  return id;
}

export function seedTask(db, {
  id = crypto.randomUUID(),
  project_id,
  parent_task_id = null,
  root_task_id = id,
  title = 'Delegated task',
  description = 'Work',
  acceptance_json = '[]',
  owner_agent_id = null,
  state = 'Ready',
  version = 1,
  required_checks_json = '[]',
  created_by = 'local-user',
  created_at = '2026-01-01T00:00:00.000Z',
  archived_at = null,
} = {}) {
  db.prepare(
    'INSERT INTO tasks ('
    + 'id, project_id, parent_task_id, root_task_id, title, description, acceptance_json, owner_agent_id, '
    + 'state, version, required_checks_json, created_by, created_at, archived_at'
    + ') VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
  ).run(
    id,
    project_id,
    parent_task_id,
    root_task_id,
    title,
    description,
    acceptance_json,
    owner_agent_id,
    state,
    version,
    required_checks_json,
    created_by,
    created_at,
    archived_at,
  );
  return id;
}

export function seedRun(db, {
  id = crypto.randomUUID(),
  task_id,
  agent_id,
  reporter_connector_id,
  attempt_number = 1,
  execution_state = 'Running',
  external_reference = null,
  resource_id = null,
  started_at = '2026-01-01T00:00:00.000Z',
  ended_at = null,
  public_summary = null,
} = {}) {
  db.prepare(
    'INSERT INTO runs ('
    + 'id, task_id, agent_id, reporter_connector_id, attempt_number, execution_state, external_reference, '
    + 'resource_id, started_at, ended_at, public_summary'
    + ') VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
  ).run(
    id,
    task_id,
    agent_id,
    reporter_connector_id,
    attempt_number,
    execution_state,
    external_reference,
    resource_id,
    started_at,
    ended_at,
    public_summary,
  );
  return id;
}

export function seedExecutionSpanAndReport(db, {
  run_id,
  span_id = crypto.randomUUID(),
  parent_span_id = null,
  kind = 'Root',
  label = 'Main Turn',
  external_reference = null,
  latest_seq = 1,
  report = null,
  received_at = '2026-01-01T00:01:00.000Z',
  created_at = '2026-01-01T00:00:00.000Z',
  includeTelemetryRow = true,
} = {}) {
  const reportJson = report ? JSON.stringify(report) : null;
  db.prepare(
    'INSERT INTO execution_spans (id, run_id, parent_span_id, kind, label, external_reference, latest_seq, latest_report_json, created_at) '
    + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)',
  ).run(span_id, run_id, parent_span_id, kind, label, external_reference, latest_seq, reportJson, created_at);

  if (includeTelemetryRow && reportJson !== null) {
    db.prepare(
      'INSERT INTO telemetry_reports (span_id, seq, report_id, canonical_hash, report_json, received_at) '
      + 'VALUES (?, ?, ?, ?, ?, ?)',
    ).run(span_id, latest_seq, `rep-${span_id}-${latest_seq}`, `hash-${span_id}-${latest_seq}`, reportJson, received_at);
  }
  return span_id;
}

export { EMPTY_GUID };
