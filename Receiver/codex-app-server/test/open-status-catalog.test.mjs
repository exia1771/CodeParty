import assert from 'node:assert/strict';
import { mkdtemp, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { test } from 'node:test';
import { MODEL_MCP_ALLOWLIST } from '../../common/hub-mcp.mjs';
import { NativeRuntime } from '../src/native/runtime.mjs';

const MODEL_TOOLS = Object.fromEntries(MODEL_MCP_ALLOWLIST.map(name => [name, {}]));
const EXTENSION_STATUS = [
  { name: 'harnesshub', runtimeStatus: 'connected', tools: MODEL_TOOLS },
  { name: 'harnesshub_local', runtimeStatus: 'connected', tools: { attachments_send: {}, attachments_cache: {} } },
];

function createStubRuntime(stateDir, handler) {
  const runtime = new NativeRuntime({
    executable: 'codex',
    home: path.join(stateDir, 'home'),
    workspace: stateDir,
    stateDir,
    cacheDir: path.join(stateDir, 'cache'),
    token: 'synthetic-token',
    hubUrl: 'http://127.0.0.1:65500',
    sandbox: 'workspace-write',
    approvalPolicy: 'on-request',
  });
  runtime.ready = true;
  runtime.version = '0.172.0';
  runtime.defaultModelProvider = 'openai';
  runtime._request = (method, params) => {
    if (method === 'config/read') return Promise.resolve({ config: { windows: { sandbox: 'unelevated' } } });
    return handler(method, params);
  };
  return runtime;
}

function extensionRpc(method) {
  if (method === 'skills/extraRoots/set') return {};
  if (method === 'skills/list') return { data: [{ skills: [], errors: [] }] };
  throw new Error(`unexpected method ${method}`);
}

test('an open model-surface thread reuses its native status catalog until reopen or extension change', async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'hh-codex-open-status-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  let seq = 0;
  let statusCalls = 0;
  const runtime = createStubRuntime(dir, async (method, params) => {
    if (method === 'thread/start') return { thread: { id: `catalog-${++seq}`, turns: [] } };
    if (method === 'thread/resume') return { thread: { id: params.threadId, turns: [] } };
    if (method === 'thread/unsubscribe') return { status: 'unsubscribed' };
    if (method === 'mcpServerStatus/list') {
      statusCalls++;
      return { data: [{ name: 'harnesshub', runtimeStatus: 'connected', tools: MODEL_TOOLS }], nextCursor: null };
    }
    throw new Error(`unexpected method ${method}`);
  });
  runtime.setEntries({ model_mcp_surface: true });

  const first = await runtime.open({ cwd: dir });
  assert.equal(statusCalls, 1);
  assert.equal(await runtime.hasTool(first, 'harnesshub', 'tool_help'), true);
  assert.equal(statusCalls, 1, 'hasTool reuses the catalog obtained while opening this thread');

  await runtime.close(first);
  const reopened = await runtime.open({ savedThreadId: first, cwd: dir });
  assert.equal(reopened, first);
  assert.equal(statusCalls, 2, 'reopening the native session obtains a fresh status catalog');
  assert.equal(await runtime.hasTool(reopened, 'harnesshub', 'tool_help'), true);
  assert.equal(statusCalls, 2, 'the reopened catalog is reusable');

  runtime.updateExtensions([]);
  assert.equal(await runtime.hasTool(reopened, 'harnesshub', 'tool_help'), true);
  assert.equal(statusCalls, 3, 'replacing extension definitions invalidates the open catalog');
});

test('native MCP, thread, and extension state notifications invalidate the open catalog', async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'hh-codex-open-invalidate-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  let seq = 0;
  let statusCalls = 0;
  const runtime = createStubRuntime(dir, async method => {
    if (method === 'thread/start') return { thread: { id: `invalidate-${++seq}`, turns: [] } };
    if (method === 'thread/unsubscribe') return { status: 'unsubscribed' };
    if (method === 'mcpServerStatus/list') {
      statusCalls++;
      return { data: [{ name: 'harnesshub', runtimeStatus: 'connected', tools: MODEL_TOOLS }], nextCursor: null };
    }
    throw new Error(`unexpected method ${method}`);
  });
  runtime.setEntries({ model_mcp_surface: true });

  const notifications = [
    ['mcpServer/startupStatus/updated', id => ({ name: 'harnesshub', status: 'ready', threadId: id })],
    ['thread/status/changed', id => ({ threadId: id, status: { type: 'active', activeFlags: [] } })],
    ['thread/settings/updated', id => ({ threadId: id, threadSettings: {} })],
    ['mcpServer/event/stream/notification', () => ({ subscriptionId: 'synthetic', notification: { method: 'notifications/tools/list_changed', params: {} } })],
    ['skills/changed', () => ({})],
  ];
  for (const [method, params] of notifications) {
    const id = await runtime.open({ cwd: dir });
    const openedAt = statusCalls;
    assert.equal(await runtime.hasTool(id, 'harnesshub', 'tool_help'), true);
    assert.equal(statusCalls, openedAt, `${method}: open catalog reused before the native change`);
    runtime._notification(method, params(id));
    assert.equal(await runtime.hasTool(id, 'harnesshub', 'tool_help'), true);
    assert.equal(statusCalls, openedAt + 1, `${method}: native state change invalidates the cached catalog`);
  }
});

test('the first turn/start clears the open catalog even when native notifications are absent', async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'hh-codex-open-turn-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  let statusCalls = 0;
  let turnStarts = 0;
  const runtime = createStubRuntime(dir, async method => {
    if (method === 'thread/start') return { thread: { id: 'turn-catalog-thread', turns: [] } };
    if (method === 'thread/unsubscribe') return { status: 'unsubscribed' };
    if (method === 'mcpServerStatus/list') {
      statusCalls++;
      return { data: [{ name: 'harnesshub', runtimeStatus: 'connected', tools: MODEL_TOOLS }], nextCursor: null };
    }
    if (method === 'turn/start') {
      turnStarts++;
      return { turn: { id: 'turn-1', status: 'completed' } };
    }
    throw new Error(`unexpected method ${method}`);
  });
  runtime.setEntries({ model_mcp_surface: true });
  const id = await runtime.open({ cwd: dir });
  assert.equal(statusCalls, 1);
  assert.equal(await runtime.hasTool(id, 'harnesshub', 'tool_help'), true);
  assert.equal(statusCalls, 1);

  const result = await runtime.prompt(id, 'first turn');
  assert.equal(turnStarts, 1);
  assert.equal(result.status, 'completed');
  assert.equal(runtime.threads.get(id).openStatusSnapshot, null);
  assert.equal(await runtime.hasTool(id, 'harnesshub', 'tool_help'), true);
  assert.equal(statusCalls, 2, 'after the first turn/start, per-turn status queries remain in effect');
});

test('a status response that arrives after an invalidation notification cannot restore the open catalog', async t => {
  for (const modelSurface of [true, false]) {
    const dir = await mkdtemp(path.join(tmpdir(), 'hh-codex-open-race-'));
    t.after(() => rm(dir, { recursive: true, force: true }));
    let statusCalls = 0;
    let threadId = null;
    const entered = Promise.withResolvers();
    const gate = Promise.withResolvers();
    const runtime = createStubRuntime(dir, async method => {
      if (method === 'thread/start') {
        threadId = `race-${modelSurface ? 'model' : 'legacy'}`;
        return { thread: { id: threadId, turns: [] } };
      }
      if (method === 'thread/unsubscribe') return { status: 'unsubscribed' };
      if (method === 'mcpServerStatus/list') {
        statusCalls++;
        if (statusCalls === 1) {
          entered.resolve();
          await gate.promise;
        }
        return { data: structuredClone(EXTENSION_STATUS), nextCursor: null };
      }
      return extensionRpc(method);
    });
    runtime.setEntries(modelSurface ? { model_mcp_surface: true } : {});
    const intent = { catalog_version: runtime.extensions.catalog.version, extension_ids: [] };
    const opening = runtime.open({ cwd: dir, ...(modelSurface ? {} : { extensions: intent }) });
    await entered.promise;
    runtime._notification('mcpServer/startupStatus/updated', { name: 'harnesshub', status: 'ready', threadId });
    gate.resolve();
    const id = await opening;
    assert.equal(statusCalls, 1);
    assert.equal(runtime.threads.get(id).openStatusSnapshot, null,
      `modelSurface=${modelSurface}: the late response must not reinstall the invalidated snapshot`);
    assert.equal(await runtime.hasTool(id, 'harnesshub', 'tool_help'), true);
    assert.equal(statusCalls, 2, `modelSurface=${modelSurface}: the next lookup queries fresh status`);
  }
});

test('model and legacy extension opens reuse the open catalog for verifyExtensions and hasTool', async t => {
  for (const modelSurface of [true, false]) {
    const dir = await mkdtemp(path.join(tmpdir(), 'hh-codex-open-ext-'));
    t.after(() => rm(dir, { recursive: true, force: true }));
    let statusCalls = 0;
    const runtime = createStubRuntime(dir, async method => {
      if (method === 'thread/start') return { thread: { id: `ext-${modelSurface ? 'model' : 'legacy'}`, turns: [] } };
      if (method === 'thread/unsubscribe') return { status: 'unsubscribed' };
      if (method === 'mcpServerStatus/list') {
        statusCalls++;
        return { data: structuredClone(EXTENSION_STATUS), nextCursor: null };
      }
      return extensionRpc(method);
    });
    runtime.setEntries(modelSurface ? { model_mcp_surface: true } : {});
    const intent = { catalog_version: runtime.extensions.catalog.version, extension_ids: [] };
    const id = await runtime.open({ cwd: dir, extensions: intent });
    assert.equal(statusCalls, 1, `modelSurface=${modelSurface}: open obtains one native tool catalog`);
    assert.equal(await runtime.hasTool(id, 'harnesshub', 'tool_help'), true);
    assert.equal(statusCalls, 1, `modelSurface=${modelSurface}: hasTool reuses the open catalog`);
    const receipt = await runtime.verifyExtensions(id);
    assert.equal(receipt?.state, 'applied');
    assert.equal(statusCalls, 1, `modelSurface=${modelSurface}: verifyExtensions reuses the open catalog`);
  }
});
