// Opt-in native protocol probe: fake loopback model, disposable HOME, no credentials or Hub.
import { createServer } from 'node:http';
import { spawn } from 'node:child_process';
import { mkdtemp, readdir, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { AcpPeer } from '../../src/native/peer.mjs';
import { DatabaseSync } from 'node:sqlite';
import { AntigravityBackground } from '../../src/native/background.mjs';

const executable = process.argv[2];
const childPermissionProbe = process.argv.includes('--child-permission');
const childReadProbe = process.argv.includes('--child-read');
if (!executable) throw new Error('Expected agy executable');
const home = await mkdtemp(path.join(tmpdir(), 'hh-agy-background-native-'));
const fixtureFile = path.join(home, 'synthetic.txt');
await writeFile(fixtureFile, 'Synthetic read-only fixture.\n');
const command = `python3 -c "import time; time.sleep(2); print('synthetic finished')"`;
const failureCommand = `python3 -c "import time; time.sleep(2); raise SystemExit(7)"`;
const killedCommand = `python3 -c "import time; time.sleep(20); print('synthetic long command')"`;
const allowedCommands = new Set([command, failureCommand, killedCommand]);
const uuid = /\b[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\b/ig;
const evidence = { realModelRequests: 0, credentialsCopied: false, requests: 0, stages: [], permissions: [] };
let stage = null, child, peer, rootSession, observer;
const observedCalls = new Map();
const projectedBackground = [];
const safe = value => JSON.parse(JSON.stringify(value).replaceAll(home, '<temp>'));
const shape = value => value === null ? 'null' : Array.isArray(value) ? value.map(shape)
  : typeof value === 'object' ? Object.fromEntries(Object.entries(value).map(([key, item]) => [key, shape(item)])) : typeof value;
const schemaNames = body => (body.tools ?? []).flatMap(tool => tool.functionDeclarations ?? tool.function_declarations ?? [])
  .map(tool => tool.name);
const respond = (response, payload, stream) => {
  response.writeHead(200, { 'content-type': stream ? 'text/event-stream' : 'application/json' });
  response.end(stream ? `data: ${JSON.stringify(payload)}\n\n` : JSON.stringify(payload));
};
const modelPayload = parts => ({ candidates: [{ content: { role: 'model', parts }, finishReason: 'STOP' }],
  usageMetadata: { promptTokenCount: 1, candidatesTokenCount: 1, totalTokenCount: 2 } });
const server = createServer(async (request, response) => {
  if (request.method !== 'POST') return respond(response, { models: [] }, false);
  let bytes = '';
  for await (const chunk of request) bytes += chunk;
  let body;
  try { body = JSON.parse(bytes); } catch { response.writeHead(400).end(); return; }
  evidence.requests++;
  const names = schemaNames(body);
  const parent = names.includes('invoke_subagent');
  // Only fake-generated tool outputs from this disposable instance enter evidence.
  const results = (body.contents ?? []).flatMap(content => content.parts ?? [])
    .filter(part => part.functionResponse).map(part => part.functionResponse);
  for (const result of results) {
    const encoded = JSON.stringify(result);
    const key = encoded.replaceAll(home, '<temp>');
    if (!stage.resultKeys.has(key)) {
      stage.resultKeys.add(key);
      stage.results.push(safe(result));
      stage.ids.push(...(encoded.match(uuid) ?? []));
    }
  }
  if (!parent && stage.kind === 'subagent') await delay(childPermissionProbe || childReadProbe ? 300 : 2000);
  if ((childPermissionProbe || childReadProbe) && !parent && stage.kind === 'subagent' && !stage.childInvoked) {
    stage.childInvoked = true;
    respond(response, modelPayload([{ functionCall: childReadProbe ? { name: 'read_file', args: { Path: fixtureFile } }
      : { name: 'run_command', args: { CommandLine: command, WaitMsBeforeAsync: 500, toolSummary: 'Synthetic child command' } } }]), request.url.includes('streamGenerateContent'));
    return;
  }
  if (parent && !stage.invoked) {
    stage.invoked = true;
    respond(response, modelPayload([{ functionCall: { name: stage.tool, args: stage.args } }]), request.url.includes('streamGenerateContent'));
  } else respond(response, modelPayload([{ text: 'Synthetic complete.' }]), request.url.includes('streamGenerateContent'));
});
await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
const base = `http://127.0.0.1:${server.address().port}`;
try {
  child = spawn(executable, ['acp', '--stdio', '--disable-telemetry', '--gemini-dir', path.join(home, '.gemini'),
    '--app-data-dir', 'antigravity-cli', '--cloud_code_endpoint', base, '--log-file', path.join(home, 'agy.log')], {
    cwd: home, env: { HOME: home, PATH: process.env.PATH, GEMINI_API_KEY: 'synthetic-loopback-key',
      GOOGLE_GEMINI_BASE_URL: base, NO_PROXY: '127.0.0.1,localhost', HTTP_PROXY: 'http://127.0.0.1:9', HTTPS_PROXY: 'http://127.0.0.1:9' },
    stdio: ['pipe', 'pipe', 'pipe'],
  });
  child.stderr.resume();
  peer = new AcpPeer(child.stdout, child.stdin);
  child.on('exit', () => peer.close());
  peer.on('notification', frame => {
    if (!stage) return;
    const update = frame.params?.update;
    if (observer && ['tool_call', 'tool_call_update'].includes(update?.sessionUpdate)) {
      let known = observedCalls.get(update.toolCallId);
      if (!known) {
        known = { turn: stage.origin, call: { id: update.toolCallId } };
        observedCalls.set(update.toolCallId, known);
      }
      Object.assign(known.call, Object.fromEntries(['kind', 'title', 'rawInput'].filter(key => key in update).map(key => [key, update[key]])));
      known.call.terminal = ['completed', 'failed', 'cancelled'].includes(update.status);
      known.call.status = update.status;
      observer.observe(known.turn, known.call);
    }
    if (['agent_thought_chunk', 'agent_message_chunk', 'user_message_chunk'].includes(update?.sessionUpdate)) {
      stage.notifications.push({ method: frame.method, update: update.sessionUpdate,
        afterPrompt: stage.promptEnded, session: frame.params?.sessionId === rootSession ? 'parent' : 'other' });
      return;
    }
    if (['tool_call', 'tool_call_update'].includes(update?.sessionUpdate)) {
      stage.notifications.push({ method: frame.method, update: update.sessionUpdate, status: update.status,
        kind: update.kind, toolCallId: update.toolCallId, name: update.name, afterPrompt: stage.promptEnded, session: frame.params?.sessionId === rootSession ? 'parent' : 'other',
        shape: shape(update), content: safe(update.content ?? []), rawOutput: safe(update.rawOutput ?? null) });
    } else stage.notifications.push({ method: frame.method, update: update?.sessionUpdate,
      afterPrompt: stage.promptEnded, session: frame.params?.sessionId === rootSession ? 'parent' : 'other', shape: shape(frame.params) });
  });
  peer.on('request', (frame, respond) => {
    const call = frame.params?.toolCall;
    const active = peer.activePrompt(frame.params?.sessionId)?.active === true;
    const allow = active && frame.method === 'session/request_permission' && allowedCommands.has(call?.rawInput?.CommandLine);
    const option = frame.params?.options?.find(item => item.kind === (allow ? 'allow_once' : 'reject_once'));
    evidence.permissions.push({ method: frame.method, allowed: allow, activePrompt: active,
      session: frame.params?.sessionId === rootSession ? 'parent' : 'other',
      sessionId: frame.params?.sessionId, kind: call?.kind, shape: shape(frame.params) });
    respond({ outcome: option ? { outcome: 'selected', optionId: option.optionId } : { outcome: 'cancelled' } });
  });
  const init = await peer.request('initialize', { protocolVersion: 1, clientInfo: { name: 'hh-background-probe', version: '1' }, clientCapabilities: {} });
  evidence.version = init.agentInfo?.version;
  evidence.capabilityShape = shape(init.agentCapabilities);
  await peer.request('authenticate', { methodId: 'gemini-api-key', _meta: { apiKey: 'synthetic-loopback-key' } });
  const session = await peer.request('session/new', { cwd: home, mcpServers: [] });
  rootSession = session.sessionId;
  observer = new AntigravityBackground({ home, threadId: rootSession, isCurrent: () => true, pollMs: 100,
    emit: event => projectedBackground.push({ id: event.id, turnId: event.turnId, afterTurn: event.afterTurn,
      kind: event.task.kind, status: event.task.status, exitCode: event.task.exitCode, operation: event.task.operation,
      resultLength: typeof event.task.result === 'string' ? event.task.result.length : undefined }) });
  observer.configure(true);
  evidence.sessionShape = shape(session);
  const snapshot = async () => {
    const base = path.join(home, '.gemini', 'antigravity-cli', 'brain', rootSession, '.system_generated');
    const subagents = [];
    for (const name of await readdir(path.join(base, 'subagents')).catch(() => [])) {
      if (!name.endsWith('.json')) continue;
      const value = JSON.parse(await readFile(path.join(base, 'subagents', name), 'utf8'));
      subagents.push({ ...value, workspaceUris: value.workspaceUris?.map(uri => uri.replace(home, '<temp>')) });
    }
    const tasks = [];
    for (const name of await readdir(path.join(base, 'tasks')).catch(() => [])) {
      const text = await readFile(path.join(base, 'tasks', name), 'utf8');
      tasks.push({ name, text: text.replaceAll(home, '<temp>') });
    }
    const transcript = (await readFile(path.join(base, 'logs', 'transcript_full.jsonl'), 'utf8').catch(() => '')).trim().split('\n')
      .map(line => { try { return JSON.parse(line); } catch { return null; } }).filter(Boolean);
    return { subagents, tasks, transcript: transcript.map(row => ({ idx: row.step_index, source: row.source, type: row.type,
      status: row.status, content: [2,24].includes(row.step_index) ? safe(row.content ?? null) : undefined,
      toolNames: row.tool_calls?.map(tool => tool.name) })) };
  };
  const run = async (kind, tool, args, settleMs = 0) => {
    stage = { kind, tool, args, results: [], ids: [], notifications: [], resultKeys: new Set(), promptEnded: false,
      origin: { id: kind, active: true } };
    await observer.beginTurn(stage.origin);
    const result = await peer.request('session/prompt', { sessionId: rootSession,
      prompt: [{ type: 'text', text: 'Synthetic protocol verification only.' }] }, 15000);
    stage.promptEnded = true;
    stage.origin.active = false;
    await observer.refresh();
    stage.stopReason = result.stopReason;
    stage.afterPromptSnapshot = await snapshot();
    if (settleMs) await delay(settleMs);
    await observer.refresh();
    stage.afterSettleSnapshot = await snapshot();
    const { resultKeys, args: omitted, ...record } = stage;
    record.ids = [...new Set(record.ids)];
    evidence.stages.push(record);
    return record;
  };
  const commandRun = await run('command-start', 'run_command', { CommandLine: command,
    WaitMsBeforeAsync: 500, toolSummary: 'Synthetic background command' });
  await run('command-list-running', 'manage_task', { Action: 'list' });
  const taskId = commandRun.results.find(result => result.name === 'run_command')?.response?.output?.match(/task id: ([0-9a-f-]+\/task-\d+)/i)?.[1];
  if (taskId) await run('command-status-running', 'manage_task', { Action: 'status', TaskId: taskId }, 2500);
  else await delay(2500);
  await run('command-list-ended', 'manage_task', { Action: 'list' });
  if (taskId) await run('command-status-ended', 'manage_task', { Action: 'status', TaskId: taskId });
  await run('subagent', 'invoke_subagent', { TypeName: 'research', Role: 'Synthetic Researcher', Model: 'inherit', Workspace: 'inherit',
    Prompt: 'Synthetic protocol test. Reply complete without using tools or modifying files.' }, 2500);
  await run('subagent-list', 'manage_subagents', { Action: 'list' });
  const currentAgents = (await snapshot()).subagents;
  if (currentAgents[0]?.conversationId) await run('subagent-kill', 'manage_subagents', { Action: 'kill', ConversationIds: [currentAgents[0].conversationId] });
  await run('command-failure', 'run_command', { CommandLine: failureCommand, WaitMsBeforeAsync: 500,
    toolSummary: 'Synthetic failing command' }, 2500);
  const killed = await run('command-kill-start', 'run_command', { CommandLine: killedCommand, WaitMsBeforeAsync: 500,
    toolSummary: 'Synthetic long command' });
  const killedTaskId = killed.results.filter(result => result.name === 'run_command').at(-1)?.response?.output?.match(/task id: ([0-9a-f-]+\/task-\d+)/i)?.[1];
  if (killedTaskId) await run('command-kill', 'manage_task', { Action: 'kill', TaskId: killedTaskId }, 200);
  try { evidence.sessionList = safe(await peer.request('session/list', {}, 3000)); }
  catch (error) { evidence.sessionListError = { code: error.code }; }
  evidence.conversationFiles = (await readdir(path.join(home, '.gemini', 'antigravity-cli', 'conversations'))).filter(file => file.endsWith('.db')).length;
  const brain = path.join(home, '.gemini', 'antigravity-cli', 'brain');
  evidence.nativeFiles = [];
  const walkFiles = async (dir, depth = 0) => {
    if (depth > 5) return;
    for (const entry of await readdir(dir, { withFileTypes: true }).catch(() => [])) {
      const file = path.join(dir, entry.name);
      if (entry.isDirectory()) await walkFiles(file, depth + 1);
      else if (entry.isFile()) {
        const result = { path: file.replace(home, '<temp>') };
        if (entry.name.endsWith('.json') || entry.name.endsWith('.jsonl')) {
          const text = await readFile(file, 'utf8');
          result.lines = text.trim().split('\n').length;
          try { result.shape = shape(JSON.parse(text)); }
          catch { result.rowShapes = text.trim().split('\n').slice(0, 12).map(line => { try { return shape(JSON.parse(line)); } catch { return 'non-json'; } }); }
        }
        evidence.nativeFiles.push(result);
      }
    }
  };
  await walkFiles(brain);
  const db = new DatabaseSync(path.join(home, '.gemini', 'antigravity-cli', 'conversations', rootSession + '.db'), { readOnly: true });
  evidence.sql = { schema: db.prepare("select name,sql from sqlite_master where type='table'").all() };
  const inspectBlob = value => {
    if (!value) return null;
    const bytes = Buffer.from(value);
    const first = bytes.subarray(0, 8).toString('hex');
    let jsonShape = null;
    try { jsonShape = shape(JSON.parse(bytes.toString('utf8'))); } catch { /* binary */ }
    return { bytes: bytes.length, first, jsonShape };
  };
  evidence.sql.steps = db.prepare('select idx,step_type,status,step_format,metadata,step_payload from steps').all()
    .filter(row => ![14,15].includes(row.step_type)).map(row => ({ idx: row.idx, type: row.step_type, status: row.status,
      format: row.step_format, metadata: inspectBlob(row.metadata), payload: inspectBlob(row.step_payload),
      uuidStrings: [...new Set(Buffer.from(row.step_payload).toString('latin1').match(uuid) ?? [])] }));
  for (const table of ['executor_metadata', 'trajectory_metadata_blob']) {
    evidence.sql[table] = db.prepare(`select * from ${table}`).all().map(row => ({ ...row, data: inspectBlob(row.data) }));
  }
  db.close();
  evidence.messages = [];
  for (const name of await readdir(path.join(brain, rootSession, '.system_generated/messages'))) {
    if (name === 'read.json' || !name.endsWith('.json')) continue;
    const value = JSON.parse(await readFile(path.join(brain, rootSession, '.system_generated/messages', name), 'utf8'));
    evidence.messages.push(safe({ ...value, sourceMetadata: value.sourceMetadata ? shape(value.sourceMetadata) : null }));
  }
  evidence.childMessages = [];
  for (const subagent of currentAgents) {
    for (const name of await readdir(path.join(brain, subagent.conversationId, '.system_generated/messages')).catch(() => [])) {
      if (name === 'read.json' || !name.endsWith('.json')) continue;
      const value = JSON.parse(await readFile(path.join(brain, subagent.conversationId, '.system_generated/messages', name), 'utf8'));
      const source = value.sourceMetadata?.tool;
      evidence.childMessages.push(safe({ id: value.id, sender: value.sender, recipient: value.recipient, timestamp: value.timestamp,
        sourceMetadata: source ? { tool: { conversationId: source.conversationId, stepIndex: source.stepIndex,
          toolCall: { id: source.toolCall?.id, name: source.toolCall?.name, argumentKeys: Object.keys(JSON.parse(source.toolCall?.argumentsJson ?? '{}')) } } } : null }));
    }
  }
  console.log(JSON.stringify({ ...evidence, projectedBackground, stages: evidence.stages.map(record => ({ ...record,
    results: record.results.filter(result => result.name === record.tool).slice(-1),
    notifications: record.notifications.filter(event => ['tool_call', 'tool_call_update'].includes(event.update) || event.afterPrompt) })) }, null, 2));
} finally {
  observer?.close();
  peer?.close();
  child?.kill('SIGTERM');
  await new Promise(resolve => server.close(resolve));
  await delay(200);
  await rm(home, { recursive: true, force: true });
}
