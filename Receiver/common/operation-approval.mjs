// A Hub grant belongs to one delivered source event's current processing attempt.
// Native decisions, turn ownership and safe action projection remain adapter work.
import { createHash, randomUUID } from 'node:crypto';
import { msg } from './locale.mjs';

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const FINGERPRINT = /^[a-f0-9]{32,64}$/;
const fault = code => Object.assign(new Error(code), { code });
const hash = value => createHash('sha256').update(JSON.stringify(value)).digest('hex');
export const isApprovalValidationError = error => error?.status === 422 && error.code === 'VALIDATION_ERROR' && error.retryable !== true;

export class OperationApproval {
  #hub;
  #projectId;
  #instanceId;
  #onFailure;
  #pending = new Set();
  #closing = null;

  constructor({ hub, projectId, instanceId, receiverContext, sourceEventId, onFailure }) {
    if (!UUID.test(sourceEventId) || !receiverContext || typeof receiverContext !== 'object') {
      throw fault('INVALID_OPERATION_CONTEXT');
    }
    this.#hub = hub;
    this.#projectId = projectId;
    this.#instanceId = instanceId;
    this.#onFailure = onFailure;
    this.context = Object.freeze({ operation_id: randomUUID(), source_event_id: sourceEventId });
    this.receiverContext = Object.freeze(structuredClone(receiverContext));
    this.interactionId = null;
    this.expiresAt = null;
    this.blocked = false;
    this.ended = false;
    this.queue = Promise.resolve();
  }

  option(firstFingerprint, { displayMetadata = false } = {}) {
    if (!FINGERPRINT.test(firstFingerprint)) throw fault('INVALID_OPERATION_FINGERPRINT');
    return { option_id: 'operation', label: msg('批准本次操作', 'Approve for this turn'), scope: 'operation',
      description: msg(
        '允许接收端在处理本条请求时批准后续命令；处理结束、取消、撤销或授权到期即失效，不跨消息或会话。每个命令仍由 Hub 检查授权。',
        'Allow the receiver to approve subsequent commands while handling this request; ends when done, cancelled, revoked, or expired, and never spans messages or sessions. Hub still authorizes each command.',
      ),
      ...(displayMetadata === true ? { description_key: 'operation' } : {}),
      fingerprint: hash({ receiver_context: this.receiverContext, operation_context: this.context,
        tool: 'command', first_fingerprint: firstFingerprint }) };
  }

  get expired() {
    const deadline = Date.parse(this.expiresAt);
    return Number.isFinite(deadline) && Date.now() >= deadline;
  }

  #current(isCurrent) {
    return !this.ended && !this.blocked && typeof isCurrent === 'function' && isCurrent() === true;
  }

  #cancel(cancel) {
    try { cancel?.(); } catch { /* A native callback cannot restore a closed grant. */ }
  }

  #failure(error) {
    // A hook may close this same operation. Waiting for it from the owner would
    // cycle back through close's queue drain; likewise Finish can reenter close.
    // Observe rejections without making cleanup depend on the hook's promise.
    try { Promise.resolve(this.#onFailure?.(error)).catch(() => {}); }
    catch { /* Reporting must never break fail-closed cleanup. */ }
  }

  async #deny(cancel, code, error = fault(code)) {
    this.blocked = true;
    this.#cancel(cancel);
    this.#failure(error);
    return false;
  }

  // All simultaneous native requests share an owner/waiter queue. The callback
  // decides whether the first card is needed, once earlier requests have settled.
  enqueue({ isCurrent, cancel }, callback) {
    if (this.ended) { this.#cancel(cancel); return Promise.resolve(false); }
    const pending = { cancel };
    this.#pending.add(pending);
    const run = this.queue.then(async () => {
      try {
        if (!this.#current(isCurrent)) { this.#cancel(cancel); return false; }
        return await callback();
      } catch (error) {
        this.blocked = true;
        this.#cancel(cancel);
        this.#failure(error);
        return false;
      } finally { this.#pending.delete(pending); }
    });
    this.queue = run;
    return run;
  }

  async use({ action, isCurrent, approve, cancel, declineValidation, requestFreshApproval }) {
    try {
      if (!this.#current(isCurrent) || !UUID.test(this.interactionId) || action?.tool !== 'command'
        || !FINGERPRINT.test(action?.fingerprint)) {
        return this.#deny(cancel, 'OPERATION_UNAVAILABLE');
      }
      const result = await this.#hub.command(this.#projectId, 'interactions.approval_use', {
        interaction_id: this.interactionId, receiver_context: this.receiverContext,
        operation_context: this.context, action,
      }, `rcv:${this.#instanceId}:op-use:${hash({ operation: this.context, action: action.fingerprint })}`);
      const view = (result?.data ?? result)?.operation;
      if (view?.state !== 'active' || view.operation_id !== this.context.operation_id
        || view.source_event_id !== this.context.source_event_id || !this.#current(isCurrent)) {
        return this.#deny(cancel, 'OPERATION_UNAVAILABLE');
      }
      this.expiresAt = view.expires_at ?? this.expiresAt;
      const written = approve() === true;
      if (!written) return this.#deny(cancel, 'OPERATION_NATIVE_WRITE_FAILED');
      return written;
    } catch (error) {
      // Expiration is a request for new human approval, never a renewal of the old
      // grant. Verify the card's exact operation identity before changing paths;
      // revoked/cancelled/unavailable grants retain their fail-closed semantics.
      if (error?.status === 422 && error.code === 'INVALID_TRANSITION' && this.#current(isCurrent)
        && typeof requestFreshApproval === 'function') {
        try {
          const card = await this.#hub.get(`/api/v1/projects/${this.#projectId}/interactions/${this.interactionId}`);
          const view = card?.operation;
          if (view?.state === 'expired' && view.operation_id === this.context.operation_id
            && view.source_event_id === this.context.source_event_id && this.#current(isCurrent)) {
            this.expiresAt = view.expires_at;
            return await requestFreshApproval();
          }
        } catch { /* An unverified expiration cannot authorize a new path. */ }
      }
      // A definitive payload rejection did not authorize this step or revoke
      // the grant. Any later step still needs its own successful Hub Use.
      if (isApprovalValidationError(error) && this.#current(isCurrent) && declineValidation?.() === true) {
        this.#failure(error);
        return false;
      }
      return this.#deny(cancel, 'OPERATION_UNAVAILABLE', error);
    }
  }

  close(state) {
    if (this.#closing) return this.#closing;
    // This part is synchronous: no subsequent callback can approve while an
    // earlier Hub request or delivery receipt is still settling.
    this.ended = true;
    const completion = Promise.withResolvers();
    this.#closing = completion.promise;
    for (const pending of this.#pending) this.#cancel(pending.cancel);
    this.#finish(state).then(completion.resolve, completion.reject);
    return this.#closing;
  }

  async #finish(state) {
    await this.queue;
    if (!this.interactionId) return;
    try {
      await this.#hub.command(this.#projectId, 'interactions.approval_finish', {
        interaction_id: this.interactionId, receiver_context: this.receiverContext,
        operation_context: this.context, state,
      }, `rcv:${this.#instanceId}:op-finish:${this.context.operation_id}`);
    } catch (error) { this.#failure(error); }
  }
}
