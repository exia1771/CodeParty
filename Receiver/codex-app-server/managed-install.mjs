import { execFile } from 'node:child_process';
import { createHash } from 'node:crypto';
import { createReadStream } from 'node:fs';
import { lstat, mkdtemp, readFile, realpath, rename, rm, unlink, writeFile } from 'node:fs/promises';
import path from 'node:path';
import { promisify } from 'node:util';
import { msg } from '../common/locale.mjs';
import { trackFileTransferProgress } from '../common/program-transfer.mjs';

const exec = promisify(execFile);
const windows = process.platform === 'win32';
const curl = windows ? 'curl.exe' : 'curl';
const flags = ['-q', '--fail', '--silent', '--show-error', '--location', '--proto', '=https', '--proto-redir', '=https'];
const latest = 'https://api.github.com/repos/openai/codex/releases/latest';
const target = { x64: 'x86_64', arm64: 'aarch64' }[process.arch] + '-pc-windows-msvc';
const archive = 'codex-package-' + target + '.tar.gz';
const entry = 'bin/codex.exe';
const failure = (zh, en) => Object.assign(new Error(msg(zh, en)), { status: 409, code: 'CODEX_RELEASE_FAILED' });

// Only the Receiver's versioned Windows CLI directory. Desktop builds, PATH
// executables and arbitrary standalone installations remain read-only.
export function windowsCliRoot(file, version) {
  if (!['x64', 'arm64'].includes(process.arch) || !/^\d+\.\d+\.\d+$/.test(version)) return null;
  const normalized = file.replaceAll('\\', '/');
  const match = /^((?:[a-z]:|\/mnt\/[a-z])\/.*\/HarnessHub\/harnesshub-codex-app-server(?:@[a-z0-9-]+)?\/cli)\/([^/]+)\/(?:bin\/)?codex\.exe$/i.exec(normalized);
  return match && match[2] === version ? match[1] : null;
}

export function parseWindowsRelease(release) {
  const version = /^rust-v(\d+\.\d+\.\d+)$/.exec(release?.tag_name)?.[1];
  const asset = release?.assets?.find(item => item.name === archive);
  const url = 'https://github.com/openai/codex/releases/download/rust-v' + version + '/' + archive;
  if (!version || release.draft || release.prerelease || asset?.browser_download_url !== url
      || !/^sha256:[a-f0-9]{64}$/.test(asset.digest)) {
    throw failure('Codex 官方 Windows 发布清单无效。', 'Invalid official Codex Windows release manifest.');
  }
  return { version, url, digest: asset.digest };
}

async function release(env, run = exec) {
  try {
    const { stdout } = await run(curl, [...flags, latest], { env, windowsHide: true, timeout: 60000, maxBuffer: 4 * 1024 * 1024 });
    return parseWindowsRelease(JSON.parse(stdout));
  } catch (error) {
    if (error.status) throw error;
    throw failure('无法获取 Codex 官方发布清单，请检查 GitHub 访问和程序代理。', 'Cannot fetch Codex releases. Check GitHub access and the program proxy.');
  }
}

async function verifyLayout(directory, version) {
  const manifest = JSON.parse(await readFile(path.join(directory, 'codex-package.json'), 'utf8'));
  const file = path.join(directory, entry);
  if (manifest.layoutVersion !== 1 || manifest.target !== target || manifest.variant !== 'codex'
    || manifest.version !== version || manifest.entrypoint !== entry
    || !(await lstat(file)).isFile() || path.relative(file, await realpath(file)) !== '') {
    throw failure('Codex 程序包与目标版本或平台不符。', 'Codex package does not match the requested version or platform.');
  }
  return file;
}

async function sha256(file) {
  const hash = createHash('sha256');
  for await (const chunk of createReadStream(file)) hash.update(chunk);
  return 'sha256:' + hash.digest('hex');
}

async function install({ from, toVersion, env, onProgress, run = exec }) {
  const root = windowsCliRoot(from.path, from.version);
  const { version, url, digest } = await release(env, run);
  if (!root || version !== toVersion) throw failure('Codex 版本已变化，请重新检查更新。', 'Codex version changed. Check for updates again.');
  const destination = path.join(root, version);
  let stage;
  try {
    if (await lstat(destination).catch(error => { if (error.code !== 'ENOENT') throw error; })) {
      const saved = await readFile(path.join(destination, '.receiver-sha256'), 'utf8').catch(() => null);
      if (saved?.startsWith(digest + '\n')) {
        const file = await verifyLayout(destination, version);
        if (saved === digest + '\n' + await sha256(file)) return file;
      }
      throw failure('目标版本目录已存在且未经核实，未覆盖。', 'Destination exists and could not be verified. No files overwritten.');
    }
    stage = await mkdtemp(path.join(root, '.install-'));
    const payload = path.join(stage, archive);
    const options = { env, windowsHide: true, timeout: 15 * 60 * 1000 };
    await trackFileTransferProgress(payload, { phase: 'downloading', onProgress },
      () => run(curl, [...flags, '--output', payload, url], options));
    if (await sha256(payload) !== digest) {
      throw failure('Codex 下载文件的 SHA-256 与官方清单不符。', 'Codex archive SHA-256 does not match the official release.');
    }
    onProgress?.({ phase: 'installing' });
    await run(windows ? 'tar.exe' : 'tar', ['-xzf', payload, '-C', stage], options);
    await unlink(payload);
    const file = await verifyLayout(stage, version);
    const { stdout } = await run(file, ['--version'], { windowsHide: true, timeout: 30000 });
    if (stdout.trim() !== 'codex-cli ' + version) throw failure('Codex 实际版本与目标版本不符。', 'Unexpected Codex CLI version.');
    await writeFile(path.join(stage, '.receiver-sha256'), digest + '\n' + await sha256(file), { flag: 'wx' });
    await rename(stage, destination);
    stage = null;
    return path.join(destination, entry);
  } catch (error) {
    if (error.status) throw error;
    throw failure('Codex 下载或安装失败，请检查程序代理、tar、目录权限和磁盘空间。', 'Codex download or installation failed. Check program proxy, tar, folder permissions and disk space.');
  } finally {
    if (stage) await rm(stage, { recursive: true, force: true, maxRetries: 3 });
  }
}

export const standalone = Object.freeze({ sourceId: 'official', matches: windowsCliRoot, release, install });
