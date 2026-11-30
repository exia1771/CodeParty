// The current Claude Code Receiver is available on Linux/WSL, not native Windows.
// Its bundled Agent SDK is a separately downloadable, pinned dependency, not
// an independently updatable CLI installation.
import { readFileSync } from 'node:fs';
import { resolveClaudeNativeExecutable } from './src/sdk-package.mjs';

const sdkPackage = '@anthropic-ai/claude-agent-sdk';
const sdkVersion = JSON.parse(readFileSync(new URL('./package.json', import.meta.url), 'utf8')).dependencies?.[sdkPackage];
if (typeof sdkVersion !== 'string') throw new Error('Claude Receiver Agent SDK must declare a fixed dependency version.');

// Resolve the actual installed native SDK component, not its JS SDK version number. The SDK may
// live in the adapter's own node_modules or in an ancestor node_modules (for example the npm
// global prefix shared with the installed Receiver); nothing is installed or written here.
async function resolveBundledExecutable(section) {
  if (!section || section.executable != null) return null;
  return resolveClaudeNativeExecutable();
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
