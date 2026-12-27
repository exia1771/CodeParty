import { test } from 'node:test';
import assert from 'node:assert/strict';
import { Connector } from '../connector.mjs';

const rolePrompt = '  Synthetic role instructions.\nKeep this line verbatim.  ';
const extraPrompt = '\nSynthetic friend-only guidance.\n';
const persona = () => ({ role: { key: 'developer', display_name: 'Developer', version: 7, prompt: rolePrompt },
  preferences: extraPrompt, agentVersion: 12 });
const newRoute = () => ({ threadId: 'synthetic-thread', threadResumed: null, binding: {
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

test('new session injects copied role prompt and extra prompt once; unchanged subsequent turns reference only supplement', () => {
  const { connector, route, prepare, record } = fixture();
  const first = prepare();
  assert.ok(first.text.includes(rolePrompt));
  assert.ok(first.text.includes(extraPrompt));
  assert.doesNotMatch(first.text, /已更新|已清除/);
  assert.equal(connector.personaSeen.size, 0, 'preparing an input is not a delivery receipt');
  assert.ok(prepare().text.includes(rolePrompt), 'an unconfirmed input cannot suppress the next full prompt');
  record(first);

  route.binding.persona.agentVersion += 1; // An unrelated edit of the friend profile.
  const next = prepare();
  assert.doesNotMatch(next.text, /Developer|版本 7/, 'role prompt is injected only on new session creation');
  assert.match(next.text, /Hub 补充沿用当前版本/);
  assert.match(next.text, /participation_context/);
  assert.ok(!next.text.includes(rolePrompt) && !next.text.includes(extraPrompt));
  record(next);
  assert.equal(prepare({ reference: false }).text, 'Synthetic source', 'same-action follow-up needs no unchanged persona');

  // When there is no extra prompt, the first authoritative snapshot still preserves
  // supplement clear semantics (without mentioning role), and subsequent turns stay quiet.
  route.binding.persona = { role: { key: 'developer', display_name: 'Developer', version: 7, prompt: rolePrompt },
    preferences: '', agentVersion: 13 };
  route.threadId = 'role-only-new-session';
  const roleOnlyFirst = prepare();
  assert.ok(roleOnlyFirst.text.includes(rolePrompt));
  assert.match(roleOnlyFirst.text, /已清除旧补充提示词/);
  assert.doesNotMatch(roleOnlyFirst.text, /旧角色提示词|补充已更新/);
  record(roleOnlyFirst);
  assert.equal(prepare().text, 'Synthetic source', 'existing role-only session needs no repeated role text or reference');

  for (const state of [first.receipt, [...connector.personaSeen.values()]]) {
    const serialized = JSON.stringify(state);
    assert.ok(!serialized.includes('Synthetic role instructions.') && !serialized.includes('Synthetic friend-only guidance.'));
  }
});

test('existing sessions ignore later role assignment, edits, or clearing while still tracking friend supplement changes', () => {
  const { route, prepare, record } = fixture();
  // Session starts before any role or supplement is assigned.
  route.binding.persona = { role: null, preferences: '', agentVersion: 1 };
  const initial = prepare();
  assert.match(initial.text, /已清除旧补充提示词/);
  assert.doesNotMatch(initial.text, /旧角色提示词|角色提示词/);
  record(initial);

  // Assigning a role later must not back-inject into the existing session.
  route.binding.persona = { role: { key: 'custom-1', display_name: 'Reviewer', version: 1, prompt: 'Assigned later role.' },
    preferences: '', agentVersion: 2 };
  let next = prepare();
  assert.equal(next.text, 'Synthetic source', 'existing session must not receive newly assigned role');
  record(next);

  // Changing or clearing the role also leaves the existing session untouched.
  route.binding.persona = { role: { key: 'custom-2', display_name: 'Architect', version: 2, prompt: 'Switched role.' },
    preferences: 'New synthetic supplement.', agentVersion: 3 };
  next = prepare();
  assert.match(next.text, /补充已更新/);
  assert.ok(next.text.includes('New synthetic supplement.'));
  assert.ok(!next.text.includes('Switched role.'));
  assert.doesNotMatch(next.text, /角色提示词/);
  record(next);

  route.binding.persona = { role: null, preferences: null, agentVersion: 4 };
  next = prepare({ reference: false });
  assert.match(next.text, /已清除旧补充提示词/);
  assert.doesNotMatch(next.text, /旧角色提示词|角色提示词/);
  record(next);
  assert.equal(prepare().text, 'Synthetic source');
});

test('a new thread, generation or membership injects the copied role prompt fresh', () => {
  const { connector, route, prepare, record } = fixture();
  const first = prepare();
  record(first);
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

test('resumed existing sessions never back-inject a role prompt after restart', () => {
  const { route, prepare, record } = fixture();
  // Simulate Receiver restarting and resuming an existing native thread after a role was assigned.
  route.threadResumed = route.threadId;
  route.binding.persona = { role: { key: 'custom-1', display_name: 'Reviewer', version: 1, prompt: rolePrompt },
    preferences: '', agentVersion: 14 };
  const afterRestart = prepare();
  assert.ok(!afterRestart.text.includes(rolePrompt), 'resumed existing session must not inject a newly assigned role');
  assert.match(afterRestart.text, /已清除旧补充提示词/, 'resumed session still clears any pre-restart supplement once');
  assert.doesNotMatch(afterRestart.text, /旧角色提示词/);
  record(afterRestart);
  assert.equal(prepare().text, 'Synthetic source', 'clear notice is not repeated after confirmation');

  // Resumed session with an active supplement reasserts only the supplement, not the role.
  route.threadId = 'resumed-with-supplement';
  route.threadResumed = route.threadId;
  route.binding.persona = persona();
  const resumedWithExtra = prepare();
  assert.ok(!resumedWithExtra.text.includes(rolePrompt));
  assert.ok(resumedWithExtra.text.includes(extraPrompt));
});

test('observed native compaction invalidates supplement and memory receipts without re-injecting role into existing sessions', () => {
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
  assert.ok(!after.text.includes(rolePrompt), 'compaction on an existing session must not re-inject role prompt');
  assert.ok(after.text.includes(extraPrompt), 'compaction still reasserts friend supplement');
  record(after);
  assert.equal(prepare({ reference: false }).text, 'Synthetic source');
  const recovered = prepare({ force: true, reference: false });
  assert.ok(!recovered.text.includes(rolePrompt));
  assert.ok(recovered.text.includes(extraPrompt), 'native recovery reasserts friend supplement');
});

test('compaction during the first in-flight turn marks the session started so a changed role is not injected on turn two', () => {
  const { connector, route, prepare, record } = fixture();
  const main = prepare();
  route.personaInFlight = main.receipt;
  connector.invalidatePromptContext(route);
  route.binding.persona = { role: { key: 'custom-2', display_name: 'Other', version: 2, prompt: 'Later role.' },
    preferences: extraPrompt, agentVersion: 15 };
  record(main);
  const follow = prepare({ reference: false });
  assert.ok(!follow.text.includes('Later role.'));
  assert.ok(follow.text.includes(extraPrompt));
});

test('an accepted steer carries changed supplement only and never back-injects a changed role', () => {
  const { connector, route, prepare, record } = fixture();
  const main = prepare();
  route.personaInFlight = main.receipt;
  assert.equal(prepare({ reference: false, considerPending: true }).text, 'Synthetic source',
    'an unchanged steering input need not resend the persona already included in its active native turn');
  route.binding.persona.role = { ...route.binding.persona.role, version: 8, prompt: 'Synthetic changed role.' };
  assert.equal(prepare({ reference: false, considerPending: true }).text, 'Synthetic source',
    'a role change during an active turn must not be injected via steer');
  route.binding.persona.preferences = 'Updated steer supplement.';
  const steer = prepare({ reference: false, considerPending: true });
  assert.match(steer.text, /补充已更新/);
  assert.ok(steer.text.includes('Updated steer supplement.'));
  assert.ok(!steer.text.includes('Synthetic changed role.'));
  record(steer);
  record(main);
  assert.equal(connector.personaSeen.get(route.threadId).sequence, steer.receipt.sequence);
  assert.match(prepare().text, /Hub 补充沿用当前版本/);
  assert.equal(prepare({ reference: false }).text, 'Synthetic source');
});

test('a role edit during native execution does not back-inject or clear on the next turn of the existing session', () => {
  const { route, prepare, record } = fixture();
  const sent = prepare();
  route.binding.persona = { role: null, preferences: null, agentVersion: 13 };
  record(sent);
  const clear = prepare();
  assert.match(clear.text, /已清除旧补充提示词/);
  assert.doesNotMatch(clear.text, /旧角色提示词/);
  record(clear);
  assert.equal(prepare().text, 'Synthetic source');
  route.binding.persona = undefined;
  route.threadId = 'legacy-thread-with-no-persona';
  assert.equal(prepare().text, 'Synthetic source');
});

test('role submission recorded on native submit stops duplicate role prompt after interrupt while keeping supplement receipt unconfirmed', () => {
  const { connector, route, prepare, record } = fixture();
  const first = prepare();
  assert.ok(first.text.includes(rolePrompt));
  assert.ok(first.text.includes(extraPrompt));
  connector.recordPersonaRoleSubmitted(route, first.receipt);
  assert.equal(connector.personaSeen.size, 0, 'submit marks role injected without confirming supplement receipt');

  const second = prepare();
  assert.ok(!second.text.includes(rolePrompt), 'next turn on same thread must not re-inject role prompt');
  assert.ok(second.text.includes(extraPrompt), 'unconfirmed supplement is still delivered until a turn completes');
  record(second);

  const third = prepare();
  assert.ok(!third.text.includes(rolePrompt) && !third.text.includes(extraPrompt));
  assert.match(third.text, /Hub 补充沿用当前版本/);
});

test('in-flight supplement added then compacted before being cleared still emits a supplement clear on the next turn', () => {
  const { connector, route, prepare, record } = fixture();
  route.binding.persona = { role: { key: 'developer', display_name: 'Developer', version: 7, prompt: rolePrompt },
    preferences: '', agentVersion: 1 };
  record(prepare());

  // Turn 2 adds supplement B and is in-flight when compaction occurs.
  route.binding.persona = { ...route.binding.persona, preferences: 'Supplement B', agentVersion: 2 };
  const second = prepare();
  assert.ok(second.text.includes('Supplement B'));
  assert.ok(!second.text.includes(rolePrompt));
  route.personaInFlight = second.receipt;

  connector.invalidatePromptContext(route);
  record(second); // Late completion after epoch bump is ignored.

  // User clears B before Turn 3.
  route.binding.persona = { ...route.binding.persona, preferences: '', agentVersion: 3 };
  const third = prepare({ reference: false });
  assert.match(third.text, /已清除旧补充提示词/);
  assert.ok(!third.text.includes(rolePrompt), 'compaction must not re-inject role prompt');
  assert.doesNotMatch(third.text, /旧角色提示词/);
  record(third);
  assert.equal(prepare().text, 'Synthetic source', 'clear notice is not repeated after confirmation');
});
