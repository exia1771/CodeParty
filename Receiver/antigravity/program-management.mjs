// Antigravity has an official CLI installer, not a verified npm CLI package.
// Keep vendor-managed updates read-only until an adapter is implemented and verified.
export default Object.freeze({
  version: 1,
  integration: 'antigravity',
  harness: 'antigravity',
  display_name: 'Antigravity',
  platforms: Object.freeze(['win32', 'linux']),
  update_sources: Object.freeze([]),
  downloads: Object.freeze([
    Object.freeze({ id: 'official', label: '官方程序下载', kind: 'official-page', url: 'https://antigravity.google/download' }),
    Object.freeze({ id: 'cli', label: 'CLI 官方安装说明', kind: 'official-page', url: 'https://antigravity.google/docs/getting-started?tab=cli' }),
  ]),
});
