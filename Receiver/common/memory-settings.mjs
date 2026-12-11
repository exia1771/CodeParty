// Receiver-owned Memory switches. This file stores only the master switch and the
// three scope choices; note bodies, keys, sources and owners never live here.
import { lstat, mkdir, open, readFile, rename, unlink, writeFile } from 'node:fs/promises';
import { randomUUID } from 'node:crypto';
import { setTimeout as delay } from 'node:timers/promises';
import path from 'node:path';

export const MEMORY_SETTINGS_SCOPES = Object.freeze(['conversation', 'friend', 'global']);
export const MEMORY_SETTINGS_VERSION = 1;
const MAX_FILE_BYTES = 16 * 1024;
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const ISO = /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,3})?Z$/;
const fault = code => Object.assign(new Error(code), { code });
const corrupt = () => fault('MEMORY_SETTINGS_CORRUPT');
const unavailable = () => fault('MEMORY_SETTINGS_UNAVAILABLE');
const conflict = () => fault('MEMORY_SETTINGS_CONFLICT');
const busy = () => fault('MEMORY_SETTINGS_BUSY');

function isObject(value) { return value !== null && typeof value === 'object' && !Array.isArray(value); }
function validRevision(value) { return Number.isSafeInteger(value) && value >= 0; }
function identity({ stateDir, hubInstanceId } = {}) {
  if (typeof stateDir !== 'string' || !path.isAbsolute(stateDir) || !hubInstanceId || !UUID.test(hubInstanceId)) throw unavailable();
  return { stateDir: path.resolve(stateDir), hubInstanceId: hubInstanceId.toLowerCase() };
}

export function memorySettingsPath(stateDir, hubInstanceId) {
  const value = identity({ stateDir, hubInstanceId });
  return path.join(value.stateDir, 'memory-settings', `${value.hubInstanceId}.json`);
}

/** Existing installations start fully enabled; a missing file is not an error. */
export function defaultMemorySettings() {
  return {
    revision: 0,
    enabled: true,
    scopes: Object.freeze({ conversation: true, friend: true, global: true }),
  };
}

function validateScopes(value) {
  if (!isObject(value)) throw corrupt();
  const keys = Object.keys(value);
  if (keys.length !== MEMORY_SETTINGS_SCOPES.length || keys.some(key => !MEMORY_SETTINGS_SCOPES.includes(key))) throw corrupt();
  for (const scope of MEMORY_SETTINGS_SCOPES) if (typeof value[scope] !== 'boolean') throw corrupt();
  return Object.freeze({ conversation: value.conversation, friend: value.friend, global: value.global });
}

function parseSettings(raw) {
  if (typeof raw !== 'string' || raw.length > MAX_FILE_BYTES) throw corrupt();
  let value;
  try { value = JSON.parse(raw); } catch { throw corrupt(); }
  if (!isObject(value)) throw corrupt();
  const keys = Object.keys(value);
  if (keys.some(key => !['version', 'revision', 'enabled', 'scopes', 'updated_at'].includes(key))) throw corrupt();
  if (value.version !== MEMORY_SETTINGS_VERSION || !validRevision(value.revision) || typeof value.enabled !== 'boolean') throw corrupt();
  if (value.updated_at != null && (typeof value.updated_at !== 'string' || !ISO.test(value.updated_at))) throw corrupt();
  return Object.freeze({
    revision: value.revision,
    enabled: value.enabled,
    scopes: validateScopes(value.scopes),
    ...(value.updated_at ? { updated_at: value.updated_at } : {}),
  });
}

async function readRaw(file) {
  try {
    const value = await readFile(file, 'utf8');
    if (value.length > MAX_FILE_BYTES) throw corrupt();
    return value;
  } catch (error) {
    if (error?.code === 'ENOENT') return null;
    if (error?.code === 'MEMORY_SETTINGS_CORRUPT') throw error;
    throw unavailable();
  }
}

async function withLock(file, action) {
  await mkdir(path.dirname(file), { recursive: true, mode: 0o700 });
  const lock = `${file}.lock`;
  let handle = null;
  for (let attempt = 0; attempt < 100; attempt++) {
    try { handle = await open(lock, 'wx', 0o600); break; }
    catch (error) {
      if (error?.code !== 'EEXIST') throw unavailable();
      try {
        const info = await lstat(lock);
        if (Date.now() - info.mtimeMs > 10_000) { await unlink(lock).catch(() => {}); continue; }
      } catch (statError) { if (statError?.code !== 'ENOENT') throw unavailable(); }
      await delay(10);
    }
  }
  if (!handle) throw busy();
  try { return await action(); }
  finally {
    await handle.close().catch(() => {});
    await unlink(lock).catch(() => {});
  }
}

/** Read the one Receiver/Hub switch file. Throws instead of falling back to a fake state. */
export async function readMemorySettings(identityValue) {
  const file = memorySettingsPath(identityValue?.stateDir, identityValue?.hubInstanceId);
  const raw = await readRaw(file);
  return raw === null ? defaultMemorySettings() : parseSettings(raw);
}

/** Compare-and-swap the switches; notes and their ownership are never touched. */
export async function writeMemorySettings(identityValue, expectedRevision, next, { now = () => Date.now() } = {}) {
  const { stateDir, hubInstanceId } = identity({ stateDir: identityValue?.stateDir, hubInstanceId: identityValue?.hubInstanceId });
  if (!validRevision(expectedRevision) || !isObject(next) || typeof next.enabled !== 'boolean') throw conflict();
  const scopes = validateScopes(next.scopes);
  const file = memorySettingsPath(stateDir, hubInstanceId);
  return withLock(file, async () => {
    const raw = await readRaw(file);
    const current = raw === null ? defaultMemorySettings() : parseSettings(raw);
    if (current.revision !== expectedRevision) throw conflict();
    if (current.revision >= Number.MAX_SAFE_INTEGER) throw corrupt();
    const saved = Object.freeze({
      version: MEMORY_SETTINGS_VERSION,
      revision: current.revision + 1,
      enabled: next.enabled,
      scopes,
      updated_at: new Date(now()).toISOString(),
    });
    const temp = `${file}.${randomUUID()}.tmp`;
    await writeFile(temp, `${JSON.stringify(saved)}\n`, { mode: 0o600 });
    await rename(temp, file);
    return { revision: saved.revision, enabled: saved.enabled, scopes: saved.scopes, updated_at: saved.updated_at };
  });
}

/** The only scopes a model tool or the automatic index may touch. Master off wins. */
export function enabledMemoryScopes(settings) {
  if (!settings || settings.enabled !== true || !settings.scopes) return [];
  return MEMORY_SETTINGS_SCOPES.filter(scope => settings.scopes[scope] === true);
}

/** Wire form: switches and revision only. */
export function memorySettingsSnapshot(settings) {
  return {
    revision: settings.revision,
    enabled: settings.enabled,
    scopes: {
      conversation: settings.scopes.conversation,
      friend: settings.scopes.friend,
      global: settings.scopes.global,
    },
  };
}
