// Codex adapter for the shared "models" capability (common/native-harness.mjs): the models the
// dedicated Codex home offers (app-server `model/list`), with reasoning and speed metadata.
// Starts its own short-lived app-server; no thread is opened and no prompt is sent.
import { NativeRuntime, codexServiceTiers } from './runtime.mjs';
import { validServiceTier } from '../../../common/native-harness.mjs';

/** Codex catalog entries in the shared shape; hidden models are kept, flagged, so they never count as missing. */
export function catalogModels(entries) {
  return entries.filter(entry => entry && typeof entry.model === 'string').map(entry => {
    const tiers = codexServiceTiers(entry);
    const defaultTier = entry.defaultServiceTier;
    return {
      model_id: entry.model,
      display_name: typeof entry.displayName === 'string' && entry.displayName ? entry.displayName : entry.model,
      provider: null,
      reasoning_efforts: (Array.isArray(entry.supportedReasoningEfforts) ? entry.supportedReasoningEfforts : [])
        .map(item => item?.reasoningEffort).filter(value => typeof value === 'string'),
      ...(tiers !== undefined ? { service_tiers: tiers } : {}),
      ...(defaultTier === null || validServiceTier(defaultTier) ? { default_service_tier: defaultTier } : {}),
      ...(typeof entry.isDefault === 'boolean' ? { current: entry.isDefault } : {}),
      ...(entry.hidden === true ? { hidden: true } : {}),
    };
  });
}

export async function listCodexModels(codex, { hubUrl, runtimeOptions = {} } = {}) {
  // The Hub token only configures the Hub MCP server of threads; listing opens none, so a
  // placeholder keeps the real token out of this process entirely.
  const runtime = new NativeRuntime({ ...codex, extensions: [], token: 'harnesshub-model-catalog', hubUrl, log: () => {}, ...runtimeOptions, defaultSpeed: null });
  try {
    await runtime.start();
    const models = catalogModels(await runtime._modelCatalog());
    const tier = runtime.nativeServiceTier;
    return { models, ...(tier === null || validServiceTier(tier) ? { service_tier: tier } : {}) };
  } finally {
    await runtime.stop().catch(() => {});
  }
}
