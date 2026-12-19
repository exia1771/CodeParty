// Strict JSON-RPC 2.0 peer over line-delimited stdio.
//
// Every stdout line must be a valid JSON-RPC frame. Rejections carry metadata only
// (reason + length): the raw line could contain chat text, a token or a prompt and
// must never reach a log.
import { EventEmitter } from 'node:events';

const MAX_LINE_BYTES = 8 * 1024 * 1024;
const MAX_TOMBSTONES = 200;

export class AcpProtocolError extends Error {
  constructor(message, code) {
    super(message);
    this.name = 'AcpProtocolError';
    this.code = code;
  }
}

export class AcpPeer extends EventEmitter {
  #input;
  #output;
  #nextId = 0;
  #pending = new Map();
  #tombstones = new Set();
  #closedSessions = new Set();
  #noise = 0;
  #closed = false;
  #incoming = new Map();
  #incomingDone = new Set();
  #prompts = new Map();

  constructor(input, output) {
    super();
    this.#input = input;
    this.#output = output;
    this.#wire();
  }

  get noiseCount() {
    return this.#noise;
  }

  get closed() {
    return this.#closed;
  }

  activePrompt(sessionId) { return this.#prompts.get(sessionId) ?? null; }

  #endPrompt(token, reason) {
    if (!token || !token.active) return;
    token.active = false;
    if (this.#prompts.get(token.sessionId) === token) this.#prompts.delete(token.sessionId);
    // Synchronous boundary: even the next frame in the same stdout chunk sees the turn ended.
    this.emit('prompt-ended', { token, sessionId: token.sessionId, reason });
    for (const incoming of [...this.#incoming.values()]) {
      if (incoming.prompt === token) incoming.respond({ outcome: { outcome: 'cancelled' } });
    }
  }

  #wire() {
    let buffer = '';
    this.#input.setEncoding?.('utf8');
    this.#input.on('data', chunk => {
      buffer += chunk;
      let newline;
      while ((newline = buffer.indexOf('\n')) >= 0) {
        const line = buffer.slice(0, newline);
        buffer = buffer.slice(newline + 1);
        this.#receive(line);
      }
      if (buffer.length > MAX_LINE_BYTES) {
        this.#note('line-too-long', buffer.length);
        buffer = '';
      }
    });
    this.#input.on('end', () => {
      if (buffer.trim().length > 0) this.#note('truncated-frame', buffer.length);
      this.#shutdown('PROCESS_EXIT');
    });
    this.#input.on('error', () => this.#shutdown('PROCESS_IO_FAILED'));
    // A launcher can exit before the initialize frame reaches its stdin.
    this.#output.on('error', () => this.#shutdown('PROCESS_IO_FAILED'));
  }

  #note(reason, length) {
    this.#noise += 1;
    this.emit('noise', { reason, length });
  }

  #receive(line) {
    if (line.trim().length === 0) return;
    let frame;
    try {
      frame = JSON.parse(line);
    } catch {
      this.#note('invalid-json', line.length);
      return;
    }
    if (frame === null || typeof frame !== 'object' || Array.isArray(frame) || frame.jsonrpc !== '2.0') {
      this.#note('invalid-frame', line.length);
      return;
    }
    if (typeof frame.method === 'string') {
      if (frame.id === undefined) {
        this.emit('notification', frame);
        return;
      }
      if (this.#incoming.has(frame.id) || this.#incomingDone.has(frame.id)) {
        this.#note('duplicate-request-id', line.length);
        return;
      }
      const sessionId = frame.params?.sessionId;
      if (this.#closedSessions.has(sessionId)) return;
      const incoming = { sessionId, prompt: this.activePrompt(sessionId), done: false };
      const respond = (result, error) => {
        if (incoming.done || this.#closed || this.#closedSessions.has(frame.params?.sessionId)) return false;
        if (frame.method === 'session/request_permission' && result?.outcome?.outcome === 'selected' &&
            (!incoming.prompt?.active || this.activePrompt(frame.params?.sessionId) !== incoming.prompt)) return false;
        incoming.done = true;
        this.#incoming.delete(frame.id);
        this.#incomingDone.add(frame.id);
        // Keep response callbacks single-use even if the native side reuses an old id.
        if (this.#incomingDone.size > 10000) this.#shutdown('REQUEST_LIMIT');
        return this.#write(error === undefined
          ? { jsonrpc: '2.0', id: frame.id, result }
          : { jsonrpc: '2.0', id: frame.id, error });
      };
      incoming.respond = respond;
      this.#incoming.set(frame.id, incoming);
      this.emit('request', frame, respond, { promptToken: incoming.prompt, isPending: () => !incoming.done && !this.#closed });
      return;
    }
    if (frame.id === undefined) {
      this.#note('unroutable-frame', line.length);
      return;
    }
    const hasResult = Object.hasOwn(frame, 'result');
    const hasError = Object.hasOwn(frame, 'error');
    if (hasResult === hasError) {
      this.#note('invalid-response-frame', line.length);
      return;
    }
    const waiter = this.#pending.get(frame.id);
    if (!waiter) {
      if (!this.#tombstones.has(frame.id)) this.#note('unknown-response-id', line.length);
      return;
    }
    this.#pending.delete(frame.id);
    clearTimeout(waiter.timer);
    if (waiter.prompt) this.#endPrompt(waiter.prompt, hasError ? 'error' : frame.result?.stopReason ?? 'completed');
    if (hasError) waiter.reject(new AcpProtocolError(`RPC ${frame.error?.code ?? 'error'} on ${waiter.method}`, frame.error?.code));
    else {
      // A restored session reuses its ID. Retire old callbacks before accepting
      // requests from the next generation, even in the same chunk of stdout.
      if (waiter.method === 'session/close' && waiter.sessionId) {
        this.#closedSessions.add(waiter.sessionId);
        for (const [id, incoming] of this.#incoming) {
          if (incoming.sessionId !== waiter.sessionId) continue;
          incoming.done = true;
          this.#incoming.delete(id);
        }
      }
      if (waiter.method === 'session/resume') this.#closedSessions.delete(waiter.sessionId);
      waiter.resolve(frame.result);
    }
  }

  #write(frame) {
    if (this.#closed) return false;
    return this.#output.write(`${JSON.stringify(frame)}\n`);
  }

  request(method, params, timeoutMs = 120000) {
    if (this.#closed) return Promise.reject(new AcpProtocolError('Peer is closed.', 'PEER_CLOSED'));
    const id = ++this.#nextId;
    let prompt = null;
    if (method === 'session/prompt') {
      if (this.#prompts.has(params?.sessionId)) return Promise.reject(new AcpProtocolError('A prompt is already active for this session.', 'PROMPT_ACTIVE'));
      prompt = { sessionId: params?.sessionId, id, active: true };
      this.#prompts.set(params?.sessionId, prompt);
    }
    if (method === 'session/close') this.#endPrompt(this.activePrompt(params?.sessionId), 'cancelled');
    const request = new Promise((resolve, reject) => {
      const timer = method === 'session/prompt' ? null : setTimeout(() => {
        this.#pending.delete(id);
        if (prompt) this.#endPrompt(prompt, 'timeout');
        // A late answer to a timed-out request is expected; do not call it noise.
        this.#tombstones.add(id);
        if (this.#tombstones.size > MAX_TOMBSTONES) this.#tombstones.delete(this.#tombstones.values().next().value);
        reject(new AcpProtocolError(`Timeout waiting for ${method}.`, 'TIMEOUT'));
      }, timeoutMs);
      this.#pending.set(id, { resolve, reject, timer, method, prompt, sessionId: params?.sessionId });
      this.#write({ jsonrpc: '2.0', id, method, params });
    });
    return request;
  }

  notify(method, params) {
    if (method === 'session/cancel') this.#endPrompt(this.activePrompt(params?.sessionId), 'cancelled');
    return this.#write({ jsonrpc: '2.0', method, params });
  }

  failPending(code) {
    this.#shutdown(code);
  }

  close() {
    this.#shutdown('PEER_CLOSED');
  }

  #shutdown(code) {
    const first = !this.#closed;
    this.#closed = true;
    for (const token of [...this.#prompts.values()]) this.#endPrompt(token, code);
    if (first) {
      this.emit('closed', { code });
    }
    for (const waiter of this.#pending.values()) {
      clearTimeout(waiter.timer);
      waiter.reject(new AcpProtocolError(`${code}: ${waiter.method}`, code));
    }
    this.#pending.clear();
    this.#incoming.clear();
  }
}
