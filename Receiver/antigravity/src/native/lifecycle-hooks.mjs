import { randomBytes, randomUUID } from 'node:crypto';
import { constants } from 'node:fs';
import { chmod, lstat, mkdtemp, open, rename, rm, unlink, writeFile } from 'node:fs/promises';
import { createServer } from 'node:net';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const GROUP = 'harnesshub-receiver-lifecycle';
const SCRIPT = fileURLToPath(new URL('./lifecycle-hook-client.mjs', import.meta.url));
const CONFIG_BYTES = 256 * 1024;
const EVENT_BYTES = 4096;
const ID = /^[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/i;
const count = value => Number.isSafeInteger(value) && value >= 0;
const object = value => value && typeof value === 'object' && !Array.isArray(value);

export async function readLifecycleHookConfig(file) {
  let handle;
  try {
    if (!(await lstat(file)).isFile()) throw new Error('Expected a regular hook configuration.');
    handle = await open(file, constants.O_RDONLY | (constants.O_NOFOLLOW ?? 0));
    const info = await handle.stat();
    if (!info.isFile() || info.size > CONFIG_BYTES) throw new Error('Invalid hook configuration size.');
    const bytes = Buffer.alloc(CONFIG_BYTES + 1);
    const { bytesRead } = await handle.read(bytes, 0, bytes.length, 0);
    if (bytesRead > CONFIG_BYTES) throw new Error('Invalid hook configuration size.');
    const value = JSON.parse(bytes.subarray(0, bytesRead).toString('utf8'));
    if (!object(value)) throw new Error('Expected an object for hook configuration.');
    return value;
  } catch (error) {
    if (error.code === 'ENOENT') return null;
    throw error;
  } finally {
    await handle?.close();
  }
}

export function hasCompetingStop(config, managed = false) {
  return Object.entries(config ?? {}).some(([key, group]) => {
    if (managed && key === GROUP && owned(group)) return false;
    return !object(group) || group.enabled !== false && Object.hasOwn(group, 'Stop')
      && (!Array.isArray(group.Stop) || group.Stop.length > 0);
  });
}

function owned(group) {
  if (!object(group) || Object.keys(group).length !== 2) return false;
  return [['PreInvocation', 'start'], ['Stop', 'stop']].every(([name, phase]) => {
    const hooks = group[name];
    return Array.isArray(hooks) && hooks.length === 1 && hooks[0]?.type === 'command'
      && hooks[0]?.timeout === 2 && typeof hooks[0]?.command === 'string'
      && /[\\/]lifecycle-hook-client\.mjs['"]? /.test(hooks[0].command)
      && new RegExp(` ${phase} [a-f0-9-]{36}$`).test(hooks[0].command);
  });
}

function hookCommand(phase) {
  if (process.platform !== 'win32') {
    const quote = value => "'" + value.replaceAll("'", "'\\''") + "'";
    return [quote(process.execPath), quote(SCRIPT), phase].join(' ');
  }
  // CMD may expand percent/delayed expansion variables even within double
  // quotes. A path with these characters cannot be registered safely.
  if ([process.execPath, SCRIPT].some(value => /["%!*?\u0000-\u001f]/.test(value))) {
    throw new Error('Unsupported path for Antigravity hooks.');
  }
  return `"${process.execPath}" "${SCRIPT}" ${phase}`;
}

async function writeConfig(file, value) {
  const pending = file + '.' + randomUUID() + '.tmp';
  try {
    const payload = JSON.stringify(value, null, 2) + '\n';
    if (Buffer.byteLength(payload) > CONFIG_BYTES) throw new Error('Hook configuration is too large.');
    await writeFile(pending, payload, { flag: 'wx', mode: 0o600 });
    await rename(pending, file);
  } finally {
    await unlink(pending).catch(() => {});
  }
}

function eventOf(value, token) {
  if (!object(value) || value.token !== token || typeof value.conversationId !== 'string'
      || !ID.test(value.conversationId)) return null;
  const conversationId = value.conversationId.toLowerCase();
  if (value.type === 'start' && count(value.invocationNum)) {
    return { type: 'start', conversationId, invocationNum: value.invocationNum,
      ...(count(value.initialNumSteps) ? { initialNumSteps: value.initialNumSteps } : {}),
      ...(typeof value.competingStop === 'boolean' ? { competingStop: value.competingStop } : {}) };
  }
  if (value.type !== 'stop' || typeof value.fullyIdle !== 'boolean'
      || typeof value.terminationReason !== 'string' || !/^[A-Za-z][A-Za-z0-9_]{0,79}$/.test(value.terminationReason)) return null;
  return { type: 'stop', conversationId, fullyIdle: value.fullyIdle,
    terminationReason: value.terminationReason, competingStop: value.competingStop !== false,
    ...(count(value.executionNum) ? { executionNum: value.executionNum } : {}),
    ...(typeof value.continuationActive === 'boolean' ? { continuationActive: value.continuationActive } : {}) };
}

/** Attach trusted hook observations to a dedicated ACP process through local IPC. */
export async function startLifecycleHooks({ configDir, onEvent }) {
  if (!path.isAbsolute(configDir) || typeof onEvent !== 'function' || !(await lstat(configDir)).isDirectory()) {
    throw new Error('A dedicated native config directory and lifecycle sink are required.');
  }
  const file = path.join(configDir, 'hooks.json');
  const previous = await readLifecycleHookConfig(file);
  if (Object.hasOwn(previous ?? {}, GROUP) && !owned(previous[GROUP])) {
    throw new Error('The managed Antigravity hook group is in use.');
  }
  const initiallyCompeting = hasCompetingStop(previous, true);
  const instance = randomUUID();
  const handler = phase => [{ type: 'command', command: hookCommand(phase) + ' ' + instance, timeout: 2 }];
  const group = { PreInvocation: handler('start'), Stop: handler('stop') };
  const ownedBytes = JSON.stringify(group);
  const token = randomBytes(32).toString('hex');
  const directory = process.platform === 'win32' ? null : await mkdtemp(path.join(os.tmpdir(), 'hh-agy-life-'));
  const endpoint = directory ? path.join(directory, 'events.sock') : '\\\\.\\pipe\\hh-agy-life-' + randomUUID();
  const connections = new Set();
  let sequence = 0;
  const server = createServer(socket => {
    connections.add(socket);
    socket.on('error', () => {});
    socket.setTimeout(800, () => socket.destroy());
    socket.on('close', () => connections.delete(socket));
    let bytes = Buffer.alloc(0);
    socket.on('data', chunk => {
      if (bytes.length + chunk.length > EVENT_BYTES) { socket.destroy(); return; }
      bytes = Buffer.concat([bytes, chunk]);
      const newline = bytes.indexOf(10);
      if (newline < 0) return;
      socket.pause();
      try {
        const event = eventOf(JSON.parse(bytes.subarray(0, newline).toString('utf8')), token);
        if (event) {
          if (initiallyCompeting && (event.type === 'stop' || event.invocationNum === 0)) event.competingStop = true;
          const received = { ...event, at: Date.now(), sequence: ++sequence };
          void Promise.resolve(onEvent(received)).catch(() => {});
        }
      } catch { /* Unreadable events do not reach the observer. */ }
      socket.end();
    });
  });
  server.maxConnections = 128;
  const stopServer = async () => {
    for (const socket of connections) socket.destroy();
    if (server.listening) await new Promise(resolve => server.close(resolve));
    if (directory) await rm(directory, { recursive: true, force: true }).catch(() => {});
  };
  try {
    await new Promise((resolve, reject) => {
      server.once('error', reject);
      server.listen(endpoint, () => {
        server.off('error', reject);
        server.on('error', () => {});
        resolve();
      });
    });
    if (directory) await chmod(endpoint, 0o600);
    await writeConfig(file, { ...previous, [GROUP]: group });
  } catch (error) {
    await stopServer();
    throw error;
  }

  let closing;
  return {
    env: { HARNESSHUB_AGY_LIFECYCLE_ENDPOINT: endpoint, HARNESSHUB_AGY_LIFECYCLE_TOKEN: token, HARNESSHUB_AGY_LIFECYCLE_INSTANCE: instance,
      HARNESSHUB_AGY_LIFECYCLE_CONFIG_DIR: configDir },
    close() {
      return closing ??= (async () => {
        await stopServer();
        const current = await readLifecycleHookConfig(file).catch(() => null);
        if (JSON.stringify(current?.[GROUP]) !== ownedBytes) return;
        delete current[GROUP];
        if (previous === null && Object.keys(current).length === 0) await unlink(file).catch(() => {});
        else await writeConfig(file, current).catch(() => {});
      })();
    },
  };
}
