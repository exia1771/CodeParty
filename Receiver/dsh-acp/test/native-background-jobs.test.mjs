import test from 'node:test';
import assert from 'node:assert/strict';
import { NativeBackgroundJobs, backgroundJobFrame, foldBackgroundJobs, backgroundJobSnapshot,
  readCommandJobResult, restoreCommandJobResult, subagentNoticeFrame } from '../src/acp/background-jobs.mjs';

const session = () => ({ id: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa' });
const event = (owner, data = {}, seq = 10) => ({ seq, type: 'job/settled', data: {
  owner, jobId: 'bash-fixture', kind: 'bash', label: 'Synthetic background command',
  status: 'completed', startedAt: 100, finishedAt: 200, detail: 'exit code: 0', ...data,
} });

test('native settlement forwards only bounded lifecycle metadata for its exact owner', () => {
  const s = session();
  const input = event(s.id, { result: 'PRIVATE_RESULT', output: 'PRIVATE_OUTPUT', cause: 'producer',
    producerReported: true, toolCall: { callId: 'PRIVATE_CALL' } });
  assert.deepEqual(backgroundJobFrame(s, input), { sessionId: s.id, jobId: 'bash-fixture', kind: 'bash',
    label: 'Synthetic background command', status: 'completed', startedAt: 100, finishedAt: 200, exitCode: 0 });
  assert.doesNotMatch(JSON.stringify(backgroundJobFrame(s, input)), /PRIVATE_|producer|toolCall|detail/);
  for (const status of ['completed', 'failed', 'killed']) {
    assert.equal(backgroundJobFrame(s, event(s.id, { status })).status, status);
  }
  for (const data of [{ owner: 'other' }, { owner: undefined }, { status: 'running' }, { status: 'stopping' },
    { jobId: 'invalid\njob' }, { jobId: 'x'.repeat(257) }, { kind: 'invalid kind' }]) {
    assert.equal(backgroundJobFrame(s, event(s.id, data)), null);
  }
  assert.equal(backgroundJobFrame(s, { ...input, type: 'job/registered' }), null);
});

test('native job metadata bounds text and timestamps and never forwards arbitrary terminal detail', () => {
  const s = session();
  const frame = backgroundJobFrame(s, event(s.id, { label: 'x'.repeat(299) + '😀\nPRIVATE_LABEL',
    detail: 'exit code: 2\nPRIVATE_DETAIL', startedAt: -1, finishedAt: Infinity }));
  assert.ok(frame.label.length <= 300);
  assert.equal(frame.label.isWellFormed(), true);
  assert.equal(frame.startedAt, undefined); assert.equal(frame.finishedAt, undefined); assert.equal(frame.exitCode, undefined);
  assert.doesNotMatch(JSON.stringify(frame), /PRIVATE_/);
  for (const detail of ['exit code: 2147483648', 'exit code: -2147483649', 'PRIVATE_DETAIL', 'exit code: 0' + ' '.repeat(70)]) {
    assert.equal(backgroundJobFrame(s, event(s.id, { detail })).exitCode, undefined);
  }
  assert.equal(backgroundJobFrame(s, event(s.id, { detail: 'exit code: -2' })).exitCode, -2);
  assert.equal(backgroundJobFrame(s, event(s.id, { kind: 'subagent', detail: 'exit code: 0' })).exitCode, undefined);
  assert.equal(backgroundJobFrame(s, event(s.id, { finishedAt: 99 })).finishedAt, undefined);
});

test('native settlement remains synchronous under backpressure, rejects repeated events and closes with its sink', () => {
  const s = session(), frames = [];
  const bridge = new NativeBackgroundJobs({ send: frame => { frames.push(frame); return false; } });
  bridge.observeSession(s, event(s.id));
  assert.equal(frames.length, 1);
  bridge.observeSession(s, event(s.id));
  bridge.observeSession(s, event(s.id, { status: 'failed' }, 9));
  bridge.observeSession(s, event(s.id, { jobId: 'bash-second' }, 11));
  assert.deepEqual(frames.map(frame => frame.jobId), ['bash-fixture', 'bash-second']);
  bridge.close(); bridge.observeSession(s, event(s.id, { jobId: 'bash-third' }, 12));
  assert.equal(frames.length, 2);
  const broken = new NativeBackgroundJobs({ send() { throw new Error('SYNTHETIC_SINK_FAILURE'); } });
  assert.doesNotThrow(() => broken.observeSession(s, event(s.id)));
  assert.doesNotThrow(() => broken.observeSession(s, event(s.id, {}, 11)));
});

test('native command output reads only the exact owned settled job, without moving the model cursor', () => {
  const s = session();
  const job = { id: 'bash-fixture', owner: s.id, kind: 'bash', status: 'completed', output: { total: 3 } };
  let reads = 0;
  const registry = { get: (...args) => { assert.deepEqual(args, [job.id, s.id]); return job; },
    readAt: (...args) => {
      assert.deepEqual(args, [job.id, 0, s.id]); reads++;
      return { next: 3, chunks: [{ channel: 'stdout', text: 'a' }, { channel: 'stderr', text: 'b' }, { channel: 'log', text: 'c' }] };
    } };
  assert.deepEqual(readCommandJobResult(registry, s.id, job.id), {
    sessionId: s.id, jobId: job.id, result: 'a\n[stderr]\nb', resultTruncated: false,
  });
  job.status = 'running';
  assert.equal(readCommandJobResult(registry, s.id, job.id), null);
  job.status = 'completed';
  job.owner = 'different-owner';
  assert.equal(readCommandJobResult(registry, s.id, job.id), null);
  assert.equal(reads, 1);
  job.owner = s.id;
  job.output.total = 16_001;
  registry.readAt = (...args) => {
    assert.deepEqual(args, [job.id, 1, s.id]);
    return { next: 16_001, lossy: true, chunks: [{ text: 'x'.repeat(16_000) + 'SYNTHETIC END' }] };
  };
  const result = readCommandJobResult(registry, s.id, job.id);
  assert.equal(result.resultTruncated, true);
  assert.equal(result.result.length, 16_000);
  assert.match(result.result, /SYNTHETIC END$/);
});

test('cold native output accepts only a committed inline notice in the exact job session', async () => {
  const s = session();
  const job = backgroundJobFrame(s, event(s.id));
  const notice = { type: 'user/message', time: 201, data: { source: { kind: 'tool-jobs', form: 'notice' },
    content: [{ type: 'text', text: 'background job bash-fixture (bash: Synthetic) finished [status: completed, exit code: 0]. Output:\nSYNTHETIC' }] } };
  let released = 0;
  const observation = { header: { id: s.id }, inheritedEventCount: 0, events: [notice], [Symbol.dispose]: () => { released++; } };
  const query = { observeSession: async (...args) => { assert.deepEqual(args, [s.id, { projectionMode: 'none' }]); return observation; } };
  assert.deepEqual(await restoreCommandJobResult({ query, job }), { sessionId: s.id, jobId: job.jobId, result: 'SYNTHETIC', resultTruncated: true });
  assert.equal(await restoreCommandJobResult({ query, job: { ...job, jobId: 'different-job' } }), null);
  assert.equal(await restoreCommandJobResult({ query, job: { ...job, exitCode: 1 } }), null);
  observation.inheritedEventCount = 1;
  assert.equal(await restoreCommandJobResult({ query, job }), null);
  assert.equal(released, 4);
});

test('restored projection retains bounded owner-scoped terminals and returns only explicitly requested IDs', () => {
  const s = session();
  let state = { sessionId: s.id, jobs: [] };
  assert.equal(foldBackgroundJobs(state, event('foreign')), state);
  for (let n = 0; n < 505; n++) state = foldBackgroundJobs(state, event(s.id, { jobId: `bash-${n}` }, n));
  assert.equal(state.jobs.length, 500);
  assert.equal(state.jobs[0].jobId, 'bash-5');
  assert.equal(foldBackgroundJobs(state, event(s.id, { jobId: 'bash-504', status: 'failed' })), state);
  const handle = { stateOf: owner => { assert.equal(owner, s); return state; } };
  const snapshot = backgroundJobSnapshot(handle, s, ['bash-504', 'bash-unrelated']);
  assert.equal(snapshot.sessionId, s.id);
  assert.deepEqual(snapshot.jobs.map(job => [job.jobId, job.status, job.exitCode]), [['bash-504', 'completed', 0]]);
  for (const ids of [[], ['bash-1', 'bash-1'], Array.from({ length: 51 }, (_, i) => `bash-${i}`), ['bad\n']]) {
    assert.equal(backgroundJobSnapshot(handle, s, ids), null);
  }
  const fork = { id: 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb' };
  assert.equal(backgroundJobSnapshot({ stateOf: () => state }, fork, ['bash-504']), null);
  assert.equal(backgroundJobSnapshot(null, s, ['bash-504']), null);
});

test('native subagent settlement source metadata survives restore without copying message bodies', () => {
  const s = session();
  const notice = suffix => ({ type: 'user/message', time: 200, data: { source: { kind: 'subagent-settled', form: 'notice',
    senderSessionId: 'child-fixture', summary: `Background subagent child-fixture ${suffix}` }, content: 'PRIVATE_BODY' } });
  for (const [suffix, status] of [
    ['finished and will do no further work unless you send it more.', 'completed'],
    ['finished. It cannot receive follow-up messages.', 'completed'],
    ['was stopped before it finished.', 'killed'], ['ran out of room before it finished.', 'failed'],
    ['declined the task.', 'failed'], ['failed before it finished.', 'failed'],
  ]) {
    const state = foldBackgroundJobs({ sessionId: s.id, jobs: [] }, notice(suffix));
    assert.deepEqual(backgroundJobSnapshot({ stateOf: () => state }, s, ['child-fixture']).jobs,
      [{ sessionId: s.id, jobId: 'child-fixture', kind: 'subagent', status, finishedAt: 200 }]);
    assert.doesNotMatch(JSON.stringify(state), /PRIVATE|source|summary|content/);
    const newer = { ...notice('was stopped before it finished.'), time: 300 };
    assert.equal(foldBackgroundJobs(state, newer).jobs[0].status, 'killed');
  }
  const raw = notice('finished and will do no further work unless you send it more.');
  for (const invalid of [
    { ...raw, type: 'assistant/message' }, { ...raw, time: -1 },
    { ...raw, data: { ...raw.data, source: { ...raw.data.source, kind: 'agent-message' } } },
    { ...raw, data: { ...raw.data, source: { ...raw.data.source, summary: `${raw.data.source.summary} PRIVATE` } } },
  ]) assert.equal(subagentNoticeFrame(s, invalid), null);
});
