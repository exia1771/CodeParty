import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { mergeDownloads, proxyRequest, transferProgressView } from '../app/src/lib/program-transfer.ts';

test('measured npm cache progress never invents a total or rate', () => {
  const input = {
    phase: 'downloading', bytes_received: 2048, bytes_per_second: 1024, total_bytes: null,
    metric: 'npm_cache_bytes', observed_at: '2026-11-26T13:00:00Z',
  };
  const view = transferProgressView(input);
  assert.equal(view.total, null);
  assert.equal(view.value, undefined);
  assert.match(view.text, /缓存增量 2\.0 KiB/);
  assert.match(view.text, /估计 1\.0 KiB\/s/);
  assert.doesNotMatch(view.text, /%/);
  assert.match(transferProgressView(null).text, /速度待测/);

  const viewEn = transferProgressView(input, 'en');
  assert.match(viewEn.text, /Cache delta 2\.0 KiB/);
  assert.match(viewEn.text, /est\. 1\.0 KiB\/s/);
  assert.match(transferProgressView(null, 'en').text, /Measuring rate/);
});

test('determinate bar requires a measured nonzero total and clamps the value', () => {
  const base = { phase: 'downloading', bytes_received: 500, bytes_per_second: null, metric: 'bytes', total_bytes: 400 };
  assert.deepEqual([transferProgressView(base).total, transferProgressView(base).value], [400, 400]);
  assert.equal(transferProgressView({ ...base, total_bytes: 0 }).value, undefined);
  assert.equal(transferProgressView({ ...base, bytes_received: NaN }).total, null);
});

test('terminal download receipts cannot be overwritten by stale progress after a refresh', () => {
  const active = { request_id: 'req', integration: 'dsh-acp', source_id: 'npm', state: 'downloading',
    updated_at: '2026-11-26T13:00:01Z' };
  const done = { ...active, state: 'succeeded', file_path: '/tmp/package', updated_at: '2026-11-26T13:00:00Z' };
  assert.deepEqual(mergeDownloads([done], [active]), [done]);
  assert.deepEqual(mergeDownloads([active], [done]), [done]);
});

test('masked proxy credentials are retained by omission, never posted back as a displayed value', () => {
  const previous = { mode: 'proxy', url: 'http://***@local.invalid:8080', editable_url: null, no_proxy: 'localhost' };
  assert.deepEqual(proxyRequest('proxy', '', '127.0.0.1', previous), { mode: 'proxy', no_proxy: '127.0.0.1' });
  assert.deepEqual(proxyRequest('proxy', 'http://new.invalid:8080', '', previous),
    { mode: 'proxy', url: 'http://new.invalid:8080', no_proxy: '' });
  assert.deepEqual(proxyRequest('direct', '', '', previous), { mode: 'direct' });
  assert.deepEqual(proxyRequest('inherit', '', '', previous), { mode: 'inherit' });
  assert.equal(proxyRequest('proxy', '', '', null), null);
  assert.equal(proxyRequest('proxy', 'http://local.invalid\nother', '', previous), null);
});

test('program Proxy address is a visible text field while saved authentication is not filled in', async () => {
  const source = await readFile(new URL('../app/src/tabs/GlobalUpdates.tsx', import.meta.url), 'utf8');
  const dialog = source.slice(source.indexOf('function ProgramProxyDialog('), source.indexOf('function ProgramProgress('));
  assert.match(dialog, /\{t\('代理地址', 'Proxy URL'\)\}<\/span>\s*<input type="text"[^>]*value=\{url\}/);
  assert.doesNotMatch(dialog, /type="password"/);
  assert.match(dialog, /setUrl\(result\.mode === 'proxy' \? result\.editable_url \?\? '' : ''\)/);
  assert.match(dialog, /留空保留已保存地址/);
});
