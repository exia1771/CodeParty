/**
 * Snapshot runtime aggregates (`active_runs`, `usage`, `active_receiver_turns`).
 *
 * All functions accept the snapshot's already-open `DatabaseSync` and a single `nowMs`; they do
 * not open transactions, storage runtimes or listeners. `buildSnapshotRuntime` is the integration
 * entry and is async because active-receiver turns reuse the migrated members projection.
 */
import { inspectProjectQuerySchema } from '../../projects/schema.mjs';
import { buildActiveRunsInto, DEFAULT_TELEMETRY, readGuid } from './shared.mjs';
import { buildProjectUsageInto } from './usage.mjs';
import { buildActiveReceiverTurnsInto } from './receivers.mjs';

export { buildRunTree, DEFAULT_TELEMETRY } from './shared.mjs';
export { emptyProjectUsage } from './usage.mjs';
export { buildActiveReceiverTurns } from './receivers.mjs';

/**
 * @param {import('node:sqlite').DatabaseSync} db
 * @param {string} projectId
 * @param {number} nowMs
 * @param {{ staleSeconds?: number, unavailableSeconds?: number }} [telemetry]
 */
export function buildActiveRuns(db, projectId, nowMs, telemetry = DEFAULT_TELEMETRY) {
  return buildActiveRunsInto(db, inspectProjectQuerySchema(db), projectId, nowMs, telemetry);
}

/**
 * Project-scope usage for `GetSnapshotAsync` (`scope_id = projectId`, `activeOnly = false`).
 * @param {import('node:sqlite').DatabaseSync} db
 * @param {string} projectId
 * @param {number} nowMs
 */
export function buildProjectUsage(db, projectId, nowMs) {
  return buildProjectUsageInto(db, inspectProjectQuerySchema(db), projectId);
}

/**
 * @param {import('node:sqlite').DatabaseSync} db already-open read transaction
 * @param {{
 *   project: Record<string, unknown>,
 *   nowMs: number,
 *   principal: object,
 *   telemetry?: { staleSeconds?: number, unavailableSeconds?: number },
 *   env?: Record<string, unknown>,
 * }} options
 * @returns {Promise<{ active_runs: object[], usage: object, active_receiver_turns: object[] }>}
 */
export async function buildSnapshotRuntime(db, {
  project,
  nowMs,
  principal,
  telemetry = DEFAULT_TELEMETRY,
  env = {},
} = {}) {
  if (db === null || typeof db !== 'object' || typeof db.prepare !== 'function') {
    throw new TypeError('buildSnapshotRuntime requires the snapshot\'s open DatabaseSync.');
  }
  if (project === null || typeof project !== 'object') {
    throw new TypeError('buildSnapshotRuntime requires the loaded project row.');
  }
  if (!Number.isFinite(nowMs)) {
    throw new TypeError('buildSnapshotRuntime requires the snapshot clock (nowMs).');
  }
  const projectId = readGuid(project.id);
  if (projectId === null) {
    throw new TypeError('buildSnapshotRuntime requires a valid project.id.');
  }

  const schema = inspectProjectQuerySchema(db);
  const activeRuns = buildActiveRunsInto(db, schema, projectId, nowMs, telemetry);
  const usage = buildProjectUsageInto(db, schema, projectId);
  const activeReceiverTurns = await buildActiveReceiverTurnsInto(
    db,
    schema,
    project,
    nowMs,
    principal ?? {},
    env,
  );
  return {
    active_runs: activeRuns,
    usage,
    active_receiver_turns: activeReceiverTurns,
  };
}
