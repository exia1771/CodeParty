/**
 * Live C# <-> Node parity tests for `IAdminService.GetTeamAgentsAsync(System.Guid)`.
 *
 * Compiles and launches a minimal C# runner into `os.tmpdir()` (zero repo `bin`/`obj`
 * writes when using isolated artifacts), initializes the SQLite database through real
 * C# `StorageInitializer`, seeds shared synthetic rows covering roles, branch clones,
 * presence, archived friends, 10^12 lifetime cost, quotas & live leases, then asserts
 * byte-for-byte JSON/status parity between live C# Kestrel `/desktop/v1/rpc/admin`
 * (+ direct `IAdminService`) and Node `src/queries/team-agents/`.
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
  createTeamAgentsDesktopHandlers,
  createTeamAgentsQueryService,
} from '../../src/queries/team-agents/index.mjs';
import { EMPTY_GUID } from '../../src/storage/migrations/index.mjs';
import { WorkerStorageRuntime } from '../../src/storage/runtime/index.mjs';
import { resolveSecurityBackend } from '../../src/tenant/index.mjs';

const HERE = path.dirname(fileURLToPath(import.meta.url));
const SERVER_ROOT = path.resolve(HERE, '../../../server');
const TRANSPORTS_CSPROJ = path.join(SERVER_ROOT, 'HarnessHub.Transports', 'HarnessHub.Transports.csproj');
const DOTNET_BIN = process.env.HARNESSHUB_PARITY_DOTNET || 'dotnet';
const DESKTOP_TOKEN = 'team-agents-parity-desktop-token-0123456789abcdef0123456789abcdef';
const FIXED_NOW_ISO = '2026-02-01T10:00:00.000Z';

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

function buildCSharpRunnerFiles(projectDir) {
  fs.writeFileSync(
    path.join(projectDir, 'TeamAgentsParityRunner.csproj'),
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
    Console.Error.WriteLine("Usage: TeamAgentsParityRunner <init|serve|direct-check> <dataDir> [fixedNowIso] [teamId]");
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
            await admin.GetTeamAgentsAsync(teamId, CancellationToken.None);
        }
        catch (BusinessException ex)
        {
            errorCode = ex.Code;
            errorMessage = ex.Message;
        }
    }
    var directResult = await admin.GetTeamAgentsAsync(teamId, CancellationToken.None);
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

    db.prepare(
      'INSERT INTO team_roles (team_id, role_key, display_name, prompt, permissions, version, created_at, updated_at) VALUES (?, ?, ?, ?, ?, ?, ?, ?)',
    ).run(teamId, 'developer', '开发者', 'Write clean code.', '["messages.send"]', 1, '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z');
    db.prepare(
      'INSERT INTO team_roles (team_id, role_key, display_name, prompt, permissions, version, created_at, updated_at) VALUES (?, ?, ?, ?, ?, ?, ?, ?)',
    ).run(otherTeamId, 'foreign_role', 'Foreign Display', 'Other.', '[]', 1, '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z');

    const alphaId = crypto.randomUUID();
    const archivedId = crypto.randomUUID();
    const lowerAlphaId = crypto.randomUUID();
    const emojiId = crypto.randomUUID();
    const fullwidthAId = crypto.randomUUID();
    const cloneId = crypto.randomUUID();
    const foreignAgentId = crypto.randomUUID();

    const insertAgent = db.prepare(
      'INSERT INTO agents (id, team_id, name, role, responsibilities, avatar_ref, permissions_json, archived, show_thoughts, version) '
      + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
    );
    insertAgent.run(alphaId, teamId, 'Alpha', 'developer', 'Primary engineer', 'avatar://alpha', '["tasks.claim","messages.send"]', 0, 0, 2);
    insertAgent.run(archivedId, teamId, 'Zed', 'retired_key', 'Archived engineer', null, '[]', 1, 1, 4);
    insertAgent.run(lowerAlphaId, teamId, 'alpha', 'foreign_role', 'Ordinal sort peer', null, '["messages.send"]', 0, 1, 1);
    // Seed 😀-test (U+1F600) before Ａ-test (U+FF21) to prove SQLite UTF-8 BINARY order parity with C# OrderBy
    insertAgent.run(emojiId, teamId, '😀-test', 'retired_key', 'Emoji sort peer', null, '[]', 0, 1, 1);
    insertAgent.run(fullwidthAId, teamId, 'Ａ-test', 'retired_key', 'Fullwidth A sort peer', null, '[]', 0, 1, 1);
    insertAgent.run(cloneId, teamId, 'Alpha-clone', 'developer', 'Branch clone must be excluded', null, '[]', 0, 1, 1);
    insertAgent.run(foreignAgentId, otherTeamId, 'Outsider', 'foreign_role', 'Other team only', null, '[]', 0, 1, 1);

    const alphaConn1 = crypto.randomUUID();
    const alphaConn2 = crypto.randomUUID();
    const alphaRevokedConn = crypto.randomUUID();
    const archivedConn = crypto.randomUUID();
    const cloneConn = crypto.randomUUID();

    const insertConn = db.prepare(
      'INSERT INTO connectors (id, agent_id, project_allowlist_json, entry_type, capabilities_json, harness_name, last_seen_at, revoked_at) '
      + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?)',
    );
    // Note: EF Core NullableUtcTimestampConverter parses strict yyyy-MM-ddTHH:mm:ss.fffZ UTC strings
    insertConn.run(alphaConn1, alphaId, '[]', 'cli', '[]', 'claude', '2026-02-01T09:50:00.000Z', null);
    insertConn.run(alphaConn2, alphaId, '[]', 'cli', '[]', 'codex', '2026-02-01T09:58:30.500Z', null);
    insertConn.run(alphaRevokedConn, alphaId, '[]', 'cli', '[]', 'revoked-cli', '2026-02-01T09:59:59.000Z', '2026-02-01T09:59:59.000Z');
    insertConn.run(archivedConn, archivedId, '[]', 'cli', '[]', 'gemini', '2026-02-01T08:00:00.000Z', null);
    insertConn.run(cloneConn, cloneId, '[]', 'cli', '[]', 'codex', '2026-02-01T09:59:00.000Z', null);

    const insertLease = db.prepare(
      'INSERT INTO receiver_leases (connector_id, installation_id, receiver_instance_id, instance_started_at, max_seq, lease_expires_at, updated_at) '
      + 'VALUES (?, ?, ?, ?, ?, ?, ?)',
    );
    insertLease.run(alphaConn2, crypto.randomUUID(), crypto.randomUUID(), '2026-02-01T09:00:00.000Z', 5, '2026-02-01T10:05:00.000Z', '2026-02-01T09:55:00.000Z');
    insertLease.run(alphaConn1, crypto.randomUUID(), crypto.randomUUID(), '2026-02-01T09:00:00.000Z', 2, '2026-02-01T09:59:59.000Z', '2026-02-01T09:50:00.000Z');
    insertLease.run(archivedConn, crypto.randomUUID(), crypto.randomUUID(), '2026-02-01T08:00:00.000Z', 1, '2026-02-01T12:00:00.000Z', '2026-02-01T08:00:00.000Z');

    const insertCost = db.prepare(
      'INSERT INTO receiver_cost_scopes (connector_id, scope_id, agent_id, revision, estimate_json, updated_at) VALUES (?, ?, ?, ?, ?, ?)',
    );
    insertCost.run(
      alphaConn1,
      '1'.repeat(64),
      alphaId,
      1,
      JSON.stringify({
        amounts: [
          { currency: 'USD', amount: '1.000000000004' },
          { currency: 'CNY', amount: '2.5' },
        ],
        quality: 'estimated',
        completeness: 'partial',
        source: 'receiver.configured_prices',
      }),
      '2026-02-01T09:40:00.000Z',
    );
    insertCost.run(
      alphaConn2,
      '2'.repeat(64),
      alphaId,
      2,
      JSON.stringify({
        amounts: [
          { currency: 'USD', amount: '0.999999999997' },
          { currency: 'EUR', amount: '10' },
        ],
        quality: 'estimated',
        completeness: 'partial',
        source: 'receiver.configured_prices',
      }),
      '2026-02-01T09:55:00.000Z',
    );
    insertCost.run(
      archivedConn,
      '3'.repeat(64),
      archivedId,
      1,
      JSON.stringify({
        amounts: [{ currency: 'USD', amount: '7.25' }],
        quality: 'estimated',
        completeness: 'partial',
        source: 'receiver.configured_prices',
      }),
      '2026-02-01T08:00:00.000Z',
    );

    const insertQuota = db.prepare(
      'INSERT INTO receiver_quota_states (connector_id, agent_id, observed_at, snapshot_json, received_at) VALUES (?, ?, ?, ?, ?)',
    );
    insertQuota.run(
      alphaConn1,
      alphaId,
      '2026-02-01T09:50:00.000Z',
      JSON.stringify({
        observed_at: '2026-02-01T09:50:00.000Z',
        plan: 'Pro',
        stale_after_seconds: 600,
        meters: [
          {
            id: 'five_hours',
            label: '5h Window',
            kind: 'window',
            unit: 'percent',
            remaining: null,
            quality: 'reported',
            label_key: 'five_hours',
          },
        ],
      }),
      '2026-02-01T09:51:00.000Z',
    );
    insertQuota.run(
      alphaConn2,
      alphaId,
      '2026-02-01T09:55:00.000Z',
      JSON.stringify({
        observed_at: '2026-02-01T09:55:00.000Z',
        meters: [
          {
            id: 'credits_m',
            label: 'Credits',
            kind: 'credits',
            unit: 'credits',
            unit_label: '点',
            remaining: '42.5',
            limit: '100',
            resets_at: '2026-02-02T00:00:00.000Z',
            window_seconds: 86400,
            level: 'normal',
            quality: 'estimated',
            observed_at: '2026-02-01T09:54:00.000Z',
            label_key: 'credits',
            label_subject: 'GLM',
          },
        ],
        error: { code: 'unavailable', at: '2026-02-01T09:55:00.000Z' },
      }),
      '2026-02-01T09:56:00.000Z',
    );
    insertQuota.run(
      alphaRevokedConn,
      alphaId,
      '2026-02-01T09:59:00.000Z',
      JSON.stringify({
        observed_at: '2026-02-01T09:59:00.000Z',
        meters: [{ id: 'revoked_m', label: 'Revoked', kind: 'other', unit: 'requests', remaining: '0', quality: 'reported' }],
      }),
      '2026-02-01T09:59:10.000Z',
    );
    insertQuota.run(
      archivedConn,
      archivedId,
      '2026-02-01T08:00:00.000Z',
      JSON.stringify({
        observed_at: '2026-02-01T08:00:00.000Z',
        meters: [{ id: 'ignored', label: 'Ignored', kind: 'other', unit: 'requests', remaining: '99', quality: 'reported' }],
      }),
      '2026-02-01T08:01:00.000Z',
    );

    // Clone project + friend_clones row
    const projectId = crypto.randomUUID();
    const branchId = crypto.randomUUID();
    const mid1 = crypto.randomUUID();
    const mid2 = crypto.randomUUID();
    db.prepare(
      'INSERT INTO projects (id, team_id, name, conversation_kind, dispatch_paused, execution_approval, review_policy, version, created_at, active_branch_id, branch_revision) '
      + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
    ).run(projectId, teamId, 'Parity Group', 'group', 0, 'not_required', 'flexible', 1, '2026-01-01T00:00:00.000Z', branchId, 0);
    db.prepare(
      'INSERT INTO friend_clones (agent_id, team_id, project_id, branch_id, source_agent_id, source_connector_id, source_membership_id, clone_connector_id, clone_membership_id, created_by_membership_id, created_by_agent_id, created_at, start_state, start_detail, launch_expires_at) '
      + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
    ).run(cloneId, teamId, projectId, branchId, alphaId, alphaConn2, mid1, cloneConn, mid2, mid1, alphaId, '2026-02-01T09:00:00.000Z', 'ready', 'ok', '2026-02-01T12:00:00.000Z');

    return { teamId, alphaId, archivedId, lowerAlphaId, cloneId };
  } finally {
    db.close();
  }
}

const MAX_READY_SCAN_CHARS = 8192;

function normalizeComparableEnvelope(envelope) {
  if (!envelope || typeof envelope !== 'object' || !envelope.error) return envelope;
  return {
    ...envelope,
    request_id: '<REQUEST_ID>',
  };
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

test('parity host readiness diagnostics omit raw stderr and retain phase, exit code, and category', async () => {
  const secretMarker = 'SYNTHETIC_SECRET_STDERR_MARKER';

  const earlyProc = spawn(
    process.execPath,
    ['-e', `process.stderr.write(${JSON.stringify(secretMarker)}); process.exit(17);`],
    { stdio: ['pipe', 'pipe', 'pipe'] },
  );
  await assert.rejects(
    () => waitForParityServerReady(earlyProc, { timeoutMs: 5_000, phase: 'serve-ready' }),
    (err) => err.phase === 'serve-ready'
      && err.category === 'EXITED_EARLY'
      && err.exitCode === 17
      && err.message.includes('phase=serve-ready')
      && err.message.includes('category=EXITED_EARLY')
      && err.message.includes('exit=17')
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

test('live C# IAdminService & /desktop/v1/rpc/admin match Node team-agents slice', async (t) => {
  if (!detectDotnet10Support()) {
    t.skip('dotnet 10 SDK unavailable in this environment');
    return;
  }

  const rootDir = fs.mkdtempSync(path.join(os.tmpdir(), 'hub-team-agents-parity-'));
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
    // Compile once on a single MSBuild node with isolated artifacts directory in os.tmpdir()
    // so concurrent `node --test` files are not starved for CPU.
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

    // Open same C#-initialized & seeded SQLite database through Node WorkerStorageRuntime
    const nowMs = Date.parse(FIXED_NOW_ISO);
    storageRuntime = new WorkerStorageRuntime({
      dataDir,
      tenantId: crypto.randomUUID(),
      acquireLock: hostSecuritySupported,
      ...(hostSecuritySupported ? {} : { windowsBackendAvailable: false }),
      backupBeforeUpgrade: false,
    });
    await storageRuntime.start();

    const nodeService = createTeamAgentsQueryService({
      storage: storageRuntime,
      clock: { utcNowMs: () => nowMs },
    });
    const nodeDispatcher = createDesktopRpcDispatcher({
      handlers: createTeamAgentsDesktopHandlers({ service: nodeService }),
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
      () => nodeService.getTeamAgents(seeded.teamId, { principal: nodeConnector }),
      (err) => err.code === directOutput.non_admin.code && err.message === directOutput.non_admin.message,
    );
    const nodeDirectAdmin = await nodeService.getTeamAgents(seeded.teamId, {
      principal: createAdminPrincipal({ principalId: 'parity-admin' }),
    });
    assert.deepStrictEqual(nodeDirectAdmin, directOutput.direct_admin);

    // 2. HTTP /desktop/v1/rpc/admin parity (legacy headers vs ReceiverDisplayMetadata: 1)
    const legacyHeaders = {
      authorization: `Bearer ${DESKTOP_TOKEN}`,
      [DESKTOP_PROTOCOL.headers.version]: DESKTOP_PROTOCOL.version,
    };
    const modernHeaders = {
      ...legacyHeaders,
      [DESKTOP_PROTOCOL.headers.receiverDisplayMetadata]: DESKTOP_PROTOCOL.version,
    };

    const callBody = { method: 'GetTeamAgentsAsync(System.Guid)', arguments: [seeded.teamId] };
    const [csLegacy, nodeLegacy] = await Promise.all([
      httpRequestJson(`${csBaseUrl}/desktop/v1/rpc/admin`, { headers: legacyHeaders, body: callBody }),
      httpRequestJson(`${nodeBaseUrl}/desktop/v1/rpc/admin`, { headers: legacyHeaders, body: callBody }),
    ]);
    assert.equal(nodeLegacy.status, csLegacy.status);
    assert.equal(csLegacy.status, 200);
    assert.deepStrictEqual(
      nodeLegacy.body.agents.map((a) => a.name),
      ['Alpha', 'Zed', 'alpha', 'Ａ-test', '😀-test'],
    );
    assert.deepStrictEqual(nodeLegacy.body, csLegacy.body);

    const [csModern, nodeModern] = await Promise.all([
      httpRequestJson(`${csBaseUrl}/desktop/v1/rpc/admin`, { headers: modernHeaders, body: callBody }),
      httpRequestJson(`${nodeBaseUrl}/desktop/v1/rpc/admin`, { headers: modernHeaders, body: callBody }),
    ]);
    assert.equal(nodeModern.status, csModern.status);
    assert.equal(csModern.status, 200);
    assert.deepStrictEqual(nodeModern.body, csModern.body);
    assert.equal(nodeModern.body.agents[0].quota.sources[0].snapshot.meters[0].label_key, 'credits');
    assert.equal(Object.hasOwn(nodeLegacy.body.agents[0].quota.sources[0].snapshot.meters[0], 'label_key'), false);

    // 3. Error parity: missing team (404), Guid.Empty (404), invalid Guid string (422)
    for (const badBody of [
      { method: 'GetTeamAgentsAsync(System.Guid)', arguments: [crypto.randomUUID()] },
      { method: 'GetTeamAgentsAsync(System.Guid)', arguments: [EMPTY_GUID] },
      { method: 'GetTeamAgentsAsync(System.Guid)', arguments: ['not-a-guid'] },
    ]) {
      const [csErr, nodeErr] = await Promise.all([
        httpRequestJson(`${csBaseUrl}/desktop/v1/rpc/admin`, { headers: modernHeaders, body: badBody }),
        httpRequestJson(`${nodeBaseUrl}/desktop/v1/rpc/admin`, { headers: modernHeaders, body: badBody }),
      ]);
      assert.equal(nodeErr.status, csErr.status);
      assert.equal(nodeErr.body.error.code, csErr.body.error.code);
      assert.equal(nodeErr.body.error.retryable, csErr.body.error.retryable);
      if (csErr.status === 422) {
        assert.deepStrictEqual(
          normalizeComparableEnvelope({ error: { code: nodeErr.body.error.code } }),
          normalizeComparableEnvelope({ error: { code: csErr.body.error.code } }),
        );
      }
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
