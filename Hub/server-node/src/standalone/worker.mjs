/**
 * Production standalone tenant worker entry: one real tenant SQLite storage worker hosting the
 * already-authenticated desktop identity, the fixed RPC dispatcher, the five migrated
 * project/member/team read-only handlers, the current-branch message history read, the team
 * agents and connectors queries, and the project snapshot query.
 *
 * The gateway spawns this script as `node worker.mjs --tenant-worker --tenant-id ... --client-id
 * ... --urls https://127.0.0.1:<port> --data-dir ... --desktop-token-file ...`. All credential,
 * instance-lock, storage, listener, stdin-EOF and SIGTERM handling stays in
 * `startStorageWorkerHost`; this entry only adds the desktop business composition and the worker
 * middleware check that forwarded `/desktop/v1/*` requests carry the bound client id.
 */
import path from 'node:path';
import { pathToFileURL } from 'node:url';

import { DESKTOP_CONSTANTS } from '../desktop/contracts/index.mjs';
import { createDesktopSessionRegistry } from '../desktop/http/index.mjs';
import { createDesktopRpcDispatcher } from '../desktop/rpc/index.mjs';
import { createDesktopWorkerOnRequest } from '../desktop/worker/index.mjs';
import { createMessageQueryService, createMessagesDesktopHandler } from '../queries/messages/index.mjs';
import {
  createProjectQueryDesktopHandlers,
  createProjectQueryService,
} from '../queries/projects/index.mjs';
import {
  createSnapshotDesktopHandler,
  createSnapshotQueryService,
} from '../queries/snapshot/index.mjs';
import {
  createTeamAgentsDesktopHandler,
  createTeamAgentsQueryService,
} from '../queries/team-agents/index.mjs';
import {
  createTeamConnectorsDesktopHandler,
  createTeamConnectorsQueryService,
} from '../queries/team-connectors/index.mjs';
import { startStorageWorkerHost } from '../storage/runtime/index.mjs';
import { normalizeGuidD } from '../tenant/index.mjs';

function headerValue(request, name) {
  const value = request.headers[name.toLowerCase()];
  return Array.isArray(value) ? value[0] : value;
}

function isDesktopPath(pathname) {
  return pathname === DESKTOP_CONSTANTS.Path || pathname.startsWith(`${DESKTOP_CONSTANTS.Path}/`);
}

function writeUnauthorized(response) {
  if (response.writableEnded || response.destroyed) return;
  response.writeHead(401, {
    'Content-Type': 'application/json; charset=utf-8',
    'Cache-Control': 'no-store',
    'X-Content-Type-Options': 'nosniff',
  });
  response.end(JSON.stringify({ error: 'unauthorized' }));
}

/**
 * Build the real read-only business dispatcher for one tenant storage runtime. The tenant
 * storage is supplied by the worker host, never by a request header or caller argument.
 *
 * @param {import('../storage/runtime/index.mjs').WorkerStorageRuntime} storage
 */
export function createStandaloneWorkerDispatcher(storage) {
  if (storage === null || typeof storage !== 'object' || typeof storage.withRead !== 'function') {
    throw new TypeError('The standalone worker dispatcher requires a tenant storage runtime.');
  }
  const projectService = createProjectQueryService({ storage });
  const messageService = createMessageQueryService({ storage });
  const teamAgentsService = createTeamAgentsQueryService({ storage });
  const teamConnectorsService = createTeamConnectorsQueryService({ storage });
  const snapshotService = createSnapshotQueryService({ storage });
  const handlers = [
    ...createProjectQueryDesktopHandlers({ service: projectService }),
    createMessagesDesktopHandler(messageService),
    createTeamAgentsDesktopHandler(teamAgentsService),
    createTeamConnectorsDesktopHandler(teamConnectorsService),
    createSnapshotDesktopHandler(snapshotService),
  ];
  return createDesktopRpcDispatcher({ handlers });
}

/**
 * Create the `startStorageWorkerHost` onRequest hook:
 * - rejects `/desktop/v1/*` without the bound `X-HarnessHub-Client-Id` with 401 (Program.cs worker
 *   middleware), so a direct loopback caller cannot borrow another installation identity;
 * - lazily composes the real dispatcher from the host-authenticated storage, then delegates to the
 *   existing fixed desktop HTTP adapter (probe, sessions, RPC, projections and error envelopes);
 * - keeps one session registry for the process so renew/release and session touch are meaningful;
 * - returns `false` for non-desktop paths, leaving the host's 404/health semantics untouched.
 *
 * @param {{ maxBodyBytes?: number, now?: () => number | Date }} [options]
 */
export function createStandaloneWorkerOnRequest({ maxBodyBytes, now } = {}) {
  const sessions = createDesktopSessionRegistry();
  let dispatcher = null;

  const deferredDispatcher = Object.freeze({
    dispatchRaw(service, rawBody, context) {
      if (dispatcher === null) {
        throw new Error('The standalone desktop dispatcher is not initialized.');
      }
      return dispatcher.dispatchRaw(service, rawBody, context);
    },
    listHandlers() {
      return dispatcher === null ? Object.freeze([]) : dispatcher.listHandlers();
    },
  });

  const desktopOnRequest = createDesktopWorkerOnRequest({
    dispatcher: deferredDispatcher,
    sessions,
    ...(maxBodyBytes === undefined ? {} : { maxBodyBytes }),
    ...(now === undefined ? {} : { now }),
  });

  return async function onRequest(request, response, workerContext) {
    const pathname = (request.url ?? '/').split('?', 1)[0];
    if (!isDesktopPath(pathname)) return false;

    const headerClientId = normalizeGuidD(headerValue(request, DESKTOP_CONSTANTS.ClientIdHeader));
    const boundClientId = normalizeGuidD(workerContext?.clientId);
    if (headerClientId === null || boundClientId === null || headerClientId !== boundClientId) {
      writeUnauthorized(response);
      return true;
    }

    if (dispatcher === null) {
      dispatcher = createStandaloneWorkerDispatcher(workerContext.storage);
    }
    return desktopOnRequest(request, response, workerContext);
  };
}

/**
 * Start the production standalone tenant worker. Caller-provided host options are forwarded to
 * `startStorageWorkerHost` (argv/env/extraStorageOptions/exitOnShutdown/watchStdin); this entry
 * owns only the desktop business `onRequest` hook.
 *
 * @param {{
 *   argv?: string[],
 *   env?: Record<string, string | undefined>,
 *   extraStorageOptions?: Record<string, unknown>,
 *   onRequest?: Function,
 *   exitOnShutdown?: boolean,
 *   watchStdin?: boolean,
 *   maxBodyBytes?: number,
 *   now?: () => number | Date,
 * }} [options]
 */
export async function startStandaloneWorker({ maxBodyBytes, now, onRequest, ...hostOptions } = {}) {
  return startStorageWorkerHost({
    ...hostOptions,
    onRequest: onRequest ?? createStandaloneWorkerOnRequest({ maxBodyBytes, now }),
  });
}

// Startup failures are reported as a fixed description plus a stable error category. Raw error
// messages, paths, tokens and stacks never reach stderr; unknown failures collapse to `UNKNOWN`.
const CONTROLLED_ERROR_CODE = /^[A-Z][A-Z0-9_]{0,63}$/;

function controlledErrorCode(error) {
  const code = error?.code;
  return typeof code === 'string' && CONTROLLED_ERROR_CODE.test(code) ? code : 'UNKNOWN';
}

const entryPath = process.argv[1];
const isMain = typeof entryPath === 'string'
  && pathToFileURL(path.resolve(entryPath)).href === import.meta.url;

if (isMain) {
  try {
    await startStandaloneWorker();
  } catch (error) {
    process.stderr.write(`standalone worker failed: code=${controlledErrorCode(error)}\n`);
    process.exit(1);
  }
}
