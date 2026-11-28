import test from 'node:test';
import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { mkdtemp, mkdir, readFile, rm, symlink, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import {
  computeSkillBundleDigest, sharedSkillExtensionId, normalizeSharedSkills,
  validateRelativeSkillPath, validateSkillBundlePayload, stageSharedSkillBundle,
  verifyStagedSkillCache, skillCacheEntryDir, readContentLoadedSkill,
} from '../shared-skills.mjs';
import { OnDemandExtensionManager, formatExplicitExtensionPrompt } from '../on-demand-extensions.mjs';

const TEAM = '00000000-0000-4000-8000-000000000001';
const SKILL = '00000000-0000-4000-8000-000000000002';
const MCP_A = '00000000-0000-4000-8000-000000000003';
const MCP_B = '00000000-0000-4000-8000-000000000004';
const HUB = 'synthetic-hub';
const CONNECTOR = 'synthetic-connector';
const DIGEST = '090894702053d34d9eb7f8fe5a28e08ede74b5096ede695e30fddbdcbfbefb05';
const sha = value => createHash('sha256').update(value).digest('hex');
const file = (relative, value) => {
  const bytes = Buffer.from(value, 'utf8');
  return { path: relative, byte_size: bytes.length, sha256: sha(bytes), content_base64: bytes.toString('base64') };
};
const fixtureFiles = () => [
  file('SKILL.md', '---\nname: fixture\ndescription: Synthetic testing only\n---\n# Synthetic skill'),
  file('references/说明.md', '相对资源\nFixture only.'),
];
const skillBundle = (version = 1, files = fixtureFiles()) => ({
  skill: {
    skill_id: SKILL, team_id: TEAM, version, extension_id: sharedSkillExtensionId(SKILL, version),
    display_name: 'Synthetic Skill', description: 'A synthetic fixture', enabled: true,
    definition_version: computeSkillBundleDigest(files), file_count: files.length,
    total_bytes: files.reduce((sum, entry) => sum + entry.byte_size, 0),
  },
  files,
});
const tempDirectory = async t => {
  const root = await mkdtemp(path.join(os.tmpdir(), 'unified-extensions-check-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  return root;
};
const scope = stateDir => ({ stateDir, hubInstanceId: HUB, connectorId: CONNECTOR });
const stage = (stateDir, bundle) => stageSharedSkillBundle({
  ...scope(stateDir), bundle, expectedSkillId: SKILL, expectedVersion: bundle.skill.version,
  expectedDefinitionVersion: bundle.skill.definition_version,
});

// The same vector is asserted by the Hub's C# SQLite-backed tests: Unicode paths, raw bytes and stable order.
test('Hub-managed Skill digest is deterministic, path-independent, and matches the cross-language vector', () => {
  const b = skillBundle();
  assert.equal(b.skill.definition_version, DIGEST);
  assert.equal(computeSkillBundleDigest(b.files.toReversed()), DIGEST);
  assert.equal(validateSkillBundlePayload(b, { expectedSkillId: SKILL, expectedVersion: 1, expectedDefinitionVersion: DIGEST }).digest, DIGEST);
  assert.notEqual(skillBundle(1, [file('SKILL.md', 'changed'), b.files[1]]).skill.definition_version, DIGEST);
  assert.throws(() => validateSkillBundlePayload(b, { expectedVersion: 2 }));
  assert.throws(() => validateSkillBundlePayload({ ...b, skill: { ...b.skill, enabled: false } }));
  assert.throws(() => normalizeSharedSkills([b.skill], { teamId: '00000000-0000-4000-8000-000000000099' }));
});

test('bundle validation rejects unsafe or non-portable paths and invalid content metadata', () => {
  for (const relative of ['../outside.md', '/absolute.md', 'D:/absolute.md', 'refs\\a.md', 'refs/../a.md', 'refs/a. ', 'refs/CON.txt', 'refs/invalid?.md']) {
    assert.throws(() => validateRelativeSkillPath(relative), undefined, `unexpected portable path: ${relative}`);
  }
  const root = file('SKILL.md', 'Synthetic');
  for (const entries of [
    [file('references/SKILL.md', 'No root')],
    [root, file('skill.md', 'Duplicate case')],
    [root, file('references/a.md', 'A'), file('References/b.md', 'B')],
    [root, file('references', 'File'), file('references/a.md', 'Child')],
  ]) assert.throws(() => validateSkillBundlePayload(skillBundle(1, entries)));
  const b = skillBundle();
  assert.throws(() => validateSkillBundlePayload({ ...b, files: [{ ...b.files[0], sha256: '0'.repeat(64) }, b.files[1]] }));
  assert.throws(() => validateSkillBundlePayload({ ...b, files: [{ ...b.files[0], content_base64: 'invalid!' }, b.files[1]] }));
});

test('Skill preparation is private and reusable by digest, and damaged cache can be prepared again', async t => {
  const root = await tempDirectory(t);
  const b = skillBundle();
  const first = await stage(root, b);
  assert.equal(first.reused, false);
  assert.equal(await readFile(first.skillMdPath, 'utf8'), Buffer.from(b.files[0].content_base64, 'base64').toString('utf8'));
  const loaded = await readContentLoadedSkill(first);
  assert.equal(loaded.mode, 'content_loaded');
  assert.equal(loaded.nativeRegistered, false);
  assert.deepEqual(loaded.relativeFiles, ['references/说明.md']);
  assert.equal(await readFile(path.join(loaded.filesRoot, 'references', '说明.md'), 'utf8'), '相对资源\nFixture only.');
  const reenabled = await stage(root, skillBundle(3));
  assert.equal(reenabled.reused, true);
  assert.equal(reenabled.entryDir, first.entryDir);
  const different = skillCacheEntryDir({ ...scope(root), connectorId: 'another-connector', skillId: SKILL, definitionVersion: DIGEST });
  assert.notEqual(different, first.entryDir);
  await writeFile(first.skillMdPath, 'Synthetic corrupted cache');
  assert.equal(await verifyStagedSkillCache(first.entryDir, DIGEST), null);
  const repaired = await stage(root, b);
  assert.ok(await verifyStagedSkillCache(repaired.entryDir, DIGEST));
  assert.equal(await readFile(repaired.skillMdPath, 'utf8'), Buffer.from(b.files[0].content_base64, 'base64').toString('utf8'));
});

test('cache verification rejects linked parent directories even when synthetic file bytes match', async t => {
  const root = await tempDirectory(t);
  const staged = await stage(root, skillBundle());
  const syntheticOutside = path.join(root, 'synthetic-outside');
  await mkdir(syntheticOutside);
  await writeFile(path.join(syntheticOutside, '说明.md'), '相对资源\nFixture only.');
  const nested = path.join(staged.filesRoot, 'references');
  await rm(nested, { recursive: true, force: true });
  try { await symlink(syntheticOutside, nested, 'dir'); }
  catch (error) { if (error?.code === 'EPERM' || error?.code === 'EACCES') { t.skip('symlink unavailable in this test environment'); return; } throw error; }
  assert.equal(await verifyStagedSkillCache(staged.entryDir, DIGEST), null);
});

function mcpItem(id, version = 1, enabled = true, definition = { transport: 'http', url: `https://example.invalid/${id}` }) {
  const extension = `shared-mcp-${id.replaceAll('-', '')}-v${version}`;
  const item = { mcp_id: id, team_id: TEAM, version, extension_id: extension, enabled,
    definition_version: sha(JSON.stringify(definition)), display_name: id === MCP_A ? 'Synthetic A' : 'Synthetic B', description: 'Metadata only', mcp: definition };
  return { item, definition: { extension_id: extension, kind: 'mcp', display_name: item.display_name, mcp: definition, shared_mcp_id: id, shared_team_id: TEAM, shared_version: version } };
}
function managerFixture(t, stateDir) {
  const entries = new Map([[`mcp:${MCP_A}`, mcpItem(MCP_A)], [`mcp:${MCP_B}`, mcpItem(MCP_B)], [`skill:${SKILL}`, { item: skillBundle().skill }]]);
  const extensions = {
    enabledCatalogMetadata() {
      return [...entries.entries()].filter(([, target]) => target.item.enabled).map(([key, target]) => ({
        kind: key.split(':')[0], id: key.split(':')[1], version: target.item.version,
        display_name: target.item.display_name, description: target.item.description, definition_version: target.item.definition_version,
      }));
    },
    resolveUnifiedTarget(kind, id, { version, definitionVersion } = {}) {
      const target = entries.get(`${kind}:${id}`);
      if (!target || !target.item.enabled) return { ok: false, code: 'disabled' };
      if (version != null && version !== target.item.version || definitionVersion != null && definitionVersion !== target.item.definition_version)
        return { ok: false, code: 'version_mismatch' };
      return { ok: true, ...target };
    },
  };
  const manager = new OnDemandExtensionManager({ extensions, stateDir, env: () => ({ SYNTHETIC_TOKEN: 'not-a-real-secret' }) });
  let fetches = 0;
  const nativeCalls = [];
  const hub = { async get(endpoint) {
    fetches++;
    const version = Number(new URL(endpoint, 'https://synthetic.invalid').searchParams.get('version'));
    return skillBundle(version);
  } };
  const mention = (kind, id) => {
    const { item } = entries.get(`${kind}:${id}`);
    return { kind, id, version: item.version, definition_version: item.definition_version, display_name: item.display_name };
  };
  const prepare = (threadId, mentions, extra = {}) => manager.prepareForMessage({
    threadId, mentions, hub, instanceId: 'synthetic-instance', hubInstanceId: HUB, connectorId: CONNECTOR,
    nativeSupported: true, applyNativeSelection: async ({ intent, mountedEntries }) => {
      nativeCalls.push({ threadId, ids: [...intent.extension_ids], kinds: mountedEntries.map(item => item.kind) });
    }, ...extra,
  });
  return { manager, entries, extensions, nativeCalls, mention, prepare, get fetches() { return fetches; } };
}

test('discovery and ordinary turns prepare zero user extensions; explicit use mounts only its target', async t => {
  const f = managerFixture(t, await tempDirectory(t));
  const note = f.manager.formatDirectoryMetadata('thread-A');
  assert.match(note, /Synthetic A/);
  assert.match(note, /Synthetic Skill/);
  assert.doesNotMatch(note, /example\.invalid|not-a-real-secret|# Synthetic skill/i);
  assert.equal(f.manager.formatDirectoryMetadata('thread-A'), null);
  await f.prepare('thread-A', []);
  assert.equal(f.nativeCalls.length, 0);
  assert.equal(f.fetches, 0);
  assert.equal(f.manager.preparedCache.size, 0);

  const first = await f.prepare('thread-A', [f.mention('mcp', MCP_A)]);
  assert.equal(first.results[0].status, 'registered');
  assert.deepEqual(f.nativeCalls[0].ids, [f.entries.get(`mcp:${MCP_A}`).item.extension_id]);
  assert.equal(f.fetches, 0);
  const again = await f.prepare('thread-A', [f.mention('mcp', MCP_A)]);
  assert.equal(again.results[0].reusedSession, true);
  assert.equal(f.nativeCalls.length, 1);
  const anotherSession = await f.prepare('thread-B', [f.mention('mcp', MCP_A)]);
  assert.equal(anotherSession.results[0].status, 'registered');
  assert.equal(anotherSession.results[0].reusedCache, true);
  assert.equal(f.nativeCalls.length, 2, 'cache is not native registration of the next session');
});

test('disable removes an already mounted extension before the next turn; re-enable same digest reuses local preparation', async t => {
  const f = managerFixture(t, await tempDirectory(t));
  await f.prepare('thread-A', [f.mention('mcp', MCP_A)]);
  f.entries.set(`mcp:${MCP_A}`, mcpItem(MCP_A, 2, false));
  const off = await f.prepare('thread-A', []);
  assert.equal(off.removed.length, 1);
  assert.deepEqual(f.nativeCalls.at(-1).ids, []);
  const unavailable = await f.prepare('thread-A', [f.mention('mcp', MCP_A)]);
  assert.notEqual(unavailable.results[0].status, 'registered');
  f.entries.set(`mcp:${MCP_A}`, mcpItem(MCP_A, 3, true));
  const on = await f.prepare('thread-A', [f.mention('mcp', MCP_A)]);
  assert.equal(on.results[0].status, 'registered');
  assert.equal(on.results[0].reusedCache, true, 'row version changes must not reinstall the same definition');
});

test('Skill body is fetched only on demand; content fallback never claims native registration', async t => {
  const f = managerFixture(t, await tempDirectory(t));
  await f.prepare('thread-A', []);
  assert.equal(f.fetches, 0);
  const result = await f.prepare('thread-A', [f.mention('skill', SKILL)], { nativeSupported: false, supportsContentLoadedSkill: true });
  assert.equal(result.results[0].status, 'content_loaded');
  assert.equal(result.results[0].nativeRegistered, false);
  assert.equal(f.fetches, 1);
  assert.equal(f.nativeCalls.length, 0);
  assert.match(formatExplicitExtensionPrompt(result), /非原生注册/);
  assert.match(formatExplicitExtensionPrompt(result), /# Synthetic skill/);
  const repeat = await f.prepare('thread-B', [f.mention('skill', SKILL)], { nativeSupported: false, supportsContentLoadedSkill: true });
  assert.equal(repeat.results[0].reusedCache, true);
  assert.equal(f.fetches, 1);
  assert.equal(f.nativeCalls.length, 0);
});

test('busy or failed native reconfiguration never produces a registered result', async t => {
  const f = managerFixture(t, await tempDirectory(t));
  const mention = f.mention('mcp', MCP_A);
  const busy = await f.prepare('thread-A', [mention], { canReconfigureSafely: () => ({ ok: false, code: 'busy' }) });
  assert.equal(busy.ok, false);
  assert.equal(busy.deferred, true);
  assert.equal(f.nativeCalls.length, 0);
  assert.notEqual(busy.results[0].status, 'registered');
  const failed = await f.prepare('thread-A', [mention], { applyNativeSelection: async () => { throw new Error('Synthetic native failure'); } });
  assert.equal(failed.ok, false);
  assert.equal(failed.results[0].status, 'failed');
  assert.equal(f.manager.sessionOf('thread-A').mcps.size, 0);
});
