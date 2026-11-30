import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import {
  INSTANCE_LOCK_FILE,
  TenantRuntimeError,
  acquireInstanceLock,
  withInstanceLock,
} from '../../src/tenant/index.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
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

    // 1. In-process mutual exclusion and idempotent release
    const lockA = await acquireInstanceLock(dirA, { role: 'maintenance', tenantId: '11111111-1111-4111-8111-111111111111' });
    assert.equal(lockA.isHeld(), true);
    assert.equal(fs.existsSync(path.join(dirA, INSTANCE_LOCK_FILE)), true);

    await assert.rejects(
      () => acquireInstanceLock(dirA, { role: 'gateway' }),
      (err) => err instanceof TenantRuntimeError && err.code === 'INSTANCE_LOCKED',
    );

    // Separate directory acquires independently
    const lockB = await acquireInstanceLock(dirB, { role: 'tenant-worker' });
    assert.equal(lockB.isHeld(), true);
    await lockB.release();

    await lockA.release();
    await lockA.release(); // idempotent
    assert.equal(lockA.isHeld(), false);

    // 2. Cross-process exclusion against independent OS subprocess
    const childHolder = spawnExternalLockHolder(dirA, 'gateway');
    try {
      await waitForLine(childHolder.stdout, 'HELD\n');

      // Same lock fails immediately while child holds kernel lock
      await assert.rejects(
        () => acquireInstanceLock(dirA, { role: 'maintenance' }),
        (err) => err instanceof TenantRuntimeError && err.code === 'INSTANCE_LOCKED',
      );

      // Clean shutdown of child releases kernel lock without removing lock file
      childHolder.stdin.end();
      const exitCode = await new Promise((resolve) => childHolder.once('exit', resolve));
      assert.equal(exitCode, 0);

      await withInstanceLock(dirA, { role: 'maintenance' }, async (held) => {
        assert.equal(held.isHeld(), true);
        throw new Error('maintenance-error-must-still-release');
      }).catch((err) => {
        assert.match(err.message, /maintenance-error-must-still-release/);
      });

      // Lock is free again after error inside withInstanceLock
      const reacquired = await acquireInstanceLock(dirA, { role: 'gateway' });
      assert.equal(reacquired.isHeld(), true);
      await reacquired.release();
    } finally {
      if (childHolder.exitCode === null) childHolder.kill('SIGKILL');
    }

    // 3. Abrupt SIGKILL crash of lock-holding subprocess releases kernel lock automatically
    const crashHolder = spawnExternalLockHolder(dirA, 'tenant-worker');
    try {
      await waitForLine(crashHolder.stdout, 'HELD\n');
      await assert.rejects(
        () => acquireInstanceLock(dirA, { role: 'maintenance' }),
        (err) => err instanceof TenantRuntimeError && err.code === 'INSTANCE_LOCKED',
      );

      crashHolder.kill('SIGKILL');
      await new Promise((resolve) => crashHolder.once('exit', resolve));

      // Wait briefly for OS pipe EOF -> flock holder exit propagation
      let recoveredLock = null;
      for (let i = 0; i < 20; i += 1) {
        try {
          recoveredLock = await acquireInstanceLock(dirA, { role: 'maintenance' });
          break;
        } catch {
          await new Promise((r) => setTimeout(r, 25));
        }
      }
      assert.ok(recoveredLock, 'Lock must recover automatically after holder SIGKILL without manual probe/unlink');
      await recoveredLock.release();
    } finally {
      if (crashHolder.exitCode === null) crashHolder.kill('SIGKILL');
    }

    // 4. Rejects symlink server-instance.lock target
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
