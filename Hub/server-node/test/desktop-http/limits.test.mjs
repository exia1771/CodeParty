import assert from 'node:assert/strict';
import http from 'node:http';
import test from 'node:test';

import { createSyntheticDesktopHttpHarness, desktopFetch } from './harness.mjs';

const VALID_BODY = JSON.stringify({ method: 'GetProjectsAsync(System.Boolean)', arguments: [true] });

async function withHarness(options, run) {
  const harness = createSyntheticDesktopHttpHarness(options);
  const baseUrl = await harness.start();
  try {
    return await run(harness, baseUrl);
  } finally {
    await harness.close();
  }
}

function rawRequest(baseUrl, { bodyChunks = [], abortAfterMs = null } = {}) {
  const url = new URL('/desktop/v1/rpc/queries', baseUrl);
  return new Promise((resolve) => {
    let settled = false;
    const finish = (value) => {
      if (settled) return;
      settled = true;
      resolve(value);
    };
    const request = http.request(
      {
        hostname: url.hostname,
        port: url.port,
        path: url.pathname,
        method: 'POST',
        headers: {
          'X-HarnessHub-Desktop-Version': '1',
          'Content-Type': 'application/json',
          'Transfer-Encoding': 'chunked',
        },
      },
      (response) => {
        const chunks = [];
        response.on('data', (chunk) => chunks.push(chunk));
        response.on('end', () => finish({
          status: response.statusCode,
          headers: response.headers,
          text: Buffer.concat(chunks).toString('utf8'),
          error: null,
        }));
      },
    );
    request.on('error', (error) => finish({ status: null, headers: null, text: '', error }));
    request.on('close', () => finish({ status: null, headers: null, text: '', error: new Error('closed without response') }));
    for (const chunk of bodyChunks) request.write(chunk);
    if (abortAfterMs !== null) {
      setTimeout(() => request.destroy(), abortAfterMs);
    } else {
      request.end();
    }
  });
}

test('a real chunked request over the limit returns 413 and does not dispatch', async () => {
  await withHarness({ maxBodyBytes: 128 }, async (harness, baseUrl) => {
    const result = await rawRequest(baseUrl, {
      bodyChunks: [Buffer.from('{"method":"GetProjectsAsync(System.Boolean)","arguments":[true],"padding":"'), Buffer.alloc(200, 0x78)],
    });

    assert.equal(result.status, 413, result.error?.message);
    const body = JSON.parse(result.text);
    assert.equal(body.error.code, 'PAYLOAD_TOO_LARGE');
    assert.equal(body.error.details.limit_bytes, 128);
    assert.equal(result.headers['x-request-id'].startsWith('req-'), true);
    assert.equal(harness.calls.length, 0);

    // The server remains usable after rejecting the unread chunked stream.
    const valid = await desktopFetch(baseUrl, '/desktop/v1/rpc/queries', {
      method: 'POST',
      body: VALID_BODY,
    });
    assert.equal(valid.response.status, 200);
    assert.equal(valid.json.include_task_conversations, true);
  });
});

test('a client abort during body upload never starts the handler and leaves the server usable', async () => {
  await withHarness({}, async (harness, baseUrl) => {
    const aborted = await rawRequest(baseUrl, {
      bodyChunks: [Buffer.from('{"method":"GetProjectsAsync(System.Boolean)","arguments":[')],
      abortAfterMs: 20,
    });
    assert.notEqual(aborted.status, 200);
    for (let index = 0; index < 20 && harness.calls.length === 0; index += 1) {
      await new Promise((resolve) => setTimeout(resolve, 10));
    }
    assert.equal(harness.calls.length, 0);

    const valid = await desktopFetch(baseUrl, '/desktop/v1/rpc/queries', {
      method: 'POST',
      body: VALID_BODY,
    });
    assert.equal(valid.response.status, 200);
    assert.equal(harness.calls.length, 1);
  });
});
