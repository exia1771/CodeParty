import path from 'node:path';

/** Start a native executable or the real JavaScript entry from an npm package. */
export function nativeCommand(executable, args) {
  const entry = path.extname(executable).toLowerCase();
  return ['.js', '.mjs', '.cjs'].includes(entry)
    ? { file: process.execPath, args: [executable, ...args] }
    : { file: executable, args };
}
