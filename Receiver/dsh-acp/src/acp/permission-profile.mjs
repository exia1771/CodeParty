import { mkdir, writeFile } from 'node:fs/promises';
import path from 'node:path';

// Select the official optional bundle through DSH's own profile composition.
// The installation resolves and admits it; no classifier or plugin is duplicated
// in the Receiver's overlays. Missing/incompatible bundles cannot register Auto.
const BUNDLES = ['@deepseek-ai/dsh-base', '@deepseek-ai/dsh-acp-app', '@deepseek-ai/dsh-experimental-auto-review'];

export async function preparePermissionProfile(home, { bootstrap = false } = {}) {
  const profile = bootstrap ? 'harnesshub-bootstrap' : 'harnesshub';
  const dir = path.join(home, 'profiles', profile);
  await mkdir(dir, { recursive: true, mode: 0o700 });
  await writeFile(path.join(dir, 'package.json'), JSON.stringify({ name: 'harnesshub-controlled-acp', private: true,
    dependencies: {}, dsh: { profile: { bundles: BUNDLES } } }), { mode: 0o600 });
  await writeFile(path.join(dir, 'cordis.yml'), '[]\n', { mode: 0o600 });
  // Route preparation writes its selected-extension patch immediately afterwards.
  // Bootstrap owns a separate empty patch, leaving the configured user profile alone.
  if (bootstrap) await writeFile(path.join(dir, 'cordis.patch.yml'), '[]\n', { mode: 0o600 });
  return { profile, dir };
}
