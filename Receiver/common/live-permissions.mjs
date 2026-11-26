// A permission intent never owns native session lifetime. It only changes the
// existing session policy, with a separate revision and an honest native receipt.
const modes = new Set(['workspace_write', 'full_access']);
const signature = value => JSON.stringify([value?.generation, value?.requestId, value?.revision, value?.mode]);

export class LivePermissionControl {
  constructor() { this.states = new WeakMap(); this.running = new WeakMap(); }

  receipt(route, identity = null) {
    const state = this.states.get(route);
    if (identity && state && (state.thread !== identity.threadId || state.target.generation !== identity.generation
      || state.target.requestId !== identity.requestId)) return null;
    return state ? { revision: state.target.revision, state: state.state,
      permission_mode: state.actual, error_code: state.error ?? null } : null;
  }

  failDeferred(route, mode) {
    const state = this.states.get(route);
    if (state?.state !== 'deferred' || state.target.mode !== mode) return false;
    state.state = 'failed'; state.actual = null; state.error = 'native_unconfirmed';
    return true;
  }

  async ensure(route, options) {
    const { target, current, threadId, actual, busy, apply, invalidate, changed } = options;
    const intent = target();
    if (!intent || intent.revision === 0) { this.states.delete(route); return true; }
    if (!Number.isSafeInteger(intent.revision) || intent.revision < 1 || !modes.has(intent.mode)) return false;
    if (!current() || !threadId()) return false;
    const thread = threadId(), sig = signature(intent);
    let state = this.states.get(route);
    if (!state || state.sig !== sig || state.thread !== thread) {
      state = { target: intent, sig, thread, state: 'applying', actual: actual(), error: null };
      this.states.set(route, state);
      // Synchronous: an old card/grant cannot approve across the selection change.
      invalidate();
      await changed();
    }
    // Reporting can outlive a newer selection which has already been applied.
    // Fence before touching native policy, not merely before publishing its result.
    if (!current() || threadId() !== thread) return false;
    if (signature(target()) !== sig || this.states.get(route) !== state) return this.ensure(route, options);
    if (state.state === 'failed') return false;
    if (state.state === 'applied' && actual() === intent.mode) return true;
    if (state.state === 'applied') {
      state.state = 'failed'; state.actual = actual(); state.error = 'native_unconfirmed';
      invalidate(); await changed();
      return false;
    }
    const pending = this.running.get(route);
    if (pending) {
      await pending;
      return this.ensure(route, options);
    }
    if (state.state === 'deferred' && actual() === intent.mode) {
      state.actual = actual(); state.state = 'applied';
      await changed();
      return true;
    }
    if (state.state === 'deferred' && busy()) return false;
    const isCurrent = () => current() && threadId() === thread && signature(target()) === sig
      && this.states.get(route) === state;
    const operation = (async () => {
      try {
        const result = await apply(thread, intent.mode);
        if (!isCurrent()) return false;
        state.actual = actual();
        if (result?.state === 'deferred') state.state = 'deferred';
        else if (result?.state === 'applied' && result.permissionMode === intent.mode && state.actual === intent.mode)
          state.state = 'applied';
        else throw Object.assign(new Error('PERMISSION_MODE_UNCONFIRMED'), { code: 'PERMISSION_MODE_UNCONFIRMED' });
      } catch (error) {
        if (!isCurrent()) return false;
        state.state = 'failed';
        state.actual = error && Object.hasOwn(error, 'actualPermissionMode')
          ? modes.has(error.actualPermissionMode) ? error.actualPermissionMode : null : actual();
        state.error = error?.code === 'WORKSPACE_UNSUPPORTED' ? 'unsupported' : 'native_unconfirmed';
      }
      if (isCurrent()) await changed();
      return state.state === 'applied';
    })();
    this.running.set(route, operation);
    try { await operation; }
    finally { if (this.running.get(route) === operation) this.running.delete(route); }
    if (current() && signature(target()) !== sig) return this.ensure(route, options);
    return isCurrent() && state.state === 'applied';
  }
}
