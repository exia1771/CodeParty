// Mock ACP peer modeling pinned @minimax-ai/code@0.8.2 (`mcode acp`) behavior.
import { EventEmitter } from 'node:events';
import { randomUUID } from 'node:crypto';

const clone = value => JSON.parse(JSON.stringify(value));

export function defaultMcodeCapabilities() {
  return {
    loadSession: true,
    mcpCapabilities: { http: true, sse: true },
    promptCapabilities: { image: true, audio: false, embeddedContext: false },
    sessionCapabilities: { list: {}, fork: {}, resume: {}, close: {} },
  };
}

export function defaultMcodeConfigOptions(model = 'm:minimax:MiniMax-M2.7:v:', effort = 'high') {
  return [
    {
      id: 'model',
      name: 'Model',
      category: 'model',
      type: 'select',
      currentValue: model,
      options: [
        { value: 'm:minimax:MiniMax-M2.7:v:', name: 'MiniMax M2.7' },
        { value: 'm:minimax:MiniMax-M2.7-highspeed:v:high', name: 'MiniMax M2.7 Highspeed' },
        { value: 'm:custom:MiniMax-M2.7:u', name: 'Custom Proxy M2.7' },
      ],
    },
    {
      id: 'thinkingEffort',
      name: 'Thinking Effort',
      category: 'thought_level',
      type: 'select',
      currentValue: effort,
      options: [
        { value: 'default', name: 'Default' },
        { value: 'low', name: 'Low' },
        { value: 'medium', name: 'Medium' },
        { value: 'high', name: 'High' },
        { value: 'xhigh', name: 'Extra High' },
        { value: 'max', name: 'Max' },
      ],
    },
  ];
}

export function defaultModes() {
  return {
    currentModeId: 'default',
    availableModes: [
      { id: 'default', name: 'Default' },
      { id: 'plan', name: 'Plan' },
    ],
  };
}

export class FakeMinimaxPeer extends EventEmitter {
  constructor(options = {}) {
    super();
    this.protocolVersion = 'protocolVersion' in options ? options.protocolVersion : 1;
    this.agentInfo = 'agentInfo' in options
      ? options.agentInfo
      : { name: 'minimax-code', title: 'MiniMax Code', version: '0.8.2' };
    this.capabilities = 'capabilities' in options ? options.capabilities : defaultMcodeCapabilities();
    this.extensionsMeta = options.extensionsMeta ?? {
      version: 1,
      methods: ['session/activate', 'mcode/session/steer', 'mcode/session/queue/list'],
      notifications: ['mcode/session/current_session_update'],
    };
    this.initialMode = options.initialMode ?? 'default';
    this.processMode = this.initialMode;
    this.configOptionsFactory = options.configOptionsFactory ?? (() => [...defaultMcodeConfigOptions(), {
      id: 'permissionMode', type: 'select', category: '_permission', currentValue: this.processMode,
      options: ['default', 'auto', 'bypassPermissions'].map(value => ({ value })),
      _meta: { 'minimax-code/scope': 'process' },
    }]);
    this.onNew = options.onNew ?? null;
    this.onResume = options.onResume ?? null;
    this.onPrompt = options.onPrompt ?? null;
    this.onSteer = options.onSteer ?? null;
    this.requests = [];
    this.notifications = [];
    this.sessions = options.sessions ?? new Map();
    this.activePrompts = new Map();
    this.closed = false;
    this.seq = 0;
  }

  sendUpdate(sessionId, update) {
    this.emit('notification', { method: 'session/update', params: { sessionId, update: clone(update) } });
  }

  async requestPermission(params) {
    if (typeof this.onRequest !== 'function') throw new Error('Peer has no onRequest handler');
    return this.onRequest('session/request_permission', clone(params));
  }

  notify(method, params = {}) {
    this.notifications.push({ method, params: clone(params) });
    if (method === 'session/cancel' && params.sessionId) {
      const canceler = this.activePrompts.get(params.sessionId);
      if (canceler) canceler();
    }
    return true;
  }

  async request(method, params = {}) {
    if (this.closed) throw Object.assign(new Error('Peer is closed'), { code: 'PEER_CLOSED' });
    this.requests.push({ method, params: clone(params) });

    if (method === 'initialize') {
      return {
        protocolVersion: this.protocolVersion,
        ...(this.agentInfo ? { agentInfo: clone(this.agentInfo) } : {}),
        agentCapabilities: clone(this.capabilities),
        ...(this.extensionsMeta ? { _meta: { 'minimax-code/extensions': clone(this.extensionsMeta) } } : {}),
      };
    }

    if (method === 'session/new') {
      if (this.onNew) {
        const custom = await this.onNew(this, params);
        if (custom) return custom;
      }
      const sessionId = `mcode-sess-${randomUUID()}`;
      const configOptions = this.configOptionsFactory();
      this.sessions.set(sessionId, {
        sessionId,
        cwd: params.cwd,
        mcpServers: clone(params.mcpServers ?? []),
        configOptions,
      });
      return {
        sessionId,
        configOptions: clone(configOptions),
        modes: defaultModes(),
      };
    }

    if (method === 'session/resume') {
      if (this.onResume) return this.onResume(this, params);
      const existing = this.sessions.get(params.sessionId);
      if (!existing) {
        throw Object.assign(new Error('Session not found'), { code: 'ACP_RPC_ERROR', rpcCode: -32002 });
      }
      existing.cwd = params.cwd;
      existing.mcpServers = clone(params.mcpServers ?? []);
      return {
        sessionId: existing.sessionId,
        configOptions: clone(existing.configOptions),
        modes: defaultModes(),
      };
    }

    if (method === 'session/set_config_option') {
      const session = this.sessions.get(params.sessionId);
      if (!session) throw Object.assign(new Error('Unknown session'), { rpcCode: -32002 });
      const opt = session.configOptions.find(item => item.id === params.configId);
      if (!opt) throw Object.assign(new Error('Invalid config option'), { rpcCode: -32602 });
      if (!opt.options.some(entry => entry.value === params.value)) {
        throw Object.assign(new Error(`Unsupported value ${params.value}`), { rpcCode: -32602 });
      }
      opt.currentValue = params.value;
      if (params.configId === 'permissionMode') this.processMode = params.value;
      return { configOptions: clone(session.configOptions) };
    }

    if (method === 'session/close') {
      this.sessions.delete(params.sessionId);
      return {};
    }

    if (method === 'mcode/session/steer' && this.onSteer) return this.onSteer(this, params);

    if (method === 'session/prompt') {
      const sessionId = params.sessionId;
      if (this.onPrompt) {
        let cancelPromiseResolve;
        const cancelPromise = new Promise(resolve => { cancelPromiseResolve = resolve; });
        this.activePrompts.set(sessionId, () => cancelPromiseResolve({ stopReason: 'cancelled' }));
        try {
          return await this.onPrompt(this, params, cancelPromise);
        } finally {
          this.activePrompts.delete(sessionId);
        }
      }
      this.sendUpdate(sessionId, { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: 'ok' } });
      return {
        stopReason: 'end_turn',
        usage: { inputTokens: 100, outputTokens: 20, totalTokens: 120 },
      };
    }

    throw Object.assign(new Error(`Unhandled RPC: ${method}`), { rpcCode: -32601 });
  }

  async shutdown() {
    this.closed = true;
    for (const [, canceler] of this.activePrompts) canceler();
    this.activePrompts.clear();
    this.emit('exit', { code: 0, signal: null });
  }
}
