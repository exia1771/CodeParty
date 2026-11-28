// Pure browser/UI language preference helpers (Node-testable with erasable TypeScript syntax).
export type Lang = 'zh-CN' | 'en';
export type LangPref = 'auto' | Lang;

export const LANG_STORAGE_KEY = 'receiver-ui-lang';

/** Normalize a stored or explicit UI language preference to 'auto' | 'zh-CN' | 'en'. */
export function normalizeLangPref(value: string | null | undefined): LangPref {
  if (typeof value !== 'string') return 'auto';
  const trimmed = value.trim().toLowerCase();
  if (!trimmed || trimmed === 'auto' || trimmed === 'system' || trimmed === 'default') return 'auto';
  if (/^zh(?:$|[-_.@])/.test(trimmed)) return 'zh-CN';
  if (/^en(?:$|[-_.@])/.test(trimmed)) return 'en';
  return 'auto';
}

/** Map the primary browser language tag: zh series -> 'zh-CN', all others -> 'en'. */
export function normalizeBrowserLocale(tag: string | null | undefined): Lang | null {
  if (typeof tag !== 'string') return null;
  const trimmed = tag.trim().toLowerCase();
  if (!trimmed) return null;
  return /^zh(?:$|[-_])/.test(trimmed) ? 'zh-CN' : 'en';
}

/** Resolve browser preferred languages (the first valid tag decides: zh* -> 'zh-CN', else 'en'). */
export function resolveBrowserLang(languages?: readonly string[] | string | null): Lang {
  const list = Array.isArray(languages) ? languages : typeof languages === 'string' ? [languages] : [];
  for (const item of list) {
    const resolved = normalizeBrowserLocale(item);
    if (resolved) return resolved;
  }
  return 'en';
}

/** Parse optional ?lang= URL preview parameter without overwriting saved preferences. */
export function parseQueryLang(search: string | null | undefined): LangPref | null {
  if (typeof search !== 'string' || !search) return null;
  const params = new URLSearchParams(search.startsWith('?') ? search.slice(1) : search);
  const raw = params.get('lang');
  if (raw === null) return null;
  const trimmed = raw.trim().toLowerCase();
  if (!trimmed || trimmed === 'auto' || trimmed === 'system' || trimmed === 'default') return 'auto';
  if (/^zh(?:$|[-_.@])/.test(trimmed)) return 'zh-CN';
  return 'en';
}

/** Resolve effective display language from stored preference, optional URL override, and browser languages. */
export function resolveEffectiveLang(
  pref: LangPref,
  browserLanguages?: readonly string[] | string | null,
  queryOverride: LangPref | null = null,
): Lang {
  const activePref = queryOverride ?? pref;
  if (activePref === 'zh-CN' || activePref === 'en') return activePref;
  return resolveBrowserLang(browserLanguages);
}

/** Pick localized value based on resolved UI language. */
export function langMsg<T>(zh: T, en: T, lang: Lang = 'zh-CN'): T {
  return lang === 'zh-CN' ? zh : en;
}

/** BCP 47 tag matching resolved UI language for Intl formatting and <html lang>. */
export function intlLocale(lang: Lang): string {
  return lang === 'zh-CN' ? 'zh-CN' : 'en-US';
}
