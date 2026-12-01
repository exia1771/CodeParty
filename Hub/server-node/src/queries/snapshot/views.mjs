/**
 * DTO projections and Desktop capability filtering for `ProjectSnapshotView`
 * matching `QueryService.Runtime.cs`, `Projections.cs`, and `DesktopEndpointExtensions.cs`.
 */
import { toMessageView } from '../messages/views.mjs';
import {
  projectDesktopMembersResult,
  projectDesktopProjectsResult,
  toProjectView,
} from '../projects/views.mjs';
import {
  exactInteger,
  readGuid,
  readInt,
  readTimestamp,
  toWireTaskState,
} from './schema.mjs';

export { toMessageView, toProjectView };

const UNKNOWN_USAGE_METRIC = Object.freeze({
  value: null,
  quality: 'unknown',
  completeness: 'unknown',
});

/**
 * Build the empty `UsageSummaryView` for a project with zero telemetry runs
 * matching `UsageAggregation.ToSummary(AggregateUsage([]), "project", projectId, null)`.
 *
 * @param {string} projectId
 * @returns {Record<string, unknown>}
 */
export function createEmptyUsageSummary(projectId) {
  return {
    input_tokens: { ...UNKNOWN_USAGE_METRIC },
    output_tokens: { ...UNKNOWN_USAGE_METRIC },
    total_tokens: { ...UNKNOWN_USAGE_METRIC },
    cost_by_currency: [],
    context: null,
    scope: 'project',
    scope_id: projectId,
    as_of: null,
  };
}

/**
 * Map one `tasks` row to `TaskSummaryView` matching `Projections.ToSummary`
 * plus `QueryService.ToTaskSummary`.
 *
 * @param {Record<string, unknown>} row
 * @param {{
 *   ownerName?: string | null,
 *   taskProject?: Record<string, unknown> | null,
 * }} [context]
 * @returns {Record<string, unknown>}
 */
export function toTaskSummaryView(row, { ownerName = null, taskProject = null } = {}) {
  const isTaskConversation = taskProject?.conversation_kind === 'task';
  return {
    description: typeof row.description === 'string' ? row.description : null,
    conversation_project_id: isTaskConversation ? readGuid(taskProject.id) : null,
    archived_at: readTimestamp(row.archived_at) ?? readTimestamp(taskProject?.task_archived_at),
    task_id: readGuid(row.id),
    project_id: readGuid(row.project_id),
    parent_task_id: readGuid(row.parent_task_id),
    root_task_id: readGuid(row.root_task_id),
    title: typeof row.title === 'string' ? row.title : '',
    owner_agent_id: readGuid(row.owner_agent_id),
    owner_name: ownerName ?? null,
    state: toWireTaskState(row.state),
    version: readInt(row.version, 1),
    blocking_reason: typeof row.blocking_reason === 'string' ? row.blocking_reason : null,
    current_artifact_id: readGuid(row.current_artifact_id),
    created_at: readTimestamp(row.created_at),
  };
}

/**
 * Assemble one complete `ProjectSnapshotView` aligned with `RuntimeViewDtos.cs`.
 *
 * @param {{
 *   activeReceiverTurns?: unknown[],
 *   project: Record<string, unknown>,
 *   members: Array<Record<string, unknown>>,
 *   recentMessages: Array<Record<string, unknown>>,
 *   tasks: Array<Record<string, unknown>>,
 *   activeRuns?: unknown[],
 *   usage: Record<string, unknown>,
 *   eventCursor: number | bigint | import('../../contracts/json.mjs').RawJsonNumber,
 *   generatedAt: string,
 * }} parts
 * @returns {Record<string, unknown>}
 */
export function toProjectSnapshotView({
  activeReceiverTurns = [],
  project,
  members,
  recentMessages,
  tasks,
  activeRuns = [],
  usage,
  eventCursor = 0,
  generatedAt,
}) {
  return {
    active_receiver_turns: Array.isArray(activeReceiverTurns) ? activeReceiverTurns : [],
    project,
    members: Array.isArray(members) ? members : [],
    recent_messages: Array.isArray(recentMessages) ? recentMessages : [],
    tasks: Array.isArray(tasks) ? tasks : [],
    active_runs: Array.isArray(activeRuns) ? activeRuns : [],
    usage,
    event_cursor: exactInteger(eventCursor),
    generated_at: generatedAt,
  };
}

function projectMessageItemsForSnapshot(items, capabilities = {}) {
  if (!Array.isArray(items) || items.length === 0) return items;
  const stripConnectorName = capabilities?.receiver_group_workflows !== true;
  const stripExtensionMentions = capabilities?.unified_extensions !== true;
  if (!stripConnectorName && !stripExtensionMentions) return items;
  return items.map((item) => {
    const hasConnector = stripConnectorName && Object.hasOwn(item, 'author_connector_name');
    const hasExtensions = stripExtensionMentions && Object.hasOwn(item, 'extension_mentions');
    if (!hasConnector && !hasExtensions) return item;
    const copy = { ...item };
    if (hasConnector) delete copy.author_connector_name;
    if (hasExtensions) delete copy.extension_mentions;
    return copy;
  });
}

/**
 * Apply WPF/Desktop capability suppressions to `ProjectSnapshotView` matching
 * `DesktopEndpointExtensions`:
 * - `receiver_group_workflows`: `project.receivers_locked`, `members[].historical_runtime`,
 *   `recent_messages[].author_connector_name`
 * - `unified_extensions`: `recent_messages[].extension_mentions`
 * - `conversation_features`: `members[].{scope_branch_id,source_agent_id,clone_start_state,clone_start_detail}`
 * - `receiver_display_metadata`: `members[].quota.sources[].snapshot.meters[].{label_key,label_subject}`
 *
 * `DesktopMessageReceipts` does NOT wrap `ProjectSnapshotView`.
 *
 * @param {Record<string, unknown>} snapshot
 * @param {Record<string, unknown>} [capabilities]
 * @returns {Record<string, unknown>}
 */
export function projectDesktopSnapshotResult(snapshot, capabilities = {}) {
  const allowWorkflows = capabilities?.receiver_group_workflows === true;
  const allowUnified = capabilities?.unified_extensions === true;
  const allowConversation = capabilities?.conversation_features === true;
  const allowDisplayMetadata = capabilities?.receiver_display_metadata === true;

  if (allowWorkflows && allowUnified && allowConversation && allowDisplayMetadata) {
    return snapshot;
  }

  const projectedProject = snapshot.project
    ? projectDesktopProjectsResult({ projects: [snapshot.project] }, capabilities).projects[0]
    : snapshot.project;

  const projectedMembers = Array.isArray(snapshot.members)
    ? projectDesktopMembersResult({ members: snapshot.members }, capabilities).members
    : snapshot.members;

  const projectedMessages = projectMessageItemsForSnapshot(snapshot.recent_messages, capabilities);

  return {
    ...snapshot,
    project: projectedProject,
    members: projectedMembers,
    recent_messages: projectedMessages,
  };
}
