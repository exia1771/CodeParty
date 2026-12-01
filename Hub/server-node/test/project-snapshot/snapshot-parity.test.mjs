/**
 * Live C# <-> Node same-DB parity tests for `IQueryService.GetSnapshotAsync(System.Guid)`
 * across direct `IQueryService` (admin & non-admin connector) and `/desktop/v1/rpc/queries`
 * with WPF capability headers.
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
import { RawJsonNumber, stringifyJsonPreservingRawNumbers } from '../../src/contracts/json.mjs';
import { createDesktopHttpAdapter, createDesktopSessionRegistry } from '../../src/desktop/http/index.mjs';
import { createDesktopRpcDispatcher } from '../../src/desktop/rpc/index.mjs';
import {
  createEmptyUsageSummary,
  createSnapshotDesktopHandlers,
  createSnapshotQueryService,
} from '../../src/queries/snapshot/index.mjs';
import { WorkerStorageRuntime } from '../../src/storage/runtime/index.mjs';
import { resolveSecurityBackend } from '../../src/tenant/index.mjs';
import {
  seedAgent,
  seedAttachment,
  seedConnector,
  seedConversationBranch,
  seedEvent,
  seedMessage,
  seedProject,
  seedProjectMember,
  seedTask,
  seedTeam,
  seedTeamRole,
} from './helpers.mjs';

const HERE = path.dirname(fileURLToPath(import.meta.url));
const SERVER_ROOT = path.resolve(HERE, '../../../server');
const TRANSPORTS_CSPROJ = path.join(SERVER_ROOT, 'HarnessHub.Transports', 'HarnessHub.Transports.csproj');
const RUNTIME_MODULE_PATH = path.resolve(HERE, '../../src/queries/snapshot/runtime/index.mjs');
const DOTNET_BIN = process.env.HARNESSHUB_PARITY_DOTNET || 'dotnet';
const DESKTOP_TOKEN = 'snapshot-parity-desktop-token-0123456789abcdef0123456789abcdef';
const FIXED_NOW_ISO = '2026-03-10T12:00:00.000Z';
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

function createParityFailure({ stage, category, exitCode = null, signal = null, callId = null, codes = [] }) {
  const err = new Error(
    `[snapshot-parity] stage=${stage} category=${category}`
    + `${callId ? ` call=${callId}` : ''}`
    + `${exitCode !== null ? ` exit=${exitCode}` : ''}`
    + `${signal ? ` signal=${signal}` : ''}`
    + `${codes.length > 0 ? ` codes=${codes.join(',')}` : ''}`,
  );
  err.stage = stage;
  err.category = category;
  err.exitCode = exitCode;
  err.signal = signal;
  err.callId = callId;
  err.codes = codes;
  return err;
}

function extractDotnetDiagnosticCodes(stdout, stderr) {
  const combined = `${stdout ?? ''}\n${stderr ?? ''}`;
  const matches = combined.match(/\b(?:NU|NETSDK|MSB|CS)\d{3,5}\b/g) ?? [];
  return [...new Set(matches)].slice(0, 12);
}

function runDotnetStage(stage, args, timeoutMs) {
  let result;
  try {
    result = execFileSync(DOTNET_BIN, args, {
      encoding: 'utf8',
      stdio: ['ignore', 'pipe', 'pipe'],
      timeout: timeoutMs,
      maxBuffer: 16 * 1024 * 1024,
    });
  } catch (err) {
    throw createParityFailure({
      stage,
      category: err.code === 'ETIMEDOUT' ? 'TIMEOUT' : 'DOTNET_STAGE_FAILED',
      exitCode: typeof err.status === 'number' ? err.status : null,
      signal: err.signal ?? null,
      codes: extractDotnetDiagnosticCodes(err.stdout, err.stderr),
    });
  }
  return result;
}

function buildCSharpRunnerFiles(projectDir) {
  fs.writeFileSync(
    path.join(projectDir, 'SnapshotParityRunner.csproj'),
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
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Security;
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
    Console.Error.WriteLine("Usage: SnapshotParityRunner <init|serve|direct> <dataDir> [fixedNowIso]");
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

if (mode == "direct")
{
    var queries = app.Services.GetRequiredService<IQueryService>();
    var accessor = app.Services.GetRequiredService<IPrincipalAccessor>();
    var reqText = await Console.In.ReadToEndAsync();
    using var doc = JsonDocument.Parse(reqText);
    var results = new List<object>();

    foreach (var call in doc.RootElement.EnumerateArray())
    {
        var callId = call.GetProperty("id").GetString()!;
        var projectId = Guid.Parse(call.GetProperty("project_id").GetString()!);
        var principal = BuildPrincipal(call.GetProperty("principal"));
        using var scope = accessor.Push(principal);
        try
        {
            var payload = await queries.GetSnapshotAsync(projectId, CancellationToken.None);
            results.Add(new
            {
                id = callId,
                status = 200,
                error_code = (string?)null,
                body = JsonSerializer.SerializeToElement(payload, HarnessJson.Options)
            });
        }
        catch (BusinessException ex)
        {
            results.Add(new
            {
                id = callId,
                status = BusinessErrorStatus.GetHttpStatus(ex.Code),
                error_code = ex.Code,
                body = JsonSerializer.SerializeToElement(new
                {
                    error = new { code = ex.Code, message = ex.Message, retryable = ex.Retryable }
                }, HarnessJson.Options)
            });
        }
    }

    Console.WriteLine(JsonSerializer.Serialize(results, HarnessJson.Options));
    return 0;
}

await app.StartAsync();
try
{
    var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;
    Console.WriteLine("LISTENING " + addresses.First());
    Console.Out.Flush();
    await Console.In.ReadLineAsync();
}
finally
{
    await app.StopAsync();
}

return 0;

static ExecutionPrincipal BuildPrincipal(JsonElement spec)
{
    var kind = spec.GetProperty("kind").GetString();
    if (kind == "admin")
    {
        return new ExecutionPrincipal(
            spec.GetProperty("principal_id").GetString() ?? "parity-admin",
            PrincipalKind.UserAdmin,
            null, null, null, null,
            new HashSet<Guid>(),
            new HashSet<string>(PermissionNames.All, StringComparer.Ordinal));
    }

    var allowed = new HashSet<Guid>();
    if (spec.TryGetProperty("allowed_project_ids", out var allowArr))
    {
        foreach (var item in allowArr.EnumerateArray())
            allowed.Add(Guid.Parse(item.GetString()!));
    }
    Guid? teamGuid = spec.TryGetProperty("team_id", out var t) && t.ValueKind == JsonValueKind.String ? Guid.Parse(t.GetString()!) : null;
    Guid? agentGuid = spec.TryGetProperty("agent_id", out var a) && a.ValueKind == JsonValueKind.String ? Guid.Parse(a.GetString()!) : null;
    Guid? connGuid = spec.TryGetProperty("connector_id", out var c) && c.ValueKind == JsonValueKind.String ? Guid.Parse(c.GetString()!) : null;
    return new ExecutionPrincipal(
        spec.GetProperty("principal_id").GetString() ?? "connector-1",
        PrincipalKind.Connector,
        teamGuid,
        agentGuid,
        connGuid,
        null,
        allowed,
        new HashSet<string>(StringComparer.Ordinal));
}

file sealed class FixedClock(DateTimeOffset utcNow) : IClock
{
    public DateTimeOffset UtcNow { get; } = utcNow;
}
`,
    'utf8',
  );
}

function waitForReady(proc, { timeoutMs = 30_000 } = {}) {
  return new Promise((resolve, reject) => {
    let settled = false;
    let buf = '';
    const cleanup = () => {
      proc.stdout?.off('data', onData);
      proc.off('error', onErr);
      proc.off('exit', onExit);
    };
    const fail = (err) => {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      cleanup();
      reject(err);
    };
    const onData = (chunk) => {
      buf += chunk.toString('utf8');
      const match = /^LISTENING (http:\/\/[^\r\n]+)/m.exec(buf);
      if (match) {
        settled = true;
        clearTimeout(timer);
        cleanup();
        resolve(match[1].trim());
      }
    };
    const onErr = () => fail(createParityFailure({ stage: 'serve', category: 'SPAWN_ERROR' }));
    const onExit = (code, signal) => fail(createParityFailure({ stage: 'serve', category: 'EXITED_EARLY', exitCode: code, signal }));
    const timer = setTimeout(() => fail(createParityFailure({ stage: 'serve', category: 'TIMEOUT' })), timeoutMs);
    proc.stderr?.resume();
    proc.stdout?.on('data', onData);
    proc.on('error', onErr);
    proc.on('exit', onExit);
  });
}

async function postRaw(urlString, { headers = {}, body }) {
  const url = new URL(urlString);
  const payload = JSON.stringify(body);
  return new Promise((resolve, reject) => {
    const req = http.request(
      {
        host: url.hostname,
        port: Number(url.port),
        path: url.pathname,
        method: 'POST',
        headers: {
          connection: 'close',
          'content-type': 'application/json',
          'content-length': Buffer.byteLength(payload),
          ...headers,
        },
      },
      (res) => {
        const chunks = [];
        res.on('data', (c) => chunks.push(c));
        res.on('end', () => {
          const rawText = Buffer.concat(chunks).toString('utf8');
          resolve({ status: res.statusCode, rawText, body: rawText ? JSON.parse(rawText) : null });
        });
      },
    );
    req.on('error', reject);
    req.write(payload);
    req.end();
  });
}

function collectJsonDiffs(csVal, ndVal, currentPath = '$', diffs = []) {
  if (Object.is(csVal, ndVal)) return diffs;
  if (csVal === null || ndVal === null || typeof csVal !== typeof ndVal) {
    diffs.push({ path: currentPath, kind: 'type_or_null_mismatch', csType: typeof csVal, ndType: typeof ndVal });
    return diffs;
  }
  if (Array.isArray(csVal) || Array.isArray(ndVal)) {
    if (!Array.isArray(csVal) || !Array.isArray(ndVal)) {
      diffs.push({ path: currentPath, kind: 'array_mismatch' });
      return diffs;
    }
    if (csVal.length !== ndVal.length) {
      diffs.push({ path: `${currentPath}.length`, kind: 'array_length', cs: csVal.length, nd: ndVal.length });
    }
    const max = Math.max(csVal.length, ndVal.length);
    for (let i = 0; i < max; i += 1) {
      if (i < csVal.length && i < ndVal.length) {
        collectJsonDiffs(csVal[i], ndVal[i], `${currentPath}[${i}]`, diffs);
      }
    }
    return diffs;
  }
  if (typeof csVal === 'object') {
    const csKeys = Object.keys(csVal).sort();
    const ndKeys = Object.keys(ndVal).sort();
    const csSet = new Set(csKeys);
    const ndSet = new Set(ndKeys);
    for (const k of csKeys) {
      if (!ndSet.has(k)) diffs.push({ path: `${currentPath}.${k}`, kind: 'missing_in_node' });
    }
    for (const k of ndKeys) {
      if (!csSet.has(k)) diffs.push({ path: `${currentPath}.${k}`, kind: 'extra_in_node' });
    }
    for (const k of csKeys) {
      if (ndSet.has(k)) collectJsonDiffs(csVal[k], ndVal[k], `${currentPath}.${k}`, diffs);
    }
    return diffs;
  }
  diffs.push({ path: currentPath, kind: 'value_mismatch' });
  return diffs;
}

function seedRichParityDb(dbPath) {
  const db = new DatabaseSync(dbPath);
  try {
    db.exec('PRAGMA foreign_keys = ON;');
    const teamId = seedTeam(db, { name: 'Parity Team', user_call_name: 'Exia' });
    seedTeamRole(db, { team_id: teamId, role_key: 'engineer', display_name: '工程师' });

    const alphaId = seedAgent(db, { team_id: teamId, name: 'Alpha', role: 'engineer', show_thoughts: 0 });
    const betaId = seedAgent(db, { team_id: teamId, name: 'Beta', role: 'reviewer', show_thoughts: 1 });
    const cloneId = seedAgent(db, { team_id: teamId, name: 'Alpha-clone', role: 'engineer' });

    const connAlpha = seedConnector(db, { agent_id: alphaId, harness_name: 'codex', last_seen_at: '2026-03-10T11:55:00.000Z' });
    const connClone = seedConnector(db, { agent_id: cloneId, harness_name: 'codex', last_seen_at: '2026-03-10T11:54:00.000Z' });

    const groupId = seedProject(db, {
      team_id: teamId,
      name: 'Parity Group',
      repository: '/work/repo',
      receivers_locked: 1,
      task_history: 'Branch 1 history',
    });
    const b1 = seedConversationBranch(db, { branch_id: crypto.randomUUID(), project_id: groupId, ordinal: 1, title: '主分支' });
    const b2 = seedConversationBranch(db, { branch_id: crypto.randomUUID(), project_id: groupId, ordinal: 2, title: 'Branch 2' });
    const bDel = seedConversationBranch(db, { branch_id: crypto.randomUUID(), project_id: groupId, ordinal: 3, title: 'Deleted', deleted_at: '2026-03-10T02:00:00.000Z' });
    db.prepare('UPDATE projects SET active_branch_id = ?, branch_revision = 2 WHERE id = ?').run(b2, groupId);

    const reqId = crypto.randomUUID();
    const midAlpha = seedProjectMember(db, {
      project_id: groupId,
      agent_id: alphaId,
      participation_connector_id: connAlpha,
      requested_workspace: '/work/alpha-repo',
      session_generation: 2,
      session_request_id: reqId,
      session_branch_id: b2,
      workspace_receipt_json: JSON.stringify({
        state: 'ready',
        effective_workspace: '/work/alpha-repo',
        generation: 2,
        request_id: reqId,
        host_name: 'dev-box',
        path_kind: 'posix',
      }),
    });
    seedProjectMember(db, { project_id: groupId, agent_id: betaId });
    const midClone = seedProjectMember(db, {
      project_id: groupId,
      agent_id: cloneId,
      participation_connector_id: connClone,
      scope_branch_id: b2,
    });

    db.prepare(
      'INSERT INTO participation_receipts (id, project_id, agent_id, membership_id, connector_id, state, context_version, updated_at) VALUES (?, ?, ?, ?, ?, ?, ?, ?)',
    ).run(crypto.randomUUID(), groupId, alphaId, midAlpha, connAlpha, 'ready', 'proj:1;evt:10;br:2', '2026-03-10T11:00:00.000Z');

    db.prepare(
      'INSERT INTO friend_clones (agent_id, team_id, project_id, branch_id, source_agent_id, source_connector_id, source_membership_id, clone_connector_id, clone_membership_id, created_by_membership_id, created_by_agent_id, created_at, start_state, start_detail, launch_expires_at) '
      + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
    ).run(cloneId, teamId, groupId, b2, alphaId, connAlpha, midAlpha, connClone, midClone, midAlpha, alphaId, '2026-03-10T09:00:00.000Z', 'started', 'ok', '2026-03-10T13:00:00.000Z');
    db.prepare(
      'INSERT INTO receiver_runtime_snapshots (project_id, membership_id, branch_id, connector_id, generation, session_key, observed_at, runtime_json) VALUES (?, ?, ?, ?, ?, ?, ?, ?)',
    ).run(
      groupId,
      midAlpha,
      b2,
      connAlpha,
      2,
      reqId.replaceAll('-', ''),
      '2026-03-10T11:55:00.000Z',
      JSON.stringify({
        observed_at: '2026-03-10T11:55:00.000Z',
        model: { provider: 'openai', id: 'gpt-5', display_name: 'GPT-5', basis: 'effective', source: 'reported' },
      }),
    );
    db.prepare(
      'INSERT INTO receiver_leases (connector_id, installation_id, receiver_instance_id, instance_started_at, max_seq, lease_expires_at, updated_at) VALUES (?, ?, ?, ?, ?, ?, ?)',
    ).run(connAlpha, crypto.randomUUID(), crypto.randomUUID(), '2026-03-10T09:00:00.000Z', 1, '2026-03-10T12:15:00.000Z', '2026-03-10T11:55:00.000Z');
    db.prepare(
      'INSERT INTO receiver_quota_states (connector_id, agent_id, observed_at, snapshot_json, received_at) VALUES (?, ?, ?, ?, ?)',
    ).run(connAlpha, alphaId, '2026-03-10T11:50:00.000Z', JSON.stringify({ observed_at: '2026-03-10T11:50:00.000Z', meters: [{ id: 'daily', label: 'Daily', kind: 'window', unit: 'requests', remaining: '50', quality: 'reported', label_key: 'q.daily', label_subject: 'Codex' }] }), '2026-03-10T11:50:01.000Z');
    db.prepare(
      'INSERT INTO receiver_cost_scopes (connector_id, scope_id, agent_id, revision, estimate_json, updated_at) VALUES (?, ?, ?, ?, ?, ?)',
    ).run(
      connAlpha,
      'a'.repeat(64),
      alphaId,
      1,
      JSON.stringify({
        amounts: [{ currency: 'USD', amount: '2.500000000000' }],
        quality: 'estimated',
        completeness: 'partial',
        source: 'receiver.configured_prices',
      }),
      '2026-03-10T11:55:00.000Z',
    );

    // 53 root messages on b2 + clear first one -> 52 visible -> latest 50
    const rootMsgIds = [];
    for (let i = 0; i < 53; i += 1) {
      const id = seedMessage(db, {
        project_id: groupId,
        branch_id: b2,
        author_agent_id: i % 2 === 0 ? alphaId : null,
        author_connector_name: i === 52 ? 'Workstation-A' : null,
        extension_mentions_json: i === 52
          ? JSON.stringify([{
              kind: 'skill',
              id: '22222222-2222-4222-8222-222222222222',
              version: 1,
              definition_version: 'b'.repeat(64),
              extension_id: 'lint',
              display_name: 'Lint Check',
            }])
          : null,
        body: `msg-${i}`,
        created_at: `2026-03-10T10:00:${String(i).padStart(2, '0')}.000Z`,
      });
      rootMsgIds.push(id);
      seedEvent(db, { project_id: groupId, type: 'message.created', entity_id: id, created_at: `2026-03-10T10:00:${String(i).padStart(2, '0')}.000Z` });
    }
    const firstSeq = db.prepare('SELECT seq FROM events WHERE entity_id = ?').get(rootMsgIds[0]).seq;
    db.prepare('UPDATE conversation_branches SET history_cleared_after_seq = ? WHERE branch_id = ?').run(firstSeq, b2);
    // Same-millisecond tie-break pair (signed-negative 0x80000000 vs positive 0x70000000) to verify SQL ordering parity
    for (const tieId of ['70000000-0000-4000-8000-000000000001', '80000000-0000-4000-8000-000000000001']) {
      seedMessage(db, { project_id: groupId, branch_id: b2, id: tieId, author_agent_id: alphaId, body: `tie-${tieId}`, created_at: '2026-03-10T10:00:51.500Z' });
      seedEvent(db, { project_id: groupId, type: 'message.created', entity_id: tieId, created_at: '2026-03-10T10:00:51.500Z' });
    }
    const replyId = seedMessage(db, { project_id: groupId, branch_id: b2, parent_message_id: rootMsgIds[52], reply_to_message_id: rootMsgIds[52], author_agent_id: betaId, body: 'reply', created_at: '2026-03-10T10:02:00.000Z' });
    seedEvent(db, { project_id: groupId, type: 'message.created', entity_id: replyId, created_at: '2026-03-10T10:02:00.000Z' });
    seedMessage(db, { project_id: groupId, branch_id: b1, body: 'b1-only', created_at: '2026-03-10T11:00:00.000Z' });
    seedMessage(db, { project_id: groupId, branch_id: bDel, body: 'del-only', created_at: '2026-03-10T11:01:00.000Z' });
    seedAttachment(db, { message_id: rootMsgIds[52], kind: 'image', name: 'p.png', media_type: 'image/png', byte_size: '9007199254740995', width: 100, height: 50, ordinal: 0 });
    seedEvent(db, { seq: 9007199254740993n, project_id: groupId, entity_id: groupId, created_at: '2026-03-10T11:59:00.000Z' });

    const rTask = seedTask(db, { id: '70000000-0000-4000-8000-000000000011', project_id: groupId, title: 'Group Root', owner_agent_id: alphaId, state: 'Ready', created_at: '2026-03-10T01:00:00.000Z' });
    seedTask(db, { id: '80000000-0000-4000-8000-000000000011', project_id: groupId, title: 'Group Root Tie', owner_agent_id: alphaId, state: 'Blocked', blocking_reason: 'waiting parity', created_at: '2026-03-10T01:00:00.000Z' });
    seedTask(db, { project_id: groupId, parent_task_id: rTask, root_task_id: rTask, title: 'Group Sub', state: 'Pending', created_at: '2026-03-10T01:05:00.000Z' });

    const childTaskProj = crypto.randomUUID();
    const childRoot = crypto.randomUUID();
    seedProject(db, {
      id: childTaskProj,
      team_id: teamId,
      name: 'Child Scope',
      conversation_kind: 'task',
      group_project_id: groupId,
      root_task_id: childRoot,
      task_archived_at: '2026-03-10T08:00:00.000Z',
      active_branch_id: crypto.randomUUID(),
    });
    seedProjectMember(db, { project_id: childTaskProj, agent_id: alphaId, participation_connector_id: connAlpha });
    seedTask(db, { id: childRoot, project_id: childTaskProj, root_task_id: childRoot, title: 'Child Root', owner_agent_id: alphaId, state: 'Ready', created_at: '2026-03-10T02:00:00.000Z' });
    seedTask(db, { project_id: childTaskProj, parent_task_id: childRoot, root_task_id: childRoot, title: 'Child Sub', state: 'Ready', created_at: '2026-03-10T02:01:00.000Z' });

    // Direct + Empty + Archived Parent Task Conversation
    const directProj = seedProject(db, {
      team_id: teamId,
      name: 'Direct Beta',
      conversation_kind: 'direct',
      direct_agent_id: betaId,
      active_branch_id: crypto.randomUUID(),
    });
    const archivedGroup = seedProject(db, { team_id: teamId, name: 'Archived Group', archived_at: '2026-01-01T00:00:00.000Z' });
    const orphanTaskProj = seedProject(db, { team_id: teamId, name: 'Orphan Task', conversation_kind: 'task', group_project_id: archivedGroup });

    db.prepare('UPDATE connectors SET project_allowlist_json = ? WHERE id = ?').run(JSON.stringify([groupId, childTaskProj]), connAlpha);
    return { teamId, alphaId, connAlpha, groupId, childTaskProj, directProj, orphanTaskProj };
  } finally {
    db.close();
  }
}

test('live C# GetSnapshotAsync & /desktop/v1/rpc/queries match Node src/queries/snapshot across WPF headers and auth boundaries', async (t) => {
  if (!detectDotnet10Support()) {
    t.skip('dotnet 10 SDK unavailable in this environment');
    return;
  }

  const rootDir = fs.mkdtempSync(path.join(os.tmpdir(), 'hub-snapshot-parity-'));
  const runnerDir = path.join(rootDir, 'runner');
  const artifactsDir = path.join(rootDir, 'artifacts');
  const dataDir = path.join(rootDir, 'data');
  fs.mkdirSync(runnerDir, { recursive: true });
  fs.mkdirSync(artifactsDir, { recursive: true });
  fs.mkdirSync(dataDir, { recursive: true });

  buildCSharpRunnerFiles(runnerDir);

  let serverProc = null;
  let nodeHttp = null;
  let storage = null;

  try {
    runDotnetStage(
      'build',
      ['build', runnerDir, '--artifacts-path', artifactsDir, '-c', 'Release', '--nologo', '-m:1', '--disable-build-servers'],
      120_000,
    );
    const runArgs = ['run', '--project', runnerDir, '--no-build', '--artifacts-path', artifactsDir, '-c', 'Release', '--'];
    runDotnetStage('init', [...runArgs, 'init', dataDir, FIXED_NOW_ISO], 30_000);

    const seeded = seedRichParityDb(path.join(dataDir, 'harnesshub.db'));

    const hasMergedRuntime = fs.existsSync(RUNTIME_MODULE_PATH);
    // Launch C# HTTP Desktop server
    serverProc = spawn(DOTNET_BIN, [...runArgs, 'serve', dataDir, FIXED_NOW_ISO], { stdio: ['pipe', 'pipe', 'pipe'] });
    const csBaseUrl = await waitForReady(serverProc);

    const nowMs = Date.parse(FIXED_NOW_ISO);
    storage = new WorkerStorageRuntime({
      dataDir,
      tenantId: crypto.randomUUID(),
      acquireLock: hostSecuritySupported,
      ...(hostSecuritySupported ? {} : { windowsBackendAvailable: false }),
      backupBeforeUpgrade: false,
    });
    await storage.start();

    const nodeService = createSnapshotQueryService({
      storage,
      clock: { utcNowMs: () => nowMs },
      ...(hasMergedRuntime
        ? {}
        : {
          runtimeBuilder: (_db, { project }) => ({
            active_runs: [],
            usage: createEmptyUsageSummary(project.id),
            active_receiver_turns: [],
          }),
        }),
    });
    const dispatcher = createDesktopRpcDispatcher({ handlers: createSnapshotDesktopHandlers({ service: nodeService }) });
    const adapter = createDesktopHttpAdapter({
      dispatcher,
      sessions: createDesktopSessionRegistry(),
      authorize: () => ({ tenantId: '55555555-5555-5555-5555-555555555555', clientId: '11111111-1111-1111-1111-111111111111' }),
      getMeta: () => ({}),
      getApplicationInfo: () => ({}),
    });
    nodeHttp = http.createServer(adapter.handleRequest);
    await new Promise((resolve) => nodeHttp.listen(0, '127.0.0.1', resolve));
    const nodeBaseUrl = `http://127.0.0.1:${nodeHttp.address().port}`;

    // Compare HTTP Desktop RPC calls across header variants
    const rpcCases = [
      { id: 'rpc-group-full-wpf', projectId: seeded.groupId, headers: {
        [DESKTOP_PROTOCOL.headers.receiverGroupWorkflows]: '1',
        [DESKTOP_PROTOCOL.headers.unifiedExtensions]: '1',
        [DESKTOP_PROTOCOL.headers.conversationFeatures]: '1',
        [DESKTOP_PROTOCOL.headers.receiverDisplayMetadata]: '1',
        [DESKTOP_PROTOCOL.headers.messageReceipts]: '1',
        [DESKTOP_PROTOCOL.headers.historyCards]: '1',
      } },
      { id: 'rpc-group-legacy', projectId: seeded.groupId, headers: {} },
      { id: 'rpc-group-partial-wpf', projectId: seeded.groupId, headers: { [DESKTOP_PROTOCOL.headers.receiverGroupWorkflows]: '1' } },
      { id: 'rpc-child-task', projectId: seeded.childTaskProj, headers: { [DESKTOP_PROTOCOL.headers.conversationFeatures]: '1' } },
      { id: 'rpc-direct-empty', projectId: seeded.directProj, headers: {} },
      { id: 'rpc-orphan-task-404', projectId: seeded.orphanTaskProj, headers: {} },
    ];

    for (const c of rpcCases) {
      const commonHeaders = {
        authorization: `Bearer ${DESKTOP_TOKEN}`,
        [DESKTOP_PROTOCOL.headers.version]: DESKTOP_PROTOCOL.version,
        ...c.headers,
      };
      const [csRes, ndRes] = await Promise.all([
        postRaw(`${csBaseUrl}/desktop/v1/rpc/queries`, { headers: commonHeaders, body: { method: 'GetSnapshotAsync(System.Guid)', arguments: [c.projectId] } }),
        postRaw(`${nodeBaseUrl}/desktop/v1/rpc/queries`, { headers: commonHeaders, body: { method: 'GetSnapshotAsync(System.Guid)', arguments: [c.projectId] } }),
      ]);
      assert.equal(ndRes.status, csRes.status, `[${c.id}] HTTP status mismatch`);
      if (csRes.status >= 400) {
        assert.equal(ndRes.body?.error?.code, csRes.body?.error?.code, `[${c.id}] error code mismatch`);
      } else {
        if (c.id === 'rpc-group-full-wpf') {
          assert.ok(csRes.rawText.includes('"event_cursor":9007199254740993'));
          assert.ok(ndRes.rawText.includes('"event_cursor":9007199254740993'));
          assert.ok(csRes.rawText.includes('"byte_size":9007199254740995'));
          assert.ok(ndRes.rawText.includes('"byte_size":9007199254740995'));
        }
        const diffs = collectJsonDiffs(csRes.body, ndRes.body);
        assert.deepEqual(diffs, [], `[${c.id}] parity diffs (hasMergedRuntime=${hasMergedRuntime}): ${JSON.stringify(diffs.slice(0, 10))}`);
      }
    }

    // Stop C# HTTP server before running direct IQueryService principal parity check
    serverProc.stdin.end();
    await new Promise((resolve) => serverProc.once('exit', resolve));
    serverProc = null;

    const directCalls = [
      {
        id: 'direct-connector-group',
        project_id: seeded.groupId,
        principal: {
          kind: 'connector',
          principal_id: 'conn-alpha',
          team_id: seeded.teamId,
          agent_id: seeded.alphaId,
          connector_id: seeded.connAlpha,
          allowed_project_ids: [seeded.groupId, seeded.childTaskProj],
        },
      },
      {
        id: 'direct-connector-cross-tenant-404',
        project_id: seeded.directProj,
        principal: {
          kind: 'connector',
          principal_id: 'conn-alpha',
          team_id: seeded.teamId,
          agent_id: seeded.alphaId,
          connector_id: seeded.connAlpha,
          allowed_project_ids: [seeded.groupId],
        },
      },
    ];

    let csDirectStdout;
    try {
      csDirectStdout = execFileSync(DOTNET_BIN, [...runArgs, 'direct', dataDir, FIXED_NOW_ISO], {
        input: JSON.stringify(directCalls),
        encoding: 'utf8',
        stdio: ['pipe', 'pipe', 'pipe'],
        timeout: 30_000,
      });
    } catch (err) {
      throw createParityFailure({
        stage: 'direct',
        category: err.code === 'ETIMEDOUT' ? 'TIMEOUT' : 'DOTNET_STAGE_FAILED',
        exitCode: typeof err.status === 'number' ? err.status : null,
        signal: err.signal ?? null,
      });
    }
    const csDirectResults = JSON.parse(csDirectStdout);

    for (let i = 0; i < directCalls.length; i += 1) {
      const spec = directCalls[i];
      const csItem = csDirectResults[i];
      const principal = createExecutionPrincipal({
        principalId: spec.principal.principal_id,
        kind: PRINCIPAL_KIND.Connector,
        teamId: spec.principal.team_id,
        agentId: spec.principal.agent_id,
        connectorId: spec.principal.connector_id,
        allowedProjectIds: spec.principal.allowed_project_ids,
      });

      if (csItem.status >= 400) {
        await assert.rejects(
          () => nodeService.getSnapshot(spec.project_id, { principal }),
          (err) => err.code === csItem.error_code && err.httpStatus === csItem.status,
          `[${spec.id}] expected error parity ${csItem.error_code}/${csItem.status}`,
        );
      } else {
        const ndPayload = await nodeService.getSnapshot(spec.project_id, { principal });
        assert.ok(ndPayload.event_cursor instanceof RawJsonNumber);
        const ndWire = stringifyJsonPreservingRawNumbers(ndPayload);
        assert.ok(csDirectStdout.includes('"event_cursor":9007199254740993'));
        assert.ok(ndWire.includes('"event_cursor":9007199254740993'));
        assert.ok(csDirectStdout.includes('"byte_size":9007199254740995'));
        assert.ok(ndWire.includes('"byte_size":9007199254740995'));
        const diffs = collectJsonDiffs(csItem.body, JSON.parse(ndWire));
        assert.deepEqual(diffs, [], `[${spec.id}] direct principal parity diffs: ${JSON.stringify(diffs.slice(0, 10))}`);
      }
    }
  } finally {
    if (serverProc && serverProc.exitCode === null) {
      serverProc.kill('SIGKILL');
      await new Promise((resolve) => serverProc.once('exit', resolve));
    }
    if (nodeHttp) {
      nodeHttp.closeAllConnections?.();
      await new Promise((resolve) => nodeHttp.close(resolve));
    }
    if (storage) await storage.close();
    fs.rmSync(rootDir, { recursive: true, force: true });
  }
});
