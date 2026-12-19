import assert from 'node:assert/strict';
import { EventEmitter } from 'node:events';
import { mkdtemp, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { test } from 'node:test';
import { createConnector } from '../connector.mjs';
import { Store } from '../store.mjs';
import { HubClient } from '../hub/http.mjs';
import { loadMessage } from '../hub/messages.mjs';
import { CODEX_HARNESS } from '../../codex-app-server/src/connector.mjs';
import {
  HUB_MCP_LEGACY_PATH,
  HUB_MCP_MODEL_HEADER,
  HUB_MCP_MODEL_PATH,
  MODEL_MCP_ALLOWLIST,
  codexServerMatchesModelSurface,
  dshInventoryMatchesModelSurface,
  hubMcpPath,
  modelMcpSurfaceEnabled,
  resolveHubMcpUrl,
} from '../hub-mcp.mjs';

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
const LEGACY_26_TOOLS = [...MODEL_MCP_ALLOWLIST, ...REMOVED_CONTROL_TOOLS];

test('HubClient.meta opts into model_mcp_surface with X-HarnessHub-Model-Mcp: 1', async () => {
  const original = globalThis.fetch;
  let captured = null;
  globalThis.fetch = async (url, init) => {
    captured = { url, init };
    return new Response(JSON.stringify({
      data: { contract_version: '1.0', entries: { tool_help: true, model_mcp_surface: true } },
    }), { status: 200, headers: { 'content-type': 'application/json' } });
  };
  try {
    const client = new HubClient({ baseUrl: 'http://synthetic.invalid', token: 'synthetic' });
    const meta = await client.meta();
    assert.equal(captured.url, 'http://synthetic.invalid/api/v1/meta');
    assert.equal(captured.init.headers[HUB_MCP_MODEL_HEADER], '1');
    assert.equal(captured.init.headers['X-HarnessHub-Tool-Help'], '1');
    assert.equal(captured.init.headers['X-HarnessHub-Builtin-Extensions'], '1');
    assert.equal(captured.init.headers['X-HarnessHub-Receiver-Turn-Progress'], '1');
    assert.equal(captured.init.headers['X-HarnessHub-Request-Usage'], '1');
    assert.equal(captured.init.headers['X-HarnessHub-Memory-Settings'], '1');
    assert.equal(captured.init.headers['X-HarnessHub-Native-Prewarm'], '1');
    assert.equal(meta.entries.model_mcp_surface, true);
  } finally {
    globalThis.fetch = original;
  }
});

test('message detail opts into builtin extension metadata without dropping caller options', async () => {
  let captured = null;
  const message = await loadMessage({ get: async (path, query, options) => {
    captured = { path, query, options }; return { message_id: 'm', author_kind: 'user' };
  } }, 'project', 'message', { signal: 'synthetic-signal' });
  assert.equal(message.author_kind, 'user');
  assert.equal(captured.path, '/api/v1/projects/project/messages/message');
  assert.equal(captured.query, undefined);
  assert.equal(captured.options.signal, 'synthetic-signal');
  assert.equal(captured.options.headers['X-HarnessHub-Builtin-Extensions'], '1');
});

test('fixed MCP path resolution separates HTTP base from /mcp and /mcp/model', () => {
  assert.equal(MODEL_MCP_ALLOWLIST.length, 17);
  for (const removed of REMOVED_CONTROL_TOOLS) {
    assert.ok(!MODEL_MCP_ALLOWLIST.includes(removed), `removed tool must not be in allowlist: ${removed}`);
  }
  assert.equal(modelMcpSurfaceEnabled(null), false);
  assert.equal(modelMcpSurfaceEnabled({}), false);
  assert.equal(modelMcpSurfaceEnabled({ model_mcp_surface: false }), false);
  assert.equal(modelMcpSurfaceEnabled({ model_mcp_surface: 'true' }), false);
  assert.equal(modelMcpSurfaceEnabled({ model_mcp_surface: true }), true);

  assert.equal(hubMcpPath('legacy'), HUB_MCP_LEGACY_PATH);
  assert.equal(hubMcpPath('model'), HUB_MCP_MODEL_PATH);
  assert.equal(hubMcpPath({ model_mcp_surface: true }), HUB_MCP_MODEL_PATH);
  assert.equal(hubMcpPath({ model_mcp_surface: false }), HUB_MCP_LEGACY_PATH);

  const base = 'http://127.0.0.1:5617///';
  assert.equal(resolveHubMcpUrl(base, 'legacy'), 'http://127.0.0.1:5617/mcp');
  assert.equal(resolveHubMcpUrl(base, 'model'), 'http://127.0.0.1:5617/mcp/model');
  assert.equal(resolveHubMcpUrl(base, { model_mcp_surface: true }), 'http://127.0.0.1:5617/mcp/model');
  assert.equal(resolveHubMcpUrl(base, {}), 'http://127.0.0.1:5617/mcp');
});

test('codexServerMatchesModelSurface requires connected harnesshub and exact 17-tool allowlist', () => {
  const objectTools = Object.fromEntries(MODEL_MCP_ALLOWLIST.map(name => [name, {}]));
  assert.equal(codexServerMatchesModelSurface({ name: 'harnesshub', runtimeStatus: 'connected', tools: objectTools }), true);
  assert.equal(codexServerMatchesModelSurface({
    name: 'HarnessHub',
    status: 'connected',
    tools: MODEL_MCP_ALLOWLIST.map(name => ({ name: `mcp__HarnessHub__${name}` })),
  }), true);

  // Stale 26-tool legacy list must be rejected even though messages_send is present.
  const stale26 = Object.fromEntries(LEGACY_26_TOOLS.map(name => [name, {}]));
  assert.equal(codexServerMatchesModelSurface({ name: 'harnesshub', runtimeStatus: 'connected', tools: stale26 }), false);

  // Missing one tool or adding one control tool must be rejected.
  assert.equal(codexServerMatchesModelSurface({ name: 'harnesshub', runtimeStatus: 'connected', tools: MODEL_MCP_ALLOWLIST.slice(0, 16) }), false);
  assert.equal(codexServerMatchesModelSurface({ name: 'harnesshub', runtimeStatus: 'connected', tools: [...MODEL_MCP_ALLOWLIST, 'inbox_read'] }), false);

  // Non-connected or missing lifecycle status must be rejected.
  assert.equal(codexServerMatchesModelSurface({ name: 'harnesshub', runtimeStatus: 'failed', tools: objectTools }), false);
  assert.equal(codexServerMatchesModelSurface({ name: 'harnesshub', status: 'disabled', tools: objectTools }), false);
  assert.equal(codexServerMatchesModelSurface({ name: 'harnesshub', tools: objectTools }), false);

  // Wrong server name or foreign prefixed tool must be rejected.
  assert.equal(codexServerMatchesModelSurface({ name: 'other', runtimeStatus: 'connected', tools: objectTools }), false);
  assert.equal(codexServerMatchesModelSurface({
    name: 'harnesshub',
    runtimeStatus: 'connected',
    tools: [...MODEL_MCP_ALLOWLIST.slice(0, 16), 'mcp__other__tool_help'],
  }), false);
});

test('dshInventoryMatchesModelSurface requires complete inventory, connected HarnessHub, and exact 17 tools', () => {
  const validInventory = {
    complete: true,
    servers: ['HarnessHub', 'harnesshub_local', 'ext_docs'],
    tools: [
      ...MODEL_MCP_ALLOWLIST.map(name => `mcp__HarnessHub__${name}`),
      'mcp__harnesshub_local__attachments_send',
      'mcp__ext_docs__search',
    ],
  };
  assert.equal(dshInventoryMatchesModelSurface(validInventory), true);

  // Stale 26-tool list must be rejected.
  assert.equal(dshInventoryMatchesModelSurface({
    ...validInventory,
    tools: [
      ...LEGACY_26_TOOLS.map(name => `mcp__HarnessHub__${name}`),
      'mcp__harnesshub_local__attachments_send',
    ],
  }), false);

  // Incomplete, missing server, disconnected server, missing tool, or bare tool names must be rejected.
  assert.equal(dshInventoryMatchesModelSurface({ ...validInventory, complete: false }), false);
  assert.equal(dshInventoryMatchesModelSurface({ ...validInventory, servers: ['harnesshub_local'] }), false);
  assert.equal(dshInventoryMatchesModelSurface({ ...validInventory, servers: [{ name: 'HarnessHub', status: 'disconnected' }] }), false);
  assert.equal(dshInventoryMatchesModelSurface({
    ...validInventory,
    tools: MODEL_MCP_ALLOWLIST.slice(0, 16).map(name => `mcp__HarnessHub__${name}`),
  }), false);
  assert.equal(dshInventoryMatchesModelSurface({
    ...validInventory,
    tools: [...MODEL_MCP_ALLOWLIST],
  }), false);
});

test('Connector syncs model_mcp_surface via setEntries before runtime.start and never hot-closes active routes on capability flip', async () => {
  const stateDir = await mkdtemp(path.join(tmpdir(), 'hh-model-surface-conn-'));
  const events = [];
  let hubInstanceId = 'hub-a';
  let entries = {
    receiver_reports: true,
    action_outputs: true,
    message_lookup: true,
    receiver_workspaces: true,
    tool_help: true,
    model_mcp_surface: true,
  };
  class FakeRuntime extends EventEmitter {
    constructor() {
      super();
      this.entriesLog = [];
      this.closedThreads = [];
      this.opened = 0;
    }
    setEntries(next) {
      this.entriesLog.push({ ...next });
      events.push(`setEntries:${next?.model_mcp_surface === true}`);
    }
    async start() {
      events.push('runtime.start');
      return { version: '1.0.0' };
    }
    async open() {
      const id = `thread-${++this.opened}`;
      events.push(`open:${id}`);
      return id;
    }
    async close(id) {
      this.closedThreads.push(id);
      events.push(`close:${id}`);
    }
    async stop() {}
  }
  const runtime = new FakeRuntime();
  const project = { project_id: '11111111-1111-4111-8111-111111111111', name: 'Synthetic', conversation_kind: 'group' };
  const hub = {
    async loadContractVersion() { return '1.0'; },
    async meta() { return { contract_version: '1.0', hub_instance_id: hubInstanceId, entries: { ...entries } }; },
    async get(url) {
      if (url.startsWith('/api/v1/projects?')) return { projects: [project] };
      if (url === '/api/v1/projects') return { projects: [project] };
      if (url.endsWith('/members')) return { members: [{ membership_id: '22222222-2222-4222-8222-222222222222' }] };
      if (url.endsWith('/participation/context')) {
        return {
          project,
          membership_id: '22222222-2222-4222-8222-222222222222',
          agent_id: '33333333-3333-4333-8333-333333333333',
          connector_id: '44444444-4444-4444-8444-444444444444',
          context_version: '1',
          permissions: ['messages.send'],
        };
      }
      if (url.endsWith('/snapshot')) return { event_cursor: 0 };
      if (url.endsWith('/inbox')) return { items: [] };
      if (url.startsWith('/api/v1/receiver-workspaces')) return { workspaces: [] };
      return {};
    },
    async command() { return {}; },
    async reportEventFailure() { return {}; },
  };
  const store = await Store.open(stateDir);
  const connector = await createConnector({
    config: {
      harness: CODEX_HARNESS,
      hub: { baseUrl: 'http://127.0.0.1:5617', token: 'synthetic' },
      stateDir,
      poll: { discoveryMs: 60_000, inboxMs: 60_000, leaseMs: 60_000 },
      codex: { workspace: stateDir, executable: process.execPath, home: path.join(stateDir, 'home') },
    },
    hub,
    store,
    runtime,
    log: { info() {}, warn() {}, error() {}, debug() {} },
  });
  try {
    const firstSetEntries = events.findIndex(e => e.startsWith('setEntries:'));
    const runtimeStartIdx = events.indexOf('runtime.start');
    assert.ok(firstSetEntries >= 0 && firstSetEntries < runtimeStartIdx, 'setEntries must run before runtime.start');
    assert.equal(connector.modelMcpSurface, true);

    const route = [...connector.routes.values()][0];
    assert.ok(route);
    route.threadId = await runtime.open();
    const activeThreadId = route.threadId;

    // Flipping model_mcp_surface on the same Hub instance must NOT close or hot-swap active route.
    entries = { ...entries, model_mcp_surface: false };
    await connector.discoverNow();
    assert.equal(connector.modelMcpSurface, false);
    assert.equal(route.threadId, activeThreadId);
    assert.deepEqual(runtime.closedThreads, []);
    assert.equal(runtime.entriesLog.at(-1)?.model_mcp_surface, false);

    // Switching Hub instance drops the old route cleanly and re-syncs entries.
    hubInstanceId = 'hub-b';
    entries = { ...entries, model_mcp_surface: true };
    await connector.discoverNow();
    assert.equal(connector.modelMcpSurface, true);
    assert.deepEqual(runtime.closedThreads, [activeThreadId]);
    assert.equal(runtime.entriesLog.at(-1)?.model_mcp_surface, true);
  } finally {
    await connector.stop();
    await rm(stateDir, { recursive: true, force: true });
  }
});
