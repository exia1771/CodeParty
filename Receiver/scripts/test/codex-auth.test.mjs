import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdir, mkdtemp, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { createRuntimeController } from '../runtime-control.mjs';
import { resolveSharedPaths, targetInstance } from '../runtime-config.mjs';

const FAKE_CODEX = `#!/usr/bin/env node
const fs = require('node:fs');
const path = require('node:path');
const home = process.env.CODEX_HOME;
const auth = path.join(home, 'auth.json');
const args = process.argv.slice(2);
if (args[0] === '--version') { console.log('0.163.0'); process.exit(0); }
if (args[0] === 'login' && args[1] === 'status') {
  if (fs.existsSync(path.join(home, 'ghost-status'))) { console.log('Logged in using ChatGPT'); process.exit(0); }
  if (fs.existsSync(path.join(home, 'bad-status'))) process.exit(1);
  if (fs.existsSync(auth)) { console.log('Logged in using ChatGPT'); process.exit(0); }
  process.exit(1);
}
if (args[0] === 'logout') {
  if (!fs.existsSync(path.join(home, 'fail-logout'))) fs.unlinkSync(auth);
  process.exit(0);
}
if (args[0] === 'login') {
  if (fs.existsSync(path.join(home, 'noop-login'))) { process.stdin.resume(); process.exit(0); }
  let input = '';
  process.stdin.setEncoding('utf8');
  process.stdin.on('data', chunk => { input += chunk; });
  process.stdin.on('end', () => {
    fs.writeFileSync(auth, JSON.stringify({ token: input.trim() || 'device-token' }), { mode: 0o600 });
    console.log('logged in');
  });
  process.stdin.resume();
  return;
}
process.exit(2);
`;

async function makeInstance(t) {
  const root = await mkdtemp(path.join(tmpdir(), 'hh-codex-auth-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  const shared = resolveSharedPaths(process.env, { root });
  const instance = targetInstance(shared, 'codex-app-server@auth');
  const home = path.join(instance.dataDir, 'codex-home');
  await mkdir(instance.configDir, { recursive: true });
  await mkdir(home, { recursive: true });
  const executable = path.join(root, 'fake-codex.cjs');
  await writeFile(executable, FAKE_CODEX, { mode: 0o700 });
  await writeFile(instance.configFile, JSON.stringify({
    hub: { base_url: 'http://127.0.0.1:1' },
    codex: { executable, home, workspace: path.join(instance.dataDir, 'workspace') },
    state_dir: path.join(instance.dataDir, 'state'),
  }));
  return { shared, instance, home };
}

test('Codex login/logout only report success when the auth credential actually changes', async t => {
  const { shared, instance, home } = await makeInstance(t);
  const ctrl = createRuntimeController({ shared, env: { PATH: process.env.PATH } });
  const first = await ctrl.login('codex-app-server@auth', 'api_key', { stdinText: 'sk-synthetic', lang: 'en' });
  assert.equal(first.ok, true);

  await writeFile(path.join(home, 'noop-login'), '1');
  await assert.rejects(
    () => ctrl.login('codex-app-server@auth', 'device', { lang: 'en' }),
    error => error.code === 'LOGIN_UNCONFIRMED' && !error.message.includes('sk-synthetic'),
  );

  await writeFile(path.join(home, 'fail-logout'), '1');
  await assert.rejects(
    () => ctrl.logout('codex-app-server@auth', { lang: 'en' }),
    error => error.code === 'LOGOUT_UNCONFIRMED',
  );

  await writeFile(path.join(home, 'ghost-status'), '1');
  await assert.rejects(
    () => ctrl.logout('codex-app-server@auth', { lang: 'en' }),
    error => error.code === 'LOGOUT_UNCONFIRMED',
  );
});
