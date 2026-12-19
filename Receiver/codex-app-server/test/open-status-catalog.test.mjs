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

test('a named startup read serves tool_help only for this server until native invalidation', async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'hh-codex-open-named-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const calls = [];
  const threadId = 'named';
  const runtime = createStubRuntime(dir, async (method, params) => {
    if (method === 'thread/start') {
      setImmediate(() => runtime._notification('mcpServer/startupStatus/updated',
        { threadId, name: 'harnesshub', status: 'ready' }));
      return { thread: { id: threadId, turns: [] } };
    }
    if (method === 'mcpServerStatus/list') {
      calls.push(params);
      return { data: structuredClone(params.serverName ? EXTENSION_STATUS.slice(0, 1) : EXTENSION_STATUS), nextCursor: null };
    }
    throw new Error(`unexpected method ${method}`);
  });
  runtime.supportsNamedMcpStatus = true;
  runtime.setEntries({ model_mcp_surface: true });
  await runtime.open({ cwd: dir });
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(runtime.prepareToolHelp(threadId, 'first', 1), null);
  assert.equal(await runtime.hasTool(threadId, 'harnesshub', 'tool_help'), true);
  assert.deepEqual(calls, [{ threadId, limit: 100, serverName: 'harnesshub', detail: 'toolsAndAuthOnly' }]);
  assert.equal(await runtime.hasTool(threadId, 'harnesshub_local', 'attachments_send'), true);
  assert.deepEqual(calls[1], { threadId, limit: 100 });
  runtime._notification('mcpServer/event/stream/notification', {
    notification: { method: 'notifications/tools/list_changed' },
  });
  assert.equal(await runtime.hasTool(threadId, 'harnesshub', 'tool_help'), true);
  assert.equal(calls.length, 3);
  assert.deepEqual(calls[2], calls[0]);
});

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

test('a late response from a closed thread cannot seed an object reopened with the same thread id', async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'hh-codex-open-reopen-race-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  let statusCalls = 0;
  let resumes = 0;
  let threadId = null;
  const oldEntered = Promise.withResolvers();
  const oldGate = Promise.withResolvers();
  const staleStatus = [
    { name: 'harnesshub', runtimeStatus: 'connected', tools: MODEL_TOOLS },
    { name: 'harnesshub_local', runtimeStatus: 'connected', tools: { attachments_send: {}, attachments_cache: {} } },
  ];
  const freshStatus = [
    { name: 'harnesshub', runtimeStatus: 'connected', tools: MODEL_TOOLS },
    { name: 'harnesshub_local', runtimeStatus: 'connected', tools: { attachments_send: {}, attachments_cache: {}, fresh_only: {} } },
  ];
  const runtime = createStubRuntime(dir, async (method, params) => {
    if (method === 'thread/start') {
      threadId = 'reopened-thread';
      return { thread: { id: threadId, turns: [] } };
    }
    if (method === 'thread/resume') {
      resumes++;
      return { thread: { id: params.threadId, turns: [] } };
    }
    if (method === 'thread/unsubscribe') return { status: 'unsubscribed' };
    if (method === 'mcpServerStatus/list') {
      statusCalls++;
      if (statusCalls === 1) {
        oldEntered.resolve();
        await oldGate.promise;
        return { data: structuredClone(staleStatus), nextCursor: null };
      }
      return { data: structuredClone(freshStatus), nextCursor: null };
    }
    return extensionRpc(method);
  });
  runtime.setEntries({});
  const intent = { catalog_version: runtime.extensions.catalog.version, extension_ids: [] };
  const firstOpen = runtime.open({ cwd: dir, extensions: intent });
  await oldEntered.promise;
  const oldThread = runtime.threads.get(threadId);
  assert.ok(oldThread);
  await runtime.close(threadId);
  assert.equal(runtime.threads.has(threadId), false);

  const reopened = await runtime.open({ savedThreadId: threadId, cwd: dir, extensions: intent });
  assert.equal(reopened, threadId);
  assert.equal(resumes, 1);
  assert.equal(statusCalls, 2);
  const freshThread = runtime.threads.get(threadId);
  assert.notEqual(freshThread, oldThread);
  const localTools = snapshot => snapshot?.pages?.[0]?.data?.find(item => item.name === 'harnesshub_local')?.tools;
  assert.equal(Boolean(localTools(freshThread.openStatusSnapshot)?.fresh_only), true, 'the reopened thread cached its fresh catalog');

  oldGate.resolve();
  await firstOpen.catch(() => {});
  assert.equal(runtime.threads.get(threadId), freshThread, 'the reopened thread object stays current');
  assert.equal(Boolean(localTools(freshThread.openStatusSnapshot)?.fresh_only), true,
    'the late response from the closed thread object must not overwrite the reopened thread snapshot');
});

test('model and legacy extension opens reuse the open catalog for verifyExtensions and hasTool', async t => {
  for (const modelSurface of [true, false]) {
    const dir = await mkdtemp(path.join(tmpdir(), 'hh-codex-open-ext-'));
    t.after(() => rm(dir, { recursive: true, force: true }));
    let statusCalls = 0;
    const runtime = createStubRuntime(dir, async (method, params) => {
      if (method === 'thread/start') return { thread: { id: `ext-${modelSurface ? 'model' : 'legacy'}`, turns: [] } };
      if (method === 'thread/unsubscribe') return { status: 'unsubscribed' };
      if (method === 'mcpServerStatus/list') {
        assert.equal(params.serverName, undefined, 'extension checks always get the full inventory');
        statusCalls++;
        return { data: structuredClone(EXTENSION_STATUS), nextCursor: null };
      }
      return extensionRpc(method);
    });
    runtime.supportsNamedMcpStatus = true;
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

test('tool help read-ahead joins only an unfinished read of the same event and generation', async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'hh-codex-read-ahead-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  let calls = 0;
  const gate = Promise.withResolvers();
  const runtime = createStubRuntime(dir, async method => {
    if (method === 'thread/start') return { thread: { id: 'online', turns: [] } };
    if (method === 'mcpServerStatus/list') {
      calls++;
      await gate.promise;
      return { data: structuredClone(EXTENSION_STATUS), nextCursor: null };
    }
    throw new Error(`unexpected method ${method}`);
  });
  const id = await runtime.open({ cwd: dir });
  const first = runtime.prepareToolHelp(id, 'event', 1);
  const retry = runtime.prepareToolHelp(id, 'event', 1);
  assert.equal(calls, 1);
  const next = runtime.prepareToolHelp(id, 'other', 1);
  const changed = runtime.prepareToolHelp(id, 'other', 2);
  assert.equal(calls, 3);
  gate.resolve();
  for (const resolve of [first, retry, next, changed]) assert.equal((await resolve())(), true);
  const fresh = runtime.prepareToolHelp(id, 'other', 2);
  assert.equal((await fresh())(), true);
  assert.equal(calls, 4, 'a completed read must not seed the next delivery');
  assert.equal(runtime.threads.get(id).openStatusSnapshot, null);
  assert.equal(runtime.threads.get(id).lastStatusSnapshot, null);
});

test('tool help read-ahead falls back after native invalidation, paging failure or same-id reopen', async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'hh-codex-read-invalidate-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  let gate;
  let partial = false;
  const runtime = createStubRuntime(dir, async (method, params) => {
    if (method === 'thread/start' || method === 'thread/resume') return { thread: { id: 'same', turns: [] } };
    if (method === 'thread/unsubscribe') return { status: 'unsubscribed' };
    if (method === 'mcpServerStatus/list') {
      if (params.cursor) throw new Error('second page failed');
      await gate?.promise;
      return { data: structuredClone(EXTENSION_STATUS), nextCursor: partial ? 'next' : null };
    }
    throw new Error(`unexpected method ${method}`);
  });
  const id = await runtime.open({ cwd: dir });
  for (const notice of ['thread/status/changed', 'mcpServer/startupStatus/updated', 'thread/settings/updated',
    'mcpServer/event/stream/notification', 'skills/changed']) {
    gate = Promise.withResolvers();
    const waiting = runtime.prepareToolHelp(id, 'event', 1)();
    runtime._notification(notice, { threadId: id, status: { type: 'idle' } });
    gate.resolve();
    assert.equal(await waiting, null, notice);
  }
  partial = true;
  assert.equal(await runtime.prepareToolHelp(id, 'paged', 1)(), null);
  partial = false;
  const current = await runtime.prepareToolHelp(id, 'before-close', 1)();
  assert.equal(current(), true);
  await runtime.close(id);
  await runtime.open({ cwd: dir, savedThreadId: id });
  assert.equal(current(), false);
});
