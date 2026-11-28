// Separate entrypoint avoids a top-level-await cycle between definitions and shared cache IO.
import { readFile } from 'node:fs/promises';
import { extensionFault, normalizeExtensions, extensionConfigVersion, saveExtensions } from './extensions.mjs';
import { msg, parseCliLangArgs, runWithLang } from './locale.mjs';
import { combinedSecretNames, saveSharedBindings } from './shared-mcp.mjs';

const parsed = parseCliLangArgs(process.argv.slice(2));
const [action, file, expectedVersion] = parsed.args;
await runWithLang(parsed.lang, async () => {
  try {
    if (parsed.invalid !== null) throw extensionFault();
    if (action === 'secret-names') {
      const config = JSON.parse(await readFile(file, 'utf8'));
      process.stdout.write((await combinedSecretNames(config, { configFile: file })).join(' ') + '\n');
    } else if (action === 'show') {
      const config = JSON.parse(await readFile(file, 'utf8'));
      process.stdout.write(JSON.stringify({ definitions: normalizeExtensions(config.extensions ?? []), version: extensionConfigVersion(config.extensions ?? []) }) + '\n');
    } else if (action === 'bindings-set' || action === 'set') {
      let body = '';
      process.stdin.setEncoding('utf8');
      for await (const chunk of process.stdin) { body += chunk; if (Buffer.byteLength(body) > 256 * 1024) throw extensionFault(); }
      if (action === 'bindings-set') {
        await saveSharedBindings(file, JSON.parse(body), expectedVersion);
        process.stdout.write(msg(
          '共享 MCP 本机程序绑定已保存；在 Hub 新开目标会话后使用。\n',
          'Shared MCP host bindings saved. Open a new target session in Hub to use them.\n',
        ));
      } else {
        await saveExtensions(file, JSON.parse(body), expectedVersion);
        process.stdout.write(msg(
          '本机扩展已保存。空闲时重启接收端刷新本机目录，再在 Hub 为目标会话选择扩展并新开原生会话。\n',
          'Local extensions saved. Restart the receiver when idle to refresh the local catalog, then select extensions for the target session in Hub and start a fresh native session.\n',
        ));
      }
    } else throw extensionFault();
  } catch (error) {
    process.stderr.write(error.status === 409
      ? msg('扩展目录已在别处更新，请重新载入后保存。\n', 'Extensions changed elsewhere; reload before saving.\n')
      : msg('扩展配置无效或无法保存，请检查字段、环境变量名和文件权限。\n', 'Extension configuration is invalid or could not be saved; check fields, environment variable names, and file permissions.\n'));
    process.exitCode = error.status === 409 ? 2 : 1;
  }
});
