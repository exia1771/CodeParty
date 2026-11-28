import { computed, signal } from '@preact/signals';
import {
  intlLocale, langMsg, LANG_STORAGE_KEY, normalizeLangPref, parseQueryLang, resolveEffectiveLang,
  type Lang, type LangPref,
} from './lib/i18n.ts';

export type { Lang, LangPref };
export { LANG_STORAGE_KEY, langMsg };

const readBrowserLocales = (): string[] => {
  if (typeof navigator === 'undefined') return [];
  const list = Array.isArray(navigator.languages) && navigator.languages.length
    ? navigator.languages
    : navigator.language ? [navigator.language] : [];
  return [...list];
};

const readStoredPref = (): LangPref => {
  try {
    return normalizeLangPref(typeof localStorage !== 'undefined' ? localStorage.getItem(LANG_STORAGE_KEY) : null);
  } catch {
    return 'auto';
  }
};

export const langPref = signal<LangPref>(readStoredPref());
export const browserLocales = signal<string[]>(readBrowserLocales());
export const urlLangOverride = signal<LangPref | null>(
  typeof location !== 'undefined' ? parseQueryLang(location.search) : null,
);

export const resolvedLang = computed<Lang>(() =>
  resolveEffectiveLang(langPref.value, browserLocales.value, urlLangOverride.value));

export function t<T>(zh: T, en: T): T {
  return langMsg(zh, en, resolvedLang.value);
}

export function pageTitle(lang: Lang): string {
  return lang === 'zh-CN' ? 'Code Party · 接收端驿站' : 'Code Party · Receiver Station';
}

export function applyLang(lang: Lang = resolvedLang.value) {
  if (typeof document !== 'undefined') {
    document.documentElement.lang = intlLocale(lang);
    document.title = pageTitle(lang);
  }
}

export function setLangPref(next: LangPref) {
  urlLangOverride.value = null;
  langPref.value = next;
  try {
    localStorage.setItem(LANG_STORAGE_KEY, next);
  } catch { /* ignore storage restrictions */ }
  try {
    if (typeof history !== 'undefined' && typeof location !== 'undefined') {
      const url = new URL(location.href);
      if (url.searchParams.has('lang')) {
        url.searchParams.delete('lang');
        history.replaceState(history.state, '', `${url.pathname}${url.search}${url.hash}`);
      }
    }
  } catch { /* ignore history restrictions */ }
  applyLang(resolvedLang.value);
}

export function watchBrowserLanguage() {
  applyLang(resolvedLang.value);
  if (typeof window === 'undefined') return;
  window.addEventListener('languagechange', () => {
    browserLocales.value = readBrowserLocales();
    applyLang(resolvedLang.value);
  });
}
