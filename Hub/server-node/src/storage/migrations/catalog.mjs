import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { MIGRATION_ERROR_CODES, MigrationError } from './errors.mjs';

const CURRENT_DIR = path.dirname(fileURLToPath(import.meta.url));
const SQL_DIR = path.join(CURRENT_DIR, 'sql');

export const EF_PRODUCT_VERSION = '10.0.13';
export const MIGRATIONS_HISTORY_TABLE = '__EFMigrationsHistory';

const DATA_MIGRATION_IDS = new Set([
  '20261021154815_AddProjectMembers',
  '20261021181313_AddAutomaticParticipation',
  '20261022123324_AddDirectConversations',
  '20261022134334_AddFreeCollaboration',
  '20261024053558_AddTeamRoles',
  '20261103165148_AddConversationBranches',
  '20261105165208_AddBranchGroupMessageNotifications',
  '20261108065925_TeamRolesPermissionsAndSkillRequests',
  '20261110110216_BranchRouteModelSettings',
  '20261111151334_AddBranchPermissionPolicies',
]);

const MIGRATION_IDS = [
  '20261021115849_InitialCreate',
  '20261021154815_AddProjectMembers',
  '20261021181313_AddAutomaticParticipation',
  '20261022121319_AddHarnessInteractions',
  '20261022123324_AddDirectConversations',
  '20261022134334_AddFreeCollaboration',
  '20261022171330_AddReceiverReports',
  '20261023130742_AddConnectorSecrets',
  '20261023175822_RemoveConnectorSecrets',
  '20261023175846_AddReceiverDiscovery',
  '20261024045119_AddProjectArchiveAndPin',
  '20261024053558_AddTeamRoles',
  '20261024060317_AddReceiverRuntimeAndThoughts',
  '20261025060702_AddMessageAttachments',
  '20261029161434_AddWorkspaceSessionBindings',
  '20261031053714_AddInteractionApprovalScopes',
  '20261031063206_AddInteractionOperationApprovals',
  '20261031101233_AddGroupMessageNotifications',
  '20261031113514_AddReceiverModelSettings',
  '20261031123920_AddReceiverLifetimeCostScopes',
  '20261101042342_AddTaskConversations',
  '20261101054208_AddReceiverTurnStops',
  '20261101073339_AddTaskAcceptanceCards',
  '20261101133056_AddReceiverExtensions',
  '20261101141718_AddSharedMcps',
  '20261103142045_AddReceiverWork',
  '20261103165148_AddConversationBranches',
  '20261104153138_AddConversationBranchDeletion',
  '20261104154937_AddBranchBrowsingPreference',
  '20261104164719_AddReceiverBackgroundTasks',
  '20261105114201_AddSessionTasks',
  '20261105130849_AddBranchSessions',
  '20261105165208_AddBranchGroupMessageNotifications',
  '20261106131900_AddSessionPermissionModes',
  '20261107070815_AddTeamUserCallName',
  '20261107080611_AddReceiverQuotas',
  '20261108065925_TeamRolesPermissionsAndSkillRequests',
  '20261108160532_AddProjectAvatar',
  '20261110110216_BranchRouteModelSettings',
  '20261110153000_LivePermissionModes',
  '20261111120334_AddReceiverEventFailures',
  '20261111151334_AddBranchPermissionPolicies',
  '20261120145528_AddReceiverUsageLedger',
  '20261120150155_AddFriendClones',
  '20261120150746_AddInteractionSteps',
  '20261120151523_AddReceiverUsagePerformance',
  '20261120160225_AddReceiverLaunchIntentFields',
  '20261121163126_AddConversationBranchWorkspace',
  '20261122053044_AddConversationReceiverRouting',
  '20261122081930_AddReceiverGroupWorkflows',
  '20261126145730_AddDecisionApi',
  '20261128070000_AddUnifiedExtensions',
  '20261129170000_AddKeyVault',
  '20261129200000_AddKeyVaultWebsiteAccounts',
  '20261129210000_AddKeyVaultWebsiteAccountHints',
];

/**
 * Ordered catalog of all 55 EF Core migrations matching `HarnessHub.Infrastructure/Migrations`.
 * @type {readonly { ordinal: number, id: string, name: string, fileName: string, sqlPath: string, hasDataMigration: boolean }[]}
 */
export const MIGRATIONS = Object.freeze(
  MIGRATION_IDS.map((id, idx) => {
    const ordinal = idx + 1;
    const prefix = String(ordinal).padStart(3, '0');
    const name = id.slice(id.indexOf('_') + 1);
    const fileName = `${prefix}_${id}.sql`;
    return Object.freeze({
      ordinal,
      id,
      name,
      fileName,
      sqlPath: path.join(SQL_DIR, fileName),
      hasDataMigration: DATA_MIGRATION_IDS.has(id),
    });
  }),
);

export const MIGRATION_BY_ID = new Map(MIGRATIONS.map((item) => [item.id, item]));
export const LATEST_MIGRATION_ID = MIGRATIONS[MIGRATIONS.length - 1].id;

/**
 * Complete list of the 64 SQLite tables expected after applying all 55 migrations.
 */
export const EXPECTED_TABLE_NAMES = Object.freeze([
  'access_tokens',
  'agents',
  'artifacts',
  'branch_permission_overrides',
  'branch_route_model_settings',
  'branch_sessions',
  'commands',
  'connectors',
  'conversation_branches',
  'decision_presets',
  'decision_project_rules',
  'decision_providers',
  'decision_tenant_settings',
  'discovered_receivers',
  'events',
  'execution_approvals',
  'execution_spans',
  'friend_clone_names',
  'friend_clones',
  'handoffs',
  'hub_instance',
  'inbox',
  'interactions',
  'key_vault_audit_logs',
  'key_vault_entries',
  'key_vault_grants',
  'key_vault_secrets',
  'key_vault_usage_logs',
  'message_attachments',
  'message_thoughts',
  'messages',
  'participation_receipts',
  'project_members',
  'projects',
  'receiver_background_tasks',
  'receiver_cost_scopes',
  'receiver_credentials',
  'receiver_endpoints',
  'receiver_event_failures',
  'receiver_extension_catalogs',
  'receiver_leases',
  'receiver_model_settings',
  'receiver_quota_states',
  'receiver_reports',
  'receiver_runtime_snapshots',
  'receiver_skill_requests',
  'receiver_turn_stops',
  'receiver_usage_entries',
  'receiver_work',
  'resource_claims',
  'reviews',
  'runs',
  'session_tasks',
  'shared_mcps',
  'shared_skill_files',
  'shared_skills',
  'task_dependencies',
  'task_proposals',
  'task_waits',
  'tasks',
  'team_roles',
  'teams',
  'telemetry_reports',
  'usage_groups',
]);

const sqlCache = new Map();

/**
 * Resolve a target migration id (defaulting to the latest migration) into its descriptor.
 * @param {string | null | undefined} targetMigrationId
 */
export function resolveTargetMigration(targetMigrationId) {
  if (targetMigrationId === undefined || targetMigrationId === null) {
    return MIGRATIONS[MIGRATIONS.length - 1];
  }
  const found = MIGRATION_BY_ID.get(targetMigrationId);
  if (!found) {
    throw new MigrationError(
      MIGRATION_ERROR_CODES.UnknownTargetMigration,
      `Unknown target migration id: "${targetMigrationId}".`,
      { details: { targetMigrationId } },
    );
  }
  return found;
}

/**
 * Load and cache the SQL script for a migration descriptor or migration id.
 * @param {string | { id: string, sqlPath: string }} migrationOrId
 * @returns {string}
 */
export function getMigrationSql(migrationOrId) {
  const migration = typeof migrationOrId === 'string'
    ? resolveTargetMigration(migrationOrId)
    : migrationOrId;
  let cached = sqlCache.get(migration.id);
  if (cached === undefined) {
    cached = fs.readFileSync(migration.sqlPath, 'utf8');
    sqlCache.set(migration.id, cached);
  }
  return cached;
}
