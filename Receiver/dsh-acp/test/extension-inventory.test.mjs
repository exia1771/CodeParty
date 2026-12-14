import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, mkdir, writeFile, symlink, rm, realpath } from 'node:fs/promises';
import { createRequire } from 'node:module';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { dshLlmEntry, visibleMcpTools } from '../src/acp/extension-inventory.mjs';

test('MCP inventory uses the current agent scope on both DSH registry APIs', () => {
  const agent = {};
  const names = ['mcp__other__tool', 'shell', 'mcp__HarnessHub__tool'];
  const expected = [names[2], names[0]];
  const legacy = { view(scope) {
    assert.equal(scope, agent);
    return { visible: new Map(names.map(name => [name, {}])) };
  } };
  const current = { getAll(scope) {
    assert.equal(scope, agent);
    return names.map(name => ({ name }));
  } };
  assert.deepEqual(visibleMcpTools(legacy, agent), expected);
  assert.deepEqual(visibleMcpTools(current, agent), expected);
  assert.throws(() => visibleMcpTools({}, agent));
});

// npm installs `dsh` as bin/dsh → ../lib/node_modules/@deepseek-ai/dsh/lib/bin.js, and Node keeps the symlink path in
// process.argv[1]. The native control channel must still find DSH's own @deepseek-ai/dsh-llm, or it reports
// turn_steering:false and messages are never delivered into a running turn (2026-11-07: 大肥鱼 never steered).
test('dsh-llm resolves from the real entry behind npm’s bin symlink', async () => {
  const root = await realpath(await mkdtemp(path.join(tmpdir(), 'dsh-llm-')));
  try {
    const packageDir = path.join(root, 'lib', 'node_modules', '@deepseek-ai', 'dsh');
    const llm = path.join(packageDir, 'node_modules', '@deepseek-ai', 'dsh-llm');
    await mkdir(path.join(packageDir, 'lib'), { recursive: true });
    await mkdir(path.join(llm, 'lib'), { recursive: true });
    await writeFile(path.join(packageDir, 'lib', 'bin.js'), '#!/usr/bin/env node\n');
    await writeFile(path.join(llm, 'package.json'), JSON.stringify({ name: '@deepseek-ai/dsh-llm', main: 'lib/index.js' }));
    await writeFile(path.join(llm, 'lib', 'index.js'), 'exports.createUserMessage = () => ({});\n');
    await mkdir(path.join(root, 'bin'));
    const link = path.join(root, 'bin', 'dsh');
    await symlink(path.join(packageDir, 'lib', 'bin.js'), link);

    // What the plugin did before: resolving from the symlink's own directory finds nothing.
    assert.throws(() => createRequire(link).resolve('@deepseek-ai/dsh-llm'), { code: 'MODULE_NOT_FOUND' });
    assert.equal(dshLlmEntry(link), path.join(llm, 'lib', 'index.js'));
    assert.equal(dshLlmEntry(path.join(packageDir, 'lib', 'bin.js')), path.join(llm, 'lib', 'index.js'));
    assert.equal(dshLlmEntry(path.join(root, 'missing', 'bin.js')), null);
  } finally {
    await rm(root, { recursive: true, force: true });
  }
});
