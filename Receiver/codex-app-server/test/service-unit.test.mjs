import { test } from 'node:test';
import assert from 'node:assert/strict';
import { execFile } from 'node:child_process';
import { promisify } from 'node:util';
import { mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const exec = promisify(execFile);
const script = fileURLToPath(new URL('../../scripts/service.sh', import.meta.url));
const repository = path.dirname(path.dirname(script));

test('piped manager commands use the foreground terminal for sudo and stay noninteractive when detached', {
  skip: process.platform !== 'linux' || process.getuid?.() === 0,
}, async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'receiver-sudo-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const env = { PATH: dir + ':/usr/bin:/bin', HOME: dir, SERVICE_SCRIPT: script,
    PROBE: path.join(dir, 'probe.sh'), RESULT: path.join(dir, 'result') };
  await writeFile(env.PROBE, 'source "$SERVICE_SCRIPT" help >/dev/null\nresult="$(admin fake-command)"\nprintf "%s" "$result"\n');
  await writeFile(path.join(dir, 'sudo'), [
    '#!/bin/sh', 'if [ "$1" = -n ]; then echo "authorization required" >&2; exit 1; fi',
    'test -t 0 && test "$1" = -- && test "$2" = fake-command || exit 2',
    'echo "terminal prompt" >/dev/tty', 'echo "command result"',
  ].join('\n'), { mode: 0o755 });
  const terminal = await exec('script', ['-qec', 'bash "$PROBE" </dev/null >"$RESULT"', '/dev/null'], { env, timeout: 5000 });
  assert.match(terminal.stdout, /terminal prompt/);
  assert.equal(await readFile(env.RESULT, 'utf8'), 'command result');
  await assert.rejects(exec('setsid', ['--wait', 'bash', env.PROBE], { env: { ...env, HARNESSHUB_LANG: 'zh-CN' }, timeout: 5000 }), error => {
    assert.match(error.stderr, /authorization required/);
    assert.match(error.stderr, /没有前台终端/);
    return error.code === 1;
  });
  await assert.rejects(exec('setsid', ['--wait', 'bash', env.PROBE], { env: { ...env, HARNESSHUB_LANG: 'en' }, timeout: 5000 }), error => {
    assert.match(error.stderr, /authorization required/);
    assert.match(error.stderr, /No interactive terminal/);
    return error.code === 1;
  });
});

for (const integration of ['codex-app-server', 'dsh-acp']) {
  test(`${integration} generated unit leaves SIGTERM ordering to the receiver`, {
    skip: process.platform === 'win32' ? 'Unit generation uses POSIX paths and bash; run this test in WSL.' : false,
  }, async t => {
    const home = await mkdtemp(path.join(tmpdir(), 'hh-receiver-unit-'));
    t.after(() => rm(home, { recursive: true, force: true }));
    const config = path.join(home, 'config with spaces');
    const service = `hh-unit-${integration}`;
    // Windows-created worktrees may check shell inputs out with CRLF. Copy only
    // the real script and descriptor into this scratch repository with LF; their
    // executable statements are unchanged and no real systemd directory is used.
    const scratchRepository = path.join(home, 'repository with spaces');
    const scratchScript = path.join(scratchRepository, 'scripts', 'service.sh');
    await mkdir(path.dirname(scratchScript), { recursive: true });
    await mkdir(path.join(scratchRepository, integration, 'src'), { recursive: true });
    await writeFile(scratchScript, (await readFile(script, 'utf8')).replaceAll('\r\n', '\n'));
    await writeFile(path.join(scratchRepository, 'scripts', 'service-env.sh'), '');
    const entry = path.join(scratchRepository, integration, 'src', 'connector-cli.mjs');
    await writeFile(entry, '');
    await writeFile(path.join(scratchRepository, integration, 'service.conf'),
      (await readFile(path.join(repository, integration, 'service.conf'), 'utf8')).replaceAll('\r\n', '\n'));
    // Sourcing with help defines the real functions without dispatching install,
    // systemctl, a login flow, or any Harness executable. All writes stay in home.
    const testEnv = {
      PATH: `${path.dirname(process.execPath)}:/usr/bin:/bin`, HOME: home, CONFIG_DIR: config,
      DATA_DIR: path.join(home, 'data'), SERVICE_NAME: service, CREDENTIAL_FILE: path.join(home, 'credential.env'),
      SERVICE_SCRIPT: scratchScript, TEST_INTEGRATION: `${integration}@unit-test`, TEST_NODE: process.execPath,
      TEST_CALLS: path.join(home, 'systemctl.log'),
    };
    const unitSetup = `
      source "$SERVICE_SCRIPT" help >/dev/null
      UNIT_DIR="$HOME"
      admin() { "$@"; }
      systemctl() { printf '%s\\n' "$*" >> "$TEST_CALLS"; }
    `;
    await exec('bash', ['-c', `${unitSetup}
      load_target "$TEST_INTEGRATION"
      RUNTIME_BIN="$TEST_NODE"
      write_unit
    `], { env: testEnv, timeout: 5000 });
    const unitFile = path.join(home, `${service}.service`);
    const unit = await readFile(unitFile, 'utf8');
    assert.match(unit, /^KillMode=mixed$/m, 'SIGTERM must only target the receiver main process');
    assert.match(unit, /^KillSignal=SIGTERM$/m);
    assert.match(unit, /^TimeoutStopSec=30$/m, 'remaining processes are force-stopped only after the grace period');
    assert.match(unit, /^Restart=always$/m);
    assert.match(unit, /^RestartPreventExitStatus=3 4 5$/m);
    const command = unit.split('\n').find(line => line.startsWith('ExecStart='));
    assert.ok(command.startsWith('ExecStart=:"/bin/bash"'));
    assert.ok(command.includes('/scripts/service-env.sh"'));
    assert.ok(command.includes('"' + entry + '" --config') || command.includes('"' + entry + '" "--config"'));
    assert.ok(command.includes('"' + path.join(config, 'config.json') + '"'));
    assert.match(unit, /^User=\d+$/m);
    assert.match(unit, /^WantedBy=multi-user.target$/m);
    assert.doesNotMatch(unit, /^EnvironmentFile=/m);

    const customized = unit.replace('[Service]\n', '[Service]\nEnvironment=KEEP=1\n');
    const legacy = customized.replace('/scripts/service-env.sh"', '/bin/service-env.sh"')
      .replace('/src/connector-cli.mjs"', '/bin/connector.mjs"')
      .replace(`WorkingDirectory=${path.dirname(entry)}/`, `WorkingDirectory=${scratchRepository}/${integration}/bin/`);
    await writeFile(unitFile, legacy);
    await exec('bash', ['-c', `${unitSetup}
      run_target "$TEST_INTEGRATION" restart
      run_target "$TEST_INTEGRATION" start
    `], { env: testEnv, timeout: 5000 });
    assert.equal(await readFile(unitFile, 'utf8'), customized);
    const calls = (await readFile(testEnv.TEST_CALLS, 'utf8')).split('\n');
    assert.equal(calls.filter(call => call === 'daemon-reload').length, 1);
    assert.ok(calls.indexOf('daemon-reload') < calls.indexOf(`restart ${service}.service`));
    assert.ok(calls.includes(`start ${service}.service`));
  });
}
