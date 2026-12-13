// Runtime content of the Receiver npm package.
//
// The official tarball is selected from `git ls-files` with a positive allowlist, plus the
// `ui/dist` files produced by a clean build in this run. Untracked local files (token.env,
// secrets.env, proxy.env, config backups, editor metadata, downloaded archives) can therefore
// never enter the tarball, regardless of their name. Tests and frontend sources are excluded by
// construction rather than by a filename blacklist.
import { existsSync, readdirSync, statSync } from 'node:fs';
import path from 'node:path';

export const ROOT_FILES = Object.freeze(['package.json', 'README.md']);
export const RUNTIME_DIRECTORIES = Object.freeze([
  'scripts',
  'common',
  'skills',
  'ui',
  'antigravity',
  'codex-app-server',
  'dsh-acp',
  'claude-code',
  'minimax-code',
]);
export const ADAPTERS = Object.freeze(['antigravity', 'codex-app-server', 'dsh-acp', 'claude-code', 'minimax-code']);

// Entry points that must survive packaging. `scripts/receiver-cli.mjs` is added by the runtime
// branch and is verified as a warning until both branches are integrated.
export const REQUIRED_FILES = Object.freeze([
  'package.json',
  'README.md',
  'ui/server.mjs',
  'ui/dist/index.html',
  'common/connector.mjs',
  'common/lock-owner.mjs',
  'common/browser-preview.mjs',
  'common/web-skill.mjs',
  'common/cli-session.mjs',
  'skills/web-artifacts/SKILL.md',
  'common/program-install.mjs',
  'scripts/receiver-package-guard.mjs',
  'scripts/minimax-login-session.mjs',
  'antigravity/managed-install.mjs',
  'antigravity/service.conf',
  'antigravity/src/connector-cli.mjs',
  'codex-app-server/service.conf',
  'codex-app-server/managed-install.mjs',
  'codex-app-server/src/connector-cli.mjs',
  'dsh-acp/service.conf',
  'dsh-acp/src/connector-cli.mjs',
  'claude-code/service.conf',
  'claude-code/src/connector-cli.mjs',
  'minimax-code/service.conf',
  'minimax-code/src/connector-cli.mjs',
  'minimax-code/program-management.mjs',
  'claude-code/src/sdk-package.mjs',
  'claude-code/dependency-status.mjs',
]);

export const ENTRY_FILE = 'scripts/receiver-cli.mjs';

const ADAPTER_ROOT_FILES = new Set([
  'service.conf', 'config.example.json', 'package.json', 'package-lock.json',
  'managed-install.mjs', 'program-management.mjs', 'dependency-status.mjs', 'README.md', 'README.en.md',
]);
const DIST_ASSET_EXTENSIONS = new Set(['.js', '.css', '.woff', '.woff2', '.ttf', '.svg', '.png', '.webp', '.ico']);

function isScript(relative) {
  return /^scripts\/[^/]+\.(?:mjs|sh|ps1|cs)$/.test(relative);
}

function isCommon(relative) {
  if (/^common\/[^/]+\.mjs$/.test(relative)) return true;
  if (/^common\/hub\/[^/]+\.(?:mjs|cjs|js|json)$/.test(relative)) return true;
  return /^common\/browser-preview\/(?:package\.json|package-lock\.json|README(?:\.en)?\.md)$/.test(relative);
}

function isSkill(relative) {
  return relative === 'skills/web-artifacts/SKILL.md';
}

function isUi(relative) {
  return /^ui\/[^/]+\.mjs$/.test(relative)
    || relative === 'ui/dist/index.html'
    || relative === 'ui/dist/third-party-licenses.txt'
    || /^ui\/dist\/assets\/[^/]+$/.test(relative) && DIST_ASSET_EXTENSIONS.has(path.extname(relative));
}

function isAdapter(relative) {
  const [adapter, ...rest] = relative.split('/');
  if (!ADAPTERS.includes(adapter) || rest.length === 0) return false;
  const inner = rest.join('/');
  if (inner.startsWith('src/')) return /^src\/.+\.(?:mjs|cjs|js)$/.test(inner);
  return ADAPTER_ROOT_FILES.has(inner) && !inner.includes('/');
}

/** Positive allowlist for a repository-relative runtime path. */
export function isRuntimeFile(relative) {
  if (relative.startsWith('/') || relative.includes('..') || relative.includes('\\')) return false;
  const segments = relative.split('/');
  if (segments.some(segment => segment === 'test' || segment === 'e2e' || segment === 'node_modules' || segment.startsWith('.'))) return false;
  if (ROOT_FILES.includes(relative)) return true;
  if (isScript(relative)) return true;
  if (isCommon(relative)) return true;
  if (isSkill(relative)) return true;
  if (isUi(relative)) return true;
  return isAdapter(relative);
}

/** Combine tracked source files with this run's built console output. */
export function selectRuntimeFiles(tracked, distFiles = []) {
  const selected = new Set();
  for (const file of tracked) if (isRuntimeFile(file)) selected.add(file);
  for (const file of distFiles) if (isRuntimeFile(file)) selected.add(file);
  return [...selected].sort();
}

/** Built console files, relative to the Receiver directory. */
export function listDistFiles(root) {
  const base = path.join(root, 'ui', 'dist');
  const files = [];
  if (!existsSync(base)) return files;
  const walk = (absolute, relative) => {
    for (const entry of readdirSync(absolute, { withFileTypes: true })) {
      const childRelative = `${relative}/${entry.name}`;
      const childAbsolute = path.join(absolute, entry.name);
      if (entry.isDirectory()) walk(childAbsolute, childRelative);
      else if (entry.isFile() && isRuntimeFile(childRelative)) files.push(childRelative);
    }
  };
  walk(base, 'ui/dist');
  return files;
}

/** Required files that are absent from the selected layout. */
export function missingRequired(files) {
  const present = new Set(files);
  return REQUIRED_FILES.filter(file => !present.has(file));
}

/** True when a path exists as a regular file. */
export function isFile(file) {
  try { return statSync(file).isFile(); } catch { return false; }
}
