// Receiver program-management provider contract v1. Only official sources.
//
// MiniMax Code ships two supported installation methods: the official installer
// (default `~/.minimax-code`, overridable with `MCODE_INSTALL_DIR`) and a global
// npm install of `@minimax-ai/code`. Only the npm-global layout belongs to the
// generic npm update adapter; the official installer owns its own release
// switching, so its package root is deliberately not treated as npm-global.
import { readFile, stat } from 'node:fs/promises';
import { homedir } from 'node:os';
import path from 'node:path';

const PACKAGE_NAME = '@minimax-ai/code';
const RELEASE = /^[0-9A-Za-z][0-9A-Za-z._-]*$/;

async function fileType(file) {
  try {
    const info = await stat(file);
    return info.isFile() ? 'file' : info.isDirectory() ? 'directory' : null;
  } catch {
    return null;
  }
}

async function isFile(file) {
  return await fileType(file) === 'file';
}

function installRoot() {
  const explicit = process.env.MCODE_INSTALL_DIR?.trim();
  return explicit && path.isAbsolute(explicit) ? path.resolve(explicit) : path.join(homedir(), '.minimax-code');
}

/** The official installer layout is defined by the launcher location. */
function officialRootFor(launcher, platform) {
  const base = path.basename(launcher).toLowerCase();
  if (platform === 'win32') return base === 'mcode.cmd' || base === 'mcode.ps1' ? path.dirname(launcher) : null;
  return base === 'mcode' && path.basename(path.dirname(launcher)) === 'bin' ? path.dirname(path.dirname(launcher)) : null;
}

async function releaseEntry(root, platform) {
  const release = (await readFile(path.join(root, 'current'), 'utf8').catch(() => '')).trim();
  if (!RELEASE.test(release)) return null;
  const packageRoot = platform === 'win32'
    ? path.join(root, 'releases', release, 'node_modules', ...PACKAGE_NAME.split('/'))
    : path.join(root, 'releases', release, 'lib', 'node_modules', ...PACKAGE_NAME.split('/'));
  let bin;
  try {
    bin = JSON.parse(await readFile(path.join(packageRoot, 'package.json'), 'utf8'))?.bin?.mcode;
  } catch {
    return null;
  }
  if (typeof bin !== 'string' || path.isAbsolute(bin) || bin.split(/[\\/]/).includes('..')) return null;
  const entry = path.resolve(packageRoot, bin);
  if (!entry.startsWith(packageRoot + path.sep) || !await isFile(entry)) return null;
  return entry;
}

/** Read-only resolution of the official installer layout to the real JS entry. */
export async function resolveOfficialExecutable(section, { platform = process.platform, root = installRoot() } = {}) {
  const configured = typeof section?.executable === 'string' && section.executable ? path.resolve(section.executable) : null;
  if (configured) {
    // A launcher defines the root; the install directory itself is also accepted.
    const inferred = officialRootFor(configured, platform)
      ?? (await fileType(configured) === 'directory' ? configured : null);
    return inferred ? releaseEntry(inferred, platform) : null;
  }
  const launcher = platform === 'win32' ? path.join(path.resolve(root), 'mcode.cmd') : path.join(path.resolve(root), 'bin', 'mcode');
  if (!await isFile(launcher)) return null;
  return releaseEntry(path.resolve(root), platform);
}

export default Object.freeze({
  version: 1,
  integration: 'minimax-code',
  harness: 'mcode',
  settings_section: 'minimax',
  display_name: 'MiniMax Code',
  platforms: Object.freeze(['win32', 'linux']),
  update_sources: Object.freeze([
    Object.freeze({ source: 'npm-global', adapter: 'npm', package_name: PACKAGE_NAME }),
  ]),
  downloads: Object.freeze([
    Object.freeze({ id: 'npm', label: 'NPM 程序包', kind: 'npm-package', package_name: PACKAGE_NAME }),
    Object.freeze({ id: 'official', label: '官方仓库与安装说明', kind: 'official-page', url: 'https://github.com/MiniMax-AI/minimax-code' }),
  ]),
  // The official Windows launcher is not an npm shim, so resolve its release
  // entry instead of letting the generic npm-shim parser reject it.
  resolve_executable: section => resolveOfficialExecutable(section),
});
