// Strict JSON-RPC 2.0 peer over line-delimited stdio for Antigravity ACP.
//
// Every stdout line must be a valid JSON-RPC 2.0 frame. Protocol violations carry
// metadata only (reason + byte length): raw stdout lines could contain prompts,
// chat messages or tokens and must never be logged.
import { EventEmitter } from 'node:events';

const MAX_LINE_BYTES = 16 * 1024 * 1024;
const MAX_TOMBSTONES = 200;
const MAX_COMPLETED_REQUESTS = 10_000;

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
  #incoming = new Map();
  #incomingDone = new Set();
  #prompts = new Map();
  #closed = false;
  #noise = 0;

  constructor(input, output) {
    super();
    this.#input = input;
    this.#output = output;
    this.#wire();
  }

  get closed() {
    return this.#closed;
  }

  get noiseCount() {
    return this.#noise;
  }

  activePrompt(sessionId) {
    return this.#prompts.get(sessionId) ?? null;
  }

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

  #note(reason, length) {
    this.#noise += 1;
    this.emit('noise', { reason, length });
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
        const length = Buffer.byteLength(buffer, 'utf8');
        buffer = '';
        this.#note('line-too-long', length);
      }
    });
    this.#input.on('end', () => {
      if (buffer.trim().length > 0) {
        this.#note('truncated-frame', Buffer.byteLength(buffer, 'utf8'));
      }
      this.#shutdown('PROCESS_EXIT');
    });
    this.#input.on('error', () => this.#shutdown('PROCESS_IO_FAILED'));
    this.#output.on('error', () => this.#shutdown('PROCESS_IO_FAILED'));
    this.#output.on('close', () => this.#shutdown('PROCESS_IO_FAILED'));
  }

  #shutdown(code) {
    const first = !this.#closed;
    this.#closed = true;
    for (const token of [...this.#prompts.values()]) this.#endPrompt(token, code);
    if (first) {
      this.emit('closed', { code });
    }
    for (const waiter of this.#pending.values()) {
      if (waiter.timer) clearTimeout(waiter.timer);
      waiter.reject(new AcpProtocolError(`Peer closed (${code}).`, code));
    }
    this.#pending.clear();
    this.#incoming.clear();
  }

  #receive(line) {
    const trimmed = line.trim();
    if (trimmed.length === 0) return;
    const byteLength = Buffer.byteLength(line, 'utf8');
    let frame;
    try {
      frame = JSON.parse(trimmed);
    } catch {
      this.#note('invalid-json', byteLength);
      return;
    }
    if (!frame || typeof frame !== 'object' || Array.isArray(frame) || frame.jsonrpc !== '2.0') {
      this.#note('invalid-frame', byteLength);
      return;
    }

    // Incoming request or notification from the ACP server
    if (typeof frame.method === 'string') {
      if (frame.id === undefined) {
        this.emit('notification', frame);
        return;
      }
      if (this.#incoming.has(frame.id) || this.#incomingDone.has(frame.id)) {
        this.#note('duplicate-request-id', byteLength);
        return;
      }
      const sessionId = frame.params?.sessionId;
      const incoming = { prompt: this.activePrompt(sessionId), done: false };
      const isPending = () => !incoming.done
        && !this.#closed
        && !this.#closedSessions.has(sessionId)
        && (frame.method !== 'session/request_permission'
          || (Boolean(incoming.prompt?.active) && this.activePrompt(sessionId) === incoming.prompt));
      const respond = (result, error) => {
        if (incoming.done || this.#closed || this.#closedSessions.has(sessionId)) return false;
        if (frame.method === 'session/request_permission' && result?.outcome?.outcome === 'selected'
          && (!incoming.prompt?.active || this.activePrompt(sessionId) !== incoming.prompt)) {
          return false;
        }
        incoming.done = true;
        this.#incoming.delete(frame.id);
        this.#incomingDone.add(frame.id);
        if (this.#incomingDone.size > MAX_COMPLETED_REQUESTS) {
          this.#incomingDone.delete(this.#incomingDone.values().next().value);
        }
        return this.#write(error === undefined
          ? { jsonrpc: '2.0', id: frame.id, result }
          : { jsonrpc: '2.0', id: frame.id, error });
      };
      incoming.respond = respond;
      this.#incoming.set(frame.id, incoming);
      this.emit('request', frame, respond, { promptToken: incoming.prompt, isPending });
      return;
    }

    // Response to an outbound request
    if (frame.id === undefined) {
      this.#note('unroutable-frame', byteLength);
      return;
    }
    const hasResult = Object.hasOwn(frame, 'result');
    const hasError = Object.hasOwn(frame, 'error');
    if (hasResult === hasError) {
      this.#note('invalid-response-frame', byteLength);
      return;
    }
    const waiter = this.#pending.get(frame.id);
    if (!waiter) {
      if (!this.#tombstones.has(frame.id)) this.#note('unknown-response-id', byteLength);
      return;
    }
    this.#pending.delete(frame.id);
    if (waiter.timer) clearTimeout(waiter.timer);
    if (waiter.prompt) {
      waiter.prompt.pending.delete(frame.id);
      if (!waiter.prompt.pending.size) {
        this.#endPrompt(waiter.prompt, hasError ? 'error' : frame.result?.stopReason ?? 'completed');
      }
    }
    if (hasError) {
      waiter.reject(new AcpProtocolError(
        frame.error?.message || `RPC error ${frame.error?.code ?? 'unknown'} on ${waiter.method}`,
        frame.error?.code,
      ));
    } else {
      waiter.resolve(frame.result);
    }
  }

  #write(frame) {
    if (this.#closed) return false;
    if (this.#output.destroyed || this.#output.writableEnded) {
      this.#shutdown('PROCESS_IO_FAILED');
      return false;
    }
    try {
      // Writable.write(false) still accepted the frame: it only signals backpressure.
      // Keep the RPC/prompt pending and never resend the already buffered frame.
      this.#output.write(`${JSON.stringify(frame)}\n`, error => {
        if (error) this.#shutdown('PROCESS_IO_FAILED');
      });
      return true;
    } catch {
      this.#shutdown('PROCESS_IO_FAILED');
      return false;
    }
  }

  request(method, params = {}, timeoutMs = 60000) {
    return this.#request(method, params, timeoutMs);
  }

  // agy 1.5.9 ends the old RPC before echoing the supplemental user input, then
  // the new RPC owns the remaining execution. Share the token until all RPCs end.
  steerPrompt(sessionId, prompt, expectedPrompt, timeoutMs = 0) {
    if (!expectedPrompt?.active || expectedPrompt.sessionId !== sessionId
      || this.activePrompt(sessionId) !== expectedPrompt) {
      return Promise.reject(new AcpProtocolError('Steering target changed.', 'STEER_TARGET_CHANGED'));
    }
    return this.#request('session/prompt', { sessionId, prompt }, timeoutMs, expectedPrompt);
  }

  #request(method, params, timeoutMs, steeredPrompt = null) {
    if (this.#closed) return Promise.reject(new AcpProtocolError('Peer is closed.', 'PEER_CLOSED'));
    const id = ++this.#nextId;
    let prompt = steeredPrompt;
    if (method === 'session/prompt' && !steeredPrompt) {
      if (this.#prompts.has(params?.sessionId)) {
        return Promise.reject(new AcpProtocolError('A prompt is already active for this session.', 'PROMPT_ACTIVE'));
      }
      prompt = { sessionId: params?.sessionId, id, active: true, pending: new Set() };
      this.#prompts.set(params?.sessionId, prompt);
    }
    prompt?.pending.add(id);
    if (method === 'session/close') {
      this.#endPrompt(this.activePrompt(params?.sessionId), 'cancelled');
    }
    const requestPromise = new Promise((resolve, reject) => {
      // 0 / null / undefined means "no deadline": a prompt may run for as long as the model needs.
      const timer = Number.isFinite(timeoutMs) && timeoutMs > 0
        ? setTimeout(() => {
          this.#pending.delete(id);
          if (prompt) {
            prompt.pending.delete(id);
            if (!prompt.pending.size) this.#endPrompt(prompt, 'timeout');
          }
          this.#tombstones.add(id);
          if (this.#tombstones.size > MAX_TOMBSTONES) {
            this.#tombstones.delete(this.#tombstones.values().next().value);
          }
          reject(new AcpProtocolError(`Request timed out: ${method}`, 'TIMEOUT'));
        }, timeoutMs)
        : null;
      this.#pending.set(id, { method, resolve, reject, timer, prompt });
      if (this.#write({ jsonrpc: '2.0', id, method, params }) === false) {
        this.#pending.delete(id);
        if (prompt) this.#endPrompt(prompt, 'PEER_CLOSED');
        if (timer) clearTimeout(timer);
        reject(new AcpProtocolError('Peer is closed.', 'PEER_CLOSED'));
      }
    });
    if (method === 'session/close' && params?.sessionId) {
      return requestPromise.then(result => {
        this.#closedSessions.add(params.sessionId);
        return result;
      });
    }
    return requestPromise;
  }

  notify(method, params = {}) {
    if (this.#closed) return false;
    if (method === 'session/cancel') {
      this.#endPrompt(this.activePrompt(params?.sessionId), 'cancelled');
    }
    return this.#write({ jsonrpc: '2.0', method, params });
  }

  failPending(code = 'PROTOCOL_MISMATCH') {
    this.#shutdown(code);
  }

  close() {
    this.#shutdown('PEER_CLOSED');
  }
}
