import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { mkdtemp, mkdir, rm } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import { cliEndpointAddress, startCliSession } from '../cli-session.mjs';
import { webCliPaths, webSkillDoneActions, writeWebSkillGrant } from '../web-skill.mjs';

const CLI = fileURLToPath(new URL('../../scripts/receiver-cli.mjs', import.meta.url));

test('endpoint names include the random session id on every platform', () => {
  const paths = { key: 'project_membership_branch', sessionDir: '/tmp/hh-sockets' };
  for (const platform of ['win32', 'linux']) {
    const first = cliEndpointAddress(paths, 'session-a', platform);
    const second = cliEndpointAddress(paths, 'session-b', platform);
    assert.notEqual(first, second);
    if (platform === 'win32') assert.match(first, /session-a/);
  }
});
const id = n => '00000000-0000-4000-8000-' + String(n).padStart(12, '0');
const actionId = 'e00000000000040008000000000000008';
const outputKey = `act:${actionId}:50`;
const previewId = '11111111-1111-4111-8111-111111111111';

async function fixture(t) {
  const root = await mkdtemp(path.join(os.tmpdir(), 'hh-cli-session-'));
  const workspace = path.join(root, 'work');
  const stateDir = path.join(root, 'state');
  await mkdir(workspace);
  await mkdir(stateDir);
  t.after(() => rm(root, { recursive: true, force: true }));
  const env = { HARNESSHUB_STATE_DIR: stateDir, HARNESSHUB_WORKSPACE: workspace,
    HARNESSHUB_PROJECT_ID: id(1), HARNESSHUB_MEMBERSHIP_ID: id(2),
    HARNESSHUB_LOCAL_CONTEXT: JSON.stringify({ projectId: id(1), membershipId: id(2), installationId: id(3),
      hubInstanceId: id(4), connectorId: id(5), kind: 'dsh-acp', generation: 1, branchId: id(6), requestId: id(7) }) };
  const calls = [];
  const server = await startCliSession({ env, createBridge: async () => ({}),
    callTool: async (bridge, name, args) => {
      calls.push({ name, args });
      if (name === 'web_draft_open') return { preview_id: previewId, action: 'open', sequence: 1, rendered: true };
      if (name === 'web_draft_close') return { preview_id: args.preview_id, action: 'close', sequence: 2 };
      if (name === 'web_artifact_publish') return { message_id: id(20), artifact_id: id(21), revision: 'a'.repeat(64),
        parent_revision: null, title: args.title, entry: args.entry, file_count: 1, total_bytes: 10,
        client_message_id: args.client_message_id, attachments: [] };
      throw new Error('unexpected tool');
    } });
  t.after(() => server.close());
  const paths = webCliPaths({ stateDir, projectId: id(1), membershipId: id(2), branchId: id(6) });
  return { root, workspace, env, calls, server, paths };
}

function runCli(args, cwd) {
  return new Promise(resolve => {
    const child = spawn(process.execPath, [CLI, ...args], { cwd, windowsHide: true });
    let stdout = '', stderr = '';
    child.stdout.on('data', chunk => { stdout += chunk; });
    child.stderr.on('data', chunk => { stderr += chunk; });
    child.on('close', code => resolve({ code, stdout, stderr }));
  });
}

test('publish and draft commands use one session and the same draft', async t => {
  const f = await fixture(t);
  await writeWebSkillGrant({ paths: f.paths, requestId: id(7), workspace: f.workspace,
    actions: ['web.publish', 'web.draft.open', 'web.draft.close'], actionId, sourceMessageId: id(30) });
  const publish = await runCli(['web', 'publish', '--session', f.server.sessionFile, '--dir', 'site',
    '--entry', 'index.html', '--title', 'Synthetic'], f.workspace);
  assert.equal(publish.code, 0);
  const published = JSON.parse(publish.stdout);
  assert.equal(published.ok, true);
  assert.equal(published.result.client_message_id, outputKey);
  assert.deepEqual([...await webSkillDoneActions(f.paths, id(30))], ['web.publish']);

  const open = await runCli(['web', 'draft', 'open', '--session', f.server.sessionFile, '--dir', 'site',
    '--entry', 'index.html', '--title', 'Synthetic'], f.workspace);
  assert.equal(open.code, 0);
  assert.equal(JSON.parse(open.stdout).result.preview_id, previewId);
  const close = await runCli(['web', 'draft', 'close', '--session', f.server.sessionFile,
    '--preview-id', previewId], f.workspace);
  assert.equal(close.code, 0);
  assert.equal(JSON.parse(close.stdout).result.preview_id, previewId);
  const retry = await runCli(['web', 'publish', '--session', f.server.sessionFile, '--dir', 'site',
    '--entry', 'index.html', '--title', 'Synthetic'], f.workspace);
  assert.equal(retry.code, 0);
  assert.equal(JSON.parse(retry.stdout).result.client_message_id, published.result.client_message_id,
    'the same source request keeps its idempotency key');
  assert.deepEqual(f.calls.filter(call => call.name === 'web_artifact_publish')
    .map(call => call.args.client_message_id), [published.result.client_message_id, published.result.client_message_id]);
  assert.deepEqual(f.calls.map(call => call.name), ['web_artifact_publish', 'web_draft_open', 'web_draft_close', 'web_artifact_publish']);
});

test('a narrowed or missing grant denies the command without calling the tool', async t => {
  const f = await fixture(t);
  await writeWebSkillGrant({ paths: f.paths, requestId: id(7), workspace: f.workspace,
    actions: ['web.receive'], actionId, sourceMessageId: id(30) });
  const denied = await runCli(['web', 'publish', '--session', f.server.sessionFile, '--dir', 'site',
    '--entry', 'index.html', '--title', 'Synthetic'], f.workspace);
  assert.equal(denied.code, 3);
  assert.equal(JSON.parse(denied.stdout).code, 'CLI_NOT_AUTHORIZED');
  assert.equal(f.calls.length, 0);

  const help = await runCli(['web', 'help'], f.workspace);
  assert.equal(help.code, 0);
  assert.match(help.stdout, /显式网页作品命令/);
});

test('a command outside the workspace root is refused', async t => {
  const f = await fixture(t);
  await writeWebSkillGrant({ paths: f.paths, requestId: id(7), workspace: f.workspace,
    actions: ['web.publish'], actionId, sourceMessageId: id(30) });
  const outside = await runCli(['web', 'publish', '--session', f.server.sessionFile, '--dir', 'site',
    '--entry', 'index.html', '--title', 'Synthetic'], f.root);
  assert.equal(outside.code, 3);
  assert.equal(JSON.parse(outside.stdout).code, 'CLI_WORKSPACE_MISMATCH');
});

test('publish ignores a caller key and keeps the reserved fenced output key', async t => {
  const f = await fixture(t);
  await writeWebSkillGrant({ paths: f.paths, requestId: id(7), workspace: f.workspace,
    actions: ['web.publish'], actionId, sourceMessageId: id(30) });
  const result = await runCli(['web', 'publish', '--session', f.server.sessionFile, '--dir', 'site',
    '--entry', 'index.html', '--title', 'Synthetic', '--client-message-id', 'cli:forged'], f.workspace);
  assert.equal(result.code, 0);
  assert.equal(JSON.parse(result.stdout).result.client_message_id, outputKey);
  assert.equal(f.calls[0].args.client_message_id, outputKey);
});

test('publish without a delivered action id is denied before any tool call', async t => {
  const f = await fixture(t);
  await writeWebSkillGrant({ paths: f.paths, requestId: id(7), workspace: f.workspace,
    actions: ['web.publish'], sourceMessageId: id(30) });
  const denied = await runCli(['web', 'publish', '--session', f.server.sessionFile, '--dir', 'site',
    '--entry', 'index.html', '--title', 'Synthetic'], f.workspace);
  assert.equal(denied.code, 3);
  assert.equal(JSON.parse(denied.stdout).code, 'CLI_OUTPUT_IDENTITY_MISSING');
  assert.equal(f.calls.length, 0);
});
