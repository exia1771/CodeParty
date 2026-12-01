/**
 * Isolated synthetic SQLite fixture helpers for `test/project-snapshot/`.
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
  const securityOverrides = hostSecuritySupported ? {} : { windowsBackendAvailable: false };
  return {
    acquireLock: hostSecuritySupported,
    ...securityOverrides,
    ...extra,
  };
}

export async function withStorageRuntime(fn, runtimeOptions = {}) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'hub-snapshot-test-'));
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
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'hub-snapshot-hist-'));
  const dbPath = path.join(dir, 'harnesshub.db');

  const rawDb = new DatabaseSync(dbPath);
  try {
    rawDb.exec('PRAGMA foreign_keys = ON;');
    applyMigrations(rawDb, { targetMigrationId });
    seedFn(rawDb);
  } finally {
    rawDb.close();
  }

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
  name = 'Snapshot Team',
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

export function seedAgent(db, {
  id = crypto.randomUUID(),
  team_id,
  name = 'Friend',
  role = 'engineer',
  responsibilities = 'Verify work',
  avatar_ref = null,
  permissions_json = '["messages.send"]',
  archived = 0,
  version = 1,
  show_thoughts = 1,
} = {}) {
  db.prepare(
    'INSERT INTO agents (id, team_id, name, role, responsibilities, avatar_ref, permissions_json, archived, version, show_thoughts) '
    + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
  ).run(id, team_id, name, role, responsibilities, avatar_ref, permissions_json, archived, version, show_thoughts);
  return id;
}

export function seedConnector(db, {
  id = crypto.randomUUID(),
  agent_id,
  project_allowlist_json = '[]',
  entry_type = 'cli',
  capabilities_json = '[]',
  harness_name = 'codex',
  harness_version = '1.0.0',
  last_seen_at = null,
  revoked_at = null,
} = {}) {
  db.prepare(
    'INSERT INTO connectors ('
    + 'id, agent_id, project_allowlist_json, entry_type, capabilities_json, harness_name, harness_version, last_seen_at, revoked_at'
    + ') VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)',
  ).run(id, agent_id, project_allowlist_json, entry_type, capabilities_json, harness_name, harness_version, last_seen_at, revoked_at);
  return id;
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
  active_branch_id = EMPTY_GUID,
  branch_revision = 1,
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
  title = null,
  auto_title = null,
  custom_title = title,
  created_at = '2026-01-01T00:00:00.000Z',
  activated_at = '2026-01-01T00:00:00.000Z',
  last_message_at = null,
  message_count = 0,
  notify_unmentioned_members = 0,
  deleted_at = null,
  history_cleared_after_seq = 0,
  version = 1,
  permission_settings_version = 0,
} = {}) {
  db.prepare(
    'INSERT INTO conversation_branches ('
    + 'branch_id, activated_at, auto_title, created_at, created_by_principal_id, custom_title, deleted_at, '
    + 'history_cleared_after_seq, last_message_at, message_count, notify_unmentioned_members, ordinal, project_id, '
    + 'version, permission_settings_version'
    + ') VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
  ).run(
    branch_id,
    activated_at,
    auto_title,
    created_at,
    'desktop-admin',
    custom_title,
    deleted_at,
    history_cleared_after_seq,
    last_message_at,
    message_count,
    notify_unmentioned_members,
    ordinal,
    project_id,
    version,
    permission_settings_version,
  );
  return branch_id;
}

export function seedProjectMember(db, {
  project_id,
  agent_id,
  joined_at = '2026-01-01T00:00:00.000Z',
  added_by_principal_id = 'desktop-admin',
  membership_id = crypto.randomUUID(),
  participation_connector_id = null,
  history_after_event_seq = 0,
  requested_workspace = null,
  initial_receiver_workspace = null,
  session_workspace_override = null,
  permission_mode = null,
  permission_revision = 0,
  receiver_routing_automatic = 0,
  receiver_routing_revision = 0,
  scope_branch_id = null,
  session_branch_id = null,
  session_generation = 0,
  session_request_id = null,
  session_mode = null,
  session_activity_at = null,
  session_closed_at = null,
  session_close_reason = null,
  workspace_receipt_json = null,
  extension_selection_json = null,
} = {}) {
  db.prepare(
    'INSERT INTO project_members ('
    + 'project_id, agent_id, joined_at, added_by_principal_id, membership_id, participation_connector_id, '
    + 'history_after_event_seq, requested_workspace, initial_receiver_workspace, session_workspace_override, '
    + 'permission_mode, permission_revision, receiver_routing_automatic, receiver_routing_revision, '
    + 'scope_branch_id, session_branch_id, session_generation, session_request_id, session_mode, '
    + 'session_activity_at, session_closed_at, session_close_reason, workspace_receipt_json, extension_selection_json'
    + ') VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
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
    permission_mode,
    permission_revision,
    receiver_routing_automatic,
    receiver_routing_revision,
    scope_branch_id,
    session_branch_id,
    session_generation,
    session_request_id,
    session_mode,
    session_activity_at,
    session_closed_at,
    session_close_reason,
    workspace_receipt_json,
    extension_selection_json,
  );
  return membership_id;
}

export function seedTask(db, {
  id = crypto.randomUUID(),
  project_id,
  parent_task_id = null,
  root_task_id = id,
  title = 'Task Item',
  description = 'Task description',
  acceptance_json = '[]',
  owner_agent_id = null,
  state = 'Ready',
  version = 1,
  blocking_reason = null,
  current_artifact_id = null,
  required_checks_json = '[]',
  created_by = 'desktop-admin',
  created_at = '2026-01-01T00:00:00.000Z',
  archived_at = null,
} = {}) {
  db.prepare(
    'INSERT INTO tasks ('
    + 'id, project_id, parent_task_id, root_task_id, title, description, acceptance_json, '
    + 'owner_agent_id, state, version, blocking_reason, current_artifact_id, required_checks_json, '
    + 'created_by, created_at, archived_at'
    + ') VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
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
    blocking_reason,
    current_artifact_id,
    required_checks_json,
    created_by,
    created_at,
    archived_at,
  );
  return id;
}

export function seedMessage(db, {
  id = crypto.randomUUID(),
  project_id,
  branch_id,
  author_principal_id = 'desktop-admin',
  author_agent_id = null,
  author_connector_name = null,
  parent_message_id = null,
  reply_to_message_id = null,
  task_id = null,
  kind = 'text',
  body = 'hello',
  interaction_id = null,
  proposal_id = null,
  execution_approval_id = null,
  mentions_json = '[]',
  client_message_id = `cmsg-${id}`,
  created_at = '2026-01-01T00:00:00.000Z',
  context_branch_ids_json = null,
  extension_mentions_json = null,
} = {}) {
  db.prepare(
    'INSERT INTO messages ('
    + 'id, project_id, branch_id, author_principal_id, author_agent_id, author_connector_name, '
    + 'parent_message_id, reply_to_message_id, task_id, kind, body, interaction_id, proposal_id, '
    + 'execution_approval_id, mentions_json, client_message_id, created_at, context_branch_ids_json, extension_mentions_json'
    + ') VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
  ).run(
    id,
    project_id,
    branch_id,
    author_principal_id,
    author_agent_id,
    author_connector_name,
    parent_message_id,
    reply_to_message_id,
    task_id,
    kind,
    body,
    interaction_id,
    proposal_id,
    execution_approval_id,
    mentions_json,
    client_message_id,
    created_at,
    context_branch_ids_json,
    extension_mentions_json,
  );
  return id;
}

export function seedAttachment(db, {
  id = crypto.randomUUID(),
  message_id,
  project_id,
  kind = 'file',
  name = 'notes.txt',
  media_type = 'text/plain',
  byte_size = 128,
  sha256 = '0'.repeat(64),
  width = null,
  height = null,
  storage_ref = `att/${id}`,
  ordinal = 0,
  created_at = '2026-01-01T00:00:00.000Z',
} = {}) {
  const resolvedProjectId = project_id
    ?? db.prepare('SELECT project_id FROM messages WHERE id = ? LIMIT 1').get(message_id)?.project_id;
  db.prepare(
    'INSERT INTO message_attachments '
    + '(id, message_id, project_id, ordinal, kind, name, media_type, byte_size, sha256, storage_ref, width, height, created_at) '
    + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
  ).run(id, message_id, resolvedProjectId, ordinal, kind, name, media_type, byte_size, sha256, storage_ref, width, height, created_at);
  return id;
}

export function seedEvent(db, {
  seq = undefined,
  event_id = crypto.randomUUID(),
  project_id,
  type = 'message.created',
  entity_id = crypto.randomUUID(),
  entity_version = 1,
  payload_json = '{}',
  caused_by_command_id = null,
  created_at = '2026-01-01T00:00:00.000Z',
} = {}) {
  if (seq !== undefined && seq !== null) {
    db.prepare(
      'INSERT INTO events (seq, event_id, project_id, type, entity_id, entity_version, payload_json, caused_by_command_id, created_at) '
      + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)',
    ).run(seq, event_id, project_id, type, entity_id, entity_version, payload_json, caused_by_command_id, created_at);
    return seq;
  }
  const info = db
    .prepare(
      'INSERT INTO events (event_id, project_id, type, entity_id, entity_version, payload_json, caused_by_command_id, created_at) '
      + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?)',
    )
    .run(event_id, project_id, type, entity_id, entity_version, payload_json, caused_by_command_id, created_at);
  return Number(info.lastInsertRowid);
}

export function seedRun(db, {
  id = crypto.randomUUID(),
  task_id,
  agent_id,
  reporter_connector_id = null,
  attempt_number = 1,
  execution_state = 'Running',
  started_at = '2026-01-01T00:00:00.000Z',
  ended_at = null,
} = {}) {
  const resolvedConnectorId = reporter_connector_id
    ?? db.prepare('SELECT id FROM connectors WHERE agent_id = ? LIMIT 1').get(agent_id)?.id;
  db.prepare(
    'INSERT INTO runs (id, task_id, agent_id, reporter_connector_id, attempt_number, execution_state, started_at, ended_at) '
    + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?)',
  ).run(id, task_id, agent_id, resolvedConnectorId, attempt_number, execution_state, started_at, ended_at);
  return id;
}
