export {
  PLATFORM_CAPABILITIES,
  TenantRuntimeError,
  createConnectorToken,
  createDesktopTenantToken,
  ensurePrivateDirectory,
  formatGuidN,
  normalizeGuidD,
  readOrCreateDesktopToken,
  sha256Hex,
  timingSafeHashMatch,
  tryReadTenantToken,
  validatePrivateFilePermissions,
  writeProtectedFile,
} from './data-directory.mjs';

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
  DEFAULT_FINAL_KILL_MS,
  DEFAULT_GRACEFUL_STOP_MS,
  DEFAULT_READY_POLL_MS,
  DEFAULT_READY_TIMEOUT_MS,
  MAX_CONCURRENT_STARTUP_SLOTS,
  TenantWorkers,
  buildSanitizedWorkerEnv,
  watchParentStdinLifetime,
} from './tenant-workers.mjs';
