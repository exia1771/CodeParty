import assert from 'node:assert/strict';
import { createServer } from 'node:http';
import test from 'node:test';
import { HubClient } from '../hub/http.mjs';
import { loadMessage } from '../hub/messages.mjs';
import { builtinExtensionsEnabled, detectWebSkill } from '../web-skill.mjs';

const id = n => '00000000-0000-4000-8000-' + String(n).padStart(12, '0');

async function withHub(t, handler) {
  const server = createServer(handler);
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  t.after(() => new Promise(resolve => server.close(resolve)));
  return `http://127.0.0.1:${server.address().port}`;
}

test('new Hub: meta and message detail send the builtin-extension header and return author_kind', async t => {
  const seen = [];
  const url = await withHub(t, async (req, res) => {
    seen.push({ url: req.url, header: req.headers['x-harnesshub-builtin-extensions'] });
    let body;
    if (req.url === '/api/v1/meta') body = { data: { contract_version: '1.0', entries: { builtin_extension_mentions: true } } };
    else body = { data: { message_id: id(10), author_agent_id: null, author_kind: 'user', body: '请把 ./site 发布为网页作品' } };
    res.writeHead(200, { 'content-type': 'application/json' }).end(JSON.stringify(body));
  });
  const hub = new HubClient({ baseUrl: url, token: 'synthetic' });
  const meta = await hub.meta();
  assert.equal(meta.entries.builtin_extension_mentions, true);
  assert.equal(builtinExtensionsEnabled(meta.entries), true);
  const message = await loadMessage(hub, id(1), id(10), { signal: AbortSignal.timeout(5000) });
  assert.equal(message.author_kind, 'user');
  assert.deepEqual(seen.map(item => item.header), ['1', '1']);
  assert.equal(detectWebSkill(message).actions.includes('web.publish'), true);
});

test('old Hub: missing author_kind is delivered normally but never activates the skill', async t => {
  const seen = [];
  const url = await withHub(t, async (req, res) => {
    seen.push(req.headers['x-harnesshub-builtin-extensions']);
    const body = req.url === '/api/v1/meta'
      ? { data: { contract_version: '1.0', entries: {} } }
      : { data: { message_id: id(10), author_agent_id: null, body: '请把 ./site 发布为网页作品' } };
    res.writeHead(200, { 'content-type': 'application/json' }).end(JSON.stringify(body));
  });
  const hub = new HubClient({ baseUrl: url, token: 'synthetic' });
  const meta = await hub.meta();
  assert.equal(meta.entries.builtin_extension_mentions, undefined);
  assert.equal(builtinExtensionsEnabled(meta.entries), false);
  const message = await loadMessage(hub, id(1), id(10));
  assert.equal(message.author_kind, undefined);
  assert.equal(detectWebSkill(message), null);
  assert.deepEqual(seen, ['1', '1']);
});
