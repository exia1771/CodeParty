// Adapter for shared "models" native capability (common/native-harness.mjs).
import { NativeRuntime } from './runtime.mjs';

export async function listMinimaxModels(minimaxConfig, { hubUrl = 'http://127.0.0.1:5617', runtimeOptions = {} } = {}) {
  const runtime = new NativeRuntime({
    ...minimaxConfig,
    hubUrl,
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
