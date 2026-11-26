// DSH encodes a model choice as JSON.stringify([provider, model]) in ACP config options.
// The Hub's optional provider extension (receiver-model-settings.md §Provider) wants the
// two parts apart, so the local catalog is translated only while the Hub declares
// `receiver_model_providers`; without it the historical opaque value stays byte-identical.
const MAX_PROVIDER = 128;

/** Split one configured opaque model value into { provider, model_id }, or null. */
export function parseNativeModelValue(value) {
  if (typeof value !== 'string' || !value.startsWith('[')) return null;
  let parsed;
  try { parsed = JSON.parse(value); } catch { return null; }
  if (!Array.isArray(parsed) || parsed.length !== 2) return null;
  const [provider, model] = parsed;
  if (typeof provider !== 'string' || !provider || provider.length > MAX_PROVIDER || !provider.trim()
      || /[\u0000-\u001f\u007f-\u009f]/.test(provider) || !provider.isWellFormed()) return null;
  if (typeof model !== 'string' || !model || !model.trim() || model.length > 512 || /[\u0000-\u001f\u007f-\u009f]/.test(model)
      || !model.isWellFormed()) return null;
  // Only the exact DSH encoding is a provider; any other text stays an opaque model id.
  if (JSON.stringify([provider, model]) !== value) return null;
  return { provider, model_id: model };
}

/** The native ACP value for a Hub selection: with a provider it is DSH's [provider, model] JSON. */
export function nativeModelValue(provider, modelId) {
  return provider == null ? modelId : JSON.stringify([provider, modelId]);
}

/**
 * Catalog entries for the provider gate on: entries whose opaque value is the DSH pair are
 * split; everything else keeps its model_id and has no provider.
 */
export function providerCatalogModels(models) {
  return (models ?? []).map(item => {
    const parsed = parseNativeModelValue(item.model_id);
    return parsed
      ? { provider: parsed.provider, model_id: parsed.model_id, reasoning_efforts: item.reasoning_efforts }
      : item;
  });
}
