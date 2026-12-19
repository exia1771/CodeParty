import { accessSync, constants, realpathSync } from 'node:fs';
import path from 'node:path';

const JS_EXTENSIONS = new Set(['.js', '.mjs', '.cjs']);

/** Start a native executable or the real JavaScript entry from an npm package. */
export function nativeCommand(executable, args) {
  const entry = path.extname(executable).toLowerCase();
  return JS_EXTENSIONS.has(entry)
    ? { file: process.execPath, args: [executable, ...args] }
    : { file: executable, args };
}

// npm's POSIX launcher is usually an extensionless symlink. Inspect only
// the first executable on PATH, never a later npm copy behind a native CLI.
function nodeEntry(executable, env) {
  const js = file => JS_EXTENSIONS.has(path.extname(file).toLowerCase());
  if (js(executable)) return true;
  if (process.platform === 'win32') return false;
  try {
    if (path.isAbsolute(executable)) return js(realpathSync(executable));
    for (const directory of (env.PATH ?? '').split(path.delimiter)) {
      if (!path.isAbsolute(directory)) return false;
      const file = path.join(directory, executable);
      try { accessSync(file, constants.X_OK); } catch { continue; }
      return js(realpathSync(file));
    }
  } catch { /* An optional cache must not change launcher errors. */ }
  return false;
}

/** Node persists compiled modules on normal exit. Keep them in the private
 * receiver state and respect explicit cache settings in the child environment. */
export function configureNodeCompileCache(env, executable, stateDir) {
  if (!stateDir || !executable || !path.isAbsolute(stateDir)) return;
  if (Object.keys(env).some(key => /^NODE_(DISABLE_)?COMPILE_CACHE$/i.test(key))) return;
  if (nodeEntry(executable, env)) env.NODE_COMPILE_CACHE = path.join(stateDir, 'node-compile-cache');
}

// Only unassigned processes are eligible. Project/branch leases belong to the Hub.
export const NATIVE_STANDBY_MS = 5 * 60_000;
