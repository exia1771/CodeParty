export {
  MIGRATION_ERROR_CODES,
  MigrationError,
} from './errors.mjs';

export {
  EF_PRODUCT_VERSION,
  EXPECTED_TABLE_NAMES,
  LATEST_MIGRATION_ID,
  MIGRATIONS,
  MIGRATIONS_HISTORY_TABLE,
  MIGRATION_BY_ID,
  getMigrationSql,
  resolveTargetMigration,
} from './catalog.mjs';

export {
  AUTO_TITLE_MAX_LENGTH,
  EMPTY_GUID,
  applyStorageBackfills,
  backfillConversationBranchAutoTitles,
  backfillLegacyMemberships,
  deriveAutoTitle,
  ensureHubInstance,
  formatUtcTimestamp,
} from './backfill.mjs';

export {
  applyMigrations,
  ensureMigrationsHistoryTable,
  getAppliedMigrations,
  getMigrationPlan,
  initializeStorageDatabase,
  isStorageReady,
  listUserTables,
  tableExists,
} from './migrator.mjs';

export {
  createDatabaseBackup,
  initializeStorageFile,
  restoreDatabaseBackup,
  verifyDatabaseBackup,
} from './backup.mjs';
