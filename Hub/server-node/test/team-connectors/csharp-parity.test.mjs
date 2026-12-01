/**
 * Live C# <-> Node parity tests for `IAdminService.GetTeamConnectorsAsync(System.Guid)`.
 *
 * Compiles and launches an isolated C# runner into `os.tmpdir()` (`--artifacts-path`, `-m:1`,
 * `--disable-build-servers`, zero repo `bin`/`obj`), initializes the SQLite database through
 * real C# `StorageInitializer`, seeds shared synthetic data covering roles, clones,
 * UTF-8 BINARY sorting (`Ａ-test` vs `😀-test` + `(agent.Name, connector.EntryType)`),
 * `access_tokens`, `receiver_leases`, 90s legacy presence, `receiver_endpoints`, and asserts
 * strict status/JSON parity across direct `IAdminService` and Kestrel `/desktop/v1/rpc/admin`
 * (with and without `X-HarnessHub-Receiver-Group-Workflows: 1`).
 */
import assert from 'node:assert/strict';
import { execFileSync, spawn } from 'node:child_process';
import crypto from 'node:crypto';
import fs from 'node:fs';
import http from 'node:http';
import os from 'node:os';
import path from 'node:path';
import { DatabaseSync } from 'node:sqlite';
import test from 'node:test';
import { fileURLToPath } from 'node:url';

import { createAdminPrincipal, createExecutionPrincipal, PRINCIPAL_KIND } from '../../src/commands/principal.mjs';
import { DESKTOP_PROTOCOL } from '../../src/contracts/constants.mjs';
import { createDesktopHttpAdapter, createDesktopSessionRegistry } from '../../src/desktop/http/index.mjs';
import { createDesktopRpcDispatcher } from '../../src/desktop/rpc/index.mjs';
import {
  createTeamConnectorsDesktopHandlers,
  createTeamConnectorsQueryService,
} from '../../src/queries/team-connectors/index.mjs';
import { EMPTY_GUID } from '../../src/storage/migrations/index.mjs';
import { WorkerStorageRuntime } from '../../src/storage/runtime/index.mjs';
import { resolveSecurityBackend } from '../../src/tenant/index.mjs';

const HERE = path.dirname(fileURLToPath(import.meta.url));
const SERVER_ROOT = path.resolve(HERE, '../../../server');
const TRANSPORTS_CSPROJ = path.join(SERVER_ROOT, 'HarnessHub.Transports', 'HarnessHub.Transports.csproj');
const DOTNET_BIN = process.env.HARNESSHUB_PARITY_DOTNET || 'dotnet';
const DESKTOP_TOKEN = 'team-connectors-parity-desktop-token-0123456789abcdef0123456789abcdef';
const FIXED_NOW_ISO = '2026-02-01T10:00:00.000Z';
const MAX_READY_SCAN_CHARS = 8192;

const hostSecuritySupported = Boolean(resolveSecurityBackend()?.supported);

function detectDotnet10Support() {
  try {
    const version = execFileSync(DOTNET_BIN, ['--version'], {
      encoding: 'utf8',
      stdio: ['ignore', 'pipe', 'pipe'],
      timeout: 15_000,
    }).trim();
    const major = Number.parseInt(version.split('.')[0], 10);
    return Number.isFinite(major) && major >= 10;
  } catch {
    return false;
  }
}

function createParityHostFailure({ phase, category, exitCode = null, signal = null }) {
  const error = new Error(
    `Parity host failed (phase=${phase}, category=${category}, exit=${exitCode ?? 'none'}, signal=${signal ?? 'none'}).`,
  );
  error.phase = phase;
  error.category = category;
  error.exitCode = exitCode ?? null;
  error.signal = signal ?? null;
  return error;
}

function runDotnetStage(phase, args, timeoutMs) {
  try {
    return execFileSync(DOTNET_BIN, args, {
      encoding: 'utf8',
      timeout: timeoutMs,
      stdio: ['ignore', 'pipe', 'pipe'],
    });
  } catch (err) {
    const category = err?.code === 'ETIMEDOUT'
      ? 'STAGE_TIMEOUT'
      : err?.code === 'ENOENT'
        ? 'SPAWN_ERROR'
        : 'EXITED_EARLY';
    throw createParityHostFailure({
      phase,
      category,
      exitCode: typeof err?.status === 'number' ? err.status : null,
      signal: err?.signal ?? null,
    });
  }
}

function waitForParityServerReady(proc, { timeoutMs = 30_000, phase = 'serve-ready' } = {}) {
  return new Promise((resolve, reject) => {
    let settled = false;
    let scanBuffer = '';

    const cleanup = () => {
      proc.stdout?.off('data', onStdout);
      proc.off('error', onError);
      proc.off('exit', onExit);
    };

    const fail = (failure) => {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      cleanup();
      reject(failure);
    };

    const onStdout = (chunk) => {
      if (settled) return;
      scanBuffer += chunk.toString('utf8');
      if (scanBuffer.length > MAX_READY_SCAN_CHARS) {
        scanBuffer = scanBuffer.slice(-MAX_READY_SCAN_CHARS);
      }
      const match = /^LISTENING (http:\/\/[^\r\n]+)/m.exec(scanBuffer);
      if (match) {
        settled = true;
        clearTimeout(timer);
        cleanup();
        proc.stdout?.resume();
        resolve(match[1].trim());
      }
    };

    const onError = () => {
      fail(createParityHostFailure({ phase, category: 'SPAWN_ERROR' }));
    };

    const onExit = (code, signal) => {
      fail(createParityHostFailure({
        phase,
        category: 'EXITED_EARLY',
        exitCode: typeof code === 'number' ? code : null,
        signal: signal ?? null,
      }));
    };

    const timer = setTimeout(() => {
      fail(createParityHostFailure({
        phase,
        category: 'STARTUP_TIMEOUT',
        exitCode: typeof proc.exitCode === 'number' ? proc.exitCode : null,
        signal: proc.signalCode ?? null,
      }));
    }, timeoutMs);

    proc.stderr?.resume();
    proc.stdout?.on('data', onStdout);
    proc.on('error', onError);
    proc.on('exit', onExit);
  });
}

function buildCSharpRunnerFiles(projectDir) {
  fs.writeFileSync(
    path.join(projectDir, 'TeamConnectorsParityRunner.csproj'),
    `<Project Sdk="Microsoft.NET.Sdk.Web">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="${TRANSPORTS_CSPROJ}" />
  </ItemGroup>
</Project>
`,
    'utf8',
  );

  fs.writeFileSync(
    path.join(projectDir, 'Program.cs'),
    `using System.Globalization;
using System.Net;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Security;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Transports;
using HarnessHub.Transports.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

if (args.Length < 2)
{
    Console.Error.WriteLine("Usage: TeamConnectorsParityRunner <init|serve|direct-check> <dataDir> [fixedNowIso] [teamId]");
    return 2;
}

var mode = args[0];
var dataDir = args[1];
var fixedNow = args.Length >= 3
    ? DateTimeOffset.Parse(args[2], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal)
    : DateTimeOffset.Parse("${FIXED_NOW_ISO}", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

Directory.CreateDirectory(dataDir);

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    EnvironmentName = Environments.Development
});
builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
builder.Logging.ClearProviders();
builder.Services.AddHarnessHubServer(options =>
{
    options.AppDataDirectory = dataDir;
    options.UpdatesDirectory = Path.Combine(dataDir, "updates");
    options.AdminPrincipalId = "parity-admin";
    options.TelemetryRateLimitEnabled = false;
});
builder.Services.AddSingleton<IClock>(new FixedClock(fixedNow));
builder.Services.AddHarnessHubDesktopServer("${DESKTOP_TOKEN}");

var app = builder.Build();
app.UseRouting();
app.UseHarnessHubRequestDiagnostics();
app.MapHarnessHubDesktopEndpoints();

await app.Services.GetRequiredService<IStorageInitializer>().InitializeAsync(CancellationToken.None);

if (mode == "init")
{
    return 0;
}

if (mode == "direct-check")
{
    var teamId = Guid.Parse(args[3]);
    var admin = app.Services.GetRequiredService<IAdminService>();
    var accessor = app.Services.GetRequiredService<IPrincipalAccessor>();
    var nonAdmin = new ExecutionPrincipal(
        "connector-non-admin",
        PrincipalKind.Connector,
        teamId,
        Guid.NewGuid(),
        Guid.NewGuid(),
        Guid.NewGuid(),
        new HashSet<Guid>(),
        new HashSet<string>());
    string? errorCode = null;
    string? errorMessage = null;
    using (accessor.Push(nonAdmin))
    {
        try
        {
            await admin.GetTeamConnectorsAsync(teamId, CancellationToken.None);
        }
        catch (BusinessException ex)
        {
            errorCode = ex.Code;
            errorMessage = ex.Message;
        }
    }
    var directResult = await admin.GetTeamConnectorsAsync(teamId, CancellationToken.None);
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        non_admin = new { code = errorCode, message = errorMessage },
        direct_admin = directResult
    }, HarnessJson.Options));
    return 0;
}

await app.StartAsync();
try
{
    var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;
    var baseUrl = addresses.First();
    Console.WriteLine("LISTENING " + baseUrl);
    Console.Out.Flush();
    await Console.In.ReadLineAsync();
}
finally
{
    await app.StopAsync();
}

return 0;

file sealed class FixedClock(DateTimeOffset utcNow) : IClock
{
    public DateTimeOffset UtcNow { get; } = utcNow;
}
`,
    'utf8',
  );
}

async function httpRequestJson(urlString, { method = 'POST', headers = {}, body = undefined } = {}) {
  const url = new URL(urlString);
  const payload = body === undefined ? undefined : JSON.stringify(body);
  return new Promise((resolve, reject) => {
    const req = http.request(
      {
        host: url.hostname,
        port: Number(url.port),
        path: url.pathname + url.search,
        method,
        headers: {
          connection: 'close',
          ...headers,
          ...(payload !== undefined ? { 'content-type': 'application/json', 'content-length': Buffer.byteLength(payload) } : {}),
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

function seedParityDatabase(dbPath) {
  const db = new DatabaseSync(dbPath);
  try {
    db.exec('PRAGMA foreign_keys = ON;');

    const teamId = crypto.randomUUID();
    const otherTeamId = crypto.randomUUID();
    db.prepare('INSERT INTO teams (id, name, created_at, user_call_name) VALUES (?, ?, ?, ?)').run(
      teamId,
      'Parity Team',
      '2026-01-01T00:00:00.000Z',
      'Exia',
    );
    db.prepare('INSERT INTO teams (id, name, created_at, user_call_name) VALUES (?, ?, ?, ?)').run(
      otherTeamId,
      'Foreign Team',
      '2026-01-01T00:00:00.000Z',
      null,
    );

    const alphaId = crypto.randomUUID();
    const lowerAlphaId = crypto.randomUUID();
    const emojiId = crypto.randomUUID();
    const fullwidthAId = crypto.randomUUID();
    const cloneId = crypto.randomUUID();
    const foreignAgentId = crypto.randomUUID();

    const insertAgent = db.prepare(
      'INSERT INTO agents (id, team_id, name, role, responsibilities, avatar_ref, permissions_json, archived, show_thoughts, version) '
      + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
    );
    insertAgent.run(alphaId, teamId, 'Alpha', 'developer', 'Primary engineer', null, '[]', 0, 1, 1);
    insertAgent.run(lowerAlphaId, teamId, 'alpha', 'developer', 'Case sort peer', null, '[]', 0, 1, 1);
    // Insert 😀-test before Ａ-test to verify SQLite UTF-8 BINARY order parity with C# EF Core
    insertAgent.run(emojiId, teamId, '😀-test', 'developer', 'Emoji peer', null, '[]', 0, 1, 1);
    insertAgent.run(fullwidthAId, teamId, 'Ａ-test', 'developer', 'Fullwidth A peer', null, '[]', 0, 1, 1);
    insertAgent.run(cloneId, teamId, 'Alpha-clone', 'developer', 'Excluded branch clone', null, '[]', 0, 1, 1);
    insertAgent.run(foreignAgentId, otherTeamId, 'ForeignAgent', 'developer', 'Other team only', null, '[]', 0, 1, 1);

    const project1 = crypto.randomUUID();
    const project2 = crypto.randomUUID();

    const insertConn = db.prepare(
      'INSERT INTO connectors (id, agent_id, project_allowlist_json, entry_type, capabilities_json, harness_name, harness_version, display_name, local_workspace_root, last_seen_at, revoked_at) '
      + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
    );
    const insertToken = db.prepare(
      'INSERT INTO access_tokens (id, connector_id, token_digest, expires_at, revoked_at) VALUES (?, ?, ?, ?, ?)',
    );
    const insertLease = db.prepare(
      'INSERT INTO receiver_leases (connector_id, installation_id, receiver_instance_id, instance_started_at, max_seq, lease_expires_at, updated_at) '
      + 'VALUES (?, ?, ?, ?, ?, ?, ?)',
    );
    const insertEndpoint = db.prepare(
      'INSERT INTO receiver_endpoints (connector_id, installation_id, receiver_instance_id, display_name, default_workspace, path_kind, device_fingerprint, browse_roots_json) '
      + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?)',
    );

    // Note: EF Core NullableUtcTimestampConverter expects strict yyyy-MM-ddTHH:mm:ss.fffZ UTC strings
    // 1. Alpha: 'zeta' paired endpoint + active lease + 2 valid tokens + revoked/expired tokens
    const alphaZeta = crypto.randomUUID();
    const installA = crypto.randomUUID();
    const instA = crypto.randomUUID();
    insertConn.run(
      alphaZeta,
      alphaId,
      JSON.stringify([project2, project1]),
      'zeta',
      JSON.stringify(['chat', 'files']),
      'codex',
      '2.0.0',
      null,
      'D:\\Repos\\Alpha',
      '2026-02-01T09:58:00.000Z',
      null,
    );
    insertEndpoint.run(
      alphaZeta,
      installA,
      instA,
      'Endpoint Alpha Name',
      'D:\\Repos\\Alpha',
      'windows',
      'fp-parity-1',
      JSON.stringify(['D:\\Repos', 'C:\\Work']),
    );
    insertLease.run(alphaZeta, installA, instA, '2026-02-01T09:00:00.000Z', 4, '2026-02-01T10:02:00.000Z', '2026-02-01T09:58:00.000Z');
    insertToken.run(crypto.randomUUID(), alphaZeta, '1'.repeat(64), null, null);
    insertToken.run(crypto.randomUUID(), alphaZeta, '2'.repeat(64), '2026-02-01T10:05:00.000Z', null);
    insertToken.run(crypto.randomUUID(), alphaZeta, '3'.repeat(64), FIXED_NOW_ISO, null); // exact boundary -> expired
    insertToken.run(crypto.randomUUID(), alphaZeta, '4'.repeat(64), null, '2026-02-01T09:00:00.000Z'); // revoked

    // 2. Alpha: 'alpha' -> sorts before 'zeta'; no endpoint, live lease, 0 valid tokens
    const alphaAlpha = crypto.randomUUID();
    insertConn.run(
      alphaAlpha,
      alphaId,
      '[]',
      'alpha',
      '["chat"]',
      'claude',
      '1.0.0',
      'Explicit Alpha Display',
      null,
      '2026-02-01T09:50:00.000Z',
      null,
    );
    insertLease.run(alphaAlpha, crypto.randomUUID(), crypto.randomUUID(), '2026-02-01T09:00:00.000Z', 1, '2026-02-01T10:03:00.000Z', '2026-02-01T09:50:00.000Z');
    insertToken.run(crypto.randomUUID(), alphaAlpha, '5'.repeat(64), FIXED_NOW_ISO, null);

    // 3. lowerAlpha: 90s legacy fallback (30s ago -> can_invite=true) vs pending endpoint
    const lowerLegacy = crypto.randomUUID();
    insertConn.run(lowerLegacy, lowerAlphaId, '[]', 'legacy-90s', '[]', null, null, null, null, '2026-02-01T09:59:30.000Z', null);
    insertToken.run(crypto.randomUUID(), lowerLegacy, '6'.repeat(64), null, null);

    const lowerPending = crypto.randomUUID();
    insertConn.run(lowerPending, lowerAlphaId, '[]', 'pending-ep', '[]', 'gemini', null, 'Connector Override', null, null, null);
    insertEndpoint.run(lowerPending, null, null, 'Ignored Endpoint Name', '/srv/app', 'linux', null, JSON.stringify(['/srv']));
    insertLease.run(lowerPending, crypto.randomUUID(), crypto.randomUUID(), '2026-02-01T09:00:00.000Z', 1, '2026-02-01T10:05:00.000Z', '2026-02-01T09:55:00.000Z');
    insertToken.run(crypto.randomUUID(), lowerPending, '7'.repeat(64), null, null);

    // 4. Ａ-test vs 😀-test (revoked connector keeps token count, online=false, can_invite=false; exact lease boundary online=false)
    const fullwidthConn = crypto.randomUUID();
    insertConn.run(fullwidthConn, fullwidthAId, '[]', 'revoked-conn', '[]', 'codex', null, null, null, '2026-02-01T09:59:50.000Z', '2026-02-01T09:59:55.000Z');
    insertToken.run(crypto.randomUUID(), fullwidthConn, '8'.repeat(64), null, null);

    const emojiConn = crypto.randomUUID();
    insertConn.run(emojiConn, emojiId, '[]', 'cli', '[]', 'codex', null, null, null, '2026-02-01T09:58:30.000Z', null);
    insertLease.run(emojiConn, crypto.randomUUID(), crypto.randomUUID(), '2026-02-01T09:00:00.000Z', 1, FIXED_NOW_ISO, '2026-02-01T09:59:00.000Z');
    insertToken.run(crypto.randomUUID(), emojiConn, '9'.repeat(64), null, null);

    // Excluded clone + foreign connector
    const projId = crypto.randomUUID();
    const branchId = crypto.randomUUID();
    const mid1 = crypto.randomUUID();
    const mid2 = crypto.randomUUID();
    const cloneConn = crypto.randomUUID();
    insertConn.run(cloneConn, cloneId, '[]', 'clone', '[]', 'codex', null, null, null, '2026-02-01T09:59:00.000Z', null);
    insertConn.run(crypto.randomUUID(), foreignAgentId, '[]', 'foreign', '[]', 'codex', null, null, null, null, null);
    db.prepare(
      'INSERT INTO projects (id, team_id, name, conversation_kind, dispatch_paused, execution_approval, review_policy, version, created_at, active_branch_id, branch_revision) '
      + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
    ).run(projId, teamId, 'Clone Group', 'group', 0, 'not_required', 'flexible', 1, '2026-01-01T00:00:00.000Z', branchId, 0);
    db.prepare(
      'INSERT INTO friend_clones (agent_id, team_id, project_id, branch_id, source_agent_id, source_connector_id, source_membership_id, clone_connector_id, clone_membership_id, created_by_membership_id, created_by_agent_id, created_at, start_state, start_detail, launch_expires_at) '
      + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
    ).run(cloneId, teamId, projId, branchId, alphaId, alphaZeta, mid1, cloneConn, mid2, mid1, alphaId, '2026-02-01T09:00:00.000Z', 'ready', 'ok', '2026-02-01T12:00:00.000Z');

    return { teamId, alphaId, cloneId };
  } finally {
    db.close();
  }
}

test('parity host readiness diagnostics omit raw stderr and retain phase, exit code, and category', async () => {
  const secretMarker = 'SYNTHETIC_SECRET_STDERR_MARKER';

  const earlyProc = spawn(
    process.execPath,
    ['-e', `process.stderr.write(${JSON.stringify(secretMarker)}); process.exit(19);`],
    { stdio: ['pipe', 'pipe', 'pipe'] },
  );
  await assert.rejects(
    () => waitForParityServerReady(earlyProc, { timeoutMs: 5_000, phase: 'serve-ready' }),
    (err) => err.phase === 'serve-ready'
      && err.category === 'EXITED_EARLY'
      && err.exitCode === 19
      && err.message.includes('phase=serve-ready')
      && err.message.includes('category=EXITED_EARLY')
      && err.message.includes('exit=19')
      && !err.message.includes(secretMarker),
  );

  const timeoutProc = spawn(
    process.execPath,
    ['-e', `process.stderr.write(${JSON.stringify(secretMarker)}); setInterval(() => {}, 1000);`],
    { stdio: ['pipe', 'pipe', 'pipe'] },
  );
  try {
    await assert.rejects(
      () => waitForParityServerReady(timeoutProc, { timeoutMs: 120, phase: 'serve-ready' }),
      (err) => err.phase === 'serve-ready'
        && err.category === 'STARTUP_TIMEOUT'
        && err.message.includes('phase=serve-ready')
        && err.message.includes('category=STARTUP_TIMEOUT')
        && !err.message.includes(secretMarker),
    );
  } finally {
    if (timeoutProc.exitCode === null) {
      timeoutProc.kill('SIGKILL');
      await new Promise((resolve) => timeoutProc.once('exit', resolve));
    }
  }
});

test('live C# IAdminService & /desktop/v1/rpc/admin match Node team-connectors slice', async (t) => {
  if (!detectDotnet10Support()) {
    t.skip('dotnet 10 SDK unavailable in this environment');
    return;
  }

  const rootDir = fs.mkdtempSync(path.join(os.tmpdir(), 'hub-team-conns-parity-'));
  const runnerProjectDir = path.join(rootDir, 'runner');
  const artifactsDir = path.join(rootDir, 'artifacts');
  const dataDir = path.join(rootDir, 'data');
  fs.mkdirSync(runnerProjectDir, { recursive: true });
  fs.mkdirSync(artifactsDir, { recursive: true });
  fs.mkdirSync(dataDir, { recursive: true });

  buildCSharpRunnerFiles(runnerProjectDir);

  let serverProc = null;
  let nodeHttpServer = null;
  let storageRuntime = null;

  try {
    runDotnetStage(
      'build',
      [
        'build',
        runnerProjectDir,
        '--artifacts-path',
        artifactsDir,
        '-c',
        'Release',
        '--nologo',
        '-m:1',
        '--disable-build-servers',
      ],
      120_000,
    );

    const csprojArgs = [
      'run',
      '--project',
      runnerProjectDir,
      '--no-build',
      '--artifacts-path',
      artifactsDir,
      '-c',
      'Release',
      '--',
    ];

    runDotnetStage('init', [...csprojArgs, 'init', dataDir, FIXED_NOW_ISO], 30_000);
    const seeded = seedParityDatabase(path.join(dataDir, 'harnesshub.db'));

    let directOutput;
    const directStdout = runDotnetStage(
      'direct-check',
      [...csprojArgs, 'direct-check', dataDir, FIXED_NOW_ISO, seeded.teamId],
      30_000,
    );
    try {
      directOutput = JSON.parse(directStdout);
    } catch {
      throw createParityHostFailure({ phase: 'direct-check', category: 'INVALID_OUTPUT' });
    }

    serverProc = spawn(
      DOTNET_BIN,
      [...csprojArgs, 'serve', dataDir, FIXED_NOW_ISO],
      { stdio: ['pipe', 'pipe', 'pipe'] },
    );
    const csBaseUrl = await waitForParityServerReady(serverProc, { timeoutMs: 30_000, phase: 'serve-ready' });

    const nowMs = Date.parse(FIXED_NOW_ISO);
    storageRuntime = new WorkerStorageRuntime({
      dataDir,
      tenantId: crypto.randomUUID(),
      acquireLock: hostSecuritySupported,
      ...(hostSecuritySupported ? {} : { windowsBackendAvailable: false }),
      backupBeforeUpgrade: false,
    });
    await storageRuntime.start();

    const nodeService = createTeamConnectorsQueryService({
      storage: storageRuntime,
      clock: { utcNowMs: () => nowMs },
    });
    const nodeDispatcher = createDesktopRpcDispatcher({
      handlers: createTeamConnectorsDesktopHandlers({ service: nodeService }),
    });
    const nodeAdapter = createDesktopHttpAdapter({
      dispatcher: nodeDispatcher,
      sessions: createDesktopSessionRegistry(),
      authorize: () => ({
        tenantId: '55555555-5555-5555-5555-555555555555',
        clientId: '11111111-1111-1111-1111-111111111111',
      }),
      getMeta: () => ({
        product_name: 'Code Party',
        application_version: '0.2.0',
        contract_version: '1.0',
        server_time: FIXED_NOW_ISO,
        entries: {},
        limits: {},
      }),
      getApplicationInfo: () => ({ product_name: 'Code Party', contract_version: '1.0' }),
    });
    nodeHttpServer = http.createServer(nodeAdapter.handleRequest);
    await new Promise((resolve) => nodeHttpServer.listen(0, '127.0.0.1', resolve));
    const nodeBaseUrl = `http://127.0.0.1:${nodeHttpServer.address().port}`;

    // 1. Direct non-admin + direct admin parity
    assert.equal(directOutput.non_admin.code, 'FORBIDDEN');
    const nodeConnector = createExecutionPrincipal({
      kind: PRINCIPAL_KIND.Connector,
      principalId: crypto.randomUUID(),
      agentId: seeded.alphaId,
      connectorId: crypto.randomUUID(),
    });
    await assert.rejects(
      () => nodeService.getTeamConnectors(seeded.teamId, { principal: nodeConnector }),
      (err) => err.code === directOutput.non_admin.code && err.message === directOutput.non_admin.message,
    );
    const nodeDirectAdmin = await nodeService.getTeamConnectors(seeded.teamId, {
      principal: createAdminPrincipal({ principalId: 'parity-admin' }),
    });
    assert.deepStrictEqual(nodeDirectAdmin, directOutput.direct_admin);

    // 2. HTTP /desktop/v1/rpc/admin parity (legacy vs ReceiverGroupWorkflows: 1)
    const legacyHeaders = {
      authorization: `Bearer ${DESKTOP_TOKEN}`,
      [DESKTOP_PROTOCOL.headers.version]: DESKTOP_PROTOCOL.version,
    };
    const workflowHeaders = {
      ...legacyHeaders,
      [DESKTOP_PROTOCOL.headers.receiverGroupWorkflows]: DESKTOP_PROTOCOL.version,
    };
    const callBody = { method: 'GetTeamConnectorsAsync(System.Guid)', arguments: [seeded.teamId] };

    const [csLegacy, nodeLegacy] = await Promise.all([
      httpRequestJson(`${csBaseUrl}/desktop/v1/rpc/admin`, { headers: legacyHeaders, body: callBody }),
      httpRequestJson(`${nodeBaseUrl}/desktop/v1/rpc/admin`, { headers: legacyHeaders, body: callBody }),
    ]);
    assert.equal(nodeLegacy.status, csLegacy.status);
    assert.equal(csLegacy.status, 200);
    assert.deepStrictEqual(
      nodeLegacy.body.connectors.map((c) => `${c.agent_name}:${c.entry_type}`),
      [
        'Alpha:alpha',
        'Alpha:zeta',
        'alpha:legacy-90s',
        'alpha:pending-ep',
        'Ａ-test:revoked-conn',
        '😀-test:cli',
      ],
    );
    assert.equal(Object.hasOwn(nodeLegacy.body.connectors[0], 'can_invite'), false);
    assert.deepStrictEqual(nodeLegacy.body, csLegacy.body);

    const [csWorkflow, nodeWorkflow] = await Promise.all([
      httpRequestJson(`${csBaseUrl}/desktop/v1/rpc/admin`, { headers: workflowHeaders, body: callBody }),
      httpRequestJson(`${nodeBaseUrl}/desktop/v1/rpc/admin`, { headers: workflowHeaders, body: callBody }),
    ]);
    assert.equal(nodeWorkflow.status, csWorkflow.status);
    assert.equal(csWorkflow.status, 200);
    assert.equal(nodeWorkflow.body.connectors[1].can_invite, true);
    assert.deepStrictEqual(nodeWorkflow.body, csWorkflow.body);

    // 3. Error parity: missing team (404), Guid.Empty (404), invalid Guid string (422)
    for (const badBody of [
      { method: 'GetTeamConnectorsAsync(System.Guid)', arguments: [crypto.randomUUID()] },
      { method: 'GetTeamConnectorsAsync(System.Guid)', arguments: [EMPTY_GUID] },
      { method: 'GetTeamConnectorsAsync(System.Guid)', arguments: ['not-a-guid'] },
    ]) {
      const [csErr, nodeErr] = await Promise.all([
        httpRequestJson(`${csBaseUrl}/desktop/v1/rpc/admin`, { headers: workflowHeaders, body: badBody }),
        httpRequestJson(`${nodeBaseUrl}/desktop/v1/rpc/admin`, { headers: workflowHeaders, body: badBody }),
      ]);
      assert.equal(nodeErr.status, csErr.status);
      assert.equal(nodeErr.body.error.code, csErr.body.error.code);
      assert.equal(nodeErr.body.error.retryable, csErr.body.error.retryable);
    }
  } finally {
    if (serverProc && serverProc.exitCode === null) {
      serverProc.stdin.end('\n');
      await new Promise((resolve) => {
        const timer = setTimeout(() => {
          serverProc.kill('SIGKILL');
          resolve();
        }, 5_000);
        serverProc.once('exit', () => {
          clearTimeout(timer);
          resolve();
        });
      });
    }
    if (nodeHttpServer) {
      await new Promise((resolve) => nodeHttpServer.close(resolve));
    }
    if (storageRuntime) {
      await storageRuntime.close();
    }
    fs.rmSync(rootDir, { recursive: true, force: true });
  }
});
