// Separate entrypoint avoids a top-level-await cycle between definitions and shared cache IO.
import { readFile } from 'node:fs/promises';
import { extensionFault, normalizeExtensions, extensionConfigVersion, loadExtensionDefinitions, saveExtensions } from './extensions.mjs';
import { msg, parseCliLangArgs, runWithLang } from './locale.mjs';
import { combinedSecretNames, saveSharedBindings } from './shared-mcp.mjs';
import { asNativeCandidate, discoverNativeExtensions, reconcileNativeExtensions, settleImportedDefinitions } from './native-extensions.mjs';

const parsed = parseCliLangArgs(process.argv.slice(2));
const [action, file, expectedVersion] = parsed.args;

async function readStdin(limit = 256 * 1024) {
  let body = '';
  process.stdin.setEncoding('utf8');
  for await (const chunk of process.stdin) { body += chunk; if (Buffer.byteLength(body) > limit) throw extensionFault(); }
  return body;
}

await runWithLang(parsed.lang, async () => {
  try {
    if (parsed.invalid !== null) throw extensionFault();
    if (action === 'secret-names') {
      const config = JSON.parse(await readFile(file, 'utf8'));
      process.stdout.write((await combinedSecretNames(config, { configFile: file })).join(' ') + '\n');
    } else if (action === 'show') {
      const config = JSON.parse(await readFile(file, 'utf8'));
      process.stdout.write(JSON.stringify({ definitions: normalizeExtensions(config.extensions ?? []), version: extensionConfigVersion(config.extensions ?? []) }) + '\n');
    } else if (action === 'discover') {
      // Read-only: report definitions already present in the followed Harness home.
      const config = JSON.parse(await readFile(file, 'utf8'));
      const result = await discoverNativeExtensions({ config });
      process.stdout.write(JSON.stringify(result) + '\n');
    } else if (action === 'import') {
      const input = JSON.parse(parsed.args[3] ?? 'null');
      const ids = Array.isArray(input) ? input : input?.ids;
      const removeMissing = Array.isArray(input) ? false : input?.remove_missing === true;
      if (!Array.isArray(ids) || ids.length === 0 || ids.length > 128 || ids.some(id => typeof id !== 'string')) throw extensionFault();
      const config = JSON.parse(await readFile(file, 'utf8'));
      const discovered = await discoverNativeExtensions({ config });
      const loaded = [];
      const skipped = [...discovered.skipped];
      for (const item of discovered.definitions) {
        try { loaded.push(asNativeCandidate((await loadExtensionDefinitions([item]))[0], discovered.origin)); }
        catch (error) { skipped.push({ kind: item.kind, name: item.display_name, extension_id: item.extension_id,
          reason: error?.code ?? 'unavailable' }); }
      }
      const protectedIds = skipped.map(item => item.extension_id).filter(Boolean);
      const { definitions, result } = reconcileNativeExtensions(config.extensions ?? [], loaded,
        { ids, removeMissing, complete: discovered.complete, protectedIds, origin: discovered.origin });
      const saved = await saveExtensions(file, definitions, expectedVersion);
      process.stdout.write(JSON.stringify({ ...result, skipped,
        definitions: saved.map(item => item.extension_id) }) + '\n');
    } else if (action === 'bindings-set' || action === 'set') {
      const body = await readStdin();
      if (action === 'bindings-set') {
        await saveSharedBindings(file, JSON.parse(body), expectedVersion);
        process.stdout.write(msg(
          '共享 MCP 本机程序绑定已保存；在 Hub 新开目标会话后使用。\n',
          'Shared MCP host bindings saved. Open a new target session in Hub to use them.\n',
        ));
      } else {
        await saveExtensions(file, await settleImportedDefinitions(JSON.parse(body)), expectedVersion);
        process.stdout.write(msg(
          '本机扩展已保存。重启接收端刷新目录；新 Hub 可直接在聊天里 @ 使用，旧 Hub 仍按目标会话导入。\n',
          'Local extensions saved. Restart the receiver to refresh the catalog; a new Hub can @ them in chat while an old Hub still imports per session.\n',
        ));
      }
    } else throw extensionFault();
  } catch (error) {
    process.stderr.write(error.status === 409
      ? msg('扩展目录已在别处更新，请重新载入后保存。\n', 'Extensions changed elsewhere; reload before saving.\n')
      : msg(`扩展配置无效或无法保存（${error?.code ?? 'UNKNOWN'}），请检查字段、环境变量名和文件权限。\n`,
        `Extension configuration is invalid or could not be saved (${error?.code ?? 'UNKNOWN'}); check fields, environment variable names, and file permissions.\n`));
    process.exitCode = error.status === 409 ? 2 : 1;
  }
});
