import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';

import {
  ATTACHMENT_UPLOAD_CONSTANTS,
  CONTRACT_VERSION,
  CORE_HEADERS,
  DESKTOP_CONSTANTS,
  DESKTOP_PROTOCOL,
  DESKTOP_RPC_ENVELOPE,
  MESSAGE_RECEIPT_CONSTANTS,
  NEGOTIATED_HEADERS,
  negotiateDesktopHeaders,
} from '../../src/desktop/contracts/index.mjs';

const testDirectory = path.dirname(fileURLToPath(import.meta.url));
const snapshot = JSON.parse(
  fs.readFileSync(path.join(testDirectory, 'fixtures', 'csharp-desktop-contract.json'), 'utf8'),
);

test('core protocol values mirror the reflected C# constants', () => {
  assert.equal(DESKTOP_PROTOCOL.path, '/desktop/v1');
  assert.equal(DESKTOP_PROTOCOL.version, '1');
  assert.equal(DESKTOP_PROTOCOL.contractVersion, '1.0');
  assert.equal(DESKTOP_PROTOCOL.rpcPathTemplate, '/desktop/v1/rpc/{service}');
  assert.equal(CONTRACT_VERSION, snapshot.contract_version);
  assert.equal(CORE_HEADERS.length, 3);
  assert.deepEqual(
    CORE_HEADERS.map((entry) => [entry.id, entry.header, entry.requirement]),
    [
      ['protocol_version', 'X-HarnessHub-Desktop-Version', 'required'],
      ['session', 'X-HarnessHub-Desktop-Session', 'optional'],
      ['client_id', 'X-HarnessHub-Client-Id', 'optional'],
    ],
  );
  assert.deepEqual(CORE_HEADERS[1].requiredForPaths, [
    'POST /desktop/v1/session/renew',
    'DELETE /desktop/v1/session',
  ]);
  assert.equal(CORE_HEADERS[1].requiredForMethods.length, 1);
  assert.match(CORE_HEADERS[1].requiredForMethods[0], /^admin:SetForegroundBranchesAsync\(/);
  assert.equal(CORE_HEADERS[0].failureCode, 'UNSUPPORTED_CONTRACT_VERSION');
  assert.deepEqual(DESKTOP_RPC_ENVELOPE, {
    pathTemplate: '/desktop/v1/rpc/{service}',
    requestFields: ['method', 'arguments'],
    methodFormat: 'Name(ClrType,ClrType,...)',
    argumentOrder: 'CLR parameter order with CancellationToken excluded',
  });
  assert.ok(Object.isFrozen(DESKTOP_RPC_ENVELOPE));
});

test('every opt-in header is unique, versioned, and references real meta entries', () => {
  const metaNames = new Set(snapshot.meta_entries.map((entry) => entry.json_name));
  const headers = new Set();
  const ids = new Set();

  assert.equal(NEGOTIATED_HEADERS.length, 24);
  for (const entry of NEGOTIATED_HEADERS) {
    assert.equal(headers.has(entry.header), false, `duplicate header ${entry.header}`);
    headers.add(entry.header);
    assert.equal(ids.has(entry.id), false, `duplicate id ${entry.id}`);
    ids.add(entry.id);
    assert.equal(entry.version, '1');
    const constants = entry.group === 'desktop'
      ? DESKTOP_CONSTANTS
      : entry.group === 'receipts'
        ? MESSAGE_RECEIPT_CONSTANTS
        : ATTACHMENT_UPLOAD_CONSTANTS;
    assert.equal(constants[entry.headerConstant], entry.header);
    assert.equal(constants[entry.versionConstant], entry.version);
    for (const metaEntry of entry.metaEntries) {
      assert.equal(metaNames.has(metaEntry), true, `unknown meta entry ${metaEntry}`);
    }
    for (const requirement of entry.requires) {
      assert.equal(ids.has(requirement) || NEGOTIATED_HEADERS.some((item) => item.id === requirement), true);
    }
  }

  assert.equal(headers.size, 24);
  assert.equal(headers.has(DESKTOP_CONSTANTS.VersionHeader), false);
});

test('capability and response-trim groups match the documented behavior', () => {
  const byId = Object.fromEntries(NEGOTIATED_HEADERS.map((entry) => [entry.id, entry]));

  assert.deepEqual(byId.receiver_model_service_tiers.metaEntries, ['receiver_model_service_tiers']);
  assert.deepEqual(byId.receiver_model_service_tiers.responseTrims, [
    'receiver_model_settings.service_tiers',
    'route_model_settings.service_tiers',
  ]);
  assert.deepEqual(byId.conversation_features.metaEntries, [
    'friend_clones',
    'interaction_forms',
    'receiver_usage_ledger',
  ]);
  assert.deepEqual(byId.browser_previews.metaEntries, ['receiver_browser_previews', 'receiver_web_drafts']);
  assert.deepEqual(byId.receiver_directory_v2.metaEntries, [
    'receiver_directory_absolute',
    'receiver_endpoint_wait',
  ]);
  assert.deepEqual(byId.history_cards.requires, ['message_receipts']);
  assert.equal(byId.history_cards.behavior, 'adds_history_cards');
  assert.equal(byId.message_receipts.versionProperty, 'desktop_receipt_version');
  assert.deepEqual(byId.attachment_staging.limits, [
    'staged_attachments_per_message',
    'staged_attachment_bytes',
    'staged_total_bytes',
    'attachment_upload_ttl_seconds',
  ]);
});

test('negotiateDesktopHeaders reports version and opt-ins without executing anything', () => {
  const missing = negotiateDesktopHeaders();
  assert.equal(missing.versionSupported, false);
  assert.equal(missing.protocolVersion, null);
  assert.ok(Object.values(missing.capabilities).every((enabled) => enabled === false));

  const enabled = negotiateDesktopHeaders({
    'x-harnesshub-desktop-version': '1',
    'X-HarnessHub-Desktop-Session': '11111111-1111-1111-1111-111111111111',
    'X-HarnessHub-Client-Id': '22222222-2222-2222-2222-222222222222',
    'X-HarnessHub-Model-Service-Tiers': '1',
    'X-HarnessHub-Tool-Help': '1',
    'X-HarnessHub-Message-Receipts': '1',
  });
  assert.equal(enabled.versionSupported, true);
  assert.equal(enabled.sessionId, '11111111-1111-1111-1111-111111111111');
  assert.equal(enabled.clientId, '22222222-2222-2222-2222-222222222222');
  assert.equal(enabled.capabilities.receiver_model_service_tiers, true);
  assert.equal(enabled.capabilities.tool_help, true);
  assert.equal(enabled.capabilities.message_receipts, true);
  assert.equal(enabled.capabilities.history_cards, false);
  assert.equal(enabled.capabilities.browser_previews, false);
  assert.ok(Object.isFrozen(enabled));
  assert.ok(Object.isFrozen(enabled.capabilities));

  const wrong = negotiateDesktopHeaders({
    'X-HarnessHub-Desktop-Version': '2',
    'X-HarnessHub-Model-Service-Tiers': '1',
  });
  assert.equal(wrong.versionSupported, false);
  assert.equal(wrong.capabilities.receiver_model_service_tiers, true);

  const nativeHeaders = negotiateDesktopHeaders(new Headers({
    'X-HarnessHub-Desktop-Version': '1',
    'X-HarnessHub-Tool-Help': '1',
  }));
  assert.equal(nativeHeaders.versionSupported, true);
  assert.equal(nativeHeaders.capabilities.tool_help, true);

  const wrongValues = negotiateDesktopHeaders({
    'X-HarnessHub-Desktop-Version': '1',
    'X-HarnessHub-Model-Service-Tiers': '2',
    'X-HarnessHub-Tool-Help': 'yes',
  });
  assert.equal(wrongValues.capabilities.receiver_model_service_tiers, false);
  assert.equal(wrongValues.capabilities.tool_help, false);
});

test('protocol constants cover message receipts and attachment staging exactly', () => {
  assert.equal(MESSAGE_RECEIPT_CONSTANTS.Header, 'X-HarnessHub-Message-Receipts');
  assert.equal(MESSAGE_RECEIPT_CONSTANTS.HistoryCardsHeader, 'X-HarnessHub-History-Cards');
  assert.equal(MESSAGE_RECEIPT_CONSTANTS.VersionProperty, 'desktop_receipt_version');
  assert.equal(ATTACHMENT_UPLOAD_CONSTANTS.Header, 'X-HarnessHub-Attachment-Staging');
  assert.equal(ATTACHMENT_UPLOAD_CONSTANTS.Version, '1');
  assert.equal(DESKTOP_PROTOCOL.browserPreviewStreamSubprotocol, 'harnesshub.browser-frame.v1');
});
