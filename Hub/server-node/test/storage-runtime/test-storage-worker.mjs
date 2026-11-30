import crypto from 'node:crypto';
import fs from 'node:fs';
import { getAppliedMigrations } from '../../src/storage/migrations/index.mjs';
import { startStorageWorkerHost } from '../../src/storage/runtime/index.mjs';

function readArg(flag) {
  const idx = process.argv.indexOf(flag);
  return idx >= 0 && idx + 1 < process.argv.length ? process.argv[idx + 1] : null;
}

function readJsonBody(req) {
  return new Promise((resolve, reject) => {
    const chunks = [];
    req.on('data', (chunk) => chunks.push(chunk));
    req.on('end', () => {
      const raw = Buffer.concat(chunks).toString('utf8');
      resolve(raw ? JSON.parse(raw) : {});
    });
    req.on('error', reject);
  });
}

const mode = readArg('--mode') ?? 'test-instrumented';

async function main() {
  const extraStorageOptions = {};
  const targetMigration = readArg('--target-migration');
  if (targetMigration) extraStorageOptions.targetMigrationId = targetMigration;
  if (process.argv.includes('--backup-before-upgrade')) extraStorageOptions.backupBeforeUpgrade = true;
  if (process.argv.includes('--verify-foreign-keys')) extraStorageOptions.verifyForeignKeys = true;

  await startStorageWorkerHost({
    extraStorageOptions,
    onRequest: mode === 'pure-host'
      ? undefined
      : async (req, res, { tenantId, storage, instanceLock }) => {
          const urlPath = (req.url ?? '/').split('?', 1)[0];

          if (urlPath === '/_test/summary') {
            try {
              const summary = await storage.withRead((db) => {
                const { applied } = getAppliedMigrations(db);
                const teams = db.prepare('SELECT id, name, created_at FROM teams ORDER BY name ASC;').all();
                const agents = db.prepare('SELECT id, name, role FROM agents ORDER BY name ASC;').all();
                const hubRow = db.prepare('SELECT instance_id FROM hub_instance WHERE id = 1;').get();
                return {
                  tenant_id: tenantId,
                  hub_instance_id: hubRow ? String(hubRow.instance_id) : null,
                  applied_count: applied.length,
                  teams,
                  agents,
                };
              });
              res.writeHead(200, { 'Content-Type': 'application/json' });
              res.end(JSON.stringify(summary));
            } catch (err) {
              res.writeHead(err?.statusCode ?? 500, { 'Content-Type': 'application/json' });
              res.end(JSON.stringify({ code: err?.code ?? 'ERROR', error: err?.message ?? String(err) }));
            }
            return true;
          }

          if (urlPath.startsWith('/_test/write-team')) {
            const urlObj = new URL(req.url, 'https://127.0.0.1');
            const name = urlObj.searchParams.get('name') ?? 'Synth Team';
            const killMode = urlObj.searchParams.get('abort');
            try {
              const created = await storage.withWrite(async (db, { assertWritable }) => {
                const id = crypto.randomUUID();
                db.prepare('INSERT INTO teams (id, name, created_at) VALUES (?, ?, ?);')
                  .run(id, name, '2026-12-01T00:00:00.000Z');

                if (killMode === 'lock-loss' && instanceLock.holderPid) {
                  process.kill(instanceLock.holderPid, 'SIGKILL');
                  await new Promise((r) => instanceLock.signal.addEventListener('abort', r, { once: true }));
                  // Intentionally return normally without calling assertWritable() inside callback
                  // to prove pre-COMMIT runtime lock verification still forces ROLLBACK.
                  return { id, name, shouldNotCommit: true };
                }

                if (killMode === 'crash-worker') {
                  process.kill(process.pid, 'SIGKILL');
                }

                assertWritable();
                return { id, name };
              });
              res.writeHead(200, { 'Content-Type': 'application/json' });
              res.end(JSON.stringify(created));
            } catch (err) {
              res.writeHead(err?.statusCode ?? 500, { 'Content-Type': 'application/json' });
              res.end(JSON.stringify({ code: err?.code ?? 'ERROR', error: err?.message ?? String(err) }));
            }
            return true;
          }

          if (urlPath === '/_test/drain-pause') {
            const body = await readJsonBody(req).catch(() => ({}));
            const pauseMs = Number(body?.pause_ms ?? 120);
            const teamName = String(body?.name ?? 'Drained Team');
            const result = await storage.withWrite(async (db, { assertWritable }) => {
              await new Promise((r) => setTimeout(r, pauseMs));
              assertWritable();
              const id = crypto.randomUUID();
              db.prepare('INSERT INTO teams (id, name, created_at) VALUES (?, ?, ?);')
                .run(id, teamName, '2026-12-01T00:00:00.000Z');
              return { id, name: teamName };
            });
            res.writeHead(200, { 'Content-Type': 'application/json' });
            res.end(JSON.stringify(result));
            return true;
          }

          return false;
        },
  });
}

main().catch((err) => {
  process.stderr.write(`storage-test-worker fatal: ${err?.code ?? ''} ${err?.message ?? err}\n`);
  if (fs.existsSync('/dev/null') && err?.code === 'WINDOWS_ACL_UNSUPPORTED') {
    process.exit(3);
  }
  process.exit(1);
});
