import { test } from 'node:test';
import assert from 'node:assert/strict';
import { execFile } from 'node:child_process';
import { mkdtemp, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { promisify } from 'node:util';

const execFileAsync = promisify(execFile);
const CLI = fileURLToPath(new URL('../src/native-cli.mjs', import.meta.url));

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
