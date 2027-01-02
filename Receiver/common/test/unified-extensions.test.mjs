import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, rm, symlink, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { createHash } from 'node:crypto';
import {
  computeSkillBundleDigest,
  readContentLoadedSkill,
  stageSharedSkillBundle,
  validateRelativeSkillPath,
  validateSkillBundlePayload,
  verifyStagedSkillCache,
} from '../shared-skills.mjs';
import { ExtensionControl } from '../extension-control.mjs';
import {
  OnDemandExtensionManager,
  checkMcpLocalPrerequisites,
  formatExplicitExtensionPrompt,
} from '../on-demand-extensions.mjs';
import {
  clearExtensionTurnStamp,
  consumeExtensionActivationRequests,
  readLocalContext,
  recordExtensionActivationRequest,
  writeExtensionTurnStamp,
} from '../local-collaboration-tools.mjs';
import { skillCacheScopeDir } from '../shared-skills.mjs';

const HUB_ID = '11111111-1111-4111-8111-111111111111';
const CONNECTOR_ID = '22222222-2222-4222-8222-222222222222';
const PROJECT_ID = '33333333-3333-4333-8333-333333333333';
const MEMBERSHIP_ID = '44444444-4444-4444-8444-444444444444';
const INSTANCE_ID = '55555555-5555-4555-8555-555555555555';
const SKILL_ID = '66666666-6666-4666-8666-666666666666';
const MCP_ID = '77777777-7777-4777-8777-777777777777';

const TEAM_ID = '88888888-8888-4888-8888-888888888888';

function buildSkillBundle({ skillId = SKILL_ID, version = 1, enabled = true, files }) {
  const entries = files.map(({ path: relPath, content }) => {
    const bytes = Buffer.from(content, 'utf8');
    return {
      path: relPath,
      sha256: createHash('sha256').update(bytes).digest('hex'),
      byte_size: bytes.length,
      content_base64: bytes.toString('base64'),
    };
  });
  const definition_version = computeSkillBundleDigest(entries);
  const total_bytes = entries.reduce((sum, item) => sum + item.byte_size, 0);
  return {
    skill: {
      skill_id: skillId,
      team_id: TEAM_ID,
      version,
      extension_id: `shared-skill-${skillId.replaceAll('-', '').toLowerCase()}-v${version}`,
      definition_version,
      display_name: 'Deploy Check',
      description: 'Verifies release checklist',
      enabled,
      file_count: entries.length,
      total_bytes,
    },
    files: entries,
  };
}

test('shared-skills rejects traversal, absolute paths, case collisions, missing SKILL.md, and digest tampering', async () => {
  assert.equal(validateRelativeSkillPath('SKILL.md'), 'SKILL.md');
  assert.equal(validateRelativeSkillPath('scripts/check.py'), 'scripts/check.py');
  for (const bad of ['', '../escape.md', 'a/../b.md', '/etc/passwd', 'C:/Windows/win.ini', 'a\\b.md', './SKILL.md', '.',
    'CON', 'con.txt', 'subdir/NUL.md', 'LPT1', 'COM9.json', 'bad<name>.md', 'bad|name.md', 'bad?name.md', 'bad*name.md']) {
    assert.throws(() => validateRelativeSkillPath(bad), { code: 'SHARED_SKILL_INVALID' });
  }

  // Case-insensitive file path collision rejected
  const clash = buildSkillBundle({
    files: [
      { path: 'SKILL.md', content: '# Skill\n' },
      { path: 'Ref/Guide.md', content: 'one' },
      { path: 'ref/guide.md', content: 'two' },
    ],
  });
  assert.throws(() => validateSkillBundlePayload(clash), { code: 'SHARED_SKILL_INVALID' });

  // Case-insensitive parent directory segment spelling conflict rejected (Ref/a.md vs ref/b.md)
  const dirClash = buildSkillBundle({
    files: [
      { path: 'SKILL.md', content: '# Skill\n' },
      { path: 'Ref/a.md', content: 'one' },
      { path: 'ref/b.md', content: 'two' },
    ],
  });
  assert.throws(() => validateSkillBundlePayload(dirClash), { code: 'SHARED_SKILL_INVALID' });

  // Missing SKILL.md rejected
  const missingSkillMd = buildSkillBundle({
    files: [{ path: 'README.md', content: 'nope' }],
  });
  assert.throws(() => validateSkillBundlePayload(missingSkillMd), { code: 'SHARED_SKILL_INVALID' });

  // Digest mismatch rejected
  const tampered = buildSkillBundle({
    files: [{ path: 'SKILL.md', content: '# Legit\n' }],
  });
  tampered.skill.definition_version = '0'.repeat(64);
  assert.throws(() => validateSkillBundlePayload(tampered), { code: 'EXTENSIONS_UNCONFIRMED' });
});

test('shared-skills stages atomically, verifies cache reuse, detects disk tampering and symlinks, and reads content-loaded skill', async t => {
  const stateDir = await mkdtemp(path.join(os.tmpdir(), 'hhx-skill-stage-'));
  t.after(() => rm(stateDir, { recursive: true, force: true }));

  const bundle = buildSkillBundle({
    files: [
      { path: 'SKILL.md', content: '# Deploy Check\nUse scripts/check.sh\n' },
      { path: 'scripts/check.sh', content: '#!/bin/sh\necho ok\n' },
    ],
  });

  const first = await stageSharedSkillBundle({
    stateDir,
    hubInstanceId: HUB_ID,
    connectorId: CONNECTOR_ID,
    bundle,
    expectedSkillId: SKILL_ID,
    expectedVersion: 1,
    expectedDefinitionVersion: bundle.skill.definition_version,
  });
  assert.equal(first.reused, false);
  assert.equal(first.skill.definition_version, bundle.skill.definition_version);

  const second = await stageSharedSkillBundle({
    stateDir,
    hubInstanceId: HUB_ID,
    connectorId: CONNECTOR_ID,
    bundle,
    expectedSkillId: SKILL_ID,
    expectedVersion: 1,
    expectedDefinitionVersion: bundle.skill.definition_version,
  });
  assert.equal(second.reused, true);
  assert.equal(second.skillMdPath, first.skillMdPath);

  const loaded = await readContentLoadedSkill(second);
  assert.match(loaded.body, /Deploy Check/);
  assert.deepEqual(loaded.relativeFiles, ['scripts/check.sh']);

  // Symlink inside cache -> rejected (even before file tampering!)
  await t.test('file symbolic links invalidate a staged skill cache', async linkTest => {
    const linkPath = path.join(first.filesRoot, 'link.md');
    try { await symlink(first.skillMdPath, linkPath, 'file'); }
    catch (error) {
      if (process.platform === 'win32' && error.code === 'EPERM') return linkTest.skip('Windows account cannot create file symbolic links');
      throw error;
    }
    assert.equal(await verifyStagedSkillCache(first.entryDir, bundle.skill.definition_version), null);
    await rm(linkPath, { force: true });
  });
  assert.ok(await verifyStagedSkillCache(first.entryDir, bundle.skill.definition_version));

  // Tamper file on disk -> cache verification must fail
  await writeFile(path.join(first.filesRoot, 'scripts/check.sh'), 'echo tampered\n', 'utf8');
  const cacheRoot = skillCacheScopeDir({ stateDir, hubInstanceId: HUB_ID, connectorId: CONNECTOR_ID });
  assert.equal(await verifyStagedSkillCache(first.entryDir, bundle.skill.definition_version, { cacheRoot }), null);

  // Corrupt cache for same digest safely self-heals on retry without bricking
  const healed = await stageSharedSkillBundle({
    stateDir,
    hubInstanceId: HUB_ID,
    connectorId: CONNECTOR_ID,
    bundle,
    expectedSkillId: SKILL_ID,
    expectedVersion: 1,
    expectedDefinitionVersion: bundle.skill.definition_version,
  });
  assert.equal(healed.reused, false);
  assert.ok(await verifyStagedSkillCache(healed.entryDir, bundle.skill.definition_version, { cacheRoot }));

  // Parent directory symlink under cacheRoot -> rejected
  const outside = await mkdtemp(path.join(os.tmpdir(), 'hhx-outside-'));
  t.after(() => rm(outside, { recursive: true, force: true }));
  const skillParent = path.dirname(first.entryDir);
  await rm(skillParent, { recursive: true, force: true });
  await symlink(outside, skillParent, process.platform === 'win32' ? 'junction' : 'dir');
  assert.equal(await verifyStagedSkillCache(first.entryDir, bundle.skill.definition_version, { cacheRoot }), null);
});

test('on-demand extension manager keeps zero-eager on sync, separates machine cache from per-session registration, enforces prerequisites, and winds down disabled extensions', async t => {
  const stateDir = await mkdtemp(path.join(os.tmpdir(), 'hhx-ondemand-'));
  t.after(() => rm(stateDir, { recursive: true, force: true }));

  const bundle = buildSkillBundle({
    files: [
      { path: 'SKILL.md', content: '# Release Skill\nRun verification.\n' },
      { path: 'templates/notes.md', content: 'Notes\n' },
    ],
  });

  let mcpEnabled = true;
  let skillEnabled = true;
  let bundleFetches = 0;
  const fakeHub = {
    async post(url, payload) {
      assert.equal(url, '/api/v1/receiver-extensions/sync');
      assert.equal(payload.include_unified_extensions, true);
      return {
        receiver_instance_id: payload.receiver_instance_id,
        catalog: payload.catalog,
        connector_id: CONNECTOR_ID,
        online: true,
        shared_mcp: [{
          mcp_id: MCP_ID,
          team_id: TEAM_ID,
          version: 2,
          extension_id: `shared-mcp-${MCP_ID.replaceAll('-', '')}-v2`,
          display_name: 'Docs MCP',
          description: 'Searches docs',
          enabled: mcpEnabled,
          definition_version: 'a'.repeat(64),
          mcp: {
            transport: 'stdio',
            args: ['--stdio'],
            env: { API_TOKEN: 'MY_DOCS_TOKEN' },
          },
        }],
        shared_skills: [{
          ...bundle.skill,
          enabled: skillEnabled,
        }],
      };
    },
    async get(url) {
      assert.match(url, new RegExp(`/api/v1/receiver-shared-skills/${SKILL_ID}/bundle`));
      bundleFetches += 1;
      return bundle;
    },
  };

  let currentEnv = {};
  const control = new ExtensionControl([], {
    exclusive: true,
    bindings: { [MCP_ID]: '/usr/bin/fake-docs-mcp' },
  });
  control.configure(true, 'hub-scope', true, true, true);
  await control.sync({ hub: fakeHub, instanceId: INSTANCE_ID, renew: async () => true });

  // Zero-eager: syncing catalog must NOT fetch skill bundles or mount anything
  assert.equal(bundleFetches, 0);

  const manager = new OnDemandExtensionManager({
    extensions: control,
    stateDir,
    env: () => currentEnv,
  });

  // Directory metadata contains lightweight info only (no secrets, no command path, no SKILL.md body)
  const dirText = manager.formatDirectoryMetadata('session-a');
  assert.match(dirText, /Docs MCP/);
  assert.match(dirText, /Deploy Check/);
  assert.doesNotMatch(dirText, /fake-docs-mcp/);
  assert.doesNotMatch(dirText, /Run verification/);
  // Idempotent on same thread with unchanged catalog
  assert.equal(manager.formatDirectoryMetadata('session-a'), null);

  // Missing secret env fails explicitly without calling applyNativeSelection
  let nativeApplies = [];
  const missingSecret = await manager.prepareForMessage({
    threadId: 'session-a',
    mentions: [{ kind: 'mcp', id: MCP_ID, version: 2 }],
    hub: fakeHub,
    instanceId: INSTANCE_ID,
    hubInstanceId: HUB_ID,
    connectorId: CONNECTOR_ID,
    nativeSupported: true,
    applyNativeSelection: async sel => { nativeApplies.push(sel); },
  });
  assert.equal(missingSecret.ok, true);
  assert.equal(missingSecret.results[0].status, 'failed');
  assert.equal(missingSecret.results[0].code, 'missing_secret');
  assert.equal(nativeApplies.length, 0);

  // Provide secret -> explicit @mcp + @skill mounts natively in session-a
  currentEnv = { MY_DOCS_TOKEN: 'secret-value-123' };
  const firstMount = await manager.prepareForMessage({
    threadId: 'session-a',
    mentions: [
      { kind: 'mcp', id: MCP_ID, version: 2 },
      { kind: 'skill', id: SKILL_ID, version: 1 },
    ],
    hub: fakeHub,
    instanceId: INSTANCE_ID,
    hubInstanceId: HUB_ID,
    connectorId: CONNECTOR_ID,
    nativeSupported: true,
    applyNativeSelection: async sel => { nativeApplies.push(sel); },
  });
  assert.equal(firstMount.ok, true);
  assert.equal(bundleFetches, 1);
  assert.equal(nativeApplies.length, 1);
  assert.equal(firstMount.results[0].status, 'registered');
  assert.equal(firstMount.results[1].status, 'registered');

  // Re-mentioning in SAME session-a is idempotent: no reinstall, no re-mount
  const sameSession = await manager.prepareForMessage({
    threadId: 'session-a',
    mentions: [
      { kind: 'mcp', id: MCP_ID, version: 2 },
      { kind: 'skill', id: SKILL_ID, version: 1 },
    ],
    hub: fakeHub,
    instanceId: INSTANCE_ID,
    hubInstanceId: HUB_ID,
    connectorId: CONNECTOR_ID,
    nativeSupported: true,
    applyNativeSelection: async sel => { nativeApplies.push(sel); },
  });
  assert.equal(sameSession.nativeUpdated, false);
  assert.equal(nativeApplies.length, 1);
  assert.equal(bundleFetches, 1);
  assert.equal(sameSession.results[0].reusedSession, true);

  // NEW session-b: reuses machine cache (no extra bundle fetch), MUST call applyNativeSelection to register!
  const newSession = await manager.prepareForMessage({
    threadId: 'session-b',
    mentions: [
      { kind: 'mcp', id: MCP_ID, version: 2 },
      { kind: 'skill', id: SKILL_ID, version: 1 },
    ],
    hub: fakeHub,
    instanceId: INSTANCE_ID,
    hubInstanceId: HUB_ID,
    connectorId: CONNECTOR_ID,
    nativeSupported: true,
    applyNativeSelection: async sel => { nativeApplies.push(sel); },
  });
  assert.equal(newSession.ok, true);
  assert.equal(newSession.nativeUpdated, true);
  assert.equal(bundleFetches, 1);
  assert.equal(nativeApplies.length, 2);
  assert.equal(newSession.results[0].reusedCache, true);
  assert.equal(newSession.results[1].reusedCache, true);

  // Disable MCP -> active background task defers safely without killing tasks
  mcpEnabled = false;
  await control.sync({ hub: fakeHub, instanceId: INSTANCE_ID, renew: async () => true });
  const deferred = await manager.prepareForMessage({
    threadId: 'session-a',
    mentions: [],
    hub: fakeHub,
    instanceId: INSTANCE_ID,
    hubInstanceId: HUB_ID,
    connectorId: CONNECTOR_ID,
    nativeSupported: true,
    canReconfigureSafely: () => ({ ok: false, code: 'busy_background_tasks', reason: 'background task running' }),
    applyNativeSelection: async sel => { nativeApplies.push(sel); },
  });
  assert.equal(deferred.ok, false);
  assert.equal(deferred.deferred, true);
  assert.equal(nativeApplies.length, 2);

  // Once safe boundary arrives, disabled MCP is removed BEFORE next new turn
  const windDown = await manager.prepareForMessage({
    threadId: 'session-a',
    mentions: [],
    hub: fakeHub,
    instanceId: INSTANCE_ID,
    hubInstanceId: HUB_ID,
    connectorId: CONNECTOR_ID,
    nativeSupported: true,
    applyNativeSelection: async sel => { nativeApplies.push(sel); },
  });
  assert.equal(windDown.ok, true);
  assert.equal(windDown.nativeUpdated, true);
  assert.equal(windDown.removed.length, 1);
  assert.equal(windDown.removed[0].id, MCP_ID);
  assert.equal(nativeApplies.length, 3);
  assert.equal(nativeApplies[2].mountedEntries.length, 1);
  assert.equal(nativeApplies[2].mountedEntries[0].kind, 'skill');

  // Antigravity content-loaded Skill is explicitly marked NOT native registration
  const agyPrep = await manager.prepareForMessage({
    threadId: 'agy-session-1',
    mentions: [{ kind: 'skill', id: SKILL_ID, version: 1 }],
    hub: fakeHub,
    instanceId: INSTANCE_ID,
    hubInstanceId: HUB_ID,
    connectorId: CONNECTOR_ID,
    nativeSupported: false,
    supportsContentLoadedSkill: true,
  });
  assert.equal(agyPrep.ok, true);
  assert.equal(agyPrep.results[0].status, 'content_loaded');
  assert.equal(agyPrep.results[0].nativeRegistered, false);
  const promptNote = formatExplicitExtensionPrompt(agyPrep);
  assert.match(promptNote, /非原生注册/);
  assert.match(promptNote, /templates\/notes\.md/);
});

test('checkMcpLocalPrerequisites flags missing stdio command binding', () => {
  const res = checkMcpLocalPrerequisites({ mcp: { transport: 'stdio', command: null, args: [], env: {} } }, {});
  assert.equal(res.ok, false);
  assert.equal(res.code, 'missing_binding');
});

test('extension_activate control-plane tool binds generation, actionId, and definition_version and drops stale requests', async t => {
  const stateDir = await mkdtemp(path.join(os.tmpdir(), 'hhx-ext-activate-'));
  t.after(() => rm(stateDir, { recursive: true, force: true }));

  const env = {
    HARNESSHUB_LOCAL_CONTEXT: JSON.stringify({
      kind: 'codex',
      installationId: INSTANCE_ID,
      hubInstanceId: HUB_ID,
      projectId: PROJECT_ID,
      membershipId: MEMBERSHIP_ID,
      connectorId: CONNECTOR_ID,
      branchId: null,
      generation: 3,
      unifiedExtensions: true,
    }),
  };
  const localContext = readLocalContext(env, PROJECT_ID, MEMBERSHIP_ID);
  assert.equal(localContext.unifiedExtensions, true);

  await assert.rejects(() => recordExtensionActivationRequest({ stateDir, localContext }, { kind: 'bad', id: MCP_ID }), {
    code: 'EXTENSION_ACTIVATION_INVALID',
  });
  await assert.rejects(() => recordExtensionActivationRequest({ stateDir, localContext }, { kind: 'mcp', id: MCP_ID, definition_version: 'not-hex' }), {
    code: 'EXTENSION_ACTIVATION_INVALID',
  });

  const digest = 'b'.repeat(64);
  // Missing definition_version -> rejected
  await assert.rejects(() => recordExtensionActivationRequest({ stateDir, localContext }, { kind: 'mcp', id: MCP_ID }), {
    code: 'EXTENSION_ACTIVATION_INVALID',
  });
  // Missing active turn stamp -> explicit unavailable (never queues doomed request as fake ok!)
  await assert.rejects(() => recordExtensionActivationRequest({ stateDir, localContext }, { kind: 'mcp', id: MCP_ID, definition_version: digest }), {
    code: 'EXTENSION_ACTIVATION_UNAVAILABLE',
  });

  await writeExtensionTurnStamp(stateDir, {
    projectId: PROJECT_ID, membershipId: MEMBERSHIP_ID, branchId: null, generation: 3, actionId: 'act-1',
    catalogVersions: { [`mcp:${MCP_ID}`]: digest },
  });
  // Mismatched definition_version against turn snapshot -> rejected stale
  await assert.rejects(() => recordExtensionActivationRequest({ stateDir, localContext }, { kind: 'mcp', id: MCP_ID, definition_version: 'f'.repeat(64) }), {
    code: 'EXTENSION_ACTIVATION_STALE',
  });
  const queued = await recordExtensionActivationRequest({ stateDir, localContext }, { kind: 'mcp', id: MCP_ID, definition_version: digest });
  assert.equal(queued.ok, true);
  assert.equal(queued.status, 'queued_for_turn_boundary');
  await clearExtensionTurnStamp(stateDir, { projectId: PROJECT_ID, membershipId: MEMBERSHIP_ID, branchId: null });

  // Stale generation or different actionId discards request and never triggers later continuation
  assert.deepEqual(await consumeExtensionActivationRequests(stateDir, {
    projectId: PROJECT_ID, membershipId: MEMBERSHIP_ID, branchId: null, generation: 4, actionId: 'act-1',
  }), []);

  // Re-record under act-2 and verify exact match consumes once with definition_version preserved
  await writeExtensionTurnStamp(stateDir, {
    projectId: PROJECT_ID, membershipId: MEMBERSHIP_ID, branchId: null, generation: 3, actionId: 'act-2',
    catalogVersions: { [`mcp:${MCP_ID}`]: digest },
  });
  await recordExtensionActivationRequest({ stateDir, localContext }, { kind: 'mcp', id: MCP_ID, definition_version: digest });
  assert.deepEqual(await consumeExtensionActivationRequests(stateDir, {
    projectId: PROJECT_ID, membershipId: MEMBERSHIP_ID, branchId: null, generation: 3, actionId: 'act-2',
  }), [{ kind: 'mcp', id: MCP_ID, definition_version: digest }]);
  assert.deepEqual(await consumeExtensionActivationRequests(stateDir, {
    projectId: PROJECT_ID, membershipId: MEMBERSHIP_ID, branchId: null, generation: 3, actionId: 'act-2',
  }), []);
});

test('prepareMcpLocally reuses machine cache across enable-toggle version bumps and multi-session union preserves concurrent routes', async t => {
  const stateDir = await mkdtemp(path.join(os.tmpdir(), 'hhx-multi-session-'));
  t.after(() => rm(stateDir, { recursive: true, force: true }));

  const bundle = buildSkillBundle({
    files: [{ path: 'SKILL.md', content: '# Concurrent Skill\n' }],
  });
  let mcpRowVersion = 1;
  const fixedDefVersion = 'c'.repeat(64);
  const fakeHub = {
    async post(_url, payload) {
      return {
        receiver_instance_id: payload.receiver_instance_id,
        catalog: payload.catalog,
        connector_id: CONNECTOR_ID,
        online: true,
        shared_mcp: [{
          mcp_id: MCP_ID,
          team_id: TEAM_ID,
          version: mcpRowVersion,
          extension_id: `shared-mcp-${MCP_ID.replaceAll('-', '')}-v${mcpRowVersion}`,
          display_name: 'Docs MCP',
          enabled: true,
          definition_version: fixedDefVersion,
          mcp: { transport: 'stdio', args: [], env: {} },
        }],
        shared_skills: [bundle.skill],
      };
    },
    async get() { return bundle; },
  };

  const control = new ExtensionControl([], {
    exclusive: true,
    bindings: { [MCP_ID]: '/usr/bin/fake-docs-mcp' },
  });
  control.configure(true, 'hub-scope', true, true, true);
  await control.sync({ hub: fakeHub, instanceId: INSTANCE_ID, renew: async () => true });

  const manager = new OnDemandExtensionManager({ extensions: control, stateDir, env: () => ({}) });
  const appliedSnapshots = [];

  // Route A mounts MCP v1
  const resA = await manager.prepareForMessage({
    threadId: 'route-a',
    mentions: [{ kind: 'mcp', id: MCP_ID, version: 1 }],
    hub: fakeHub,
    instanceId: INSTANCE_ID,
    hubInstanceId: HUB_ID,
    connectorId: CONNECTOR_ID,
    nativeSupported: true,
    applyNativeSelection: async sel => { appliedSnapshots.push(sel); },
  });
  assert.equal(resA.ok, true);
  assert.equal(resA.results[0].reusedCache, false);

  // Route B mounts Skill v1 -> shared runtime definitions MUST keep Route A's MCP while Route B's intent ONLY selects Skill
  const resB = await manager.prepareForMessage({
    threadId: 'route-b',
    mentions: [{ kind: 'skill', id: SKILL_ID, version: 1 }],
    hub: fakeHub,
    instanceId: INSTANCE_ID,
    hubInstanceId: HUB_ID,
    connectorId: CONNECTOR_ID,
    nativeSupported: true,
    applyNativeSelection: async sel => { appliedSnapshots.push(sel); },
  });
  assert.equal(resB.ok, true);
  const lastSel = appliedSnapshots.at(-1);
  const unionIds = lastSel.definitions.map(d => d.extension_id);
  assert.ok(unionIds.includes(`shared-mcp-${MCP_ID.replaceAll('-', '')}-v1`), 'Route A MCP preserved in shared runtime union');
  assert.ok(unionIds.includes(bundle.skill.extension_id), 'Route B Skill present in shared runtime union');
  assert.deepEqual(lastSel.intent.extension_ids, [bundle.skill.extension_id], 'Route B intent mounts only Route B Skill');

  // Toggle bumped MCP row version (v1 -> v3) with identical definition_version:
  // machine cache hits (reusedCache: true), while new Route C still genuinely registers!
  mcpRowVersion = 3;
  await control.sync({ hub: fakeHub, instanceId: INSTANCE_ID, renew: async () => true });
  const resC = await manager.prepareForMessage({
    threadId: 'route-c',
    mentions: [{ kind: 'mcp', id: MCP_ID, version: 3 }],
    hub: fakeHub,
    instanceId: INSTANCE_ID,
    hubInstanceId: HUB_ID,
    connectorId: CONNECTOR_ID,
    nativeSupported: true,
    applyNativeSelection: async sel => { appliedSnapshots.push(sel); },
  });
  assert.equal(resC.ok, true);
  assert.equal(resC.results[0].reusedCache, true);
  assert.equal(resC.nativeUpdated, true);
  assert.deepEqual(appliedSnapshots.at(-1).intent.extension_ids, [`shared-mcp-${MCP_ID.replaceAll('-', '')}-v3`]);
});

test('prepareUnifiedExtensionsForTurn fails closed on deferred disable and silent non-resumed session replacement', async t => {
  const { Connector } = await import('../connector.mjs');
  const stateDir = await mkdtemp(path.join(os.tmpdir(), 'hhx-fail-closed-'));
  t.after(() => rm(stateDir, { recursive: true, force: true }));

  let mcpEnabled = true;
  const fakeHub = {
    async post(_url, payload) {
      return {
        receiver_instance_id: payload.receiver_instance_id,
        catalog: payload.catalog,
        connector_id: CONNECTOR_ID,
        online: true,
        shared_mcp: [{
          mcp_id: MCP_ID,
          team_id: TEAM_ID,
          version: 1,
          extension_id: `shared-mcp-${MCP_ID.replaceAll('-', '')}-v1`,
          display_name: 'Docs MCP',
          enabled: mcpEnabled,
          definition_version: 'd'.repeat(64),
          mcp: { transport: 'stdio', args: [], env: {} },
        }],
        shared_skills: [],
      };
    },
  };
  const control = new ExtensionControl([], {
    exclusive: true,
    bindings: { [MCP_ID]: '/usr/bin/fake-docs-mcp' },
  });
  control.configure(true, 'hub-scope', true, true, true);
  await control.sync({ hub: fakeHub, instanceId: INSTANCE_ID, renew: async () => true });

  const manager = new OnDemandExtensionManager({ extensions: control, stateDir, env: () => ({}) });
  let hasBgTasks = false;
  let resumeBehavior = 'same';
  let lastIntent = null;
  const fakeConnector = Object.create(Connector.prototype);
  fakeConnector.extensions = control;
  fakeConnector.onDemandExtensions = manager;
  fakeConnector.nativeReady = true;
  fakeConnector.harness = { kind: 'codex' };
  fakeConnector.hub = fakeHub;
  fakeConnector.instanceId = INSTANCE_ID;
  fakeConnector.store = { hubInstanceId: HUB_ID, dir: stateDir, binding: () => null, setBinding: async () => {} };
  fakeConnector.native = { workspace: stateDir };
  fakeConnector.hasBackgroundContinuation = () => hasBgTasks;
  const model = { model_id: 'synthetic-astra', reasoning_effort: 'high' };
  fakeConnector.modelIdentity = () => ({});
  fakeConnector.modelSettings = { managed: () => true, states: new Map() };
  fakeConnector.nativeRouteOptions = () => ({});
  fakeConnector.runtime = {
    extensionsSupported: () => true,
    updateExtensions: () => {},
    getPermissionMode: () => 'workspace_write',
    close: async () => {},
    open: async ({ savedThreadId, extensions, settings }) => {
      assert.deepEqual(settings, { model: model.model_id, reasoningEffort: 'high' });
      lastIntent = extensions;
      return resumeBehavior === 'fresh' ? 'brand-new-thread' : savedThreadId;
    },
    wasResumed: id => resumeBehavior !== 'fresh' && id === 'thread-1',
    getExtensionsReceipt: () => ({ state: 'applied', catalog_version: lastIntent?.catalog_version, extension_ids: lastIntent?.extension_ids ?? [] }),
  };

  const route = {
    threadId: 'thread-1',
    binding: { connectorId: CONNECTOR_ID, workspace: { permission_mode: 'workspace_write' } },
    workspaceResolved: { nativePath: stateDir },
  };

  fakeConnector.modelSettings.states.set(route, { state: 'applied', sessionId: route.threadId, target: model });
  // Mount MCP initially
  const mounted = await fakeConnector.prepareUnifiedExtensionsForTurn(route, 'thread-1', {
    extension_mentions: [{ kind: 'mcp', id: MCP_ID, version: 1 }],
  });
  assert.equal(mounted.threadId, 'thread-1');

  // Disable MCP while background task is active -> MUST fail closed (never submit new turn with disabled MCP!)
  mcpEnabled = false;
  await control.sync({ hub: fakeHub, instanceId: INSTANCE_ID, renew: async () => true });
  hasBgTasks = true;
  await assert.rejects(
    fakeConnector.prepareUnifiedExtensionsForTurn(route, 'thread-1', { extension_mentions: [] }),
    error => error.code === 'EXTENSIONS_DISABLE_DEFERRED' && error.nativeInputNotSubmitted === true && error.retryable === true,
  );

  // Background task finishes, but runtime silently opens a fresh history-less thread -> MUST fail closed and clear route.threadId!
  hasBgTasks = false;
  resumeBehavior = 'fresh';
  await assert.rejects(
    fakeConnector.prepareUnifiedExtensionsForTurn(route, 'thread-1', { extension_mentions: [] }),
    error => error.code === 'EXTENSIONS_UNCONFIRMED' && error.nativeInputNotSubmitted === true,
  );
  assert.equal(route.threadId, null);

  // Confirmed empty-history thread (hasThreadHistory === false, e.g. Codex 0.172 before first input) MAY open a fresh
  // replacement thread with the demanded extension and update route + store cleanly.
  mcpEnabled = true;
  await control.sync({ hub: fakeHub, instanceId: INSTANCE_ID, renew: async () => true });
  let savedBinding = { sessionId: 'empty-thread' };
  const closedIds = [];
  fakeConnector.store = {
    hubInstanceId: HUB_ID,
    dir: stateDir,
    binding: () => savedBinding,
    setBinding: async (_k, next) => { savedBinding = next; },
  };
  fakeConnector.routeKey = () => 'route-key';
  fakeConnector.branchesOn = () => false;
  fakeConnector.rememberBranchThread = async () => {};
  fakeConnector.runtime = {
    extensionsSupported: () => true,
    updateExtensions: () => {},
    getPermissionMode: () => 'workspace_write',
    hasThreadHistory: id => id === 'empty-thread' ? false : true,
    close: async id => { closedIds.push(id); },
    open: async ({ savedThreadId, extensions, settings }) => {
      assert.equal(savedThreadId, closedIds.length ? 'mounted-empty-replacement' : null);
      assert.deepEqual(settings, { model: model.model_id, reasoningEffort: 'high', serviceTier: 'default' });
      lastIntent = extensions;
      return 'mounted-empty-replacement';
    },
    getExtensionsReceipt: () => ({ state: 'applied', catalog_version: lastIntent?.catalog_version, extension_ids: lastIntent?.extension_ids ?? [] }),
  };
  const emptyRoute = {
    threadId: 'empty-thread',
    binding: { connectorId: CONNECTOR_ID, workspace: { permission_mode: 'workspace_write' } },
    workspaceResolved: { nativePath: stateDir },
  };
  fakeConnector.modelSettings.states.set(emptyRoute, { state: 'applied', sessionId: emptyRoute.threadId,
    target: { ...model, service_tier: 'default' } });
  const replaced = await fakeConnector.prepareUnifiedExtensionsForTurn(emptyRoute, 'empty-thread', {
    extension_mentions: [{ kind: 'mcp', id: MCP_ID, version: 1 }],
  });
  assert.equal(replaced.threadId, 'mounted-empty-replacement');
  assert.equal(emptyRoute.threadId, 'mounted-empty-replacement');
  assert.equal(savedBinding.sessionId, 'mounted-empty-replacement');
  assert.deepEqual(closedIds, ['empty-thread']);
  assert.ok(manager.sessions.has('mounted-empty-replacement'));
  assert.equal(manager.sessions.has('empty-thread'), false);
  assert.equal(fakeConnector.modelSettings.states.get(emptyRoute).sessionId, replaced.threadId);

  // The next remount must still use the same model after the empty thread acquired history.
  mcpEnabled = false;
  await control.sync({ hub: fakeHub, instanceId: INSTANCE_ID, renew: async () => true });
  await fakeConnector.prepareUnifiedExtensionsForTurn(emptyRoute, replaced.threadId, { extension_mentions: [] });
  assert.deepEqual(closedIds, ['empty-thread', replaced.threadId]);
});
