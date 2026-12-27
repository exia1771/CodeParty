import { createHash, randomUUID } from 'node:crypto';
import { constants, createReadStream } from 'node:fs';
import { copyFile, link, lstat, mkdir, readFile, readdir, realpath, rename, unlink } from 'node:fs/promises';
import path from 'node:path';
import { isLockOwnerAlive } from '../../common/lock-owner.mjs';

const agentId = /^[0-9a-f]{8}-[0-9a-f]{4}-[1-5][0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/i;
const idleMs = 7 * 24 * 60 * 60 * 1000;
const missing = error => { if (error.code !== 'ENOENT') throw error; return null; };
const info = file => lstat(file, { bigint: true }).catch(missing);
const identity = stat => stat.dev + ':' + stat.ino;
const invalid = () => Object.assign(new Error('Invalid shared Codex cache'), { code: 'CLONE_CACHE_INVALID' });

async function directory(dir) {
  const stat = await info(dir);
  if (!stat) return false;
  if (!stat.isDirectory() || await realpath(dir) !== dir) throw invalid();
  return true;
}

async function digest(file, signal) {
  const hash = createHash('sha256');
  for await (const chunk of createReadStream(file, { highWaterMark: 1024 * 1024, signal })) hash.update(chunk);
  return hash.digest('hex');
}

// Only immutable distribution assets. Never walk a session, workspace, local
// marketplace, plugin data directory or a link to another location.
async function* assets(home, cancel = () => false) {
  const bin = path.join(home, '.sandbox-bin');
  if (await directory(bin)) {
    const file = path.join(bin, 'codex.exe');
    const stat = await info(file);
    if (stat?.isFile()) yield { file, stat, kind: 'bin' };
  }
  const cache = path.join(home, 'plugins', 'cache');
  if (!await directory(cache)) return;
  async function* walk(dir, depth) {
    for (const entry of await readdir(dir, { withFileTypes: true })) {
      if (cancel()) return;
      const file = path.join(dir, entry.name);
      if (entry.isDirectory()) {
        if (depth === 0 && !['openai-curated-remote', 'openai-bundled'].includes(entry.name)) continue;
        if (depth === 2 && !/^\d+\.\d+\.\d+[\w.-]*$/.test(entry.name)) continue;
        if (await directory(file)) yield* walk(file, depth + 1);
      } else if (depth >= 3 && entry.isFile() && /\.(pptx|docx|xlsx|png|mjs|json|yaml)$/i.test(entry.name)) {
        const stat = await info(file);
        if (stat?.isFile() && (stat.size >= 131072n || stat.nlink > 1n))
          yield { file, stat, kind: 'plugin' };
      }
    }
  }
  yield* walk(cache, 0);
}

// The original survives unsupported hard links, locked files and failed copies.
async function replace(file, create) {
  const temp = path.join(path.dirname(file), '.hh-cache-' + randomUUID());
  try {
    await create(temp);
    await rename(temp, file);
  } finally {
    await unlink(temp).catch(missing);
  }
}

async function cleanIdle(home, cutoff, totals) {
  async function remove(file) {
    const stat = await info(file);
    if (!stat?.isFile() || stat.nlink !== 1n || Number(stat.mtimeMs) > cutoff) return;
    await unlink(file);
    totals.cleanedBytes += Number(stat.size);
  }
  await remove(path.join(home, 'models_cache.json'));
  for (const name of ['codex_apps_server_info', 'codex_apps_tools']) {
    const dir = path.join(home, 'cache', name);
    if (!await directory(dir)) continue;
    for (const file of await readdir(dir)) {
      if (/^[0-9a-f]{40}\.json$/i.test(file)) await remove(path.join(dir, file));
    }
  }
}

export class CodexCloneCache {
  #pending = Promise.resolve();

  constructor(stateDir, windowsHome) {
    this.clones = path.resolve(stateDir, 'clones');
    this.mounted = Boolean(windowsHome);
    this.root = this.mounted ? path.join(windowsHome, 'harnesshub-clones') : this.clones;
    this.pool = path.join(this.root, '.shared-cache-v1');
  }

  home(id) {
    return this.mounted ? path.join(this.root, id) : path.join(this.clones, id, 'home');
  }

  // Serialize one home at a time, never an entire sweep. A launch can join
  // between homes and cannot race pool collection or file replacement.
  #exclusive(operation) {
    const task = this.#pending.then(operation);
    this.#pending = task.catch(() => {});
    return task;
  }

  prepare(id, home) {
    return this.#exclusive(() => this.#detach(id, home));
  }

  async *#anchors() {
    for (const name of await readdir(this.pool)) {
      const match = /^(bin|plugin)-([a-f0-9]{64})$/.exec(name);
      if (!match) continue;
      const file = path.join(this.pool, name);
      const stat = await info(file);
      if (stat?.isFile()) yield { file, stat, kind: match[1], hash: match[2] };
    }
  }

  async #detach(id, home) {
    if (!await directory(this.pool)) return;
    if (home !== this.home(id) || !await directory(home)) throw invalid();
    // The native installer may have created unrelated links. Only detach ours.
    const anchors = new Map();
    for await (const entry of this.#anchors()) anchors.set(identity(entry.stat), entry);
    if (!anchors.size) return;
    for await (const { file, stat, kind } of assets(home)) {
      if (stat.nlink === 1n) continue;
      const anchor = anchors.get(identity(stat));
      if (!anchor) continue;
      if (anchor.kind !== kind) throw invalid();
      if (stat.nlink === 2n) {
        // The last home can keep its own bytes without copying the executable.
        if (await digest(file) !== anchor.hash) throw invalid();
        await unlink(anchor.file);
        continue;
      }
      await replace(file, async temp => {
        await copyFile(file, temp, constants.COPYFILE_FICLONE | constants.COPYFILE_EXCL);
        if (await digest(temp) !== anchor.hash) throw invalid();
      });
    }
  }

  async sweep({ busy, signal, now = Date.now() }) {
    const totals = { sharedBytes: 0, cleanedBytes: 0, failed: 0 };
    if (!await directory(this.clones) || !await directory(this.root)) return totals;
    await mkdir(this.pool, { recursive: true, mode: 0o700 });
    if (!await directory(this.pool)) throw invalid();
    const checked = new Set();
    for (const id of await readdir(this.clones)) {
      if (signal.aborted) return totals;
      if (!agentId.test(id) || busy(id)) continue;
      await this.#exclusive(() => this.#maintain(id, totals, checked, now - idleMs, busy, signal))
        .catch(() => { if (!signal.aborted) totals.failed++; });
    }
    await this.#exclusive(() => this.#collect(signal));
    return totals;
  }

  async #collect(signal) {
    // Remove orphan anchors and avoid keeping singletons linked to the pool.
    for await (const { file, stat } of this.#anchors()) {
      if (signal.aborted) break;
      if (stat.nlink <= 2n) await unlink(file);
    }
  }

  async #maintain(id, totals, checked, cutoff, busy, signal) {
    const cancel = () => signal.aborted || busy(id);
    if (cancel()) return;
    const dir = path.join(this.clones, id);
    const state = path.join(dir, 'state');
    const home = this.home(id);
    if (!await directory(dir) || !await directory(state) || !await directory(home)) return;
    const config = path.join(dir, 'config.json');
    const configStat = await info(config);
    if (!configStat?.isFile() || configStat.nlink !== 1n) return;
    const saved = JSON.parse(await readFile(config, 'utf8'));
    if (saved.codex?.home !== home || saved.state_dir !== state) return;
    const lock = path.join(state, 'connector.lock');
    const holder = await info(lock);
    if (holder) {
      if (!holder.isFile() || holder.nlink !== 1n) return;
      const pid = Number(await readFile(lock, 'utf8'));
      if (!Number.isSafeInteger(pid) || pid <= 0 || await isLockOwnerAlive(pid, Number(holder.mtimeMs))) return;
    }
    if (cancel()) return;
    // config is replaced at launch, state is touched on lock release.
    if ([configStat, await info(state), await info(home)].every(s => Number(s.mtimeMs) <= cutoff))
      await cleanIdle(home, cutoff, totals);

    for await (const { file, stat, kind } of assets(home, cancel)) {
      if (cancel()) return;
      if (stat.nlink !== 1n) continue;
      const hash = await digest(file, signal);
      if (cancel()) return;
      const anchor = path.join(this.pool, kind + '-' + hash);
      const shared = await info(anchor);
      if (!shared) {
        await link(file, anchor);
        checked.add(anchor);
        continue;
      }
      if (!shared.isFile() || shared.mode !== stat.mode || shared.size !== stat.size ||
          shared.uid !== stat.uid || shared.gid !== stat.gid) continue;
      if (!checked.has(anchor)) {
        if (await digest(anchor, signal) !== hash) throw invalid();
        checked.add(anchor);
      }
      await replace(file, async temp => {
        await link(anchor, temp);
        const current = await info(file);
        if (!current || identity(current) !== identity(stat) || current.mtimeNs !== stat.mtimeNs) throw invalid();
      });
      totals.sharedBytes += Number(stat.size);
    }
  }
}
