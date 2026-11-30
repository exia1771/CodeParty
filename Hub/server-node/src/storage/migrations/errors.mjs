/**
 * Error codes and structured error class for Hub Node.js SQLite migrations.
 */

export const MIGRATION_ERROR_CODES = Object.freeze({
  UnknownTargetMigration: 'MIGRATION_UNKNOWN_TARGET',
  UnknownAppliedMigrations: 'MIGRATION_UNKNOWN_APPLIED',
  DiscontinuousHistory: 'MIGRATION_DISCONTINUOUS_HISTORY',
  DowngradeNotSupported: 'MIGRATION_DOWNGRADE_NOT_SUPPORTED',
  UntrackedSchema: 'MIGRATION_UNTRACKED_SCHEMA',
  InconsistentHubInstance: 'MIGRATION_INCONSISTENT_HUB_INSTANCE',
  ForeignKeyViolation: 'MIGRATION_FOREIGN_KEY_VIOLATION',
  InvalidBackupPath: 'MIGRATION_INVALID_BACKUP_PATH',
  BackupNotFound: 'MIGRATION_BACKUP_NOT_FOUND',
  BackupCorrupted: 'MIGRATION_BACKUP_CORRUPTED',
  RestoreTargetBusy: 'MIGRATION_RESTORE_TARGET_BUSY',
  RestoreFailed: 'MIGRATION_RESTORE_FAILED',
  ExecutionFailed: 'MIGRATION_EXECUTION_FAILED',
});

/**
 * Structured migration error preserving diagnostic metadata and rollback state.
 */
export class MigrationError extends Error {
  /**
   * @param {string} code
   * @param {string} message
   * @param {{
   *   details?: Record<string, unknown> | null,
   *   cause?: unknown,
   *   restoredFromBackup?: boolean,
   *   backupPath?: string | null,
   *   rollbackError?: unknown,
   * }} [options]
   */
  constructor(code, message, options = {}) {
    super(message, options.cause !== undefined ? { cause: options.cause } : undefined);
    this.name = 'MigrationError';
    this.code = code;
    this.details = options.details ?? null;
    this.restoredFromBackup = options.restoredFromBackup ?? false;
    this.backupPath = options.backupPath ?? null;
    if (options.rollbackError !== undefined) {
      this.rollbackError = options.rollbackError;
    }
  }
}
