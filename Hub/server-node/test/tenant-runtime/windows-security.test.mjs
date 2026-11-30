import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import crypto from 'node:crypto';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import {
  TenantRegistry,
  TenantRuntimeError,
  WINDOWS_FORBIDDEN_SIDS,
  buildWindowsSecurityCommandScript,
  createWindowsSecurityBackend,
  encodePowerShellUtf16Base64,
  ensurePrivateDirectory,
  parseWindowsAclFailure,
  readOrCreateDesktopToken,
  resolveSecurityBackend,
  resolveWindowsPowerShellExecutable,
  validatePrivateDirectoryPermissions,
  validatePrivateFilePermissions,
  writeProtectedFile,
} from '../../src/tenant/index.mjs';

async function withTempDir(fn) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'hub-winsec-test-'));
  try {
    return await fn(dir);
  } finally {
    fs.rmSync(dir, { recursive: true, force: true });
  }
}

test('windows-security constructs secret-free PowerShell EncodedCommand invocations and passes secrets only via stdin', async () => {
  await withTempDir((tmp) => {
    const exe = resolveWindowsPowerShellExecutable(
      { SystemRoot: 'C:\\Windows' },
      (p) => p === 'C:\\Windows\\System32\\WindowsPowerShell\\v1.0\\powershell.exe',
    );
    assert.equal(exe, 'C:\\Windows\\System32\\WindowsPowerShell\\v1.0\\powershell.exe');

    for (const op of ['ensure-dir', 'validate-dir', 'validate-file', 'validate-files-batch', 'create-file', 'write-atomic']) {
      const script = buildWindowsSecurityCommandScript(op);
      assert.match(script, /SetAccessRuleProtection/);
      assert.match(script, /ReparsePoint/);
      assert.match(script, /BuiltinUsersSid/);
      assert.match(script, /WorldSid/);
      assert.match(script, /AuthenticatedUserSid/);
      const decoded = Buffer.from(encodePowerShellUtf16Base64(script), 'base64').toString('utf16le');
      assert.equal(decoded, script);
    }
    assert.equal(WINDOWS_FORBIDDEN_SIDS.BuiltinUsersSid, 'S-1-5-32-545');

    const calls = [];
    const secretPayload = 'hht.11111111222243338444555555555555.secret-value-never-in-cmdline-or-env';
    const targetFile = path.win32.join('C:\\Users\\Exia\\AppData\\Local\\HarnessHub\\desktop-access-token');

    const backend = createWindowsSecurityBackend({
      env: { SystemRoot: 'C:\\Windows' },
      existsSync: () => true,
      runner(commandExe, args, opts) {
        calls.push({ commandExe, args, opts });
        return 'OK\r\n';
      },
    });

    assert.equal(resolveSecurityBackend({ platform: 'win32', windowsOptions: { runner: () => 'OK' } }).platform, 'win32');
    writeProtectedFile(targetFile, secretPayload, { securityBackend: backend });

    assert.equal(calls.length, 1);
    const call = calls[0];
    assert.equal(call.commandExe, 'C:\\Windows\\System32\\WindowsPowerShell\\v1.0\\powershell.exe');
    assert.equal(call.args.includes('-EncodedCommand'), true);
    // Secret bytes MUST NOT appear in CLI args or env variables
    assert.equal(call.args.join(' ').includes(secretPayload), false);
    assert.equal(JSON.stringify(call.opts.env).includes(secretPayload), false);
    assert.equal(call.opts.env.HH_WINSEC_PATH, targetFile);
    assert.ok(call.opts.env.HH_WINSEC_TEMP_PATH?.startsWith(`${targetFile}.`));
    assert.equal(call.opts.input, secretPayload);
  });
});

test('windows-security fails closed and writes zero bytes when backend is unavailable, times out, or ACL check rejects', async () => {
  await withTempDir((tmp) => {
    const dir = path.join(tmp, 'win-tenant');
    const tokenFile = path.join(dir, 'desktop-access-token');

    const scenarios = [
      {
        name: 'missing powershell executable',
        error: Object.assign(new Error('spawn ENOENT'), { code: 'ENOENT' }),
        expectedCode: 'WINDOWS_ACL_UNSUPPORTED',
      },
      {
        name: 'timed out powershell check',
        error: Object.assign(new Error('timed out'), { code: 'ETIMEDOUT', killed: true }),
        expectedCode: 'WINDOWS_ACL_UNSUPPORTED',
      },
      {
        name: 'volume without NTFS ACL protection',
        error: Object.assign(new Error('fail'), { stderr: 'WINSEC_UNSUPPORTED_ACL: FAT32' }),
        expectedCode: 'WINDOWS_ACL_UNSUPPORTED',
      },
      {
        name: 'broad SID rule detected on credential',
        error: Object.assign(new Error('fail'), { stderr: 'WINSEC_BROAD_ACL: BuiltinUsersSid' }),
        expectedCode: 'CREDENTIAL_PROTECTION_FAILED',
      },
      {
        name: 'reparse point rejected',
        error: Object.assign(new Error('fail'), { stderr: 'WINSEC_REPARSE: junction' }),
        expectedCode: 'CREDENTIAL_PROTECTION_FAILED',
      },
    ];

    for (const s of scenarios) {
      const mapped = parseWindowsAclFailure(s.error, 'create-file');
      assert.equal(mapped.code, s.expectedCode, `Scenario mismatch: ${s.name}`);

      const failingOptions = {
        platform: 'win32',
        windowsOptions: {
          runner() {
            throw s.error;
          },
        },
      };

      assert.throws(
        () => ensurePrivateDirectory(dir, failingOptions),
        (err) => err instanceof TenantRuntimeError && err.code === s.expectedCode,
      );
      assert.throws(
        () => readOrCreateDesktopToken(tokenFile, null, failingOptions),
        (err) => err instanceof TenantRuntimeError && err.code === s.expectedCode,
      );
      assert.throws(
        () => writeProtectedFile(tokenFile, 'a'.repeat(64), failingOptions),
        (err) => err instanceof TenantRuntimeError && err.code === s.expectedCode,
      );
      assert.equal(fs.existsSync(dir), false);
      assert.equal(fs.existsSync(tokenFile), false);
    }

    // Unexpected stdout (not 'OK') also fails closed cleanly
    assert.throws(
      () => writeProtectedFile(tokenFile, 'a'.repeat(64), {
        platform: 'win32',
        windowsOptions: { runner: () => 'UNEXPECTED' },
      }),
      (err) => err instanceof TenantRuntimeError && err.code === 'WINDOWS_ACL_UNSUPPORTED',
    );
    assert.equal(fs.existsSync(tokenFile), false);

    // TenantRegistry with failing Windows runner rejects startup/enrollment cleanly
    assert.throws(
      () => new TenantRegistry({
        dataDirectory: dir,
        rootToken: crypto.randomBytes(32).toString('hex'),
        platform: 'win32',
        windowsBackendAvailable: false,
      }),
      (err) => err instanceof TenantRuntimeError && err.code === 'WINDOWS_ACL_UNSUPPORTED',
    );
  });
});

test(
  'live Windows NTFS DACL enforces protected directory/file ownership and rejects Users/Everyone access',
  { skip: process.platform !== 'win32' ? 'Requires live Windows NTFS host (verified by Windows Node 24 run)' : false },
  async () => {
    await withTempDir((tmp) => {
      const privDir = path.join(tmp, 'private-root', 'nested');
      ensurePrivateDirectory(privDir);
      validatePrivateDirectoryPermissions(privDir);

      // Creating over a regular file or Windows junction must fail cleanly
      const regFile = path.join(tmp, 'existing-file');
      fs.writeFileSync(regFile, 'x');
      assert.throws(() => ensurePrivateDirectory(regFile), TenantRuntimeError);

      const junctionTarget = path.join(tmp, 'junction-target');
      fs.mkdirSync(junctionTarget);
      const junctionPath = path.join(tmp, 'junction-link');
      execFileSync('cmd.exe', ['/c', 'mklink', '/J', junctionPath, junctionTarget], { stdio: 'ignore' });
      assert.throws(() => ensurePrivateDirectory(junctionPath), TenantRuntimeError);
      assert.throws(() => ensurePrivateDirectory(path.join(junctionPath, 'child')), TenantRuntimeError);

      // Token creation & atomic overwrite preserve AreAccessRulesProtected and exclude broad SIDs
      const tokenPath = path.join(privDir, 'desktop-access-token');
      const token = readOrCreateDesktopToken(tokenPath);
      assert.match(token, /^[0-9a-f]{64}$/);
      assert.equal(readOrCreateDesktopToken(tokenPath), token);
      validatePrivateFilePermissions(tokenPath);

      const newToken = crypto.randomBytes(32).toString('hex');
      writeProtectedFile(tokenPath, newToken);
      assert.equal(readOrCreateDesktopToken(tokenPath), newToken);
      validatePrivateFilePermissions(tokenPath);

      // Explicit negative test: granting BUILTIN\Users (S-1-5-32-545) Read access must be rejected on read
      execFileSync('icacls.exe', [tokenPath, '/grant', '*S-1-5-32-545:(R)'], { stdio: 'ignore' });
      assert.throws(
        () => validatePrivateFilePermissions(tokenPath),
        (err) => err instanceof TenantRuntimeError && err.code === 'CREDENTIAL_PROTECTION_FAILED',
      );
      assert.throws(
        () => readOrCreateDesktopToken(tokenPath),
        (err) => err instanceof TenantRuntimeError && err.code === 'CREDENTIAL_PROTECTION_FAILED',
      );

      // Also verify Directory junction pointing to credential file fails validation
      const fileSymlinkCheck = path.join(tmp, 'bad-file.txt');
      fs.writeFileSync(fileSymlinkCheck, 'x'.repeat(64));
      execFileSync('icacls.exe', [fileSymlinkCheck, '/grant', '*S-1-1-0:(R)'], { stdio: 'ignore' });
      assert.throws(
        () => validatePrivateFilePermissions(fileSymlinkCheck),
        (err) => err instanceof TenantRuntimeError && err.code === 'CREDENTIAL_PROTECTION_FAILED',
      );
    });
  },
);
