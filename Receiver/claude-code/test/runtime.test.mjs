import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { NativeRuntime, sessionTotals, usageCounters, workItem, planOf } from '../src/native/runtime.mjs';
import { assistant, fakeSdk, result, streamEvent, toolResult, DEFAULT_INIT } from './fake-sdk.mjs';
import { CLAUDE_HARNESS } from '../src/harness.mjs';

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/i;
const tick = () => new Promise(resolve => setImmediate(resolve));

async function runtimeWith(sdkOptions = {}, options = {}) {
  const root = await mkdtemp(path.join(os.tmpdir(), 'claude-runtime-'));
  const sdk = fakeSdk(sdkOptions);
  const runtime = new NativeRuntime({ home: path.join(root, 'home'), workspace: path.join(root, 'ws'), token: 'hub-secret-token',
    hubUrl: 'http://127.0.0.1:5617/', log: () => {}, scrubEnv: ['HARNESSHUB_TOKEN', 'CUSTOM_HUB_TOKEN'], sdk, ...options });
  return { runtime, sdk, root };
}

/** Collects events of one kind. */
function collect(runtime, event) {
  const items = [];
  runtime.on(event, value => items.push(value));
  return items;
}

test('startup, route and quota queries restore the standard SDK attribution without changing the parent environment', async t => {
  const keys = ['CLAUDE_CODE_ENTRYPOINT', 'CLAUDE_AGENT_SDK_CLIENT_APP', 'CLAUDE_CODE_ENTRYPOINT_ON_REQUESTS', 'CLAUDE_CONFIG_DIR'];
  const original = Object.fromEntries(keys.map(key => [key, process.env[key]]));
  process.env.CLAUDE_CODE_ENTRYPOINT = 'synthetic-parent';
  process.env.CLAUDE_AGENT_SDK_CLIENT_APP = 'synthetic-app/1.0';
  process.env.CLAUDE_CODE_ENTRYPOINT_ON_REQUESTS = 'synthetic-request-origin';
  const { runtime, sdk } = await runtimeWith({ usage: {} });
  t.after(async () => {
    await runtime.stop();
    for (const key of keys) {
      if (original[key] === undefined) delete process.env[key];
      else process.env[key] = original[key];
    }
  });
  await runtime.start();
  const id = await runtime.open();
  await runtime.close(id);
  await runtime.readQuotaSnapshot();
  assert.equal(sdk.queries.length, 3, 'startup, route and idle quota probe');
  for (const query of sdk.queries) {
    assert.equal(query.options.env.CLAUDE_CODE_ENTRYPOINT, 'sdk-ts');
    assert.equal(query.options.env.CLAUDE_AGENT_SDK_CLIENT_APP, undefined);
    assert.equal(query.options.env.CLAUDE_CODE_ENTRYPOINT_ON_REQUESTS, undefined);
    assert.equal(query.options.env.CLAUDE_CONFIG_DIR, runtime.options.home);
    assert.equal(query.options.env.HARNESSHUB_CLAUDE_TOKEN, 'hub-secret-token');
  }
  assert.equal(process.env.CLAUDE_CODE_ENTRYPOINT, 'synthetic-parent');
  assert.equal(process.env.CLAUDE_AGENT_SDK_CLIENT_APP, 'synthetic-app/1.0');
  assert.equal(process.env.CLAUDE_CODE_ENTRYPOINT_ON_REQUESTS, 'synthetic-request-origin');
});

test('start reads version and catalog and requires a signed-in dedicated home', async () => {
  const { runtime, sdk } = await runtimeWith();
  assert.deepEqual(await runtime.start(), { name: 'claude-code', version: '2.1.319' });
  const probe = sdk.queries[0];
  assert.equal(probe.closed, true, 'the probe session is closed after start');
  assert.equal(probe.options.persistSession, false);
  assert.deepEqual(probe.options.settingSources, ['user']);
  assert.equal(probe.options.env.CLAUDE_CONFIG_DIR, runtime.options.home);

  const signedOut = await runtimeWith({ init: { ...DEFAULT_INIT, account: { tokenSource: 'none', apiProvider: 'firstParty' } } });
  await assert.rejects(signedOut.runtime.start(), { code: 'CLAUDE_AUTH_REQUIRED' });
  // A Claude subscription sign-in as 2.1.319 really reports it: no tokenSource field at all.
  const subscription = await runtimeWith({ init: { ...DEFAULT_INIT, account: { email: 'someone@example.invalid', organization: 'Org',
    subscriptionType: 'Claude Max', apiProvider: 'firstParty' } } });
  assert.equal((await subscription.runtime.start()).name, 'claude-code');
  const apiKey = await runtimeWith({ init: { ...DEFAULT_INIT, account: { tokenSource: 'none', apiKeySource: 'apiKeyHelper' } } });
  assert.equal((await apiKey.runtime.start()).name, 'claude-code');
  const broken = await runtimeWith({ initError: new Error('spawn failed') });
  await assert.rejects(broken.runtime.start(), { code: 'PROCESS_EXIT' });
});

test('the model catalog lists real model ids once, marking the default', async () => {
  const { runtime } = await runtimeWith();
  await runtime.start();
  assert.deepEqual(runtime.modelCatalog(), [
    { model_id: 'claude-opus-5-5', display_name: 'Opus', provider: null, reasoning_efforts: ['low', 'medium', 'high', 'xhigh', 'max'], current: true },
    { model_id: 'claude-sonnet-5-5', display_name: 'Sonnet', provider: null, reasoning_efforts: ['low', 'medium', 'high'], current: false },
    { model_id: 'claude-haiku-5-5', display_name: 'Haiku', provider: null, reasoning_efforts: [], current: false },
  ]);
});

test('a new session gets its own UUID, the Hub MCP server without the token in its config, and a scrubbed environment', async () => {
  process.env.HARNESSHUB_TOKEN = 'receiver-own-token';
  process.env.CUSTOM_HUB_TOKEN = 'another-token';
  try {
    const { runtime, sdk } = await runtimeWith();
    await runtime.start();
    const metadata = collect(runtime, 'metadata');
    const id = await runtime.open({ settings: { model: 'sonnet', reasoningEffort: 'high' } });
    assert.match(id, UUID);
    const options = sdk.queries[1].options;
    assert.equal(options.sessionId, id);
    assert.equal(options.model, 'sonnet');
    assert.equal(options.effort, 'high');
    assert.deepEqual(options.thinking, { type: 'adaptive', display: 'summarized' }, 'adaptive models ask for readable thinking summaries');
    assert.equal(options.permissionMode, 'default');
    assert.equal(options.strictMcpConfig, true);
    assert.equal(options.allowedTools, undefined);
    const hubCall = await options.canUseTool('mcp__harnesshub__messages_send', { body: 'x' }, { mcpServer: { name: 'harnesshub', source: 'dynamic' } });
    // Outside a turn of ours (Claude's own background-notification turn) nothing runs, Hub writes included.
    assert.equal(hubCall.behavior, 'deny', 'no Hub write outside a turn the receiver started');
    assert.equal(hubCall.interrupt, undefined, 'never interrupts: that would also stop background tasks');
    assert.deepEqual(options.mcpServers.harnesshub, { type: 'http', url: 'http://127.0.0.1:5617/mcp',
      headers: { Authorization: 'Bearer ${HARNESSHUB_CLAUDE_TOKEN}' } });
    assert.ok(!JSON.stringify(options.mcpServers).includes('hub-secret-token'));
    assert.equal(options.env.HARNESSHUB_CLAUDE_TOKEN, 'hub-secret-token');
    assert.equal(options.env.HARNESSHUB_TOKEN, undefined);
    assert.equal(options.env.CUSTOM_HUB_TOKEN, undefined);
    assert.equal(options.env.DISABLE_AUTOUPDATER, '1');
    assert.equal(options.env.CLAUDE_CODE_ENABLE_TODO_TOOLS, 'true');
    assert.equal(options.env.CLAUDE_CODE_TASK_LIST_ID, id);
    assert.match(options.systemPrompt.append, /messages_send/);
    assert.match(options.systemPrompt.append, /ToolSearch.*TaskCreate.*TaskUpdate.*TaskList/);
    assert.match(options.systemPrompt.append, /Agent.*run_in_background: true/);
    assert.match(options.systemPrompt.append, /Bash.*run_in_background: true/);
    assert.deepEqual(metadata, [{ threadId: id, model: 'claude-sonnet-5-5', modelProvider: null, reasoningEffort: 'high' }]);
    assert.equal(runtime.hasThreadHistory(id), false);
  } finally {
    delete process.env.HARNESSHUB_TOKEN;
    delete process.env.CUSTOM_HUB_TOKEN;
  }
});

test('unavailable models, efforts, permission modes and shared extensions are refused before a session starts', async () => {
  const { runtime, sdk } = await runtimeWith();
  await runtime.start();
  await assert.rejects(runtime.open({ settings: { model: 'gpt-6', reasoningEffort: null } }), { code: 'CLAUDE_UNSUPPORTED', nativeStage: 'model_catalog' });
  await assert.rejects(runtime.open({ settings: { model: 'haiku', reasoningEffort: 'high' } }), { code: 'CLAUDE_UNSUPPORTED' });
  await assert.rejects(runtime.open({ settings: { model: 'default', reasoningEffort: null } }), { code: 'CLAUDE_UNSUPPORTED' });
  await assert.rejects(runtime.open({ permissionMode: 'everything' }), { code: 'PERMISSION_MODE_UNCONFIRMED' });
  // A selection against a catalog this runtime does not have (extensions.test.mjs covers applying one).
  await assert.rejects(runtime.open({ extensions: { catalog_version: 'v', extension_ids: ['x'] } }), { code: 'EXTENSIONS_CATALOG_CHANGED' });
  assert.equal(sdk.queries.length, 1, 'no session process was started');
  // The resolved id of a catalog alias is accepted too (remembered native defaults).
  const id = await runtime.open({ settings: { model: 'claude-opus-5-5', reasoningEffort: null }, permissionMode: 'full_access' });
  assert.equal(sdk.queries[1].options.permissionMode, 'default');
  assert.deepEqual(sdk.queries[1].permissionModes, ['bypassPermissions']);
  assert.equal(sdk.queries[1].options.allowDangerouslySkipPermissions, true);
  assert.equal(runtime.getPermissionMode(id), 'full_access');
  await runtime.open({ permissionMode: 'workspace_write' });
  assert.equal(sdk.queries[2].options.permissionMode, 'default', 'guard hooks initialize before enabling native auto');
  assert.deepEqual(sdk.queries[2].permissionModes, ['auto']);
  assert.equal(sdk.queries[2].options.sandbox, undefined, 'no unverified sandbox policy is silently enabled');
});

test('opt-in sandbox remains independent from the native auto approval mode', async () => {
  const { runtime, sdk } = await runtimeWith({}, { sandboxAutoAllow: true });
  await runtime.start();
  const workspace = await mkdtemp(path.join(os.tmpdir(), 'claude-sandbox-route-'));
  await runtime.open({ permissionMode: 'workspace_write', cwd: workspace });
  const options = sdk.queries[1].options;
  assert.equal(options.cwd, workspace, 'sandbox starts in the route workspace, not the receiver default');
  assert.equal(options.permissionMode, 'default');
  assert.deepEqual(sdk.queries[1].permissionModes, ['auto']);
  assert.equal(options.allowDangerouslySkipPermissions, true);
  assert.deepEqual(options.sandbox, {
    enabled: true, failIfUnavailable: true, autoAllowBashIfSandboxed: true, allowUnsandboxedCommands: false,
  });
  await runtime.open({ permissionMode: 'full_access' });
  assert.equal(sdk.queries[2].options.permissionMode, 'default');
  assert.deepEqual(sdk.queries[2].permissionModes, ['bypassPermissions']);
  assert.equal(sdk.queries[2].options.sandbox, undefined);
  await runtime.open();
  assert.equal(sdk.queries[3].options.permissionMode, 'default');
  assert.equal(sdk.queries[3].options.sandbox, undefined);
});

test('an unavailable opt-in sandbox fails session startup without an unsandboxed retry', async () => {
  const { runtime, sdk } = await runtimeWith({}, { sandboxAutoAllow: true });
  await runtime.start();
  const query = sdk.query;
  sdk.query = input => {
    const result = query(input);
    if (input.options.sandbox) result.initializationResult = async () => { throw new Error('sandbox unavailable'); };
    return result;
  };
  await assert.rejects(runtime.open({ permissionMode: 'workspace_write' }), { code: 'PROCESS_EXIT' });
  assert.equal(sdk.queries.length, 2, 'never respawns without the requested sandbox');
  assert.equal(sdk.queries[1].closed, true);
});

test('a turn projects work, plan, usage and an approved command, and resolves with the answer markers', async () => {
  let decision;
  const { runtime } = await runtimeWith({ onInput: async (q, message) => {
    q.emit({ type: 'system', subtype: 'init', model: 'claude-opus-5-5', session_id: message.session_id });
    q.emit(assistant([{ type: 'tool_use', id: 'todo', name: 'TodoWrite', input: { todos: [{ content: 'Check', status: 'in_progress' }] } }],
      { id: 'm1', usage: { input_tokens: 10, cache_read_input_tokens: 100, cache_creation_input_tokens: 5, output_tokens: 3 } }));
    q.emit({ ...toolResult('todo'), tool_use_result: { oldTodos: [], newTodos: [{ content: 'Check', status: 'in_progress', activeForm: 'Checking' }] } });
    q.emit(assistant([{ type: 'tool_use', id: 'send', name: 'mcp__harnesshub__messages_send', input: { body: 'starting' } }], { id: 'm2' }));
    q.emit(toolResult('send'));
    q.emit(assistant([{ type: 'tool_use', id: 'bash', name: 'Bash', input: { command: 'npm test', description: 'Run the tests' } }],
      { id: 'm3', usage: { input_tokens: 20, cache_read_input_tokens: 200, cache_creation_input_tokens: 0, output_tokens: 7 } }));
    decision = await q.options.canUseTool('Bash', { command: 'npm test', description: 'Run the tests' }, { signal: new AbortController().signal, toolUseID: 'bash' });
    q.emit(toolResult('bash'));
    q.emit(assistant([{ type: 'text', text: 'All tests pass.' }], { id: 'm4' }));
    q.emit(result({ result: 'All tests pass.' }));
  } });
  await runtime.start();
  const id = await runtime.open();
  const work = collect(runtime, 'work');
  const usage = collect(runtime, 'usage');
  const metrics = collect(runtime, 'metric-item');
  const lifecycle = [];
  runtime.on('native-turn-started', value => lifecycle.push(['started', value]));
  runtime.on('native-turn-completed', value => lifecycle.push(['completed', value]));
  runtime.on('approval', approval => {
    assert.equal(approval.kind, 'command');
    assert.deepEqual(approval.decisions, ['accept', 'acceptForSession', 'decline', 'cancel']);
    assert.equal(approval.review.summary, 'npm test');
    assert.equal(approval.review.description, 'Run the tests');
    assert.equal(approval.review.scope, runtime.options.workspace);
    assert.match(approval.review.fingerprint, /^[a-f0-9]{64}$/);
    assert.equal(approval.isCurrent(), true);
    assert.equal(approval.respond('accept'), true);
    assert.equal(approval.respond('accept'), false, 'answered once');
  });
  let submitted = false;
  const outcome = await runtime.prompt(id, 'run the tests', { onInputSubmitted: () => { submitted = true; } });
  assert.equal(submitted, true);
  assert.deepEqual(outcome, { status: 'completed', finalAnswer: true, answeredAfterSend: true });
  assert.deepEqual(decision, { behavior: 'allow', updatedInput: { command: 'npm test', description: 'Run the tests' } });
  assert.equal(lifecycle[0][0], 'started');
  assert.deepEqual(lifecycle.at(-1), ['completed', { threadId: id, turnId: lifecycle[0][1].turnId, status: 'completed' }]);
  assert.deepEqual(work.find(item => item.type === 'plan').plan, [{ text: 'Check', status: 'in_progress' }]);
  const bash = work.filter(item => item.item?.id === 'bash');
  assert.deepEqual(bash.map(item => [item.phase, item.item.kind, item.item.command, item.item.status]),
    [['started', 'command', 'npm test', 'running'], ['completed', 'command', 'npm test', 'completed']]);
  assert.deepEqual(metrics.filter(item => item.phase === 'completed').map(item => item.kind), ['other', 'hub', 'shell']);
  // The synthetic result carries no usage.output_tokens: the turn's result count is unknown, not 0.
  assert.deepEqual(usage, [{ threadId: id, turnId: lifecycle[0][1].turnId, turnOutputTokens: null, tokenUsage: {
    last: { inputTokens: 220, outputTokens: 7, cachedInputTokens: 200, cacheWriteInputTokens: 0, reasoningOutputTokens: null, totalTokens: 227 },
    total: { inputTokens: 335, outputTokens: 10, cachedInputTokens: 300, cacheWriteInputTokens: 5, reasoningOutputTokens: null, totalTokens: 345 },
    modelContextWindow: 200000 } }]);
  assert.equal(runtime.hasThreadHistory(id), true);
});

test('successful native task results update the plan across turns without accepting failed or helper calls', async () => {
  let phase = 0;
  const plans = [];
  const { runtime } = await runtimeWith({ onInput: async q => {
    const call = (id, name, input, output, error = false) => {
      q.emit(assistant([{ type: 'tool_use', id, name, input }], { id: `m-${id}` }));
      q.emit({ ...toolResult(id, { error }), tool_use_result: output });
    };
    if (phase++ === 0) {
      q.emit(assistant([{ type: 'tool_use', id: 'create', name: 'TaskCreate', input: { subject: 'FAKE requested title' } }]));
      await tick();
      assert.deepEqual(plans, [], 'calling a task tool does not prove that it succeeded');
      q.emit({ ...toolResult('create'), tool_use_result: { task: { id: '1', subject: 'FAKE native title' } } });
      call('update', 'TaskUpdate', { taskId: '1', status: 'completed' },
        { success: true, taskId: '1', updatedFields: ['status'], statusChange: { from: 'pending', to: 'in_progress' } });
      call('failed', 'TaskUpdate', { taskId: '1', status: 'completed' }, { success: false, taskId: '1', updatedFields: [] }, true);
      call('missing', 'TaskCreate', { subject: 'FAKE ignored' }, undefined);
      call('todo-failed', 'TodoWrite', { todos: [{ content: 'FAKE ignored', status: 'completed' }] },
        { newTodos: [{ content: 'FAKE ignored', status: 'completed' }] }, true);
      q.emit(assistant([{ type: 'tool_use', id: 'helper-plan', name: 'TaskCreate', input: { subject: 'FAKE helper' } }], { parent: 'helper' }));
      q.emit({ ...toolResult('helper-plan'), parent_tool_use_id: 'helper', tool_use_result: { task: { id: '2', subject: 'FAKE helper' } } });
    } else {
      call('read', 'TaskList', {}, { tasks: [{ id: '1', subject: 'FAKE native title', status: 'completed', blockedBy: [] }] });
    }
    q.emit(result());
  } });
  runtime.on('work', event => { if (event.type === 'plan') plans.push(event); });
  await runtime.start();
  const id = await runtime.open();
  await runtime.prompt(id, 'FAKE first turn');
  assert.deepEqual(plans.map(event => event.plan), [
    [{ text: 'FAKE native title', status: 'pending' }], [{ text: 'FAKE native title', status: 'in_progress' }],
  ]);
  await runtime.prompt(id, 'FAKE next turn');
  assert.deepEqual(plans.at(-1).plan, [{ text: 'FAKE native title', status: 'completed' }]);
  assert.ok(plans.every(event => event.threadId === id));
  await runtime.stop();
});

test('plan tool opt-in is version-scoped and task lists stay isolated between native sessions', async () => {
  for (const version of ['2.1.319', '2.1.318']) {
    const { runtime, sdk } = await runtimeWith({ init: { ...DEFAULT_INIT, claude_code_version: version } });
    await runtime.start();
    const first = await runtime.open();
    const second = await runtime.open();
    const envs = sdk.queries.slice(1).map(query => query.options.env);
    if (version === '2.1.319') {
      assert.deepEqual(envs.map(env => env.CLAUDE_CODE_TASK_LIST_ID), [first, second]);
      assert.ok(envs.every(env => env.CLAUDE_CODE_ENABLE_TODO_TOOLS === 'true'));
    } else {
      assert.ok(envs.every(env => env.CLAUDE_CODE_ENABLE_TODO_TOOLS === undefined));
    }
    await runtime.stop();
  }
});

test('declined, cancelled and unreviewable requests never allow the tool', async () => {
  const answers = [];
  const { runtime } = await runtimeWith({ onInput: async q => {
    const signal = new AbortController().signal;
    answers.push(await q.options.canUseTool('Bash', { command: 'rm -rf build' }, { signal, toolUseID: 'a' }));
    answers.push(await q.options.canUseTool('Bash', { command: 'make' }, { signal, toolUseID: 'b' }));
    answers.push(await q.options.canUseTool('NotebookEdit', { notebook_path: '/x.ipynb', new_source: 'b' }, { signal, toolUseID: 'c' }));
    answers.push(await q.options.canUseTool('Bash', { command: 'curl -H "Authorization: Bearer abc123" x' }, { signal, toolUseID: 'd' }));
    const abort = new AbortController();
    const pending = q.options.canUseTool('Bash', { command: 'sleep 1' }, { signal: abort.signal, toolUseID: 'e' });
    abort.abort();
    answers.push(await pending);
    q.emit(result());
  } });
  await runtime.start();
  const id = await runtime.open();
  const seen = [];
  runtime.on('approval', approval => {
    seen.push([approval.kind, approval.review?.summary ?? null, approval.reviewUnavailable ?? null]);
    if (approval.id === 'a') approval.respond('decline');
    else if (approval.id === 'b') approval.respond('cancel');
    else if (approval.id === 'c' || approval.id === 'd') approval.respond('decline');
  });
  await runtime.prompt(id, 'go');
  // The aborted request ends before any card is offered.
  assert.deepEqual(seen, [['command', 'rm -rf build', null], ['command', 'make', null], ['file_change', null, 'file_change'],
    ['command', null, 'inline_credentials']]);
  assert.deepEqual(answers.map(answer => [answer.behavior, answer.interrupt === true]),
    [['deny', false], ['deny', false], ['deny', false], ['deny', false], ['deny', false]]);
});

test('approvals without listeners are cancelled; outside a turn tools are denied without interrupting', async () => {
  let answer;
  const { runtime, sdk } = await runtimeWith({ onInput: async q => {
    answer = await q.options.canUseTool('Bash', { command: 'ls' }, { toolUseID: 'x' });
    q.emit(result());
  } });
  await runtime.start();
  const id = await runtime.open();
  await runtime.prompt(id, 'go');
  assert.equal(answer.behavior, 'deny');
  const late = await sdk.queries[1].options.canUseTool('Bash', { command: 'ls' }, { toolUseID: 'y' });
  assert.deepEqual([late.behavior, late.interrupt], ['deny', undefined]);
});

test('failed turns: temporary upstream failures are marked, sign-in failures reject, retries are reported', async () => {
  const scripts = [
    q => { q.emit({ type: 'system', subtype: 'api_retry', attempt: 1, max_retries: 10, retry_delay_ms: 1000, error_status: 529, error: 'overloaded' });
      q.emit(assistant([{ type: 'text', text: 'API Error' }], { error: 'overloaded' }));
      q.emit(result({ subtype: 'success', is_error: true, api_error_status: 529 })); },
    q => { q.emit(assistant([{ type: 'text', text: 'Invalid API key' }], { error: 'authentication_failed' }));
      q.emit(result({ is_error: true, api_error_status: 401 })); },
    q => { q.emit(result({ subtype: 'error_max_turns', is_error: true, errors: ['private text'] })); },
  ];
  const { runtime } = await runtimeWith({ onInput: async q => scripts.shift()(q) });
  await runtime.start();
  const id = await runtime.open();
  const errors = collect(runtime, 'turn-error');
  assert.deepEqual(await runtime.prompt(id, 'a'), { status: 'failed', upstreamFailure: { code: 'overloaded', httpStatusCode: 529 } });
  assert.deepEqual(errors.slice(0, 1), [{ threadId: id, willRetry: true, kind: 'limited' }]);
  await assert.rejects(runtime.prompt(id, 'b'), { code: 'CLAUDE_AUTH_REQUIRED' });
  assert.deepEqual(await runtime.prompt(id, 'c'), { status: 'failed' });
});

test('api_retry emits turn-recovered only after healthy assistant progress and never on error frames', async () => {
  const scripts = [
    q => {
      q.emit({ type: 'system', subtype: 'api_retry', attempt: 1, max_retries: 10, retry_delay_ms: 1000, error_status: 529, error: 'overloaded' });
      q.emit(assistant([{ type: 'text', text: 'API Error' }], { error: 'overloaded' }));
      q.emit(result({ subtype: 'success', is_error: true, api_error_status: 529 }));
    },
    q => {
      q.emit({ type: 'system', subtype: 'api_retry', attempt: 1, max_retries: 10, retry_delay_ms: 1000, error_status: 503, error: 'server_error' });
      q.emit(assistant([{ type: 'text', text: 'recovered answer' }]));
      q.emit(result());
    },
  ];
  const { runtime } = await runtimeWith({ onInput: async q => scripts.shift()(q) });
  await runtime.start();
  const id = await runtime.open();
  const recovered = collect(runtime, 'turn-recovered');
  assert.equal((await runtime.prompt(id, 'a')).status, 'failed');
  assert.deepEqual(recovered, [], 'error assistant frame must not emit turn-recovered');
  assert.equal((await runtime.prompt(id, 'b')).status, 'completed');
  assert.deepEqual(recovered.map(event => event.kind), ['reply']);
});

test('cancel interrupts the active turn and reports it interrupted', async () => {
  const { runtime } = await runtimeWith({ onInput: async q => {
    q.onInterrupt = () => q.emit(result({ subtype: 'error_during_execution', is_error: true }));
    q.emit(assistant([{ type: 'tool_use', id: 'long', name: 'Bash', input: { command: 'sleep 100' } }]));
  } });
  await runtime.start();
  const id = await runtime.open();
  const work = collect(runtime, 'work');
  const turn = runtime.prompt(id, 'wait');
  await tick(); await tick();
  assert.equal(await runtime.cancel(id), 'interrupted');
  assert.deepEqual(await turn, { status: 'interrupted' });
  assert.equal(work.at(-1).item.status, 'cancelled');
  assert.equal(await runtime.cancel(id), 'already_finished');
});

test('resume: a missing session is not_found, a stored one resumes with its usage as the baseline', async () => {
  const stored = '11111111-2222-4333-8444-555555555555';
  const messages = [
    { type: 'assistant', parent_tool_use_id: null, uuid: 'a', message: { id: 'm1', usage: { input_tokens: 1, cache_read_input_tokens: 0, cache_creation_input_tokens: 0, output_tokens: 1 } } },
    { type: 'assistant', parent_tool_use_id: null, uuid: 'b', message: { id: 'm1', usage: { input_tokens: 1, cache_read_input_tokens: 0, cache_creation_input_tokens: 0, output_tokens: 4 } } },
    { type: 'assistant', parent_tool_use_id: 'task', uuid: 'c', message: { id: 'sub', usage: { input_tokens: 50, output_tokens: 50 } } },
    { type: 'assistant', error: 'server_error', message: { id: 'error', usage: { input_tokens: 10, output_tokens: 10 } } },
  ];
  assert.deepEqual(sessionTotals(messages), { inputTokens: 1, outputTokens: 4, cachedInputTokens: 0, cacheWriteInputTokens: 0, reasoningOutputTokens: null, totalTokens: 5 });
  const { runtime, sdk } = await runtimeWith({ sessions: { [stored]: messages }, onInput: async q => {
    q.emit(assistant([{ type: 'text', text: 'ok' }], { id: 'm9', usage: { input_tokens: 2, output_tokens: 1 } }));
    q.emit(result());
  } });
  await runtime.start();
  await assert.rejects(runtime.open({ savedThreadId: '99999999-2222-4333-8444-555555555555' }), { notFound: true, requestRejected: true, code: 'CLAUDE_REQUEST_FAILED' });
  const id = await runtime.open({ savedThreadId: stored });
  assert.equal(id, stored);
  assert.equal(sdk.queries.at(-1).options.resume, stored);
  const insights = CLAUDE_HARNESS.createInsights({ source: 'claude' });
  insights.setMetadata(runtime.getMetadata(id));
  const restored = insights.block({ sessionUsage: true });
  assert.equal(restored.session_usage.output_tokens.value, 4);
  assert.equal(restored.context.used_tokens.value, 5);
  assert.equal(restored.usage, undefined);
  assert.equal(runtime.hasThreadHistory(id), true);
  const usage = collect(runtime, 'usage');
  await runtime.prompt(id, 'continue');
  assert.equal(usage[0].tokenUsage.total.totalTokens, 8);
  assert.equal(usage[0].tokenUsage.total.cachedInputTokens, null);

  const forked = await runtime.open({ forkThreadId: stored });
  assert.notEqual(forked, stored);
  assert.deepEqual([sdk.queries.at(-1).options.resume, sdk.queries.at(-1).options.forkSession, sdk.queries.at(-1).options.sessionId], [stored, true, forked]);
});

test('reconfigure replaces an unused session and resumes one with history', async () => {
  const { runtime, sdk } = await runtimeWith({ onInput: async q => q.emit(result()) });
  await runtime.start();
  const fresh = await runtime.open();
  const replaced = await runtime.reconfigure(fresh, { model: 'sonnet', reasoningEffort: null });
  assert.notEqual(replaced, fresh);
  assert.equal(sdk.queries[1].closed, true);
  await runtime.prompt(replaced, 'hello');
  // Resuming needs the stored session; the fake SDK learns it the way Claude would persist it.
  sdk.getSessionInfo = async id => ({ sessionId: id });
  const resumed = await runtime.reconfigure(replaced, { model: 'haiku', reasoningEffort: null });
  assert.equal(resumed, replaced);
  assert.equal(sdk.queries.at(-1).options.resume, replaced);
  assert.equal(sdk.queries.at(-1).options.model, 'haiku');
  assert.equal(sdk.queries.at(-1).options.thinking, undefined, 'a model without adaptive thinking keeps its own thinking mode');
  await assert.rejects(runtime.reconfigure(resumed, { model: null, reasoningEffort: null }, '/elsewhere'), { code: 'CLAUDE_UNSUPPORTED' });
});

test('a session process that dies fails its turn and is resumed for the next input', async () => {
  let first = true;
  const { runtime, sdk } = await runtimeWith({ onInput: async q => {
    if (first) { first = false; q.crash(); return; }
    q.emit(result());
  } });
  await runtime.start();
  const id = await runtime.open();
  await assert.rejects(runtime.prompt(id, 'one'), { code: 'PROCESS_EXIT' });
  assert.deepEqual(await runtime.prompt(id, 'two'), { status: 'completed' });
  assert.equal(sdk.queries.at(-1).options.resume, id);
});

test('close and stop end every session process', async () => {
  const { runtime, sdk } = await runtimeWith();
  await runtime.start();
  const a = await runtime.open();
  await runtime.open();
  await runtime.close(a);
  assert.equal(runtime.getMetadata(a), null);
  assert.equal(await runtime.stop(), 0);
  assert.ok(sdk.queries.every(query => query.closed));
});

test('projections keep display fields only', () => {
  assert.deepEqual(usageCounters({ input_tokens: 3, cache_read_input_tokens: 4, cache_creation_input_tokens: 5, output_tokens: 6 }),
    { inputTokens: 12, outputTokens: 6, cachedInputTokens: 4, cacheWriteInputTokens: 5, reasoningOutputTokens: null, totalTokens: 18 });
  assert.deepEqual(workItem('e', 'Edit', { file_path: '/a.txt', old_string: 'x\ny', new_string: 'z' }),
    { id: 'e', status: 'running', kind: 'edit', changes: [{ path: '/a.txt', change: 'modified', lines: { added: 1, removed: 2 } }], paths: ['/a.txt'] });
  assert.deepEqual(workItem('w', 'Write', { file_path: '/b', content: 'secret file text' }).changes[0].lines, { added: 1, removed: null });
  assert.ok(!JSON.stringify(workItem('w', 'Write', { file_path: '/b', content: 'secret file text' })).includes('secret'));
  assert.deepEqual(workItem('m', 'mcp__harnesshub__messages_send', { body: 'hello' }), { id: 'm', status: 'running', kind: 'tool', title: 'harnesshub.messages_send' });
  assert.equal(planOf({}), null);
});

test('message pictures go to Claude as image blocks next to the text; unsupported ones are dropped', async () => {
  const { runtime, sdk } = await runtimeWith({ onInput: async q => { q.emit(result()); } });
  assert.equal(runtime.acceptsImages, true);
  await runtime.start();
  const id = await runtime.open();
  const png = Buffer.from('FAKE-PNG-BYTES');
  await runtime.prompt(id, 'FAKE look at this', { images: [
    { bytes: png, mediaType: 'image/png' },
    { bytes: Buffer.from('FAKE-SVG'), mediaType: 'image/svg+xml' },
    { bytes: Buffer.alloc(0), mediaType: 'image/jpeg' },
  ] });
  const content = sdk.queries.at(-1).inputs.at(-1).message.content;
  assert.deepEqual(content, [{ type: 'text', text: 'FAKE look at this' },
    { type: 'image', source: { type: 'base64', media_type: 'image/png', data: png.toString('base64') } }]);
  await runtime.prompt(id, 'FAKE text only');
  assert.equal(sdk.queries.at(-1).inputs.at(-1).message.content, 'FAKE text only', 'without pictures the prompt stays plain text');
  await runtime.stop();
});

test('the result carries the SDK API duration and main-loop output count for throughput', async () => {
  const { runtime } = await runtimeWith({ onInput: async q => {
    q.emit(assistant([{ type: 'text', text: 'done' }], { id: 'm1', usage: { input_tokens: 10, output_tokens: 7 } }));
    q.emit(result({ duration_api_ms: 4000, usage: { input_tokens: 10, output_tokens: 7 }, result: 'done' }));
  } });
  await runtime.start();
  const id = await runtime.open();
  const usage = collect(runtime, 'usage');
  await runtime.prompt(id, 'hi');
  assert.equal(usage.at(-1).durationApiMs, 4000);
  assert.equal(usage.at(-1).resultOutputTokens, 7);
  assert.equal(usage.at(-1).tokenUsage.total.outputTokens, 7, 'the existing cumulative delta is unchanged');
});

test('main-thread assistant responses expose a namespaced request row; subagents do not', async () => {
  const { runtime } = await runtimeWith({ onInput: async q => {
    q.emit(assistant([{ type: 'text', text: 'done' }], { id: 'msg_api_1', model: 'claude-synthetic',
      timestamp: '2026-12-10T11:00:00.000Z',
      usage: { input_tokens: 10, cache_read_input_tokens: 2, cache_creation_input_tokens: 1, output_tokens: 7 } }));
    q.emit(assistant([{ type: 'text', text: 'subagent answer' }], { id: 'msg_subagent', parent: 'helper',
      usage: { input_tokens: 50, output_tokens: 50 } }));
    q.emit(result({ usage: { input_tokens: 10, output_tokens: 7 }, result: 'done' }));
  } });
  await runtime.start();
  const id = await runtime.open();
  const requests = collect(runtime, 'request-usage');
  await runtime.prompt(id, 'hi');
  assert.equal(requests.length, 1, 'one main-thread response, no subagent row');
  assert.equal(requests[0].nativeRequestId, 'msg_api_1');
  assert.equal(requests[0].source, 'claude.sdk.assistant_message');
  assert.equal(requests[0].status, 'succeeded');
  assert.equal(requests[0].model.model_id, 'claude-synthetic');
  assert.equal(requests[0].counters.input, 13);
  assert.equal(requests[0].counters.cached, 2);
  assert.equal(requests[0].counters.written, 1);
  assert.equal(requests[0].occurredAt, null, 'no request clock is invented from a display timestamp');
  assert.equal(JSON.stringify(requests[0]).includes('subagent answer'), false);
  await runtime.stop();
});

test('request counters keep missing fields unknown, real zeros real, and only a stop pairs the time', async () => {
  const { runtime } = await runtimeWith({ onInput: async q => {
    q.emit(streamEvent({ type: 'message_start', message: { id: 'msg_missing', model: 'claude-synthetic' } }));
    q.emit(assistant([{ type: 'text', text: 'missing cache' }], { id: 'msg_missing',
      usage: { input_tokens: 10, output_tokens: 7 } }));
    q.emit(streamEvent({ type: 'message_stop' }));
    q.emit(assistant([{ type: 'text', text: 'explicit zero' }], { id: 'msg_zero',
      usage: { input_tokens: 10, cache_read_input_tokens: 0, cache_creation_input_tokens: 0, output_tokens: 0 } }));
    q.emit(assistant([{ type: 'text', text: 'synthetic error' }], { id: 'msg_error', error: 'overloaded',
      usage: { input_tokens: 99, output_tokens: 99 } }));
    q.emit(result({ usage: { input_tokens: 10, output_tokens: 7 }, result: 'done' }));
  } });
  await runtime.start();
  const id = await runtime.open();
  const requests = collect(runtime, 'request-usage');
  await runtime.prompt(id, 'hi');

  const missing = requests.filter(item => item.nativeRequestId === 'msg_missing');
  assert.equal(missing.length, 2, 'the assistant frame and its stop update the same request');
  assert.equal(missing[0].occurredAt, null);
  assert.ok(missing[1].occurredAt, 'message_stop is the observed native termination');
  assert.equal(missing[1].counters.input, null, 'cache fields are unknown, not zero');
  assert.equal(missing[1].counters.cached, null);
  assert.equal(missing[1].counters.written, null);
  assert.equal(missing[1].counters.output, 7);

  const zero = requests.find(item => item.nativeRequestId === 'msg_zero');
  assert.equal(zero.counters.input, 10);
  assert.equal(zero.counters.cached, 0);
  assert.equal(zero.counters.written, 0);
  assert.equal(zero.counters.output, 0);
  assert.equal(requests.some(item => item.nativeRequestId === 'msg_error'), false,
    'a synthetic SDK error frame is not a provider response');
  await runtime.stop();
});

test('a repeated message_stop does not move the first observed request time', async () => {
  const { runtime } = await runtimeWith({ onInput: async q => {
    q.emit(streamEvent({ type: 'message_start', message: { id: 'msg_repeat', model: 'claude-synthetic' } }));
    q.emit(assistant([{ type: 'text', text: 'first' }], { id: 'msg_repeat',
      usage: { input_tokens: 10, cache_read_input_tokens: 1, cache_creation_input_tokens: 1, output_tokens: 5 } }));
    q.emit(streamEvent({ type: 'message_stop' }));
    await new Promise(resolve => setTimeout(resolve, 60));
    q.emit(streamEvent({ type: 'message_start', message: { id: 'msg_repeat', model: 'claude-synthetic' } }));
    q.emit(assistant([{ type: 'text', text: 'second' }], { id: 'msg_repeat',
      usage: { input_tokens: 10, cache_read_input_tokens: 1, cache_creation_input_tokens: 1, output_tokens: 6 } }));
    q.emit(streamEvent({ type: 'message_stop' }));
    q.emit(result({ usage: { input_tokens: 10, output_tokens: 6 }, result: 'done' }));
  } });
  await runtime.start();
  const id = await runtime.open();
  const requests = collect(runtime, 'request-usage');
  await runtime.prompt(id, 'hi');
  const rows = requests.filter(item => item.nativeRequestId === 'msg_repeat');
  const stops = rows.map(item => item.occurredAt).filter(Boolean);
  assert.ok(stops.length >= 1);
  assert.equal(new Set(stops).size, 1, 'the first stop time is never replaced');
  assert.equal(rows.some(item => item.occurredAt && item.counters.output === 6), true,
    'the later snapshot keeps the first stop time');
  await runtime.stop();
});

test('turnOutputTokens sums only our own results, once each, and is unknown when one lacks a count', async () => {
  const { runtime } = await runtimeWith({ onInput: async q => {
    q.emit(assistant([{ type: 'text', text: 'done' }], { id: 'm1', usage: { input_tokens: 10, output_tokens: 7 } }));
    q.emit(result({ usage: { input_tokens: 10, output_tokens: 7 }, result: 'done' }));
  } });
  await runtime.start();
  const id = await runtime.open();
  const usage = collect(runtime, 'usage');
  await runtime.prompt(id, 'hi');
  assert.equal(usage.at(-1).turnOutputTokens, 7);
  await runtime.prompt(id, 'again');
  assert.equal(usage.at(-1).turnOutputTokens, 7, 'a new turn starts its own sum');
  await runtime.stop();

  const missing = await runtimeWith({ onInput: async q => { q.emit(result({ result: 'done' })); } });
  await missing.runtime.start();
  const other = await missing.runtime.open();
  const events = collect(missing.runtime, 'usage');
  await missing.runtime.prompt(other, 'hi');
  assert.equal(events.at(-1).turnOutputTokens, null, 'a result without usage must not count as zero');
  await missing.runtime.stop();
});

test('the Claude descriptor publishes a turn_wall sample from result tokens', t => {
  let now = 1000;
  t.mock.method(performance, 'now', () => now);
  const insights = CLAUDE_HARNESS.createInsights({ source: CLAUDE_HARNESS.insightsSource });
  insights.startTurn();
  insights.beginNativeTurn({ turnId: 't' });
  insights.setUsage({ turnId: 't', turnOutputTokens: 1200, durationApiMs: 999,
    tokenUsage: { total: { inputTokens: 1, outputTokens: 99999, cachedInputTokens: 0, cacheWriteInputTokens: 0, totalTokens: 1 }, last: null } });
  now = 5000;
  insights.endTurn();
  const sample = insights.block({ outputThroughput: true }).output_throughput;
  assert.equal(sample.elapsed_ms.value, 4000);
  assert.equal(sample.timing_basis, 'turn_wall');
  assert.equal(sample.token_basis, 'main_loop_output');
  assert.equal(sample.output_tokens.value, 1200);
  assert.equal(sample.output_tokens.source, 'claude.sdk.result.usage.output_tokens');
});

test('attachment_read_roots reaches the local attachment MCP environment', async () => {
  const extra = path.join(os.tmpdir(), 'claude-attachment-extra');
  const { runtime, sdk } = await runtimeWith({}, { attachmentReadRoots: [extra] });
  await runtime.start();
  await runtime.open({ attachment: { projectId: '00000000-0000-4000-8000-000000000001',
    membershipId: '00000000-0000-4000-8000-000000000002' } });
  const options = sdk.queries[1].options;
  assert.equal(options.mcpServers.harnesshub_local.env.HARNESSHUB_READ_ROOTS, JSON.stringify([extra]));
  assert.equal(options.mcpServers.harnesshub_local.env.HARNESSHUB_PROJECT_ID, '00000000-0000-4000-8000-000000000001');
  assert.equal(options.mcpServers.harnesshub_local.env.HARNESSHUB_MEMBERSHIP_ID, '00000000-0000-4000-8000-000000000002');
});
