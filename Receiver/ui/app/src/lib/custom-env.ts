import type { CustomEnvEntry } from '../types.ts';
import type { Lang } from './i18n.ts';

export const CUSTOM_ENV_LIMIT = 64;
export const CUSTOM_ENV_VALUE_MAX = 8192;

const ENV_NAME_PATTERN = /^[A-Za-z_][A-Za-z0-9_]{0,127}$/;
const CONTROL_CHARS = /[\u0000-\u001f\u007f]/;
const RESERVED_PREFIXES = ['HARNESSHUB_', 'LD_', 'DYLD_'];

const PROXY_NAMES = new Set([
  'HTTP_PROXY',
  'HTTPS_PROXY',
  'ALL_PROXY',
  'NO_PROXY',
  'NODE_USE_ENV_PROXY',
]);

const RESERVED_NAMES = new Set([
  'PATH', 'PATHEXT', 'SYSTEMROOT', 'SYSTEMDRIVE', 'COMSPEC', 'WINDIR',
  'TEMP', 'TMP', 'TMPDIR', 'HOME', 'USERPROFILE', 'HOMEPATH', 'HOMEDRIVE',
  'APPDATA', 'LOCALAPPDATA', 'PROGRAMFILES', 'PROGRAMFILES(X86)',
  'USERNAME', 'USERDOMAIN', 'USER', 'LOGNAME', 'SHELL', 'PWD', 'OLDPWD', 'SHLVL',
  'IFS', 'ENV', 'BASH_ENV', 'PROMPT_COMMAND', 'CDPATH', 'SHELLOPTS', 'BASHOPTS',
  'GLOBIGNORE', 'FPATH', 'ZDOTDIR',
  'SUDO_ASKPASS', 'SUDO_USER', 'SUDO_UID', 'SUDO_GID', 'SUDO_COMMAND',
  'WSLENV', 'WSL_INTEROP', 'WSL_DISTRO_NAME',
  'XDG_CONFIG_HOME', 'XDG_DATA_HOME', 'XDG_STATE_HOME', 'XDG_CACHE_HOME', 'XDG_RUNTIME_DIR',
  'DISPLAY', 'WAYLAND_DISPLAY', 'DBUS_SESSION_BUS_ADDRESS', 'SSH_AUTH_SOCK',
  'LANG', 'LC_ALL', 'LC_MESSAGES', 'LANGUAGE',
  'NUMBER_OF_PROCESSORS', 'PROCESSOR_ARCHITECTURE',
  'NODE_OPTIONS', 'NODE_PATH', 'NODE_REDIRECT_WARNINGS',
  'NODE_EXTRA_CA_CERTS', 'NODE_USE_SYSTEM_CA', 'SSL_CERT_FILE', 'SSL_CERT_DIR',
  'OPENSSL_CONF', 'OPENSSL_ENGINES', 'OPENSSL_MODULES',
  'PYTHONSTARTUP', 'PYTHONPATH', 'RUBYOPT', 'PERL5OPT', 'PERL5LIB',
  'JAVA_TOOL_OPTIONS', '_JAVA_OPTIONS',
  'DOTNET_STARTUP_HOOKS', 'CORECLR_PROFILER', 'CORECLR_PROFILER_PATH',
  'COR_PROFILER', 'COR_PROFILER_PATH',
  'GCONV_PATH', 'LOCPATH', 'HOSTALIASES', 'RES_OPTIONS', 'MALLOC_CHECK_',
  'CODEX_HOME', 'CODEX_BIN', 'CODEX_INTERNAL_ORIGINATOR_OVERRIDE',
  'CLAUDE_CONFIG_DIR', 'CLAUDE_BIN', 'CLAUDE_CODE_OAUTH_TOKEN',
  'CLAUDE_CODE_ENTRYPOINT', 'CLAUDE_AGENT_SDK_CLIENT_APP',
  'CLAUDE_CODE_ENTRYPOINT_ON_REQUESTS', 'DISABLE_AUTOUPDATER',
  'DSH_HOME', 'DSH_BIN', 'DSH_BUNDLED_SKILL_DIR', 'DSH_STDOUT_GUARD_TAGS',
  'ANTIGRAVITY_BIN', 'ANTIGRAVITY_GEMINI_DIR', 'ANTIGRAVITY_APP_DATA_DIR',
  'ANTIGRAVITY_CONFIG_REL_DIR', 'AGY_ACCOUNT',
]);

export interface CustomEnvRow {
  key: string;
  name: string;
  secret: boolean;
  value: string;
  savedSecret: boolean;
  savedName: string | null;
  savedHasValue: boolean;
}

export interface CustomEnvSaveItem {
  name: string;
  secret: boolean;
  keep?: boolean;
  value?: string;
}

export interface CustomEnvValidation {
  ok: boolean;
  entries: CustomEnvSaveItem[];
  rowErrors: Record<string, string>;
  formError: string | null;
}

const pick = (lang: Lang, zh: string, en: string) => (lang === 'zh-CN' ? zh : en);

export function customEnvReservedReason(name: string, declaredSecrets: string[] = [], lang: Lang = 'zh-CN'): string | null {
  if (!ENV_NAME_PATTERN.test(name)) {
    return pick(
      lang,
      '变量名只能用字母、数字和下划线，不能以数字开头（最多 128 字符）。',
      'Use letters, digits, and underscores only; cannot start with a digit (max 128 chars).',
    );
  }
  const upper = name.toUpperCase();
  if (PROXY_NAMES.has(upper)) {
    return pick(
      lang,
      '代理变量请在本页「代理」中设置。',
      'Manage proxy variables under Proxy on this tab.',
    );
  }
  // Declared key names are allowed here on purpose: this editor and the Keys section write the
  // same secret custom-env entry, so the same name is one editable source rather than a conflict.
  void declaredSecrets;
  if (RESERVED_PREFIXES.some(prefix => upper.startsWith(prefix)) || RESERVED_NAMES.has(upper)) {
    return pick(
      lang,
      '产品或系统保留环境变量，禁止覆盖。',
      'Reserved product or system variable; cannot be overridden.',
    );
  }
  return null;
}

export function looksLikeSecretName(name: string): boolean {
  return /(?:^|_)(?:API_?KEY|TOKEN|SECRET|PASSWORD|CREDENTIAL)$/i.test(name.trim());
}

export function isDeclaredSecret(name: string, declaredSecrets: string[] = []): boolean {
  const upper = name.trim().toUpperCase();
  return declaredSecrets.some(item => item.trim().toUpperCase() === upper);
}

export function canKeepSavedSecret(row: CustomEnvRow): boolean {
  return row.secret && row.savedSecret && row.savedHasValue && row.savedName !== null && row.name.trim() === row.savedName;
}

export function customEnvDirty(rows: CustomEnvRow[], savedEntries: CustomEnvEntry[]): boolean {
  if (rows.length !== savedEntries.length) return true;
  for (let index = 0; index < rows.length; index += 1) {
    const row = rows[index];
    const saved = savedEntries[index];
    if (row.name.trim() !== saved.name) return true;
    if (row.secret !== saved.secret) return true;
    if (saved.secret) {
      if (row.value.length > 0) return true;
      if (!row.savedSecret || !row.savedHasValue || row.savedName !== saved.name) return true;
    } else if (row.value !== (saved.value ?? '')) {
      return true;
    }
  }
  return false;
}

export function validateCustomEnvForm(
  rows: CustomEnvRow[],
  declaredSecrets: string[] = [],
  lang: Lang = 'zh-CN',
): CustomEnvValidation {
  const rowErrors: Record<string, string> = {};
  const entries: CustomEnvSaveItem[] = [];
  let formError: string | null = null;

  if (rows.length > CUSTOM_ENV_LIMIT) {
    formError = pick(
      lang,
      `最多保存 ${CUSTOM_ENV_LIMIT} 个自定义环境变量。`,
      `At most ${CUSTOM_ENV_LIMIT} custom environment variables are allowed.`,
    );
  }

  const seen = new Map<string, string>();
  for (const row of rows) {
    const name = row.name.trim();
    if (!name) {
      rowErrors[row.key] = pick(lang, '请输入环境变量名。', 'Enter a variable name.');
      continue;
    }
    const reserved = customEnvReservedReason(name, declaredSecrets, lang);
    if (reserved) {
      rowErrors[row.key] = reserved;
      continue;
    }
    if (isDeclaredSecret(name, declaredSecrets) && row.secret !== true) {
      rowErrors[row.key] = pick(lang, '已声明的密钥必须按敏感值保存。', 'A declared key must be stored as a secret.');
      continue;
    }
    const upper = name.toUpperCase();
    if (seen.has(upper)) {
      const duplicateMessage = pick(lang, '变量名重复（不区分大小写）。', 'Duplicate variable name (case-insensitive).');
      rowErrors[row.key] = duplicateMessage;
      const firstKey = seen.get(upper)!;
      if (!rowErrors[firstKey]) rowErrors[firstKey] = duplicateMessage;
      continue;
    }
    seen.set(upper, row.key);

    if (row.value.length === 0) {
      if (canKeepSavedSecret(row)) {
        entries.push({ name, secret: true, keep: true });
        continue;
      }
      if (!row.secret && row.savedSecret) {
        rowErrors[row.key] = pick(
          lang,
          '敏感变量改为普通值时必须输入新值。',
          'Enter a new value when switching a secret variable to plain.',
        );
        continue;
      }
      rowErrors[row.key] = pick(lang, '变量值不能为空。', 'Enter a value.');
      continue;
    }

    if (row.value.length > CUSTOM_ENV_VALUE_MAX || CONTROL_CHARS.test(row.value)) {
      rowErrors[row.key] = pick(
        lang,
        `值不能包含换行或控制字符，且不超过 ${CUSTOM_ENV_VALUE_MAX} 字符。`,
        `Value cannot contain newlines or control characters (max ${CUSTOM_ENV_VALUE_MAX} chars).`,
      );
      continue;
    }

    entries.push({ name, secret: row.secret, keep: false, value: row.value });
  }

  const ok = formError === null && Object.keys(rowErrors).length === 0;
  return { ok, entries: ok ? entries : [], rowErrors, formError };
}
