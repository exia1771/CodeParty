// Page state: the server snapshot, the selection, operations in flight, toasts and dialogs.
import { batch, computed, signal } from '@preact/signals';
import type { ComponentChildren } from 'preact';
import { api, Offline, post } from './api.ts';
import { t } from './i18n.ts';
import { snapshotGate } from './lib/refresh.ts';
import type { Integration, Result, State, Target } from './types.ts';

/** Whether a key event belongs to a text field (or the given area); targets may be non-elements. */
export function within(event: Event, selector = 'input,textarea,select,[contenteditable]'): boolean {
  const target = event.target;
  return target instanceof Element && target.closest(selector) !== null;
}

export const state = signal<State | null>(null);
export const offline = signal<string | null>(null);
export const busy = signal<string | null>(null);
export const lastRefresh = signal<number>(0);

export type Tab = 'overview' | 'models' | 'extensions' | 'access' | 'logs';
export const TABS: { id: Tab; readonly label: string; key: string }[] = [
  { id: 'overview', get label() { return t('概览', 'Overview'); }, key: '1' },
  { id: 'models', get label() { return t('模型与费用', 'Models & Pricing'); }, key: '2' },
  { id: 'extensions', get label() { return t('MCP 与 Skill', 'MCP & Skills'); }, key: '3' },
  { id: 'access', get label() { return t('凭据与代理', 'Credentials & Proxy'); }, key: '4' },
  { id: 'logs', get label() { return t('日志', 'Logs'); }, key: '5' },
];

// ----- selection, kept in the hash (#/target/tab) so a reload lands in the same place -----
function readHash(): { target: string | null; tab: Tab } {
  const [, target, tab] = decodeURIComponent(location.hash).split('/');
  return { target: target || null, tab: (TABS.some(item => item.id === tab) ? tab : 'overview') as Tab };
}
const initial = readHash();
export const selected = signal<string | null>(initial.target);
export const tab = signal<Tab>(initial.tab);
/** A page outside the per-instance tabs, currently only the global program-update page. */
export const globalPage = signal<'updates' | null>(null);
export const accessFocus = signal<string | null>(null);
const writeHash = () => {
  const next = selected.value ? `#/${selected.value}/${tab.value}` : '#/';
  if (location.hash !== next) history.replaceState(null, '', next);
};
window.addEventListener('hashchange', () => {
  const next = readHash();
  batch(() => { globalPage.value = null; accessFocus.value = null; selected.value = next.target; tab.value = next.tab; });
});
export function select(target: string | null, nextTab?: Tab) {
  batch(() => {
    globalPage.value = null;
    accessFocus.value = null;
    selected.value = target;
    if (nextTab) tab.value = nextTab;
  });
  writeHash();
}
export function selectTab(next: Tab) {
  globalPage.value = null;
  accessFocus.value = null;
  tab.value = next;
  writeHash();
}
/** Jump to Credentials & Proxy and focus the control that repairs a blocker. */
export function openAccess(focus?: string, target = selected.value) {
  selected.value = target;
  globalPage.value = null;
  accessFocus.value = focus ?? null;
  tab.value = 'access';
  writeHash();
}
export function openUpdates() {
  select(null, 'overview');
  globalPage.value = 'updates';
}
export const targets = computed(() => state.value?.integrations.flatMap(integration => integration.targets.map(target => ({ integration, target }))) ?? []);
export const current = computed<{ integration: Integration; target: Target } | null>(() => {
  const list = targets.value;
  return list.find(item => item.target.target === selected.value) ?? null;
});

// ----- toasts and the activity log ---------------------------------------------------------
export interface Toast { id: number; ok: boolean; title: string; output: string; at: number }
export const toasts = signal<Toast[]>([]);
export const activity = signal<Toast[]>([]);
let toastId = 0;
export function notify(ok: boolean, title: string, output = '') {
  const toast = { id: ++toastId, ok, title, output: output || (ok ? t('完成。', 'Done.') : t('失败。', 'Failed.')), at: Date.now() };
  toasts.value = [...toasts.value.slice(-3), toast];
  activity.value = [toast, ...activity.value].slice(0, 50);
  // Failures stay until dismissed; successes fade.
  if (ok) setTimeout(() => dismiss(toast.id), 4500);
}
export function dismiss(id: number) {
  toasts.value = toasts.value.filter(toast => toast.id !== id);
}

// ----- dialogs ------------------------------------------------------------------------------
export interface ConfirmRequest {
  title: string;
  body: ComponentChildren;
  confirm: string;
  danger?: boolean;
  /** An optional extra choice shown as a checkbox, e.g. "also delete configuration". */
  option?: { label: string; hint?: string };
  resolve: (answer: { ok: boolean; option: boolean }) => void;
}
export const confirmRequest = signal<ConfirmRequest | null>(null);
export function ask(request: Omit<ConfirmRequest, 'resolve'>): Promise<{ ok: boolean; option: boolean }> {
  return new Promise(resolve => { confirmRequest.value = { ...request, resolve }; });
}

export type Dialog = 'add' | 'credential' | 'palette' | 'activity' | 'settings' | 'hub' | 'help' | null;
export const dialog = signal<Dialog>(null);

// ----- refresh and operations ---------------------------------------------------------------
const snapshots = snapshotGate();
const STATE_TIMEOUT_MS = 75_000;
type Listener = (next: State) => void;
const listeners = new Set<Listener>();
/** Called with every fresh snapshot (editors reconcile their drafts here). */
export function onState(listener: Listener) {
  listeners.add(listener);
  return () => listeners.delete(listener);
}

export async function refresh(timeoutMs = STATE_TIMEOUT_MS): Promise<boolean> {
  const mine = snapshots.begin();
  try {
    const next = await api<State>('/api/state', undefined, Math.min(timeoutMs, STATE_TIMEOUT_MS));
    if (!snapshots.current(mine)) return false;
    if (!next || !Array.isArray(next.integrations)) throw new Error('bad state');
    batch(() => {
      state.value = next;
      offline.value = null;
      lastRefresh.value = Date.now();
      // A bare URL opens the dashboard. Keep deep links until the instance disappears.
      const all = next.integrations.flatMap(item => item.targets.map(target => target.target));
      if (selected.value && !all.includes(selected.value)) selected.value = null;
    });
    writeHash();
    for (const listener of listeners) listener(next);
    return true;
  } catch (error) {
    if (!snapshots.current(mine)) return false;
    offline.value = error instanceof Offline ? error.message : t('管理服务没有返回有效状态。', 'The management service did not return a valid status.');
    return false;
  } finally {
    snapshots.finish();
  }
}

/**
 * One change at a time: shows service.sh's own words as a toast and refreshes before resolving,
 * so editors see their own save's refresh (draft.ts relies on that ordering).
 */
export async function run(label: string, path: string, body: unknown): Promise<Result | null> {
  if (busy.value) {
    notify(false, label, t(`正在处理“${busy.value}”，等它结束再试。`, `Currently running "${busy.value}"; wait for it to finish and try again.`));
    return null;
  }
  busy.value = label;
  snapshots.invalidate(); // An older state query must not paint over this change.
  let result: Result;
  try {
    result = await post(path, body);
  } catch (error) {
    result = { ok: false, output: error instanceof Error ? error.message : String(error) };
  }
  notify(result.ok, label, result.output);
  try { await refresh(); } finally { busy.value = null; }
  return result;
}

export function startPolling() {
  const poll = () => { if (!busy.value && !document.hidden && snapshots.canPoll()) void refresh(); };
  poll();
  setInterval(poll, 4000);
  document.addEventListener('visibilitychange', poll);
}
