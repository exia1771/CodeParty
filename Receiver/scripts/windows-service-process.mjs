import { fork, execFile } from 'node:child_process';
import { createHash } from 'node:crypto';
import { appendFileSync, renameSync, statSync } from 'node:fs';
import { open } from 'node:fs/promises';
import net from 'node:net';
import path from 'node:path';
import { StringDecoder } from 'node:string_decoder';
import { setTimeout as delay } from 'node:timers/promises';
import { promisify } from 'node:util';
import { msg } from '../common/locale.mjs';
import { globalCustomEnvConfigFile, readEffectiveCustomEnv } from '../common/custom-env.mjs';
import { collectSecretValues, secretRedactor } from '../common/secret-redaction.mjs';
import { failure, manager, privateDirectory, readJson, receiverEnvironment, writeJson } from './windows-service-config.mjs';

const run = promisify(execFile);
const logLimit = 1024 * 1024;
const workerPath = path.join(path.dirname(manager), 'windows-service-worker.mjs');
const sys = name => path.join(process.env.SystemRoot ?? 'C:\\Windows', 'System32', name);
const digest = value => createHash('sha256').update(value.toLowerCase()).digest('hex').slice(0, 28);
const pipeName = instance => '\\\\.\\pipe\\HarnessHub.Receiver.' + digest(instance.directory);
const taskName = instance => 'HarnessHub Receiver ' + digest(instance.directory);

function journal(instance, entry) {
  try {
    if (statSync(instance.logFile, { throwIfNoEntry: false })?.size >= logLimit) {
      renameSync(instance.logFile, instance.logFile + '.previous');
    }
    appendFileSync(instance.logFile, JSON.stringify(entry) + '\n', { mode: 0o600 });
  } catch { /* Logging must not stop the receiver. */ }
}

function log(instance, event, code, level = 'info') {
  journal(instance, { ts: new Date().toISOString(), level, event, ...(code ? { code } : {}) });
}

function trackJournal(instance, stream, env, extraSecrets = []) {
  const decoder = new StringDecoder('utf8');
  const redact = secretRedactor(collectSecretValues({ values: extraSecrets, envs: [env] }));
  let tail = '';
  let skipped = false;
  stream.on('data', chunk => {
    const lines = (tail + decoder.write(chunk)).split('\n');
    tail = lines.pop();
    if (skipped && lines.length) { lines.shift(); skipped = false; }
    if (tail.length > 8192) { tail = ''; skipped = true; }
    for (const line of lines) {
      if (line.length > 8192) continue;
      let entry;
      try { entry = JSON.parse(line); } catch { continue; }
      if (typeof entry?.event !== 'string' || !/^[a-z][a-z0-9-]{0,78}$/.test(entry.event)
        || redact(entry.event) !== entry.event) continue;
      const fields = { ts: new Date().toISOString(), level: ['info', 'warn', 'error', 'debug'].includes(entry.level) ? entry.level : 'info',
        event: entry.event };
      for (const name of ['code', 'kind', 'outcome', 'method']) {
        const value = entry[name];
        if (typeof value === 'string' && /^[a-z0-9_./:-]{1,80}$/i.test(value) && redact(value) === value) fields[name] = value;
      }
      if (['native-prompt-ended', 'turn-done'].includes(entry.event)
        && ['completed', 'interrupted', 'failed'].includes(entry.status) && redact(entry.status) === entry.status) {
        fields.status = entry.status;
      }
      journal(instance, fields);
    }
  });
}

export async function recentLogs(instance, lines = 200) {
  const file = await open(instance.logFile, 'r').catch(error => {
    if (error.code === 'ENOENT') return null;
    throw error;
  });
  if (!file) return '';
  try {
    const { size } = await file.stat();
    const bytes = Buffer.alloc(Math.min(size, logLimit));
    const offset = size - bytes.length;
    const { bytesRead } = await file.read(bytes, 0, bytes.length, offset);
    const entries = bytes.subarray(0, bytesRead).toString('utf8').trimEnd().split('\n');
    if (offset > 0) entries.shift();
    return entries.slice(-lines).join('\n');
  } finally { await file.close(); }
}

async function controlRequest(instance, command) {
  const record = await readJson(instance.controlFile).catch(() => null);
  if (!/^[a-z0-9_-]{43}$/i.test(record?.cookie ?? '')) return null;
  return new Promise(resolve => {
    const socket = net.createConnection(pipeName(instance));
    let body = '';
    socket.setTimeout(800, () => socket.destroy());
    socket.once('connect', () => socket.write(JSON.stringify({ cookie: record.cookie, command }) + '\n'));
    socket.on('error', () => {});
    socket.on('data', chunk => {
      body += chunk.toString('utf8');
      if (body.length > 4096) socket.destroy();
    });
    socket.once('close', () => {
      try { resolve(JSON.parse(body)); } catch { resolve(null); }
    });
  });
}

async function killOwnedChild(child) {
  if (!child?.pid || child.exitCode !== null || child.signalCode !== null) return;
  // This PID still belongs to the ChildProcess that this supervisor started.
  await run(sys('taskkill.exe'), ['/PID', String(child.pid), '/T', '/F'], { windowsHide: true, timeout: 5000 })
    .catch(() => { try { child.kill(); } catch { /* It has exited or cannot be stopped. */ } });
}

export async function supervise(instance) {
  await privateDirectory(instance.dataDir);
  const abort = new AbortController();
  let child = null;
  let killTimer = null;
  const stop = () => {
    if (abort.signal.aborted) return;
    abort.abort();
    if (child?.connected) child.send({ shutdown: true }, () => {});
    if (child) killTimer = setTimeout(() => { void killOwnedChild(child); }, 15_000);
  };
  process.stdin.once('end', stop);
  process.stdin.resume();
  let exitStatus = 0;
  process.on('SIGINT', stop);
  process.on('SIGTERM', stop);
  try {
    process.stdout.write('ready\n');
    while (!abort.signal.aborted) {
      let env;
      let customSecretValues = [];
      try {
        const config = await readJson(instance.configFile);
        env = await receiverEnvironment(instance, config);
        customSecretValues = (await readEffectiveCustomEnv({
          instanceConfigFile: instance.configFile,
          globalConfigFile: globalCustomEnvConfigFile(instance.root),
          declaredSecrets: [
            ...(instance.integration.secrets ?? []),
            ...(config?.hub?.token_env ? [config.hub.token_env] : []),
            ...(config?.hub?.credential_env ? [config.hub.credential_env] : []),
            ...(config?.dsh?.api_key_env ? [config.dsh.api_key_env] : []),
            ...(instance.integration.section === 'antigravity' ? ['GEMINI_API_KEY', 'GOOGLE_API_KEY'] : []),
          ],
          sensitiveNames: [...(instance.integration.secrets ?? []), 'GEMINI_API_KEY', 'GOOGLE_API_KEY'],
          env,
        })).secretValues;
      } catch (error) {
        const code = error.code === 'AUTH_MISSING' ? 'AUTH_MISSING' : 'CONFIG_INVALID';
        log(instance, 'startup-failed', code, 'error');
        exitStatus = code === 'AUTH_MISSING' ? 3 : 5;
        break;
      }
      if (abort.signal.aborted) break;
      child = fork(workerPath, [instance.integration.entry, instance.configFile], {
        env, execArgv: [], windowsHide: true, stdio: ['ignore', 'pipe', 'pipe', 'ipc'],
      });
      child.stdout.resume();
      trackJournal(instance, child.stderr, env, customSecretValues);
      exitStatus = await new Promise(resolve => {
        child.once('error', () => { log(instance, 'startup-failed', 'PROCESS_EXIT', 'error'); resolve(1); });
        child.once('close', code => resolve(code ?? 1));
      });
      child = null;
      clearTimeout(killTimer);
      if (abort.signal.aborted || [0, 2, 3, 4, 5].includes(exitStatus)) break;
      await delay(10_000, undefined, { signal: abort.signal }).catch(() => {});
    }
  } finally {
    try {
      if (child) await killOwnedChild(child);
      await writeJson(instance.exitFile, { exitStatus: abort.signal.aborted ? 0 : exitStatus, at: Date.now() });
    } finally {
      process.stdin.removeListener('end', stop);
      process.stdin.pause();
      process.removeListener('SIGINT', stop);
      process.removeListener('SIGTERM', stop);
    }
  }
}

export function serviceName(instance) {
  return instance.integration.service + (instance.target.includes('@') ? '-' + instance.target.split('@')[1] : '');
}

async function scm(instance, action) {
  const script = path.join(path.dirname(manager), 'windows-scm.ps1');
  const shell = sys('WindowsPowerShell/v1.0/powershell.exe');
  try {
    const { stdout } = await run(shell, ['-NoLogo', '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass',
      '-File', script, action, serviceName(instance), process.execPath, manager, instance.root, instance.target],
    { windowsHide: true, timeout: 60_000 });
    return stdout.trim();
  } catch (error) {
    const detail = error.stderr?.split(/\\r?\\n/).find(line => line.trim()) || error.code;
    throw failure('SERVICE_CONTROL_FAILED', serviceName(instance) + msg(' 系统服务操作失败，请在管理员 PowerShell 中管理实例。', ' system service operation failed; manage this instance from an elevated PowerShell prompt.') + (detail ? ' ' + detail : ''));
  }
}

async function retireLegacy(instance) {
  const name = taskName(instance);
  const task = await run(sys('schtasks.exe'), ['/Query', '/TN', name], { windowsHide: true })
    .then(() => true, () => false);
  if (task) await run(sys('schtasks.exe'), ['/Delete', '/TN', name, '/F'], { windowsHide: true });
  if (await controlRequest(instance, 'stop')) {
    for (let attempt = 0; attempt < 140; attempt++) {
      if (!await controlRequest(instance, 'status')) return;
      await delay(150);
    }
    throw failure('PROCESS_EXIT', msg('旧版接收端仍在运行，请等它停止后重新安装。', 'Legacy receiver is still running; wait for it to stop before reinstalling.'));
  }
}

function serviceSid(instance) {
  const hash = createHash('sha1').update(serviceName(instance).toUpperCase(), 'utf16le').digest();
  return '*S-1-5-80-' + [0, 4, 8, 12, 16].map(offset => hash.readUInt32LE(offset)).join('-');
}

async function serviceAccess(instance, grant) {
  const sid = serviceSid(instance);
  // Config and credentials are read-only. The service can write its log, exit
  // status, workspace and Harness home inside its own data directory.
  const access = [[instance.root, '(OI)(NP)RX'], [instance.directory, '(OI)(CI)RX'], [instance.dataDir, '(OI)(CI)M']];
  for (const [directory, rights] of access) {
    const args = grant ? ['/grant:r', sid + ':' + rights] : ['/remove:g', sid];
    try { await run(sys('icacls.exe'), [directory, ...args], { windowsHide: true }); }
    catch { throw failure('SERVICE_ACCESS_FAILED', msg('无法设置系统服务对目录的访问权限：', 'Unable to set system service directory permissions: ') + directory); }
  }
}

export async function registerService(instance) {
  const marker = await readJson(instance.unitFile);
  // Check machine-wide name ownership before granting its SID access to local files.
  const current = JSON.parse(await scm(instance, 'status'));
  await scm(instance, 'install');
  try {
    await serviceAccess(instance, true);
    if (marker && marker.version !== 2) await retireLegacy(instance);
    if (current.sub === 'not-installed' || marker?.version !== 2) await scm(instance, 'auto');
    await writeJson(instance.unitFile, { version: 2 });
  } catch (error) {
    if (current.sub === 'not-installed') {
      try { await serviceAccess(instance, false); }
      finally { await scm(instance, 'remove'); }
    }
    throw error;
  }
}

export const start = instance => scm(instance, 'start');
export const stop = instance => scm(instance, 'stop');
export const restart = instance => scm(instance, 'restart');
export const setAutostart = (instance, enabled) => scm(instance, enabled ? 'auto' : 'manual');
export async function removeService(instance) {
  const marker = await readJson(instance.unitFile);
  await scm(instance, 'stop');
  if (marker?.version === 2) await serviceAccess(instance, false);
  await scm(instance, 'remove');
  if (marker && marker.version !== 2) await retireLegacy(instance);
}
export async function status(instance) {
  const current = JSON.parse(await scm(instance, 'status'));
  const last = await readJson(instance.exitFile).catch(() => null);
  const exitStatus = current.active === 'inactive' && Number.isInteger(last?.exitStatus) ? String(last.exitStatus) : '0';
  return { ...current, active: exitStatus !== '0' ? 'failed' : current.active, exitStatus };
}
