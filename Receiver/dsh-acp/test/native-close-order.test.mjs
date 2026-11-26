import test from 'node:test';
import assert from 'node:assert/strict';
import { closeProcessOnce } from '../src/native/runtime.mjs';

// peer.closed and proc.exited are two notifications for one native process. Whichever
// arrives first owns the cleanup; the second must not overwrite the scoped recovery list.
for (const order of ['peer-then-process', 'process-then-peer']) {
  test(`a native process close is handled once: ${order}`, () => {
    const proc = {};
    const handled = [];
    const peerClosed = () => closeProcessOnce(proc, () => handled.push('peer'));
    const processExited = () => closeProcessOnce(proc, () => handled.push('process'));
    if (order === 'peer-then-process') { peerClosed(); processExited(); }
    else { processExited(); peerClosed(); }
    assert.deepEqual(handled, [order === 'peer-then-process' ? 'peer' : 'process']);
    assert.equal(closeProcessOnce(proc, () => handled.push('late')), false);
    assert.equal(handled.length, 1);
  });
}
