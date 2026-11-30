import { spawnSync } from 'node:child_process';

function quoteForCmd(value) {
  return /[\s"&|<>^]/.test(value) ? `"${value.replaceAll('"', '""')}"` : value;
}

/**
 * Run npm without a shell on POSIX and through cmd.exe on Windows (where npm is a .cmd shim).
 * Arguments are quoted explicitly so paths with spaces survive both platforms.
 */
export function runNpm(args, { cwd, env = process.env, timeout = 30 * 60 * 1000 } = {}) {
  const windows = process.platform === 'win32';
  const command = windows ? (process.env.ComSpec || 'cmd.exe') : 'npm';
  const finalArgs = windows ? ['/d', '/s', '/c', ['npm', ...args.map(quoteForCmd)].join(' ')] : args;
  const result = spawnSync(command, finalArgs, {
    cwd,
    env,
    encoding: 'utf8',
    timeout,
    windowsHide: true,
    windowsVerbatimArguments: windows,
  });
  if (result.error) throw result.error;
  if (result.status !== 0) {
    const output = [result.stdout, result.stderr].filter(Boolean).join('\n').trim();
    throw new Error(`npm ${args.join(' ')} failed with exit code ${result.status}${output ? `\n${output}` : ''}`);
  }
  return result;
}
