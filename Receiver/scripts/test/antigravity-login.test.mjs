import { test } from 'node:test';
import assert from 'node:assert/strict';
import { access, mkdir, mkdtemp, rm, stat, utimes, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { createRuntimeController } from '../runtime-control.mjs';
import { resolveSharedPaths, targetInstance } from '../runtime-config.mjs';

const FAKE_AGY = `#!/usr/bin/env node
if (process.argv.includes('--login')) {
  process.stdin.resume();
  setTimeout(() => process.exit(0), 10);
} else {
  process.exit(0);
}
`;

test('Google login with an old credential is unconfirmed and does not clear the existing key', async t => {
  const root = await mkdtemp(path.join(tmpdir(), 'hh-agy-login-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  const shared = resolveSharedPaths(process.env, { root });
  const instance = targetInstance(shared, 'antigravity@login');
  const home = path.join(instance.dataDir, 'antigravity-home');
  const executable = path.join(root, 'fake-agy.mjs');
  await mkdir(instance.configDir, { recursive: true });
  await mkdir(path.join(home, '.gemini', 'antigravity-cli'), { recursive: true });
  await writeFile(executable, FAKE_AGY, { mode: 0o700 });
  const tokenFile = path.join(home, '.gemini', 'antigravity-cli', 'antigravity-oauth-token');
  await writeFile(tokenFile, 'old-token', { mode: 0o600 });
  // Deliberately only ~0.5s old: a startedAt-2s window would falsely accept it.
  const old = new Date(Date.now() - 500);
  await utimes(tokenFile, old, old);
  await writeFile(instance.secretsFile, 'GEMINI_API_KEY=synthetic-old-key\n', { mode: 0o600 });
  await writeFile(instance.configFile, JSON.stringify({
    hub: { base_url: 'http://127.0.0.1:1' },
    antigravity: { executable, home, workspace: path.join(instance.dataDir, 'workspace') },
    state_dir: path.join(instance.dataDir, 'state'),
  }));
  const ctrl = createRuntimeController({ shared, env: { PATH: process.env.PATH } });
  await assert.rejects(
    () => ctrl.login('antigravity@login', 'google', { lang: 'en' }),
    error => error.code === 'LOGIN_UNCONFIRMED' && !error.message.includes('synthetic-old-key'),
  );
  assert.equal(await (await stat(tokenFile)).isFile(), true);
  assert.equal(await (await access(path.join(instance.configDir, 'secrets.env')).then(() => true).catch(() => false)), true);
});
