import { execFile } from 'node:child_process';
import { createHash } from 'node:crypto';
import { createReadStream, createWriteStream } from 'node:fs';
import { lstat, mkdir, mkdtemp, readFile, readdir, realpath, rename, rm, unlink } from 'node:fs/promises';
import path from 'node:path';
import { Transform } from 'node:stream';
import { pipeline } from 'node:stream/promises';
import { promisify } from 'node:util';
import { msg } from './locale.mjs';
import { isProgramDownloadVersion, programProviderForIntegration } from './program-providers.mjs';
import { installAntigravity, agyBinary } from '../antigravity/managed-install.mjs';
import { nativeCommand } from './native-command.mjs';
import { programTransferEnv, trackTransferProgress } from './program-transfer.mjs';

const exec = promisify(execFile);
const downloadId = /^[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/;
const invalid = message => Object.assign(new Error(message), { status: 400 });
function installSpec(integration, lang = null) {
  const provider = programProviderForIntegration(integration);
  if (!provider) throw invalid(msg('当前平台不支持这个接收端。', 'This receiver is not supported on this platform.', lang));
  const source = provider.downloads.find(item => item.kind === 'npm-package' && item.component_id === 'program');
  if (!source && integration !== 'antigravity') throw invalid(msg('当前程序没有可安装的来源。', 'No installable source is available for this program.', lang));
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

export async function installedPrograms(stateDir, integration, { lang = null } = {}) {
  const spec = installSpec(integration, lang);
  const root = path.join(stateDir, 'programs', integration);
  const programs = [];
  for (const dir of await entries(root)) {
    if (!dir.isDirectory() || !isProgramDownloadVersion(dir.name)) continue;
    const file = await installedEntry(path.join(root, dir.name), dir.name, spec);
    if (file) {
      programs.push({
        version: dir.name,
        path: file,
        label: spec.name + ' ' + dir.name + msg('（管理页安装）', ' (installed via console)', lang),
      });
    }
  }
  return programs;
}

async function installNpmArchive({ stateDir, npmEntry, version, id, lang = null }, spec, options) {
  const { packageName } = spec;
  if (!isProgramDownloadVersion(version)) throw invalid(msg('请选择带有精确版本号的 npm 程序包。', 'Choose an npm package with an exact version.', lang));
  if (typeof id !== 'string' || !downloadId.test(id)) throw invalid(msg('请选择本机已下载的程序包。', 'Choose a locally downloaded package.', lang));
  const file = path.join(stateDir, 'downloads', id, spec.prefix + version + '.tgz');
  const info = await lstat(file).catch(() => null);
  if (!info?.isFile() || info.nlink !== 1 ||
      path.relative(await realpath(stateDir), await realpath(file)) !== path.relative(stateDir, file))
    throw invalid(msg('下载包缺失或已改变，请重新选择。', 'The downloaded package is missing or changed; choose again.', lang));
  const emptyArchive = () => invalid(msg('程序包为空。', 'Package archive is empty.', lang));
  if (!info.size) throw emptyArchive();
  if (!npmEntry) throw invalid(msg('当前管理服务找不到 npm，请使用带 npm 的 Node.js 启动管理页。', 'npm was not found; start the console with Node.js that includes npm.', lang));
  const stage = options.cwd;
  // Stream larger archives into the private stage and verify the exact bytes
  // used for installation without buffering the entire tarball in memory.
  const archive = path.join(stage, 'program.tgz');
  const hash = createHash('sha512');
  let size = 0;
  await pipeline(createReadStream(file), new Transform({
    transform(chunk, encoding, callback) {
      size += chunk.length;
      hash.update(chunk);
      callback(null, chunk);
    },
  }), createWriteStream(archive, { mode: 0o600, flags: 'wx' }));
  if (!size) throw emptyArchive();
  const result = await exec(process.execPath, [npmEntry, 'view', packageName + '@' + version, 'dist.integrity', '--json'],
    { ...options, timeout: 60000 }).catch(() => {
    throw invalid(msg('无法读取程序包校验值，请检查 npm 网络或程序代理后重试。', 'Could not read package integrity checksum; check npm network or program proxy and retry.', lang));
  });
  const digest = 'sha512-' + hash.digest('base64');
  if (result.stdout.trim() !== JSON.stringify(digest)) {
    throw invalid(msg('文件与所选程序版本的 npm 校验值不一致，请重新下载。', 'Downloaded archive checksum does not match npm metadata; download again.', lang));
  }
  try {
    await exec(process.execPath, [npmEntry, 'install', '--prefix', stage, '--global=false', '--engine-strict',
      '--no-save', '--package-lock=false', '--no-audit', '--no-fund', archive], { ...options, timeout: 15 * 60 * 1000 });
  } catch (error) {
    throw invalid(/EBADENGINE/.test(error.stderr ?? '')
      ? msg('当前 Node.js ' + process.version + ' 不满足程序包或依赖的版本要求。', 'Current Node.js ' + process.version + ' does not satisfy package engine requirements.', lang)
      : msg('npm 安装失败，请检查当前系统的 npm 网络、代理和磁盘空间后重试。', 'npm install failed; check npm network, proxy, and disk space.', lang));
  }
  await unlink(archive);
}

export async function installProgram(request) {
  const { stateDir, env, integration, lang = null } = request;
  const spec = installSpec(integration, lang);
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
    if (!file) throw invalid(msg('安装包没有提供匹配版本的可执行入口。', 'Installed package did not provide an executable for the expected version.', lang));
    const probe = nativeCommand(file, ['--version']);
    await exec(probe.file, probe.args, { ...options, timeout: 30000 }).catch(() => {
      throw invalid(msg('当前系统无法启动已安装的程序。', 'The installed program could not be launched on this system.', lang));
    });
    try { await rename(stage, destination); }
    catch (error) { if (!await installedEntry(destination, version, spec)) throw error; }
    return version;
  } finally {
    await rm(stage, { recursive: true, force: true, maxRetries: 3 });
  }
}
