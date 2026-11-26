import test from 'node:test';
import assert from 'node:assert/strict';
import { NativeSubagents, readSubagentOperations, recoverSubagents } from '../src/acp/subagents.mjs';

const info = (overrides = {}) => ({ id: 'child-fixture', runId: 'run-fixture', provider: 'local', local: true, ...overrides });
function setup(catalog) {
  const parent = { session: { id: 'parent-fixture' } };
  const agents = new Map([[parent.session.id, parent]]), frames = [], operations = [];
  const bridge = new NativeSubagents({ agents, catalog, send: frame => { frames.push(frame); return false; },
    sendOperation: frame => { operations.push(frame); return false; } });
  return { bridge, parent, agents, frames, operations };
}

test('subagent activations publish only paired, parent-owned lifecycle metadata', () => {
  const { bridge, parent, frames } = setup();
  const input = info({ lastAssistantMessage: [{ type: 'text', text: 'PRIVATE_OUTPUT' }], diagnostic: 'PRIVATE_ERROR' });
  bridge.observeStart(parent, input);
  bridge.observeEnd(parent, { ...input, stopReason: 'completed' });
  assert.deepEqual(frames, [
    { sessionId: 'parent-fixture', jobId: 'child-fixture', kind: 'subagent', status: 'running', runId: 'run-fixture' },
    { sessionId: 'parent-fixture', jobId: 'child-fixture', kind: 'subagent', status: 'completed', runId: 'run-fixture' },
  ]);
  assert.doesNotMatch(JSON.stringify(frames), /PRIVATE_|lastAssistantMessage|diagnostic|provider|local/);
  bridge.observeEnd(parent, { ...input, stopReason: 'completed' });
  assert.equal(frames.length, 2);
  bridge.observeStart(parent, input);
  assert.equal(frames.length, 2, 'replayed starts do not reopen a completed activation');
});

test('subagent endings preserve failure and cancellation rather than assuming completion', () => {
  for (const [stopReason, status] of [['completed', 'completed'], ['aborted', 'killed'], ['error', 'failed'], ['max-tokens', 'failed'], ['refusal', 'failed']]) {
    const { bridge, parent, frames } = setup();
    bridge.observeStart(parent, info({ local: false }));
    bridge.observeEnd(parent, info({ local: false, stopReason }));
    assert.equal(frames[1].status, status);
  }
  const { bridge, parent, frames } = setup();
  bridge.observeStart(parent, info());
  bridge.observeEnd(parent, info({ stopReason: 'future-extension' }));
  assert.equal(frames.length, 1);
});

test('subagent lifecycle rejects unmatched, malformed and stale-parent events', () => {
  const { bridge, parent, agents, frames } = setup();
  bridge.observeEnd(parent, info({ stopReason: 'completed' }));
  for (const bad of [{ id: 'invalid\n' }, { runId: 'x'.repeat(257) }, { provider: undefined }, { local: undefined }]) bridge.observeStart(parent, info(bad));
  assert.equal(frames.length, 0);
  bridge.observeStart(parent, info());
  for (const wrong of [{ id: 'other-child' }, { runId: 'other-run' }, { provider: 'other' }, { local: false }]) {
    bridge.observeEnd(parent, info({ ...wrong, stopReason: 'completed' }));
  }
  const replacement = { session: { id: parent.session.id } };
  agents.set(parent.session.id, replacement);
  bridge.observeEnd(parent, info({ stopReason: 'completed' }));
  bridge.observeEnd(replacement, info({ stopReason: 'completed' }));
  assert.equal(frames.length, 1);
});

test('continuable activations reject late previous endings and use bounded run tracking', () => {
  const { bridge, parent, frames } = setup();
  bridge.observeStart(parent, info());
  bridge.observeStart(parent, info());
  assert.equal(frames.length, 1, 'duplicate starts do not reopen work');
  bridge.observeStart(parent, info({ runId: 'next-run' }));
  bridge.observeEnd(parent, info({ stopReason: 'completed' }));
  assert.equal(frames.length, 2);
  bridge.observeEnd(parent, info({ runId: 'next-run', stopReason: 'aborted' }));
  assert.equal(frames.at(-1).status, 'killed');
  for (let n = 0; n < 501; n++) bridge.observeStart(parent, info({ id: `child-${n}`, runId: `run-${n}` }));
  const count = frames.length;
  bridge.observeEnd(parent, info({ id: 'child-0', runId: 'run-0', stopReason: 'completed' }));
  assert.equal(frames.length, count, 'evicted runs cannot manufacture terminal evidence');
  bridge.observeEnd(parent, info({ id: 'child-500', runId: 'run-500', stopReason: 'completed' }));
  assert.equal(frames.length, count + 1);
});

test('closing or a broken sink stops lifecycle forwarding', () => {
  const { bridge, parent, frames, agents } = setup();
  bridge.close(); bridge.observeStart(parent, info());
  assert.deepEqual(frames, []);
  const broken = new NativeSubagents({ agents, send() { throw new Error('SYNTHETIC_SINK_FAILURE'); } });
  assert.doesNotThrow(() => broken.observeStart(parent, info()));
  assert.doesNotThrow(() => broken.observeEnd(parent, info({ stopReason: 'completed' })));
});

test('native operations include only the live direct child and safe committed call metadata', () => {
  const { bridge, parent, agents, operations } = setup();
  const session = { id: 'child-fixture' };
  agents.set(session.id, { session });
  const call = { type: 'tool/call', seq: 21, time: 100, data: { name: 'read', arguments: JSON.stringify({ path: 'src/read.js' }) } };
  bridge.observeSession(session, call);
  bridge.observeStart(parent, info());
  bridge.observeSession({ id: session.id }, call);
  bridge.observeSession(session, { ...call, type: 'tool/result' });
  bridge.observeSession(session, { ...call, data: { name: 'bad\nname' } });
  bridge.observeSession(session, call);
  bridge.observeSession(session, { ...call, seq: 22, data: { name: 'read', arguments: '{}' } });
  bridge.observeEnd(parent, info({ stopReason: 'completed' }));
  bridge.observeSession(session, { ...call, seq: 23 });
  assert.deepEqual(operations, [
    { sessionId: parent.session.id, jobId: session.id, runId: 'run-fixture',
      operation: { id: 'dsh:21', tool: 'read', at: 100, files: [{ path: 'src/read.js', kind: 'read' }] } },
    { sessionId: parent.session.id, jobId: session.id, runId: 'run-fixture',
      operation: { id: 'dsh:22', tool: 'read', at: 100 } },
  ]);
});

test('named natively owned children buffer early events until their own parent commits a catalog name', () => {
  const { bridge, parent, agents, frames, operations } = setup(() => []);
  const child = { id: 'child-fixture' };
  const foreign = { id: 'foreign-parent' };
  agents.set(child.id, { session: child });
  agents.set(foreign.id, { session: foreign });
  const catalog = { type: 'subagent/catalog', data: { version: 3, childId: child.id, name: 'primary-review' } };
  bridge.observeStart(parent, info());
  bridge.observeSession(child, { type: 'tool/call', seq: 10, time: 100, data: { name: 'read' } });
  bridge.observeEnd(parent, info({ stopReason: 'completed' }));
  bridge.observeSession(foreign, catalog);
  assert.deepEqual([frames.length, operations.length], [0, 0]);
  bridge.observeSession(parent.session, catalog);
  bridge.observeSession(parent.session, catalog);
  assert.deepEqual(frames.map(({ jobId, status }) => [jobId, status]),
    [['primary-review', 'running'], ['primary-review', 'completed']]);
  assert.deepEqual(operations.map(({ jobId, operation }) => [jobId, operation.id]), [['primary-review', 'dsh:10']]);
});

test('native operation recovery skips inherited events and releases a strictly parent-owned observation', async () => {
  const h = setup();
  const call = { type: 'tool/call', seq: 20, time: 100, data: { name: 'read', arguments: JSON.stringify({ file_path: 'src/recovered.js' }) } };
  let releases = 0;
  const childId = 'child-fixture';
  const stored = { source: 'prepared', header: { id: childId, parentSession: h.parent.session.id }, inheritedEventCount: 1,
    events: [call, { ...call, seq: 21, time: 200 }, { ...call, type: 'tool/result' }], [Symbol.dispose]() { releases++; } };
  const observe = () => readSubagentOperations({ agents: h.agents, parent: h.parent, childId,
    query: { observeSession: async (id, options) => { assert.equal(id, childId); assert.equal(options.projectionMode, 'none'); return stored; } } });
  assert.deepEqual(await observe(), [{ id: 'dsh:21', tool: 'read', at: 200, files: [{ path: 'src/recovered.js', kind: 'read' }] }]);
  stored.header.parentSession = 'foreign';
  assert.equal(await observe(), null);
  assert.equal(releases, 2);
});

function recovery() {
  const h = setup();
  const job = { sessionId: h.parent.session.id, jobId: 'child-fixture', kind: 'subagent', status: 'completed', finishedAt: 100 };
  let released = 0;
  const observation = { source: 'prepared', header: { id: job.jobId, parentSession: job.sessionId }, inheritedEventCount: 0,
    events: [
      { type: 'agent/inbox/spliced', time: 1, data: { target: 'next-turn', start: 0, inserted: [{ content: 'PRIVATE_INPUT' }] } },
      { type: 'turn/start', time: 2, data: { turn: 1 } },
      { type: 'agent/inbox/spliced', time: 3, data: { target: 'next-turn', start: 0, removedCount: 1, inserted: [] } },
      { type: 'turn/end', time: 4, data: { turn: 1, reason: { kind: 'completed' } } },
    ], [Symbol.dispose]() { released++; } };
  const query = { async observeSession(id, options) { assert.equal(id, job.jobId); assert.equal(options.projectionMode, 'none'); return observation; } };
  const recover = (jobs = [job]) => recoverSubagents({ query, agents: h.agents, parent: h.parent, jobs });
  return { ...h, job, observation, query, recover, released: () => released };
}

test('recovery validates a native-notice candidate against only its exact cold child and releases its lease', async () => {
  const h = recovery();
  h.job.result = 'PRIVATE_OUTPUT';
  assert.deepEqual(await h.recover(), [{ sessionId: h.job.sessionId, jobId: h.job.jobId,
    kind: 'subagent', status: 'completed', finishedAt: 100 }]);
  assert.equal(h.released(), 1);
  h.job.status = 'killed';
  assert.equal((await h.recover())[0].status, 'killed', 'the notice provides outcome, not the old turn reason');
  assert.equal(h.released(), 2);
});

test('recovery rejects stale notices, pending inbox, live children, foreign and unbalanced logs', async () => {
  const cases = [
    h => { h.observation.source = 'live'; },
    h => { h.observation.header.parentSession = 'foreign'; },
    h => { h.observation.header.id = 'foreign'; },
    h => { h.observation.inheritedEventCount = 99; },
    h => { h.observation.events.pop(); },
    h => { h.observation.events.push({ type: 'turn/start', time: 101, data: { turn: 2 } }); },
    h => { h.observation.events.push({ type: 'agent/inbox/spliced', time: 5,
      data: { target: 'next-step', start: 0, inserted: [{}] } }); },
    h => { h.observation.events.push({ type: 'agent/inbox/spliced', time: 101,
      data: { target: 'next-step', start: 0, inserted: [] } }); },
    h => { h.observation.events[2].data.removedCount = 2; },
    h => { h.observation.events[2].data.target = 'unsupported'; },
    h => { h.observation.events = []; },
    h => { h.agents.set(h.job.jobId, {}); },
  ];
  for (const mutate of cases) {
    const h = recovery(); mutate(h);
    assert.deepEqual(await h.recover(), []);
  }
});

test('recovery fences identity after awaits, rejects aborted reads and disposes rejected observations', async () => {
  const h = recovery();
  h.query.observeSession = async () => { h.agents.set(h.parent.session.id, {}); return h.observation; };
  assert.deepEqual(await h.recover(), []);
  assert.equal(h.released(), 1);
  const race = recovery();
  race.query.observeSession = async () => { race.agents.set(race.job.jobId, {}); return race.observation; };
  assert.deepEqual(await race.recover(), []);
  assert.equal(race.released(), 1);
  const broken = recovery();
  broken.query.observeSession = async () => { throw new Error('SYNTHETIC_READ_FAILURE'); };
  assert.deepEqual(await broken.recover(), []);
  const aborted = recovery();
  const controller = new AbortController(); controller.abort();
  assert.deepEqual(await recoverSubagents({ query: aborted.query, agents: aborted.agents, parent: aborted.parent,
    jobs: [aborted.job], signal: controller.signal }), []);
  assert.equal(aborted.released(), 0);
});
