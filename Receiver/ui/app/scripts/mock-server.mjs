#!/usr/bin/env node
// Development only: serves the built page (ui/dist) through the real createServer, with a FAKE
// state and fake actions, so the page can be designed and screenshotted without systemd or a Hub.
// Nothing here touches service.sh, real configuration or secrets.
//
//   npm --prefix ui/app run build && node ui/app/scripts/mock-server.mjs [--empty] [--port 5629] [--lang auto|zh-CN|en]
import { currentLang, msg, parseCliLangArgs, runWithLang } from '../../../common/locale.mjs';
import { createServer } from '../../server.mjs';

const parsedLang = parseCliLangArgs(process.argv.slice(2), process.env);
if (parsedLang.invalid !== null) {
  process.stderr.write(msg(
    `--lang 参数无效（${parsedLang.invalid}），请使用 auto、zh-CN 或 en。\n`,
    `Invalid --lang value (${parsedLang.invalid}); use auto, zh-CN, or en.\n`,
  ));
  process.exit(2);
}
const args = parsedLang.args;
const portIndex = args.indexOf('--port');
const port = (portIndex >= 0 ? Number(args[portIndex + 1]) : 0) || 5629;
const empty = args.includes('--empty');
const ready = args.includes('--ready');
const downloadPhase = args.includes('--download-retrying') ? 'retrying' : args.includes('--download-recovered') ? 'recovered' : 'failed';
const ago = minutes => new Date(Date.now() - minutes * 60000).toISOString();
const V = c => c.repeat(64);
const pick = (lang, zh, en) => (lang === 'zh-CN' ? zh : en);
const manualNativeSources = new Map();
const mockFollowChoices = new Map();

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

const target = (lang, over) => ({
  instance: null, active: 'active', mode: 'discovery', secrets: {}, extensionSecrets: [], needsMigration: false, login: null,
  proxy: null, proxyReady: true, customEnv: { entries: [], version: V('1'), invalid: false }, experimental: null, executable: null, workspace: null, hubUrl: 'http://127.0.0.1:5617',
  settings: null, extensions: null, sharedMcp: { entries: [], bindings: {}, version: V('0') },
  status: { tone: 'ok', text: pick(lang, '工作中', 'Working') }, lastEventAt: ago(3), ...over,
});

function buildState(lang) {
  const codexExperimental = pick(lang, 'Codex app-server 是实验性接口', 'Codex app-server is an experimental integration');
  return {
    hub: { url: 'http://127.0.0.1:5617', reachable: true, discovery: true, version: '2026-11-05' },
    credentialSaved: !empty, systemd: true,
    updates: {
      allow_execute: true, state_dir: '/home/demo/.local/state/harnesshub/updates',
      programs: [
        { integration: 'codex-app-server', harness: 'codex', display_name: 'Codex',
          downloads: [{ id: 'program', label: pick(lang, 'npm 官方包', 'Official npm package'), kind: 'npm-package' }],
          managed_installs: [
            { path: '/mnt/c/Users/demo/AppData/Local/Programs/Codex/1.0.0/codex.exe', version: '1.0.0', candidate_version: null },
            { path: '/mnt/c/Users/demo/AppData/Local/Programs/Codex/1.0.1/codex.exe', version: '1.0.1', candidate_version: null },
          ] },
        { integration: 'dsh-acp', harness: 'dsh', display_name: 'DSH',
          downloads: [{ id: 'program', label: pick(lang, 'npm 官方包', 'Official npm package'), kind: 'npm-package' }] },
      ],
      jobs: { active: [], recent: [] },
    },
    program_downloads: [
      { request_id: '11111111-1111-4111-8111-111111111111', integration: 'codex-app-server', source_id: 'program',
        state: 'failed', updated_at: ago(12), version: '0.9.0',
        error: { code: 'CHECKSUM_MISMATCH', message: pick(lang, '下载包校验失败，请重试。', 'Downloaded archive checksum does not match; download again.') } },
      { request_id: '22222222-2222-4222-8222-222222222222', integration: 'dsh-acp', source_id: 'program',
        state: 'downloading', kind: 'npm-package', updated_at: ago(1), version: '1.4.0',
        progress: { phase: 'download', bytes_received: 7340032, bytes_per_second: 1048576, total_bytes: 20971520,
          metric: 'bytes', observed_at: ago(0) } },
      ...(downloadPhase === 'retrying' ? [{
        request_id: '33333333-3333-4333-8333-333333333333', integration: 'codex-app-server', source_id: 'program',
        state: 'downloading', kind: 'npm-package', updated_at: ago(0), version: '1.0.2',
        progress: { phase: 'download', bytes_received: 3145728, bytes_per_second: 1048576, total_bytes: 20971520,
          metric: 'bytes', observed_at: ago(0) },
      }] : []),
      ...(downloadPhase === 'recovered' ? [{
        request_id: '44444444-4444-4444-8444-444444444444', integration: 'codex-app-server', source_id: 'program',
        state: 'succeeded', kind: 'installed', updated_at: ago(0), version: '1.0.2',
        file_path: '/home/demo/.local/share/harnesshub/programs/codex-1.0.2.tgz',
      }] : []),
    ],
    terminalProxy: { url: 'http://127.0.0.1:7890', fill: 'http://127.0.0.1:7890' },
    integrations: [
      {
        name: 'codex-app-server', description: pick(lang, 'Codex（app-server 原生接入）', 'Codex (app-server integration)'), secrets: [], login: ['device', 'browser', 'api_key'],
        binVar: 'CODEX_BIN', experimental: codexExperimental, native: ['follow', 'models'], targets: empty ? [] : [
          target(lang, {
            target: 'codex-app-server', service: 'harnesshub-codex-connector', experimental: codexExperimental,
            nativeFollow: { follow: mockFollowChoices.get('codex-app-server') ?? null, invalid: false, version: V('f') },
            login: { state: 'signed_in', summary: pick(lang, 'ChatGPT 账号', 'ChatGPT account') }, proxy: { url: 'http://127.0.0.1:7890', noProxy: '127.0.0.1,localhost,::1' },
            customEnv: {
              version: V('2'),
              invalid: false,
              entries: [
                { name: 'DO_NOT_TRACK', secret: false, value: '1', hasValue: true },
                { name: 'CUSTOM_TELEMETRY_TOKEN', secret: true, value: null, hasValue: true },
              ],
            },
            executable: '/mnt/c/Users/demo/AppData/Local/Programs/Codex/codex.exe', workspace: '/home/demo/projects/code-party',
            settings: settings('codex'), extensionSecrets: ['DOCS_MCP_TOKEN'], secrets: { DOCS_MCP_TOKEN: true },
            extensions: { version: V('b'), exclusive: true, definitions: [
              { extension_id: 'docs', display_name: pick(lang, '项目文档', 'Project Docs'), kind: 'mcp', description: pick(lang, '团队文档检索', 'Team docs search'), mcp: { transport: 'http', url: 'https://docs.example.invalid/mcp', bearer_token_env: 'DOCS_MCP_TOKEN', headers_env: {} } },
              { extension_id: 'release-notes', display_name: pick(lang, '写发布说明', 'Release Notes'), kind: 'skill', skill: { path: '/home/demo/skills/release-notes/SKILL.md' } },
              { extension_id: 'sqlite', display_name: pick(lang, '本地 SQLite', 'Local SQLite'), kind: 'mcp', mcp: { transport: 'stdio', command: '/usr/local/bin/sqlite-mcp', args: ['--db', '/home/demo/data/app.db', '--read-only'], env: { SQLITE_KEY: 'LOCAL_SQLITE_KEY' } } },
            ] },
            sharedMcp: { version: V('c'), bindings: {}, entries: [
              { mcp_id: '00000000-0000-4000-8000-000000000001', display_name: pick(lang, '团队 Issue 跟踪', 'Team Issue Tracker'), description: pick(lang, 'Hub 共享', 'Shared from Hub'), mcp: { transport: 'http', url: 'https://issues.example.invalid/mcp' } },
              { mcp_id: '00000000-0000-4000-8000-000000000002', display_name: pick(lang, '浏览器自动化', 'Browser Automation'), description: pick(lang, '需要本机程序', 'Requires local executable'), mcp: { transport: 'stdio', command: 'browser-mcp' } },
            ] },
            lastEventAt: ago(2),
          }),
          target(lang, {
            target: 'codex-app-server@review', service: 'harnesshub-codex-connector-review', instance: 'review', experimental: codexExperimental,
            nativeFollow: { follow: mockFollowChoices.get('codex-app-server@review') ?? null, invalid: false, version: V('f') },
            login: { state: 'signed_out', summary: '' }, active: 'failed', settings: settings('codex', { models: [], prices: [] }),
            extensions: { version: V('d'), exclusive: true, definitions: [] },
            status: { tone: 'error', text: pick(lang, '还没有登录 Harness 自己的账号：点“登录”。', 'Not signed in to the Harness account yet: open Credentials & Proxy to sign in.'), detail: 'codex login required' }, lastEventAt: ago(95),
          }),
        ],
      },
      {
        name: 'dsh-acp', description: pick(lang, 'DSH（ACP 接入，DeepSeek）', 'DSH (ACP integration, DeepSeek)'), secrets: ['DEEPSEEK_API_KEY'], login: [], binVar: null, experimental: null, native: ['follow', 'models'],
        targets: empty ? [] : [
          target(lang, {
            target: 'dsh-acp', service: 'harnesshub-dsh-connector', secrets: { DEEPSEEK_API_KEY: true }, mode: 'token',
            nativeFollow: { follow: null, invalid: false, version: V('f') },
            workspace: '/home/demo/.local/share/harnesshub-dsh/workspace',
            settings: settings('dsh', { models: [{ model_id: '["deepseek","deepseek-v4"]', reasoning_efforts: ['', 'high'] }], prices: [] }),
            extensions: { version: V('e'), exclusive: false, definitions: [] },
            status: { tone: 'warn', text: pick(lang, 'Harness 连不上自己的服务（模型接口），正在重试：检查“凭据与代理”里的代理端口是否正确', 'Harness cannot reach its model service, retrying: check the proxy port in Credentials & Proxy') }, lastEventAt: ago(1),
            restartRequired: true, restartReason: 'proxy',
          }),
          target(lang, {
            target: 'dsh-acp@work', service: 'harnesshub-dsh-connector-work', instance: 'work', secrets: { DEEPSEEK_API_KEY: false },
            nativeFollow: { follow: { home: '/home/demo/.dsh', profile: 'web' }, invalid: false, version: V('e') },
            active: 'inactive', proxyReady: false, needsMigration: true, settings: settings('dsh', { models: [], prices: [] }),
            status: { tone: 'off', text: pick(lang, '已停止', 'Stopped') }, lastEventAt: ago(60 * 26),
          }),
        ],
      },
      {
        name: 'minimax-code', description: pick(lang, 'MiniMax Code（ACP 接入）', 'MiniMax Code (ACP integration)'), secrets: ['MINIMAX_API_KEY'], login: ['cn', 'global', 'api_key'], binVar: 'MCODE_BIN',
        experimental: pick(lang, 'MiniMax Code ACP 是实验性接口', 'MiniMax Code ACP is an experimental integration'), native: ['models'],
        targets: empty ? [] : [
          target(lang, {
            target: 'minimax-code', service: 'harnesshub-minimax-code',
            login: { state: 'signed_in', summary: pick(lang, 'MiniMax 中国区账号', 'MiniMax CN account') },
            workspace: '/home/demo/.local/share/harnesshub-minimax-code/workspace',
            settings: settings('minimax', { models: [{ model_id: 'minimax/MiniMax-M2.7', reasoning_efforts: ['low', 'medium', 'high'] }], prices: [] }),
            // Native per-session extension isolation is unverified; the catalog stays editable
            // and the page explains that Hub import is disabled.
            extensions: { version: V('9'), exclusive: false, definitions: [
              { extension_id: 'team-docs', display_name: pick(lang, '团队文档', 'Team Docs'), kind: 'mcp', description: pick(lang, '团队文档检索', 'Team docs search'), mcp: { transport: 'http', url: 'https://docs.example.invalid/mcp', headers_env: {} } },
            ] },
            lastEventAt: ago(4),
          }),
        ],
      },
    ],
  };
}

function logs() {
  const lang = currentLang();
  const entries = [
    ['connector-started', 'info', { hub: 'http://127.0.0.1:5617', mode: 'discovery' }],
    ['experimental-integration', 'warn', { note: msg('Codex app-server 是实验性接口', 'Codex app-server is an experimental integration', lang) }],
    ['discovery-accepted', 'info', { friend: 'Codex' }],
    ['turn-started', 'info', { route: 'group:7f3a', branch: 'main' }],
    ['native-retrying', 'warn', { kind: 'network', attempt: 2 }],
    ['turn-done', 'info', { outcome: 'replied', tokens_in: 18233, tokens_out: 912 }],
    ['session-settings-failed', 'error', { code: 'RUNTIME_SETTINGS_INVALID' }],
    ['turn-done', 'info', { outcome: 'no_public_reply' }],
  ];
  const lines = [];
  for (let i = 0; i < 60; i++) {
    const [event, level, fields] = entries[i % entries.length];
    const ts = new Date(Date.now() - (60 - i) * 47000);
    const iso = ts.toISOString().replace(/\.\d+Z$/, '+0000');
    lines.push(`${iso} demo node[4242]: ${JSON.stringify({ ts: ts.toISOString(), level, event, ...fields })}`);
  }
  lines.push(`${new Date().toISOString().replace(/\.\d+Z$/, '+0000')} demo systemd[1]: Started harnesshub-codex-connector.service.`);
  return lines.join('\n');
}

let loginPolls = 0;
const ok = (zh, en) => async () => ({ ok: true, output: msg(`（演示）${zh}`, `(Demo) ${en}`) });
const actions = {
  credential: ok('已保存接收端凭证。', 'Receiver credential saved.'),
  install: ok('已安装并启动。', 'Installed and started.'),
  migrate: ok('已迁移。', 'Migrated.'),
  secret: ok('已保存并重启。', 'Saved and restarted.'),
  token: ok('已保存接入 Token 并重启。', 'Saved access token and restarted.'),
  proxy: ok('已保存代理并重启。', 'Saved proxy and restarted.'),
  customEnv: ok('已保存环境变量并重启。', 'Saved environment variables and restarted.'),
  settings: ok('已保存模型设置；空闲时重启后生效。', 'Saved model settings; applied after an idle restart.'),
  extensions: ok('已保存扩展目录。', 'Saved extensions catalog.'),
  sharedBindings: ok('已保存本机绑定。', 'Saved local bindings.'),
  action: async body => ({ ok: body.action !== 'restart' || body.target !== 'dsh-acp@work', output: msg(`（演示）${body.action} ${body.target}`, `(Demo) ${body.action} ${body.target}`) }),
  candidates: async () => [
    { path: '/home/demo/.local/bin/codex', label: msg('WSL：/home/demo/.local/bin/codex', 'WSL: /home/demo/.local/bin/codex') },
    { path: '/mnt/c/Users/demo/codex.exe', label: msg('Windows 桌面版：codex.exe', 'Windows Desktop: codex.exe') },
  ],
  login: async body => body.method === 'api_key' ? { ok: true, output: msg('（演示）已登录。', '(Demo) Signed in.') } : (loginPolls = 0, { ok: true, job: 'demo-job', output: '' }),
  loginProgress: () => ({
    done: ++loginPolls > 400,
    ok: true,
    output: msg(
      '使用代理 http://127.0.0.1:7890\n请在浏览器打开 https://auth.example.invalid/device 并输入验证码：\n\n    WXYZ-7K4Q\n\n验证码 15 分钟内有效。',
      'Using proxy http://127.0.0.1:7890\nOpen https://auth.example.invalid/device in your browser and enter code:\n\n    WXYZ-7K4Q\n\nCode expires in 15 minutes.',
    ),
  }),
  loginCancel: () => ({ ok: true, output: msg('已取消登录。', 'Sign-in cancelled.') }),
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
      : { follow: mockFollowChoices.get(target) ?? null, invalid: false, version: V('f') },
    detected: { sources: target.startsWith('codex') ? (manualNativeSources.get(target) ?? []) : [
      { home: '/home/demo/.dsh', profile: 'web', label: '~/.dsh / web', providers: ['opencode-go', 'openrouter'], credentials: 'ok' },
      { home: '/home/demo/.dsh', profile: 'tui', label: '~/.dsh / tui', providers: [], credentials: 'ok', note: msg('这个 profile 没有自定义 provider，只共享已保存的 Key', 'This profile has no custom providers and only shares saved keys') },
    ] } }),
  nativeFollowAddSource: async ({ target, path }) => {
    // Synthetic paths only; the actual host filesystem is never read by the demo.
    if (!/^\/(?:[^/]+\/)*[^/]+\/config\.toml$/.test(path)) return { ok: false, output: msg('演示：请输入绝对配置文件路径。', 'Demo: enter an absolute config.toml path.') };
    const home = path.slice(0, -'/config.toml'.length);
    const source = { home, profile: null, label: home, providers: [], credentials: 'unknown' };
    const previous = manualNativeSources.get(target) ?? [];
    if (!previous.some(item => item.home === home)) manualNativeSources.set(target, [...previous, source]);
    return { ok: true, source };
  },
  nativeFollow: async ({ target, follow }) => {
    mockFollowChoices.set(target, follow);
    return { ok: true, output: msg('已保存跟随设置。重启接收端后生效。', 'Follow setting saved. Restart the receiver to apply.') };
  },
  stopLogins: () => {},
};

function allReady() {
  const lang = currentLang();
  const state = buildState(lang);
  for (const integration of state.integrations) for (const target of integration.targets) {
    target.active = 'active';
    target.status = { tone: 'ok', text: pick(lang, '工作中', 'Working') };
    if (target.login) target.login = { ...target.login, state: 'signed_in', summary: target.login.summary || pick(lang, '官方账号', 'Official account') };
    target.secrets = Object.fromEntries(Object.keys(target.secrets).map(name => [name, true]));
    target.needsMigration = false;
    target.proxyReady = true;
    target.externalManaged = false;
    target.legacyService = null;
  }
  return state;
}

const { server } = createServer({ port, token: 'mock-token', lang: parsedLang.lang, actions, state: async () => ready ? allReady() : buildState(currentLang()) });
server.listen(port, '127.0.0.1', () => runWithLang(parsedLang.lang, () => process.stdout.write(msg(`演示数据管理页：http://127.0.0.1:${port}/\n`, `Mock Receiver console: http://127.0.0.1:${port}/\n`))));
