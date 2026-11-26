import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, mkdir, readFile, writeFile, readdir, rm } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { preparePermissionProfile } from '../src/acp/permission-profile.mjs';

const bundles = ['@deepseek-ai/dsh-base', '@deepseek-ai/dsh-acp-app', '@deepseek-ai/dsh-experimental-auto-review'];

test('controlled bootstrap and route profiles repeatedly select the official Auto bundle without modifying existing profiles', async t => {
  const home = await mkdtemp(path.join(os.tmpdir(), 'hh-dsh-permission-profile-'));
  t.after(() => rm(home, { recursive: true, force: true }));
  const original = path.join(home, 'profiles', 'acp');
  await mkdir(original, { recursive: true });
  const untouched = '{"fixed":"synthetic-user-profile"}';
  await writeFile(path.join(original, 'package.json'), untouched);
  await writeFile(path.join(original, 'cordis.patch.yml'), 'Fixed synthetic original patch');
  await writeFile(path.join(home, 'cordis.patch.yml'), 'Fixed synthetic home patch');
  for (const bootstrap of [true, false]) {
    const initial = await preparePermissionProfile(home, { bootstrap });
    assert.equal(initial.profile, bootstrap ? 'harnesshub-bootstrap' : 'harnesshub');
    for (let attempt = 0; attempt < 2; attempt++) {
      const current = await preparePermissionProfile(home, { bootstrap });
      assert.deepEqual(current, initial);
      const manifest = JSON.parse(await readFile(path.join(current.dir, 'package.json'), 'utf8'));
      assert.deepEqual(manifest.dsh.profile.bundles, bundles);
      assert.equal(new Set(manifest.dsh.profile.bundles).size, bundles.length);
      assert.deepEqual(manifest.dependencies, {}, 'bundles resolve from the running DSH installation, not installed into each route');
      assert.equal(await readFile(path.join(current.dir, 'cordis.yml'), 'utf8'), '[]\n');
      if (bootstrap) assert.equal(await readFile(path.join(current.dir, 'cordis.patch.yml'), 'utf8'), '[]\n',
        'Auto is composed through the official bundle, never inserted again in a Receiver patch');
    }
  }
  assert.equal(await readFile(path.join(original, 'package.json'), 'utf8'), untouched);
  assert.equal(await readFile(path.join(original, 'cordis.patch.yml'), 'utf8'), 'Fixed synthetic original patch');
  assert.equal(await readFile(path.join(home, 'cordis.patch.yml'), 'utf8'), 'Fixed synthetic home patch');
  assert.deepEqual((await readdir(path.join(home, 'profiles'))).sort(), ['acp', 'harnesshub', 'harnesshub-bootstrap']);
});
