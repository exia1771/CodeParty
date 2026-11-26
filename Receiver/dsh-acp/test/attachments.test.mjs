import test from 'node:test';
import assert from 'node:assert/strict';
import { acceptsImageCapability } from '../src/native/runtime.mjs';

test('ACP image capability is strict: false and absent are unsupported, an object is supported', () => {
  assert.equal(acceptsImageCapability(true), true);
  assert.equal(acceptsImageCapability({}), true);
  assert.equal(acceptsImageCapability({ any: 'future-field' }), true);
  assert.equal(acceptsImageCapability(false), false);
  assert.equal(acceptsImageCapability(null), false);
  assert.equal(acceptsImageCapability(undefined), false);
  assert.equal(acceptsImageCapability('image'), false);
  assert.equal(acceptsImageCapability([]), false);
});
