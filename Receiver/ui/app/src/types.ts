// Shapes returned by ui/server.mjs (collectState). Only what the page reads.
export type Tone = 'ok' | 'wait' | 'warn' | 'error' | 'off';

export interface ModelEntry {
  provider?: string | null; model_id: string; reasoning_efforts: string[];
  context_window_tokens?: number | null; auto_compact_token_limit?: number | null;
}
export interface ModelSpeed {
  provider?: string | null; model_id: string; service_tiers: string[]; default_service_tier?: string | null;
}
export interface PriceEntry {
  model_id: string; currency: string;
  input_per_million: string | null; output_per_million: string | null;
  cache_read_per_million: string | null; cache_write_per_million: string | null;
}
export interface Settings {
  section: 'codex' | 'dsh' | 'claude' | 'antigravity' | 'minimax';
  model: string | null; reasoning_effort: string | null;
  context_window_tokens?: number | null;
  auto_compact_token_limit?: number | null;
  models?: ModelEntry[]; prices?: PriceEntry[];
  service_tier?: string | null; model_speeds?: ModelSpeed[]; default_speed?: string | null;
  concurrent_reasoning_summaries?: boolean;
  version: string | null; invalid?: boolean;
}

export interface McpHttp { transport: 'http'; url: string; bearer_token_env?: string; headers_env?: Record<string, string> }
export interface McpStdio { transport: 'stdio'; command: string | null; args?: string[]; env?: Record<string, string> }
export interface ExtensionDefinition {
  extension_id: string; display_name: string; kind: 'mcp' | 'skill'; description?: string;
  mcp?: McpHttp | McpStdio; skill?: { path: string };
}
export interface Extensions { definitions?: ExtensionDefinition[]; version?: string; exclusive?: boolean; invalid?: boolean }

export interface SharedEntry {
  mcp_id: string; display_name: string; description?: string | null;
  mcp: { transport: 'http' | 'stdio'; url?: string; command?: string | null };
}
export interface SharedMcp { entries: SharedEntry[]; bindings: Record<string, string>; version: string }

export interface BrowseRootEntry {
  raw: string;
  source: 'default_workspace' | 'config' | 'attachment_read_roots' | 'env';
  status: 'published' | 'dropped';
  reason: string | null;
  canonical: string | null;
}
export interface BrowseRootsLive {
  browseRoots: string[];
  defaultWorkspace: string | null;
  syncedAt: string | null;
  instanceId?: string | null;
  isCurrent: boolean;
}
export interface BrowseRootsDiagnostics {
  state: 'ready' | 'refreshing' | 'pending';
  checkedAt: string | null;
}
export interface BrowseRootsState {
  configured: string[];
  version: string;
  invalid: boolean;
  limit: number;
  pathKind: 'windows' | 'posix';
  defaultWorkspace: string | null;
  effective: string[] | null;
  entries: BrowseRootEntry[];
  diagnostics?: BrowseRootsDiagnostics;
  live: BrowseRootsLive | null;
}

export interface HarnessUpdateJob {
  job_id: string; request_id: string; install_id: string; harness?: string;
  entry_point?: string | null; launch_entry?: string | null;
  source: string; from_version: string | null; to_version: string;
  expected_installed_version?: string | null; state: string;
  execution?: 'enabled' | 'dry-run'; wait_for_idle?: boolean;
  created_at: string; updated_at: string; finished_at?: string | null;
  attempt?: number; error?: { code: string; message: string; details?: unknown } | null;
  receipt?: { installed_version: string; running_version: string | null; verified_at: string; source: string; adapter?: string } | null;
  restore_managed?: boolean;
  restore_targets?: string[];
  restoration?: { state: string; message?: string | null; targets?: { target: string; state: string; code?: string | null }[] } | null;
  recovery?: { safe_to_restore: boolean; installed_version: string | null } | null;
  progress?: ProgramTransferProgress | null;
}

/** The per-install projection can be smaller than the complete global job receipt. */
export type HarnessActiveJob = Pick<HarnessUpdateJob, 'job_id' | 'state' | 'from_version' | 'to_version'> & Partial<HarnessUpdateJob>;

export interface HarnessUpdateInstall {
  version: number; harness: string; display_name?: string; install_id: string | null;
  source: string; source_detail?: string | null; identity_root?: string | null;
  entry_point?: string | null; launch_entry?: string | null; package_name?: string | null;
  installed_version: string | null; running_version: string | null;
  standalone_upgrade?: ManagedProgram & { source_id: string };
  candidate_version: string | null; candidate_checked_at?: string | null;
  update: {
    state: string; available?: boolean; supported: boolean; adapter: string; reason?: string | null;
    requires_elevation?: boolean | null; requires_network?: boolean; rollback?: string;
  };
  running: { instances: number; busy: boolean; version?: string | null; maintenance: boolean; maintenance_reason?: string | null };
  instances?: {
    alive: number; stale: number; busy: boolean; queued: number; background: number; waiting: number;
    running_version?: string | null; queue_held?: boolean; confirmed_idle: boolean;
    instances: Array<{
      receiver_instance_id: string; activity: string; stale: boolean; age_ms: number | null;
      running_version?: string | null;
    }>;
  } | null;
  jobs?: HarnessUpdateJob[];
  active_job?: HarnessActiveJob | null;
  error_code?: string | null;
  checked_at?: string;
}

export interface ProgramDownload {
  id: string; label: string; kind: 'npm-package' | 'official-page' | string;
  package_name?: string | null; url?: string | null;
  component_id?: string; component_label?: string; component_optional?: boolean;
  version?: string | null;
}

export interface ManagedProgram {
  path: string; version: string; candidate_version?: string | null;
  installed_candidate_version?: string | null;
}

export interface ProgramProvider {
  integration: string; harness: string; display_name: string;
  downloads: ProgramDownload[]; update_sources?: unknown;
  managed_installs?: ManagedProgram[];
}

export interface ProgramTransferProgress {
  phase: string; bytes_received: number; bytes_per_second: number | null; total_bytes: number | null;
  metric: string; observed_at: string;
}

export interface ProgramDownloadReceipt {
  request_id: string; integration: string; source_id: string; state: 'downloading' | 'succeeded' | 'failed';
  from_version?: string;
  phase?: string; updated_at?: string; progress?: ProgramTransferProgress | null; last_transfer?: ProgramTransferProgress;
  kind?: string; url?: string; file_path?: string; version?: string; size_bytes?: number;
  error?: { code?: string; message?: string | null } | null;
}

export type ProgramProxyMode = 'inherit' | 'direct' | 'proxy';
export interface ProgramProxySettings {
  mode: ProgramProxyMode; url: string | null; editable_url: string | null; no_proxy: string;
}

export interface HarnessUpdates {
  allow_execute: boolean; state_dir?: string; programs?: ProgramProvider[];
  jobs: { active: HarnessUpdateJob[]; recent: HarnessUpdateJob[] };
}

export interface CustomEnvEntry {
  name: string;
  secret: boolean;
  value: string | null;
  hasValue: boolean;
}
export interface CustomEnvState {
  entries: CustomEnvEntry[];
  version: string;
  invalid?: boolean;
}

export interface Target {
  updates?: HarnessUpdateInstall | null;
  target: string; service: string; instance: string | null;
  active: string; mainPid?: number | null; mode: 'token' | 'discovery' | 'none';
  autostart?: boolean;
  secrets: Record<string, boolean>; extensionSecrets?: string[];
  needsMigration: boolean;
  login: { state: 'signed_in' | 'signed_out' | 'unknown'; summary: string } | null;
  proxy: { url: string; noProxy: string } | null; proxyReady: boolean;
  customEnv?: CustomEnvState | null;
  configDir?: string | null; dataDir?: string | null;
  restartRequired?: boolean; restartReason?: string | null;
  experimental: string | null; executable: string | null;
  workspace?: string | null; hubUrl?: string | null;
  connectionVersion?: string | null;
  browseRoots?: BrowseRootsState | null;
  settings: Settings | null; extensions: Extensions | null; sharedMcp?: SharedMcp;
  nativeFollow?: { follow: NativeFollow | null; invalid: boolean; version: string } | null;
  status: { tone: Tone; text: string; detail?: string | null };
  managedBy?: string | null;
  externalManaged?: boolean;
  managementHint?: string | null;
  legacyService?: {
    exists: boolean;
    manager: string | null;
    unitName: string | null;
    scope?: string | null;
    active: string;
    enabled: boolean | null;
    hint?: string | null;
  } | null;
  lastEventAt: string | null;
}

export interface Integration {
  name: string; displayName?: string | null; description: string; secrets: string[]; login: string[];
  binVar: string | null; experimental: string | null; targets: Target[];
  /** Capabilities over the Harness's own setup: 'follow' and/or 'models' (common/native-harness.mjs). */
  native?: string[];
}

export interface OptionalCapabilities {
  browserPreview: {
    available: boolean;
    version: string | null;
    code?: string | null;
    expectedVersion?: string | null;
    installedVersion?: string | null;
    reason: string | null;
    hint: string | null;
  };
  claudeCode: {
    platformSupported: boolean;
    available: boolean;
    sdkAvailable: boolean;
    bundledBinaryAvailable: boolean;
    cliAvailable: boolean;
    mode: string;
    sdkVersion: string | null;
    expectedVersion?: string | null;
    installedVersion?: string | null;
    executable: string | null;
    code?: string | null;
    reason: string | null;
    hint: string | null;
  };
}

export interface State {
  updates?: HarnessUpdates | null;
  program_downloads?: ProgramDownloadReceipt[];
  hub: { url: string | null; reachable: boolean; discovery: boolean; version: string | null };
  credentialSaved: boolean; systemd: boolean;
  manager?: 'windows' | 'node';
  platform?: string;
  runtimeMode?: string | null;
  capabilities?: OptionalCapabilities;
  terminalProxy: { url: string; fill: string | null } | null;
  globalEnv?: CustomEnvState | null;
  integrations: Integration[];
}

export interface NativeFollow { home: string; profile: string | null }
export interface NativeSource extends NativeFollow {
  label: string; providers: string[]; credentials: 'ok' | 'missing' | 'insecure' | 'unknown'; note?: string;
}

export interface Result { ok: boolean; output?: string; job?: string }
