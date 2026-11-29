import assert from 'node:assert/strict';
import { mkdtemp, readFile, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { test } from 'node:test';
import { MODEL_MCP_ALLOWLIST } from '../../common/hub-mcp.mjs';
import { NativeRuntime } from '../src/native/runtime.mjs';

const REMOVED_CONTROL_TOOLS = [
  'connections_heartbeat',
  'inbox_ack',
  'inbox_read',
  'interactions_report_delivery',
  'participation_receipt',
  'runs_finish',
  'runs_started',
  'spans_create',
  'telemetry_report',
];
const MODEL_TOOLS_MAP = Object.fromEntries(MODEL_MCP_ALLOWLIST.map(name => [name, {}]));
const LEGACY_TOOLS_MAP = Object.fromEntries([...MODEL_MCP_ALLOWLIST, ...REMOVED_CONTROL_TOOLS].map(name => [name, {}]));

function createStubRuntime(stateDir, handler, log = undefined) {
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
    log,
  });
  runtime.ready = true;
  runtime.version = '0.172.0';
  runtime.defaultModelProvider = 'openai';
  runtime._request = (method, params) => {
    // Native Windows reads the sandbox configuration before opening a thread.
    // This fixture exercises surface selection, not sandbox configuration.
    if (method === 'config/read') return Promise.resolve({ config: { windows: { sandbox: 'unelevated' } } });
    return handler(method, params);
  };
  return runtime;
}

test('Codex open uses /mcp by default, /mcp/model on new/fork/safe idle reopen, and keeps unknown cold resume on /mcp', async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'hh-codex-surface-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const requests = [];
  let seq = 0;
  let statusPolls = 0;
  const runtime = createStubRuntime(dir, async (method, params) => {
    requests.push({ method, params: structuredClone(params) });
    if (method === 'thread/start') return { thread: { id: `t-${++seq}`, turns: [] } };
    if (method === 'thread/resume') return { thread: { id: params.threadId, turns: [{ id: 'done', status: 'completed' }] } };
    if (method === 'thread/fork') return { thread: { id: `fork-${++seq}`, turns: [] } };
    if (method === 'thread/unsubscribe') return { status: 'unsubscribed' };
    if (method === 'mcpServerStatus/list') {
      // Simulate one transient startup poll ('connecting') before 'connected' on the first new model thread.
      statusPolls += 1;
      if (statusPolls === 1) {
        return { data: [{ name: 'harnesshub', runtimeStatus: 'connecting', tools: {} }], nextCursor: null };
      }
      return { data: [{ name: 'harnesshub', runtimeStatus: 'connected', tools: MODEL_TOOLS_MAP }], nextCursor: null };
    }
    throw new Error(`unexpected method ${method}`);
  });

  // 1. Default (legacy Hub without model_mcp_surface): stays on /mcp.
  const legacyId = await runtime.open({ cwd: dir });
  assert.equal(requests[0].params.config.mcp_servers.harnesshub.url, 'http://127.0.0.1:65500/mcp');
  assert.equal(requests[0].params.config.mcp_servers.harnesshub.default_tools_approval_mode, 'approve');
  assert.equal(requests[0].params.config.mcp_servers.harnesshub.required, true);
  assert.equal(runtime.options.hubUrl, 'http://127.0.0.1:65500');
  assert.ok(requests[0].params.config.mcp_servers.harnesshub_local.env_vars.includes('HARNESSHUB_BASE_URL'));
  assert.equal(runtime.threads.get(legacyId).mcpSurface, 'legacy');

  // 2. Flip capability on: existing active legacy thread is untouched; new thread waits boundedly for connected 17 tools.
  runtime.setEntries({ model_mcp_surface: true, tool_help: true });
  assert.equal(runtime.threads.get(legacyId).mcpSurface, 'legacy');

  const modelId = await runtime.open({ cwd: dir });
  const startCall = requests.find(r => r.method === 'thread/start' && r !== requests[0]);
  assert.equal(startCall.params.config.mcp_servers.harnesshub.url, 'http://127.0.0.1:65500/mcp/model');
  assert.equal(runtime.options.hubUrl, 'http://127.0.0.1:65500');
  assert.ok(startCall.params.config.mcp_servers.harnesshub_local.env_vars.includes('HARNESSHUB_BASE_URL'));
  assert.equal(runtime.threads.get(modelId).mcpSurface, 'model');
  assert.equal(await runtime.hasTool(modelId, 'harnesshub', 'tool_help'), true);

  // 3. Safe idle reopen (thread cleanly closed while idle by this runtime) uses /mcp/model.
  await runtime.close(modelId);
  const resumedId = await runtime.open({ savedThreadId: modelId, cwd: dir });
  assert.equal(resumedId, modelId);
  const safeResumeCall = requests.find(r => r.method === 'thread/resume' && r.params.threadId === modelId);
  assert.equal(safeResumeCall.params.config.mcp_servers.harnesshub.url, 'http://127.0.0.1:65500/mcp/model');
  assert.equal(runtime.threads.get(resumedId).mcpSurface, 'model');

  // 4. Unknown cold resume (not closed idle by this runtime) stays conservatively on /mcp.
  const coldId = await runtime.open({ savedThreadId: 'unknown-cold-thread', cwd: dir });
  assert.equal(coldId, 'unknown-cold-thread');
  const coldResumeCall = requests.find(r => r.method === 'thread/resume' && r.params.threadId === 'unknown-cold-thread');
  assert.equal(coldResumeCall.params.config.mcp_servers.harnesshub.url, 'http://127.0.0.1:65500/mcp');
  assert.equal(runtime.threads.get(coldId).mcpSurface, 'legacy');

  // 5. Fork creates a fresh thread on /mcp/model.
  const forkedId = await runtime.open({ forkThreadId: resumedId, cwd: dir });
  const forkCall = requests.find(r => r.method === 'thread/fork');
  assert.equal(forkCall.params.config.mcp_servers.harnesshub.url, 'http://127.0.0.1:65500/mcp/model');
  assert.equal(runtime.threads.get(forkedId).mcpSurface, 'model');
});

test('Codex falls back once to /mcp on inventory mismatch using optional log function interface and without blacklisting', async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'hh-codex-fallback-'));
  t.after(() => rm(dir, { recursive: true, force: true }));

  const scenarios = [
    {
      name: 'stale-26-tool-list',
      withLog: true,
      statusResult: () => ({ data: [{ name: 'harnesshub', runtimeStatus: 'connected', tools: LEGACY_TOOLS_MAP }], nextCursor: null }),
    },
    {
      name: 'disconnected-status',
      withLog: false, // verify undefined log does not throw
      statusResult: () => ({ data: [{ name: 'harnesshub', runtimeStatus: 'failed', tools: MODEL_TOOLS_MAP }], nextCursor: null }),
    },
    {
      name: 'unsupported-status-rpc',
      withLog: true,
      statusResult: () => { throw Object.assign(new Error('Method not found'), { code: 'CODEX_UNSUPPORTED', nativeCode: -32601 }); },
    },
  ];

  for (const scenario of scenarios) {
    const events = [];
    const urls = [];
    const closed = [];
    let seq = 0;
    const logFn = scenario.withLog ? (event, fields) => events.push({ event, fields }) : undefined;
    const runtime = createStubRuntime(dir, async (method, params) => {
      if (method === 'thread/start') {
        urls.push(params.config.mcp_servers.harnesshub.url);
        return { thread: { id: `${scenario.name}-${++seq}`, turns: [] } };
      }
      if (method === 'thread/unsubscribe') {
        closed.push(params.threadId);
        return { status: 'unsubscribed' };
      }
      if (method === 'mcpServerStatus/list') return scenario.statusResult();
      throw new Error(`unexpected method ${method}`);
    }, logFn);
    runtime.setEntries({ model_mcp_surface: true });

    const id = await runtime.open({ cwd: dir });
    assert.deepEqual(urls, ['http://127.0.0.1:65500/mcp/model', 'http://127.0.0.1:65500/mcp'], scenario.name);
    assert.equal(runtime.threads.get(id).mcpSurface, 'legacy', scenario.name);
    assert.equal(closed.length, 1, `${scenario.name} must close unverified thread before legacy retry`);
    if (scenario.withLog) {
      assert.equal(events.filter(e => e.event === 'codex-mcp-model-fallback').length, 1, scenario.name);
    }

    // Next open still attempts /mcp/model (no persistent downgrade blacklist).
    urls.length = 0;
    const id2 = await runtime.open({ cwd: dir });
    assert.deepEqual(urls, ['http://127.0.0.1:65500/mcp/model', 'http://127.0.0.1:65500/mcp'], `${scenario.name} must not blacklist`);
    assert.equal(runtime.threads.get(id2).mcpSurface, 'legacy');
  }
});

test('Codex never swallows generic RPC, auth, notFound history, permission, or active-turn errors into MCP fallback', async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'hh-codex-noswallow-'));
  t.after(() => rm(dir, { recursive: true, force: true }));

  // 1. Generic CODEX_REQUEST_FAILED on thread/start (e.g. model/extension/native fault): NO fallback.
  {
    const urls = [];
    const runtime = createStubRuntime(dir, async (method, params) => {
      if (method === 'thread/start') {
        urls.push(params.config.mcp_servers.harnesshub.url);
        throw Object.assign(new Error('native error'), { code: 'CODEX_REQUEST_FAILED', nativeMethod: 'thread/start' });
      }
      throw new Error(`unexpected ${method}`);
    });
    runtime.setEntries({ model_mcp_surface: true });
    await assert.rejects(() => runtime.open({ cwd: dir }), { code: 'CODEX_REQUEST_FAILED' });
    assert.deepEqual(urls, ['http://127.0.0.1:65500/mcp/model'], 'unattributed RPC failure must not retry /mcp');
  }

  // 2. Auth error on thread/start: no fallback.
  {
    const urls = [];
    const runtime = createStubRuntime(dir, async (method, params) => {
      if (method === 'thread/start') {
        urls.push(params.config.mcp_servers.harnesshub.url);
        throw Object.assign(new Error('auth required'), { code: 'CODEX_AUTH_REQUIRED' });
      }
      throw new Error(`unexpected ${method}`);
    });
    runtime.setEntries({ model_mcp_surface: true });
    await assert.rejects(() => runtime.open({ cwd: dir }), { code: 'CODEX_AUTH_REQUIRED' });
    assert.deepEqual(urls, ['http://127.0.0.1:65500/mcp/model']);
  }

  // 3. Unknown resume notFound: stays on /mcp and preserves notFound.
  {
    const urls = [];
    const runtime = createStubRuntime(dir, async (method, params) => {
      if (method === 'thread/resume') {
        urls.push(params.config.mcp_servers.harnesshub.url);
        throw Object.assign(new Error('no rollout'), { code: 'CODEX_REQUEST_FAILED', notFound: true });
      }
      throw new Error(`unexpected ${method}`);
    });
    runtime.setEntries({ model_mcp_surface: true });
    await assert.rejects(() => runtime.open({ savedThreadId: 'missing-thread', cwd: dir }), err => err.notFound === true);
    assert.deepEqual(urls, ['http://127.0.0.1:65500/mcp']);
  }

  // 4. Permission mode unconfirmed: no fallback.
  {
    const urls = [];
    const runtime = createStubRuntime(dir, async (method, params) => {
      if (method === 'configRequirements/read') return { requirements: null };
      if (method === 'thread/start') {
        urls.push(params.config.mcp_servers.harnesshub.url);
        return {
          thread: { id: 'perm-1', turns: [] },
          cwd: dir,
          approvalPolicy: 'never',
          approvalsReviewer: 'user',
          sandbox: { type: 'readOnly' },
        };
      }
      if (method === 'thread/unsubscribe') return { status: 'unsubscribed' };
      throw new Error(`unexpected ${method}`);
    });
    runtime.setEntries({ model_mcp_surface: true });
    await assert.rejects(() => runtime.open({ cwd: dir, permissionMode: 'full_access' }), { code: 'PERMISSION_MODE_UNCONFIRMED' });
    assert.deepEqual(urls, ['http://127.0.0.1:65500/mcp/model']);
  }

  // 5. Unverified model surface never upgrades attachmentPermissionState to full_access before fallback.
  {
    let permStateFile = null;
    let firstAttempt = true;
    const runtime = createStubRuntime(dir, async (method, params) => {
      if (method === 'configRequirements/read') return { requirements: null };
      if (method === 'thread/start') {
        permStateFile = params.config.mcp_servers.harnesshub_local.env.HARNESSHUB_PERMISSION_STATE_PATH;
        return {
          thread: { id: firstAttempt ? 'fa-1' : 'fa-2', turns: [] },
          cwd: dir,
          approvalPolicy: 'never',
          approvalsReviewer: 'user',
          sandbox: { type: 'dangerFullAccess' },
        };
      }
      if (method === 'mcpServerStatus/list') {
        const modeOnDisk = JSON.parse(await readFile(permStateFile, 'utf8')).permission_mode;
        assert.equal(modeOnDisk, 'workspace_write', 'full_access must not be written before model surface verification succeeds');
        firstAttempt = false;
        return { data: [{ name: 'harnesshub', runtimeStatus: 'connected', tools: LEGACY_TOOLS_MAP }], nextCursor: null };
      }
      if (method === 'thread/unsubscribe') return { status: 'unsubscribed' };
      throw new Error(`unexpected ${method}`);
    });
    runtime.setEntries({ model_mcp_surface: true });
    const id = await runtime.open({ cwd: dir, permissionMode: 'full_access' });
    assert.equal(runtime.threads.get(id).mcpSurface, 'legacy');
    assert.equal(JSON.parse(await readFile(permStateFile, 'utf8')).permission_mode, 'full_access');
  }

  // 6. Unexpected inProgress turn on safe idle reopen is never closed and is NOT claimed as 'model'.
  {
    const closed = [];
    const runtime = createStubRuntime(dir, async (method, params) => {
      if (method === 'thread/start') return { thread: { id: 'live-thread', turns: [] } };
      if (method === 'mcpServerStatus/list') {
        return { data: [{ name: 'harnesshub', runtimeStatus: 'connected', tools: MODEL_TOOLS_MAP }], nextCursor: null };
      }
      if (method === 'thread/unsubscribe') {
        closed.push(params.threadId);
        return { status: 'unsubscribed' };
      }
      if (method === 'thread/resume') {
        return { thread: { id: params.threadId, turns: [{ id: 'turn-live', status: 'inProgress' }] } };
      }
      throw new Error(`unexpected ${method}`);
    });
    runtime.setEntries({ model_mcp_surface: true });
    await runtime.open({ cwd: dir });
    await runtime.close('live-thread');
    closed.length = 0;

    const id = await runtime.open({ savedThreadId: 'live-thread', cwd: dir });
    assert.equal(id, 'live-thread');
    assert.deepEqual(closed, [], 'inProgress turn must never be closed for surface verification');
    assert.equal(runtime.threads.get(id).mcpSurface, 'unverified', 'unverified active turn must not be claimed as model');
  }
});
