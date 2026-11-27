import { api } from '../api.ts';
import type { NativeModel } from './settings.ts';

interface Catalog { ok: boolean; output?: string; models?: NativeModel[]; service_tier?: string | null }

// One reader lives with the models tab for one instance and follow configuration.
export function modelCatalogReader(target: string, reuse: boolean, fetchCatalog = () =>
  api<Catalog>(`/api/native-models?target=${encodeURIComponent(target)}`)) {
  let recent: { result: Catalog; until: number } | undefined;
  let pending: Promise<Catalog> | undefined;
  return (refresh = false): Promise<Catalog> => {
    if (pending) return pending;
    if (!refresh && recent && Date.now() < recent.until) return Promise.resolve(recent.result);
    recent = undefined;
    pending = fetchCatalog().then(result => {
      if (reuse && result.ok && result.models) recent = { result, until: Date.now() + 60_000 };
      return result;
    }).finally(() => { pending = undefined; });
    return pending;
  };
}
