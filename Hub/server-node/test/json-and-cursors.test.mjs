import assert from 'node:assert/strict';
import crypto from 'node:crypto';
import test from 'node:test';
import {
  DOTNET_MAX_TICKS,
  DOTNET_MIN_TICKS,
  RawJsonNumber,
  canonicalSerialize,
  canonicalSerializeJson,
  encodeCursor,
  encodeDotNetJsonString,
  formatUtcTimestamp,
  hashCanonicalRequest,
  hashCanonicalRequestJson,
  parseExactKeyMap,
  parseExactKeyMapJson,
  parseExactStringMap,
  parseExactStringMapJson,
  parseUtcTimestamp,
  parseUtcTimestampToTicks,
  requireStrictNumber,
  requireStrictObject,
  sortJsonKeys,
  strictParseJson,
  stringifyJsonPreservingRawNumbers,
  tryDecodeCursor,
} from '../src/contracts/json.mjs';
import { BusinessError } from '../src/contracts/errors.mjs';

test('formatUtcTimestamp and parseUtcTimestamp enforce .NET DateTimeOffset range and RFC 3339 rules', () => {
  assert.equal(formatUtcTimestamp(Date.UTC(2026, 10, 30, 16, 0, 1, 250)), '2026-11-30T16:00:01.250Z');
  assert.equal(formatUtcTimestamp(DOTNET_MIN_TICKS), '0001-01-01T00:00:00.000Z');
  assert.equal(formatUtcTimestamp(DOTNET_MAX_TICKS), '9999-12-31T23:59:59.999Z');

  assert.equal(parseUtcTimestamp('2026-11-30T16:00:01.250Z'), Date.UTC(2026, 10, 30, 16, 0, 1, 250));
  assert.equal(parseUtcTimestamp('2026-12-01T00:00:01+08:00'), Date.UTC(2026, 10, 30, 16, 0, 1, 0));
  assert.equal(parseUtcTimestampToTicks('0001-01-01T00:00:00.0000000Z'), 0n);
  assert.equal(parseUtcTimestampToTicks('9999-12-31T23:59:59.9999999Z'), 3_155_378_975_999_999_999n);
  assert.equal(
    parseUtcTimestampToTicks('2026-11-30T16:00:00.1234567Z'),
    63_931_651_200_123_456_7n,
  );

  // Unsupported / invalid forms
  assert.throws(() => parseUtcTimestamp('2026-11-30T16:00:01'), BusinessError); // missing timezone
  assert.throws(() => parseUtcTimestamp('2026-11-30'), BusinessError); // date-only
  assert.throws(() => parseUtcTimestamp('2026-02-30T00:00:00Z'), BusinessError); // invalid calendar date
  assert.throws(() => parseUtcTimestamp('2026-11-30T00:00:00+15:00'), BusinessError); // offset > 14h
  assert.throws(() => parseUtcTimestamp('0001-01-01T00:00:00+08:00'), BusinessError); // underflows 0001-01-01 UTC
  assert.throws(() => formatUtcTimestamp(-62_135_596_800_001), BusinessError); // year 0000
  assert.throws(() => formatUtcTimestamp('invalid-date'), BusinessError);
});

test('canonicalSerialize matches C# CanonicalJson vectors (non-ASCII escaping, HTML chars, ordinal numeric keys)', () => {
  // Exact vectors captured from real C# CanonicalJson.Serialize / HashRequest (.NET 10)
  const csharpVectors = [
    {
      name: 'codex_probe',
      projectId: null,
      contractVersion: '1.0',
      operation: 'messages_send',
      jsInput: { body: '\u4F60\u597D', values: { 2: 'two', 10: 'ten' } },
      rawInput: '{"body":"\\u4F60\\u597D","values":{"2":"two","10":"ten"}}',
      expectedCanonical: '{"body":"\\u4F60\\u597D","values":{"10":"ten","2":"two"}}',
      expectedHash: 'f2d0af9e8f2f65f09d40554efca7b3cc5164f848008a22839ba08a5a2a3ee46c',
    },
    {
      name: 'numeric_keys_html',
      projectId: 'd0c38e8a-b7b9-447c-95c9-44f91b73dae0',
      contractVersion: '1.0',
      operation: 'telemetry.report',
      jsInput: {
        10: 10,
        2: 2,
        '02': 3,
        '-1': -1,
        A: "<tag attr='x'>a&b+c</tag>",
        a: '中文😀',
        arr: [{ 2: 1, 10: 2 }, null, true, false, 0],
      },
      rawInput: '{"10":10,"2":2,"02":3,"-1":-1,"A":"<tag attr=\'x\'>a&b+c</tag>","a":"中文😀","arr":[{"2":1,"10":2},null,true,false,0]}',
      expectedCanonical: '{"-1":-1,"02":3,"10":10,"2":2,"A":"\\u003Ctag attr=\\u0027x\\u0027\\u003Ea\\u0026b\\u002Bc\\u003C/tag\\u003E","a":"\\u4E2D\\u6587\\uD83D\\uDE00","arr":[{"10":2,"2":1},null,true,false,0]}',
      expectedHash: 'ac6d4557bcba58115115545ac2d26632242650ef0c9796e146d72c5007f14248',
    },
    {
      name: 'nested_mixed',
      projectId: '11111111-2222-4333-8444-555555555555',
      contractVersion: '1.0',
      operation: 'runs.finish',
      jsInput: { z: 1, B: 2, a: 3, 0: 4, '00': 5, meta: { k: 'v\n\t"\\\b\f\r' } },
      rawInput: '{"z":1,"B":2,"a":3,"0":4,"00":5,"meta":{"k":"v\\n\\t\\"\\\\\\b\\f\\r"}}',
      expectedCanonical: '{"0":4,"00":5,"B":2,"a":3,"meta":{"k":"v\\n\\t\\u0022\\\\\\b\\f\\r"},"z":1}',
      expectedHash: '0493832c9b300f7b2ebf6d1ccd06e5d6c580855f7b97078139733e274cb5ee17',
    },
  ];

  for (const vec of csharpVectors) {
    assert.equal(canonicalSerialize(vec.jsInput), vec.expectedCanonical, `JS canonical mismatch: ${vec.name}`);
    assert.equal(canonicalSerializeJson(vec.rawInput), vec.expectedCanonical, `Raw canonical mismatch: ${vec.name}`);
    assert.equal(
      hashCanonicalRequest(vec.projectId, vec.contractVersion, vec.operation, vec.jsInput),
      vec.expectedHash,
      `JS HashRequest mismatch: ${vec.name}`,
    );
    assert.equal(
      hashCanonicalRequestJson(vec.projectId, vec.contractVersion, vec.operation, vec.rawInput),
      vec.expectedHash,
      `Raw HashRequest mismatch: ${vec.name}`,
    );
  }

  // sortJsonKeys returns Map preserving UTF-16 ordinal key order for numeric keys too
  const sortedMap = sortJsonKeys({ 2: 'two', 10: 'ten', A: 1 });
  assert.ok(sortedMap instanceof Map);
  assert.deepEqual(Array.from(sortedMap.keys()), ['10', '2', 'A']);

  // Verify JavaScriptEncoder.Default special ASCII characters
  assert.equal(encodeDotNetJsonString('"`<>&\'+\u0000\u000B\u007F\u0080\uFFFF'), '"\\u0022\\u0060\\u003C\\u003E\\u0026\\u0027\\u002B\\u0000\\u000B\\u007F\\u0080\\uFFFF"');
});

test('canonicalSerializeJson preserves decimal / raw number tokens matching C# JsonNode.Parse', () => {
  // Exact C# CanonicalJson.Serialize(JsonNode.Parse(raw)) & HashRequest output
  const rawNumbers = '{"int_zero":0,"neg_zero":-0,"float_one":1.0,"float_frac":1.25,"sci":1e21}';
  assert.equal(
    canonicalSerializeJson(rawNumbers),
    '{"float_frac":1.25,"float_one":1.0,"int_zero":0,"neg_zero":-0,"sci":1e21}',
  );
  assert.equal(
    hashCanonicalRequestJson(null, '1.0', 'telemetry.report', rawNumbers),
    'cbe0ad1ddff8ecf510de51975714cd3fab4c13fe7794383ee61c3968b2a4812e',
  );

  // Explicit RawJsonNumber vs IEEE-754 number boundary (1.0m vs 1.0d in C#)
  assert.equal(
    canonicalSerialize({ amount: new RawJsonNumber('1.0'), qty: new RawJsonNumber('2.50') }),
    '{"amount":1.0,"qty":2.50}',
  );
  assert.equal(canonicalSerialize({ amount: 1.0, qty: 2.5 }), '{"amount":1,"qty":2.5}');
});

test('stringifyJsonPreservingRawNumbers keeps native mapping semantics and exact Int64 tokens', () => {
  // JSON.parse creates an own `__proto__` data property; the writer must preserve both keys.
  const ordinary = JSON.parse('{"__proto__":7,"plain":1,"nested":{"__proto__":{"x":1},"ok":true}}');
  assert.equal(
    stringifyJsonPreservingRawNumbers(ordinary),
    '{"__proto__":7,"plain":1,"nested":{"__proto__":{"x":1},"ok":true}}',
  );
  assert.equal(stringifyJsonPreservingRawNumbers({ skip: undefined, keep: null }), '{"keep":null}');
  assert.equal(
    stringifyJsonPreservingRawNumbers({
      big: new RawJsonNumber('9007199254740993'),
      text: 'x',
      list: [new RawJsonNumber('1.0')],
    }),
    '{"big":9007199254740993,"text":"x","list":[1.0]}',
  );
  // RawJsonNumber.toJSON uses JSON.rawJSON, so plain native stringify is exact as well.
  assert.equal(
    JSON.stringify({ big: new RawJsonNumber('9007199254740993') }),
    '{"big":9007199254740993}',
  );
});

test('encodeCursor and tryDecodeCursor match C# CursorCodec vectors and .NET DateTimeOffset range', () => {
  const id1 = 'a1b2c3d4-e5f6-4789-abcd-0123456789ef';
  const br1 = '11111111-2222-4333-8444-555555555555';

  // Exact C#-produced cursor vectors
  const cMin = 'MDphMWIyYzNkNC1lNWY2LTQ3ODktYWJjZC0wMTIzNDU2Nzg5ZWY';
  const cMax = 'MzE1NTM3ODk3NTk5OTk5MDAwMDphMWIyYzNkNC1lNWY2LTQ3ODktYWJjZC0wMTIzNDU2Nzg5ZWY6MTExMTExMTEtMjIyMi00MzMzLTg0NDQtNTU1NTU1NTU1NTU1';
  const cSample = 'NjM5MzE2NTEyMDAxMjMwMDAwOmExYjJjM2Q0LWU1ZjYtNDc4OS1hYmNkLTAxMjM0NTY3ODllZjoxMTExMTExMS0yMjIyLTQzMzMtODQ0NC01NTU1NTU1NTU1NTU';
  const cOffset = 'NjM5MzE2NTEyMDA5OTkwMDAwOmExYjJjM2Q0LWU1ZjYtNDc4OS1hYmNkLTAxMjM0NTY3ODllZg';

  assert.equal(encodeCursor(DOTNET_MIN_TICKS, id1), cMin);
  assert.equal(encodeCursor('0001-01-01T00:00:00.000Z', id1), cMin);
  assert.equal(encodeCursor(DOTNET_MAX_TICKS, id1, br1), cMax);
  assert.equal(encodeCursor('2026-11-30T16:00:00.1234567Z', id1, br1), cSample);
  assert.equal(encodeCursor('2026-12-01T00:00:00.999+08:00', id1), cOffset);

  assert.deepEqual(tryDecodeCursor(cMin), {
    ticks: 0n,
    createdAtMs: -62_135_596_800_000,
    utcTimestamp: '0001-01-01T00:00:00.000Z',
    id: id1,
    branchId: null,
  });
  assert.deepEqual(tryDecodeCursor(cMax), {
    ticks: 3_155_378_975_999_990_000n,
    createdAtMs: 253_402_300_799_999,
    utcTimestamp: '9999-12-31T23:59:59.999Z',
    id: id1,
    branchId: br1,
  });

  // Sub-millisecond ticks are valid when decoded (C# DateTimeOffset permits exact ticks)
  const subMsCursor = Buffer.from(`12345:${id1}`, 'utf8').toString('base64url');
  assert.equal(tryDecodeCursor(subMsCursor)?.ticks, 12_345n);

  // Standard Base64 (with padding) is accepted matching Convert.FromBase64String
  const stdBase64 = Buffer.from(`10000:${id1}`, 'utf8').toString('base64');
  assert.equal(tryDecodeCursor(stdBase64)?.ticks, 10_000n);

  // Out-of-range DateTimeOffset ticks must be rejected (not merely JS safe integer bounds)
  assert.throws(() => encodeCursor(-1n, id1), BusinessError);
  assert.throws(() => encodeCursor(DOTNET_MAX_TICKS + 1n, id1), BusinessError);
  assert.throws(() => encodeCursor(-62_135_596_800_001, id1), BusinessError);
  assert.throws(() => encodeCursor(253_402_300_800_000, id1), BusinessError);

  const aboveMaxTicksCursor = Buffer.from(`${(DOTNET_MAX_TICKS + 1n).toString()}:${id1}`, 'utf8').toString('base64url');
  const negativeTicksCursor = Buffer.from(`-1:${id1}`, 'utf8').toString('base64url');
  assert.equal(tryDecodeCursor(aboveMaxTicksCursor), null);
  assert.equal(tryDecodeCursor(negativeTicksCursor), null);
  assert.equal(tryDecodeCursor('A'), null); // invalid Base64 length % 4 === 1
  assert.equal(tryDecodeCursor('   '), null);
});

test('strict JSON and ExactKeyMap / ExactStringMap enforce duplicate-key and wire constraints', () => {
  assert.deepEqual(strictParseJson('{"ok":true}'), { ok: true });
  assert.throws(() => strictParseJson(''), BusinessError);
  assert.throws(() => strictParseJson('{"a":1,}'), BusinessError);
  assert.throws(() => strictParseJson('{"a":1,"a":2}', { rejectDuplicateKeys: true }), BusinessError);

  assert.equal(requireStrictNumber(42, 'limit', { integer: true, min: 1, max: 100 }), 42);
  assert.throws(() => requireStrictNumber('42', 'limit'), BusinessError);
  assert.throws(() => requireStrictNumber(true, 'limit'), BusinessError);
  assert.throws(() => requireStrictNumber(1.5, 'limit', { integer: true }), BusinessError);
  assert.throws(() => requireStrictNumber(101, 'limit', { max: 100 }), BusinessError);

  const allowed = new Set(['project_id', 'body']);
  assert.deepEqual(requireStrictObject({ project_id: 'x' }, allowed, 'payload'), { project_id: 'x' });
  assert.throws(() => requireStrictObject({ project_id: 'x', extra: 1 }, allowed, 'payload'), /Unknown property 'extra'/);

  // Raw JSON ExactKeyMap & ExactStringMap reject duplicate keys matching C# JsonConverters
  assert.throws(() => parseExactKeyMapJson('{"Foo":1,"Foo":2}', 'models'), /Duplicate JSON property/);
  assert.throws(() => parseExactStringMapJson('{"KEY":"a","KEY":"b"}', 'env'), /Duplicate JSON property/);

  const rawKeyMap = parseExactKeyMapJson('{"Foo":1,"foo":2,"__proto__":"ok","constructor":true}', 'models');
  assert.equal(rawKeyMap.Foo, 1);
  assert.equal(rawKeyMap.foo, 2);
  assert.equal(Object.getOwnPropertyDescriptor(rawKeyMap, '__proto__')?.value, 'ok');
  assert.equal(rawKeyMap.constructor, true);

  const rawStrMap = parseExactStringMapJson('{"OPENAI_BASE":"https://example.invalid","EMPTY":""}', 'env');
  assert.equal(rawStrMap.OPENAI_BASE, 'https://example.invalid');
  assert.equal(rawStrMap.EMPTY, '');

  assert.throws(() => parseExactKeyMap({ empty: null }, 'models'), BusinessError);
  assert.throws(() => parseExactStringMap({ COUNT: 123 }, 'env'), BusinessError);
  assert.throws(() => parseExactStringMapJson('{"k":"' + 'x'.repeat(4097) + '"}', 'env'), BusinessError);

  // Verify hash helper ignores property insertion differences on canonical envelope
  const h1 = hashCanonicalRequest(null, '1.0', 'ping', { b: 2, a: 1 });
  const h2 = hashCanonicalRequest(null, '1.0', 'ping', { a: 1, b: 2 });
  assert.equal(h1, h2);
  assert.equal(h1, crypto.createHash('sha256').update('{"contract_version":"1.0","operation":"ping","payload":{"a":1,"b":2},"project_id":null}', 'utf8').digest('hex'));
});
