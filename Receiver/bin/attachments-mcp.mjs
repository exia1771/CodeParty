#!/usr/bin/env node
// Local attachment MCP server and CLI. The receivers configure it as a stdio MCP server; the
// `send`/`cache` subcommands are for manual testing and diagnostics.
import { runCli } from '../common/attachments-bridge.mjs';

try {
  const code = await runCli();
  if (typeof code === 'number') process.exitCode = code;
} catch (error) {
  process.stderr.write(`${error?.code ?? 'ERROR'}: ${error?.message ?? error}\n`);
  process.exitCode = 1;
}
