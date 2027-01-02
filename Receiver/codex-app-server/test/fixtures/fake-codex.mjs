import { createInterface } from 'node:readline';
import { appendFileSync } from 'node:fs';

// A synthetic server. It records method names and safe booleans only, never frames.
const [mode, audit] = process.argv.slice(2);
const routeSpeed = mode.startsWith('settings-speed-route');
const send = frame => process.stdout.write(`${JSON.stringify(frame)}\n`);
const record = event => appendFileSync(audit, `${JSON.stringify(event)}\n`);
const reply = (request, result) => send({ id: request.id, result });
const threadId = 'synthetic-thread';
const turnId = 'synthetic-turn';
let active = false;
let turnCounter = 0;
let emptyThreadCounter = 0;
let forkCounter = 0;
let threadStartCounter = 0;
let currentTurnId = turnId;
let experimentalApi = false;
let speedWithdrawn = false;
let threadSettings = { model: null, modelProvider: null, reasoningEffort: null };
const permissionStates = new Map();
const complete = (status, error) => {
  active = false;
  send({ method: 'turn/completed', params: { threadId, turn: { id: currentTurnId, status, ...(error ? { error } : {}) } } });
};

record({ argvSafe: !process.argv.some(value => value.includes('synthetic-secret')),
  homeDedicated: process.env.CODEX_HOME?.endsWith('home'),
  tokenPresent: process.env.HARNESSHUB_CODEX_TOKEN === 'synthetic-secret' });
if (mode === 'context-limits') {
  const args = process.argv.slice(4, process.argv.indexOf('app-server'));
  record({ contextOverrides: args.filter((value, index) => args[index - 1] === '-c'
    && /^model_(context_window|auto_compact_token_limit)=\d+$/.test(value)) });
}
const input = createInterface({ input: process.stdin });
input.on('line', line => {
  const request = JSON.parse(line);
  if ('jsonrpc' in request) process.exit(3);
  if (!request.method) {
    record({ responseId: request.id, decision: request.result?.decision ?? null, errorCode: request.error?.code ?? null });
    if (request.id === 'unsupported') return;
    if (mode.startsWith('approval')) complete(['accept', 'acceptForSession', 'decline'].includes(request.result?.decision) ? 'completed' : 'interrupted');
    return;
  }
  record({ method: request.method });
  if (request.method === 'synthetic/delay') {
    setTimeout(() => reply(request, { synthetic: true }), 60);
  } else if (request.method === 'synthetic/exit') {
    reply(request, {});
    if (mode === 'exit-sigterm') setTimeout(() => process.kill(process.pid, 'SIGTERM'), 5);
    else if (mode === 'exit-sigkill') setTimeout(() => process.kill(process.pid, 'SIGKILL'), 5);
    else setTimeout(() => process.exit(mode === 'exit-143' ? 143 : mode === 'exit-bad' ? 7 : 0), 5);
  } else if (request.method === 'synthetic/unknown-response') {
    send({ id: 'not-a-real-request', result: {} });
  } else if (request.method === 'synthetic/speed-withdrawal') {
    speedWithdrawn = true;
    send({ method: 'account/updated', params: { authMode: 'chatgpt' } });
    reply(request, {});
  } else if (request.method === 'initialize') {
    experimentalApi = request.params.capabilities?.experimentalApi === true;
    record({ experimentalApi });
    record({ nativeOriginator: request.params.clientInfo?.name === 'codex_cli_rs',
      integrationTitle: request.params.clientInfo?.title === 'HarnessHub Receiver' });
    if (mode === 'noise') { process.stdout.write('synthetic diagnostic\n'); return; }
    if (mode === 'acp') { send({ jsonrpc: '2.0', id: request.id, result: {} }); return; }
    if (mode === 'eof') { process.exit(0); return; }
    if (mode === 'truncated') { process.stdout.write('{"id":'); process.exit(0); return; }
    if (mode === 'error') { send({ id: request.id, error: { code: 1, message: 'synthetic-secret prompt reasoning' } }); return; }
    const agents = {
      desktop: 'Codex Desktop/0.163.0-alpha.11.2 (synthetic)',
      // 0.163+ CLI and the desktop app's codex.exe lead with the client name they were given.
      'client-agent': `${request.params.clientInfo.name}/0.164.0-alpha.11.1 (Windows 10.0.26100; x86_64) WindowsTerminal (${request.params.clientInfo.name}; 0.1.0)`,
      'settings-speed-catalog': 'codex_cli_rs/0.169.0-alpha.11.1 (synthetic)',
      'settings-speed-unavailable': 'codex_cli_rs/0.169.0-alpha.11.1 (synthetic)',
      'settings-0172': 'codex_cli_rs/0.172.0 (synthetic)',
      'approval-session-baseline': `${request.params.clientInfo.name}/0.166.0-alpha.5.1 (synthetic)`,
      'approval-session-future': `${request.params.clientInfo.name}/9.0.0 (synthetic)`,
      'approval-session-not-offered': `${request.params.clientInfo.name}/0.166.0-alpha.5.1 (synthetic)`,
    };
    if (mode.startsWith('paged-')) agents[mode] = 'codex_cli_rs/0.177.4 (synthetic)';
    reply(request, { userAgent: agents[mode] ?? (routeSpeed && mode !== 'settings-speed-route-legacy'
      ? 'codex_cli_rs/0.169.0-alpha.11.1 (synthetic)' : 'codex_cli_rs/0.135.0 (synthetic)') });
  } else if (request.method === 'account/read') {
    record({ refreshDisabled: request.params.refreshToken === false });
    reply(request, { requiresOpenaiAuth: mode !== 'settings-speed-route-unknown',
      account: mode === 'auth-start' || mode === 'followed-custom' || mode === 'settings-speed-route-unknown' ? null
      : mode.startsWith('quota') || routeSpeed && mode !== 'settings-speed-route-api'
        ? { type: 'chatgpt', email: 'private@example.invalid',
          planType: mode === 'settings-speed-route-plus' ? 'plus' : routeSpeed ? 'promax' : 'pro' }
        : { type: 'apiKey' } });
  } else if (request.method === 'account/rateLimits/read') {
    if (mode === 'quota-unavailable') { send({ id: request.id, error: { code: -1, message: 'synthetic-secret' } }); return; }
    if (mode === 'quota-unsupported') { send({ id: request.id, error: { code: -32601, message: 'synthetic-secret' } }); return; }
    if (mode === 'quota-unauthorized') { send({ id: request.id, error: { code: 401, message: 'synthetic-secret authentication required' } }); return; }
    if (mode === 'quota-rate-limited') { send({ id: request.id, error: { code: 429, message: 'synthetic-secret' } }); return; }
    reply(request, { accountId: 'synthetic-secret', rateLimits: { planType: 'pro',
      primary: { usedPercent: 63, windowDurationMins: 300, resetsAt: 2000000000 },
      secondary: { usedPercent: 18, windowDurationMins: 10080 }, credits: { unlimited: false, hasCredits: true, balance: '12.50' } } });
    send({ method: 'account/rateLimits/updated', params: { rateLimits: { primary: { usedPercent: 99 } }, accountId: 'synthetic-secret' } });
  } else if (request.method === 'configRequirements/read') {
    if (mode === 'permission-requirements-unsupported') {
      send({ id: request.id, error: { code: -32601, message: 'Unsupported metadata request' } }); return;
    }
    reply(request, { requirements: mode === 'permission-requirements-reviewer' ? { allowedApprovalsReviewers: ['user'] }
      : mode === 'permission-requirements-policy' ? { allowedApprovalPolicies: ['never'] }
        : mode === 'permission-requirements-sandbox' ? { allowedSandboxModes: ['read-only'] }
          : mode === 'permission-requirements-legacy' ? { allowedApprovalsReviewers: ['guardian_subagent'] }
            : mode === 'settings-speed-route-managed' ? { featureRequirements: { fast_mode: false, ultrafast_mode: false } }
              : mode === 'settings-speed-route-no-ultrafast' ? { featureRequirements: { ultrafast_mode: false } } : null });
  } else if (request.method === 'thread/settings/update') {
    if (!experimentalApi) {
      send({ id: request.id, error: { code: -32600, message: 'thread/settings/update requires experimentalApi capability' } }); return;
    }
    if (mode === 'permission-live-reject') {
      send({ id: request.id, error: { code: -32600, message: 'synthetic-private rejection' } }); return;
    }
    if (mode === 'settings-0172-reject') {
      send({ id: request.id, error: { code: -32600, message: 'synthetic model rejection' } }); return;
    }
    if (mode !== 'settings-0172-ignore' && (request.params.model !== undefined || request.params.reasoningEffort !== undefined)) {
      threadSettings = { ...threadSettings,
        ...(request.params.model !== undefined ? { model: request.params.model } : {}),
        ...(request.params.reasoningEffort !== undefined ? { reasoningEffort: request.params.reasoningEffort } : {}) };
    }
    reply(request, {});
    if (mode === 'permission-live-ack') return;
    const state = { ...permissionStates.get(request.params.threadId), ...request.params };
    permissionStates.set(request.params.threadId, state);
    send({ method: 'thread/settings/updated', params: { threadId: request.params.threadId, threadSettings: state } });
  } else if (request.method === 'synthetic/complete') {
    complete('completed'); reply(request, {});
  } else if (request.method === 'synthetic/permission-settings') {
    const state = permissionStates.get(request.params.threadId) ?? permissionStates.get(threadId);
    send({ method: 'thread/settings/updated', params: { threadId: request.params.threadId,
      threadSettings: { ...state, approvalsReviewer: request.params.reviewer,
        ...(request.params.widen ? { sandboxPolicy: { type: 'dangerFullAccess' } } : {}) } } });
    reply(request, {});
  } else if (request.method === 'config/read' && mode.startsWith('permission-')) {
    reply(request, { config: { model_provider: 'synthetic', ...(mode === 'permission-live-windows' ? {} : { windows: { sandbox: 'elevated' } }) } });
  } else if (request.method === 'config/read') {
    reply(request, { config: { model_provider: routeSpeed ? 'openai' : mode.startsWith('settings-config-null') ? null : 'synthetic',
      ...(mode === 'followed-custom' ? { model_providers: { synthetic: { requires_openai_auth: false } } } : {}),
      ...(mode === 'native-default-config' ? { model: 'synthetic-model', model_reasoning_effort: 'high' } : {}),
      ...(mode === 'settings-speed-catalog' ? { service_tier: 'fast', models: { new_thread: { service_tier: 'ultrafast' } } } : {}) } });
  } else if (request.method === 'model/list') {
    if (mode === 'settings-catalog-invalid') { reply(request, { data: null }); return; }
    if (mode === 'settings-catalog-loop') { reply(request, { data: [], nextCursor: 'repeated' }); return; }
    if (mode === 'settings-paged' && !request.params.cursor) { reply(request, { data: [], nextCursor: 'next' }); return; }
    const catalog = [{ id: 'synthetic-catalog-id', model: 'synthetic-model',
      ...(mode === 'native-default-catalog' ? { isDefault: true, defaultReasoningEffort: 'medium' } : {}),
      ...(mode === 'settings-speed-catalog' ? {
        serviceTiers: [{ id: 'fast' }, { id: 'ultrafast' }], defaultServiceTier: 'default',
      } : {}),
      ...(routeSpeed && !speedWithdrawn ? {
        serviceTiers: [{ id: 'priority' }, { id: 'future-tier' }, { id: 'ultrafast' }], defaultServiceTier: 'default',
        ...(mode === 'settings-speed-route-hidden' ? { hidden: true } : {}),
      } : {}),
      supportedReasoningEfforts: [{ reasoningEffort: 'medium' }, { reasoningEffort: 'high' }] }];
    if (mode === 'settings-0172') catalog.push({ id: 'synthetic-other-id', model: 'synthetic-other',
      supportedReasoningEfforts: [{ reasoningEffort: 'medium' }, { reasoningEffort: 'high' }] });
    reply(request, { data: catalog, nextCursor: null });
  } else if (request.method === 'thread/start' || request.method === 'thread/resume' || request.method === 'thread/fork') {
    if (mode === 'permission-server-reject') {
      send({ id: request.id, error: { code: -32600, message: 'synthetic-secret managed rejection' } }); return;
    }
    const defaultProbe = mode.startsWith('settings-config-null') && request.method === 'thread/start'
      && request.params.model === null && request.params.modelProvider == null;
    if (defaultProbe && mode === 'settings-config-null-probe-rejected') {
      send({ id: request.id, error: { code: -32600, message: 'synthetic-secret' } }); return;
    }
    if (mode === 'settings-fork-rejected' && request.method === 'thread/fork') {
      send({ id: request.id, error: { code: -32600, message: 'synthetic-secret' } }); return;
    }
    if (mode === 'settings-reject') { send({ id: request.id, error: { code: -1, message: 'synthetic-secret' } }); return; }
    if (mode === 'resume-missing' && request.method === 'thread/resume') {
      send({ id: request.id, error: { code: -32600, message: 'no rollout found for thread id synthetic-secret' } }); return;
    }
    if (mode === 'workspace-cwd') record({ requestedWorkspace: request.params.cwd?.endsWith('per-thread-workspace') === true });
    if (mode === 'auth') { send({ id: request.id, error: { code: 401, message: 'synthetic-secret authentication required' } }); return; }
    const server = request.params.config?.mcp_servers?.harnesshub;
    record({ mcpConfigured: server?.url === 'http://127.0.0.1:65500/mcp'
      && server?.bearer_token_env_var === 'HARNESSHUB_CODEX_TOKEN' && server?.required === true,
    hubToolsApproved: server?.default_tools_approval_mode === 'approve',
    channelInstructions: typeof request.params.developerInstructions === 'string'
      && request.params.developerInstructions.includes('messages_send')
      && request.params.developerInstructions.includes('interactions_create'),
    configSafe: !JSON.stringify(request.params).includes('synthetic-secret'),
    sandbox: request.params.sandbox, approvalsReviewer: request.params.approvalsReviewer,
    multiAgent: request.params.config?.features?.multi_agent === true,
    concurrentSummaries: request.params.config?.features?.concurrent_reasoning_summaries,
    updatePlan: request.params.config?.tools?.update_plan?.enabled === true });
    let metadata = mode === 'metadata-private'
      ? { model: 'synthetic-secret', modelProvider: 'bad\nprovider', reasoningEffort: 'x'.repeat(65) }
      : ['metadata', 'metadata-metrics'].includes(mode) ? { model: 'synthetic-model', modelProvider: 'synthetic', reasoningEffort: request.method === 'thread/resume' ? 'high' : 'medium' } : {};
    if (mode === 'followed-custom') metadata = { model: 'synthetic-followed-model', modelProvider: 'synthetic' };
    if (mode.startsWith('settings')) {
      record({ modelConfigured: request.params.model === 'synthetic-model',
        providerConfigured: request.params.modelProvider === 'synthetic-provider',
        requestedProvider: request.params.modelProvider,
        effortConfigured: request.params.config?.model_reasoning_effort === 'high' });
      metadata = { model: mode === 'settings-ignore-model' || mode === 'settings-inherited-unavailable' ? 'other-model' : request.params.model ?? 'synthetic-model',
        modelProvider: mode === 'settings-ignore-provider' ? 'other-provider' : request.params.modelProvider ?? 'synthetic', reasoningEffort: mode === 'settings-ignore-effort'
          || (mode === 'settings-resume-ignore' && request.method === 'thread/resume') ? 'medium'
          : request.params.config?.model_reasoning_effort ?? 'medium' };
      if (defaultProbe && mode === 'settings-config-null-probe-unconfirmed') metadata.modelProvider = 'bad\nprovider';
      if (routeSpeed) {
        const received = request.params.serviceTier ?? null;
        const explicit = Object.hasOwn(request.params, 'serviceTier');
        record({ openedSpeed: received, explicitOpenSpeed: explicit });
        metadata.modelProvider = request.params.modelProvider ?? 'openai';
        metadata.serviceTier = mode === 'settings-speed-route-rejected' ? 'default'
          : explicit ? received ?? 'default' : mode === 'settings-speed-route-inherited' ? 'priority' : null;
      }
    }
    if (mode.startsWith('permission-')) {
      const { cwd, approvalPolicy, sandbox, config } = request.params;
      const write = config?.sandbox_workspace_write;
      record({ permissionSandbox: sandbox, permissionApproval: approvalPolicy, permissionReviewer: request.params.approvalsReviewer, permissionConfig: write,
        configuredWindowsPreserved: config?.windows === undefined, configuredWindowsSandbox: config?.windows?.sandbox ?? null });
      Object.assign(metadata, { cwd, approvalPolicy, approvalsReviewer: request.params.approvalsReviewer,
        sandbox: sandbox === 'danger-full-access' ? { type: 'dangerFullAccess' } : {
          type: 'workspaceWrite', writableRoots: mode === 'permission-extra-root' ? ['synthetic-extra'] : write?.writable_roots,
          networkAccess: write?.network_access, excludeTmpdirEnvVar: write?.exclude_tmpdir_env_var, excludeSlashTmp: write?.exclude_slash_tmp,
        } });
      if (mode === 'permission-reviewer-missing' || mode === 'permission-resume-reviewer-missing' && request.method === 'thread/resume')
        delete metadata.approvalsReviewer;
      else if (mode === 'permission-reviewer-wrong') metadata.approvalsReviewer = request.params.approvalsReviewer === 'user' ? 'auto_review' : 'user';
      else if (mode === 'permission-reviewer-legacy') metadata.approvalsReviewer = 'guardian_subagent';
    }
    const openedThreadId = request.method === 'thread/fork' ? `synthetic-fork-${++forkCounter}`
      : request.params.threadId ?? (mode === 'settings-empty-thread' || mode === 'settings-speed-route-empty' ? `synthetic-empty-${++emptyThreadCounter}`
        : mode.startsWith('settings-config-null') && ++threadStartCounter > 1 ? `synthetic-new-${threadStartCounter}` : threadId);
    if (mode.startsWith('permission-')) permissionStates.set(openedThreadId, { ...metadata, sandboxPolicy: metadata.sandbox });
    threadSettings = { model: metadata.model ?? null, modelProvider: metadata.modelProvider ?? null,
      reasoningEffort: metadata.reasoningEffort ?? null };
    if (mode.startsWith('paged-') || mode === 'legacy-history') {
      const { excludeTurns, initialTurnsPage } = request.params;
      record({ opening: request.method, excludeTurns, initialTurnsPage });
      const resumed = request.method === 'thread/resume';
      const running = resumed && mode === 'paged-active';
      const turn = { id: turnId, status: running ? 'inProgress' : 'completed', items: [] };
      const turns = excludeTurns || request.method === 'thread/start' ? [] : [turn];
      if (turns.length && mode === 'paged-long') turn.items.push({ text: 'x'.repeat(17 * 1024 * 1024) });
      reply(request, { thread: { id: openedThreadId, turns,
        status: { type: running || resumed && mode === 'paged-missing' ? 'active' : 'idle' } },
        ...(initialTurnsPage ? { initialTurnsPage: { data: [turn] } } : {}) });
      return;
    }
    reply(request, { thread: { id: openedThreadId,
      turns: mode === 'settings-active' ? [{ id: 'synthetic-active', status: 'inProgress' }] : [] }, ...metadata });
  } else if (request.method === 'thread/read') {
    reply(request, { thread: { id: request.params.threadId ?? threadId, ...threadSettings } });
  } else if (request.method === 'turn/start') {
    record({ turnSummary: request.params.summary ?? null });
    if (mode.startsWith('settings-speed')) record({ submittedSpeed: request.params.serviceTierForTurn, persistentSpeed: Object.hasOwn(request.params, 'serviceTier') });
    if (mode.startsWith('permission-')) record({ turnPermissionApproval: request.params.approvalPolicy,
      turnPermissionReviewer: request.params.approvalsReviewer,
      turnPermissionSandbox: request.params.sandboxPolicy, turnWorkspace: request.params.cwd?.endsWith('workspace') === true });
    if (mode.startsWith('settings')) record({ turnModelConfigured: request.params.model === 'synthetic-model', turnEffortConfigured: request.params.effort === 'high' });
    if (mode === 'turn-error') { send({ id: request.id, error: { code: -1, message: 'synthetic-secret' } }); return; }
    active = true;
    currentTurnId = turnCounter++ ? `synthetic-turn-${turnCounter}` : turnId;
    if (mode === 'metrics') {
      const ownedTurnId = currentTurnId;
      const item = (phase, value, route = {}) => send({ method: `item/${phase}`, params: {
        threadId, turnId: ownedTurnId, item: { ...value, arguments: 'synthetic-secret',
          command: 'synthetic-secret', result: 'synthetic-secret', text: 'synthetic-secret' }, ...route,
      } });
      const started = id => send({ method: 'turn/started', params: { threadId, turn: { id, status: 'inProgress' } } });
      // Nothing from another turn may claim the pending prompt, even before its response.
      started('old-unowned-turn');
      item('started', { id: 'foreign', type: 'commandExecution' }, { threadId: 'foreign-thread' });
      item('completed', { id: 'old-item', type: 'commandExecution', status: 'failed' }, { turnId: 'old-unowned-turn' });
      started(ownedTurnId);
      started(ownedTurnId);
      const reroute = (toModel, route = {}) => send({ method: 'model/rerouted', params: {
        threadId, turnId: ownedTurnId, toModel, fromModel: 'synthetic-secret', reason: 'synthetic-secret', ...route,
      } });
      reroute('old-model', { turnId: 'old-unowned-turn' });
      reroute('foreign-model', { threadId: 'foreign-thread' });
      reroute('first-model');
      reroute('actual-model');
      reroute('synthetic-secret');
      reroute('bad\nmodel');
      item('started', { id: 'shell', type: 'commandExecution' });
      item('started', { id: 'shell', type: 'commandExecution' });
      reply(request, { turn: { id: ownedTurnId, status: 'inProgress' } });
      item('completed', { id: 'shell', type: 'commandExecution', status: 'completed', durationMs: 17 });
      item('completed', { id: 'shell', type: 'commandExecution', status: 'failed', durationMs: 99 });
      item('started', { id: 'shell', type: 'commandExecution' });
      for (const value of [
        { id: 'file', type: 'fileChange', status: 'declined', durationMs: -1 },
        { id: 'hub', type: 'mcpToolCall', server: 'harnesshub', tool: 'synthetic-secret', status: 'failed', durationMs: 0 },
        { id: 'mcp', type: 'mcpToolCall', server: 'synthetic-secret', tool: 'synthetic-secret', status: 'completed', durationMs: '17' },
        { id: 'dynamic', type: 'dynamicToolCall', status: 'completed', durationMs: Number.MAX_SAFE_INTEGER + 1 },
        { id: 'delegate', type: 'collabAgentToolCall', status: 'interrupted' },
        { id: 'web', type: 'webSearch' },
        { id: 'image', type: 'imageView' },
        { id: 'compact', type: 'contextCompaction' },
        { id: 'unexpected-status', type: 'dynamicToolCall', status: '__proto__' },
      ]) item('completed', value);
      item('completed', { id: 'compact', type: 'contextCompaction' });
      item('completed', { id: 'reasoning', type: 'reasoning' });
      item('completed', { id: 'unknown-item', type: '__proto__' });
      item('completed', { id: 'synthetic-secret', type: 'commandExecution' });
      item('completed', { id: 'old-usage', type: 'commandExecution' }, { turnId: 'old-unowned-turn' });
      setTimeout(() => {
        // The start response is confirmed now: an old usage sample must be dropped.
        send({ method: 'thread/tokenUsage/updated', params: { threadId, turnId: 'old-unowned-turn',
          tokenUsage: { total: { inputTokens: 99 }, modelContextWindow: 1000 } } });
        reroute('actual-model');
        reroute('late-old-model', { turnId: 'old-unowned-turn' });
        complete('completed');
        complete('completed');
        started(ownedTurnId);
        item('completed', { id: 'late-item', type: 'commandExecution', status: 'failed' });
        reroute('after-completion-model');
      }, 20);
      return;
    }
    if (mode === 'live-work') {
      const owned = currentTurnId;
      const note = (method, params) => send({ method, params: { threadId, turnId: owned, ...params } });
      note('turn/plan/updated', { plan: [{ step: 'Synthetic streaming step', status: 'inProgress' }] });
      note('item/started', { item: { type: 'reasoning', id: 'stream-thought', summary: [], content: ['PRIVATE_RAW_REASONING'] } });
      note('item/reasoning/summaryTextDelta', { itemId: 'foreign', turnId: 'old-turn', summaryIndex: 0, delta: 'PRIVATE_FOREIGN' });
      note('item/reasoning/summaryTextDelta', { itemId: 'stream-thought', summaryIndex: 0, delta: 'Synthetic live ' });
      reply(request, { turn: { id: owned, status: 'inProgress' } });
      setTimeout(() => {
        note('item/reasoning/summaryTextDelta', { itemId: 'stream-thought', summaryIndex: 0, delta: 'summary.' });
        note('item/reasoning/textDelta', { itemId: 'stream-thought', contentIndex: 0, delta: 'PRIVATE_RAW_REASONING' });
        note('item/completed', { item: { type: 'reasoning', id: 'stream-thought', summary: ['Synthetic canonical summary.'], content: ['PRIVATE_RAW_REASONING'] } });
        note('item/started', { item: { type: 'commandExecution', id: 'stream-command', command: 'synthetic command', status: 'inProgress' } });
        note('item/commandExecution/outputDelta', { itemId: 'stream-command', delta: 'PRIVATE_COMMAND_OUTPUT' });
        note('item/completed', { item: { type: 'commandExecution', id: 'stream-command', command: 'synthetic command', status: 'completed', aggregatedOutput: 'PRIVATE_COMMAND_OUTPUT' } });
        note('item/started', { item: { type: 'agentMessage', id: 'stream-answer', text: '', phase: 'final_answer' } });
        note('item/agentMessage/delta', { itemId: 'stream-answer', delta: 'PRIVATE_REPLY' });
        note('item/completed', { item: { type: 'agentMessage', id: 'stream-answer', text: 'PRIVATE_REPLY', phase: 'final_answer' } });
        complete('completed');
        note('item/reasoning/summaryTextDelta', { itemId: 'stream-thought', summaryIndex: 0, delta: 'PRIVATE_LATE' });
      }, 100);
      return;
    }
    if (mode === 'work') {
      // receivers.work shapes (codex-cli 0.163.0 generated schema). Private output, raw
      // reasoning, arguments and results are synthetic-secret and must never be projected.
      const owned = currentTurnId;
      const note = (method, params) => send({ method, params: { threadId, turnId: owned, ...params } });
      const item = (phase, value, extra = {}) => note(`item/${phase}`, { item: value, ...(phase === 'started' ? { startedAtMs: 1000 } : { completedAtMs: 1500 }), ...extra });
      note('turn/plan/updated', { explanation: 'synthetic-secret', plan: [{ step: 'Inspect', status: 'inProgress' }, { step: 'Patch', status: 'pending' }] });
      item('started', { type: 'commandExecution', id: 'foreign', command: 'synthetic-secret', commandActions: [], cwd: '/', status: 'inProgress' }, { turnId: 'old-unowned-turn' });
      const command = { type: 'commandExecution', id: 'cmd', command: 'git status', cwd: process.cwd(), status: 'inProgress',
        commandActions: [{ type: 'read', command: 'cat src/a.js', name: 'a.js', path: 'src/a.js' }], aggregatedOutput: 'synthetic-secret' };
      item('started', command);
      reply(request, { turn: { id: owned, status: 'inProgress' } });
      item('completed', { ...command, status: 'failed', exitCode: 1, durationMs: 42 });
      item('completed', { type: 'reasoning', id: 'think', summary: ['FAKE-SUMMARY one', 'two'], content: ['synthetic-secret'] });
      note('turn/plan/updated', { plan: [{ step: 'Inspect', status: 'completed' }, { step: 'Patch', status: 'inProgress' }] });
      item('completed', { type: 'fileChange', id: 'patch', status: 'completed', changes: [
        { path: 'src/a.js', kind: { type: 'update', move_path: null }, diff: '@@ -1,2 +1,3 @@\n-a\n+b\n+c\n keep\n' },
        { path: 'new.txt', kind: { type: 'add' }, diff: 'x\ny\n' },
        { path: 'old.txt', kind: { type: 'update', move_path: 'renamed.txt' }, diff: '' }] });
      item('completed', { type: 'mcpToolCall', id: 'hub', server: 'harnesshub', tool: 'messages_send', status: 'completed',
        arguments: 'synthetic-secret', result: { content: 'synthetic-secret' }, durationMs: 7 });
      item('completed', { type: 'webSearch', id: 'web', query: 'FAKE query', action: { type: 'openPage', url: 'https://example.invalid/page' } });
      item('completed', { type: 'agentMessage', id: 'answer', text: 'synthetic-secret', phase: 'final_answer' });
      setTimeout(() => complete('completed'), 10);
      return;
    }
    if (mode === 'background') {
      // Background tasks (codex-cli 0.163.0 generated schema): collab sub-agents, their own
      // thread's turn and items, and subAgentActivity. All text is fixed fake text.
      const owned = currentTurnId;
      const note = (method, params, thread = threadId) => send({ method, params: { threadId: thread, ...params } });
      const item = (phase, value, thread = threadId, turn = owned) => note(`item/${phase}`, { turnId: turn, item: value }, thread);
      const spawn = { type: 'collabAgentToolCall', id: 'spawn-1', tool: 'spawnAgent', status: 'inProgress', senderThreadId: threadId,
        receiverThreadIds: [], prompt: 'FAKE-PROMPT inspect the parser\nsecond line', model: 'fake-mini', reasoningEffort: 'low', agentsStates: {} };
      item('started', spawn);
      reply(request, { turn: { id: owned, status: 'inProgress' } });
      note('thread/started', { thread: { id: 'helper-a', parentThreadId: threadId, preview: 'FAKE' } });
      note('thread/started', { thread: { id: 'stranger-child', parentThreadId: 'other-thread', preview: 'FAKE' } });
      item('completed', { ...spawn, status: 'completed', receiverThreadIds: ['helper-a'],
        agentsStates: { 'helper-a': { status: 'pendingInit', message: null } } });
      // The helper's own thread: its turn and items count as activity, never as route work.
      note('turn/started', { turn: { id: 'child-turn', status: 'inProgress' } }, 'helper-a');
      const command = { type: 'commandExecution', id: 'c1', command: 'git status', cwd: '/workspace/nested', status: 'inProgress', commandActions: [] };
      item('started', command, 'helper-a', 'child-turn');
      const completedCommand = { ...command, status: 'completed', exitCode: 0, durationMs: 42,
        commandActions: [{ type: 'read', path: 'src/input.js' }, { type: 'read' },
          { type: 'search', query: 'PRIVATE_HELPER_QUERY' }, { type: 'listFiles' }, { type: 'unknown', command: 'PRIVATE_HELPER_ARG' }],
        aggregatedOutput: 'PRIVATE_HELPER_STDOUT', command: 'PRIVATE_HELPER_COMPLETED_COMMAND' };
      item('completed', completedCommand, 'helper-a', 'child-turn');
      item('completed', completedCommand, 'helper-a', 'child-turn');
      item('completed', { type: 'reasoning', id: 'c-think', summary: ['FAKE-SUMMARY'] }, 'helper-a', 'child-turn');
      item('completed', { type: 'mcpToolCall', id: 'c2', server: 'harnesshub', tool: 'messages_send', status: 'completed',
        arguments: { body: 'PRIVATE_HELPER_MESSAGE' }, result: { content: [{ type: 'text',
          text: JSON.stringify({ data: { message_id: '12345678-1234-1234-1234-123456789abc' } }) }] } }, 'helper-a', 'child-turn');
      item('completed', { type: 'fileChange', id: 'c3', status: 'completed', changes: [
        { path: 'src/one.js', kind: { type: 'add' }, diff: 'PRIVATE_HELPER_DIFF' },
        { path: 'src/two.js', kind: { type: 'add' }, diff: 'PRIVATE_HELPER_DIFF' },
      ] }, 'helper-a', 'child-turn');
      item('completed', { type: 'agentMessage', id: 'c-answer', text: 'FAKE', phase: 'final_answer' }, 'helper-a', 'child-turn');
      note('turn/completed', { turn: { id: 'child-turn', status: 'completed' } }, 'helper-a');
      item('completed', { type: 'commandExecution', id: 's1', command: 'FAKE-STRANGER', status: 'completed', commandActions: [] }, 'stranger-child', 'x');
      item('completed', { type: 'subAgentActivity', id: 'act-1', kind: 'interacted', agentThreadId: 'helper-a',
        agentPath: '/root/helper_a', model: 'fake-mini', reasoningEffort: 'low' });
      item('completed', { type: 'collabAgentToolCall', id: 'wait-1', tool: 'wait', status: 'completed', senderThreadId: threadId,
        receiverThreadIds: ['helper-a', 'helper-b'], prompt: null, model: null, reasoningEffort: null,
        agentsStates: { 'helper-a': { status: 'completed', message: 'FAKE-ANSWER done' }, 'helper-b': { status: 'errored', message: 'FAKE-ERROR' } } });
      item('completed', { type: 'agentMessage', id: 'answer', text: 'FAKE', phase: 'final_answer' });
      setTimeout(() => {
        complete('completed');
        // After the route's turn ended: helpers keep reporting.
        item('completed', { type: 'collabAgentToolCall', id: 'close-1', tool: 'closeAgent', status: 'completed', senderThreadId: threadId,
          receiverThreadIds: ['helper-a'], prompt: null, model: null, reasoningEffort: null,
          agentsStates: { 'helper-a': { status: 'shutdown', message: null } } }, threadId, 'later-turn');
        item('completed', { type: 'subAgentActivity', id: 'act-2', kind: 'started', agentThreadId: 'helper-c', agentPath: '/root/helper_c', model: null },
          threadId, 'later-turn');
      }, 10);
      return;
    }
    if (mode === 'early') {
      complete('completed');
      send({ method: 'item/completed', params: { threadId, turnId: currentTurnId,
        item: { id: 'too-late-early-item', type: 'commandExecution', status: 'failed' } } });
      setTimeout(() => reply(request, { turn: { id: currentTurnId, status: 'inProgress' } }), 15);
      return;
    }
    send({ method: 'turn/started', params: { threadId, turn: { id: currentTurnId, status: 'inProgress' } } });
    reply(request, { turn: { id: currentTurnId, status: 'inProgress' } });
    if (['metadata', 'metadata-private', 'metadata-metrics'].includes(mode)) {
      send({ method: 'thread/tokenUsage/updated', params: { threadId, turnId: currentTurnId,
        tokenUsage: { last: { inputTokens: 120, cachedInputTokens: 20, outputTokens: 12, reasoningOutputTokens: 3, totalTokens: 132,
          privateText: 'synthetic-secret' }, total: { inputTokens: 400, cachedInputTokens: 60, outputTokens: 40, reasoningOutputTokens: -1,
          totalTokens: Number.MAX_SAFE_INTEGER + 1, cacheWriteInputTokens: 'synthetic-secret' }, modelContextWindow: 128000,
          rawReasoning: 'synthetic-secret' }, privateText: 'synthetic-secret' } });
    }
    if (mode === 'metadata-metrics') {
      const item = (phase, value) => send({ method: `item/${phase}`, params: { threadId, turnId: currentTurnId, item: value } });
      item('started', { type: 'commandExecution', id: 'tool', status: 'inProgress', command: 'PRIVATE_METRIC_COMMAND', cwd: '/PRIVATE_METRIC_PATH' });
      item('completed', { type: 'contextCompaction', id: 'compact' });
      item('completed', { type: 'commandExecution', id: 'tool', status: 'completed', durationMs: 12, aggregatedOutput: 'PRIVATE_METRIC_RESULT' });
      send({ method: 'model/rerouted', params: { threadId, turnId: currentTurnId, toModel: 'synthetic-effective', reason: 'PRIVATE_METRIC_REASON' } });
    }
    if (mode === 'retrying') {
      // Two connection failures Codex will retry, a repeat of the first, then the turn completes.
      const fail = (willRetry, info) => send({ method: 'error', params: { threadId, turnId: currentTurnId, willRetry,
        error: { message: 'synthetic-secret upstream text', codexErrorInfo: info } } });
      fail(true, { responseStreamConnectionFailed: { httpStatusCode: null } });
      fail(true, { responseStreamConnectionFailed: { httpStatusCode: null } });
      fail(true, 'rateLimitExceeded');
      setTimeout(() => complete('completed'), 20);
      return;
    }
    if (mode === 'retrying-recovered') {
      const fail = (willRetry, info) => send({ method: 'error', params: { threadId, turnId: currentTurnId, willRetry,
        error: { message: 'synthetic-secret upstream text', codexErrorInfo: info } } });
      fail(true, { responseStreamDisconnected: {} });
      send({ method: 'item/reasoning/summaryTextDelta', params: { threadId, turnId: currentTurnId, itemId: 'r1', delta: 'resumed' } });
      fail(true, { httpConnectionFailed: { httpStatusCode: null } });
      send({ method: 'thread/tokenUsage/updated', params: { threadId, turnId: currentTurnId,
        tokenUsage: { last: { inputTokens: 10, outputTokens: 5, totalTokens: 15 }, total: { inputTokens: 10, outputTokens: 5, totalTokens: 15 }, modelContextWindow: 128000 } } });
      setTimeout(() => complete('completed'), 20);
      return;
    }
    if (mode === 'retrying-persistent') {
      const fail = (willRetry, info) => send({ method: 'error', params: { threadId, turnId: currentTurnId, willRetry,
        error: { message: 'synthetic-secret upstream text', codexErrorInfo: info } } });
      fail(true, { responseStreamDisconnected: {} });
      fail(true, { responseStreamDisconnected: {} });
      fail(false, { responseStreamDisconnected: {} });
      setTimeout(() => complete('failed', { codexErrorInfo: { responseStreamDisconnected: {} } }), 20);
      return;
    }
    if (mode === 'final-answer' || mode === 'commentary-only') {
      // The text itself never matters to the receiver, only whether a final answer was written.
      const phase = mode === 'final-answer' ? 'final_answer' : 'commentary';
      send({ method: 'item/completed', params: { threadId, turnId: currentTurnId, item: { type: 'agentMessage', id: 'm1', phase, text: 'synthetic answer' } } });
      setTimeout(() => complete('completed'), 10);
      return;
    }
    if (mode === 'elicit') {
      send({ id: 'elicit-1', method: 'mcpServer/elicitation/request', params: { threadId, turnId: currentTurnId, serverName: 'harnesshub', mode: 'form', message: 'synthetic-secret', requestedSchema: {} } });
      setTimeout(() => complete('completed'), 20);
      return;
    }
    if (mode.startsWith('approval')) {
      send({ id: 'unsupported', method: 'item/permissions/requestApproval', params: { threadId, turnId: currentTurnId } });
      const file = mode === 'approval-file';
      send({ id: 'approval-42', method: `item/${file ? 'fileChange' : 'commandExecution'}/requestApproval`,
        params: { threadId, turnId: currentTurnId, itemId: 'synthetic-item',
          command: mode === 'approval-inline' ? 'tool --api_key=unknown-synthetic-value' : 'echo synthetic-secret',
          cwd: process.cwd(), reason: 'synthetic reason', startedAtMs: 1,
          ...(mode === 'approval-session-explicit' ? { availableDecisions: ['accept', 'acceptForSession', 'decline', 'cancel'] } : {}),
          ...(mode === 'approval-session-not-offered' ? { availableDecisions: ['accept', 'decline', 'cancel'] } : {}),
        } });
    } else if (mode === 'auth-turn') complete('failed', { message: 'synthetic-secret authentication required' });
    else if (mode === 'failed-turn') complete('failed', { message: 'synthetic-secret unrelated model failure' });
    else if (mode === 'turn-eof') process.exit(7);
    else if (!['hold', 'permission-live-hold', 'settings-speed-route-hold', 'cancel-eof', 'unsubscribe-fail', 'finish-during-interrupt'].includes(mode) && !mode.startsWith('steer-')) {
      process.stderr.write('synthetic-secret'.repeat(100_000));
      setTimeout(() => complete('completed'), 10);
    }
  } else if (request.method === 'turn/steer') {
    record({ steerMatched: request.params.threadId === threadId && request.params.expectedTurnId === currentTurnId
      && request.params.input[0].type === 'text' && (mode === 'steer-images'
        ? request.params.input.length === 2 && request.params.input[1].type === 'image'
          && request.params.input[1].url === 'data:image/png;base64,iVBORw0KGgo='
        : request.params.input.length === 1) });
    if (mode === 'steer-unsupported') send({ id: request.id, error: { code: -32601, message: 'Synthetic unsupported method' } });
    else if (mode === 'steer-ended') send({ id: request.id, error: { code: -32600, message: 'no active turn' } });
    else reply(request, { turnId: mode === 'steer-uncertain' ? 'synthetic-other-turn' : currentTurnId });
  } else if (request.method === 'turn/interrupt') {
    if (mode === 'cancel-eof') { process.exit(9); return; }
    if (mode === 'finish-during-interrupt') {
      setTimeout(() => complete('completed'), 10);
      setTimeout(() => reply(request, {}), 50);
      return;
    }
    reply(request, {});
    setTimeout(() => { record({ terminal: true }); complete('interrupted'); }, 70);
  } else if (request.method === 'thread/unsubscribe') {
    record({ unsubscribedAfterTerminal: !active });
    if (mode === 'unsubscribe-fail') send({ id: request.id, error: { code: 1, message: 'synthetic-secret' } });
    else if (mode === 'unsubscribe-unexpected') reply(request, { status: 'unexpected-synthetic-status' });
    else if (mode === 'exit-during-close') process.exit(143);
    else reply(request, { status: 'unsubscribed' });
  }
});
