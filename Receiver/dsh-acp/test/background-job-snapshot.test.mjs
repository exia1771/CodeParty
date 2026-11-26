import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, writeFile, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { AcpProcess } from '../src/acp/process.mjs';

const job = { sessionId: 'session-fixture', jobId: 'job-fixture', kind: 'bash', status: 'completed', exitCode: 0 };
async function fixture(t, result) {
  const root = await mkdtemp(path.join(tmpdir(), 'dsh-job-snapshot-'));
  const script = path.join(root, 'fixture.mjs');
  await writeFile(script, `import { Socket } from 'node:net';
import { createInterface } from 'node:readline';
const socket = new Socket({fd:3,readable:true,writable:true});
createInterface({input:socket}).on('line',line=>{const r=JSON.parse(line);socket.write(JSON.stringify({id:r.id,result:${JSON.stringify(result)}})+'\\n');});
createInterface({input:process.stdin}).on('close',()=>socket.destroy());`);
  const proc = new AcpProcess({ executable: script, profile: 'synthetic', home: root, workspace: root,
    apiKey: 'SYNTHETIC', apiKeyEnv: 'SYNTHETIC_KEY', guard: 'off', guardTags: [], permissionPatch: path.join(root, 'fake.json') });
  t.after(async () => { await proc.stop({ graceMs: 500, termMs: 500, killMs: 500 }); await rm(root, { recursive: true, force: true }); });
  await proc.start(); return proc;
}
test('native snapshot accepts only requested tasks in the exact resumed session and removes extra payloads', async t => {
  const proc = await fixture(t, { sessionId: job.sessionId, jobs: [{ ...job, result: 'PRIVATE_OUTPUT', detail: 'PRIVATE_ERROR' }] });
  assert.deepEqual(await proc.backgroundJobs(job.sessionId, [job.jobId]), [job]);
  assert.equal(await proc.backgroundJobs('wrong-session', [job.jobId]), null);
  assert.equal(await proc.backgroundJobs(job.sessionId, []), null);
});
test('native snapshot rejects malformed, duplicate and unrequested terminal metadata', async t => {
  for (const jobs of [[{ ...job, jobId: 'not-requested' }], [job, job], [{ ...job, status: 'running' }], [{ ...job, sessionId: 'other' }]]) {
    const proc = await fixture(t, { sessionId: job.sessionId, jobs });
    assert.equal(await proc.backgroundJobs(job.sessionId, [job.jobId]), null);
  }
});
