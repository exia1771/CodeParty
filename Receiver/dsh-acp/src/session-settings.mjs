// ACP session config selectors are native value IDs, never model names guessed by
// the receiver. Apply before a session is exposed to the input queue.
const fault = code => Object.assign(new Error(code), { code });
const object = value => value !== null && typeof value === 'object' && !Array.isArray(value);

function selector(options, id) {
  if (!Array.isArray(options)) throw fault('RUNTIME_SETTINGS_UNSUPPORTED');
  const ids = new Set();
  for (const option of options) {
    if (!object(option) || typeof option.id !== 'string' || !option.id || ids.has(option.id)) {
      throw fault('RUNTIME_SETTINGS_UNCONFIRMED');
    }
    ids.add(option.id);
  }
  const option = options.find(item => item.id === id);
  if (!option) throw fault('RUNTIME_SETTINGS_UNSUPPORTED');
  if (option.type !== 'select' || typeof option.currentValue !== 'string' || !Array.isArray(option.options)) {
    throw fault('RUNTIME_SETTINGS_UNCONFIRMED');
  }
  const values = new Set();
  let grouped;
  for (const entry of option.options) {
    if (!object(entry)) throw fault('RUNTIME_SETTINGS_UNCONFIRMED');
    const group = 'options' in entry;
    if (grouped !== undefined && grouped !== group) throw fault('RUNTIME_SETTINGS_UNCONFIRMED');
    grouped = group;
    if (group && (typeof entry.group !== 'string' || !Array.isArray(entry.options))) throw fault('RUNTIME_SETTINGS_UNCONFIRMED');
    for (const item of group ? entry.options : [entry]) {
      if (!object(item) || typeof item.value !== 'string' || values.has(item.value)) {
        throw fault('RUNTIME_SETTINGS_UNCONFIRMED');
      }
      values.add(item.value);
    }
  }
  if (!values.has(option.currentValue)) throw fault('RUNTIME_SETTINGS_UNCONFIRMED');
  return { current: option.currentValue, values };
}

// DSH's provider/model choice is a JSON tuple. CLI/config writers may encode
// that same tuple with whitespace or escapes; only resolve it against values
// the native selector actually offered, and always send its original value ID.
function modelPair(value) {
  if (typeof value !== 'string') return null;
  try {
    const pair = JSON.parse(value);
    return Array.isArray(pair) && pair.length === 2
      && pair.every(part => typeof part === 'string' && part.length > 0) ? JSON.stringify(pair) : null;
  } catch { return null; }
}

function selectedValue(values, id, desired) {
  if (values.has(desired)) return desired;
  const pair = id === 'model' ? modelPair(desired) : null;
  if (pair !== null) {
    const matches = [...values].filter(value => modelPair(value) === pair);
    if (matches.length > 1) throw fault('RUNTIME_SETTINGS_UNCONFIRMED');
    if (matches.length === 1) return matches[0];
  }
  throw fault('RUNTIME_SETTINGS_INVALID');
}

export async function applySessionSettings(peer, sessionId, configOptions, { model, reasoningEffort } = {}, { skipUnchanged = false } = {}) {
  const desired = [['model', model], ['reasoning_effort', reasoningEffort]]
    .filter(([, value]) => value !== undefined && value !== null);
  let options = configOptions;
  const applied = [];
  for (const [id, requested] of desired) {
    // Model changes can replace the available effort options: use the latest
    // complete response, not the session/new or resume enumeration.
    const option = selector(options, id);
    const value = selectedValue(option.values, id, requested);
    if (!skipUnchanged || value === '' || option.current !== value) {
      try {
        options = (await peer.request('session/set_config_option', { sessionId, configId: id, value }, 120000))?.configOptions;
      } catch {
        // A native error can contain configuration values, prompts or secrets.
        throw fault('RUNTIME_SETTINGS_FAILED');
      }
    }
    applied.push([id, value]);
    for (const [appliedId, appliedValue] of applied) {
      // A success-shaped reply that clamps, omits or resets another explicit
      // setting must never be treated as a ready session.
      if (selector(options, appliedId).current !== appliedValue) throw fault('RUNTIME_SETTINGS_UNCONFIRMED');
    }
  }
  return options;
}
