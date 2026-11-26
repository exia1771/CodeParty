// A form draft over a saved, versioned configuration (compare-and-swap on save).
//
// - While clean, the draft follows the saved configuration as it changes elsewhere.
// - Once edited, an external change marks a conflict: the draft is kept, saving is blocked and
//   the person reloads explicitly; a stale draft is never sent.
// - The page's own save is followed by a refresh; seeing that refresh resets the draft to the
//   newly saved state instead of misreading it as an external change. A save whose refresh was
//   not seen leaves the draft in conflict, so the next save cannot be stale either.
// Pure functions over plain objects so the page and node tests share them.

export interface Draft<S, F> {
  latest: S;
  baseline: string | null;
  form: F;
  dirty: boolean;
  conflict: boolean;
  saving: boolean;
  sawRefresh: boolean;
}

export interface DraftKind<S, F> {
  version: (saved: S) => string | null;
  toForm: (saved: S) => F;
}

export function createDraft<S, F>(kind: DraftKind<S, F>, saved: S): Draft<S, F> {
  return { latest: saved, baseline: kind.version(saved), form: kind.toForm(saved), dirty: false, conflict: false, saving: false, sawRefresh: false };
}

/** A fresh server state arrived. */
export function syncDraft<S, F>(kind: DraftKind<S, F>, draft: Draft<S, F>, saved: S): Draft<S, F> {
  const next = { ...draft, latest: saved, sawRefresh: true };
  if (draft.saving) return next;
  if (kind.version(saved) === draft.baseline) return next;
  if (!draft.dirty) return createDraft(kind, saved);
  return { ...next, conflict: true };
}

export function editDraft<S, F>(draft: Draft<S, F>, form: F): Draft<S, F> {
  return { ...draft, form, dirty: true };
}

/** Discards the draft and loads the latest saved state. */
export function reloadDraft<S, F>(kind: DraftKind<S, F>, draft: Draft<S, F>): Draft<S, F> {
  return createDraft(kind, draft.latest);
}

export function canSave<S, F>(draft: Draft<S, F>): boolean {
  return !draft.conflict && !draft.saving && draft.baseline !== null;
}

export function beginSave<S, F>(draft: Draft<S, F>): Draft<S, F> {
  return { ...draft, saving: true, sawRefresh: false };
}

export function endSave<S, F>(kind: DraftKind<S, F>, draft: Draft<S, F>, ok: boolean): Draft<S, F> {
  const done = { ...draft, saving: false };
  if (ok && draft.sawRefresh) return createDraft(kind, draft.latest);
  if (ok) return { ...done, conflict: true };
  // A failed save keeps the draft; a change seen meanwhile still counts as a conflict.
  return kind.version(draft.latest) === draft.baseline ? done : { ...done, conflict: true };
}
