import assert from 'node:assert/strict';
import { existsSync } from 'node:fs';
import { mkdir, mkdtemp, rm, writeFile } from 'node:fs/promises';
import { PassThrough } from 'node:stream';
import { once } from 'node:events';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { startMcpServer } from '../attachments-bridge.mjs';
import { webCliPaths } from '../web-skill.mjs';

const id = n => '00000000-0000-4000-8000-' + String(n).padStart(12, '0');
const context = { projectId: id(1), membershipId: id(2), installationId: id(3), hubInstanceId: id(4),
  connectorId: id(5), kind: 'dsh-acp', generation: 1, branchId: id(6), agentId: id(7),
  memoryRoot: path.join(os.tmpdir(), 'hh-explicit-cli-memory'), receiverInstanceId: id(8), requestId: id(9),
  unifiedExtensions: true };
const explicit = ['web_artifact_publish', 'web_artifact_receive', 'web_draft_open', 'web_draft_close'];

async function openServer(extra, { workspaceKind = 'dir', blockedState = false } = {}) {
  const root = await mkdtemp(path.join(os.tmpdir(), 'hh-explicit-cli-tools-'));
  const state = path.join(root, 'state');
  const workspace = path.join(root, 'workspace');
  await mkdir(state);
  if (blockedState) await writeFile(path.join(state, 'cli-sessions'), 'not a directory');
  if (workspaceKind === 'file') await writeFile(workspace, 'not a directory');
  else await mkdir(workspace);
  const input = new PassThrough(), output = new PassThrough(), error = new PassThrough();
  let diagnostics = '';
  error.on('data', chunk => { diagnostics += chunk; });
  const env = { HARNESSHUB_PROJECT_ID: id(1), HARNESSHUB_MEMBERSHIP_ID: id(2),
    HARNESSHUB_STATE_DIR: state, HARNESSHUB_WORKSPACE: workspace,
    HARNESSHUB_LOCAL_CONTEXT: JSON.stringify({ ...context, memoryRoot: path.join(root, 'memory'), ...extra }) };
  const server = await startMcpServer({ env, input, output, error });
  let sequence = 0;
  const rpc = async (method, params = {}) => {
    const pending = once(output, 'data');
    input.write(JSON.stringify({ jsonrpc: '2.0', id: ++sequence, method, params }) + '\n');
    return JSON.parse((await pending)[0]).result;
  };
  const paths = webCliPaths({ stateDir: state, workspace, projectId: id(1), membershipId: id(2), branchId: id(6) });
  const close = async () => { server.close(); input.end(); output.end(); await rm(root, { recursive: true, force: true }); };
  return { rpc, paths, workspace, portal: () => diagnostics, close };
}

async function listed(extra, options) {
  const opened = await openServer(extra, options);
  try {
    await opened.rpc('initialize', { protocolVersion: '2025-06-18' });
    const tools = (await opened.rpc('tools/list')).tools;
    assert.equal(existsSync(path.join(opened.workspace, '.harness')), false);
    return { tools, sessionFile: opened.paths.sessionFile, sessionFileExists: existsSync(opened.paths.sessionFile),
      diagnostics: opened.portal() };
  } finally { await opened.close(); }
}

test('explicit-CLI mode removes the four tools only after its endpoint is live', async () => {
  const full = await listed({});
  assert.equal(full.sessionFileExists, false, 'old mode does not initialize an endpoint');
  for (const name of explicit) assert.ok(full.tools.some(tool => tool.name === name), name);
  const hidden = await listed({ explicitWebCli: true });
  assert.deepEqual(hidden.tools, full.tools.filter(tool => !explicit.includes(tool.name)));
  assert.equal(hidden.sessionFileExists, true);
  assert.ok(hidden.tools.some(tool => tool.name === 'memory_save'));
  assert.ok(hidden.tools.some(tool => tool.name === 'attachments_send'));
});

test('an old binding without the switch keeps all tool definitions and no endpoint', async () => {
  const full = await listed({});
  const old = await listed({ explicitWebCli: false });
  assert.deepEqual(old.tools, full.tools);
  assert.equal(old.sessionFileExists, false);
  assert.ok(old.tools.some(tool => tool.name === 'web_artifact_publish'));
});

test('an endpoint failure keeps all tool definitions and reports why', async () => {
  const full = await listed({});
  for (const options of [{ workspaceKind: 'file' }, { blockedState: true }]) {
    const failed = await listed({ explicitWebCli: true }, options);
    assert.deepEqual(failed.tools, full.tools);
    assert.equal(failed.sessionFileExists, false);
    assert.ok(failed.tools.some(tool => tool.name === 'web_artifact_publish'));
    assert.match(failed.diagnostics, /web-cli-unavailable/);
  }
});

test('a hidden migrated name is rejected by tools/call before any business bridge', async () => {
  const opened = await openServer({ explicitWebCli: true });
  try {
    await opened.rpc('initialize', { protocolVersion: '2025-06-18' });
    for (const name of explicit) {
      const result = await opened.rpc('tools/call', { name, arguments: {} });
      assert.equal(result.isError, true);
      assert.equal(JSON.parse(result.content[0].text).code, 'TOOL_NOT_AVAILABLE');
    }
  } finally { await opened.close(); }
});
