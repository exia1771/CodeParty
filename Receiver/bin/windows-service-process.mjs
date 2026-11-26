import { spawn, fork, execFile } from 'node:child_process';
import { createHash, randomBytes, timingSafeEqual } from 'node:crypto';
import { appendFileSync, renameSync, statSync } from 'node:fs';
import { mkdtemp, open, rmdir, unlink } from 'node:fs/promises';
import net from 'node:net';
import os from 'node:os';
import path from 'node:path';
import { StringDecoder } from 'node:string_decoder';
import { setTimeout as delay } from 'node:timers/promises';
import { promisify } from 'node:util';
import { collectSecretValues, secretRedactor } from '../common/secret-redaction.mjs';
import { failure, manager, privateDirectory, readJson, receiverEnvironment, writeJson, writePrivate } from './windows-service-config.mjs';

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

function trackJournal(instance, stream, env) {
  const decoder = new StringDecoder('utf8');
  const redact = secretRedactor(collectSecretValues({ envs: [env] }));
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
  const cookie = randomBytes(32).toString('base64url');
  let child = null;
  let killTimer = null;
  let state = { active: 'activating', sub: 'start-pre', exitStatus: '0' };
  const stop = () => {
    if (abort.signal.aborted) return;
    abort.abort();
    if (child?.connected) child.send({ shutdown: true }, () => {});
    if (child) killTimer = setTimeout(() => { void killOwnedChild(child); }, 15_000);
  };
  const server = net.createServer(socket => {
    let body = '';
    socket.setTimeout(1000, () => socket.destroy());
    socket.on('error', () => {});
    socket.on('data', chunk => {
      body += chunk.toString('utf8');
      if (body.length > 512) return socket.destroy();
      if (!body.endsWith('\n')) return;
      let request;
      try { request = JSON.parse(body); } catch { return socket.destroy(); }
      const supplied = Buffer.from(typeof request?.cookie === 'string' ? request.cookie : '');
      const expected = Buffer.from(cookie);
      if (supplied.length !== expected.length || !timingSafeEqual(supplied, expected)) return socket.destroy();
      if (request.command === 'stop') stop();
      else if (request.command !== 'status') return socket.destroy();
      socket.end(JSON.stringify(state));
    });
  });
  const listening = await new Promise((resolve, reject) => {
    server.once('error', error => error.code === 'EADDRINUSE' ? resolve(false) : reject(error));
    server.listen(pipeName(instance), () => resolve(true));
  });
  if (!listening) return;
  let exitStatus = 0;
  process.on('SIGINT', stop);
  process.on('SIGTERM', stop);
  try {
    await writeJson(instance.controlFile, { cookie });
    while (!abort.signal.aborted) {
      let env;
      try {
        const config = await readJson(instance.configFile);
        env = await receiverEnvironment(instance, config);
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
      trackJournal(instance, child.stderr, env);
      state = { active: 'active', sub: 'running', exitStatus: '0', pid: child.pid ?? null };
      exitStatus = await new Promise(resolve => {
        child.once('error', () => { log(instance, 'startup-failed', 'PROCESS_EXIT', 'error'); resolve(1); });
        child.once('close', code => resolve(code ?? 1));
      });
      child = null;
      clearTimeout(killTimer);
      if (abort.signal.aborted || [0, 2, 3, 4, 5].includes(exitStatus)) break;
      state = { active: 'activating', sub: 'auto-restart', exitStatus: String(exitStatus) };
      await delay(10_000, undefined, { signal: abort.signal }).catch(() => {});
    }
  } finally {
    try {
      if (child) await killOwnedChild(child);
      await writeJson(instance.exitFile, { exitStatus: abort.signal.aborted ? 0 : exitStatus, at: Date.now() });
    } finally {
      await unlink(instance.controlFile).catch(() => {});
      await new Promise(resolve => server.close(resolve));
      process.removeListener('SIGINT', stop);
      process.removeListener('SIGTERM', stop);
    }
  }
}

export async function start(instance) {
  if (await controlRequest(instance, 'status')) return;
  const at = Date.now();
  const child = spawn(process.execPath, [manager, '--root', instance.root, instance.target, 'run'],
    { detached: true, windowsHide: true, stdio: 'ignore' });
  let failed = false;
  child.on('error', () => { failed = true; });
  child.unref();
  for (let attempt = 0; attempt < 40 && !failed; attempt += 1) {
    if (await controlRequest(instance, 'status')) return;
    // An early authentication error is still an installed, manageable instance.
    if (((await readJson(instance.exitFile).catch(() => null))?.at ?? 0) >= at) return;
    await delay(100);
  }
  throw failure('PROCESS_EXIT', '无法启动接收端进程。');
}

export async function stop(instance) {
  if (!await controlRequest(instance, 'stop')) return;
  for (let attempt = 0; attempt < 140; attempt += 1) {
    if (!await controlRequest(instance, 'status')) return;
    await delay(150);
  }
  throw failure('PROCESS_EXIT', '接收端尚未退出，请稍后重试。');
}

export async function status(instance) {
  const [live, last, autostart] = await Promise.all([
    controlRequest(instance, 'status'), readJson(instance.exitFile).catch(() => null), autostartEnabled(instance),
  ]);
  const exitStatus = Number.isInteger(last?.exitStatus) ? String(last.exitStatus) : '0';
  return { ...(live ?? { active: exitStatus === '0' ? 'inactive' : 'failed', sub: 'dead', exitStatus }), autostart };
}

const powerShellQuote = value => "'" + value.replaceAll("'", "''") + "'";

export function startupTaskXml(instance, sid) {
  const script = '& ' + [process.execPath, manager, '--root', instance.root, instance.target, 'start']
    .map(powerShellQuote).join(' ');
  const encoded = Buffer.from(script, 'utf16le').toString('base64');
  return '<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">'
    + '<Triggers><LogonTrigger><Enabled>true</Enabled><UserId>' + sid + '</UserId></LogonTrigger></Triggers>'
    + '<Principals><Principal id="Owner"><UserId>' + sid + '</UserId><LogonType>InteractiveToken</LogonType>'
    + '<RunLevel>LeastPrivilege</RunLevel></Principal></Principals>'
    + '<Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>'
    + '<StopIfGoingOnBatteries>false</StopIfGoingOnBatteries><ExecutionTimeLimit>PT1M</ExecutionTimeLimit></Settings>'
    + '<Actions Context="Owner"><Exec><Command>powershell.exe</Command><Arguments>-NoLogo -NoProfile -NonInteractive '
    + '-WindowStyle Hidden -EncodedCommand ' + encoded + '</Arguments></Exec></Actions></Task>';
}

async function scheduler(args) {
  return run(sys('schtasks.exe'), args, { windowsHide: true, timeout: 5000 });
}

export async function autostartEnabled(instance) {
  try {
    const { stdout } = await scheduler(['/Query', '/TN', taskName(instance), '/XML']);
    const settings = /<Settings>([\s\S]*?)<\/Settings>/i.exec(stdout.replaceAll('\0', ''))?.[1];
    return settings !== undefined && !/<Enabled>false<\/Enabled>/i.test(settings);
  } catch { return false; }
}

export async function setAutostart(instance, enabled) {
  const name = taskName(instance);
  if (!enabled) {
    const exists = await scheduler(['/Query', '/TN', name]).then(() => true, () => false);
    if (exists) await scheduler(['/Delete', '/TN', name, '/F']);
    return;
  }
  const { stdout } = await run(sys('whoami.exe'), ['/USER', '/FO', 'CSV', '/NH'], { windowsHide: true, timeout: 5000 });
  const sid = stdout.match(/\bS-1-(?:\d+-)+\d+\b/i)?.[0];
  if (!sid) throw failure('PROCESS_EXIT', '无法确认当前 Windows 用户。');
  const directory = await mkdtemp(path.join(os.tmpdir(), 'harnesshub-receiver-task-'));
  const file = path.join(directory, 'startup.xml');
  try {
    await writePrivate(file, startupTaskXml(instance, sid));
    await scheduler(['/Create', '/TN', name, '/XML', file, '/F']);
  } finally {
    await unlink(file).catch(() => {});
    await rmdir(directory).catch(() => {});
  }
}
