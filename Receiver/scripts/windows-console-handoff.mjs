#!/usr/bin/env node
// Detached helper spawned by windows-service.mjs only when the user's own foreground page occupies
// the console port. It waits for that page to exit, verifies the port is free, then starts the
// background page once. It never kills a process, never runs as administrator on its own, and
// exits after a bounded wait.
import { spawn } from 'node:child_process';
import { existsSync } from 'node:fs';
import path from 'node:path';
import { portOpen, waitForHandoff } from './console-handoff.mjs';

function argument(name, fallback = null) {
  const index = process.argv.indexOf(name);
  return index >= 0 && index + 1 < process.argv.length ? process.argv[index + 1] : fallback;
}

const port = Number(argument('--port'));
const server = argument('--server');
const node = argument('--node');
const hubUrl = argument('--hub-url');
const lang = argument('--lang');
const timeoutMs = Number(argument('--timeout-ms', String(5 * 60 * 1000)));
if (!Number.isInteger(port) || port < 1 || port > 65535 || !server || !node || !existsSync(server) || !existsSync(node)) process.exit(2);

const outcome = await waitForHandoff({ port, timeoutMs });
if (outcome.result !== 'ready') process.exit(outcome.result === 'foreign' ? 3 : 4);
if (await portOpen(port)) process.exit(5);

const args = [server, '--no-open', '--port', String(port)];
if (hubUrl) args.push('--hub-url', hubUrl);
if (lang) args.push('--lang', lang);
const child = spawn(node, args, {
  cwd: path.resolve(path.dirname(server), '..'),
  detached: true, stdio: 'ignore', windowsHide: true, env: process.env,
});
child.unref();
