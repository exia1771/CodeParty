// ACP can replay a session in one JSON-RPC response or in session/update
// notifications before the response. Only that traffic gets the larger budget.
export const ACP_HISTORY_BYTES = 64 * 1024 * 1024;

const restoring = request => request?.method === 'session/resume' || request?.method === 'session/load';

export function isHistoryFrame(frame, pending) {
  if (frame.method === undefined && frame.id != null)
    return restoring(pending.get(frame.id) ?? pending.get(String(frame.id)));
  if (frame.method !== 'session/update' || frame.id != null || !frame.params?.sessionId) return false;
  for (const request of pending.values()) {
    if (restoring(request) && request.sessionId === frame.params.sessionId) return true;
  }
  return false;
}

// Count bytes before decoding. Discard an oversized line through its newline,
// even if a later chunk starts with what looks like another valid RPC.
export function readAcpLines(input, limit, pending, receive, oversized, truncated) {
  let chunks = [];
  let bytes = 0;
  let discarding = false;
  input.on('data', data => {
    const chunk = Buffer.isBuffer(data) ? data : Buffer.from(data);
    let start = 0;
    while (start < chunk.length) {
      const newline = chunk.indexOf(10, start);
      const part = chunk.subarray(start, newline < 0 ? chunk.length : newline);
      bytes += part.length;
      if (!discarding && bytes > limit &&
          (bytes > ACP_HISTORY_BYTES || !Array.from(pending.values()).some(restoring))) {
        chunks = [];
        discarding = true;
      }
      if (newline < 0) {
        if (!discarding) chunks.push(part);
        break;
      }
      const length = bytes;
      const line = discarding ? null : (chunks.length ? Buffer.concat([...chunks, part], length) : part).toString('utf8');
      chunks = [];
      bytes = 0;
      discarding = false;
      if (line === null) oversized(length);
      else if (line.trim()) receive(line, length);
      start = newline + 1;
    }
  });
  input.on('end', () => {
    if (discarding) oversized(bytes);
    else if (bytes && truncated && Buffer.concat(chunks, bytes).toString('utf8').trim()) truncated(bytes);
    chunks = [];
  });
}
