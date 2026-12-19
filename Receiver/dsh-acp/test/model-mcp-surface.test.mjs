import assert from 'node:assert/strict';
import { EventEmitter } from 'node:events';
import { access, mkdtemp, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { test } from 'node:test';
import { MODEL_MCP_ALLOWLIST } from '../../common/hub-mcp.mjs';
import { extensionCatalog } from '../../common/extensions.mjs';
import { AcpProcess } from '../src/acp/process.mjs';
import { DshExtensions } from '../src/acp/extensions.mjs';
import { DshNativeRuntime } from '../src/native/runtime.mjs';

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
const MODEL_HUB_TOOLS = MODEL_MCP_ALLOWLIST.map(name => `mcp__HarnessHub__${name}`);
const LEGACY_HUB_TOOLS = [...MODEL_MCP_ALLOWLIST, ...REMOVED_CONTROL_TOOLS].map(name => `mcp__HarnessHub__${name}`);

const route = {
  projectId: '11111111-1111-4111-8111-111111111111',
  membershipId: '22222222-2222-4222-8222-222222222222',
  agentId: '33333333-3333-4333-8333-333333333333',
  connectorId: '44444444-4444-4444-8444-444444444444',
  generation: 1,
  requestId: 'req-1',
};

function makeRuntime(dir, { peer, proc, extensionsCompatible = true, warnings = [] }) {
  const runtime = new DshNativeRuntime({
    executable: 'dsh',
    home: path.join(dir, 'home'),
    workspace: dir,
    stateDir: dir,
    cacheDir: path.join(dir, 'cache'),
    token: 'synthetic-token',
    hubUrl: 'http://127.0.0.1:5617',
    apiKeyEnv: 'DEEPSEEK_API_KEY',
    extraEnv: { DEEPSEEK_API_KEY: 'SYNTHETIC' },
    guard: 'off',
    guardTags: [],
    log: {
      info() {},
      warn(event, fields) { warnings.push({ event, fields }); },
      error() {},
    },
  });
  runtime.setStore({ dir, hubInstanceId: 'hub-1', installationId: 'inst-1' });
  runtime.extensionsCompatible = extensionsCompatible;
  runtime.capabilities = { mcpCapabilities: { http: true }, sessionCapabilities: { resume: {}, close: {} } };
  runtime.globalPeer = peer;
  runtime.globalProcess = proc;
  return runtime;
}

test('DSH opens new sessions on /mcp/model when verifiable, keeps old Hub and non-verifiable DSH on /mcp', async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'hh-dsh-surface-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const opened = [];
  let seq = 0;
  const sessionUrl = new Map();
  const peer = {
    closed: false,
    async request(method, params) {
      if (method === 'session/new') {
        const id = `s-${++seq}`;
        const hub = params.mcpServers.find(s => s.name === 'HarnessHub');
        const local = params.mcpServers.find(s => s.name === 'harnesshub_local');
        opened.push({ id, hubUrl: hub.url, localBaseUrl: local.env.find(e => e.name === 'HARNESSHUB_BASE_URL')?.value });
        sessionUrl.set(id, hub.url);
        return { sessionId: id, configOptions: [] };
      }
      if (method === 'session/close') return {};
      throw new Error(`unexpected ${method}`);
    },
  };
  const proc = {
    async inventory(id) {
      const isModel = sessionUrl.get(id)?.endsWith('/mcp/model');
      return {
        complete: true,
        servers: ['HarnessHub', 'harnesshub_local'],
        tools: [...(isModel ? MODEL_HUB_TOOLS : LEGACY_HUB_TOOLS), 'mcp__harnesshub_local__attachments_send'],
        skills: [],
      };
    },
  };

  const runtime = makeRuntime(dir, { peer, proc, extensionsCompatible: true });

  // 1. Old Hub without model_mcp_surface -> /mcp.
  const idLegacy = await runtime.open({ cwd: dir, route });
  assert.equal(opened[0].hubUrl, 'http://127.0.0.1:5617/mcp');
  assert.equal(opened[0].localBaseUrl, 'http://127.0.0.1:5617');
  assert.equal(runtime.sessions.get(idLegacy).hubMcpSurface, 'legacy');

  // 2. Capability on + verifiable DSH -> /mcp/model, verified against full 17-tool allowlist.
  runtime.setEntries({ model_mcp_surface: true, tool_help: true });
  const idModel = await runtime.open({ cwd: dir, route });
  assert.equal(opened[1].hubUrl, 'http://127.0.0.1:5617/mcp/model');
  assert.equal(opened[1].localBaseUrl, 'http://127.0.0.1:5617');
  assert.equal(runtime.sessions.get(idModel).hubMcpSurface, 'model');
  assert.equal(await runtime.hasTool(idModel, 'harnesshub', 'tool_help'), true);

  // 3. Non-verifiable DSH (extensionsCompatible = false, e.g. Windows / old DSH) -> stays on /mcp.
  runtime.extensionsCompatible = false;
  const idNoFd3 = await runtime.open({ cwd: dir, route });
  assert.equal(opened[2].hubUrl, 'http://127.0.0.1:5617/mcp');
  assert.equal(runtime.sessions.get(idNoFd3).hubMcpSurface, 'legacy');
  proc.inventory = () => assert.fail('no inventory request without the private channel');
  assert.equal(await runtime.hasTool(idNoFd3, 'harnesshub', 'tool_help'), false);
});

test('DSH falls back once on inventory mismatch without blacklisting, and preserves explicit failure on unattributed RPC errors', async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'hh-dsh-fallback-'));
  t.after(() => rm(dir, { recursive: true, force: true }));

  for (const mode of ['stale-26', 'incomplete']) {
    const warnings = [];
    const calls = [];
    const closed = [];
    let seq = 0;
    const peer = {
      closed: false,
      async request(method, params) {
        if (method === 'session/new') {
          calls.push(params.mcpServers.find(s => s.name === 'HarnessHub').url);
          return { sessionId: `${mode}-${++seq}`, configOptions: [] };
        }
        if (method === 'session/close') {
          closed.push(params.sessionId);
          return {};
        }
        throw new Error(`unexpected ${method}`);
      },
    };
    const proc = {
      async inventory() {
        if (mode === 'incomplete') return { complete: false, servers: ['HarnessHub'], tools: MODEL_HUB_TOOLS, skills: [] };
        return { complete: true, servers: ['HarnessHub', 'harnesshub_local'], tools: LEGACY_HUB_TOOLS, skills: [] };
      },
    };
    const runtime = makeRuntime(dir, { peer, proc, warnings });
    runtime.setEntries({ model_mcp_surface: true });

    const id = await runtime.open({ cwd: dir, route });
    assert.deepEqual(calls, ['http://127.0.0.1:5617/mcp/model', 'http://127.0.0.1:5617/mcp'], mode);
    assert.equal(runtime.sessions.get(id).hubMcpSurface, 'legacy', mode);
    assert.equal(warnings.filter(w => w.event === 'dsh-mcp-model-fallback').length, 1, mode);
    assert.equal(closed.length, 1, `${mode} must close unverified session`);

    // Next open still tries /mcp/model once (no persistent downgrade blacklist).
    calls.length = 0;
    const id2 = await runtime.open({ cwd: dir, route });
    assert.deepEqual(calls, ['http://127.0.0.1:5617/mcp/model', 'http://127.0.0.1:5617/mcp'], `${mode} no blacklist`);
    assert.equal(runtime.sessions.get(id2).hubMcpSurface, 'legacy');
  }

  // Unattributed session/new RPC failure must NOT silently retry /mcp.
  const rpcCalls = [];
  const runtime = makeRuntime(dir, {
    peer: {
      closed: false,
      async request(method, params) {
        if (method === 'session/new') {
          rpcCalls.push(params.mcpServers.find(s => s.name === 'HarnessHub').url);
          throw Object.assign(new Error('native error'), { code: 'ACP_REQUEST_FAILED' });
        }
        return {};
      },
    },
    proc: { async inventory() { throw new Error('must not be called'); } },
  });
  runtime.setEntries({ model_mcp_surface: true });
  await assert.rejects(() => runtime.open({ cwd: dir, route }), { code: 'ACP_REQUEST_FAILED' });
  assert.deepEqual(rpcCalls, ['http://127.0.0.1:5617/mcp/model']);
});

test('DSH cold resume defaults to legacy /mcp; failed cold resume falling through to session/new switches to /mcp/model', async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'hh-dsh-cold-resume-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const trace = [];
  const peer = {
    closed: false,
    async request(method, params) {
      const url = params.mcpServers?.find(s => s.name === 'HarnessHub')?.url ?? null;
      trace.push({ method, sessionId: params.sessionId ?? null, url });
      if (method === 'session/resume' && params.sessionId === 'cold-known') return { configOptions: [] };
      if (method === 'session/resume' && params.sessionId === 'cold-missing') {
        throw Object.assign(new Error('not found'), { nativeCode: -32002 });
      }
      if (method === 'session/new') return { sessionId: 'fresh-model', configOptions: [] };
      return {};
    },
  };
  const proc = {
    async inventory() {
      return { complete: true, servers: ['HarnessHub', 'harnesshub_local'], tools: MODEL_HUB_TOOLS, skills: [] };
    },
  };
  const runtime = makeRuntime(dir, { peer, proc });
  runtime.setEntries({ model_mcp_surface: true });

  // 1. Unknown cold resume succeeds -> must stay on legacy /mcp.
  const resumed = await runtime.open({ savedThreadId: 'cold-known', cwd: dir, route });
  assert.equal(resumed, 'cold-known');
  assert.deepEqual(trace[0], { method: 'session/resume', sessionId: 'cold-known', url: 'http://127.0.0.1:5617/mcp' });
  assert.equal(runtime.sessions.get(resumed).hubMcpSurface, 'legacy');

  // 2. Unknown cold resume fails (-32002) and falls through to session/new -> recomputes mcpServers for /mcp/model.
  const created = await runtime.open({ savedThreadId: 'cold-missing', cwd: dir, route });
  assert.equal(created, 'fresh-model');
  assert.deepEqual(trace[1], { method: 'session/resume', sessionId: 'cold-missing', url: 'http://127.0.0.1:5617/mcp' });
  assert.deepEqual(trace[2], { method: 'session/new', sessionId: null, url: 'http://127.0.0.1:5617/mcp/model' });
  assert.equal(runtime.sessions.get(created).hubMcpSurface, 'model');
});

test('DSH isolates per-session extension fingerprints across branches on a shared scoped process and detects real drift', async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'hh-dsh-branch-fp-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  let seq = 0;
  const sessionTools = new Map();
  const scopedPeer = {
    closed: false,
    async request(method, params) {
      if (method === 'session/new') {
        const id = `scoped-${++seq}`;
        const isModel = params.mcpServers.find(s => s.name === 'HarnessHub').url.endsWith('/mcp/model');
        sessionTools.set(id, [...(isModel ? MODEL_HUB_TOOLS : LEGACY_HUB_TOOLS), 'mcp__harnesshub_local__attachments_send']);
        return { sessionId: id, configOptions: [] };
      }
      if (method === 'session/close') return {};
      throw new Error(`unexpected ${method}`);
    },
  };
  const scopedProc = {
    async inventory(id) {
      return {
        complete: true,
        servers: ['HarnessHub', 'harnesshub_local'],
        tools: sessionTools.get(id),
        skills: [],
      };
    },
  };
  const runtime = makeRuntime(dir, { peer: scopedPeer, proc: scopedProc });
  const catalogVersion = extensionCatalog([]).version;
  const sharedPrepared = {
    home: path.join(dir, 'scoped-home'),
    cwd: dir,
    profile: 'acp',
    servers: [],
    skills: [],
    catalogVersion,
    selectedIds: [],
    definitionVersions: {},
    fingerprint: null,
    receipt: null,
  };
  const intent = { catalog_version: catalogVersion, extension_ids: [], definition_versions: {} };
  runtime.scoped.set(route.projectId, {
    process: scopedProc,
    peer: scopedPeer,
    extensions: sharedPrepared,
    intent,
    allowDynamicExtensions: false,
    route,
    restarting: false,
  });

  const origPrepare = DshExtensions.prototype.prepare;
  DshExtensions.prototype.prepare = async () => sharedPrepared;
  try {
    // Branch A opens on legacy /mcp.
    runtime.setEntries({ model_mcp_surface: false });
    const branchA = await runtime.open({ cwd: dir, route, extensions: intent });
    const fpA = runtime.sessions.get(branchA).extensions.fingerprint;
    assert.ok(fpA, 'Branch A must record its legacy fingerprint');
    assert.equal(sharedPrepared.fingerprint, null, 'shared scoped.extensions must not be mutated in place');

    // Park Branch A (keepNative: true) and flip model_mcp_surface on.
    await runtime.close(branchA, { keepNative: true });
    runtime.setEntries({ model_mcp_surface: true });

    // Branch B opens new on the SAME scoped process with /mcp/model -> independent fingerprint F2.
    const branchB = await runtime.open({ cwd: dir, route, extensions: intent });
    const fpB = runtime.sessions.get(branchB).extensions.fingerprint;
    assert.ok(fpB && fpB !== fpA, 'Branch B must record its own model fingerprint without colliding with Branch A');
    assert.equal(runtime.sessions.get(branchB).hubMcpSurface, 'model');

    // Reattach Branch A: preserves legacy surface and verifies against original fpA!
    const reattachedA = await runtime.open({ savedThreadId: branchA, cwd: dir, route, extensions: intent });
    assert.equal(reattachedA, branchA);
    assert.equal(runtime.sessions.get(branchA).hubMcpSurface, 'legacy');
    assert.equal(runtime.sessions.get(branchA).extensions.fingerprint, fpA);

    // If tools drift on Branch A, verify MUST throw EXTENSIONS_CHANGED (fingerprint is never weakened).
    sessionTools.set(branchA, [...MODEL_HUB_TOOLS, 'mcp__harnesshub_local__attachments_send']);
    await assert.rejects(
      () => new DshExtensions([]).verify(scopedProc, branchA, runtime.sessions.get(branchA).extensions, null, ['HarnessHub', 'harnesshub_local']),
      { code: 'EXTENSIONS_CHANGED' },
    );
  } finally {
    DshExtensions.prototype.prepare = origPrepare;
  }
});

test('DSH same-ID scoped reopen preserves original fingerprint for unchanged intent and never disrupts a shared scoped peer', async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'hh-dsh-reopen-fp-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const catalogVersion = extensionCatalog([]).version;
  const intent = { catalog_version: catalogVersion, extension_ids: [], definition_versions: {} };
  const sharedPrepared = {
    home: path.join(dir, 'scoped-home'),
    cwd: dir,
    profile: 'acp',
    servers: [],
    skills: [],
    catalogVersion,
    selectedIds: [],
    definitionVersions: {},
    fingerprint: null,
    receipt: null,
  };
  let invTools = [...MODEL_HUB_TOOLS, 'mcp__harnesshub_local__attachments_send'];
  const resumeUrls = [];
  const peerA = {
    closed: false,
    async request(method, params) {
      if (method === 'session/new') return { sessionId: 'sess-model-1', configOptions: [] };
      if (method === 'session/close') return {};
      throw new Error(`unexpected ${method}`);
    },
  };
  const procA = {
    async inventory() {
      return { complete: true, servers: ['HarnessHub', 'harnesshub_local'], tools: invTools, skills: [] };
    },
  };
  const peerB = {
    closed: false,
    async request(method, params) {
      if (method === 'session/resume') {
        resumeUrls.push({ sessionId: params.sessionId, url: params.mcpServers.find(s => s.name === 'HarnessHub').url });
        return { configOptions: [] };
      }
      if (method === 'session/close') return {};
      throw new Error(`unexpected ${method}`);
    },
  };
  let invToolsB = [...MODEL_HUB_TOOLS, 'mcp__harnesshub_local__attachments_send'];
  const procB = {
    async inventory() {
      return { complete: true, servers: ['HarnessHub', 'harnesshub_local'], tools: invToolsB, skills: [] };
    },
  };

  const runtime = makeRuntime(dir, { peer: peerA, proc: procA });
  runtime.setEntries({ model_mcp_surface: true });
  runtime.scoped.set(route.projectId, {
    process: procA, peer: peerA, extensions: sharedPrepared, intent, allowDynamicExtensions: false, route, restarting: false,
  });

  const origPrepare = DshExtensions.prototype.prepare;
  DshExtensions.prototype.prepare = async () => sharedPrepared;
  try {
    // 1. Open model session on peerA and record its fingerprint.
    const id = await runtime.open({ cwd: dir, route, extensions: intent });
    const origFp = runtime.sessions.get(id).extensions.fingerprint;
    assert.ok(origFp);
    await runtime.close(id, { keepNative: true });

    // 2. Move scoped to fresh unshared peerB and reopen same ID with unchanged intent -> preserves origFp!
    runtime.scoped.set(route.projectId, {
      process: procB, peer: peerB, extensions: sharedPrepared, intent, allowDynamicExtensions: false, route, restarting: false,
    });
    // Add an extra unrelated skill to simulate drift on peerB even though HarnessHub still has 17 tools.
    const origInvB = procB.inventory;
    procB.inventory = async () => ({
      complete: true,
      servers: ['HarnessHub', 'harnesshub_local'],
      tools: [...MODEL_HUB_TOOLS, 'mcp__harnesshub_local__attachments_send', 'mcp__harnesshub_local__extra_drifted_tool'],
      skills: [],
    });
    await assert.rejects(
      () => runtime.open({ savedThreadId: id, cwd: dir, route, extensions: intent }),
      { code: 'EXTENSIONS_CHANGED' },
      'same-ID reopen with unchanged intent must preserve original fingerprint and catch drift',
    );
    assert.equal(resumeUrls.at(-1).url, 'http://127.0.0.1:5617/mcp/model');

    // 3. When another active/idle session shares peerB, reopen must NOT attempt model-resume #stopScoped restart.
    procB.inventory = origInvB;
    runtime.sessions.set('other-live-session', { sessionId: 'other-live-session', peer: peerB, process: procB, hubMcpSurface: 'legacy' });
    const reopenedShared = await runtime.open({ savedThreadId: id, cwd: dir, route, extensions: intent });
    assert.equal(reopenedShared, id);
    assert.equal(resumeUrls.at(-1).url, 'http://127.0.0.1:5617/mcp', 'shared scoped peer must stay on legacy without restarting peer');
    assert.ok(runtime.sessions.has('other-live-session'), 'other active session on shared peer must stay undisturbed');
  } finally {
    DshExtensions.prototype.prepare = origPrepare;
  }
});

test('DSH does not swallow user-extension verification failures into MCP fallback after 17-tool HarnessHub check passes', async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'hh-dsh-ext-noswallow-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const calls = [];
  const closed = [];
  const scopedPeer = {
    closed: false,
    async request(method, params) {
      if (method === 'session/new') {
        calls.push(params.mcpServers.find(s => s.name === 'HarnessHub').url);
        return { sessionId: 'ext-fail-1', configOptions: [] };
      }
      if (method === 'session/close') {
        closed.push(params.sessionId);
        return {};
      }
      throw new Error(`unexpected ${method}`);
    },
  };
  const scopedProc = {
    async inventory() {
      // HarnessHub has the exact 17-tool model allowlist, but requested user extension 'ext_docs' is missing!
      return {
        complete: true,
        servers: ['HarnessHub', 'harnesshub_local'],
        tools: [...MODEL_HUB_TOOLS, 'mcp__harnesshub_local__attachments_send'],
        skills: [],
      };
    },
  };
  const runtime = makeRuntime(dir, { peer: scopedPeer, proc: scopedProc });
  const extDef = {
    extension_id: 'ext-1',
    kind: 'mcp',
    display_name: 'Docs',
    mcp: { transport: 'stdio', command: process.execPath, args: [], env: {} },
  };
  runtime.updateExtensions([extDef]);
  const catalog = extensionCatalog([extDef]);
  const defVersion = catalog.entries[0].definition_version;
  const sharedPrepared = {
    home: path.join(dir, 'scoped-home'),
    cwd: dir,
    profile: 'acp',
    servers: [{ type: 'stdio', name: 'ext_docs', command: process.execPath, args: [], env: [] }],
    skills: [],
    catalogVersion: catalog.version,
    selectedIds: ['ext-1'],
    definitionVersions: { 'ext-1': defVersion },
    fingerprint: null,
    receipt: null,
  };
  const intent = { catalog_version: catalog.version, extension_ids: ['ext-1'], definition_versions: { 'ext-1': defVersion } };
  runtime.scoped.set(route.projectId, {
    process: scopedProc,
    peer: scopedPeer,
    extensions: sharedPrepared,
    intent,
    allowDynamicExtensions: false,
    route,
    restarting: false,
  });
  const origPrepare = DshExtensions.prototype.prepare;
  DshExtensions.prototype.prepare = async () => sharedPrepared;
  try {
    runtime.setEntries({ model_mcp_surface: true });
    await assert.rejects(() => runtime.open({ cwd: dir, route, extensions: intent }), { code: 'EXTENSIONS_UNCONFIRMED' });
    assert.deepEqual(calls, ['http://127.0.0.1:5617/mcp/model'], 'user extension error must not trigger /mcp fallback');
    assert.deepEqual(closed, ['ext-fail-1']);
  } finally {
    DshExtensions.prototype.prepare = origPrepare;
  }
});

test('controlled startup reuses only the compatibility handshake and starts a shared peer on demand',
  { skip: process.platform !== 'linux' }, async t => {
    const dir = await mkdtemp(path.join(tmpdir(), 'hh-dsh-controlled-start-'));
    const executable = path.join(dir, 'dsh');
    await writeFile(executable, '');
    await writeFile(path.join(dir, 'package.json'), JSON.stringify({ name: '@deepseek-ai/dsh', version: '0.3.0-rc.2' }));
    const runtime = makeRuntime(dir, { peer: null, proc: null });
    runtime.config.executable = executable;
    runtime.setEntries({ receiver_extensions: true, receiver_workspaces: true, session_permission_modes: true,
      turn_steering: true, model_mcp_surface: true, tool_help: true });
    t.after(async () => { await runtime.stop(); await rm(dir, { recursive: true, force: true }); });
    const started = [], stopped = [], modes = [], inventory = [], changed = [];
    const configOptions = currentValue => [{ id: 'model', type: 'select', currentValue,
      options: [{ value: 'local-a' }, { value: 'local-b' }] }];
    let seq = 0;
    t.mock.method(AcpProcess.prototype, 'start', async function () {
      started.push(this);
      const peer = new EventEmitter();
      peer.request = async (method, params) => {
        if (method === 'session/new') return { sessionId: `session-${++seq}`, configOptions: configOptions('local-a') };
        if (method === 'session/set_config_option') {
          changed.push([this, params.value]);
          return { configOptions: configOptions(params.value) };
        }
        throw new Error(`unexpected method ${method}`);
      };
      return { peer };
    });
    t.mock.method(AcpProcess.prototype, 'stop', async function () { stopped.push(this); });
    t.mock.method(AcpProcess.prototype, 'initialize', async () => ({
      protocolVersion: 1, agentInfo: { name: 'deepseek-harness-acp', version: '0.0.1' },
      agentCapabilities: { mcpCapabilities: { http: true }, promptCapabilities: { image: {} } },
    }));
    t.mock.method(AcpProcess.prototype, 'permissionCapabilities', async () =>
      ({ permission_modes: ['workspace_write', 'full_access'], turn_steering: true }));
    t.mock.method(AcpProcess.prototype, 'applyPermissionMode', async function (_id, _cwd, mode) { modes.push([this, mode]); });
    t.mock.method(AcpProcess.prototype, 'readPermissionMode', async () => modes.at(-1)[1]);
    t.mock.method(AcpProcess.prototype, 'inventory', async function () {
      inventory.push(this);
      return this === started[0] ? { complete: true, servers: [], tools: [], skills: [] }
        : { complete: true, servers: ['HarnessHub', 'harnesshub_local'], tools: MODEL_HUB_TOOLS, skills: [] };
    });

    assert.deepEqual(await runtime.start(), { name: 'deepseek-harness-acp', version: '0.0.1' });
    assert.equal(started.length, 1);
    assert.deepEqual(stopped, [started[0]]);
    assert.equal(runtime.globalPeer, null);
    assert.equal(runtime.acceptsImages && runtime.sessionPermissionModes && runtime.nativeTurnSteering, true);
    assert.deepEqual(modes, [[started[0], 'workspace_write'], [started[0], 'full_access']]);
    const extensions = { catalog_version: extensionCatalog([], true).version, extension_ids: [], definition_versions: {} };
    const branch = { ...route, branchId: '55555555-5555-4555-8555-555555555555' };
    const hint = { ...branch, controlled: true, foreground: true, cwd: dir, catalogVersion: extensions.catalog_version };
    await runtime.prewarm(hint);
    await runtime.prewarm(hint);
    assert.equal(started.length, 2);
    assert.equal(seq, 1, 'only the offline compatibility session exists before open');
    assert.equal(inventory.length, 1);
    const id = await runtime.open({ cwd: dir, route: branch, extensions, settings: { model: 'local-b' }, permissionMode: 'workspace_write' });
    assert.equal(started.length, 2);
    assert.equal(runtime.sessions.get(id).process, started[1]);
    assert.equal(runtime.getMetadata(id).model, 'local-b');
    assert.deepEqual(changed, [[started[1], 'local-b']]);
    assert.deepEqual(modes.at(-1), [started[1], 'workspace_write']);
    assert.ok(inventory.includes(started[1]), 'real session has its own inventory verification');
    assert.equal(runtime.globalPeer, null);

    t.mock.timers.enable({ apis: ['setTimeout'] });
    await runtime.close(id, { keepNative: true });
    t.mock.timers.tick(300_000);
    assert.equal(runtime.scoped.size, 0);
    assert.deepEqual(stopped, [started[0], started[1]]);

    // An unclaimed standby has a private throwaway home but never a native project session.
    const seqBefore = seq;
    await runtime.prewarm(hint);
    const unclaimed = runtime.standby.prepared.home;
    assert.equal(started.length, 3);
    await runtime.prewarm({ ...hint, branchId: 'other-branch' });
    assert.equal(started.length, 4);
    assert.equal(stopped.at(-1), started[2]);
    assert.equal(seq, seqBefore);
    assert.notEqual(runtime.standby.prepared.home, unclaimed);
    await assert.rejects(access(unclaimed), { code: 'ENOENT' });
    const spare = runtime.standby;
    t.mock.timers.tick(300_000);
    await spare.stopping;
    assert.equal(stopped.at(-1), started[3]);
    assert.equal(runtime.standby, null);
    await runtime.prewarm({ ...hint, savedThreadId: '00000000-0000-4000-8000-888888888888' });
    assert.equal(started.length, 4, 'unavailable history cannot acquire an unrelated home');

    // A restart can still encounter an old session without controlled extensions.
    const legacy = await Promise.all(['left', 'right'].map(projectId =>
      runtime.open({ cwd: dir, route: { ...route, projectId } })));
    assert.equal(started.length, 5);
    for (const threadId of legacy) assert.equal(runtime.sessions.get(threadId).process, started[4]);
    await runtime.stop();
    assert.equal(stopped.length, 5);
  });

test('resident DSH retires only parked sessions and joins a racing close before resuming', async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'hh-dsh-resident-'));
  const gate = Promise.withResolvers();
  const calls = [];
  let seq = 0, stops = 0, failClose = false;
  const peer = { request: async (method, params) => {
    calls.push([method, params.sessionId]);
    if (method === 'session/new') return { sessionId: 'id-' + ++seq, configOptions: [] };
    if (method === 'session/resume') return { configOptions: [] };
    if (method === 'session/close') {
      if (failClose) throw Object.assign(new Error('timeout'), { code: 'TIMEOUT' });
      await gate.promise;
      return {};
    }
    assert.fail('unexpected method ' + method);
  } };
  const proc = { stop: async () => { stops++; } };
  const runtime = makeRuntime(dir, { peer, proc, extensionsCompatible: false });
  runtime.keepSharedProcess = true;
  t.after(async () => { gate.resolve(); await runtime.stop(); await rm(dir, { recursive: true, force: true }); });
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const a = await runtime.open({ cwd: dir, route });
  const b = await runtime.open({ cwd: dir, route: { ...route, projectId: 'other' } });
  const restore = () => runtime.open({ cwd: dir, route, savedThreadId: a });
  await runtime.close(a, { keepNative: true });
  t.mock.timers.tick(299_999);
  assert.equal(await restore(), a);
  t.mock.timers.tick(1);
  assert.equal(calls.length, 2, 'a quick switch reattaches and cancels the idle timer');
  await runtime.close(a, { keepNative: true });
  t.mock.timers.tick(300_000);
  assert.deepEqual(calls.at(-1), ['session/close', a]);
  const restored = restore();
  await Promise.resolve();
  assert.equal(calls.length, 3, 'a pending close cannot race a new session');
  assert.equal(runtime.sessions.get(b).peer, peer);
  gate.resolve();
  assert.equal(await restored, a);
  assert.deepEqual(calls.at(-1), ['session/resume', a]);
  assert.equal(runtime.wasResumed(a), true);
  await runtime.close(a, { keepNative: true });
  await runtime.close(b, { keepNative: true });
  t.mock.timers.tick(300_000);
  await Promise.all([...runtime.idle.values()].map(s => s.closing));
  assert.equal(runtime.idle.size, 0);
  assert.equal(runtime.sessions.size, 0);
  assert.equal(runtime.globalPeer, peer);
  assert.equal(stops, 0);
  assert.equal(await restore(), a);

  // An ambiguous close must never kill a sibling or silently reattach the old handle.
  const other = await runtime.open({ cwd: dir, route: { ...route, projectId: 'second' } });
  failClose = true;
  await runtime.close(a, { keepNative: true });
  t.mock.timers.tick(300_000);
  await assert.rejects(restore(), { code: 'ACP_SESSION_CLOSE_UNCONFIRMED' });
  assert.equal(runtime.sessions.get(other).peer, peer);
  assert.equal(stops, 0);
  await runtime.close(other, { keepNative: true });
  assert.equal(stops, 1, 'recycle only once safe after an ambiguous close');
  assert.equal(runtime.globalPeer, null);
});

test('DSH shares one warm process, releases it only without leases and waits for exit before resume', async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'hh-dsh-standby-'));
  const runtime = makeRuntime(dir, { peer: null, proc: null });
  const started = [], stopped = [], calls = [];
  const barrier = Promise.withResolvers();
  let recoveries = 0, seq = 0;
  runtime.on('recovering', () => recoveries++);
  t.after(async () => { barrier.resolve(); await runtime.stop(); await rm(dir, { recursive: true, force: true }); });
  t.mock.timers.enable({ apis: ['setTimeout'] });
  t.mock.method(AcpProcess.prototype, 'start', async function () {
    started.push(this);
    const peer = new EventEmitter();
    peer.request = async (method, params) => {
      calls.push(method);
      if (method === 'session/new') return { sessionId: 'id-' + ++seq, configOptions: [] };
      if (method === 'session/resume') return { sessionId: params.sessionId, configOptions: [] };
      assert.fail('unexpected RPC ' + method);
    };
    this.testPeer = peer;
    return { peer };
  });
  t.mock.method(AcpProcess.prototype, 'initialize', async () => ({
    protocolVersion: 1, agentCapabilities: { mcpCapabilities: { http: true }, sessionCapabilities: { resume: {} } },
  }));
  t.mock.method(AcpProcess.prototype, 'stop', async function () {
    stopped.push(this);
    this.testPeer.emit('closed');
    await barrier.promise;
  });
  await runtime.start();
  assert.equal(started.length, 1);
  assert.deepEqual(calls, []);
  const a = await runtime.open({ cwd: dir, route });
  const b = await runtime.open({ cwd: dir, route: { ...route, projectId: 'other' } });
  await runtime.close(a, { keepNative: true });
  t.mock.timers.tick(300_001);
  assert.equal(stopped.length, 0, 'a different project still owns the process');
  await runtime.close(b, { keepNative: true });
  t.mock.timers.tick(299_999);
  assert.equal(stopped.length, 0);
  t.mock.timers.tick(1);
  assert.deepEqual(stopped, [started[0]]);
  assert.equal(recoveries, 0);
  assert.equal(runtime.globalPeer, null);
  const warm = () => runtime.prewarm({ foreground: true, ...route });
  const warming = warm();
  await Promise.resolve();
  assert.equal(started.length, 1, 'foreground also waits for home retirement');
  barrier.resolve();
  await warming;
  assert.equal(started.length, 2);
  assert.deepEqual(calls, ['session/new', 'session/new'], 'no project RPC on foreground');
  t.mock.timers.tick(299_999);
  await warm();
  t.mock.timers.tick(299_999);
  assert.equal(stopped.length, 1);
  t.mock.timers.tick(1);
  assert.equal(stopped.length, 2);
  const pending = [warm(), warm()];
  const resume = runtime.open({ cwd: dir, savedThreadId: a, route });
  await Promise.all(pending);
  assert.equal(await resume, a);
  assert.equal(runtime.wasResumed(a), true);
  assert.deepEqual(calls, ['session/new', 'session/new', 'session/resume']);
  t.mock.timers.tick(600_000);
  assert.equal(started.length, 3, 'concurrent foreground and resume share one start');
  assert.equal(stopped.length, 2);
  assert.equal(recoveries, 0);
});


test('controlled standby never crosses a membership change and failure does not poison a later start',
  { skip: process.platform !== 'linux' }, async t => {
    const dir = await mkdtemp(path.join(tmpdir(), 'hh-dsh-standby-'));
    const runtime = makeRuntime(dir, { peer: null, proc: null });
    runtime.installationVersion = '0.3.0-rc.2';
    runtime.agentInfo = { name: 'deepseek-harness-acp', version: '0.0.1' };
    runtime.config.executable = path.join(dir, 'dsh');
    await writeFile(runtime.config.executable, '');
    t.after(async () => { await runtime.stop(); await rm(dir, { recursive: true, force: true }); });
    const started = [], stopped = [];
    let fail = true;
    t.mock.method(AcpProcess.prototype, 'start', async function () {
      started.push(this);
      const peer = new EventEmitter();
      peer.request = async () => { throw new Error('unexpected project RPC'); };
      return { peer };
    });
    t.mock.method(AcpProcess.prototype, 'stop', async function () { stopped.push(this); });
    t.mock.method(AcpProcess.prototype, 'initialize', async options => {
      assert.ok(options.timeoutMs < 120000);
      if (fail) throw Object.assign(new Error('probe failed'), { code: 'ACP_REQUEST_FAILED' });
      return { agentInfo: runtime.agentInfo, agentCapabilities: runtime.capabilities };
    });
    const hint = { ...route, branchId: '55555555-5555-4555-8555-555555555555', controlled: true,
      foreground: true, cwd: dir, catalogVersion: extensionCatalog([], true).version };
    await assert.rejects(runtime.prewarm(hint), { code: 'ACP_REQUEST_FAILED' });
    assert.equal(runtime.standby, null);
    assert.equal(stopped[0], started[0]);
    fail = false;
    await runtime.prewarm(hint);
    const previous = runtime.standby;
    await runtime.prewarm({ ...hint, membershipId: 'replaced' });
    assert.notEqual(runtime.standby, previous);
    assert.equal(stopped[1], started[1]);
    await runtime.stop();
    assert.equal(stopped[2], started[2]);
    assert.equal(runtime.sessions.size, 0);
  });
