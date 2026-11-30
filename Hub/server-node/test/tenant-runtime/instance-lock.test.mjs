import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { EventEmitter } from 'node:events';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import {
  INSTANCE_LOCK_FILE,
  TenantRuntimeError,
  acquireInstanceLock,
  withInstanceLock,
} from '../../src/tenant/index.mjs';

const tenantIndexUrl = new URL('../../src/tenant/index.mjs', import.meta.url).href;

async function withTempDir(fn) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'hub-lock-test-'));
  try {
    return await fn(dir);
  } finally {
    fs.rmSync(dir, { recursive: true, force: true });
  }
}

function spawnExternalLockHolder(dir, role = 'gateway') {
  const code = `
    import { acquireInstanceLock } from ${JSON.stringify(tenantIndexUrl)};
    const lock = await acquireInstanceLock(${JSON.stringify(dir)}, { role: ${JSON.stringify(role)} });
    process.stdout.write("HELD\\n");
    process.stdin.once("end", async () => {
      await lock.release();
      process.exit(0);
    });
    process.stdin.resume();
  `;
  return spawn(process.execPath, ['--input-type=module', '-e', code], {
    stdio: ['pipe', 'pipe', 'pipe'],
  });
}

async function waitForLine(stream, expected, timeoutMs = 5000) {
  let buf = '';
  return new Promise((resolve, reject) => {
    const timer = setTimeout(() => reject(new Error(`Timed out waiting for "${expected}", got: ${buf}`)), timeoutMs);
    const onData = (chunk) => {
      buf += chunk.toString('utf8');
      if (buf.includes(expected)) {
        clearTimeout(timer);
        stream.off('data', onData);
        resolve(buf);
      }
    };
    stream.on('data', onData);
  });
}

test('acquireInstanceLock holds genuine OS lock across processes and blocks re-entry until release or crash exit', async () => {
  await withTempDir(async (tmp) => {
    const dirA = path.join(tmp, 'tenant-a');
    const dirB = path.join(tmp, 'tenant-b');
    const lockFileA = path.join(dirA, INSTANCE_LOCK_FILE);

    const lockA = await acquireInstanceLock(dirA, { role: 'maintenance', tenantId: '11111111-1111-4111-8111-111111111111' });
    assert.equal(lockA.isHeld(), true);
    assert.equal(fs.existsSync(lockFileA), true);
    const lockInodeBefore = fs.lstatSync(lockFileA).ino;

    await assert.rejects(
      () => acquireInstanceLock(dirA, { role: 'gateway' }),
      (err) => err instanceof TenantRuntimeError && err.code === 'INSTANCE_LOCKED',
    );

    const lockB = await acquireInstanceLock(dirB, { role: 'tenant-worker' });
    assert.equal(lockB.isHeld(), true);
    await lockB.release();

    await lockA.release();
    await lockA.release(); // idempotent
    assert.equal(lockA.isHeld(), false);
    assert.equal(fs.lstatSync(lockFileA).ino, lockInodeBefore, 'Lock release must never unlink lock file');

    // Cross-process exclusion against independent OS subprocess
    const childHolder = spawnExternalLockHolder(dirA, 'gateway');
    try {
      await waitForLine(childHolder.stdout, 'HELD\n');

      await assert.rejects(
        () => acquireInstanceLock(dirA, { role: 'maintenance' }),
        (err) => err instanceof TenantRuntimeError && err.code === 'INSTANCE_LOCKED',
      );

      childHolder.stdin.end();
      const exitCode = await new Promise((resolve) => childHolder.once('exit', resolve));
      assert.equal(exitCode, 0);

      await withInstanceLock(dirA, { role: 'maintenance' }, async (held) => {
        assert.equal(held.isHeld(), true);
        throw new Error('maintenance-error-must-still-release');
      }).catch((err) => {
        assert.match(err.message, /maintenance-error-must-still-release/);
      });

      const reacquired = await acquireInstanceLock(dirA, { role: 'gateway' });
      assert.equal(reacquired.isHeld(), true);
      await reacquired.release();
    } finally {
      if (childHolder.exitCode === null) childHolder.kill('SIGKILL');
    }

    // Abrupt SIGKILL crash of external lock-holding subprocess releases kernel lock automatically
    const crashHolder = spawnExternalLockHolder(dirA, 'tenant-worker');
    try {
      await waitForLine(crashHolder.stdout, 'HELD\n');
      await assert.rejects(
        () => acquireInstanceLock(dirA, { role: 'maintenance' }),
        (err) => err instanceof TenantRuntimeError && err.code === 'INSTANCE_LOCKED',
      );

      crashHolder.kill('SIGKILL');
      await new Promise((resolve) => crashHolder.once('exit', resolve));

      let recoveredLock = null;
      for (let i = 0; i < 20; i += 1) {
        try {
          recoveredLock = await acquireInstanceLock(dirA, { role: 'maintenance' });
          break;
        } catch {
          await new Promise((r) => setTimeout(r, 25));
        }
      }
      assert.ok(recoveredLock, 'Lock must recover automatically after holder SIGKILL without unlinking lock file');
      await recoveredLock.release();
      assert.equal(fs.lstatSync(lockFileA).ino, lockInodeBefore);
    } finally {
      if (crashHolder.exitCode === null) crashHolder.kill('SIGKILL');
    }

    if (process.platform !== 'win32') {
      const target = path.join(tmp, 'outside.txt');
      fs.writeFileSync(target, 'outside');
      const symlinkDir = path.join(tmp, 'symlink-lock-dir');
      fs.mkdirSync(symlinkDir);
      fs.symlinkSync(target, path.join(symlinkDir, INSTANCE_LOCK_FILE));
      await assert.rejects(
        () => acquireInstanceLock(symlinkDir),
        (err) => err instanceof TenantRuntimeError && err.code === 'INSTANCE_LOCKED',
      );
    }
  });
});

test('unexpected lock-holder death aborts active lock, rejects writes, fails withInstanceLock, and keeps lock file intact', { skip: process.platform === 'win32' }, async () => {
  await withTempDir(async (tmp) => {
    const dir = path.join(tmp, 'lost-lock-dir');
    let lostEvents = 0;

    await assert.rejects(
      () => withInstanceLock(
        dir,
        {
          role: 'maintenance',
          onLost: () => {
            lostEvents += 1;
          },
        },
        async (lock) => {
          assert.equal(lock.isHeld(), true);
          assert.ok(lock.holderPid > 0);
          lock.assertHeld();

          // Simulate unexpected external death of ONLY the OS lock holder process mid-maintenance.
          process.kill(lock.holderPid, 'SIGKILL');
          await new Promise((resolve) => {
            if (lock.signal.aborted) resolve();
            else lock.signal.addEventListener('abort', resolve, { once: true });
          });

          assert.equal(lock.isHeld(), false);
          assert.equal(lock.signal.aborted, true);
          assert.throws(
            () => lock.assertHeld(),
            (err) => err instanceof TenantRuntimeError && err.code === 'INSTANCE_LOCK_LOST',
          );
          // Even if the maintenance callback swallowed errors or returned a value,
          // withInstanceLock must still fail with INSTANCE_LOCK_LOST rather than succeeding.
          return 'should-not-succeed';
        },
      ),
      (err) => err instanceof TenantRuntimeError && err.code === 'INSTANCE_LOCK_LOST',
    );

    assert.equal(lostEvents, 1);
    assert.equal(fs.existsSync(path.join(dir, INSTANCE_LOCK_FILE)), true);
  });
});

test('release() rejects LOCK_RELEASE_FAILED instead of succeeding on timeout when lock holder fails to exit', async () => {
  await withTempDir(async (tmp) => {
    const dir = path.join(tmp, 'stuck-holder');

    class StubbornProcess extends EventEmitter {
      constructor() {
        super();
        this.pid = 999999;
        this.exitCode = null;
        this.signalCode = null;
        this.stdin = { destroyed: false, end() {} };
      }
      kill() {
        // Ignore kill to simulate unkillable / D-state holder during timeout test.
        return true;
      }
      forceFinish() {
        this.exitCode = 0;
        this.emit('exit', 0, null);
        this.emit('close', 0, null);
      }
    }

    const proc = new StubbornProcess();
    const lock = await acquireInstanceLock(dir, {
      role: 'maintenance',
      releaseTimeoutMs: 40,
      _spawnHolder: async () => ({ process: proc, mechanism: 'controlled-stubborn-holder' }),
    });

    await assert.rejects(
      () => lock.release(),
      (err) => err instanceof TenantRuntimeError && err.code === 'LOCK_RELEASE_FAILED',
    );

    // Must remain marked busy in-process until the holder actually terminates.
    await assert.rejects(
      () => acquireInstanceLock(dir, { role: 'gateway' }),
      (err) => err instanceof TenantRuntimeError && err.code === 'INSTANCE_LOCKED',
    );

    // Once the OS process actually exits, in-process reservation clears cleanly.
    proc.forceFinish();
    await new Promise((r) => setTimeout(r, 20));
    const fresh = await acquireInstanceLock(dir, { role: 'gateway' });
    await fresh.release();
  });
});

test('parent SIGKILL automatically frees kernel lock held on behalf of parent', { skip: process.platform === 'win32' }, async () => {
  await withTempDir(async (tmp) => {
    const dir = path.join(tmp, 'orphan-parent');
    const holder = spawnExternalLockHolder(dir, 'gateway');
    await waitForLine(holder.stdout, 'HELD\n');

    await assert.rejects(
      () => acquireInstanceLock(dir, { role: 'maintenance' }),
      (err) => err instanceof TenantRuntimeError && err.code === 'INSTANCE_LOCKED',
    );

    holder.kill('SIGKILL');
    await new Promise((resolve) => holder.once('exit', resolve));

    let lock = null;
    for (let i = 0; i < 20; i += 1) {
      try {
        lock = await acquireInstanceLock(dir, { role: 'maintenance' });
        break;
      } catch {
        await new Promise((r) => setTimeout(r, 25));
      }
    }
    assert.ok(lock);
    await lock.release();
  });
});
