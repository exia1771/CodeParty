const FIRST_PROGRESS_WAIT_MS = 15_000;

/** Milestones for one submitted native prompt. Callers supply fixed classifications only. */
export function startPromptTiming(notify, { waitsForAck = false } = {}) {
  if (typeof notify !== 'function') return null;
  const startedTick = performance.now();
  const elapsed = (tick = performance.now()) => Math.round(tick - startedTick);
  let accepted = false, progressSeen = false, closed = false;
  const waitTimer = setTimeout(() => notify('native-prompt-waiting', {
    stage: waitsForAck && !accepted ? 'turn_start_ack' : 'first_progress',
    elapsedMs: elapsed(),
  }), FIRST_PROGRESS_WAIT_MS);
  waitTimer.unref?.();

  function close() {
    closed = true;
    clearTimeout(waitTimer);
  }

  return {
    get progressSeen() { return progressSeen; },
    accept() {
      if (closed || accepted) return;
      accepted = true;
      notify('native-prompt-accepted', { elapsedMs: elapsed() });
    },
    progress(kind, receivedTick) {
      if (closed || progressSeen || !kind) return;
      progressSeen = true;
      clearTimeout(waitTimer);
      notify('native-prompt-first-progress', { kind, elapsedMs: elapsed(receivedTick) });
    },
    finish(status) {
      if (closed) return;
      close();
      notify('native-prompt-ended', { status, progressSeen, elapsedMs: elapsed() });
    },
    close,
  };
}

/** ACP session updates are also used for input echoes, replay and context-only usage. */
export function acpPromptProgressKind(update) {
  switch (update?.sessionUpdate) {
    case 'agent_message_chunk':
    case 'agent_thought_chunk':
      if (update.content?.type !== 'text' || typeof update.content.text !== 'string' || update.content.text.length === 0) return null;
      return update.sessionUpdate === 'agent_message_chunk' ? 'reply' : 'reasoning';
    case 'plan':
      return Array.isArray(update.entries) && update.entries.length > 0 ? 'plan' : null;
    case 'tool_call':
      return typeof update.toolCallId === 'string' && /^[^\x00-\x1f\x7f]{1,256}$/.test(update.toolCallId) ? 'tool' : null;
    default:
      return null;
  }
}
