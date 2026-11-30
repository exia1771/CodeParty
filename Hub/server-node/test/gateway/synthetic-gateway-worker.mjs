import crypto from 'node:crypto';
import { CONTRACT_INFO } from '../../src/contracts/constants.mjs';
import { formatUtcTimestamp } from '../../src/contracts/json.mjs';
import { buildPublicMeta } from '../../src/gateway/index.mjs';
import { startStorageWorkerHost } from '../../src/storage/runtime/index.mjs';
import { normalizeGuidD } from '../../src/tenant/index.mjs';

function readArg(flag) {
  const idx = process.argv.indexOf(flag);
  return idx >= 0 && idx + 1 < process.argv.length ? process.argv[idx + 1] : null;
}

function readJsonBody(req) {
  return new Promise((resolve, reject) => {
    const chunks = [];
    req.on('data', (chunk) => chunks.push(chunk));
    req.on('end', () => {
      const text = Buffer.concat(chunks).toString('utf8');
      resolve(text ? JSON.parse(text) : {});
    });
    req.on('error', reject);
  });
}

const mode = readArg('--mode') ?? 'normal';
const SPOOFED_TENANT_ID = '99999999-9999-4999-8999-999999999999';

async function main() {
  await startStorageWorkerHost({
    onRequest: async (req, res, { tenantId, clientId, storage }) => {
      const parsed = new URL(req.url ?? '/', 'https://127.0.0.1');
      const pathname = parsed.pathname.toLowerCase();

      // Match Program.cs: /desktop/v1/* inside a worker requires the bound X-HarnessHub-Client-Id.
      if (pathname === '/desktop/v1' || pathname.startsWith('/desktop/v1/')) {
        const headerClientId = normalizeGuidD(req.headers['x-harnesshub-client-id']);
        if (!headerClientId || headerClientId !== clientId) {
          res.writeHead(401, { 'Content-Type': 'application/json' });
          res.end(JSON.stringify({ error: 'unauthorized' }));
          return true;
        }
      }

      if (req.method === 'GET' && pathname === '/desktop/v1/connection') {
        const readiness = await storage.getReadiness({ probe: true });
        const reportedTenantId = mode === 'spoof-tenant' ? SPOOFED_TENANT_ID : tenantId;
        const meta = buildPublicMeta({ updatesEnabled: false });
        meta.hub_instance_id = readiness.hub_instance_id;
        meta.server_time = formatUtcTimestamp(Date.now());
        res.writeHead(200, { 'Content-Type': 'application/json' });
        res.end(JSON.stringify({
          tenant_id: reportedTenantId,
          meta,
          application_info: {
            product_name: CONTRACT_INFO.productName,
            contract_version: CONTRACT_INFO.version,
          },
        }));
        return true;
      }

      if (pathname === '/desktop/v1/_test/canary' && req.method === 'POST') {
        const body = await readJsonBody(req);
        const name = String(body?.name ?? '');
        const rowId = crypto.randomUUID();
        const createdAt = formatUtcTimestamp(Date.now());
        const saved = await storage.withWrite(async (db, { assertWritable }) => {
          db.prepare('INSERT INTO teams (id, name, created_at) VALUES (?, ?, ?);')
            .run(rowId, name, createdAt);
          assertWritable();
          const hubRow = db.prepare('SELECT instance_id FROM hub_instance WHERE id = 1;').get();
          return {
            id: rowId,
            name,
            tenant_id: tenantId,
            hub_instance_id: hubRow ? String(hubRow.instance_id) : null,
          };
        });
        res.writeHead(200, { 'Content-Type': 'application/json' });
        res.end(JSON.stringify(saved));
        return true;
      }

      if (pathname === '/desktop/v1/_test/canary' && req.method === 'GET') {
        const summary = await storage.withRead((db) => {
          const hubRow = db.prepare('SELECT instance_id FROM hub_instance WHERE id = 1;').get();
          const rows = db.prepare('SELECT id, name FROM teams ORDER BY created_at ASC, id ASC;').all();
          return {
            tenant_id: tenantId,
            hub_instance_id: hubRow ? String(hubRow.instance_id) : null,
            pid: process.pid,
            names: rows.map((r) => String(r.name)),
          };
        });
        res.writeHead(200, { 'Content-Type': 'application/json' });
        res.end(JSON.stringify(summary));
        return true;
      }

      if (pathname === '/desktop/v1/_test/echo') {
        const chunks = [];
        for await (const chunk of req) {
          chunks.push(chunk);
        }
        const workerKey = String(req.headers['x-harnesshub-worker-key'] ?? '');
        const workerKeySha256 = crypto.createHash('sha256').update(workerKey, 'utf8').digest('hex');
        const safeHeaders = {};
        for (const [k, v] of Object.entries(req.headers)) {
          if (k === 'x-harnesshub-worker-key') continue;
          safeHeaders[k] = v;
        }
        res.writeHead(200, {
          'Content-Type': 'application/json',
          'X-Upstream-Custom': 'preserved',
          Connection: 'X-Upstream-Hop-Secret',
          'X-Upstream-Hop-Secret': 'must-be-stripped',
        });
        res.end(JSON.stringify({
          tenant_id: tenantId,
          method: req.method,
          url: req.url,
          worker_key_len: workerKey.length,
          worker_key_sha256: workerKeySha256,
          headers: safeHeaders,
          body: Buffer.concat(chunks).toString('utf8'),
        }));
        return true;
      }

      return false;
    },
  });
}

main().catch((err) => {
  process.stderr.write(`synthetic-gateway-worker failed: ${err?.message ?? err}\n`);
  process.exit(1);
});
