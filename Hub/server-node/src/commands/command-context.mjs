import crypto from 'node:crypto';
import { Fail } from '../contracts/errors.mjs';
import { formatUtcTimestamp } from '../contracts/json.mjs';
import { normalizeGuidD } from '../tenant/data-directory.mjs';

const EMPTY_GUID = '00000000-0000-0000-0000-000000000000';
const TASK_PARTICIPATION_PERMISSIONS = new Set([
  'runs.execute',
  'tasks.create',
  'tasks.delegate',
  'tasks.control',
  'tasks.finalize',
]);

/**
 * Transaction-scoped execution context passed to every command handler inside `BEGIN IMMEDIATE`,
 * matching `HarnessHub.Application.Commands.CommandContext`.
 */
export class CommandContext {
  #db;
  #principal;
  #projectId;
  #nowIso;
  #nowMs;
  #commandId;
  #requestId;
  #signal;
  #assertWritable;
  #events = [];
  #inbox = [];
  #inboxWakes = new Map();
  #selectedRecipients = new Map();
  #eventBranches = new WeakMap();
  #branch = null;
  #flushed = false;

  /**
   * @param {{
   *   db: import('node:sqlite').DatabaseSync,
   *   principal: ReturnType<import('./principal.mjs').createExecutionPrincipal>,
   *   projectId?: string | null,
   *   now?: Date | number,
   *   commandId: string,
   *   requestId: string,
   *   signal?: AbortSignal | null,
   *   assertWritable?: (() => void) | null,
   * }} init
   */
  constructor(init) {
    this.#db = init.db;
    this.#principal = init.principal;
    this.#projectId = init.projectId ? normalizeGuidD(init.projectId) : null;
    this.#nowIso = formatUtcTimestamp(init.now ?? new Date());
    this.#nowMs = Date.parse(this.#nowIso);
    this.#commandId = init.commandId;
    this.#requestId = init.requestId;
    this.#signal = init.signal ?? null;
    this.#assertWritable = init.assertWritable ?? null;
  }

  get db() {
    return this.#db;
  }

  get principal() {
    return this.#principal;
  }

  get projectId() {
    return this.#projectId;
  }

  get nowIso() {
    return this.#nowIso;
  }

  get nowMs() {
    return this.#nowMs;
  }

  get commandId() {
    return this.#commandId;
  }

  get requestId() {
    return this.#requestId;
  }

  get signal() {
    return this.#signal;
  }

  get events() {
    return this.#events;
  }

  get branch() {
    return this.#branch;
  }

  set branch(branchId) {
    this.#branch = branchId ? normalizeGuidD(branchId) : null;
  }

  get inboxWakes() {
    return Array.from(this.#inboxWakes.values());
  }

  get hasTaskParticipation() {
    if (this.#principal.isAdmin) return true;
    for (const permission of TASK_PARTICIPATION_PERMISSIONS) {
      if (this.#principal.hasPermission(permission)) return true;
    }
    return false;
  }

  assertWritable() {
    this.#assertWritable?.();
  }

  requirePermission(permission) {
    if (!this.#principal.hasPermission(permission)) {
      throw Fail.forbidden(`The authenticated member lacks ${permission}.`);
    }
  }

  requireAdmin() {
    if (!this.#principal.isAdmin) {
      throw Fail.forbidden('This action is only available to the local administrator.');
    }
  }

  requireOwnerOrAdmin(task) {
    if (this.#principal.isAdmin) return;
    const owner = task?.owner_agent_id ? normalizeGuidD(task.owner_agent_id) : null;
    if (!owner || owner !== this.#principal.agentId) {
      throw Fail.forbidden('Only the task owner or the local administrator may perform this action.');
    }
    if (!this.hasTaskParticipation) {
      throw Fail.forbidden('The task owner no longer has execution or task-coordination permission for this action.');
    }
  }

  /**
   * Queue an event scoped to `this.projectId` and record unique inbox recipients.
   * Events remain in-memory and uncommitted until `flushEvents()` + outer `COMMIT`.
   *
   * @param {string} type
   * @param {string} entityId
   * @param {number | null} entityVersion
   * @param {unknown} payload
   * @param {...string} notifyAgentIds
   */
  emit(type, entityId, entityVersion, payload, ...notifyAgentIds) {
    if (!this.#projectId) {
      throw new Error('Project-scoped events require a projectId.');
    }
    return this.emitFor(this.#projectId, type, entityId, entityVersion, payload, ...notifyAgentIds);
  }

  /**
   * Queue an event for a specified `projectId` inside this same write transaction.
   *
   * @param {string} projectId
   * @param {string} type
   * @param {string} entityId
   * @param {number | null} entityVersion
   * @param {unknown} payload
   * @param {...string} notifyAgentIds
   */
  emitFor(projectId, type, entityId, entityVersion, payload, ...notifyAgentIds) {
    if (this.#flushed) {
      throw new Error('Cannot emit additional events after flushEvents() has executed.');
    }
    const normProjectId = normalizeGuidD(projectId);
    const normEntityId = normalizeGuidD(entityId) ?? String(entityId);
    if (!normProjectId) {
      throw Fail.validation('Event requires a valid projectId.', 'project_id');
    }

    const record = {
      seq: null,
      eventId: crypto.randomUUID(),
      projectId: normProjectId,
      type: String(type),
      entityId: normEntityId,
      entityVersion: entityVersion === undefined ? null : entityVersion,
      payloadJson: JSON.stringify(payload ?? {}),
      causedByCommandId: this.#commandId,
      createdAt: this.#nowIso,
    };

    this.#events.push(record);
    const seenRecipients = new Set();
    for (const candidate of notifyAgentIds) {
      const recipient = normalizeGuidD(candidate);
      if (recipient && recipient !== EMPTY_GUID && !seenRecipients.has(recipient)) {
        seenRecipients.add(recipient);
        this.#inbox.push({
          eventRecord: record,
          recipientAgentId: recipient,
          membershipId: null,
          connectorId: null,
        });
      }
    }
    return record;
  }

  /**
   * Persist an opt-in ambient delivery route against the active event record
   * (`CommandContext.NotifyAmbient`).
   * @param {ReturnType<CommandContext['emitFor']>} record
   * @param {string} recipientAgentId
   * @param {string} membershipId
   * @param {string} connectorId
   */
  notifyAmbient(record, recipientAgentId, membershipId, connectorId) {
    const recipient = normalizeGuidD(recipientAgentId);
    const membership = normalizeGuidD(membershipId);
    const connector = normalizeGuidD(connectorId);
    if (!this.#events.includes(record) || !recipient || !membership || !connector) {
      throw new Error('An ambient delivery requires a current event and complete route.');
    }
    this.#inbox.push({
      eventRecord: record,
      recipientAgentId: recipient,
      membershipId: membership,
      connectorId: connector,
    });
  }

  /**
   * Bind a branch identifier to an event emitted in this transaction and optionally resolve/filter
   * route delivery via a caller-supplied branch session callback (`CommandContext.DeliverInBranch`).
   *
   * @param {ReturnType<CommandContext['emitFor']>} record
   * @param {string} branchId
   * @param {(delivery: { recipientAgentId: string, membershipId: string | null, connectorId: string | null, member: Record<string, unknown> | null }) => boolean} [shouldDeliver]
   */
  deliverInBranch(record, branchId, shouldDeliver = null) {
    if (!this.#events.includes(record)) {
      throw new Error('Only an event of this command can be delivered.');
    }
    const normBranch = normalizeGuidD(branchId);
    if (!normBranch) {
      throw Fail.validation('DeliverInBranch requires a valid branchId.', 'branch_id');
    }
    this.#eventBranches.set(record, normBranch);

    const lookupMember = this.#db.prepare(
      'SELECT project_id, agent_id, membership_id, participation_connector_id FROM project_members WHERE project_id = ? AND agent_id = ?;',
    );
    const filtered = [];
    for (const item of this.#inbox) {
      if (item.eventRecord !== record) {
        filtered.push(item);
        continue;
      }
      const member = lookupMember.get(record.projectId, item.recipientAgentId) ?? null;
      if (item.connectorId === null) {
        this.#selectedRecipients.set(`${record.projectId}:${item.recipientAgentId}`, member);
      }
      if (typeof shouldDeliver === 'function' && !shouldDeliver({ ...item, member })) {
        continue;
      }
      filtered.push(item);
    }
    this.#inbox = filtered;
  }

  /**
   * Insert all queued `events` (assigning autoincrement `seq`) and deduplicated `inbox` rows
   * inside the active SQLite transaction (`CommandContext.FlushEventsAsync`), returning highest `seq` or `0`.
   *
   * @param {string | null} [causedByCommandIdOverride] Pass `null` for system sweeps when desired
   * @returns {number}
   */
  flushEvents(causedByCommandIdOverride = undefined) {
    if (this.#flushed) {
      return this.#events.reduce((max, e) => (e.seq !== null && e.seq > max ? e.seq : max), 0);
    }
    this.#flushed = true;
    if (this.#events.length === 0) {
      return 0;
    }

    const insertEventStmt = this.#db.prepare(
      `INSERT INTO events (
         event_id, project_id, type, entity_id, entity_version, payload_json, caused_by_command_id, created_at
       ) VALUES (?, ?, ?, ?, ?, ?, ?, ?)
       RETURNING seq;`,
    );

    let maxSeq = 0;
    for (const record of this.#events) {
      const causedBy = causedByCommandIdOverride === undefined
        ? record.causedByCommandId
        : causedByCommandIdOverride;
      const inserted = insertEventStmt.get(
        record.eventId,
        record.projectId,
        record.type,
        record.entityId,
        record.entityVersion,
        record.payloadJson,
        causedBy,
        record.createdAt,
      );
      record.seq = Number(inserted.seq);
      if (record.seq > maxSeq) maxSeq = record.seq;
    }

    // Deduplicate pending inbox entries by `(recipientAgentId, eventSeq)` matching `.DistinctBy`.
    const seenInboxKeys = new Set();
    const pending = [];
    for (const entry of this.#inbox) {
      const key = `${entry.recipientAgentId}:${entry.eventRecord.seq}`;
      if (!seenInboxKeys.has(key)) {
        seenInboxKeys.add(key);
        pending.push(entry);
      }
    }

    const unresolvedProjects = new Set();
    const unresolvedAgents = new Set();
    for (const item of pending) {
      const cacheKey = `${item.eventRecord.projectId}:${item.recipientAgentId}`;
      if (item.connectorId === null && !this.#selectedRecipients.has(cacheKey)) {
        unresolvedProjects.add(item.eventRecord.projectId);
        unresolvedAgents.add(item.recipientAgentId);
      }
    }

    if (unresolvedProjects.size > 0 && unresolvedAgents.size > 0) {
      const projectArr = Array.from(unresolvedProjects);
      const agentArr = Array.from(unresolvedAgents);
      const pPlace = projectArr.map(() => '?').join(', ');
      const aPlace = agentArr.map(() => '?').join(', ');
      const rows = this.#db
        .prepare(
          `SELECT project_id, agent_id, participation_connector_id
             FROM project_members
            WHERE project_id IN (${pPlace}) AND agent_id IN (${aPlace});`,
        )
        .all(...projectArr, ...agentArr);
      for (const row of rows) {
        const cacheKey = `${normalizeGuidD(row.project_id)}:${normalizeGuidD(row.agent_id)}`;
        if (!this.#selectedRecipients.has(cacheKey)) {
          this.#selectedRecipients.set(cacheKey, row);
        }
      }
    }

    const insertInboxStmt = this.#db.prepare(
      `INSERT INTO inbox (
         id, recipient_agent_id, event_seq, membership_id, connector_id, branch_id, acknowledged_at
       ) VALUES (?, ?, ?, ?, ?, ?, NULL);`,
    );

    for (const item of pending) {
      const branchId = this.#eventBranches.get(item.eventRecord) ?? null;
      insertInboxStmt.run(
        crypto.randomUUID(),
        item.recipientAgentId,
        item.eventRecord.seq,
        item.membershipId ?? null,
        item.connectorId ?? null,
        branchId,
      );

      const memberRow = this.#selectedRecipients.get(`${item.eventRecord.projectId}:${item.recipientAgentId}`);
      const receiverConnectorId = item.connectorId
        ?? (memberRow?.participation_connector_id ? normalizeGuidD(memberRow.participation_connector_id) : null);
      if (receiverConnectorId) {
        this.#inboxWakes.set(`${receiverConnectorId}:${item.eventRecord.projectId}`, {
          connectorId: receiverConnectorId,
          projectId: item.eventRecord.projectId,
        });
      }
    }

    return maxSeq;
  }
}
