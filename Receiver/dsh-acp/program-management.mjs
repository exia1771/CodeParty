// Receiver program-management provider contract v1. Only official sources.
export default Object.freeze({
  version: 1,
  integration: 'dsh-acp',
  harness: 'dsh',
  display_name: 'DeepSeek Harness',
  platforms: Object.freeze(['win32', 'linux']),
  update_sources: Object.freeze([Object.freeze({ source: 'npm-global', adapter: 'npm', package_name: '@deepseek-ai/dsh' })]),
  downloads: Object.freeze([
    Object.freeze({ id: 'npm', label: 'NPM 程序包', kind: 'npm-package', package_name: '@deepseek-ai/dsh' }),
    Object.freeze({ id: 'official', label: '官方发布页', kind: 'official-page', url: 'https://github.com/deepseek-ai/deepseek-harness' }),
  ]),
});
