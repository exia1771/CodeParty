import test from 'node:test';
import assert from 'node:assert/strict';
import { currentLang, runWithLang } from '../locale.mjs';
import { OperationApproval } from '../operation-approval.mjs';

const ids = Array.from({ length: 8 }, (_, i) => `00000000-0000-4000-8000-${String(i).padStart(12, '0')}`);
const receiverContext = { receiver_instance_id: ids[1], session_generation: 2, session_request_id: ids[2], native_session_ref: 'synthetic-session' };
const action = step => ({ tool: 'command', summary: `synthetic command ${step}`, scope: '/synthetic', parameters_summary: null,
  fingerprint: step.toString(16).padStart(64, '0') });
const deferred = () => Promise.withResolvers();

test('operation approval option text follows active language (zh-CN and en)', () => {
  const { grant } = fixture();
  const digest = action(1).fingerprint;
  const zhOption = runWithLang('zh-CN', () => grant.option(digest));
  const enOption = runWithLang('en', () => grant.option(digest));
  assert.match(zhOption.label, /批准本次操作/);
  assert.match(zhOption.description, /不跨消息或会话/);
  assert.match(enOption.label, /Approve for this turn/);
  assert.match(enOption.description, /never spans messages or sessions/i);
  assert.equal(zhOption.option_id, enOption.option_id);
  assert.equal(zhOption.scope, enOption.scope);
});

test('an expired operation verified by the Hub requests fresh approval without executing under the old grant', async () => {
  const { grant, options } = fixture({ response: () => { throw Object.assign(new Error('Synthetic expiry'), { status: 422, code: 'INVALID_TRANSITION' }); } });
  grant.interactionId = ids[4];
  options.hub.get = async () => ({ operation: { ...grant.context, state: 'expired', expires_at: '2000-01-01T00:00:00Z' } });
  let oldApproved = 0, cancelled = 0, fresh = 0;
  assert.equal(await grant.use({ action: action(1), isCurrent: () => true,
    approve: () => { oldApproved++; return true; }, cancel: () => cancelled++,
    requestFreshApproval: async () => { fresh++; return true; } }), true);
  assert.equal(oldApproved, 0);
  assert.equal(cancelled, 0);
  assert.equal(fresh, 1);
  assert.equal(grant.expired, true);
  assert.equal(grant.blocked, false);
});

for (const state of ['revoked', 'cancelled', 'unavailable', 'wrong_source']) test(`expiration recovery cannot bypass ${state}`, async () => {
  const { grant, options } = fixture({ response: () => { throw Object.assign(new Error('Synthetic refusal'), { status: 422, code: 'INVALID_TRANSITION' }); } });
  grant.interactionId = ids[4];
  options.hub.get = async () => ({ operation: { ...grant.context, state: state === 'wrong_source' ? 'expired' : state,
    ...(state === 'wrong_source' ? { source_event_id: ids[6] } : {}) } });
  let fresh = 0, cancelled = 0;
  assert.equal(await grant.use({ action: action(1), isCurrent: () => true, approve: () => assert.fail('old grant cannot execute'),
    cancel: () => cancelled++, requestFreshApproval: () => fresh++ }), false);
  assert.equal(fresh, 0);
  assert.equal(cancelled, 1);
  assert.equal(grant.blocked, true);
});

test('stopping while expiration is checked prevents fresh approval', async () => {
  const { grant, options } = fixture({ response: () => { throw Object.assign(new Error('Synthetic expiry'), { status: 422, code: 'INVALID_TRANSITION' }); } });
  grant.interactionId = ids[4];
  let current = true;
  options.hub.get = async () => { current = false; return { operation: { ...grant.context, state: 'expired' } }; };
  let fresh = 0, cancelled = 0;
  await grant.use({ action: action(1), isCurrent: () => current, approve: () => assert.fail('stopped'),
    cancel: () => cancelled++, requestFreshApproval: () => fresh++ });
  assert.equal(fresh, 0);
  assert.equal(cancelled, 1);
});

function fixture({ response, onFailure, failFinish = false } = {}) {
  const commands = [], failures = [];
  const hub = { async command(projectId, operation, payload, key) {
    commands.push({ projectId, operation, payload, key });
    if (operation === 'interactions.approval_finish') {
      if (failFinish) throw Object.assign(new Error('synthetic failure'), { code: 'NETWORK' });
      return { data: {} };
    }
    return response ? response(payload) : { data: { operation: { ...payload.operation_context, state: 'active' } } };
  } };
  const options = { hub, projectId: ids[0], instanceId: ids[1], receiverContext, sourceEventId: ids[3],
    onFailure: error => { failures.push(error.code); return onFailure?.(error); } };
  return { grant: new OperationApproval(options), options, commands, failures };
}

for (const concurrent of [false, true]) test(`common coordinator shares one owner across ten ${concurrent ? 'concurrent' : 'sequential'} native callbacks`, async () => {
  const { grant, commands } = fixture();
  let owners = 0;
  const approved = [], cancelled = [];
  const request = step => grant.enqueue({ isCurrent: () => true, cancel: () => cancelled.push(step) }, async () => {
    if (!grant.interactionId) { owners++; grant.interactionId = ids[4]; }
    return grant.use({ action: action(step), isCurrent: () => true,
      approve: () => { approved.push(step); return true; }, cancel: () => cancelled.push(step) });
  });
  if (concurrent) assert.deepEqual(await Promise.all(Array.from({ length: 10 }, (_, step) => request(step))), Array(10).fill(true));
  else for (let step = 0; step < 10; step++) assert.equal(await request(step), true);
  assert.equal(owners, 1);
  assert.deepEqual(approved, Array.from({ length: 10 }, (_, i) => i));
  assert.deepEqual(cancelled, []);
  assert.equal(commands.length, 10);
  assert.ok(commands.every(command => command.operation === 'interactions.approval_use'
    && command.payload.operation_context === grant.context && command.payload.receiver_context === grant.receiverContext));
  await grant.close('completed');
  assert.equal(commands[10].operation, 'interactions.approval_finish');
  assert.equal(commands[10].payload.state, 'completed');
  assert.ok(commands.every(command => command.key.length <= 128));
});

test('operation and option identities bind the source attempt, receiver context and first action', () => {
  const { grant, options } = fixture();
  const sameSourceRetry = new OperationApproval(options);
  const nextSource = new OperationApproval({ ...options, sourceEventId: ids[5] });
  const otherContext = new OperationApproval({ ...options, receiverContext: { ...receiverContext, session_generation: 3 } });
  assert.notEqual(grant.context.operation_id, sameSourceRetry.context.operation_id);
  assert.equal(grant.context.source_event_id, ids[3]);
  assert.equal(nextSource.context.source_event_id, ids[5]);
  const choices = [grant.option(action(1).fingerprint), grant.option(action(2).fingerprint), sameSourceRetry.option(action(1).fingerprint),
    nextSource.option(action(1).fingerprint), otherContext.option(action(1).fingerprint)];
  assert.equal(new Set(choices.map(choice => choice.fingerprint)).size, 5);
  assert.ok(choices.every(choice => choice.option_id === 'operation' && choice.scope === 'operation'));
  assert.match(choices[0].description, currentLang() === 'zh-CN' ? /不跨消息或会话/ : /never spans messages or sessions/);
  assert.throws(() => grant.option('invalid'), { code: 'INVALID_OPERATION_FINGERPRINT' });
  assert.throws(() => new OperationApproval({ ...options, sourceEventId: null }), { code: 'INVALID_OPERATION_CONTEXT' });
});

test('a local stale waiter is cancelled without affecting a later valid native request', async () => {
  const { grant } = fixture();
  let cancelled = 0, executed = 0;
  assert.equal(await grant.enqueue({ isCurrent: () => false, cancel: () => cancelled++ }, () => executed++), false);
  assert.equal(cancelled, 1);
  assert.equal(executed, 0);
  assert.equal(grant.blocked, false);
  assert.equal(await grant.enqueue({ isCurrent: () => true, cancel: () => cancelled++ }, () => 'synthetic result'), 'synthetic result');
});

for (const state of ['revoked', 'expired', 'unavailable', 'not_granted', 'completed', 'cancelled', 'failed', 'pending']) {
  test(`${state} Hub authorization blocks subsequent callbacks without approving native requests`, async () => {
    const { grant, commands } = fixture({ response: payload => ({ data: { operation: { ...payload.operation_context, state } } }) });
    grant.interactionId = ids[4];
    let approved = 0, cancelled = 0;
    assert.equal(await grant.use({ action: action(0), isCurrent: () => true,
      approve: () => { approved++; return true; }, cancel: () => cancelled++ }), false);
    assert.equal(grant.blocked, true);
    assert.equal(await grant.enqueue({ isCurrent: () => true, cancel: () => cancelled++ }, () => approved++), false);
    assert.equal(approved, 0);
    assert.equal(cancelled, 2);
    assert.equal(commands.length, 1);
  });
}

for (const wrong of ['operation_id', 'source_event_id', 'missing']) test(`an active Hub response with ${wrong} mismatch cannot authorize this operation`, async () => {
  const { grant } = fixture({ response: payload => ({ data: wrong === 'missing' ? {} : {
    operation: { ...payload.operation_context, [wrong]: ids[7], state: 'active' } } }) });
  grant.interactionId = ids[4];
  let approved = false, cancelled = false;
  assert.equal(await grant.use({ action: action(0), isCurrent: () => true, approve: () => { approved = true; return true; }, cancel: () => { cancelled = true; } }), false);
  assert.equal(approved, false);
  assert.equal(cancelled, true);
  assert.equal(grant.blocked, true);
});

test('identity is checked again after the Hub response and a native write failure never succeeds', async () => {
  for (const mode of ['changed', 'write-failed']) {
    let current = true, approved = 0, cancelled = 0;
    const { grant } = fixture({ response: payload => {
      if (mode === 'changed') current = false;
      return { data: { operation: { ...payload.operation_context, state: 'active' } } };
    } });
    grant.interactionId = ids[4];
    assert.equal(await grant.use({ action: action(0), isCurrent: () => current,
      approve: () => { approved++; return false; }, cancel: () => cancelled++ }), false);
    assert.equal(approved, mode === 'changed' ? 0 : 1);
    assert.equal(cancelled, 1);
    assert.equal(grant.blocked, true);
  }
});

test('close synchronously cancels owner and waiters, drains the owner, and finishes once', async () => {
  const response = deferred(), entered = deferred();
  const { grant, commands } = fixture({ response: async payload => { entered.resolve(payload); return response.promise; } });
  grant.interactionId = ids[4];
  const cancelled = new Set();
  let approved = 0, callbacks = 0;
  const enqueue = step => grant.enqueue({ isCurrent: () => true, cancel: () => cancelled.add(step) }, async () => {
    callbacks++;
    return grant.use({ action: action(step), isCurrent: () => true, approve: () => { approved++; return true; }, cancel: () => cancelled.add(step) });
  });
  const owner = enqueue(0), waiter = enqueue(1);
  const payload = await entered.promise;
  const closed = grant.close('cancelled');
  assert.equal(grant.ended, true);
  assert.deepEqual([...cancelled], [0, 1]);
  assert.equal(grant.close('failed'), closed, 'close is idempotent while the owner settles');
  assert.equal(commands.length, 1, 'Finish waits for the authoritative Use request to settle');
  response.resolve({ data: { operation: { ...payload.operation_context, state: 'active' } } });
  assert.deepEqual(await Promise.all([owner, waiter]), [false, false]);
  await closed;
  assert.equal(approved, 0);
  assert.equal(callbacks, 1);
  assert.equal(commands.length, 2);
  assert.equal(commands[1].operation, 'interactions.approval_finish');
  assert.equal(commands[1].payload.state, 'cancelled');
  assert.equal(await grant.enqueue({ isCurrent: () => true, cancel: () => cancelled.add(2) }, () => approved++), false);
  assert.equal(cancelled.has(2), true);
});

test('failure hooks and native callback errors cannot break fail-closed cleanup', async () => {
  const { grant, failures, commands } = fixture({ response: () => { throw Object.assign(new Error('synthetic failure'), { code: 'NETWORK' }); },
    failFinish: true, onFailure: () => { throw new Error('synthetic reporting failure'); } });
  grant.interactionId = ids[4];
  assert.equal(await grant.enqueue({ isCurrent: () => true, cancel: () => { throw new Error('synthetic callback failure'); } }, () =>
    grant.use({ action: action(0), isCurrent: () => true, approve: () => true,
      cancel: () => { throw new Error('synthetic callback failure'); } })), false);
  await grant.close('failed');
  assert.equal(grant.ended, true);
  assert.equal(grant.blocked, true);
  assert.deepEqual(failures, ['NETWORK', 'NETWORK']);
  assert.equal(commands.at(-1).payload.state, 'failed');
});

test('an owner failure hook may await its own operation close without blocking the queue drain', { timeout: 1000 }, async () => {
  let grant;
  const hookDone = deferred();
  const f = fixture({ response: () => { throw Object.assign(new Error('synthetic'), { code: 'NETWORK' }); },
    onFailure: async () => { await grant.close('failed'); hookDone.resolve(); } });
  grant = f.grant;
  grant.interactionId = ids[4];
  let cancelled = false;
  const owner = grant.enqueue({ isCurrent: () => true, cancel: () => { cancelled = true; } }, () => grant.use({
    action: action(0), isCurrent: () => true, approve: () => assert.fail('must not approve'), cancel: () => { cancelled = true; },
  }));
  assert.equal(await owner, false);
  await hookDone.promise;
  assert.equal(grant.ended, true);
  assert.equal(grant.blocked, true);
  assert.equal(cancelled, true);
  assert.deepEqual(f.commands.map(command => command.operation), ['interactions.approval_use', 'interactions.approval_finish']);
});

test('a failed Finish hook may await the same close promise and reject without delaying cleanup', { timeout: 1000 }, async () => {
  let grant;
  const hookDone = deferred();
  let reentered;
  const f = fixture({ failFinish: true, onFailure: async () => {
    reentered = grant.close('cancelled');
    await reentered;
    hookDone.resolve();
    throw new Error('synthetic reporting failure');
  } });
  grant = f.grant;
  grant.interactionId = ids[4];
  const closed = grant.close('failed');
  await closed;
  await hookDone.promise;
  assert.equal(reentered, closed);
  assert.equal(grant.ended, true);
  assert.equal(f.commands.length, 1);
  assert.equal(f.commands[0].operation, 'interactions.approval_finish');
  assert.equal(f.commands[0].payload.state, 'failed');
  // Give the hook's intentional rejection its own microtask turn. It must be
  // observed by the coordinator rather than becoming an unhandled rejection.
  await new Promise(resolve => setImmediate(resolve));
});

test('an owner exception cancels queued waiters and cannot create an implicit grant', async () => {
  const { grant, commands, failures } = fixture();
  let cancelled = 0;
  const owner = grant.enqueue({ isCurrent: () => true, cancel: () => cancelled++ }, () => { throw Object.assign(new Error('synthetic'), { code: 'OWNER_FAILED' }); });
  const waiter = grant.enqueue({ isCurrent: () => true, cancel: () => cancelled++ }, () => 'must not run');
  assert.deepEqual(await Promise.all([owner, waiter]), [false, false]);
  await grant.close('failed');
  assert.equal(cancelled, 2);
  assert.deepEqual(failures, ['OWNER_FAILED']);
  assert.equal(commands.length, 0, 'no card was selected, so Finish cannot manufacture a grant');
});

test('missing grant or non-command action cannot expand an operation authorization', async () => {
  for (const mode of ['no-card', 'file', 'invalid-fingerprint']) {
    const { grant, commands } = fixture();
    if (mode !== 'no-card') grant.interactionId = ids[4];
    let cancelled = 0;
    const candidate = action(0);
    if (mode === 'file') candidate.tool = 'file_change';
    if (mode === 'invalid-fingerprint') candidate.fingerprint = 'invalid';
    assert.equal(await grant.use({ action: candidate, isCurrent: () => true, approve: () => assert.fail('must not approve'), cancel: () => cancelled++ }), false);
    assert.equal(cancelled, 1);
    assert.equal(commands.length, 0);
  }
});

test('operation option emits description_key only when displayMetadata is enabled', () => {
  const { grant } = fixture();
  const legacy = grant.option('a'.repeat(32));
  assert.equal('description_key' in legacy, false);
  const meta = grant.option('a'.repeat(32), { displayMetadata: true });
  assert.equal(meta.description_key, 'operation');
});
