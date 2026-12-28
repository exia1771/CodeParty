import { signal } from '@preact/signals';
import { api } from '../api.ts';
import { modelEfforts, type NativeModel } from './settings.ts';
import type { Target } from '../types.ts';

interface Catalog { ok: boolean; output?: string; models?: NativeModel[]; service_tier?: string | null }

function modelCatalogReader(source: string, dsh: boolean, fetchCatalog: () => Promise<Catalog>) {
  const efforts = signal<Map<string, string[]> | undefined>(undefined);
  const saved = new Map<string, string[]>();
  let pending: Promise<Catalog> | undefined;
  const readCatalog = () => {
    pending ??= fetchCatalog().then(result => {
      if (result.ok && result.models) efforts.value = modelEfforts(result.models, dsh);
      return result;
    }).finally(() => { pending = undefined; });
    return pending;
  };
  return { source, efforts, saved, readCatalog };
}

// Keep effort choices with the instance's settings draft, never the full model response.
// A changed worker or follow source must not receive a late result from the old one.
const readers = new WeakMap<object, ReturnType<typeof modelCatalogReader>>();
export function catalogFor(draft: object, target: Target, dsh: boolean, fetchCatalog = () =>
  api<Catalog>(`/api/native-models?target=${encodeURIComponent(target.target)}`)) {
  const source = JSON.stringify([target.target, target.executable, target.mainPid, target.nativeFollow?.version, dsh]);
  let reader = readers.get(draft);
  if (reader?.source !== source) {
    reader = modelCatalogReader(source, dsh, fetchCatalog);
    readers.set(draft, reader);
  }
  // Before the first import, deselecting and saving must still allow re-selection.
  for (const [id, levels] of modelEfforts(target.settings?.models ?? [], dsh)) {
    reader.saved.set(id, [...new Set([...(reader.saved.get(id) ?? []), ...levels])]);
  }
  return reader;
}
