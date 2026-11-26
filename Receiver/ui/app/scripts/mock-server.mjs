#!/usr/bin/env node
// Development only: serves the built page (ui/dist) through the real createServer, with a FAKE
// state and fake actions, so the page can be designed and screenshotted without systemd or a Hub.
// Nothing here touches service.sh, real configuration or secrets.
//
//   npm --prefix ui/app run build && node ui/app/scripts/mock-server.mjs [--empty] [--port 5629]
import { createServer } from '../../server.mjs';

const argv = process.argv.slice(2);
const port = Number(argv[argv.indexOf('--port') + 1]) || 5629;
const empty = argv.includes('--empty');
const ago = minutes => new Date(Date.now() - minutes * 60000).toISOString();
const V = c => c.repeat(64);

const settings = (section, extra = {}) => ({
  section, model: null, reasoning_effort: null, version: V('a'),
  models: [
    { model_id: 'gpt-6-astra', reasoning_efforts: ['high', 'low', 'medium', 'xhigh'] },
    { model_id: 'gpt-6.1-sol', reasoning_efforts: ['low', 'medium'] },
    { model_id: 'gpt-6-mini', reasoning_efforts: [] },
  ],
  prices: [
    { model_id: 'gpt-6-astra', currency: 'USD', input_per_million: '1.25', output_per_million: '10', cache_read_per_million: '0.125', cache_write_per_million: null },
    { model_id: 'gpt-6.1-sol', currency: 'USD', input_per_million: '0.5', output_per_million: '4', cache_read_per_million: '0.05', cache_write_per_million: null },
  ],
  ...extra,
});

const target = (over) => ({
  instance: null, active: 'active', mode: 'discovery', secrets: {}, extensionSecrets: [], needsMigration: false, login: null,
  proxy: null, proxyReady: true, experimental: null, executable: null, workspace: null, hubUrl: 'http://127.0.0.1:5617',
  settings: null, extensions: null, sharedMcp: { entries: [], bindings: {}, version: V('0') },
  status: { tone: 'ok', text: '工作中' }, lastEventAt: ago(3), ...over,
});

const state = {
  hub: { url: 'http://127.0.0.1:5617', reachable: true, discovery: true, version: '2026-11-05' },
  credentialSaved: !empty, systemd: true,
  terminalProxy: { url: 'http://127.0.0.1:7890', fill: 'http://127.0.0.1:7890' },
  integrations: [
    {
      name: 'codex-app-server', description: 'Codex（app-server 原生接入）', secrets: [], login: ['device', 'browser', 'api_key'],
      binVar: 'CODEX_BIN', experimental: 'Codex app-server 是实验性接口', native: ['models'], targets: empty ? [] : [
        target({
          target: 'codex-app-server', service: 'harnesshub-codex-connector', experimental: 'Codex app-server 是实验性接口',
          login: { state: 'signed_in', summary: 'ChatGPT 账号' }, proxy: { url: 'http://127.0.0.1:7890', noProxy: '127.0.0.1,localhost,::1' },
          executable: '/mnt/c/Users/demo/AppData/Local/Programs/Codex/codex.exe', workspace: '/home/demo/projects/code-party',
          settings: settings('codex'), extensionSecrets: ['DOCS_MCP_TOKEN'], secrets: { DOCS_MCP_TOKEN: true },
          extensions: { version: V('b'), exclusive: true, definitions: [
            { extension_id: 'docs', display_name: '项目文档', kind: 'mcp', description: '团队文档检索', mcp: { transport: 'http', url: 'https://docs.example.invalid/mcp', bearer_token_env: 'DOCS_MCP_TOKEN', headers_env: {} } },
            { extension_id: 'release-notes', display_name: '写发布说明', kind: 'skill', skill: { path: '/home/demo/skills/release-notes/SKILL.md' } },
            { extension_id: 'sqlite', display_name: '本地 SQLite', kind: 'mcp', mcp: { transport: 'stdio', command: '/usr/local/bin/sqlite-mcp', args: ['--db', '/home/demo/data/app.db', '--read-only'], env: { SQLITE_KEY: 'LOCAL_SQLITE_KEY' } } },
          ] },
          sharedMcp: { version: V('c'), bindings: {}, entries: [
            { mcp_id: '00000000-0000-4000-8000-000000000001', display_name: '团队 Issue 跟踪', description: 'Hub 共享', mcp: { transport: 'http', url: 'https://issues.example.invalid/mcp' } },
            { mcp_id: '00000000-0000-4000-8000-000000000002', display_name: '浏览器自动化', description: '需要本机程序', mcp: { transport: 'stdio', command: 'browser-mcp' } },
          ] },
          lastEventAt: ago(2),
        }),
        target({
          target: 'codex-app-server@review', service: 'harnesshub-codex-connector-review', instance: 'review', experimental: 'Codex app-server 是实验性接口',
          login: { state: 'signed_out', summary: '' }, active: 'failed', settings: settings('codex', { models: [], prices: [] }),
          extensions: { version: V('d'), exclusive: true, definitions: [] },
          status: { tone: 'error', text: '还没有登录 Harness 自己的账号：点“登录”。', detail: 'codex login required' }, lastEventAt: ago(95),
        }),
      ],
    },
    {
      name: 'dsh-acp', description: 'DSH（ACP 接入，DeepSeek）', secrets: ['DEEPSEEK_API_KEY'], login: [], binVar: null, experimental: null, native: ['follow', 'models'],
      targets: empty ? [] : [
        target({
          target: 'dsh-acp', service: 'harnesshub-dsh-connector', secrets: { DEEPSEEK_API_KEY: true }, mode: 'token',
          nativeFollow: { follow: null, invalid: false, version: V('f') },
          workspace: '/home/demo/.local/share/harnesshub-dsh/workspace',
          settings: settings('dsh', { models: [{ model_id: '["deepseek","deepseek-v4"]', reasoning_efforts: ['', 'high'] }], prices: [] }),
          extensions: { version: V('e'), exclusive: false, definitions: [] },
          status: { tone: 'warn', text: 'Harness 连不上自己的服务（模型接口），正在重试：检查“凭据与代理”里的代理端口是否正确' }, lastEventAt: ago(1),
        }),
        target({
          target: 'dsh-acp@work', service: 'harnesshub-dsh-connector-work', instance: 'work', secrets: { DEEPSEEK_API_KEY: false },
          nativeFollow: { follow: { home: '/home/demo/.dsh', profile: 'web' }, invalid: false, version: V('e') },
          active: 'inactive', proxyReady: false, needsMigration: true, settings: settings('dsh', { models: [], prices: [] }),
          status: { tone: 'off', text: '已停止' }, lastEventAt: ago(60 * 26),
        }),
      ],
    },
  ],
};

const LOG = [
  ['connector-started', 'info', { hub: 'http://127.0.0.1:5617', mode: 'discovery' }],
  ['experimental-integration', 'warn', { note: 'Codex app-server 是实验性接口' }],
  ['discovery-accepted', 'info', { friend: 'Codex' }],
  ['turn-started', 'info', { route: 'group:7f3a', branch: 'main' }],
  ['native-retrying', 'warn', { kind: 'network', attempt: 2 }],
  ['turn-done', 'info', { outcome: 'replied', tokens_in: 18233, tokens_out: 912 }],
  ['session-settings-failed', 'error', { code: 'RUNTIME_SETTINGS_INVALID' }],
  ['turn-done', 'info', { outcome: 'no_public_reply' }],
];
function logs() {
  const lines = [];
  for (let i = 0; i < 60; i++) {
    const [event, level, fields] = LOG[i % LOG.length];
    const ts = new Date(Date.now() - (60 - i) * 47000);
    const iso = ts.toISOString().replace(/\.\d+Z$/, '+0000');
    lines.push(`${iso} demo node[4242]: ${JSON.stringify({ ts: ts.toISOString(), level, event, ...fields })}`);
  }
  lines.push(`${new Date().toISOString().replace(/\.\d+Z$/, '+0000')} demo systemd[1]: Started harnesshub-codex-connector.service.`);
  return lines.join('\n');
}

let loginPolls = 0;
const ok = output => async () => ({ ok: true, output: `（演示）${output}` });
const actions = {
  credential: ok('已保存接收端凭证。'), install: ok('已安装并启动。'), migrate: ok('已迁移。'), secret: ok('已保存并重启。'),
  token: ok('已保存接入 Token 并重启。'), proxy: ok('已保存代理并重启。'), settings: ok('已保存模型设置；空闲时重启后生效。'),
  extensions: ok('已保存扩展目录。'), sharedBindings: ok('已保存本机绑定。'),
  action: async body => ({ ok: body.action !== 'restart' || body.target !== 'dsh-acp@work', output: `（演示）${body.action} ${body.target}` }),
  candidates: async () => [{ path: '/home/demo/.local/bin/codex', label: 'WSL：/home/demo/.local/bin/codex' }, { path: '/mnt/c/Users/demo/codex.exe', label: 'Windows 桌面版：codex.exe' }],
  login: async body => body.method === 'api_key' ? { ok: true, output: '（演示）已登录。' } : (loginPolls = 0, { ok: true, job: 'demo-job', output: '' }),
  loginProgress: () => ({ done: ++loginPolls > 400, ok: true, output: '使用代理 http://127.0.0.1:7890\n请在浏览器打开 https://auth.example.invalid/device 并输入验证码：\n\n    WXYZ-7K4Q\n\n验证码 15 分钟内有效。' }),
  loginCancel: () => ({ ok: true, output: '已取消登录。' }),
  logs: async () => logs(),
  nativeModels: async target => {
    await new Promise(resolve => setTimeout(resolve, 600));
    if (target.startsWith('codex')) return { ok: true, models: [
      { model_id: 'gpt-6.1-sol', display_name: 'GPT-6.1 Sol', provider: null, reasoning_efforts: ['low', 'medium', 'high', 'xhigh', 'max', 'ultra'], current: true },
      { model_id: 'gpt-6-astra', display_name: 'GPT-6 Astra', provider: null, reasoning_efforts: ['low', 'medium', 'high', 'xhigh'] },
      { model_id: 'gpt-6-luna', display_name: 'GPT-6 Luna', provider: null, reasoning_efforts: ['low', 'medium', 'high'] },
    ] };
    return { ok: true, models: [
      { model_id: '["deepseek-official","deepseek-v4-flash"]', display_name: 'DeepSeek V4 Flash', provider: 'deepseek-official', reasoning_efforts: ['', 'low', 'high', 'max'], current: true },
      { model_id: '["deepseek-official","deepseek-v4-pro"]', display_name: 'DeepSeek V4 Pro', provider: 'deepseek-official', reasoning_efforts: ['', 'low', 'high', 'max'] },
      { model_id: '["deepseek","deepseek-v4"]', display_name: 'DeepSeek V4', provider: 'deepseek', reasoning_efforts: ['', 'high'] },
      { model_id: '["opencode-go","deepseek-v4-pro"]', display_name: 'DeepSeek V4 Pro (New)', provider: 'opencode-go', reasoning_efforts: ['', 'low', 'high', 'max'] },
      { model_id: '["opencode-go","deepseek-v4.1-flash"]', display_name: 'DeepSeek V4.1 Flash', provider: 'opencode-go', reasoning_efforts: ['', 'low', 'high', 'max'] },
    ] };
  },
  nativeFollowInfo: async target => ({ ok: true, saved: target === 'dsh-acp@work'
      ? { follow: { home: '/home/demo/.dsh', profile: 'web' }, invalid: false, version: V('e') }
      : { follow: null, invalid: false, version: V('f') },
    detected: { sources: [
      { home: '/home/demo/.dsh', profile: 'web', label: '~/.dsh / web', providers: ['opencode-go', 'openrouter'], credentials: 'ok' },
      { home: '/home/demo/.dsh', profile: 'tui', label: '~/.dsh / tui', providers: [], credentials: 'ok', note: '这个 profile 没有自定义 provider，只共享已保存的 Key' },
    ] } }),
  nativeFollow: ok('已设为跟随本机配置。重启接收端后生效。'),
  stopLogins: () => {},
};

const { server } = createServer({ port, token: 'mock-token', actions, state: async () => state });
server.listen(port, '127.0.0.1', () => process.stdout.write(`演示数据管理页：http://127.0.0.1:${port}/\n`));
