// Pure command-line helpers for the per-user Windows console. These run on any platform; the
// registry/process side is exercised only on Windows.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import {
  consoleCommand, consolePort, consoleRunKey, consoleRunPath, consoleUpdateNeeded, defaultConsolePort, parseConsoleCommand,
} from '../windows-console.mjs';
import { hubUrl } from '../windows-service-config.mjs';
import { normalizeLang } from '../../common/locale.mjs';

test('console ports fall back unless they are 1-65535 integers', () => {
  assert.equal(consolePort('5620'), 5620);
  assert.equal(consolePort(5620), 5620);
  assert.equal(consolePort(' 5621 '), 5621);
  for (const value of ['', null, undefined, '0', '65536', '12.5', 'abc', -1]) {
    assert.equal(consolePort(value), defaultConsolePort);
  }
});

test('the Run command keeps the remote Hub and language without an environment', () => {
  const command = consoleCommand({
    node: 'C:\\Program Files\\nodejs\\node.exe',
    server: 'D:\\Code Party\\Receiver\\ui\\server.mjs',
    port: 5620,
    hubUrl: 'https://hub.example.com',
    lang: 'zh-CN',
  });
  assert.equal(command, '"C:\\Program Files\\nodejs\\node.exe" "D:\\Code Party\\Receiver\\ui\\server.mjs" --no-open --port 5620 --hub-url "https://hub.example.com" --lang zh-CN');
  const parsed = parseConsoleCommand(command);
  assert.equal(parsed.node, 'C:\\Program Files\\nodejs\\node.exe');
  assert.equal(parsed.server, 'D:\\Code Party\\Receiver\\ui\\server.mjs');
  assert.equal(parsed.port, 5620);
  assert.equal(parsed.hubUrl, 'https://hub.example.com');
  assert.equal(parsed.lang, 'zh-CN');
  assert.equal(parsed.noOpen, true);
});

test('a local-only command omits Hub and language and still round-trips', () => {
  const command = consoleCommand({ node: 'C:\\node.exe', server: 'C:\\Receiver\\ui\\server.mjs', port: 5619 });
  assert.equal(command, '"C:\\node.exe" "C:\\Receiver\\ui\\server.mjs" --no-open --port 5619');
  const parsed = parseConsoleCommand(command);
  assert.equal(parsed.hubUrl, null);
  assert.equal(parsed.lang, null);
  assert.equal(parsed.port, 5619);
});

test('foreign or damaged Run values are not treated as this console', () => {
  for (const value of ['', 'C:\\node.exe server.mjs', '"C:\\node.exe" "C:\\server.mjs" --unknown', null]) {
    assert.equal(parseConsoleCommand(value), null);
  }
});

test('the Run value is rewritten only when the effective command changes', () => {
  const command = consoleCommand({ node: 'C:\\node.exe', server: 'C:\\ui\\server.mjs', port: 5619 });
  assert.equal(consoleUpdateNeeded(null, command), true);
  assert.equal(consoleUpdateNeeded(command, command), false);
  assert.equal(consoleUpdateNeeded(command + ' ', command), false);
  assert.equal(consoleUpdateNeeded(command.replace('5619', '5620'), command), true);
});

test('registry names are stable and user-scoped', () => {
  assert.equal(consoleRunKey, 'HarnessHubReceiverConsole');
  assert.equal(consoleRunPath, 'HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Run');
});

test('the values persisted in the Run entry go through the existing validators', () => {
  assert.equal(hubUrl('https://hub.example.com/'), 'https://hub.example.com');
  for (const value of ['https://user:pass@hub.example.com', 'https://hub.example.com/?token=1', 'https://hub.example.com/#frag', 'ftp://hub.example.com']) {
    assert.throws(() => hubUrl(value), /Hub|URL/i);
  }
  assert.equal(normalizeLang('zh'), 'zh-CN');
  assert.equal(normalizeLang('en-US'), 'en');
  assert.equal(normalizeLang('auto'), null);
});
