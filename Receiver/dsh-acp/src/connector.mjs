// DSH enters the same connector factory as Codex and Claude. The shared core owns Hub
// discovery, leases, inbox/ACK, queueing, reports, action outputs, approval cards and
// background wake scheduling; ./native/runtime.mjs owns the ACP process and session state.
import { Connector as SharedConnector, acquireStateLock,
  createConnector as createSharedConnector } from '../../common/connector.mjs';
import { DSH_HARNESS } from './harness.mjs';

export { acquireStateLock };
export { reportStatusAction } from '../../common/connector.mjs';

const withDsh = config => ({ ...config, harness: config.harness ?? DSH_HARNESS });

export class Connector extends SharedConnector {
  constructor(args) {
    super({ ...args, config: withDsh(args.config) });
  }
}

export async function createConnector(args) {
  return createSharedConnector({ ...args, config: withDsh(args.config) });
}
