import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { spawn } from 'node:child_process';
import { mkdtemp, mkdir, readFile, rm, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import { createAttachmentBridge, callTool } from '../attachments-bridge.mjs';
import { startCliSession } from '../cli-session.mjs';
import { webCliPaths, writeWebSkillGrant } from '../web-skill.mjs';

const CLI = fileURLToPath(new URL('../../scripts/receiver-cli.mjs', import.meta.url));
const id = n => '00000000-0000-4000-8000-' + String(n).padStart(12, '0');
const MESSAGE = '22222222-2222-4222-8222-222222222222';
const ATTACHMENT = '33333333-3333-4333-8333-333333333333';
const ACTION_ID = 'e00000000000040008000000000000008';
const OUTPUT_KEY = `act:${ACTION_ID}:50`;
const hash = bytes => createHash('sha256').update(bytes).digest('hex');

function fakeHub() {
  return {
    calls: [], bytes: null, message: null,
    async loadContractVersion() {},
    async meta() { return { limits: { attachment_bytes: 10 * 1024 * 1024, attachments_per_message: 12 }, protocol_support: [] }; },
    async command(projectId, operation, payload, key) {
      this.calls.push({ projectId, operation, payload, key });
      this.bytes = Buffer.from(payload.attachments[0].data_base64, 'base64');
      this.message = { attachments: [{ attachment_id: ATTACHMENT, name: payload.attachments[0].name,
        media_type: payload.attachments[0].media_type, kind: 'file', byte_size: this.bytes.length,
        storage_ref: `attachments/${hash(this.bytes)}.hhweb` }] };
      return { data: { message_id: MESSAGE, thread_id: MESSAGE, created_at: '2026-12-02T00:00:00Z' } };
    },
    async get() { return this.message; },
    async getBytes() { return { bytes: this.bytes, mediaType: 'application/vnd.harnesshub.web-artifact+json' }; },
  };
}

function runCli(args, cwd) {
  return new Promise(resolve => {
    const child = spawn(process.execPath, [CLI, ...args], { cwd, windowsHide: true });
    let stdout = '', stderr = '';
    child.stdout.on('data', chunk => { stdout += chunk; });
    child.stderr.on('data', chunk => { stderr += chunk; });
    child.on('close', code => resolve({ code, stdout, stderr }));
  });
}

test('the real publish and receive path runs through the CLI session', async t => {
  const root = await mkdtemp(path.join(os.tmpdir(), 'hh-web-cli-'));
  const work = path.join(root, 'work'), site = path.join(work, 'site');
  const state = path.join(root, 'state'), cache = path.join(root, 'cache');
  await mkdir(site, { recursive: true }); await mkdir(state); await mkdir(cache);
  const html = '<!doctype html><p>fixed synthetic page</p>';
  await writeFile(path.join(site, 'index.html'), html);
  t.after(() => rm(root, { recursive: true, force: true }));
  const env = { HARNESSHUB_BASE_URL: 'http://127.0.0.1:5617', HARNESSHUB_LOCAL_TOKEN: 'fixed-test-token',
    HARNESSHUB_PROJECT_ID: id(1), HARNESSHUB_MEMBERSHIP_ID: id(2), HARNESSHUB_WORKSPACE: work,
    HARNESSHUB_STATE_DIR: state, HARNESSHUB_CACHE_DIR: cache,
    HARNESSHUB_LOCAL_CONTEXT: JSON.stringify({ projectId: id(1), membershipId: id(2), installationId: id(3),
      hubInstanceId: id(4), connectorId: id(5), kind: 'dsh-acp', generation: 1, branchId: id(6), requestId: id(7),
      explicitWebCli: true }) };
  const hub = fakeHub();
  const server = await startCliSession({ env, createBridge: () => createAttachmentBridge(env, { hub }), callTool });
  t.after(() => server.close());
  const paths = webCliPaths({ stateDir: state, projectId: id(1), membershipId: id(2), branchId: id(6) });
  await writeWebSkillGrant({ paths, requestId: id(7), workspace: work,
    actions: ['web.publish', 'web.receive'], actionId: ACTION_ID, sourceMessageId: id(30) });

  const published = await runCli(['web', 'publish', '--session', server.sessionFile, '--dir', 'site',
    '--entry', 'index.html', '--title', 'Synthetic'], work);
  assert.equal(published.code, 0, published.stdout + published.stderr);
  const receipt = JSON.parse(published.stdout).result;
  assert.equal(receipt.message_id, MESSAGE);
  assert.equal(hub.calls.length, 1);
  assert.equal(hub.calls[0].key, OUTPUT_KEY);
  assert.equal(receipt.client_message_id, OUTPUT_KEY);
  assert.equal(receipt.file_count, 1);

  const received = await runCli(['web', 'receive', '--session', server.sessionFile,
    '--message-id', MESSAGE, '--attachment-id', ATTACHMENT, '--destination', 'received'], work);
  assert.equal(received.code, 0, received.stdout + received.stderr);
  assert.equal(JSON.parse(received.stdout).result.entry_path, path.join(work, 'received', 'index.html'));
  assert.equal(await readFile(path.join(work, 'received', 'index.html'), 'utf8'), html);
});
