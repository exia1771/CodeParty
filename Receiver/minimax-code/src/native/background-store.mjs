import { open, realpath } from 'node:fs/promises';
import path from 'node:path';
import { BACKGROUND_LIMITS, backgroundOperation } from '../../../common/work-log.mjs';
import { openRuntimeDatabase } from '../context.mjs';

export const isTaskId = id => typeof id === 'string' && /^bg_[a-z0-9-]{1,253}$/i.test(id);

// Only inspect a child turn identified by the owner's native task record. Select
// display fields, never the assistant message, tool bodies or the helper prompt.
function childOperations(db, row, after) {
  if (!row.child || !row.childTurn) return [];
  const calls = db.prepare(`
    WITH recent AS (
      SELECT id, created_at_ms, data_json FROM local_runtime_message_rows
      WHERE session_id = ? AND turn_id = ? AND role = 'assistant' AND id >= ?
      ORDER BY id DESC LIMIT ?
    )
    SELECT recent.id AS rowId, created_at_ms AS at,
      call.value ->> '$.tool_call_id' AS id, call.value ->> '$.tool_name' AS tool,
      call.value ->> '$.tool_call_status' AS state,
      CASE WHEN json_valid(call.value ->> '$.tool_call_args')
        THEN (call.value ->> '$.tool_call_args') ->> '$.path' END AS path,
      CASE WHEN call.value ->> '$.tool_name' = 'bash' AND json_valid(call.value ->> '$.tool_call_args')
        THEN (call.value ->> '$.tool_call_args') ->> '$.description' END AS summary,
      CASE WHEN call.value ->> '$.tool_name' = 'bash' AND json_valid(call.value ->> '$.tool_call_result_data')
        THEN (call.value ->> '$.tool_call_result_data') ->> '$.details.execution.exitCode' END AS exitCode
    FROM recent, json_each(recent.data_json, '$.tool_calls') AS call
    WHERE json_valid(recent.data_json)
    ORDER BY recent.id DESC, call.key DESC LIMIT ?
  `).all(row.child, row.childTurn, after, BACKGROUND_LIMITS.operations, BACKGROUND_LIMITS.operations);
  return calls.reverse();
}

const fileKinds = new Map([['read', 'read'], ['edit', 'modified'], ['write', 'modified'],
  ['glob', 'search'], ['grep', 'search']]);
const operationStates = new Map([[1, 'running'], [2, 'completed'], [3, 'failed']]);

export function helperOperation(call) {
  const kind = fileKinds.get(call.tool);
  const tool = call.tool === 'bash' ? 'commandExecution' : call.tool;
  return backgroundOperation(call.id, tool, call.at, {
    status: operationStates.get(call.state) ?? 'unknown',
    summary: call.summary,
    files: kind && call.path ? [{ path: call.path, kind }] : undefined,
    exit_code: call.exitCode,
  });
}

// The successful helper's summary is separate from its transcript. Never use
// an output path supplied by an ACP tool, or follow links into other sessions.
async function helperSummary(home, id) {
  const file = path.join(home, 'background-tasks', id, 'summary.txt');
  let handle;
  try {
    if (path.relative(file, await realpath(file))) return null;
    handle = await open(file, 'r');
    const stat = await handle.stat();
    if (!stat.isFile() || stat.nlink !== 1) return null;
    const length = Math.min(stat.size, BACKGROUND_LIMITS.result * 4);
    const buffer = Buffer.alloc(length);
    const { bytesRead } = await handle.read(buffer, 0, length, stat.size - length);
    return { result: buffer.toString('utf8', 0, bytesRead), resultTruncated: stat.size > bytesRead };
  } catch {
    return null;
  } finally {
    await handle?.close().catch(() => {});
  }
}

function readTask(db, sessionId, job) {
  // Foreground helpers send their task_id only on completion. While the call
  // is live, correlate it by session, native call ID and the current turn.
  const match = job.id ? 'task_id = ?' : 'created_at_ms >= ?';
  const row = db.prepare(`
    SELECT task_id AS id, status, created_at_ms AS createdAt, ended_at_ms AS endedAt,
      record_json ->> '$.startedAt' AS startedAt,
      record_json ->> '$.metadata.childSessionId' AS child,
      record_json ->> '$.metadata.subTurnId' AS childTurn,
      record_json ->> '$.metadata.durationMs' AS durationMs,
      record_json ->> '$.metadata.bashDetails.execution.exitCode' AS exitCode,
      record_json ->> '$.metadata.bashDetails.output.omittedBytes' AS omitted,
      record_json ->> '$.metadata.bashDetails.processOutput.stdoutTruncated' AS stdoutTruncated,
      record_json ->> '$.metadata.bashDetails.processOutput.stderrTruncated' AS stderrTruncated,
      substr(record_json ->> '$.metadata.bashDetails.processOutput.stdout', -${BACKGROUND_LIMITS.result * 2}) AS stdout,
      substr(record_json ->> '$.metadata.bashDetails.processOutput.stderr', -${BACKGROUND_LIMITS.result * 2}) AS stderr
    FROM local_runtime_background_tasks
    WHERE owner_session_id = ? AND kind = ? AND is_deleted = 0 AND ${match}
      AND json_valid(record_json) AND record_json ->> '$.toolCallId' = ?
    ORDER BY created_at_ms DESC LIMIT 1
  `).get(sessionId, job.kind === 'command' ? 'bash' : 'subagent', job.id ?? job.turnStart, job.callId);
  if (!isTaskId(row?.id) || job.child && row.child && job.child !== row.child) return null;
  if (job.kind === 'subagent') {
    try { row.calls = childOperations(db, row, job.afterRow ?? 0); }
    catch { /* The native message schema can change independently of task status. */ }
  }
  return row;
}

/** Read only active native tasks. No database connection survives a polling pass. */
export async function readBackgroundTasks(home, sessionId, jobs) {
  const rows = new Map();
  let db;
  try {
    db = await openRuntimeDatabase(home);
    if (!db) return rows;
    for (const job of jobs) {
      const row = readTask(db, sessionId, job);
      if (row) rows.set(job, row);
    }
  } catch (error) {
    if (error.errcode === 5 || error.errcode === 6) return null; // SQLite busy/locked: keep observing.
    // Older or unavailable stores can still supply ACP task receipts.
  } finally {
    db?.close();
  }
  for (const [job, row] of rows) {
    if (job.kind === 'subagent' && row.status === 'succeeded') {
      row.summary = await helperSummary(home, row.id);
    }
  }
  return rows;
}
