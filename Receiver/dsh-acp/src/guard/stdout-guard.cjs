// Controlled stdout guard for the ACP child process.
//
// ACP reserves stdout for JSON-RPC frames; Node diagnostics belong on stderr. Two
// real offenders in DSH 0.2.1-rc.2 both write to stdout behind the ACP profile:
//   - dsh-llm-deepseek-account: console.info("[llm-deepseek-account] model listing ...")
//   - @modelcontextprotocol/client: console.debug("Client.listResources() called ...")
// This preload redirects console diagnostics to stderr. It never touches, filters
// or buffers stdout itself, so the protocol writer is unaffected and any other
// stray line still fails the strict validator.
'use strict';

const util = require('node:util');

const writeStderr = (...args) => {
  process.stderr.write(`${util.format(...args)}\n`);
};

for (const method of ['log', 'info', 'debug', 'warn']) {
  console[method] = writeStderr;
}
