import assert from 'node:assert/strict';
import test from 'node:test';

import { readRequestBody } from '../../src/desktop/http/index.mjs';

function streamRequest(chunks, headers = {}) {
  return {
    headers,
    async *[Symbol.asyncIterator]() {
      for (const chunk of chunks) yield chunk;
    },
  };
}

test('declared Content-Length is rejected before reading', async () => {
  let read = false;
  const request = {
    headers: { 'content-length': '129' },
    async *[Symbol.asyncIterator]() {
      read = true;
      yield Buffer.from('x');
    },
  };
  await assert.rejects(readRequestBody(request, 128), (error) => {
    assert.equal(error.code, 'PAYLOAD_TOO_LARGE');
    assert.deepEqual(error.details, { limit_bytes: 128 });
    return true;
  });
  assert.equal(read, false);
});

test('chunked bodies are counted and fail as soon as the limit is crossed', async () => {
  await assert.rejects(
    readRequestBody(streamRequest([Buffer.alloc(60), Buffer.alloc(60), Buffer.alloc(60)]), 128),
    (error) => error.code === 'PAYLOAD_TOO_LARGE',
  );
  const exact = await readRequestBody(streamRequest([Buffer.alloc(64), Buffer.alloc(64)]), 128);
  assert.equal(exact.length, 128);
});

test('invalid Content-Length is a validation error', async () => {
  await assert.rejects(
    readRequestBody(streamRequest([], { 'content-length': 'twelve' }), 128),
    (error) => error.code === 'VALIDATION_ERROR',
  );
});
