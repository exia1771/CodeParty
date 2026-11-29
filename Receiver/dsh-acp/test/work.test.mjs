import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, readdir, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { createConnector } from '../src/connector.mjs';
import { Store } from '../src/store.mjs';
import { AcpWorkAdapter } from '../src/work-activity.mjs';
import { WorkLog } from '../../common/work-log.mjs';

// receivers.work for DSH / ACP. The synthetic agent below speaks the DSH 0.2.1-rc.2 shapes
// (every tool kind "other", tool name as title, arguments as rawInput, todo_write as its
// plan) plus a standard ACP `plan` and `diff` content. All text is fixed fake text.
const projectId = '11111111-1111-4111-8111-111111111111';
const agentId = '22222222-2222-4222-8222-222222222222';
const memberships = ['33333333-3333-4333-8333-333333333333', '33333333-3333-4333-8333-333333333334'];
const hubId = '44444444-4444-4444-8444-444444444444';
const connectorId = '66666666-6666-4666-8666-666666666666';
const eventIds = ['55555555-5555-4555-8555-555555555551', '55555555-5555-4555-8555-555555555552'];
const FAKE_TOKEN = 'FAKE-WORK-TOKEN-VALUE-77';
const THOUGHT = 'FAKE-THOUGHT-甲';
const SLEEP = ms => new Promise(resolve => setTimeout(resolve, ms));
// These native snapshot integration fixtures use Socket(fd: 3), like the existing
// private-channel tests. Node's inherited duplex pipe cannot be opened this way
// on native Windows; the ACP child exits before initialize. Run them in Linux/WSL.
const nativeSnapshotTest = { skip: process.platform === 'win32'
  ? 'Native Socket(fd3) duplex fixture requires Unix pipes; covered by Linux/WSL.' : false };

const AGENT = `#!${process.execPath}
import { createInterface } from 'node:readline';
import { readFileSync, writeFileSync } from 'node:fs';
import { Socket } from 'node:net';
const out = frame => process.stdout.write(JSON.stringify({ jsonrpc: '2.0', ...frame }) + '\\n');
const send = (id, result) => out({ id, result });
const plan = JSON.parse(process.env.WORK_PLAN || '[]');
const bump = file => { let n = 0; try { n = Number(readFileSync(file, 'utf8')); } catch {} writeFileSync(file, String(n + 1)); return n; };
let control;
if (process.env.JOB_SNAPSHOT) {
  control = new Socket({ fd: 3, readable: true, writable: true });
  createInterface({ input: control }).on('line', line => {
    const r = JSON.parse(line);
    const result = r.operation === 'background_job_snapshot'
      ? { sessionId: r.sessionId, jobs: r.jobIds.map(jobId => ({ sessionId: r.sessionId, jobId,
        kind: jobId.startsWith('sub-') ? 'subagent' : 'bash', status: 'completed', ...(jobId.startsWith('sub-') ? {} : { exitCode: 0 }) })) }
      : { sessionId: r.sessionId, cursor: 0, turn: null, seq: null, time: null, code: null, status: null };
    control.write(JSON.stringify({ id: r.id, result }) + '\\n');
  });
}
const lines = createInterface({ input: process.stdin });
lines.on('line', line => {
  const f = JSON.parse(line);
  if (f.method === 'initialize') send(f.id, { protocolVersion: 1, agentCapabilities: { mcpCapabilities: { http: true }, sessionCapabilities: { resume: {}, close: {} } }, agentInfo: { name: 'deepseek-harness-acp', version: '0.0.1' } });
  else if (f.method === 'session/new') send(f.id, { sessionId: 'sess-' + (bump(process.env.SESSION_COUNTER) + 1) });
  else if (f.method === 'session/resume' && process.env.RESUME_FAILS) out({ id: f.id, error: { code: -32002, message: 'fixed: no such session' } });
  else if (f.method === 'session/resume' || f.method === 'session/close') send(f.id, {});
  else if (f.method === 'session/prompt') {
    if (f.params.prompt[0]?.text?.startsWith('刚才收到的定向协作消息')) {
      bump(process.env.HANDOFF_COUNTER);
      send(f.id, { stopReason: 'end_turn' });
      return;
    }
    if (f.params.prompt[0]?.text?.startsWith('继续当前任务清单')) {
      bump(process.env.CONTINUATION_COUNTER);
      send(f.id, { stopReason: 'end_turn' });
      return;
    }
    const n = bump(process.env.PROMPT_COUNTER);
    for (const update of plan[n % plan.length] ?? []) {
      if (update.backgroundJob) {
        const { delayMs = 0, ...job } = update.backgroundJob;
        const emit = () => out({ method: '_harnesshub/background_job', params: { sessionId: f.params.sessionId, ...job } });
        if (delayMs) setTimeout(emit, delayMs); else emit();
      } else out({ method: 'session/update', params: { sessionId: f.params.sessionId, update } });
    }
    setTimeout(() => send(f.id, { stopReason: process.env.STOP_REASON || 'end_turn' }), 30);
  }
});
lines.on('close', () => { control?.destroy(); process.exit(0); });
`;

const dshTurn = [
  { sessionUpdate: 'tool_call', toolCallId: 'early', title: 'bash', kind: 'other', status: 'in_progress', rawInput: { command: 'echo before-plan', description: 'before plan' } },
  { sessionUpdate: 'tool_call_update', toolCallId: 'early', status: 'completed', content: [{ type: 'content', content: { type: 'text', text: 'FAKE-OUTPUT' } }] },
  { sessionUpdate: 'tool_call', toolCallId: 'todo-1', title: 'todo_write', kind: 'other', status: 'in_progress',
    rawInput: { todos: [{ content: 'Inspect files', status: 'in_progress' }, { content: 'Fix bug', status: 'pending' }] } },
  { sessionUpdate: 'tool_call_update', toolCallId: 'todo-1', status: 'completed', content: [] },
  { sessionUpdate: 'agent_thought_chunk', messageId: 'm1', content: { type: 'text', text: `${THOUGHT} uses ${FAKE_TOKEN}` } },
  { sessionUpdate: 'agent_thought_chunk', messageId: 'm1', content: { type: 'text', text: ' and continues' } },
  { sessionUpdate: 'tool_call', toolCallId: 'sh-1', title: 'bash', kind: 'other', status: 'in_progress',
    rawInput: { command: `curl --token ${FAKE_TOKEN} http://x`, description: 'Fetch status', workdir: '/tmp' } },
  { sessionUpdate: 'tool_call_update', toolCallId: 'sh-1', status: 'failed', content: [{ type: 'content', content: { type: 'text', text: 'FAKE-OUTPUT' } }] },
  { sessionUpdate: 'tool_call', toolCallId: 'grep-1', title: 'grep', kind: 'other', status: 'in_progress', rawInput: { pattern: 'needle', path: 'src' } },
  { sessionUpdate: 'tool_call_update', toolCallId: 'grep-1', status: 'completed' },
  { sessionUpdate: 'tool_call', toolCallId: 'todo-2', title: 'todo_write', kind: 'other', status: 'in_progress',
    rawInput: { todos: [{ content: 'Inspect files', status: 'completed' }, { content: 'Fix bug', status: 'in_progress' }] } },
  { sessionUpdate: 'tool_call_update', toolCallId: 'todo-2', status: 'completed' },
  { sessionUpdate: 'tool_call', toolCallId: 'edit-1', title: 'edit', kind: 'other', status: 'in_progress',
    rawInput: { file_path: 'src/app.js', old_string: 'a\nb\n', new_string: 'a\nB\nc\n' } },
  { sessionUpdate: 'tool_call_update', toolCallId: 'edit-1', status: 'completed' },
  { sessionUpdate: 'tool_call', toolCallId: 'create-1', title: 'str_replace_editor', kind: 'other', status: 'in_progress',
    rawInput: { command: 'create', path: 'src/new.js', file_text: 'x\ny\nz\n' } },
  { sessionUpdate: 'tool_call_update', toolCallId: 'create-1', status: 'completed' },
  { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: 'FAKE-ANSWER' } },
];
const acpTurn = [
  { sessionUpdate: 'plan', entries: [{ content: 'Write docs', priority: 'high', status: 'in_progress' }] },
  { sessionUpdate: 'tool_call', toolCallId: 'diff-1', title: 'Edit README', kind: 'edit', status: 'pending',
    content: [{ type: 'diff', path: 'README.md', oldText: 'one\ntwo\n', newText: 'one\n2\nthree\n' }] },
  { sessionUpdate: 'tool_call_update', toolCallId: 'diff-1', status: 'completed' },
];

async function harness({ entries, showThoughts = true, plan = [dshTurn], dir: reuse = null, resumeFails = false,
  stopReason = 'end_turn', hasInteraction = false, handoff = false, replied = true, nativeSnapshot = false } = {}) {
  const dir = reuse ?? await mkdtemp(path.join(tmpdir(), 'dsh-work-'));
  const agent = path.join(dir, 'agent.mjs');
  await writeFile(agent, AGENT, { mode: 0o700 });
  if (nativeSnapshot) await writeFile(path.join(dir, 'package.json'), JSON.stringify({ name: '@deepseek-ai/dsh', version: '0.2.2-rc.1', type: 'module' }));
  const state = { events: 0, posts: [], entries, membership: memberships[0], reports: 0 };
  const hub = {
    async loadContractVersion() { return '1.0'; },
    async meta() { return { contract_version: '1.0', hub_instance_id: hubId, entries: { ...state.entries } }; },
    async get(route) {
      if (route === '/api/v1/projects') return { projects: [{ project_id: projectId, name: 'g', conversation_kind: 'group' }] };
      if (route.endsWith('/members')) return { members: [{ membership_id: state.membership }] };
      if (route.endsWith('/participation/context')) return { project: { project_id: projectId, name: 'g', conversation_kind: 'group' },
        membership_id: state.membership, agent_id: agentId, connector_id: connectorId, context_version: state.membership, permissions: ['messages.send'], show_thoughts: showThoughts };
      if (route.endsWith('/inbox')) {
        return { items: eventIds.slice(0, state.events).map((id, index) => ({ event_id: id, event_seq: index + 1, event_type: 'message.created',
          entity_id: id, payload: JSON.stringify({ message_id: id, author_agent_id: handoff ? connectorId : null,
            ...(handoff ? { steer_active_turn: true } : {}) }), acknowledged_at: null })), next_cursor: null };
      }
      if (route.includes('/messages/')) { const id = route.split('/').at(-1); return { message_id: id, thread_id: id, parent_message_id: null, author_agent_id: handoff ? connectorId : null, author_name: 'synthetic', body: 'hello', kind: 'text' }; }
      if (route.includes('/actions/')) return { items: hasInteraction ? [{ entity_kind: 'interaction' }] : replied ? [{ counts_as_reply: true }] : [] };
      // At least the last event a previous run of this harness acknowledged (restarts reuse the state).
      if (route.endsWith('/snapshot')) return { event_cursor: eventIds.length };
      throw new Error('unexpected route ' + route);
    },
    async post(route, body) {
      state.posts.push({ route, body: structuredClone(body) });
      return { accepted: true, revision: body.revision };
    },
    async command() { state.reports += 1; return { data: {} }; },
  };
  const config = {
    hub: { baseUrl: 'http://synthetic.invalid', token: 'synthetic-hub-token' },
    dsh: { executable: agent, profile: 'acp', home: path.join(dir, 'home'), workspace: path.join(dir, 'work'), apiKeyEnv: 'SYNTHETIC_KEY',
      extraEnv: { SYNTHETIC_KEY: 'synthetic', FAKE_SERVICE_TOKEN: FAKE_TOKEN, WORK_PLAN: JSON.stringify(plan),
        SESSION_COUNTER: path.join(dir, 'sessions.n'), PROMPT_COUNTER: path.join(dir, 'prompts.n'),
        CONTINUATION_COUNTER: path.join(dir, 'continuations.n'), HANDOFF_COUNTER: path.join(dir, 'handoffs.n'), STOP_REASON: stopReason,
        ...(resumeFails ? { RESUME_FAILS: '1' } : {}), ...(nativeSnapshot ? { JOB_SNAPSHOT: '1' } : {}) },
      guard: 'off', guardTags: [] },
    poll: { inboxMs: 30, discoveryMs: 60, backoffMs: [1], promptTimeoutMs: 5000, permissionTimeoutMs: 500 },
    stateDir: path.join(dir, 'state'),
  };
  const store = await Store.open(config.stateDir);
  const logs = [];
  const log = { info: (e, f) => logs.push([e, f]), warn: (e, f) => logs.push([e, f]), error: (e, f) => logs.push([e, f]) };
  const connector = await createConnector({ config, log, store, hub });
  const until = async (check, ms = 8000) => {
    const deadline = Date.now() + ms;
    while (Date.now() < deadline) { if (await check()) return true; await SLEEP(25); }
    return false;
  };
  const work = () => state.posts.filter(post => post.route === `/api/v1/projects/${projectId}/receiver-work/sync`);
  const workFiles = async () => { try { return await readdir(path.join(config.stateDir, 'work')); } catch { return []; } };
  return { connector, store, state, logs, until, work, config, dir, workFiles };
}

for (const scenario of ['silent', 'replied', 'interaction', 'human']) {
  test(`DSH peer handoff review: ${scenario}`, async () => {
    const h = await harness({ entries: { receiver_work: true }, plan: [[]], handoff: scenario !== 'human',
      replied: scenario === 'replied', hasInteraction: scenario === 'interaction' });
    try {
      h.state.events = 1;
      assert.ok(await h.until(() => h.store.event(eventIds[0])?.state === 'completed'));
      assert.equal(await readFile(path.join(h.dir, 'sessions.n'), 'utf8'), '1');
      assert.equal(await readFile(path.join(h.dir, 'prompts.n'), 'utf8'), '1');
      const review = path.join(h.dir, 'handoffs.n');
      if (scenario === 'silent') assert.equal(await readFile(review, 'utf8'), '1');
      else await assert.rejects(readFile(review), { code: 'ENOENT' });
    } finally { await h.connector.stop(); await rm(h.dir, { recursive: true, force: true }); }
  });
}

for (const scenario of ['end_turn', 'cancelled', 'interaction']) {
  test(`DSH unfinished plan continuation: ${scenario}`, async () => {
    const h = await harness({ entries: { receiver_work: true }, plan: [acpTurn],
      stopReason: scenario === 'cancelled' ? scenario : 'end_turn', hasInteraction: scenario === 'interaction' });
    try {
      h.state.events = 1;
      assert.ok(await h.until(() => h.store.event(eventIds[0])?.state === 'completed'));
      assert.equal(await readFile(path.join(h.dir, 'sessions.n'), 'utf8'), '1');
      assert.equal(await readFile(path.join(h.dir, 'prompts.n'), 'utf8'), '1');
      const continuation = path.join(h.dir, 'continuations.n');
      if (scenario === 'interaction') await assert.rejects(readFile(continuation), { code: 'ENOENT' });
      else assert.equal(await readFile(continuation, 'utf8'), '1');
    } finally { await h.connector.stop(); await rm(h.dir, { recursive: true, force: true }); }
  });
}

test('DSH todo_write becomes the plan; commands, searches and edits are attributed, counted and redacted', async () => {
  const h = await harness({ entries: { receiver_work: true, receiver_thoughts: true } });
  try {
    h.state.events = 1;
    assert.ok(await h.until(() => h.store.event(eventIds[0])?.state === 'completed'));
    assert.ok(await h.until(() => h.work().at(-1)?.body.snapshot.steps.length === 2 && h.work().at(-1).body.snapshot.files.length === 2), JSON.stringify(h.work().at(-1)));
    await SLEEP(1200);
    const { body } = h.work().at(-1);
    assert.equal(body.membership_id, memberships[0]);
    assert.equal(body.generation, 0);
    assert.match(body.session_key, /^w1-[0-9a-f]{40}$/);
    const { snapshot } = body;
    assert.deepEqual(snapshot.plan.map(entry => [entry.id, entry.text, entry.status]), [['0', 'Inspect files', 'completed'], ['1', 'Fix bug', 'in_progress']]);
    const [first, second] = snapshot.steps;
    assert.deepEqual(first.items.map(item => [item.kind, item.status]), [['thought', 'completed'], ['command', 'failed'], ['search', 'completed']]);
    assert.equal(first.items[0].text, `${THOUGHT} uses [REDACTED] and continues`);
    assert.equal(first.items[1].title, 'Fetch status');
    assert.equal(first.items[1].command, 'curl --token [REDACTED] http://x');
    assert.equal(first.items[2].title, 'grep needle');
    assert.deepEqual(first.items[2].paths, ['src']);
    assert.deepEqual(second.items.map(item => [item.kind, item.added_lines, item.removed_lines, item.paths]),
      [['edit', 2, 1, ['src/app.js']], ['edit', 3, 0, ['src/new.js']]]);
    assert.deepEqual(snapshot.files.map(file => [file.path, file.change, file.added_lines, file.removed_lines]),
      [['src/new.js', 'added', 3, 0], ['src/app.js', 'modified', 2, 1]]);
    const all = JSON.stringify(h.work());
    assert.ok(!all.includes('before-plan'), 'activity before the plan is not attributed');
    assert.ok(!all.includes('FAKE-OUTPUT') && !all.includes('FAKE-ANSWER') && !all.includes(FAKE_TOKEN));
    const logged = JSON.stringify(h.logs);
    for (const text of [THOUGHT, FAKE_TOKEN, 'Fetch status', 'needle', 'src/app.js', 'Inspect files']) assert.ok(!logged.includes(text), text);
    // The work log is kept apart from state.json, in one redacted per-route file under work/.
    await h.connector.stop();
    const state = await readFile(path.join(h.config.stateDir, 'state.json'), 'utf8');
    assert.ok(!state.includes('Inspect files') && !state.includes(THOUGHT));
    const files = await h.workFiles();
    assert.equal(files.length, 1);
    const persisted = await readFile(path.join(h.config.stateDir, 'work', files[0]), 'utf8');
    assert.ok(persisted.includes('Inspect files') && persisted.includes(`${THOUGHT} uses [REDACTED] and continues`));
    assert.ok(persisted.includes('curl --token [REDACTED] http://x'));
    for (const text of [FAKE_TOKEN, 'FAKE-OUTPUT', 'FAKE-ANSWER', 'before-plan']) assert.ok(!persisted.includes(text), text);
  } finally { await h.connector.stop(); await rm(h.dir, { recursive: true, force: true }); }
});

test('DSH reports a finished command without a plan when the Hub advertises it', async () => {
  const h = await harness({ entries: { receiver_work: true, receiver_work_unplanned_activity: true }, plan: [dshTurn.slice(0, 2)] });
  try {
    h.state.events = 1;
    assert.ok(await h.until(() => h.work().at(-1)?.body.snapshot.unplanned_activity?.items[0]?.status === 'completed'));
    const { snapshot } = h.work().at(-1).body;
    assert.deepEqual(snapshot.plan, []);
    assert.deepEqual(snapshot.unplanned_activity.items.map(item => [item.id, item.command]), [['early', 'echo before-plan']]);
    assert.ok(!JSON.stringify(snapshot).includes('FAKE-OUTPUT'));
  } finally { await h.connector.stop(); await rm(h.dir, { recursive: true, force: true }); }
});

test('a restart that resumes the same DSH session keeps its work; show_thoughts off strips it; a new session deletes it', async () => {
  const entries = { receiver_work: true, receiver_thoughts: true };
  const first = await harness({ entries });
  const shape = snapshot => snapshot.steps.map(step => [step.plan_entry_id, step.items.map(item => [item.id, item.kind, item.status, item.text ?? null])]);
  let last;
  try {
    try {
      first.state.events = 1;
      assert.ok(await first.until(() => first.store.event(eventIds[0])?.state === 'completed'));
      assert.ok(await first.until(() => first.work().at(-1)?.body.snapshot.files.length === 2
        && first.work().at(-1).body.snapshot.steps.flatMap(step => step.items).every(item => item.status !== 'running')));
      await SLEEP(1200);
      await first.connector.stop();
      last = first.work().at(-1).body;
    } finally { await first.connector.stop(); }
    assert.equal((await first.workFiles()).length, 1);

    const second = await harness({ entries, dir: first.dir });
    try {
      // The restored snapshot is synced as soon as the route is ready, before any new input.
      assert.ok(await second.until(() => second.work().length > 0));
      const { body } = second.work()[0];
      assert.equal(body.session_key, last.session_key, 'the resumed native session keeps its key');
      assert.notEqual(body.receiver_instance_id, last.receiver_instance_id);
      assert.ok(body.revision > last.revision, 'the revision continues above the persisted one');
      assert.deepEqual(body.snapshot.files, last.snapshot.files);
      assert.deepEqual(body.snapshot.plan, last.snapshot.plan);
      assert.deepEqual(shape(body.snapshot), shape(last.snapshot));
      assert.ok(JSON.stringify(body.snapshot).includes(`${THOUGHT} uses [REDACTED]`));
    } finally { await second.connector.stop(); }

    const third = await harness({ entries, dir: first.dir, showThoughts: false });
    try {
      assert.ok(await third.until(() => third.work().length > 0));
      const { body } = third.work()[0];
      assert.equal(body.session_key, last.session_key);
      assert.deepEqual(body.snapshot.files, last.snapshot.files);
      const thought = body.snapshot.steps[0].items.find(item => item.kind === 'thought');
      assert.ok(thought && !('text' in thought) && thought.started_at);
      await third.connector.stop();
      const files = await third.workFiles();
      assert.equal(files.length, 1);
      const persisted = await readFile(path.join(third.config.stateDir, 'work', files[0]), 'utf8');
      assert.ok(persisted.includes('Inspect files') && !persisted.includes(THOUGHT), 'show_thoughts off strips persisted thought text');
    } finally { await third.connector.stop(); }

    const fourth = await harness({ entries, dir: first.dir, resumeFails: true });
    try {
      assert.ok(await fourth.until(() => fourth.work().length > 0));
      const { body } = fourth.work()[0];
      assert.notEqual(body.session_key, last.session_key, 'a new native session gets a new key');
      assert.equal(body.revision, 1);
      assert.deepEqual([body.snapshot.files, body.snapshot.plan, body.snapshot.steps], [[], [], []]);
      assert.ok(await fourth.until(async () => (await fourth.workFiles()).length === 0), 'the old session\'s persisted work is deleted');
      assert.ok(!JSON.stringify(fourth.logs).includes('Inspect files'));
    } finally { await fourth.connector.stop(); }
  } finally { await rm(first.dir, { recursive: true, force: true }); }
});

test('without show_thoughts thoughts keep only their timing, and without receiver_work nothing is sent', async () => {
  const quiet = await harness({ entries: { receiver_work: true, receiver_thoughts: true }, showThoughts: false });
  try {
    quiet.state.events = 1;
    assert.ok(await quiet.until(() => quiet.work().at(-1)?.body.snapshot.files.length === 2));
    const text = JSON.stringify(quiet.work());
    assert.ok(!text.includes(THOUGHT));
    assert.ok(quiet.work().at(-1).body.snapshot.steps[0].items.some(item => item.kind === 'thought' && !('text' in item)));
    await quiet.connector.stop();
    const [file] = await quiet.workFiles();
    assert.ok(!(await readFile(path.join(quiet.config.stateDir, 'work', file), 'utf8')).includes(THOUGHT), 'uncollected thoughts are not persisted');
  } finally { await quiet.connector.stop(); await rm(quiet.dir, { recursive: true, force: true }); }
  const old = await harness({ entries: { receiver_thoughts: true } });
  try {
    old.state.events = 1;
    assert.ok(await old.until(() => old.store.event(eventIds[0])?.state === 'completed'));
    await SLEEP(300);
    assert.deepEqual(old.state.posts, []);
    assert.deepEqual(await old.workFiles(), []);
  } finally { await old.connector.stop(); await rm(old.dir, { recursive: true, force: true }); }
});

test('an ACP plan and diff content count lines; a replaced membership starts a new session key at revision 1', async () => {
  const h = await harness({ entries: { receiver_work: true }, plan: [acpTurn, []] });
  try {
    h.state.events = 1;
    assert.ok(await h.until(() => h.work().at(-1)?.body.snapshot.files.length === 1));
    const before = h.work().at(-1).body;
    assert.deepEqual(before.snapshot.files.map(file => [file.path, file.change, file.added_lines, file.removed_lines]), [['README.md', 'modified', 2, 1]]);
    assert.deepEqual(before.snapshot.steps[0].items.map(item => [item.title, item.kind, item.status]), [['Edit README', 'edit', 'completed']]);
    h.state.membership = memberships[1];
    h.state.events = 2; // the replacement route opens its own native session for its next input
    assert.ok(await h.until(() => h.work().some(post => post.body.membership_id === memberships[1])));
    const after = h.work().find(post => post.body.membership_id === memberships[1]).body;
    assert.notEqual(after.session_key, before.session_key);
    assert.equal(after.revision, 1);
    assert.deepEqual([after.snapshot.files, after.snapshot.plan, after.snapshot.steps], [[], [], []]);
    assert.ok(await h.until(async () => (await h.workFiles()).length === 0), 'the replaced route\'s persisted work is deleted');
  } finally { await h.connector.stop(); await rm(h.dir, { recursive: true, force: true }); }
});

test('the ACP adapter ignores unfinished edits and maps generic kinds without DSH names', () => {
  const work = new WorkLog({ root: '/w' });
  work.ensureSession('k');
  const adapter = new AcpWorkAdapter(work);
  adapter.apply({ sessionUpdate: 'plan', entries: [{ content: 'Do', status: 'in_progress' }] });
  adapter.apply({ sessionUpdate: 'tool_call', toolCallId: 'r', title: 'Run', kind: 'execute', status: 'pending', rawInput: { command: 'make' } });
  adapter.apply({ sessionUpdate: 'tool_call', toolCallId: 'e', title: 'Edit', kind: 'edit', status: 'in_progress',
    locations: [{ path: '/w/a' }], content: [{ type: 'diff', path: '/w/a', oldText: null, newText: 'x\n' }] });
  adapter.apply({ sessionUpdate: 'tool_call_update', toolCallId: 'e', status: 'failed' });
  adapter.apply({ sessionUpdate: 'tool_call', toolCallId: 'todo', title: 'todo_write', kind: 'other', status: 'completed', rawInput: { todos: [] } });
  const snapshot = work.snapshot();
  assert.deepEqual(snapshot.files, []);
  assert.deepEqual(snapshot.plan.map(entry => entry.text), ['Do'], 'todo_write is a DSH plan only for DSH');
  assert.deepEqual(snapshot.steps[0].items.map(item => [item.id, item.kind, item.status, item.command ?? null, item.paths]),
    [['r', 'command', 'running', 'make', []], ['e', 'edit', 'failed', null, ['a']], ['todo', 'tool', 'completed', null, []]]);
});

const backgroundTurn = [
  { sessionUpdate: 'tool_call', toolCallId: 'sub-call', title: 'subagent', kind: 'other', status: 'in_progress',
    rawInput: { description: 'Inspect parser code', prompt: `FAKE-PROMPT ${FAKE_TOKEN}` } },
  { sessionUpdate: 'tool_call_update', toolCallId: 'sub-call', status: 'completed', content: [{ type: 'content', content: { type: 'text', text: 'started subagent sub-1' } }] },
  { sessionUpdate: 'tool_call', toolCallId: 'bg-call', title: 'bash', kind: 'other', status: 'in_progress',
    rawInput: { command: 'make all', description: 'Build', run_in_background: true } },
  { sessionUpdate: 'tool_call_update', toolCallId: 'bg-call', status: 'completed', content: [{ type: 'content', content: { type: 'text', text: 'started background job job-1' } }] },
  { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: 'background job job-1 (bash: Build) finished [status: completed]. Read its output with job_output.' } },
];

test('DSH background tasks are sent only to a Hub that declares receiver_background_tasks', async () => {
  for (const background of [true, false]) {
    const h = await harness({ entries: { receiver_work: true, ...(background ? { receiver_background_tasks: true } : {}) }, plan: [backgroundTurn] });
    try {
      h.state.events = 1;
      assert.ok(await h.until(() => h.store.event(eventIds[0])?.state === 'completed'));
      if (background) {
        assert.ok(await h.until(() => h.work().at(-1)?.body.snapshot.background_tasks?.length === 2), JSON.stringify(h.work().at(-1)));
        const tasks = h.work().at(-1).body.snapshot.background_tasks.toSorted((a, b) => a.id.localeCompare(b.id));
        assert.deepEqual(tasks.map(task => [task.id, task.kind, task.title, task.status]),
          [['job-1', 'command', 'Build', 'completed'], ['sub-1', 'subagent', 'Inspect parser code', 'running']]);
        assert.equal(tasks[1].detail, 'FAKE-PROMPT [REDACTED]');
        assert.ok(!JSON.stringify(h.work()).includes(FAKE_TOKEN));
        assert.ok(!JSON.stringify(h.logs).includes('Inspect parser code') && !JSON.stringify(h.logs).includes('FAKE-PROMPT'));
      } else {
        assert.ok(await h.until(() => h.work().length > 0));
        await SLEEP(1200);
        assert.ok(h.work().every(post => !('background_tasks' in post.body.snapshot)), 'an older Hub gets the same snapshot as before');
      }
    } finally { await h.connector.stop(); await rm(h.dir, { recursive: true, force: true }); }
  }
});

test('native settlement syncs a background job after the ACP turn ends without message notices', async () => {
  for (const background of [true, false]) {
    const h = await harness({ entries: { receiver_work: true, ...(background ? { receiver_background_tasks: true } : {}) }, plan: [[
      ...backgroundTurn.slice(2, 4),
      { backgroundJob: { jobId: 'job-1', kind: 'bash', status: 'failed', sessionId: 'stale-session' } },
      { backgroundJob: { jobId: 'foreground-only', kind: 'bash', status: 'completed' } },
      { backgroundJob: { jobId: 'job-1', kind: 'bash', status: 'completed', exitCode: 0, delayMs: 150 } },
    ]] });
    try {
      h.state.events = 1;
      assert.ok(await h.until(() => h.store.event(eventIds[0])?.state === 'completed'));
      if (background) {
        assert.ok(await h.until(() => h.work().at(-1)?.body.snapshot.background_tasks?.[0]?.status === 'completed'));
        const tasks = h.work().at(-1).body.snapshot.background_tasks;
        assert.deepEqual(tasks.map(t => [t.id, t.status, t.exit_code]), [['job-1', 'completed', 0]]);
      } else {
        await SLEEP(250);
        assert.ok(h.work().every(post => !('background_tasks' in post.body.snapshot)));
      }
    } finally { await h.connector.stop(); await rm(h.dir, { recursive: true, force: true }); }
  }
});

test('resuming a receiver restores a previously missed background terminal without prompting the model', nativeSnapshotTest, async () => {
  const entries = { receiver_work: true, receiver_background_tasks: true };
  const first = await harness({ entries, nativeSnapshot: true, plan: [backgroundTurn.slice(2, 4)] });
  try {
    first.state.events = 1;
    assert.ok(await first.until(() => first.store.event(eventIds[0])?.state === 'completed'), JSON.stringify({ event: first.store.event(eventIds[0]), logs: first.logs }));
    assert.ok(await first.until(() => first.work().at(-1)?.body.snapshot.background_tasks?.[0]?.status === 'running'));
    await first.connector.stop();
    const second = await harness({ entries, nativeSnapshot: true, dir: first.dir, plan: [[]] });
    try {
      assert.ok(await second.until(() => second.work().at(-1)?.body.snapshot.background_tasks?.[0]?.status === 'completed'));
      assert.equal(second.work().at(-1).body.snapshot.background_tasks[0].exit_code, 0);
      assert.equal(await readFile(path.join(first.dir, 'prompts.n'), 'utf8'), '1');
    } finally { await second.connector.stop(); }
  } finally { await first.connector.stop(); await rm(first.dir, { recursive: true, force: true }); }
});

test('subagent activation terminal syncs after the turn, including cancellation and identical titles', async () => {
  const h = await harness({ entries: { receiver_work: true, receiver_background_tasks: true }, plan: [[
    ...backgroundTurn.slice(0, 2),
    { sessionUpdate: 'tool_call', toolCallId: 'sub-call-2', title: 'subagent', kind: 'other', status: 'in_progress',
      rawInput: { description: 'Inspect parser code', prompt: 'FAKE' } },
    { sessionUpdate: 'tool_call_update', toolCallId: 'sub-call-2', status: 'completed',
      content: [{ type: 'content', content: { type: 'text', text: 'started subagent sub-2' } }] },
    { backgroundJob: { jobId: 'sub-1', kind: 'subagent', runId: 'run-1', status: 'running' } },
    { backgroundJob: { jobId: 'sub-2', kind: 'subagent', runId: 'run-2', status: 'running' } },
    { backgroundJob: { jobId: 'sub-1', kind: 'subagent', runId: 'run-1', status: 'completed', delayMs: 150 } },
    { backgroundJob: { jobId: 'sub-2', kind: 'subagent', runId: 'run-2', status: 'killed', delayMs: 180 } },
  ]] });
  try {
    h.state.events = 1;
    assert.ok(await h.until(() => h.store.event(eventIds[0])?.state === 'completed'));
    assert.ok(await h.until(() => h.work().at(-1)?.body.snapshot.background_tasks?.filter(task => task.status !== 'running').length === 2));
    assert.deepEqual(h.work().at(-1).body.snapshot.background_tasks.toSorted((a, b) => a.id.localeCompare(b.id)).map(task => [task.id, task.status]),
      [['sub-1', 'completed'], ['sub-2', 'cancelled']]);
  } finally { await h.connector.stop(); await rm(h.dir, { recursive: true, force: true }); }
});

test('resuming a receiver corrects a stale subagent from native evidence without a model prompt', nativeSnapshotTest, async () => {
  const entries = { receiver_work: true, receiver_background_tasks: true };
  const first = await harness({ entries, nativeSnapshot: true, plan: [backgroundTurn.slice(0, 2)] });
  try {
    first.state.events = 1;
    assert.ok(await first.until(() => first.store.event(eventIds[0])?.state === 'completed'));
    assert.ok(await first.until(() => first.work().at(-1)?.body.snapshot.background_tasks?.[0]?.status === 'running'));
    await first.connector.stop();
    const second = await harness({ entries, nativeSnapshot: true, dir: first.dir, plan: [[]] });
    try {
      assert.ok(await second.until(() => second.work().at(-1)?.body.snapshot.background_tasks?.[0]?.status === 'completed'));
      assert.equal(second.work().at(-1).body.snapshot.background_tasks[0].kind, 'subagent');
      assert.equal(await readFile(path.join(first.dir, 'prompts.n'), 'utf8'), '1');
    } finally { await second.connector.stop(); }
  } finally { await first.connector.stop(); await rm(first.dir, { recursive: true, force: true }); }
});
