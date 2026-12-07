import test from 'node:test';
import assert from 'node:assert/strict';
import { Connector } from '../connector.mjs';

const P = '11111111-1111-4111-8111-111111111111';

function fixture({ cursor = 3, lease = true } = {}) {
  const commands = [];
  const failures = [];
  const connector = Object.assign(Object.create(Connector.prototype), {
    acked: new Map(),
    store: { cursor: () => cursor },
    leaseValid: () => lease,
    log: { warn: (event, fields) => failures.push({ event, ...fields }) },
    hub: {
      command: async (id, operation, payload, key) => {
        commands.push({ id, operation, payload, key });
        if (connector.failNext) {
          connector.failNext = false;
          throw Object.assign(new Error('synthetic ack failure'), { status: 503, code: 'STORAGE_BUSY' });
        }
      },
    },
  });
  return { connector, commands, failures };
}

test('inbox.ack sends the terminal cursor once with a stable key and no duplicate send', async () => {
  const { connector, commands } = fixture();
  await connector.acknowledge(P);
  assert.deepEqual(commands, [{
    id: P, operation: 'inbox.ack', payload: { through_event_cursor: 3 }, key: `ack:${P}:3`,
  }]);
  await connector.acknowledge(P);
  assert.equal(commands.length, 1, 'an unchanged cursor is not acknowledged again');
  connector.store.cursor = () => 5;
  await connector.acknowledge(P);
  assert.deepEqual(commands.at(-1).payload, { through_event_cursor: 5 });
});

test('a failed inbox.ack is not marked acknowledged and retries the same key on the next tick', async () => {
  const { connector, commands, failures } = fixture();
  connector.failNext = true;
  await connector.acknowledge(P);
  assert.equal(commands.length, 1);
  assert.equal(connector.acked.get(P), undefined, 'a failed send must not advance the local ack floor');
  assert.deepEqual(failures.map(({ event, status }) => ({ event, status })), [{ event: 'inbox-ack-failed', status: 503 }]);
  await connector.acknowledge(P);
  assert.equal(commands.length, 2);
  assert.equal(commands[1].key, commands[0].key, 'the retry reuses the idempotency key');
  assert.equal(connector.acked.get(P), 3);
});

test('inbox.ack stays local without a lease and propagates authentication failures', async () => {
  const noLease = fixture({ lease: false });
  await noLease.connector.acknowledge(P);
  assert.equal(noLease.commands.length, 0);

  const denied = fixture();
  denied.connector.hub.command = async () => {
    throw Object.assign(new Error('UNAUTHENTICATED'), { status: 401 });
  };
  await assert.rejects(denied.connector.acknowledge(P), /UNAUTHENTICATED/);
  assert.equal(denied.connector.acked.get(P), undefined);
});
