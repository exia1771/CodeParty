import assert from 'node:assert/strict';
import test from 'node:test';
import { SteeringReplies } from '../steering-replies.mjs';

const time = n => new Date(n * 1000).toISOString();
const question = (id, n, extra) => ({ message_id: id, author_kind: 'user', author_agent_id: null,
  created_at: time(n), body: 'synthetic question', ...extra });
const post = (id, n, extra) => ({ entity_kind: 'message', entity_id: id, counts_as_reply: true, created_at: time(n), ...extra });

test('only human text steers trigger checks, with a timeout at a tool boundary', () => {
  const replies = new SteeringReplies();
  for (const extra of [{ author_kind: 'system' }, { author_agent_id: 'peer' }, { body: '  ' }])
    replies.accepted(question('ignore', 1, extra), 1, 0);
  assert.equal(replies.due(60_000), false);
  replies.accepted(question('user', 2, { author_kind: undefined }), 2, 0);
  assert.equal(replies.due(29_999), false);
  replies.tool({ itemId: 'a', phase: 'started' });
  assert.equal(replies.due(30_000), false);
  replies.tool({ itemId: 'a', phase: 'completed' });
  assert.equal(replies.due(30_001), true);
  assert.deepEqual(replies.pending.map(entry => entry.id), ['user']);
});

test('tool completions are counted once and a new user message re-arms a live check', () => {
  const replies = new SteeringReplies();
  replies.accepted(question('first', 1), 1, 0);
  for (const itemId of ['hub', 'a', 'b']) {
    const kind = itemId === 'hub' ? 'hub' : 'shell';
    replies.tool({ itemId, kind, phase: 'started' });
    assert.equal(replies.due(100), false);
    replies.tool({ itemId, kind, phase: 'completed' });
    replies.tool({ itemId, kind, phase: 'completed' });
    assert.equal(replies.due(100), itemId === 'b');
  }
  replies.liveAttempted = true;
  assert.equal(replies.due(60_000), false);
  replies.accepted(question('next', 2), 2, 60_000);
  assert.equal(replies.due(60_001), false);
  assert.equal(replies.due(90_000), true);
});

test('a progress post clears only earlier main-floor questions, threaded replies use their exact target', async () => {
  const replies = new SteeringReplies();
  replies.accepted(question('first', 2), 2);
  replies.accepted(question('thread-a', 3, { parent_message_id: 'root' }), 3);
  replies.accepted(question('last', 6), 6);
  replies.accepted(question('thread-b', 4, { parent_message_id: 'root' }), 4);
  const items = [post('before', 1), post('progress', 5), post('task', 7, { entity_kind: 'task' }),
    post('withdrawal', 8, { entity_kind: 'interaction', counts_as_reply: false }), post('answer', 9)];
  const reads = [];
  const pending = await replies.unanswered({ items }, async id => {
    reads.push(id);
    return id === 'answer' ? { reply_to_message_id: 'thread-a', parent_message_id: 'root' } : {};
  });
  assert.deepEqual(reads, ['progress', 'answer']);
  assert.deepEqual(pending.map(entry => entry.id), ['thread-b', 'last']);
  const binding = { project: { project_id: 'project' }, membershipId: 'member' };
  assert.match(replies.reminder(pending, 'action', binding), /parent_message_id=thread-b、主楼 last/);
  assert.deepEqual(await replies.unanswered({ items: [post('card', 10, { entity_kind: 'interaction' })] }), []);
});
