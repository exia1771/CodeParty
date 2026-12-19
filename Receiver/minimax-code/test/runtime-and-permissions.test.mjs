import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdir, mkdtemp, readFile, rm, symlink, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { RouteInsights } from '../../codex-app-server/src/insights.mjs';
import { readLocalContext } from '../../common/local-collaboration-tools.mjs';
import { normalizeNativeModels } from '../../common/native-harness.mjs';
import { MINIMAX_HARNESS } from '../src/harness.mjs';
import { listMinimaxModels } from '../src/native/catalog.mjs';
import { isChannelToolCall, isSafeWorkspaceEdit, NativeRuntime } from '../src/native/runtime.mjs';
import { defaultMcodeCapabilities, defaultMcodeConfigOptions, FakeMinimaxPeer } from './fake-peer.mjs';

const PERM_OPTIONS = [
  { kind: 'allow_once', optionId: 'opt-allow-once', name: 'Allow once' },
  { kind: 'allow_always', optionId: 'opt-allow-always', name: 'Allow always' },
  { kind: 'reject_once', optionId: 'opt-reject-once', name: 'Reject once' },
];

test('runtime validates initialize protocolVersion and HTTP MCP support', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'mcode-init-'));
  t.after(() => rm(dir, { recursive: true, force: true }));

  const badVer = new FakeMinimaxPeer({ protocolVersion: 99 });
  await assert.rejects(
    new NativeRuntime({ home: path.join(dir, 'h1'), workspace: dir, peer: badVer }).start(),
    err => err.code === 'PROTOCOL_MISMATCH',
  );

  const noHttp = new FakeMinimaxPeer({ capabilities: { ...defaultMcodeCapabilities(), mcpCapabilities: { sse: true } } });
  await assert.rejects(
    new NativeRuntime({ home: path.join(dir, 'h2'), workspace: dir, peer: noHttp }).start(),
    err => err.code === 'MCP_HTTP_UNSUPPORTED',
  );
});

test('missing authorization closes an initializing peer without sending session/new', async t => {
  const home = await mkdtemp(path.join(os.tmpdir(), 'mcode-auth-race-'));
  t.after(() => rm(home, { recursive: true, force: true }));
  const peer = new FakeMinimaxPeer();
  const handshake = Promise.withResolvers();
  const request = peer.request.bind(peer);
  peer.request = async (method, params) => {
    const reply = await request(method, params);
    if (method === 'initialize') await handshake.promise;
    return reply;
  };
  const runtime = new NativeRuntime({ home, peer, verifyAuth: true, apiKeyEnv: null, probeProviders: null });
  t.after(() => runtime.stop());
  try {
    await assert.rejects(runtime.start(), { code: 'MINIMAX_AUTH_REQUIRED' });
    assert.equal(peer.closed, true);
    assert.deepEqual(peer.requests.map(r => r.method), ['initialize']);
  } finally { handshake.resolve(); }
});

test('runtime classifies session/new authentication as MiniMax auth and pins native permissionMode to default', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'mcode-pin-'));
  t.after(() => rm(dir, { recursive: true, force: true }));

  const unauthPeer = new FakeMinimaxPeer({
    onNew: async () => { throw Object.assign(new Error('Auth needed'), { rpcCode: -32000 }); },
  });
  await assert.rejects(
    new NativeRuntime({ home: path.join(dir, 'h1'), workspace: dir, peer: unauthPeer }).start(),
    err => err.code === 'MINIMAX_AUTH_REQUIRED',
  );

  // Even if mcode starts in bypassPermissions or auto, Receiver MUST pin process mode back to default.
  const bypassPeer = new FakeMinimaxPeer({ initialMode: 'bypassPermissions' });
  const runtime = new NativeRuntime({ home: path.join(dir, 'h2'), workspace: dir, peer: bypassPeer });
  t.after(() => runtime.stop());
  await runtime.start();
  assert.equal(bypassPeer.processMode, 'default');
  assert.equal(runtime.sessionPermissionModes, true);
  assert.equal(bypassPeer.requests.some(r => r.method === 'session/set_mode'), false);
  assert.ok(bypassPeer.requests.some(r => r.method === 'session/close'));
});

test('open wires HTTP Hub MCP headers array + local stdio binding file cleanly, and supports resume/fallback/branch isolation', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'mcode-mcp-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const peer = new FakeMinimaxPeer();
  const workers = [];
  const stateDir = path.join(dir, 'state');
  const runtime = new NativeRuntime({
    home: path.join(dir, 'home'),
    workspace: dir,
    stateDir,
    hubUrl: 'https://127.0.0.1:7443',
    token: 'hub-secret-token',
    peer,
    peerFactory() {
      const worker = new FakeMinimaxPeer({ sessions: peer.sessions });
      workers.push(worker);
      return worker;
    },
  });
  t.after(() => runtime.stop());
  await runtime.start();

  const contextA = {
    projectId: '11111111-1111-4111-8111-111111111111',
    membershipId: '22222222-2222-4222-8222-222222222222',
    installationId: '33333333-3333-4333-8333-333333333333',
    hubInstanceId: '44444444-4444-4444-8444-444444444444',
    connectorId: '55555555-5555-4555-8555-555555555555',
    kind: 'minimax-code',
    agentId: '88888888-8888-4888-8888-888888888888',
    memoryRoot: path.join(dir, 'memory'),
    receiverInstanceId: '99999999-9999-4999-8999-999999999999',
    requestId: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
    generation: 1,
    branchId: '66666666-6666-4666-8666-666666666666',
  };
  const contextB = { ...contextA, branchId: '77777777-7777-4777-8777-777777777777', generation: 2 };
  const routeFor = localContext => ({
    projectId: localContext.projectId, membershipId: localContext.membershipId,
    agentId: localContext.agentId, connectorId: localContext.connectorId,
    branchId: localContext.branchId, generation: localContext.generation, localContext,
  });
  const attachmentA = routeFor(contextA);
  const attachmentB = routeFor(contextB);
  const s1 = await runtime.open({ cwd: path.join(dir, 'ws-a'), attachment: attachmentA, route: attachmentA });
  const openReqA = peer.requests.findLast(r => r.method === 'session/new');
  const httpServer = openReqA.params.mcpServers.find(s => s.type === 'http');
  const stdioServerA = openReqA.params.mcpServers.find(s => !s.type);

  assert.equal(httpServer.name, 'harnesshub');
  assert.equal(httpServer.url, 'https://127.0.0.1:7443/mcp');
  assert.deepEqual(httpServer.headers, [{ name: 'Authorization', value: 'Bearer hub-secret-token' }]);

  assert.equal(stdioServerA.name, 'harnesshub_local');
  assert.equal(stdioServerA.command, process.execPath);
  assert.deepEqual(stdioServerA.env, []);
  const cfgIdxA = stdioServerA.args.indexOf('--config');
  assert.ok(cfgIdxA !== -1);
  const bindingContentA = JSON.parse(await readFile(stdioServerA.args[cfgIdxA + 1], 'utf8'));
  assert.equal(bindingContentA.HARNESSHUB_LOCAL_TOKEN, 'hub-secret-token');
  assert.deepEqual(readLocalContext(bindingContentA, attachmentA.projectId, attachmentA.membershipId), contextA);

  // Concurrent Branch B gets its own native session, cwd, and isolated attachment binding file.
  const sBranchB = await runtime.open({ cwd: path.join(dir, 'ws-b'), attachment: attachmentB, route: attachmentB });
  assert.notEqual(sBranchB, s1);
  const openReqB = workers[0].requests.findLast(r => r.method === 'session/new');
  const stdioServerB = openReqB.params.mcpServers.find(s => !s.type);
  const bindingFileB = stdioServerB.args[stdioServerB.args.indexOf('--config') + 1];
  assert.notEqual(bindingFileB, stdioServerA.args[cfgIdxA + 1]);
  const bindingContentB = JSON.parse(await readFile(bindingFileB, 'utf8'));
  assert.deepEqual(readLocalContext(bindingContentB, attachmentB.projectId, attachmentB.membershipId), contextB);

  // Resume works and missing savedThreadId falls back cleanly.
  const sResumed = await runtime.open({ savedThreadId: s1, cwd: path.join(dir, 'ws-a'), attachment: attachmentA, route: attachmentA });
  assert.equal(sResumed, s1);
  assert.equal(runtime.wasResumed(sResumed), true);
  assert.equal(peer.closed, true);

  const sFallback = await runtime.open({ savedThreadId: 'missing-session-id', cwd: dir });
  assert.notEqual(sFallback, 'missing-session-id');
  assert.equal(runtime.wasResumed(sFallback), false);
  assert.ok(runtime.resumeErrorFor(sFallback));

  await runtime.close(s1);
  assert.equal(workers[1].closed, true);
  assert.equal(workers[0].closed, false);
  assert.equal(peer.sessions.has(s1), false);
  assert.equal(peer.sessions.has(sBranchB), true);
});

test('MiniMax isolates native permissions by session and revokes stale approvals and attachment access', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'mcode-modes-'));
  const first = new FakeMinimaxPeer({ initialMode: 'auto' });
  const second = new FakeMinimaxPeer({ initialMode: 'bypassPermissions' });
  const runtime = new NativeRuntime({
    home: path.join(dir, 'home'), workspace: dir, stateDir: path.join(dir, 'state'),
    hubUrl: 'https://127.0.0.1:7443', token: 'fixture',
    peer: first, peerFactory: () => second,
  });
  t.after(async () => { await runtime.stop(); await rm(dir, { recursive: true, force: true }); });
  await runtime.start();
  const a = await runtime.open({ permissionMode: 'full_access', attachment: {
    projectId: '11111111-1111-4111-8111-111111111111', membershipId: '22222222-2222-4222-8222-222222222222',
  } });
  const b = await runtime.open({ permissionMode: 'workspace_write' });
  assert.equal(first.processMode, 'bypassPermissions');
  assert.equal(second.processMode, 'default');
  const local = first.sessions.get(a).mcpServers.find(item => !item.type);
  const binding = JSON.parse(await readFile(local.args[local.args.indexOf('--config') + 1], 'utf8'));
  const attachmentMode = async () => JSON.parse(await readFile(binding.HARNESSHUB_PERMISSION_STATE_PATH, 'utf8')).permission_mode;
  assert.equal(await attachmentMode(), 'full_access');
  await runtime.setPermissionMode(a, 'workspace_write');
  assert.equal(first.processMode, 'default');
  assert.equal(await attachmentMode(), 'workspace_write');

  const pending = Promise.withResolvers();
  runtime.once('approval', pending.resolve);
  const request = { sessionId: a, options: PERM_OPTIONS,
    toolCall: { toolCallId: 'outside', name: 'write', kind: 'edit', rawInput: { path: '../outside' } } };
  first.onPrompt = async p => {
    assert.equal((await p.requestPermission(request)).outcome.outcome, 'cancelled');
    return { stopReason: 'end_turn' };
  };
  const turn = runtime.prompt(a, 'test');
  const card = await pending.promise;
  assert.equal((await second.requestPermission(request)).outcome.optionId, 'opt-reject-once');
  assert.deepEqual(await runtime.setPermissionMode(a, 'full_access'), { state: 'applied', permissionMode: 'full_access' });
  assert.equal(card.respond('accept'), false);
  await turn;
  assert.equal(first.processMode, 'bypassPermissions');
  assert.equal(runtime.getPermissionMode(b), 'workspace_write');
  assert.equal(second.processMode, 'default');
  assert.equal(first.requests.filter(r => r.method === 'session/new').length, 2); // probe and session
  const lost = [];
  runtime.on('session-lost', ({ threadId }) => lost.push(threadId));
  await first.shutdown();
  assert.deepEqual(lost, [a]);
  assert.equal((await runtime.prompt(b, 'test')).status, 'completed');
});

test('unconfirmed live permission never reports applied, and explicit retry keeps the session', async t => {
  const peer = new FakeMinimaxPeer();
  const runtime = new NativeRuntime({ peer });
  t.after(() => runtime.stop());
  await runtime.start();
  const id = await runtime.open({ permissionMode: 'workspace_write' });
  const request = peer.request.bind(peer);
  peer.request = async (method, params) => method === 'session/set_config_option'
    ? { configOptions: peer.configOptionsFactory() } : request(method, params);
  await assert.rejects(runtime.setPermissionMode(id, 'full_access'), {
    code: 'PERMISSION_MODE_UNCONFIRMED', actualPermissionMode: null,
  });
  assert.equal(runtime.getPermissionMode(id), null);
  await assert.rejects(runtime.prompt(id, 'blocked'), { code: 'PERMISSION_MODE_UNCONFIRMED' });
  peer.request = request;
  await runtime.setPermissionMode(id, 'workspace_write');
  assert.equal(runtime.getPermissionMode(id), 'workspace_write');
  assert.equal(peer.sessions.has(id), true);
});

test('model catalog normalizes custom providers and applies model/thinkingEffort via session/set_config_option', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'mcode-models-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const peer = new FakeMinimaxPeer();

  const { models } = normalizeNativeModels(await listMinimaxModels({ home: path.join(dir, 'home'), workspace: dir }, { runtimeOptions: { peer } }));
  assert.ok(models.some(m => m.model_id === 'MiniMax-M2.7' && m.provider === 'minimax'));
  assert.ok(models.some(m => m.model_id === 'custom/MiniMax-M2.7' && m.provider === 'custom'));
  assert.deepEqual(MINIMAX_HARNESS.expandModel({ model_id: 'm:custom:MiniMax-M2.7:u' }), { provider: 'custom', model_id: 'MiniMax-M2.7' });
  assert.deepEqual(MINIMAX_HARNESS.expandModel({ model_id: 'custom/MiniMax-M2.7' }), { model_id: 'MiniMax-M2.7', provider: 'custom' });

  const peer2 = new FakeMinimaxPeer();
  const runtime = new NativeRuntime({ home: path.join(dir, 'h2'), workspace: dir, peer: peer2 });
  t.after(() => runtime.stop());
  await runtime.start();
  const s1 = await runtime.open({
    cwd: dir,
    settings: { model: 'custom/MiniMax-M2.7', reasoning_effort: 'xhigh' },
  });
  assert.deepEqual(runtime.getMetadata(s1), { model: 'custom/MiniMax-M2.7', modelProvider: 'custom', reasoningEffort: 'xhigh' });
  // A first-turn intent confirmation must not reopen or reselect the model already applied on open.
  await runtime.reconfigure(s1, { model: 'custom/MiniMax-M2.7', reasoning_effort: 'xhigh' });
  assert.deepEqual(peer2.requests.filter(r => r.method === 'session/set_config_option' && r.params.sessionId === s1)
    .map(r => r.params.configId), ['permissionMode', 'model', 'thinkingEffort']);
  assert.equal(peer2.requests.filter(r => r.method === 'initialize').length, 1);

  await assert.rejects(
    runtime.reconfigure(s1, { model: 'MiniMax-M2.7', reasoning_effort: 'bogus_effort' }),
    err => err.code === 'ACP_REQUEST_FAILED' && err.nativeStage === 'model_apply',
  );
});

test('a bare managed model keeps thinking enabled when the native catalog advertises non-thinking first', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'mcode-managed-variant-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const disabled = 'm:minimax:MiniMax-M4:v:';
  const enabled = 'm:minimax:MiniMax-M4:v:thinking';
  const peer = new FakeMinimaxPeer({
    configOptionsFactory() {
      const options = defaultMcodeConfigOptions(disabled, 'default');
      options[0].options = [{ value: disabled, name: 'MiniMax-M4' }, { value: enabled, name: 'MiniMax-M4 · thinking' }];
      return options;
    },
    onPrompt(native, { sessionId }) {
      const variant = native.sessions.get(sessionId).configOptions[0].currentValue;
      if (variant !== enabled) throw Object.assign(new Error('Internal error'), {
        rpcCode: -32603, rpcData: { details: 'Invalid model reasoning' },
      });
      return { stopReason: 'end_turn', _meta: { 'minimax-code/turn': { model: 'MiniMax-M4' } } };
    },
  });
  const runtime = new NativeRuntime({ home: path.join(dir, 'home'), workspace: dir, peer });
  t.after(() => runtime.stop());
  let rerouted = false;
  runtime.on('model-rerouted', () => { rerouted = true; });
  await runtime.start();
  const id = await runtime.open({ settings: { model: 'MiniMax-M4', modelProvider: 'minimax', reasoningEffort: 'high' } });
  assert.equal(peer.sessions.get(id).configOptions[0].currentValue, enabled);
  assert.equal(runtime.getMetadata(id).reasoningEffort, 'high');
  assert.equal((await runtime.prompt(id, 'Synthetic model variant test')).status, 'completed');
  assert.equal(rerouted, false);

  await runtime.reconfigure(id, { model: disabled });
  await assert.rejects(runtime.prompt(id, 'Synthetic model variant test'), {
    code: 'ACP_REQUEST_FAILED', nativeStage: 'native_prompt', nativeCode: -32603, nativeReason: 'invalid_model_reasoning',
  });
});

test('0.8.8 keeps old @thinking selections and windows only for forced-thinking managed models', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'mcode-forced-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const peer = new FakeMinimaxPeer({
    configOptionsFactory() {
      const options = defaultMcodeConfigOptions('minimax/MiniMax-M3', 'default');
      options[0].options = [
        { value: 'minimax/MiniMax-M3' },
        { value: 'minimax/MiniMax-M4', _meta: { 'minimax-code/model': { thinking: { mode: 'forced_on' } } } },
      ];
      return [...options, { id: 'contextWindow', currentValue: '1000000', options: [{ value: '400000' }, { value: '1000000' }] }];
    },
  });
  const runtime = new NativeRuntime({ home: path.join(dir, 'home'), workspace: dir, peer,
    models: [{ provider: 'minimax', model_id: 'MiniMax-M4@thinking', context_window_tokens: 400000 }] });
  t.after(() => runtime.stop());
  await runtime.start();
  const id = await runtime.open({ settings: { model: 'MiniMax-M4@thinking', modelProvider: 'minimax', reasoningEffort: 'high' } });
  assert.deepEqual(runtime.getMetadata(id), { model: 'MiniMax-M4', modelProvider: 'minimax', reasoningEffort: 'high', contextWindow: 400000 });
  await runtime.reconfigure(id, { model: 'minimax/MiniMax-M4@thinking' });
  await assert.rejects(runtime.reconfigure(id, { model: 'MiniMax-M3@thinking' }), { nativeStage: 'model_apply' });
  await assert.rejects(runtime.reconfigure(id, { model: 'MiniMax-M4@thinking', modelProvider: 'custom' }), { nativeStage: 'model_apply' });
});

test('runtime applies the advertised MiniMax context window after model and effort', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'mcode-window-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const enabled = 'minimax/MiniMax-M4#thinking';
  const disabled = 'minimax/MiniMax-M4#none-thinking';
  const peer = new FakeMinimaxPeer({
    configOptionsFactory() {
      const options = defaultMcodeConfigOptions(disabled, 'default');
      options[0].options = [{ value: disabled, name: 'MiniMax-M4' }, { value: enabled, name: 'MiniMax-M4 · thinking' }];
      return [...options, { type: 'select', id: 'contextWindow', currentValue: '400000', options: [
        { value: '400000', name: '400K' }, { value: '1000000', name: '1M' },
      ] }];
    },
  });
  const runtime = new NativeRuntime({ home: path.join(dir, 'home'), workspace: dir, peer });
  t.after(() => runtime.stop());
  await runtime.start();
  const settings = { model: 'MiniMax-M4@thinking', modelProvider: 'minimax', reasoningEffort: 'high' };
  const id = await runtime.open({ settings });
  await runtime.reconfigure(id, settings);
  assert.deepEqual(peer.requests.filter(r => r.method === 'session/set_config_option')
    .map(({ params }) => [params.configId, params.value]), [
    ['model', enabled], ['thinkingEffort', 'high'], ['contextWindow', '1000000'],
  ]);
  assert.deepEqual(runtime.getMetadata(id), {
    model: 'MiniMax-M4@thinking', modelProvider: 'minimax', reasoningEffort: 'high', contextWindow: 1_000_000,
  });
});

test('switching MiniMax models applies the window of the confirmed provider and variant', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'mcode-model-window-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const first = 'minimax/MiniMax-M4#thinking';
  const second = 'minimax/MiniMax-M3#thinking';
  const peer = new FakeMinimaxPeer({ configOptionsFactory() {
    const options = defaultMcodeConfigOptions(second, 'default');
    options[0].options = [{ value: first }, { value: second }];
    return [...options, { type: 'select', id: 'contextWindow', currentValue: '1000000',
      options: [{ value: '400000' }, { value: '1000000' }] }];
  } });
  const runtime = new NativeRuntime({ home: path.join(dir, 'home'), workspace: dir, peer, model: 'MiniMax-M4@thinking', models: [
    { provider: 'other', model_id: 'MiniMax-M4@thinking', context_window_tokens: 1_000_000 },
    { provider: 'minimax', model_id: 'MiniMax-M4@thinking', context_window_tokens: 400_000 },
    { model_id: 'MiniMax-M3@thinking', context_window_tokens: 1_000_000 },
  ] });
  t.after(() => runtime.stop());
  await runtime.start();
  const id = await runtime.open();
  assert.equal(runtime.getMetadata(id).contextWindow, 400_000);
  await runtime.reconfigure(id, { model: 'MiniMax-M3@thinking' });
  assert.equal(runtime.getMetadata(id).contextWindow, 1_000_000);
});

test('context window preferences apply to unmanaged sessions and respect native options', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'mcode-native-window-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  for (const [preference, expected, sendsChange] of [[400_000, 400_000, true], [null, 1_000_000, false], [200_000, 1_000_000, false]]) {
    const peer = new FakeMinimaxPeer({ configOptionsFactory: () => [...defaultMcodeConfigOptions(), {
      type: 'select', id: 'contextWindow', currentValue: '1000000', options: [{ value: '400000' }, { value: '1000000' }],
    }] });
    const runtime = new NativeRuntime({ home: path.join(dir, `home-${preference}`), workspace: dir, peer, contextWindowTokens: preference });
    try {
      await runtime.start();
      assert.equal(runtime.getMetadata(await runtime.open()).contextWindow, expected);
      assert.equal(peer.requests.some(r => r.method === 'session/set_config_option'), sendsChange);
    } finally {
      await runtime.stop();
    }
  }
});

test('legacy peers without permissionMode reject explicit modes and preserve one-time approvals', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'mcode-perm-'));
  const outsideDir = await mkdtemp(path.join(os.tmpdir(), 'mcode-out-'));
  t.after(() => Promise.all([rm(dir, { recursive: true, force: true }), rm(outsideDir, { recursive: true, force: true })]));

  const ws = path.join(dir, 'ws');
  await mkdir(path.join(ws, 'src'), { recursive: true });
  await mkdir(path.join(ws, '.git'), { recursive: true });
  await writeFile(path.join(outsideDir, 'secret.txt'), 'nope');
  // Directory junction works on Windows even without Developer Mode; file symlinks remain best-effort on win32.
  await symlink(outsideDir, path.join(ws, 'src', 'escape-dir'), process.platform === 'win32' ? 'junction' : 'dir');
  let hasFileSymlink = false;
  try {
    await symlink(path.join(outsideDir, 'secret.txt'), path.join(ws, 'src', 'escape-link.txt'));
    hasFileSymlink = true;
  } catch (error) {
    if (process.platform !== 'win32' || (error?.code !== 'EPERM' && error?.code !== 'EACCES')) throw error;
  }

  const cards = [];
  let heldApprovalReq = null;
  const peer = new FakeMinimaxPeer({
    configOptionsFactory: defaultMcodeConfigOptions,
    onPrompt: async (p, { sessionId }) => {
      if (p.scenario === 'channel-and-cards') {
        const resMcp = await p.requestPermission({
          sessionId,
          toolCall: { toolCallId: 't1', kind: 'other', title: 'mcp__harnesshub_local__attachments_send' },
          options: PERM_OPTIONS,
        });
        assert.deepEqual(resMcp, { outcome: { outcome: 'selected', optionId: 'opt-allow-once' } });

        // Without native session sandbox confirmation, even in-cwd edits trigger explicit approval card!
        const resEdit = await p.requestPermission({
          sessionId,
          toolCall: { toolCallId: 't2', kind: 'edit', rawInput: { file_path: path.join(ws, 'src/app.js') } },
          options: PERM_OPTIONS,
        });
        assert.deepEqual(resEdit, { outcome: { outcome: 'selected', optionId: 'opt-allow-once' } });

        const resCmdAccept = await p.requestPermission({
          sessionId,
          toolCall: { toolCallId: 't3', kind: 'execute', title: 'Run npm test', rawInput: { command: 'npm test tok-secret-value' } },
          options: PERM_OPTIONS,
        });
        assert.deepEqual(resCmdAccept, { outcome: { outcome: 'selected', optionId: 'opt-allow-once' } });

        const resReject = await p.requestPermission({
          sessionId,
          toolCall: { toolCallId: 't4', kind: 'execute', _meta: { toolName: 'deny_me' }, rawInput: { command: 'rm -rf /' } },
          options: PERM_OPTIONS,
        });
        assert.deepEqual(resReject, { outcome: { outcome: 'selected', optionId: 'opt-reject-once' } });

        const resNoOnce = await p.requestPermission({
          sessionId,
          toolCall: { toolCallId: 't5', kind: 'other', title: 'mcp__harnesshub__messages_send' },
          options: [{ kind: 'allow_always', optionId: 'opt-allow-always' }],
        });
        assert.deepEqual(resNoOnce, { outcome: { outcome: 'cancelled' } });
        return { stopReason: 'end_turn' };
      }

      if (p.scenario === 'stale-cancel') {
        return p.requestPermission({
          sessionId,
          toolCall: { toolCallId: 't-stale', kind: 'execute', rawInput: { command: 'echo stale' } },
          options: PERM_OPTIONS,
        }).then(outcome => ({ stopReason: 'cancelled', permOutcome: outcome }));
      }
      return { stopReason: 'end_turn' };
    },
  });

  const stateDir = path.join(dir, 'state');
  const runtime = new NativeRuntime({
    home: path.join(dir, 'home'),
    workspace: ws,
    stateDir,
    hubUrl: 'https://127.0.0.1:7443',
    token: 'tok-secret-value',
    peer,
  });
  t.after(() => runtime.stop());
  await runtime.start();

  // Explicit permissionMode MUST fail with WORKSPACE_UNSUPPORTED rather than faking sandbox enforcement.
  await assert.rejects(
    runtime.open({ cwd: ws, permissionMode: 'workspace_write' }),
    err => err.code === 'WORKSPACE_UNSUPPORTED',
  );
  await assert.rejects(
    runtime.open({ cwd: ws, permissionMode: 'full_access' }),
    err => err.code === 'WORKSPACE_UNSUPPORTED',
  );

  const s1 = await runtime.open({
    cwd: ws,
    attachment: { projectId: '11111111-1111-4111-8111-111111111111', membershipId: '22222222-2222-4222-8222-222222222222' },
  });
  assert.equal(peer.processMode, 'default');
  await assert.rejects(runtime.setPermissionMode(s1, 'full_access'), err => err.code === 'WORKSPACE_UNSUPPORTED');
  assert.equal(peer.processMode, 'default');

  // Verify safe path validator boundaries independently.
  assert.equal(isChannelToolCall({ title: 'mcp__harnesshub__messages_send' }, new Set(['harnesshub', 'harnesshub_local'])), true);
  assert.equal(isChannelToolCall({ title: 'mcp__foreign__shell' }, new Set(['harnesshub', 'harnesshub_local'])), false);
  assert.equal(isSafeWorkspaceEdit({ kind: 'edit', rawInput: { file_path: path.join(ws, 'src/app.js') } }, ws), true);
  assert.equal(isSafeWorkspaceEdit({ kind: 'edit', rawInput: { file_path: path.join(outsideDir, 'pwn.js') } }, ws), false);
  assert.equal(isSafeWorkspaceEdit({ kind: 'edit', rawInput: { file_path: path.join(ws, '.git/config') } }, ws), false);
  assert.equal(isSafeWorkspaceEdit({ kind: 'edit', rawInput: { file_path: path.join(ws, '.env') } }, ws), false);
  assert.equal(isSafeWorkspaceEdit({ kind: 'edit', rawInput: { file_path: path.join(ws, 'src/escape-dir/secret.txt') } }, ws), false);
  if (hasFileSymlink) {
    assert.equal(isSafeWorkspaceEdit({ kind: 'edit', rawInput: { file_path: path.join(ws, 'src/escape-link.txt') } }, ws), false);
  }
  assert.equal(isSafeWorkspaceEdit({ kind: 'edit', rawInput: {} }, ws), false);

  // Outside an active turn, even channel MCP permission requests are denied conservatively.
  const outsideTurnRes = await peer.requestPermission({
    sessionId: s1,
    toolCall: { toolCallId: 't-outside', kind: 'other', title: 'mcp__harnesshub__messages_send' },
    options: PERM_OPTIONS,
  });
  assert.deepEqual(outsideTurnRes, { outcome: { outcome: 'selected', optionId: 'opt-reject-once' } });

  runtime.on('approval', req => {
    cards.push(req);
    if (req.toolCallId === 't-stale') {
      heldApprovalReq = req;
      return;
    }
    if (req.toolName.includes('deny')) req.respond('decline');
    else req.respond('accept');
  });

  peer.scenario = 'channel-and-cards';
  await runtime.prompt(s1, 'run checks');
  assert.equal(cards.length, 3);
  assert.deepEqual(cards[1].decisions, ['accept', 'decline']);
  assert.equal(cards[1].command.includes('tok-secret-value'), false);
  assert.equal(cards[1].review.summary.includes('tok-secret-value'), false);

  // Cancel while an approval card is pending -> stale delayed accept MUST be rejected and return false!
  peer.scenario = 'stale-cancel';
  const staleTurn = runtime.prompt(s1, 'wait on card');
  while (!heldApprovalReq) await new Promise(r => setTimeout(r, 10));
  assert.equal(heldApprovalReq.isCurrent(), true);
  await runtime.cancel(s1);
  await staleTurn;
  assert.equal(heldApprovalReq.isCurrent(), false);
  assert.equal(heldApprovalReq.respond('accept'), false);
});

test('prompt normalizes disjoint usage for RouteInsights, projects todowrite + thoughts + diffs, redacts secrets, and cancels cleanly', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'mcode-prompt-'));
  t.after(() => rm(dir, { recursive: true, force: true }));

  const peer = new FakeMinimaxPeer({
    onPrompt: async (p, { sessionId }, cancelPromise) => {
      if (p.nextMode === 'hang') return cancelPromise;
      p.sendUpdate(sessionId, { sessionUpdate: 'agent_thought_chunk', content: { type: 'text', text: 'think with sk-top-secret-999' } });
      p.sendUpdate(sessionId, {
        sessionUpdate: 'tool_call',
        toolCallId: 'todo-1',
        _meta: { toolName: 'todowrite' },
        kind: 'other',
        status: 'completed',
        rawInput: { todos: [{ id: '1', content: 'Run tests', status: 'in_progress' }] },
      });
      p.sendUpdate(sessionId, {
        sessionUpdate: 'tool_call_update',
        toolCallId: 'edit-1',
        kind: 'edit',
        status: 'completed',
        title: 'Update file',
        content: [{ type: 'diff', path: path.join(dir, 'a.js'), oldText: 'a\n', newText: 'a\nb\n' }],
      });
      p.sendUpdate(sessionId, { sessionUpdate: 'usage_update', used: 2400, size: 200000 });
      p.sendUpdate(sessionId, { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: 'Done key=sk-top-secret-999' } });
      return {
        stopReason: 'end_turn',
        usage: { inputTokens: 200, cachedReadTokens: 700, cachedWriteTokens: 100, outputTokens: 150, thoughtTokens: 30, totalTokens: 1150 },
        _meta: { 'minimax-code/turn': { model: 'MiniMax-M2.7-highspeed', durationMs: 420 } },
      };
    },
  });

  const runtime = new NativeRuntime({
    home: path.join(dir, 'home'),
    workspace: dir,
    secretValues: ['sk-top-secret-999'],
    peer,
  });
  t.after(() => runtime.stop());
  runtime.configureLiveActivity({ enabled: true, showThoughts: true });

  const insights = new RouteInsights({ source: 'minimax-code', freshSession: true });
  const workEvents = [];
  const rerouted = [];
  const usageEvents = [];
  runtime.on('usage', evt => { usageEvents.push(evt); insights.setUsage(evt); });
  runtime.on('native-turn-started', evt => insights.beginNativeTurn(evt));
  runtime.on('native-turn-completed', evt => insights.finishNativeTurn(evt));
  runtime.on('model-rerouted', evt => { rerouted.push(evt); insights.setRoutedModel(evt); });
  runtime.on('work', evt => workEvents.push(evt));

  await runtime.start();
  const s1 = await runtime.open({ cwd: dir });
  insights.setMetadata(runtime.getMetadata(s1));
  insights.startTurn();

  const res = await runtime.prompt(s1, 'hello');
  insights.endTurn();

  assert.equal(res.status, 'completed');
  assert.equal(res.text.includes('sk-top-secret-999'), false);
  assert.equal(JSON.stringify(workEvents).includes('sk-top-secret-999'), false);
  assert.ok(workEvents.some(e => e.type === 'plan' && e.plan[0].text === 'Run tests'));
  assert.ok(workEvents.some(e => e.type === 'item' && e.item.changes?.[0]?.lines?.added === 1));
  assert.equal(rerouted[0].model, 'MiniMax-M2.7-highspeed');

  const block = insights.block({ sessionUsage: true, costEstimates: true });
  assert.equal(block.context.used_tokens.value, 2400);
  assert.equal(block.context.window_tokens.value, 200000);
  assert.equal(block.session_usage.input_tokens.value, 1000);
  assert.equal(block.session_usage.cached_input_tokens.value, 700);
  assert.equal(block.session_usage.cache_write_input_tokens.value, 100);
  assert.equal(block.session_usage.output_tokens.value, 150);
  assert.equal(block.session_usage.reasoning_output_tokens.value, 30);

  // Subsequent context-only usage_update must not wipe previous cumulative usage totals.
  peer.sendUpdate(s1, { sessionUpdate: 'usage_update', used: 2600, size: 200000 });
  const later = insights.block({ sessionUsage: true, costEstimates: true });
  assert.equal(later.context.used_tokens.value, 2600);
  assert.equal(later.session_usage.input_tokens.value, 1000);

  // mcode emits usage_update from session.finish, after the prompt response.
  // Outside a turn it must still reach the connector as a report refresh.
  peer.sendUpdate(s1, { sessionUpdate: 'usage_update', used: 2800, size: 200000 });
  assert.equal(usageEvents.at(-1).runtimeRefresh, true);
  assert.equal(usageEvents.at(-1).tokenUsage.last.totalTokens, 2800);
  assert.equal(insights.block({ sessionUsage: true }).context.used_tokens.value, 2800);

  const admissionError = Object.assign(new Error('Synthetic route changed'), { code: 'PARTICIPATION_STALE' });
  await assert.rejects(runtime.prompt(s1, 'discarded', { beforeInput() { throw admissionError; } }), { code: 'PARTICIPATION_STALE' });
  assert.equal(peer.requests.filter(request => request.method === 'session/prompt').length, 1);

  // Cancel test.
  peer.nextMode = 'hang';
  insights.startTurn();
  const pendingPrompt = runtime.prompt(s1, 'wait');
  await new Promise(resolve => setTimeout(resolve, 10));
  const cancelledState = await runtime.cancel(s1);
  assert.equal(cancelledState, 'interrupted');
  const hangRes = await pendingPrompt;
  assert.equal(hangRes.status, 'interrupted');
});

test('runtime rejects missing or unconfirmed native default permission mode without silently proceeding', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'mcode-defmode-'));
  t.after(() => rm(dir, { recursive: true, force: true }));

  const noDefaultPeer = new FakeMinimaxPeer({
    onNew: async p => ({
      sessionId: `no-def-${++p.seq}`,
      configOptions: defaultMcodeConfigOptions(),
      modes: { currentModeId: 'auto', availableModes: [{ id: 'auto', name: 'Auto' }] },
    }),
  });
  const rtNoDefault = new NativeRuntime({ home: path.join(dir, 'h1'), workspace: dir, peer: noDefaultPeer });
  t.after(() => rtNoDefault.stop());
  await assert.rejects(() => rtNoDefault.start(), err => err.code === 'ACP_UNSUPPORTED');

  // Plan mode is default, but the actual process permission change is unconfirmed.
  const deferredPeer = new FakeMinimaxPeer({ initialMode: 'auto' });
  const origReq = deferredPeer.request.bind(deferredPeer);
  deferredPeer.request = async (method, params) => {
    if (method === 'session/set_config_option') {
      return { configOptions: deferredPeer.configOptionsFactory() };
    }
    return origReq(method, params);
  };
  const rtDeferred = new NativeRuntime({ home: path.join(dir, 'h2'), workspace: dir, peer: deferredPeer });
  t.after(() => rtDeferred.stop());
  await assert.rejects(() => rtDeferred.start(), err => err.code === 'WORKSPACE_UNSUPPORTED');
});

test('MiniMax expires a single standby, restores history on demand and never lends a project peer', async t => {
  const sessions = new Map();
  const peers = [];
  const runtime = new NativeRuntime({ verifyAuth: false, writeMcpConfig: false,
    peerFactory: () => {
      const peer = new FakeMinimaxPeer({ sessions });
      peers.push(peer);
      return peer;
    } });
  t.after(() => runtime.stop());
  t.mock.timers.enable({ apis: ['setTimeout'] });
  let closed = 0;
  runtime.on('closed', () => closed++);
  await runtime.start();
  assert.equal(sessions.size, 0, 'only the no-MCP probe ran');
  assert.deepEqual(peers[0].requests.find(r => r.method === 'session/new').params.mcpServers, []);
  const id = await runtime.open({ permissionMode: 'full_access' });
  await runtime.prewarm();
  t.mock.timers.tick(300_000);
  assert.equal(peers.length, 1);
  assert.equal(peers[0].closed, false);
  assert.equal(peers[0].processMode, 'bypassPermissions');
  await runtime.close(id, { keepNative: true });
  assert.equal(peers[0].closed, true);
  await Promise.all([runtime.prewarm(), runtime.prewarm()]);
  assert.equal(peers.length, 2);
  assert.equal(peers[1].processMode, 'default');
  assert.equal(sessions.size, 1);
  t.mock.timers.tick(299_999);
  assert.equal(peers[1].closed, false);
  t.mock.timers.tick(1);
  assert.equal(peers[1].closed, true);
  t.mock.timers.tick(600_000);
  assert.equal(peers.length, 2);
  assert.equal(await runtime.open({ savedThreadId: id, permissionMode: 'workspace_write' }), id);
  assert.equal(peers.length, 3);
  assert.equal(runtime.wasResumed(id), true);
  assert.equal(peers[2].processMode, 'default');
  assert.equal(closed, 0);
});

test('MiniMax foreground can hold one clean spare alongside a project, with a fresh idle window', async t => {
  const peers = [];
  const runtime = new NativeRuntime({ verifyAuth: false, writeMcpConfig: false, peerFactory: () => {
    const peer = new FakeMinimaxPeer();
    peers.push(peer);
    return peer;
  } });
  t.after(() => runtime.stop());
  t.mock.timers.enable({ apis: ['setTimeout'] });
  await runtime.start();
  await runtime.open({ permissionMode: 'full_access' });
  const warm = () => runtime.prewarm({ foreground: true });
  await Promise.all([warm(), warm()]);
  assert.equal(peers.length, 2);
  assert.equal(peers[1].sessions.size, 0);
  assert.equal(peers[1].processMode, 'default');
  t.mock.timers.tick(299_999);
  await warm();
  t.mock.timers.tick(299_999);
  assert.equal(peers.length, 2);
  assert.equal(peers[1].closed, false);
  t.mock.timers.tick(1);
  assert.equal(peers[1].closed, true);
  assert.equal(peers[0].closed, false);
  await warm();
  assert.equal(peers.length, 3);
  await runtime.open({ permissionMode: 'workspace_write' });
  assert.equal(peers.length, 3);
  assert.equal(peers[0].processMode, 'bypassPermissions');
});

test('MiniMax waits for an in-flight standby and falls back after a failed speculative probe', async t => {
  const gate = Promise.withResolvers();
  const peers = [];
  const runtime = new NativeRuntime({ verifyAuth: false, writeMcpConfig: false,
    peerFactory: () => {
      const peer = new FakeMinimaxPeer(peers.length === 1 ? {
        onNew: async () => { await gate.promise; throw new Error('probe failed'); },
      } : {});
      peers.push(peer);
      return peer;
    } });
  t.after(async () => { gate.resolve(); await runtime.stop(); });
  await runtime.start();
  await peers[0].shutdown();
  const warming = runtime.prewarm();
  const opening = runtime.open({ permissionMode: 'workspace_write' });
  await Promise.resolve();
  assert.equal(peers.length, 2);
  gate.resolve();
  await assert.rejects(warming, /probe failed/);
  const id = await opening;
  assert.ok(id);
  assert.equal(peers.length, 3);
  assert.equal(peers[1].closed, true);
});

test('MiniMax releases a peer that cannot close its probe and opens on a clean peer', async t => {
  const probe = new FakeMinimaxPeer(), next = new FakeMinimaxPeer();
  const request = probe.request.bind(probe);
  probe.request = async (method, params) => {
    if (method === 'session/close') throw new Error('close unsupported');
    return request(method, params);
  };
  const runtime = new NativeRuntime({ peer: probe, peerFactory: () => next, writeMcpConfig: false });
  t.after(() => runtime.stop());
  await runtime.start();
  assert.equal(probe.closed, true);
  assert.ok(runtime.modelCatalog().length);
  const id = await runtime.open({ permissionMode: 'workspace_write' });
  assert.ok(next.sessions.has(id));
});
