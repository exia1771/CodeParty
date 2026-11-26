// Codex's entry into the shared discovery receiver. The protocol-independent announce,
// token and lock lifecycle lives in ../../common/discovery.mjs.
import * as shared from '../../common/discovery.mjs';
import { CODEX_HARNESS, createConnector } from './connector.mjs';

export * from '../../common/discovery.mjs';

export async function describeSelf(config) {
  return shared.describeSelf({ ...config, harness: config.harness ?? CODEX_HARNESS });
}

export class DiscoveryReceiver extends shared.DiscoveryReceiver {
  constructor(args) {
    const config = { ...args.config, harness: args.config.harness ?? CODEX_HARNESS };
    super({ ...args, config, createConnector: args.createConnector ?? createConnector,
      describe: args.describe ?? (() => describeSelf(config)) });
  }
}
