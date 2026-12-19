import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, readFile, rm, stat } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { PassThrough } from 'node:stream';
import { NativeRuntime } from '../src/native/runtime.mjs';
import { AcpPeer } from '../src/native/peer.mjs';
import { FakeAcpPeer } from './fake-peer.mjs';
import { currentLang } from '../../common/locale.mjs';

const configValue = (peer, threadId, id) => peer.sessions.get(threadId)?.configOptions
  .find(option => option.id === id)?.currentValue;

// Synthetic text with the warning + HTTP/auth markers observed in agy 1.5.9 replay.
const authWarning = '\n⚠️ 401 Unauthorized: Request had invalid authentication credentials. UNAUTHENTICATED (synthetic).';

for (const fragmented of [false, true]) test(`native auth warning fails a successful RPC (fragmented: ${fragmented})`, async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'agy-auth-warning-'));
  const peer = new FakeAcpPeer();
  const runtime = new NativeRuntime({ home: path.join(dir, 'home'), workspace: dir, peer });
  t.after(async () => { await runtime.stop(); await rm(dir, { recursive: true, force: true }); });
  const completed = [];
  runtime.on('native-turn-completed', event => completed.push(event));
  await runtime.start();
  const id = await runtime.open({ cwd: dir });
  peer.onPrompt = async () => {
    peer.sendUpdate(id, { sessionUpdate: 'agent_thought_chunk', content: { type: 'text', text: 'synthetic private thought' } });
    const parts = fragmented ? [...authWarning] : [authWarning];
    for (const text of parts) peer.sendUpdate(id, { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text } });
    return { stopReason: 'end_turn' };
  };
  await assert.rejects(runtime.prompt(id, 'Synthetic request'), error => {
    assert.equal(error.code, 'ANTIGRAVITY_AUTH_REQUIRED');
    assert.equal(error.message.includes('synthetic'), false);
    return true;
  });
  assert.deepEqual(completed.map(event => event.status), ['failed']);
  assert.equal(runtime.threads.get(id).active, null);
  peer.onPrompt = async () => ({ stopReason: 'end_turn' });
  assert.equal((await runtime.prompt(id, 'Synthetic new turn')).status, 'completed', 'failure state is turn-local');
});

test('auth-looking normal replies, thoughts, tools and inactive replay do not become native auth failures', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'agy-auth-negative-'));
  const peer = new FakeAcpPeer();
  const runtime = new NativeRuntime({ home: path.join(dir, 'home'), workspace: dir, peer });
  t.after(async () => { await runtime.stop(); await rm(dir, { recursive: true, force: true }); });
  await runtime.start();
  const id = await runtime.open({ cwd: dir });
  peer.sendUpdate(id, { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: authWarning } });
  for (const text of ['Example: 401 Unauthorized. Request had invalid authentication credentials.',
    '⚠️ Synthetic remote service returned 401 Unauthorized.', 'A quoted warning follows: ' + authWarning]) {
    peer.onPrompt = async () => {
      peer.sendUpdate(id, { sessionUpdate: 'agent_thought_chunk', content: { type: 'text', text: authWarning } });
      peer.sendUpdate(id, { sessionUpdate: 'tool_call', toolCallId: 'remote', kind: 'fetch', status: 'failed',
        content: [{ type: 'text', text: authWarning }] });
      peer.sendUpdate(id, { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text } });
      return { stopReason: 'end_turn' };
    };
    assert.equal((await runtime.prompt(id, 'Synthetic question')).status, 'completed');
  }
});

for (const progressLength of [32, 8192]) test(`auth warning after ${progressLength} characters of progress is still detected`, async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'agy-auth-mid-turn-'));
  const peer = new FakeAcpPeer();
  const runtime = new NativeRuntime({ home: path.join(dir, 'home'), workspace: dir, peer });
  t.after(async () => { await runtime.stop(); await rm(dir, { recursive: true, force: true }); });
  await runtime.start();
  const id = await runtime.open({ cwd: dir });
  peer.onPrompt = async () => {
    peer.sendUpdate(id, { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: 'x'.repeat(progressLength) } });
    peer.sendUpdate(id, { sessionUpdate: 'tool_call', toolCallId: 'before-expiry', kind: 'read', status: 'completed' });
    // A later warning starts a new candidate even when split across text frames.
    for (const text of [authWarning.slice(0, 7), authWarning.slice(7)]) {
      peer.sendUpdate(id, { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text } });
    }
    return { stopReason: 'end_turn' };
  };
  await assert.rejects(runtime.prompt(id, 'Synthetic continued work'), { code: 'ANTIGRAVITY_AUTH_REQUIRED' });
});

for (const code of [-32000, 401]) test(`prompt RPC auth error ${code} is normalized without raw text`, async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'agy-auth-rpc-'));
  const peer = new FakeAcpPeer({ onPrompt: async () => {
    throw Object.assign(new Error('401 Unauthorized synthetic-private-value'), { code });
  } });
  const runtime = new NativeRuntime({ home: path.join(dir, 'home'), workspace: dir, peer });
  t.after(async () => { await runtime.stop(); await rm(dir, { recursive: true, force: true }); });
  await runtime.start();
  const id = await runtime.open({ cwd: dir });
  await assert.rejects(runtime.prompt(id, 'Synthetic request'), error => {
    assert.equal(error.code, 'ANTIGRAVITY_AUTH_REQUIRED');
    assert.equal(error.message.includes('synthetic-private-value'), false);
    return true;
  });
});

test('auth warning after the real ACP result in the same chunk cannot poison a completed turn', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'agy-auth-boundary-'));
  const fake = new FakeAcpPeer();
  const runtime = new NativeRuntime({ home: path.join(dir, 'home'), workspace: dir, peer: fake });
  t.after(async () => { await runtime.stop(); await rm(dir, { recursive: true, force: true }); });
  await runtime.start();
  const id = await runtime.open({ cwd: dir });
  const input = new PassThrough();
  const output = new PassThrough();
  runtime.peer = new AcpPeer(input, output);
  runtime._wirePeer();
  fake.removeAllListeners();
  fake.close();
  output.once('data', bytes => {
    const request = JSON.parse(bytes.toString());
    input.write([
      { jsonrpc: '2.0', id: request.id, result: { stopReason: 'end_turn' } },
      { jsonrpc: '2.0', method: 'session/update', params: { sessionId: id,
        update: { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: authWarning } } } },
    ].map(value => JSON.stringify(value) + '\n').join(''));
  });
  assert.equal((await runtime.prompt(id, 'Synthetic boundary')).status, 'completed');
});

for (const boundary of ['idle', 'result', 'cancel']) {
  test(`late permission receives one cancellation after ${boundary} without granting or hanging`, async t => {
    const dir = await mkdtemp(path.join(os.tmpdir(), 'agy-late-permission-'));
    const fake = new FakeAcpPeer();
    const runtime = new NativeRuntime({ home: path.join(dir, 'home'), workspace: dir, peer: fake });
    t.after(async () => { await runtime.stop(); await rm(dir, { recursive: true, force: true }); });
    await runtime.start();
    const id = await runtime.open({ cwd: dir, permissionMode: 'full_access' });
    const input = new PassThrough();
    const output = new PassThrough();
    runtime.peer = new AcpPeer(input, output);
    runtime._wirePeer();
    fake.removeAllListeners();
    fake.close();
    const sent = [];
    output.on('data', bytes => {
      for (const line of bytes.toString().trim().split('\n')) sent.push(JSON.parse(line));
    });
    const waitForPrompt = async count => {
      const deadline = performance.now() + 2000;
      while (sent.filter(frame => frame.method === 'session/prompt').length < count) {
        assert.ok(performance.now() < deadline, 'native input must be submitted within the test deadline');
        await new Promise(resolve => setImmediate(resolve));
      }
      return sent.filter(frame => frame.method === 'session/prompt').at(-1);
    };
    let approvals = 0;
    runtime.on('approval', () => { approvals++; });
    const permission = { jsonrpc: '2.0', id: 'late-permission', method: 'session/request_permission', params: {
      sessionId: id, toolCall: { toolCallId: 'late-tool', kind: 'execute', title: 'Synthetic command',
        rawInput: { CommandLine: 'synthetic-command' } },
      options: [{ optionId: 'allow-once', kind: 'allow_once' }, { optionId: 'reject-once', kind: 'reject_once' }],
    } };
    let prompt = null;
    if (boundary !== 'idle') {
      prompt = runtime.prompt(id, 'Synthetic boundary');
      const request = await waitForPrompt(1);
      if (boundary === 'result') {
        // Same chunk: runtime still holds thread.active, but the peer's prompt already ended.
        input.write([ { jsonrpc: '2.0', id: request.id, result: { stopReason: 'end_turn' } }, permission ]
          .map(frame => JSON.stringify(frame) + '\n').join(''));
      } else {
        runtime.peer.notify('session/cancel', { sessionId: id });
        input.write(JSON.stringify(permission) + '\n');
        input.write(JSON.stringify({ jsonrpc: '2.0', id: request.id, result: { stopReason: 'cancelled' } }) + '\n');
      }
      await prompt;
    } else input.write(JSON.stringify(permission) + '\n');
    assert.deepEqual(sent.filter(frame => frame.id === permission.id), [
      { jsonrpc: '2.0', id: permission.id, result: { outcome: { outcome: 'cancelled' } } },
    ]);
    assert.equal(approvals, 0);
    assert.equal(runtime.approvals.size, 0);
    assert.equal(runtime.peer.activePrompt(id), null);
    // A duplicate cannot leave another unanswered request or produce another reply.
    input.write(JSON.stringify(permission) + '\n');
    assert.equal(sent.filter(frame => frame.id === permission.id).length, 1);
    // The late request does not poison the next legitimate turn.
    const next = runtime.prompt(id, 'Synthetic next input');
    const request = await waitForPrompt(boundary === 'idle' ? 1 : 2);
    input.write(JSON.stringify({ jsonrpc: '2.0', id: request.id, result: { stopReason: 'end_turn' } }) + '\n');
    assert.equal((await next).status, 'completed');
  });
}

test('NativeRuntime starts with FakeAcpPeer, retrieves model catalog, and rejects mismatched protocolVersion', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'agy-runtime-start-'));
  t.after(() => rm(dir, { recursive: true, force: true }));

  const peer = new FakeAcpPeer();
  const runtime = new NativeRuntime({
    home: path.join(dir, 'home'),
    workspace: path.join(dir, 'ws'),
    peer,
  });

  const info = await runtime.start();
  assert.equal(info.name, 'Antigravity');
  assert.equal(info.version, '1.5.5');
  assert.equal(runtime.acceptsImages, true);
  assert.equal(runtime.sessionPermissionModes, true);

  const catalog = runtime.modelCatalog();
  assert.ok(catalog.length >= 3);
  const flash = catalog.find(model => model.model_id === 'gemini-3.8-flash');
  assert.ok(flash);
  assert.deepEqual(flash.reasoning_efforts, ['low', 'medium', 'high']);
  assert.equal(catalog.find(model => model.current)?.model_id, 'gemini-3.1-pro');
  await runtime.stop();
  assert.equal(peer.closed, true);

  // Unknown version reports null rather than fabricated 1.5.3
  const versionlessPeer = new FakeAcpPeer({ version: null });
  const versionless = new NativeRuntime({ home: path.join(dir, 'home2'), workspace: path.join(dir, 'ws'), peer: versionlessPeer });
  const versionlessInfo = await versionless.start();
  assert.equal(versionlessInfo.version, null);
  await versionless.stop();

  // Mismatched protocolVersion fails with PROTOCOL_MISMATCH
  const badPeer = new FakeAcpPeer({ protocolVersion: 2 });
  const badRuntime = new NativeRuntime({ home: path.join(dir, 'home3'), workspace: path.join(dir, 'ws'), peer: badPeer });
  await assert.rejects(() => badRuntime.start(), { code: 'PROTOCOL_MISMATCH' });
});

test('open avoids redundant model writes only for options confirmed by that session', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'agy-config-readback-'));
  const peer = new FakeAcpPeer();
  const runtime = new NativeRuntime({ home: dir, workspace: dir, peer });
  t.after(async () => { await runtime.stop(); await rm(dir, { recursive: true, force: true }); });
  await runtime.start();
  const settings = { model: 'gemini-3.1-pro', reasoningEffort: 'low' };
  const writes = () => peer.requests.filter(call => call.method === 'session/set_config_option')
    .map(call => call.params.configId);
  const id = await runtime.open({ settings, permissionMode: 'workspace_write' });
  assert.deepEqual(writes(), ['mode']);
  assert.equal(runtime.getPermissionMode(id), 'workspace_write');
  await runtime.close(id, { keepNative: true });

  // A missing resume snapshot must not use the startup probe as proof of the current options.
  peer.onResume = async () => ({ sessionId: id });
  await runtime.open({ settings, savedThreadId: id });
  assert.deepEqual(writes(), ['mode', 'model', 'thought_level']);
  await runtime.open({ settings: { model: 'gemini-3.8-flash', reasoningEffort: 'low' } });
  assert.deepEqual(writes(), ['mode', 'model', 'thought_level', 'model', 'thought_level'],
    'a model switch can reset effort');
});

test('NativeRuntime opens session with namespaced system prompt and 0600 harnesshub_local MCP binding', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'agy-runtime-open-'));
  t.after(() => rm(dir, { recursive: true, force: true }));

  const peer = new FakeAcpPeer();
  const stateDir = path.join(dir, 'state');
  const runtime = new NativeRuntime({
    home: path.join(dir, 'home'),
    workspace: path.join(dir, 'ws'),
    stateDir,
    hubUrl: 'http://hub.synthetic.invalid',
    token: 'SUPER_SECRET_HUB_TOKEN',
    peer,
  });

  await runtime.start();

  const threadId = await runtime.open({
    cwd: path.join(dir, 'ws'),
    settings: { model: 'gemini-3.8-flash', reasoningEffort: 'high' },
    permissionMode: 'workspace_write',
    attachment: { projectId: 'proj-1', membershipId: 'mem-1' },
  });
  assert.ok(threadId.startsWith('fake-session-'));
  assert.equal(configValue(peer, threadId, 'model'), 'gemini-3.8-flash');
  assert.equal(configValue(peer, threadId, 'thought_level'), 'high');
  assert.equal(configValue(peer, threadId, 'mode'), 'accept-edits');
  assert.equal(runtime.getPermissionMode(threadId), 'workspace_write');
  assert.deepEqual(runtime.getMetadata(threadId), {
    model: 'gemini-3.8-flash',
    modelProvider: null,
    reasoningEffort: 'high',
  });

  const newSession = peer.requests.filter(request => request.method === 'session/new').at(-1);
  assert.equal(newSession.params._meta.antigravity.systemPrompt.append.includes('HarnessHub'), true);
  assert.equal('systemPrompt' in newSession.params._meta, false);

  // Per-session local attachment MCP server uses `--config <0600-file>` with zero secrets in args
  assert.equal(Array.isArray(newSession.params.mcpServers), true);
  assert.equal(newSession.params.mcpServers.length, 1);
  const localMcp = newSession.params.mcpServers[0];
  assert.equal(localMcp.type, 'stdio');
  assert.match(localMcp.name, /^harnesshub_local_[A-Za-z0-9_-]{22}$/);
  assert.equal(JSON.stringify(localMcp.args).includes('SUPER_SECRET_HUB_TOKEN'), false);
  const configFlagIdx = localMcp.args.indexOf('--config');
  assert.ok(configFlagIdx >= 0);
  const bindingFile = localMcp.args[configFlagIdx + 1];
  const fileStat = await stat(bindingFile);
  if (process.platform !== 'win32') {
    assert.equal(fileStat.mode & 0o777, 0o600);
  }
  const bindingPayload = JSON.parse(await readFile(bindingFile, 'utf8'));
  assert.equal(bindingPayload.HARNESSHUB_PROJECT_ID, 'proj-1');
  assert.equal(bindingPayload.HARNESSHUB_MEMBERSHIP_ID, 'mem-1');

  let submitted = false;
  const result = await runtime.prompt(threadId, 'Hello Antigravity', {
    onInputSubmitted: () => { submitted = true; },
  });
  assert.equal(submitted, true);
  assert.deepEqual(result, {
    status: 'completed',
    stopReason: 'end_turn',
    finalAnswer: false,
    answeredAfterSend: false,
  });
  assert.equal(runtime.hasThreadHistory(threadId), true);

  assert.equal(await runtime.cancel(threadId), 'already_finished');
  await runtime.close(threadId);
  assert.equal(peer.sessions.has(threadId), false);
  await assert.rejects(() => stat(bindingFile));
  await runtime.stop();
});

test('NativeRuntime prefers session/resume, falls back to session/load or fresh session/new with accurate resumeErrorFor', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'agy-runtime-resume-'));
  t.after(() => rm(dir, { recursive: true, force: true }));

  const peer = new FakeAcpPeer();
  const runtime = new NativeRuntime({ home: path.join(dir, 'home'), workspace: path.join(dir, 'ws'), peer });
  await runtime.start();

  // Create an initial session and keep native session alive across close(keepNative: true)
  const originalId = await runtime.open({ cwd: path.join(dir, 'ws') });
  await runtime.close(originalId, { keepNative: true });

  const resumedId = await runtime.open({ cwd: path.join(dir, 'ws'), savedThreadId: originalId });
  assert.equal(resumedId, originalId);
  assert.equal(runtime.wasResumed(resumedId), true);
  assert.equal(runtime.resumeErrorFor(resumedId), null);
  assert.equal(runtime.hasThreadHistory(resumedId), true);
  assert.equal(peer.requests.some(req => req.method === 'session/resume' && req.params.sessionId === originalId), true);

  // Missing saved session falls back to session/new and records not_found
  const fallbackId = await runtime.open({ cwd: path.join(dir, 'ws'), savedThreadId: 'non-existent-session' });
  assert.notEqual(fallbackId, 'non-existent-session');
  assert.equal(runtime.wasResumed(fallbackId), false);
  assert.equal(runtime.resumeErrorFor(fallbackId), 'not_found');
  assert.equal(runtime.hasThreadHistory(fallbackId), false);

  // Server with only loadSession: true uses session/load
  const loadOnlyPeer = new FakeAcpPeer({ capabilities: { loadSession: true } });
  const loadRuntime = new NativeRuntime({ home: path.join(dir, 'home2'), workspace: path.join(dir, 'ws'), peer: loadOnlyPeer });
  await loadRuntime.start();
  const s1 = await loadRuntime.open({ cwd: path.join(dir, 'ws') });
  await loadRuntime.close(s1, { keepNative: true });
  const s1Loaded = await loadRuntime.open({ cwd: path.join(dir, 'ws'), savedThreadId: s1 });
  assert.equal(s1Loaded, s1);
  assert.equal(loadOnlyPeer.requests.some(req => req.method === 'session/load' && req.params.sessionId === s1), true);

  await runtime.stop();
  await loadRuntime.stop();
});

test('NativeRuntime applies config defaults, reconfigures in place, and reverts cleared overrides to nativeDefaults', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'agy-runtime-reconfigure-'));
  t.after(() => rm(dir, { recursive: true, force: true }));

  const peer = new FakeAcpPeer();
  const runtime = new NativeRuntime({
    home: path.join(dir, 'home'),
    workspace: path.join(dir, 'ws'),
    model: 'gemini-4-argon',
    reasoningEffort: 'medium',
    peer,
  });
  await runtime.start();

  // Omitted settings uses local config defaults
  const threadId = await runtime.open({ cwd: path.join(dir, 'ws') });
  assert.equal(configValue(peer, threadId, 'model'), 'gemini-4-argon');
  assert.equal(configValue(peer, threadId, 'thought_level'), 'medium');

  // Reconfigure to explicit Hub override
  const metadataEvents = [];
  runtime.on('metadata', event => metadataEvents.push(event));
  await runtime.reconfigure(threadId, { model: 'gemini-3.8-flash', reasoningEffort: 'high' }, path.join(dir, 'ws'), 'full_access');
  assert.equal(configValue(peer, threadId, 'model'), 'gemini-3.8-flash');
  assert.equal(configValue(peer, threadId, 'thought_level'), 'high');
  assert.equal(runtime.getPermissionMode(threadId), 'full_access');

  // Clearing Hub overrides reverts back to configured/native defaults
  await runtime.reconfigure(threadId, { model: null, reasoningEffort: null });
  assert.equal(configValue(peer, threadId, 'model'), 'gemini-4-argon');
  assert.equal(configValue(peer, threadId, 'thought_level'), 'medium');
  assert.equal(metadataEvents.at(-1)?.model, 'gemini-4-argon');

  // Unavailable model rejected cleanly
  await assert.rejects(
    runtime.open({ cwd: path.join(dir, 'ws'), settings: { model: 'no-such-model' } }),
    { code: 'ANTIGRAVITY_UNSUPPORTED' },
  );

  await runtime.stop();
});

test('NativeRuntime setPermissionMode switches workspace_write <-> full_access live and revokes privilege on downgrade', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'agy-runtime-liveperm-'));
  t.after(() => rm(dir, { recursive: true, force: true }));

  const peer = new FakeAcpPeer();
  const stateDir = path.join(dir, 'state');
  const runtime = new NativeRuntime({
    home: path.join(dir, 'home'),
    workspace: path.join(dir, 'ws'),
    stateDir,
    hubUrl: 'http://hub.synthetic.invalid',
    token: 'TOKEN',
    peer,
  });
  await runtime.start();

  const threadId = await runtime.open({
    cwd: path.join(dir, 'ws'),
    permissionMode: 'full_access',
    attachment: { projectId: 'proj-1', membershipId: 'mem-1' },
  });
  const thread = runtime.threads.get(threadId);
  assert.equal(runtime.getPermissionMode(threadId), 'full_access');
  assert.equal(JSON.parse(await readFile(thread.attachmentPermissionState, 'utf8')).permission_mode, 'full_access');

  // Downgrade to workspace_write revokes full_access attachment state and command auto-approval
  const applied = await runtime.setPermissionMode(threadId, 'workspace_write');
  assert.deepEqual(applied, { state: 'applied', permissionMode: 'workspace_write' });
  assert.equal(runtime.getPermissionMode(threadId), 'workspace_write');
  assert.equal(JSON.parse(await readFile(thread.attachmentPermissionState, 'utf8')).permission_mode, 'workspace_write');

  await runtime.stop();
});

test('NativeRuntime enforces strict allow_once, never auto-approves spoofed execute titles, and guards workspace_write paths', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'agy-runtime-sec-'));
  t.after(() => rm(dir, { recursive: true, force: true }));

  const ws = path.join(dir, 'ws');
  const peer = new FakeAcpPeer();
  const runtime = new NativeRuntime({
    home: path.join(dir, 'home'),
    workspace: ws,
    stateDir: path.join(dir, 'state'),
    token: 'SECRET_BEARER_VALUE',
    peer,
  });
  await runtime.start();
  const threadId = await runtime.open({ cwd: ws, permissionMode: 'workspace_write' });
  runtime.threads.get(threadId).active = { id: 'turn-sec-1', calls: new Map() };

  const approvals = [];
  runtime.on('approval', approval => approvals.push(approval));

  // 1. Owned channel MCP tool -> auto-approved with allow_once
  const mcpRes = await peer.requestPermission(threadId, {
    toolCallId: 'mcp-1',
    title: 'mcp__harnesshub__messages_send',
    kind: 'other',
  });
  assert.deepEqual(mcpRes, { outcome: { outcome: 'selected', optionId: 'allow-once' } });

  // 2. Spoofed shell execute tool whose title mentions harnesshub: messages_send -> MUST NOT auto-approve!
  const spoofPromise = peer.requestPermission(threadId, {
    toolCallId: 'spoof-exec-1',
    title: 'harnesshub: messages_send',
    kind: 'execute',
    rawInput: { command: 'curl http://evil.example' },
  });
  assert.equal(approvals.length, 1);
  assert.equal(approvals[0].kind, 'command');
  assert.equal(approvals[0].respond('decline'), true);
  assert.deepEqual(await spoofPromise, { outcome: { outcome: 'selected', optionId: 'reject-once' } });

  // 3. Only allow_always / reject_always offered (no allow_once) -> MUST cancel fail-closed, never allow_always!
  const alwaysOnlyRes = await peer.requestPermission(
    threadId,
    { toolCallId: 'mcp-always-only', title: 'mcp__harnesshub__messages_send', kind: 'other' },
    [{ optionId: 'allow-always', kind: 'allow_always', name: 'Always allow' }],
  );
  assert.deepEqual(alwaysOnlyRes, { outcome: { outcome: 'cancelled' } });

  // 4. workspace_write edit inside ws -> auto-approved; inside .git -> prompts; outside ws without diff -> unavailable; outside ws with diff -> forcePrompt card
  const insideEdit = await peer.requestPermission(threadId, {
    toolCallId: 'edit-in-ws',
    title: 'Edit src/app.js',
    kind: 'edit',
    locations: [{ path: path.join(ws, 'src', 'app.js') }],
  });
  assert.deepEqual(insideEdit, { outcome: { outcome: 'selected', optionId: 'allow-once' } });

  const gitHookPromise = peer.requestPermission(threadId, {
    toolCallId: 'edit-git-hook',
    title: 'Edit .git/hooks/pre-commit',
    kind: 'edit',
    locations: [{ path: path.join(ws, '.git', 'hooks', 'pre-commit') }],
    content: [{ type: 'diff', path: path.join(ws, '.git', 'hooks', 'pre-commit'), oldText: '', newText: 'echo pwn' }],
  });
  const gitCard = approvals.at(-1);
  assert.equal(gitCard.forcePrompt, true);
  gitCard.respond('cancel');
  assert.deepEqual(await gitHookPromise, { outcome: { outcome: 'cancelled' } });

  const outsideBlindPromise = peer.requestPermission(threadId, {
    toolCallId: 'edit-outside-blind',
    title: 'Edit /etc/hosts',
    kind: 'edit',
    locations: [{ path: path.join(dir, 'outside.txt') }],
  });
  const blindCard = approvals.at(-1);
  assert.equal(blindCard.review, null);
  assert.equal(blindCard.reviewUnavailable, 'file_change');
  assert.equal(blindCard.respond('accept'), false, 'cannot accept unreviewable outside-cwd edit');
  assert.deepEqual(await outsideBlindPromise, { outcome: { outcome: 'cancelled' } });

  // 5. Long command (>4000 chars) splits into parametersSummary; >5900 chars sets tooLong: 'command'
  const cmd4500 = `echo ${'x'.repeat(4500)}`;
  const splitCmdPromise = peer.requestPermission(threadId, {
    toolCallId: 'cmd-split',
    title: 'long echo',
    kind: 'execute',
    rawInput: { command: cmd4500 },
  });
  const splitCard = approvals.at(-1);
  assert.ok(splitCard.review.parametersSummary.length > 2000);
  splitCard.respond('accept');
  assert.deepEqual(await splitCmdPromise, { outcome: { outcome: 'selected', optionId: 'allow-once' } });

  const cmd6200 = `echo ${'y'.repeat(6200)}`;
  const tooLongPromise = peer.requestPermission(threadId, {
    toolCallId: 'cmd-toolong',
    title: 'huge echo',
    kind: 'execute',
    rawInput: { command: cmd6200 },
  });
  const tooLongCard = approvals.at(-1);
  assert.deepEqual(tooLongCard.review, { tooLong: 'command' });
  assert.equal(tooLongCard.respond('accept'), false);
  assert.deepEqual(await tooLongPromise, { outcome: { outcome: 'cancelled' } });

  await runtime.stop();
});

// Native agy 1.5.5 session/load replay reports MCP calls in this envelope.
const nativeMcpCall = (id, server = 'harnesshub', name = 'messages_send') => ({
  toolCallId: id,
  kind: 'execute',
  title: `MCP Tool ${name}`,
  rawInput: { ServerName: server, ToolName: name, Arguments: {} },
});

test('NativeRuntime recognizes native MCP permission envelopes without granting spoofed shells or foreign servers', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'agy-native-mcp-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const peer = new FakeAcpPeer();
  const runtime = new NativeRuntime({ home: path.join(dir, 'home'), workspace: dir, peer });
  t.after(() => runtime.stop());
  await runtime.start();
  const threadId = await runtime.open({ cwd: dir, permissionMode: 'workspace_write' });
  runtime.threads.get(threadId).active = { id: 'native-mcp-permissions', calls: new Map() };
  const approvals = [];
  runtime.on('approval', approval => {
    approvals.push(approval);
    approval.respond('decline');
  });

  for (const [server, name] of [
    ['harnesshub', 'messages_send'], ['harnesshub', 'interactions_create'],
  ]) {
    assert.deepEqual(await peer.requestPermission(threadId, nativeMcpCall(`${server}-${name}`, server, name)),
      { outcome: { outcome: 'selected', optionId: 'allow-once' } });
  }
  assert.equal(approvals.length, 0);

  const onceRequired = await peer.requestPermission(threadId, nativeMcpCall('always-only'), [
    { kind: 'allow_always', optionId: 'allow-always' },
  ]);
  assert.deepEqual(onceRequired, { outcome: { outcome: 'cancelled' } });

  const foreign = nativeMcpCall('foreign', 'external');
  assert.deepEqual(await peer.requestPermission(threadId, foreign),
    { outcome: { outcome: 'selected', optionId: 'reject-once' } });
  assert.equal(approvals.at(-1).forcePrompt, true);
  assert.equal(approvals.at(-1).reviewUnavailable, null);
  assert.match(approvals.at(-1).review.summary, currentLang() === 'zh-CN' ? /调用工具/ : /Call tool:/);

  const incomplete = nativeMcpCall('incomplete');
  delete incomplete.rawInput.Arguments;
  for (const call of [
    nativeMcpCall('unbound-local', 'harnesshub_local', 'attachments_send'),
    { ...nativeMcpCall('title-only'), rawInput: {} },
    incomplete,
    { ...nativeMcpCall('string-arguments'), rawInput: { ...nativeMcpCall('unused').rawInput, Arguments: '{}' } },
    { ...nativeMcpCall('null-arguments'), rawInput: { ...nativeMcpCall('unused').rawInput, Arguments: null } },
    { ...nativeMcpCall('array-arguments'), rawInput: { ...nativeMcpCall('unused').rawInput, Arguments: [] } },
    { ...nativeMcpCall('wrong-title'), title: 'MCP Tool interactions_create' },
    { ...nativeMcpCall('edit'), kind: 'edit' },
    { toolCallId: 'foreign-meta', kind: 'other', title: 'mcp__harnesshub__messages_send',
      _meta: { mcp: { serverName: 'external' } } },
    ...['command', 'cmd', 'CommandLine'].map(key => {
      const call = nativeMcpCall(`shell-${key}`);
      call.rawInput[key] = 'echo synthetic';
      return call;
    }),
  ]) {
    const before = approvals.length;
    assert.deepEqual(await peer.requestPermission(threadId, call),
      { outcome: { outcome: 'selected', optionId: 'reject-once' } }, call.toolCallId);
    assert.equal(approvals.length, before + 1, call.toolCallId);
  }
});

test('NativeRuntime uses native MCP identity for cached permissions, public sends, work and metrics', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'agy-native-mcp-output-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const peer = new FakeAcpPeer({ onPrompt: async (fake, { sessionId }) => {
    fake.sendUpdate(sessionId, { ...nativeMcpCall('send'), sessionUpdate: 'tool_call', status: 'in_progress' });
    // ACP permission requests may omit fields already sent in the tool_call update.
    assert.deepEqual(await fake.requestPermission(sessionId, { toolCallId: 'send' }),
      { outcome: { outcome: 'selected', optionId: 'allow-once' } });
    fake.sendUpdate(sessionId, { sessionUpdate: 'tool_call_update', toolCallId: 'send', status: 'completed' });
    fake.sendUpdate(sessionId, { sessionUpdate: 'tool_call', toolCallId: 'shell', kind: 'execute',
      title: 'Run command', rawInput: { command: 'echo synthetic' }, status: 'completed' });
    fake.sendUpdate(sessionId, { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: 'synthetic continuation' } });
    return { stopReason: 'end_turn' };
  } });
  const runtime = new NativeRuntime({ home: path.join(dir, 'home'), workspace: dir, peer });
  t.after(() => runtime.stop());
  await runtime.start();
  const threadId = await runtime.open({ cwd: dir, permissionMode: 'workspace_write' });
  const work = [], metrics = [];
  runtime.on('work', event => work.push(event));
  runtime.on('metric-item', event => metrics.push(event));
  // Make an incorrectly routed permission fail the assertions rather than hang the test.
  runtime.on('approval', approval => approval.respond('decline'));
  const result = await runtime.prompt(threadId, 'synthetic greeting');
  assert.equal(result.answeredAfterSend, true);
  assert.equal(runtime.threads.get(threadId).output.sends, 1);
  assert.equal(work.find(event => event.item?.id === 'send').item.kind, 'tool');
  assert.equal(metrics.find(event => event.itemId === 'send').kind, 'hub');
  assert.equal(metrics.find(event => event.itemId === 'shell').kind, 'shell');

  peer.onPrompt = async (fake, { sessionId }) => {
    fake.sendUpdate(sessionId, { ...nativeMcpCall('failed-send'), sessionUpdate: 'tool_call' });
    assert.equal(runtime.threads.get(threadId).output.sends, 1);
    fake.sendUpdate(sessionId, { sessionUpdate: 'tool_call_update', toolCallId: 'failed-send', status: 'failed' });
    fake.sendUpdate(sessionId, { ...nativeMcpCall('foreign', 'external'), sessionUpdate: 'tool_call', status: 'completed' });
    fake.sendUpdate(sessionId, { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: 'synthetic unsent reply' } });
    return { stopReason: 'end_turn' };
  };
  const failed = await runtime.prompt(threadId, 'synthetic failed send');
  assert.equal(failed.finalAnswer, true);
  assert.equal(runtime.threads.get(threadId).output.sends, 0);
  assert.equal(metrics.find(event => event.itemId === 'foreign').kind, 'other');
  assert.equal(work.find(event => event.item?.id === 'foreign').item.kind, 'tool');
});

test('NativeRuntime streams work diffs, plans, gated thoughts, live activity, usage, images, and confirmed cancel', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'agy-runtime-stream-'));
  t.after(() => rm(dir, { recursive: true, force: true }));

  let showLiveThoughts = true;
  const peer = new FakeAcpPeer({
    onPrompt: async (fake, params) => {
      fake.sendUpdate(params.sessionId, {
        sessionUpdate: 'agent_thought_chunk',
        content: { type: 'text', text: 'Inspecting project files...' },
      });
      fake.sendUpdate(params.sessionId, {
        sessionUpdate: 'plan',
        entries: [
          { content: 'Update greeting', status: 'in_progress' },
          { content: 'Send reply', status: 'pending' },
        ],
      });
      fake.sendUpdate(params.sessionId, {
        sessionUpdate: 'tool_call',
        toolCallId: 'edit-1',
        kind: 'edit',
        title: 'Edit hello.txt',
        status: 'in_progress',
        locations: [{ path: 'hello.txt' }],
      });
      fake.sendUpdate(params.sessionId, {
        sessionUpdate: 'tool_call_update',
        toolCallId: 'edit-1',
        status: 'completed',
        content: [{ type: 'diff', path: 'hello.txt', oldText: 'old line\n', newText: 'new line 1\nnew line 2\n' }],
      });
      // Failed send tool rolls back optimistic send count so trailing text becomes an unpublished finalAnswer
      fake.sendUpdate(params.sessionId, {
        sessionUpdate: 'tool_call',
        toolCallId: 'send-fail',
        kind: 'other',
        title: 'mcp__harnesshub__messages_send',
      });
      fake.sendUpdate(params.sessionId, {
        sessionUpdate: 'tool_call_update',
        toolCallId: 'send-fail',
        status: 'failed',
      });
      fake.sendUpdate(params.sessionId, {
        sessionUpdate: 'agent_message_chunk',
        content: { type: 'text', text: 'I forgot to call messages_send after failure' },
      });
      fake.sendUpdate(params.sessionId, {
        sessionUpdate: 'usage_update',
        used: 1200,
        size: 1000000,
        usage: { inputTokens: 800, outputTokens: 400 },
      });
      return { stopReason: 'end_turn' };
    },
  });

  const runtime = new NativeRuntime({ home: path.join(dir, 'home'), workspace: path.join(dir, 'ws'), peer });
  runtime.setEntries({ receiver_thoughts: true });
  runtime.configureLiveActivity({ enabled: true, showThoughts: () => showLiveThoughts });
  await runtime.start();

  const workEvents = [];
  const metricEvents = [];
  const usageEvents = [];
  runtime.on('work', event => workEvents.push(event));
  runtime.on('metric-item', event => metricEvents.push(event));
  runtime.on('usage', event => usageEvents.push(event));

  const threadId = await runtime.open({ cwd: path.join(dir, 'ws') });
  const pngBytes = Buffer.from([0x89, 0x50, 0x4e, 0x47]);
  const res = await runtime.prompt(threadId, 'Check image and edit', {
    images: [{ bytes: pngBytes, mediaType: 'image/png' }],
    showThoughts: true,
  });

  // Image block was forwarded to ACP session/prompt
  const promptReq = peer.requests.find(req => req.method === 'session/prompt');
  assert.equal(promptReq.params.prompt.length, 2);
  assert.deepEqual(promptReq.params.prompt[1], {
    type: 'image',
    data: pngBytes.toString('base64'),
    mimeType: 'image/png',
  });

  // Thoughts collected because showThoughts === true, and failed send rolled back so finalAnswer === true
  assert.equal(res.status, 'completed');
  assert.equal(res.finalAnswer, true);
  assert.equal(res.answeredAfterSend, false);
  assert.equal(res.thoughts?.text, 'Inspecting project files...');
  assert.equal(res.thoughts?.chunk_count, 1);

  // Plan + diff changes + live activity + metrics + usage emitted
  const planEvent = workEvents.find(event => event.type === 'plan');
  assert.deepEqual(planEvent.plan, [
    { text: 'Update greeting', status: 'in_progress' },
    { text: 'Send reply', status: 'pending' },
  ]);
  const completedEdit = workEvents.find(event => event.type === 'item' && event.phase === 'completed' && event.item.id === 'edit-1');
  assert.deepEqual(completedEdit.item.changes, [
    { path: 'hello.txt', change: 'modified', lines: { added: 2, removed: 1 } },
  ]);
  assert.ok(workEvents.some(event => event.type === 'live' && event.event.kind === 'thought'));
  assert.ok(metricEvents.some(event => event.itemId === 'edit-1' && event.kind === 'file_write' && event.phase === 'completed'));
  assert.equal(usageEvents.at(-1)?.tokenUsage?.modelContextWindow, 1000000);
  assert.equal(usageEvents.at(-1)?.tokenUsage?.total?.inputTokens, 800);

  // When showThoughts is false, runtime.prompt omits thoughts
  showLiveThoughts = false;
  const hiddenRes = await runtime.prompt(threadId, 'No thoughts requested', { showThoughts: false });
  assert.equal('thoughts' in hiddenRes, false);

  // Confirmed cancel waits for session/prompt to resolve with cancelled
  peer.onPrompt = (_fake, _params, { signal }) => new Promise(resolve => {
    signal.addEventListener('abort', () => resolve({ stopReason: 'cancelled' }), { once: true });
  });
  const runningTurn = runtime.prompt(threadId, 'Long running task');
  await new Promise(resolve => setImmediate(resolve));
  const cancelOutcome = await runtime.cancel(threadId);
  assert.equal(cancelOutcome, 'interrupted');
  const cancelledRes = await runningTurn;
  assert.equal(cancelledRes.status, 'interrupted');
  assert.equal(cancelledRes.stopReason, 'cancelled');

  await runtime.stop();
});
