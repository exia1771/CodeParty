// Read-side helpers. The Hub now exposes message-by-id and per-action outputs, so the
// old cursor paging fallback is gone.
import { setTimeout as delay } from 'node:timers/promises';
export async function loadMessage(hub, projectId, messageId, options = {}) {
  const headers = { 'X-HarnessHub-Builtin-Extensions': '1', ...(options.headers ?? {}) };
  try {
    return await hub.get(`/api/v1/projects/${projectId}/messages/${messageId}`, undefined, { ...options, headers });
  } catch (error) {
    if (error.status === 404) return null;
    throw error;
  }
}

export async function loadInteraction(hub, projectId, interactionId) {
  return await hub.get(`/api/v1/projects/${projectId}/interactions/${interactionId}`);
}

export async function loadProposal(hub, projectId, proposalId) {
  return await hub.get(`/api/v1/projects/${projectId}/proposals/${proposalId}`);
}

export async function loadExecutionApproval(hub, projectId, approvalId) {
  return await hub.get(`/api/v1/projects/${projectId}/execution-approvals/${approvalId}`);
}

export async function loadActionOutputs(hub, projectId, actionId, options) {
  return await hub.get(`/api/v1/projects/${projectId}/actions/${actionId}/outputs`, undefined, options);
}

/** Reconcile a submitted turn without ever sending another native input. */
export async function settleActionOutputs(hub, projectId, actionId, { isCurrent, onRetry = () => {}, retryDelay = attempt => Math.min(30000, 1000 * 2 ** Math.min(attempt - 1, 5)) }) {
  const controller = new AbortController();
  const check = () => { if (!isCurrent()) controller.abort(); };
  const timer = setInterval(check, 100);
  let attempt = 0;
  try {
    check();
    while (!controller.signal.aborted) {
      try {
        const outputs = await loadActionOutputs(hub, projectId, actionId, { signal: controller.signal });
        check();
        return controller.signal.aborted ? null : outputs;
      } catch (error) {
        check();
        if (controller.signal.aborted) return null;
        if ([401, 403, 404, 422].includes(error.status)
          || !(error.retryable === true || error.code === 'NETWORK' || [429, 502, 503, 504].includes(error.status))) throw error;
        const wait = retryDelay(++attempt);
        onRetry(error, attempt, wait);
        try { await delay(wait, undefined, { signal: controller.signal }); }
        catch (error) { if (!controller.signal.aborted) throw error; }
      }
    }
    return null;
  } finally { clearInterval(timer); }
}

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const branchContextFault = () => Object.assign(new Error('BRANCH_CONTEXT_INVALID'), { code: 'BRANCH_CONTEXT_INVALID', retryable: false });

/**
 * conversation-branches §7.2: the Hub-rendered public transcripts of the branches a desktop
 * message references (`context_branch_ids`), read at prompt time. Null when the message
 * references none. A read error propagates (the caller fails or retries the item); an answer
 * that does not cover exactly the referenced branches is invalid rather than partially used,
 * so the model never sees a reference block that silently lacks one of the branches.
 */
export async function loadBranchContext(hub, projectId, message) {
  const ids = Array.isArray(message?.context_branch_ids) ? message.context_branch_ids.filter(id => typeof id === 'string') : [];
  if (ids.length === 0) return null;
  let view;
  try { view = await hub.get(`/api/v1/projects/${projectId}/messages/${message.message_id}/branch-context`); }
  catch (error) {
    // Transient reads and a rejected token keep their meaning (retry / stop). Anything else is
    // this item's failure only: a 403/404 here must not be mistaken for losing the conversation.
    if (error?.status === 401 || error?.retryable === true || [429, 503].includes(error?.status) || error?.code === 'NETWORK') throw error;
    throw Object.assign(new Error('BRANCH_CONTEXT_UNAVAILABLE'), { code: 'BRANCH_CONTEXT_UNAVAILABLE', retryable: false });
  }
  const items = Array.isArray(view?.items) ? view.items : null;
  const wanted = ids.map(id => id.toLowerCase());
  if (!items || items.length !== wanted.length) throw branchContextFault();
  return items.map((item, index) => {
    if (typeof item?.branch_id !== 'string' || !UUID.test(item.branch_id) || item.branch_id.toLowerCase() !== wanted[index]
      || typeof item.transcript !== 'string' || typeof item.title !== 'string') throw branchContextFault();
    return { branchId: item.branch_id, title: item.title, transcript: item.transcript, truncated: item.truncated === true };
  });
}


/** Image attachments a native harness can take as image input, at most this many per message. */
export const MESSAGE_IMAGE_LIMIT = 4;
export const MESSAGE_IMAGE_TYPES = new Set(['image/png', 'image/jpeg', 'image/gif', 'image/webp']);
export const MESSAGE_IMAGE_BYTES = 5 * 1024 * 1024;
function detectImageType(bytes) {
  if (!Buffer.isBuffer(bytes) || bytes.length < 4) return null;
  if (bytes.length >= 8 && bytes.subarray(0, 8).equals(Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]))) return 'image/png';
  if (bytes[0] === 0xff && bytes[1] === 0xd8 && bytes[2] === 0xff) return 'image/jpeg';
  if (bytes.subarray(0, 6).toString('ascii') === 'GIF87a' || bytes.subarray(0, 6).toString('ascii') === 'GIF89a') return 'image/gif';
  if (bytes.subarray(0, 4).toString('ascii') === 'RIFF' && bytes.length >= 12 && bytes.subarray(8, 12).toString('ascii') === 'WEBP') return 'image/webp';
  return null;
}

export const MESSAGE_IMAGE_REASONS = {
  not_image: '普通文件，不进入原生图片输入',
  receiver_without_image_input: '本次输入通道未接入图片',
  hub_without_attachment_bytes: '当前 Hub 不提供附件字节下载',
  format_unsupported: '图片格式不在本端支持范围',
  attachment_too_large: '超过本端单图大小上限',
  image_limit: '超过每条消息最多 4 张图片',
  download_failed: '下载失败',
  content_mismatch: '下载内容与消息附件元数据不一致',
  mime_mismatch: '下载内容不是声明的图片格式',
};

/**
 * Classifies every attachment of a message and downloads the images a native harness can take.
 * `statuses` always covers all attachments (including files), so the prompt can say exactly what
 * was passed and why something was not. Bytes go only to the native harness.
 */
export async function loadMessageImages(hub, projectId, message, { signal, acceptsImages = true, hubCapable = true, byteLimit = MESSAGE_IMAGE_BYTES } = {}) {
  const attachments = Array.isArray(message?.attachments) ? message.attachments : [];
  const images = [];
  const statuses = [];
  for (const attachment of attachments) {
    const mediaType = String(attachment?.media_type ?? '').toLowerCase();
    if (attachment?.kind !== 'image') {
      statuses.push({ attachment_id: attachment?.attachment_id ?? null, status: 'metadata', reason: 'not_image' });
      continue;
    }
    if (!hubCapable) {
      statuses.push({ attachment_id: attachment.attachment_id, status: 'metadata', reason: 'hub_without_attachment_bytes' });
      continue;
    }
    if (!acceptsImages) {
      statuses.push({ attachment_id: attachment.attachment_id, status: 'metadata', reason: 'receiver_without_image_input' });
      continue;
    }
    if (!MESSAGE_IMAGE_TYPES.has(mediaType)) {
      statuses.push({ attachment_id: attachment.attachment_id, status: 'metadata', reason: 'format_unsupported' });
      continue;
    }
    if (!(attachment.byte_size > 0) || attachment.byte_size > byteLimit) {
      statuses.push({ attachment_id: attachment.attachment_id, status: 'metadata', reason: 'attachment_too_large' });
      continue;
    }
    if (images.length >= MESSAGE_IMAGE_LIMIT) {
      statuses.push({ attachment_id: attachment.attachment_id, status: 'metadata', reason: 'image_limit' });
      continue;
    }
    try {
      const { bytes } = await hub.getBytes(
        `/api/v1/projects/${projectId}/messages/${message.message_id}/attachments/${attachment.attachment_id}`,
        { maxBytes: byteLimit, signal });
      // The old HTTP route does not echo the MCP-validated result: never mark an image included
      // unless the bytes are non-empty, match the declared length and parse as the declared type.
      if (!Buffer.isBuffer(bytes) || bytes.length === 0) {
        throw Object.assign(new Error('attachment content is empty'), { code: 'CONTENT_MISMATCH' });
      }
      if (attachment.byte_size != null && bytes.length !== attachment.byte_size) {
        throw Object.assign(new Error('attachment content length differs'), { code: 'CONTENT_MISMATCH' });
      }
      const detected = detectImageType(bytes);
      if (!detected || !MESSAGE_IMAGE_TYPES.has(detected)) {
        throw Object.assign(new Error('attachment content is not a supported image'), { code: 'MIME_MISMATCH' });
      }
      const declared = String(attachment.media_type ?? '').toLowerCase();
      if (declared.startsWith('image/') && MESSAGE_IMAGE_TYPES.has(declared) && declared !== detected) {
        throw Object.assign(new Error('attachment content MIME differs'), { code: 'MIME_MISMATCH' });
      }
      images.push({ bytes, mediaType: detected, name: attachment.name ?? null });
      statuses.push({ attachment_id: attachment.attachment_id, status: 'included', byte_size: bytes.length });
    } catch (error) {
      if (error?.code === 'REQUEST_CANCELLED') throw error;
      const reason = error?.code === 'CONTENT_MISMATCH' ? 'content_mismatch'
        : error?.code === 'MIME_MISMATCH' ? 'mime_mismatch' : 'download_failed';
      statuses.push({ attachment_id: attachment.attachment_id, status: 'metadata', reason });
    }
  }
  return { images, statuses, skipped: statuses.filter(item => item.status !== 'included').length };
}
