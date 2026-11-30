// Optional Claude Agent SDK resolution.
//
// The Receiver package deliberately does not declare @anthropic-ai/claude-agent-sdk as a
// dependency: its native component is hundreds of megabytes and is only usable on Linux.
// The SDK may instead live in an ancestor node_modules (typically the same npm global prefix
// as the installed Receiver) or the user may configure a native `claude` executable. Everything
// here is read-only; nothing writes into the program directory.
import { existsSync, readFileSync, realpathSync, statSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const SDK_PACKAGE = '@anthropic-ai/claude-agent-sdk';
const ADAPTER_ROOT = fileURLToPath(new URL('..', import.meta.url));
const PACKAGE_ROOT = fileURLToPath(new URL('../..', import.meta.url));
const DEFAULT_STARTS = Object.freeze([ADAPTER_ROOT, PACKAGE_ROOT]);
const EXPECTED_VERSION = (() => {
  try {
    const manifest = JSON.parse(readFileSync(new URL('../package.json', import.meta.url), 'utf8'));
    return typeof manifest.dependencies?.[SDK_PACKAGE] === 'string' ? manifest.dependencies[SDK_PACKAGE] : null;
  } catch { return null; }
})();
const INSTALL_HINT = `npm install -g ${SDK_PACKAGE}@${EXPECTED_VERSION ?? '<version>'}`;

function isFile(value) {
  try { return statSync(value).isFile(); } catch { return false; }
}

function readManifest(root) {
  try { return JSON.parse(readFileSync(path.join(root, 'package.json'), 'utf8')); } catch { return null; }
}

function runtimeGlibc() {
  try { return Boolean(process.report?.getReport()?.header?.glibcVersionRuntime); } catch { return false; }
}

/**
 * Node-style lookup: for each start directory, walk towards the filesystem root checking
 * `<dir>/node_modules/<name>`. This matches how Node resolves a package from the adapter while
 * keeping the lookup read-only and independent of the current working directory.
 */
export function findInstalledPackage(name, starts = DEFAULT_STARTS) {
  const segments = name.split('/');
  for (const start of starts) {
    let dir = path.resolve(start);
    for (;;) {
      const candidate = path.join(dir, 'node_modules', ...segments);
      if (existsSync(path.join(candidate, 'package.json'))) {
        const manifest = readManifest(candidate);
        if (manifest?.name === name) {
          try { return { root: realpathSync(candidate), manifest }; }
          catch { return { root: candidate, manifest }; }
        }
      }
      const parent = path.dirname(dir);
      if (parent === dir) break;
      dir = parent;
    }
  }
  return null;
}

/** The resolved Agent SDK package, or null when it is not installed anywhere reachable. */
export function resolveClaudeSdk({ starts = DEFAULT_STARTS } = {}) {
  const found = findInstalledPackage(SDK_PACKAGE, starts);
  if (!found) return null;
  return {
    root: found.root,
    manifest: found.manifest,
    version: typeof found.manifest.version === 'string' ? found.manifest.version : null,
    claudeCodeVersion: typeof found.manifest.claudeCodeVersion === 'string' ? found.manifest.claudeCodeVersion : null,
  };
}

function platformPackages(arch, glibc) {
  const base = `@anthropic-ai/claude-agent-sdk-linux-${arch}`;
  return glibc ? [base, `${base}-musl`] : [`${base}-musl`, base];
}

/**
 * The native `claude` executable bundled by the SDK's platform package. Search both the SDK's
 * own nested node_modules and its ancestors, so hoisted and nested npm layouts both work.
 */
export function resolveClaudeNative({ arch = process.arch, platform = process.platform, glibc = runtimeGlibc(), starts = DEFAULT_STARTS } = {}) {
  if (platform !== 'linux' || !['x64', 'arm64'].includes(arch)) return null;
  const sdk = resolveClaudeSdk({ starts });
  const searchStarts = sdk ? [sdk.root, ...starts] : starts;
  for (const name of platformPackages(arch, glibc)) {
    const found = findInstalledPackage(name, searchStarts);
    if (!found) continue;
    const executable = path.join(found.root, 'claude');
    if (isFile(executable)) return { path: executable, packageName: name, root: found.root };
  }
  return null;
}

export function resolveClaudeNativeExecutable(options) {
  return resolveClaudeNative(options)?.path ?? null;
}

/**
 * Read-only capability probe consumed by the shared control layer. It never throws and never
 * installs anything; callers combine it with a configured native `claude` executable.
 */
export function claudeSdkStatus(options = {}) {
  const expectedVersion = options.expectedVersion ?? EXPECTED_VERSION;
  const sdk = resolveClaudeSdk(options);
  if (!sdk) {
    return {
      available: false, sdkInstalled: false, version: null, expectedVersion,
      claudeCodeVersion: null, nativeExecutable: null, resolvedFrom: null, code: 'SDK_MISSING',
      reason: `The Claude Agent SDK is not installed in a node_modules directory reachable from the Receiver. Install it into the same npm prefix: ${INSTALL_HINT}`,
    };
  }
  if (expectedVersion && sdk.version !== expectedVersion) {
    return {
      available: false, sdkInstalled: true, version: sdk.version, expectedVersion,
      claudeCodeVersion: sdk.claudeCodeVersion, nativeExecutable: null, resolvedFrom: sdk.root, code: 'VERSION_MISMATCH',
      reason: `The installed Claude Agent SDK is ${sdk.version ?? 'unknown'}, but this Receiver expects ${expectedVersion}. Install the pinned version: ${INSTALL_HINT}`,
    };
  }
  const native = resolveClaudeNative(options);
  if (!native) {
    return {
      available: false, sdkInstalled: true, version: sdk.version, expectedVersion,
      claudeCodeVersion: sdk.claudeCodeVersion, nativeExecutable: null, resolvedFrom: sdk.root, code: 'NATIVE_MISSING',
      reason: `The Claude Agent SDK is present but its Linux native component is missing. Reinstall it into the same npm prefix: ${INSTALL_HINT}`,
    };
  }
  return {
    available: true, sdkInstalled: true, version: sdk.version, expectedVersion,
    claudeCodeVersion: sdk.claudeCodeVersion, nativeExecutable: native.path, resolvedFrom: sdk.root, code: null, reason: null,
  };
}
