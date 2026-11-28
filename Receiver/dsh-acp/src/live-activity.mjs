// Desktop activity only. These transient frames never enter runtime metrics, public
// replies, ThoughtBuffer, logs or the durable inbox; ACP still owns all of those.
import { createHash } from 'node:crypto';
import { LiveActivity, StreamingText } from '../../common/live-activity.mjs';
import { msg } from '../../common/locale.mjs';

const count = value => Number.isSafeInteger(value) && value >= 0;
const id = (value, max) => typeof value === 'string' && value.length > 0 && value.length <= max
  && value.isWellFormed() && !/[\u0000-\u001f\u007f-\u009f]/.test(value);
const TOKEN = /^[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/i;

/** Exact native releases whose assistant-stream hook has been probed offline. */
export const supportsLiveActivity = version => version === '0.2.2-rc.1';

/** Select the bounded display fields, discarding native objects and hidden payloads. */
export function parseLiveActivity(frame) {
  const update = frame?.update;
  if (frame?.event !== 'activity' || !id(frame.sessionId, 256) || !TOKEN.test(frame.token ?? '')
    || !update || !id(update.attemptId, 256) || !count(update.revision) || update.revision < 1) return null;
  const selected = { type: update.type, attemptId: update.attemptId, revision: update.revision };
  if (update.type === 'start') {
    if (!count(update.turn) || !count(update.step)) return null;
    Object.assign(selected, { turn: update.turn, step: update.step });
  } else if (update.type === 'delta') {
    if (!['reasoning', 'text', 'tool'].includes(update.phase)) return null;
    selected.phase = update.phase;
    if (update.text !== undefined) {
      if (update.phase !== 'reasoning' || typeof update.text !== 'string' || update.text.length > 32768) return null;
      selected.text = update.text;
    }
    if (update.toolName !== undefined) {
      if (update.phase !== 'tool' || !id(update.toolName, 200)) return null;
      selected.toolName = update.toolName;
    }
  } else if (update.type === 'end') {
    if (!['committed', 'abandoned'].includes(update.outcome)) return null;
    selected.outcome = update.outcome;
    if (update.eventType !== undefined) {
      if (update.outcome !== 'committed' || !['assistant/message', 'assistant/attempt'].includes(update.eventType)) return null;
      selected.eventType = update.eventType;
    }
    if (update.text !== undefined) {
      if (update.eventType !== 'assistant/message' || update.outcome !== 'committed'
        || typeof update.text !== 'string' || update.text.length > 32768) return null;
      selected.text = update.text;
    }
  } else return null;
  return { sessionId: frame.sessionId, token: frame.token, update: selected };
}

/** One prompt's display state. It cannot affect native execution or end a turn. */
export class LiveWorkActivity {
  #attempt = null;
  #revision = 0;
  #phase = null;
  #sequence = 0;
  #closed = false;
  #thought = null;
  #deliverySequence = 0;

  constructor(work, token, { secrets = [] } = {}) {
    this.work = work;
    this.prefix = `live-${createHash('sha256').update(token).digest('hex').slice(0, 20)}`;
    this.activity = new LiveActivity(work, token, { secrets });
  }

  #emit(type, activityId, fields = {}) {
    return this.activity.apply({ version: 1, execution_id: this.activity.executionId,
      sequence: ++this.#deliverySequence, type, ...(activityId ? { activity_id: activityId } : {}), ...fields });
  }

  #closePhase(status = 'completed') {
    if (!this.#phase) return;
    if (!this.#phase.thought) this.#emit('complete', this.#phase.id, { status });
    this.#phase = null;
  }

  #finishAttempt(status, canonical) {
    this.#closePhase(status);
    if (!this.#thought && canonical && this.work.showThoughts) {
      this.#thought = { id: `${this.prefix}-${++this.#sequence}`, text: new StreamingText() };
      this.#emit('start', this.#thought.id, { kind: 'thought', system_label: 'thought' });
    }
    if (this.#thought) {
      const text = this.work.showThoughts ? canonical ?? this.#thought.text.value : '';
      this.#emit('complete', this.#thought.id, { status, text });
      this.#thought = null;
    }
  }

  #display(phase, update = {}) {
    const systemLabel = phase === 'reasoning' ? 'thought' : phase === 'text' ? 'reply' : phase === 'tool' ? 'tool_preparation' : 'waiting';
    if (this.#phase?.kind !== phase) {
      this.#closePhase();
      this.#phase = { kind: phase, id: `${this.prefix}-${++this.#sequence}`,
        thought: phase === 'reasoning' };
      if (!this.#phase.thought) this.#emit('start', this.#phase.id, {
        kind: systemLabel, system_label: systemLabel });
    }
    if (this.#phase.thought) {
      if (!this.#thought) {
        this.#thought = { id: this.#phase.id, text: new StreamingText() };
        this.#emit('start', this.#thought.id, { kind: 'thought', system_label: 'thought' });
      }
      if (this.work.showThoughts) this.#thought.text.append(update.text ?? '');
      else this.#thought.text.clear();
      return this.#emit('update', this.#thought.id, { text: this.#thought.text.value });
    }
    const title = phase === 'reasoning' ? msg('模型思考', 'Model thinking') : phase === 'text' ? msg('生成回复', 'Generating reply')
      : phase === 'tool' ? msg(`生成工具调用${update.toolName ? ` · ${update.toolName}` : ''}`, `Preparing tool call${update.toolName ? ` · ${update.toolName}` : ''}`) : msg('等待模型输出', 'Waiting for model output');
    // Preparing arguments is not tool execution. Never show partial arguments or
    // reply text, which could contain split secrets or be mistaken for a Hub reply.
    return this.#emit('update', this.#phase.id, { title, system_label: systemLabel,
      ...(phase === 'tool' && update.toolName ? { system_detail: update.toolName } : {}) });
  }

  apply(update) {
    if (this.#closed || update.revision <= this.#revision) return false;
    if (update.type === 'start') {
      this.#finishAttempt('unknown');
      this.#attempt = update.attemptId;
      this.#revision = update.revision;
      return this.#display('waiting');
    }
    if (update.attemptId !== this.#attempt) return false;
    this.#revision = update.revision;
    if (update.type === 'delta') return this.#display(update.phase, update);
    this.#finishAttempt(update.outcome === 'committed' ? 'completed' : 'unknown', update.text);
    this.#attempt = null;
    return true;
  }

  finish(state) {
    this.#closed = true;
    this.#finishAttempt(state === 'completed' ? 'completed' : state === 'cancelled' ? 'cancelled' : 'unknown');
    this.#attempt = null;
    this.activity.finish(state);
  }
}
