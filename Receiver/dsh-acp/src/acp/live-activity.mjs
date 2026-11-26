// Ephemeral presentation of the same assistant feed used by DSH Web. Nothing here
// is a public reply, a tool execution, or proof that an ACP prompt has completed.
const UUID = /^[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/i;
const count = value => Number.isSafeInteger(value) && value >= 0;
const phaseOf = chunk => {
  if (chunk?.type === 'reasoning-delta' || chunk?.type === 'block-start' && chunk.blockType === 'reasoning') return 'reasoning';
  if (chunk?.type === 'text-delta' || chunk?.type === 'block-start' && chunk.blockType === 'text') return 'text';
  if (chunk?.type === 'tool-call-delta' || chunk?.type === 'block-start' && chunk.blockType === 'tool-call') return 'tool';
  return null;
};
const safeTool = value => typeof value === 'string' && /^[a-zA-Z0-9_.:/-]{1,128}$/.test(value) ? value : undefined;

/** A bounded, token-scoped reducer. send(false) means wait for drain() before writing again. */
export class NativeLiveActivity {
  #subscriptions = new Map();
  #blocked = false;
  #closed = false;

  constructor({ send, intervalMs = 150, maxReasoning = 32768, maxSubscriptions = 32 } = {}) {
    if (typeof send !== 'function') throw new TypeError('A live activity sink is required.');
    this.send = send;
    this.intervalMs = intervalMs;
    this.maxReasoning = maxReasoning;
    this.maxSubscriptions = maxSubscriptions;
  }

  subscribe(agent, { token, showThoughts = false } = {}) {
    const session = agent?.session;
    if (this.#closed || !session || typeof session.id !== 'string' || !session.id || session.id.length > 256
      || !count(session.seq) || !UUID.test(token) || typeof showThoughts !== 'boolean'
      || !this.#subscriptions.has(session.id) && this.#subscriptions.size >= this.maxSubscriptions) return false;
    this.#remove(session.id);
    this.#subscriptions.set(session.id, { agent, token, showThoughts, armedSeq: session.seq, cursor: session.seq - 1,
      turn: null, revision: null, attempt: null, canonical: null, pending: null, timer: null, outbox: [], sentAttempt: null, retired: false });
    return true;
  }

  unsubscribe(sessionId, token) {
    if (this.#subscriptions.get(sessionId)?.token !== token) return false;
    this.#remove(sessionId);
    return true;
  }

  observeSession(session, event) {
    const sub = this.#subscriptions.get(session?.id);
    if (!sub || sub.retired || sub.agent.session !== session || !count(event?.seq)
      || event.seq < sub.armedSeq || event.seq <= sub.cursor) return;
    sub.cursor = event.seq;
    if (event.type === 'turn/start' && count(event.data?.turn)) {
      // Only the next turn after subscription belongs to this input.
      if (sub.turn === null) sub.turn = event.data.turn;
      else if (sub.turn !== event.data.turn) this.#retire(sub);
    } else if (event.type === 'turn/end' && event.data?.turn === sub.turn && sub.turn !== null) this.#retire(sub);
    else if (['assistant/message', 'assistant/attempt'].includes(event.type) && sub.attempt
      && event.data?.turn === sub.turn && event.data?.step === sub.attempt.step) {
      // The live end names this exact durable seq. Only canonical reasoning is
      // reconciled; reply text, arguments, usage and errors are never inspected.
      sub.canonical = { seq: event.seq, eventType: event.type };
      if (sub.showThoughts && event.type === 'assistant/message' && Array.isArray(event.data.message?.content)) {
        let text = '';
        for (const block of event.data.message.content) {
          if (block?.type === 'reasoning' && typeof block.text === 'string') text = this.#tail(text + block.text);
        }
        sub.canonical.text = text;
      }
    }
  }

  observeStream(agent, frame) {
    const sub = this.#subscriptions.get(agent?.session?.id);
    if (!sub || sub.retired || sub.agent !== agent || sub.turn === null || !count(frame?.revision) || frame.revision === 0
      || typeof frame.attemptId !== 'string' || !frame.attemptId.startsWith(`${agent.session.id}:`)
      || !/^[1-9][0-9]*$/.test(frame.attemptId.slice(agent.session.id.length + 1)) || frame.attemptId.length > 256) return;
    if (sub.revision !== null && frame.revision <= sub.revision) return;
    if (frame.type === 'start') {
      if (frame.turn !== sub.turn || !count(frame.step)) return;
      if (sub.attempt) { this.#abandon(sub, frame.revision); return; }
      sub.revision = frame.revision;
      sub.attempt = { id: frame.attemptId, nextIndex: 0, step: frame.step, phase: null };
      sub.canonical = null;
      this.#enqueue(sub, { type: 'start', attemptId: frame.attemptId, revision: frame.revision, turn: frame.turn, step: frame.step });
      return;
    }
    const attempt = sub.attempt;
    if (!attempt || attempt.id !== frame.attemptId) return;
    if (frame.revision !== sub.revision + 1 || !count(frame.index) || frame.index !== attempt.nextIndex) {
      this.#abandon(sub, frame.revision);
      return;
    }
    sub.revision = frame.revision;
    if (frame.type === 'chunk') {
      attempt.nextIndex += 1;
      const phase = phaseOf(frame.chunk);
      if (!phase) return;
      if (attempt.phase !== phase) this.#flushPending(sub);
      const toolName = phase === 'tool' && frame.chunk.type === 'tool-call-delta' ? safeTool(frame.chunk.name) : undefined;
      const text = phase === 'reasoning' && sub.showThoughts && frame.chunk.type === 'reasoning-delta'
        && typeof frame.chunk.text === 'string' ? frame.chunk.text : '';
      const previous = sub.pending;
      sub.pending = { type: 'delta', attemptId: attempt.id, revision: frame.revision, phase,
        ...(text || previous?.text ? { text: this.#tail((previous?.text ?? '') + text) } : {}),
        ...(toolName ?? previous?.toolName ? { toolName: toolName ?? previous.toolName } : {}) };
      const transition = attempt.phase !== phase;
      attempt.phase = phase;
      if (transition || toolName) this.#flushPending(sub);
      else if (!sub.timer) {
        sub.timer = setTimeout(() => { sub.timer = null; this.#flushPending(sub); }, this.intervalMs);
        sub.timer.unref?.();
      }
    } else if (frame.type === 'end' && frame.outcome?.kind === 'abandoned') {
      this.#finish(sub, frame.revision, 'abandoned');
    } else if (frame.type === 'end' && frame.outcome?.kind === 'committed'
      && ['assistant/message', 'assistant/attempt'].includes(frame.outcome.eventType) && count(frame.outcome.seq)) {
      const canonical = sub.canonical?.seq === frame.outcome.seq && sub.canonical.eventType === frame.outcome.eventType
        ? sub.canonical : null;
      this.#finish(sub, frame.revision, 'committed', { eventType: frame.outcome.eventType,
        ...(canonical?.text !== undefined ? { text: canonical.text } : {}) });
    }
  }

  disposed(agent) {
    const sub = this.#subscriptions.get(agent?.session?.id);
    if (sub?.agent === agent) this.#retire(sub);
  }

  drain() { this.#blocked = false; this.#flushOutboxes(); }

  close() {
    this.#closed = true;
    for (const id of this.#subscriptions.keys()) this.#remove(id);
  }

  #tail(text) { return text.slice(-this.maxReasoning).toWellFormed(); }

  #remove(id) {
    const sub = this.#subscriptions.get(id);
    if (sub?.timer) clearTimeout(sub.timer);
    this.#subscriptions.delete(id);
  }

  #retire(sub) {
    if (sub.attempt) this.#abandon(sub, (sub.revision ?? 0) + 1);
    this.#flushPending(sub);
    sub.retired = true;
    sub.turn = null;
    // Preserve a queued end across socket backpressure, then release all state.
    this.#flushOutboxes();
    if (!sub.outbox.length) this.#remove(sub.agent.session.id);
  }

  #abandon(sub, revision) {
    // Abandon this transient presentation on a gap; it does not classify the native turn.
    this.#finish(sub, revision, 'abandoned');
  }

  #finish(sub, revision, outcome, canonical = {}) {
    if (!sub.attempt) return;
    this.#flushPending(sub);
    const attemptId = sub.attempt.id;
    sub.attempt = null;
    sub.canonical = null;
    sub.revision = revision;
    this.#enqueue(sub, { type: 'end', attemptId, revision, outcome, ...canonical });
  }

  #flushPending(sub) {
    if (sub.timer) clearTimeout(sub.timer);
    sub.timer = null;
    const update = sub.pending;
    sub.pending = null;
    if (update) this.#enqueue(sub, update);
  }

  #enqueue(sub, update) {
    if (update.type === 'start') {
      // While blocked, discard whole unseen attempts. Keep the end for the one
      // start already sent, plus at most the latest attempt's start/delta/end.
      sub.outbox = sub.outbox.filter(item => item.attemptId === sub.sentAttempt && item.type === 'end');
    } else if (update.type === 'delta') {
      const previous = sub.outbox.find(item => item.type === 'delta' && item.attemptId === update.attemptId);
      if (previous?.phase === update.phase && previous.text) update.text = this.#tail(previous.text + (update.text ?? ''));
      sub.outbox = sub.outbox.filter(item => item.type !== 'delta' || item.attemptId !== update.attemptId);
    }
    sub.outbox.push(update);
    // write(false) has already accepted the frame into stdout's queue. At the
    // terminal boundary, enqueue the remaining bounded tail synchronously before
    // DSH can enqueue its ACP commit/result on that same stream.
    this.#flushOutboxes(update.type === 'end');
  }

  #flushOutboxes(terminal = false) {
    if (this.#blocked && !terminal || this.#closed) return;
    for (const [sessionId, sub] of this.#subscriptions) {
      while (sub.outbox.length) {
        const update = sub.outbox.shift();
        if (update.type === 'start') sub.sentAttempt = update.attemptId;
        else if (update.type === 'end' && sub.sentAttempt === update.attemptId) sub.sentAttempt = null;
        try { this.#blocked = this.send({ event: 'activity', sessionId, token: sub.token, update }) === false; }
        catch { this.close(); return; }
        if (this.#blocked && !terminal) return;
      }
      if (sub.retired) this.#remove(sessionId);
    }
  }
}
