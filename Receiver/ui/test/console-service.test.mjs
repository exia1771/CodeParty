// The real service.sh console helpers against a temporary unit directory and a stand-in systemctl.
// Nothing here installs a system unit, starts the page or touches the user's own configuration.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { copyFile, mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { existsSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { tmpdir } from 'node:os';
import net from 'node:net';
import http from 'node:http';
import path from 'node:path';
import { execFile } from 'node:child_process';
import { promisify } from 'node:util';

const run = promisify(execFile);
const manager = fileURLToPath(new URL('../../scripts/service.sh', import.meta.url));
const wrapperSource = `#!/usr/bin/env bash
source "$TEST_MANAGER" help >/dev/null
UNIT_DIR="$TEST_UNITS"
admin() { "$@"; }
systemctl() {
  printf '%s\\n' "$*" >> "$TEST_SYSTEMCTL_LOG"
  case "$1" in
    is-active) [ -f "$TEST_SYSTEMCTL_STATE" ] && printf 'active\\n' || printf 'inactive\\n' ;;
    enable) touch "$TEST_SYSTEMCTL_STATE" ;;
    disable) rm -f "$TEST_SYSTEMCTL_STATE" ;;
    restart) touch "$TEST_SYSTEMCTL_STATE" ;;
  esac
}
if [ "\${1:-}" = run_target ]; then
  ensure_console() { printf 'ENSURE_CONSOLE '; }
  retire_console_if_unused() { printf 'RETIRE_CONSOLE '; }
fi
"$@"
`;

async function freePort() {
  const server = net.createServer();
  await new Promise((resolve, reject) => server.once('error', reject).listen(0, '127.0.0.1', resolve));
  const { port } = server.address();
  await new Promise(resolve => server.close(resolve));
  return port;
}

async function setup(t) {
  const dir = await mkdtemp(path.join(tmpdir(), 'receiver-console-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const home = path.join(dir, 'home');
  const units = path.join(dir, 'units');
  await Promise.all([mkdir(home), mkdir(units)]);
  const wrapper = path.join(dir, 'wrapper.sh');
  await writeFile(wrapper, wrapperSource, { mode: 0o755 });
  const log = path.join(dir, 'systemctl.log');
  const state = path.join(dir, 'systemctl.state');
  const env = {
    PATH: `${path.dirname(process.execPath)}:/usr/bin:/bin`,
    HOME: home,
    TEST_MANAGER: manager,
    TEST_UNITS: units,
    TEST_SYSTEMCTL_LOG: log,
    TEST_SYSTEMCTL_STATE: state,
    HARNESSHUB_RECEIVER_CONSOLE: '1',
    HARNESSHUB_RECEIVER_CONSOLE_ALLOW_WORKTREE: '1',
  };
  const call = async (command, extra = {}) => {
    try {
      const result = await run('bash', [wrapper, ...(Array.isArray(command) ? command : [command])], { env: { ...env, ...extra } });
      return { ok: true, output: result.stdout, error: result.stderr };
    } catch (error) {
      return { ok: false, output: error.stdout ?? '', error: error.stderr ?? '' };
    }
  };
  const unit = () => path.join(units, 'harnesshub-receiver-console.service');
  const systemctl = async () => (existsSync(log) ? readFile(log, 'utf8') : '');
  return { dir, home, units, wrapper, env, call, unit, systemctl, state };
}

test('console unit is a user-identity system unit and keeps HUB_URL, port and language', { skip: process.platform === 'win32' }, async t => {
  const { call, unit, systemctl } = await setup(t);
  const result = await call('ensure_console', {
    UI_PORT: '5621', HUB_URL: 'https://hub.example.com', HARNESSHUB_LANG: 'zh-CN',
  });
  assert.equal(result.ok, true, result.error);
  assert.equal(existsSync(unit()), true);
  const text = await readFile(unit(), 'utf8');
  const uid = (await run('id', ['-u'])).stdout.trim();
  assert.match(text, new RegExp(`^# Code Party Receiver console uid=${uid}$`, 'm'));
  assert.match(text, new RegExp(`^User=${uid}$`, 'm'));
  assert.match(text, /^Environment="UI_PORT=5621"$/m);
  assert.match(text, /^Environment="HUB_URL=https:\/\/hub\.example\.com"$/m);
  assert.match(text, /^Environment="HARNESSHUB_LANG=zh-CN"$/m);
  assert.match(text, /^ExecStart=:"[^"]*node" "[^"]*ui\/server\.mjs" --no-open$/m);
  assert.match(text, /^WantedBy=multi-user\.target$/m);
  assert.match(await systemctl(), /daemon-reload/);
  assert.match(await systemctl(), /enable harnesshub-receiver-console\.service/);
  if (uid !== '0') assert.ok(!/^User=0$/m.test(text), 'the console never runs as root');
});

test('re-running keeps the saved Hub URL and port when the environment is bare, and does not restart', { skip: process.platform === 'win32' }, async t => {
  const { call, unit, systemctl, state } = await setup(t);
  await call('ensure_console', { UI_PORT: String(await freePort()), HUB_URL: 'https://remote.example.com' });
  await writeFile(state, 'active\n');
  const before = await readFile(unit(), 'utf8');
  const calls = async () => (await systemctl()).split('\n').filter(line => /^(enable|restart|daemon-reload|disable|start)/.test(line));
  const callsBefore = (await calls()).length;
  const again = await call('ensure_console');
  assert.equal(again.ok, true, again.error);
  assert.equal(await readFile(unit(), 'utf8'), before);
  assert.equal((await calls()).length, callsBefore, 'no start/enable/restart when the saved console is active');
});

test('a busy port is reported and left untouched, without creating a second console', { skip: process.platform === 'win32' }, async t => {
  const { call, unit } = await setup(t);
  const listener = net.createServer();
  const sockets = new Set();
  listener.on('connection', socket => {
    sockets.add(socket);
    socket.once('close', () => sockets.delete(socket));
  });
  await new Promise((resolve, reject) => listener.once('error', reject).listen(0, '127.0.0.1', resolve));
  t.after(() => {
    for (const socket of sockets) socket.destroy();
    return new Promise(resolve => listener.close(resolve));
  });
  const port = listener.address().port;
  const result = await call('ensure_console', { UI_PORT: String(port) });
  assert.equal(result.ok, true, result.error);
  assert.equal(existsSync(unit()), false);
  assert.match(result.output, new RegExp(`端口 ${port} 已被其他程序占用|Port ${port} is already used`));
  assert.equal(listener.listening, true, 'the existing listener is not stopped');
});

test('the console is retired only after every current and legacy receiver unit is gone', { skip: process.platform === 'win32' }, async t => {
  const { call, unit, units, home, systemctl, state } = await setup(t);
  await call('ensure_console', { UI_PORT: String(await freePort()) });
  assert.equal(existsSync(unit()), true, 'console unit exists before retirement checks');
  await writeFile(state, 'active\n');
  const target = path.join(units, 'harnesshub-dsh-connector.service');
  const uid = (await run('id', ['-u'])).stdout.trim();
  await writeFile(path.join(units, 'aaa-not-a-receiver.service'), '[Unit]\nDescription=unrelated\n');
  await writeFile(target, `# Code Party Receiver uid=${uid} target=dsh-acp\n[Unit]\nDescription=test\n`);
  await call('retire_console_if_unused');
  assert.doesNotMatch(await systemctl(), /disable --now harnesshub-receiver-console/);

  await rm(target);
  const legacyHome = path.join(home, '.config', 'systemd', 'user');
  await mkdir(legacyHome, { recursive: true });
  const legacy = path.join(legacyHome, 'harnesshub-dsh-connector.service');
  await writeFile(legacy, '# Written by HarnessHub-Receivers bin/service.sh for dsh-acp; reinstall instead of editing.\n[Unit]\n');
  await call('retire_console_if_unused');
  assert.doesNotMatch(await systemctl(), /disable --now harnesshub-receiver-console/, 'an unmigrated legacy service still counts');

  await rm(legacy);
  await call('retire_console_if_unused');
  assert.match(await systemctl(), /disable --now harnesshub-receiver-console\.service/);
  assert.equal(existsSync(unit()), true, 'the unit stays for a quick reinstall');
});

test('the old ui command reuses a running service console instead of binding the port twice', { skip: process.platform === 'win32' }, async t => {
  const { call, unit, state } = await setup(t);
  const port = await freePort();
  await call('ensure_console', { UI_PORT: String(port), HUB_URL: 'https://hub.example.com' });
  await writeFile(state, 'active\n');
  const result = await call(['cmd_ui', '--no-open']);
  assert.equal(result.ok, true, result.error);
  assert.match(result.output, new RegExp(`http://127\\.0\\.0\\.1:${port}/`));
  assert.equal(existsSync(unit()), true);
});

test('starting or uninstalling an instance goes through the shared console hooks', { skip: process.platform === 'win32' }, async t => {
  const { call, env, units } = await setup(t);
  const uid = (await run('id', ['-u'])).stdout.trim();
  const unit = path.join(units, 'harnesshub-codex-app-server.service');
  await writeFile(unit, `# Code Party Receiver uid=${uid} target=codex-app-server\n[Unit]\nDescription=test\n[Service]\nExecStart=/bin/true\n[Install]\nWantedBy=multi-user.target\n`);
  const started = await call(['run_target', 'codex-app-server', 'start'], { HARNESSHUB_LANG: 'en' });
  assert.equal(started.ok, true, started.error);
  assert.match(started.output, /ENSURE_CONSOLE/);
  const removed = await call(['run_target', 'codex-app-server', 'uninstall'], { HARNESSHUB_LANG: 'en' });
  assert.equal(removed.ok, true, removed.error);
  assert.match(removed.output, /RETIRE_CONSOLE/);
});

test('an upgrade refreshes the unit and restarts it; no installed instance still has a clear ui entry', { skip: process.platform === 'win32' }, async t => {
  const { call, unit, systemctl, state } = await setup(t);
  const first = await freePort();
  const second = await freePort();
  await call('ensure_console', { UI_PORT: String(first), HUB_URL: 'https://old.example.com' });
  const restarts = (await systemctl()).split('\n').filter(line => /^restart /.test(line)).length;
  const upgraded = await call('ensure_console', { UI_PORT: String(second), HUB_URL: 'https://new.example.com' });
  assert.equal(upgraded.ok, true, upgraded.error);
  const text = await readFile(unit(), 'utf8');
  assert.match(text, new RegExp(`Environment="UI_PORT=${second}"`));
  assert.match(text, new RegExp(`Environment="HUB_URL=https://new\\.example\\.com"`));
  assert.equal((await systemctl()).split('\n').filter(line => /^restart /.test(line)).length, restarts + 1);

  await rm(state, { force: true });
  const listing = await call('cmd_list', { HARNESSHUB_LANG: 'en' });
  assert.equal(listing.ok, true, listing.error);
  assert.match(listing.output, /not installed|未安装/);
  assert.match(listing.output, /\bui\b/);
});

test('an upgrade without HUB_URL falls back to the installed instance config', { skip: process.platform === 'win32' }, async t => {
  const { call, unit, dir } = await setup(t);
  const configFile = path.join(dir, 'config.json');
  await writeFile(configFile, JSON.stringify({ hub: { base_url: 'https://from-config.example.com' } }));
  const result = await call('ensure_console', { UI_PORT: String(await freePort()), CONFIG_FILE: configFile });
  assert.equal(result.ok, true, `${result.output}\n${result.error}`);
  assert.match(await readFile(unit(), 'utf8'), /^Environment="HUB_URL=https:\/\/from-config\.example\.com"$/m);
});

test('our own foreground page is handed over without stopping it', { skip: process.platform === 'win32' }, async t => {
  const { call, unit, systemctl } = await setup(t);
  const server = http.createServer((request, response) => {
    if (request.url === '/api/health') {
      response.writeHead(200, { 'Content-Type': 'application/json' });
      response.end(JSON.stringify({ app: 'code-party-receiver-console' }));
    } else {
      response.writeHead(404);
      response.end();
    }
  });
  await new Promise((resolve, reject) => server.once('error', reject).listen(0, '127.0.0.1', resolve));
  t.after(() => new Promise(resolve => server.close(resolve)));
  const port = server.address().port;
  const result = await call('ensure_console', { UI_PORT: String(port), HARNESSHUB_LANG: 'zh-CN' });
  assert.equal(result.ok, true, `${result.output}\n${result.error}`);
  assert.equal(existsSync(unit()), true);
  const log = await systemctl();
  assert.match(log, /enable harnesshub-receiver-console\.service/);
  assert.match(log, /start --no-block harnesshub-receiver-console\.service/);
  assert.doesNotMatch(log, /restart harnesshub-receiver-console\.service/);
  assert.match(result.output, /自动接管/);
  assert.equal(server.listening, true, 'the foreground page is not stopped');
});

test('a linked worktree is refused even though Receiver is one level below its .git file', { skip: process.platform === 'win32' }, async t => {
  const { dir, env, call, unit } = await setup(t);
  // The suite itself may run from a normal checkout (GitHub Actions), a linked worktree or a source archive.
  // Create a real disposable Git worktree containing the actual manager, rather than depending on the caller's checkout.
  const repo = path.join(dir, 'repository'), linked = path.join(dir, 'linked');
  const scripts = path.join(repo, 'Receiver', 'scripts');
  await mkdir(scripts, { recursive: true });
  await copyFile(manager, path.join(scripts, 'service.sh'));
  const git = args => run('git', args, { cwd: repo, env });
  await git(['init', '-q']);
  await git(['add', 'Receiver/scripts/service.sh']);
  await git(['-c', 'user.name=Receiver test', '-c', 'user.email=receiver-test@example.invalid',
    '-c', 'commit.gpgsign=false', 'commit', '-qm', 'synthetic manager fixture']);
  await git(['worktree', 'add', '--detach', '-q', linked, 'HEAD']);
  assert.match(await readFile(path.join(linked, '.git'), 'utf8'), /^gitdir:/);
  const result = await call('ensure_console', {
    TEST_MANAGER: path.join(linked, 'Receiver', 'scripts', 'service.sh'), HARNESSHUB_RECEIVER_CONSOLE_ALLOW_WORKTREE: '0',
  });
  assert.equal(result.ok, true, `${result.output}\n${result.error}`);
  assert.equal(existsSync(unit()), false);
  assert.match(result.output, /worktree|临时检出/);
});

test('an invalid HUB_URL is rejected instead of being persisted', { skip: process.platform === 'win32' }, async t => {
  const { call, unit } = await setup(t);
  const result = await call('ensure_console', {
    UI_PORT: String(await freePort()), HUB_URL: 'https://user:secret@hub.example.com/?token=1',
  });
  assert.equal(result.ok, true, `${result.output}\n${result.error}`);
  assert.equal(existsSync(unit()), false);
  assert.match(result.output, /HUB_URL 无效|Invalid HUB_URL/);
  assert.doesNotMatch(result.output, /secret/);
});

test('the unit stores the normalized language value', { skip: process.platform === 'win32' }, async t => {
  const { call, unit } = await setup(t);
  const result = await call('ensure_console', { UI_PORT: String(await freePort()), HARNESSHUB_LANG: 'zh' });
  assert.equal(result.ok, true, result.error);
  assert.match(await readFile(unit(), 'utf8'), /^Environment="HARNESSHUB_LANG=zh-CN"$/m);
});
