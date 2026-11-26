// Structured diagnostic log on stderr. Event bodies, prompts, tokens and raw
// protocol frames never reach it: only ids, states, counters and error codes.
const SECRET_KEYS = /token|secret|authorization|password|prompt|body|text|prefix|detail/i;

function redact(value) {
  if (value === null || value === undefined) return value;
  if (typeof value === 'string') return value.length > 120 ? `${value.slice(0, 117)}...` : value;
  if (Array.isArray(value)) return value.map(redact);
  if (typeof value === 'object') {
    const copy = {};
    for (const [key, item] of Object.entries(value)) copy[key] = SECRET_KEYS.test(key) ? '[redacted]' : redact(item);
    return copy;
  }
  return value;
}

export function createLogger({ stream = process.stderr, level = 'info' } = {}) {
  const write = (severity, event, fields) => {
    if (severity === 'debug' && level !== 'debug') return;
    stream.write(`${JSON.stringify({ ts: new Date().toISOString(), level: severity, event, ...redact(fields ?? {}) })}\n`);
  };
  return {
    info: (event, fields) => write('info', event, fields),
    warn: (event, fields) => write('warn', event, fields),
    error: (event, fields) => write('error', event, fields),
    debug: (event, fields) => write('debug', event, fields),
  };
}
