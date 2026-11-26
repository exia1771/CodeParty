// Receiver-owned presentation metadata. Never accept a native result or message body.
import { backgroundOperationFiles } from '../../common/work-log.mjs';

const id = value => typeof value === 'string' && value.length > 0 && value.length <= 256
  && value.isWellFormed() && !/[\u0000-\u001f\u007f-\u009f]/.test(value);
const time = value => Number.isSafeInteger(value) && value >= 0 && value <= 8640000000000000;
const operationToken = value => typeof value === 'string' && /^[A-Za-z0-9_.:/-]{1,128}$/.test(value);
export const MAX_SUBAGENT_OPERATIONS = 256;
export const MAX_COMMAND_RESULT_CHARS = 16_000;

// Background commands and helpers are verified separately from the assistant stream.
export const supportsNativeBackgroundCommands = version => ['0.2.2-rc.1', '0.2.2-rc.5'].includes(version);
export const supportsNativeSubagents = version => ['0.2.2-rc.1', '0.2.2-rc.5'].includes(version);

export function parseBackgroundCommandResult(value) {
  if (!id(value?.sessionId) || !id(value?.jobId) || typeof value.result !== 'string'
    || value.result.length > MAX_COMMAND_RESULT_CHARS || !value.result.isWellFormed()
    || typeof value.resultTruncated !== 'boolean') return null;
  return { sessionId: value.sessionId, jobId: value.jobId, result: value.result, resultTruncated: value.resultTruncated };
}

export function parseSubagentOperation(value) {
  if (!operationToken(value?.id) || !operationToken(value?.tool) || !time(value?.at) || value.at > 253402300799999) return null;
  const files = backgroundOperationFiles(value.files);
  return { id: value.id, tool: value.tool, at: value.at, ...(files.length ? { files } : {}) };
}

export function parseSubagentOperationFrame(value) {
  if (!id(value?.sessionId) || !id(value?.jobId) || !id(value?.runId)) return null;
  const operation = parseSubagentOperation(value.operation);
  return operation ? { sessionId: value.sessionId, jobId: value.jobId, runId: value.runId, operation } : null;
}

export function parseBackgroundJob(value) {
  if (!value || !id(value.sessionId) || !id(value.jobId) || !id(value.kind)
    || !(['completed', 'failed', 'killed'].includes(value.status)
      || (value.kind === 'subagent' && value.status === 'running' && id(value.runId)))) return null;
  const frame = { sessionId: value.sessionId, jobId: value.jobId, kind: value.kind, status: value.status };
  if (value.runId !== undefined) {
    if (value.kind !== 'subagent' || !id(value.runId)) return null;
    frame.runId = value.runId;
  }
  if (value.label !== undefined) {
    if (typeof value.label !== 'string' || value.label.length > 2000 || !value.label.isWellFormed()) return null;
    frame.label = value.label;
  }
  for (const key of ['startedAt', 'finishedAt']) if (value[key] !== undefined) {
    if (!time(value[key])) return null;
    frame[key] = value[key];
  }
  if (frame.startedAt !== undefined && frame.finishedAt !== undefined && frame.finishedAt < frame.startedAt) return null;
  if (value.exitCode !== undefined) {
    if (!Number.isSafeInteger(value.exitCode)) return null;
    frame.exitCode = value.exitCode;
  }
  return frame;
}
