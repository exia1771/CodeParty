import assert from 'node:assert/strict';
import test from 'node:test';
import {
  currentLang,
  detectSystemLang,
  msg,
  normalizeAcceptLanguage,
  normalizeLang,
  normalizeLangPref,
  parseCliLangArgs,
  runWithLang,
  withLangEnv,
} from '../locale.mjs';

test('normalizeLang maps zh* to zh-CN, non-zh and POSIX locales to en, and auto/empty values to null', () => {
  assert.equal(normalizeLang('zh'), 'zh-CN');
  assert.equal(normalizeLang('zh-CN'), 'zh-CN');
  assert.equal(normalizeLang('zh_CN.UTF-8'), 'zh-CN');
  assert.equal(normalizeLang('zh-Hant-TW'), 'zh-CN');
  assert.equal(normalizeLang('en'), 'en');
  assert.equal(normalizeLang('en-US'), 'en');
  assert.equal(normalizeLang('ja_JP.UTF-8'), 'en');
  assert.equal(normalizeLang('C.UTF-8'), 'en');
  assert.equal(normalizeLang('POSIX'), 'en');
  assert.equal(normalizeLang('auto'), null);
  assert.equal(normalizeLang('system'), null);
  assert.equal(normalizeLang(''), null);
});

test('normalizeAcceptLanguage picks highest-q language and falls back cleanly', () => {
  assert.equal(normalizeAcceptLanguage('en-US,en;q=0.9,zh-CN;q=0.8'), 'en');
  assert.equal(normalizeAcceptLanguage('fr-CH, zh-CN;q=0.9, en;q=0.8'), 'en');
  assert.equal(normalizeAcceptLanguage('en;q=0.4, zh-Hans;q=0.9'), 'zh-CN');
  assert.equal(normalizeAcceptLanguage('*, *;q=0.5'), null);
  assert.equal(normalizeAcceptLanguage(''), null);
});

test('detectSystemLang respects HARNESSHUB_LANG -> POSIX precedence (including LC_ALL=C.UTF-8) -> Intl fallback', () => {
  assert.equal(detectSystemLang({ HARNESSHUB_LANG: 'en', LANG: 'zh_CN.UTF-8' }, 'zh-CN'), 'en');
  assert.equal(detectSystemLang({ LC_ALL: 'C.UTF-8', LANG: 'zh_CN.UTF-8' }, 'zh-CN'), 'en');
  assert.equal(detectSystemLang({ LC_ALL: 'POSIX', LC_MESSAGES: 'zh_CN.UTF-8', LANG: 'zh_CN.UTF-8' }, 'zh-CN'), 'en');
  assert.equal(detectSystemLang({ LC_ALL: 'zh_CN.UTF-8', LANG: 'en_US.UTF-8' }, 'en-US'), 'zh-CN');
  assert.equal(detectSystemLang({ LC_MESSAGES: 'C.UTF-8', LANG: 'zh_CN.UTF-8' }, 'zh-CN'), 'en');
  assert.equal(detectSystemLang({ LC_MESSAGES: 'zh_TW.UTF-8', LANG: 'en_US.UTF-8' }, 'en-US'), 'zh-CN');
  assert.equal(detectSystemLang({ LANGUAGE: 'zh_CN:en_US', LANG: 'en_US.UTF-8' }, 'en-US'), 'zh-CN');
  assert.equal(detectSystemLang({ LANG: 'C.UTF-8' }, 'zh-CN'), 'en');
  assert.equal(detectSystemLang({}, 'zh-CN'), 'zh-CN');
  assert.equal(detectSystemLang({}, ''), 'en');
});

test('runWithLang isolates concurrent async request scopes', async () => {
  const results = await Promise.all([
    runWithLang('zh-CN', async () => {
      await new Promise(resolve => setTimeout(resolve, 10));
      return { lang: currentLang(null, { HARNESSHUB_LANG: 'en' }), text: msg('中文', 'English'), child: withLangEnv({}).HARNESSHUB_LANG };
    }),
    runWithLang('en', async () => {
      await new Promise(resolve => setTimeout(resolve, 5));
      return { lang: currentLang(null, { HARNESSHUB_LANG: 'zh-CN' }), text: msg('中文', 'English'), child: withLangEnv({}).HARNESSHUB_LANG };
    }),
  ]);
  assert.deepEqual(results[0], { lang: 'zh-CN', text: '中文', child: 'zh-CN' });
  assert.deepEqual(results[1], { lang: 'en', text: 'English', child: 'en' });
  assert.equal(normalizeLangPref(undefined), 'auto');
  assert.equal(normalizeLangPref('zh'), 'zh-CN');
  assert.equal(normalizeLangPref('en-US'), 'en');
});

test('parseCliLangArgs extracts --lang flag cleanly', () => {
  const explicit = parseCliLangArgs(['--lang', 'zh-CN', 'status', '--json'], { HARNESSHUB_LANG: 'en' });
  assert.deepEqual(explicit, { langPref: 'zh-CN', lang: 'zh-CN', invalid: null, args: ['status', '--json'] });

  const auto = parseCliLangArgs(['--lang=auto', 'list'], { HARNESSHUB_LANG: 'en', LANG: 'zh_CN.UTF-8' });
  assert.deepEqual(auto, { langPref: 'auto', lang: 'zh-CN', invalid: null, args: ['list'] });

  const bad = parseCliLangArgs(['--lang=invalid', 'list'], {});
  assert.equal(bad.invalid, 'invalid');
  assert.deepEqual(bad.args, ['list']);
});
