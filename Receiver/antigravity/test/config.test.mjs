import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { loadConfig } from '../src/config.mjs';

test('loadConfig accepts a valid token configuration and normalizes fields', async () => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'antigravity-config-'));
  const configPath = path.join(dir, 'config.json');
  const raw = {
    hub: {
      base_url: 'http://127.0.0.1:5617',
      token_env: 'HARNESSHUB_TOKEN',
    },
    antigravity: {
      executable: '/home/test-user/.local/bin/agy',
      home: path.join(dir, 'antigravity-home'),
      workspace: path.join(dir, 'workspace'),
      model: 'gemini-3.8-flash',
      reasoning_effort: 'high',
    },
    state_dir: path.join(dir, 'state'),
  };
  await writeFile(configPath, JSON.stringify(raw));

  const config = await loadConfig(configPath, {
    HARNESSHUB_TOKEN: 'test-token-value-12345',
    HOME: dir,
  });

  assert.equal(config.hub.baseUrl, 'http://127.0.0.1:5617');
  assert.equal(config.hub.mode, 'token');
  assert.equal(config.hub.token, 'test-token-value-12345');
  assert.equal(config.antigravity.model, 'gemini-3.8-flash');
  assert.equal(config.antigravity.reasoningEffort, 'high');
  assert.equal(config.antigravity.home, path.join(dir, 'antigravity-home'));
  assert.equal(config.antigravity.workspace, path.join(dir, 'workspace'));
  assert.equal(config.harness.kind, 'antigravity');
  assert.equal(config.poll.promptTimeoutMs, null);
});

test('loadConfig accepts an explicit prompt timeout and rejects a home inside the user Antigravity config', async () => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'antigravity-config-timeout-'));
  const configPath = path.join(dir, 'config.json');
  const raw = {
    hub: { base_url: 'http://127.0.0.1:5617' },
    antigravity: {
      executable: null,
      home: path.join(dir, 'antigravity-home'),
      workspace: path.join(dir, 'workspace'),
    },
    poll: { prompt_timeout_ms: 120000 },
  };
  await writeFile(configPath, JSON.stringify(raw));
  const config = await loadConfig(configPath, { HOME: dir, HARNESSHUB_TOKEN: 'test-token' });
  assert.equal(config.poll.promptTimeoutMs, 120000);

  raw.antigravity.home = path.join(dir, '.gemini', 'nested-home');
  await writeFile(configPath, JSON.stringify(raw));
  await assert.rejects(loadConfig(configPath, { HOME: dir, HARNESSHUB_TOKEN: 'test-token' }),
    { code: 'CONFIG_INVALID' });
});

test('loadConfig requires dedicated home separate from user HOME or .gemini', async () => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'antigravity-config-err-'));
  const configPath = path.join(dir, 'config.json');
  const raw = {
    hub: { base_url: 'http://127.0.0.1:5617' },
    antigravity: {
      executable: null,
      home: dir, // Collides with HOME
      workspace: path.join(dir, 'workspace'),
    },
  };
  await writeFile(configPath, JSON.stringify(raw));

  await assert.rejects(
    loadConfig(configPath, { HOME: dir, HARNESSHUB_TOKEN: 'test-token' }),
    { code: 'CONFIG_INVALID' }
  );
});

test('loadConfig fails when credentials are completely missing', async () => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'antigravity-config-noauth-'));
  const configPath = path.join(dir, 'config.json');
  const raw = {
    hub: { base_url: 'http://127.0.0.1:5617' },
    antigravity: {
      executable: null,
      home: path.join(dir, 'antigravity-home'),
      workspace: path.join(dir, 'workspace'),
    },
  };
  await writeFile(configPath, JSON.stringify(raw));

  await assert.rejects(
    loadConfig(configPath, { HOME: dir }),
    { code: 'AUTH_MISSING' }
  );
});
