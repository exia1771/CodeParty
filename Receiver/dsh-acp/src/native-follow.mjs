// DSH adapter for the shared "follow" capability (common/native-harness.mjs): the receiver keeps
// running DSH in its own home, but every launch adds one overlay derived from the user's standalone
// DSH setup — only its provider routes (`llm-pi-ai`) and the location of its stored keys
// (`credentials`). MCP servers, skills and other entries of that setup are never carried over: the
// receiver decides per route which extensions a session gets.
//
// The source is read, never written. Keys stay in the source's .credentials.yaml, which DSH reads
// (and, for sign-in refreshes, writes) at its real path; nothing is copied or symlinked, because a
// DSH write replaces a symlink instead of writing through it.
import { constants } from 'node:fs';
import { randomUUID } from 'node:crypto';
import { access, mkdir, readdir, readFile, realpath, rename, stat, unlink, writeFile } from 'node:fs/promises';
import { createRequire } from 'node:module';
import os from 'node:os';
import path from 'node:path';
import { msg } from '../../common/locale.mjs';

export const followFault = code => Object.assign(new Error(code), { code });
const SELECTED = new Set(['llm-pi-ai']);
const plain = value => value !== null && typeof value === 'object' && !Array.isArray(value);

/** DSH's own YAML dialect (JSON schema plus `!!js` expressions), from the DSH installation itself. */
export async function dshYaml(executable) {
  let yaml;
  try {
    const require = createRequire(await realpath(executable));
    yaml = require('js-yaml');
  } catch { throw followFault('NATIVE_FOLLOW_UNSUPPORTED'); }
  const JsExpr = new yaml.Type('tag:yaml.org,2002:js', {
    kind: 'scalar',
    resolve: data => typeof data === 'string',
    construct: data => ({ __jsExpr: data }),
    predicate: data => plain(data) && typeof data.__jsExpr === 'string',
    represent: data => data.__jsExpr,
  });
  return { yaml, schema: yaml.JSON_SCHEMA.extend(JsExpr) };
}

/** The user layers DSH applies for this source, in DSH's own order: profile patch, then home patch. */
export function followLayers({ home, profile }) {
  return [...(profile ? [path.join(home, 'profiles', profile, 'cordis.patch.yml')] : []), path.join(home, 'cordis.patch.yml')];
}

async function readRows(file, dialect) {
  let text;
  try { text = await readFile(file, 'utf8'); }
  catch (error) {
    if (error.code === 'ENOENT') return [];
    throw followFault('NATIVE_FOLLOW_UNREADABLE');
  }
  let rows;
  try { rows = dialect.yaml.load(text, { schema: dialect.schema }); }
  catch { throw followFault('NATIVE_FOLLOW_UNREADABLE'); }
  if (rows === undefined || rows === null) return [];
  if (!Array.isArray(rows)) throw followFault('NATIVE_FOLLOW_UNREADABLE');
  return rows;
}

/** 'ok' | 'missing' | 'insecure' (DSH refuses a credentials file with group/other permission bits). */
export async function credentialState(file) {
  try {
    const info = await stat(file);
    if (!info.isFile()) return 'missing';
    return (info.mode & 0o077) === 0 ? 'ok' : 'insecure';
  } catch { return 'missing'; }
}

/** The rows taken from a source, the providers they define and where its keys live. */
export async function followRows(follow, dialect) {
  const rows = [];
  const providers = new Set();
  let credentials = path.join(follow.home, '.credentials.yaml');
  for (const file of followLayers(follow)) {
    for (const row of await readRows(file, dialect)) {
      if (!plain(row) || typeof row.id !== 'string') continue;
      if (row.id === 'credentials' && typeof row.config?.path === 'string' && path.isAbsolute(row.config.path)) credentials = row.config.path;
      if (!SELECTED.has(row.id)) continue;
      // Only the identity and configuration: a disabled or re-pointed entry stays the receiver's business.
      rows.push({ id: row.id, ...(typeof row.name === 'string' ? { name: row.name } : {}), ...(plain(row.config) ? { config: row.config } : {}) });
      for (const name of Object.keys(plain(row.config?.providers) ? row.config.providers : {})) providers.add(name);
    }
  }
  return { rows, providers: [...providers].sort(), credentials, credentialState: await credentialState(credentials) };
}

/** The followed store's keys by variable name (`refs`); values never leave the receiver's memory. */
async function storedRefs(file, dialect) {
  try {
    const refs = dialect.yaml.load(await readFile(file, 'utf8'), { schema: dialect.schema })?.refs;
    return plain(refs) ? Object.fromEntries(Object.entries(refs).filter(([, value]) => typeof value === 'string' && value.length > 0)) : {};
  } catch { return {}; }
}

async function directory(dir) {
  try { return (await stat(dir)).isDirectory(); } catch { return false; }
}

/**
 * Writes the overlay for this launch; the source must exist and be usable as it is (a deleted or
 * mistyped source fails instead of silently running on the receiver's own settings). Returns the
 * overlay path, the followed store's value for `keyName` (or null) and every stored value, which the
 * receiver adds to the secrets it redacts and rejects in commands.
 *
 * Precedence: DSH resolves a key from its credentials store before the environment, so while following,
 * a key stored in the followed DSH wins; the receiver's own key only fills what the store lacks.
 */
export async function writeFollowPatch({ follow, executable, stateDir, keyName = null, dialect: given = null }) {
  if (!(await directory(follow.home)) || (follow.profile && !(await directory(path.join(follow.home, 'profiles', follow.profile))))) {
    throw followFault('NATIVE_FOLLOW_UNREADABLE');
  }
  const dialect = given ?? await dshYaml(executable);
  const source = await followRows(follow, dialect);
  if (source.credentialState === 'insecure') throw followFault('NATIVE_FOLLOW_CREDENTIALS_INSECURE');
  const overlay = [...source.rows, ...(source.credentialState === 'ok' ? [{ id: 'credentials', config: { path: source.credentials } }] : [])];
  await mkdir(stateDir, { recursive: true });
  const file = path.join(stateDir, 'native-follow.patch.yml');
  // Atomic: the main process and per-route processes may launch at the same time.
  const temporary = `${file}.${randomUUID()}.tmp`;
  try {
    await writeFile(temporary, dialect.yaml.dump(overlay, { schema: dialect.schema, noRefs: true, lineWidth: -1 }), { mode: 0o600 });
    await rename(temporary, file);
  } finally { await unlink(temporary).catch(() => {}); }
  const refs = source.credentialState === 'ok' ? await storedRefs(source.credentials, dialect) : {};
  return { file, key: (keyName && refs[keyName]) || null, secrets: Object.values(refs) };
}

async function readable(dir) {
  try { await access(dir, constants.R_OK); return true; } catch { return false; }
}

const tilde = dir => dir.startsWith(os.homedir() + path.sep) ? `~${dir.slice(os.homedir().length)}` : dir;

/** Local standalone DSH setups this instance could follow: every profile under the usual homes. */
export async function detectSources({ executable, receiverHome, homes = [process.env.DSH_HOME, path.join(os.homedir(), '.dsh')], dialect: given = null }) {
  const dialect = given ?? await dshYaml(executable);
  const own = path.resolve(receiverHome);
  const sources = [];
  for (const home of [...new Set(homes.filter(Boolean).map(dir => path.resolve(dir)))]) {
    if (home === own || !(await readable(home))) continue;
    let profiles = [];
    try { profiles = (await readdir(path.join(home, 'profiles'), { withFileTypes: true })).filter(entry => entry.isDirectory()).map(entry => entry.name); }
    catch { /* a home without profiles yet */ }
    for (const profile of profiles.filter(name => /^[a-z0-9][a-z0-9-]{0,63}$/.test(name)).sort()) {
      let source;
      try { source = await followRows({ home, profile }, dialect); }
      catch { sources.push({ home, profile, label: `${tilde(home)} / ${profile}`, providers: [], credentials: 'unknown', note: msg('配置文件无法读取', 'Configuration file could not be read') }); continue; }
      sources.push({
        home, profile, label: `${tilde(home)} / ${profile}`, providers: source.providers, credentials: source.credentialState,
        ...(source.providers.length ? {} : { note: msg('这个 profile 没有自定义 provider，只共享已保存的 Key', 'This profile has no custom providers; only saved keys are shared') }),
        ...(source.credentialState === 'insecure' ? { note: msg('.credentials.yaml 的权限过宽（需 0600），DSH 会拒绝读取', '.credentials.yaml permissions are too open (0600 required); DSH will refuse to read it') } : {}),
      });
    }
  }
  // The profiles that define providers first; DSH's web profile is where its Models page writes.
  return sources.sort((a, b) => (b.providers.length > 0) - (a.providers.length > 0) || (b.profile === 'web') - (a.profile === 'web'));
}
