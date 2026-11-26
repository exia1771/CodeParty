import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, readFile, stat, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { followOf, followVersion, normalizeFollow, normalizeNativeModels, normalizeSources, saveFollow } from '../native-harness.mjs';

test('native_follow is null or an absolute home with an optional simple profile', () => {
  assert.equal(normalizeFollow(null), null);
  assert.equal(normalizeFollow(undefined), null);
  assert.deepEqual(normalizeFollow({ home: '/home/u/.dsh', profile: 'web' }), { home: '/home/u/.dsh', profile: 'web' });
  assert.deepEqual(normalizeFollow({ home: 'C:\\Users\\u\\.codex' }), { home: 'C:\\Users\\u\\.codex', profile: null });
  for (const bad of [{ home: 'relative' }, { home: '/x', profile: '../web' }, { home: '/x', extra: 1 }, [], 'x', { home: '/x\n' }]) {
    assert.throws(() => normalizeFollow(bad), { code: 'NATIVE_FOLLOW_INVALID' });
  }
  assert.equal(followOf({ native_follow: { home: 'relative' } }), undefined, 'an invalid stored value is reported, not guessed');
});

test('saving follows compare-and-swap, keeps the rest of the configuration and can stop following', async () => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'hh-native-follow-'));
  const file = path.join(dir, 'config.json');
  await writeFile(file, JSON.stringify({ hub: { base_url: 'http://127.0.0.1:5617' }, models: [{ model_id: 'kept', reasoning_efforts: [] }] }));
  const empty = followVersion(JSON.parse(await readFile(file, 'utf8')));
  await saveFollow(file, { home: '/home/u/.dsh', profile: 'web' }, empty);
  const saved = JSON.parse(await readFile(file, 'utf8'));
  assert.deepEqual(saved.native_follow, { home: '/home/u/.dsh', profile: 'web' });
  assert.equal(saved.models[0].model_id, 'kept');
  // Windows exposes synthesized mode bits; the POSIX owner-only check applies on Unix.
  if (process.platform !== 'win32') assert.equal((await stat(file)).mode & 0o777, 0o600);
  await assert.rejects(saveFollow(file, null, empty), { code: 'NATIVE_FOLLOW_CONFLICT', status: 409 });
  await assert.rejects(saveFollow(file, null, 'not-a-version'), { code: 'NATIVE_FOLLOW_VERSION' });
  await saveFollow(file, null, followVersion(saved));
  assert.equal(Object.hasOwn(JSON.parse(await readFile(file, 'utf8')), 'native_follow'), false);
});

test('adapter results are normalized before they reach the page', () => {
  const { models } = normalizeNativeModels({ models: [
    { model_id: '["opencode-go","m1"]', display_name: 'M1', provider: 'opencode-go', reasoning_efforts: ['', 'high', 'high'], current: true },
    { model_id: 'plain', reasoning_efforts: [] },
  ] });
  assert.deepEqual(models[0], { model_id: '["opencode-go","m1"]', display_name: 'M1', provider: 'opencode-go', reasoning_efforts: ['', 'high'], current: true });
  assert.deepEqual(models[1], { model_id: 'plain', display_name: 'plain', provider: null, reasoning_efforts: [] });
  assert.throws(() => normalizeNativeModels({ models: [{ model_id: 'a' }, { model_id: 'a' }] }), { code: 'NATIVE_RESULT_INVALID' });
  assert.throws(() => normalizeNativeModels({ models: [{ model_id: 'a', reasoning_efforts: ['x\u0000'] }] }), { code: 'NATIVE_RESULT_INVALID' });
  const [source] = normalizeSources({ sources: [{ home: '/home/u/.dsh', profile: 'web', providers: ['opencode-go', 42], credentials: 'weird' }] });
  assert.deepEqual(source, { home: '/home/u/.dsh', profile: 'web', label: '/home/u/.dsh', providers: ['opencode-go'], credentials: 'unknown' });
});
