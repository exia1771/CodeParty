import test from 'node:test';
import assert from 'node:assert/strict';
import { acpPromptProgressKind, startPromptTiming } from '../prompt-timing.mjs';

test('ACP echo, usage, context and empty frames are not E5 progress', () => {
  for (const update of [
    { sessionUpdate: 'usage_update' },
    { sessionUpdate: 'user_message_chunk', content: { type: 'text', text: 'echo' } },
    { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: '' } },
    { sessionUpdate: 'agent_thought_chunk', content: { type: 'text', text: '' } },
    { sessionUpdate: 'plan', entries: [] },
    { sessionUpdate: 'tool_call', toolCallId: '' },
    { sessionUpdate: 'tool_call', toolCallId: 'bad\u0001id' },
  ]) assert.equal(acpPromptProgressKind(update), null, JSON.stringify(update));
});

test('ACP meaningful agent/plan/tool frames are E5 progress', () => {
  assert.equal(acpPromptProgressKind({ sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: 'hello' } }), 'reply');
  assert.equal(acpPromptProgressKind({ sessionUpdate: 'agent_thought_chunk', content: { type: 'text', text: 'think' } }), 'reasoning');
  assert.equal(acpPromptProgressKind({ sessionUpdate: 'plan', entries: [{ content: 'step' }] }), 'plan');
  assert.equal(acpPromptProgressKind({ sessionUpdate: 'tool_call', toolCallId: 'tool-1' }), 'tool');
});

test('prompt timing emits only the first progress and keeps acceptance separate', () => {
  const events = [];
  const timing = startPromptTiming((event, fields) => events.push({ event, ...fields }));
  timing.progress('usage');
  timing.progress('tool');
  timing.progress('reply');
  timing.accept();
  timing.finish('completed');
  assert.deepEqual(events.map(item => item.event), ['native-prompt-first-progress', 'native-prompt-accepted', 'native-prompt-ended']);
  assert.equal(events[0].kind, 'usage', 'caller is responsible for classifying E5 kinds');
  assert.equal(events[2].progressSeen, true);
});
