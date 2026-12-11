// Receiver-side authority for one Browser Use preview. The Hub decides who holds control; the
// Receiver only applies that decision and reports what it actually applied. Inputs are accepted
// only from a confirmed user take-over, in strictly increasing order, one at a time. A duplicate
// replays its cached acknowledgement; a gap or an unknown outcome ends the take-over and releases
// every key/button the human still holds, because guessing is worse than handing control back.
//
// Nothing here touches Playwright: callers apply the normalized event, then complete it. An ack
// therefore never claims `accepted: true` before the page really received the input.

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const MAX_TEXT = 2000;
const MAX_KEY = 32;
const MAX_ACKS = 64;
const MAX_VIEWPORT = 8192;
const BUTTONS = new Set(['left', 'middle', 'right']);
const MODIFIERS = new Set(['Shift', 'Control', 'Alt', 'Meta']);

export const CONTROL_STATES = Object.freeze(['agent', 'user']);
export const ACK_REASONS = Object.freeze(['not_in_control', 'stale_revision', 'throttled', 'invalid_input',
  'action_failed', 'navigation_blocked', 'publisher_disconnected']);
export const RELEASE_REASONS = Object.freeze(['takeover_released', 'focus_lost', 'disconnected', 'revoked',
  'control_full', 'preview_closed', 'subscriber_disconnected', 'sequence_gap']);

export class BrowserControlError extends Error {
  constructor(code, message, details = {}) {
    super(message);
    this.name = 'BrowserControlError';
    this.code = code;
    this.details = details;
  }
}

const integer = (value, min, max) => Number.isSafeInteger(value) && value >= min && value <= max;
const uuid = value => typeof value === 'string' && UUID.test(value);
const finite = value => typeof value === 'number' && Number.isFinite(value);

const WIRE_REASONS = Object.freeze({ takeover_released: 'user_released', control_full: 'publisher_disconnected',
  sequence_gap: 'publisher_disconnected' });

/** The Hub publishes ASCII reason codes; local-only causes map onto the closest published code. */
function wireReason(reason) {
  return reason == null ? null : (WIRE_REASONS[reason] ?? reason);
}

function ackFor(_previewId, revision, inputSeq, accepted, reason = null) {
  // Exact Hub wire shape: the connection already binds this preview, so no extra id is sent.
  return { type: 'input_ack', control_revision: revision, input_seq: inputSeq,
    accepted: Boolean(accepted), reason: accepted ? null : reason };
}

/**
 * One preview's control and input state. `control_revision` is monotonic; `input_seq` restarts at
 * 1 for each new take-over revision and every in-flight completion is bound to the object identity
 * returned by `prepare`, so a late callback from an older take-over cannot disturb a newer one.
 */
export class PreviewControl {
  #previewId;
  #branchId;
  #controller = 'agent';
  #revision = 0;
  #appliedRevision = 0;
  #releasedReason = null;
  #confirmed = false;
  #appliedSeq = 0;
  #pending = null;
  #acks = new Map();
  #keys = new Map();
  #buttons = new Set();

  constructor({ previewId, branchId, viewport = { width: 1280, height: 720 } } = {}) {
    if (!uuid(previewId)) throw new BrowserControlError('CONTROL_PREVIEW_INVALID', 'preview_id 必须是 UUID。');
    if (!uuid(branchId)) throw new BrowserControlError('CONTROL_BRANCH_INVALID', 'branch_id 必须是 UUID。');
    this.#previewId = previewId;
    this.#branchId = branchId;
    this.viewport = { width: viewport.width, height: viewport.height };
  }

  get previewId() { return this.#previewId; }
  get branchId() { return this.#branchId; }
  get revision() { return this.#revision; }
  get controller() { return this.#controller; }
  get confirmed() { return this.#confirmed; }
  get pending() { return this.#pending ? { ...this.#pending } : null; }
  get heldKeys() { return [...this.#keys.keys()]; }
  get heldButtons() { return [...this.#buttons]; }

  get state() {
    return { type: 'control_state', controller: this.#controller, revision: this.#revision,
      applied: this.#confirmed, reason: wireReason(this.#releasedReason) };
  }

  setViewport(viewport) {
    if (!viewport || !integer(viewport.width, 1, MAX_VIEWPORT) || !integer(viewport.height, 1, MAX_VIEWPORT)) return;
    this.viewport = { width: viewport.width, height: viewport.height };
  }

  /**
   * Apply a Hub control decision. The caller must execute the returned `releases` on the page
   * before sending `state` back: until then the take-over is not confirmed and input stays shut.
   */
  applyControl({ controller, revision, reason = null } = {}) {
    if (!CONTROL_STATES.includes(controller))
      throw new BrowserControlError('CONTROL_STATE_INVALID', 'controller 必须是 agent 或 user。');
    if (!integer(revision, 1, 0x7fffffff))
      throw new BrowserControlError('CONTROL_REVISION_INVALID', 'control_revision 必须是正整数。');
    if (revision <= this.#revision) return { applied: false, releases: [], state: this.state };

    const releases = controller === 'agent' ? this.#releaseHeldInputs() : [];
    if (this.#pending) {
      this.#remember(this.#pending.inputSeq,
        ackFor(this.#previewId, this.#revision, this.#pending.inputSeq, false, 'publisher_disconnected'));
      this.#pending = null;
    }
    this.#controller = controller;
    this.#revision = revision;
    this.#appliedRevision = revision;
    this.#confirmed = true;
    this.#releasedReason = reason;
    // Every genuinely new user revision starts at sequence one, including a tab
    // switch which keeps the same owner while replacing the target page.
    if (controller === 'user') {
      this.#appliedSeq = 0;
      this.#acks.clear();
    }
    return { applied: true, releases, state: this.state, reason };
  }

  /** The page failed to apply the control change; report the still-effective controller. */
  failControl(directive, reason = 'action_failed') {
    if (!directive?.applied) return { state: this.state, releases: [] };
    return { state: { ...this.state, applied_controller: 'agent', applied_revision: this.#appliedRevision,
      reason }, releases: [] };
  }

  /** Give control back locally (gap, unknown outcome, socket loss). Hub learns via control_state. */
  releaseLocal(reason = 'disconnected', revision = this.#revision) {
    if (!RELEASE_REASONS.includes(reason))
      throw new BrowserControlError('CONTROL_REASON_INVALID', '未知的控制权释放原因。');
    if (revision < this.#revision) return { applied: false, releases: [], state: this.state };
    const releases = this.#releaseHeldInputs();
    if (this.#pending) {
      this.#remember(this.#pending.inputSeq,
        ackFor(this.#previewId, this.#revision, this.#pending.inputSeq, false, 'publisher_disconnected'));
      this.#pending = null;
    }
    this.#controller = 'agent';
    this.#revision = revision;
    this.#appliedRevision = revision;
    this.#confirmed = true;
    this.#releasedReason = reason;
    return { applied: true, releases, state: this.state };
  }

  /**
   * Atomically take every currently held key/button. Exactly one caller (release_all, a control
   * hand-back, or a link-loss path) receives each release, so the page never sees two keyups.
   */
  drainHeldInputs() { return this.#releaseHeldInputs(); }

  #releaseHeldInputs() {
    const releases = [];
    for (const key of this.#keys.keys()) releases.push({ type: 'key_up', key });
    for (const button of this.#buttons) releases.push({ type: 'mouse_up', button });
    this.#keys.clear();
    this.#buttons.clear();
    return releases;
  }

  /**
   * Validate an inbound input without executing it. On success the caller applies `event` and
   * then calls `complete(prepared, ...)`, the only path to `accepted: true`.
   */
  prepareInput(input) {
    const inputSeq = input?.input_seq;
    if (!integer(inputSeq, 1, 0x7fffffff))
      throw new BrowserControlError('CONTROL_SEQ_INVALID', 'input_seq 必须是正整数。');
    if (this.#controller !== 'user' || !this.#confirmed)
      return { ok: false, ack: ackFor(this.#previewId, this.#revision, inputSeq, false, 'not_in_control') };
    if (input.control_revision !== this.#revision)
      return { ok: false, ack: ackFor(this.#previewId, this.#revision, inputSeq, false, 'stale_revision') };
    const replay = this.#acks.get(inputSeq);
    if (replay) return { ok: false, replay: true, ack: replay, releases: [] };
    if (this.#pending)
      return this.#endWith('control_full', this.#remember(inputSeq,
        ackFor(this.#previewId, this.#revision, inputSeq, false, 'throttled')));
    if (inputSeq !== this.#appliedSeq + 1)
      return this.#endWith('sequence_gap', this.#remember(inputSeq,
        ackFor(this.#previewId, this.#revision, inputSeq, false, 'throttled')));

    let event;
    try { event = this.#normalize(input); }
    catch (error) {
      if (!(error instanceof BrowserControlError)) throw error;
      // A malformed payload consumes its sequence number: a duplicate must not retry it.
      this.#appliedSeq = inputSeq;
      return { ok: false, ack: this.#remember(inputSeq,
        ackFor(this.#previewId, this.#revision, inputSeq, false, 'invalid_input')) };
    }
    const token = { inputSeq, event, revision: this.#revision };
    this.#pending = token;
    return { ok: true, event, inputSeq, revision: this.#revision, token, releases: [] };
  }

  #endWith(reason, ack) {
    const ended = this.releaseLocal(reason);
    return { ok: false, ack, releases: ended.releases, released: ended.applied, state: ended.state };
  }

  #normalize(input) {
    // Only pointer events carry coordinates; keys, text and release_all must work even when the
    // window no longer has a usable frame size (e.g. the user tabbed away mid-take-over).
    switch (input?.event) {
      case 'mouse_move':
        return { type: 'mouse', action: 'move', ...this.#scale(input), button: 'left' };
      case 'mouse_down':
      case 'mouse_up': {
        const button = input.button ?? 'left';
        if (!BUTTONS.has(button)) throw new BrowserControlError('invalid_input', '未知鼠标按键。');
        return { type: 'mouse', action: input.event === 'mouse_down' ? 'down' : 'up', ...this.#scale(input), button };
      }
      case 'wheel':
        if (!finite(input.delta_x) || !finite(input.delta_y) || Math.abs(input.delta_x) > 2000 || Math.abs(input.delta_y) > 2000)
          throw new BrowserControlError('invalid_input', '滚轮距离无效。');
        return { type: 'wheel', ...this.#scale(input), delta_x: input.delta_x, delta_y: input.delta_y };
      case 'key_down':
      case 'key_up': {
        if (typeof input.key !== 'string' || !input.key || input.key.length > MAX_KEY || /\p{Cc}/u.test(input.key))
          throw new BrowserControlError('invalid_input', '按键事件无效。');
        if (input.modifiers != null && (!Array.isArray(input.modifiers) || input.modifiers.some(m => !MODIFIERS.has(m))))
          throw new BrowserControlError('invalid_input', '修饰键无效。');
        return { type: 'key', action: input.event === 'key_down' ? 'down' : 'up', key: input.key,
          modifiers: input.modifiers ?? [] };
      }
      case 'text_input':
        if (typeof input.text !== 'string' || !input.text || input.text.length > MAX_TEXT || input.text.includes('\0'))
          throw new BrowserControlError('invalid_input', '输入文本不得超过 2000 字符。');
        return { type: 'text', text: input.text };
      case 'release_all':
        return { type: 'release_all' };
      default:
        throw new BrowserControlError('invalid_input', '未知输入事件。');
    }
  }

  /** Client coordinates are CSS pixels for its viewport; scale to the current layout and clamp. */
  #scale(input) {
    const width = input.viewport_width, height = input.viewport_height;
    if (!finite(input.x) || !finite(input.y) || !finite(width) || !finite(height) || width <= 0 || height <= 0)
      throw new BrowserControlError('invalid_input', '坐标无效。');
    const x = Math.min(this.viewport.width - 1, Math.max(0, Math.round(input.x * this.viewport.width / width)));
    const y = Math.min(this.viewport.height - 1, Math.max(0, Math.round(input.y * this.viewport.height / height)));
    return { x, y };
  }

  /** Record the outcome after the browser actually applied (or failed to apply) the event. */
  complete(prepared, { applied = true, reason = null } = {}) {
    if (!prepared?.ok || !this.#pending || this.#pending !== prepared.token)
      return { ack: null, ignored: true, releases: [] };
    const { inputSeq, event, revision } = prepared.token;
    this.#pending = null;
    if (applied) {
      if (event.type === 'key') {
        if (event.action === 'down') this.#keys.set(event.key, inputSeq);
        else this.#keys.delete(event.key);
      } else if (event.type === 'mouse') {
        if (event.action === 'down') this.#buttons.add(event.button);
        else if (event.action === 'up') this.#buttons.delete(event.button);
      } else if (event.type === 'release_all') {
        for (const key of this.#keys.keys()) this.#keys.delete(key);
        this.#buttons.clear();
      }
      this.#appliedSeq = inputSeq;
    }
    const ack = ackFor(this.#previewId, revision, inputSeq, applied,
      applied ? null : reason ?? 'action_failed');
    this.#remember(inputSeq, ack);
    if (applied) return { ack, releases: [] };
    const ended = this.releaseLocal('disconnected');
    return { ack, releases: ended.releases };
  }

  /** The page could not confirm what happened; end the take-over instead of guessing. */
  abandon(prepared, reason = 'action_failed') {
    if (!this.#pending || this.#pending !== prepared?.token) return { ack: null, ignored: true, releases: [] };
    const { inputSeq, revision } = prepared.token;
    this.#pending = null;
    const ack = this.#remember(inputSeq, ackFor(this.#previewId, revision, inputSeq, false, reason));
    const ended = this.releaseLocal('disconnected');
    return { ack, releases: ended.releases };
  }

  #remember(inputSeq, ack) {
    this.#acks.set(inputSeq, ack);
    if (this.#acks.size > MAX_ACKS) this.#acks.delete(this.#acks.keys().next().value);
    return ack;
  }
}
