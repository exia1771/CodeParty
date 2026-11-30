import assert from 'node:assert/strict';
import crypto from 'node:crypto';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import {
  MAX_TENANTS,
  PLATFORM_CAPABILITIES,
  TenantRegistry,
  TenantRuntimeError,
  createConnectorToken,
  createDesktopTenantToken,
  ensurePrivateDirectory,
  readOrCreateDesktopToken,
  sha256Hex,
  timingSafeHashMatch,
  tryReadTenantToken,
  writeProtectedFile,
} from '../../src/tenant/index.mjs';

async function withTempDir(fn) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'hub-tenant-reg-'));
  try {
    return await fn(dir);
  } finally {
    fs.rmSync(dir, { recursive: true, force: true });
  }
}

function syntheticEnrollmentKey(seed = 'k') {
  return `${seed.repeat(8)}-${crypto.randomBytes(16).toString('hex')}`;
}

test('ensurePrivateDirectory, desktop token files, and token helpers enforce security invariants', () => {
  assert.equal(typeof PLATFORM_CAPABILITIES.supportsWindowsDacl, 'boolean');
  assert.equal(PLATFORM_CAPABILITIES.supportsWindowsDacl, false);

  withTempDir((tmp) => {
    const privDir = path.join(tmp, 'state', 'root');
    ensurePrivateDirectory(privDir);

    if (process.platform !== 'win32') {
      assert.equal(fs.statSync(privDir).mode & 0o077, 0);
      // Must NOT silently alter existing directory permissions (`ServerDataDirectory.cs`).
      fs.chmodSync(privDir, 0o750);
      ensurePrivateDirectory(privDir);
      assert.equal(fs.statSync(privDir).mode & 0o777, 0o750);

      // Symlink directories and ancestors are rejected cleanly.
      const realSub = path.join(tmp, 'real-sub');
      fs.mkdirSync(realSub);
      const symlinkDir = path.join(tmp, 'link-sub');
      fs.symlinkSync(realSub, symlinkDir);
      assert.throws(() => ensurePrivateDirectory(symlinkDir), /symbolic link/);
      assert.throws(() => ensurePrivateDirectory(path.join(symlinkDir, 'nested')), /symbolic link/);
    }

    const tokenPath = path.join(privDir, 'desktop-access-token');
    const generated = readOrCreateDesktopToken(tokenPath);
    assert.match(generated, /^[0-9a-f]{64}$/);
    assert.equal(readOrCreateDesktopToken(tokenPath), generated);

    if (process.platform !== 'win32') {
      assert.equal(fs.statSync(tokenPath).mode & 0o066, 0);
      fs.chmodSync(tokenPath, 0o644);
      assert.throws(() => readOrCreateDesktopToken(tokenPath), /must not be readable by other users/);
      fs.chmodSync(tokenPath, 0o600);
    }

    // Reject too-short / whitespace token content
    const badPath = path.join(privDir, 'bad-token');
    writeProtectedFile(badPath, 'short-token');
    assert.throws(() => readOrCreateDesktopToken(badPath), /at least 64 characters/);

    const wsPath = path.join(privDir, 'ws-token');
    writeProtectedFile(wsPath, 'a'.repeat(32) + ' ' + 'b'.repeat(40));
    assert.throws(() => readOrCreateDesktopToken(wsPath), /at least 64 characters/);

    const tenantId = 'a1b2c3d4-e5f6-4789-abcd-0123456789ef';
    const hht = createDesktopTenantToken(tenantId);
    const hhc = createConnectorToken(tenantId);
    assert.equal(tryReadTenantToken(hht, 'hht'), tenantId);
    assert.equal(tryReadTenantToken(hhc, 'hhc'), tenantId);
    assert.equal(timingSafeHashMatch(hht, sha256Hex(hht)), true);
  });
});

test('TenantRegistry persists isolated tenants, enforces idempotent proof, leaves legacy DB untouched, and enforces max capacity', async () => {
  await withTempDir(async (tmp) => {
    const rootDir = path.join(tmp, 'gateway-root');
    ensurePrivateDirectory(rootDir);

    // Plant a synthetic legacy database sentinel to prove TenantRegistry never opens/touches it.
    const legacyDbPath = path.join(rootDir, 'harnesshub.db');
    const sentinelBytes = Buffer.from('SYNTHETIC_LEGACY_DATABASE_DO_NOT_OPEN_3812\n', 'utf8');
    fs.writeFileSync(legacyDbPath, sentinelBytes);

    // Plant an un-enrolled orphaned tenant directory that must stay ignored.
    const orphanDir = path.join(rootDir, 'tenants', '99999999999949998999999999999999');
    ensurePrivateDirectory(orphanDir);
    fs.writeFileSync(path.join(orphanDir, 'orphan.txt'), 'leave-me-alone');

    const rootToken = crypto.randomBytes(32).toString('hex');
    const registry = new TenantRegistry({ dataDirectory: rootDir, rootToken });
    assert.equal(registry.isEnrollmentToken(rootToken), true);
    assert.deepEqual(registry.snapshot(), []);

    // Enrollment validation checks
    await assert.rejects(
      () => registry.enroll({ client_id: '', client_name: 'Bad', enrollment_key: 'short' }, rootToken),
      (err) => err instanceof TenantRuntimeError && err.statusCode === 422 && err.code === 'VALIDATION_ERROR',
    );
    await assert.rejects(
      () => registry.enroll({ client_id: crypto.randomUUID(), client_name: 'Valid', enrollment_key: 'too-short' }, rootToken),
      (err) => err instanceof TenantRuntimeError && err.statusCode === 422,
    );

    const clientIdA = '11111111-1111-4111-8111-111111111111';
    const keyA = syntheticEnrollmentKey('a');

    // Wrong credential rejects 401
    await assert.rejects(
      () => registry.enroll({ client_id: clientIdA, client_name: 'Desktop A', enrollment_key: keyA }, 'wrong-token'),
      (err) => err instanceof TenantRuntimeError && err.statusCode === 401 && err.code === 'DESKTOP_UNAUTHORIZED',
    );

    const enrolledA = await registry.enroll(
      { client_id: clientIdA, client_name: '  Desktop A  ', enrollment_key: keyA },
      rootToken,
    );
    assert.equal(enrolledA.client_id, clientIdA);
    assert.equal(enrolledA.name, 'Desktop A');
    assert.equal(tryReadTenantToken(enrolledA.access_token, 'hht'), enrolledA.tenant_id);

    // Idempotent re-enrollment works with root token or own desktop token + exact enrollment proof
    const replayRoot = await registry.enroll(
      { client_id: clientIdA, client_name: 'Ignored New Name', enrollment_key: keyA },
      rootToken,
    );
    assert.deepEqual(replayRoot, enrolledA);

    const replaySelf = await registry.enroll(
      { client_id: clientIdA, client_name: 'Desktop A', enrollment_key: keyA },
      enrolledA.access_token,
    );
    assert.deepEqual(replaySelf, enrolledA);

    // Wrong enrollment proof for existing client rejects 403
    await assert.rejects(
      () => registry.enroll(
        { client_id: clientIdA, client_name: 'Desktop A', enrollment_key: syntheticEnrollmentKey('wrong') },
        rootToken,
      ),
      (err) => err instanceof TenantRuntimeError && err.statusCode === 403 && err.code === 'DESKTOP_UNAUTHORIZED',
    );

    // Existing tenant token does not authorize a different client_id (401 DESKTOP_UNAUTHORIZED, matching TenantRegistry.cs:77-79)
    const clientIdB = '22222222-2222-4222-8222-222222222222';
    await assert.rejects(
      () => registry.enroll(
        { client_id: clientIdB, client_name: 'Desktop B', enrollment_key: syntheticEnrollmentKey('b') },
        enrolledA.access_token,
      ),
      (err) => err instanceof TenantRuntimeError && err.statusCode === 401 && err.code === 'DESKTOP_UNAUTHORIZED',
    );

    // Verify authenticateDesktop binds both token hash and client_id
    assert.ok(registry.authenticateDesktop(enrolledA.access_token, clientIdA));
    assert.equal(registry.authenticateDesktop(enrolledA.access_token, clientIdB), null);

    // Enroll up to MAX_TENANTS (32 total) in parallel to exercise FIFO enrollment gate too
    const batch = [];
    for (let i = 1; i < MAX_TENANTS; i += 1) {
      batch.push(registry.enroll({
        client_id: crypto.randomUUID(),
        client_name: `Tenant ${i}`,
        enrollment_key: syntheticEnrollmentKey(String(i % 9)),
      }, rootToken));
    }
    await Promise.all(batch);
    assert.equal(registry.snapshot().length, MAX_TENANTS);

    // 33rd tenant hits capacity limit (429 TENANT_LIMIT_REACHED)
    await assert.rejects(
      () => registry.enroll({
        client_id: crypto.randomUUID(),
        client_name: 'Overflow Tenant',
        enrollment_key: syntheticEnrollmentKey('z'),
      }, rootToken),
      (err) => err instanceof TenantRuntimeError && err.statusCode === 429 && err.code === 'TENANT_LIMIT_REACHED',
    );

    // Reload from disk in fresh TenantRegistry instance verifying C#-compatible JSON format & orphan ignorance
    const reloaded = new TenantRegistry({ dataDirectory: rootDir, rootToken });
    assert.equal(reloaded.snapshot().length, MAX_TENANTS);
    assert.equal(reloaded.find(enrolledA.tenant_id)?.name, 'Desktop A');
    assert.equal(reloaded.find('99999999-9999-4999-8999-999999999999'), null);

    const diskJson = JSON.parse(fs.readFileSync(path.join(rootDir, 'tenants.json'), 'utf8'));
    assert.equal(diskJson.version, 1);
    assert.equal(diskJson.tenants.length, MAX_TENANTS);
    assert.match(diskJson.tenants[0].created_at, /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z$/);

    // Confirm legacy database sentinel bytes stayed completely unaltered
    assert.deepEqual(fs.readFileSync(legacyDbPath), sentinelBytes);
  });
});
