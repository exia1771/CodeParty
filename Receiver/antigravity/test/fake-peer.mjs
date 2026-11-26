// Mock ACP Peer for Antigravity unit and connector integration tests.
import { EventEmitter } from 'node:events';

const clone = value => JSON.parse(JSON.stringify(value));

function modelOptions() {
  return [
    { value: 'gemini-4-argon', name: 'Gemini 4 Argon' },
    { value: 'gemini-3.8-flash', name: 'Gemini 3.8 Flash' },
    { value: 'gemini-3.1-pro', name: 'Gemini 3.1 Pro' },
  ];
}

function effortOptions(model) {
  return model === 'gemini-3.1-pro'
    ? [{ value: 'low', name: 'Low' }, { value: 'high', name: 'High' }]
    : [{ value: 'low', name: 'Low' }, { value: 'medium', name: 'Medium' }, { value: 'high', name: 'High' }];
}

export function defaultConfigOptions(model = 'gemini-3.1-pro', effort = 'low', mode = 'default') {
  return [
    { id: 'model', name: 'Model', category: 'model', type: 'select', currentValue: model, options: modelOptions() },
    { id: 'thought_level', name: 'Thinking Level', category: 'thought_level', type: 'select',
      currentValue: effort, options: effortOptions(model) },
    { id: 'mode', name: 'Mode', category: 'mode', type: 'select', currentValue: mode,
      options: [{ value: 'default', name: 'Default' }, { value: 'accept-edits', name: 'Accept edits' },
        { value: 'plan', name: 'Plan' }] },
  ];
}

export function defaultCapabilities() {
  return {
    loadSession: true,
    promptCapabilities: { image: true, audio: false, embeddedContext: true },
    sessionCapabilities: { resume: {}, close: {}, load: {}, list: {}, additionalDirectories: {} },
    _meta: { antigravity: { tier: true, systemPrompt: { append: true } } },
  };
}

export class FakeAcpPeer extends EventEmitter {
  constructor(options = {}) {
    super();
    this.protocolVersion = 'protocolVersion' in options ? options.protocolVersion : 1;
    this.agentName = 'agentName' in options ? options.agentName : 'Antigravity ACP Server';
    this.version = 'version' in options ? options.version : '1.5.5';
    this.capabilities = 'capabilities' in options ? options.capabilities : defaultCapabilities();
    this.onPrompt = options.onPrompt ?? null;
    this.onResume = options.onResume ?? null;
    this.configOptionsFactory = options.configOptionsFactory ?? defaultConfigOptions;
    this.requests = [];
    this.notifications = [];
    this.closed = false;
    this.nextSessionSeq = 0;
    this.sessions = new Map();
    this.activePrompts = new Map();
  }

  async request(method, params = {}) {
    if (this.closed) {
      throw Object.assign(new Error('Peer is closed'), { code: 'PEER_CLOSED' });
    }
    this.requests.push({ method, params: clone(params) });

    if (method === 'initialize') {
      return {
        protocolVersion: this.protocolVersion,
        agentInfo: this.agentName === null && this.version === null
          ? undefined
          : {
              ...(this.agentName !== null ? { name: this.agentName } : {}),
              ...(this.version !== null ? { version: this.version } : {}),
            },
        agentCapabilities: clone(this.capabilities),
      };
    }

    if (method === 'authenticate') {
      if (params.methodId === 'gemini-api-key' && !params._meta?.apiKey) {
        throw Object.assign(new Error('API key missing'), { code: -32602 });
      }
      return {};
    }

    if (method === 'session/new') {
      const sessionId = `fake-session-${++this.nextSessionSeq}`;
      const session = {
        sessionId,
        cwd: params.cwd,
        mcpServers: params.mcpServers ?? null,
        meta: params._meta ?? null,
        configOptions: this.configOptionsFactory(),
      };
      this.sessions.set(sessionId, session);
      return {
        sessionId,
        models: {
          availableModels: [
            { modelId: 'gemini-4-argon-high', name: 'Gemini 4 Argon (High)' },
            { modelId: 'gemini-4-argon-medium', name: 'Gemini 4 Argon (Medium)' },
            { modelId: 'gemini-4-argon-low', name: 'Gemini 4 Argon (Low)' },
            { modelId: 'gemini-3.8-flash-high', name: 'Gemini 3.8 Flash (High)' },
            { modelId: 'gemini-3.8-flash-medium', name: 'Gemini 3.8 Flash (Medium)' },
            { modelId: 'gemini-3.8-flash-low', name: 'Gemini 3.8 Flash (Low)' },
            { modelId: 'gemini-3.1-pro-high', name: 'Gemini 3.1 Pro (High)' },
            { modelId: 'gemini-3.1-pro-low', name: 'Gemini 3.1 Pro (Low)' },
          ],
          currentModelId: 'gemini-3.1-pro-low',
        },
        modes: {
          currentModeId: 'default',
          availableModes: [
            { id: 'default', name: 'Default' },
            { id: 'accept-edits', name: 'Accept edits' },
            { id: 'plan', name: 'Plan' },
          ],
        },
        configOptions: clone(session.configOptions),
      };
    }

    if (method === 'session/resume') {
      if (this.onResume) return this.onResume(this, params);
      const session = this.sessions.get(params.sessionId);
      if (!session) {
        throw Object.assign(new Error('Session not found'), { code: -32002 });
      }
      session.mcpServers = params.mcpServers ?? session.mcpServers;
      return { sessionId: session.sessionId, configOptions: clone(session.configOptions) };
    }

    if (method === 'session/load') {
      const session = this.sessions.get(params.sessionId);
      if (!session) {
        throw Object.assign(new Error('Session not found'), { code: -32001 });
      }
      session.mcpServers = params.mcpServers ?? session.mcpServers;
      return { sessionId: session.sessionId, configOptions: clone(session.configOptions) };
    }

    if (method === 'session/set_config_option') {
      const session = this.sessions.get(params.sessionId);
      if (session) {
        const option = session.configOptions.find(item => item.id === params.configId);
        if (!option) {
          throw Object.assign(new Error(`Unknown config option: ${params.configId}`), { code: -32602 });
        }
        if (!option.options.some(item => item.value === params.value)) {
          throw Object.assign(new Error(`Invalid value for ${params.configId}`), { code: -32602 });
        }
        option.currentValue = params.value;
        if (params.configId === 'model') {
          const effort = session.configOptions.find(item => item.id === 'thought_level');
          if (effort && !effort.options.some(item => item.value === effort.currentValue)) effort.currentValue = 'low';
          if (effort) effort.options = effortOptions(params.value);
        }
      }
      return { configOptions: clone(session?.configOptions ?? []) };
    }

    if (method === 'session/prompt') {
      if (this.onPrompt) {
        const controller = new AbortController();
        let settleCancel;
        const cancelPromise = new Promise(resolve => { settleCancel = resolve; });
        this.activePrompts.set(params.sessionId, () => {
          controller.abort();
          settleCancel({ stopReason: 'cancelled' });
        });
        try {
          return await Promise.race([
            this.onPrompt(this, params, { signal: controller.signal }),
            cancelPromise,
          ]);
        } finally {
          this.activePrompts.delete(params.sessionId);
        }
      }
      return { stopReason: 'end_turn' };
    }

    if (method === 'session/cancel') {
      this.activePrompts.get(params.sessionId)?.();
      return {};
    }

    if (method === 'session/close') {
      this.activePrompts.get(params.sessionId)?.();
      this.sessions.delete(params.sessionId);
      return {};
    }

    throw Object.assign(new Error(`Unknown method: ${method}`), { code: -32601 });
  }

  sendUpdate(sessionId, update) {
    this.emit('notification', {
      jsonrpc: '2.0',
      method: 'session/update',
      params: { sessionId, update },
    });
  }

  requestPermission(sessionId, toolCall, options = [
    { optionId: 'allow-once', kind: 'allow_once', name: 'Allow once' },
    { optionId: 'reject-once', kind: 'reject_once', name: 'Reject once' },
  ]) {
    let pending = true;
    return new Promise(resolve => {
      this.emit('request', {
        jsonrpc: '2.0',
        id: `perm-${Math.random().toString(36).slice(2)}`,
        method: 'session/request_permission',
        params: { sessionId, toolCall, options },
      }, result => {
        if (!pending) return false;
        pending = false;
        resolve(result);
        return true;
      }, { isPending: () => pending && !this.closed });
    });
  }

  notify(method, params = {}) {
    this.notifications.push({ method, params: clone(params) });
    if (method === 'session/cancel') {
      this.activePrompts.get(params.sessionId)?.();
    }
  }

  failPending(code = 'PROTOCOL_MISMATCH') {
    this.closed = true;
    this.emit('closed', { code });
  }

  close() {
    if (this.closed) return;
    this.closed = true;
    this.emit('closed', { code: 0 });
  }
}
