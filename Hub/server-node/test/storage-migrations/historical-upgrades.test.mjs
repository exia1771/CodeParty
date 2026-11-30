import assert from 'node:assert/strict';
import crypto from 'node:crypto';
import test from 'node:test';
import { DatabaseSync } from 'node:sqlite';
import {
  EMPTY_GUID,
  EXPECTED_TABLE_NAMES,
  LATEST_MIGRATION_ID,
  MIGRATIONS,
  MIGRATIONS_HISTORY_TABLE,
  applyMigrations,
  getAppliedMigrations,
  initializeStorageDatabase,
  isStorageReady,
  listUserTables,
} from '../../src/storage/migrations/index.mjs';

const UUID_V4_RE = /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/;

function createSyntheticDbAt(migrationId) {
  const db = new DatabaseSync(':memory:');
  db.exec('PRAGMA foreign_keys = ON;');
  applyMigrations(db, { targetMigrationId: migrationId });
  return db;
}

test('all 54 historical migration checkpoints upgrade cleanly to latest 55', () => {
  for (let idx = 0; idx < MIGRATIONS.length - 1; idx += 1) {
    const startMigration = MIGRATIONS[idx];
    const db = createSyntheticDbAt(startMigration.id);
    try {
      const before = getAppliedMigrations(db);
      assert.equal(before.applied.length, startMigration.ordinal);

      const initResult = initializeStorageDatabase(db, { verifyForeignKeys: true });
      assert.equal(initResult.migration.alreadyAppliedCount, startMigration.ordinal);
      assert.equal(initResult.migration.appliedNow.length, MIGRATIONS.length - startMigration.ordinal);
      assert.equal(initResult.migration.latestAppliedId, LATEST_MIGRATION_ID);

      const readiness = isStorageReady(db);
      assert.equal(readiness.ready, true, `Failed readiness upgrading from ${startMigration.id}`);
      assert.deepEqual(
        listUserTables(db).filter((n) => n !== MIGRATIONS_HISTORY_TABLE),
        [...EXPECTED_TABLE_NAMES],
      );
    } finally {
      db.close();
    }
  }
});

test('002_AddProjectMembers & 003_AddAutomaticParticipation enroll active teammates and assign distinct membership_ids', () => {
  const db = createSyntheticDbAt('20261021115849_InitialCreate');
  try {
    const teamId = crypto.randomUUID();
    const projectId = crypto.randomUUID();
    const activeA = crypto.randomUUID();
    const activeB = crypto.randomUUID();
    const archivedAgent = crypto.randomUUID();

    db.prepare('INSERT INTO teams (id, name, created_at) VALUES (?, ?, ?);')
      .run(teamId, 'Team', '2026-10-21T08:00:00.000Z');
    const insertAgent = db.prepare(
      'INSERT INTO agents (id, team_id, name, role, responsibilities, avatar_ref, permissions_json, archived, version) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?);',
    );
    insertAgent.run(activeA, teamId, 'Alpha', 'developer', '', null, '["messages.send"]', 0, 1);
    insertAgent.run(activeB, teamId, 'Beta', 'reviewer', '', null, '["reviews.submit"]', 0, 1);
    insertAgent.run(archivedAgent, teamId, 'Old', 'developer', '', null, '[]', 1, 1);
    db.prepare(
      'INSERT INTO projects (id, team_id, name, repository, default_branch, dispatch_paused, version, created_at) VALUES (?, ?, ?, ?, ?, ?, ?, ?);',
    ).run(projectId, teamId, 'Group', null, 'main', 0, 1, '2026-10-21T08:00:00.000Z');

    initializeStorageDatabase(db, { verifyForeignKeys: true });

    const members = db
      .prepare('SELECT agent_id, membership_id FROM project_members ORDER BY agent_id;')
      .all();
    assert.equal(members.length, 2);
    assert.deepEqual(members.map((m) => m.agent_id).sort(), [activeA, activeB].sort());
    const ids = members.map((m) => m.membership_id);
    assert.equal(new Set(ids).size, 2);
    for (const id of ids) {
      assert.match(id, UUID_V4_RE);
      assert.notEqual(id, EMPTY_GUID);
    }
  } finally {
    db.close();
  }
});

test('upgrading from 20261021154815_AddProjectMembers assigns unique membership_ids and StorageInitializer backfills empty GUID rows', () => {
  const db = createSyntheticDbAt('20261021154815_AddProjectMembers');
  try {
    const projectId = crypto.randomUUID();
    const first = crypto.randomUUID();
    const second = crypto.randomUUID();
    db.exec('PRAGMA foreign_keys = OFF;');
    db.prepare(
      'INSERT INTO project_members (project_id, agent_id, joined_at, added_by_principal_id) VALUES (?, ?, ?, ?), (?, ?, ?, ?);',
    ).run(
      projectId, first, '2026-10-21T18:17:03.895Z', 'migration',
      projectId, second, '2026-10-21T18:17:03.895Z', 'migration',
    );
    db.exec('PRAGMA foreign_keys = ON;');

    initializeStorageDatabase(db);

    const ids = db.prepare('SELECT membership_id FROM project_members;').all().map((r) => r.membership_id);
    assert.equal(ids.length, 2);
    assert.equal(new Set(ids).size, 2);
    for (const id of ids) {
      assert.match(id, UUID_V4_RE);
    }

    // Also verify StorageInitializer fallback for any row still carrying Guid.Empty.
    const third = crypto.randomUUID();
    db.exec('PRAGMA foreign_keys = OFF;');
    db.prepare(
      'INSERT INTO project_members (project_id, agent_id, membership_id, joined_at, added_by_principal_id) VALUES (?, ?, ?, ?, ?);',
    ).run(projectId, third, EMPTY_GUID, '2026-10-22T00:00:00.000Z', 'legacy');
    db.exec('PRAGMA foreign_keys = ON;');

    const secondInit = initializeStorageDatabase(db);
    assert.equal(secondInit.backfill.updatedMemberships, 1);
    const repaired = db
      .prepare('SELECT membership_id FROM project_members WHERE agent_id = ?;')
      .get(third);
    assert.match(repaired.membership_id, UUID_V4_RE);
  } finally {
    db.close();
  }
});

test('upgrading through 006_AddFreeCollaboration preserves group policies, self_review flags, reply_to_message_id, and artifact fields', () => {
  const db = createSyntheticDbAt('20261022123324_AddDirectConversations');
  try {
    const teamId = crypto.randomUUID();
    const groupId = crypto.randomUUID();
    const directId = crypto.randomUUID();
    const authorId = crypto.randomUUID();
    const reviewerId = crypto.randomUUID();
    const connectorId = crypto.randomUUID();
    const taskId = crypto.randomUUID();
    const runId = crypto.randomUUID();
    const artifactId = crypto.randomUUID();
    const selfReviewId = crypto.randomUUID();
    const otherReviewId = crypto.randomUUID();
    const rootMsgId = crypto.randomUUID();
    const replyMsgId = crypto.randomUUID();

    db.prepare('INSERT INTO teams (id, name, created_at) VALUES (?, ?, ?);').run(teamId, 'Team', '2026-10-22T08:00:00.000Z');
    db.prepare(
      'INSERT INTO agents (id, team_id, name, role, responsibilities, avatar_ref, permissions_json, archived, version) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?), (?, ?, ?, ?, ?, ?, ?, ?, ?);',
    ).run(
      authorId, teamId, 'Author', 'developer', '', null, '["runs.execute"]', 0, 1,
      reviewerId, teamId, 'Reviewer', 'reviewer', '', null, '["reviews.submit"]', 0, 1,
    );
    db.prepare(
      'INSERT INTO connectors (id, agent_id, project_allowlist_json, entry_type, capabilities_json) VALUES (?, ?, ?, ?, ?);',
    ).run(connectorId, authorId, '[]', 'acp', '[]');
    db.prepare(
      'INSERT INTO projects (id, team_id, name, repository, default_branch, dispatch_paused, version, created_at, conversation_kind, direct_agent_id) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?), (?, ?, ?, ?, ?, ?, ?, ?, ?, ?);',
    ).run(
      groupId, teamId, 'Old group', null, 'main', 0, 3, '2026-10-22T08:00:00.000Z', 'group', null,
      directId, teamId, 'Direct', null, null, 0, 1, '2026-10-22T08:01:00.000Z', 'direct', authorId,
    );
    db.prepare(
      'INSERT INTO tasks (id, project_id, parent_task_id, root_task_id, title, description, acceptance_json, owner_agent_id, state, version, blocking_reason, current_artifact_id, required_checks_json, created_by, created_at) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?);',
    ).run(taskId, groupId, null, taskId, 'Old task', '', '["Done"]', authorId, 'InReview', 5, null, artifactId, '[]', 'admin', '2026-10-22T08:00:00.000Z');
    db.prepare(
      'INSERT INTO runs (id, task_id, agent_id, reporter_connector_id, attempt_number, execution_state, external_reference, resource_id, base_artifact_id, confirmation_source, started_at, ended_at, public_summary) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?);',
    ).run(runId, taskId, authorId, connectorId, 1, 'Succeeded', null, null, null, 'Harness', null, null, null);
    db.prepare(
      'INSERT INTO artifacts (id, task_id, run_id, revision_digest, base_revision, repository, location, evidence_json, created_at) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?);',
    ).run(artifactId, taskId, runId, 'rev-1', 'base-1', null, 'workspace://old', '[]', '2026-10-22T08:00:00.000Z');
    db.prepare(
      'INSERT INTO reviews (id, task_id, artifact_id, reviewer_agent_id, state, verdict, findings_json, version, created_at, submitted_at) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?), (?, ?, ?, ?, ?, ?, ?, ?, ?, ?);',
    ).run(
      selfReviewId, taskId, artifactId, authorId, 'Approved', 'Approve', '[]', 2, '2026-10-22T08:00:00.000Z', '2026-10-22T08:01:00.000Z',
      otherReviewId, taskId, artifactId, reviewerId, 'Pending', null, '[]', 1, '2026-10-22T08:02:00.000Z', null,
    );
    db.prepare(
      'INSERT INTO messages (id, project_id, author_principal_id, author_agent_id, parent_message_id, task_id, kind, body, mentions_json, client_message_id, created_at, reply_to_message_id) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?), (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?);',
    ).run(
      rootMsgId, groupId, 'admin', null, null, null, 'text', 'root', '[]', 'c1', '2026-10-22T08:00:00.000Z', null,
      replyMsgId, groupId, 'admin', null, rootMsgId, null, 'text', 'reply', '[]', 'c2', '2026-10-22T08:01:00.000Z', rootMsgId,
    );

    initializeStorageDatabase(db);

    const group = db.prepare('SELECT execution_approval, review_policy, version FROM projects WHERE id = ?;').get(groupId);
    assert.equal(group.execution_approval, 'not_required');
    assert.equal(group.review_policy, 'independent');
    assert.equal(group.version, 3);

    const direct = db.prepare('SELECT review_policy FROM projects WHERE id = ?;').get(directId);
    assert.equal(direct.review_policy, 'flexible');

    const selfRev = db.prepare('SELECT self_review FROM reviews WHERE id = ?;').get(selfReviewId);
    const otherRev = db.prepare('SELECT self_review FROM reviews WHERE id = ?;').get(otherReviewId);
    assert.equal(selfRev.self_review, 1);
    assert.equal(otherRev.self_review, 0);

    const artifact = db.prepare('SELECT summary, open_items_json, revision_digest FROM artifacts WHERE id = ?;').get(artifactId);
    assert.equal(artifact.summary, null);
    assert.equal(artifact.open_items_json, '[]');
    assert.equal(artifact.revision_digest, 'rev-1');

    // Legacy reply migrated before AddDirectConversations also gets reply_to_message_id if added at InitialCreate->latest.
    const reply = db.prepare('SELECT reply_to_message_id FROM messages WHERE id = ?;').get(replyMsgId);
    assert.equal(reply.reply_to_message_id, rootMsgId);
  } finally {
    db.close();
  }
});

test('upgrading from 20261023130742_AddConnectorSecrets drops connector_secrets, keeps connectors, and enforces receiver_credentials uniqueness', () => {
  const db = createSyntheticDbAt('20261023130742_AddConnectorSecrets');
  try {
    const teamId = crypto.randomUUID();
    const agentId = crypto.randomUUID();
    const connectorId = crypto.randomUUID();

    db.prepare('INSERT INTO teams (id, name, created_at) VALUES (?, ?, ?);').run(teamId, 'Team', '2026-10-23T08:00:00.000Z');
    db.prepare(
      'INSERT INTO agents (id, team_id, name, role, responsibilities, avatar_ref, permissions_json, archived, version) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?);',
    ).run(agentId, teamId, 'Friend', 'developer', '', null, '["runs.execute"]', 0, 1);
    db.prepare(
      'INSERT INTO connectors (id, agent_id, project_allowlist_json, entry_type, capabilities_json, harness_name, harness_version, last_seen_at, revoked_at) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?);',
    ).run(connectorId, agentId, '[]', 'acp', '[]', 'DeepSeek Harness', '0.2', null, null);
    db.prepare(
      'INSERT INTO connector_secrets (connector_id, name, ciphertext, created_at, updated_at, last_read_at) VALUES (?, ?, zeroblob(64), ?, ?, NULL);',
    ).run(connectorId, 'DEEPSEEK_API_KEY', '2026-10-23T08:00:00.000Z', '2026-10-23T08:00:00.000Z');

    initializeStorageDatabase(db, { verifyForeignKeys: true });

    const tables = listUserTables(db);
    assert.equal(tables.includes('connector_secrets'), false);
    assert.equal(tables.includes('receiver_credentials'), true);
    assert.equal(tables.includes('discovered_receivers'), true);

    const connector = db.prepare('SELECT harness_name, revoked_at FROM connectors WHERE id = ?;').get(connectorId);
    assert.equal(connector.harness_name, 'DeepSeek Harness');
    assert.equal(connector.revoked_at, null);

    const digest = 'a'.repeat(64);
    db.prepare(
      'INSERT INTO receiver_credentials (id, team_id, label, token_digest, created_at) VALUES (?, ?, ?, ?, ?);',
    ).run(crypto.randomUUID(), teamId, 'PC 1', digest, '2026-12-01T00:00:00.000Z');
    assert.throws(
      () => db.prepare(
        'INSERT INTO receiver_credentials (id, team_id, label, token_digest, created_at) VALUES (?, ?, ?, ?, ?);',
      ).run(crypto.randomUUID(), teamId, 'PC 2', digest, '2026-12-01T00:00:00.000Z'),
      /UNIQUE constraint failed/i,
    );
  } finally {
    db.close();
  }
});

test('upgrading from 20261023175846_AddReceiverDiscovery keeps archive/pin/hidden NULL and preserves direct conversation uniqueness', () => {
  const db = createSyntheticDbAt('20261023175846_AddReceiverDiscovery');
  try {
    const teamId = crypto.randomUUID();
    const agentId = crypto.randomUUID();
    const groupId = crypto.randomUUID();
    const directId = crypto.randomUUID();

    db.prepare('INSERT INTO teams (id, name, created_at) VALUES (?, ?, ?);').run(teamId, 'Team', '2026-10-24T08:00:00.000Z');
    db.prepare(
      'INSERT INTO agents (id, team_id, name, role, responsibilities, avatar_ref, permissions_json, archived, version) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?);',
    ).run(agentId, teamId, 'Friend', 'developer', '', null, '["messages.send"]', 0, 1);
    db.prepare(
      'INSERT INTO projects (id, team_id, name, repository, default_branch, dispatch_paused, version, created_at, conversation_kind, direct_agent_id, execution_approval, review_policy) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?), (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?);',
    ).run(
      groupId, teamId, 'Old group', null, 'main', 0, 4, '2026-10-24T08:00:00.000Z', 'group', null, 'not_required', 'flexible',
      directId, teamId, 'Friend', null, null, 0, 1, '2026-10-24T08:01:00.000Z', 'direct', agentId, 'not_required', 'flexible',
    );

    initializeStorageDatabase(db, { verifyForeignKeys: true });

    const rows = db.prepare('SELECT id, archived_at, pinned_at, hidden_at, version FROM projects;').all();
    for (const row of rows) {
      assert.equal(row.archived_at, null);
      assert.equal(row.pinned_at, null);
      assert.equal(row.hidden_at, null);
    }
    assert.equal(rows.find((r) => r.id === groupId).version, 4);

    assert.throws(
      () => db.prepare(
        'INSERT INTO projects (id, team_id, name, dispatch_paused, version, created_at, conversation_kind, direct_agent_id, execution_approval, review_policy, active_branch_id, branch_revision) VALUES (?, ?, ?, 0, 1, ?, ?, ?, ?, ?, ?, 1);',
      ).run(crypto.randomUUID(), teamId, 'Duplicate DM', '2026-12-01T00:00:00.000Z', 'direct', agentId, 'not_required', 'flexible', crypto.randomUUID()),
      /UNIQUE constraint failed/i,
    );
  } finally {
    db.close();
  }
});

test('upgrading from 20261024053558_AddTeamRoles converts customized built-in roles, clears default built-in roles, preserves permissions, and enables show_thoughts', () => {
  const db = createSyntheticDbAt('20261024045119_AddProjectArchiveAndPin');
  try {
    const firstTeam = crypto.randomUUID();
    const secondTeam = crypto.randomUUID();
    const customAgent = crypto.randomUUID();
    const defaultAgent = crypto.randomUUID();

    db.prepare('INSERT INTO teams (id, name, created_at) VALUES (?, ?, ?), (?, ?, ?);')
      .run(firstTeam, 'First', '2026-10-24T08:00:00.000Z', secondTeam, 'Second', '2026-10-24T09:00:00.000Z');
    db.prepare(
      'INSERT INTO agents (id, team_id, name, role, responsibilities, avatar_ref, permissions_json, archived, version) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?), (?, ?, ?, ?, ?, ?, ?, ?, ?);',
    ).run(
      customAgent, firstTeam, 'CustomHolder', 'reviewer', 'old preference', null, '["messages.send","reviews.submit"]', 0, 3,
      defaultAgent, secondTeam, 'DefaultHolder', 'developer', '', null, '["messages.send","runs.execute"]', 0, 2,
    );

    // Advance specifically to AddTeamRoles so built-in roles are seeded, then customize one role.
    applyMigrations(db, { targetMigrationId: '20261024053558_AddTeamRoles' });
    db.prepare("UPDATE team_roles SET display_name = '旧评审', prompt = '保留这段提示词' WHERE team_id = ? AND role_key = 'reviewer';")
      .run(firstTeam);

    initializeStorageDatabase(db, { verifyForeignKeys: true });

    const roles = db.prepare('SELECT team_id, role_key, display_name, prompt, permissions FROM team_roles;').all();
    assert.equal(roles.some((r) => ['lead', 'developer', 'reviewer'].includes(r.role_key)), false);
    assert.equal(roles.some((r) => r.team_id === secondTeam), false);
    assert.equal(roles.length, 1);

    const kept = roles[0];
    assert.equal(kept.team_id, firstTeam);
    assert.ok(kept.role_key.startsWith('custom-'));
    assert.equal(kept.display_name, '旧评审');
    assert.equal(kept.prompt, '保留这段提示词');
    assert.equal(kept.permissions, '["messages.send","reviews.submit"]');

    const cols = db.prepare('PRAGMA table_info("team_roles");').all().map((c) => c.name);
    assert.equal(cols.includes('built_in'), false);
    assert.equal(cols.includes('permission_preset'), false);
    assert.equal(cols.includes('permissions'), true);

    const a1 = db.prepare('SELECT role, permissions_json, version, show_thoughts FROM agents WHERE id = ?;').get(customAgent);
    assert.equal(a1.role, kept.role_key);
    assert.equal(a1.permissions_json, '["messages.send","reviews.submit"]');
    assert.equal(a1.version, 3);
    assert.equal(a1.show_thoughts, 1);

    const a2 = db.prepare('SELECT role, permissions_json, version, show_thoughts FROM agents WHERE id = ?;').get(defaultAgent);
    assert.equal(a2.role, '');
    assert.equal(a2.permissions_json, '["messages.send","runs.execute"]');
    assert.equal(a2.version, 2);
    assert.equal(a2.show_thoughts, 1);

    // Unique display_name per team index survives the table rebuild.
    assert.throws(
      () => db.prepare(
        'INSERT INTO team_roles (team_id, role_key, display_name, prompt, permissions, version, created_at, updated_at) VALUES (?, ?, ?, ?, ?, 1, ?, ?);',
      ).run(firstTeam, 'custom-0000abcd', '旧评审', '', '["messages.send"]', '2026-12-01T00:00:00.000Z', '2026-12-01T00:00:00.000Z'),
      /UNIQUE constraint failed/i,
    );
  } finally {
    db.close();
  }
});

test('upgrading from 20261025060702_AddMessageAttachments & 20261031063206_AddInteractionOperationApprovals preserves defaults and ambient notification setting', () => {
  const db = createSyntheticDbAt('20261025060702_AddMessageAttachments');
  try {
    db.exec('PRAGMA foreign_keys = OFF;');
    db.prepare(
      'INSERT INTO project_members (project_id, agent_id, membership_id, participation_connector_id, joined_at, added_by_principal_id) VALUES (?, ?, ?, NULL, ?, ?);',
    ).run(crypto.randomUUID(), crypto.randomUUID(), crypto.randomUUID(), '2026-10-29T00:00:00.000Z', 'migration');
    db.exec('PRAGMA foreign_keys = ON;');

    initializeStorageDatabase(db);
    const member = db
      .prepare('SELECT session_generation, history_after_event_seq, session_request_id, requested_workspace, workspace_receipt_json FROM project_members;')
      .get();
    assert.equal(member.session_generation, 0);
    assert.equal(member.history_after_event_seq, 0);
    assert.equal(member.session_request_id, null);
    assert.equal(member.requested_workspace, null);
    assert.equal(member.workspace_receipt_json, null);
  } finally {
    db.close();
  }

  const db2 = createSyntheticDbAt('20261031063206_AddInteractionOperationApprovals');
  try {
    db2.exec('PRAGMA foreign_keys = OFF;');
    db2.prepare(
      'INSERT INTO projects (id, team_id, name, repository, default_branch, dispatch_paused, version, created_at, conversation_kind, direct_agent_id, execution_approval, review_policy) VALUES (?, ?, ?, NULL, ?, 0, 7, ?, ?, NULL, ?, ?);',
    ).run(crypto.randomUUID(), crypto.randomUUID(), 'Old group', 'main', '2026-10-31T00:00:00.000Z', 'group', 'not_required', 'flexible');
    db2.exec('PRAGMA foreign_keys = ON;');

    initializeStorageDatabase(db2);
    const proj = db2.prepare('SELECT notify_unmentioned_members, version FROM projects;').get();
    assert.equal(proj.notify_unmentioned_members, 0);
    assert.equal(proj.version, 7);
    const branch = db2.prepare('SELECT notify_unmentioned_members FROM conversation_branches;').get();
    assert.equal(branch.notify_unmentioned_members, 0);
  } finally {
    db2.close();
  }
});

test('upgrading from 20261103142045_AddReceiverWork backfills initial branches, message counts, receiver_work, and StorageInitializer auto_title', () => {
  const db = createSyntheticDbAt('20261103142045_AddReceiverWork');
  try {
    const groupId = crypto.randomUUID();
    const emptyId = crypto.randomUUID();
    const rootMsgId = crypto.randomUUID();
    const cardMsgId = crypto.randomUUID();
    const replyMsgId = crypto.randomUUID();
    const teamId = crypto.randomUUID();
    const agentId = crypto.randomUUID();
    const membershipId = crypto.randomUUID();
    const connectorId = crypto.randomUUID();

    db.exec('PRAGMA foreign_keys = OFF;');
    db.prepare(
      'INSERT INTO projects (id, team_id, name, repository, default_branch, dispatch_paused, version, created_at, conversation_kind, direct_agent_id, execution_approval, review_policy) VALUES (?, ?, ?, NULL, ?, 0, 4, ?, ?, NULL, ?, ?), (?, ?, ?, NULL, ?, 0, 1, ?, ?, NULL, ?, ?);',
    ).run(
      groupId, teamId, 'Old group', 'main', '2026-11-01T08:00:00.000Z', 'group', 'not_required', 'flexible',
      emptyId, teamId, 'Old empty', 'main', '2026-11-01T09:00:00.000Z', 'group', 'not_required', 'flexible',
    );
    db.prepare(
      'INSERT INTO messages (id, project_id, author_principal_id, author_agent_id, parent_message_id, reply_to_message_id, task_id, kind, body, mentions_json, client_message_id, created_at) VALUES (?, ?, ?, NULL, NULL, NULL, NULL, ?, ?, ?, ?, ?), (?, ?, ?, NULL, NULL, NULL, NULL, ?, ?, ?, ?, ?), (?, ?, ?, NULL, ?, ?, NULL, ?, ?, ?, ?, ?);',
    ).run(
      cardMsgId, groupId, 'admin', 'proposal', 'Fixed card first', '[]', 'c0', '2026-11-01T08:00:30.000Z',
      rootMsgId, groupId, 'admin', 'text', '   \n  Fixed   old  title  \nmore', '[]', 'c1', '2026-11-01T08:01:00.000Z',
      replyMsgId, groupId, 'admin', rootMsgId, rootMsgId, 'text', 'Fixed reply', '[]', 'c2', '2026-11-01T08:02:00.000Z',
    );
    db.prepare(
      'INSERT INTO receiver_work (project_id, agent_id, membership_id, connector_id, receiver_instance_id, generation, session_key, revision, received_at, snapshot_json) VALUES (?, ?, ?, ?, ?, 1, ?, 1, ?, ?);',
    ).run(groupId, agentId, membershipId, connectorId, crypto.randomUUID(), 'sess-1', '2026-11-01T08:02:00.000Z', '{}');
    db.exec('PRAGMA foreign_keys = ON;');

    const init = initializeStorageDatabase(db);
    assert.equal(init.backfill.updatedBranchTitles, 1);

    const projects = new Map(
      db.prepare('SELECT id, active_branch_id, branch_revision, version, switch_harness_on_branch_view FROM projects;').all()
        .map((r) => [r.id, r]),
    );
    for (const p of projects.values()) {
      assert.equal(p.switch_harness_on_branch_view, 0);
      assert.equal(p.branch_revision, 1);
    }
    assert.equal(projects.get(groupId).version, 4);

    const branches = new Map(
      db.prepare('SELECT * FROM conversation_branches;').all().map((r) => [r.project_id, r]),
    );
    assert.equal(branches.size, 2);

    const initial = branches.get(groupId);
    assert.equal(initial.ordinal, 1);
    assert.equal(initial.message_count, 3);
    assert.equal(initial.last_message_at, '2026-11-01T08:02:00.000Z');
    assert.equal(initial.created_at, '2026-11-01T08:00:00.000Z');
    assert.equal(initial.auto_title, 'Fixed old title');
    assert.equal(projects.get(groupId).active_branch_id, initial.branch_id);
    assert.match(initial.branch_id, UUID_V4_RE);

    const msgBranches = db.prepare('SELECT branch_id FROM messages;').all().map((m) => m.branch_id);
    assert.deepEqual(msgBranches, [initial.branch_id, initial.branch_id, initial.branch_id]);

    const workRow = db.prepare('SELECT branch_id FROM receiver_work;').get();
    assert.equal(workRow.branch_id, initial.branch_id);

    const emptyBranch = branches.get(emptyId);
    assert.equal(emptyBranch.message_count, 0);
    assert.equal(emptyBranch.last_message_at, null);
    assert.equal(emptyBranch.auto_title, null);
    assert.equal(projects.get(emptyId).active_branch_id, emptyBranch.branch_id);
    assert.notEqual(initial.branch_id, emptyBranch.branch_id);
  } finally {
    db.close();
  }
});

test('upgrading from 20261105130849_AddBranchSessions copies notify_unmentioned_members only to live group branches', () => {
  const db = createSyntheticDbAt('20261105130849_AddBranchSessions');
  try {
    const enabled = crypto.randomUUID();
    const disabled = crypto.randomUUID();
    const primary = crypto.randomUUID();
    const second = crypto.randomUUID();
    const deleted = crypto.randomUUID();
    const other = crypto.randomUUID();
    const teamId = crypto.randomUUID();
    const now = '2026-11-05T08:00:00.000Z';

    db.exec('PRAGMA foreign_keys = OFF;');
    db.prepare(
      'INSERT INTO projects (id, team_id, name, dispatch_paused, version, created_at, execution_approval, review_policy, active_branch_id, branch_revision, notify_unmentioned_members) VALUES (?, ?, ?, 0, 7, ?, ?, ?, ?, 4, 1), (?, ?, ?, 0, 1, ?, ?, ?, ?, 1, 0);',
    ).run(
      enabled, teamId, 'Fixed enabled group', now, 'not_required', 'flexible', primary,
      disabled, teamId, 'Fixed disabled group', now, 'not_required', 'flexible', other,
    );
    db.prepare(
      'INSERT INTO conversation_branches (branch_id, project_id, ordinal, created_at, created_by_principal_id, activated_at, message_count, version, deleted_at) VALUES (?, ?, 1, ?, ?, ?, 0, 1, NULL), (?, ?, 2, ?, ?, ?, 0, 1, NULL), (?, ?, 3, ?, ?, ?, 0, 2, ?), (?, ?, 1, ?, ?, ?, 0, 1, NULL);',
    ).run(
      primary, enabled, now, 'test', now,
      second, enabled, now, 'test', now,
      deleted, enabled, now, 'test', now, now,
      other, disabled, now, 'test', now,
    );
    db.exec('PRAGMA foreign_keys = ON;');

    initializeStorageDatabase(db);

    const rows = new Map(
      db.prepare('SELECT branch_id, notify_unmentioned_members, version FROM conversation_branches;').all()
        .map((r) => [r.branch_id, r]),
    );
    assert.equal(rows.get(primary).notify_unmentioned_members, 1);
    assert.equal(rows.get(second).notify_unmentioned_members, 1);
    assert.equal(rows.get(deleted).notify_unmentioned_members, 0);
    assert.equal(rows.get(other).notify_unmentioned_members, 0);
    assert.equal(rows.get(second).version, 1);
    assert.equal(db.prepare('SELECT version FROM projects WHERE id = ?;').get(enabled).version, 7);
  } finally {
    db.close();
  }
});

test('upgrading from 20261108160532_AddProjectAvatar & 20261111120334_AddReceiverEventFailures migrates branch route model settings and permission overrides', () => {
  // 1. BranchRouteModelSettings (from AddProjectAvatar)
  const db = createSyntheticDbAt('20261108160532_AddProjectAvatar');
  try {
    const teamId = crypto.randomUUID();
    const projectId = crypto.randomUUID();
    const activeBranchId = crypto.randomUUID();
    const pinnedBranchId = crypto.randomUUID();
    const devAgentId = crypto.randomUUID();
    const leadAgentId = crypto.randomUUID();
    const devMembershipId = crypto.randomUUID();
    const leadMembershipId = crypto.randomUUID();
    const devConnectorId = crypto.randomUUID();
    const leadConnectorId = crypto.randomUUID();
    const now = '2026-11-08T10:00:00.000Z';

    db.prepare('INSERT INTO teams (id, name, created_at) VALUES (?, ?, ?);').run(teamId, 'Team', now);
    db.prepare(
      'INSERT INTO agents (id, team_id, name, role, responsibilities, permissions_json, archived, version) VALUES (?, ?, ?, ?, ?, ?, 0, 1), (?, ?, ?, ?, ?, ?, 0, 1);',
    ).run(devAgentId, teamId, 'Dev', '', '', '[]', leadAgentId, teamId, 'Lead', '', '', '[]');
    db.prepare(
      'INSERT INTO connectors (id, agent_id, project_allowlist_json, entry_type, capabilities_json) VALUES (?, ?, ?, ?, ?), (?, ?, ?, ?, ?);',
    ).run(devConnectorId, devAgentId, '[]', 'acp', '[]', leadConnectorId, leadAgentId, '[]', 'acp', '[]');
    db.prepare(
      'INSERT INTO projects (id, team_id, name, dispatch_paused, version, created_at, execution_approval, review_policy, active_branch_id, branch_revision) VALUES (?, ?, ?, 0, 1, ?, ?, ?, ?, 2);',
    ).run(projectId, teamId, 'Group', now, 'not_required', 'flexible', activeBranchId);
    db.prepare(
      'INSERT INTO conversation_branches (branch_id, project_id, ordinal, created_at, created_by_principal_id, activated_at, message_count, version) VALUES (?, ?, 1, ?, ?, ?, 0, 1), (?, ?, 2, ?, ?, ?, 0, 1);',
    ).run(activeBranchId, projectId, now, 'admin', now, pinnedBranchId, projectId, now, 'admin', now);
    const overrideJson = '{"model_id":"synthetic-model","reasoning_effort":null}';
    db.prepare(
      'INSERT INTO project_members (project_id, agent_id, membership_id, participation_connector_id, session_branch_id, model_route_revision, model_override_json, joined_at, added_by_principal_id) VALUES (?, ?, ?, ?, ?, 7, ?, ?, ?), (?, ?, ?, ?, NULL, 4, ?, ?, ?);',
    ).run(
      projectId, devAgentId, devMembershipId, devConnectorId, pinnedBranchId, overrideJson, now, 'admin',
      projectId, leadAgentId, leadMembershipId, leadConnectorId, overrideJson, now, 'admin',
    );

    initializeStorageDatabase(db, { verifyForeignKeys: true });

    const settings = db
      .prepare('SELECT membership_id, branch_id, revision, override_json FROM branch_route_model_settings WHERE project_id = ?;')
      .all(projectId);
    assert.equal(settings.length, 2);
    const devSetting = settings.find((s) => s.membership_id === devMembershipId);
    const leadSetting = settings.find((s) => s.membership_id === leadMembershipId);
    assert.equal(devSetting.branch_id, pinnedBranchId);
    assert.equal(devSetting.revision, 7);
    assert.equal(devSetting.override_json, overrideJson);
    assert.equal(leadSetting.branch_id, activeBranchId);
    assert.equal(leadSetting.revision, 4);

    // Check constraint ck_conversation_branches_history_cleared survived rebuild.
    assert.throws(
      () => db.prepare('UPDATE conversation_branches SET history_cleared_after_seq = -1 WHERE branch_id = ?;').run(activeBranchId),
      /CHECK constraint failed/i,
    );

    // Now test BranchPermissionPolicies from 20261111120334_AddReceiverEventFailures.
    const dbPerm = createSyntheticDbAt('20261111120334_AddReceiverEventFailures');
    try {
      dbPerm.prepare('INSERT INTO teams (id, name, created_at) VALUES (?, ?, ?);').run(teamId, 'Team', now);
      dbPerm.prepare(
        'INSERT INTO agents (id, team_id, name, role, responsibilities, permissions_json, archived, version) VALUES (?, ?, ?, ?, ?, ?, 0, 1), (?, ?, ?, ?, ?, ?, 0, 1);',
      ).run(devAgentId, teamId, 'Dev', '', '', '[]', leadAgentId, teamId, 'Lead', '', '', '[]');
      dbPerm.prepare(
        'INSERT INTO connectors (id, agent_id, project_allowlist_json, entry_type, capabilities_json) VALUES (?, ?, ?, ?, ?), (?, ?, ?, ?, ?);',
      ).run(devConnectorId, devAgentId, '[]', 'acp', '[]', leadConnectorId, leadAgentId, '[]', 'acp', '[]');
      dbPerm.prepare(
        'INSERT INTO projects (id, team_id, name, dispatch_paused, version, created_at, execution_approval, review_policy, active_branch_id, branch_revision) VALUES (?, ?, ?, 0, 1, ?, ?, ?, ?, 2);',
      ).run(projectId, teamId, 'Group', now, 'not_required', 'flexible', activeBranchId);
      dbPerm.prepare(
        'INSERT INTO conversation_branches (branch_id, project_id, ordinal, created_at, created_by_principal_id, activated_at, message_count, version) VALUES (?, ?, 1, ?, ?, ?, 0, 1), (?, ?, 2, ?, ?, ?, 0, 1);',
      ).run(activeBranchId, projectId, now, 'admin', now, pinnedBranchId, projectId, now, 'admin', now);
      dbPerm.prepare(
        'INSERT INTO project_members (project_id, agent_id, membership_id, participation_connector_id, session_branch_id, permission_mode, permission_revision, joined_at, added_by_principal_id) VALUES (?, ?, ?, ?, ?, ?, 7, ?, ?), (?, ?, ?, ?, NULL, ?, 4, ?, ?);',
      ).run(
        projectId, devAgentId, devMembershipId, devConnectorId, activeBranchId, 'full_access', now, 'admin',
        projectId, leadAgentId, leadMembershipId, leadConnectorId, 'workspace_write', now, 'admin',
      );
      const reqId = crypto.randomUUID();
      dbPerm.prepare(
        'INSERT INTO branch_sessions (project_id, agent_id, membership_id, branch_id, connector_id, session_generation, session_request_id, history_after_event_seq, opened_at, session_closed_at, session_close_reason, permission_mode, permission_revision) VALUES (?, ?, ?, ?, ?, 3, ?, 19, ?, ?, ?, ?, 2);',
      ).run(projectId, devAgentId, devMembershipId, pinnedBranchId, devConnectorId, reqId, now, now, 'user', 'workspace_write');

      initializeStorageDatabase(dbPerm, { verifyForeignKeys: true });

      const overrides = dbPerm
        .prepare('SELECT branch_id, membership_id, permission_mode FROM branch_permission_overrides WHERE project_id = ?;')
        .all(projectId);
      assert.equal(overrides.length, 3);
      assert.equal(overrides.find((o) => o.branch_id === activeBranchId && o.membership_id === devMembershipId).permission_mode, 'full_access');
      assert.equal(overrides.find((o) => o.branch_id === activeBranchId && o.membership_id === leadMembershipId).permission_mode, 'workspace_write');
      assert.equal(overrides.find((o) => o.branch_id === pinnedBranchId && o.membership_id === devMembershipId).permission_mode, 'workspace_write');

      const session = dbPerm.prepare('SELECT session_generation, session_request_id, history_after_event_seq, session_closed_at FROM branch_sessions WHERE membership_id = ?;').get(devMembershipId);
      assert.equal(session.session_generation, 3);
      assert.equal(session.session_request_id, reqId);
      assert.equal(session.history_after_event_seq, 19);
      assert.equal(session.session_closed_at, now);
    } finally {
      dbPerm.close();
    }
  } finally {
    db.close();
  }
});

test('upgrading from 20261128070000_AddUnifiedExtensions builds KeyVault schema and enforces secret cascade and checks', () => {
  const db = createSyntheticDbAt('20261128070000_AddUnifiedExtensions');
  try {
    const teamId = crypto.randomUUID();
    const mcpId = crypto.randomUUID();
    const now = '2026-11-28T09:00:00.000Z';

    db.prepare('INSERT INTO teams (id, name, created_at) VALUES (?, ?, ?);').run(teamId, 'Team', now);
    db.prepare(
      'INSERT INTO shared_mcps (id, team_id, version, display_name, configuration_json, created_at, updated_at, enabled) VALUES (?, ?, 1, ?, ?, ?, ?, 1);',
    ).run(mcpId, teamId, 'GitHub MCP', '{}', now, now);

    initializeStorageDatabase(db, { verifyForeignKeys: true });

    const entryId = crypto.randomUUID();
    db.prepare(
      `INSERT INTO key_vault_entries (
         id, version, secret_version, display_name, kind, owner_kind, created_by_principal_id,
         allowed_purposes_json, status, has_token, has_api_key, has_username, has_password,
         secret_health, created_at, updated_at, username_hint
       ) VALUES (?, 1, 1, ?, ?, ?, ?, ?, ?, 0, 0, 1, 1, ?, ?, ?, ?);`,
    ).run(entryId, 'Site Login', 'username_password', 'user', 'admin', '["browser.login"]', 'active', 'ok', now, now, 'exia');

    const stored = db.prepare('SELECT category, username_hint FROM key_vault_entries WHERE id = ?;').get(entryId);
    assert.equal(stored.category, 'general');
    assert.equal(stored.username_hint, 'exia');

    db.prepare(
      'INSERT INTO key_vault_secrets (entry_id, field_key, secret_version, ciphertext, updated_at) VALUES (?, ?, 1, ?, ?);',
    ).run(entryId, 'password', 'v1.fake', now);

    assert.throws(
      () => db.prepare(
        'INSERT INTO key_vault_secrets (entry_id, field_key, secret_version, ciphertext, updated_at) VALUES (?, ?, 1, ?, ?);',
      ).run(entryId, 'invalid_field', 'v1.fake', now),
      /CHECK constraint failed/i,
    );

    db.prepare('DELETE FROM key_vault_entries WHERE id = ?;').run(entryId);
    assert.equal(db.prepare('SELECT COUNT(*) AS cnt FROM key_vault_secrets WHERE entry_id = ?;').get(entryId).cnt, 0);
  } finally {
    db.close();
  }
});

test('upgrading from 20261022121319_AddHarnessInteractions backfills reply_to_message_id and cascades message thoughts and attachments', () => {
  const db = createSyntheticDbAt('20261022121319_AddHarnessInteractions');
  try {
    const teamId = crypto.randomUUID();
    const agentId = crypto.randomUUID();
    const projectId = crypto.randomUUID();
    const rootMsgId = crypto.randomUUID();
    const replyMsgId = crypto.randomUUID();
    const now = '2026-10-22T12:20:00.000Z';

    db.prepare('INSERT INTO teams (id, name, created_at) VALUES (?, ?, ?);').run(teamId, 'Team', now);
    db.prepare(
      'INSERT INTO agents (id, team_id, name, role, responsibilities, permissions_json, archived, version) VALUES (?, ?, ?, ?, ?, ?, 0, 1);',
    ).run(agentId, teamId, 'Friend', 'developer', '', '["messages.send"]');
    db.prepare(
      'INSERT INTO projects (id, team_id, name, dispatch_paused, version, created_at) VALUES (?, ?, ?, 0, 1, ?);',
    ).run(projectId, teamId, 'Group', now);
    db.prepare(
      'INSERT INTO messages (id, project_id, author_principal_id, parent_message_id, kind, body, mentions_json, client_message_id, created_at) VALUES (?, ?, ?, NULL, ?, ?, ?, ?, ?), (?, ?, ?, ?, ?, ?, ?, ?, ?);',
    ).run(
      rootMsgId, projectId, 'admin', 'text', 'root', '[]', 'c1', now,
      replyMsgId, projectId, 'admin', rootMsgId, 'text', 'reply', '[]', 'c2', '2026-10-22T12:21:00.000Z',
    );

    initializeStorageDatabase(db, { verifyForeignKeys: true });

    const rootRow = db.prepare('SELECT reply_to_message_id, branch_id FROM messages WHERE id = ?;').get(rootMsgId);
    const replyRow = db.prepare('SELECT reply_to_message_id, branch_id FROM messages WHERE id = ?;').get(replyMsgId);
    assert.equal(rootRow.reply_to_message_id, null);
    assert.equal(replyRow.reply_to_message_id, rootMsgId);
    assert.equal(rootRow.branch_id, replyRow.branch_id);

    // Thoughts and attachments cascade-delete with their parent message, and ordinal uniqueness holds.
    db.prepare(
      'INSERT INTO message_thoughts (message_id, project_id, agent_id, text, chunk_count, truncated, created_at, updated_at) VALUES (?, ?, ?, ?, 1, 0, ?, ?);',
    ).run(replyMsgId, projectId, agentId, 'synthetic thought', now, now);
    const sha = 'a'.repeat(64);
    db.prepare(
      'INSERT INTO message_attachments (id, message_id, project_id, ordinal, kind, name, media_type, byte_size, sha256, storage_ref, width, height, created_at) VALUES (?, ?, ?, 0, ?, ?, ?, 12, ?, ?, 2, 2, ?);',
    ).run(crypto.randomUUID(), replyMsgId, projectId, 'image', 'shot.png', 'image/png', sha, `attachments/${sha}.png`, now);

    assert.throws(
      () => db.prepare(
        'INSERT INTO message_attachments (id, message_id, project_id, ordinal, kind, name, media_type, byte_size, sha256, storage_ref, created_at) VALUES (?, ?, ?, 0, ?, ?, ?, 5, ?, ?, ?);',
      ).run(crypto.randomUUID(), replyMsgId, projectId, 'file', 'dup.txt', 'text/plain', sha, `attachments/${sha}.txt`, now),
      /UNIQUE constraint failed/i,
    );

    db.prepare('DELETE FROM messages WHERE id = ?;').run(replyMsgId);
    assert.equal(db.prepare('SELECT COUNT(*) AS c FROM message_thoughts WHERE message_id = ?;').get(replyMsgId).c, 0);
    assert.equal(db.prepare('SELECT COUNT(*) AS c FROM message_attachments WHERE message_id = ?;').get(replyMsgId).c, 0);
  } finally {
    db.close();
  }
});
