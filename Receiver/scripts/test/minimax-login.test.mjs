import test from 'node:test';
import assert from 'node:assert/strict';
import { access, mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { createRuntimeController, spawnLoginProcess } from '../runtime-control.mjs';
import { resolveSharedPaths, targetInstance } from '../runtime-config.mjs';

const FAKE_MCODE = `#!/usr/bin/env node
import { mkdir, readFile, rm, writeFile } from 'node:fs/promises';
import path from 'node:path';
import { existsSync } from 'node:fs';
const args = process.argv.slice(2);
const home = process.env.MINIMAX_DATA_DIR;
const auth = (region) => path.join(home, 'auth', 'prod', region, 'mcode-public', 'auth-state.json');
if (args[0] === 'login') {
  if (existsSync(path.join(home, '.fail-login'))) process.exit(0);
  const mutate = path.join(home, '.mutate-config');
  if (existsSync(mutate)) {
    const target = (await readFile(mutate, 'utf8')).trim();
    const current = JSON.parse(await readFile(target, 'utf8'));
    current.models = [{ provider: 'fixture', model_id: 'kept-model' }];
    await writeFile(target, JSON.stringify(current));
  }
  const region = args.at(-1) === 'global' ? 'en' : 'cn';
  await mkdir(path.dirname(auth(region)), { recursive: true });
  await writeFile(auth(region), JSON.stringify({ status: 'authenticated' }));
  process.exit(0);
}
if (args[0] === 'logout') {
  await rm(path.join(home, 'auth'), { recursive: true, force: true });
  process.exit(0);
}
if (args[0] === 'provider' && args[1] === 'list') {
  process.stdout.write('[]\\n');
  process.exit(0);
}
process.exit(2);
`;

// Group B only wires the manager around group A's native auth helpers; run this
// once the adapter lands in the merged tree.
const adapterReady = await access(new URL('../../minimax-code/src/native/sign-in.mjs', import.meta.url))
  .then(() => true, () => false);

test('MiniMax sign-in, sign-out, API key mode, and unconfirmed failures stay isolated',
  { skip: adapterReady ? false : 'requires the minimax-code adapter from group A' }, async t => {
  const root = await mkdtemp(path.join(tmpdir(), 'hh-mcode-login-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  const shared = resolveSharedPaths(process.env, { root: path.join(root, 'receiver') });
  const instance = targetInstance(shared, 'minimax-code@auth');
  const home = path.join(instance.dataDir, 'minimax-home');
  const executable = path.join(root, 'fake-mcode.mjs');
  await mkdir(instance.configDir, { recursive: true });
  await mkdir(home, { recursive: true });
  await writeFile(executable, FAKE_MCODE, { mode: 0o700 });
  await writeFile(instance.configFile, JSON.stringify({
    hub: { base_url: 'http://127.0.0.1:1' },
    minimax: {
      executable, home, workspace: path.join(instance.dataDir, 'workspace'),
      api_key_env: 'MINIMAX_API_KEY', region: null,
    },
    state_dir: path.join(instance.dataDir, 'state'),
  }));
  const ctrl = createRuntimeController({ shared, env: { PATH: process.env.PATH } });

  assert.equal((await ctrl.loginStatus('minimax-code@auth', { lang: 'en' })).state, 'signed_out');

  // ① Existing authorization is not reported as a fresh sign-in.
  await ctrl.login('minimax-code@auth', 'cn', { lang: 'en' });
  assert.equal((await ctrl.loginStatus('minimax-code@auth', { lang: 'en' })).state, 'signed_in');
  assert.match((await ctrl.loginStatus('minimax-code@auth', { lang: 'en' })).label, /CN/);
  const repeated = await ctrl.login('minimax-code@auth', 'cn', { lang: 'en' });
  assert.match(repeated.output, /already authorized/i);

  // ② CN -> Global with both region files present: the explicit selection wins.
  await ctrl.login('minimax-code@auth', 'global', { lang: 'en' });
  assert.match((await ctrl.loginStatus('minimax-code@auth', { lang: 'en' })).label, /Global/);
  assert.equal(JSON.parse(await readFile(instance.configFile, 'utf8')).minimax.region, 'global');
  assert.ok((await readFile(instance.restartFile, 'utf8')).includes('login'));

  await ctrl.logout('minimax-code@auth', { lang: 'en' });
  assert.equal((await ctrl.loginStatus('minimax-code@auth', { lang: 'en' })).state, 'signed_out');

  // A confirmed CN switch becomes the explicit region even if Global files remain.
  await ctrl.login('minimax-code@auth', 'cn', { lang: 'en' });
  assert.match((await ctrl.loginStatus('minimax-code@auth', { lang: 'en' })).label, /CN/);
  assert.equal(JSON.parse(await readFile(instance.configFile, 'utf8')).minimax.region, 'cn');

  // The management page follows this child and reports success only when the
  // supervisor has verified a new authorization.
  const config = JSON.parse(await readFile(instance.configFile, 'utf8'));
  const child = await spawnLoginProcess(shared, instance, config, 'cn', process.env);
  assert.equal(await new Promise(resolve => child.once('close', resolve)), 0);
  assert.equal((await ctrl.loginStatus('minimax-code@auth', { lang: 'en' })).state, 'signed_in');
  assert.match((await ctrl.loginStatus('minimax-code@auth', { lang: 'en' })).label, /CN/);
  assert.ok((await readFile(instance.restartFile, 'utf8')).includes('login'));

  // A zero-exit native command without a new authorization must fail the GUI job
  // and keep the existing CN credential.
  await rm(instance.restartFile, { force: true });
  await writeFile(path.join(home, '.fail-login'), '');
  const failed = await spawnLoginProcess(shared, instance, config, 'global', process.env);
  assert.notEqual(await new Promise(resolve => failed.once('close', resolve)), 0);
  assert.equal((await ctrl.loginStatus('minimax-code@auth', { lang: 'en' })).state, 'signed_in');
  assert.match((await ctrl.loginStatus('minimax-code@auth', { lang: 'en' })).label, /CN/);
  assert.equal(await readFile(instance.restartFile, 'utf8').catch(() => null), null);

  await rm(path.join(home, '.fail-login'), { force: true });
  await ctrl.login('minimax-code@auth', 'api_key', { stdinText: '  sk-synthetic-mcode  ', lang: 'en' });
  assert.equal((await ctrl.loginStatus('minimax-code@auth', { lang: 'en' })).label, 'API Key');
  const configYaml = await readFile(path.join(home, 'config.yaml'), 'utf8');
  assert.match(configYaml, /minimaxModelSource: minimax_api_key/);
  assert.match(configYaml, /\$\{MINIMAX_API_KEY\}/);
  assert.ok(!configYaml.includes('sk-synthetic-mcode'));

  await ctrl.logout('minimax-code@auth', { lang: 'en' });
  assert.equal((await ctrl.loginStatus('minimax-code@auth', { lang: 'en' })).state, 'signed_out');
  const cleared = await readFile(path.join(home, 'config.yaml'), 'utf8').catch(() => '');
  assert.ok(!cleared.includes('minimax_api'));

  // A confirmed switch that cannot update the active configuration is reported as
  // a failure instead of a success, and the previous active region is preserved.
  await writeFile(path.join(home, '.mutate-config'), `${instance.configFile}\n`);
  await ctrl.login('minimax-code@auth', 'cn', { lang: 'en' });
  const afterConcurrentSave = JSON.parse(await readFile(instance.configFile, 'utf8'));
  assert.deepEqual(afterConcurrentSave.models, [{ provider: 'fixture', model_id: 'kept-model' }]);
  assert.equal(afterConcurrentSave.minimax.region, 'cn');
  await rm(path.join(home, '.mutate-config'), { force: true });

  if (process.platform === 'linux') {
    // A directory at config.yaml makes the post-switch cleanup fail deterministically.
    await rm(path.join(home, 'config.yaml'), { force: true, recursive: true });
    await mkdir(path.join(home, 'config.yaml'));
    const failedSwitch = await spawnLoginProcess(shared, instance, JSON.parse(await readFile(instance.configFile, 'utf8')), 'global', process.env);
    assert.equal(await new Promise(resolve => failedSwitch.once('close', resolve)), 4);
    assert.match((await ctrl.loginStatus('minimax-code@auth', { lang: 'en' })).label, /CN/);
    await rm(path.join(home, 'config.yaml'), { force: true, recursive: true });
  }

  await ctrl.logout('minimax-code@auth', { lang: 'en' });
  assert.equal((await ctrl.loginStatus('minimax-code@auth', { lang: 'en' })).state, 'signed_out');
  await writeFile(path.join(home, '.fail-login'), '');
  await assert.rejects(
    () => ctrl.login('minimax-code@auth', 'cn', { lang: 'en' }),
    error => error.code === 'LOGIN_UNCONFIRMED',
  );
});
