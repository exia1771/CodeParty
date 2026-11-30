import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import crypto from 'node:crypto';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import {
  MAX_TENANTS,
  PLATFORM_CAPABILITIES,
  POSIX_SECURITY_BACKEND,
  TenantRegistry,
  TenantRuntimeError,
  UNSUPPORTED_WINDOWS_SECURITY_BACKEND,
  createConnectorToken,
  createDesktopTenantToken,
  ensurePrivateDirectory,
  readOrCreateDesktopToken,
  resolveSecurityBackend,
  sha256Hex,
  timingSafeHashMatch,
  tryReadTenantToken,
  validatePrivateFilePermissions,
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

test('Windows credential & private directory security boundary fails closed when NTFS DACL backend is unavailable or rejects weak ACLs', async () => {
  await withTempDir((tmp) => {
    const winDisabled = resolveSecurityBackend({ platform: 'win32', windowsBackendAvailable: false });
    assert.equal(winDisabled.supported, false);
    assert.equal(winDisabled, UNSUPPORTED_WINDOWS_SECURITY_BACKEND);
    assert.equal(PLATFORM_CAPABILITIES.supportsWindowsDacl, true);

    const credDir = path.join(tmp, 'win-protected');
    const tokenPath = path.join(credDir, 'desktop-access-token');
    const regFile = path.join(credDir, 'tenants.json');

    assert.throws(
      () => ensurePrivateDirectory(credDir, { platform: 'win32', windowsBackendAvailable: false }),
      (err) => err instanceof TenantRuntimeError && err.code === 'WINDOWS_ACL_UNSUPPORTED',
    );
    assert.throws(
      () => validatePrivateFilePermissions(tokenPath, { platform: 'win32', windowsBackendAvailable: false }),
      (err) => err instanceof TenantRuntimeError && err.code === 'WINDOWS_ACL_UNSUPPORTED',
    );
    assert.throws(
      () => readOrCreateDesktopToken(tokenPath, null, { platform: 'win32', windowsBackendAvailable: false }),
      (err) => err instanceof TenantRuntimeError && err.code === 'WINDOWS_ACL_UNSUPPORTED',
    );
    assert.throws(
      () => writeProtectedFile(regFile, '{"version":1}', { platform: 'win32', windowsBackendAvailable: false }),
      (err) => err instanceof TenantRuntimeError && err.code === 'WINDOWS_ACL_UNSUPPORTED',
    );
    assert.throws(
      () => new TenantRegistry({
        dataDirectory: credDir,
        rootToken: crypto.randomBytes(32).toString('hex'),
        platform: 'win32',
        windowsBackendAvailable: false,
      }),
      (err) => err instanceof TenantRuntimeError && err.code === 'WINDOWS_ACL_UNSUPPORTED',
    );

    // Must refuse disk creation / persistence completely when Windows ACL protection is unavailable.
    assert.equal(fs.existsSync(credDir), false);
    assert.equal(fs.existsSync(tokenPath), false);
    assert.equal(fs.existsSync(regFile), false);

    // Simulate a backend whose post-write ACL verification rejects weak permissions (e.g. Users readable):
    // writeProtectedFile MUST clean up temp file and NEVER expose target file with secret bytes.
    const aclFailingBackend = {
      platform: 'win32',
      supported: true,
      ensurePrivateDirectory(dirPath) {
        fs.mkdirSync(dirPath, { recursive: true });
        return dirPath;
      },
      createExclusiveProtectedFile(filePath, contents) {
        fs.writeFileSync(filePath, contents, { flag: 'wx' });
      },
      validatePrivateFilePermissions() {
        throw new TenantRuntimeError(500, 'CREDENTIAL_PROTECTION_FAILED', 'Simulated Users SID read access.');
      },
    };
    const atomicTarget = path.join(tmp, 'acl-checked', 'desktop-access-token');
    assert.throws(
      () => writeProtectedFile(atomicTarget, 'secret-must-not-persist', { securityBackend: aclFailingBackend }),
      (err) => err instanceof TenantRuntimeError && err.code === 'CREDENTIAL_PROTECTION_FAILED',
    );
    assert.equal(fs.existsSync(atomicTarget), false);
    const leftTemps = fs.readdirSync(path.dirname(atomicTarget));
    assert.deepEqual(leftTemps, []);
  });
});

test(
  'ensurePrivateDirectory, desktop token files, and token helpers enforce POSIX security invariants',
  { skip: process.platform === 'win32' ? 'POSIX mode bits test (Windows NTFS DACL covered in windows-security.test.mjs)' : false },
  () => withTempDir((tmp) => {
    assert.equal(resolveSecurityBackend(), POSIX_SECURITY_BACKEND);

    const privDir = path.join(tmp, 'state', 'root');
    ensurePrivateDirectory(privDir);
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

    const tokenPath = path.join(privDir, 'desktop-access-token');
    const generated = readOrCreateDesktopToken(tokenPath);
    assert.match(generated, /^[0-9a-f]{64}$/);
    assert.equal(readOrCreateDesktopToken(tokenPath), generated);
    assert.equal(fs.statSync(tokenPath).mode & 0o066, 0);

    fs.chmodSync(tokenPath, 0o644);
    assert.throws(() => readOrCreateDesktopToken(tokenPath), /must not be readable by other users/);
    fs.chmodSync(tokenPath, 0o600);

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
  }),
);

test(
  'TenantRegistry persists isolated tenants, enforces idempotent proof, leaves legacy DB untouched, and enforces max capacity',
  async () => {
    await withTempDir(async (tmp) => {
      const rootDir = path.join(tmp, 'gateway-root');
      ensurePrivateDirectory(rootDir);

      const legacyDbPath = path.join(rootDir, 'harnesshub.db');
      const sentinelBytes = Buffer.from('SYNTHETIC_LEGACY_DATABASE_DO_NOT_OPEN_3812\n', 'utf8');
      fs.writeFileSync(legacyDbPath, sentinelBytes);

      const orphanDir = path.join(rootDir, 'tenants', '99999999999949998999999999999999');
      ensurePrivateDirectory(orphanDir);
      fs.writeFileSync(path.join(orphanDir, 'orphan.txt'), 'leave-me-alone');

      const rootToken = crypto.randomBytes(32).toString('hex');
      const registry = new TenantRegistry({ dataDirectory: rootDir, rootToken });
      assert.equal(registry.isEnrollmentToken(rootToken), true);
      assert.deepEqual(registry.snapshot(), []);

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

      await assert.rejects(
        () => registry.enroll(
          { client_id: clientIdA, client_name: 'Desktop A', enrollment_key: syntheticEnrollmentKey('wrong') },
          rootToken,
        ),
        (err) => err instanceof TenantRuntimeError && err.statusCode === 403 && err.code === 'DESKTOP_UNAUTHORIZED',
      );

      const clientIdB = '22222222-2222-4222-8222-222222222222';
      await assert.rejects(
        () => registry.enroll(
          { client_id: clientIdB, client_name: 'Desktop B', enrollment_key: syntheticEnrollmentKey('b') },
          enrolledA.access_token,
        ),
        (err) => err instanceof TenantRuntimeError && err.statusCode === 401 && err.code === 'DESKTOP_UNAUTHORIZED',
      );

      assert.ok(registry.authenticateDesktop(enrolledA.access_token, clientIdA));
      assert.equal(registry.authenticateDesktop(enrolledA.access_token, clientIdB), null);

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

      await assert.rejects(
        () => registry.enroll({
          client_id: crypto.randomUUID(),
          client_name: 'Overflow Tenant',
          enrollment_key: syntheticEnrollmentKey('z'),
        }, rootToken),
        (err) => err instanceof TenantRuntimeError && err.statusCode === 429 && err.code === 'TENANT_LIMIT_REACHED',
      );

      const reloaded = new TenantRegistry({ dataDirectory: rootDir, rootToken });
      assert.equal(reloaded.snapshot().length, MAX_TENANTS);
      assert.equal(reloaded.find(enrolledA.tenant_id)?.name, 'Desktop A');
      assert.equal(reloaded.find('99999999-9999-4999-8999-999999999999'), null);

      const diskJson = JSON.parse(fs.readFileSync(path.join(rootDir, 'tenants.json'), 'utf8'));
      assert.equal(diskJson.version, 1);
      assert.equal(diskJson.tenants.length, MAX_TENANTS);
      assert.match(diskJson.tenants[0].created_at, /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z$/);
      assert.deepEqual(fs.readFileSync(legacyDbPath), sentinelBytes);
    });
  },
);

test(
  'TenantRegistry multiple updates and legacy unprotected file migration enforce fail-closed security',
  async () => {
    await withTempDir(async (tmp) => {
      const rootDir = path.join(tmp, 'migration-root');
      ensurePrivateDirectory(rootDir);

      // 1. Multiple sequential enrollments update tenants.json atomically and preserve readable protected state.
      const rootToken = crypto.randomBytes(32).toString('hex');
      const registry = new TenantRegistry({ dataDirectory: rootDir, rootToken });
      const enrolled = [];
      for (let i = 0; i < 3; i += 1) {
        enrolled.push(await registry.enroll({
          client_id: crypto.randomUUID(),
          client_name: `Update Tenant ${i + 1}`,
          enrollment_key: syntheticEnrollmentKey(`u${i}`),
        }, rootToken));
      }
      validatePrivateFilePermissions(path.join(rootDir, 'tenants.json'));
      const leftRootEntries = fs.readdirSync(rootDir).filter((name) => name.endsWith('.tmp') || name.endsWith('.bak'));
      assert.deepEqual(leftRootEntries, []);

      const reopened = new TenantRegistry({ dataDirectory: rootDir, rootToken });
      assert.equal(reopened.snapshot().length, 3);
      for (const t of enrolled) {
        assert.equal(reopened.find(t.tenant_id)?.name, t.name);
      }

      // 2. Old/unprotected file: fail-closed when migration cannot guarantee ACL, tightens ACL on protected write.
      const legacyFile = path.join(rootDir, 'legacy-secret.txt');
      fs.writeFileSync(legacyFile, 'legacy-unprotected-v1', 'utf8');
      if (process.platform !== 'win32') {
        fs.chmodSync(legacyFile, 0o644);
        assert.throws(() => validatePrivateFilePermissions(legacyFile), /must not be readable by other users/);
      } else {
        execFileSync('icacls.exe', [legacyFile, '/grant', '*S-1-5-32-545:(R)'], { stdio: 'ignore' });
        assert.throws(
          () => validatePrivateFilePermissions(legacyFile),
          (err) => err instanceof TenantRuntimeError && err.code === 'CREDENTIAL_PROTECTION_FAILED',
        );
      }

      // Simulated failed migration must leave legacy content intact with zero temp/backup leftovers.
      assert.throws(
        () => writeProtectedFile(legacyFile, 'new-secret-must-not-replace', {
          platform: 'win32',
          windowsOptions: {
            runner() {
              throw Object.assign(new Error('fail'), { stderr: 'WINSEC_BROAD_ACL: simulated rollback' });
            },
          },
        }),
        (err) => err instanceof TenantRuntimeError && err.code === 'CREDENTIAL_PROTECTION_FAILED',
      );
      assert.equal(fs.readFileSync(legacyFile, 'utf8'), 'legacy-unprotected-v1');

      // Real protected overwrite migrates old file cleanly and tightens permissions.
      writeProtectedFile(legacyFile, 'migrated-protected-v2');
      assert.equal(fs.readFileSync(legacyFile, 'utf8'), 'migrated-protected-v2');
      validatePrivateFilePermissions(legacyFile);
      if (process.platform !== 'win32') {
        assert.equal(fs.statSync(legacyFile).mode & 0o066, 0);
      }
      const leftoverMigrationFiles = fs.readdirSync(rootDir).filter((name) => name.includes('legacy-secret.txt.'));
      assert.deepEqual(leftoverMigrationFiles, []);

      // 3. Unprotected legacy tenants.json in an ordinary directory must be rejected until migrated via writeProtectedFile.
      const legacyRegDir = path.join(tmp, 'legacy-reg-dir');
      fs.mkdirSync(legacyRegDir);
      const legacyRegPath = path.join(legacyRegDir, 'tenants.json');
      fs.writeFileSync(legacyRegPath, '{"version":1,"tenants":[]}', 'utf8');
      if (process.platform !== 'win32') {
        fs.chmodSync(legacyRegPath, 0o644);
      } else {
        execFileSync('icacls.exe', [legacyRegPath, '/grant', '*S-1-5-32-545:(R)'], { stdio: 'ignore' });
      }
      assert.throws(() => new TenantRegistry({ dataDirectory: legacyRegDir, rootToken }));
      writeProtectedFile(legacyRegPath, '{"version":1,"tenants":[]}');
      const migratedRegistry = new TenantRegistry({ dataDirectory: legacyRegDir, rootToken });
      assert.deepEqual(migratedRegistry.snapshot(), []);
      validatePrivateFilePermissions(legacyRegPath);
    });
  },
);
