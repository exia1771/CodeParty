// The one secret set receivers protect: the Hub token, the Harness API key, and the
// values of environment variables whose names look like credentials. DSH command
// review rejects a command containing any of them; desktop work data redacts them.
const SECRET_NAME = /TOKEN|KEY|SECRET|PASSWORD|CREDENTIAL/i;
// Shorter values ("1", "true") are configuration, not credentials, and replacing
// them would shred ordinary text. Command review still matches every non-empty value.
const MIN_REDACTED_LENGTH = 6;
const MARK = '[REDACTED]';
// Shapes that are secrets regardless of where they came from.
const PATTERNS = [
  /-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?(?:-----END [A-Z ]*PRIVATE KEY-----|$)/g,
  /\b(sk-[A-Za-z0-9_-]{8,})/g,
  /\b(Bearer\s+)[A-Za-z0-9._~+/=-]{8,}/gi,
  /(https?:\/\/)[^\s/@:]+:[^\s/@]+@/gi,
];

/** Credential values from explicit secrets plus env-like maps (process.env, extraEnv). */
export function collectSecretValues({ values = [], envs = [] } = {}) {
  const secrets = values.filter(value => typeof value === 'string' && value.length > 0);
  for (const env of envs) {
    for (const [name, value] of Object.entries(env ?? {})) {
      if (SECRET_NAME.test(name) && typeof value === 'string' && value.length > 0) secrets.push(value);
    }
  }
  return [...new Set(secrets)];
}

/** A text → redacted text function over one secret set (longest secrets first). */
export function secretRedactor(secrets = []) {
  const values = [...new Set(secrets.filter(value => typeof value === 'string' && value.length >= MIN_REDACTED_LENGTH))]
    .sort((left, right) => right.length - left.length);
  return text => {
    if (typeof text !== 'string' || text.length === 0) return text;
    let result = text;
    for (const value of values) if (result.includes(value)) result = result.split(value).join(MARK);
    result = result.replace(PATTERNS[0], MARK)
      .replace(PATTERNS[1], MARK)
      .replace(PATTERNS[2], `$1${MARK}`)
      .replace(PATTERNS[3], `$1${MARK}@`);
    return result;
  };
}
