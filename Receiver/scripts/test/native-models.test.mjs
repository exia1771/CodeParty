import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdir, mkdtemp, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { createRuntimeController } from '../runtime-control.mjs';
import { resolveSharedPaths, targetInstance } from '../runtime-config.mjs';

test('native model import without a key reports a model credential problem, not a generic config error', async () => {
  const root = await mkdtemp(path.join(tmpdir(), 'hh-native-models-'));
  const shared = resolveSharedPaths(process.env, { root });
  const instance = targetInstance(shared, 'dsh-acp@missing');
  await mkdir(instance.configDir, { recursive: true });
  await writeFile(instance.configFile, JSON.stringify({
    hub: { base_url: 'http://127.0.0.1:1' },
    dsh: { executable: process.execPath, home: path.join(instance.dataDir, 'dsh-home'), api_key_env: 'DEEPSEEK_API_KEY' },
    state_dir: path.join(instance.dataDir, 'connector-state'),
  }));
  const ctrl = createRuntimeController({ shared, env: { PATH: process.env.PATH } });
  await assert.rejects(
    () => ctrl.nativeModels('dsh-acp@missing', { lang: 'en' }),
    error => /DEEPSEEK_API_KEY/.test(error.message)
      && /Environment Variables|Keys|native_follow/i.test(error.message)
      && !/configuration is unreadable or incomplete/i.test(error.message),
  );
});
