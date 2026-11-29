// Bounded hand-off from a foreground management page to the background one. Used on Windows where
// there is no systemd Restart=always: wait for the user's own page to exit, then start the service
// page exactly once. Detection uses the fixed /api/health marker, never a page title.
import http from 'node:http';
import net from 'node:net';

export const CONSOLE_APP_ID = 'code-party-receiver-console';
export const defaultHandoffTimeoutMs = 5 * 60 * 1000;

/**
 * 'ours' | 'foreign' | 'closed'. The total deadline is enforced independently of the socket's
 * idle timeout, and an oversized body ends the probe immediately instead of waiting for `end`.
 * It only closes its own probe socket; the listener is never killed.
 */
export function probeConsole(port, { timeoutMs = 1200, maxBytes = 4096 } = {}) {
  return new Promise(resolve => {
    let settled = false;
    let body = '';
    let timer;
    const finish = state => {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      request.destroy();
      resolve(state);
    };
    const request = http.get({ host: '127.0.0.1', port, path: '/api/health' }, response => {
      if (response.statusCode !== 200) {
        response.resume();
        finish('foreign');
        return;
      }
      response.setEncoding('utf8');
      response.on('data', chunk => {
        if (settled) return;
        body += chunk;
        if (body.length > maxBytes) {
          finish('foreign');
          response.destroy();
        }
      });
      response.on('end', () => {
        if (settled) return;
        try { finish(JSON.parse(body)?.app === CONSOLE_APP_ID ? 'ours' : 'foreign'); }
        catch { finish('foreign'); }
      });
      response.on('aborted', () => finish('closed'));
      response.on('error', () => finish('closed'));
    });
    timer = setTimeout(() => finish('closed'), Math.max(1, timeoutMs));
    request.on('error', () => finish('closed'));
  });
}

export function portOpen(port) {
  return new Promise(resolve => {
    const socket = net.connect({ host: '127.0.0.1', port });
    const finish = result => { socket.destroy(); resolve(result); };
    socket.setTimeout(800, () => finish(false));
    socket.once('connect', () => finish(true));
    socket.once('error', () => finish(false));
  });
}

/**
 * Waits until the port has no listener (ready), an unrelated service owns it (foreign), or the
 * bounded timeout expires. `probe`, `open`, `sleep`, and `now` are injectable for tests.
 */
export async function waitForHandoff({
  port, timeoutMs = defaultHandoffTimeoutMs, pollMs = 1000, probeTimeoutMs = 1200,
  probe = probeConsole, open = portOpen, sleep = ms => new Promise(resolve => setTimeout(resolve, ms)), now = Date.now,
}) {
  const deadline = now() + timeoutMs;
  while (true) {
    const remaining = deadline - now();
    if (remaining <= 0) return { result: 'timeout' };
    const state = await probe(port, { timeoutMs: Math.max(1, Math.min(probeTimeoutMs, remaining)) });
    if (state === 'foreign') return { result: 'foreign' };
    if (state === 'closed' && !(await open(port))) return { result: 'ready' };
    const left = deadline - now();
    if (left <= 0) return { result: 'timeout' };
    await sleep(Math.min(pollMs, left));
  }
}
