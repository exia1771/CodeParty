import assert from 'node:assert/strict';
import test from 'node:test';
import {
  BUSINESS_LIMITS,
  CONTRACT_INFO,
  DESKTOP_PROTOCOL,
  TENANT_PROTOCOL,
} from '../src/contracts/constants.mjs';
import {
  BUSINESS_ERROR_CODES,
  BusinessError,
  Fail,
  HARNESS_LANGUAGE,
  getHttpStatus,
  isRetryableCode,
  normalizeLanguage,
  parseAcceptLanguage,
} from '../src/contracts/errors.mjs';

test('wire constants match Hub contract baseline', () => {
  assert.equal(CONTRACT_INFO.version, '1.0');
  assert.equal(CONTRACT_INFO.productName, 'Code Party');
  assert.equal(CONTRACT_INFO.legacyProductName, 'The Dialogues To Come');
  assert.equal(BUSINESS_LIMITS.maxAttachmentsPerMessage, 12);
  assert.equal(BUSINESS_LIMITS.maxBodyLength, 32_000);
  assert.equal(DESKTOP_PROTOCOL.path, '/desktop/v1');
  assert.equal(DESKTOP_PROTOCOL.browserPreviewStreamSubprotocol, 'harnesshub.browser-frame.v1');
  assert.equal(TENANT_PROTOCOL.maxTenants, 32);
  assert.equal(TENANT_PROTOCOL.desktopPrefix, 'hht');
  assert.equal(TENANT_PROTOCOL.connectorPrefix, 'hhc');
});

test('business error HTTP statuses and retryability match C# BusinessErrorStatus', () => {
  assert.equal(BUSINESS_ERROR_CODES.FolderLocked, 'folder_locked');
  assert.equal(getHttpStatus(BUSINESS_ERROR_CODES.FolderLocked), 409);
  assert.equal(getHttpStatus(BUSINESS_ERROR_CODES.PayloadTooLarge), 413);
  assert.equal(getHttpStatus(BUSINESS_ERROR_CODES.AttachmentUploadExpired), 410);
  assert.equal(getHttpStatus(BUSINESS_ERROR_CODES.AttachmentContentMismatch), 422);
  assert.equal(getHttpStatus(BUSINESS_ERROR_CODES.ValidationError), 422);
  assert.equal(getHttpStatus(BUSINESS_ERROR_CODES.DecisionProviderAuthFailed), 502);
  assert.equal(getHttpStatus(BUSINESS_ERROR_CODES.DecisionProviderTimeout), 504);
  assert.equal(getHttpStatus(BUSINESS_ERROR_CODES.StorageBusy), 503);
  assert.equal(getHttpStatus('UNKNOWN_CODE'), 500);

  assert.equal(isRetryableCode(BUSINESS_ERROR_CODES.StorageBusy), true);
  assert.equal(isRetryableCode(BUSINESS_ERROR_CODES.RateLimited), true);
  assert.equal(isRetryableCode(BUSINESS_ERROR_CODES.DecisionProviderTimeout), true);
  assert.equal(isRetryableCode(BUSINESS_ERROR_CODES.ValidationError), false);
  assert.equal(isRetryableCode('UNKNOWN_CODE'), false);

  const err = Fail.validation('Bad payload', 'title');
  assert.ok(err instanceof BusinessError);
  assert.equal(err.code, 'VALIDATION_ERROR');
  assert.equal(err.httpStatus, 422);
  assert.equal(err.retryable, false);
  assert.deepEqual(err.details, { field: 'title' });
});

test('normalizeLanguage and parseAcceptLanguage match HarnessLanguage rules', () => {
  assert.equal(normalizeLanguage('zh-Hans-CN'), HARNESS_LANGUAGE.zhCn);
  assert.equal(normalizeLanguage('zh_TW'), HARNESS_LANGUAGE.zhCn);
  assert.equal(normalizeLanguage('en-US'), HARNESS_LANGUAGE.en);
  assert.equal(normalizeLanguage('system'), null);
  assert.equal(normalizeLanguage('fr-FR'), null);
  assert.equal(normalizeLanguage('  '), null);

  assert.equal(parseAcceptLanguage('en-US;q=0.4, zh-CN;q=0.9'), 'zh-CN');
  assert.equal(parseAcceptLanguage('fr-FR;q=0.8, zh-CN;q=0.8'), 'en');
  assert.equal(parseAcceptLanguage('zh-CN;q=0.8, en-US;q=0.8'), 'zh-CN');
  assert.equal(parseAcceptLanguage('*, system;q=1.0, auto;q=0.9, zh-CN;q=0'), null);
  assert.equal(parseAcceptLanguage('zh-CN;q=1.5, en-US;q=0.5'), 'en');
  assert.equal(parseAcceptLanguage(null), null);
});
