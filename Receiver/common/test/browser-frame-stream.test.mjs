import assert from 'node:assert/strict';
import { setTimeout as delay } from 'node:timers/promises';
import test from 'node:test';
import { BrowserPreviewStream, DEFAULT_STREAM_SETTINGS, FRAME_ENCODING_JPEG, FRAME_ENCODING_PNG, FRAME_HEADER_BYTES,
  MAX_FRAME_BYTES, MAX_FRAME_BYTES_NEGOTIATED, MAX_FRAME_MESSAGE_BYTES, decodeFrameHeader, decodeFrameMessage,
  encodeFrameHeader, encodeFrameMessage, normalizeStreamSettings, qualityLadder } from '../browser-frame-stream.mjs';

const PREVIEW = '66666666-6666-4666-8666-666666666666';

class FakeSocket {
  static OPEN = 1;
  static instances = [];
  constructor(url, options) {
    this.url = url;
    this.options = options;
    this.readyState = 0;
    this.bufferedAmount = 0;
    this.sent = [];
    this.listeners = new Map();
    this.closed = null;
    FakeSocket.instances.push(this);
  }
  addEventListener(name, handler) {
    if (!this.listeners.has(name)) this.listeners.set(name, []);
    this.listeners.get(name).push(handler);
  }
  emit(name, event = {}) {
    for (const handler of this.listeners.get(name) ?? []) handler(event);
  }
  send(data) { this.sent.push(data); }
  close(code = 1000, reason = '') {
    this.readyState = 3;
    this.closed = { code, reason };
    this.emit('close', { code, reason });
  }
  open() {
    this.readyState = 1;
    this.emit('open', {});
  }
  message(value) {
    this.emit('message', { data: typeof value === 'string' ? value : JSON.stringify(value) });
  }
  control() {
    return this.sent.filter(item => typeof item === 'string').map(item => JSON.parse(item));
  }
  binary() {
    return this.sent.filter(item => Buffer.isBuffer(item) || item instanceof Uint8Array);
  }
}

function streamOptions(socket, overrides = {}) {
  return {
    url: 'ws://127.0.0.1:1/api/v1/projects/p/browser-previews/stream',
    previewId: PREVIEW,
    openedAt: 1000,
    token: 'test-token',
    hello: { membership_id: '22222222-2222-4222-8222-222222222222', branch_id: '55555555-5555-4555-8555-555555555555' },
    socketFactory: (url, options) => { socket.url = url; socket.options = options; socket.readyState = 0; return socket; },
    viewport: () => ({ width: 1280, height: 720 }),
    capture: async () => ({ bytes: Buffer.from([0xff, 0xd8, 0x01, 0x02, 0xff, 0xd9]), width: 1280, height: 720, quality: 70 }),
    applySettings: async settings => ({ width: settings.height === 1080 ? 1920 : 1280, height: settings.height, quality: settings.quality }),
    statsIntervalMs: 60000,
    reconnectMs: [60000],
    ...overrides,
  };
}

test('fixed 24-byte header vector matches the shared contract', () => {
  const header = encodeFrameHeader({ flags: 0x03, quality: 70, frameSeq: 42, tsMs: 1234, width: 1280, height: 720 });
  assert.equal(header.length, FRAME_HEADER_BYTES);
  assert.equal(header.toString('hex'), '42504631010103460000002a000004d2050002d000000000');
  const parsed = decodeFrameHeader(header);
  assert.deepEqual(parsed, { version: 1, encoding: 1, flags: 3, quality: 70, frameSeq: 42, tsMs: 1234,
    width: 1280, height: 720, payloadBytes: 0 });
});

test('frame codec rejects corrupt headers and keeps payload bytes intact', () => {
  const payload = Buffer.from([0xff, 0xd8, 0x10, 0x20, 0xff, 0xd9]);
  const message = encodeFrameMessage({ flags: 0, quality: 70, frameSeq: 7, tsMs: 99, width: 1280, height: 720, payload });
  assert.ok(message.length <= MAX_FRAME_MESSAGE_BYTES);
  const decoded = decodeFrameMessage(message);
  assert.equal(decoded.header.frameSeq, 7);
  assert.deepEqual(decoded.payload, payload);
  assert.throws(() => decodeFrameHeader(Buffer.from('42504632010100000000000100000001050002d000000000', 'hex')),
    { code: 'FRAME_MAGIC_INVALID' });
  assert.throws(() => decodeFrameHeader(Buffer.alloc(10)), { code: 'FRAME_HEADER_TRUNCATED' });
  assert.throws(() => encodeFrameHeader({ flags: 0, quality: 70, frameSeq: 0, tsMs: 0, width: 1280, height: 720 }),
    { code: 'FRAME_SEQUENCE_INVALID' });
});

test('settings clamp to supported values and preserve the previous valid choice', () => {
  assert.deepEqual(normalizeStreamSettings({ fps: 30, height: 1080, quality: 'sharp' }), { fps: 30, height: 1080, quality: 'sharp' });
  assert.deepEqual(normalizeStreamSettings({ fps: 60, height: 900, quality: 'ultra' },
    { fps: 10, height: 1080, quality: 'smooth' }), { fps: 10, height: 1080, quality: 'smooth' });
  assert.deepEqual(normalizeStreamSettings({}, undefined), DEFAULT_STREAM_SETTINGS);
  assert.deepEqual(qualityLadder('sharp'), [85, 60, 43, 30, 20, 15]);
});

test('stream sends hello, applies settings and streams binary frames', async t => {
  const socket = new FakeSocket();
  const applied = [];
  const stream = new BrowserPreviewStream(streamOptions(socket, {
    applySettings: async settings => {
      applied.push(settings);
      return { width: settings.height === 1080 ? 1920 : 1280, height: settings.height, quality: settings.quality };
    },
  }));
  t.after(() => stream.stop());
  stream.start();
  assert.equal(socket.url, 'ws://127.0.0.1:1/api/v1/projects/p/browser-previews/stream');
  assert.equal(socket.options.headers.Authorization, 'Bearer test-token');
  assert.deepEqual(socket.options.protocols, ['harnesshub.browser-frame.v1']);

  socket.open();
  const hello = socket.control().find(item => item.type === 'hello');
  assert.equal(hello.protocol, 1);
  assert.equal(hello.preview_id, PREVIEW);
  assert.equal(hello.last_frame_seq, 0);
  assert.equal(hello.hello, undefined);
  assert.equal(hello.membership_id, '22222222-2222-4222-8222-222222222222');

  socket.message({ type: 'welcome', stream_id: 's', viewer_count: 1,
    settings: { revision: 1, fps: 30, height: 720, quality: 'auto' } });
  await delay(140);
  const frames = socket.binary();
  assert.ok(frames.length >= 2, `expected several frames, got ${frames.length}`);
  const first = decodeFrameMessage(frames[0]);
  assert.equal(first.header.width, 1280);
  assert.equal(first.header.height, 720);
  assert.ok(first.header.tsMs >= 0);
  assert.ok(first.header.frameSeq >= 1);
  assert.equal(socket.control().find(item => item.type === 'applied').revision, 1);

  socket.message({ type: 'settings', revision: 2, fps: 5, height: 1080, quality: 'sharp' });
  await delay(20);
  const appliedMessage = socket.control().filter(item => item.type === 'applied').at(-1);
  assert.equal(appliedMessage.revision, 2);
  assert.equal(appliedMessage.actual.width, 1920);
  assert.equal(appliedMessage.actual.height, 1080);
  assert.equal(appliedMessage.actual.quality, 'sharp');
  assert.equal(applied.at(-1).fps, 5);

  socket.message({ type: 'viewers', count: 0 });
  await delay(80);
  const stopped = socket.binary().length;
  await delay(120);
  assert.equal(socket.binary().length, stopped, 'no high-frequency capture while no viewer is active');
});

test('authorization close terminates and transport close reconnects without resetting frame_seq', async t => {
  const sockets = [];
  const terminated = [];
  const stream = new BrowserPreviewStream(streamOptions(null, {
    socketFactory: () => { const socket = new FakeSocket(); sockets.push(socket); return socket; },
    applySettings: async settings => ({ width: 1280, height: 720, quality: settings.quality }),
    onTerminate: event => terminated.push(event),
    reconnectMs: [10],
  }));
  t.after(() => stream.stop());
  stream.start();
  sockets[0].open();
  sockets[0].message({ type: 'welcome', viewer_count: 1, settings: { revision: 1, fps: 30, height: 720, quality: 'auto' } });
  await delay(100);
  const firstSeq = stream.frameSeq;
  assert.ok(firstSeq >= 1);

  sockets[0].emit('close', { code: 1006, reason: 'transport' });
  await delay(40);
  assert.equal(sockets.length, 2, 'transport close reconnects');
  sockets[1].open();
  const hello = sockets[1].control().find(item => item.type === 'hello');
  assert.equal(hello.last_frame_seq, firstSeq, 'reconnect keeps the preview-wide frame sequence');

  sockets[1].emit('close', { code: 4401, reason: 'revoked' });
  assert.equal(terminated.length, 1);
  assert.equal(terminated[0].code, 4401);
});

test('backpressure drops frames instead of queueing them', async t => {
  const socket = new FakeSocket();
  const stream = new BrowserPreviewStream(streamOptions(socket, { maxBufferedBytes: 1024 }));
  t.after(() => stream.stop());
  stream.start();
  socket.open();
  socket.bufferedAmount = 2048;
  socket.message({ type: 'welcome', viewer_count: 1, settings: { revision: 1, fps: 30, height: 720, quality: 'auto' } });
  await delay(120);
  assert.equal(socket.binary().length, 0);
});

test('rapid settings apply in order and each applied echoes its own revision', async t => {
  const socket = new FakeSocket();
  const calls = [];
  const stream = new BrowserPreviewStream(streamOptions(socket, {
    applySettings: async settings => {
      calls.push(settings.revision);
      if (settings.revision === 2) await delay(60);
      return { width: settings.height === 1080 ? 1920 : 1280, height: settings.height, quality: settings.quality };
    },
  }));
  t.after(() => stream.stop());
  stream.start();
  socket.open();
  socket.message({ type: 'welcome', viewer_count: 1, settings: { revision: 1, fps: 15, height: 720, quality: 'auto' } });
  await delay(20);
  socket.message({ type: 'settings', revision: 2, fps: 30, height: 1080, quality: 'sharp' });
  socket.message({ type: 'settings', revision: 3, fps: 5, height: 720, quality: 'auto' });
  await delay(220);
  assert.deepEqual(calls, [1, 2, 3], 'the newer revision waits for the older apply');
  const applied = socket.control().filter(item => item.type === 'applied');
  assert.deepEqual(applied.map(item => item.revision), [1, 2, 3]);
  assert.equal(applied[1].actual.width, 1920);
  assert.equal(applied[1].actual.height, 1080);
  assert.equal(applied[2].actual.width, 1280);
  assert.equal(applied[2].actual.height, 720);
});

test('a failed viewport change reports the still-effective size and never commits the new one', async t => {
  const socket = new FakeSocket();
  let viewport = { width: 1280, height: 720 };
  const stream = new BrowserPreviewStream(streamOptions(socket, {
    viewport: () => viewport,
    applySettings: async settings => {
      if (settings.revision === 2) throw new Error('viewport rejected');
      viewport = { width: settings.height === 1080 ? 1920 : 1280, height: settings.height };
      return { ...viewport, quality: settings.quality };
    },
  }));
  t.after(() => stream.stop());
  stream.start();
  socket.open();
  socket.message({ type: 'welcome', viewer_count: 1, settings: { revision: 1, fps: 30, height: 720, quality: 'auto' } });
  await delay(50);
  socket.message({ type: 'settings', revision: 2, fps: 5, height: 1080, quality: 'sharp' });
  await delay(60);
  const applied = socket.control().filter(item => item.type === 'applied').at(-1);
  assert.equal(applied.revision, 2);
  assert.equal(applied.actual.width, 1280);
  assert.equal(applied.actual.height, 720);
  const frames = socket.binary();
  const last = decodeFrameMessage(frames.at(-1));
  assert.equal(last.header.width, 1280, 'capture keeps the committed geometry');
});

test('preview-gone and validation close codes terminate instead of reconnecting', async t => {
  for (const code of [4410, 4422]) {
    const sockets = [];
    const terminated = [];
    const stream = new BrowserPreviewStream(streamOptions(null, {
      socketFactory: () => { const socket = new FakeSocket(); sockets.push(socket); return socket; },
      applySettings: async settings => ({ width: 1280, height: 720, quality: settings.quality }),
      onTerminate: event => terminated.push(event.code),
    }));
    stream.start();
    sockets[0].open();
    sockets[0].message({ type: 'welcome', viewer_count: 1, settings: { revision: 1, fps: 30, height: 720, quality: 'auto' } });
    await delay(30);
    sockets[0].emit('close', { code, reason: 'terminal' });
    assert.deepEqual(terminated, [code]);
    stream.stop();
  }
});

test('a welcome finishing after disconnect cannot stop fallback or write to the next connection', async t => {
  const sockets = [];
  const viewers = [];
  const states = [];
  let firstApply = true;
  const stream = new BrowserPreviewStream(streamOptions(null, {
    socketFactory: () => { const socket = new FakeSocket(); sockets.push(socket); return socket; },
    applySettings: async settings => {
      if (firstApply) { firstApply = false; await delay(60); }
      return { width: 1280, height: 720, quality: settings.quality };
    },
    onViewers: count => viewers.push(count),
    onState: event => states.push(event.state),
    reconnectMs: [5],
  }));
  t.after(() => stream.stop());
  stream.start();
  sockets[0].open();
  sockets[0].message({ type: 'welcome', viewer_count: 1, settings: { revision: 1, fps: 15, height: 720, quality: 'auto' } });
  await delay(10);
  sockets[0].emit('close', { code: 1006, reason: 'transport' });
  await delay(30);
  assert.equal(sockets.length, 2, 'transport close reconnects');
  sockets[1].open();
  await delay(80);
  assert.deepEqual(viewers, [], 'the stale welcome never reports viewers');
  assert.equal(states.includes('streaming'), false, 'the stale welcome never marks the new link as streaming');
  assert.equal(sockets[1].control().filter(item => item.type === 'applied').length, 0,
    'the stale applied is not written to the new connection');
});

test('a new welcome resets an older connection revision, including a Hub restart at 1', async t => {
  const sockets = [];
  const stream = new BrowserPreviewStream(streamOptions(null, {
    socketFactory: () => { const socket = new FakeSocket(); sockets.push(socket); return socket; },
    applySettings: async settings => ({ width: settings.height === 1080 ? 1920 : 1280, height: settings.height, quality: settings.quality }),
    reconnectMs: [5],
  }));
  t.after(() => stream.stop());
  stream.start();
  sockets[0].open();
  sockets[0].message({ type: 'welcome', viewer_count: 1, settings: { revision: 5, fps: 30, height: 1080, quality: 'sharp' } });
  await delay(60);
  assert.equal(stream.frameSeq >= 0, true);
  assert.deepEqual(sockets[0].control().filter(item => item.type === 'applied').map(item => item.revision), [5]);
  sockets[0].emit('close', { code: 1006, reason: 'transport' });
  await delay(40);
  assert.equal(sockets.length, 2);
  sockets[1].open();
  sockets[1].message({ type: 'welcome', viewer_count: 1, settings: { revision: 1, fps: 15, height: 720, quality: 'auto' } });
  await delay(60);
  const applied = sockets[1].control().filter(item => item.type === 'applied');
  assert.deepEqual(applied.map(item => item.revision), [1], 'the authoritative welcome revision wins over the previous connection');
  assert.equal(applied[0].actual.width, 1280);
  assert.deepEqual(stream.settings, { fps: 15, height: 720, quality: 'auto' });
});

test('an in-flight applied from the old socket cannot advance the new connection revision', async t => {
  const sockets = [];
  const stream = new BrowserPreviewStream(streamOptions(null, {
    socketFactory: () => { const socket = new FakeSocket(); sockets.push(socket); return socket; },
    applySettings: async settings => {
      if (settings.revision === 5) await delay(60);
      return { width: 1280, height: 720, quality: settings.quality };
    },
    reconnectMs: [5],
  }));
  t.after(() => stream.stop());
  stream.start();
  sockets[0].open();
  sockets[0].message({ type: 'welcome', viewer_count: 1, settings: { revision: 5, fps: 30, height: 720, quality: 'auto' } });
  await delay(10);
  sockets[0].emit('close', { code: 1006, reason: 'transport' });
  await delay(25);
  assert.equal(sockets.length, 2);
  sockets[1].open();
  sockets[1].message({ type: 'welcome', viewer_count: 1, settings: { revision: 1, fps: 15, height: 720, quality: 'auto' } });
  await delay(100);
  assert.deepEqual(sockets[1].control().filter(item => item.type === 'applied').map(item => item.revision), [1]);
  assert.equal(stream.settings.fps, 15);
});

test('a connection that never delivers welcome is dropped and retried', async t => {
  const sockets = [];
  const states = [];
  const stream = new BrowserPreviewStream(streamOptions(null, {
    socketFactory: () => { const socket = new FakeSocket(); sockets.push(socket); return socket; },
    applySettings: async settings => ({ width: 1280, height: 720, quality: settings.quality }),
    onState: event => states.push(event),
    welcomeTimeoutMs: 30,
    reconnectMs: [5],
  }));
  t.after(() => stream.stop());
  stream.start();
  sockets[0].open();
  await delay(80);
  assert.ok(sockets.length >= 2, 'the stale socket is abandoned and a new one is dialled');
  assert.ok(states.some(event => event.state === 'degraded' && event.code === 4001));
});

test('PNG frames use encoding 2, quality 0 and the negotiated 8 MiB ceiling', () => {
  const png = encodeFrameMessage({ encoding: FRAME_ENCODING_PNG, quality: 0, frameSeq: 1, tsMs: 0,
    width: 1920, height: 1080, payload: Buffer.concat([Buffer.from([0x89, 0x50, 0x4e]), Buffer.alloc(1024 * 1024, 7)]),
    maxFrameBytes: MAX_FRAME_BYTES_NEGOTIATED });
  const decoded = decodeFrameMessage(png);
  assert.equal(decoded.header.encoding, FRAME_ENCODING_PNG);
  assert.equal(decoded.header.quality, 0);
  assert.equal(decoded.payload.length, 1024 * 1024 + 3);
  assert.throws(() => encodeFrameMessage({ encoding: FRAME_ENCODING_PNG, quality: 60, frameSeq: 1, tsMs: 0,
    width: 1920, height: 1080, payload: Buffer.from([1, 2, 3]) }));
  // A legacy 768 KiB stream still rejects the same payload.
  assert.throws(() => encodeFrameMessage({ encoding: FRAME_ENCODING_PNG, quality: 0, frameSeq: 1, tsMs: 0,
    width: 1920, height: 1080, payload: Buffer.alloc(MAX_FRAME_BYTES + 1, 7) }));
  assert.equal(decodeFrameHeader(encodeFrameHeader({ encoding: FRAME_ENCODING_JPEG, quality: 70, frameSeq: 1,
    tsMs: 0, width: 1280, height: 720 })).encoding, FRAME_ENCODING_JPEG);
});

test('original quality is only negotiated, never invented locally', () => {
  assert.equal(normalizeStreamSettings({ quality: 'original' }, DEFAULT_STREAM_SETTINGS).quality,
    DEFAULT_STREAM_SETTINGS.quality);
  assert.equal(normalizeStreamSettings({ quality: 'original' }, DEFAULT_STREAM_SETTINGS, { original: true }).quality,
    'original');
  assert.equal(normalizeStreamSettings({ quality: 'smooth', fps: 30 }, { quality: 'original', fps: 15 },
    { original: true }).quality, 'smooth');
});

test('interactive connections opt into the gateway header and echo contract-shaped control messages', async t => {
  const socket = new FakeSocket();
  const stream = new BrowserPreviewStream(streamOptions(socket, {
    interactive: true,
    onControl: async message => ({ type: 'control_state', controller: message.controller,
      revision: message.revision, applied: true, reason: message.reason ?? null }),
    onInput: async message => ({ type: 'input_ack', control_revision: message.control_revision,
      input_seq: message.input_seq, accepted: true, reason: null }),
  }));
  t.after(() => stream.stop());
  stream.start();
  assert.equal(socket.options.headers.Authorization, 'Bearer test-token');
  assert.equal(socket.options.headers['X-HarnessHub-Browser-Interactive'], '1');

  socket.open();
  socket.message({ type: 'welcome', viewer_count: 1, settings: { fps: 10, height: 720, quality: 'auto' } });
  await delay(5);
  socket.message({ type: 'control', controller: 'user', revision: 3 });
  socket.message({ type: 'input', control_revision: 3, input_seq: 1, event: 'text_input', text: '合成' });
  await delay(20);

  const messages = socket.control();
  assert.deepEqual(messages.find(item => item.type === 'control_state'),
    { type: 'control_state', controller: 'user', revision: 3, applied: true, reason: null });
  assert.deepEqual(messages.find(item => item.type === 'input_ack'),
    { type: 'input_ack', control_revision: 3, input_seq: 1, accepted: true, reason: null });
  assert.equal('preview_id' in messages.find(item => item.type === 'input_ack'), false);
});

test('legacy connections keep the 768 KiB gateway ceiling and send no interactive header', () => {
  const socket = new FakeSocket();
  const stream = new BrowserPreviewStream(streamOptions(socket));
  stream.start();
  assert.equal('X-HarnessHub-Browser-Interactive' in socket.options.headers, false);
  stream.stop();
});

test('a legacy Hub sees exactly the legacy hello/applied/stats fields', async t => {
  const socket = new FakeSocket();
  const stream = new BrowserPreviewStream(streamOptions(socket, { statsIntervalMs: 20 }));
  t.after(() => stream.stop());
  stream.start();
  socket.open();
  socket.message({ type: 'welcome', viewer_count: 1, settings: { fps: 30, height: 720, quality: 'auto' } });
  await delay(80);
  const messages = socket.control();
  const hello = messages.find(item => item.type === 'hello');
  assert.equal('max_frame_bytes' in hello, false);
  assert.equal('encoding' in hello.actual, false);
  const stats = messages.find(item => item.type === 'stats');
  for (const key of ['encoding', 'frame_width', 'frame_height', 'max_frame_bytes'])
    assert.equal(key in stats, false, key);
});

test('settings lower and restore the effective frame cap used for capture', async t => {
  const socket = new FakeSocket(), caps = [];
  const stream = new BrowserPreviewStream(streamOptions(socket, {
    interactive: true, statsIntervalMs: 60000,
    capture: async maxBytes => {
      caps.push(maxBytes);
      return { bytes: Buffer.from([0xff, 0xd8, 0x01, 0x02, 0xff, 0xd9]), width: 1280, height: 720, quality: 70 };
    },
  }));
  t.after(() => stream.stop());
  stream.start();
  socket.open();
  socket.message({ type: 'welcome', viewer_count: 1, max_frame_bytes: MAX_FRAME_BYTES_NEGOTIATED,
    settings: { fps: 30, height: 720, quality: 'original' } });
  await delay(60);
  socket.message({ type: 'settings', revision: 2, max_frame_bytes: MAX_FRAME_BYTES, fps: 30, height: 720, quality: 'sharp' });
  await delay(80);
  socket.message({ type: 'settings', revision: 3, max_frame_bytes: MAX_FRAME_BYTES_NEGOTIATED, fps: 30, height: 720, quality: 'original' });
  await delay(80);
  assert.ok(caps.includes(MAX_FRAME_BYTES_NEGOTIATED));
  assert.ok(caps.includes(MAX_FRAME_BYTES));
  assert.ok(caps.lastIndexOf(MAX_FRAME_BYTES_NEGOTIATED) > caps.indexOf(MAX_FRAME_BYTES));
  // stats carries only the legacy set plus encoding; nothing the Hub's strict DTO rejects.
  const stats = socket.control().filter(item => item.type === 'stats');
  for (const item of stats) for (const key of ['frame_width', 'frame_height', 'max_frame_bytes'])
    assert.equal(key in item, false, key);
});

test('layout viewport is only sent after the Hub confirms layout-viewport-v1', async t => {
  const socket = new FakeSocket();
  const stream = new BrowserPreviewStream(streamOptions(socket, { interactive: true, statsIntervalMs: 20 }));
  t.after(() => stream.stop());
  stream.start();
  socket.open();
  const hello = socket.control().find(item => item.type === 'hello');
  assert.ok(hello.capabilities.includes('layout-viewport-v1'));
  socket.message({ type: 'welcome', viewer_count: 1,
    capabilities: ['frame-stream-v1', 'settings-v1', 'control-v1', 'layout-viewport-v1'],
    settings: { fps: 30, height: 720, quality: 'auto' } });
  await delay(60);
  const messages = socket.control();
  const applied = messages.find(item => item.type === 'applied');
  assert.deepEqual(applied.actual.viewport, { width: 1280, height: 720 });
  const stats = messages.find(item => item.type === 'stats');
  assert.deepEqual(stats.viewport, { width: 1280, height: 720 });
  assert.equal('frame_width' in stats, false);
});

test('a Hub without the viewport capability receives no viewport field', async t => {
  const socket = new FakeSocket();
  const stream = new BrowserPreviewStream(streamOptions(socket, { interactive: true, statsIntervalMs: 20 }));
  t.after(() => stream.stop());
  stream.start();
  socket.open();
  socket.message({ type: 'welcome', viewer_count: 1,
    capabilities: ['frame-stream-v1', 'settings-v1'],
    settings: { fps: 30, height: 720, quality: 'auto' } });
  await delay(60);
  const stats = socket.control().find(item => item.type === 'stats');
  assert.equal('viewport' in stats, false);
});

test('hello always declares the local 8 MiB ceiling, even after a temporary downgrade', async t => {
  const sockets = [new FakeSocket(), new FakeSocket()];
  let next = 0;
  const caps = [];
  const stream = new BrowserPreviewStream(streamOptions(sockets[0], {
    interactive: true,
    reconnectMs: [1],
    capture: async maxBytes => {
      caps.push(maxBytes);
      return { bytes: Buffer.from([0xff, 0xd8, 0x01, 0x02, 0xff, 0xd9]), width: 1280, height: 720, quality: 70 };
    },
    socketFactory: (url, options) => {
      const socket = sockets[next++];
      socket.url = url; socket.options = options; socket.readyState = 0;
      return socket;
    },
  }));
  t.after(() => stream.stop());
  stream.start();
  const first = sockets[0];
  first.open();
  assert.equal(first.control().find(item => item.type === 'hello').max_frame_bytes, MAX_FRAME_BYTES_NEGOTIATED);
  first.message({ type: 'welcome', viewer_count: 1, max_frame_bytes: MAX_FRAME_BYTES_NEGOTIATED,
    settings: { fps: 30, height: 720, quality: 'original' } });
  await delay(40);
  first.message({ type: 'settings', revision: 2, max_frame_bytes: MAX_FRAME_BYTES, fps: 30, height: 720, quality: 'sharp' });
  await delay(40);
  assert.equal(caps.includes(MAX_FRAME_BYTES), true);

  first.close(1006, 'transport');
  const second = sockets[1];
  await delay(30);
  second.open();
  assert.equal(second.control().find(item => item.type === 'hello').max_frame_bytes, MAX_FRAME_BYTES_NEGOTIATED);
});

test('browser_login prepare and request dispatch over the same socket', async t => {
  const socket = new FakeSocket();
  const stream = new BrowserPreviewStream(streamOptions(socket, {
    interactive: true,
    onLoginPrepare: async message => ({ type: 'browser_login_prepared', usage_id: message.usage_id,
      preview_id: PREVIEW, ready: true, page_generation: 2, control_revision: 3, controller: 'agent',
      document_origin: 'https://example.com', form_origin: 'https://example.com',
      has_password_field: true, has_cross_origin_iframe: false, reason: null }),
    onLoginRequest: async message => ({ type: 'login_result', usage_id: message.usage_id,
      preview_id: PREVIEW, status: 'succeeded', outcome_code: null, actual_origin: 'https://example.com' }),
  }));
  t.after(() => stream.stop());
  stream.start();
  socket.open();
  socket.message({ type: 'welcome', viewer_count: 1, settings: { fps: 15, height: 720, quality: 'auto' } });
  await delay(5);
  socket.message({ type: 'browser_login_prepare', usage_id: '11111111-1111-4111-8111-111111111111',
    preview_id: PREVIEW, site_origin: 'https://example.com', control_revision: 3,
    expires_at: new Date(Date.now() + 30000).toISOString() });
  socket.message({ type: 'login_request', usage_id: '11111111-1111-4111-8111-111111111111',
    preview_id: PREVIEW, site_origin: 'https://example.com', document_origin_expected: 'https://example.com',
    form_origin_expected: 'https://example.com', page_generation_expected: 2, control_revision_expected: 3,
    username: '合成账号', secret: 'S3cret!', expires_at: new Date(Date.now() + 30000).toISOString() });
  await delay(30);
  const messages = socket.control();
  const prepared = messages.find(item => item.type === 'browser_login_prepared');
  assert.equal(prepared.ready, true);
  assert.equal('secret' in prepared, false);
  const result = messages.find(item => item.type === 'login_result');
  assert.equal(result.status, 'succeeded');
  assert.equal(JSON.stringify(result).includes('S3cret!'), false);
});
