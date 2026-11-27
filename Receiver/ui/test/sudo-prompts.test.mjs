import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';
import { once } from 'node:events';
import { request as httpRequest } from 'node:http';
import { mkdtemp, rm, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';
import { fileURLToPath } from 'node:url';
import { test } from 'node:test';
import { createServer, runService } from '../server.mjs';

test('headless web authorization supports retry, single-use answers and cancellation', {
  skip: process.platform !== 'linux' || process.getuid() === 0, timeout: 15000,
}, async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'hh-web-auth-test-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const script = path.join(dir, 'manager');
  await writeFile(script, 'source "$REAL_MANAGER" help >/dev/null\nadmin true\necho completed\n');
  await writeFile(path.join(dir, 'sudo'), [
    '#!/bin/sh', 'test "$1" = -A || exit 2',
    'for attempt in 1 2; do',
    '  answer=$("$SUDO_ASKPASS") || exit 1',
    '  [ "$answer" = "synthetic password" ] && exit 0',
    'done', 'exit 1',
  ].join('\n'), { mode: 0o755 });
  const env = { PATH: dir + ':/usr/bin:/bin', HOME: dir, REAL_MANAGER: fileURLToPath(new URL('../../scripts/service.sh', import.meta.url)) };
  const { server, token } = createServer({ port: 0, actions: {
    action: () => runService(['dsh-acp', 'start'], '', { env, script, timeoutMs: 8000 }),
  } });
  server.listen(0, '127.0.0.1');
  await once(server, 'listening');
  t.after(() => { server.closeAllConnections(); server.close(); });
  const client = randomUUID(), other = randomUUID();
  const request = (endpoint, body, tab = client, auth = token) => new Promise((resolve, reject) => {
    const req = httpRequest('http://127.0.0.1:' + server.address().port + '/api/' + endpoint, {
      method: body ? 'POST' : 'GET', headers: { Host: 'localhost:0', 'x-ui-token': auth, 'x-ui-client': tab, 'Content-Type': 'application/json' },
    }, response => {
      let text = '';
      response.on('data', chunk => { text += chunk; });
      response.on('end', () => resolve({ status: response.statusCode, value: JSON.parse(text) }));
    });
    req.on('error', reject);
    req.end(body ? JSON.stringify(body) : undefined);
  });
  const next = async previous => {
    for (let i = 0; i < 100; i++) {
      const { status, value: { prompt } } = await request('sudo-prompt');
      assert.equal(status, 200);
      if (prompt && prompt.id !== previous) return prompt;
      await sleep(20);
    }
    assert.fail('missing askpass request');
  };
  const job = request('action', {});
  const first = await next();
  assert.equal(first.target, 'dsh-acp');
  assert.equal((await request('sudo-prompt', null, client, 'bad')).status, 403);
  assert.equal((await request('sudo-prompt', null, other)).value.prompt, null);
  assert.equal((await request('sudo-prompt', { id: first.id, cancel: true }, other)).status, 409);
  await request('sudo-prompt', { id: first.id, password: 'wrong fixture' });
  const retry = await next(first.id);
  assert.deepEqual((await request('sudo-prompt', { id: retry.id, password: 'synthetic password' })).value, { ok: true });
  assert.deepEqual((await job).value, { ok: true, code: 0, output: 'completed' });
  assert.equal((await request('sudo-prompt', { id: retry.id, password: 'stale' })).status, 409);
  const cancelled = request('action', {});
  await request('sudo-prompt', { id: (await next()).id, cancel: true });
  assert.equal((await cancelled).value.ok, false);
  assert.equal((await request('sudo-prompt')).value.prompt, null);
});
