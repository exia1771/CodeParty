import { execFile } from 'node:child_process';
import { createHash } from 'node:crypto';
import { createReadStream } from 'node:fs';
import { chmod, rename, unlink } from 'node:fs/promises';
import path from 'node:path';
import { promisify } from 'node:util';
import { msg } from '../common/locale.mjs';
import { isProgramDownloadVersion } from '../common/program-providers.mjs';
import { trackFileTransferProgress } from '../common/program-transfer.mjs';

const exec = promisify(execFile);
export const agyBinary = process.platform === 'win32' ? 'agy.exe' : 'agy';
const manifestBase = 'https://antigravity-cli-auto-updater-974169037036.us-central1.run.app/manifests/';
const failure = message => Object.assign(new Error(message), { status: 409 });

// Same platform manifests and SHA-512 check as antigravity.google/cli/install.{sh,ps1}.
// Extract only the CLI into the caller's private staging directory.
const windows = process.platform === 'win32';
const curl = windows ? 'curl.exe' : 'curl';
const flags = ['-q', '--fail', '--silent', '--show-error', '--location', '--proto', '=https', '--proto-redir', '=https', '--retry', '2', '--retry-all-errors'];

export async function antigravityRelease(options) {
  const arch = { x64: 'amd64', arm64: 'arm64' }[process.arch];
  if (!arch || (!windows && process.platform !== 'linux')) throw failure(msg('Antigravity CLI 需要 x64 或 ARM64 的 Windows / Linux。', 'Antigravity CLI requires Windows or Linux on x64 or ARM64.'));
  const musl = !windows && !process.report.getReport().header.glibcVersionRuntime;
  const platform = (windows ? 'windows_' : 'linux_') + arch + (musl ? '_musl' : '');
  try {
    const { stdout } = await exec(curl, [...flags, manifestBase + platform + '.json'], { ...options, timeout: 60000 });
    const { version, url, sha512 } = JSON.parse(stdout);
    if (!isProgramDownloadVersion(version) || !/^[a-f0-9]{128}$/i.test(sha512) ||
        !url.startsWith('https://storage.googleapis.com/antigravity-public/antigravity-cli/')) throw failure(msg('官方平台清单无效。', 'Official platform manifest is invalid.'));
    return { version, url, sha512 };
  } catch (error) {
    if (error.status) throw error;
    throw failure(msg('无法获取 Antigravity 官方发布清单，请检查程序代理和网络。', 'Unable to fetch Antigravity official release manifest; check program proxy and network.'));
  }
}

export async function installAntigravity(options, onProgress) {
  const { version, url, sha512 } = await antigravityRelease(options);
  let phase = msg('下载发布文件', 'download release archive');
  try {
    const payload = path.join(options.cwd, 'release');
    await trackFileTransferProgress(payload, { phase: 'downloading', onProgress },
      () => exec(curl, [...flags, '--output', payload, url], { ...options, timeout: 15 * 60 * 1000 }));
    const hash = createHash('sha512');
    for await (const chunk of createReadStream(payload)) hash.update(chunk);
    if (hash.digest('hex') !== sha512.toLowerCase()) throw failure(msg('Antigravity 下载文件的 SHA-512 与官方清单不符。', 'Downloaded Antigravity archive SHA-512 does not match official manifest.'));
    const file = path.join(options.cwd, agyBinary);
    phase = msg('解包 CLI', 'extract CLI');
    if (!windows && new URL(url).pathname.endsWith('.tar.gz')) {
      await exec('tar', ['-xzf', payload, 'antigravity'], { ...options, timeout: 60000 });
      await rename(path.join(options.cwd, 'antigravity'), file);
      await unlink(payload);
    } else await rename(payload, file);
    if (!windows) await chmod(file, 0o755);
    return version;
  } catch (error) {
    if (error.status) throw error;
    const code = Number.isInteger(error.code) || error.code === 'ENOENT' ? (msg(`（${error.code}）`, ` (${error.code})`)) : '';
    throw failure(msg('Antigravity ' + phase + '失败' + code + '，请检查程序代理、网络和磁盘空间。', 'Antigravity failed to ' + phase + code + '; check program proxy, network, and disk space.'));
  }
}
