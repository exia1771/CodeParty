// Authenticated Hub HTTP client. Message writes use an explicit Idempotency-Key,
// including the commit step for staged attachments.
import { setTimeout as delay } from 'node:timers/promises';
export class HubError extends Error {
  constructor(status, code, message, retryable) {
    super(`${status} ${code}: ${message}`);
    this.name = 'HubError';
    this.status = status;
    this.code = code;
    this.retryable = retryable;
  }
}

const RETRYABLE_STATUS = new Set([429, 502, 503, 504]);

export class HubClient {
  #baseUrl;
  #token;
  #contractVersion = null;
  #backoff;
  #sleep;
  #signal;

  constructor({ baseUrl, token, backoffMs = [1000, 2000, 5000, 10000, 30000], sleep, signal }) {
    this.#baseUrl = baseUrl.replace(/\/$/, '');
    this.#token = token;
    this.#backoff = backoffMs;
    this.#sleep = sleep ?? (ms => delay(ms, undefined, { signal }));
    this.#signal = signal;
  }

  get contractVersion() {
    return this.#contractVersion;
  }

  async #fetch(path, init, { retries = 3, operation, signal } = {}) {
    const signals = [this.#signal, signal].filter(Boolean);
    const cancelled = () => signals.some(value => value.aborted);
    let attempt = 0;
    for (;;) {
      if (cancelled()) throw new HubError(0, 'REQUEST_CANCELLED', 'Request cancelled', false);
      let response;
      try {
        response = await fetch(`${this.#baseUrl}${path}`, {
          ...init,
          headers: {
            Accept: 'application/json',
            Authorization: `Bearer ${this.#token}`,
            ...(init?.headers ?? {}),
          },
          signal: AbortSignal.any([...signals, AbortSignal.timeout(30000)]),
        });
      } catch (error) {
        if (cancelled()) throw new HubError(0, 'REQUEST_CANCELLED', 'Request cancelled', false);
        if (attempt >= retries) throw new HubError(0, 'NETWORK', error.message, true);
      }
      if (response !== undefined) {
        if (response.ok) return response;
        let body = null;
        try {
          body = await response.json();
        } catch { /* non-JSON error body */ }
        const error = body?.error ?? {};
        const retryable = error.retryable === true || RETRYABLE_STATUS.has(response.status);
        if (!retryable || attempt >= retries) {
          throw Object.assign(new HubError(response.status, error.code ?? 'HTTP_ERROR', error.message ?? response.statusText, retryable), {
            operation, validationField: error.code === 'VALIDATION_ERROR' ? error.details?.field : undefined,
            receivedBytes: error.details?.received_bytes,
          });
        }
      }
      const waitMs = this.#backoff[Math.min(attempt, this.#backoff.length - 1)];
      if (signal) await delay(waitMs, undefined, { signal: AbortSignal.any(signals) });
      else await this.#sleep(waitMs);
      attempt += 1;
    }
  }

  /**
   * Raw bytes of a binary resource (a message attachment). Refuses a body larger than `maxBytes`
   * (declared or actual). The bytes go only to the caller, never to logs.
   */
  async getBytes(path, { maxBytes, signal } = {}) {
    const response = await this.#fetch(path, { method: 'GET', headers: { Accept: '*/*' } }, { signal });
    const declared = Number(response.headers.get('content-length'));
    if (Number.isFinite(declared) && maxBytes && declared > maxBytes) {
      await response.body?.cancel();
      throw new HubError(413, 'PAYLOAD_TOO_LARGE', 'Attachment is too large', false);
    }
    const bytes = Buffer.from(await response.arrayBuffer());
    if (maxBytes && bytes.length > maxBytes) throw new HubError(413, 'PAYLOAD_TOO_LARGE', 'Attachment is too large', false);
    return { bytes, mediaType: (response.headers.get('content-type') ?? '').split(';')[0].trim().toLowerCase() || null };
  }

  async get(path, query, { signal, headers } = {}) {
    const url = new URL(`${this.#baseUrl}${path}`);
    for (const [key, value] of Object.entries(query ?? {})) {
      if (value !== undefined && value !== null) url.searchParams.set(key, String(value));
    }
    const response = await this.#fetch(url.pathname + url.search,
      { method: 'GET', ...(headers ? { headers } : {}) }, { signal });
    const body = await response.json();
    return body.data;
  }

  /** Authenticated SSE; the caller owns reconnection and cancellation. Heartbeat
   * bytes keep the stream alive, without a 30-second whole-request deadline.
   * Raw event data stays with the control consumer and is never logged here.
   */
  async *events(path, query, { signal } = {}) {
    const url = new URL(`${this.#baseUrl}${path}`);
    for (const [key, value] of Object.entries(query ?? {})) if (value != null) url.searchParams.set(key, String(value));
    const controller = new AbortController();
    const combined = AbortSignal.any([controller.signal, ...[this.#signal, signal].filter(Boolean)]);
    let timer = setTimeout(() => controller.abort(), 30000);
    let reader;
    try {
      const response = await fetch(url, { headers: { Accept: 'text/event-stream', Authorization: `Bearer ${this.#token}`,
        'X-HarnessHub-Browser-Interactive': '1' }, signal: combined });
      clearTimeout(timer);
      if (!response.ok) {
        let body;
        try { body = await response.json(); } catch { /* The status still identifies the failure. */ }
        throw new HubError(response.status, body?.error?.code ?? 'HTTP_ERROR', 'Event subscription rejected', RETRYABLE_STATUS.has(response.status));
      }
      if (!response.headers.get('content-type')?.toLowerCase().startsWith('text/event-stream') || !response.body) {
        throw new HubError(0, 'EVENT_STREAM_INVALID', 'Invalid event stream', false);
      }
      reader = response.body.getReader();
      const decoder = new TextDecoder();
      let buffer = '', event = '', data = [], length = 0;
      while (!combined.aborted) {
        timer = setTimeout(() => controller.abort(), 60000);
        const { value, done } = await reader.read();
        clearTimeout(timer);
        if (done) return;
        buffer += decoder.decode(value, { stream: true });
        let newline;
        while ((newline = buffer.indexOf('\n')) >= 0) {
          const line = buffer.slice(0, newline).replace(/\r$/, '');
          buffer = buffer.slice(newline + 1);
          if (line.length > 4 * 1024 * 1024) throw new HubError(0, 'EVENT_STREAM_INVALID', 'Event frame too large', false);
          if (!line) {
            if (data.length) yield { event: event || 'message', data: data.join('\n') };
            event = ''; data = []; length = 0;
          } else if (!line.startsWith(':')) {
            const colon = line.indexOf(':');
            const field = colon < 0 ? line : line.slice(0, colon);
            const content = colon < 0 ? '' : line.slice(colon + 1).replace(/^ /, '');
            if (field === 'event') {
              if (content.length > 128) throw new HubError(0, 'EVENT_STREAM_INVALID', 'Invalid event name', false);
              event = content;
            } else if (field === 'data') {
              length += content.length;
              if (length > 4 * 1024 * 1024) throw new HubError(0, 'EVENT_STREAM_INVALID', 'Event frame too large', false);
              data.push(content);
            }
          }
        }
        if (buffer.length > 4 * 1024 * 1024) throw new HubError(0, 'EVENT_STREAM_INVALID', 'Event frame too large', false);
      }
    } catch (error) {
      if (signal?.aborted || this.#signal?.aborted) return;
      if (error instanceof HubError) throw error;
      throw new HubError(0, 'NETWORK', 'Event stream interrupted', true);
    } finally {
      clearTimeout(timer);
      controller.abort();
      await reader?.cancel().catch(() => {});
      reader?.releaseLock();
    }
  }

  /** A plain JSON POST outside the command endpoint, e.g. POST /receivers/announce. */
  async post(path, payload, { retries = 3, signal } = {}) {
    const response = await this.#fetch(path, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload),
    }, { retries, signal });
    const body = await response.json();
    return body.data;
  }

  async meta({ signal } = {}) {
    const response = await this.#fetch('/api/v1/meta', {
      method: 'GET', headers: {
        'X-HarnessHub-Receiver-Group-Workflows': '1',
        'X-HarnessHub-Receiver-Directory-V2': '1',
        'X-HarnessHub-Receiver-Model-Settings-Intent-Read': '1',
        'X-HarnessHub-Background-Task-Details': '1',
        'X-HarnessHub-Background-Task-Targets': '1',
        'X-HarnessHub-Browser-Previews': '1',
        'X-HarnessHub-Browser-Preview-Stream': '1',
        'X-HarnessHub-Browser-Interactive': '1',
        'X-HarnessHub-Unified-Extensions': '1',
        'X-HarnessHub-Tool-Help': '1',
        'X-HarnessHub-Receiver-Display-Metadata': '1',
        'X-HarnessHub-Model-Mcp': '1',
        'X-HarnessHub-Builtin-Extensions': '1',
        'X-HarnessHub-Receiver-Turn-Progress': '1',
        'X-HarnessHub-Timeline-Activities': '1',
        'X-HarnessHub-Activity-Attributions': '1',
        'X-HarnessHub-Chat-Activity-Snapshots': '1',
        'X-HarnessHub-Member-Turn-Snapshots': '1',
        'X-HarnessHub-Request-Usage': '1',
        'X-HarnessHub-Memory-Settings': '1',
        'X-HarnessHub-Native-Prewarm': '1',
      },
    }, { signal });
    const body = await response.json();
    return body.data ?? body;
  }

  /** Approved external sites for one bound session; the Hub fails closed when none are configured. */
  async browserSites({ projectId, membershipId, branchId, receiverInstanceId, signal } = {}) {
    const query = new URLSearchParams({ membership_id: String(membershipId ?? ''),
      receiver_instance_id: String(receiverInstanceId ?? '') });
    if (branchId) query.set('branch_id', String(branchId));
    const response = await this.#fetch(`/api/v1/projects/${projectId}/browser-sites?${query}`, {
      method: 'GET', headers: { Accept: 'application/json', 'X-HarnessHub-Browser-Interactive': '1' },
    }, { signal });
    const body = await response.json();
    return body.data ?? body;
  }

  async loadContractVersion({ signal, meta: suppliedMeta } = {}) {
    const meta = suppliedMeta ?? await this.meta({ signal });
    this.#contractVersion = meta.contract_version ?? meta.ContractVersion ?? null;
    if (!this.#contractVersion) throw new HubError(0, 'CONTRACT_VERSION_MISSING', '/api/v1/meta did not return contract_version', false);
    return this.#contractVersion;
  }

  /** POST /projects/{projectId}/commands. The operation and payload come from the contract. */
  async command(projectId, operation, payload, idempotencyKey, { signal } = {}) {
    if (!this.#contractVersion) throw new HubError(0, 'CONTRACT_VERSION_MISSING', 'loadContractVersion() must run first', false);
    if (!idempotencyKey) throw new HubError(0, 'IDEMPOTENCY_KEY_REQUIRED', 'Every command needs a stable idempotency key', false);
    const response = await this.#fetch(`/api/v1/projects/${projectId}/commands`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'Idempotency-Key': idempotencyKey },
      body: JSON.stringify({ contract_version: this.#contractVersion, operation, payload }),
    }, { operation, signal });
    const body = await response.json();
    return body;
  }

  async putAttachmentUpload(path, stream, { mediaType, offset, total, signal }) {
    const headers = { 'Content-Type': mediaType, 'Content-Length': String(total - offset) };
    if (offset > 0) headers['Content-Range'] = `bytes ${offset}-${total - 1}/${total}`;
    // The caller handles retries so every request starts a fresh stream at the server's offset.
    const response = await this.#fetch(path, { method: 'PUT', headers, body: stream, duplex: 'half' }, { retries: 0, signal });
    return (await response.json()).data;
  }

  async commitAttachmentUpload(path, payload, idempotencyKey, { signal } = {}) {
    const response = await this.#fetch(path, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'Idempotency-Key': idempotencyKey },
      body: JSON.stringify(payload),
    }, { operation: 'messages.send', signal });
    return await response.json();
  }

  /**
   * POST /projects/{projectId}/receiver-event-failures. The Hub deduplicates on
   * (project, membership, connector, event); no request body ever carries message text.
   */
  async reportEventFailure(projectId, payload) {
    const response = await this.#fetch(`/api/v1/projects/${projectId}/receiver-event-failures`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload),
    }, { operation: 'receiver.event_failure' });
    const body = await response.json().catch(() => ({}));
    return body?.data ?? body;
  }
}
