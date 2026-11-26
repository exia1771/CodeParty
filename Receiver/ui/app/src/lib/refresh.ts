/** A slow background snapshot is never superseded by the next timer tick.
 * Explicit refreshes still invalidate earlier responses (especially after a write). */
export function snapshotGate() {
  let sequence = 0;
  let pending = 0;
  return {
    begin() { pending++; return ++sequence; },
    current(id: number) { return id === sequence; },
    finish() { pending--; },
    invalidate() { sequence++; },
    canPoll() { return pending === 0; },
  };
}

const sleep = (ms: number) => new Promise<void>(resolve => setTimeout(resolve, ms));

/** Only an accepted, fresh snapshot can provide positive evidence of idle/stopped/terminal.
 * The total wait includes each fetch and the remaining time is passed to the fetch itself. */
export async function waitForFresh(
  refresh: (timeoutMs: number) => Promise<boolean>,
  check: () => boolean | null,
  timeoutMs: number,
  intervalMs = 2_000,
): Promise<boolean> {
  const deadline = performance.now() + timeoutMs;
  while (performance.now() < deadline) {
    const remaining = deadline - performance.now();
    let timer: ReturnType<typeof setTimeout>;
    const expired = new Promise<false>(resolve => { timer = setTimeout(() => resolve(false), remaining); });
    let fresh = false;
    try {
      fresh = await Promise.race([refresh(remaining), expired]);
    } catch {
      // A transport failure is missing evidence, not proof of the predicate.
    } finally {
      clearTimeout(timer!);
    }
    if (performance.now() >= deadline) return false;
    if (fresh) {
      const value = check();
      if (value === true) return true;
      if (value === null) return false;
    }
    await sleep(Math.min(intervalMs, Math.max(0, deadline - performance.now())));
  }
  return false;
}
