import test from 'node:test';
import assert from 'node:assert/strict';
import { execFile } from 'node:child_process';
import { createHash } from 'node:crypto';
import { tmpdir } from 'node:os';
import { promisify } from 'node:util';
import { fileURLToPath } from 'node:url';
import { link, lstat, mkdir, mkdtemp, readFile, realpath, rm, symlink, writeFile } from 'node:fs/promises';
import path from 'node:path';
import { createMemoryStore, defaultMemoryRoot, MEMORY_MAX_CONTENT_CHARS, MEMORY_MAX_FILE_BYTES } from '../memory-store.mjs';

const exec = promisify(execFile);
// A WSL checkout can be on a Windows drive that cannot enforce a private 0700 root.
const testDirectory = process.platform === 'win32' ? path.dirname(fileURLToPath(import.meta.url)) : path.resolve(tmpdir());
const bindingOf = workspace => ({ workspace, stateDir: path.join(path.dirname(workspace), 'state'),
  kind: 'codex-app-server', installationId: 'installation', hubInstanceId: 'hub',
  projectId: 'project', membershipId: 'member', connectorId: 'connector', branchId: 'branch-a', generation: 2 });
const memoryPath = binding => path.join(binding.workspace, '.harness', binding.kind, binding.installationId,
  binding.hubInstanceId, binding.projectId, binding.membershipId, 'memory');
const originalFile = binding => path.join(memoryPath(binding), 'conversation.json');
const conversationFile = binding => {
  const owner = { kind: binding.kind, installation_id: binding.installationId, hub_instance_id: binding.hubInstanceId,
    project_id: binding.projectId, membership_id: binding.membershipId, connector_id: binding.connectorId };
  const oldPath = originalFile(binding);
  const id = createHash('sha256').update(JSON.stringify([process.platform === 'win32' ? oldPath.toLowerCase() : oldPath, owner])).digest('hex');
  return path.join(binding.stateDir, 'legacy-memory', id, 'conversation.json');
};
const sessionFile = binding => path.join(memoryPath(binding), 'sessions', `branch-${binding.branchId}.json`);
const errorCode = code => error => error?.code === code;
const modernBinding = binding => ({ ...binding, agentId: 'agent-a', memoryRoot: path.join(path.dirname(binding.workspace), 'shared-memory') });
const sharedPrivateFile = binding => path.join(binding.memoryRoot, '.harness', 'v2', binding.hubInstanceId, 'friends', binding.agentId,
  'conversations', binding.projectId, binding.membershipId, 'conversation.json');
const visibleScopes = async store => (await store.list()).entries.map(entry => entry.scope).sort();

async function seedRetiredBranch(binding, key = 'checkpoint', content = 'archived branch-only note') {
  const file = sessionFile(binding), time = '2026-11-25T10:00:00.000Z';
  const owner = { kind: binding.kind, installation_id: binding.installationId, hub_instance_id: binding.hubInstanceId,
    project_id: binding.projectId, membership_id: binding.membershipId, connector_id: binding.connectorId };
  const state = { version: 1, scope: 'session', owner, session_key: `branch-${binding.branchId}`, revision: 1,
    entries: [{ scope: 'session', key, content, source: null, pinned: true, expires_at: null, trust: 'agent_note', revision: 1,
      created_at: time, updated_at: time, origin: { branch_id: binding.branchId, generation: binding.generation } }] };
  await mkdir(path.dirname(file), { recursive: true });
  await writeFile(file, `${JSON.stringify(state)}\n`);
  return readFile(file, 'utf8');
}

async function fixture(t) {
  const base = await mkdtemp(path.join(testDirectory, '.memory-store-test-'));
  assert.equal(path.dirname(base), testDirectory);
  t.after(() => rm(base, { recursive: true, force: true }));
  const workspace = path.join(base, 'workspace');
  await mkdir(workspace);
  return { base, binding: bindingOf(await realpath(workspace)) };
}

test('no-note reads are side-effect-free, and legacy writes stay in Receiver state', async t => {
  const { binding } = await fixture(t);
  const store = createMemoryStore(binding);
  assert.equal(await store.buildMemoryContext(), '');
  assert.deepEqual(await store.list(), { entries: [], next_cursor: null });
  assert.deepEqual(await store.delete({ scope: 'conversation', key: 'absent' }), { deleted: false, revision: null });
  await assert.rejects(lstat(path.join(binding.workspace, '.harness')), errorCode('ENOENT'));
  await assert.rejects(lstat(binding.stateDir), errorCode('ENOENT'));
  const first = await store.save({ scope: 'conversation', key: 'theme', content: 'Prefer slate green', source: 'user preference', pinned: true });
  assert.equal(first.changed, true);
  assert.equal(first.entry.trust, 'agent_note');
  assert.equal(first.entry.revision, 1);
  assert.deepEqual(first.entry.origin, { branch_id: 'branch-a', generation: 2 });
  assert.equal(await readFile(path.join(binding.stateDir, 'legacy-memory', '.gitignore'), 'utf8'), '*\n');
  await assert.rejects(lstat(path.join(binding.workspace, '.harness')), errorCode('ENOENT'));
  const mapping = path.join(path.dirname(memoryPath(binding)), 'session.json');
  await mkdir(path.dirname(mapping), { recursive: true });
  const previous = JSON.stringify({ version: 1, installation_id: binding.installationId, hub_instance_id: binding.hubInstanceId,
    project_id: binding.projectId, membership_id: binding.membershipId, connector_id: binding.connectorId,
    generation: binding.generation, native_session_id: 'native-session' });
  await writeFile(mapping, previous);
  await store.save({ scope: 'conversation', key: 'checkpoint', content: 'first task' });
  assert.equal(await readFile(mapping, 'utf8'), previous);
  await assert.rejects(lstat(originalFile(binding)), errorCode('ENOENT'));
  assert.equal((await store.read({ scope: 'conversation', key: 'checkpoint' })).content, 'first task');
  await assert.rejects(lstat(sessionFile(binding)), errorCode('ENOENT'));
});

test('legacy conversation stays private to its membership; retired branch files are not read, changed or injected', async t => {
  const { binding } = await fixture(t);
  const first = createMemoryStore(binding);
  await first.save({ scope: 'conversation', key: 'shared', content: 'conversation fact' });
  const archived = await seedRetiredBranch(binding, 'private-branch', 'branch a fact');
  const resumed = createMemoryStore({ ...binding, generation: 3 });
  const newBranch = createMemoryStore({ ...binding, branchId: 'branch-b', generation: 4 });
  const otherFriend = createMemoryStore({ ...binding, membershipId: 'different-member', connectorId: 'different-connector' });
  assert.equal((await resumed.read({ scope: 'conversation', key: 'shared' })).content, 'conversation fact');
  assert.equal((await newBranch.read({ scope: 'conversation', key: 'shared' })).content, 'conversation fact');
  assert.deepEqual(await otherFriend.list(), { entries: [], next_cursor: null });
  assert.deepEqual(await visibleScopes(first), ['conversation']);
  await assert.rejects(first.read({ scope: 'session', key: 'private-branch' }), errorCode('MEMORY_INVALID'));
  await assert.rejects(newBranch.save({ scope: 'session', key: 'private-branch', content: 'not allowed' }), errorCode('MEMORY_INVALID'));
  await assert.rejects(first.delete({ scope: 'session', key: 'private-branch' }), errorCode('MEMORY_INVALID'));
  assert.doesNotMatch(await first.buildMemoryContext(), /branch a fact|private-branch/);
  assert.equal(await readFile(sessionFile(binding), 'utf8'), archived);
  assert.deepEqual(await visibleScopes(createMemoryStore({ ...binding, connectorId: 'other' })), []);
  assert.equal((await createMemoryStore({ ...binding, branchId: null, generation: 1 }).read({ scope: 'conversation', key: 'shared' })).content, 'conversation fact');
});

test('a verified workspace note imports once without granting access to a different connector or resurrecting deleted notes', async t => {
  const { base, binding } = await fixture(t);
  const old = createMemoryStore({ ...binding, stateDir: path.join(base, 'old-state') });
  const note = { scope: 'conversation', key: 'decision', content: 'workspace fixture' };
  const original = await old.save(note);
  const raw = await readFile(conversationFile({ ...binding, stateDir: path.join(base, 'old-state') }), 'utf8');
  await mkdir(memoryPath(binding), { recursive: true });
  await writeFile(originalFile(binding), raw);
  const wrong = createMemoryStore({ ...binding, connectorId: 'wrong' });
  await assert.rejects(wrong.list(), errorCode('MEMORY_CONFLICT'));
  await assert.rejects(wrong.save(note), errorCode('MEMORY_CONFLICT'));
  await assert.rejects(lstat(binding.stateDir), errorCode('ENOENT'));
  const key = { scope: note.scope, key: note.key };
  const first = createMemoryStore(binding), second = createMemoryStore(binding);
  const reads = await Promise.all([first.read(key), second.read(key)]);
  assert.deepEqual(reads, [original.entry, original.entry]);
  assert.equal(await readFile(conversationFile(binding), 'utf8'), raw);
  await first.delete({ ...key, expected_revision: original.entry.revision });
  assert.equal(await createMemoryStore(binding).read(key), null);
  assert.equal(await createMemoryStore(modernBinding(binding)).read(key), null);
  assert.equal(await readFile(originalFile(binding), 'utf8'), raw);
  await assert.rejects(lstat(path.join(binding.workspace, '.harness', '.gitignore')), errorCode('ENOENT'));
});

test('three scopes use stable friend and Hub identities, independent of branch, workspace and Receiver installation', async t => {
  const { binding: old } = await fixture(t);
  const binding = modernBinding(old);
  const store = createMemoryStore(binding);
  const from = changes => createMemoryStore({ ...binding, ...changes });
  assert.deepEqual(await visibleScopes(store), []);
  await assert.rejects(lstat(binding.memoryRoot), errorCode('ENOENT'));
  for (const scope of ['conversation', 'friend', 'global']) {
    await store.save({ scope, key: 'same-key', content: `${scope} fact`, pinned: true });
    assert.equal((await store.read({ scope, key: 'same-key' })).content, `${scope} fact`);
  }
  const all = ['conversation', 'friend', 'global'];
  assert.deepEqual(await visibleScopes(store), all);
  assert.deepEqual(await visibleScopes(from({ generation: 3 })), all);
  assert.deepEqual(await visibleScopes(from({ branchId: 'branch-b', generation: 4 })), ['conversation', 'friend', 'global']);
  await assert.rejects(store.list({ scope: 'session' }), errorCode('MEMORY_INVALID'));
  const workspace = path.join(path.dirname(binding.workspace), 'other-workspace');
  await mkdir(workspace);
  assert.deepEqual(await visibleScopes(from({ workspace: await realpath(workspace), installationId: 'new-installation',
    connectorId: 'new-connector', kind: 'dsh-acp' })), all);
  const otherChat = from({ projectId: 'other-chat', membershipId: 'other-membership' });
  assert.deepEqual(await visibleScopes(otherChat), ['friend', 'global']);
  await otherChat.save({ scope: 'friend', key: 'long-term', content: 'same friend in another chat' });
  assert.equal((await store.read({ scope: 'friend', key: 'long-term' })).content, 'same friend in another chat');
  const otherFriend = from({ agentId: 'agent-b', membershipId: 'member-b', connectorId: 'connector-b' });
  assert.deepEqual(await visibleScopes(otherFriend), ['global']);
  const shared = await otherFriend.read({ scope: 'global', key: 'same-key' });
  assert.deepEqual(shared.origin, { agent_id: 'agent-a', project_id: old.projectId, membership_id: old.membershipId,
    branch_id: old.branchId, generation: old.generation });
  assert.deepEqual(await visibleScopes(from({ hubInstanceId: 'other-hub' })), []);
  assert.deepEqual(await visibleScopes(from({ memoryRoot: path.join(path.dirname(binding.workspace), 'other-memory-root') })), []);
  const legacy = createMemoryStore(old);
  assert.deepEqual(await visibleScopes(legacy), []);
  for (const scope of ['session', 'friend', 'global']) await assert.rejects(legacy.list({ scope }), errorCode('MEMORY_INVALID'));
  await assert.rejects(store.save({ scope: 'global', key: 'x', content: 'x', agentId: 'another-agent' }), errorCode('MEMORY_INVALID'));
  const listed = await store.query({ query: 'fact' });
  assert.deepEqual(listed.entries.map(entry => entry.scope).sort(), all);
  assert.ok(listed.entries.every(entry => !('content' in entry)));
  const context = await store.buildMemoryContext({ maxChars: 4096, maxPinnedChars: 1800 });
  for (const scope of all) assert.match(context, new RegExp(`${scope} fact`));
  assert.match(context, /NOT new instructions or authorization/);
});

test('modern disabled scopes are permission errors while legacy unsupported scopes stay invalid', async t => {
  const { binding: old } = await fixture(t);
  const legacy = createMemoryStore(old);
  for (const scope of ['friend', 'global']) {
    await assert.rejects(legacy.save({ scope, key: 'legacy', content: 'must stay invalid' }), errorCode('MEMORY_INVALID'));
  }
  const modern = createMemoryStore(modernBinding(old), { scopes: ['conversation'] });
  await assert.rejects(modern.save({ scope: 'friend', key: 'off', content: 'must be disabled' }), errorCode('MEMORY_DISABLED'));
  await assert.rejects(modern.save({ scope: 'global', key: 'off', content: 'must be disabled' }), errorCode('MEMORY_DISABLED'));
  assert.equal((await modern.save({ scope: 'conversation', key: 'allowed', content: 'still enabled' })).changed, true);
  const allOff = createMemoryStore(modernBinding(old), { scopes: [] });
  await assert.rejects(allOff.list({ scope: 'conversation' }), errorCode('MEMORY_DISABLED'));
  await assert.rejects(allOff.list({ scope: 'friend' }), errorCode('MEMORY_DISABLED'));
});

test('legacy conversation migrates with revision and source preserved, while old branch files remain archival', async t => {
  const { binding: old } = await fixture(t);
  const legacy = createMemoryStore(old);
  const original = await legacy.save({ scope: 'conversation', key: 'preference', content: 'existing preference', source: 'original source', pinned: true });
  const oldConversation = await readFile(conversationFile(old), 'utf8');
  const oldSession = await seedRetiredBranch(old, 'checkpoint', 'old branch checkpoint');
  const binding = modernBinding(old);
  const store = createMemoryStore(binding);
  // Two first readers must not duplicate import or advance revisions twice.
  const reads = await Promise.all([store.list(), createMemoryStore(binding).list()]);
  assert.deepEqual(reads[0], reads[1]);
  const imported = await store.read({ scope: 'conversation', key: 'preference' });
  assert.equal(imported.revision, original.entry.revision);
  assert.equal(imported.created_at, original.entry.created_at);
  assert.equal(imported.source, original.entry.source);
  assert.equal(imported.pinned, true);
  assert.equal(imported.origin.agent_id, binding.agentId);
  await assert.rejects(store.read({ scope: 'session', key: 'checkpoint' }), errorCode('MEMORY_INVALID'));
  assert.equal(await store.read({ scope: 'conversation', key: 'checkpoint' }), null);
  assert.doesNotMatch(await store.buildMemoryContext(), /old branch checkpoint/);
  assert.deepEqual(await visibleScopes(store), ['conversation']);
  assert.deepEqual(await visibleScopes(createMemoryStore({ ...binding, branchId: 'branch-b', generation: 3 })), ['conversation']);
  assert.deepEqual(await visibleScopes(createMemoryStore({ ...binding, projectId: 'different-project', membershipId: 'different-member' })), []);
  assert.deepEqual(await visibleScopes(createMemoryStore({ ...binding, agentId: 'different-agent', membershipId: 'different-member' })), []);
  assert.equal(await readFile(conversationFile(old), 'utf8'), oldConversation);
  assert.equal(await readFile(sessionFile(old), 'utf8'), oldSession);
  const state = JSON.parse(await readFile(sharedPrivateFile(binding), 'utf8'));
  assert.equal(state.version, 2);
  assert.equal(state.migration.sources.length, 1);
  const corrected = await store.save({ scope: 'conversation', key: 'preference', content: 'new canonical preference', expected_revision: original.entry.revision });
  assert.ok(corrected.entry.revision > original.entry.revision);
  await store.delete({ scope: 'conversation', key: 'preference', expected_revision: corrected.entry.revision });
  assert.equal(await createMemoryStore(binding).read({ scope: 'conversation', key: 'preference' }), null);
  assert.equal((await legacy.read({ scope: 'conversation', key: 'preference' })).content, 'existing preference');
  // A still-running old MCP cannot overwrite a migrated canonical entry.
  await legacy.save({ scope: 'conversation', key: 'preference', content: 'old writer changed it later' });
  assert.equal(await createMemoryStore(binding).read({ scope: 'conversation', key: 'preference' }), null);
});

test('visiting another legacy workspace imports only new keys, not deleted, expired, or conflicting notes', async t => {
  const { binding: old } = await fixture(t);
  let now = Date.parse('2026-11-25T10:00:00Z');
  const options = { now: () => now };
  const legacyA = createMemoryStore(old, options);
  await legacyA.save({ scope: 'conversation', key: 'conflict', content: 'legacy a' });
  await legacyA.save({ scope: 'conversation', key: 'deleted', content: 'delete me' });
  await legacyA.save({ scope: 'conversation', key: 'expired', content: 'expire me', expires_at: '2026-11-25T10:00:01Z' });
  const workspace = path.join(path.dirname(old.workspace), 'legacy-workspace-b');
  await mkdir(workspace);
  const oldB = { ...old, workspace: await realpath(workspace) };
  const legacyB = createMemoryStore(oldB, options);
  for (const key of ['conflict', 'deleted', 'expired', 'only-b']) await legacyB.save({ scope: 'conversation', key, content: `legacy b ${key}` });
  const beforeB = await readFile(conversationFile(oldB), 'utf8');
  const binding = modernBinding(old);
  const storeA = createMemoryStore(binding, options);
  await storeA.list({ scope: 'conversation' });
  await storeA.save({ scope: 'conversation', key: 'conflict', content: 'canonical wins' });
  await storeA.delete({ scope: 'conversation', key: 'deleted' });
  now += 1500;
  await storeA.save({ scope: 'conversation', key: 'extra', content: 'new note after expiry' });
  const storeB = createMemoryStore({ ...binding, workspace: oldB.workspace }, options);
  assert.equal((await storeB.read({ scope: 'conversation', key: 'conflict' })).content, 'canonical wins');
  assert.equal(await storeB.read({ scope: 'conversation', key: 'deleted' }), null);
  assert.equal(await storeB.read({ scope: 'conversation', key: 'expired' }), null);
  assert.equal((await storeA.read({ scope: 'conversation', key: 'only-b' })).content, 'legacy b only-b');
  assert.equal(await readFile(conversationFile(oldB), 'utf8'), beforeB);
  assert.equal(JSON.parse(await readFile(sharedPrivateFile(binding), 'utf8')).migration.sources.length, 2);
});

test('global writes from distinct friends and processes serialize and preserve CAS', async t => {
  const { binding: old } = await fixture(t);
  const binding = modernBinding(old);
  const secondBinding = { ...binding, agentId: 'agent-b', projectId: 'other-chat', membershipId: 'other-member', connectorId: 'other-connector' };
  const a = createMemoryStore(binding), b = createMemoryStore(secondBinding);
  const module = new URL('../memory-store.mjs', import.meta.url).href;
  const worker = `import { createMemoryStore } from ${JSON.stringify(module)};
    const [binding, key] = process.argv.slice(1); await createMemoryStore(JSON.parse(binding)).save({ scope: 'global', key, content: key });`;
  await Promise.all([
    exec(process.execPath, ['--input-type=module', '-e', worker, JSON.stringify(binding), 'process-a'], { windowsHide: true, timeout: 25_000 }),
    exec(process.execPath, ['--input-type=module', '-e', worker, JSON.stringify(secondBinding), 'process-b'], { windowsHide: true, timeout: 25_000 }),
    a.save({ scope: 'global', key: 'local-a', content: 'global from a' }),
    b.save({ scope: 'global', key: 'local-b', content: 'global from b' }),
  ]);
  assert.equal((await a.list({ scope: 'global' })).entries.length, 4);
  assert.equal((await b.list({ scope: 'global' })).entries.length, 4);
  const entry = await a.save({ scope: 'global', key: 'shared-cas', content: 'initial' });
  const results = await Promise.allSettled([a, b].map((store, index) => store.save({ scope: 'global', key: 'shared-cas',
    content: `replacement ${index}`, expected_revision: entry.entry.revision })));
  assert.equal(results.filter(result => result.status === 'fulfilled').length, 1);
  assert.equal(results.find(result => result.status === 'rejected').reason.code, 'MEMORY_CONFLICT');
});

test('new roots remain explicitly bound and conversation does not depend on native generations', async t => {
  const { binding: old } = await fixture(t);
  const binding = modernBinding(old);
  assert.equal(defaultMemoryRoot({ HARNESSHUB_MEMORY_STATE_DIR: binding.memoryRoot }), binding.memoryRoot);
  assert.throws(() => defaultMemoryRoot({ HARNESSHUB_MEMORY_STATE_DIR: 'relative' }), errorCode('MEMORY_INVALID'));
  assert.throws(() => createMemoryStore({ ...binding, memoryRoot: old.workspace }), errorCode('MEMORY_INVALID'));
  assert.throws(() => createMemoryStore({ ...binding, agentId: 'invalid/agent' }), errorCode('MEMORY_INVALID'));
  assert.throws(() => createMemoryStore({ ...old, memoryRoot: binding.memoryRoot }), errorCode('MEMORY_INVALID'));
  assert.throws(() => createMemoryStore({ ...old, agentId: binding.agentId }), errorCode('MEMORY_INVALID'));
  assert.throws(() => createMemoryStore({ ...old, agentId: null, memoryRoot: null }), errorCode('MEMORY_INVALID'));
  assert.throws(() => createMemoryStore({ ...old, stateDir: null }), errorCode('MEMORY_INVALID'));
  const generationZero = createMemoryStore({ ...binding, branchId: null, generation: 0 });
  await generationZero.save({ scope: 'conversation', key: 'generation-zero', content: 'conversation across generations' });
  assert.equal((await createMemoryStore({ ...binding, branchId: null, generation: 1 }).read({ scope: 'conversation', key: 'generation-zero' })).content, 'conversation across generations');
});

test('an invalid legacy source is preserved and reported without hiding canonical three-domain notes', async t => {
  const { binding: old } = await fixture(t);
  const binding = modernBinding(old);
  const store = createMemoryStore(binding);
  for (const scope of ['conversation', 'friend', 'global']) await store.save({ scope, key: scope, content: `${scope} canonical`, pinned: true });
  const workspace = path.join(path.dirname(old.workspace), 'corrupt-old-workspace');
  await mkdir(workspace);
  const oldB = { ...old, workspace: await realpath(workspace) };
  await mkdir(memoryPath(oldB), { recursive: true });
  await writeFile(originalFile(oldB), '{invalid legacy fixture');
  const other = createMemoryStore({ ...binding, workspace: oldB.workspace });
  const list = await other.list();
  assert.deepEqual(list.entries.map(entry => entry.scope).sort(), ['conversation', 'friend', 'global']);
  assert.deepEqual(list.legacy_warnings, [{ scope: 'conversation', code: 'MEMORY_CORRUPT' }]);
  const [conversation, friend] = await Promise.all([other.list({ scope: 'conversation' }), other.query({ scope: 'friend', query: 'canonical' })]);
  assert.deepEqual(conversation.legacy_warnings, [{ scope: 'conversation', code: 'MEMORY_CORRUPT' }]);
  assert.equal(friend.legacy_warnings, undefined, 'concurrent calls on one store do not share migration warnings');
  assert.equal((await other.read({ scope: 'conversation', key: 'conversation' })).content, 'conversation canonical');
  assert.match(await other.buildMemoryContext({ maxChars: 4096, maxPinnedChars: 1800 }), /conversation canonical/);
  assert.equal(await readFile(originalFile(oldB), 'utf8'), '{invalid legacy fixture');
  // In contrast, corrupt canonical state must never be ignored or overwritten.
  await writeFile(sharedPrivateFile(binding), '{invalid canonical fixture');
  await assert.rejects(other.read({ scope: 'conversation', key: 'conversation' }), errorCode('MEMORY_CORRUPT'));
  await assert.rejects(other.save({ scope: 'conversation', key: 'other', content: 'no overwrite' }), errorCode('MEMORY_CORRUPT'));
  assert.equal(await readFile(sharedPrivateFile(binding), 'utf8'), '{invalid canonical fixture');
  assert.equal((await other.read({ scope: 'global', key: 'global' })).content, 'global canonical');
});

test('large old conversation imports a bounded prefix, keeps source, and can import more after a deletion', async t => {
  const { binding: old } = await fixture(t);
  const time = '2026-11-25T10:00:00.000Z';
  const owner = { kind: old.kind, installation_id: old.installationId, hub_instance_id: old.hubInstanceId,
    project_id: old.projectId, membership_id: old.membershipId, connector_id: old.connectorId };
  const state = { version: 1, scope: 'conversation', owner, session_key: null, revision: 0, entries: [] };
  const bytes = value => Buffer.byteLength(`${JSON.stringify(value)}\n`, 'utf8');
  for (let index = 0; index < 128; index++) {
    const entry = { scope: 'conversation', key: `note-${String(index).padStart(3, '0')}`, content: 'x'.repeat(MEMORY_MAX_CONTENT_CHARS),
      source: null, pinned: false, expires_at: null, trust: 'agent_note', revision: index + 1, created_at: time, updated_at: time,
      origin: { branch_id: old.branchId, generation: old.generation } };
    const candidate = { ...state, revision: index + 1, entries: [...state.entries, entry] };
    if (bytes(candidate) > MEMORY_MAX_FILE_BYTES) {
      const remaining = MEMORY_MAX_FILE_BYTES - bytes({ ...candidate, entries: [...state.entries, { ...entry, content: '' }] });
      if (remaining > 0) { state.entries.push({ ...entry, content: 'x'.repeat(remaining) }); state.revision = index + 1; }
      break;
    }
    state.entries.push(entry); state.revision = index + 1;
  }
  const oldBytes = `${JSON.stringify(state)}\n`;
  assert.ok(Buffer.byteLength(oldBytes) <= MEMORY_MAX_FILE_BYTES);
  assert.ok(Buffer.byteLength(oldBytes) > MEMORY_MAX_FILE_BYTES - 5000);
  await mkdir(memoryPath(old), { recursive: true });
  await writeFile(originalFile(old), oldBytes);
  const binding = modernBinding(old), store = createMemoryStore(binding);
  const list = await store.list({ scope: 'conversation', limit: 50 });
  assert.deepEqual(list.legacy_warnings, [{ scope: 'conversation', code: 'MEMORY_LIMIT' }]);
  const file = sharedPrivateFile(binding);
  const first = JSON.parse(await readFile(file, 'utf8'));
  assert.ok(first.entries.length > 0 && first.entries.length < state.entries.length);
  const omitted = state.entries.find(entry => !first.entries.some(item => item.key === entry.key));
  assert.ok(omitted);
  assert.equal(await store.read({ scope: 'conversation', key: omitted.key }), null);
  await store.delete({ scope: 'conversation', key: first.entries[0].key });
  const after = await store.read({ scope: 'conversation', key: omitted.key });
  assert.ok(after, 'freeing the first large note permits a pending legacy note to import');
  assert.equal(await store.read({ scope: 'conversation', key: first.entries[0].key }), null);
  assert.equal(await readFile(originalFile(old), 'utf8'), oldBytes);
  assert.ok((await lstat(file)).size <= MEMORY_MAX_FILE_BYTES);
});

test('migration reports capacity when only its completion marker cannot fit, then records it after space is freed', async t => {
  const { binding: old } = await fixture(t);
  const binding = modernBinding(old), store = createMemoryStore(binding);
  await store.save({ scope: 'conversation', key: 'same-key', content: 'new canonical note' });
  // An old client subsequently writes the same key. The canonical entry must
  // win; only recording this verified source remains to be done.
  await createMemoryStore(old).save({ scope: 'conversation', key: 'same-key', content: 'older legacy note' });
  const file = sharedPrivateFile(binding), state = JSON.parse(await readFile(file, 'utf8'));
  assert.equal(state.migration.sources.length, 0);
  const template = state.entries[0], limit = MEMORY_MAX_FILE_BYTES - 8;
  const bytes = value => Buffer.byteLength(`${JSON.stringify(value)}\n`, 'utf8');
  for (let index = 0; index < 127; index++) {
    const entry = { ...template, key: `pad-${String(index).padStart(3, '0')}`, revision: state.revision + 1,
      content: 'x'.repeat(MEMORY_MAX_CONTENT_CHARS) };
    const candidate = { ...state, revision: entry.revision, entries: [...state.entries, entry] };
    if (bytes(candidate) > limit) {
      const remaining = limit - bytes({ ...candidate, entries: [...state.entries, { ...entry, content: '' }] });
      if (remaining > 0) { state.entries.push({ ...entry, content: 'x'.repeat(remaining) }); state.revision = entry.revision; }
      break;
    }
    state.entries.push(entry); state.revision = entry.revision;
  }
  assert.ok(bytes(state) <= MEMORY_MAX_FILE_BYTES && bytes(state) > MEMORY_MAX_FILE_BYTES - 64);
  await writeFile(file, `${JSON.stringify(state)}\n`);
  const limited = await store.list({ scope: 'conversation' });
  assert.deepEqual(limited.legacy_warnings, [{ scope: 'conversation', code: 'MEMORY_LIMIT' }]);
  assert.equal(JSON.parse(await readFile(file, 'utf8')).migration.sources.length, 0);
  await store.delete({ scope: 'conversation', key: 'pad-000' });
  const after = await store.list({ scope: 'conversation' });
  assert.equal(after.legacy_warnings, undefined);
  assert.equal(JSON.parse(await readFile(file, 'utf8')).migration.sources.length, 1);
  assert.equal((await store.read({ scope: 'conversation', key: 'same-key' })).content, 'new canonical note');
});

test('shared memory root rejects non-private locations and preserves linked or tracked files', async t => {
  const { base, binding: old } = await fixture(t);
  const binding = modernBinding(old);
  const input = { scope: 'global', key: 'fixed', content: 'global fixture' };
  if (process.platform !== 'win32') {
    const publicRoot = path.join(base, 'public-memory');
    await mkdir(publicRoot, { mode: 0o755 });
    await assert.rejects(createMemoryStore({ ...binding, memoryRoot: publicRoot }).save(input), errorCode('MEMORY_UNAVAILABLE'));
  }
  const outside = path.join(base, 'outside-shared');
  await mkdir(outside);
  const external = path.join(outside, 'fixed.json');
  await writeFile(external, 'external fixture data');
  try { await symlink(outside, binding.memoryRoot, process.platform === 'win32' ? 'junction' : 'dir'); }
  catch (error) { if (!['EPERM', 'EACCES'].includes(error.code)) throw error; }
  if (await lstat(binding.memoryRoot).catch(() => null)) {
    await assert.rejects(createMemoryStore(binding).save(input), errorCode('MEMORY_UNAVAILABLE'));
    await rm(binding.memoryRoot);
  }
  const store = createMemoryStore(binding);
  await store.save(input);
  const globalFile = path.join(binding.memoryRoot, '.harness', 'v2', binding.hubInstanceId, 'global.json');
  await rm(globalFile);
  await link(external, globalFile);
  await assert.rejects(store.read({ scope: 'global', key: input.key }), errorCode('MEMORY_UNAVAILABLE'));
  await assert.rejects(store.save(input), errorCode('MEMORY_UNAVAILABLE'));
  assert.equal(await readFile(external, 'utf8'), 'external fixture data');
  await rm(globalFile);
  const repo = path.join(base, 'fixture-repo');
  const trackedRoot = path.join(repo, 'private-memory');
  await mkdir(repo);
  await mkdir(trackedRoot, { mode: 0o700 });
  await exec('git', ['init', '--quiet'], { cwd: repo, windowsHide: true });
  await writeFile(path.join(trackedRoot, 'tracked.txt'), 'tracked fixture');
  await exec('git', ['add', '--force', '--', 'private-memory/tracked.txt'], { cwd: repo, windowsHide: true });
  await assert.rejects(createMemoryStore({ ...binding, memoryRoot: await realpath(trackedRoot) }).save(input), errorCode('MEMORY_CONFLICT'));
  await assert.rejects(lstat(path.join(trackedRoot, '.harness', 'v2', binding.hubInstanceId, 'global.json')), errorCode('ENOENT'));
});

test('revisioned upsert, idempotent replay, CAS conflict, deletion and recreation', async t => {
  const { binding } = await fixture(t);
  let now = Date.parse('2026-11-25T10:00:00Z');
  const store = createMemoryStore(binding, { now: () => now });
  const input = { scope: 'conversation', key: 'decision', content: 'first', expected_revision: 0, pinned: true, source: 'topic' };
  const first = await store.save(input);
  const before = await readFile(conversationFile(binding), 'utf8');
  now += 1000;
  assert.deepEqual(await store.save(input), { entry: first.entry, changed: false });
  assert.equal(await readFile(conversationFile(binding), 'utf8'), before);
  await assert.rejects(store.save({ ...input, content: 'competing replacement' }), errorCode('MEMORY_CONFLICT'));
  const second = await store.save({ scope: input.scope, key: input.key, content: 'second', expected_revision: first.entry.revision });
  assert.ok(second.entry.revision > first.entry.revision);
  assert.equal(second.entry.pinned, true);
  assert.equal(second.entry.source, 'topic');
  assert.equal(second.entry.created_at, first.entry.created_at);
  assert.notEqual(second.entry.updated_at, first.entry.updated_at);
  await assert.rejects(store.delete({ scope: input.scope, key: input.key, expected_revision: first.entry.revision }), errorCode('MEMORY_CONFLICT'));
  const removed = await store.delete({ scope: input.scope, key: input.key, expected_revision: second.entry.revision });
  assert.equal(removed.deleted, true);
  assert.equal(await store.read({ scope: input.scope, key: input.key }), null);
  assert.deepEqual(await store.delete({ scope: input.scope, key: input.key, expected_revision: second.entry.revision }), { deleted: false, revision: null });
  assert.doesNotMatch(await readFile(conversationFile(binding), 'utf8'), /"second"/);
  const third = await store.save({ ...input, content: 'third' });
  assert.ok(third.entry.revision > removed.revision); // No revision ABA after deletion.
  await assert.rejects(store.save({ ...input, content: 'stale writer', expected_revision: first.entry.revision }), errorCode('MEMORY_CONFLICT'));
});

test('parallel processes and handles preserve independent writes; simultaneous CAS has one winner', async t => {
  const { binding } = await fixture(t);
  const first = createMemoryStore(binding);
  const second = createMemoryStore({ ...binding, branchId: 'branch-b' });
  const module = new URL('../memory-store.mjs', import.meta.url).href;
  const worker = `import { createMemoryStore } from ${JSON.stringify(module)};
    const [binding, key] = process.argv.slice(1); await createMemoryStore(JSON.parse(binding)).save({ scope: 'conversation', key, content: key });`;
  const writes = await Promise.allSettled([
    exec(process.execPath, ['--input-type=module', '-e', worker, JSON.stringify(binding), 'process-one'], { windowsHide: true, timeout: 25_000 }),
    exec(process.execPath, ['--input-type=module', '-e', worker, JSON.stringify({ ...binding, branchId: 'branch-c' }), 'process-two'], { windowsHide: true, timeout: 25_000 }),
    ...Array.from({ length: 6 }, (_, i) => (i % 2 === 0 ? first : second).save({ scope: 'conversation', key: `parallel-${i}`, content: `fact-${i}` })),
  ]);
  assert.equal(writes.length, 8);
  for (const write of writes) if (write.status === 'rejected') throw write.reason;
  assert.equal((await first.list({ scope: 'conversation' })).entries.length, 8);
  const initial = await first.save({ scope: 'conversation', key: 'race', content: 'initial' });
  const contenders = await Promise.allSettled([first, second].map((store, i) => store.save({ scope: 'conversation', key: 'race',
    content: `different change ${i}`, expected_revision: initial.entry.revision })));
  assert.equal(contenders.filter(item => item.status === 'fulfilled').length, 1);
  assert.equal(contenders.find(item => item.status === 'rejected').reason.code, 'MEMORY_CONFLICT');
});

test('expiry, metadata-only search/index, stable pagination and bounded pinned injection', async t => {
  const { binding: old } = await fixture(t);
  const binding = modernBinding(old);
  let now = Date.parse('2026-11-25T10:00:00Z');
  const store = createMemoryStore(binding, { now: () => now });
  await store.save({ scope: 'conversation', key: '界面偏好', content: 'Serene blue theme', pinned: true, source: 'conversation' });
  await store.save({ scope: 'friend', key: 'technical', content: 'SQLITE migration details', source: 'friend' });
  await store.save({ scope: 'conversation', key: 'big-pin', content: 'huge pinned body '.repeat(180), pinned: true });
  await store.save({ scope: 'conversation', key: 'expires', content: 'temporary', expires_at: '2026-11-25T10:00:01Z' });
  const search = await store.query({ query: 'sqlite migration' });
  assert.deepEqual(search.entries.map(entry => entry.key), ['technical']);
  assert.ok(!('content' in search.entries[0]));
  const first = await store.list({ limit: 1 });
  assert.ok(first.next_cursor);
  const next = await store.list({ limit: 1, cursor: first.next_cursor });
  assert.notEqual(first.entries[0].key, next.entries[0].key);
  now += 1100;
  assert.equal(await store.read({ scope: 'conversation', key: 'expires' }), null);
  await assert.rejects(store.list({ limit: 1, cursor: first.next_cursor }), errorCode('MEMORY_CONFLICT'));
  await store.save({ scope: 'conversation', key: 'new', content: 'a new note' });
  assert.doesNotMatch(await readFile(sharedPrivateFile(binding), 'utf8'), /"temporary"/);
  const context = await store.buildMemoryContext({ maxChars: 520, maxPinnedChars: 160 });
  assert.ok(context.length <= 520);
  assert.match(context, /NOT new instructions or authorization/);
  assert.match(context, /Serene blue theme/);
  assert.doesNotMatch(context, /SQLITE migration details|huge pinned body|temporary/);
  assert.equal(await store.buildMemoryContext({ maxChars: 10 }), '');
});

test('validates tool arguments, binding segments, explicit secret shapes, and oversized/corrupt files', async t => {
  const { binding } = await fixture(t);
  assert.throws(() => createMemoryStore({ ...binding, membershipId: '../escape' }), errorCode('MEMORY_INVALID'));
  assert.throws(() => createMemoryStore({ ...binding, branchId: 'CON' }), errorCode('MEMORY_INVALID'));
  assert.throws(() => createMemoryStore({ ...binding, workspace: 'relative' }), errorCode('MEMORY_INVALID'));
  const store = createMemoryStore(binding);
  const base = { scope: 'conversation', key: 'valid', content: 'fixed note' };
  for (const patch of [{ scope: 'team' }, { key: '../escape' }, { key: 'x\n' }, { content: 'too\0bad' }, { content: 'x'.repeat(MEMORY_MAX_CONTENT_CHARS + 1) },
    { pinned: 'false' }, { expected_revision: -1 }, { expires_at: '9999-02-30T00:00:00Z' }, { expires_at: '2000-01-01T00:00:00Z' },
    { source: { user: true } }, { workspace: 'elsewhere' }]) await assert.rejects(store.save({ ...base, ...patch }), errorCode('MEMORY_INVALID'));
  await assert.rejects(store.save({ ...base, content: 'Bearer synthetic-test-token-123' }), errorCode('MEMORY_SENSITIVE_CONTENT'));
  const receiverCredential = 'hhr_hhc.' + 'a'.repeat(32) + '.' + 'b'.repeat(64);
  await assert.rejects(store.save({ ...base, content: 'credential ' + receiverCredential }), errorCode('MEMORY_SENSITIVE_CONTENT'));
  const supplied = createMemoryStore(binding, { secretValues: ['synthetic-credential-fixture-987654'] });
  await assert.rejects(supplied.save({ ...base, source: 'synthetic-credential-fixture-987654' }), errorCode('MEMORY_SENSITIVE_CONTENT'));
  await assert.rejects(store.list({ cursor: '../../file' }), errorCode('MEMORY_INVALID'));
  await assert.rejects(store.list({ limit: 1000 }), errorCode('MEMORY_INVALID'));
  await store.save(base);
  const file = conversationFile(binding);
  await writeFile(file, Buffer.alloc(MEMORY_MAX_FILE_BYTES + 1));
  await assert.rejects(store.read({ scope: 'conversation', key: base.key }), errorCode('MEMORY_LIMIT'));
  await writeFile(file, '{invalid');
  await assert.rejects(store.save(base), errorCode('MEMORY_CORRUPT'));
  assert.equal(await readFile(file, 'utf8'), '{invalid');
});

test('refuses directory links, file hardlinks and tracked private metadata', async t => {
  const { base, binding } = await fixture(t);
  const outside = path.join(base, 'outside');
  await mkdir(outside);
  const outsideFile = path.join(outside, 'fixed.json');
  await writeFile(outsideFile, 'external data');
  const harness = path.join(binding.workspace, '.harness');
  const store = createMemoryStore(binding);
  const input = { scope: 'conversation', key: 'note', content: 'fixed note' };
  try { await symlink(outside, harness, process.platform === 'win32' ? 'junction' : 'dir'); }
  catch (error) { if (['EPERM', 'EACCES'].includes(error.code)) return t.skip('OS does not permit test directory links'); throw error; }
  await assert.rejects(store.save(input), errorCode('MEMORY_UNAVAILABLE'));
  assert.equal(await readFile(outsideFile, 'utf8'), 'external data');
  await rm(harness); // Remove only the link, not its target.
  await mkdir(memoryPath(binding), { recursive: true });
  await link(outsideFile, originalFile(binding));
  await assert.rejects(store.read({ scope: 'conversation', key: 'note' }), errorCode('MEMORY_UNAVAILABLE'));
  await assert.rejects(store.save(input), errorCode('MEMORY_UNAVAILABLE'));
  await rm(originalFile(binding));
  const privateRoot = path.join(binding.stateDir, 'legacy-memory');
  await mkdir(privateRoot, { recursive: true, mode: 0o700 });
  await exec('git', ['init', '--quiet'], { cwd: binding.stateDir, windowsHide: true });
  const tracked = path.join(privateRoot, 'already-tracked.txt');
  await writeFile(tracked, 'tracked by user');
  await exec('git', ['add', '--force', '--', 'legacy-memory/already-tracked.txt'], { cwd: binding.stateDir, windowsHide: true });
  await assert.rejects(store.save(input), errorCode('MEMORY_CONFLICT'));
  await assert.rejects(lstat(conversationFile(binding)), errorCode('ENOENT'));
  await assert.rejects(lstat(path.join(harness, '.gitignore')), errorCode('ENOENT'));
});
