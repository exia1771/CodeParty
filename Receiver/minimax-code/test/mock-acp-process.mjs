#!/usr/bin/env node
// Child-process ACP fixture for testing AcpPeer stdio framing, noise, timeouts, and permission RPCs.
import readline from 'node:readline';

const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
const send = obj => process.stdout.write(`${JSON.stringify(obj)}\n`);

rl.on('line', async line => {
  if (!line.trim()) return;
  let msg;
  try { msg = JSON.parse(line); } catch { return; }

  if (msg.method === 'initialize') {
    process.stdout.write('non-json banner noise sk-secret-should-not-matter\n');
    send({ jsonrpc: '2.0', method: 'bad_without_fields' });
    send({ foo: 'not-jsonrpc' });
    send({ jsonrpc: '2.0', id: 999999, result: { stale: true } });
    send({
      jsonrpc: '2.0',
      id: msg.id,
      result: {
        protocolVersion: 1,
        agentInfo: { name: 'minimax-code', version: '0.8.2' },
        agentCapabilities: { mcpCapabilities: { http: true }, sessionCapabilities: { resume: {}, close: {} } },
      },
    });
    return;
  }

  if (msg.method === 'echo/stderr') {
    process.stderr.write('diagnostic stderr line 1 key=sk-secret-stderr-777\n');
    send({ jsonrpc: '2.0', id: msg.id, result: { echoed: msg.params?.value ?? null } });
    return;
  }

  if (msg.method === 'slow/timeout') {
    setTimeout(() => {
      send({ jsonrpc: '2.0', id: msg.id, result: { late: true } });
    }, msg.params?.delayMs ?? 120);
    return;
  }

  if (msg.method === 'session/resume') {
    send({ jsonrpc: '2.0', id: msg.id, result: { sessionId: msg.params.sessionId, history: 'x'.repeat(17 * 1024 * 1024) } });
    return;
  }

  if (msg.method === 'test/oversized') {
    const big = 'x'.repeat(msg.params?.bytes ?? 17 * 1024 * 1024);
    process.stdout.write(`{"jsonrpc":"2.0","padding":"${big}"}\n`);
    send({ jsonrpc: '2.0', id: msg.id, result: { survived: true } });
    return;
  }

  if (msg.method === 'trigger/permission') {
    send({
      jsonrpc: '2.0',
      id: 'perm-1',
      method: 'session/request_permission',
      params: { sessionId: msg.params?.sessionId ?? 's1', toolCall: msg.params?.toolCall ?? {} },
    });
    const waitReply = new Promise(resolve => {
      const handler = replyLine => {
        try {
          const parsed = JSON.parse(replyLine);
          if (parsed.id === 'perm-1') {
            rl.removeListener('line', handler);
            resolve(parsed);
          }
        } catch { /* ignore */ }
      };
      rl.on('line', handler);
    });
    const decision = await waitReply;
    send({ jsonrpc: '2.0', id: msg.id, result: { clientResponse: decision.result ?? decision.error } });
    return;
  }

  if (msg.method === 'throw/handler') {
    send({
      jsonrpc: '2.0',
      id: 'err-req',
      method: 'client/boom',
      params: {},
    });
    const waitReply = new Promise(resolve => {
      const handler = replyLine => {
        try {
          const parsed = JSON.parse(replyLine);
          if (parsed.id === 'err-req') {
            rl.removeListener('line', handler);
            resolve(parsed);
          }
        } catch { /* ignore */ }
      };
      rl.on('line', handler);
    });
    const errRes = await waitReply;
    send({ jsonrpc: '2.0', id: msg.id, result: errRes });
    return;
  }

  if (msg.id !== undefined) {
    send({ jsonrpc: '2.0', id: msg.id, error: { code: -32601, message: 'Method not found' } });
  }
});
