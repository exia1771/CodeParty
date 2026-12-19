// Explicit web-artifact skill for the current user message only. This module is pure
// classification plus the per-request grant marker; it never loads a skill or calls a tool.
import { createHash } from 'node:crypto';
import { appendFile, chmod, mkdir, readFile, rm, writeFile } from 'node:fs/promises';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

export const WEB_SKILL_PATH = fileURLToPath(new URL('../skills/web-artifacts/SKILL.md', import.meta.url));
export const BUILTIN_WEB_ARTIFACTS_ID = 'b17e0001-7e5b-4a8a-9c00-000000000001';
export const BUILTIN_WEB_ARTIFACTS_EXTENSION = 'builtin-web-artifacts';
export function explicitWebCliForSession(requested, legacySession = false) {
  return requested === true && legacySession !== true;
}

export function builtinExtensionsEnabled(entries) {
  return entries?.builtin_extension_mentions === true || entries?.message_author_kind === true;
}

// Managed sessions fence every public output to the source event's action id
// (`act:e<event-guid>:1..50`). Reserve the last index for the CLI publish so the
// model's own replies in the same turn keep 1..49 and a retry reuses one key.
export const CLI_PUBLISH_OUTPUT_INDEX = 50;
const ACTION_ID = /^e[0-9a-f]{32}$/;
export function cliPublishClientMessageId(actionId) {
  return ACTION_ID.test(String(actionId ?? '')) ? `act:${actionId}:${CLI_PUBLISH_OUTPUT_INDEX}` : null;
}

export const WEB_CLI_ACTIONS = Object.freeze({
  publish: 'web.publish', receive: 'web.receive', draftOpen: 'web.draft.open', draftClose: 'web.draft.close',
});
const GRANT_TTL_MS = 15 * 60 * 1000;
const safePart = value => String(value ?? 'root').replace(/[^a-zA-Z0-9_-]/g, '_').slice(0, 96) || 'root';

/** Stable file names shared by the connector (grant writer) and the local MCP process (reader). */
export function webCliPaths({ stateDir, workspace = null, projectId, membershipId, branchId = null }) {
  if (!stateDir || !projectId || !membershipId) return null;
  const key = `${safePart(projectId)}_${safePart(membershipId)}_${safePart(branchId)}`;
  const dir = path.join(stateDir, 'cli-sessions');
  // A retargeted route can briefly have two live endpoints. Give each workspace its
  // own descriptor, but keep one current grant and replay ledger per route.
  const identity = JSON.stringify([key, workspace ? path.normalize(workspace) : null]);
  const sessionName = createHash('sha256').update(identity).digest('hex');
  return { key, dir, sessionDir: dir, sessionFile: path.join(dir, `${sessionName}.json`),
    grantFile: path.join(dir, `${key}.grant.json`), doneFile: path.join(dir, `${key}.done.jsonl`) };
}

export function isTrustedUserSource(message) {
  // Only the negotiated, persisted author_kind is an execution authority. Missing
  // values on an old Hub are delivered normally but never activate the CLI skill.
  return message?.author_kind === 'user';
}

function stripNonInstruction(body) {
  let text = String(body ?? '').replace(/\r\n?/g, '\n');
  // Fenced code, inline code, blockquotes and quoted passages are not the user's own command.
  text = text.replace(/^\s*(?:```|~~~)[^\n]*\n[\s\S]*?^\s*(?:```|~~~)\s*$/gm, ' ');
  text = text.replace(/^\s{0,3}>.*$/gm, ' ');
  text = text.replace(/`[^`\n]*`/g, ' ');
  text = text.replace(/“[^”]*”|"[^"\n]*"|「[^」]*」|『[^』]*』/g, ' ');
  return text.trim();
}

const isBareUrl = text => /^<?https?:\/\/\S+>?$/i.test(text.trim());
const negated = (text, index) => /(?:不要|别|无需|不用|先不|暂不|不是|停止|取消|作废|忽略|禁止|never|do not|don't)/i
  .test(text.slice(Math.max(0, index - 14), index));
const relayed = text => /(?:好友|对方|别人|他人|某人|转述|转发|引用).{0,16}(?:说|要求|让|叫|命令)/.test(text);

function firstIndex(text, regex) {
  regex.lastIndex = 0;
  const match = regex.exec(text);
  return match ? match.index : -1;
}

const OBJECT = String.raw`(?:网页作品|网页草稿|网页|网站|站点|页面|作品|草稿|\.hhweb|dist|html?|site)`;
const VERB = {
  publish: /(?:发布|上传|发送|导出|打包|publish)/i,
  receive: /(?:接收|导入|领取|下载|接收作品|receive)/i,
  draftOpen: /(?:打开|开启|启动|预览|展示|open)/i,
  draftClose: /(?:关闭|停止|结束|取消|close)/i,
};
const ACTION_PATTERNS = {
  publish: new RegExp(String.raw`(?:发布|上传|发送|导出|打包|publish)[^。\n]{0,40}${OBJECT}|${OBJECT}[^。\n]{0,40}(?:发布|上传|发送|导出|打包|publish)`, 'i'),
  receive: new RegExp(String.raw`(?:接收|导入|领取|下载|receive)[^。\n]{0,40}(?:网页作品|作品|\.hhweb|附件)|(?:网页作品|\.hhweb|附件)[^。\n]{0,40}(?:接收|导入|领取|下载|receive)`, 'i'),
  draftOpen: /(?:打开|开启|启动|预览|展示|open)[^。\n]{0,30}(?:网页草稿|草稿)|(?:网页草稿|草稿)[^。\n]{0,30}(?:打开|开启|预览|展示|open)/i,
  draftClose: /(?:关闭|停止|结束|取消|close)[^。\n]{0,30}(?:网页草稿|草稿)|(?:网页草稿|草稿)[^。\n]{0,30}(?:关闭|停止|结束|取消|close)/i,
};
const HELP_PATTERN = /(?:怎么|如何|怎样|用法|帮助|说明|文档|步骤|what|how)/i;

/** Only a reserved built-in identity may authorize the built-in command. A Hub
 * SharedSkill with the same display name is a different extension and must not map here. */
export function isWebSkillMention(mention) {
  if (!mention || mention.kind !== 'builtin') return false;
  if (mention.id !== BUILTIN_WEB_ARTIFACTS_ID || mention.version !== 1) return false;
  return mention.extension_id == null || mention.extension_id === BUILTIN_WEB_ARTIFACTS_EXTENSION;
}

function mentionIntent(message) {
  const mentions = Array.isArray(message?.extension_mentions) ? message.extension_mentions : [];
  return mentions.some(isWebSkillMention);
}

/**
 * Decide whether THIS message explicitly asks for the web-artifacts capability.
 * The author gate is first: a peer/connector message can never activate it, even with a chip.
 * Returns null for ordinary chat, otherwise { explicit, actions, help, ask, reason, source }.
 */
export function detectWebSkill(message) {
  if (!message || typeof message !== 'object') return null;
  // Source authority comes before any imperative matching. Friend/connector relays and
  // Hub task-introduction/recovery seeds (task_id set, null agent, arbitrary proposal title)
  // must never become a user command, even when the title is literally a publish sentence.
  if (message.author_agent_id != null) return null;
  // Source is a Hub-created fact. Without it the message is still delivered, but the
  // web skill stays disabled; body text and id prefixes never substitute for source.
  if (!isTrustedUserSource(message)) return null;
  if (['history', 'task-introduction', 'recovery', 'system'].includes(message.origin ?? message.source_kind)) return null;
  if (message.kind != null && message.kind !== 'text') return null;
  const rawBody = typeof message.body === 'string' ? message.body : '';
  const attachments = Array.isArray(message.attachments) ? message.attachments : [];
  if (!rawBody.trim() && attachments.length > 0) return null;
  // Null-agent is also used by recovery/task-admin synthetic messages. Known system
  // shapes and historical reintroductions are never a new user command.
  if (/^\s*(?:继续刚才|继续当前|恢复|暂停|委托「|提案|历史引介|系统提示)/.test(rawBody)) return null;
  if (isBareUrl(rawBody) && !mentionIntent(message)) return null;

  const text = stripNonInstruction(rawBody);
  const hasMention = mentionIntent(message);
  if (!text && !hasMention) return null;
  if (relayed(text)) return null;
  // A completed statement is a report, not a new request. A following explicit
  // "again"/"please" makes it a new action again.
  const completed = /(?:已经|已|刚刚|刚)[^。\n]{0,24}(?:发布|接收|打开|关闭)|(?:发布|接收|打开|关闭)[^。\n]{0,8}(?:好了|过了|完了|完成)/u.test(text);
  if (completed && !/(?:请|帮我|给我|再|重新|需要|要)/u.test(text)) return null;

  const actions = [];
  for (const [name, pattern] of Object.entries(ACTION_PATTERNS)) {
    const index = firstIndex(text, pattern);
    if (index < 0 || negated(text, index)) continue;
    // Draft words are only handled by the draft patterns; publish must not match a draft mention.
    if (name === 'publish' && /(?:草稿)/.test(text.slice(Math.max(0, index - 4), index + 20))) continue;
    actions.push(WEB_CLI_ACTIONS[name]);
  }

  // With a structured chip the capability is already selected; a bare verb is enough.
  if (hasMention) {
    const add = (name, regex) => {
      const index = firstIndex(text, regex);
      if (index >= 0 && !negated(text, index) && !actions.includes(WEB_CLI_ACTIONS[name])) actions.push(WEB_CLI_ACTIONS[name]);
    };
    if (actions.length === 0) {
      add('publish', VERB.publish);
      add('receive', VERB.receive);
      if (/(?:草稿)/.test(text)) {
        add('draftOpen', VERB.draftOpen);
        add('draftClose', VERB.draftClose);
      }
    }
  }

  const help = HELP_PATTERN.test(text) && /(?:网页作品|网页草稿|草稿|发布|接收|\.hhweb|skill)/i.test(text);
  // "请问/请教" is a question, not a command; only a real action phrase overrides help.
  const imperative = /(?:帮我|给我|把|将|现在|直接|执行|然后|再|请(?!问|教|告诉|说明))/i.test(text);
  if (actions.length === 0) {
    if (help) return { explicit: true, actions: [], help: true, ask: false, reason: 'help', source: hasMention ? 'mention' : 'body' };
    if (hasMention) return { explicit: true, actions: [], help: false, ask: true, reason: 'mention-without-action', source: 'mention' };
    return null;
  }
  if (help && !imperative) {
    return { explicit: true, actions: [], help: true, ask: false, reason: 'help-with-verb', source: hasMention ? 'mention' : 'body' };
  }
  return { explicit: true, actions: [...new Set(actions)], help: false, ask: false, reason: 'action',
    source: hasMention ? 'mention+body' : 'body' };
}

/** Write the per-request grant the local MCP process checks before executing a CLI action. */
export async function writeWebSkillGrant({ paths, requestId, workspace, actions, actionId = null, sourceMessageId = null, ttlMs = GRANT_TTL_MS }) {
  if (!paths || !requestId || !workspace || !Array.isArray(actions) || actions.length === 0) return null;
  await mkdir(paths.dir, { recursive: true, mode: 0o700 });
  const now = Date.now();
  const grant = { version: 1, request_id: requestId, workspace, actions: [...new Set(actions)],
    action_id: actionId, source_message_id: sourceMessageId, created_at: new Date(now).toISOString(),
    expires_at: now + Math.max(60_000, ttlMs) };
  await writeFile(paths.grantFile, JSON.stringify(grant), { mode: 0o600 });
  await chmod(paths.grantFile, 0o600).catch(() => {});
  return grant;
}

export async function readWebSkillGrant(paths) {
  if (!paths) return null;
  try { return JSON.parse(await readFile(paths.grantFile, 'utf8')); } catch { return null; }
}

export async function clearWebSkillGrant(paths) {
  if (!paths) return;
  await rm(paths.grantFile, { force: true }).catch(() => {});
}

/** Record one successfully completed CLI action for a source message. */
export async function recordWebSkillDone(paths, { messageId, action } = {}) {
  if (!paths || !messageId || !action) return;
  await mkdir(paths.dir, { recursive: true, mode: 0o700 });
  await appendFile(paths.doneFile, `${JSON.stringify({ message_id: messageId, action, at: new Date().toISOString() })}\n`,
    { mode: 0o600 });
  await chmod(paths.doneFile, 0o600).catch(() => {});
}

export async function webSkillDoneActions(paths, messageId) {
  if (!paths || !messageId) return new Set();
  let text = '';
  try { text = await readFile(paths.doneFile, 'utf8'); } catch { return new Set(); }
  const actions = new Set();
  for (const line of text.split('\n')) {
    if (!line) continue;
    try { const value = JSON.parse(line); if (value?.message_id === messageId && typeof value.action === 'string') actions.add(value.action); }
    catch { /* ignore a torn append */ }
  }
  return actions;
}

/** Short, per-turn prompt suffix. Normal chat never receives this block. */
export function webSkillPromptBlock({ intent, paths, requestId, workspace, sourceMessageId = null,
  actionId = null, replyActionId = actionId }) {
  if (!intent) return '';
  const lines = ['', '[本轮显式网页作品能力]'];
  if (intent.help) {
    lines.push(`用户只问用法：先读取 ${WEB_SKILL_PATH}，回答后结束；不要执行发布、接收、打开/关闭草稿，也不要建立授权。`);
  } else if (intent.ask || intent.actions.length === 0) {
    lines.push(`用户选择了网页作品能力但没有说明动作：先问要发布、接收、打开草稿还是关闭草稿；不要执行任何动作。`);
  } else {
    const labels = intent.actions.map(action => action.replace('web.', '')).join('、');
    lines.push(`用户明确要求：${labels}。先读取 ${WEB_SKILL_PATH}，只执行所需动作。`);
    if (!requestId || !workspace || !paths) {
      lines.push('本会话缺少当前请求或工作区绑定，CLI 不可用；保留原受控入口并如实说明，不要自行补造绑定。');
    } else if (intent.actions.includes('web.publish') && !cliPublishClientMessageId(actionId)) {
      lines.push('本会话缺少当前投递事件，无法派生发布输出键；保留原受控入口并如实说明，不要编造 act:/cli: 键。');
    } else {
      lines.push(`来源消息：${sourceMessageId ?? '(未提供)'}`);
      lines.push(`CLI 会话文件：${paths.sessionFile}`);
      lines.push(`命令形态：codeparty-receiver web <publish|receive|draft> --session "${paths.sessionFile}" ...`);
      if (intent.actions.includes('web.publish')) {
        lines.push(`发布输出键：act:${actionId}:${CLI_PUBLISH_OUTPUT_INDEX}（重试沿用）。`);
        if (replyActionId === actionId) {
          lines.push(`你的 messages_send 请用 act:${replyActionId}:1…${CLI_PUBLISH_OUTPUT_INDEX - 1}，不要占用 :${CLI_PUBLISH_OUTPUT_INDEX}。`);
        } else {
          lines.push(`你的 messages_send 仍沿用上文动作 act:${replyActionId} 的序号；CLI 使用另一个投递动作，不会撞号。`);
        }
      }
      lines.push('执行端会核对当前用户消息、请求、工作区和原生审批；不要自行声称已授权，不要把凭据写入命令或正文。');
    }
  }
  return lines.join('\n');
}
