// Strict NDJSON JSON-RPC 2.0 stdio transport for `mcode acp`.
// Enforces bounded frame sizes, tombstone IDs on cancelled/timed-out requests,
// bounded stderr ring buffer, and single-response guarantees without logging secrets.
import { spawn } from 'node:child_process';
import { EventEmitter } from 'node:events';
import path from 'node:path';

export const MAX_LINE_BYTES = 16 * 1024 * 1024;
const MAX_STDERR_LINES = 24;
const MAX_STDERR_CHARS = 4096;

export function spawnCommand(executable, args = []) {
  const ext = path.extname(String(executable)).toLowerCase();
  if (['.js', '.mjs', '.cjs'].includes(ext)) {
    return { file: process.execPath, args: [executable, ...args] };
  }
  if (process.platform === 'win32' && ['.cmd', '.bat'].includes(ext)) {
    return { file: process.env.ComSpec || 'cmd.exe', args: ['/d', '/c', executable, ...args] };
  }
  return { file: executable, args };
}

function killProcessTree(child) {
  if (!child?.pid) return;
  if (process.platform === 'win32') {
    const killer = spawn('taskkill', ['/pid', String(child.pid), '/t', '/f'], {
      windowsHide: true, stdio: 'ignore',
    });
    killer.unref?.();
    return;
  }
  try { process.kill(-child.pid, 'SIGKILL'); } catch {
    try { child.kill('SIGKILL'); } catch { /* already gone */ }
  }
}

export class AcpPeer extends EventEmitter {
  #child = null;
  #nextId = 1;
  #pending = new Map();
  #tombstones = new Map();
  #closed = false;
  #stopping = null;
  #stdoutChunks = [];
  #stdoutBytes = 0;
  #discardOversizedLine = false;
  #stderrLines = [];
  #stderrBuffer = '';
  #stderrTail = '';

  #redactor = value => value;

  constructor({ executable = 'mcode', args = ['acp'], cwd = process.cwd(), env = process.env, onRequest = null, log = null, redactor = null } = {}) {
    super();
    this.executable = executable;
    this.args = args;
    this.cwd = cwd;
    this.env = env;
    this.onRequest = onRequest;
    this.log = log;
    if (typeof redactor === 'function') this.#redactor = redactor;
    this.exitInfo = null;
  }

  get closed() { return this.#closed; }

  get recentStderr() { return this.#stderrLines.slice(); }

  start() {
    if (this.#child) return;
    const cmd = spawnCommand(this.executable, this.args);
    const detached = process.platform !== 'win32';
    this.#child = spawn(cmd.file, cmd.args, {
      cwd: this.cwd,
      env: this.env,
      stdio: ['pipe', 'pipe', 'pipe'],
      windowsHide: true,
      detached,
    });
    this.#child.stdin?.on('error', () => {});
    this.#child.stdout?.on('data', chunk => this.#onStdoutData(chunk));
    this.#child.stderr?.on('data', chunk => this.#onStderrData(chunk));
    this.#child.on('error', error => {
      const err = Object.assign(new Error(`ACP process error: ${error.code ?? error.message}`), {
        code: 'ACP_SPAWN_FAILED', cause: error,
      });
      this.#failAll(err);
      this.emit('error', err);
    });
    this.#child.on('close', (code, signal) => {
      this.#flushStderr();
      this.exitInfo = { code, signal };
      this.#closed = true;
      const err = Object.assign(new Error(`ACP process exited (${code ?? signal ?? 'unknown'}).`), {
        code: 'PEER_EXITED', exitCode: code, signal,
      });
      this.#failAll(err);
      this.emit('exit', { code, signal });
    });
  }

  #onStderrData(chunk) {
    this.#stderrBuffer += chunk.toString('utf8');
    const parts = this.#stderrBuffer.split(/\r?\n/);
    this.#stderrBuffer = parts.pop() ?? '';
    for (const part of parts) this.#pushStderrLine(part);
    if (this.#stderrBuffer.length > MAX_STDERR_CHARS) {
      this.#stderrTail = this.#stderrBuffer.slice(-MAX_STDERR_CHARS);
      this.#stderrBuffer = '';
    }
  }

  #flushStderr() {
    if (this.#stderrTail) { this.#pushStderrLine(this.#stderrTail); this.#stderrTail = ''; }
    if (this.#stderrBuffer) { this.#pushStderrLine(this.#stderrBuffer); this.#stderrBuffer = ''; }
  }

  #pushStderrLine(line) {
    const cleaned = this.#redactor(String(line ?? '').replace(/[\u0000-\u001f\u007f-\u009f]/g, ' ').trim());
    if (!cleaned) return;
    this.#stderrLines.push(cleaned.slice(0, 320));
    while (this.#stderrLines.length > MAX_STDERR_LINES) this.#stderrLines.shift();
  }

  #onStdoutData(chunk) {
    let offset = 0;
    while (offset < chunk.length) {
      const nl = chunk.indexOf(0x0a, offset);
      if (nl === -1) {
        const tail = chunk.subarray(offset);
        if (this.#discardOversizedLine) {
          this.#stdoutBytes += tail.length;
        } else if (this.#stdoutBytes + tail.length > MAX_LINE_BYTES) {
          this.#stdoutBytes += tail.length;
          this.#stdoutChunks = [];
          this.#discardOversizedLine = true;
        } else {
          this.#stdoutChunks.push(tail);
          this.#stdoutBytes += tail.length;
        }
        break;
      }

      const slice = chunk.subarray(offset, nl);
      offset = nl + 1;

      if (this.#discardOversizedLine) {
        const totalBytes = this.#stdoutBytes + slice.length;
        this.#discardOversizedLine = false;
        this.#stdoutBytes = 0;
        this.#stdoutChunks = [];
        this.emit('protocol-noise', { reason: 'oversized_line', bytes: totalBytes });
        continue;
      }

      const lineBytes = this.#stdoutBytes + slice.length;
      if (lineBytes > MAX_LINE_BYTES) {
        this.#stdoutChunks = [];
        this.#stdoutBytes = 0;
        this.emit('protocol-noise', { reason: 'oversized_line', bytes: lineBytes });
        continue;
      }

      const full = this.#stdoutChunks.length ? Buffer.concat([...this.#stdoutChunks, slice], lineBytes) : slice;
      this.#stdoutChunks = [];
      this.#stdoutBytes = 0;
      const line = full.toString('utf8').trim();
      if (line) this.#handleLine(line, lineBytes);
    }
  }

  #handleLine(line, bytes) {
    let msg;
    try {
      msg = JSON.parse(line);
    } catch {
      this.emit('protocol-noise', { reason: 'non_json_line', bytes });
      return;
    }
    if (!msg || typeof msg !== 'object' || Array.isArray(msg) || msg.jsonrpc !== '2.0') {
      this.emit('protocol-noise', { reason: 'malformed_jsonrpc', bytes });
      return;
    }

    if (typeof msg.method === 'string' && msg.id !== undefined && msg.id !== null) {
      void this.#handleIncomingRequest(msg);
      return;
    }
    if (typeof msg.method === 'string') {
      this.emit('notification', { method: msg.method, params: msg.params ?? {} });
      return;
    }
    if (msg.id !== undefined && msg.id !== null) {
      this.#handleResponse(msg);
      return;
    }
    this.emit('protocol-noise', { reason: 'unclassified_message', bytes });
  }

  async #handleIncomingRequest(msg) {
    let responded = false;
    const sendOnce = payload => {
      if (responded || this.#closed) return;
      responded = true;
      this.#writeJson({ jsonrpc: '2.0', id: msg.id, ...payload });
    };
    if (typeof this.onRequest !== 'function') {
      sendOnce({ error: { code: -32601, message: 'Method not found' } });
      return;
    }
    try {
      const result = await this.onRequest(msg.method, msg.params ?? {}, msg.id);
      sendOnce({ result: result ?? null });
    } catch (error) {
      const code = Number.isInteger(error?.rpcCode) ? error.rpcCode : Number.isInteger(error?.code) ? error.code : -32603;
      sendOnce({ error: { code, message: String(error?.message ?? 'Internal error') } });
    }
  }

  #handleResponse(msg) {
    const key = String(msg.id);
    const pending = this.#pending.get(key);
    if (!pending) {
      if (this.#tombstones.has(key)) {
        this.#tombstones.delete(key);
        this.emit('protocol-noise', { reason: 'late_response_after_timeout', id: msg.id });
      } else {
        this.emit('protocol-noise', { reason: 'unknown_response_id', id: msg.id });
      }
      return;
    }
    this.#pending.delete(key);
    if (pending.timer) clearTimeout(pending.timer);
    if (pending.signal && pending.onAbort) pending.signal.removeEventListener('abort', pending.onAbort);
    if (Object.hasOwn(msg, 'error') && msg.error != null) {
      const rpcErr = msg.error;
      const err = Object.assign(new Error(this.#redactor(String(rpcErr.message ?? 'ACP request failed'))), {
        code: 'ACP_RPC_ERROR',
        rpcCode: rpcErr.code,
        rpcData: rpcErr.data,
      });
      pending.reject(err);
      return;
    }
    pending.resolve(msg.result);
  }

  #writeJson(payload) {
    if (this.#closed || !this.#child?.stdin || this.#child.stdin.destroyed || !this.#child.stdin.writable) return false;
    this.#child.stdin.write(`${JSON.stringify(payload)}\n`);
    return true;
  }

  #failAll(error) {
    for (const [, pending] of this.#pending) {
      if (pending.timer) clearTimeout(pending.timer);
      if (pending.signal && pending.onAbort) pending.signal.removeEventListener('abort', pending.onAbort);
      pending.reject(error);
    }
    this.#pending.clear();
  }

  notify(method, params = {}) {
    return this.#writeJson({ jsonrpc: '2.0', method, params });
  }

  request(method, params = {}, { timeoutMs = 60_000, signal = null } = {}) {
    if (this.#closed) return Promise.reject(Object.assign(new Error('Peer is closed'), { code: 'PEER_CLOSED' }));
    if (signal?.aborted) return Promise.reject(Object.assign(new Error('Aborted'), { code: 'ABORTED' }));
    if (!this.#child) this.start();
    const id = this.#nextId++;
    const key = String(id);
    return new Promise((resolve, reject) => {
      const entry = { resolve, reject, timer: null, signal, onAbort: null };
      if (Number.isFinite(timeoutMs) && timeoutMs > 0) {
        entry.timer = setTimeout(() => {
          this.#pending.delete(key);
          this.#rememberTombstone(key);
          reject(Object.assign(new Error(`ACP request ${method} timed out after ${timeoutMs}ms`), { code: 'TIMEOUT' }));
        }, timeoutMs);
        entry.timer.unref?.();
      }
      if (signal) {
        entry.onAbort = () => {
          this.#pending.delete(key);
          this.#rememberTombstone(key);
          if (entry.timer) clearTimeout(entry.timer);
          reject(Object.assign(new Error(`ACP request ${method} aborted`), { code: 'ABORTED' }));
        };
        signal.addEventListener('abort', entry.onAbort, { once: true });
      }
      this.#pending.set(key, entry);
      const sent = this.#writeJson({ jsonrpc: '2.0', id, method, params });
      if (!sent) {
        this.#pending.delete(key);
        if (entry.timer) clearTimeout(entry.timer);
        if (signal && entry.onAbort) signal.removeEventListener('abort', entry.onAbort);
        reject(Object.assign(new Error('Peer stdin is closed'), { code: 'PEER_CLOSED' }));
      }
    });
  }

  #rememberTombstone(key) {
    this.#tombstones.set(key, Date.now());
    while (this.#tombstones.size > 512) {
      const oldest = this.#tombstones.keys().next().value;
      this.#tombstones.delete(oldest);
    }
  }

  async shutdown({ gracefulMs = 2000 } = {}) {
    if (this.#stopping) return this.#stopping;
    this.#stopping = (async () => {
      this.#closed = true;
      const err = Object.assign(new Error('Peer is shutting down'), { code: 'PEER_CLOSED' });
      this.#failAll(err);
      const child = this.#child;
      if (!child || this.exitInfo !== null) return;
      try { child.stdin?.end(); } catch { /* ignore */ }
      await new Promise(resolve => {
        let done = false;
        const finish = () => {
          if (done) return;
          done = true;
          clearTimeout(timer);
          resolve();
        };
        child.once('close', finish);
        const timer = setTimeout(() => {
          try { child.kill('SIGTERM'); } catch { /* ignore */ }
          const killTimer = setTimeout(() => {
            killProcessTree(child);
            finish();
          }, 800);
          killTimer.unref?.();
        }, gracefulMs);
        timer.unref?.();
      });
    })();
    return this.#stopping;
  }
}
