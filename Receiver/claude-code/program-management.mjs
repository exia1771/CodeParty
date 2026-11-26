// The current Claude Code Receiver is available on Linux/WSL, not native Windows.
// Its bundled Agent SDK is a separately downloadable, pinned dependency, not
// an independently updatable CLI installation.
import { readFileSync } from 'node:fs';
import { stat } from 'node:fs/promises';
import { fileURLToPath } from 'node:url';
import path from 'node:path';

const sdkPackage = '@anthropic-ai/claude-agent-sdk';
const sdkVersion = JSON.parse(readFileSync(new URL('./package.json', import.meta.url), 'utf8')).dependencies?.[sdkPackage];
if (typeof sdkVersion !== 'string') throw new Error('Claude Receiver Agent SDK must declare a fixed dependency version.');

// Resolve the actual installed native SDK component, not its JS SDK version number.
async function resolveBundledExecutable(section) {
  if (!section || section.executable != null || !['x64', 'arm64'].includes(process.arch) || process.platform !== 'linux') return null;
  const root = fileURLToPath(new URL('./node_modules/@anthropic-ai/', import.meta.url));
  const base = `claude-agent-sdk-linux-${process.arch}`;
  const glibc = Boolean(process.report?.getReport()?.header?.glibcVersionRuntime);
  for (const name of glibc ? [base, `${base}-musl`] : [`${base}-musl`, base]) {
    const file = path.join(root, name, 'claude');
    if (await stat(file).then(info => info.isFile(), () => false)) return file;
  }
  return null;
}

export default Object.freeze({
  version: 1,
  integration: 'claude-code',
  harness: 'claude',
  display_name: 'Claude Code',
  platforms: Object.freeze(['linux']),
  resolve_executable: resolveBundledExecutable,
  update_sources: Object.freeze([Object.freeze({ source: 'npm-global', adapter: 'npm', package_name: '@anthropic-ai/claude-code' })]),
  downloads: Object.freeze([
    Object.freeze({ id: 'npm', label: 'NPM 程序包', kind: 'npm-package', package_name: '@anthropic-ai/claude-code' }),
    Object.freeze({ id: 'official', label: '官方安装与版本管理', kind: 'official-page', url: 'https://code.claude.com/docs/en/setup' }),
    Object.freeze({ id: 'agent-sdk', label: 'NPM SDK 包', kind: 'npm-package', package_name: sdkPackage,
      component_id: 'agent-sdk', component_label: 'Claude Agent SDK', component_optional: true, version: sdkVersion }),
  ]),
});
