// A scripted stand-in for @anthropic-ai/claude-agent-sdk: no process, no model. Each query records
// its options and user inputs; a test's onInput(query, message) plays the native side.
class Channel {
  #items = []; #waiting = null; #ended = false; #error = null;
  push(value) { if (this.#ended) return; if (this.#waiting) { const w = this.#waiting; this.#waiting = null; w.resolve({ value, done: false }); } else this.#items.push(value); }
  end() { this.#ended = true; if (this.#waiting) { const w = this.#waiting; this.#waiting = null; w.resolve({ value: undefined, done: true }); } }
  fail(error) { this.#error = error; this.#ended = true; if (this.#waiting) { const w = this.#waiting; this.#waiting = null; w.reject(error); } }
  next() {
    if (this.#items.length) return Promise.resolve({ value: this.#items.shift(), done: false });
    if (this.#error) return Promise.reject(this.#error);
    if (this.#ended) return Promise.resolve({ value: undefined, done: true });
    return new Promise((resolve, reject) => { this.#waiting = { resolve, reject }; });
  }
}

export const DEFAULT_INIT = {
  claude_code_version: '2.1.319',
  account: { tokenSource: 'claude.ai', apiProvider: 'firstParty' },
  models: [
    { value: 'default', resolvedModel: 'claude-opus-5-5', displayName: 'Default (recommended)', supportedEffortLevels: ['low', 'medium', 'high', 'xhigh', 'max'], supportsAdaptiveThinking: true },
    { value: 'opus', resolvedModel: 'claude-opus-5-5', displayName: 'Opus', supportedEffortLevels: ['low', 'medium', 'high', 'xhigh', 'max'], supportsAdaptiveThinking: true },
    { value: 'sonnet', resolvedModel: 'claude-sonnet-5-5', displayName: 'Sonnet', supportedEffortLevels: ['low', 'medium', 'high'], supportsAdaptiveThinking: true },
    { value: 'haiku', resolvedModel: 'claude-haiku-5-5', displayName: 'Haiku' },
  ],
};

/** What the fake reports about loaded MCP servers / admitted skills, from the options it was started with (2.1.319 shapes). */
export const defaultMcpStatus = options => Object.entries(options.mcpServers ?? {}).map(([name, config]) => ({ name, status: 'connected',
  scope: 'dynamic', source: 'dynamic', config, tools: [{ name: `${name}_tool` }] }));
export const defaultContextUsage = options => {
  const root = options.plugins?.[0]?.path;
  const admitted = (options.skills ?? []).map(name => ({ name, source: 'plugin', pluginName: name.split(':')[0], pluginId: `${name.split(':')[0]}@inline`,
    path: root ? `${root}/skills/${name.split(':')[1]}/SKILL.md` : null, tokens: 10 }));
  return admitted.length ? { skills: { totalSkills: admitted.length + 2, includedSkills: admitted.length, tokens: 10, skillFrontmatter: admitted } } : {};
};

export function fakeSdk({ init = DEFAULT_INIT, sessions = {}, onInput = null, initError = null, usage = undefined,
  mcpStatus = defaultMcpStatus, contextUsage = defaultContextUsage, pluginsApplied = true, onPermissionMode = null } = {}) {
  const queries = [];
  const sdk = {
    queries,
    getSessionInfo: async id => (Object.hasOwn(sessions, id) ? { sessionId: id } : undefined),
    getSessionMessages: async id => sessions[id] ?? [],
    query({ prompt, options }) {
      const out = new Channel();
      const query = {
        options, inputs: [], interrupts: 0, closed: false, onInterrupt: null, permissionModes: [],
        setPermissionMode: async mode => {
          query.permissionModes.push(mode);
          if (onPermissionMode) return onPermissionMode(query, mode);
          query.emit({ type: 'system', subtype: 'status', permissionMode: mode, session_id: options.sessionId ?? options.resume });
        },
        initializationResult: async () => { if (initError) throw initError; return {
          ...(options.hooks ? { hooks_applied: true, hook_on_failure_supported: true } : {}),
          ...init, ...(options.plugins ? { plugins_applied: pluginsApplied } : {}) }; },
        mcpServerStatus: async () => mcpStatus(options, query),
        getContextUsage: async () => contextUsage(options, query),
        interrupt: async () => { query.interrupts += 1; query.onInterrupt?.(); },
        close: () => { query.closed = true; out.end(); },
        emit: message => out.push(message),
        crash: () => out.fail(new Error('process exited')),
        [Symbol.asyncIterator]() { return { next: () => out.next(), return: async () => ({ done: true }) }; },
      };
      // The experimental usage request exists only when a test supplies a response (or a function).
      if (usage !== undefined) query.usage_EXPERIMENTAL_MAY_CHANGE_DO_NOT_RELY_ON_THIS_API_YET = async () => (typeof usage === 'function' ? usage() : usage);
      (async () => {
        for await (const message of prompt) {
          query.inputs.push(message);
          if (onInput) await onInput(query, message);
        }
      })();
      queries.push(query);
      return query;
    },
  };
  return sdk;
}

export const assistant = (content, { id = `msg_${Math.random().toString(36).slice(2)}`, usage = null, error, parent = null, model, timestamp } = {}) => ({
  type: 'assistant', parent_tool_use_id: parent, uuid: `u-${id}`, session_id: 's',
  message: { id, role: 'assistant', content, ...(model ? { model } : {}), ...(usage ? { usage } : {}) },
  ...(error ? { error } : {}), ...(timestamp ? { timestamp } : {}) });

export const toolResult = (id, { error = false } = {}) => ({
  type: 'user', parent_tool_use_id: null, message: { role: 'user', content: [{ type: 'tool_result', tool_use_id: id, is_error: error, content: 'output' }] } });

export const result = (fields = {}) => ({
  type: 'result', subtype: 'success', is_error: false, result: '', num_turns: 1, total_cost_usd: 0,
  usage: {}, modelUsage: { 'claude-opus-5-5': { contextWindow: 200000 } }, uuid: 'r', session_id: 's', ...fields });

export const streamEvent = (event, { parent = null } = {}) => ({ type: 'stream_event', event, parent_tool_use_id: parent, uuid: `se-${Math.random()}`, session_id: 's' });

export const system = (subtype, fields = {}) => ({ type: 'system', subtype, uuid: `sys-${Math.random()}`, session_id: 's', ...fields });

/** A value whose read throws: proves hidden or private text is never inspected. */
export const unreadable = (object, key) => Object.defineProperty(object, key, { enumerable: true, get() { throw new Error(`${key} must not be read`); } });
