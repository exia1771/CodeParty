// Read-only compatibility adapter for agy's saved background artifacts.
// Never read command logs or expose planner content (which contains private thoughts).
import { lstat, open, readdir, realpath } from 'node:fs/promises';
import { constants } from 'node:fs';
import { createHash } from 'node:crypto';
import path from 'node:path';
import { msg } from '../../../common/locale.mjs';

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const TOOLS = new Set(['run_command', 'invoke_subagent', 'manage_subagents', 'manage_task', 'send_message']);
const MAX_JSON = 256 * 1024;
const MAX_TRANSCRIPT = 4 * 1024 * 1024;
const MAX_CHILD_TRANSCRIPT = 512 * 1024;
const MAX_FILES = 500;
const INVALID_TOOL_NAME = /[^A-Za-z0-9_.:/-]/;
const COMMAND_PREVIEW = /^The tool's output was truncated due to being too long\. You can find the full output in a file at file:\/\/[^\r\n]+\/\.system_generated\/steps\/\d+\/output\.txt\.\n\nHere is a preview with the middle of the output truncated:\n/;
const COMMAND_DURATION = /^Duration: [^\r\n]+\r?\n/;
const object = v => v && typeof v === 'object' && !Array.isArray(v);
const timestamp = value => typeof value === 'string' && Number.isFinite(Date.parse(value)) ? value : null;
const index = value => Number.isSafeInteger(value) && value >= 0;
const text = (value, max = 8000) => typeof value === 'string' ? value.slice(0, max) : null;
const canonical = v => Array.isArray(v) ? v.map(canonical) : object(v)
  ? Object.fromEntries(Object.keys(v).sort().map(key => [key, canonical(v[key])])) : v;
export const backgroundInputDigest = input => createHash('sha256').update(JSON.stringify(canonical(input))).digest('hex');
const inputView = input => Object.fromEntries(Object.entries(input).filter(([key]) =>
  ['CommandLine', 'WaitMsBeforeAsync', 'IsDaemon', 'toolSummary', 'TypeName', 'Role', 'Model', 'Workspace', 'Action', 'TaskId', 'ConversationIds', 'Recipient'].includes(key)));

function toolSource(value, parent) {
  const tool = value?.sourceMetadata?.tool;
  if (!object(tool) || tool.conversationId !== parent || !index(tool.stepIndex)
    || !object(tool.toolCall) || !TOOLS.has(tool.toolCall.name)
    || typeof tool.toolCall.id !== 'string' || !tool.toolCall.id || tool.toolCall.id.length > 200
    || typeof tool.toolCall.argumentsJson !== 'string' || tool.toolCall.argumentsJson.length > 128 * 1024) return null;
  let raw;
  try { raw = JSON.parse(tool.toolCall.argumentsJson); } catch { return null; }
  if (!object(raw)) return null;
  return { stepIndex: tool.stepIndex, toolCallId: tool.toolCall.id, toolName: tool.toolCall.name,
    rawInput: inputView(raw), inputDigest: backgroundInputDigest(raw) };
}

const FILE_KINDS = new Map([
  ['read', 'read'], ['read_file', 'read'], ['view_file', 'read'], ['read_text_file', 'read'],
  ['list', 'list'], ['ls', 'list'], ['list_directory', 'list'], ['list_dir', 'list'],
  ['glob', 'search'], ['grep', 'search'], ['grep_search', 'search'], ['search', 'search'],
  ['edit', 'modified'], ['edit_file', 'modified'], ['write', 'modified'], ['write_file', 'modified'],
  ['create_file', 'modified'], ['replace_file_content', 'modified'], ['multi_replace_file_content', 'modified'],
  ['apply_patch', 'modified'],
]);

/** Explicit target path of one child tool call; no result means no change type or line counts. */
function operationFiles(tool, raw) {
  if (!FILE_KINDS.has(tool)) return [];
  let args = raw;
  if (typeof args === 'string') {
    try { args = JSON.parse(args); } catch { return []; }
  }
  if (!args || typeof args !== 'object' || Array.isArray(args)) return [];
  const filePath = args.Path ?? args.path ?? args.file_path ?? args.filePath ?? args.TargetFile ?? args.target_file;
  return typeof filePath === 'string' && filePath.length > 0
    ? [{ path: filePath, kind: FILE_KINDS.get(tool) }] : [];
}

export async function readBackgroundArtifacts({ home, sessionId, afterStep = -1, operationAfterStep, childIds } = {}) {
  const result = { available: false, partial: false, steps: [], subagents: [], messages: [], subagentLists: [] };
  if (typeof home !== 'string' || !path.isAbsolute(home) || !UUID.test(sessionId)) return result;
  let homePath;
  try { homePath = await realpath(home); } catch { return result; }
  const inside = value => value === homePath || value.startsWith(homePath + path.sep);
  const checked = async (segments, directory = false) => {
    let current = homePath;
    for (let i = 0; i < segments.length; i++) {
      const segment = segments[i];
      if (!segment || segment === '.' || segment === '..' || /[\\/\0]/.test(segment)) throw new Error('path');
      current = path.join(current, segment);
      const info = await lstat(current);
      if (info.isSymbolicLink() || (i < segments.length - 1 || directory ? !info.isDirectory() : !info.isFile())) throw new Error('type');
      if (!inside(await realpath(current))) throw new Error('path');
    }
    return current;
  };
  const base = ['.gemini', 'antigravity-cli', 'brain'];
  const parent = [...base, sessionId, '.system_generated'];
  try { await checked(parent, true); result.available = true; } catch { return result; }
  const read = async (segments, limit, tail = false) => {
    let file;
    try {
      const location = await checked(segments);
      file = await open(location, constants.O_RDONLY | (constants.O_NOFOLLOW ?? 0));
      const info = await file.stat();
      if (!info.isFile() || info.size > limit && !tail) { result.partial = true; return null; }
      const offset = tail ? Math.max(0, info.size - limit) : 0;
      if (offset) result.partial = true;
      const bytes = Buffer.alloc(Math.min(info.size, limit) + 1);
      const { bytesRead } = await file.read(bytes, 0, bytes.length, offset);
      if (bytesRead > limit) { result.partial = true; return null; }
      const content = bytes.subarray(0, bytesRead).toString('utf8');
      return offset ? content.slice(content.indexOf('\n') + 1) : content;
    } catch (error) { if (error.code !== 'ENOENT') result.partial = true; return null; }
    finally { await file?.close().catch(() => {}); }
  };
  const json = async segments => {
    const bytes = await read(segments, MAX_JSON);
    if (bytes === null) return null;
    try { const value = JSON.parse(bytes); if (object(value)) return value; } catch { /* Partial native writes are not terminal evidence. */ }
    result.partial = true;
    return null;
  };
  const files = async segments => {
    try {
      const entries = await readdir(await checked(segments, true), { withFileTypes: true });
      if (entries.length > MAX_FILES) result.partial = true;
      const candidates = entries.filter(entry => UUID.test(entry.name.slice(0, -5)) && entry.name.endsWith('.json'));
      if (candidates.length <= MAX_FILES) return candidates.map(entry => entry.name).sort();
      // Native messages accumulate. A lexical UUID cutoff would permanently hide
      // new completions; prioritize recent files within a bounded scan instead.
      const recent = await Promise.all(candidates.slice(0, 4096).map(async entry => {
        try { return { name: entry.name, at: (await lstat(path.join(homePath, ...segments, entry.name))).mtimeMs }; }
        catch { return { name: entry.name, at: 0 }; }
      }));
      return recent.sort((a, b) => b.at - a.at || a.name.localeCompare(b.name)).slice(0, MAX_FILES).map(entry => entry.name);
    } catch (error) { if (error.code !== 'ENOENT') result.partial = true; return []; }
  };
  const transcript = await read([...parent, 'logs', 'transcript_full.jsonl'], MAX_TRANSCRIPT, true);
  if (transcript !== null) for (const line of transcript.split('\n')) {
    if (!line.trim()) continue;
    let row;
    try { row = JSON.parse(line); } catch { result.partial = true; continue; }
    if (!object(row) || !index(row.step_index) || row.step_index <= afterStep || !timestamp(row.created_at)) continue;
    const step = { stepIndex: row.step_index, source: row.source, type: row.type, status: row.status,
      createdAt: row.created_at, toolCalls: [] };
    if (row.type === 'PLANNER_RESPONSE') for (const call of Array.isArray(row.tool_calls) ? row.tool_calls.slice(0, 50) : []) {
      if (!TOOLS.has(call?.name) || !object(call.args)) continue;
      step.toolCalls.push({ name: call.name, rawInput: inputView(call.args), inputDigest: backgroundInputDigest(call.args) });
    }
    if (row.type === 'GENERIC' && typeof row.content === 'string') {
      const content = row.content.replace(/^(?:(?:Created At|Completed At): [^\n]+\n)+/, '');
      const expected = `${sessionId}/task-${row.step_index}`;
      const marker = `\nTool is running as a background task with task id: ${expected}\n`;
      const start = row.status === 'RUNNING' ? row.content.indexOf(marker) : -1;
      if (start >= 0) {
        step.taskId = expected;
        const description = row.content.slice(start + marker.length);
        step.taskDescriptionLine = /^Task Description: ([^\r\n]+)/.exec(description)?.[1];
      }
      const prefix = 'Created the following subagent:\n';
      if (row.status === 'DONE' && content.startsWith(prefix)) {
        try {
          const body = content.slice(prefix.length);
          const end = body.indexOf('\nThe subagent will send you a message');
          const value = JSON.parse(end < 0 ? body : body.slice(0, end));
          if (UUID.test(value?.conversationId)) step.spawnedSubagentId = value.conversationId;
        } catch { /* An error or an incomplete reply is not a spawn. */ }
      }
      const previous = result.steps.at(-1);
      const [call] = previous?.toolCalls ?? [];
      // A list is status evidence only when tied to one native tool response.
      if (childIds && previous?.onlyListCall && call?.name === 'manage_subagents' &&
        previous.stepIndex + 1 === step.stepIndex && step.source === 'MODEL' && step.status === 'DONE') {
        const list = /^You have \d+ active subagent\(s\):\s*\n(\[[\s\S]*?\n\])/u.exec(content);
        if (list) {
          try {
            for (const item of JSON.parse(list[1])) {
              if (childIds.has(item?.conversationId) && item.state === 'idle' && timestamp(item.lastStepTime)) {
                result.subagentLists.push({ childId: item.conversationId, at: step.createdAt, lastStepAt: item.lastStepTime });
              }
            }
          } catch { /* Ignore partial or unrecognised native output. */ }
        }
      }
    }
    if (childIds && step.source === 'MODEL' && step.type === 'PLANNER_RESPONSE' && step.status === 'DONE' &&
      row.tool_calls?.length === 1 && step.toolCalls[0]?.rawInput.Action === 'list') step.onlyListCall = true;
    result.steps.push(step);
  }
  const stepsByIndex = new Map(result.steps.map(step => [step.stepIndex, step]));
  const childFiles = childIds
    ? [...childIds].filter(id => UUID.test(id)).map(id => id + '.json')
    : await files([...parent, 'subagents']);
  for (const name of childFiles) {
    const childId = name.slice(0, -5);
    const value = await json([...parent, 'subagents', name]);
    if (!value || value.conversationId !== childId || !index(value.spawnStepIndex)
      || !['SUBAGENT_STATE_ALIVE', 'SUBAGENT_STATE_KILLED'].includes(value.state) || !object(value.subagentDescriptor)) continue;
    const child = { id: childId, state: value.state, spawnStepIndex: value.spawnStepIndex, activations: [],
      typeName: text(value.subagentDescriptor.typeName, 200), role: text(value.subagentDescriptor.role, 300),
      workspaceUris: Array.isArray(value.workspaceUris) ? value.workspaceUris.filter(uri => typeof uri === 'string').slice(0, 8).map(uri => uri.slice(0, 2000)) : [] };
    // Only this child, already named by the parent's native metadata, is inspected.
    // Its initial message carries the precise ACP call ID omitted by the parent transcript.
    const messageDir = [...base, childId, '.system_generated', 'messages'];
    for (const file of await files(messageDir)) {
      const message = await json([...messageDir, file]);
      const source = toolSource(message, sessionId);
      if (message?.id !== file.slice(0, -5) || message.recipient !== childId || !timestamp(message.timestamp)) continue;
      if (childIds && (!child.latestInputAt || Date.parse(message.timestamp) > Date.parse(child.latestInputAt))) {
        child.latestInputAt = message.timestamp;
      }
      if (message.sender !== sessionId) continue;
      if (source?.toolName === 'send_message' && source.rawInput.Recipient === childId) {
        child.activations.push({ ...source, id: message.id, timestamp: message.timestamp });
        continue;
      }
      if (source?.toolName !== 'invoke_subagent') continue;
      // The descriptor can point at a later step shared by multiple children.
      // Different indices require a creation receipt naming this child at the tool's source step.
      const step = stepsByIndex.get(source.stepIndex);
      if (step ? step.spawnedSubagentId !== childId : source.stepIndex !== child.spawnStepIndex) continue;
      if (!child.origin || Date.parse(message.timestamp) < Date.parse(child.origin.timestamp)) {
        child.origin = { ...source, timestamp: message.timestamp };
      }
    }
    result.subagents.push(child);
  }
  for (const name of await files([...parent, 'messages'])) {
    const value = await json([...parent, 'messages', name]);
    if (!value || value.id !== name.slice(0, -5) || value.recipient !== sessionId
      || !timestamp(value.timestamp) || typeof value.content !== 'string') continue;
    const source = toolSource(value, sessionId);
    if (source?.toolName === 'run_command') {
      const taskId = `${sessionId}/task-${source.stepIndex}`;
      const prefix = `Task id "${taskId}" finished with result:\n`;
      const cancelled = `Task id "${taskId}" was canceled with result:\n`;
      if (value.sender !== taskId) continue;
      if (value.content.startsWith(cancelled) && value.content.slice(cancelled.length).replace(COMMAND_DURATION, '')
        .startsWith('Tool execution was canceled\nLog: file://')) {
        result.messages.push({ kind: 'command', id: value.id, taskId, ...source, timestamp: value.timestamp,
          status: 'cancelled', result: msg('原生后台命令已取消', 'Native background command cancelled'),
          resultKey: 'native_command_cancelled' });
        continue;
      }
      if (!value.content.startsWith(prefix)) continue;
      // Long output wraps the normal exit envelope in a preview notice. The
      // file URI is part of the envelope and is never opened.
      const envelope = value.content.slice(prefix.length).replace(COMMAND_DURATION, '');
      const preview = envelope.replace(COMMAND_PREVIEW, '');
      // agy 1.5.29 adds elapsed time before the command exit line.
      const body = preview.replace(COMMAND_DURATION, '');
      const match = /^Command exited with code (-?\d+)\.\n\n(?:Command output:\n([\s\S]*?)|No output from the command\.)\n\n?Log: file:\/\/[^\n]+\s*$/.exec(body);
      if (!match || !Number.isSafeInteger(Number(match[1]))) continue;
      const output = (match[2] ?? '').trimEnd();
      result.messages.push({ kind: 'command', id: value.id, taskId, ...source, timestamp: value.timestamp,
        status: Number(match[1]) === 0 ? 'completed' : 'failed', exitCode: Number(match[1]), result: output.slice(-8000),
        ...(envelope !== preview || output.length > 8000 ? { resultTruncated: true } : {}) });
    } else if (value.sender === 'system') {
      const match = /^Subagent ([0-9a-f-]{36}) has gone idle\. This was the subagent's most recent response: ([\s\S]*)$/i.exec(value.content);
      if (match && UUID.test(match[1])) result.messages.push({ kind: 'subagent', id: value.id,
        subagentId: match[1], status: 'completed', result: match[2].slice(-8000), timestamp: value.timestamp });
    }
  }
  // Take the child transcript after sampling terminal receipts so a normal
  // completion can publish its latest tool activity in the same refresh.
  for (const child of result.subagents) {
    if (!child.origin) continue;
    const cursor = operationAfterStep?.(child);
    if (!Number.isSafeInteger(cursor)) continue;
    const transcript = await read([...base, child.id, '.system_generated', 'logs', 'transcript_full.jsonl'], MAX_CHILD_TRANSCRIPT, true);
    if (transcript === null) continue;
    // The transcript exports timestamps at second precision. An initial child
    // message can have a fractional timestamp in that same second.
    const startedAt = Math.floor(Date.parse(child.origin.timestamp) / 1000) * 1000;
    const operations = [];
    for (const line of transcript.split('\n')) {
      if (!line.trim()) continue;
      let row;
      try { row = JSON.parse(line); } catch { result.partial = true; continue; }
      if (childIds && timestamp(row?.created_at) &&
        (!child.latestStepAt || Date.parse(row.created_at) > Date.parse(child.latestStepAt))) child.latestStepAt = row.created_at;
      if (row?.source !== 'MODEL' || row.type !== 'PLANNER_RESPONSE' || row.status !== 'DONE'
        || !index(row.step_index) || row.step_index <= cursor || !Array.isArray(row.tool_calls)) continue;
      const createdAt = Date.parse(timestamp(row.created_at));
      if (!Number.isFinite(createdAt) || createdAt < startedAt) continue;
      const at = new Date(createdAt).toISOString();
      for (const [slot, call] of row.tool_calls.slice(0, 50).entries()) {
        const tool = call?.name;
        if (typeof tool !== 'string' || !tool || tool.length > 128 || INVALID_TOOL_NAME.test(tool)) continue;
        const files = operationFiles(tool, call?.args ?? call?.argumentsJson ?? call?.arguments);
        operations.push({ stepIndex: row.step_index, id: `step:${row.step_index}:${slot}`, tool, at,
          ...(files.length ? { files } : {}) });
      }
    }
    child.operations = operations.sort((left, right) => left.stepIndex - right.stepIndex);
  }
  return result;
}
