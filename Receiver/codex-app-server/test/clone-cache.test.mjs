import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';
import { EventEmitter } from 'node:events';
import { link, mkdir, mkdtemp, readFile, readdir, rm, stat, symlink, utimes, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { test } from 'node:test';
import { CodexCloneCache } from '../src/clone-cache.mjs';
import { CODEX_HARNESS } from '../src/connector.mjs';

const day = 86400000;
const plugin = 'plugins/cache/openai-curated-remote/test/1.2.3/skills/example/assets/reference.pptx';
const app = 'cache/codex_apps_tools/' + 'a'.repeat(40) + '.json';
const exe = '.sandbox-bin/codex.exe';
const asset = Buffer.alloc(150000, 37);
const inode = async file => (await stat(file, { bigint: true })).ino;
const exists = async file => stat(file).then(() => true, e => { if (e.code !== 'ENOENT') throw e; return false; });
async function put(file, value) {
  await mkdir(path.dirname(file), { recursive: true });
  await writeFile(file, value);
}

async function fixture(t, mounted = false) {
  const root = await mkdtemp(path.join(tmpdir(), 'hh-clone-cache-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  const windows = mounted ? await mkdtemp(path.join(process.env.HARNESSHUB_TEST_WINDOWS_CLONE_DIR || tmpdir(), 'hh-win-cache-')) : null;
  if (windows) t.after(() => rm(windows, { recursive: true, force: true }));
  const cache = new CodexCloneCache(path.join(root, 'clone-supervisor'), windows);
  async function clone(binary = 'v1') {
    const id = randomUUID();
    const dir = path.join(cache.clones, id);
    const state = path.join(dir, 'state');
    const home = cache.home(id);
    const file = rel => path.join(home, rel);
    await mkdir(state, { recursive: true, mode: 0o700 });
    await mkdir(home, { recursive: true, mode: 0o700 });
    await writeFile(path.join(dir, 'config.json'), JSON.stringify({ codex: { home }, state_dir: state }));
    await put(file(exe), binary);
    await put(file(plugin), asset);
    await put(file(app), 'cache');
    await put(file('sessions/test.jsonl'), id);
    await put(file('auth.json'), id);
    return { id, home, state, file };
  }
  const sweep = (opts = {}) => cache.sweep({ busy: () => false, signal: new AbortController().signal, ...opts });
  return { root, cache, clone, sweep };
}

for (const mounted of [false, true]) {
  test('shares stopped clones by content and detaches before writes, mounted=' + mounted, async t => {
    const { clone, cache, sweep } = await fixture(t, mounted);
    const a = await clone(), b = await clone(), c = await clone('v2');
    const result = await sweep();
    assert.deepEqual(result, { sharedBytes: 2 + 2 * asset.length, cleanedBytes: 0, failed: 0 });
    assert.equal(await inode(a.file(exe)), await inode(b.file(exe)));
    assert.notEqual(await inode(a.file(exe)), await inode(c.file(exe)));
    assert.equal((await stat(c.file(exe))).nlink, 1);
    assert.equal(await inode(a.file(plugin)), await inode(c.file(plugin)));
    assert.deepEqual(await sweep(), { sharedBytes: 0, cleanedBytes: 0, failed: 0 });
    for (const item of [a, b, c]) {
      for (const rel of ['sessions/test.jsonl', 'auth.json']) {
        assert.equal(await readFile(item.file(rel), 'utf8'), item.id);
        assert.equal((await stat(item.file(rel))).nlink, 1);
      }
    }
    await cache.prepare(a.id, a.home);
    for (const name of [exe, plugin]) assert.equal((await stat(a.file(name))).nlink, 1);
    await writeFile(a.file(exe), 'v3');
    await writeFile(a.file(plugin), 'different');
    assert.equal(await readFile(b.file(exe), 'utf8'), 'v1');
    assert.deepEqual(await readFile(b.file(plugin)), asset);
    const remaining = await inode(b.file(exe));
    await cache.prepare(b.id, b.home);
    assert.equal(await inode(b.file(exe)), remaining);
    assert.equal((await stat(b.file(exe))).nlink, 1);
    await cache.prepare(c.id, c.home);
    await sweep({ busy: () => true });
    assert.deepEqual(await readdir(cache.pool), []);
  });
}

test('only idle owned homes lose known disposable files, never sessions, workspace or plugin installations', async t => {
  const { clone, sweep } = await fixture(t);
  const idle = await clone(), busy = await clone(), locked = await clone(), recent = await clone(), foreign = await clone();
  const kept = ['config.toml', 'logs_2.sqlite', 'workspace/out', 'generated_images/art.png', 'cache/unknown.json',
    'plugins/cache/local/test/1.0.0/index.mjs', 'cache/codex_apps_tools/other.json'];
  for (const rel of kept) await put(idle.file(rel), asset);
  await put(idle.file('models_cache.json'), 'models');
  await put(path.join(locked.state, 'connector.lock'), String(process.pid));
  await put(path.join(foreign.state, '..', 'config.json'), '{}');
  const now = Date.now() + 8 * day;
  await utimes(recent.state, new Date(now), new Date(now));
  const result = await sweep({ now, busy: id => id === busy.id });
  assert.equal(result.failed, 0);
  assert.equal(result.cleanedBytes, 11);
  assert.equal(await exists(idle.file(app)), false);
  assert.equal(await exists(idle.file('models_cache.json')), false);
  for (const rel of kept) {
    assert.deepEqual(await readFile(idle.file(rel)), asset);
    assert.equal((await stat(idle.file(rel))).nlink, 1);
  }
  for (const d of [locked, busy, recent, foreign])
    assert.equal(await readFile(d.file(app), 'utf8'), 'cache');
  for (const d of [locked, busy, foreign]) assert.equal((await stat(d.file(exe))).nlink, 1);
  assert.equal(await readFile(idle.file('sessions/test.jsonl'), 'utf8'), idle.id);
});

test('skips redirected cache directories, external links, and cancelled sweeps', async t => {
  const { root, clone, sweep } = await fixture(t);
  const a = await clone(), b = await clone();
  const external = path.join(root, 'outside');
  await mkdir(external);
  await put(path.join(external, path.basename(app)), 'external');
  await rm(path.dirname(a.file(app)), { recursive: true });
  await symlink(external, path.dirname(a.file(app)), process.platform === 'win32' ? 'junction' : 'dir');
  await link(b.file(app), path.join(external, 'hardlink'));
  const now = Date.now() + 8 * day;
  assert.equal((await sweep({ signal: AbortSignal.abort(), now })).cleanedBytes, 0);
  assert.equal((await sweep({ now })).cleanedBytes, 0);
  assert.equal(await readFile(path.join(external, path.basename(app)), 'utf8'), 'external');
  assert.equal(await readFile(b.file(app), 'utf8'), 'cache');
});

test('refuses to run a shared binary changed after deduplication', async t => {
  const { clone, cache, sweep } = await fixture(t);
  const a = await clone(), b = await clone();
  await sweep();
  await writeFile(a.file(exe), 'tampered');
  await assert.rejects(cache.prepare(b.id, b.home), { code: 'CLONE_CACHE_INVALID' });
});

test('leaves native installer links alone when the pool also contains managed files', async t => {
  const { root, clone, cache, sweep } = await fixture(t);
  const a = await clone();
  await clone();
  const original = path.join(root, 'installer');
  await link(a.file(exe), original);
  await sweep();
  assert.ok((await stat(a.file(plugin))).nlink > 1);
  await cache.prepare(a.id, a.home);
  assert.equal(await inode(original), await inode(a.file(exe)));
  assert.equal((await stat(a.file(plugin))).nlink, 1);
});

test('a launch during a sweep gets private files and is skipped by subsequent maintenance', async t => {
  const { clone, cache, sweep } = await fixture(t);
  const a = await clone(), b = await clone();
  await sweep();
  const inspecting = Promise.withResolvers();
  let starting = false;
  const task = sweep({ busy: id => {
    if (id === a.id) inspecting.resolve();
    return starting && id === a.id;
  } });
  await inspecting.promise;
  starting = true;
  await cache.prepare(a.id, a.home);
  await task;
  await sweep({ busy: id => id === a.id, now: Date.now() + 8 * day });
  assert.equal((await stat(a.file(exe))).nlink, 1);
  assert.notEqual(await inode(a.file(plugin)), await inode(b.file(plugin)));
  assert.equal(await readFile(a.file(app), 'utf8'), 'cache');
});

test('real Codex supervisor sweeps on startup and makes the clone private before spawning', async t => {
  const { root, clone, cache } = await fixture(t);
  const a = await clone(), b = await clone();
  const template = path.join(root, 'template.json');
  const codex = { home: path.join(root, 'source'), executable: process.execPath };
  await mkdir(codex.home);
  await writeFile(template, JSON.stringify({ codex }));
  const supervisor = await CODEX_HARNESS.createCloneSupervisor({ config: {
    codex, hub: { token: 'synthetic', baseUrl: 'http://hub' }, stateDir: root, configFile: template,
  }, instanceId: randomUUID() });
  const ready = Promise.withResolvers();
  const sweep = supervisor.cloneCache.sweep.bind(supervisor.cloneCache);
  supervisor.cloneCache.sweep = opts => {
    const task = sweep(opts);
    ready.resolve(task);
    return task;
  };
  supervisor.fetch = async url => ({ ok: true, json: async () => url.endsWith('/pending') ? [] :
    { connector_id: randomUUID(), access_token: 'synthetic' } });
  const child = new EventEmitter();
  child.kill = () => child.emit('exit', 0);
  let atSpawn;
  supervisor.spawn = () => {
    atSpawn = stat(a.file(exe));
    return child;
  };
  const running = supervisor.start();
  try {
    assert.equal((await ready.promise).failed, 0);
    assert.equal(await inode(a.file(exe)), await inode(b.file(exe)));
    await supervisor.launch({ agent_id: a.id });
    assert.equal((await atSpawn).nlink, 1);
    assert.equal((await stat(a.file(plugin))).nlink, 1);
    assert.equal(await readFile(a.file('sessions/test.jsonl'), 'utf8'), a.id);
    assert.equal(await readFile(a.file('auth.json'), 'utf8'), a.id);
    assert.equal(await exists(cache.pool), true);
  } finally {
    await supervisor.stop();
    await running;
  }
});
