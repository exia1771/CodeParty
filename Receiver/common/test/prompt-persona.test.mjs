import { test } from 'node:test';
import assert from 'node:assert/strict';
import { Connector } from '../connector.mjs';

const rolePrompt = '  Synthetic role instructions.\nKeep this line verbatim.  ';
const extraPrompt = '\nSynthetic friend-only guidance.\n';
const persona = () => ({ role: { key: 'developer', display_name: 'Developer', version: 7, prompt: rolePrompt },
  preferences: extraPrompt, agentVersion: 12 });
const newRoute = () => ({ threadId: 'synthetic-thread', binding: {
  project: { project_id: 'test-project' }, membershipId: 'test-membership', agentId: 'test-friend',
  connectorId: 'test-connector', workspace: { branch_id: 'test-branch', generation: 1 }, persona: persona(),
} });

function fixture() {
  const connector = Object.assign(Object.create(Connector.prototype), { personaSeen: new Map(),
    current(route) { return this.activeRoute === route; } });
  const route = connector.activeRoute = newRoute();
  const prepare = (options = {}, target = route) => connector.preparePersonaInput(target, 'Synthetic source', options);
  const record = (input, target = route) => connector.recordPersonaSeen(target, input.receipt);
  return { connector, route, prepare, record };
}

test('role and extra prompt are delivered verbatim once and unchanged inputs carry only a compact version reference', () => {
  const { connector, route, prepare, record } = fixture();
  const first = prepare();
  assert.ok(first.text.includes(rolePrompt));
  assert.ok(first.text.includes(extraPrompt));
  assert.doesNotMatch(first.text, /已更新/);
  assert.equal(connector.personaSeen.size, 0, 'preparing an input is not a delivery receipt');
  assert.ok(prepare().text.includes(rolePrompt), 'an unconfirmed input cannot suppress the next full prompt');
  record(first);

  route.binding.persona.agentVersion += 1; // An unrelated edit of the friend profile.
  const next = prepare();
  assert.match(next.text, /Developer.*版本 7/);
  assert.match(next.text, /participation_context/);
  assert.ok(!next.text.includes(rolePrompt) && !next.text.includes(extraPrompt));
  record(next);
  assert.equal(prepare({ reference: false }).text, 'Synthetic source', 'same-action follow-up needs no unchanged persona');

  for (const state of [first.receipt, [...connector.personaSeen.values()]]) {
    const serialized = JSON.stringify(state);
    assert.ok(!serialized.includes('Synthetic role instructions.') && !serialized.includes('Synthetic friend-only guidance.'));
  }
});

test('real content, role version, and clearing either or both settings are detected even without a profile version bump', () => {
  const { route, prepare, record } = fixture();
  record(prepare());
  route.binding.persona.role.prompt += '\n'; // Same role version, exact content changed.
  let next = prepare();
  assert.ok(next.text.includes(route.binding.persona.role.prompt));
  assert.match(next.text, /角色提示词已更新/);
  assert.doesNotMatch(next.text, /补充已更新/);
  record(next);

  route.binding.persona.role.version++;
  next = prepare();
  assert.match(next.text, /角色提示词已更新/);
  record(next);

  route.binding.persona.preferences = 'New synthetic supplement.';
  next = prepare();
  assert.match(next.text, /补充已更新/);
  assert.ok(next.text.includes(route.binding.persona.preferences));
  assert.doesNotMatch(next.text, /角色提示词已更新/);
  record(next);

  route.binding.persona.role = null;
  next = prepare();
  assert.match(next.text, /已清除旧角色提示词/);
  assert.ok(next.text.includes(route.binding.persona.preferences));
  record(next);

  route.binding.persona.preferences = null;
  next = prepare({ reference: false });
  assert.match(next.text, /角色.*补充.*为空.*已清除/);
  record(next);
  assert.equal(prepare().text, 'Synthetic source');
});

test('a new thread, generation or membership cannot inherit a deduplication receipt', () => {
  const { connector, route, prepare, record } = fixture();
  const first = prepare();
  record(first);
  record(prepare());
  record(prepare());
  route.threadId = 'synthetic-new-thread';
  assert.ok(prepare().text.includes(rolePrompt));
  record(prepare());
  route.binding.workspace.generation++;
  assert.ok(prepare().text.includes(rolePrompt));
  const newGeneration = prepare();
  record(newGeneration);
  route.binding.membershipId = 'replacement-membership';
  assert.ok(prepare().text.includes(rolePrompt));

  const replacement = connector.activeRoute = newRoute();
  const replacementInput = prepare({}, replacement);
  record(first); // The removed route is no longer current.
  record(replacementInput, replacement);
  assert.equal(connector.personaSeen.get(replacement.threadId).sequence, replacementInput.receipt.sequence);
  assert.ok(!prepare({}, replacement).text.includes(rolePrompt));
});

test('observed native compaction invalidates both context receipts and cannot be undone by a late old completion', () => {
  const { connector, route, prepare, record } = fixture();
  record(prepare());
  const inFlight = prepare();
  route.memoryContextThread = route.threadId;
  route.memoryContextSignature = 'synthetic-signature';
  connector.invalidatePromptContext(route);
  record(inFlight);
  assert.equal(route.memoryContextThread, null);
  assert.equal(route.memoryContextSignature, null);
  assert.equal(connector.personaSeen.get(route.threadId).invalidated, true);
  const after = prepare({ reference: false });
  assert.ok(after.text.includes(rolePrompt));
  assert.ok(after.text.includes(extraPrompt));
  record(after);
  assert.equal(prepare({ reference: false }).text, 'Synthetic source');
  assert.ok(prepare({ force: true, reference: false }).text.includes(rolePrompt), 'native recovery reasserts the full persona');
});

test('an accepted steer carries the latest changed persona and an older main-turn receipt cannot overwrite it', () => {
  const { connector, route, prepare, record } = fixture();
  const main = prepare();
  route.personaInFlight = main.receipt;
  assert.equal(prepare({ reference: false, considerPending: true }).text, 'Synthetic source',
    'an unchanged steering input need not resend the persona already included in its active native turn');
  route.binding.persona.role = { ...route.binding.persona.role, version: 8, prompt: 'Synthetic changed role.' };
  const steer = prepare({ reference: false, considerPending: true });
  assert.match(steer.text, /角色提示词已更新/);
  assert.ok(steer.text.includes(route.binding.persona.role.prompt));
  record(steer);
  record(main);
  assert.equal(connector.personaSeen.get(route.threadId).sequence, steer.receipt.sequence);
  assert.match(prepare().text, /Developer.*版本 8/);
  assert.equal(prepare({ reference: false }).text, 'Synthetic source');
});

test('a role edit during native execution is not mistaken for the setting actually submitted', () => {
  const { route, prepare, record } = fixture();
  const sent = prepare();
  route.binding.persona = { role: null, preferences: null, agentVersion: 13 };
  record(sent);
  const clear = prepare();
  assert.match(clear.text, /角色.*补充.*为空.*已清除/);
  record(clear);
  assert.equal(prepare().text, 'Synthetic source');
});

test('first known-empty settings clear any previous context after a Receiver restart, but are not repeated', () => {
  const { route, prepare, record } = fixture();
  route.binding.persona = { role: null, preferences: null, agentVersion: 13 };
  const first = prepare();
  assert.match(first.text, /角色.*补充.*为空.*已清除/);
  record(first);
  assert.equal(prepare().text, 'Synthetic source');
  route.binding.persona = undefined;
  route.threadId = 'legacy-thread-with-no-persona';
  assert.equal(prepare().text, 'Synthetic source');
});

test('a full refresh clears a missing role or supplement even when the other setting is still present', () => {
  const { connector, route, prepare, record } = fixture();
  // No prior receipt survives a Receiver restart, but the native thread may
  // still contain the removed role even though the supplement remains active.
  route.binding.persona.role = null;
  const first = prepare();
  assert.match(first.text, /已清除旧角色提示词/);
  assert.doesNotMatch(first.text, /角色提示词已更新/, 'a first authoritative snapshot is not evidence of a new profile edit');
  assert.ok(first.text.includes(extraPrompt));
  record(first);
  assert.doesNotMatch(prepare().text, /已清除旧角色提示词/);
  connector.invalidatePromptContext(route);
  const refreshed = prepare({ reference: false });
  assert.match(refreshed.text, /已清除旧角色提示词/);
  assert.ok(refreshed.text.includes(extraPrompt));

  route.binding.persona = { ...persona(), preferences: null };
  route.threadId = 'resumed-without-supplement';
  const other = prepare();
  assert.ok(other.text.includes(rolePrompt));
  assert.match(other.text, /已清除旧补充提示词/);
  assert.doesNotMatch(other.text, /补充已更新/);
  record(other);
  assert.doesNotMatch(prepare().text, /已清除旧补充提示词/);
});
