import { lstat, opendir } from 'node:fs/promises';
import { createConnection } from 'node:net';
import path from 'node:path';
import { hasCompetingStop, readLifecycleHookConfig } from './lifecycle-hooks.mjs';

const MAX_INPUT_BYTES = 1024 * 1024;
const MAX_WORKSPACES = 16;
const MAX_PLUGINS = 64;

async function readInput() {
  const chunks = [];
  let size = 0;
  for await (const chunk of process.stdin) {
    size += chunk.length;
    if (size > MAX_INPUT_BYTES) return null;
    chunks.push(chunk);
  }
  return JSON.parse(Buffer.concat(chunks).toString('utf8'));
}

async function isDirectory(directory) {
  const info = await lstat(directory).catch(error => {
    if (error.code === 'ENOENT') return null;
    throw error;
  });
  if (!info) return false;
  if (!info.isDirectory()) throw new Error('Unknown hook configuration directory.');
  return true;
}

async function pluginHasStop(directory) {
  if (!await isDirectory(directory)) return false;
  let count = 0;
  for await (const entry of await opendir(directory)) {
    if (++count > MAX_PLUGINS || entry.isSymbolicLink()) return true;
    if (entry.isDirectory() && hasCompetingStop(await readLifecycleHookConfig(path.join(directory, entry.name, 'hooks.json')))) {
      return true;
    }
  }
  return false;
}

async function competingStop(configDir, workspaces) {
  try {
    if (!path.isAbsolute(configDir ?? '') || !Array.isArray(workspaces) || workspaces.length > MAX_WORKSPACES
        || workspaces.some(value => typeof value !== 'string' || !path.isAbsolute(value))) return true;
    if (hasCompetingStop(await readLifecycleHookConfig(path.join(configDir, 'hooks.json')), true)) return true;
    if (await pluginHasStop(path.join(configDir, 'plugins'))
        || await pluginHasStop(path.join(configDir, '..', 'antigravity-cli', 'plugins'))) return true;
    for (const workspace of new Set(workspaces)) {
      const customization = path.join(workspace, '.agents');
      if (!await isDirectory(customization)) continue;
      if (hasCompetingStop(await readLifecycleHookConfig(path.join(customization, 'hooks.json')))
          || await pluginHasStop(path.join(customization, 'plugins'))) return true;
    }
    return false;
  } catch {
    return true;
  }
}

function send(endpoint, event) {
  return new Promise(resolve => {
    const socket = createConnection(endpoint);
    socket.setTimeout(600, () => socket.destroy());
    socket.once('error', () => socket.destroy());
    socket.once('close', resolve);
    socket.once('connect', () => socket.write(JSON.stringify(event) + '\n'));
    socket.resume();
  });
}

try {
  const type = process.argv[2];
  const { HARNESSHUB_AGY_LIFECYCLE_ENDPOINT: endpoint, HARNESSHUB_AGY_LIFECYCLE_TOKEN: token,
    HARNESSHUB_AGY_LIFECYCLE_INSTANCE: instance, HARNESSHUB_AGY_LIFECYCLE_CONFIG_DIR: configDir } = process.env;
  if (endpoint && token && instance && process.argv[3] === instance && (type === 'start' || type === 'stop')) {
    const input = await readInput();
    if (input && typeof input.conversationId === 'string') {
      const events = type === 'start'
        ? { invocationNum: input.invocationNum, initialNumSteps: input.initialNumSteps,
          ...(input.invocationNum === 0 ? { competingStop: await competingStop(configDir, input.workspacePaths) } : {}) }
        : { executionNum: input.executionNum, fullyIdle: input.fullyIdle, terminationReason: input.terminationReason,
          continuationActive: input.continuation_active ?? input.continuationActive,
          competingStop: await competingStop(configDir, input.workspacePaths) };
      await send(endpoint, { type, token, conversationId: input.conversationId, ...events });
    }
  }
} catch {
  // Observing the execution is optional. Always allow the original hook flow.
}
process.stdout.write('{}\n');
