import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, writeFile, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { TurnFailureMetadata } from '../src/acp/extension-inventory.mjs';
import { AcpProcess } from '../src/acp/process.mjs';

const sessionId = '00000000-0000-4000-8000-000000000001';
const start = (seq, turn) => ({ seq, time: seq * 1000, type: 'turn/start', data: { turn } });
const end = (seq, turn, error) => ({ seq, time: seq * 1000, type: 'turn/end',
  data: { turn, reason: error ? { kind: 'error', error } : { kind: 'completed' } } });

test('failure metadata carries only known native error enums and numeric boundaries', () => {
  const metadata = new TurnFailureMetadata(), session = { id: sessionId, seq: 4 };
  const baseline = metadata.snapshot(session);
  assert.deepEqual(baseline, { sessionId, cursor: 4, turn: null, seq: null, time: null, code: null, status: null });
  metadata.observe(session, start(5, 2));
  metadata.observe(session, end(8, 2, { code: 'SERVER', status: 503, message: 'SYNTHETIC_PRIVATE', body: 'SYNTHETIC_PRIVATE' }));
  const result = metadata.snapshot(session);
  assert.deepEqual(result, { sessionId, cursor: 8, turn: 2, seq: 8, time: 8000, code: 'SERVER', status: 503 });
  assert.ok(result.seq > baseline.cursor);
  assert.equal(JSON.stringify(result).includes('SYNTHETIC_PRIVATE'), false);
  assert.equal(metadata.snapshot({ id: 'other', seq: 0 }).code, null);
});

test('later starts and successful ends clear an earlier failure; stale events cannot restore it', () => {
  const metadata = new TurnFailureMetadata(), session = { id: sessionId, seq: 0 };
  metadata.observe(session, end(8, 2, { code: 'STREAM_CLOSED' }));
  metadata.observe(session, start(9, 3));
  assert.equal(metadata.snapshot(session).code, null);
  metadata.observe(session, end(8, 2, { code: 'SERVER', status: 500 }));
  assert.equal(metadata.snapshot(session).turn, 3);
  metadata.observe(session, end(10, 3));
  assert.equal(metadata.snapshot(session).seq, null);
});

test('auth, quota, unknown codes and unrecognized server statuses never become retryable', () => {
  for (const error of [{ code: 'AUTH', status: 401 }, { code: 'QUOTA', status: 429 },
    { code: 'SYNTHETIC_PRIVATE', status: 503 }, { code: 'SERVER', status: 501 }, { code: 'SERVER' }]) {
    const metadata = new TurnFailureMetadata(), session = { id: sessionId, seq: 0 };
    metadata.observe(session, end(1, 1, error));
    assert.equal(metadata.snapshot(session).code, 'UNKNOWN');
    assert.equal(metadata.snapshot(session).status, null);
  }
  for (const code of ['STREAM_CLOSED', 'TRANSPORT', 'TIMEOUT', 'RATE_LIMIT', 'EMPTY_RESPONSE']) {
    const metadata = new TurnFailureMetadata(), session = { id: sessionId, seq: 0 };
    metadata.observe(session, end(1, 1, { code }));
    assert.equal(metadata.snapshot(session).code, code);
  }
});

test('malformed native error boundaries do not produce failure metadata', () => {
  for (const patch of [{ seq: -1 }, { seq: 1.5 }, { time: 'PRIVATE' }, { data: { turn: -1 } }]) {
    const metadata = new TurnFailureMetadata(), session = { id: sessionId, seq: 0 };
    metadata.observe(session, { ...end(1, 1, { code: 'STREAM_CLOSED' }), ...patch });
    assert.equal(metadata.snapshot(session).code, null);
  }
});

async function fixture(t, { privateChannel = true, malformed = false } = {}) {
  const root = await mkdtemp(path.join(tmpdir(), 'dsh-turn-failure-'));
  const plugin = new URL('../src/acp/extension-inventory.mjs', import.meta.url).href;
  const script = path.join(root, 'fixture.mjs');
  await writeFile(script, `
import { createInterface } from 'node:readline';
import { apply } from ${JSON.stringify(plugin)};
const listeners = new Map(), effects = [];
const session = { id: ${JSON.stringify(sessionId)}, seq: 0 };
const ctx = { agents: new Map([[session.id, { session }]]),
  on(name, fn) { listeners.set(name, fn); }, effect(fn) { effects.push(fn()); } };
${privateChannel && !malformed ? 'apply(ctx);' : ''}
${malformed ? `const { Socket } = await import('node:net');
const socket = new Socket({ fd: 3, readable: true, writable: true });
createInterface({ input: socket }).on('line', line => {
 const request=JSON.parse(line); socket.write(JSON.stringify({id:request.id,result:{sessionId:'wrong',cursor:99,turn:1,seq:99,time:100,code:'SERVER',status:503,message:'SYNTHETIC_PRIVATE'}})+'\\n');
}); effects.push(()=>socket.destroy());` : ''}
const input = createInterface({ input: process.stdin });
input.on('line', line => {
 const f=JSON.parse(line);
 if(f.method==='fixture/observe') { session.seq=f.params.seq; listeners.get('session/event')?.(session,f.params); }
 if(f.id!==undefined) process.stdout.write(JSON.stringify({jsonrpc:'2.0',id:f.id,result:{}})+'\\n');
});
input.on('close', () => { for(const effect of effects) effect?.(); });
`);
  const proc = new AcpProcess({ executable: script, profile: 'synthetic', home: root, workspace: root,
    apiKey: 'SYNTHETIC', apiKeyEnv: 'SYNTHETIC_KEY', guard: 'off', guardTags: [],
    // The ordinary DSH process has this channel even with no selected extensions.
    ...(privateChannel ? { permissionPatch: path.join(root, 'synthetic-patch.json') } : {}) });
  t.after(async () => { await proc.stop({ graceMs: 500, termMs: 500, killMs: 500 }); await rm(root, { recursive: true, force: true }); });
  await proc.start();
  return proc;
}

test('real private fd3 request observes session/event failures with no extension selection', async t => {
  const proc = await fixture(t);
  const baseline = await proc.turnFailure(sessionId);
  assert.equal(baseline.cursor, 0);
  await proc.peer.request('fixture/observe', start(2, 1));
  await proc.peer.request('fixture/observe', end(5, 1, { code: 'STREAM_CLOSED', message: 'SYNTHETIC_PRIVATE' }));
  assert.deepEqual(await proc.turnFailure(sessionId), {
    sessionId, cursor: 5, turn: 1, seq: 5, time: 5000, code: 'STREAM_CLOSED', status: null });
  assert.equal(await proc.turnFailure('missing'), null);
});

test('no private native channel and mismatched response identities fail closed', async t => {
  for (const options of [{ privateChannel: false }, { malformed: true }]) {
    const proc = await fixture(t, options);
    assert.equal(await proc.turnFailure(sessionId), null);
  }
});
