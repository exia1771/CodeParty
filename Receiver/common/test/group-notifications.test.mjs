import test from 'node:test';
import assert from 'node:assert/strict';
import { ambientRecipientsOf, messageDelivery } from '../group-notifications.mjs';

const ids = Array.from({ length: 6 }, (_, i) => `00000000-0000-4000-8000-${String(i).padStart(12, '0')}`);
const binding = { agentId: ids[0], membershipId: ids[1], connectorId: ids[2] };
const project = { conversation_kind: 'group', notify_unmentioned_members: false };
const recipient = { agent_id: binding.agentId, membership_id: binding.membershipId, connector_id: binding.connectorId };
const delivery = recipients => messageDelivery({ binding, project, recipients });

test('frozen group recipients distinguish optional participation, existing direction and replacement identities', () => {
  assert.equal(delivery(undefined), 'directed');
  assert.equal(delivery([]), 'directed');
  assert.equal(delivery([{ ...recipient, agent_id: ids[3] }]), 'directed');
  assert.equal(delivery([recipient]), 'ambient');
  assert.equal(delivery([{ ...recipient, membership_id: ids[3] }]), 'stale');
  assert.equal(delivery([{ ...recipient, connector_id: ids[3] }]), 'stale');
  assert.equal(messageDelivery({ binding, project: { conversation_kind: 'direct' }, recipients: null }), 'directed');
});

test('malformed or duplicate snapshots fail closed and retain no unvalidated content', () => {
  for (const value of [null, 'SYNTHETIC_PRIVATE', {}, [null], ['SYNTHETIC_PRIVATE'],
    [{ ...recipient, agent_id: 1 }], [{ ...recipient, connector_id: 'SYNTHETIC_PRIVATE' }],
    [recipient, recipient], [recipient, { ...recipient, membership_id: ids[3] }]]) {
    assert.equal(ambientRecipientsOf(value), null);
    assert.equal(delivery(value), 'stale');
  }
  assert.deepEqual(ambientRecipientsOf([{ ...recipient, private: 'SYNTHETIC_PRIVATE' }]), [recipient]);
});
