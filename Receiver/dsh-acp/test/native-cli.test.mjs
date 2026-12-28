import { test } from 'node:test';
import assert from 'node:assert/strict';
import { execFile } from 'node:child_process';
import { mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { promisify } from 'node:util';
import { listNativeModels } from '../src/native-models.mjs';

const execFileAsync = promisify(execFile);
const CLI = fileURLToPath(new URL('../src/native-cli.mjs', import.meta.url));

test('model discovery links profile dependencies and reports a slow Harness as a timeout', async t => {
  const home = await mkdtemp(path.join(tmpdir(), 'hh-dsh-slow-'));
  t.after(() => rm(home, { recursive: true, force: true }));
  const modules = path.join(home, 'profiles', 'acp', 'node_modules');
  await mkdir(modules, { recursive: true });
  const marker = path.join(modules, 'marker');
  await writeFile(marker, 'original');
  const executable = path.join(home, 'slow.mjs');
  await writeFile(executable, `
    import { readFileSync } from 'node:fs';
    import { join } from 'node:path';
    if (readFileSync(join(process.env.DSH_HOME, 'profiles', 'acp', 'node_modules', 'marker'), 'utf8') !== 'original') process.exit(2);
    process.stdin.resume();
  `);
  await assert.rejects(listNativeModels({
    home, executable, profile: 'acp', guard: 'off', guardTags: [], apiKeyEnv: 'DSH_TEST_KEY', apiKey: 'synthetic',
  }, { timeoutMs: 1000 }), { code: 'NATIVE_MODELS_TIMEOUT' });
  assert.equal(await readFile(marker, 'utf8'), 'original');
});

test('native models CLI names the missing model key instead of a generic CONFIG_INVALID message', async () => {
  const dir = await mkdtemp(path.join(tmpdir(), 'hh-dsh-native-cli-'));
  const file = path.join(dir, 'config.json');
  await writeFile(file, JSON.stringify({
    hub: { base_url: 'http://127.0.0.1:1' },
    dsh: { executable: process.execPath, home: dir },
    state_dir: dir,
  }));
  const env = { ...process.env };
  delete env.DEEPSEEK_API_KEY;
  const result = await execFileAsync(process.execPath, [CLI, '--lang', 'en', 'models', file], { env, reject: false }).catch(error => error);
  assert.equal(result.code, 1);
  assert.match(result.stderr, /DEEPSEEK_API_KEY/);
  assert.match(result.stderr, /Environment Variables|Keys|native_follow/i);
  assert.doesNotMatch(result.stderr, /configuration is unreadable or incomplete/i);
  assert.doesNotMatch(result.stderr, /sk-[A-Za-z0-9]/);
});
