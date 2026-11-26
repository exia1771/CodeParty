import { resolveDshPlugin } from '../command-review.mjs';
import { parseNativeModelValue } from '../model-provider.mjs';

const SETTINGS_PLUGIN = '@deepseek-ai/dsh-tool-subagent/model-selection-settings';

export async function subagentModelSelectionPatch({ executable, version, models, model }) {
  // Older ACP installations do not have the same native selection policy.
  if (version !== '0.2.2-rc.1') return [];
  const settings = await resolveDshPlugin(executable, SETTINGS_PLUGIN);
  if (!settings) return [];

  const defaultModel = parseNativeModelValue(model);
  const routes = new Map();
  for (const entry of [...(models ?? []), ...(defaultModel ? [defaultModel] : [])]) {
    const native = parseNativeModelValue(entry.model_id);
    const provider = native?.provider ?? entry.provider ?? defaultModel?.provider;
    if (!provider) continue;
    const modelId = native?.model_id ?? entry.model_id;
    routes.set(JSON.stringify([provider, modelId]), { provider, model: modelId });
  }
  const allowedModels = [...routes.values()];
  return [
    { id: 'tool-subagent', config: { provider: 'spawn', toolName: 'subagent', modelSelection: true, modelDiscovery: true } },
    // DSH samples this route list when a new parent session is created. With no
    // configured routes, its native policy limits explicit selection to the parent.
    ...(allowedModels.length ? [{ insert: [{ id: 'subagent-model-selection-settings', name: settings,
      config: { enabled: true, allowedModels } }] }] : []),
  ];
}
