import { test } from 'node:test';
import assert from 'node:assert/strict';
import { msg, runWithLang } from '../../common/locale.mjs';
import { balanceMeters, fetchDeepSeekBalance, plainDecimal } from '../src/quotas.mjs';

const response = (body, status = 200) => new Response(JSON.stringify(body), { status,
  headers: { 'Content-Type': 'application/json' } });

test('provider decimals become the Hub plain grammar or are rejected', () => {
  assert.equal(plainDecimal('110.00'), '110');
  assert.equal(plainDecimal('-0.005'), '-0.005');
  assert.equal(plainDecimal('1.2e3'), '1200');
  assert.equal(plainDecimal('1.2e-3'), '0.0012');
  assert.equal(plainDecimal('.5'), '0.5');
  assert.equal(plainDecimal('00012.5000'), '12.5');
  assert.equal(plainDecimal('abc'), null);
  assert.equal(plainDecimal('1e30'), null);
  assert.equal(plainDecimal(null), null);
});

test('wallet balances map to one reported currency meter per currency', async () => {
  const meters = await fetchDeepSeekBalance({ url: 'https://synthetic.invalid/user/balance', apiKey: 'fixed-key',
    fetchImpl: async () => response({ is_available: true, balance_infos: [
      { currency: 'CNY', total_balance: '12.50', granted_balance: '2.00', topped_up_balance: '10.50' },
      { currency: 'USD', total_balance: '3' },
      { currency: 'CNY', total_balance: '99' },
    ] }) });
  assert.deepEqual(meters, [
    { id: 'balance_cny', label: msg('余额 · CNY', 'Balance · CNY'), label_key: 'balance', label_subject: 'CNY', kind: 'balance', unit: 'currency', currency: 'CNY', remaining: '12.5', quality: 'reported' },
    { id: 'balance_usd', label: msg('余额 · USD', 'Balance · USD'), label_key: 'balance', label_subject: 'USD', kind: 'balance', unit: 'currency', currency: 'USD', remaining: '3', quality: 'reported' },
  ]);
  const enSingle = runWithLang('en', () => balanceMeters({ is_available: true, balance_infos: [{ currency: 'CNY', total_balance: '12.50' }] }));
  assert.equal(enSingle[0].label, 'Balance');
});

test('an unusable wallet list is a refresh failure, never an empty "no quota"', () => {
  assert.throws(() => balanceMeters({ balance_infos: [{ currency: 'CNY', total_balance: 'not-a-number' }] }), { code: 'unavailable' });
  assert.deepEqual(balanceMeters({ balance_infos: [] }), []);
});

test('balance failures carry only fixed quota codes', async () => {
  for (const [status, code] of [[401, 'unauthorized'], [403, 'unauthorized'], [429, 'rate_limited'], [404, 'unsupported'], [500, 'unavailable']]) {
    await assert.rejects(fetchDeepSeekBalance({ url: 'https://synthetic.invalid/user/balance', apiKey: 'fixed-key',
      fetchImpl: async () => response({ secret: 'NATIVE-BODY' }, status) }), error => error.code === code && !error.message.includes('NATIVE-BODY'));
  }
  await assert.rejects(fetchDeepSeekBalance({ url: 'https://synthetic.invalid/user/balance', apiKey: '',
    fetchImpl: async () => assert.fail() }), error => error.code === 'unsupported');
});
