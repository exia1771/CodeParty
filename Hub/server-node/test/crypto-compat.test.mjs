import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import {
  PrivateFileAesGcmKeyStore,
  buildDecisionAad,
  buildKeyVaultAad,
  sha256Hex,
  timingSafeHashMatch,
  tryReadTenantToken,
} from '../src/crypto/secrets.mjs';
import { BUSINESS_ERROR_CODES, BusinessError } from '../src/contracts/errors.mjs';

function withTempDir(fn) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'hub-crypto-test-'));
  try {
    return fn(dir);
  } finally {
    fs.rmSync(dir, { recursive: true, force: true });
  }
}

test('sha256Hex, timingSafeHashMatch, and tryReadTenantToken match Hub token formats', () => {
  const expectedAbc = 'ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad';
  assert.equal(sha256Hex('abc'), expectedAbc);
  assert.equal(timingSafeHashMatch('abc', expectedAbc), true);
  assert.equal(timingSafeHashMatch('abc', expectedAbc.toUpperCase()), true);
  assert.equal(timingSafeHashMatch('abd', expectedAbc), false);
  assert.equal(timingSafeHashMatch('abc', 'not-hex'), false);
  assert.equal(timingSafeHashMatch('x'.repeat(513), expectedAbc), false);

  const rawUuid = 'A1B2C3D4E5F64789ABCD0123456789EF';
  const secret = 'AbCdEf0123456789_-AbCdEf0123456789';
  assert.equal(
    tryReadTenantToken(`hht.${rawUuid}.${secret}`, 'hht'),
    'a1b2c3d4-e5f6-4789-abcd-0123456789ef',
  );
  assert.equal(
    tryReadTenantToken(`hhc.${rawUuid.toLowerCase()}.${secret}`, 'hhc'),
    'a1b2c3d4-e5f6-4789-abcd-0123456789ef',
  );
  assert.equal(tryReadTenantToken(`hhc.${rawUuid}.${secret}`, 'hht'), null);
  assert.equal(tryReadTenantToken(`hht.00000000000000000000000000000000.${secret}`, 'hht'), null);
  assert.equal(tryReadTenantToken(`hht.${rawUuid}.tooshort`, 'hht'), null);
});

test('buildDecisionAad and buildKeyVaultAad format exact UTF-8 AAD payloads', () => {
  const guid = 'D0C38E8A-B7B9-447C-95C9-44F91B73DAE0';
  assert.equal(
    buildDecisionAad(guid, 'api_key').toString('utf8'),
    'harnesshub.decision.credential.v1\nd0c38e8ab7b9447c95c944f91b73dae0\napi_key',
  );
  assert.equal(
    buildKeyVaultAad(guid, 3, 'password').toString('utf8'),
    'harnesshub.key-vault.secret.v1\nd0c38e8ab7b9447c95c944f91b73dae0\n3\npassword',
  );
  assert.throws(() => buildKeyVaultAad(guid, 0, 'password'), RangeError);
  assert.throws(() => buildDecisionAad(guid, 'bad\nfield'), RangeError);
});

test('PrivateFileAesGcmKeyStore encrypts/decrypts v1. payloads and enforces key file security', () => {
  withTempDir((tmpDir) => {
    const keyPath = path.join(tmpDir, 'keys', 'tenant.key');
    const store = new PrivateFileAesGcmKeyStore(keyPath);
    const providerId = '11111111-2222-4333-8444-555555555555';

    // Fails closed on unprotect when key file does not exist yet (without creating the key file).
    assert.throws(
      () => store.unprotect(buildDecisionAad(providerId, 'api_key'), 'v1.AAAA'),
      (err) => err instanceof BusinessError && err.code === BUSINESS_ERROR_CODES.DecisionProviderConfigError,
    );
    assert.equal(fs.existsSync(keyPath), false);

    // Protect creates the 64-hex key file with fresh random nonces each call.
    const c1 = store.protect(buildDecisionAad(providerId, 'api_key'), 'sk-secret-value-你好');
    const c2 = store.protect(buildDecisionAad(providerId, 'api_key'), 'sk-secret-value-你好');
    assert.ok(c1.startsWith('v1.'));
    assert.ok(c2.startsWith('v1.'));
    assert.notEqual(c1, c2);
    assert.equal(fs.existsSync(keyPath), true);
    assert.match(fs.readFileSync(keyPath, 'utf8').trim(), /^[0-9a-f]{64}$/);

    // Empty string round-trip.
    const cEmpty = store.protect(buildDecisionAad(providerId, 'empty_field'), '');
    assert.equal(store.unprotect(buildDecisionAad(providerId, 'empty_field'), cEmpty), '');

    // Fresh key store instance reads persisted key from disk and decrypts.
    const reader = new PrivateFileAesGcmKeyStore(keyPath);
    assert.equal(reader.unprotect(buildDecisionAad(providerId, 'api_key'), c1), 'sk-secret-value-你好');

    // AAD mismatch rejects.
    assert.throws(
      () => reader.unprotect(buildDecisionAad(providerId, 'other_field'), c1),
      BusinessError,
    );

    // Tampered ciphertext rejects.
    const rawPayload = Buffer.from(c1.slice(3), 'base64');
    rawPayload[rawPayload.length - 1] ^= 0xff;
    const tampered = `v1.${rawPayload.toString('base64')}`;
    assert.throws(
      () => reader.unprotect(buildDecisionAad(providerId, 'api_key'), tampered),
      BusinessError,
    );

    if (process.platform !== 'win32') {
      const dirMode = fs.statSync(path.dirname(keyPath)).mode & 0o777;
      const fileMode = fs.statSync(keyPath).mode & 0o777;
      assert.equal(dirMode & 0o077, 0);
      assert.equal(fileMode & 0o066, 0);

      // Broad file mode rejected on uncached store read.
      fs.chmodSync(keyPath, 0o644);
      const strictReader = new PrivateFileAesGcmKeyStore(keyPath);
      assert.throws(
        () => strictReader.unprotect(buildDecisionAad(providerId, 'api_key'), c1),
        /accessible by other users/,
      );
      fs.chmodSync(keyPath, 0o600);

      // Symlink key file rejected.
      const linkPath = path.join(tmpDir, 'keys', 'symlink.key');
      fs.symlinkSync(keyPath, linkPath);
      const symlinkReader = new PrivateFileAesGcmKeyStore(linkPath);
      assert.throws(
        () => symlinkReader.unprotect(buildDecisionAad(providerId, 'api_key'), c1),
        BusinessError,
      );
    }
  });
});

test('PrivateFileAesGcmKeyStore decrypts synthetic C# Decision & KeyVault ciphertexts accurately', () => {
  // Synthetic vectors encrypted by real C# DecisionSecretProtector and KeyVaultSecretProtector
  // under a deterministic synthetic 32-byte key (000102...1f). Windows NTFS ACL parity itself
  // remains an explicit acceptance gate on Windows CI in S2.2/S2.3.
  const syntheticKeyHex = '000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f';
  const decCipherFromCs = 'v1.I1w9jrP+Lep9eIV4HVADAL3WBI/CB2V+H5QDR+YPs/2RabSMcF+iMgXA332JSwuxWVwDrA==';
  const kvCipherFromCs = 'v1.BS2J/iKzcm+Be3jVxhNLcoOhytmiuFIILp+MOk1k53HyZ+J53o8z6Z1VYXk=';

  withTempDir((tmpDir) => {
    const keyPath = path.join(tmpDir, 'synthetic.key');
    fs.writeFileSync(keyPath, syntheticKeyHex, { mode: 0o600 });

    const store = new PrivateFileAesGcmKeyStore(keyPath);
    const providerId = '22222222-3333-4444-8555-666666666666';
    const entryId = '33333333-4444-4555-8666-777777777777';

    assert.equal(
      store.unprotect(buildDecisionAad(providerId, 'api_key'), decCipherFromCs),
      'sk-synthetic-中文-😀',
    );
    assert.equal(
      store.unprotect(buildKeyVaultAad(entryId, 3, 'password'), kvCipherFromCs),
      'pw-synthetic-!@#',
    );
    assert.throws(
      () => store.unprotect(buildKeyVaultAad(entryId, 4, 'password'), kvCipherFromCs),
      BusinessError,
    );
  });
});
