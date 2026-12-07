import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { access, chmod, mkdtemp, mkdir, readFile, readdir, rm, stat, symlink, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import { cliEndpointAddress, requestCliSession, startCliSession, validEndpointAddress } from '../cli-session.mjs';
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

async function fixtureInWorkspace(t, root, workspace, extraContext = {}) {
  const stateDir = path.join(root, 'state');
  await mkdir(workspace, { recursive: true });
  await mkdir(stateDir, { recursive: true });
  t.after(() => rm(root, { recursive: true, force: true }));
  const branchId = extraContext.branchId ?? id(6);
  const env = { HARNESSHUB_STATE_DIR: stateDir, HARNESSHUB_WORKSPACE: workspace,
    HARNESSHUB_PROJECT_ID: id(1), HARNESSHUB_MEMBERSHIP_ID: id(2),
    HARNESSHUB_LOCAL_CONTEXT: JSON.stringify({ projectId: id(1), membershipId: id(2), installationId: id(3),
      hubInstanceId: id(4), connectorId: id(5), kind: 'dsh-acp', generation: 1, branchId, requestId: id(7), ...extraContext }) };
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
  const paths = webCliPaths({ stateDir, workspace, projectId: id(1), membershipId: id(2), branchId });
  return { root, workspace, stateDir, env, calls, server, paths };
}

async function fixture(t) {
  const root = await mkdtemp(path.join(os.tmpdir(), 'hh-cli-session-'));
  return await fixtureInWorkspace(t, root, path.join(root, 'work'));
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

test('ordinary long workspace paths bind inside .harness/cli and clean up on close', async t => {
  if (process.platform === 'win32') return t.skip('POSIX sun_path length test');
  const root = await mkdtemp(path.join(os.tmpdir(), 'hh-cli-long-'));
  const workspace = path.join(root, 'nested-project-workspace', 'team-repo-directory-exceeding-standard-unix-socket-length-limit', 'site-root');
  const f = await fixtureInWorkspace(t, root, workspace);
  assert.ok(Buffer.byteLength(f.server.address, 'utf8') > 120);
  assert.equal((await stat(path.dirname(f.server.address))).mode & 0o777, 0o700);
  assert.equal((await stat(f.server.address)).mode & 0o777, 0o600);
  await writeWebSkillGrant({ paths: f.paths, requestId: id(7), workspace, actions: ['web.publish'], actionId, sourceMessageId: id(30) });
  const publish = await runCli(['web', 'publish', '--session', f.server.sessionFile, '--dir', 'site',
    '--entry', 'index.html', '--title', 'LongWorkspace'], workspace);
  assert.equal(publish.code, 0, publish.stdout + publish.stderr);
  assert.equal(JSON.parse(publish.stdout).result.client_message_id, outputKey);
  await f.server.close();
  await assert.rejects(access(f.server.sessionFile), { code: 'ENOENT' });
  await assert.rejects(access(f.server.address), { code: 'ENOENT' });
});

test('non-ASCII UTF-8 workspaces whose byte length exceeds sun_path bind and clean up', async t => {
  if (process.platform === 'win32') return t.skip('POSIX multi-byte UTF-8 sun_path length test');
  // Use a short base directory so UTF-16 char length stays below 103 while UTF-8 byte length exceeds 108.
  const root = await mkdtemp('/tmp/hh-');
  const workspace = path.join(root, '工作区中文项目'.repeat(3));
  const f = await fixtureInWorkspace(t, root, workspace);
  assert.ok(f.server.address.length <= 103, `expected char length <= 103, got ${f.server.address.length}`);
  assert.ok(Buffer.byteLength(f.server.address, 'utf8') > 108,
    `expected UTF-8 byte length > 108, got ${Buffer.byteLength(f.server.address, 'utf8')}`);
  await writeWebSkillGrant({ paths: f.paths, requestId: id(7), workspace, actions: ['web.publish'], actionId, sourceMessageId: id(30) });
  const publish = await runCli(['web', 'publish', '--session', f.server.sessionFile, '--dir', 'site',
    '--entry', 'index.html', '--title', 'Utf8Workspace'], workspace);
  assert.equal(publish.code, 0, publish.stdout + publish.stderr);
  assert.equal(JSON.parse(publish.stdout).result.client_message_id, outputKey);
  await f.server.close();
  await assert.rejects(access(f.server.sessionFile), { code: 'ENOENT' });
  await assert.rejects(access(f.server.address), { code: 'ENOENT' });
});

test('short POSIX socket paths remain functional and clean up directly', async t => {
  if (process.platform === 'win32') return t.skip('POSIX short path test');
  const root = await mkdtemp('/tmp/hhs-');
  const f = await fixtureInWorkspace(t, root, path.join(root, 'w'));
  assert.ok(Buffer.byteLength(f.server.address, 'utf8') <= 103,
    `expected short socket <= 103 bytes, got ${Buffer.byteLength(f.server.address, 'utf8')}`);
  await writeWebSkillGrant({ paths: f.paths, requestId: id(7), workspace: f.workspace, actions: ['web.publish'], actionId, sourceMessageId: id(30) });
  const publish = await runCli(['web', 'publish', '--session', f.server.sessionFile, '--dir', 'site',
    '--entry', 'index.html', '--title', 'ShortWorkspace'], f.workspace);
  assert.equal(publish.code, 0, publish.stdout + publish.stderr);
  await f.server.close();
  await assert.rejects(access(f.server.sessionFile), { code: 'ENOENT' });
  await assert.rejects(access(f.server.address), { code: 'ENOENT' });
});

test('two concurrent sessions keep independent sockets and clean up without breaking siblings', async t => {
  const root = await mkdtemp(path.join(os.tmpdir(), 'hh-cli-two-'));
  const workspace = path.join(root, 'shared-long-workspace-folder-for-concurrent-sessions-exceeding-limit');
  const stateDir = path.join(root, 'state');
  await mkdir(workspace, { recursive: true });
  await mkdir(stateDir, { recursive: true });
  t.after(() => rm(root, { recursive: true, force: true }));
  const makeEnv = branchId => ({ HARNESSHUB_STATE_DIR: stateDir, HARNESSHUB_WORKSPACE: workspace,
    HARNESSHUB_PROJECT_ID: id(1), HARNESSHUB_MEMBERSHIP_ID: id(2),
    HARNESSHUB_LOCAL_CONTEXT: JSON.stringify({ projectId: id(1), membershipId: id(2), installationId: id(3),
      hubInstanceId: id(4), connectorId: id(5), kind: 'dsh-acp', generation: 1, branchId, requestId: id(7) }) });
  const calls = [];
  const callTool = async (_bridge, name, args) => {
    calls.push({ name, args });
    return { message_id: id(20), artifact_id: id(21), revision: 'b'.repeat(64), parent_revision: null,
      title: args.title, entry: args.entry, file_count: 1, total_bytes: 10, client_message_id: args.client_message_id, attachments: [] };
  };
  const [first, second] = await Promise.all([
    startCliSession({ env: makeEnv(id(6)), createBridge: async () => ({}), callTool }),
    startCliSession({ env: makeEnv(id(16)), createBridge: async () => ({}), callTool }),
  ]);
  t.after(async () => { await first.close(); await second.close(); });
  assert.notEqual(first.sessionFile, second.sessionFile);
  assert.notEqual(first.address, second.address);
  await writeWebSkillGrant({ paths: webCliPaths({ stateDir, workspace, projectId: id(1), membershipId: id(2), branchId: id(6) }),
    requestId: id(7), workspace, actions: ['web.publish'], actionId, sourceMessageId: id(30) });
  await writeWebSkillGrant({ paths: webCliPaths({ stateDir, workspace, projectId: id(1), membershipId: id(2), branchId: id(16) }),
    requestId: id(7), workspace, actions: ['web.publish'], actionId, sourceMessageId: id(31) });

  const firstRes = await runCli(['web', 'publish', '--session', first.sessionFile, '--dir', 'site', '--entry', 'index.html', '--title', 'First'], workspace);
  const secondRes = await runCli(['web', 'publish', '--session', second.sessionFile, '--dir', 'site', '--entry', 'index.html', '--title', 'Second'], workspace);
  assert.equal(firstRes.code, 0, firstRes.stdout + firstRes.stderr);
  assert.equal(secondRes.code, 0, secondRes.stdout + secondRes.stderr);

  await first.close();
  if (process.platform !== 'win32') await assert.rejects(access(first.address), { code: 'ENOENT' });
  await assert.rejects(access(first.sessionFile), { code: 'ENOENT' });
  const secondStillAlive = await runCli(['web', 'publish', '--session', second.sessionFile, '--dir', 'site', '--entry', 'index.html', '--title', 'SecondStill'], workspace);
  assert.equal(secondStillAlive.code, 0, secondStillAlive.stdout + secondStillAlive.stderr);

  // Replacement session on the same logical key keeps its descriptor intact when the superseded session closes.
  const replacement = await startCliSession({ env: makeEnv(id(16)), createBridge: async () => ({}), callTool });
  t.after(() => replacement.close());
  assert.equal(replacement.sessionFile, second.sessionFile);
  assert.notEqual(replacement.address, second.address);
  await second.close();
  if (process.platform !== 'win32') await assert.rejects(access(second.address), { code: 'ENOENT' });
  const replacementRes = await runCli(['web', 'publish', '--session', replacement.sessionFile, '--dir', 'site', '--entry', 'index.html', '--title', 'Replacement'], workspace);
  assert.equal(replacementRes.code, 0, replacementRes.stdout + replacementRes.stderr);
  await replacement.close();
  await assert.rejects(access(replacement.sessionFile), { code: 'ENOENT' });
  if (process.platform !== 'win32') await assert.rejects(access(replacement.address), { code: 'ENOENT' });
});

test('endpoint validation preserves Win32 named pipes and rejects escaped or symlinked sockets', async t => {
  const winPipe = cliEndpointAddress({ key: 'p_m_b', sessionDir: 'C:\\Users\\test\\work\\.harness\\cli' }, 'sess1234', 'win32');
  assert.equal(validEndpointAddress(winPipe, 'C:\\Users\\test\\work', 'pipe', 'win32'), true);
  assert.equal(validEndpointAddress('C:\\Users\\test\\work\\not-a-pipe', 'C:\\Users\\test\\work', 'pipe', 'win32'), false);
  assert.equal(validEndpointAddress(winPipe, '/tmp/work', 'pipe', 'linux'), false);
  assert.equal(validEndpointAddress('/tmp/other/a.sock', '/tmp/work', 'unix', 'linux'), false);
  assert.equal(validEndpointAddress('/tmp/work/other/a.sock', '/tmp/work', 'unix', 'linux'), false);
  assert.equal(validEndpointAddress('/tmp/work/.harness/cli/a.sock', '/tmp/work', 'unix', 'linux'), true);

  if (process.platform === 'win32') return;
  const root = await mkdtemp(path.join(os.tmpdir(), 'hh-cli-sec-'));
  const workspace = path.join(root, 'work');
  const outside = path.join(root, 'outside');
  await mkdir(path.join(workspace, '.harness'), { recursive: true });
  await mkdir(outside, { recursive: true });
  t.after(() => rm(root, { recursive: true, force: true }));
  const craftedFile = path.join(workspace, '.harness', 'crafted.json');
  await writeFile(craftedFile, JSON.stringify({
    version: 1, session_id: 's1', token: 't1', transport: 'unix',
    address: path.join(outside, 'escape.sock'), workspace, expires_at: Date.now() + 60_000,
  }));
  const escaped = await requestCliSession({ sessionFile: craftedFile, action: 'help', cwd: workspace });
  assert.equal(escaped.ok, false);
  assert.equal(escaped.code, 'CLI_SESSION_INVALID');

  // A symlinked .harness/cli directory must not be traversed by long-path dirfd open.
  const longWork = path.join(root, 'a'.repeat(90));
  await mkdir(path.join(longWork, '.harness'), { recursive: true });
  try {
    await symlink(outside, path.join(longWork, '.harness', 'cli'));
  } catch (error) {
    if (error.code === 'EPERM' || error.code === 'EACCES') return t.skip('symlinks unavailable');
    throw error;
  }
  const craftedSymlinkFile = path.join(longWork, '.harness', 'cli', 's.json');
  await writeFile(craftedSymlinkFile, JSON.stringify({
    version: 1, session_id: 's2', token: 't2', transport: 'unix',
    address: path.join(longWork, '.harness', 'cli', '123456789012345678901234.sock'), workspace: longWork, expires_at: Date.now() + 60_000,
  }));
  const symRes = await requestCliSession({ sessionFile: craftedSymlinkFile, action: 'help', cwd: longWork });
  assert.equal(symRes.ok, false);
  assert.equal(symRes.code, 'CLI_CONNECT_FAILED');
});

test('unsafe existing CLI directories are rejected without changing permissions on short or long paths', async t => {
  if (process.platform === 'win32') return t.skip('POSIX directory mode check');
  const root = await mkdtemp(path.join(os.tmpdir(), 'hh-cli-unsafe-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  const envFor = (workspace, stateDir) => ({
    HARNESSHUB_STATE_DIR: stateDir, HARNESSHUB_WORKSPACE: workspace,
    HARNESSHUB_PROJECT_ID: id(1), HARNESSHUB_MEMBERSHIP_ID: id(2),
    HARNESSHUB_LOCAL_CONTEXT: JSON.stringify({ projectId: id(1), membershipId: id(2), installationId: id(3),
      hubInstanceId: id(4), connectorId: id(5), kind: 'dsh-acp', generation: 1, branchId: id(6), requestId: id(7) }),
  });

  // 1. Unsafe existing state/cli-sessions directory stays untouched and rejects startCliSession.
  const work1 = path.join(root, 'work1');
  const state1 = path.join(root, 'state1');
  const unsafeStateCli = path.join(state1, 'cli-sessions');
  await mkdir(work1, { recursive: true });
  await mkdir(unsafeStateCli, { recursive: true });
  await chmod(unsafeStateCli, 0o755);
  await assert.rejects(
    startCliSession({ env: envFor(work1, state1), createBridge: async () => ({}), callTool: async () => ({}) }),
    { code: 'CLI_UNSAFE_DIR' });
  assert.equal((await stat(unsafeStateCli)).mode & 0o777, 0o755);

  // 2. Unsafe existing workspace/.harness/cli directory stays untouched on both short and long paths.
  for (const label of ['s', 'l'.repeat(95)]) {
    const work = path.join(root, label);
    const state = path.join(root, `state-${label.slice(0, 6)}`);
    const unsafeCliDir = path.join(work, '.harness', 'cli');
    await mkdir(unsafeCliDir, { recursive: true });
    await mkdir(state, { recursive: true });
    await chmod(unsafeCliDir, 0o755);
    await assert.rejects(
      startCliSession({ env: envFor(work, state), createBridge: async () => ({}), callTool: async () => ({}) }),
      { code: 'CLI_UNSAFE_DIR' });
    assert.equal((await stat(unsafeCliDir)).mode & 0o777, 0o755);
  }

  // 3. Client refuses to connect if an active .harness/cli directory becomes unsafe (0755) on short or long paths.
  for (const sub of ['c', 'long-workspace-folder-'.repeat(4)]) {
    const subRoot = path.join(root, `client-${sub.slice(0, 8)}`);
    const f = await fixtureInWorkspace(t, subRoot, path.join(subRoot, sub));
    await chmod(path.dirname(f.server.address), 0o755);
    const refused = await requestCliSession({ sessionFile: f.server.sessionFile, action: 'help', cwd: f.workspace });
    assert.equal(refused.ok, false);
    assert.equal(refused.code, 'CLI_CONNECT_FAILED');
    assert.equal((await stat(path.dirname(f.server.address))).mode & 0o777, 0o755);
    await chmod(path.dirname(f.server.address), 0o700);
    await f.server.close();
  }
});

test('long-path timeout cleans up connecting/active state and leaves no leaked dirfds or altered cwd', async t => {
  if (process.platform !== 'linux') return t.skip('Linux /proc/self/fd check');
  const root = await mkdtemp(path.join(os.tmpdir(), 'hh-cli-fd-'));
  const workspace = path.join(root, 'nested-fd-check-'.repeat(7), 'site');
  const stateDir = path.join(root, 'state');
  await mkdir(workspace, { recursive: true });
  await mkdir(stateDir, { recursive: true });
  t.after(() => rm(root, { recursive: true, force: true }));
  const beforeCwd = process.cwd();
  const fdsBefore = (await readdir('/proc/self/fd')).length;

  const env = { HARNESSHUB_STATE_DIR: stateDir, HARNESSHUB_WORKSPACE: workspace,
    HARNESSHUB_PROJECT_ID: id(1), HARNESSHUB_MEMBERSHIP_ID: id(2),
    HARNESSHUB_LOCAL_CONTEXT: JSON.stringify({ projectId: id(1), membershipId: id(2), installationId: id(3),
      hubInstanceId: id(4), connectorId: id(5), kind: 'dsh-acp', generation: 1, branchId: id(6), requestId: id(7) }) };
  let hold;
  const server = await startCliSession({ env, createBridge: async () => ({}),
    callTool: async () => await new Promise(resolve => { hold = resolve; }) });
  t.after(() => { hold?.({}); return server.close(); });
  const paths = webCliPaths({ stateDir, workspace, projectId: id(1), membershipId: id(2), branchId: id(6) });
  await writeWebSkillGrant({ paths, requestId: id(7), workspace, actions: ['web.publish'], actionId, sourceMessageId: id(30) });

  const timedOut = await requestCliSession({
    sessionFile: server.sessionFile, action: 'publish',
    args: { root: 'site', entry: 'index.html', title: 'Timeout' }, cwd: workspace, timeoutMs: 30,
  });
  assert.equal(timedOut.ok, false);
  assert.equal(timedOut.code, 'CLI_TIMEOUT');
  hold?.({});
  await server.close();
  assert.equal(process.cwd(), beforeCwd);
  // Allow closed libuv handles a tick to finalize before counting /proc/self/fd entries.
  await new Promise(resolve => setTimeout(resolve, 20));
  const fdsAfter = (await readdir('/proc/self/fd')).length;
  assert.ok(fdsAfter <= fdsBefore, `expected no leaked fds (before=${fdsBefore}, after=${fdsAfter})`);
});
