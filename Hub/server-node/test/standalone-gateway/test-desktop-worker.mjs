/**
 * Test-only standalone worker fixture for `test/standalone-gateway/`.
 * Wires `startStorageWorkerHost`, `createDesktopWorkerOnRequest`, `createDesktopRpcDispatcher`,
 * and the real read-only project/member/team query handlers on the tenant's SQLite runtime
 * while the sibling `src/standalone/worker.mjs` branch is developed in parallel.
 */
import { createDesktopWorkerOnRequest } from '../../src/desktop/worker/index.mjs';
import { createDesktopRpcDispatcher } from '../../src/desktop/rpc/index.mjs';
import {
  createProjectQueryDesktopHandlers,
  createProjectQueryService,
} from '../../src/queries/projects/index.mjs';
import { startStorageWorkerHost } from '../../src/storage/runtime/index.mjs';
import { normalizeGuidD } from '../../src/tenant/index.mjs';

let desktopOnRequest = null;

try {
  await startStorageWorkerHost({
    watchStdin: true,
    onRequest: async (req, res, workerContext) => {
      const urlPath = (req.url ?? '/').split('?', 1)[0].toLowerCase();
      if (urlPath === '/desktop/v1' || urlPath.startsWith('/desktop/v1/')) {
        const headerClientId = normalizeGuidD(req.headers['x-harnesshub-client-id']);
        if (!headerClientId || headerClientId !== workerContext.clientId) {
          res.writeHead(401, { 'Content-Type': 'application/json' });
          res.end(JSON.stringify({ error: 'unauthorized' }));
          return true;
        }
      }

      if (!desktopOnRequest) {
        const service = createProjectQueryService({ storage: workerContext.storage });
        const dispatcher = createDesktopRpcDispatcher({
          handlers: createProjectQueryDesktopHandlers({ service, includeBranchMembers: true }),
        });
        desktopOnRequest = createDesktopWorkerOnRequest({ dispatcher });
      }
      return desktopOnRequest(req, res, workerContext);
    },
  });
} catch (error) {
  const code = typeof error?.code === 'string' && /^[A-Z0-9_]{1,64}$/.test(error.code)
    ? error.code
    : (error?.name || 'Error');
  process.stderr.write(`test-desktop-worker failed (${code})\n`);
  process.exit(1);
}
