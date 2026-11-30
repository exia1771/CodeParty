/**
 * Synthetic worker-side desktop HTTP harness: a real loopback Node HTTP server, a fixed dispatcher
 * with synthetic handlers, and an injected trusted identity context. Test-only; no business route.
 */
import http from 'node:http';

import { createDesktopHttpAdapter, createDesktopSessionRegistry } from '../../src/desktop/http/index.mjs';
import { createDesktopRpcDispatcher } from '../../src/desktop/rpc/index.mjs';

export const IDENTITY = Object.freeze({
  tenantId: '55555555-5555-5555-5555-555555555555',
  clientId: '11111111-1111-1111-1111-111111111111',
});

export function createSyntheticDesktopHttpHarness({
  extraHandlers = [],
  maxBodyBytes,
  sessions = createDesktopSessionRegistry(),
  identity = IDENTITY,
  getMeta: getMetaOverride,
  getApplicationInfo: getApplicationInfoOverride,
} = {}) {
  let currentIdentity = identity;
  const calls = [];
  const probeCalls = [];

  function meta() {
    return {
      product_name: 'Code Party',
      application_version: '0.2.0',
      contract_version: '1.0',
      server_time: '2026-01-01T00:00:00Z',
      entries: {
        updates: true,
        tool_help: true,
        model_mcp_surface: true,
        receiver_model_service_tiers: true,
        receiver_native_model_defaults: true,
        receiver_background_task_history: true,
        receiver_background_task_details: true,
        receiver_background_task_targets: true,
        receiver_display_metadata: true,
        receiver_browser_previews: true,
        receiver_web_drafts: true,
        receiver_browser_preview_stream: true,
        friend_clones: true,
        interaction_forms: true,
        receiver_usage_ledger: true,
        receiver_directory_absolute: true,
        receiver_endpoint_wait: true,
        unified_extensions: true,
        message_extension_mentions: true,
        key_vault: true,
        key_vault_website_accounts: true,
        attachment_staging: true,
        receiver_endpoint_profiles: true,
        receiver_directory_verify: true,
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

  const handlers = [
    {
      service: 'queries',
      methodKey: 'GetProjectsAsync(System.Boolean)',
      handle(args, context) {
        calls.push({ method: 'GetProjectsAsync', args, context });
        return {
          include_task_conversations: args[1],
          tenant_id: context.tenantId,
          client_id: context.clientId,
          session_id: context.sessionId,
        };
      },
    },
    ...extraHandlers,
  ];

  const dispatcher = createDesktopRpcDispatcher({ handlers });
  const adapter = createDesktopHttpAdapter({
    dispatcher,
    authorize: () => currentIdentity,
    getMeta(context) {
      probeCalls.push({ kind: 'meta', context });
      return getMetaOverride === undefined ? meta() : getMetaOverride(context);
    },
    getApplicationInfo(context) {
      probeCalls.push({ kind: 'application', context });
      return getApplicationInfoOverride === undefined
        ? { product_name: 'Code Party', contract_version: '1.0' }
        : getApplicationInfoOverride(context);
    },
    sessions,
    ...(maxBodyBytes === undefined ? {} : { maxBodyBytes }),
  });

  const server = http.createServer(adapter.handleRequest);

  return {
    server,
    adapter,
    sessions,
    calls,
    probeCalls,
    meta,
    identity,
    setIdentity(value) {
      currentIdentity = value;
    },
    async start() {
      await new Promise((resolve, reject) => {
        server.once('error', reject);
        server.listen(0, '127.0.0.1', resolve);
      });
      return `http://127.0.0.1:${server.address().port}`;
    },
    async close() {
      await new Promise((resolve, reject) => server.close((error) => (error ? reject(error) : resolve())));
      server.closeAllConnections?.();
    },
  };
}

/** Fetch helper applying the mandatory desktop version header unless overridden. */
export async function desktopFetch(baseUrl, path, { method = 'GET', headers = {}, body, signal } = {}) {
  const merged = {
    'X-HarnessHub-Desktop-Version': '1',
    ...headers,
  };
  const response = await fetch(`${baseUrl}${path}`, { method, headers: merged, body, signal });
  const text = await response.text();
  let json = null;
  if (text.length > 0) {
    try {
      json = JSON.parse(text);
    } catch {
      json = text;
    }
  }
  return { response, json, text };
}
