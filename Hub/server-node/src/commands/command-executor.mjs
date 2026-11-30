import crypto from 'node:crypto';
import { CONTRACT_INFO } from '../contracts/constants.mjs';
import { BUSINESS_ERROR_CODES, BusinessError, Fail } from '../contracts/errors.mjs';
import { normalizeGuidD } from '../tenant/data-directory.mjs';
import { CommandContext } from './command-context.mjs';
import {
  computeCommandRequestHash,
  findCommandRecord,
  insertCommandRecord,
  parseStoredCommandReplay,
} from './idempotency.mjs';
import { createEventNotifier, createReceiverInboxNotifier, RECEIVER_WORKSPACE_CHANNEL } from './notifiers.mjs';
import {
  ARCHIVE_OPERATIONS,
  DIRECT_CONVERSATION_OPERATIONS,
  OPERATION_PERMISSIONS,
  describeActionOutput,
  shouldWakeReceiverWorkspaceChannel,
  validateIdempotencyKey,
} from './operations.mjs';

const REPLAY_SAVEPOINT = 'hh_cmd_pre_replay';
const TASK_CONTROL_OPERATIONS = new Set([
  'receivers.report',
  'inbox.ack',
  'participation.receipt',
  'tasks.cancel',
  'runs.finish',
  'telemetry.report',
  'runs.mark_unknown',
  'resources.release',
  'admin.receivers.stop_turn',
  'admin.branches.rename',
  'admin.receivers.resume_turn',
  'receivers.thoughts',
  'admin.tasks.archive_conversation',
  'admin.tasks.restore_conversation',
  'admin.tasks.directory_unavailable',
  'interactions.delivery',
  'interactions.withdraw',
  'interactions.approval_finish',
  'interactions.approval_revoke',
]);

function throwIfAborted(signal, defaultMessage = 'Command execution was aborted.') {
  if (!signal?.aborted) return;
  const reason = signal.reason;
  if (reason instanceof Error) throw reason;
  if (typeof reason === 'string' && reason.trim().length > 0) {
    throw new BusinessError(BUSINESS_ERROR_CODES.ServiceUnreachable, reason);
  }
  const abortError = new Error(defaultMessage);
  abortError.name = 'AbortError';
  throw abortError;
}

function defaultTaskConversationFence(context, operation) {
  if (!context.projectId) return;
  const project = context.db
    .prepare(
      `SELECT id, conversation_kind, group_project_id, task_archived_at, task_directory_unavailable
         FROM projects WHERE id = ?;`,
    )
    .get(context.projectId);
  if (!project || project.conversation_kind !== 'task') return;

  const group = project.group_project_id
    ? context.db.prepare('SELECT id, archived_at, dispatch_paused FROM projects WHERE id = ?;').get(project.group_project_id)
    : null;
  if (!group || group.archived_at !== null) {
    throw Fail.notFound('Project');
  }
  if (!context.principal.isAdmin) {
    const member = context.principal.agentId
      ? context.db
          .prepare('SELECT 1 FROM project_members WHERE project_id = ? AND agent_id = ?;')
          .get(group.id, context.principal.agentId)
      : null;
    if (!context.principal.canAccess(group.id) || !member) {
      throw Fail.notFound('Project');
    }
  }
  if (!TASK_CONTROL_OPERATIONS.has(operation) && (project.task_archived_at !== null || project.task_directory_unavailable !== 0)) {
    throw new BusinessError(
      BUSINESS_ERROR_CODES.InvalidTransition,
      project.task_archived_at !== null
        ? 'The delegation is archived.'
        : 'The task directory is unavailable; explicitly restore the delegation before continuing.',
    );
  }
}

/**
 * Transactional SQLite command execution and idempotent persistence pipeline mirroring
 * `HarnessHub.Application.Commands.CommandExecutor`.
 *
 * Designed to compose directly with `WorkerStorageRuntime` (`withRead`/`withWrite` + OS lock + abort guards)
 * as well as standalone `SqliteSessionManager` sessions in tests.
 */
export class CommandExecutor {
  #storage;
  #accessor;
  #authenticator;
  #notifier;
  #inboxNotifier;
  #clock;
  #fences;

  /**
   * @param {{
   *   storage: { withRead: Function, withWrite: Function },
   *   authenticator?: { revalidate: (principal: any, opts?: any) => Promise<any> } | null,
   *   principalAccessor?: { readonly current: any } | null,
   *   notifier?: ReturnType<typeof createEventNotifier>,
   *   inboxNotifier?: ReturnType<typeof createReceiverInboxNotifier>,
   *   clock?: () => Date | number,
   *   fences?: {
   *     checkDirectory?: (ctx: { storage: any, projectId: string, now: Date | number, signal?: AbortSignal }) => Promise<void> | void,
   *     beforeReplayLookup?: (context: CommandContext, meta: { operation: string, payload: unknown, idempotencyKey: string }) => Promise<void> | void,
   *     afterAction?: (context: CommandContext, meta: { operation: string, payload: unknown, data: unknown }) => Promise<void> | void,
   *   },
   * }} options
   */
  constructor(options) {
    if (!options?.storage || typeof options.storage.withRead !== 'function' || typeof options.storage.withWrite !== 'function') {
      throw new Error('CommandExecutor requires a storage runtime or session manager providing withRead and withWrite.');
    }
    this.#storage = options.storage;
    this.#accessor = options.principalAccessor ?? null;
    this.#authenticator = options.authenticator ?? null;
    this.#notifier = options.notifier ?? createEventNotifier();
    this.#inboxNotifier = options.inboxNotifier ?? createReceiverInboxNotifier();
    this.#clock = options.clock ?? (() => new Date());
    this.#fences = options.fences ?? {};
  }

  get notifier() {
    return this.#notifier;
  }

  get inboxNotifier() {
    return this.#inboxNotifier;
  }

  /**
   * Execute a project-scoped command inside `BEGIN IMMEDIATE` with idempotency deduplication.
   */
  async execute(input) {
    if (!input || input.projectId === null || input.projectId === undefined) {
      throw Fail.validation('projectId is required for project-scoped commands.', 'project_id');
    }
    return this.#executeCore({ ...input, projectId: input.projectId });
  }

  /**
   * Execute an optional-project administrative command (`ExecuteAdminAsync`).
   */
  async executeAdmin(input) {
    const resolvedPrincipal = input?.principal ?? this.#accessor?.current;
    if (!resolvedPrincipal?.isAdmin) {
      throw Fail.forbidden('This action is only available to the local administrator.');
    }
    return this.#executeCore({
      ...input,
      principal: resolvedPrincipal,
      projectId: input.projectId ?? null,
    });
  }

  /**
   * Execute a global connector/admin command without project scope (`ExecuteGlobalAsync`).
   */
  async executeGlobal(input) {
    return this.#executeCore({
      ...input,
      projectId: null,
    });
  }

  /**
   * Execute a Hub-initiated maintenance transaction (`ExecuteSystemAsync`): writes events & inbox
   * under local admin privilege without inserting a `commands` ledger row.
   */
  async executeSystem(input) {
    const { action, principal: explicitPrincipal, signal } = input ?? {};
    throwIfAborted(signal);
    if (typeof action !== 'function') {
      throw new TypeError('executeSystem requires an action callback.');
    }
    const principal = explicitPrincipal ?? this.#accessor?.current;
    if (!principal?.isAdmin) {
      throw Fail.forbidden('Only the local Hub may run maintenance.');
    }

    const { cursor, events, inboxWakes } = await this.#storage.withWrite(
      async (db, txMeta) => {
        const opSignal = txMeta?.signal ?? signal ?? null;
        const assertWritable = () => {
          throwIfAborted(signal);
          txMeta?.assertWritable?.();
        };
        assertWritable();

        const context = new CommandContext({
          db,
          principal,
          projectId: null,
          now: this.#clock(),
          commandId: crypto.randomUUID(),
          requestId: `sys-${crypto.randomUUID().replaceAll('-', '')}`,
          signal: opSignal,
          assertWritable,
        });

        await action(context);
        assertWritable();

        const eventCursor = context.flushEvents(null);
        assertWritable();

        return {
          cursor: eventCursor,
          events: context.events,
          inboxWakes: context.inboxWakes,
        };
      },
      { signal },
    );

    const notifiedProjects = new Set();
    for (const event of events) {
      if (!notifiedProjects.has(event.projectId)) {
        notifiedProjects.add(event.projectId);
        this.#notifier.notify(event.projectId, cursor);
      }
    }
    if (events.some((event) => event.type === 'receiver.session_closed')) {
      this.#notifier.notify(RECEIVER_WORKSPACE_CHANNEL, cursor);
    }
    for (const wake of inboxWakes) {
      this.#inboxNotifier.notify(wake.connectorId, wake.projectId);
    }

    return cursor;
  }

  async #executeCore(input) {
    const {
      operation,
      projectId = null,
      idempotencyKey,
      payload = {},
      rawPayloadJson = null,
      requestIdentity = undefined,
      contractVersion = CONTRACT_INFO.version,
      action,
      requestId = null,
      storageTransform = null,
      replayNormalizeData = null,
      signal = null,
      authorize = null,
      principal: explicitPrincipal = undefined,
    } = input ?? {};

    throwIfAborted(signal);
    if (typeof operation !== 'string' || operation.trim().length === 0) {
      throw Fail.validation('operation is required.', 'operation');
    }
    if (typeof action !== 'function') {
      throw new TypeError('CommandExecutor requires an action handler.');
    }
    validateIdempotencyKey(idempotencyKey);

    let normalizedProjectId = null;
    if (projectId !== null && projectId !== undefined) {
      normalizedProjectId = normalizeGuidD(projectId);
      if (!normalizedProjectId) {
        throw Fail.validation('project_id must be a non-empty UUID.', 'project_id');
      }
    }

    let principal = explicitPrincipal ?? this.#accessor?.current;
    if (!principal) {
      throw new BusinessError(BUSINESS_ERROR_CODES.Unauthenticated, 'An authenticated principal is required.');
    }
    if (this.#authenticator) {
      principal = await this.#authenticator.revalidate(principal, { signal });
    }
    throwIfAborted(signal);

    // 1. Project allowlist & persisted project scope checks BEFORE permission & replay checks.
    if (!principal.isAdmin && normalizedProjectId !== null && !principal.canAccess(normalizedProjectId)) {
      throw Fail.notFound('Project');
    }

    if (normalizedProjectId !== null) {
      await this.#storage.withRead(
        (db) => {
          const project = db
            .prepare('SELECT id, direct_agent_id, archived_at FROM projects WHERE id = ?;')
            .get(normalizedProjectId);
          if (!project) {
            throw Fail.notFound('Project');
          }
          if (project.archived_at !== null && !ARCHIVE_OPERATIONS.has(operation)) {
            throw Fail.notFound('Project');
          }
          if (project.direct_agent_id !== null && !DIRECT_CONVERSATION_OPERATIONS.has(operation)) {
            throw new BusinessError(
              BUSINESS_ERROR_CODES.InvalidTransition,
              'A direct conversation only supports chat and participation; task, run and group operations are not available.',
            );
          }
        },
        { signal },
      );
    }

    // 2. Operation-level permission check BEFORE idempotency replay so downgraded connectors cannot replay.
    if (!principal.isAdmin && Object.hasOwn(OPERATION_PERMISSIONS, operation)) {
      const requiredPermission = OPERATION_PERMISSIONS[operation];
      if (!principal.hasPermission(requiredPermission)) {
        throw Fail.forbidden(`The authenticated member lacks ${requiredPermission}.`);
      }
    }

    const requestHash = computeCommandRequestHash({
      projectId: normalizedProjectId,
      contractVersion,
      operation,
      payload,
      requestIdentity,
      rawPayloadJson,
    });
    const commandId = crypto.randomUUID();
    const effectiveRequestId = requestId ?? `req-${crypto.randomUUID().replaceAll('-', '')}`;

    if (normalizedProjectId !== null && typeof this.#fences.checkDirectory === 'function') {
      await this.#fences.checkDirectory({
        storage: this.#storage,
        projectId: normalizedProjectId,
        now: this.#clock(),
        signal,
      });
    }
    throwIfAborted(signal);

    // 3. Single serialized BEGIN IMMEDIATE write transaction spanning fences, authorize,
    //    idempotency lookup/insert, mutations, events, and inbox records.
    const txOutcome = await this.#storage.withWrite(
      async (db, txMeta) => {
        const opSignal = txMeta?.signal ?? signal ?? null;
        const assertWritable = () => {
          throwIfAborted(signal);
          txMeta?.assertWritable?.();
        };
        assertWritable();

        const context = new CommandContext({
          db,
          principal,
          projectId: normalizedProjectId,
          now: this.#clock(),
          commandId,
          requestId: effectiveRequestId,
          signal: opSignal,
          assertWritable,
        });

        // Establish savepoint before pre-replay hooks so an idempotent replay cleanly discards any
        // tentative writes from pre-replay participant preparation, mirroring EF Core DisposeAsync rollback.
        db.exec(`SAVEPOINT ${REPLAY_SAVEPOINT};`);

        defaultTaskConversationFence(context, operation);
        if (typeof this.#fences.beforeReplayLookup === 'function') {
          await this.#fences.beforeReplayLookup(context, { operation, payload, idempotencyKey });
        }
        if (typeof authorize === 'function') {
          await authorize(context);
        }
        assertWritable();

        const existing = findCommandRecord(db, principal.principalId, idempotencyKey);
        if (existing) {
          if (existing.requestHash !== requestHash) {
            throw Fail.idempotencyConflict();
          }
          db.exec(`ROLLBACK TO SAVEPOINT ${REPLAY_SAVEPOINT};`);
          db.exec(`RELEASE SAVEPOINT ${REPLAY_SAVEPOINT};`);
          const replay = parseStoredCommandReplay(existing.responseJson, replayNormalizeData);
          return { replayed: true, result: replay, events: [], cursor: replay.event_cursor, inboxWakes: [] };
        }

        db.exec(`RELEASE SAVEPOINT ${REPLAY_SAVEPOINT};`);

        const data = await action(context);
        if (data === undefined || data === null) {
          throw new Error(`Command handler for "${operation}" must return a non-null result object.`);
        }
        assertWritable();

        if (typeof this.#fences.afterAction === 'function') {
          await this.#fences.afterAction(context, { operation, payload, data });
        }

        if (normalizedProjectId !== null && context.events.length > 0) {
          const scopeProject = db
            .prepare('SELECT id, group_project_id, root_task_id FROM projects WHERE id = ?;')
            .get(normalizedProjectId);
          if (scopeProject?.group_project_id && scopeProject.root_task_id) {
            context.emitFor(
              scopeProject.group_project_id,
              'task.conversation_updated',
              scopeProject.root_task_id,
              null,
              {
                task_id: scopeProject.root_task_id,
                conversation_project_id: scopeProject.id,
              },
            );
          }
        }

        const cursor = context.flushEvents();
        assertWritable();

        const result = {
          request_id: effectiveRequestId,
          command_id: commandId,
          data,
          event_cursor: cursor,
        };
        const storedData = typeof storageTransform === 'function' ? storageTransform(data) : data;
        const storedEnvelope = {
          request_id: effectiveRequestId,
          command_id: commandId,
          data: storedData,
          event_cursor: cursor,
        };
        const output = principal.isAdmin ? null : describeActionOutput(operation, data);

        insertCommandRecord(db, {
          id: commandId,
          principalId: principal.principalId,
          operation,
          idempotencyKey,
          requestHash,
          responseJson: JSON.stringify(storedEnvelope),
          eventCursor: cursor,
          createdAt: context.nowIso,
          projectId: normalizedProjectId,
          entityKind: output?.kind ?? null,
          entityId: output?.id ?? null,
        });

        assertWritable();

        return {
          replayed: false,
          result,
          events: context.events,
          cursor,
          inboxWakes: context.inboxWakes,
        };
      },
      { signal },
    );

    // 4. Wake subscribers ONLY after SQLite COMMIT has succeeded (never on replay, conflict, or rollback).
    if (!txOutcome.replayed) {
      const notifiedProjects = new Set();
      for (const event of txOutcome.events) {
        if (!notifiedProjects.has(event.projectId)) {
          notifiedProjects.add(event.projectId);
          this.#notifier.notify(event.projectId, txOutcome.cursor);
        }
      }
      if (shouldWakeReceiverWorkspaceChannel(operation, txOutcome.events)) {
        this.#notifier.notify(RECEIVER_WORKSPACE_CHANNEL, txOutcome.cursor);
      }
      for (const wake of txOutcome.inboxWakes) {
        this.#inboxNotifier.notify(wake.connectorId, wake.projectId);
      }
    }

    return txOutcome.result;
  }
}
