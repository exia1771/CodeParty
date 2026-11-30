export {
  PLATFORM_CAPABILITIES,
  POSIX_SECURITY_BACKEND,
  TenantRuntimeError,
  UNSUPPORTED_WINDOWS_SECURITY_BACKEND,
  createConnectorToken,
  createDesktopTenantToken,
  ensureLockDirectory,
  ensurePrivateDirectory,
  formatGuidN,
  normalizeGuidD,
  readOrCreateDesktopToken,
  resolveSecurityBackend,
  sha256Hex,
  timingSafeHashMatch,
  tryReadTenantToken,
  validatePrivateDirectoryPermissions,
  validatePrivateFilePermissions,
  writeProtectedFile,
} from './data-directory.mjs';

export {
  WINDOWS_ALLOWED_WELL_KNOWN_SIDS,
  WINDOWS_FORBIDDEN_SIDS,
  WINDOWS_SENSITIVE_RIGHTS_MASK,
  buildWindowsSecurityCommandScript,
  createWindowsSecurityBackend,
  encodePowerShellUtf16Base64,
  parseWindowsAclFailure,
  resolveWindowsPowerShellExecutable,
} from './windows-security.mjs';

export {
  INSTANCE_LOCK_FILE,
  acquireInstanceLock,
  withInstanceLock,
} from './instance-lock.mjs';

export {
  MAX_TENANTS,
  TenantRegistry,
} from './tenant-registry.mjs';

export {
  DIAGNOSTIC_PREFIX,
  MAX_DIAGNOSTIC_LINE_LENGTH,
  createDiagnosticDrain,
  createEphemeralWorkerCertificate,
  createPinnedWorkerAgent,
  findAvailableLoopbackPort,
  parseWorkerDiagnosticLine,
  pinnedWorkerGet,
  takeWorkerCertificateFromEnv,
  takeWorkerKeyFromEnv,
} from './worker-transport.mjs';

export {
  DEFAULT_DIAGNOSTIC_DRAIN_MS,
  DEFAULT_FINAL_KILL_MS,
  DEFAULT_GRACEFUL_STOP_MS,
  DEFAULT_READY_POLL_MS,
  DEFAULT_READY_TIMEOUT_MS,
  MAX_CONCURRENT_STARTUP_SLOTS,
  TenantWorkers,
  WORKER_LIFECYCLE_CAPABILITIES,
  buildSanitizedWorkerEnv,
  watchParentStdinLifetime,
} from './tenant-workers.mjs';

export {
  WORKER_INSTANCE_ENV,
  buildWindowsProcessTreeScript,
  captureWorkerTreeTracker,
  collectProcessTreeSnapshot,
  collectVerifiedLinuxTree,
  markWorkerRootExited,
  parseLinuxProcStat,
  parseWindowsTreeResult,
  readLinuxProcessTable,
  sanitizePowerShellErrorCategory,
  terminateProcessTree,
} from './process-tree.mjs';

export {
  WINDOWS_STOP_EVENT_PREFIX,
  buildWindowsStopSignalScript,
  createServerStopSignal,
  formatWindowsStopEventName,
  normalizeStopSignalDirectory,
  requestServerStop,
} from './stop-signal.mjs';
