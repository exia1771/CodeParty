/**
 * Independent tenant worker process used by `test/desktop-worker`. It mounts the fixed desktop
 * RPC dispatcher + worker HTTP adapter on `startStorageWorkerHost`; it is test-only and has one
 * synthetic handler, not a business service.
 */
import { createDesktopWorkerOnRequest } from '../../src/desktop/worker/index.mjs';
import { createDesktopRpcDispatcher } from '../../src/desktop/rpc/index.mjs';
import { startStorageWorkerHost } from '../../src/storage/runtime/index.mjs';

const dispatcher = createDesktopRpcDispatcher({
  handlers: [{
    service: 'queries',
    methodKey: 'GetProjectsAsync(System.Boolean)',
    handle(args, context) {
      return {
        include_task_conversations: args[1],
        tenant_id: context.tenantId,
        client_id: context.clientId,
        session_id: context.sessionId,
      };
    },
  }],
});

try {
  await startStorageWorkerHost({
    onRequest: createDesktopWorkerOnRequest({ dispatcher, maxBodyBytes: 4096 }),
    watchStdin: true,
  });
} catch (error) {
  process.stderr.write(`desktop worker failed: ${error?.stack ?? error?.message ?? error}\n`);
  process.exit(1);
}
