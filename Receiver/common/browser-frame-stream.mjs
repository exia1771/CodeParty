// Low-latency Browser Use frame stream (Receiver side).
//
// Wire format v1 is fixed by the Hub contract:
//   0..3   "BPF1"                8..11  frame_seq (u32 BE, starts at 1)
//   4      version = 1           12..15 ts_ms     (u32 BE, browser_open = 0)
//   5      encoding 1=JPEG       16..17 width     (u16 BE)
//   6      flags                 18..19 height    (u16 BE)
//   7      JPEG quality          20..23 reserved
//   24..   raw image bytes
//
// Only the latest frame matters: callers never queue frames, they drop them when
// the socket or the capture loop is still busy.

export const FRAME_HEADER_BYTES = 24;
export const FRAME_MAGIC = 0x42504631; // "BPF1"
export const FRAME_VERSION = 1;
export const FRAME_ENCODING_JPEG = 1;
export const FRAME_ENCODING_PNG = 2;
export const FRAME_FLAG_ACTION = 0x01;
export const FRAME_FLAG_SETTINGS = 0x02;
export const MAX_FRAME_BYTES = 768 * 1024;
// Negotiated ceiling for "original" PNG frames (1080p high-entropy PNG fits below 8 MiB).
export const MAX_FRAME_BYTES_NEGOTIATED = 8 * 1024 * 1024;
export const MAX_FRAME_MESSAGE_BYTES = FRAME_HEADER_BYTES + MAX_FRAME_BYTES;
export const MAX_CONTROL_MESSAGE_BYTES = 16 * 1024;
export const STREAM_PROTOCOL = 'harnesshub.browser-frame.v1';

export const STREAM_SETTINGS = Object.freeze({ fps: [5, 10, 15, 30], height: [720, 1080], quality: ['auto', 'sharp', 'smooth'] });
export const DEFAULT_STREAM_SETTINGS = Object.freeze({ fps: 15, height: 720, quality: 'auto' });

const JPEG_QUALITY = Object.freeze({ auto: 70, sharp: 85, smooth: 45 });
const SETTINGS_KEYS = new Set(['type', 'revision', 'fps', 'height', 'quality']);

export class FrameStreamError extends Error {
  constructor(code, message) {
    super(message);
    this.name = 'FrameStreamError';
    this.code = code;
  }
}

/** Clamp a Hub setting message to the values this Receiver can actually honor. */
export function normalizeStreamSettings(value, previous = DEFAULT_STREAM_SETTINGS, { original = false } = {}) {
  const source = value && typeof value === 'object' ? value : {};
  const prev = previous && typeof previous === 'object' ? previous : DEFAULT_STREAM_SETTINGS;
  const qualities = original ? ['auto', 'sharp', 'smooth', 'original'] : STREAM_SETTINGS.quality;
  const fps = Number(source.fps);
  const height = Number(source.height);
  const quality = source.quality;
  return {
    fps: STREAM_SETTINGS.fps.includes(fps) ? fps : STREAM_SETTINGS.fps.includes(Number(prev.fps)) ? Number(prev.fps) : DEFAULT_STREAM_SETTINGS.fps,
    height: STREAM_SETTINGS.height.includes(height) ? height : STREAM_SETTINGS.height.includes(Number(prev.height)) ? Number(prev.height) : DEFAULT_STREAM_SETTINGS.height,
    quality: qualities.includes(quality) ? quality : qualities.includes(prev.quality) ? prev.quality : DEFAULT_STREAM_SETTINGS.quality,
  };
}

export function jpegQualityFor(quality) {
  return JPEG_QUALITY[quality] ?? JPEG_QUALITY.auto;
}

/** JPEG quality ladder for one capture: preferred quality first, then smaller variants. */
export function qualityLadder(quality) {
  const base = jpegQualityFor(quality);
  const ladder = [];
  for (const candidate of [base, Math.round(base * 7 / 10), Math.round(base / 2), 30, 20, 15]) {
    const value = Math.max(15, Math.min(100, candidate));
    if (!ladder.includes(value)) ladder.push(value);
  }
  return ladder;
}

export function encodeFrameHeader({ flags = 0, quality = 0, encoding = FRAME_ENCODING_JPEG, frameSeq, tsMs, width, height, epoch = 0 }) {
  if (!Number.isInteger(frameSeq) || frameSeq < 1 || frameSeq > 0xffffffff) throw new FrameStreamError('FRAME_SEQUENCE_INVALID', 'frame_seq 必须是 1..2^32-1 的整数。');
  if (!Number.isInteger(width) || width < 1 || width > 1920) throw new FrameStreamError('FRAME_SIZE_INVALID', '帧宽度超出限制。');
  if (!Number.isInteger(height) || height < 1 || height > 1080) throw new FrameStreamError('FRAME_SIZE_INVALID', '帧高度超出限制。');
  if (encoding !== FRAME_ENCODING_JPEG && encoding !== FRAME_ENCODING_PNG) throw new FrameStreamError('FRAME_ENCODING_UNSUPPORTED', '不支持的帧编码。');
  if (!Number.isInteger(quality) || quality < 0 || quality > 100) throw new FrameStreamError('FRAME_QUALITY_INVALID', 'JPEG 质量超出限制。');
  if (encoding === FRAME_ENCODING_PNG && quality !== 0) throw new FrameStreamError('FRAME_QUALITY_INVALID', 'PNG 帧的质量字段必须为 0。');
  const header = Buffer.alloc(FRAME_HEADER_BYTES);
  header.writeUInt32BE(FRAME_MAGIC, 0);
  header.writeUInt8(FRAME_VERSION, 4);
  header.writeUInt8(encoding, 5);
  header.writeUInt8(flags & 0xff, 6);
  header.writeUInt8(quality, 7);
  header.writeUInt32BE(frameSeq, 8);
  header.writeUInt32BE(tsMs >>> 0, 12);
  header.writeUInt16BE(width, 16);
  header.writeUInt16BE(height, 18);
  if (!Number.isInteger(epoch) || epoch < 0 || epoch > 0xffffffff) throw new FrameStreamError('FRAME_EPOCH_INVALID', 'Invalid tab epoch');
  header.writeUInt32BE(epoch, 20);
  return header;
}

export function decodeFrameHeader(buffer) {
  const bytes = Buffer.isBuffer(buffer) ? buffer : Buffer.from(buffer ?? []);
  if (bytes.length < FRAME_HEADER_BYTES) throw new FrameStreamError('FRAME_HEADER_TRUNCATED', '帧头不足 24 字节。');
  if (bytes.readUInt32BE(0) !== FRAME_MAGIC) throw new FrameStreamError('FRAME_MAGIC_INVALID', '帧头 magic 不是 BPF1。');
  const version = bytes.readUInt8(4);
  if (version !== FRAME_VERSION) throw new FrameStreamError('FRAME_VERSION_UNSUPPORTED', '不支持的帧版本。');
  const encoding = bytes.readUInt8(5);
  if (encoding !== FRAME_ENCODING_JPEG && encoding !== FRAME_ENCODING_PNG) throw new FrameStreamError('FRAME_ENCODING_UNSUPPORTED', '不支持的帧编码。');
  const frameSeq = bytes.readUInt32BE(8);
  if (frameSeq < 1) throw new FrameStreamError('FRAME_SEQUENCE_INVALID', 'frame_seq 必须从 1 开始。');
  const width = bytes.readUInt16BE(16);
  const height = bytes.readUInt16BE(18);
  if (width < 1 || width > 1920 || height < 1 || height > 1080) throw new FrameStreamError('FRAME_SIZE_INVALID', '帧尺寸超出限制。');
  const epoch = bytes.readUInt32BE(20);
  return {
    version,
    encoding,
    flags: bytes.readUInt8(6),
    quality: bytes.readUInt8(7),
    frameSeq,
    tsMs: bytes.readUInt32BE(12),
    width,
    height,
    payloadBytes: bytes.length - FRAME_HEADER_BYTES,
    ...(epoch ? { epoch } : {}),
  };
}

/** One WebSocket binary message: 24-byte header followed by the encoded image. */
export function encodeFrameMessage({ flags, quality, encoding, frameSeq, tsMs, width, height, epoch = 0, payload, maxFrameBytes = MAX_FRAME_BYTES }) {
  const body = Buffer.isBuffer(payload) ? payload : Buffer.from(payload ?? []);
  if (body.length < 3 || body.length > maxFrameBytes) throw new FrameStreamError('FRAME_PAYLOAD_INVALID', '帧图像大小超出限制。');
  return Buffer.concat([encodeFrameHeader({ flags, quality, encoding, frameSeq, tsMs, width, height, epoch }), body]);
}

export function decodeFrameMessage(message) {
  const bytes = Buffer.isBuffer(message) ? message : Buffer.from(message ?? []);
  return { header: decodeFrameHeader(bytes), payload: bytes.subarray(FRAME_HEADER_BYTES) };
}

function isoNow() {
  return new Date().toISOString();
}

/**
 * Owns one outbound WebSocket for one open preview. The Hub is the only authority
 * for settings revisions; this client applies the latest message and echoes the
 * actual applied values.
 */
export class BrowserPreviewStream {
  #options;
  #ws = null;
  #closed = false;
  #welcomed = false;
  #settings = { ...DEFAULT_STREAM_SETTINGS };
  #revision = 0;
  #viewers = 0;
  #frameSeq = 0;
  #openedAt;
  #pumpTimer = null;
  #statsTimer = null;
  #reconnectTimer = null;
  #reconnectAttempt = 0;
  #capturing = false;
  #applyChain = Promise.resolve();
  #pageLock = Promise.resolve();
  #connectionSeq = 0;
  #connectionGeneration = 0;
  #welcomeTimer = null;
  #pendingSettingsFrame = false;
  #windowStart = 0;
  #windowSent = 0;
  #dropped = 0;
  #jpegQuality = jpegQualityFor(DEFAULT_STREAM_SETTINGS.quality);
  #maxFrameBytes = MAX_FRAME_BYTES;
  #negotiatedMaxFrameBytes = MAX_FRAME_BYTES;
  #original = false;
  #layoutViewport = false;
  #navigationNotice = false;
  #tabs = false;
  #tabsEpoch = 0;
  #lastEncoding = 'image/jpeg';

  constructor(options = {}) {
    if (!options.url || !options.previewId) throw new FrameStreamError('STREAM_OPTIONS_INVALID', '缺少流地址或 preview_id。');
    this.#options = {
      socketFactory: (url, options) => new globalThis.WebSocket(url, options),
      now: () => performance.now(),
      setTimeout: setTimeout,
      clearTimeout: clearTimeout,
      maxBufferedBytes: 1 << 20,
      maxFrameBytes: MAX_FRAME_BYTES,
      interactive: false,
      statsIntervalMs: 1000,
      reconnectMs: [1000, 2000, 5000, 10000],
      welcomeTimeoutMs: 10000,
      ...options,
    };
    this.#openedAt = options.openedAt ?? this.#options.now();
    if (!this.#options.capture || !this.#options.applySettings) throw new FrameStreamError('STREAM_OPTIONS_INVALID', '流必须提供 capture 与 applySettings。');
  }

  get previewId() { return this.#options.previewId; }
  get frameSeq() { return this.#frameSeq; }
  get connected() { return this.#ws?.readyState === 1; }
  get settings() { return { ...this.#settings }; }

  start() {
    if (this.#closed) return;
    this.#connect();
  }

  #connect() {
    if (this.#closed) return;
    const { socketFactory, url, token, previewId } = this.#options;
    let socket;
    try {
      const headers = token ? { Authorization: `Bearer ${token}` } : {};
      // The gateway only lifts the legacy 768 KiB ceiling for connections that opt in.
      if (this.#options.interactive) headers['X-HarnessHub-Browser-Interactive'] = '1';
      socket = socketFactory(url, { protocols: [STREAM_PROTOCOL], headers });
    } catch {
      this.#scheduleReconnect();
      return;
    }
    socket.binaryType = 'arraybuffer';
    const generation = ++this.#connectionSeq;
    socket.__harnessHubGeneration = generation;
    this.#connectionGeneration = generation;
    this.#ws = socket;
    this.#armWelcomeTimeout(socket);
    socket.addEventListener('open', () => {
      if (this.#ws !== socket || this.#closed) return;
      this.#sendJson({
        type: 'hello',
        protocol: 1,
        preview_id: previewId,
        ...this.#options.hello,
        capabilities: this.#options.interactive
          ? ['frame-stream-v1', 'settings-v1', 'control-v1', 'quality-original-v1', 'layout-viewport-v1', 'navigation-notice-v1',
            ...(this.#options.tabs ? ['tabs-v1'] : [])]
          : ['frame-stream-v1', 'settings-v1'],
        // Declare this Receiver's ceiling on every (re)connect; welcome/settings choose what is used.
        ...(this.#options.interactive ? { max_frame_bytes: this.#options.maxFrameBytesCapability ?? MAX_FRAME_BYTES_NEGOTIATED } : {}),
        last_frame_seq: this.#frameSeq,
        actual: { fps: this.#measuredFps(), width: this.#options.viewport?.()?.width ?? 1280, height: this.#options.viewport?.()?.height ?? 720,
          quality: this.#settings.quality, ...(this.#options.interactive ? { encoding: this.#lastEncoding } : {}) },
      });
    });
    socket.addEventListener('message', event => {
      if (this.#ws !== socket || this.#closed) return;
      if (typeof event.data !== 'string' || event.data.length > MAX_CONTROL_MESSAGE_BYTES) return;
      let message;
      try { message = JSON.parse(event.data); } catch { return; }
      void this.#onControl(message, socket);
    });
    socket.addEventListener('close', event => {
      if (this.#ws !== socket) return;
      this.#ws = null;
      this.#clearWelcomeTimeout();
      this.#stopPump();
      this.#tabs = false;
      this.#tabsEpoch = 0;
      if (this.#closed) return;
      if ([4401, 4403, 4404, 4409, 4410, 4422].includes(event.code)) {
        this.#terminate(event.code, event.reason || 'authorization_revoked');
        return;
      }
      this.#options.onState?.({ state: 'degraded', code: event.code });
      this.#welcomed = false;
      this.#scheduleReconnect();
    });
    socket.addEventListener('error', () => { /* close always follows; reconnect is handled there. */ });
  }

  async #onControl(message, socket) {
    if (!this.#isCurrent(socket)) return;
    const context = { socket };
    switch (message?.type) {
      case 'welcome': {
        this.#clearWelcomeTimeout();
        this.#welcomed = true;
        this.#reconnectAttempt = 0;
        this.#viewers = Number.isInteger(message.viewer_count) ? message.viewer_count : 0;
        // The welcome is the single authority for the negotiated frame ceiling and codec support.
        if (Array.isArray(message.capabilities) && message.capabilities.includes('quality-original-v1')
          && this.#options.interactive) this.#original = true;
        // Layout size is only sent after the Hub confirms the capability in welcome.
        if (Array.isArray(message.capabilities) && message.capabilities.includes('layout-viewport-v1')
          && this.#options.interactive) this.#layoutViewport = true;
        this.#navigationNotice = this.#options.interactive && Array.isArray(message.capabilities)
          && message.capabilities.includes('navigation-notice-v1');
        this.#tabs = this.#options.interactive && this.#options.tabs === true && Array.isArray(message.capabilities)
          && message.capabilities.includes('tabs-v1');
        this.#tabsEpoch = 0;
        if (Number.isSafeInteger(message.max_frame_bytes)) {
          this.#negotiatedMaxFrameBytes = Math.max(MAX_FRAME_BYTES, Math.min(MAX_FRAME_BYTES_NEGOTIATED, message.max_frame_bytes));
          this.#maxFrameBytes = this.#negotiatedMaxFrameBytes;
        }
        await this.#queueApply(message.settings, Number.isInteger(message.settings?.revision) ? message.settings.revision : 1, context,
          { reset: true });
        // The socket may have closed while the viewport change was in flight: a stale welcome
        // must never stop the HTTP fallback or start a pump for a dead connection.
        if (!this.#isCurrent(socket)) return;
        await this.#options.onTabsNegotiated?.(this.#tabs);
        if (!this.#isCurrent(socket)) return;
        this.#options.onViewers?.(this.#viewers);
        this.#options.onState?.({ state: 'streaming', viewers: this.#viewers });
        this.#startPump();
        this.#startStats();
        return;
      }
      case 'settings':
        if (Number.isInteger(message.revision) && message.revision < this.#revision) return;
        // The Hub may lower the effective ceiling per settings; never above the negotiated one.
        if (Number.isSafeInteger(message.max_frame_bytes))
          this.#maxFrameBytes = Math.max(MAX_FRAME_BYTES, Math.min(this.#negotiatedMaxFrameBytes, message.max_frame_bytes));
        await this.#queueApply(message, Number.isInteger(message.revision) ? message.revision : this.#revision + 1, context);
        return;
      case 'viewers':
        this.#viewers = Number.isInteger(message.count) ? Math.max(0, message.count) : 0;
        this.#options.onViewers?.(this.#viewers);
        if (this.#viewers > 0 && this.#welcomed) this.#startPump();
        return;
      case 'control': {
        // The Hub is the single control authority; the Receiver applies and echoes what it did.
        if (typeof this.#options.onControl !== 'function') return;
        const state = await this.#options.onControl(message);
        if (state) this.#sendJson(state, socket);
        return;
      }
      case 'input': {
        if (typeof this.#options.onInput !== 'function') return;
        const ack = await this.#options.onInput(message);
        if (ack) this.#sendJson(ack, socket);
        return;
      }
      case 'tab_action': {
        if (!this.#tabs || typeof this.#options.onTabAction !== 'function') return;
        const ack = await this.#options.onTabAction(message);
        if (ack) this.#sendJson(ack, socket);
        return;
      }
      case 'browser_login_prepare': {
        if (typeof this.#options.onLoginPrepare !== 'function') return;
        const prepared = await this.#options.onLoginPrepare(message);
        if (prepared) this.#sendJson(prepared, socket);
        return;
      }
      case 'login_request': {
        if (typeof this.#options.onLoginRequest !== 'function') return;
        const result = await this.#options.onLoginRequest(message);
        if (result) this.#sendJson(result, socket);
        return;
      }
      default:
        return;
    }
  }

  #queueApply(value, revision, context, { reset = false } = {}) {
    const task = this.#applyChain.then(() => {
      if (!this.#isCurrent(context?.socket)) return;
      return this.#apply(value, revision, context, reset);
    });
    this.#applyChain = task.catch(() => {});
    return task;
  }

  /** Capture and viewport changes share one lock, so a resize never lands inside a screenshot. */
  #withPage(operation) {
    if (typeof this.#options.withPage === 'function') return this.#options.withPage(operation);
    const previous = this.#pageLock;
    let release;
    this.#pageLock = new Promise(resolve => { release = resolve; });
    return previous.then(operation).finally(release);
  }

  #isCurrent(socket) {
    return !this.#closed && socket != null && this.#ws === socket
      && socket.__harnessHubGeneration === this.#connectionGeneration;
  }

  async #apply(value, revision, context, reset = false) {
    const targetRevision = Number.isInteger(revision) ? revision : this.#revision + 1;
    // A welcome is authoritative for its own connection: a Hub restart or a TTL re-created
    // preview may legitimately restart revisions at 1 after this client saw a higher value.
    if (!reset && targetRevision < this.#revision) return;
    const settings = normalizeStreamSettings(value, this.#settings, { original: this.#original });
    let actual = { ...(this.#options.viewport?.() ?? { width: 1280, height: 720 }), quality: this.#settings.quality };

    if (this.#options.interactive) actual.encoding = this.#lastEncoding;
    if (this.#layoutViewport) actual.viewport = { ...(this.#options.viewport?.() ?? { width: 1280, height: 720 }) };
    let appliedSettings = false;
    try {
      const applied = await this.#withPage(() => this.#options.applySettings({ ...settings, revision: targetRevision }));
      if (applied && Number.isInteger(applied.width) && Number.isInteger(applied.height)) {
        actual = { width: applied.width, height: applied.height, quality: applied.quality ?? settings.quality,
          ...(this.#options.interactive ? { encoding: applied.encoding ?? this.#lastEncoding } : {}),
          ...(this.#layoutViewport ? { viewport: { ...(this.#options.viewport?.() ?? { width: 1280, height: 720 }) } } : {}) };
        this.#settings = settings;
        this.#jpegQuality = jpegQualityFor(settings.quality);
        appliedSettings = true;
      }
    } catch {
      // A failed viewport change is not a fake success: echo the still-effective values.
    }
    this.#revision = reset ? targetRevision : Math.max(this.#revision, targetRevision);
    this.#pendingSettingsFrame = appliedSettings;
    this.#sendJson({
      type: 'applied',
      revision: targetRevision,
      actual: { fps: this.#measuredFps(), width: actual.width, height: actual.height, quality: actual.quality,
        ...(this.#options.interactive ? { encoding: actual.encoding } : {}),
        ...(this.#layoutViewport ? { viewport: actual.viewport ?? { ...(this.#options.viewport?.() ?? { width: 1280, height: 720 }) } } : {}) },
    }, context?.socket);
  }

  #startPump() {
    if (this.#pumpTimer || this.#closed) return;
    this.#scheduleFrame(0);
  }

  #stopPump() {
    if (this.#pumpTimer) this.#options.clearTimeout(this.#pumpTimer);
    this.#pumpTimer = null;
    if (this.#statsTimer) clearInterval(this.#statsTimer);
    this.#statsTimer = null;
    if (this.#reconnectTimer) this.#options.clearTimeout(this.#reconnectTimer);
    this.#reconnectTimer = null;
  }

  #scheduleFrame(delayMs = 0) {
    if (this.#closed || !this.#welcomed || this.#viewers <= 0) return;
    this.#pumpTimer = this.#options.setTimeout(() => {
      this.#pumpTimer = null;
      void this.#pump();
    }, delayMs);
    this.#pumpTimer?.unref?.();
  }

  async #pump() {
    if (this.#closed || !this.#welcomed) return;
    if (this.#viewers <= 0) { this.#scheduleFrame(1000); return; }
    const socket = this.#ws;
    if (!socket || socket.readyState !== 1) { this.#scheduleFrame(1000); return; }
    if (this.#capturing) { this.#scheduleFrame(this.#intervalMs()); return; }
    if ((socket.bufferedAmount ?? 0) > this.#options.maxBufferedBytes) {
      this.#dropped += 1;
      this.#scheduleFrame(this.#intervalMs());
      return;
    }
    this.#capturing = true;
    const started = this.#options.now();
    try {
      const frame = await this.#withPage(() => this.#options.capture(this.#maxFrameBytes));
      if (!frame?.bytes?.length) { this.#dropped += 1; return; }
      if (frame.bytes.length > this.#maxFrameBytes) { this.#dropped += 1; return; }
      if (this.#closed || this.#ws !== socket || socket.readyState !== 1) { this.#dropped += 1; return; }
      // A switch can publish a newer tabs_state while the capture is finishing. Never send
      // an image for a different epoch or without a successfully published matching state.
      if (this.#tabs && (!frame.epoch || frame.epoch !== this.#tabsEpoch)) { this.#dropped += 1; return; }
      const width = frame.width ?? this.#options.viewport?.()?.width ?? 1280;
      const height = frame.height ?? this.#options.viewport?.()?.height ?? 720;
      this.#frameSeq += 1;
      const flags = this.#pendingSettingsFrame ? FRAME_FLAG_SETTINGS : 0;
      this.#pendingSettingsFrame = false;
      const png = frame.encoding === 'png';
      this.#lastEncoding = png ? 'image/png' : 'image/jpeg';
      const message = encodeFrameMessage({
        flags,
        encoding: png ? FRAME_ENCODING_PNG : FRAME_ENCODING_JPEG,
        quality: png ? 0 : frame.quality ?? this.#jpegQuality,
        frameSeq: this.#frameSeq,
        tsMs: this.#options.now() - this.#openedAt,
        width,
        height,
        epoch: this.#tabs ? frame.epoch : 0,
        payload: frame.bytes,
        maxFrameBytes: this.#maxFrameBytes,
      });
      socket.send(message);
      this.#windowSent += 1;
    } catch {
      this.#dropped += 1;
    } finally {
      this.#capturing = false;
      const elapsed = this.#options.now() - started;
      this.#scheduleFrame(Math.max(0, this.#intervalMs() - elapsed));
    }
  }

  #intervalMs() { return Math.round(1000 / this.#settings.fps); }

  #startStats() {
    if (this.#statsTimer) return;
    this.#windowStart = this.#options.now();
    this.#windowSent = 0;
    this.#statsTimer = setInterval(() => {
      if (this.#closed) return;
      const now = this.#options.now();
      const elapsed = Math.max(1, now - this.#windowStart);
      const actualFps = Math.round((this.#windowSent * 1000 / elapsed) * 10) / 10;
      this.#windowStart = now;
      this.#windowSent = 0;
      const viewport = this.#options.viewport?.() ?? { width: 1280, height: 720 };
      this.#sendJson({
        type: 'stats',
        actual_fps: this.#viewers > 0 ? actualFps : 0,
        width: viewport.width,
        height: viewport.height,
        quality: this.#settings.quality,
        jpeg_quality: this.#lastEncoding === 'image/png' ? 0 : this.#options.jpegQuality?.() ?? this.#jpegQuality,
        ...(this.#options.interactive ? { encoding: this.#lastEncoding } : {}),
        ...(this.#layoutViewport ? { viewport: { ...viewport } } : {}),
        dropped: this.#dropped,
        buffered_bytes: this.#ws?.bufferedAmount ?? 0,
      });
    }, this.#options.statsIntervalMs);
    this.#statsTimer?.unref?.();
  }

  notifyNavigationBlocked(reason) {
    if (this.#welcomed && this.#navigationNotice && ['navigation_blocked', 'popup_blocked'].includes(reason))
      this.#sendJson({ type: 'navigation_notice', reason });
  }

  notifyTabsState(state) {
    if (!this.#welcomed || !this.#tabs || !state?.epoch) return false;
    if (!this.#sendJson(state)) return false;
    this.#tabsEpoch = state.epoch;
    return true;
  }

  #measuredFps() {
    const elapsed = Math.max(1, this.#options.now() - this.#windowStart);
    return Math.round((this.#windowSent * 1000 / elapsed) * 10) / 10;
  }

  #scheduleReconnect() {
    if (this.#closed || this.#reconnectTimer) return;
    const attempts = this.#options.reconnectMs;
    const delayMs = attempts[Math.min(this.#reconnectAttempt, attempts.length - 1)];
    this.#reconnectAttempt += 1;
    this.#reconnectTimer = this.#options.setTimeout(() => {
      this.#reconnectTimer = null;
      this.#connect();
    }, delayMs);
    this.#reconnectTimer?.unref?.();
  }

  #armWelcomeTimeout(socket) {
    this.#clearWelcomeTimeout();
    this.#welcomeTimer = this.#options.setTimeout(() => {
      this.#welcomeTimer = null;
      if (this.#ws !== socket || this.#welcomed || this.#closed) return;
      // Handshake or hello stalled (proxy, Hub restart): drop this socket and retry, while the
      // HTTP snapshot path keeps the preview alive.
      this.#ws = null;
      this.#welcomed = false;
      try { socket.close(4001, 'welcome_timeout'); } catch { /* connecting socket */ }
      this.#options.onState?.({ state: 'degraded', code: 4001 });
      this.#scheduleReconnect();
    }, this.#options.welcomeTimeoutMs);
    this.#welcomeTimer?.unref?.();
  }

  #clearWelcomeTimeout() {
    if (!this.#welcomeTimer) return;
    this.#options.clearTimeout(this.#welcomeTimer);
    this.#welcomeTimer = null;
  }

  #terminate(code, reason) {
    if (this.#closed) return;
    this.#closed = true;
    this.#clearWelcomeTimeout();
    this.#stopPump();
    try { this.#ws?.close(1000, 'terminated'); } catch { /* already closed */ }
    this.#ws = null;
    this.#options.onTerminate?.({ code, reason });
  }

  stop() {
    if (this.#closed) return;
    this.#closed = true;
    this.#clearWelcomeTimeout();
    this.#stopPump();
    try { this.#ws?.close(1000, 'preview_closed'); } catch { /* already closed */ }
    this.#ws = null;
    this.#options.onState?.({ state: 'closed', at: isoNow() });
  }

  #sendJson(message, onlySocket = null) {
    const socket = onlySocket ?? this.#ws;
    if (!socket || socket !== this.#ws || socket.readyState !== 1) return false;
    try {
      socket.send(JSON.stringify(message));
      return true;
    } catch {
      return false;
    }
  }
}
