// Receiver program-management provider contract v1. Only official sources.
import { desktopExecutable } from './src/config.mjs';
import { standalone } from './managed-install.mjs';

export default Object.freeze({
  version: 1,
  integration: 'codex-app-server',
  harness: 'codex',
  standalone,
  display_name: 'Codex',
  platforms: Object.freeze(['win32', 'linux']),
  // Share the native launcher's read-only resolution of a vanished desktop build.
  resolve_executable: async section => {
    if (typeof section?.executable !== 'string' || !section.executable) return null;
    const desktop = await desktopExecutable(section.executable);
    return desktop.moved ? desktop.executable : null;
  },
  update_sources: Object.freeze([Object.freeze({ source: 'npm-global', adapter: 'npm', package_name: '@openai/codex' })]),
  downloads: Object.freeze([
    Object.freeze({ id: 'npm', label: 'NPM 程序包', kind: 'npm-package', package_name: '@openai/codex' }),
    Object.freeze({ id: 'official', label: '官方发布页', kind: 'official-page', url: 'https://github.com/openai/codex' }),
  ]),
});
