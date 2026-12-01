#!/usr/bin/env node
// Build and audit the @codeparty/receiver tarball. The staged directory is selected from
// `git ls-files` with a positive allowlist plus this run's built ui/dist, so untracked local
// files (secrets, proxy env, config backups, editor state) cannot enter the package. The real
// `npm pack` output is then audited entry by entry before it is accepted.
import { createHash } from 'node:crypto';
import { copyFileSync, chmodSync, existsSync, mkdirSync, readFileSync, readdirSync, rmSync, statSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import {
  ENTRY_FILE, ROOT_FILES, RUNTIME_DIRECTORIES, listDistFiles, missingRequired, selectRuntimeFiles,
} from './files.mjs';
import { runNpm } from './run.mjs';

const HERE = path.dirname(fileURLToPath(import.meta.url));
const ROOT = path.resolve(HERE, '..');
const REPO = path.resolve(ROOT, '..');
const NPM_README = path.join(HERE, 'npm-README.md');

function usage() {
  return [
    'Usage: node packaging/pack.mjs [options]',
    '',
    '  --build-ui        run npm ci + npm run build in ui/app first',
    '  --out <dir>       tarball output directory (default: packaging/out)',
    '  --keep-stage      keep packaging/.stage for inspection',
    '  --require-entry   fail when scripts/receiver-cli.mjs is not present yet',
    '  --release         require --build-ui, a clean tree and a non-private package',
    '  --json            print the manifest as JSON',
  ].join('\n');
}

function parseArgs(argv) {
  const options = { buildUi: false, keepStage: false, requireEntry: false, release: false, json: false, out: null };
  for (let index = 0; index < argv.length; index += 1) {
    const arg = argv[index];
    if (arg === '--build-ui') options.buildUi = true;
    else if (arg === '--keep-stage') options.keepStage = true;
    else if (arg === '--require-entry') options.requireEntry = true;
    else if (arg === '--release') options.release = true;
    else if (arg === '--json') options.json = true;
    else if (arg === '--out') options.out = argv[++index] ?? null;
    else if (arg === '--help' || arg === '-h') { console.log(usage()); process.exit(0); }
    else throw new Error(`Unknown argument: ${arg}`);
  }
  return options;
}

function buildUi() {
  const app = path.join(ROOT, 'ui', 'app');
  runNpm(['ci', '--no-audit', '--no-fund'], { cwd: app });
  runNpm(['run', 'build'], { cwd: app });
}

function trackedFiles() {
  const result = spawnSync('git', ['ls-files', '-z', '--', ...RUNTIME_DIRECTORIES, ...ROOT_FILES], {
    cwd: ROOT,
    encoding: 'utf8',
  });
  if (result.error) throw result.error;
  if (result.status !== 0) {
    throw new Error('The npm package must be built from a Git checkout; `git ls-files` failed. Use node packaging/pack.mjs from the repository.');
  }
  const files = result.stdout.split('\0').filter(Boolean);
  // The package manifest is the one runtime input that may be staged late; never read it from an
  // untracked local variant other than this checkout's own package.json.
  if (!files.includes('package.json')) files.push('package.json');
  return files;
}

function newestMtime(directory) {
  let newest = 0;
  const walk = absolute => {
    for (const entry of readdirSync(absolute, { withFileTypes: true })) {
      if (entry.name === 'node_modules' || entry.name.startsWith('.')) continue;
      const child = path.join(absolute, entry.name);
      if (entry.isDirectory()) walk(child);
      else if (entry.isFile()) newest = Math.max(newest, statSync(child).mtimeMs);
    }
  };
  if (existsSync(directory)) walk(directory);
  return newest;
}

function distFreshness() {
  const dist = path.join(ROOT, 'ui', 'dist', 'index.html');
  if (!existsSync(dist)) return { fresh: false, reason: 'ui/dist/index.html is missing' };
  const source = Math.max(
    newestMtime(path.join(ROOT, 'ui', 'app', 'src')),
    ...[path.join(ROOT, 'ui', 'app', 'index.html'), path.join(ROOT, 'ui', 'app', 'vite.config.ts'), path.join(ROOT, 'ui', 'app', 'package.json')]
      .map(file => (existsSync(file) ? statSync(file).mtimeMs : 0)),
  );
  const built = statSync(dist).mtimeMs;
  return built >= source
    ? { fresh: true, reason: null }
    : { fresh: false, reason: 'ui/dist is older than ui/app; rebuild with --build-ui' };
}

function stagePackage(files, stage) {
  rmSync(stage, { recursive: true, force: true });
  mkdirSync(stage, { recursive: true });
  for (const relative of files) {
    // npm displays this concise product introduction instead of the repository's development guide.
    const from = relative === 'README.md' ? NPM_README : path.join(ROOT, ...relative.split('/'));
    const to = path.join(stage, ...relative.split('/'));
    mkdirSync(path.dirname(to), { recursive: true });
    copyFileSync(from, to);
    chmodSync(to, statSync(from).mode & 0o777);
  }
  const license = path.join(REPO, 'LICENSE');
  if (!existsSync(license)) throw new Error(`Repository LICENSE is missing: ${license}`);
  copyFileSync(license, path.join(stage, 'LICENSE'));
  chmodSync(path.join(stage, 'LICENSE'), 0o644);
}

function sha256(file) {
  return createHash('sha256').update(readFileSync(file)).digest('hex');
}

function sourceState() {
  const git = args => spawnSync('git', args, { cwd: ROOT, encoding: 'utf8' });
  const commit = git(['rev-parse', 'HEAD']);
  const branch = git(['rev-parse', '--abbrev-ref', 'HEAD']);
  const dirty = git(['status', '--porcelain', '--', ...RUNTIME_DIRECTORIES, ...ROOT_FILES, 'package-lock.json', 'packaging']);
  return {
    commit: commit.status === 0 ? commit.stdout.trim() : null,
    branch: branch.status === 0 ? branch.stdout.trim() : null,
    dirty: dirty.status === 0 ? dirty.stdout.trim().split('\n').filter(Boolean) : null,
  };
}

function entryList(packInfo) {
  return packInfo.files.map(item => (typeof item === 'string' ? item : item.path)).map(item => item.replace(/^package\//, ''));
}

function verifyEntries(entries, files, requireEntry) {
  const expected = new Set([...files, 'LICENSE']);
  const present = new Set(entries);
  const unexpected = entries.filter(entry => !expected.has(entry));
  const missing = [...expected].filter(entry => !present.has(entry));
  const denied = entries.filter(entry => (
    /(^|\/)(test|e2e|node_modules)\//.test(entry)
    || entry.startsWith('ui/app/')
    || entry === 'AGENTS.md'
    || /(^|\/)\.env/.test(entry)
    || /(^|\/)(?:token|secrets|proxy)\.env$/.test(entry)
    || /(^|\/)config\.json$/.test(entry)
    || /\.pem$/.test(entry)
    || entry.startsWith('packaging/')
  ));
  const entryPackaged = present.has(ENTRY_FILE);
  if (unexpected.length || missing.length || denied.length) {
    const details = [
      unexpected.length ? `unexpected: ${unexpected.join(', ')}` : null,
      missing.length ? `missing: ${missing.join(', ')}` : null,
      denied.length ? `forbidden: ${denied.join(', ')}` : null,
    ].filter(Boolean).join('; ');
    throw new Error(`Tarball contents failed verification: ${details}`);
  }
  if (requireEntry && !entryPackaged) throw new Error(`${ENTRY_FILE} is not packaged yet; integrate the runtime branch before requiring the CLI entry.`);
  return entryPackaged;
}

function main() {
  const options = parseArgs(process.argv.slice(2));
  const out = path.resolve(options.out ?? path.join(HERE, 'out'));
  const stage = path.join(HERE, '.stage');

  if (options.release && !options.buildUi) {
    throw new Error('Release builds must rebuild ui/dist in the same run: pass --build-ui together with --release.');
  }
  if (options.release) {
    const sourcePackage = JSON.parse(readFileSync(path.join(ROOT, 'package.json'), 'utf8'));
    if (sourcePackage.private === true) throw new Error('Release build blocked: package.json is private; remove private for a release build');
    const dirty = sourceState().dirty ?? [];
    if (dirty.length) throw new Error(`Release build blocked: runtime files have uncommitted changes: ${dirty.join(', ')}`);
  }

  if (options.buildUi) buildUi();
  const dist = distFreshness();
  if (!dist.fresh) throw new Error(`${dist.reason}. Build the console first (node packaging/pack.mjs --build-ui).`);

  const files = selectRuntimeFiles(trackedFiles(), listDistFiles(ROOT));
  const missing = missingRequired(files);
  if (missing.length) throw new Error(`Missing required runtime files: ${missing.join(', ')}`);

  stagePackage(files, stage);
  mkdirSync(out, { recursive: true });
  const packed = runNpm(['pack', '--json', '--ignore-scripts', '--pack-destination', out], {
    cwd: stage,
    env: { ...process.env, HARNESSHUB_STAGED_PACK: '1' },
  });
  const [info] = JSON.parse(packed.stdout);
  if (!info?.filename) throw new Error(`npm pack returned no tarball:\n${packed.stdout}`);

  const tarball = path.join(out, info.filename);
  const entries = entryList(info);
  const entryPackaged = verifyEntries(entries, files, options.requireEntry);
  const manifestPackage = JSON.parse(readFileSync(path.join(ROOT, 'package.json'), 'utf8'));
  const source = sourceState();
  const releaseBlockers = [];
  if (manifestPackage.private === true) releaseBlockers.push('package.json is private; remove private for a release build');
  if (!entryPackaged) releaseBlockers.push(`${ENTRY_FILE} is not packaged`);
  if (source.dirty?.length) releaseBlockers.push(`runtime files have uncommitted changes: ${source.dirty.join(', ')}`);
  if (options.release && releaseBlockers.length) throw new Error(`Release build blocked: ${releaseBlockers.join('; ')}`);

  const warnings = [
    ...entryPackaged ? [] : [`${ENTRY_FILE} is not present yet; CLI smoke tests are skipped until the runtime branch is integrated.`],
    ...releaseBlockers.map(reason => `not publishable: ${reason}`),
  ];
  const manifest = {
    name: info.name,
    version: info.version,
    publishable: options.release && releaseBlockers.length === 0,
    filename: info.filename,
    tarball,
    size: info.size,
    unpackedSize: info.unpackedSize,
    sha256: sha256(tarball),
    entries: entries.length,
    files: entries,
    cliEntry: { path: ENTRY_FILE, packaged: entryPackaged },
    warnings,
    source,
    node: process.version,
    builtAt: new Date().toISOString(),
  };
  writeFileSync(path.join(out, 'manifest.json'), `${JSON.stringify(manifest, null, 2)}\n`);

  if (!options.keepStage) rmSync(stage, { recursive: true, force: true });

  if (options.json) {
    for (const warning of warnings) console.error(`warning: ${warning}`);
    console.log(JSON.stringify(manifest));
  } else {
    console.log(`Packed ${manifest.name}@${manifest.version}`);
    console.log(`  tarball: ${manifest.filename} (${manifest.size} bytes, ${manifest.entries} entries)`);
    console.log(`  sha256:  ${manifest.sha256}`);
    console.log(`  output:  ${out}`);
    console.log(`  publishable: ${manifest.publishable}`);
    for (const warning of warnings) console.log(`  warning: ${warning}`);
  }
}

try { main(); }
catch (error) {
  console.error(error instanceof Error ? error.message : error);
  process.exitCode = 1;
}
