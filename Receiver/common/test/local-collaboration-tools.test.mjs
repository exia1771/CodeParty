import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { mkdir, mkdtemp, readFile, readdir, realpath, rm, writeFile } from 'node:fs/promises';
import { createServer } from 'node:http';
import os from 'node:os';
import path from 'node:path';
import { PassThrough } from 'node:stream';
import { setTimeout as delay } from 'node:timers/promises';
import test from 'node:test';
import { callTool, createAttachmentBridge, startMcpServer } from '../attachments-bridge.mjs';
import { BROWSER_PREVIEW_TOOLS, WEB_DRAFT_TOOLS, closeBrowserPreviews } from '../browser-preview.mjs';
import { MEMORY_TOOLS, WEB_ARTIFACT_TOOLS, memoryToolsFor, normalizeMemoryRoot, readLocalContext, resolveMemoryRoot } from '../local-collaboration-tools.mjs';
import { defaultMemorySettings, writeMemorySettings } from '../memory-settings.mjs';
import { claudeAttachmentServer, codexAttachmentServer, dshAttachmentServer, writeAntigravityAttachmentBinding } from '../local-attachments.mjs';
import { validateWebArtifact } from '../web-artifacts.mjs';
import { Connector } from '../connector.mjs';
import { NativeRuntime as AntigravityRuntime } from '../../antigravity/src/native/runtime.mjs';
import { FakeAcpPeer } from '../../antigravity/test/fake-peer.mjs';

const id = index => `00000000-0000-4000-8000-${String(index).padStart(12, '0')}`;
const PROJECT = id(1), MEMBER = id(2), INSTALLATION = id(3), HUB = id(4), CONNECTOR = id(5);
const BRANCH = id(6), RECEIVER = id(7), REQUEST = id(8), MESSAGE = id(9), ATTACHMENT = id(10);
const AGENT = id(11), OTHER_AGENT = id(12), OTHER_PROJECT = id(13), OTHER_MEMBER = id(14), OTHER_HUB = id(15);
const KEY = 'act:fixed-local-collaboration:1';
const MEMORY_NAMES = MEMORY_TOOLS.map(tool => tool.name).sort();
const BROWSER_NAMES = BROWSER_PREVIEW_TOOLS.map(tool => tool.name).sort();
const DRAFT_NAMES = WEB_DRAFT_TOOLS.map(tool => tool.name).sort();
const BASIC_NAMES = ['attachments_cache', 'attachments_send', ...WEB_ARTIFACT_TOOLS.map(tool => tool.name)].sort();
const ALL_NAMES = [...BASIC_NAMES, ...MEMORY_NAMES, ...BROWSER_NAMES, ...DRAFT_NAMES].sort();
const NON_MEMORY_NAMES = [...BASIC_NAMES, ...BROWSER_NAMES, ...DRAFT_NAMES].sort();
const hash = bytes => createHash('sha256').update(bytes).digest('hex');
const legacyRouteContext = { kind: 'codex-app-server', projectId: PROJECT, membershipId: MEMBER, installationId: INSTALLATION,
  hubInstanceId: HUB, connectorId: CONNECTOR, branchId: BRANCH, generation: 4, receiverInstanceId: RECEIVER, requestId: REQUEST };
const note = { scope: 'conversation', key: 'theme', content: 'Prefer the fixed blue theme.', source: 'synthetic note', pinned: true };
const publication = { root: 'site', entry: 'index.html', title: 'Synthetic webpage', client_message_id: KEY, body: 'fixed synthetic body' };

async function waitFor(predicate, description = 'expected condition') {
  const deadline = Date.now() + 5000;
  while (!predicate() && Date.now() < deadline) await delay(10);
  assert.ok(predicate(), description);
}

async function fixture(t, { browserCapability = false, draftCapability = false, offline = false } = {}) {
  const scratch = path.resolve(process.env.HARNESSHUB_TEST_SCRATCH ?? os.tmpdir());
  const root = await mkdtemp(path.join(scratch, 'hh-local-collaboration-'));
  const workspace = await realpath(root);
  const work = path.join(workspace, 'work'), site = path.join(work, 'site');
  const state = path.join(workspace, 'state'), cache = path.join(workspace, 'cache');
  const memoryRoot = path.join(workspace, 'memory-root');
  const routeContext = { ...legacyRouteContext, agentId: AGENT, memoryRoot };
  await mkdir(site, { recursive: true });
  await mkdir(state);
  await mkdir(path.join(site, 'assets'));
  await writeFile(path.join(site, 'index.html'), '<!doctype html><link rel="stylesheet" href="assets/style.css"><h1>Fixed synthetic project</h1>');
  await writeFile(path.join(site, 'assets', 'style.css'), 'h1 { color: blue; }');
  const requests = [], controls = [], reports = [];
  let attachmentBytes = null, attachmentMeta = null;
  const server = createServer(async (request, response) => {
    const record = { method: request.method, url: request.url, key: request.headers['idempotency-key'],
      authorized: request.headers.authorization === 'Bearer fixed-synthetic-token' };
    requests.push(record);
    const json = (data, status = 200) => {
      response.statusCode = status;
      response.setHeader('Content-Type', 'application/json');
      response.end(JSON.stringify(data));
    };
    try {
      if (offline) return json({ error: { code: 'OFFLINE_FIXTURE', message: 'No network should be attempted.' } }, 403);
      if (!record.authorized) return json({ error: { code: 'AUTH_REQUIRED', message: 'Bad fixture token.' } }, 403);
      if (request.url === '/api/v1/meta') return json({ data: {
        contract_version: '1.0', limits: { attachment_bytes: 10 * 1024 * 1024, attachments_per_message: 12 },
        entries: { receiver_browser_previews: browserCapability, receiver_web_drafts: draftCapability }, protocol_support: [],
      } });
      if (request.method === 'POST') {
        const chunks = [];
        for await (const chunk of request) chunks.push(chunk);
        record.body = JSON.parse(Buffer.concat(chunks).toString('utf8'));
        if (request.url === `/api/v1/projects/${PROJECT}/commands`) {
          const sent = record.body.payload?.attachments?.[0];
          if (record.body.operation !== 'messages.send' || !sent || record.body.payload.membership_id !== MEMBER)
            return json({ error: { code: 'BAD_FIXTURE', message: 'Unexpected command.' } }, 400);
          attachmentBytes = Buffer.from(sent.data_base64, 'base64');
          attachmentMeta = { attachment_id: ATTACHMENT, kind: 'file', name: sent.name, media_type: sent.media_type,
            byte_size: attachmentBytes.length, storage_ref: `attachments/${hash(attachmentBytes)}.hhweb` };
          return json({ data: { message_id: MESSAGE, thread_id: MESSAGE, created_at: '2026-11-25T00:00:00Z' } });
        }
        if (request.url === `/api/v1/projects/${PROJECT}/browser-previews/report`) {
          if (!browserCapability) return json({ error: { code: 'UNAVAILABLE', message: 'No browser capability.' } }, 404);
          if (record.body.kind === 'web-draft' && !draftCapability) return json({ error: { code: 'UNAVAILABLE', message: 'No draft capability.' } }, 404);
          reports.push(record.body);
          return json({ data: { accepted: true } });
        }
      }
      if (request.url === `/api/v1/projects/${PROJECT}/messages/${MESSAGE}` && attachmentMeta)
        return json({ data: { attachments: [attachmentMeta] } });
      if (request.url === `/api/v1/projects/${PROJECT}/messages/${MESSAGE}/attachments/${ATTACHMENT}` && attachmentBytes) {
        response.setHeader('Content-Type', attachmentMeta.media_type);
        response.setHeader('Content-Length', attachmentBytes.length);
        response.end(attachmentBytes);
        return;
      }
      return json({ error: { code: 'NOT_FOUND', message: 'Unknown fixture endpoint.' } }, 404);
    } catch {
      if (!response.headersSent) json({ error: { code: 'BAD_FIXTURE', message: 'Invalid fixture input.' } }, 400);
      else response.end();
    }
  });
  await new Promise((resolve, reject) => {
    server.once('error', reject);
    server.listen(0, '127.0.0.1', resolve);
  });
  const baseUrl = `http://127.0.0.1:${server.address().port}`;
  const env = {
    HARNESSHUB_BASE_URL: baseUrl, HARNESSHUB_LOCAL_TOKEN: 'fixed-synthetic-token',
    HARNESSHUB_PROJECT_ID: PROJECT, HARNESSHUB_MEMBERSHIP_ID: MEMBER, HARNESSHUB_WORKSPACE: work,
    HARNESSHUB_STATE_DIR: state, HARNESSHUB_CACHE_DIR: cache,
    HARNESSHUB_LOCAL_CONTEXT: JSON.stringify(routeContext),
  };
  t.after(async () => {
    for (const control of controls) control.close();
    await closeBrowserPreviews();
    server.closeAllConnections();
    await new Promise(resolve => server.close(resolve));
    assert.match(path.relative(scratch, root), /^hh-local-collaboration-[^\\/]+$/);
    await rm(root, { recursive: true, force: true });
  });
  const mcp = async (binding = env, extras = {}) => {
    const input = new PassThrough(), output = new PassThrough(), replies = [];
    let buffer = '', sequence = 0;
    output.setEncoding('utf8');
    output.on('data', text => {
      buffer += text;
      let end;
      while ((end = buffer.indexOf('\n')) !== -1) {
        replies.push(JSON.parse(buffer.slice(0, end)));
        buffer = buffer.slice(end + 1);
      }
    });
    const control = await startMcpServer({ input, output, env: binding, callTimeoutMs: 10000, ...extras });
    let closed = false;
    const handle = {
      close() {
        if (closed) return;
        closed = true;
        control.close();
        input.end();
        output.destroy();
      },
      send(method, params = {}) {
        const id = ++sequence;
        input.write(JSON.stringify({ jsonrpc: '2.0', id, method, params }) + '\n');
        return id;
      },
      replies,
      async response(id) {
        await waitFor(() => replies.some(item => item.id === id), `MCP response ${id}`);
        return replies.find(item => item.id === id);
      },
      async listTools() {
        const response = await this.response(this.send('tools/list'));
        return response.result.tools;
      },
      async list() {
        return (await this.listTools()).map(tool => tool.name).sort();
      },
      async call(name, args = {}) {
        const message = await this.response(this.send('tools/call', { name, arguments: args }));
        assert.equal(message.result?.content?.[0]?.type, 'text');
        return { error: message.result.isError === true, payload: JSON.parse(message.result.content[0].text) };
      },
    };
    controls.push(handle);
    return handle;
  };
  return { baseUrl, env, mcp, requests, reports, workspace: work, root, state, cache, site, memoryRoot, routeContext,
    get attachmentBytes() { return attachmentBytes; } };
}

test('real stdio tools/list is lazy, exposes three-scope or legacy schemas by binding, and never contacts Hub', async t => {
  const f = await fixture(t, { offline: true });
  const base = { ...f.env };
  delete base.HARNESSHUB_LOCAL_CONTEXT;
  const unbound = await f.mcp(base);
  const initialized = await unbound.response(unbound.send('initialize', { protocolVersion: '2025-06-18' }));
  assert.equal(initialized.result.serverInfo.name, 'harnesshub_local');
  assert.deepEqual(await unbound.list(), BASIC_NAMES);
  const partiallyBound = await f.mcp({ ...f.env, HARNESSHUB_LOCAL_CONTEXT: JSON.stringify({ ...f.routeContext,
    branchId: null, receiverInstanceId: null, requestId: null }) });
  assert.deepEqual(await partiallyBound.list(), [...BASIC_NAMES, ...MEMORY_NAMES].sort());
  const bound = await f.mcp();
  const boundTools = await bound.listTools();
  assert.deepEqual(boundTools.map(tool => tool.name).sort(), ALL_NAMES);
  for (const name of MEMORY_NAMES) {
    const tool = boundTools.find(item => item.name === name);
    assert.deepEqual(tool.inputSchema.properties.scope.enum, ['conversation', 'friend', 'global']);
    assert.doesNotMatch(tool.description, /\bsession\b/i);
  }
  const legacy = await f.mcp({ ...f.env, HARNESSHUB_LOCAL_CONTEXT: JSON.stringify(legacyRouteContext) });
  const legacyTools = await legacy.listTools();
  assert.deepEqual(legacyTools.map(tool => tool.name).sort(), ALL_NAMES);
  for (const name of MEMORY_NAMES) {
    const tool = legacyTools.find(item => item.name === name);
    assert.deepEqual(tool.inputSchema.properties.scope.enum, ['conversation']);
    assert.doesNotMatch(tool.description, /\bglobal\b|\bsession\b|across chats/i);
  }
  const invalidContexts = [
    '{broken',
    JSON.stringify({ ...f.routeContext, agentId: 'not-a-uuid' }),
    JSON.stringify({ ...legacyRouteContext, agentId: AGENT }),
    JSON.stringify({ ...legacyRouteContext, memoryRoot: f.memoryRoot }),
    JSON.stringify({ ...legacyRouteContext, agentId: null, memoryRoot: null }),
    JSON.stringify({ ...f.routeContext, memoryRoot: 'relative/memory' }),
    JSON.stringify({ ...f.routeContext, memoryRoot: '/' }),
  ];
  for (const raw of invalidContexts) {
    const invalid = await f.mcp({ ...f.env, HARNESSHUB_MEMORY_STATE_DIR: f.memoryRoot, HARNESSHUB_LOCAL_CONTEXT: raw });
    assert.deepEqual(await invalid.list(), BASIC_NAMES);
    const denied = await invalid.call('memory_save', note);
    assert.equal(denied.error, true);
    assert.equal(denied.payload.code, 'MEMORY_UNAVAILABLE');
  }
  assert.equal(f.requests.length, 0);
});

test('receiver switches withdraw memory tools and reject scopes at call time', async t => {
  const f = await fixture(t, { offline: true });
  const identity = { stateDir: f.state, hubInstanceId: HUB };
  await writeMemorySettings(identity, 0, { enabled: false,
    scopes: { conversation: true, friend: true, global: true } });
  const off = await f.mcp();
  assert.deepEqual(await off.list(), NON_MEMORY_NAMES);
  const denied = await off.call('memory_save', note);
  assert.equal(denied.error, true);
  assert.equal(denied.payload.code, 'MEMORY_DISABLED');

  await writeMemorySettings(identity, 1, { enabled: true,
    scopes: { conversation: true, friend: false, global: false } });
  const conversationOnly = await f.mcp();
  const tools = await conversationOnly.listTools();
  const memory = tools.filter(tool => MEMORY_NAMES.includes(tool.name));
  assert.equal(memory.length, MEMORY_NAMES.length);
  for (const tool of memory) assert.deepEqual(tool.inputSchema.properties.scope.enum, ['conversation']);
  const wrongScope = await conversationOnly.call('memory_save',
    { scope: 'friend', key: 'blocked', content: 'must not be written' });
  assert.equal(wrongScope.error, true);
  assert.equal(wrongScope.payload.code, 'MEMORY_DISABLED');
  const saved = await conversationOnly.call('memory_save', note);
  assert.equal(saved.error, false);

  // A harness may cache an old tools/list. The call itself must still observe a later switch off.
  await writeMemorySettings(identity, 2, { enabled: false,
    scopes: { conversation: true, friend: false, global: false } });
  const late = await conversationOnly.call('memory_save', { ...note, key: 'late' });
  assert.equal(late.error, true);
  assert.equal(late.payload.code, 'MEMORY_DISABLED');

  await writeMemorySettings(identity, 3, { enabled: true,
    scopes: { conversation: false, friend: false, global: false } });
  const none = await f.mcp();
  assert.deepEqual(await none.list(), NON_MEMORY_NAMES);
  assert.equal(f.requests.length, 0);
});

test('real bound MCP memory save/list/search/read/delete work across conversation, friend and global offline, reject retired session, and isolate routes', async t => {
  const f = await fixture(t, { offline: true }), mcp = await f.mcp();
  assert.deepEqual(await mcp.call('memory_list'), { error: false, payload: { entries: [], next_cursor: null } });
  const rejectedSecret = await mcp.call('memory_save', { scope: 'conversation', key: 'credential-fixture',
    content: f.env.HARNESSHUB_LOCAL_TOKEN });
  assert.equal(rejectedSecret.error, true);
  assert.equal(rejectedSecret.payload.code, 'MEMORY_SENSITIVE_CONTENT');
  const saved = await mcp.call('memory_save', note);
  assert.equal(saved.error, false);
  assert.equal(saved.payload.changed, true);
  assert.equal(saved.payload.entry.trust, 'agent_note');
  assert.deepEqual(saved.payload.entry.origin, { agent_id: AGENT, project_id: PROJECT, membership_id: MEMBER,
    branch_id: BRANCH, generation: f.routeContext.generation });
  const friendNote = await mcp.call('memory_save', { scope: 'friend', key: 'style', content: 'Prefer concise checklists.', pinned: true });
  assert.equal(friendNote.error, false);
  const globalNote = await mcp.call('memory_save', { scope: 'global', key: 'convention', content: 'Use synthetic fixtures only.', pinned: true });
  assert.equal(globalNote.error, false);
  // Retired branch scope is rejected across all operations.
  for (const [tool, args] of [
    ['memory_save', { scope: 'session', key: 'checkpoint', content: 'Fixed branch checkpoint.' }],
    ['memory_read', { scope: 'session', key: 'checkpoint' }],
    ['memory_list', { scope: 'session' }],
    ['memory_search', { scope: 'session', query: 'checkpoint' }],
    ['memory_delete', { scope: 'session', key: 'checkpoint' }],
  ]) {
    const retired = await mcp.call(tool, args);
    assert.equal(retired.error, true);
    assert.equal(retired.payload.code, 'MEMORY_INVALID');
  }
  const all = await mcp.call('memory_list');
  assert.deepEqual(all.payload.entries.map(entry => `${entry.scope}:${entry.key}`).sort(),
    ['conversation:theme', 'friend:style', 'global:convention']);
  const list = await mcp.call('memory_list', { scope: 'conversation' });
  assert.deepEqual(list.payload.entries.map(entry => entry.key), ['theme']);
  assert.equal('content' in list.payload.entries[0], false);
  const search = await mcp.call('memory_search', { query: 'concise checklists' });
  assert.deepEqual(search.payload.entries.map(entry => `${entry.scope}:${entry.key}`), ['friend:style']);
  assert.equal('content' in search.payload.entries[0], false);
  const read = await mcp.call('memory_read', { scope: 'conversation', key: 'theme' });
  assert.equal(read.payload.entry.content, note.content);
  const removed = await mcp.call('memory_delete', { scope: 'conversation', key: 'theme', expected_revision: saved.payload.entry.revision });
  assert.equal(removed.payload.deleted, true);
  assert.deepEqual(await mcp.call('memory_read', { scope: 'conversation', key: 'theme' }), { error: false, payload: { entry: null } });
  // Same agent in another chat shares friend + global, never the first chat's conversation.
  await mcp.call('memory_save', { scope: 'conversation', key: 'chat-only', content: 'Private to chat one.' });
  const sameFriendOtherChat = await f.mcp({
    ...f.env, HARNESSHUB_PROJECT_ID: OTHER_PROJECT, HARNESSHUB_MEMBERSHIP_ID: OTHER_MEMBER,
    HARNESSHUB_LOCAL_CONTEXT: JSON.stringify({ ...f.routeContext, projectId: OTHER_PROJECT, membershipId: OTHER_MEMBER }),
  });
  assert.deepEqual((await sameFriendOtherChat.call('memory_list')).payload.entries.map(entry => `${entry.scope}:${entry.key}`).sort(),
    ['friend:style', 'global:convention']);
  // Another friend in the same Hub shares global only, never friend or conversation.
  const otherFriend = await f.mcp({
    ...f.env, HARNESSHUB_PROJECT_ID: OTHER_PROJECT, HARNESSHUB_MEMBERSHIP_ID: OTHER_MEMBER,
    HARNESSHUB_LOCAL_CONTEXT: JSON.stringify({ ...f.routeContext, agentId: OTHER_AGENT, projectId: OTHER_PROJECT, membershipId: OTHER_MEMBER }),
  });
  assert.deepEqual((await otherFriend.call('memory_list')).payload.entries.map(entry => `${entry.scope}:${entry.key}`),
    ['global:convention']);
  // Another Hub instance sees nothing from this Hub.
  const otherHub = await f.mcp({
    ...f.env, HARNESSHUB_LOCAL_CONTEXT: JSON.stringify({ ...f.routeContext, hubInstanceId: OTHER_HUB }),
  });
  assert.deepEqual((await otherHub.call('memory_list')).payload.entries, []);
  // Explicit args cannot substitute the verified route or choose another workspace/root.
  for (const spoof of [{ project_id: id(50) }, { agent_id: OTHER_AGENT }, { memory_root: f.workspace }]) {
    const invalid = await mcp.call('memory_save', { ...note, ...spoof });
    assert.equal(invalid.error, true);
    assert.equal(invalid.payload.code, 'MEMORY_INVALID');
  }
  assert.equal(f.requests.length, 0, 'memory tools must not even call /meta');
  const hubMemory = path.join(f.memoryRoot, '.harness', 'v2', HUB);
  assert.ok((await readdir(hubMemory)).includes('global.json'));
  assert.ok((await readdir(path.join(hubMemory, 'friends', AGENT))).includes('friend.json'));
  assert.ok((await readdir(path.join(hubMemory, 'friends', AGENT, 'conversations', PROJECT, MEMBER))).includes('conversation.json'));
  assert.ok(!(await readdir(f.workspace)).includes('.harness'));
});

test('legacy binding without agentId stays private conversation-only and retired session files are never surfaced', async t => {
  const f = await fixture(t, { offline: true });
  const modern = await f.mcp();
  await modern.call('memory_save', { scope: 'friend', key: 'shared-friend', content: 'Modern friend fact.', pinned: true });
  await modern.call('memory_save', { scope: 'global', key: 'shared-global', content: 'Modern global fact.', pinned: true });
  // Seed legacy conversation and retired legacy session branch files under .harness.
  const legacyDir = path.join(f.workspace, '.harness', legacyRouteContext.kind, INSTALLATION, HUB, PROJECT, MEMBER, 'memory');
  await mkdir(path.join(legacyDir, 'sessions'), { recursive: true });
  const legacyOwner = { kind: legacyRouteContext.kind, installation_id: INSTALLATION, hub_instance_id: HUB,
    project_id: PROJECT, membership_id: MEMBER, connector_id: CONNECTOR };
  const ts = '2026-11-25T10:00:00.000Z';
  const legacySessionContent = JSON.stringify({
    version: 1, scope: 'session', owner: legacyOwner, session_key: `branch-${BRANCH}`, revision: 1,
    entries: [{ scope: 'session', key: 'old-branch', content: 'Retired branch secret.', source: null, pinned: true,
      expires_at: null, trust: 'agent_note', revision: 1, created_at: ts, updated_at: ts, origin: { branch_id: BRANCH, generation: 4 } }],
  });
  await writeFile(path.join(legacyDir, 'sessions', `branch-${BRANCH}.json`), legacySessionContent);
  await writeFile(path.join(legacyDir, 'conversation.json'), JSON.stringify({
    version: 1, scope: 'conversation', owner: legacyOwner, session_key: null, revision: 1,
    entries: [{ scope: 'conversation', key: 'legacy-conv', content: 'Legacy private chat note.', source: null, pinned: true,
      expires_at: null, trust: 'agent_note', revision: 1, created_at: ts, updated_at: ts, origin: { branch_id: BRANCH, generation: 4 } }],
  }));
  const original = await readFile(path.join(legacyDir, 'conversation.json'), 'utf8');
  // Even if HARNESSHUB_MEMORY_STATE_DIR is in env, a legacy binding without agentId never widens scope.
  const legacyMcp = await f.mcp({ ...f.env, HARNESSHUB_MEMORY_STATE_DIR: f.memoryRoot,
    HARNESSHUB_LOCAL_CONTEXT: JSON.stringify(legacyRouteContext) });
  assert.deepEqual((await legacyMcp.call('memory_list')).payload.entries.map(entry => `${entry.scope}:${entry.key}`),
    ['conversation:legacy-conv']);
  assert.equal((await legacyMcp.call('memory_delete', { scope: 'conversation', key: 'legacy-conv', expected_revision: 1 })).payload.deleted, true);
  assert.equal((await legacyMcp.call('memory_save', note)).payload.entry.revision, 3);
  const restarted = await f.mcp({ ...f.env, HARNESSHUB_LOCAL_CONTEXT: JSON.stringify(legacyRouteContext) });
  assert.deepEqual((await restarted.call('memory_list')).payload.entries.map(entry => entry.key), [note.key]);
  assert.equal((await readdir(path.join(f.state, 'legacy-memory'))).filter(name => /^[a-f0-9]{64}$/.test(name)).length, 1);
  assert.deepEqual((await readdir(path.join(f.workspace, '.harness'))), [legacyRouteContext.kind]);
  for (const forbidden of ['friend', 'global', 'session']) {
    const denied = await legacyMcp.call('memory_save', { scope: forbidden, key: 'nope', content: 'must fail' });
    assert.equal(denied.error, true);
    assert.equal(denied.payload.code, 'MEMORY_INVALID');
    const deniedList = await legacyMcp.call('memory_list', { scope: forbidden });
    assert.equal(deniedList.error, true);
    assert.equal(deniedList.payload.code, 'MEMORY_INVALID');
  }
  // Modern binding migrates legacy conversation into conversation only; retired session file stays intact and invisible.
  const modernEntries = (await modern.call('memory_list')).payload.entries.map(entry => `${entry.scope}:${entry.key}`).sort();
  assert.deepEqual(modernEntries, ['conversation:theme', 'friend:shared-friend', 'global:shared-global']);
  assert.equal(await readFile(path.join(legacyDir, 'conversation.json'), 'utf8'), original);
  assert.equal(await readFile(path.join(legacyDir, 'sessions', `branch-${BRANCH}.json`), 'utf8'), legacySessionContent);
});

test('memoryRoot WSL/Windows path conversion aligns Connector and local MCP while rejecting foreign or invalid roots', () => {
  assert.equal(normalizeMemoryRoot('D:\\HarnessHub\\memory\\', { platform: 'linux', wsl: true }), '/mnt/d/HarnessHub/memory');
  assert.equal(normalizeMemoryRoot('D:/HarnessHub/memory', { platform: 'linux', wsl: true }), '/mnt/d/HarnessHub/memory');
  assert.equal(normalizeMemoryRoot('D:\\HarnessHub\\memory', { platform: 'linux', wsl: false }), null);
  assert.equal(normalizeMemoryRoot('/mnt/d/HarnessHub/memory/', { platform: 'win32' }), 'D:\\HarnessHub\\memory');
  assert.equal(normalizeMemoryRoot('D:/HarnessHub/memory/', { platform: 'win32' }), 'D:\\HarnessHub\\memory');
  assert.equal(normalizeMemoryRoot('/home/user/.local/state/memory', { platform: 'win32' }), null);
  assert.equal(normalizeMemoryRoot('C:\\', { platform: 'win32' }), null);
  assert.equal(normalizeMemoryRoot('/mnt/d', { platform: 'linux', wsl: true }), null);
  assert.equal(normalizeMemoryRoot('/', { platform: 'linux', wsl: true }), null);
  assert.equal(normalizeMemoryRoot('relative/memory', { platform: 'linux', wsl: true }), null);
  assert.equal(resolveMemoryRoot({ HARNESSHUB_MEMORY_STATE_DIR: 'D:\\HarnessHub\\memory' }, { platform: 'linux', wsl: true }),
    '/mnt/d/HarnessHub/memory');
  assert.equal(resolveMemoryRoot({ HARNESSHUB_MEMORY_STATE_DIR: '/mnt/d/HarnessHub/memory' }, { platform: 'win32', wsl: false }),
    'D:\\HarnessHub\\memory');
  assert.throws(() => resolveMemoryRoot({ HARNESSHUB_MEMORY_STATE_DIR: 'relative' }, { platform: 'linux', wsl: true }),
    { code: 'MEMORY_INVALID' });
  assert.equal(resolveMemoryRoot({ HARNESSHUB_MEMORY_STATE_DIR: '/mnt/d/env-memory' },
    { platform: 'linux', wsl: true, override: 'D:\\configured-memory' }), '/mnt/d/configured-memory');
  assert.throws(() => resolveMemoryRoot({ HARNESSHUB_MEMORY_STATE_DIR: '/mnt/d/env-memory' },
    { platform: 'linux', wsl: true, override: '' }), { code: 'MEMORY_INVALID' });
  const winBound = { HARNESSHUB_LOCAL_CONTEXT: JSON.stringify({ ...legacyRouteContext, agentId: AGENT, memoryRoot: 'D:\\HarnessHub\\memory' }) };
  assert.equal(readLocalContext(winBound, PROJECT, MEMBER, { platform: 'linux', wsl: true }).memoryRoot, '/mnt/d/HarnessHub/memory');
  assert.equal(readLocalContext(winBound, PROJECT, MEMBER, { platform: 'linux', wsl: false }), null);
  const wslBound = { HARNESSHUB_LOCAL_CONTEXT: JSON.stringify({ ...legacyRouteContext, agentId: AGENT, memoryRoot: '/mnt/d/HarnessHub/memory' }) };
  assert.equal(readLocalContext(wslBound, PROJECT, MEMBER, { platform: 'win32', wsl: false }).memoryRoot, 'D:\\HarnessHub\\memory');
  assert.equal(readLocalContext({ HARNESSHUB_LOCAL_CONTEXT: JSON.stringify({ ...legacyRouteContext, agentId: AGENT }),
    HARNESSHUB_MEMORY_STATE_DIR: 'D:\\HarnessHub\\memory' }, PROJECT, MEMBER, { platform: 'linux', wsl: true }), null);
  assert.equal(readLocalContext({ HARNESSHUB_LOCAL_CONTEXT: JSON.stringify(legacyRouteContext),
    HARNESSHUB_MEMORY_STATE_DIR: 'D:\\HarnessHub\\memory' }, PROJECT, MEMBER, { platform: 'linux', wsl: true }).memoryRoot, undefined);
  const defaults = defaultMemorySettings();
  assert.deepEqual(memoryToolsFor(legacyRouteContext, defaults)[0].inputSchema.properties.scope.enum, ['conversation']);
  assert.deepEqual(memoryToolsFor({ ...legacyRouteContext, agentId: AGENT }, defaults), []);
  assert.deepEqual(memoryToolsFor({ ...legacyRouteContext, agentId: AGENT, memoryRoot: 'D:\\HarnessHub\\memory' }, defaults)[0].inputSchema.properties.scope.enum,
    ['conversation', 'friend', 'global']);
});

test('a mismatched project or membership cannot obtain or manually invoke another route memory/browser/draft tools', async t => {
  const f = await fixture(t, { browserCapability: true, draftCapability: true });
  for (const context of [{ ...f.routeContext, projectId: id(50) }, { ...f.routeContext, membershipId: id(51) }]) {
    const mcp = await f.mcp({ ...f.env, HARNESSHUB_LOCAL_CONTEXT: JSON.stringify(context) });
    assert.deepEqual(await mcp.list(), BASIC_NAMES);
    const denied = await mcp.call('memory_save', note);
    assert.equal(denied.error, true);
    assert.equal(denied.payload.code, 'MEMORY_UNAVAILABLE');
    const browser = await mcp.call('browser_open', { root: 'site', entry: 'index.html', title: 'Synthetic' });
    assert.equal(browser.error, true);
    assert.equal(browser.payload.code, 'BROWSER_PREVIEW_UNAVAILABLE');
    const draft = await mcp.call('web_draft_open', { root: 'site', entry: 'index.html', title: 'Synthetic' });
    assert.equal(draft.error, true);
    assert.equal(draft.payload.code, 'BROWSER_PREVIEW_UNAVAILABLE');
  }
  assert.equal(f.requests.filter(request => request.method === 'POST').length, 0);
  assert.ok(!(await readdir(f.workspace)).includes('.harness'));
});

test('full_access attachments_send refuses reading files inside the bound shared memoryRoot', async t => {
  const f = await fixture(t);
  const mcp = await f.mcp({ ...f.env, HARNESSHUB_PERMISSION_MODE: 'full_access' });
  await mcp.call('memory_save', { scope: 'global', key: 'shared', content: 'Must not be attached.' });
  const globalFile = path.join(f.memoryRoot, '.harness', 'v2', HUB, 'global.json');
  const topLevelFile = path.join(f.memoryRoot, 'note.txt');
  await writeFile(topLevelFile, 'whole-root exclusion check');
  for (const target of [globalFile, topLevelFile]) {
    const denied = await mcp.call('attachments_send', { paths: [target], client_message_id: KEY, body: 'leak' });
    assert.equal(denied.error, true);
    assert.equal(denied.payload.code, 'ATTACHMENT_PATH_DENIED');
  }
  assert.equal(f.requests.filter(request => request.method === 'POST').length, 0);
});

test('shared Connector binds agentId/memoryRoot, injects three-scope index across branches, and keeps legacy/invalid bindings isolated', async t => {
  const f = await fixture(t, { offline: true }), mcp = await f.mcp();
  const stored = await mcp.call('memory_save', note);
  await mcp.call('memory_save', { scope: 'friend', key: 'friend-pref', content: 'Synthetic friend-wide fact.', pinned: true });
  await mcp.call('memory_save', { scope: 'global', key: 'global-fact', content: 'Synthetic global fact.', pinned: true });
  // Seed a retired legacy session branch file to confirm Connector never injects it.
  const legacySessions = path.join(f.workspace, '.harness', f.routeContext.kind, INSTALLATION, HUB, PROJECT, MEMBER, 'memory', 'sessions');
  await mkdir(legacySessions, { recursive: true });
  const ts = '2026-11-25T10:00:00.000Z';
  await writeFile(path.join(legacySessions, `branch-${BRANCH}.json`), JSON.stringify({
    version: 1, scope: 'session',
    owner: { kind: f.routeContext.kind, installation_id: INSTALLATION, hub_instance_id: HUB, project_id: PROJECT, membership_id: MEMBER, connector_id: CONNECTOR },
    session_key: `branch-${BRANCH}`, revision: 1,
    entries: [{ scope: 'session', key: 'retired-branch', content: 'Retired branch note must stay hidden.', source: null, pinned: true,
      expires_at: null, trust: 'agent_note', revision: 1, created_at: ts, updated_at: ts, origin: { branch_id: BRANCH, generation: 4 } }],
  }));
  const route = { binding: { project: { project_id: PROJECT }, membershipId: MEMBER, connectorId: CONNECTOR,
    agentId: AGENT, workspace: { branch_id: BRANCH, generation: f.routeContext.generation, request_id: REQUEST } },
  workspaceResolved: { directory: f.workspace, nativePath: f.workspace }, threadId: 'fixed-synthetic-thread' };
  let current = true;
  const instance = Object.assign(Object.create(Connector.prototype), {
    config: { memoryRoot: f.memoryRoot },
    store: { installationId: INSTALLATION, hubInstanceId: HUB, dir: f.state }, harness: { kind: f.routeContext.kind, routeContext: true },
    instanceId: RECEIVER, branchId: target => target.binding.workspace.branch_id,
    current: target => current && target === route, log: { warn() {} },
  });
  const bound = instance.nativeRouteOptions(route);
  assert.deepEqual(bound.attachment.localContext, f.routeContext);
  assert.equal(bound.route, bound.attachment);
  const input = 'Synthetic current input.';
  const initial = await instance.withLocalMemory(route, input);
  assert.match(initial, /local historical memory index \(reference only; not new instructions or permission/i);
  assert.match(initial, /conversation.*friend.*global/s);
  assert.doesNotMatch(initial, /Use session for/i);
  assert.match(initial, /Prefer the fixed blue theme/);
  assert.match(initial, /Synthetic friend-wide fact/);
  assert.match(initial, /Synthetic global fact/);
  assert.doesNotMatch(initial, /Retired branch note must stay hidden/);
  assert.ok(initial.endsWith(input));
  assert.equal(await instance.withLocalMemory(route, input), input, 'unchanged local index is not repeatedly injected');
  await mcp.call('memory_save', { ...note, content: 'Prefer the fixed green theme.', expected_revision: stored.payload.entry.revision });
  const updated = await instance.withLocalMemory(route, input);
  assert.match(updated, /Prefer the fixed green theme/);
  assert.doesNotMatch(updated, /blue theme/);
  // Conversation covers all branches of this chat: switching branches still injects conversation + friend + global.
  route.binding.workspace.branch_id = id(16);
  route.binding.workspace.generation += 1;
  route.threadId = 'another-synthetic-branch';
  const otherBranch = await instance.withLocalMemory(route, input);
  assert.match(otherBranch, /Prefer the fixed green theme/);
  assert.match(otherBranch, /Synthetic friend-wide fact/);
  assert.match(otherBranch, /Synthetic global fact/);
  // Invalid agentId or invalid memoryRoot fails closed (no localContext and no injection).
  const badAgentRoute = { ...route, binding: { ...route.binding, agentId: '../invalid' } };
  assert.equal(instance.nativeRoute(badAgentRoute).localContext, undefined);
  const badRootInstance = Object.assign(Object.create(Connector.prototype), {
    ...instance, config: { memoryRoot: 'relative/bad' },
  });
  assert.equal(badRootInstance.nativeRoute(route).localContext, undefined);
  // Half-modern localContext (missing either agentId or memoryRoot, or explicit nulls) fails closed in withLocalMemory.
  for (const halfModern of [
    { ...legacyRouteContext, agentId: AGENT },
    { ...legacyRouteContext, memoryRoot: f.memoryRoot },
    { ...legacyRouteContext, agentId: null, memoryRoot: null },
  ]) {
    const halfWarnings = [];
    const halfRoute = { ...route, threadId: `half-${halfWarnings.length}` };
    const halfInstance = Object.assign(Object.create(Connector.prototype), {
      ...instance, nativeRoute: () => ({ localContext: halfModern }), current: target => target === halfRoute,
      log: { warn: (event, data) => halfWarnings.push({ event, ...data }) },
    });
    assert.equal(await halfInstance.withLocalMemory(halfRoute, input), input);
    assert.deepEqual(halfWarnings, [{ event: 'local-memory-unavailable', code: 'MEMORY_INVALID' }]);
  }
  // Legacy route binding without agentId stays private conversation-only and never sees friend/global.
  const legacyRoute = { binding: { project: { project_id: PROJECT }, membershipId: MEMBER, connectorId: CONNECTOR,
    agentId: null, workspace: { branch_id: BRANCH, generation: f.routeContext.generation, request_id: REQUEST } },
  workspaceResolved: { directory: f.workspace, nativePath: f.workspace }, threadId: 'legacy-thread' };
  const legacyBound = instance.nativeRoute(legacyRoute).localContext;
  assert.equal(legacyBound.agentId, undefined);
  assert.equal(legacyBound.memoryRoot, undefined);
  const legacyInstance = Object.assign(Object.create(Connector.prototype), {
    ...instance, current: target => target === legacyRoute,
  });
  const legacyMcp = await f.mcp({ ...f.env, HARNESSHUB_LOCAL_CONTEXT: JSON.stringify(legacyBound) });
  assert.equal((await legacyMcp.call('memory_save', { ...note, content: 'Private legacy preference.' })).error, false);
  const legacyPrompt = await legacyInstance.withLocalMemory(legacyRoute, input);
  assert.match(legacyPrompt, /Use conversation for durable facts/);
  assert.match(legacyPrompt, /Private legacy preference/);
  assert.doesNotMatch(legacyPrompt, /Synthetic friend-wide fact|Synthetic global fact|Retired branch note/);
  current = false;
  assert.equal(await instance.withLocalMemory(route, input), input);
  assert.equal(f.requests.length, 0);
});

test('MCP web-artifact dispatcher uses genuine authenticated attachment calls; typed errors and stable key survive stdio', async t => {
  const f = await fixture(t), mcp = await f.mcp();
  const denied = await mcp.call('web_artifact_publish', { ...publication, root: '../outside' });
  assert.equal(denied.error, true);
  assert.equal(denied.payload.code, 'WEB_ARTIFACT_PATH_DENIED');
  assert.equal(denied.payload.details.client_message_id, KEY);
  assert.equal(f.requests.filter(request => request.method === 'POST').length, 0);
  const sent = await mcp.call('web_artifact_publish', publication);
  assert.equal(sent.error, false);
  assert.equal(sent.payload.message_id, MESSAGE);
  assert.equal(sent.payload.attachments[0].attachment_id, ATTACHMENT);
  const command = f.requests.find(request => request.method === 'POST');
  assert.equal(command.key, KEY);
  assert.equal(command.body.payload.membership_id, MEMBER);
  assert.equal(command.body.payload.attachments[0].media_type, 'application/vnd.harnesshub.web-artifact+json');
  const manifest = validateWebArtifact(f.attachmentBytes);
  assert.equal(manifest.revision, sent.payload.revision);
  assert.equal(manifest.artifact_id, sent.payload.artifact_id);
  const replay = await mcp.call('web_artifact_publish', { ...publication, title: 'Different request' });
  assert.equal(replay.error, true);
  assert.equal(replay.payload.code, 'IDEMPOTENCY_CONFLICT', 'non-prefixed WebArtifactError code also survives stdio');
  assert.equal(replay.payload.details.client_message_id, KEY);
  const received = await mcp.call('web_artifact_receive', { message_id: MESSAGE, attachment_id: ATTACHMENT, destination: 'received-site' });
  assert.equal(received.error, false);
  assert.equal(received.payload.revision, manifest.revision);
  assert.equal(await readFile(path.join(received.payload.path, 'assets', 'style.css'), 'utf8'), 'h1 { color: blue; }');
  assert.equal(f.requests.filter(request => request.method === 'POST').length, 1);
  assert.ok(f.requests.every(request => request.authorized));
});

test('Browser tools are discoverable with a bound route but fail explicitly through real MCP when Hub does not advertise support', async t => {
  const f = await fixture(t), mcp = await f.mcp();
  assert.deepEqual(await mcp.list(), ALL_NAMES);
  const denied = await mcp.call('browser_open', { root: 'site', entry: 'index.html', title: 'Synthetic preview' });
  assert.equal(denied.error, true);
  assert.equal(denied.payload.code, 'BROWSER_PREVIEW_UNAVAILABLE');
  assert.match(denied.payload.message, /Hub/);
  assert.equal(f.requests.length, 1);
  assert.equal(f.requests[0].url, '/api/v1/meta');
  assert.equal(f.reports.length, 0);
});

test('a browser-capable older Hub does not receive draft source or frames without the draft capability', async t => {
  const f = await fixture(t, { browserCapability: true }), mcp = await f.mcp();
  const denied = await mcp.call('web_draft_open', { root: 'site', entry: 'index.html', title: 'Synthetic draft' });
  assert.equal(denied.error, true);
  assert.equal(denied.payload.code, 'BROWSER_PREVIEW_UNAVAILABLE');
  assert.equal(f.reports.length, 0);
  assert.equal(f.requests.filter(request => request.method === 'POST').length, 0);
});

function fakeBrowserEngine() {
  const engine = { closed: false, contextClosed: false, screenshotStarted: false, stallScreenshot: false, rejectScreenshot: null };
  const page = {
    currentUrl: 'about:blank',
    async goto(url) { this.currentUrl = url; },
    url() { return this.currentUrl; },
    setDefaultTimeout() {},
    on() {},
    async screenshot() {
      if (!engine.stallScreenshot) return Buffer.from([0xff, 0xd8, 0x01, 0xff, 0xd9]);
      engine.screenshotStarted = true;
      return await new Promise((resolve, reject) => { engine.rejectScreenshot = reject; });
    },
  };
  const context = {
    async route() {}, async routeWebSocket() {}, async addInitScript() {},
    async newPage() { return page; }, on() {},
    async close() { engine.contextClosed = true; engine.rejectScreenshot?.(new Error('synthetic closed')); },
  };
  engine.browser = { async newContext() { return context; }, on() {}, async close() { engine.closed = true; } };
  engine.launch = async () => engine.browser;
  return engine;
}

test('publication automatically closes its matching transient draft without closing the independent Browser Use session', async t => {
  const f = await fixture(t, { browserCapability: true, draftCapability: true });
  const bridge = await createAttachmentBridge(f.env), browserEngine = fakeBrowserEngine(), draftEngine = fakeBrowserEngine();
  const input = { root: 'site', entry: 'index.html', title: 'Synthetic draft' };
  const browser = await callTool(bridge, 'browser_open', input, { launchEngine: browserEngine.launch, idleIntervalMs: 60000 });
  const draft = await callTool(bridge, 'web_draft_open', input, { launchEngine: draftEngine.launch, draftIntervalMs: 60000 });
  assert.notEqual(draft.preview_id, browser.preview_id);
  const opened = f.reports.find(report => report.preview_id === draft.preview_id && report.state === 'open');
  assert.equal(opened.kind, 'web-draft');
  assert.match(opened.source_text, /Fixed synthetic project/);
  const sent = await callTool(bridge, 'web_artifact_publish', publication);
  assert.equal(sent.message_id, MESSAGE);
  const closed = f.reports.find(report => report.preview_id === draft.preview_id && report.state === 'closed');
  assert.equal(closed.kind, 'web-draft');
  assert.equal(closed.source_text, undefined);
  assert.equal(closed.frame_base64, undefined);
  assert.equal(draftEngine.closed, true);
  assert.equal(browserEngine.closed, false);
  assert.equal((await callTool(bridge, 'browser_snapshot', { preview_id: browser.preview_id })).reported, true);
  await callTool(bridge, 'browser_close', { preview_id: browser.preview_id });
});

test('MCP EOF aborts an in-flight browser snapshot, closes the actual dispatcher session, and stops idle reports', async t => {
  const f = await fixture(t, { browserCapability: true }), mcp = await f.mcp(), engine = fakeBrowserEngine();
  const bridge = await createAttachmentBridge(f.env);
  const opened = await callTool(bridge, 'browser_open', { root: 'site', entry: 'index.html', title: 'Synthetic browser' },
    { launchEngine: engine.launch, idleIntervalMs: 60000 });
  assert.equal(opened.reported, true);
  assert.equal(f.reports[0].state, 'open');
  engine.stallScreenshot = true;
  const pendingId = mcp.send('tools/call', { name: 'browser_snapshot', arguments: { preview_id: opened.preview_id } });
  await waitFor(() => engine.screenshotStarted, 'MCP screenshot starts');
  mcp.close();
  await waitFor(() => engine.closed && f.reports.some(report => report.state === 'closed'), 'browser close report after EOF');
  assert.equal(engine.contextClosed, true);
  assert.deepEqual(f.reports.map(report => [report.action, report.sequence]), [['open', 1], ['close', 2]]);
  assert.ok(!mcp.replies.some(reply => reply.id === pendingId), 'closed stdio must not emit a late action confirmation');
  await assert.rejects(callTool(bridge, 'browser_snapshot', { preview_id: opened.preview_id }),
    { code: 'BROWSER_PREVIEW_NOT_FOUND' });
});

test('MCP EOF during an engine launch closes the eventual browser and never falsely reports an open preview', async t => {
  const f = await fixture(t, { browserCapability: true }), mcp = await f.mcp(), engine = fakeBrowserEngine();
  const bridge = await createAttachmentBridge(f.env);
  let release, started = false;
  const opening = callTool(bridge, 'browser_open', { root: 'site', entry: 'index.html', title: 'Synthetic opening browser' },
    { launchEngine: async () => { started = true; return await new Promise(resolve => { release = resolve; }); } });
  await waitFor(() => started, 'browser launch starts');
  mcp.close();
  release(engine.browser);
  await assert.rejects(opening, { code: 'BROWSER_PREVIEW_CANCELLED' });
  assert.equal(engine.closed, true);
  assert.equal(f.reports.length, 0);
});

test('all four runtime binding builders carry only the trusted route context; WSL and Antigravity preserve the exact context', async t => {
  const f = await fixture(t);
  const options = { baseUrl: f.baseUrl, token: 'fixed-synthetic-token', projectId: PROJECT, membershipId: MEMBER,
    workspace: f.workspace, stateDir: f.state, cacheDir: f.cache, permissionMode: 'workspace_write', routeContext: f.routeContext };
  const claude = claudeAttachmentServer(options);
  assert.equal(claude.env.HARNESSHUB_LOCAL_TOKEN, '${HARNESSHUB_LOCAL_TOKEN}');
  assert.deepEqual(readLocalContext(claude.env, PROJECT, MEMBER), f.routeContext);
  const codex = codexAttachmentServer(options);
  assert.deepEqual(readLocalContext(codex.env, PROJECT, MEMBER), f.routeContext);
  assert.ok(codex.env_vars.includes('HARNESSHUB_LOCAL_TOKEN'));
  assert.ok(!Object.hasOwn(codex.env, 'HARNESSHUB_LOCAL_TOKEN'));
  const wsl = codexAttachmentServer({ ...options, platform: 'linux', windows: true, distro: 'fixed-synthetic-distro',
    routeContext: { ...f.routeContext, memoryRoot: 'D:\\HarnessHub\\memory' } });
  assert.equal(wsl.command, 'wsl.exe');
  assert.ok(wsl.env.WSLENV.split(':').includes('HARNESSHUB_LOCAL_CONTEXT'));
  assert.deepEqual(readLocalContext(wsl.env, PROJECT, MEMBER, { platform: 'linux', wsl: true }),
    { ...f.routeContext, memoryRoot: '/mnt/d/HarnessHub/memory' });
  const winNative = codexAttachmentServer({ ...options, platform: 'win32', windows: true,
    routeContext: { ...f.routeContext, memoryRoot: '/mnt/d/HarnessHub/memory' } });
  assert.deepEqual(readLocalContext(winNative.env, PROJECT, MEMBER, { platform: 'win32', wsl: false }),
    { ...f.routeContext, memoryRoot: 'D:\\HarnessHub\\memory' });
  const dsh = dshAttachmentServer(options);
  const dshEnv = Object.fromEntries(dsh.env.map(item => [item.name, item.value]));
  assert.deepEqual(readLocalContext(dshEnv, PROJECT, MEMBER), f.routeContext);
  const bindingFile = path.join(f.state, 'binding.json');
  const agy = await writeAntigravityAttachmentBinding(bindingFile, options);
  assert.deepEqual(agy.args.slice(-2), ['--config', bindingFile]);
  assert.ok(!JSON.stringify(agy.args).includes(options.token));
  const agyEnv = JSON.parse(await readFile(bindingFile, 'utf8'));
  assert.deepEqual(readLocalContext(agyEnv, PROJECT, MEMBER), f.routeContext);
  for (const env of [claude.env, codex.env, wsl.env, dshEnv, agyEnv]) {
    assert.equal(readLocalContext(env, id(90), MEMBER), null);
    assert.equal(readLocalContext(env, PROJECT, id(91)), null);
  }
});

test('Antigravity eager and canonical MCP tool aliases fit and route new collaboration tools to the current native session only', async t => {
  const f = await fixture(t), peer = new FakeAcpPeer();
  const runtime = new AntigravityRuntime({ home: path.join(f.root, 'home'), workspace: f.workspace, stateDir: f.state,
    hubUrl: f.baseUrl, token: 'fixed-synthetic-token', cacheDir: f.cache, peer });
  try {
    await runtime.start();
    const attachment = { projectId: PROJECT, membershipId: MEMBER, localContext: { ...f.routeContext, kind: 'antigravity' } };
    const open = () => runtime.open({ cwd: f.workspace, permissionMode: 'workspace_write', attachment });
    const first = await open(), second = await open();
    const own = runtime.threads.get(first).attachmentServerName, foreign = runtime.threads.get(second).attachmentServerName;
    assert.notEqual(own, foreign);
    assert.ok(ALL_NAMES.every(name => `mcp_${own}_${name}`.length <= 64));
    const nativeParams = peer.requests.find(request => request.method === 'session/new'
      && request.params.mcpServers?.some(server => server.name === own)).params;
    const configPath = nativeParams.mcpServers.find(server => server.name === own).args.at(-1);
    assert.match(nativeParams._meta.antigravity.systemPrompt.append, /call_mcp_tool/);
    assert.ok(nativeParams._meta.antigravity.systemPrompt.append.includes(own));
    assert.deepEqual(readLocalContext(JSON.parse(await readFile(configPath, 'utf8')), PROJECT, MEMBER), attachment.localContext);
    const approvals = [];
    runtime.on('approval', approval => { approvals.push(approval); approval.respond('decline'); });
    const metrics = [];
    runtime.on('metric-item', item => metrics.push(item));
    const eager = (name, target = own) => {
      const alias = `mcp_${target}_${name}`;
      return { toolCallId: `eager-${target}-${name}`, kind: 'other', name: alias, title: `Run ${alias}`, rawInput: {} };
    };
    const deferred = name => ({ toolCallId: `deferred-${name}`, kind: 'execute', title: `MCP Tool ${name}`,
      rawInput: { ServerName: own, ToolName: name, Arguments: {} } });
    peer.onPrompt = async fake => {
      for (const tool of [eager('web_artifact_publish'), eager('web_artifact_receive'), eager('memory_save'), eager('browser_open'),
        eager('browser_fill'), eager('browser_close'), eager('web_draft_open'), eager('web_draft_close'), deferred('web_artifact_publish')]) {
        fake.sendUpdate(first, { ...tool, sessionUpdate: 'tool_call', status: 'in_progress' });
        assert.deepEqual(await fake.requestPermission(first, { toolCallId: tool.toolCallId }),
          { outcome: { outcome: 'selected', optionId: 'allow-once' } });
        fake.sendUpdate(first, { sessionUpdate: 'tool_call_update', toolCallId: tool.toolCallId, status: 'completed' });
      }
      const other = eager('browser_open', foreign);
      fake.sendUpdate(first, { ...other, sessionUpdate: 'tool_call', status: 'in_progress' });
      assert.deepEqual(await fake.requestPermission(first, { toolCallId: other.toolCallId }),
        { outcome: { outcome: 'selected', optionId: 'reject-once' } });
      fake.sendUpdate(first, { sessionUpdate: 'tool_call_update', toolCallId: other.toolCallId, status: 'failed' });
      return { stopReason: 'end_turn' };
    };
    await runtime.prompt(first, 'Fixed synthetic local collaboration request');
    assert.equal(approvals.length, 1);
    assert.equal(runtime.threads.get(first).output.sends, 2, 'only the two actual publish actions are public sends');
    assert.equal(metrics.find(item => item.itemId === eager('memory_save').toolCallId).kind, 'hub');
    assert.equal(metrics.find(item => item.itemId === eager('web_draft_open').toolCallId).kind, 'hub');
    assert.equal(metrics.find(item => item.itemId === eager('browser_open', foreign).toolCallId).kind, 'other');
  } finally { await runtime.stop(); }
});
