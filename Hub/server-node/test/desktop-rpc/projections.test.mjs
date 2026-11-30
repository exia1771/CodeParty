import assert from 'node:assert/strict';
import test from 'node:test';

import {
  projectMessageReceipts,
  projectMetaCapabilities,
} from '../../src/desktop/rpc/index.mjs';

const MESSAGE_ID = '11111111-1111-1111-1111-111111111111';

function meta() {
  return {
    product_name: 'Code Party',
    entries: {
      updates: true,
      tool_help: true,
      model_mcp_surface: true,
      receiver_model_service_tiers: true,
      receiver_browser_previews: true,
      receiver_web_drafts: true,
      friend_clones: true,
      interaction_forms: true,
      receiver_usage_ledger: true,
      receiver_directory_absolute: true,
      receiver_endpoint_wait: true,
      unified_extensions: true,
      message_extension_mentions: true,
      key_vault: true,
      key_vault_website_accounts: true,
    },
    limits: {
      staged_attachments_per_message: 4,
      staged_attachment_bytes: 1024,
      staged_total_bytes: 2048,
      attachment_upload_ttl_seconds: 3600,
      page_max: 50,
    },
  };
}

test('meta projection clears only unavailable capability fields without mutating input', () => {
  const original = meta();
  const snapshot = structuredClone(original);
  const projected = projectMetaCapabilities(original, {
    updates: true,
    tool_help: false,
    receiver_browser_previews: false,
    conversation_features: false,
    receiver_directory_v2: false,
    unified_extensions: false,
    key_vault: true,
    key_vault_website_accounts: false,
    attachment_staging: true,
  });

  assert.equal(projected.entries.updates, true);
  assert.equal(projected.entries.tool_help, false);
  assert.equal(projected.entries.model_mcp_surface, false);
  assert.equal(projected.entries.receiver_browser_previews, false);
  assert.equal(projected.entries.receiver_web_drafts, false);
  assert.equal(projected.entries.friend_clones, false);
  assert.equal(projected.entries.interaction_forms, false);
  assert.equal(projected.entries.receiver_usage_ledger, false);
  assert.equal(projected.entries.receiver_directory_absolute, false);
  assert.equal(projected.entries.receiver_endpoint_wait, false);
  assert.equal(projected.entries.unified_extensions, false);
  assert.equal(projected.entries.message_extension_mentions, false);
  assert.equal(projected.entries.key_vault, true);
  assert.equal(projected.entries.key_vault_website_accounts, false);
  assert.equal(projected.limits.staged_attachments_per_message, 4);
  assert.equal(projected.limits.page_max, 50);
  assert.deepEqual(original, snapshot);
});

test('attachment staging absence zeroes the four limits but leaves unrelated limits', () => {
  const projected = projectMetaCapabilities(meta(), { attachment_staging: false });
  assert.deepEqual(
    {
      staged_attachments_per_message: projected.limits.staged_attachments_per_message,
      staged_attachment_bytes: projected.limits.staged_attachment_bytes,
      staged_total_bytes: projected.limits.staged_total_bytes,
      attachment_upload_ttl_seconds: projected.limits.attachment_upload_ttl_seconds,
    },
    { staged_attachments_per_message: 0, staged_attachment_bytes: 0, staged_total_bytes: 0, attachment_upload_ttl_seconds: 0 },
  );
  assert.equal(projected.limits.page_max, 50);

  const enabled = projectMetaCapabilities(meta(), { attachment_staging: true });
  assert.equal(enabled.limits.staged_total_bytes, 2048);
});

test('message receipts are opt-in and preserve the business data when disabled', () => {
  const result = {
    data: { message_id: MESSAGE_ID, body: 'hello' },
    clientMessageIds: { [MESSAGE_ID]: 'client-1' },
    historyCards: { [MESSAGE_ID]: { card: true } },
  };
  const plain = projectMessageReceipts(result, { capabilities: {}, kind: 'message' });
  assert.deepEqual(plain, result.data);

  const wrapped = projectMessageReceipts(result, {
    capabilities: { message_receipts: true, history_cards: true },
    kind: 'message',
  });
  assert.deepEqual(wrapped, {
    desktop_receipt_version: '1',
    data: result.data,
    client_message_ids: { [MESSAGE_ID]: 'client-1' },
  });
});

test('history cards require a page, receipts, history capability and a non-null map', () => {
  const page = {
    data: { items: [{ message_id: MESSAGE_ID }] },
    clientMessageIds: { [MESSAGE_ID]: 'client-1' },
    historyCards: { [MESSAGE_ID]: { card: true } },
  };

  const both = projectMessageReceipts(page, {
    capabilities: { message_receipts: true, history_cards: true },
    kind: 'message_page',
  });
  assert.deepEqual(both.history_cards, page.historyCards);

  const receiptsOnly = projectMessageReceipts(page, {
    capabilities: { message_receipts: true },
    kind: 'message_page',
  });
  assert.equal(Object.hasOwn(receiptsOnly, 'history_cards'), false);

  const single = projectMessageReceipts(page, {
    capabilities: { message_receipts: true, history_cards: true },
    kind: 'message',
  });
  assert.equal(Object.hasOwn(single, 'history_cards'), false);

  const nullCards = projectMessageReceipts(
    { data: page.data, clientMessageIds: {}, historyCards: null },
    { capabilities: { message_receipts: true, history_cards: true }, kind: 'message_page' },
  );
  assert.equal(Object.hasOwn(nullCards, 'history_cards'), false);

  const noIds = projectMessageReceipts({ data: page.data }, {
    capabilities: { message_receipts: true },
    kind: 'message_page',
  });
  assert.deepEqual(noIds.client_message_ids, {});
});

test('projection shape mistakes are programmer errors', () => {
  assert.throws(() => projectMetaCapabilities(null, {}), TypeError);
  assert.throws(() => projectMetaCapabilities([], {}), TypeError);
  assert.throws(() => projectMessageReceipts(null, {}), TypeError);
  assert.throws(() => projectMessageReceipts({}, {}), TypeError);
  assert.throws(() => projectMessageReceipts({ data: {} }, { kind: 'unknown' }), TypeError);
});
