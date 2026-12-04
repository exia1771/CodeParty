// CLI entrypoint shared by scripts/service.sh and scripts/windows-service.mjs
// for reading and saving per-instance custom environment variables (0600, CAS-locked).
import { readFile } from 'node:fs/promises';
import path from 'node:path';
import { readCustomEnvState, readEffectiveCustomEnv, saveCustomEnv } from './custom-env.mjs';
import { msg, parseCliLangArgs, runWithLang } from './locale.mjs';
import { combinedSecretNames } from './shared-mcp.mjs';

function globalConfigFileFor(configFile) {
  if (process.env.HARNESSHUB_RECEIVER_HOME) {
    return path.join(path.resolve(process.env.HARNESSHUB_RECEIVER_HOME), 'receiver.json');
  }
  const configDir = path.dirname(configFile);
  if (path.basename(configDir) === 'config') {
    return path.join(path.dirname(path.dirname(configDir)), 'receiver.json');
  }
  return path.join(path.dirname(configDir), 'harnesshub', 'receiver.json');
}

async function declaredSecretsFor(configFile, integrationSecretsArg = '') {
  const base = String(integrationSecretsArg ?? '').split(/\s+/).filter(Boolean);
  let config = null;
  try {
    config = JSON.parse(await readFile(configFile, 'utf8'));
  } catch { /* missing or hand-edited */ }
  const extra = [];
  if (config?.hub?.token_env) extra.push(config.hub.token_env);
  if (config?.hub?.credential_env) extra.push(config.hub.credential_env);
  if (config?.dsh?.api_key_env) extra.push(config.dsh.api_key_env);
  if (config?.antigravity) extra.push('GEMINI_API_KEY', 'GOOGLE_API_KEY');
  const fromExtensions = config ? await combinedSecretNames(config, { configFile }).catch(() => []) : [];
  return [...new Set([...base, ...extra, ...fromExtensions])];
}

if (process.argv[1] && process.argv[1].endsWith('custom-env-cli.mjs')) {
  const parsed = parseCliLangArgs(process.argv.slice(2));
  await runWithLang(parsed.lang, async () => {
    try {
      if (parsed.invalid !== null) {
        throw Object.assign(new Error(msg('用法：env show|set <version>', 'Usage: env show|set <version>')), { code: 'CONFIG_INVALID' });
      }
      const [action, configFile, expectedVersion, integrationSecrets, globalConfigFile] = parsed.args;
      if (!configFile || !['show', 'set', 'verify', 'export'].includes(action)) {
        throw Object.assign(new Error(msg('用法：env show|set <version>', 'Usage: env show|set <version>')), { code: 'CONFIG_INVALID' });
      }
      if (action === 'verify' || action === 'export') {
        try {
          const declaredSecrets = await declaredSecretsFor(configFile, expectedVersion);
          const loaded = await readEffectiveCustomEnv({
            instanceConfigFile: configFile,
            globalConfigFile: globalConfigFile || globalConfigFileFor(configFile),
            declaredSecrets,
            sensitiveNames: declaredSecrets,
          });
          if (action === 'export') {
            for (const [name, value] of Object.entries(loaded.values)) {
              process.stdout.write(`${name}=${value}\0`);
            }
          }
        } catch {
          process.exitCode = 5;
        }
        return;
      }
      if (action === 'show') {
        const state = await readCustomEnvState(configFile);
        process.stdout.write(JSON.stringify(state) + '\n');
        return;
      }
      let body = '';
      process.stdin.setEncoding('utf8');
      for await (const chunk of process.stdin) {
        body += chunk;
        if (Buffer.byteLength(body) > 256 * 1024) {
          throw Object.assign(new Error(msg('环境变量配置过长。', 'Custom environment payload is too large.')), { code: 'CONFIG_INVALID' });
        }
      }
      let input;
      try {
        input = JSON.parse(body);
      } catch {
        throw Object.assign(new Error(msg('环境变量格式无效。', 'Invalid custom environment JSON.')), { code: 'CONFIG_INVALID' });
      }
      const declaredSecrets = await declaredSecretsFor(configFile, integrationSecrets);
      await saveCustomEnv(configFile, expectedVersion, input, { declaredSecrets });
      process.stdout.write(msg('环境变量已保存。\n', 'Custom environment variables saved.\n'));
    } catch (error) {
      if (error.code === 'SETTINGS_CONFLICT' || error.status === 409) {
        process.stderr.write(error.message + '\n');
        process.exitCode = 2;
      } else {
        process.stderr.write((error.code === 'CONFIG_INVALID' ? error.message : msg('无法保存环境变量配置。', 'Could not save custom environment variables.')) + '\n');
        process.exitCode = 1;
      }
    }
  });
}
