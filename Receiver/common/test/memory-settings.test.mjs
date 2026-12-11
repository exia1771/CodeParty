import assert from 'node:assert/strict';
import { mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { test } from 'node:test';
import {
  defaultMemorySettings, enabledMemoryScopes, memorySettingsPath, readMemorySettings, writeMemorySettings,
} from '../memory-settings.mjs';

const UUID = n => `00000000-0000-4000-8000-${String(n).padStart(12, '0')}`;
const state = async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'memory-settings-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  return { stateDir: dir, hubInstanceId: UUID(1) };
};

test('defaults keep the previous enabled behavior and are never written just by reading', async t => {
  const id = await state(t);
  const settings = await readMemorySettings(id);
  assert.deepEqual(settings, defaultMemorySettings());
  assert.deepEqual(enabledMemoryScopes(settings), ['conversation', 'friend', 'global']);
  await assert.rejects(readFile(memorySettingsPath(id.stateDir, id.hubInstanceId)), { code: 'ENOENT' });
});

test('writes only switches, survives a fresh read, and can turn everything off', async t => {
  const id = await state(t);
  const saved = await writeMemorySettings(id, 0, {
    enabled: false,
    scopes: { conversation: true, friend: false, global: true },
  });
  assert.equal(saved.revision, 1);
  const reread = await readMemorySettings(id);
  assert.equal(reread.revision, 1);
  assert.equal(reread.enabled, false);
  assert.deepEqual(enabledMemoryScopes(reread), []);
  const raw = JSON.parse(await readFile(memorySettingsPath(id.stateDir, id.hubInstanceId), 'utf8'));
  assert.deepEqual(Object.keys(raw).sort(), ['enabled', 'revision', 'scopes', 'updated_at', 'version']);
  assert.equal(JSON.stringify(raw).includes('synthetic note body'), false);
  assert.equal(JSON.stringify(raw).includes('key'), false);
});

test('reopening the master restores the saved scope choices without touching notes', async t => {
  const id = await state(t);
  await writeMemorySettings(id, 0, { enabled: false, scopes: { conversation: true, friend: false, global: false } });
  const off = await readMemorySettings(id);
  assert.deepEqual(enabledMemoryScopes(off), []);
  const on = await writeMemorySettings(id, off.revision, { enabled: true, scopes: off.scopes });
  assert.equal(on.revision, 2);
  assert.deepEqual(enabledMemoryScopes(await readMemorySettings(id)), ['conversation']);
});

test('compare-and-swap rejects stale writers and leaves the file untouched', async t => {
  const id = await state(t);
  await writeMemorySettings(id, 0, { enabled: true, scopes: { conversation: false, friend: true, global: false } });
  await assert.rejects(writeMemorySettings(id, 0, {
    enabled: true, scopes: { conversation: true, friend: true, global: true },
  }), { code: 'MEMORY_SETTINGS_CONFLICT' });
  const current = await readMemorySettings(id);
  assert.equal(current.revision, 1);
  assert.equal(current.scopes.friend, true);
  assert.equal(current.scopes.conversation, false);
});

test('each hub instance and receiver state directory has its own switch file', async t => {
  const first = await state(t);
  const otherHub = { stateDir: first.stateDir, hubInstanceId: UUID(2) };
  await writeMemorySettings(first, 0, { enabled: false, scopes: { conversation: false, friend: false, global: false } });
  assert.equal((await readMemorySettings(otherHub)).revision, 0);
  assert.equal((await readMemorySettings(otherHub)).enabled, true);
});

test('a corrupt switch file fails closed and is not overwritten by a read', async t => {
  const id = await state(t);
  await mkdir(path.dirname(memorySettingsPath(id.stateDir, id.hubInstanceId)), { recursive: true });
  await writeFile(memorySettingsPath(id.stateDir, id.hubInstanceId), '{"enabled":"yes"}\n');
  await assert.rejects(readMemorySettings(id), { code: 'MEMORY_SETTINGS_CORRUPT' });
  assert.equal(await readFile(memorySettingsPath(id.stateDir, id.hubInstanceId), 'utf8'), '{"enabled":"yes"}\n');
});

test('an absent or non-UUID state identity cannot select a default file', async () => {
  await assert.rejects(readMemorySettings({ stateDir: '/tmp', hubInstanceId: 'not-a-uuid' }),
    { code: 'MEMORY_SETTINGS_UNAVAILABLE' });
  await assert.rejects(readMemorySettings({ stateDir: '', hubInstanceId: UUID(1) }),
    { code: 'MEMORY_SETTINGS_UNAVAILABLE' });
});
