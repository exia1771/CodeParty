// Makes DSH's write-behind projection cache current right after each assistant/message, so
// the receiver can publish a per-model-call decode sample without waiting for the default
// 200-event / 5 s threshold. It writes no content of its own and never reads message text.
export const name = 'harnesshub-projection-flush';
export const inject = ['sessionProjectionCache'];

export function apply(ctx) {
  ctx.on?.('session/event', (session, event) => {
    if (event.type !== 'assistant/message') return;
    void ctx.sessionProjectionCache.flushSoft(session, 'harnesshub-call-throughput');
  });
}
