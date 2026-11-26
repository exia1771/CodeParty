import { test } from 'node:test';
import assert from 'node:assert/strict';
import { execFile } from 'node:child_process';
import { promisify } from 'node:util';
import { mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const exec = promisify(execFile);
const script = fileURLToPath(new URL('../../bin/service.sh', import.meta.url));
const repository = path.dirname(path.dirname(script));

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
    const scratchScript = path.join(scratchRepository, 'bin', 'service.sh');
    await mkdir(path.dirname(scratchScript), { recursive: true });
    await mkdir(path.join(scratchRepository, integration, 'bin'), { recursive: true });
    await writeFile(scratchScript, (await readFile(script, 'utf8')).replaceAll('\r\n', '\n'));
    await writeFile(path.join(scratchRepository, integration, 'service.conf'),
      (await readFile(path.join(repository, integration, 'service.conf'), 'utf8')).replaceAll('\r\n', '\n'));
    // Sourcing with help defines the real functions without dispatching install,
    // systemctl, a login flow, or any Harness executable. All writes stay in home.
    await exec('bash', ['-c', `
      source "$SERVICE_SCRIPT" help >/dev/null
      load_target "$TEST_INTEGRATION"
      RUNTIME_BIN="$TEST_NODE"
      write_unit
    `], {
      env: {
        PATH: `${path.dirname(process.execPath)}:/usr/bin:/bin`,
        HOME: home,
        CONFIG_DIR: config,
        DATA_DIR: path.join(home, 'data'),
        SERVICE_NAME: service,
        CREDENTIAL_FILE: path.join(home, 'credential.env'),
        SERVICE_SCRIPT: scratchScript,
        TEST_INTEGRATION: `${integration}@unit-test`,
        TEST_NODE: process.execPath,
      },
      timeout: 5000,
    });
    const unit = await readFile(path.join(home, '.config', 'systemd', 'user', `${service}.service`), 'utf8');
    assert.match(unit, /^KillMode=mixed$/m, 'SIGTERM must only target the receiver main process');
    assert.match(unit, /^KillSignal=SIGTERM$/m);
    assert.match(unit, /^TimeoutStopSec=30$/m, 'remaining processes are force-stopped only after the grace period');
    assert.match(unit, /^Restart=always$/m);
    assert.match(unit, /^RestartPreventExitStatus=3 4 5$/m);
    const entry = path.join(scratchRepository, integration, 'bin', 'connector.mjs');
    const expectedExec = `ExecStart="${process.execPath}" "${entry}" --config "${path.join(config, 'config.json')}"`;
    assert.ok(unit.split('\n').includes(expectedExec), 'the generated entry and config paths remain quoted');
    assert.match(unit, /^EnvironmentFile=-.*credential\.env$/m);
  });
}
