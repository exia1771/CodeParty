import { execFile } from 'node:child_process';
import { createHash } from 'node:crypto';
import { lstat, mkdir, mkdtemp, readFile, readdir, realpath, rename, rm, unlink, writeFile } from 'node:fs/promises';
import path from 'node:path';
import { promisify } from 'node:util';
import { isProgramDownloadVersion, programProviderForIntegration } from './program-providers.mjs';
import { installAntigravity, agyBinary } from '../antigravity/managed-install.mjs';
import { nativeCommand } from './native-command.mjs';
import { programTransferEnv, trackTransferProgress } from './program-transfer.mjs';

const exec = promisify(execFile);
const downloadId = /^[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/;
const maxArchiveBytes = 64 * 1024 * 1024;
const invalid = message => Object.assign(new Error(message), { status: 400 });
function installSpec(integration) {
  const provider = programProviderForIntegration(integration);
  if (!provider) throw invalid('当前平台不支持这个接收端。');
  const source = provider.downloads.find(item => item.kind === 'npm-package' && item.component_id === 'program');
  if (!source && integration !== 'antigravity') throw invalid('当前程序没有可安装的来源。');
  const packageName = source?.package_name;
  return { integration, name: provider.display_name, bin: provider.harness, packageName,
    prefix: packageName ? packageName.replace(/^@/, '').replace('/', '-') + '-' : null };
}

async function entries(dir) {
  try { return await readdir(dir, { withFileTypes: true }); }
  catch (error) { if (error.code === 'ENOENT') return []; throw error; }
}

async function installedEntry(directory, version, spec) {
  try {
    if (spec.integration === 'antigravity') {
      const file = path.join(directory, agyBinary);
      return (await lstat(file)).isFile() ? file : null;
    }
    const pkg = path.join(directory, 'node_modules', spec.packageName);
    const manifest = JSON.parse(await readFile(path.join(pkg, 'package.json'), 'utf8'));
    const entry = typeof manifest.bin === 'string' ? manifest.bin : manifest.bin?.[spec.bin];
    if (manifest.name !== spec.packageName || manifest.version !== version || typeof entry !== 'string') return null;
    const file = await realpath(path.resolve(pkg, entry));
    const relative = path.relative(await realpath(path.join(directory, 'node_modules')), file);
    if (!relative || relative.startsWith('..') || path.isAbsolute(relative) || !(await lstat(file)).isFile()) return null;
    return file;
  } catch { return null; }
}

export async function installedPrograms(stateDir, integration) {
  const spec = installSpec(integration);
  const root = path.join(stateDir, 'programs', integration);
  const programs = [];
  for (const dir of await entries(root)) {
    if (!dir.isDirectory() || !isProgramDownloadVersion(dir.name)) continue;
    const file = await installedEntry(path.join(root, dir.name), dir.name, spec);
    if (file) programs.push({ version: dir.name, path: file, label: spec.name + ' ' + dir.name + '（管理页安装）' });
  }
  return programs;
}

async function installNpmArchive({ stateDir, npmEntry, version, id }, spec, options) {
  const { packageName } = spec;
  if (!isProgramDownloadVersion(version)) throw invalid('请选择带有精确版本号的 npm 程序包。');
  if (typeof id !== 'string' || !downloadId.test(id)) throw invalid('请选择本机已下载的程序包。');
  const file = path.join(stateDir, 'downloads', id, spec.prefix + version + '.tgz');
  const info = await lstat(file).catch(() => null);
  if (!info?.isFile() || info.nlink !== 1 || info.size > maxArchiveBytes ||
      path.relative(await realpath(stateDir), await realpath(file)) !== path.relative(stateDir, file))
    throw invalid('下载包缺失或已改变，请重新选择。');
  const bytes = await readFile(file);
  if (!bytes.length || bytes.length > maxArchiveBytes) throw invalid('程序包为空或超过 64 MiB。');
  if (!npmEntry) throw invalid('当前管理服务找不到 npm，请使用带 npm 的 Node.js 启动管理页。');
  const stage = options.cwd;
  // Verify the exact bytes used for installation against the official npm metadata.
  const result = await exec(process.execPath, [npmEntry, 'view', packageName + '@' + version, 'dist.integrity', '--json'],
    { ...options, timeout: 60000 }).catch(() => { throw invalid('无法读取程序包校验值，请检查 npm 网络或程序代理后重试。'); });
  const digest = 'sha512-' + createHash('sha512').update(bytes).digest('base64');
  if (result.stdout.trim() !== JSON.stringify(digest)) throw invalid('文件与所选程序版本的 npm 校验值不一致，请重新下载。');
  const archive = path.join(stage, 'program.tgz');
  await writeFile(archive, bytes, { mode: 0o600, flag: 'wx' });
  try {
    await exec(process.execPath, [npmEntry, 'install', '--prefix', stage, '--global=false', '--engine-strict',
      '--no-save', '--package-lock=false', '--no-audit', '--no-fund', archive], { ...options, timeout: 15 * 60 * 1000 });
  } catch (error) {
    throw invalid(/EBADENGINE/.test(error.stderr ?? '') ? '当前 Node.js ' + process.version + ' 不满足程序包或依赖的版本要求。'
      : 'npm 安装失败，请检查当前系统的 npm 网络、代理和磁盘空间后重试。');
  }
  await unlink(archive);
}

export async function installProgram(request) {
  const { stateDir, env, integration } = request;
  const spec = installSpec(integration);
  let version = request.version;
  const root = path.join(stateDir, 'programs', integration);
  if (spec.packageName && isProgramDownloadVersion(version) && await installedEntry(path.join(root, version), version, spec)) return version;
  await mkdir(root, { recursive: true, mode: 0o700 });
  const stage = await mkdtemp(path.join(root, '.install-'));
  try {
    const childEnv = await programTransferEnv(stateDir, env);
    const pathKey = process.platform === 'win32' ? Object.keys(childEnv).find(key => key.toUpperCase() === 'PATH') ?? 'PATH' : 'PATH';
    childEnv[pathKey] = [path.dirname(process.execPath), childEnv[pathKey]].filter(Boolean).join(path.delimiter);
    const options = { cwd: stage, env: childEnv, windowsHide: true, maxBuffer: 4 * 1024 * 1024 };
    if (spec.packageName) {
      const cache = path.join(stage, '.npm-cache');
      // Only count metadata and dependencies fetched by this installation.
      const env = Object.fromEntries(Object.entries(childEnv).filter(([key]) => key.toLowerCase() !== 'npm_config_cache'));
      env.npm_config_cache = cache;
      await trackTransferProgress(cache, { phase: 'installing', onProgress: request.onProgress },
        () => installNpmArchive(request, spec, { ...options, env }));
      await rm(cache, { recursive: true, force: true });
    } else version = await installAntigravity(options, request.onProgress);
    const destination = path.join(root, version);
    const file = await installedEntry(stage, version, spec);
    if (!file) throw invalid('安装包没有提供匹配版本的可执行入口。');
    const probe = nativeCommand(file, ['--version']);
    await exec(probe.file, probe.args, { ...options, timeout: 30000 }).catch(() => { throw invalid('当前系统无法启动已安装的程序。'); });
    try { await rename(stage, destination); }
    catch (error) { if (!await installedEntry(destination, version, spec)) throw error; }
    return version;
  } finally {
    await rm(stage, { recursive: true, force: true, maxRetries: 3 });
  }
}
