import path from 'node:path';

/** A Windows CLI can use the profile and AppData variables even when HOME is set. */
export function antigravityEnvironment(home, input = process.env) {
  const env = { ...input, HOME: home };
  if (process.platform === 'win32') {
    const overrides = { HOME: home, USERPROFILE: home, APPDATA: path.join(home, 'AppData', 'Roaming'),
      LOCALAPPDATA: path.join(home, 'AppData', 'Local') };
    for (const name of Object.keys(env)) {
      if (Object.hasOwn(overrides, name.toUpperCase())) delete env[name];
    }
    Object.assign(env, overrides);
  }
  return env;
}
