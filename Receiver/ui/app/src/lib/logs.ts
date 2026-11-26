// journalctl -o short-iso lines; receivers write one JSON object per line ({ ts, level, event, … }).
export interface LogLine {
  id: number;
  time: string;
  level: 'error' | 'warn' | 'info' | 'debug' | 'plain';
  event: string | null;
  fields: [string, string][];
  text: string;
}

const PREFIX = /^(\d{4}-\d{2}-\d{2}T(\d{2}:\d{2}:\d{2})\S*)\s+\S+\s+[^:]+:\s?(.*)$/;
const LEVELS = new Set(['error', 'warn', 'info', 'debug']);

export function parseLogs(text: string): LogLine[] {
  const lines: LogLine[] = [];
  let id = 0;
  for (const raw of text.split('\n')) {
    if (!raw.trim() || raw.startsWith('-- ')) continue;
    const match = raw.match(PREFIX);
    const time = match?.[2] ?? '';
    const body = match ? match[3] : raw;
    const line: LogLine = { id: id++, time, level: 'plain', event: null, fields: [], text: body };
    const start = body.indexOf('{"ts"');
    if (start >= 0) {
      try {
        const entry = JSON.parse(body.slice(start)) as Record<string, unknown>;
        line.event = typeof entry.event === 'string' ? entry.event : null;
        const level = String(entry.level ?? '').toLowerCase();
        line.level = LEVELS.has(level) ? level as LogLine['level'] : 'info';
        if (!match && typeof entry.ts === 'string') line.time = entry.ts.slice(11, 19);
        line.fields = Object.entries(entry).filter(([key]) => !['ts', 'level', 'event'].includes(key))
          .map(([key, value]) => [key, typeof value === 'string' ? value : JSON.stringify(value)]);
      } catch { /* not ours */ }
    } else if (/error|failed|错误|失败/i.test(body)) line.level = 'warn';
    lines.push(line);
  }
  return lines;
}

export function matchesFilter(line: LogLine, filter: string, levels: Set<string>): boolean {
  if (!levels.has(line.level === 'plain' ? 'info' : line.level === 'debug' ? 'info' : line.level)) return false;
  if (!filter) return true;
  const needle = filter.toLowerCase();
  return line.text.toLowerCase().includes(needle);
}
