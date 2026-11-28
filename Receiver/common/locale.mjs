// Shared locale resolution and request-scoped language context for Receiver CLI, UI server, and adapters.
import { AsyncLocalStorage } from 'node:async_hooks';

export const SUPPORTED_LANGS = Object.freeze(['zh-CN', 'en']);
export const LANG_PREFS = Object.freeze(['auto', 'zh-CN', 'en']);

const UNSET_LOCALES = new Set(['', 'auto', 'system', 'default']);
const requestLangStorage = new AsyncLocalStorage();

function safeIntlLocale() {
  try {
    return Intl.DateTimeFormat().resolvedOptions().locale ?? '';
  } catch {
    return '';
  }
}

export function normalizeLang(value) {
  if (typeof value !== 'string') return null;
  const trimmed = value.trim();
  if (!trimmed) return null;
  const base = trimmed.split(/[.\s@]/, 1)[0].toLowerCase();
  if (UNSET_LOCALES.has(trimmed.toLowerCase()) || UNSET_LOCALES.has(base)) return null;
  if (/^zh(?:$|[-_])/i.test(base)) return 'zh-CN';
  return 'en';
}

export function normalizeLangPref(value) {
  if (value == null) return 'auto';
  const trimmed = String(value).trim();
  if (!trimmed) return 'auto';
  const lower = trimmed.toLowerCase();
  if (lower === 'auto' || lower === 'system' || lower === 'default') return 'auto';
  return normalizeLang(trimmed) ?? 'auto';
}

export function normalizeAcceptLanguage(header) {
  const raw = Array.isArray(header) ? header.join(',') : header;
  if (typeof raw !== 'string' || !raw.trim()) return null;
  const candidates = [];
  let index = 0;
  for (const part of raw.split(',')) {
    const segments = part.trim().split(';');
    const tag = segments[0]?.trim() ?? '';
    if (!tag || tag === '*') {
      index += 1;
      continue;
    }
    let q = 1;
    for (const param of segments.slice(1)) {
      const match = /^q=([0-9]+(?:\.[0-9]+)?)$/i.exec(param.trim());
      if (match) {
        const parsed = Number(match[1]);
        if (Number.isFinite(parsed) && parsed >= 0 && parsed <= 1) q = parsed;
      }
    }
    if (q > 0) candidates.push({ tag, q, index });
    index += 1;
  }
  candidates.sort((left, right) => right.q - left.q || left.index - right.index);
  for (const entry of candidates) {
    const resolved = normalizeLang(entry.tag);
    if (resolved) return resolved;
  }
  return null;
}

export function detectSystemLang(env = process.env, fallbackLocale) {
  const languageCandidate = typeof env?.LANGUAGE === 'string'
    ? env.LANGUAGE.split(':').map(part => part.trim()).find(Boolean) ?? null
    : null;
  const sources = [
    env?.HARNESSHUB_LANG,
    env?.LC_ALL,
    env?.LC_MESSAGES,
    languageCandidate,
    env?.LANG,
    fallbackLocale ?? safeIntlLocale(),
  ];
  for (const candidate of sources) {
    const resolved = normalizeLang(candidate);
    if (resolved) return resolved;
  }
  return 'en';
}

export function getRequestLang() {
  return requestLangStorage.getStore() ?? null;
}

export function runWithLang(lang, fn) {
  const normalized = normalizeLang(lang);
  return requestLangStorage.run(normalized, fn);
}

export function currentLang(explicitLang = null, env = process.env) {
  return normalizeLang(explicitLang) ?? getRequestLang() ?? detectSystemLang(env);
}

export function isZh(explicitLang = null, env = process.env) {
  return currentLang(explicitLang, env) === 'zh-CN';
}

export function msg(zh, en, explicitLang = null, env = process.env) {
  return currentLang(explicitLang, env) === 'zh-CN' ? zh : en;
}

export function withLangEnv(env = process.env, explicitLang = null) {
  return { ...env, HARNESSHUB_LANG: currentLang(explicitLang, env) };
}

function parseExplicitPref(value) {
  if (typeof value !== 'string') return null;
  const trimmed = value.trim();
  const lower = trimmed.toLowerCase();
  if (lower === 'auto' || lower === 'system') return 'auto';
  if (/^(?:zh(?:[-_.@][a-z0-9_-]+)?|en(?:[-_.@][a-z0-9_-]+)?)$/i.test(trimmed)) {
    return normalizeLang(trimmed);
  }
  return null;
}

export function parseCliLangArgs(argv = process.argv.slice(2), env = process.env) {
  const rest = [];
  let langPref = null;
  let invalid = null;
  for (let index = 0; index < argv.length; index += 1) {
    const arg = argv[index];
    if (arg === '--lang') {
      const next = argv[index + 1];
      const parsed = parseExplicitPref(next);
      if (next === undefined || !parsed) {
        invalid = next ?? '';
      } else {
        langPref = parsed;
      }
      index += 1;
      continue;
    }
    if (typeof arg === 'string' && arg.startsWith('--lang=')) {
      const value = arg.slice('--lang='.length);
      const parsed = parseExplicitPref(value);
      if (!parsed) invalid = value;
      else langPref = parsed;
      continue;
    }
    rest.push(arg);
  }
  let lang = null;
  if (langPref === 'auto') {
    const cleanEnv = { ...env };
    delete cleanEnv.HARNESSHUB_LANG;
    lang = detectSystemLang(cleanEnv);
  } else if (langPref) {
    lang = langPref;
  }
  return { langPref, lang, invalid, args: rest };
}
