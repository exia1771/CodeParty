// Claude Code adapter for the shared "models" capability (common/native-harness.mjs): the models the
// dedicated CLAUDE_CONFIG_DIR offers and the effort levels each supports. One short-lived control
// session; no prompt is sent and no session is stored.
import { NativeRuntime } from './runtime.mjs';

export async function listClaudeModels(claude, { hubUrl, runtimeOptions = {} } = {}) {
  // The Hub token only configures route sessions; listing opens none, so a placeholder keeps it out.
  const runtime = new NativeRuntime({ ...claude, token: 'harnesshub-model-catalog', hubUrl, log: () => {}, ...runtimeOptions });
  try {
    await runtime.start();
    return { models: runtime.modelCatalog() };
  } finally {
    await runtime.stop().catch(() => {});
  }
}
