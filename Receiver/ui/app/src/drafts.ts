// Editor drafts live outside components, one per instance and editor, so switching instances or
// tabs never loses work. Every fresh state snapshot is reconciled into each open draft.
import { signal, type Signal } from '@preact/signals';
import { createDraft, syncDraft, type Draft, type DraftKind } from './lib/draft.ts';
import { onState } from './store.ts';
import type { State, Target } from './types.ts';

interface Entry {
  draft: Signal<Draft<any, any>>;
  kind: DraftKind<any, any>;
  pick: (target: Target) => unknown;
  target: string;
}
const entries = new Map<string, Entry>();

export function draftFor<S, F>(target: Target, name: string, kind: DraftKind<S, F>, pick: (target: Target) => S): Signal<Draft<S, F>> {
  const key = `${target.target}\u0000${name}`;
  let entry = entries.get(key);
  if (!entry) {
    entry = { draft: signal(createDraft(kind, pick(target))), kind, pick: pick as (target: Target) => unknown, target: target.target };
    entries.set(key, entry);
  }
  return entry.draft as Signal<Draft<S, F>>;
}

/** Instances with unsaved edits, for the instance badge and the leave-page warning. */
export const dirtyTargets = signal<Set<string>>(new Set());
export function markDirty() {
  const next = new Set<string>();
  for (const entry of entries.values()) if (entry.draft.value.dirty) next.add(entry.target);
  const same = next.size === dirtyTargets.value.size && [...next].every(item => dirtyTargets.value.has(item));
  if (!same) dirtyTargets.value = next;
}

onState((next: State) => {
  const all = new Map(next.integrations.flatMap(integration => integration.targets.map(target => [target.target, target] as const)));
  for (const [key, entry] of entries) {
    const target = all.get(entry.target);
    if (!target) { entries.delete(key); continue; }
    entry.draft.value = syncDraft(entry.kind, entry.draft.value, entry.pick(target));
  }
  markDirty();
});

window.addEventListener('beforeunload', event => {
  if (dirtyTargets.value.size) event.preventDefault();
});
