/**
 * Cross-runtime parity harness running real C# (`ParityRunner` via .NET 10)
 * and real Node (`src/queries/projects` + `WorkerStorageRuntime` + Desktop RPC/HTTP)
 * against the exact same SQLite databases, clocks, principals, and capability headers.
 */
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import crypto from 'node:crypto';
import fs from 'node:fs';
import http from 'node:http';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

import {
  createAdminPrincipal,
  createExecutionPrincipal,
  createReceiverCredentialPrincipal,
  PRINCIPAL_KIND,
} from '../../src/commands/principal.mjs';
import { DESKTOP_PROTOCOL } from '../../src/contracts/constants.mjs';
import { BusinessError } from '../../src/contracts/errors.mjs';
import { createDesktopHttpAdapter, createDesktopSessionRegistry } from '../../src/desktop/http/index.mjs';
import { createDesktopRpcDispatcher } from '../../src/desktop/rpc/index.mjs';
import { createProjectQueryDesktopHandlers, createProjectQueryService } from '../../src/queries/projects/index.mjs';
import { WorkerStorageRuntime } from '../../src/storage/runtime/index.mjs';
import { resolveSecurityBackend } from '../../src/tenant/index.mjs';

const CURRENT_DIR = path.dirname(fileURLToPath(import.meta.url));
const CSHARP_RUNNER_DIR = path.join(CURRENT_DIR, 'csharp-runner');
const CSHARP_CSPROJ = path.join(CSHARP_RUNNER_DIR, 'ParityRunner.csproj');
const CSHARP_DLL = path.join(CSHARP_RUNNER_DIR, 'bin', 'Debug', 'net10.0', 'ParityRunner.dll');
const CSHARP_ASSETS = path.join(CSHARP_RUNNER_DIR, 'obj', 'project.assets.json');

const hostSecuritySupported = Boolean(resolveSecurityBackend()?.supported);

let ensuredBuilt = false;

export function createIsolatedStorageOptions(extra = {}) {
  const securityOverrides = hostSecuritySupported ? {} : { windowsBackendAvailable: false };
  return {
    acquireLock: hostSecuritySupported,
    ...securityOverrides,
    ...extra,
  };
}

export class CsharpParityHarnessError extends Error {
  constructor(message, details = {}) {
    super(message);
    this.name = 'CsharpParityHarnessError';
    this.category = details.category ?? 'runner_execution';
    this.code = details.code ?? 'CSHARP_RUNNER_EXEC_FAILED';
    this.stage = details.stage ?? 'unknown';
    this.scenarioId = details.scenarioId ?? null;
    this.callId = details.callId ?? null;
    this.exitCode = details.exitCode ?? null;
    this.signal = details.signal ?? null;
    this.details = details;
  }
}

function extractMsBuildDiagnosticCodes(stdout, stderr) {
  const combined = `${stdout ?? ''}\n${stderr ?? ''}`;
  const matches = combined.match(/\b(?:NU|NETSDK|MSB|CS)\d{3,5}\b/g) ?? [];
  return [...new Set(matches)].slice(0, 10);
}

function extractSafeRunnerFailureMetadata(stderrText) {
  const lines = String(stderrText ?? '')
    .split(/\r?\n/)
    .map((line) => line.trim())
    .filter(Boolean);
  for (let i = lines.length - 1; i >= 0; i -= 1) {
    const line = lines[i];
    if (!line.startsWith('{') || !line.endsWith('}')) continue;
    try {
      const parsed = JSON.parse(line);
      if (parsed && typeof parsed.stage === 'string' && typeof parsed.exception_type === 'string') {
        return {
          stage: parsed.stage,
          scenarioId: typeof parsed.scenario_id === 'string' ? parsed.scenario_id : null,
          callId: typeof parsed.call_id === 'string' ? parsed.call_id : null,
          exceptionType: parsed.exception_type,
          fieldPath: typeof parsed.field_path === 'string' ? parsed.field_path : null,
        };
      }
    } catch {
      // Ignore non-JSON stderr lines
    }
  }
  const exMatch = String(stderrText ?? '').match(/Unhandled exception\.\s+([A-Za-z0-9_.+`]+)/);
  return {
    stage: 'exec',
    scenarioId: null,
    callId: null,
    exceptionType: exMatch ? exMatch[1] : null,
    fieldPath: null,
  };
}

function formatStageFailure(prefix, details) {
  const parts = [`stage=${details.stage}`];
  if (details.scenarioId) parts.push(`scenario=${details.scenarioId}`);
  if (details.callId) parts.push(`call=${details.callId}`);
  if (details.exitCode !== undefined && details.exitCode !== null) parts.push(`exit_code=${details.exitCode}`);
  if (details.signal) parts.push(`signal=${details.signal}`);
  if (details.exceptionType) parts.push(`exception=${details.exceptionType}`);
  if (details.fieldPath) parts.push(`field_path=${details.fieldPath}`);
  if (Array.isArray(details.diagnosticCodes) && details.diagnosticCodes.length > 0) {
    parts.push(`diagnostics=${details.diagnosticCodes.join(',')}`);
  }
  return `${prefix} (${parts.join(', ')})`;
}

function resolveDotnetCommand() {
  for (const candidate of ['dotnet', 'dotnet.exe']) {
    const check = spawnSync(candidate, ['--version'], { encoding: 'utf8' });
    if (!check.error && check.status === 0) {
      return candidate;
    }
  }
  throw new CsharpParityHarnessError(
    formatStageFailure('C# SDK/dependency error: .NET 10 SDK (`dotnet` or `dotnet.exe`) is unavailable', {
      stage: 'sdk_probe',
      exitCode: null,
    }),
    { category: 'sdk_dependency', code: 'CSHARP_SDK_UNAVAILABLE', stage: 'sdk_probe' },
  );
}

const CSHARP_PROGRAM_CS = path.join(CSHARP_RUNNER_DIR, 'Program.cs');

function isRunnerBinaryUpToDate() {
  if (!fs.existsSync(CSHARP_DLL)) return false;
  try {
    const dllMtime = fs.statSync(CSHARP_DLL).mtimeMs;
    const progMtime = fs.existsSync(CSHARP_PROGRAM_CS) ? fs.statSync(CSHARP_PROGRAM_CS).mtimeMs : 0;
    const projMtime = fs.existsSync(CSHARP_CSPROJ) ? fs.statSync(CSHARP_CSPROJ).mtimeMs : 0;
    return dllMtime >= Math.max(progMtime, projMtime);
  } catch {
    return false;
  }
}

function ensureCsharpRunnerBuilt() {
  if (ensuredBuilt && isRunnerBinaryUpToDate()) return resolveDotnetCommand();
  const dotnet = resolveDotnetCommand();

  if (!fs.existsSync(CSHARP_ASSETS)) {
    const restore = spawnSync(dotnet, ['restore', CSHARP_CSPROJ], {
      cwd: CSHARP_RUNNER_DIR,
      encoding: 'utf8',
    });
    if (restore.error || restore.status !== 0) {
      const diagnosticCodes = extractMsBuildDiagnosticCodes(restore.stdout, restore.stderr);
      const details = {
        category: 'sdk_dependency',
        code: 'CSHARP_DEPENDENCY_RESTORE_FAILED',
        stage: 'sdk_restore',
        exitCode: restore.status ?? null,
        signal: restore.signal ?? null,
        diagnosticCodes,
      };
      throw new CsharpParityHarnessError(
        formatStageFailure('C# SDK/dependency restore failed', details),
        details,
      );
    }
  }

  const build = spawnSync(dotnet, ['build', CSHARP_CSPROJ, '--no-restore', '-v', 'minimal'], {
    cwd: CSHARP_RUNNER_DIR,
    encoding: 'utf8',
  });
  if (build.error || build.status !== 0) {
    const diagnosticCodes = extractMsBuildDiagnosticCodes(build.stdout, build.stderr);
    const details = {
      category: 'sdk_dependency',
      code: 'CSHARP_RUNNER_BUILD_FAILED',
      stage: 'sdk_build',
      exitCode: build.status ?? null,
      signal: build.signal ?? null,
      diagnosticCodes,
    };
    throw new CsharpParityHarnessError(
      formatStageFailure('C# ParityRunner build failed', details),
      details,
    );
  }
  ensuredBuilt = true;
  return dotnet;
}

export function runCsharpBatch(scenarios) {
  const dotnet = ensureCsharpRunnerBuilt();
  const tempDir = fs.mkdtempSync(path.join(os.tmpdir(), 'hub-parity-batch-'));
  const manifestPath = path.join(tempDir, 'manifest.json');
  const scenarioList = Array.isArray(scenarios) ? scenarios.map((s) => s.id).filter(Boolean) : [];
  try {
    fs.writeFileSync(manifestPath, JSON.stringify({ scenarios }, null, 2));
    const execArgs = fs.existsSync(CSHARP_DLL)
      ? ['exec', CSHARP_DLL, '--input', manifestPath]
      : ['run', '--project', CSHARP_CSPROJ, '--no-build', '--', '--input', manifestPath];
    const result = spawnSync(dotnet, execArgs, {
      cwd: CSHARP_RUNNER_DIR,
      encoding: 'utf8',
      maxBuffer: 32 * 1024 * 1024,
    });
    if (result.error) {
      const details = {
        category: 'sdk_dependency',
        code: 'CSHARP_HOST_SPAWN_FAILED',
        stage: 'exec_spawn',
        scenarioId: scenarioList.length === 1 ? scenarioList[0] : scenarioList.join(','),
        exitCode: result.status ?? null,
        signal: result.signal ?? null,
      };
      throw new CsharpParityHarnessError(formatStageFailure('C# host failed to launch ParityRunner', details), details);
    }
    if (result.status !== 0) {
      const meta = extractSafeRunnerFailureMetadata(result.stderr);
      const details = {
        category: 'runner_execution',
        code: 'CSHARP_RUNNER_EXEC_FAILED',
        stage: meta.stage || 'exec',
        scenarioId: meta.scenarioId ?? (scenarioList.length === 1 ? scenarioList[0] : scenarioList.join(',')),
        callId: meta.callId,
        exitCode: result.status ?? null,
        signal: result.signal ?? null,
        exceptionType: meta.exceptionType,
        fieldPath: meta.fieldPath,
      };
      throw new CsharpParityHarnessError(formatStageFailure('ParityRunner execution failed', details), details);
    }
    const text = String(result.stdout ?? '').trim();
    const jsonStart = text.indexOf('{');
    if (jsonStart < 0) {
      const details = {
        category: 'output_parse',
        code: 'CSHARP_OUTPUT_PARSE_FAILED',
        stage: 'parse_output',
        scenarioId: scenarioList.length === 1 ? scenarioList[0] : scenarioList.join(','),
        exitCode: result.status ?? 0,
      };
      throw new CsharpParityHarnessError(
        formatStageFailure('ParityRunner produced no JSON result header', details),
        details,
      );
    }
    try {
      return JSON.parse(text.slice(jsonStart));
    } catch (err) {
      const details = {
        category: 'output_parse',
        code: 'CSHARP_OUTPUT_PARSE_FAILED',
        stage: 'parse_output',
        scenarioId: scenarioList.length === 1 ? scenarioList[0] : scenarioList.join(','),
        exitCode: result.status ?? 0,
        exceptionType: err?.name ?? 'SyntaxError',
      };
      throw new CsharpParityHarnessError(
        formatStageFailure('ParityRunner JSON output could not be parsed', details),
        details,
      );
    }
  } finally {
    fs.rmSync(tempDir, { recursive: true, force: true });
  }
}

function buildNodePrincipal(spec, defaultAdminId = 'desktop-admin') {
  if (!spec || spec.kind === 'admin') {
    return createAdminPrincipal({
      principalId: spec?.principal_id ?? defaultAdminId,
      teamId: spec?.team_id ?? null,
    });
  }
  if (spec.kind === 'receiver_credential') {
    return createReceiverCredentialPrincipal(spec.principal_id ?? 'cred-1', spec.team_id ?? null);
  }
  return createExecutionPrincipal({
    kind: PRINCIPAL_KIND.Connector,
    principalId: spec.principal_id ?? spec.connector_id ?? 'connector-1',
    teamId: spec.team_id ?? null,
    agentId: spec.agent_id ?? null,
    connectorId: spec.connector_id ?? null,
    tokenId: spec.token_id ?? null,
    allowedProjectIds: spec.allowed_project_ids ?? [],
    permissions: spec.permissions ?? [],
  });
}

async function httpJson(server, method, urlPath, { headers = {}, body = undefined } = {}) {
  const address = server.address();
  const payload = body === undefined ? undefined : JSON.stringify(body);
  return new Promise((resolve, reject) => {
    const req = http.request(
      {
        host: '127.0.0.1',
        port: address.port,
        path: urlPath,
        method,
        headers: {
          connection: 'close',
          ...headers,
          ...(payload !== undefined
            ? { 'content-type': 'application/json', 'content-length': Buffer.byteLength(payload) }
            : {}),
        },
      },
      (res) => {
        const chunks = [];
        res.on('data', (chunk) => chunks.push(chunk));
        res.on('end', () => {
          const text = Buffer.concat(chunks).toString('utf8');
          resolve({ status: res.statusCode, body: text ? JSON.parse(text) : null });
        });
      },
    );
    req.on('error', reject);
    if (payload !== undefined) req.write(payload);
    req.end();
  });
}

export async function runNodeScenario(scenario) {
  const dataDir = path.dirname(path.resolve(scenario.db_path));
  const nowMs = Date.parse(scenario.now_iso);
  const runtime = new WorkerStorageRuntime({
    dataDir,
    tenantId: crypto.randomUUID(),
    dbFileName: path.basename(scenario.db_path),
    ...createIsolatedStorageOptions(),
  });
  await runtime.start();

  const service = createProjectQueryService({
    storage: runtime,
    clock: { utcNowMs: () => nowMs },
    platform: process.platform,
    hostName: os.hostname(),
  });

  const dispatcher = createDesktopRpcDispatcher({
    handlers: createProjectQueryDesktopHandlers({
      service,
      includeBranchMembers: true,
    }),
  });
  const sessions = createDesktopSessionRegistry();
  const identity = Object.freeze({
    tenantId: '55555555-5555-5555-5555-555555555555',
    clientId: '11111111-1111-1111-1111-111111111111',
    principalId: scenario.admin_principal_id ?? 'desktop-admin',
  });
  const adapter = createDesktopHttpAdapter({
    dispatcher,
    sessions,
    authorize: () => identity,
    getMeta: () => ({
      product_name: 'Code Party',
      application_version: '0.2.0',
      contract_version: '1.0',
      server_time: scenario.now_iso,
      entries: {},
      limits: {},
    }),
    getApplicationInfo: () => ({ product_name: 'Code Party', contract_version: '1.0' }),
  });

  const server = http.createServer(adapter.handleRequest);
  await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve));

  const callResults = [];
  try {
    for (const call of scenario.calls) {
      if (call.mode === 'desktop_rpc') {
        const headers = {
          [DESKTOP_PROTOCOL.headers.version]: DESKTOP_PROTOCOL.version,
          [DESKTOP_PROTOCOL.headers.sessionId]: crypto.randomUUID(),
          ...(call.headers ?? {}),
        };
        const res = await httpJson(server, 'POST', `/desktop/v1/rpc/${call.service}`, {
          headers,
          body: {
            method: call.method,
            arguments: call.arguments ?? [],
          },
        });
        callResults.push({
          id: call.id,
          status: res.status,
          error_code: res.status >= 400 ? (res.body?.error?.code ?? null) : null,
          body: res.body,
        });
        continue;
      }

      if (call.mode === 'api_http') {
        // Node HTTP /api/v1/* transport belongs to a later slice; compare against service_call with connector principal.
        const principal = buildNodePrincipal(call.principal, scenario.admin_principal_id ?? 'desktop-admin');
        const res = await invokeNodeServiceCall(service, call, principal);
        callResults.push(res);
        continue;
      }

      const principal = buildNodePrincipal(call.principal, scenario.admin_principal_id ?? 'desktop-admin');
      const res = await invokeNodeServiceCall(service, call, principal);
      callResults.push(res);
    }
  } finally {
    server.closeAllConnections?.();
    await new Promise((resolve) => server.close(resolve));
    await runtime.close();
  }

  return { id: scenario.id, calls: callResults };
}

async function invokeNodeServiceCall(service, call, principal) {
  const args = call.arguments ?? [];
  try {
    let payload;
    const target = `${call.service}/${call.method}`;
    switch (target) {
      case 'queries/GetProjectsAsync(System.Boolean)':
        payload = await service.getProjects({
          includeTaskConversations: Boolean(args[0]),
          principal,
        });
        break;
      case 'queries/GetMembersAsync(System.Guid)':
        payload = await service.getMembers(args[0], { principal });
        break;
      case 'queries/GetBranchMembersAsync(System.Guid,System.Guid)':
        payload = await service.getBranchMembers(args[0], args[1], { principal });
        break;
      case 'queries/GetMemberStatusAsync(System.Guid,System.Guid)':
        payload = await service.getMemberStatus(args[0], args[1], { principal });
        break;
      case 'admin/GetTeamsAsync()':
        payload = await service.getTeams({ principal });
        break;
      case 'admin/GetArchivedProjectsAsync(System.Guid)':
        payload = await service.getArchivedProjects(args[0], { principal });
        break;
      default:
        throw new Error(`Unsupported parity target ${target}`);
    }
    return { id: call.id, status: 200, error_code: null, body: payload };
  } catch (err) {
    if (err instanceof BusinessError) {
      return {
        id: call.id,
        status: err.httpStatus,
        error_code: err.code,
        body: {
          error: {
            code: err.code,
            message: err.message,
            retryable: err.retryable,
          },
        },
      };
    }
    throw err;
  }
}

export function collectJsonDiffs(csharpValue, nodeValue, currentPath = '$', diffs = []) {
  if (Object.is(csharpValue, nodeValue)) {
    return diffs;
  }

  if (csharpValue === null || nodeValue === null || typeof csharpValue !== typeof nodeValue) {
    diffs.push({ path: currentPath, csharp: csharpValue, node: nodeValue, kind: 'value_or_type_mismatch' });
    return diffs;
  }

  if (Array.isArray(csharpValue) || Array.isArray(nodeValue)) {
    if (!Array.isArray(csharpValue) || !Array.isArray(nodeValue)) {
      diffs.push({ path: currentPath, csharp: csharpValue, node: nodeValue, kind: 'array_mismatch' });
      return diffs;
    }
    if (csharpValue.length !== nodeValue.length) {
      diffs.push({
        path: `${currentPath}.length`,
        csharp: csharpValue.length,
        node: nodeValue.length,
        kind: 'array_length_mismatch',
      });
    }
    const maxLen = Math.max(csharpValue.length, nodeValue.length);
    for (let i = 0; i < maxLen; i += 1) {
      if (i >= csharpValue.length) {
        diffs.push({ path: `${currentPath}[${i}]`, csharp: undefined, node: nodeValue[i], kind: 'extra_element' });
      } else if (i >= nodeValue.length) {
        diffs.push({ path: `${currentPath}[${i}]`, csharp: csharpValue[i], node: undefined, kind: 'missing_element' });
      } else {
        collectJsonDiffs(csharpValue[i], nodeValue[i], `${currentPath}[${i}]`, diffs);
      }
    }
    return diffs;
  }

  if (typeof csharpValue === 'object') {
    const csKeys = Object.keys(csharpValue).sort();
    const ndKeys = Object.keys(nodeValue).sort();
    const csSet = new Set(csKeys);
    const ndSet = new Set(ndKeys);

    for (const key of csKeys) {
      if (!ndSet.has(key)) {
        diffs.push({
          path: `${currentPath}.${key}`,
          csharp: csharpValue[key],
          node: undefined,
          kind: 'missing_key_in_node',
        });
      }
    }
    for (const key of ndKeys) {
      if (!csSet.has(key)) {
        diffs.push({
          path: `${currentPath}.${key}`,
          csharp: undefined,
          node: nodeValue[key],
          kind: 'extra_key_in_node',
        });
      }
    }
    for (const key of csKeys) {
      if (ndSet.has(key)) {
        collectJsonDiffs(csharpValue[key], nodeValue[key], `${currentPath}.${key}`, diffs);
      }
    }
    return diffs;
  }

  diffs.push({ path: currentPath, csharp: csharpValue, node: nodeValue, kind: 'value_mismatch' });
  return diffs;
}

function describeValueShape(value) {
  if (value === undefined) return 'undefined';
  if (value === null) return 'null';
  if (Array.isArray(value)) return `array(len=${value.length})`;
  if (typeof value === 'string') return `string(len=${value.length})`;
  if (typeof value === 'object') return `object(keys=${Object.keys(value).length})`;
  return typeof value;
}

export function assertParityCallMatch(callSpec, csResult, nodeResult) {
  assert.equal(
    nodeResult.status,
    csResult.status,
    `[${callSpec.id}] HTTP status mismatch: C#=${csResult.status} Node=${nodeResult.status}`,
  );
  assert.equal(
    nodeResult.error_code ?? null,
    csResult.error_code ?? null,
    `[${callSpec.id}] error_code mismatch: C#=${csResult.error_code ?? null} Node=${nodeResult.error_code ?? null}`,
  );

  if (csResult.status >= 400) {
    assert.equal(
      Boolean(nodeResult.body?.error?.retryable),
      Boolean(csResult.body?.error?.retryable),
      `[${callSpec.id}] error.retryable mismatch`,
    );
    return;
  }

  const csBody = callSpec.mode === 'api_http' ? csResult.body?.data : csResult.body;
  const diffs = collectJsonDiffs(csBody, nodeResult.body);
  if (diffs.length > 0) {
    const safeDiffSummary = diffs.slice(0, 20).map((diff) => ({
      path: diff.path,
      kind: diff.kind,
      csharp: describeValueShape(diff.csharp),
      node: describeValueShape(diff.node),
    }));
    assert.fail(
      `[${callSpec.id}] C# <-> Node parity mismatch (${diffs.length} diffs, values redacted):\n${JSON.stringify(safeDiffSummary, null, 2)}`,
    );
  }
}
