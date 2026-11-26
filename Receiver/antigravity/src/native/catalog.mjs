// Antigravity adapter for the shared "models" capability (common/native-harness.mjs):
// lists the models and effort levels Antigravity offers.
import { NativeRuntime } from './runtime.mjs';

export async function listAntigravityModels(antigravity, { hubUrl = 'http://127.0.0.1:5617', runtimeOptions = {} } = {}) {
  const runtime = new NativeRuntime({
    ...antigravity,
    hubUrl,
    // Listing models must not overwrite the live Hub MCP config (which holds the real token).
    writeMcpConfig: false,
    log: () => {},
    ...runtimeOptions,
  });
  try {
    await runtime.start();
    return { models: runtime.modelCatalog() };
  } finally {
    await runtime.stop().catch(() => {});
  }
}
