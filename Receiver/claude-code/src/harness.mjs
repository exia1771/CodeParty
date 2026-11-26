// The Claude Code descriptor for the shared receiver connector (CODEX_HARNESS in
// ../../codex-app-server/src/connector.mjs describes the fields).
import { readFile } from 'node:fs/promises';
import { harnessVersion } from '../../codex-app-server/src/discovery.mjs';
import { NativeRuntime } from './native/runtime.mjs';
import { RouteInsights } from '../../codex-app-server/src/insights.mjs';

const manifest = async url => JSON.parse(await readFile(new URL(url, import.meta.url), 'utf8'));

/** The configured binary's version, or the Claude Code version the Agent SDK bundles. */
export async function claudeVersion(executable) {
  if (executable) return harnessVersion(executable);
  try { return (await manifest('../node_modules/@anthropic-ai/claude-agent-sdk/package.json')).claudeCodeVersion ?? null; }
  catch { return null; }
}

export const CLAUDE_HARNESS = Object.freeze({
  kind: 'claude-code', name: 'Claude Code', configKey: 'claude', implementation: 'harnesshub-claude-code', profileId: 'claude-code',
  codes: Object.freeze({ auth: 'CLAUDE_AUTH_REQUIRED', requestFailed: 'CLAUDE_REQUEST_FAILED', unsupported: 'CLAUDE_UNSUPPORTED' }),
  insightsSource: 'claude',
  requiredHubEntries: Object.freeze(['receiver_reports', 'action_outputs', 'message_lookup']),
  createRuntime: options => new NativeRuntime(options),
  // Whole-turn average: the main-loop output of our own native results (result.usage, subagents
  // and helper calls excluded; background notification turns never counted) over the receiver's
  // whole-turn wall clock, tools and approval waits included. duration_api_ms still has no
  // same-scope proof against retries, subagents and cumulative history, so no api_elapsed sample.
  createInsights: options => new RouteInsights({ ...options, throughputTokenBasis: 'main_loop_output',
    throughputTiming: 'turn_wall', throughputTurnTokens: 'result' }),
  describe: async config => ({
    harness: { name: 'Claude Code', version: await claudeVersion(config.claude.executable) },
    receiver: { name: 'claude-code', version: (await manifest('../package.json')).version },
  }),
});
