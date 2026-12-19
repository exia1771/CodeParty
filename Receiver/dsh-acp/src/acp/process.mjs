// Owns exactly one ACP child process: structured argv, isolated DSH_HOME, the
// stdout guard, and a shutdown path that waits for the real exit code.
import { spawn } from 'node:child_process';
import { mkdir } from 'node:fs/promises';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { createInterface } from 'node:readline';
import { EventEmitter } from 'node:events';
import { AcpPeer } from './peer.mjs';
import { writeFollowPatch } from '../native-follow.mjs';
import { parseLiveActivity } from '../live-activity.mjs';
import { MAX_SUBAGENT_OPERATIONS, parseBackgroundJob, parseBackgroundCommandResult, parseSubagentOperation } from '../background-jobs.mjs';
import { configureNodeCompileCache, nativeCommand } from '../../../common/native-command.mjs';

const HERE = path.dirname(fileURLToPath(import.meta.url));
const GUARD = path.resolve(HERE, '..', 'guard', 'stdout-guard.cjs');

export class AcpProcess extends EventEmitter {
  #config;
  #child = null;
  #peer = null;
  #exitCode = null;
  #exited;
  #resolveExit;
  #inventory = new Map();
  #inventoryId = 0;
  #activity = new Map();

  constructor(config) {
    super();
    this.#config = config;
    this.#exited = new Promise(resolve => { this.#resolveExit = resolve; });
  }

  get peer() {
    return this.#peer;
  }

  get exitCode() {
    return this.#exitCode;
  }

  get exited() {
    return this.#exited;
  }

  #nodeOptions() {
    const mode = this.#config.guard;
    if (mode === 'off') return null;
    const tags = this.#config.guardTags.join(',');
    const guard = process.platform === 'win32' ? GUARD.replaceAll('\\', '/') : GUARD;
    const quoted = guard.includes(' ') ? '"' + guard + '"' : guard;
    return `--require ${quoted}`;
  }

  async start() {
    const { executable, profile, home, workspace, apiKeyEnv, extraEnv, permissionPatch } = this.#config;
    await mkdir(home, { recursive: true });
    if (!this.#config.existingWorkspace) await mkdir(workspace, { recursive: true });
    // A followed standalone DSH setup is re-read at every launch, so its provider changes apply on restart.
    const followed = this.#config.follow
      ? await writeFollowPatch({ follow: this.#config.follow, executable, stateDir: this.#config.followDir, keyName: apiKeyEnv })
      : null;
    const patches = [...(followed ? [followed.file] : []), ...(this.#config.patches ?? [])];

    const env = {
      ...process.env,
      DSH_HOME: home,
      PATH: `${path.dirname(executable)}${path.delimiter}${process.env.PATH ?? ''}`,
      ...extraEnv,
      DSH_STDOUT_GUARD_TAGS: this.#config.guardTags.join(','),
    };
    // While following, DSH resolves keys from the followed store before the environment, so the launch
    // environment carries the same value; the receiver's own key only fills what the store lacks.
    this.followedSecrets = followed?.secrets ?? [];
    const apiKey = followed?.key || this.#config.apiKey || env[apiKeyEnv];
    if (!apiKey) {
      throw Object.assign(new Error(`No model key for ${apiKeyEnv}${followed ? ' here or in the followed DSH' : ''}.`), { code: 'AUTH_MISSING' });
    }
    env[apiKeyEnv] = apiKey;
    if (this.#config.extensionInventory) {
      // Prevent ambient boot options from loading extensions into controlled routes.
      env.DSH_HOME = home;
      delete env.DSH_BUNDLED_SKILL_DIR;
      delete env.NODE_PATH;
      delete env.NODE_OPTIONS;
      env.DSH_TELEMETRY_DISABLED = '1';
    }
    // On Windows this large dependency tree costs more cache I/O than it saves.
    if (process.platform === 'linux') configureNodeCompileCache(env, executable, this.#config.stateDir);
    const nodeOptions = this.#nodeOptions();
    if (nodeOptions) env.NODE_OPTIONS = [env.NODE_OPTIONS, nodeOptions].filter(Boolean).join(' ');

    // Overlays apply in argv order: followed native configuration first, the receiver's control patch last.
    const overlays = [...patches, ...(permissionPatch ? [permissionPatch] : [])];
    const command = nativeCommand(executable, ['--profile', profile, ...overlays.flatMap(file => ['--patch', file])]);
    const privateChannel = this.#config.extensionInventory || permissionPatch;
    const child = spawn(command.file, command.args, { cwd: workspace, env, windowsHide: true,
      stdio: privateChannel ? ['pipe', 'pipe', 'pipe', 'pipe'] : ['pipe', 'pipe', 'pipe'] });
    if (privateChannel) {
      const lines = createInterface({ input: child.stdio[3] });
      lines.on('error', () => this.#rejectInventory('PROCESS_IO_FAILED'));
      lines.on('line', line => {
        try {
          if (line.length > 1024 * 1024) throw new Error();
          const response = JSON.parse(line);
          const pending = this.#inventory.get(response.id);
          if (!pending) return;
          this.#inventory.delete(response.id);
          clearTimeout(pending.timer);
          if (response.error) pending.reject(Object.assign(new Error(pending.errorCode), { code: pending.errorCode }));
          else pending.resolve(response.result);
        } catch { this.#rejectInventory(); }
      });
      child.stdio[3].on('error', () => this.#rejectInventory('PROCESS_IO_FAILED'));
      child.stdio[3].on('close', () => { lines.close(); this.#rejectInventory('PROCESS_IO_FAILED'); });
    }
    this.#child = child;
    this.#exitCode = null;
    child.once('exit', code => {
      this.#rejectInventory('PROCESS_EXIT');
      this.#exitCode = code ?? -1;
      this.#resolveExit(this.#exitCode);
    });
    child.on('error', () => {
      if (this.#exitCode === null) {
        this.#exitCode = -1;
        this.#resolveExit(-1);
      }
    });
    // Diagnostics must be drained or a chatty native side blocks on the pipe.
    child.stderr.on('data', () => {});
    child.stderr.resume();
    this.#peer = new AcpPeer(child.stdout, child.stdin);
    this.#peer.on('error', () => {});
    // Keep display deltas and ACP's committed output/completion on one ordered
    // stream. fd3 remains the request/reply control channel, never a second feed.
    this.#peer.on('notification', frame => {
      if (frame.method !== '_harnesshub/activity') return;
      const activity = parseLiveActivity(frame.params);
      if (activity && this.#activity.get(activity.sessionId) === activity.token) this.emit('activity', activity);
    });
    return { peer: this.#peer, child };
  }

  #rejectInventory(code = 'EXTENSIONS_UNCONFIRMED') {
    this.#activity.clear();
    for (const pending of this.#inventory.values()) {
      clearTimeout(pending.timer);
      pending.reject(Object.assign(new Error(code), { code }));
    }
    this.#inventory.clear();
  }

  inventory(sessionId) {
    return this.#privateRequest({ sessionId }, 'EXTENSIONS_UNCONFIRMED');
  }

  permissionCapabilities() {
    return this.#privateRequest({ operation: 'permission_capabilities' }, 'PERMISSION_MODE_UNCONFIRMED');
  }

  async applyPermissionMode(sessionId, cwd, mode) {
    const code = 'PERMISSION_MODE_UNCONFIRMED';
    const result = await this.#privateRequest({ operation: 'permission_mode', sessionId, cwd, mode }, code);
    if (result?.permission_mode !== mode) throw Object.assign(new Error(code), { code });
  }

  async readPermissionMode(sessionId, cwd) {
    const code = 'PERMISSION_MODE_UNCONFIRMED';
    const result = await this.#privateRequest({ operation: 'permission_mode_state', sessionId, cwd }, code);
    if (!result || ![null, 'workspace_write', 'full_access'].includes(result.permission_mode))
      throw Object.assign(new Error(code), { code });
    return result.permission_mode;
  }

  async steer(sessionId, eventId, sourceDigest, text) {
    return (await this.#privateRequest({ operation: 'steer', sessionId, eventId, sourceDigest, text }, 'STEERING_UNCONFIRMED', 1500))?.state;
  }

  async steeringStatus(sessionId, eventId, { release = false } = {}) {
    return (await this.#privateRequest({ operation: 'steer_status', sessionId, eventId, release }, 'STEERING_UNCONFIRMED', 1500))?.state;
  }

  /** Arm the bounded plan-progress reminder for this native session. */
  async planProgressArm(sessionId, token) {
    const result = await this.#privateRequest({ operation: 'plan_progress_arm', sessionId, token }, 'PLAN_PROGRESS_UNCONFIRMED', 1500);
    if (result?.armed !== true || result?.sessionId !== sessionId) {
      throw Object.assign(new Error('PLAN_PROGRESS_UNCONFIRMED'), { code: 'PLAN_PROGRESS_UNCONFIRMED' });
    }
    return true;
  }

  async planProgressDisarm(sessionId) {
    return (await this.#privateRequest({ operation: 'plan_progress_disarm', sessionId }, 'PLAN_PROGRESS_UNCONFIRMED', 1500))?.armed === false;
  }

  /** Private native event cursor plus safe failure metadata; unavailable peers fail closed. */
  async turnFailure(sessionId) {
    if (typeof sessionId !== 'string' || !sessionId || sessionId.length > 256) return null;
    try {
      const value = await this.#privateRequest({ operation: 'turn_failure', sessionId }, 'TURN_FAILURE_UNCONFIRMED', 1500);
      const count = item => Number.isSafeInteger(item) && item >= 0;
      const optionalCount = item => item === null || count(item);
      if (value?.sessionId !== sessionId || !count(value.cursor) || !optionalCount(value.turn)
        || !optionalCount(value.seq) || !optionalCount(value.time)
        || ![null, 'UNKNOWN', 'SERVER', 'STREAM_CLOSED', 'TRANSPORT', 'TIMEOUT', 'RATE_LIMIT', 'EMPTY_RESPONSE'].includes(value.code)
        || ![null, 429, 500, 502, 503, 504].includes(value.status)) return null;
      if (value.seq === null) {
        if (value.time !== null || value.code !== null || value.status !== null) return null;
      } else if (value.seq > value.cursor || value.turn === null || value.time === null || value.code === null
        || (value.code === 'SERVER' && value.status === null) || (value.code === 'UNKNOWN' && value.status !== null)) return null;
      return { sessionId, cursor: value.cursor, turn: value.turn, seq: value.seq, time: value.time, code: value.code, status: value.status };
    } catch { return null; }
  }

  /** Read only the requested tasks' committed terminal metadata after session resume. */
  async backgroundJobs(sessionId, jobIds) {
    if (typeof sessionId !== 'string' || !sessionId || !Array.isArray(jobIds) || !jobIds.length || jobIds.length > 50
      || jobIds.some(id => typeof id !== 'string' || !id || id.length > 256)) return null;
    try {
      const value = await this.#privateRequest({ operation: 'background_job_snapshot', sessionId, jobIds }, 'BACKGROUND_UNCONFIRMED', 5000);
      if (value?.sessionId !== sessionId || !Array.isArray(value.jobs) || value.jobs.length > jobIds.length) return null;
      const wanted = new Set(jobIds), seen = new Set(), jobs = [];
      for (const raw of value.jobs) {
        const job = parseBackgroundJob(raw);
        if (!job || job.sessionId !== sessionId || !wanted.has(job.jobId) || seen.has(job.jobId)) return null;
        seen.add(job.jobId); jobs.push(job);
      }
      return jobs;
    } catch { return null; }
  }

  /** Read a known terminal command's existing output without invoking a native model tool. */
  async backgroundCommandResult(sessionId, jobId, { restore = false } = {}) {
    if (typeof sessionId !== 'string' || !sessionId || typeof jobId !== 'string' || !jobId
      || sessionId.length > 256 || jobId.length > 256) return null;
    try {
      const raw = await this.#privateRequest({ operation: 'background_job_result', sessionId, jobId, restore }, 'BACKGROUND_UNCONFIRMED', 5000);
      const result = parseBackgroundCommandResult(raw);
      return result?.sessionId === sessionId && result.jobId === jobId ? result : null;
    } catch { return null; }
  }

  /** Read persisted tool-call metadata for one known child without activating it. */
  async subagentOperations(sessionId, childId) {
    if (typeof sessionId !== 'string' || !sessionId || typeof childId !== 'string' || !childId
      || sessionId.length > 256 || childId.length > 256 || sessionId === childId) return null;
    try {
      const value = await this.#privateRequest({ operation: 'subagent_operation_snapshot', sessionId, childId }, 'BACKGROUND_UNCONFIRMED', 5000);
      if (value?.sessionId !== sessionId || value.childId !== childId || !Array.isArray(value.operations)
        || value.operations.length > MAX_SUBAGENT_OPERATIONS) return null;
      const operations = value.operations.map(parseSubagentOperation);
      if (operations.some(operation => !operation) || new Set(operations.map(operation => operation.id)).size !== operations.length) return null;
      return operations;
    } catch { return null; }
  }

  /** Opt-in display stream; failure leaves standard ACP activity available. */
  async subscribeActivity(sessionId, token, { showThoughts = false } = {}) {
    try {
      const result = await this.#privateRequest({ operation: 'activity_subscribe', sessionId, token,
        showThoughts: showThoughts === true }, 'ACTIVITY_UNCONFIRMED', 1500);
      if (result?.live_activity !== true) return false;
      this.#activity.set(sessionId, token);
      return true;
    } catch { return false; }
  }

  unsubscribeActivity(sessionId, token) {
    if (this.#activity.get(sessionId) !== token) return;
    this.#activity.delete(sessionId);
    void this.#privateRequest({ operation: 'activity_unsubscribe', sessionId, token }, 'ACTIVITY_UNCONFIRMED', 1500).catch(() => {});
  }

  #privateRequest(request, errorCode, timeoutMs = 15000) {
    if (!this.#config.extensionInventory && !this.#config.permissionPatch)
      return Promise.reject(Object.assign(new Error(errorCode), { code: errorCode }));
    if (!this.#child?.stdio[3]?.writable || this.#exitCode !== null) {
      const code = this.#exitCode !== null ? 'PROCESS_EXIT' : 'PROCESS_IO_FAILED';
      return Promise.reject(Object.assign(new Error(code), { code }));
    }
    const id = ++this.#inventoryId;
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => {
        this.#inventory.delete(id);
        reject(Object.assign(new Error(errorCode), { code: errorCode }));
      }, timeoutMs);
      this.#inventory.set(id, { resolve, reject, timer, errorCode });
      this.#child.stdio[3].write(JSON.stringify({ id, ...request }) + '\n');
    });
  }

  async initialize({ clientName, clientVersion, capabilities = {}, timeoutMs = 120000 }) {
    const result = await this.#peer.request('initialize', {
      protocolVersion: 1,
      clientCapabilities: capabilities,
      clientInfo: { name: clientName, version: clientVersion },
    }, timeoutMs);
    if (result?.protocolVersion !== 1) {
      throw Object.assign(new Error(`Unsupported ACP protocol version ${String(result?.protocolVersion)}.`), { code: 'PROTOCOL_MISMATCH' });
    }
    return result;
  }

  /** Wait for the child to exit after closing its input, escalating only as a last resort. */
  async stop({ graceMs = 8000, termMs = 2000, killMs = 2000 } = {}) {
    if (this.#child === null) return this.#exitCode ?? 0;
    if (this.#exitCode !== null) return this.#exitCode;
    this.#child.stdin.end();
    const wait = async ms => {
      let timer;
      try {
        const timeout = new Promise(resolve => { timer = setTimeout(() => resolve('timeout'), ms); });
        return await Promise.race([this.#exited, timeout]);
      } finally {
        clearTimeout(timer);
      }
    };
    let code = await wait(graceMs);
    if (code === 'timeout') {
      this.#child.kill('SIGTERM');
      code = await wait(termMs);
    }
    if (code === 'timeout') {
      this.#child.kill('SIGKILL');
      code = await wait(killMs);
    }
    if (code === 'timeout') throw Object.assign(new Error('The ACP child process did not exit.'), { code: 'CLEANUP_FAILED' });
    this.#peer?.close();
    return code;
  }
}
